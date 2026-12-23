using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using StardewModdingAPI;
using TMXTile;
using xTile;
using xTile.Dimensions;
using xTile.Format;
using xTile.Layers;

namespace StardewLoadingOptimizer.Services;

internal sealed class CompiledMapCache
{
    private const string CacheSchema = "map-cache-v2";
    private const string RetiredCacheSchema = "map-cache-v1";
    private static CompiledMapCache? Instance;
    private static readonly MethodInfo? MapUpdateDisplaySizeMethod = AccessTools.Method(typeof(Map), "UpdateDisplaySize");

    private readonly string CacheDirectory;
    private readonly ModConfig Config;
    private readonly object StoreSync = new();
    private readonly object MaintenanceSync = new();
    private readonly ConcurrentQueue<WorkerMessage> Messages = new();
    private readonly string CompatibilityFingerprint;
    private Task? MaintenanceWorker;
    private int RetiredWarmupNotice;
    private int DisplayRepairNotice;
    private long Hits;
    private long Misses;
    private long Stores;
    private long StoreFailures;
    private long CorruptEntries;
    private long HitMilliseconds;
    private long StoreMilliseconds;
    private long LastKnownFiles;
    private long LastKnownBytes;
    public CompiledMapCache(string cacheRoot, ModConfig config)
    {
        CacheDirectory = Path.Combine(cacheRoot, "CompiledMaps", CacheSchema);
        TryCleanupRetiredSchema(cacheRoot);
        Config = config;
        CompatibilityFingerprint = string.Join(
            "|",
            CacheSchema,
            typeof(TMXFormat).Assembly.ManifestModule.ModuleVersionId,
            typeof(Map).Assembly.ManifestModule.ModuleVersionId,
            typeof(StardewValley.Game1).Assembly.ManifestModule.ModuleVersionId
        );
    }

    public void Apply(Harmony harmony)
    {
        Instance = this;
        MethodInfo? original = AccessTools.Method(typeof(TMXFormat), nameof(TMXFormat.Load), [typeof(Stream)]);
        if (original is null)
        {
            Messages.Enqueue(new WorkerMessage("[MAP CACHE] TMXFormat.Load(Stream) was not found; compiled map cache is disabled.", LogLevel.Warn));
            return;
        }

        harmony.Patch(
            original,
            prefix: new HarmonyMethod(AccessTools.Method(typeof(CompiledMapCache), nameof(TmxLoadPrefix)))
            {
                priority = Priority.Normal
            },
            postfix: new HarmonyMethod(AccessTools.Method(typeof(CompiledMapCache), nameof(TmxLoadPostfix)))
            {
                priority = Priority.Normal
            }
        );
    }

    public void StartMaintenance()
    {
        if (!Config.EnableCompiledMapCache)
            return;

        lock (MaintenanceSync)
        {
            if (MaintenanceWorker is { IsCompleted: false })
                return;
            MaintenanceWorker = Task.Run(MaintainCache);
        }
    }

    public void StartBackgroundWarmup(int delaySeconds)
    {
        if (Interlocked.Exchange(ref RetiredWarmupNotice, 1) == 0)
        {
            Messages.Enqueue(new WorkerMessage(
                "[MAP PREPARATION RETIRED] background xTile.Map creation is disabled permanently; disk cache hits are loaded synchronously at the native TMX boundary.",
                LogLevel.Info
            ));
        }
    }

    public void StopBackgroundWarmup(string reason, bool clearPrepared)
    {
        // Retained for lifecycle/config compatibility. There is no worker-created map state
        // to cancel or clear after the thread-affine path was retired.
    }

