using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Microsoft.Xna.Framework;
using SkiaSharp;
using StardewModdingAPI;

namespace StardewLoadingOptimizer.Services;

internal sealed class DecodedImageCache
{
    private static DecodedImageCache? Instance;
    private const string FrameworkRawTextureDataTypeName = "StardewModdingAPI.Framework.Content.RawTextureData";
    private static readonly object FrameworkRawTextureDataSync = new();
    private static ConstructorInfo? FrameworkRawTextureDataConstructor;
    private static string? FrameworkRawTextureDataResolutionError;
    private static bool FrameworkRawTextureDataResolved;

    private readonly ModConfig Config;
    private readonly string ModsPath;
    private readonly string ProfilePath;
    private readonly Func<string[]> MapTileSheetSourceProvider;
    private readonly MultiplayerSessionState Session;
    private readonly object Sync = new();
    private readonly object WarmupSync = new();
    private readonly Dictionary<string, CacheEntry> Entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> LeastRecentlyUsed = new();
    private readonly Dictionary<string, FileStamp> SeenOnce = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> SeenOrder = new();
    private readonly Dictionary<string, SlowDecode> SlowDecodes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<WorkerMessage> Messages = new();
    private readonly ConcurrentDictionary<string, byte> RuntimeRequestedPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, WarmupDecodeLease> WarmupInFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, WarmupTrace> WarmupTraces = new(StringComparer.OrdinalIgnoreCase);
    private Task? WarmupWorker;
    private readonly List<Task> ProfileWriters = [];
    private CancellationTokenSource? WarmupCancellation;
    private long CacheBytes;
    private long Hits;
    private long Misses;
    private long Inserts;
    private long Evictions;
    private long AdmissionSkips;
    private long SaveWindowFirstAdmissions;
    private long DecodeCount;
    private long DecodeMilliseconds;
    private long DecodeSourceBytes;
    private long SharedTextureHits;
    private long ClonedRawHits;
    private long WarmupCandidates;
    private long WarmupDecoded;
    private long WarmupInserted;
    private long WarmupAlreadyCached;
    private long WarmupBudgetSkips;
    private long WarmupFailures;
    private long WarmupMilliseconds;
    private long WarmupSourceBytes;
    private long WarmupDecodedBytes;
    private long WarmupStoredBytes;
    private long WarmupRuntimeBeforeDecode;
    private long WarmupRuntimeAfterDecode;
    private long WarmupRuntimeJoinHits;
    private long WarmupRuntimeJoinTimeouts;
    private long WarmupStampChanges;
    private string WarmupState = "idle";
    private bool PressureDisabled;
    private SaveLoadWindow? ActiveSaveLoadWindow;

    public DecodedImageCache(
        string modsPath,
        string modDataPath,
        ModConfig config,
        Func<string[]> mapTileSheetSourceProvider,
        MultiplayerSessionState session
    )
    {
        ModsPath = modsPath;
        ProfilePath = Path.Combine(modDataPath, "DecodedImages", "image-prewarm-v1.json");
        Config = config;
        MapTileSheetSourceProvider = mapTileSheetSourceProvider;
        Session = session;
    }

    public void Apply(Harmony harmony)
    {
        Instance = this;
        Type? managerType = AccessTools.TypeByName("StardewModdingAPI.Framework.ContentManagers.ModContentManager");
        System.Reflection.MethodInfo? original = managerType is null
            ? null
            : AccessTools.Method(managerType, "LoadRawImageData", [typeof(FileInfo), typeof(bool)]);
        if (original is null)
        {
            Messages.Enqueue(new WorkerMessage("[IMAGE CACHE] SMAPI LoadRawImageData was not found; decoded image cache is disabled.", LogLevel.Warn));
            return;
        }

        if (GetFrameworkRawTextureDataConstructor() is null)
        {
            Messages.Enqueue(new WorkerMessage(
                $"[IMAGE CACHE] SMAPI {FrameworkRawTextureDataTypeName} is unavailable; decoded image cache is disabled and native image loading remains active. reason={FrameworkRawTextureDataResolutionError}",
                LogLevel.Warn
            ));
            return;
        }

        harmony.Patch(
            original,
            prefix: new HarmonyMethod(AccessTools.Method(typeof(DecodedImageCache), nameof(LoadRawImageDataPrefix)))
            {
                priority = Priority.Normal
            },
            postfix: new HarmonyMethod(AccessTools.Method(typeof(DecodedImageCache), nameof(LoadRawImageDataPostfix)))
            {
                priority = Priority.Last
            }
        );
    }

    public void CheckMemoryPressure()
    {
        if (!Config.EnableDecodedImageCache)
            return;

        lock (Sync)
        {
            if (PressureDisabled)
                return;
        }

        long workingSet = Process.GetCurrentProcess().WorkingSet64;
        long ceiling = Config.DecodedImageCacheWorkingSetSoftLimitMegabytes * 1024L * 1024L;
        if (workingSet < ceiling)
            return;

        long released;
        lock (Sync)
        {
            released = CacheBytes;
            Entries.Clear();
            LeastRecentlyUsed.Clear();
            SeenOnce.Clear();
            SeenOrder.Clear();
            CacheBytes = 0;
            PressureDisabled = true;
        }

        Messages.Enqueue(new WorkerMessage(
            $"[IMAGE CACHE PRESSURE] released={released / 1024d / 1024d:F1} MB, workingSet={workingSet / 1024d / 1024d:F1} MB, disabledUntilTitle=true.",
            LogLevel.Warn
        ));
    }

    public void StartBackgroundWarmup(int delaySeconds)
    {
        if (!Config.EnableDecodedImageCache || !Config.EnableBackgroundImagePreparation)
            return;

        if (!Session.AllowSinglePlayerBackgroundPreparation)
        {
            StopBackgroundWarmup($"session-policy:{Session.EffectiveReason}");
            lock (WarmupSync)
                WarmupState = $"disabled:{Session.EffectiveReason}";
            return;
        }

        lock (WarmupSync)
        {
            if (WarmupWorker is { IsCompleted: false })
                return;

            WarmupCancellation?.Dispose();
            WarmupCancellation = new CancellationTokenSource();
            CancellationToken token = WarmupCancellation.Token;
            RuntimeRequestedPaths.Clear();
            WarmupInFlight.Clear();
            WarmupTraces.Clear();
            Interlocked.Exchange(ref WarmupCandidates, 0);
            Interlocked.Exchange(ref WarmupDecoded, 0);
            Interlocked.Exchange(ref WarmupInserted, 0);
            Interlocked.Exchange(ref WarmupAlreadyCached, 0);
            Interlocked.Exchange(ref WarmupBudgetSkips, 0);
            Interlocked.Exchange(ref WarmupFailures, 0);
            Interlocked.Exchange(ref WarmupMilliseconds, 0);
            Interlocked.Exchange(ref WarmupSourceBytes, 0);
            Interlocked.Exchange(ref WarmupDecodedBytes, 0);
            Interlocked.Exchange(ref WarmupStoredBytes, 0);
            Interlocked.Exchange(ref WarmupRuntimeBeforeDecode, 0);
            Interlocked.Exchange(ref WarmupRuntimeAfterDecode, 0);
            Interlocked.Exchange(ref WarmupRuntimeJoinHits, 0);
            Interlocked.Exchange(ref WarmupRuntimeJoinTimeouts, 0);
            Interlocked.Exchange(ref WarmupStampChanges, 0);
            WarmupState = delaySeconds > 0 ? "scheduled" : "running";
            WarmupWorker = Task.Run(() => WarmImages(delaySeconds, token), token);
        }
    }