    public bool StopAndWait(TimeSpan timeout)
    {
        Task? maintenance;
        lock (MaintenanceSync)
            maintenance = MaintenanceWorker;
        long deadline = Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);
        bool maintenanceStopped = WaitUntilCompleted(maintenance, deadline);
        return maintenanceStopped;
    }

    public string[] GetPrewarmedTileSheetSources()
    {
        // Kept as an empty provider for the image-cache constructor contract. Map tile-sheet
        // sources are no longer discovered by parsing maps on a worker thread.
        return Array.Empty<string>();
    }

    public void Snapshot(string reason)
    {
        Messages.Enqueue(new WorkerMessage(GetStatus().Replace("[MAP CACHE STATUS]", $"[MAP CACHE SNAPSHOT] reason={reason},", StringComparison.Ordinal), LogLevel.Info));
    }

    public string GetStatus()
    {
        return $"[MAP CACHE STATUS] enabled={Config.EnableCompiledMapCache}, files={Interlocked.Read(ref LastKnownFiles)}, disk={Interlocked.Read(ref LastKnownBytes) / 1024d / 1024d:F1}/{Config.CompiledMapCacheMaximumMegabytes} MB, hits={Interlocked.Read(ref Hits)}, misses={Interlocked.Read(ref Misses)}, stores={Interlocked.Read(ref Stores)}, storeFailures={Interlocked.Read(ref StoreFailures)}, corruptEntries={Interlocked.Read(ref CorruptEntries)}, hitTime={Interlocked.Read(ref HitMilliseconds)} ms, storeTime={Interlocked.Read(ref StoreMilliseconds)} ms, backgroundPreparation=configured={Config.EnableBackgroundMapPreparation}, effective=false, reason=retired-thread-affinity, prepState=retired, path={CacheDirectory}.";
    }

    public bool TryDequeueMessage(out WorkerMessage message)
    {
        return Messages.TryDequeue(out message);
    }

    private static bool TmxLoadPrefix(TMXFormat __instance, Stream stream, ref Map __result, out LoadState __state)
    {
        CompiledMapCache? cache = Instance;
        __state = default;
        if (cache is null || !cache.Config.EnableCompiledMapCache || stream is not FileStream sourceStream)
            return true;

        string sourcePath = sourceStream.Name;
        if (!Path.GetExtension(sourcePath).Equals(".tmx", StringComparison.OrdinalIgnoreCase))
            return true;

        FileStamp stamp;
        try
        {
            FileInfo source = new(sourcePath);
            source.Refresh();
            if (!source.Exists || source.Length < cache.Config.CompiledMapCacheMinimumSourceBytes)
                return true;
            stamp = new FileStamp(source.Length, source.LastWriteTimeUtc.Ticks);
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }

        string cachePath;
        try
        {
            cachePath = cache.GetCachePath(sourcePath, stamp);
        }
        catch (Exception ex)
        {
            cache.Messages.Enqueue(new WorkerMessage($"[MAP CACHE BYPASS] source={Path.GetFileName(sourcePath)}, keyError={ex.GetType().Name}.", LogLevel.Debug));
            return true;
        }
        if (!File.Exists(cachePath))
        {
            Interlocked.Increment(ref cache.Misses);
            __state = new LoadState(sourcePath, cachePath, stamp, ComputeStoredTileSize(__instance), Stopwatch.GetTimestamp());
            return true;
        }


        long started = Stopwatch.GetTimestamp();
        try
        {
            using FileStream cached = new(
                cachePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read | FileShare.Delete,
                64 * 1024,
                FileOptions.SequentialScan
            );
            Map map = FormatManager.Instance.BinaryFormat.Load(cached);
            RestoreTmxLayerContract(__instance, map);
            RecomputeMapDisplay(map);
            __result = map;
            Interlocked.Increment(ref cache.Hits);
            long elapsed = GetElapsedMilliseconds(started);
            Interlocked.Add(ref cache.HitMilliseconds, elapsed);
            if (elapsed >= cache.Config.NativePhaseWarningMilliseconds)
            {
                cache.Messages.Enqueue(new WorkerMessage(
                    $"[MAP CACHE SLOW] kind=hit, elapsed={elapsed} ms, source={sourcePath}.",
                    LogLevel.Info
                ));
            }
            cache.TouchOccasionally(cachePath);
            return false;
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref cache.CorruptEntries);
            cache.TryDelete(cachePath);
            cache.Messages.Enqueue(new WorkerMessage(
                $"[MAP CACHE RECOVERY] discarded unreadable entry for {Path.GetFileName(sourcePath)} ({ex.GetType().Name}); original TMX loading will continue.",
                LogLevel.Warn
            ));
            Interlocked.Increment(ref cache.Misses);
            __state = new LoadState(sourcePath, cachePath, stamp, ComputeStoredTileSize(__instance), Stopwatch.GetTimestamp());
            return true;
        }
    }

    private static void TmxLoadPostfix(Map __result, LoadState __state)
    {
        CompiledMapCache? cache = Instance;
        if (cache is null || __state.Started == 0 || __result is null)
            return;

        try
        {
            FileInfo source = new(__state.SourcePath);
            source.Refresh();
            if (!source.Exists || new FileStamp(source.Length, source.LastWriteTimeUtc.Ticks) != __state.Stamp)
                return;
        }
        catch (IOException)
        {
            return;
        }
        catch (UnauthorizedAccessException)
        {
            return;
        }

        cache.Store(__result, __state);
    }

    private void Store(Map map, LoadState state)
    {
        long started = Stopwatch.GetTimestamp();
        string temporaryPath = state.CachePath + "." + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture) + ".tmp";
        bool stored = false;
        try
        {
            lock (StoreSync)
            {
                if (File.Exists(state.CachePath))
                    return;

                Directory.CreateDirectory(CacheDirectory);
                using (FileStream output = new(
                    temporaryPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    64 * 1024,
                    FileOptions.SequentialScan | FileOptions.WriteThrough
                ))
                {
                    StoreWithTileContract(map, output, state.StoredTileSize);
                    output.Flush(flushToDisk: true);
                }

                File.Move(temporaryPath, state.CachePath);
                stored = true;
                Interlocked.Increment(ref Stores);
                Interlocked.Increment(ref LastKnownFiles);
                Interlocked.Add(ref LastKnownBytes, new FileInfo(state.CachePath).Length);
            }
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref StoreFailures);
            TryDelete(temporaryPath);
            if (Interlocked.Read(ref StoreFailures) <= 3)
            {
                Messages.Enqueue(new WorkerMessage(
                    $"[MAP CACHE STORE SKIP] source={Path.GetFileName(state.SourcePath)}, reason={ex.GetType().Name}: {ex.Message}",
                    LogLevel.Debug
                ));
            }
        }
        finally
        {
            long elapsed = GetElapsedMilliseconds(started);
            Interlocked.Add(ref StoreMilliseconds, elapsed);
            if (elapsed >= Config.NativePhaseWarningMilliseconds)
            {
                Messages.Enqueue(new WorkerMessage(
                    $"[MAP CACHE SLOW] kind=store, stored={stored}, elapsed={elapsed} ms, source={state.SourcePath}.",
                    LogLevel.Info
                ));
            }
        }
    }

    private void MaintainCache()
    {
        try
        {
            Directory.CreateDirectory(CacheDirectory);
            DirectoryInfo directory = new(CacheDirectory);
            DateTime staleTemporaryCutoff = DateTime.UtcNow.AddHours(-1);
            foreach (FileInfo temporary in directory.EnumerateFiles("*.tmp", SearchOption.TopDirectoryOnly))
            {
                if (temporary.LastWriteTimeUtc < staleTemporaryCutoff)
                    TryDelete(temporary.FullName);
            }

            FileInfo[] entries = directory
                .EnumerateFiles("*.tbin", SearchOption.TopDirectoryOnly)
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .ToArray();
            long maximumBytes = Config.CompiledMapCacheMaximumMegabytes * 1024L * 1024L;
            long retainedBytes = 0;
            long retainedFiles = 0;
            long removedBytes = 0;
            long removedFiles = 0;
            foreach (FileInfo entry in entries)
            {
                if (retainedBytes + entry.Length <= maximumBytes)
                {
                    retainedBytes += entry.Length;
                    retainedFiles++;
                    continue;
                }

                long length = entry.Length;
                TryDelete(entry.FullName);
                entry.Refresh();
                if (!entry.Exists)
                {
                    removedBytes += length;
                    removedFiles++;
                }
            }

            Interlocked.Exchange(ref LastKnownFiles, retainedFiles);
            Interlocked.Exchange(ref LastKnownBytes, retainedBytes);
            Messages.Enqueue(new WorkerMessage(
                $"[MAP CACHE MAINTENANCE] retained={retainedFiles} files ({retainedBytes / 1024d / 1024d:F1} MB), removed={removedFiles} files ({removedBytes / 1024d / 1024d:F1} MB), location={CacheDirectory}.",
                LogLevel.Info
            ));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Messages.Enqueue(new WorkerMessage($"[MAP CACHE MAINTENANCE ERROR] {ex.GetType().Name}: {ex.Message}", LogLevel.Warn));
        }
    }

    private static bool WaitUntilCompleted(Task? task, long deadline)
    {
        if (task is null || task.IsCompleted)
            return true;
        return SpinWait.SpinUntil(
            () => task.IsCompleted,
            TimeSpan.FromSeconds(Math.Max(0d, (deadline - Stopwatch.GetTimestamp()) / (double)Stopwatch.Frequency))
        );
    }

    private string GetCachePath(string sourcePath, FileStamp stamp)
    {
        string normalizedPath = Path.GetFullPath(sourcePath).Replace('\\', '/').ToUpperInvariant();
        string input = $"{CompatibilityFingerprint}|{normalizedPath}|{stamp.Length}|{stamp.LastWriteTicks}";
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
        return Path.Combine(CacheDirectory, hash + ".tbin");
    }

    private static void RestoreTmxLayerContract(TMXFormat format, Map map)
    {
        Size expected = format.FixedTileSizeMultiplied;
        if (expected.Width <= 0 || expected.Height <= 0)
        {
            int multiplierWidth = Math.Max(1, format.TileSizeMultiplier.Width);
            int multiplierHeight = Math.Max(1, format.TileSizeMultiplier.Height);
            expected = new Size(format.FixedTileSize.Width * multiplierWidth, format.FixedTileSize.Height * multiplierHeight);
        }
        if (expected.Width > 0 && expected.Height > 0)
            Layer.m_tileSize = expected;

        foreach (Layer layer in map.Layers)
            layer.SetupImageLayer();
    }

    private static void RecomputeMapDisplay(Map map)
    {
        MethodInfo? method = MapUpdateDisplaySizeMethod;
        if (method is not null)
        {
            try
            {
                method.Invoke(map, null);
            }
            catch (Exception ex)
            {
                Instance?.ReportDisplayRepairOnce(
                    $"[MAP CACHE DISPLAY REPAIR] skipped for {map.Id}: {ex.GetType().Name}: {ex.Message}"
                );
            }
        }

        // Low-frequency assertion: a cached map must clamp with the same tile size that
        // drawing uses. UpdateDisplaySize recomputes from the restored static, so any
        // mismatch here means the repair did not take effect.
        if (map.Layers.Count == 0)
            return;
        int contractWidth = 0;
        int contractHeight = 0;
        foreach (Layer layer in map.Layers)
        {
            contractWidth = Math.Max(contractWidth, layer.LayerSize.Width * Layer.m_tileSize.Width);
            contractHeight = Math.Max(contractHeight, layer.LayerSize.Height * Layer.m_tileSize.Height);
        }
        if (map.DisplayWidth != contractWidth || map.DisplayHeight != contractHeight)
        {
            Instance?.ReportDisplayRepairOnce(
                $"[MAP CACHE DISPLAY MISMATCH] id={map.Id}, display={map.DisplayWidth}x{map.DisplayHeight}, expected={contractWidth}x{contractHeight}."
            );
        }
    }

    private void ReportDisplayRepairOnce(string message)
    {
        if (Interlocked.Exchange(ref DisplayRepairNotice, 1) == 0)
            Messages.Enqueue(new WorkerMessage(message, LogLevel.Warn));
    }

    private static Size ComputeStoredTileSize(TMXFormat format)
    {
        Size stored = format.FixedTileSize;
        if (stored.Width > 0 && stored.Height > 0)
            return stored;

        Size multiplied = format.FixedTileSizeMultiplied;
        if (multiplied.Width > 0 && multiplied.Height > 0)
        {
            int width = Math.Max(1, format.TileSizeMultiplier.Width);
            int height = Math.Max(1, format.TileSizeMultiplier.Height);
            return new Size(multiplied.Width / width, multiplied.Height / height);
        }
        return new Size(16, 16); // SDV TMX maps declare 16px tiles; 16 x zoom(4) = 64.
    }

    private static void StoreWithTileContract(Map map, FileStream output, Size storedTileSize)
    {
        Size original = Layer.m_tileSize;
        try
        {
            // TbinFormat.Store writes Layer.TileSize (the process-wide static) verbatim,
            // while TbinFormat.Load multiplies the stored value by Layer.zoom. After a
            // native TMX load the static is 64 (16px TMX tile x 4 zoom), so storing at
            // that value bakes a 64px entry that reloads as 256 -> a 4x display-size bomb.
            // Normalize to the 16px stored form so reloads yield the correct 64px contract.
            if (storedTileSize.Width > 0 && storedTileSize.Height > 0)
                Layer.m_tileSize = storedTileSize;
            FormatManager.Instance.BinaryFormat.Store(map, output);
        }
        finally
        {
            Layer.m_tileSize = original;
        }
    }

    private void TryCleanupRetiredSchema(string cacheRoot)
    {
        try
        {
            string retiredDirectory = Path.Combine(cacheRoot, "CompiledMaps", RetiredCacheSchema);
            string leaf = Path.GetFileName(retiredDirectory);
            string? parent = Path.GetFileName(Path.GetDirectoryName(retiredDirectory));
            if (!string.Equals(leaf, RetiredCacheSchema, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(parent, "CompiledMaps", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            if (!Directory.Exists(retiredDirectory))
                return;

            Directory.Delete(retiredDirectory, recursive: true);
            Messages.Enqueue(new WorkerMessage(
                $"[MAP CACHE MIGRATION] retired cache schema '{RetiredCacheSchema}' removed; entries are rebuilt under '{CacheSchema}'.",
                LogLevel.Info
            ));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Messages.Enqueue(new WorkerMessage(
                $"[MAP CACHE MIGRATION SKIP] could not remove retired cache '{RetiredCacheSchema}': {ex.GetType().Name}: {ex.Message}",
                LogLevel.Warn
            ));
        }
    }

    private void TouchOccasionally(string path)
    {
        try
        {
            FileInfo file = new(path);
            if (file.LastWriteTimeUtc < DateTime.UtcNow.AddHours(-6))
                file.LastWriteTimeUtc = DateTime.UtcNow;
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static long GetElapsedMilliseconds(long started)
    {
        return (long)Math.Round((Stopwatch.GetTimestamp() - started) * 1000d / Stopwatch.Frequency);
    }

    private readonly record struct FileStamp(long Length, long LastWriteTicks);

    private readonly record struct LoadState(string SourcePath, string CachePath, FileStamp Stamp, Size StoredTileSize, long Started);
}