    public bool StopBackgroundWarmup(string reason, TimeSpan? timeout = null)
    {
        Task? warmup;
        Task[] profileWriters;
        lock (WarmupSync)
        {
            WarmupCancellation?.Cancel();
            if (WarmupState is "scheduled" or "running")
                WarmupState = "cancel-requested";
            warmup = WarmupWorker;
            ProfileWriters.RemoveAll(task => task.IsCompleted);
            profileWriters = ProfileWriters.ToArray();
        }

        long deadline = Stopwatch.GetTimestamp() + (long)((timeout ?? TimeSpan.FromSeconds(15)).TotalSeconds * Stopwatch.Frequency);
        bool stopped = WaitUntilCompleted(warmup, deadline);
        foreach (Task writer in profileWriters)
            stopped &= WaitUntilCompleted(writer, deadline);

        Messages.Enqueue(new WorkerMessage(
            $"[IMAGE PREP STOP] reason={reason}, state={WarmupState}, stopped={stopped}, decoded={Interlocked.Read(ref WarmupDecoded)}, inserted={Interlocked.Read(ref WarmupInserted)}.",
            stopped ? LogLevel.Debug : LogLevel.Warn
        ));
        return stopped;
    }

    public bool StopAndWait(TimeSpan timeout)
    {
        bool stopped = StopBackgroundWarmup("prepare-to-uninstall", timeout);
        Clear("prepare-to-uninstall");
        return stopped;
    }

    public void Clear(string reason)
    {
        long released;
        lock (Sync)
        {
            released = CacheBytes;
            Entries.Clear();
            LeastRecentlyUsed.Clear();
            SeenOnce.Clear();
            SeenOrder.Clear();
            CacheBytes = 0;
            PressureDisabled = false;
        }

        if (released > 0)
        {
            Messages.Enqueue(new WorkerMessage(
                $"[IMAGE CACHE CLEAR] reason={reason}, released={released / 1024d / 1024d:F1} MB.",
                LogLevel.Info
            ));
        }
    }

    public void BeginSaveLoadWindow(string saveFile)
    {
        lock (Sync)
        {
            if (ActiveSaveLoadWindow is not null)
            {
                Messages.Enqueue(new WorkerMessage(
                    $"[IMAGE SAVE WINDOW ABANDONED] previous={ActiveSaveLoadWindow.SaveFile}, replacement={saveFile}, screen={ActiveSaveLoadWindow.ScreenId}.",
                    LogLevel.Warn
                ));
            }

            ActiveSaveLoadWindow = new SaveLoadWindow(
                saveFile,
                GetScreenId(),
                Stopwatch.GetTimestamp(),
                Hits,
                Interlocked.Read(ref Misses),
                Inserts,
                Evictions,
                AdmissionSkips,
                SaveWindowFirstAdmissions,
                Interlocked.Read(ref DecodeCount),
                Interlocked.Read(ref DecodeMilliseconds),
                Interlocked.Read(ref DecodeSourceBytes)
            );
        }
    }

    public void CompleteSaveLoadWindow()
    {
        SaveLoadWindow? window;
        long hits;
        long misses;
        long inserts;
        long evictions;
        long admissionSkips;
        long saveWindowFirstAdmissions;
        long decodeCount;
        long decodeMilliseconds;
        long decodeSourceBytes;
        string slowSources;
        ImageProfileEntry[] profileEntries;
        lock (Sync)
        {
            window = ActiveSaveLoadWindow;
            if (window is null)
                return;

            ActiveSaveLoadWindow = null;
            hits = Hits - window.Hits;
            misses = Interlocked.Read(ref Misses) - window.Misses;
            inserts = Inserts - window.Inserts;
            evictions = Evictions - window.Evictions;
            admissionSkips = AdmissionSkips - window.AdmissionSkips;
            saveWindowFirstAdmissions = SaveWindowFirstAdmissions - window.SaveWindowFirstAdmissions;
            decodeCount = Interlocked.Read(ref DecodeCount) - window.DecodeCount;
            decodeMilliseconds = Interlocked.Read(ref DecodeMilliseconds) - window.DecodeMilliseconds;
            decodeSourceBytes = Interlocked.Read(ref DecodeSourceBytes) - window.DecodeSourceBytes;
            slowSources = FormatSlowSources(window.SlowDecodes, 12);
            profileEntries = window.Paths
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .Select(path => window.DecodeProfiles.TryGetValue(path, out ImageDecodeProfile profile)
                    ? new ImageProfileEntry(path, profile.Count, profile.TotalMilliseconds, profile.MaxMilliseconds, profile.DecodedBytes)
                    : new ImageProfileEntry(path, 0, 0, 0, 0))
                .ToArray();
        }

        double elapsed = (Stopwatch.GetTimestamp() - window.Started) * 1000d / Stopwatch.Frequency;
        Messages.Enqueue(new WorkerMessage(
            $"[IMAGE SAVE WINDOW] save={window.SaveFile}, screen={window.ScreenId}, elapsed={elapsed:F1} ms, hits={hits}, misses={misses}, decodes={decodeCount}, decodeTime={decodeMilliseconds} ms, sourceBytes={decodeSourceBytes}, inserts={inserts}, saveWindowFirstAdmissions={saveWindowFirstAdmissions}, evictions={evictions}, admissionSkips={admissionSkips}, slowest={slowSources}.",
            LogLevel.Info
        ));
        QueueProfileWrite(profileEntries);
    }

    public void CancelSaveLoadWindow(string reason)
    {
        lock (Sync)
        {
            if (ActiveSaveLoadWindow is null)
                return;
            Messages.Enqueue(new WorkerMessage(
                $"[IMAGE SAVE WINDOW CANCEL] reason={reason}, save={ActiveSaveLoadWindow.SaveFile}, screen={ActiveSaveLoadWindow.ScreenId}.",
                LogLevel.Debug
            ));
            ActiveSaveLoadWindow = null;
        }
    }

    public void Snapshot(string reason)
    {
        Messages.Enqueue(new WorkerMessage(GetStatus().Replace("[IMAGE CACHE STATUS]", $"[IMAGE CACHE SNAPSHOT] reason={reason},", StringComparison.Ordinal), LogLevel.Info));
        string slowSources;
        lock (Sync)
        {
            slowSources = string.Join(
                ", ",
                SlowDecodes
                    .OrderByDescending(pair => pair.Value.MaxMilliseconds)
                    .Take(12)
                    .Select(pair => $"{GetDisplayPath(pair.Key)}:count={pair.Value.Count},total={pair.Value.TotalMilliseconds:F1}ms,max={pair.Value.MaxMilliseconds:F1}ms")
            );
            SlowDecodes.Clear();
        }
        if (!string.IsNullOrEmpty(slowSources))
            Messages.Enqueue(new WorkerMessage($"[IMAGE CACHE SLOW SOURCES] reason={reason}, sources={slowSources}.", LogLevel.Info));
    }

    public string GetStatus()
    {
        lock (Sync)
        {
            return $"[IMAGE CACHE STATUS] enabled={Config.EnableDecodedImageCache}, entries={Entries.Count}, memory={CacheBytes / 1024d / 1024d:F1}/{Config.DecodedImageCacheMaximumMegabytes} MB, hits={Hits}, sharedTextureHits={Interlocked.Read(ref SharedTextureHits)}, clonedRawHits={Interlocked.Read(ref ClonedRawHits)}, misses={Misses}, inserts={Inserts}, saveWindowFirstAdmissions={SaveWindowFirstAdmissions}, evictions={Evictions}, admissionSkips={AdmissionSkips}, firstDecodes={Interlocked.Read(ref DecodeCount)}, firstDecodeTime={Interlocked.Read(ref DecodeMilliseconds)} ms, firstDecodeSourceBytes={Interlocked.Read(ref DecodeSourceBytes)}, backgroundPreparation=configured={Config.EnableBackgroundImagePreparation}, effective={Session.AllowSinglePlayerBackgroundPreparation}, reason={Session.EffectiveReason}, prepState={WarmupState}, prepCandidates={Interlocked.Read(ref WarmupCandidates)}, prepDecoded={Interlocked.Read(ref WarmupDecoded)}, prepInserted={Interlocked.Read(ref WarmupInserted)}, prepAlreadyCached={Interlocked.Read(ref WarmupAlreadyCached)}, prepBudgetSkips={Interlocked.Read(ref WarmupBudgetSkips)}, prepFailures={Interlocked.Read(ref WarmupFailures)}, prepTime={Interlocked.Read(ref WarmupMilliseconds)} ms, prepSourceBytes={Interlocked.Read(ref WarmupSourceBytes)}, prepDecodedBytes={Interlocked.Read(ref WarmupDecodedBytes)}, prepStored={Interlocked.Read(ref WarmupStoredBytes) / 1024d / 1024d:F1}/{Config.BackgroundImagePreparationMaximumMegabytes} MB, prepInFlight={WarmupInFlight.Count}, runtimeBeforeDecode={Interlocked.Read(ref WarmupRuntimeBeforeDecode)}, runtimeAfterDecode={Interlocked.Read(ref WarmupRuntimeAfterDecode)}, runtimeJoinHits={Interlocked.Read(ref WarmupRuntimeJoinHits)}, runtimeJoinTimeouts={Interlocked.Read(ref WarmupRuntimeJoinTimeouts)}, stampChanges={Interlocked.Read(ref WarmupStampChanges)}, saveWindowActive={ActiveSaveLoadWindow is not null}, pressureDisabled={PressureDisabled}.";
        }
    }

    public bool TryDequeueMessage(out WorkerMessage message)
    {
        return Messages.TryDequeue(out message);
    }

    private static bool LoadRawImageDataPrefix(FileInfo file, bool forRawData, ref IRawTextureData __result, out LoadState __state)
    {
        DecodedImageCache? cache = Instance;
        if (cache is null || !cache.Config.EnableDecodedImageCache || cache.IsPressureDisabled())
        {
            __state = default;
            return true;
        }

        FileStamp stamp;
        try
        {
            file.Refresh();
            if (!file.Exists)
            {
                __state = default;
                return true;
            }
            stamp = new FileStamp(file.Length, file.LastWriteTimeUtc.Ticks);
        }
        catch (IOException)
        {
            __state = default;
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            __state = default;
            return true;
        }

        cache.RecordSaveWindowPath(file.FullName);
        if (cache.TryGet(file.FullName, stamp, forRawData, out IRawTextureData result))
        {
            __result = result;
            __state = default;
            return false;
        }

        if (cache.Session.AllowSinglePlayerBackgroundPreparation)
            cache.RuntimeRequestedPaths.TryAdd(file.FullName, 0);
        if (cache.Session.AllowSinglePlayerBackgroundPreparation
            && cache.TryJoinWarmup(file.FullName, stamp, forRawData, out result))
        {
            __result = result;
            __state = default;
            return false;
        }

        Interlocked.Increment(ref cache.Misses);
        __state = new LoadState(file.FullName, stamp, Stopwatch.GetTimestamp());
        return true;
    }

    private static void LoadRawImageDataPostfix(IRawTextureData __result, LoadState __state)
    {
        DecodedImageCache? cache = Instance;
        if (cache is null || __state.Started == 0 || __result is null)
            return;

        double elapsed = (Stopwatch.GetTimestamp() - __state.Started) * 1000d / Stopwatch.Frequency;
        Interlocked.Increment(ref cache.DecodeCount);
        Interlocked.Add(ref cache.DecodeMilliseconds, (long)Math.Round(elapsed));
        Interlocked.Add(ref cache.DecodeSourceBytes, __state.Stamp.Length);
        cache.RecordSaveWindowDecode(__state.Path, elapsed, __result.Data.LongLength * 4L);
        if (elapsed >= cache.Config.NativePhaseWarningMilliseconds)
            cache.RecordSlowDecode(__state.Path, elapsed);
        cache.TryStore(__state.Path, __state.Stamp, __result);
    }

    private bool TryGet(string path, FileStamp stamp, bool forRawData, out IRawTextureData result)
    {
        lock (Sync)
        {
            if (!Entries.TryGetValue(path, out CacheEntry? entry))
            {
                result = null!;
                return false;
            }

            if (entry.Stamp != stamp)
            {
                RemoveEntry(entry);
                result = null!;
                return false;
            }

            Color[] pixels;
            if (forRawData)
            {
                pixels = (Color[])entry.Pixels.Clone();
            }
            else
            {
                pixels = entry.Pixels;
            }

            if (!TryCreateFrameworkRawTextureData(entry.Width, entry.Height, pixels, out result))
            {
                result = null!;
                return false;
            }

            LeastRecentlyUsed.Remove(entry.Node);
            LeastRecentlyUsed.AddLast(entry.Node);
            Hits++;
            if (forRawData)
                Interlocked.Increment(ref ClonedRawHits);
            else
                Interlocked.Increment(ref SharedTextureHits);
            return true;
        }
    }

    private static ConstructorInfo? GetFrameworkRawTextureDataConstructor()
    {
        lock (FrameworkRawTextureDataSync)
        {
            if (FrameworkRawTextureDataResolved)
                return FrameworkRawTextureDataConstructor;

            FrameworkRawTextureDataResolved = true;
            try
            {
                Type? type = typeof(IRawTextureData).Assembly.GetType(FrameworkRawTextureDataTypeName, throwOnError: false);
                if (type is null)
                {
                    FrameworkRawTextureDataResolutionError = "type-not-found";
                    return null;
                }

                FrameworkRawTextureDataConstructor = type.GetConstructor(
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    binder: null,
                    types: [typeof(int), typeof(int), typeof(Color[])],
                    modifiers: null
                );
                if (FrameworkRawTextureDataConstructor is null)
                    FrameworkRawTextureDataResolutionError = "constructor-not-found(int,int,Color[])";
            }
            catch (Exception ex) when (ex is TypeLoadException or FileLoadException or MissingMethodException)
            {
                FrameworkRawTextureDataResolutionError = $"{ex.GetType().Name}:{ex.Message}";
                FrameworkRawTextureDataConstructor = null;
            }

            return FrameworkRawTextureDataConstructor;
        }
    }

    private static bool TryCreateFrameworkRawTextureData(int width, int height, Color[] data, out IRawTextureData result)
    {
        ConstructorInfo? constructor = GetFrameworkRawTextureDataConstructor();
        if (constructor is null)
        {
            result = null!;
            return false;
        }

        try
        {
            if (constructor.Invoke([width, height, data]) is IRawTextureData frameworkResult)
            {
                result = frameworkResult;
                return true;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or MemberAccessException or TargetInvocationException or InvalidCastException)
        {
            // A changed SMAPI contract must fall back to native image decoding.
        }

        result = null!;
        return false;
    }

    private void RecordSaveWindowPath(string path)
    {
        lock (Sync)
            ActiveSaveLoadWindow?.Paths.Add(path);
    }

    private bool TryJoinWarmup(string path, FileStamp stamp, bool forRawData, out IRawTextureData result)
    {
        result = null!;
        if (!WarmupInFlight.TryGetValue(path, out WarmupDecodeLease? lease) || lease.Stamp != stamp)
            return false;

        WarmupTrace trace = GetWarmupTrace(path);
        WarmupJoinDisposition disposition = lease.JoinRuntime();
        if (disposition == WarmupJoinDisposition.BeforeDecode)
        {
            if (Interlocked.Exchange(ref trace.RuntimeBeforeDecode, 1) == 0)
                Interlocked.Increment(ref WarmupRuntimeBeforeDecode);
            return false;
        }

        if (disposition == WarmupJoinDisposition.AfterDecodeStarted)
        {
            if (Interlocked.Exchange(ref trace.RuntimeAfterDecode, 1) == 0)
                Interlocked.Increment(ref WarmupRuntimeAfterDecode);
        }

        int waitMilliseconds = Config.BackgroundImageRuntimeJoinMilliseconds;
        if (waitMilliseconds <= 0 || !lease.Completion.Wait(waitMilliseconds))
        {
            Interlocked.Increment(ref WarmupRuntimeJoinTimeouts);
            Interlocked.Exchange(ref trace.JoinTimedOut, 1);
            return false;
        }

        if (!TryGet(path, stamp, forRawData, out result))
            return false;

        Interlocked.Increment(ref WarmupRuntimeJoinHits);
        Interlocked.Exchange(ref trace.JoinHit, 1);
        return true;
    }

    private void TryStore(string path, FileStamp stamp, IRawTextureData result)
    {
        long bytes = result.Data.LongLength * 4L;
        long maximumEntryBytes = Config.DecodedImageCacheMaximumEntryMegabytes * 1024L * 1024L;
        long maximumBytes = Config.DecodedImageCacheMaximumMegabytes * 1024L * 1024L;
        if (bytes <= 0 || bytes > maximumEntryBytes || bytes > maximumBytes)
            return;

        lock (Sync)
        {
            if (PressureDisabled)
                return;

            bool admitFirstUse = ActiveSaveLoadWindow is not null;
            if (!admitFirstUse && (!SeenOnce.TryGetValue(path, out FileStamp seenStamp) || seenStamp != stamp))
            {
                bool isNewPath = !SeenOnce.ContainsKey(path);
                SeenOnce[path] = stamp;
                if (isNewPath)
                    SeenOrder.Enqueue(path);
                AdmissionSkips++;
                while (SeenOnce.Count > 8192 && SeenOrder.Count > 0)
                    SeenOnce.Remove(SeenOrder.Dequeue());
                return;
            }

            if (admitFirstUse && !SeenOnce.ContainsKey(path))
                SaveWindowFirstAdmissions++;
            SeenOnce.Remove(path);

            Color[] ownedPixels = (Color[])result.Data.Clone();
            if (Entries.TryGetValue(path, out CacheEntry? existing))
                RemoveEntry(existing);

            while (CacheBytes + bytes > maximumBytes && LeastRecentlyUsed.First is not null)
            {
                string oldestPath = LeastRecentlyUsed.First.Value;
                RemoveEntry(Entries[oldestPath]);
                Evictions++;
            }

            LinkedListNode<string> node = LeastRecentlyUsed.AddLast(path);
            CacheEntry entry = new(path, stamp, result.Width, result.Height, ownedPixels, bytes, node);
            Entries[path] = entry;
            CacheBytes += bytes;
            Inserts++;
        }
    }

    private void WarmImages(int delaySeconds, CancellationToken token)
    {
        long started = Stopwatch.GetTimestamp();
        try
        {
            if (delaySeconds > 0 && token.WaitHandle.WaitOne(TimeSpan.FromSeconds(delaySeconds)))
                token.ThrowIfCancellationRequested();

            WarmupState = "running";
            ImageCandidate[] candidates = BuildWarmupCandidates(token);
            Interlocked.Exchange(ref WarmupCandidates, candidates.LongLength);
            string plan = candidates.Length == 0
                ? "none"
                : string.Join(
                    "|",
                    candidates.Take(8).Select(candidate =>
                        $"{GetDisplayPath(candidate.Path)}:expected={candidate.ExpectedMilliseconds:F1}ms,decoded={candidate.DecodedBytes / 1024d / 1024d:F1}MB")
                );
            Messages.Enqueue(new WorkerMessage(
                $"[IMAGE PREP PLAN] candidates={candidates.Length}, budget={Config.BackgroundImagePreparationMaximumMegabytes} MB, order=profile-measured-ms-then-decoded-bytes, top={plan}.",
                LogLevel.Info
            ));
            foreach (ImageCandidate candidate in candidates)
            {
                token.ThrowIfCancellationRequested();
                if (!TryGetFileStamp(candidate.Path, out FileStamp stamp))
                    continue;

                if (IsCached(candidate.Path, stamp))
                {
                    Interlocked.Increment(ref WarmupAlreadyCached);
                    Interlocked.Exchange(ref GetWarmupTrace(candidate.Path).AlreadyCached, 1);
                    continue;
                }
                if (RuntimeRequestedPaths.ContainsKey(candidate.Path))
                {
                    WarmupTrace trace = GetWarmupTrace(candidate.Path);
                    if (Interlocked.Exchange(ref trace.RuntimeBeforeDecode, 1) == 0)
                        Interlocked.Increment(ref WarmupRuntimeBeforeDecode);
                    continue;
                }

                long maximumEntryBytes = Config.DecodedImageCacheMaximumEntryMegabytes * 1024L * 1024L;
                long decodedBytes;
                try
                {
                    using FileStream probeStream = new(
                        candidate.Path,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.Read | FileShare.Delete,
                        64 * 1024,
                        FileOptions.SequentialScan
                    );
                    using SKCodec? codec = SKCodec.Create(probeStream);
                    if (codec is null)
                        throw new InvalidDataException("Skia couldn't inspect the PNG.");
                    decodedBytes = checked((long)codec.Info.Width * codec.Info.Height * 4L);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or OverflowException)
                {
                    RecordWarmupFailure(candidate.Path, ex);
                    continue;
                }

                if (decodedBytes <= 0 || decodedBytes > maximumEntryBytes || !HasWarmupCapacity(decodedBytes))
                {
                    Interlocked.Increment(ref WarmupBudgetSkips);
                    WarmupTrace trace = GetWarmupTrace(candidate.Path);
                    trace.DecodedBytes = decodedBytes;
                    Interlocked.Exchange(ref trace.BudgetSkipped, 1);
                    continue;
                }

                WarmupDecodeLease lease = new(stamp);
                if (!WarmupInFlight.TryAdd(candidate.Path, lease))
                    continue;

                WarmupTrace candidateTrace = GetWarmupTrace(candidate.Path);
                candidateTrace.DecodedBytes = decodedBytes;
                if (RuntimeRequestedPaths.ContainsKey(candidate.Path))
                {
                    lease.JoinRuntime();
                    if (Interlocked.Exchange(ref candidateTrace.RuntimeBeforeDecode, 1) == 0)
                        Interlocked.Increment(ref WarmupRuntimeBeforeDecode);
                    lease.Complete();
                    WarmupInFlight.TryRemove(candidate.Path, out _);
                    continue;
                }
                if (!lease.TryBeginDecode())
                {
                    if (Interlocked.Exchange(ref candidateTrace.RuntimeBeforeDecode, 1) == 0)
                        Interlocked.Increment(ref WarmupRuntimeBeforeDecode);
                    lease.Complete();
                    WarmupInFlight.TryRemove(candidate.Path, out _);
                    continue;
                }

                long decodeStarted = Stopwatch.GetTimestamp();
                Color[] pixels;
                int width;
                int height;
                try
                {
                    using FileStream imageStream = new(
                        candidate.Path,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.Read | FileShare.Delete,
                        64 * 1024,
                        FileOptions.SequentialScan
                    );
                    using SKBitmap bitmap = SKBitmap.Decode(imageStream)
                        ?? throw new InvalidDataException("Skia couldn't decode the PNG.");
                    SKPMColor[] premultiplied = SKPMColor.PreMultiply(bitmap.Pixels);
                    pixels = GC.AllocateUninitializedArray<Color>(premultiplied.Length);
                    for (int i = 0; i < pixels.Length; i++)
                    {
                        SKPMColor pixel = premultiplied[i];
                        pixels[i] = pixel.Alpha == 0
                            ? Color.Transparent
                            : new Color(pixel.Red, pixel.Green, pixel.Blue, pixel.Alpha);
                    }
                    width = bitmap.Width;
                    height = bitmap.Height;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or OutOfMemoryException)
                {
                    RecordWarmupFailure(candidate.Path, ex);
                    lease.Complete();
                    WarmupInFlight.TryRemove(candidate.Path, out _);
                    continue;
                }

                token.ThrowIfCancellationRequested();
                if (!TryGetFileStamp(candidate.Path, out FileStamp currentStamp) || currentStamp != stamp)
                {
                    Interlocked.Increment(ref WarmupStampChanges);
                    Interlocked.Exchange(ref candidateTrace.StampChanged, 1);
                    lease.Complete();
                    WarmupInFlight.TryRemove(candidate.Path, out _);
                    continue;
                }

                long elapsed = (long)Math.Round((Stopwatch.GetTimestamp() - decodeStarted) * 1000d / Stopwatch.Frequency);
                candidateTrace.DecodeMilliseconds = elapsed;
                Interlocked.Increment(ref WarmupDecoded);
                Interlocked.Add(ref WarmupMilliseconds, elapsed);
                Interlocked.Add(ref WarmupSourceBytes, stamp.Length);
                Interlocked.Add(ref WarmupDecodedBytes, decodedBytes);
                if (TryStorePrepared(candidate.Path, stamp, width, height, pixels, out bool inserted))
                {
                    if (inserted)
                    {
                        Interlocked.Increment(ref WarmupInserted);
                        Interlocked.Add(ref WarmupStoredBytes, decodedBytes);
                        Interlocked.Exchange(ref candidateTrace.Stored, 1);
                    }
                    else
                    {
                        Interlocked.Increment(ref WarmupAlreadyCached);
                        Interlocked.Exchange(ref candidateTrace.AlreadyCached, 1);
                    }
                }
                else
                {
                    Interlocked.Increment(ref WarmupBudgetSkips);
                    Interlocked.Exchange(ref candidateTrace.BudgetSkipped, 1);
                }
                lease.Complete();
                WarmupInFlight.TryRemove(candidate.Path, out _);
            }

            WarmupState = "completed";
        }
        catch (OperationCanceledException)
        {
            WarmupState = "cancelled";
        }
        catch (Exception ex)
        {
            WarmupState = "failed";
            Interlocked.Increment(ref WarmupFailures);
            Messages.Enqueue(new WorkerMessage($"[IMAGE PREP ERROR] {ex.GetType().Name}: {ex.Message}", LogLevel.Warn));
        }
        finally
        {
            foreach (WarmupDecodeLease lease in WarmupInFlight.Values)
                lease.Complete();
            WarmupInFlight.Clear();
            long wallMilliseconds = (long)Math.Round((Stopwatch.GetTimestamp() - started) * 1000d / Stopwatch.Frequency);
            Messages.Enqueue(new WorkerMessage(
                $"[IMAGE PREP COMPLETE] state={WarmupState}, candidates={Interlocked.Read(ref WarmupCandidates)}, decoded={Interlocked.Read(ref WarmupDecoded)}, inserted={Interlocked.Read(ref WarmupInserted)}, alreadyCached={Interlocked.Read(ref WarmupAlreadyCached)}, budgetSkips={Interlocked.Read(ref WarmupBudgetSkips)}, failures={Interlocked.Read(ref WarmupFailures)}, decodeTime={Interlocked.Read(ref WarmupMilliseconds)} ms, wall={wallMilliseconds} ms, sourceBytes={Interlocked.Read(ref WarmupSourceBytes)}, decodedBytes={Interlocked.Read(ref WarmupDecodedBytes)}, stored={Interlocked.Read(ref WarmupStoredBytes) / 1024d / 1024d:F1}/{Config.BackgroundImagePreparationMaximumMegabytes} MB.",
                WarmupState == "failed" ? LogLevel.Warn : LogLevel.Info
            ));
            Messages.Enqueue(new WorkerMessage(FormatWarmupOutcomes(), LogLevel.Info));
        }
    }

    private WarmupTrace GetWarmupTrace(string path)
    {
        return WarmupTraces.GetOrAdd(path, static _ => new WarmupTrace());
    }

    private string FormatWarmupOutcomes()
    {
        string top = string.Join(
            "|",
            WarmupTraces
                .OrderByDescending(pair => pair.Value.DecodeMilliseconds)
                .ThenByDescending(pair => pair.Value.DecodedBytes)
                .Take(12)
                .Select(pair => $"{GetDisplayPath(pair.Key)}:{pair.Value.GetFlags()},decode={pair.Value.DecodeMilliseconds}ms,decoded={pair.Value.DecodedBytes / 1024d / 1024d:F1}MB")
        );
        return $"[IMAGE PREP OUTCOMES] runtimeRequestedBeforeDecode={Interlocked.Read(ref WarmupRuntimeBeforeDecode)}, runtimeRequestedAfterDecode={Interlocked.Read(ref WarmupRuntimeAfterDecode)}, alreadyCached={Interlocked.Read(ref WarmupAlreadyCached)}, budget={Interlocked.Read(ref WarmupBudgetSkips)}, stampChanged={Interlocked.Read(ref WarmupStampChanges)}, stored={Interlocked.Read(ref WarmupInserted)}, runtimeJoinHits={Interlocked.Read(ref WarmupRuntimeJoinHits)}, runtimeJoinTimeouts={Interlocked.Read(ref WarmupRuntimeJoinTimeouts)}, top12={(string.IsNullOrEmpty(top) ? "none" : top)}.";
    }

    private ImageCandidate[] BuildWarmupCandidates(CancellationToken token)
    {
        Dictionary<string, ImageCandidate> candidates = new(StringComparer.OrdinalIgnoreCase);
        foreach (ImageProfileEntry profile in ReadProfileEntries())
        {
            if (!Path.GetExtension(profile.Path).Equals(".png", StringComparison.OrdinalIgnoreCase))
                continue;
            candidates[profile.Path] = new ImageCandidate(
                profile.Path,
                0,
                profile.TotalMilliseconds,
                profile.DecodedBytes > 0 ? profile.DecodedBytes : GetEstimatedDecodedBytes(profile.Path)
            );
        }

        HashSet<string> desiredFileNames = new(StringComparer.OrdinalIgnoreCase);
        foreach (string source in MapTileSheetSourceProvider())
        {
            token.ThrowIfCancellationRequested();
            string normalized = source.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
            string fileName = Path.GetFileName(normalized);
            if (string.IsNullOrWhiteSpace(fileName))
                continue;
            if (string.IsNullOrEmpty(Path.GetExtension(fileName)))
                fileName += ".png";
            desiredFileNames.Add(fileName);
            if (Path.IsPathRooted(normalized) && File.Exists(normalized))
                AddCandidate(candidates, Path.GetFullPath(normalized), 5);
        }

        if (desiredFileNames.Count > 0)
        {
            foreach (FileInfo file in SafeEnumeratePngFiles(ModsPath, token))
            {
                if (!desiredFileNames.Contains(file.Name))
                    continue;
                int priority = IsMapLikePath(file.FullName) ? 10 : 20;
                AddCandidate(candidates, file.FullName, priority);
            }
        }

        return candidates
            .Select(pair => pair.Value.DecodedBytes > 0
                ? pair.Value
                : pair.Value with { DecodedBytes = GetEstimatedDecodedBytes(pair.Value.Path) })
            .OrderBy(candidate => candidate.Priority)
            .ThenByDescending(candidate => candidate.ExpectedMilliseconds)
            .ThenByDescending(candidate => candidate.DecodedBytes)
            .ThenBy(candidate => candidate.Path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static void AddCandidate(Dictionary<string, ImageCandidate> candidates, string path, int priority)
    {
        if (!candidates.TryGetValue(path, out ImageCandidate current) || priority < current.Priority)
            candidates[path] = new ImageCandidate(path, priority, 0, 0);
    }

    private bool TryStorePrepared(string path, FileStamp stamp, int width, int height, Color[] pixels, out bool inserted)
    {
        inserted = false;
        long bytes = pixels.LongLength * 4L;
        long maximumBytes = Config.DecodedImageCacheMaximumMegabytes * 1024L * 1024L;
        lock (Sync)
        {
            if (PressureDisabled || CacheBytes + bytes > maximumBytes)
                return false;
            if (Entries.TryGetValue(path, out CacheEntry? existing))
            {
                if (existing.Stamp == stamp)
                    return true;
                RemoveEntry(existing);
            }

            LinkedListNode<string> node = LeastRecentlyUsed.AddLast(path);
            Entries[path] = new CacheEntry(path, stamp, width, height, pixels, bytes, node);
            CacheBytes += bytes;
            Inserts++;
            SeenOnce.Remove(path);
            inserted = true;
            return true;
        }
    }

    private bool IsCached(string path, FileStamp stamp)
    {
        lock (Sync)
            return Entries.TryGetValue(path, out CacheEntry? entry) && entry.Stamp == stamp;
    }

    private bool HasWarmupCapacity(long bytes)
    {
        long maximumBytes = Config.DecodedImageCacheMaximumMegabytes * 1024L * 1024L;
        long maximumWarmupBytes = Config.BackgroundImagePreparationMaximumMegabytes * 1024L * 1024L;
        lock (Sync)
            return !PressureDisabled
                && CacheBytes + bytes <= maximumBytes
                && Interlocked.Read(ref WarmupStoredBytes) + bytes <= maximumWarmupBytes;
    }

    private void RecordWarmupFailure(string path, Exception ex)
    {
        long failures = Interlocked.Increment(ref WarmupFailures);
        if (failures <= 5)
        {
            Messages.Enqueue(new WorkerMessage(
                $"[IMAGE PREP SKIP] source={GetDisplayPath(path)}, reason={ex.GetType().Name}: {ex.Message}",
                LogLevel.Debug
            ));
        }
    }

    private ImageProfileEntry[] ReadProfileEntries()
    {
        try
        {
            if (!File.Exists(ProfilePath))
                return Array.Empty<ImageProfileEntry>();
            ImageWarmProfile? profile = JsonSerializer.Deserialize<ImageWarmProfile>(File.ReadAllText(ProfilePath));
            if (profile is { Schema: "image-prewarm-v2", Entries: not null })
                return profile.Entries;
            if (profile is { Schema: "image-prewarm-v1", Paths: not null })
            {
                return profile.Paths
                    .Select(path => new ImageProfileEntry(path, 0, 0, 0, 0))
                    .ToArray();
            }
            return Array.Empty<ImageProfileEntry>();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Messages.Enqueue(new WorkerMessage($"[IMAGE PREP PROFILE SKIP] reason={ex.GetType().Name}: {ex.Message}", LogLevel.Debug));
            return Array.Empty<ImageProfileEntry>();
        }
    }

    private void QueueProfileWrite(ImageProfileEntry[] entries)
    {
        if (entries.Length == 0)
            return;

        ImageProfileEntry[] currentEntries = entries
            .Where(entry => Path.GetExtension(entry.Path).Equals(".png", StringComparison.OrdinalIgnoreCase))
            .GroupBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase)
            .Take(4096)
            .ToArray();
        if (currentEntries.Length == 0)
            return;

        lock (WarmupSync)
        {
            ProfileWriters.RemoveAll(task => task.IsCompleted);
            Task writer = Task.Run(() =>
            {
                string temporaryPath = ProfilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    Dictionary<string, ImageProfileEntry> previous = ReadProfileEntries()
                        .GroupBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
                    ImageProfileEntry[] stableEntries = currentEntries
                        .Select(entry => entry.DecodeCount == 0
                            && previous.TryGetValue(entry.Path, out ImageProfileEntry? old)
                            && old is not null
                            ? entry with
                            {
                                DecodeCount = old.DecodeCount,
                                TotalMilliseconds = old.TotalMilliseconds,
                                MaxMilliseconds = old.MaxMilliseconds,
                                DecodedBytes = entry.DecodedBytes > 0 ? entry.DecodedBytes : old.DecodedBytes
                            }
                            : entry)
                        .ToArray();
                    Directory.CreateDirectory(Path.GetDirectoryName(ProfilePath)!);
                    string json = JsonSerializer.Serialize(
                        new ImageWarmProfile("image-prewarm-v2", DateTime.UtcNow, null, stableEntries),
                        new JsonSerializerOptions { WriteIndented = true }
                    );
                    File.WriteAllText(temporaryPath, json);
                    File.Move(temporaryPath, ProfilePath, overwrite: true);
                    Messages.Enqueue(new WorkerMessage(
                        $"[IMAGE PREP PROFILE SAVED] schema=image-prewarm-v2, paths={stableEntries.Length}, measured={stableEntries.Count(entry => entry.DecodeCount > 0)}, file={ProfilePath}.",
                        LogLevel.Info
                    ));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    TryDelete(temporaryPath);
                    Messages.Enqueue(new WorkerMessage($"[IMAGE PREP PROFILE ERROR] {ex.GetType().Name}: {ex.Message}", LogLevel.Warn));
                }
            });
            ProfileWriters.Add(writer);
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

    private IEnumerable<FileInfo> SafeEnumeratePngFiles(string root, CancellationToken token)
    {
        if (!Directory.Exists(root))
            yield break;

        HashSet<string> excluded = new(Config.ExcludedDirectoryNames, StringComparer.OrdinalIgnoreCase);
        Stack<DirectoryInfo> pending = new();
        pending.Push(new DirectoryInfo(root));
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            DirectoryInfo directory = pending.Pop();
            FileInfo[] files;
            DirectoryInfo[] directories;
            try
            {
                files = directory.EnumerateFiles("*.png", SearchOption.TopDirectoryOnly).ToArray();
                directories = directory.EnumerateDirectories().ToArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (FileInfo file in files)
                yield return file;
            foreach (DirectoryInfo child in directories)
            {
                if (!excluded.Contains(child.Name))
                    pending.Push(child);
            }
        }
    }

    private static bool TryGetFileStamp(string path, out FileStamp stamp)
    {
        try
        {
            FileInfo file = new(path);
            file.Refresh();
            if (!file.Exists)
            {
                stamp = default;
                return false;
            }
            stamp = new FileStamp(file.Length, file.LastWriteTimeUtc.Ticks);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            stamp = default;
            return false;
        }
    }

    private static bool IsMapLikePath(string path)
    {
        string normalized = path.Replace('/', '\\');
        return normalized.Contains("\\Map\\", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("\\Maps\\", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("\\TileSheet\\", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("\\TileSheets\\", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("\\Location\\", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("\\Locations\\", StringComparison.OrdinalIgnoreCase);
    }

    private static long GetSafeLength(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return long.MaxValue;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void RemoveEntry(CacheEntry entry)
    {
        Entries.Remove(entry.Path);
        LeastRecentlyUsed.Remove(entry.Node);
        CacheBytes -= entry.Bytes;
    }

    private bool IsPressureDisabled()
    {
        lock (Sync)
            return PressureDisabled;
    }

    private void RecordSlowDecode(string path, double milliseconds)
    {
        lock (Sync)
        {
            RecordSlowDecode(SlowDecodes, path, milliseconds, 20);
            if (ActiveSaveLoadWindow is not null)
                RecordSlowDecode(ActiveSaveLoadWindow.SlowDecodes, path, milliseconds, 20);
        }
    }

    private void RecordSaveWindowDecode(string path, double milliseconds, long decodedBytes)
    {
        lock (Sync)
        {
            if (ActiveSaveLoadWindow is null)
                return;
            if (ActiveSaveLoadWindow.DecodeProfiles.TryGetValue(path, out ImageDecodeProfile current))
                ActiveSaveLoadWindow.DecodeProfiles[path] = current.Add(milliseconds, decodedBytes);
            else
                ActiveSaveLoadWindow.DecodeProfiles[path] = new ImageDecodeProfile(1, milliseconds, milliseconds, decodedBytes);
        }
    }

    private static long GetEstimatedDecodedBytes(string path)
    {
        try
        {
            Span<byte> header = stackalloc byte[24];
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 24, FileOptions.SequentialScan);
            int offset = 0;
            while (offset < header.Length)
            {
                int read = stream.Read(header[offset..]);
                if (read == 0)
                    return 0;
                offset += read;
            }
            if (!header[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
                return 0;
            int width = (header[16] << 24) | (header[17] << 16) | (header[18] << 8) | header[19];
            int height = (header[20] << 24) | (header[21] << 16) | (header[22] << 8) | header[23];
            return width > 0 && height > 0 ? checked((long)width * height * 4L) : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException)
        {
            return 0;
        }
    }

    private static void RecordSlowDecode(Dictionary<string, SlowDecode> decodes, string path, double milliseconds, int maximum)
    {
        if (decodes.TryGetValue(path, out SlowDecode current))
        {
            decodes[path] = current.Add(milliseconds);
            return;
        }

        if (decodes.Count >= maximum)
        {
            KeyValuePair<string, SlowDecode> fastest = decodes.MinBy(pair => pair.Value.MaxMilliseconds);
            if (fastest.Value.MaxMilliseconds >= milliseconds)
                return;
            decodes.Remove(fastest.Key);
        }
        decodes[path] = new SlowDecode(1, milliseconds, milliseconds);
    }

    private static string FormatSlowSources(Dictionary<string, SlowDecode> decodes, int maximum)
    {
        if (decodes.Count == 0)
            return "none";
        return string.Join(
            "|",
            decodes
                .OrderByDescending(pair => pair.Value.MaxMilliseconds)
                .Take(maximum)
                .Select(pair => $"{GetDisplayPath(pair.Key)}:count={pair.Value.Count},total={pair.Value.TotalMilliseconds:F1}ms,max={pair.Value.MaxMilliseconds:F1}ms")
        );
    }

    private static int GetScreenId()
    {
        try
        {
            return Context.ScreenId;
        }
        catch
        {
            return -1;
        }
    }

    private static string GetDisplayPath(string path)
    {
        string[] segments = path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Join("/", segments.TakeLast(Math.Min(3, segments.Length)));
    }

    private sealed record CacheEntry(
        string Path,
        FileStamp Stamp,
        int Width,
        int Height,
        Color[] Pixels,
        long Bytes,
        LinkedListNode<string> Node
    );

    private readonly record struct FileStamp(long Length, long LastWriteTicks);

    private readonly record struct LoadState(string Path, FileStamp Stamp, long Started);

    private readonly record struct ImageCandidate(string Path, int Priority, double ExpectedMilliseconds, long DecodedBytes);

    private enum WarmupJoinDisposition
    {
        BeforeDecode,
        AfterDecodeStarted,
        Completed
    }

    private sealed class WarmupDecodeLease
    {
        // 0 = offered, 1 = background decode owns it, 2 = runtime claimed before decode, 3 = complete.
        private int State;

        public WarmupDecodeLease(FileStamp stamp)
        {
            Stamp = stamp;
        }

        public FileStamp Stamp { get; }

        public ManualResetEventSlim Completion { get; } = new(initialState: false, spinCount: 0);

        public bool TryBeginDecode()
        {
            return Interlocked.CompareExchange(ref State, 1, 0) == 0;
        }

        public WarmupJoinDisposition JoinRuntime()
        {
            while (true)
            {
                int state = Volatile.Read(ref State);
                if (state == 0)
                {
                    if (Interlocked.CompareExchange(ref State, 2, 0) == 0)
                        return WarmupJoinDisposition.BeforeDecode;
                    continue;
                }
                if (state == 1)
                    return WarmupJoinDisposition.AfterDecodeStarted;
                return state == 2 ? WarmupJoinDisposition.BeforeDecode : WarmupJoinDisposition.Completed;
            }
        }

        public void Complete()
        {
            Interlocked.Exchange(ref State, 3);
            Completion.Set();
        }
    }

    private sealed class WarmupTrace
    {
        public long DecodedBytes;
        public long DecodeMilliseconds;
        public int RuntimeBeforeDecode;
        public int RuntimeAfterDecode;
        public int AlreadyCached;
        public int BudgetSkipped;
        public int StampChanged;
        public int Stored;
        public int JoinHit;
        public int JoinTimedOut;

        public string GetFlags()
        {
            List<string> flags = new();
            if (RuntimeBeforeDecode != 0) flags.Add("runtime-before");
            if (RuntimeAfterDecode != 0) flags.Add("runtime-after");
            if (AlreadyCached != 0) flags.Add("already-cached");
            if (BudgetSkipped != 0) flags.Add("budget");
            if (StampChanged != 0) flags.Add("stamp-changed");
            if (Stored != 0) flags.Add("stored");
            if (JoinHit != 0) flags.Add("join-hit");
            if (JoinTimedOut != 0) flags.Add("join-timeout");
            return flags.Count == 0 ? "none" : string.Join('+', flags);
        }
    }

    private sealed record ImageWarmProfile(string Schema, DateTime CreatedUtc, string[]? Paths, ImageProfileEntry[]? Entries);

    private sealed record ImageProfileEntry(
        string Path,
        long DecodeCount,
        double TotalMilliseconds,
        double MaxMilliseconds,
        long DecodedBytes
    );

    private readonly record struct ImageDecodeProfile(
        long Count,
        double TotalMilliseconds,
        double MaxMilliseconds,
        long DecodedBytes
    )
    {
        public ImageDecodeProfile Add(double milliseconds, long decodedBytes)
        {
            return new ImageDecodeProfile(
                Count + 1,
                TotalMilliseconds + milliseconds,
                Math.Max(MaxMilliseconds, milliseconds),
                Math.Max(DecodedBytes, decodedBytes)
            );
        }
    }

    private sealed record SaveLoadWindow(
        string SaveFile,
        int ScreenId,
        long Started,
        long Hits,
        long Misses,
        long Inserts,
        long Evictions,
        long AdmissionSkips,
        long SaveWindowFirstAdmissions,
        long DecodeCount,
        long DecodeMilliseconds,
        long DecodeSourceBytes
    )
    {
        public Dictionary<string, SlowDecode> SlowDecodes { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> Paths { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, ImageDecodeProfile> DecodeProfiles { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly record struct SlowDecode(long Count, double TotalMilliseconds, double MaxMilliseconds)
    {
        public SlowDecode Add(double milliseconds)
        {
            return new SlowDecode(Count + 1, TotalMilliseconds + milliseconds, Math.Max(MaxMilliseconds, milliseconds));
        }
    }
}
