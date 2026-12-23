using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using StardewModdingAPI;

namespace StardewLoadingOptimizer.Services;

internal sealed class BackgroundFilePrefetcher
{
    private readonly string ModsPath;
    private readonly string SavesPath;
    private readonly ModConfig Config;
    private readonly ManualResetEventSlim PauseGate = new(initialState: true);
    private readonly ConcurrentQueue<WorkerMessage> Messages = new();
    private readonly object Sync = new();
    private CancellationTokenSource Cancellation = new();
    private Task? Worker;
    private volatile string State = "idle";
    private volatile string PauseReason = "";
    private volatile string? PreferredSaveName;
    private long BytesRead;
    private int FilesRead;
    private int FilesPlanned;
    private long PauseVersion;

    public BackgroundFilePrefetcher(string modsPath, string savesPath, ModConfig config)
    {
        ModsPath = modsPath;
        SavesPath = savesPath;
        Config = config;
    }

    public void Start(int delaySeconds, bool restartIfCompleted = false)
    {
        if (!Config.EnableBackgroundFilePrefetch)
        {
            State = "disabled";
            return;
        }

        lock (Sync)
        {
            if (Worker is { IsCompleted: false })
                return;

            if (Worker is { IsCompletedSuccessfully: true } && !restartIfCompleted)
                return;

            Cancellation.Dispose();
            Cancellation = new CancellationTokenSource();
            PauseGate.Set();
            PauseReason = "";
            BytesRead = 0;
            FilesRead = 0;
            FilesPlanned = 0;
            PauseVersion = 0;
            State = delaySeconds > 0 ? "waiting" : "planning";
            Worker = Task.Run(() => Run(delaySeconds, Cancellation.Token), Cancellation.Token);
        }
    }

    public void Pause(string reason)
    {
        Interlocked.Increment(ref PauseVersion);
        PauseReason = reason;
        PauseGate.Reset();
        if (State is "reading" or "waiting")
            State = "paused";
    }

    public bool StopAndWait(TimeSpan timeout)
    {
        Task? worker;
        lock (Sync)
        {
            Cancellation.Cancel();
            PauseGate.Set();
            worker = Worker;
            State = "stop-requested";
            PauseReason = "prepare-to-uninstall";
        }
        bool stopped = worker is null || worker.IsCompleted || SpinWait.SpinUntil(() => worker.IsCompleted, timeout);
        State = stopped ? "stopped" : "stop-timeout";
        return stopped;
    }

    public void SetPreferredSave(string? saveName)
    {
        PreferredSaveName = string.IsNullOrWhiteSpace(saveName) ? null : saveName;
    }

    public void Resume(int afterSeconds)
    {
        if (Worker is null)
        {
            Start(afterSeconds);
            return;
        }

        if (Worker.IsCompleted)
            return;

        PauseReason = "";
        long expectedPauseVersion = Interlocked.Read(ref PauseVersion);
        if (afterSeconds <= 0)
        {
            PauseGate.Set();
            State = "reading";
            return;
        }

        State = "waiting";
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(afterSeconds), Cancellation.Token).ConfigureAwait(false);
                if (Interlocked.Read(ref PauseVersion) != expectedPauseVersion)
                    return;
                PauseGate.Set();
                State = "reading";
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    public bool TryDequeueMessage(out WorkerMessage message)
    {
        return Messages.TryDequeue(out message);
    }

    public string GetStatus()
    {
        double megabytes = Interlocked.Read(ref BytesRead) / 1024d / 1024d;
        string reason = string.IsNullOrEmpty(PauseReason) ? "" : $", reason={PauseReason}";
        return $"[PREFETCH STATUS] state={State}, preferredSave={PreferredSaveName ?? "none"}, files={FilesRead}/{FilesPlanned}, read={megabytes:F1} MB{reason}.";
    }

    private void Run(int delaySeconds, CancellationToken token)
    {
        try
        {
            if (delaySeconds > 0)
                WaitWithPause(TimeSpan.FromSeconds(delaySeconds), token);

            State = "planning";
            List<FileCandidate> plan = BuildPlan(token);
            FilesPlanned = plan.Count;
            long plannedBytes = plan.Sum(file => file.Length);
            Messages.Enqueue(new WorkerMessage(
                $"[PREFETCH PLAN] {plan.Count} files, {plannedBytes / 1024d / 1024d:F1} MB, preferredSave={PreferredSaveName ?? "none"}, limit={Config.PrefetchMaximumMegabytes} MB, rate={Config.PrefetchMegabytesPerSecond} MB/s.",
                LogLevel.Info
            ));

            State = "reading";
            byte[] buffer = ArrayPool<byte>.Shared.Rent(256 * 1024);
            try
            {
                foreach (FileCandidate file in plan)
                {
                    token.ThrowIfCancellationRequested();
                    PauseGate.Wait(token);
                    State = "reading";

                    try
                    {
                        using FileStream stream = new(
                            file.Path,
                            FileMode.Open,
                            FileAccess.Read,
                            FileShare.ReadWrite | FileShare.Delete,
                            buffer.Length,
                            FileOptions.SequentialScan
                        );

                        int read;
                        while (true)
                        {
                            Stopwatch chunkClock = Stopwatch.StartNew();
                            read = stream.Read(buffer, 0, buffer.Length);
                            if (read <= 0)
                                break;

                            token.ThrowIfCancellationRequested();
                            PauseGate.Wait(token);
                            Interlocked.Add(ref BytesRead, read);
                            ThrottleChunk(read, chunkClock, token);
                        }

                        Interlocked.Increment(ref FilesRead);
                    }
                    catch (IOException)
                    {
                        // A mod may replace a file while the title screen is open. Skip it and continue.
                    }
                    catch (UnauthorizedAccessException)
                    {
                        // Skip unreadable optional files without stopping the whole warmup.
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            State = "complete";
            Messages.Enqueue(new WorkerMessage(GetStatus().Replace("[PREFETCH STATUS]", "[PREFETCH COMPLETE]", StringComparison.Ordinal), LogLevel.Info));
        }
        catch (OperationCanceledException)
        {
            State = "cancelled";
        }
        catch (Exception ex)
        {
            State = "failed";
            Messages.Enqueue(new WorkerMessage($"[PREFETCH ERROR] {ex.GetType().Name}: {ex.Message}", LogLevel.Error));
        }
    }

    private List<FileCandidate> BuildPlan(CancellationToken token)
    {
        HashSet<string> extensions = new(
            Config.PrefetchExtensions.Select(NormalizeExtension),
            StringComparer.OrdinalIgnoreCase
        );
        HashSet<string> excludedDirectories = new(Config.ExcludedDirectoryNames, StringComparer.OrdinalIgnoreCase);
        List<FileCandidate> candidates = new();

        if (Config.PrefetchRecentSaveFiles && Config.RecentSaveCount > 0 && Directory.Exists(SavesPath))
        {
            string? preferredSave = PreferredSaveName;
            IEnumerable<DirectoryInfo> recentSaves = new DirectoryInfo(SavesPath)
                .EnumerateDirectories()
                .OrderByDescending(directory => preferredSave is not null && directory.Name.Equals(preferredSave, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(directory => directory.LastWriteTimeUtc)
                .Take(Config.RecentSaveCount);

            foreach (DirectoryInfo saveDirectory in recentSaves)
            {
                token.ThrowIfCancellationRequested();
                foreach (FileInfo file in SafeEnumerateFiles(saveDirectory.FullName))
                {
                    if (file.Name.EndsWith("_old", StringComparison.OrdinalIgnoreCase) || file.Extension.Equals(".xml", StringComparison.OrdinalIgnoreCase) || file.Extension.Length == 0)
                    {
                        int priority = preferredSave is not null && saveDirectory.Name.Equals(preferredSave, StringComparison.OrdinalIgnoreCase) ? -10 : 0;
                        candidates.Add(new FileCandidate(file.FullName, file.Length, priority));
                    }
                }
            }
        }

        foreach (FileInfo file in EnumerateModFiles(ModsPath, excludedDirectories, token))
        {
            string extension = file.Extension;
            if (!extensions.Contains(extension))
                continue;

            int priority = extension.ToLowerInvariant() switch
            {
                ".tmx" or ".tbin" => 10,
                ".json" => 20,
                ".png" => 30,
                _ => 40
            };
            candidates.Add(new FileCandidate(file.FullName, file.Length, priority));
        }

        long limit = Config.PrefetchMaximumMegabytes * 1024L * 1024L;
        long selectedBytes = 0;
        List<FileCandidate> selected = new();
        foreach (FileCandidate candidate in candidates
            .Where(candidate => candidate.Length > 0 && candidate.Length <= limit)
            .OrderBy(candidate => candidate.Priority)
            .ThenBy(candidate => candidate.Length)
            .ThenBy(candidate => candidate.Path, StringComparer.OrdinalIgnoreCase))
        {
            if (selectedBytes + candidate.Length > limit)
                continue;

            selected.Add(candidate);
            selectedBytes += candidate.Length;
        }

        return selected;
    }

    private static IEnumerable<FileInfo> EnumerateModFiles(string root, HashSet<string> excludedDirectories, CancellationToken token)
    {
        if (!Directory.Exists(root))
            yield break;

        Stack<DirectoryInfo> pending = new();
        pending.Push(new DirectoryInfo(root));
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            DirectoryInfo directory = pending.Pop();
            foreach (FileInfo file in SafeEnumerateFiles(directory.FullName))
                yield return file;

            foreach (DirectoryInfo child in SafeEnumerateDirectories(directory.FullName))
            {
                if (!excludedDirectories.Contains(child.Name))
                    pending.Push(child);
            }
        }
    }

    private static IEnumerable<FileInfo> SafeEnumerateFiles(string path)
    {
        try
        {
            return new DirectoryInfo(path).EnumerateFiles().ToArray();
        }
        catch (IOException)
        {
            return Array.Empty<FileInfo>();
        }
        catch (UnauthorizedAccessException)
        {
            return Array.Empty<FileInfo>();
        }
    }

    private static IEnumerable<DirectoryInfo> SafeEnumerateDirectories(string path)
    {
        try
        {
            return new DirectoryInfo(path).EnumerateDirectories().ToArray();
        }
        catch (IOException)
        {
            return Array.Empty<DirectoryInfo>();
        }
        catch (UnauthorizedAccessException)
        {
            return Array.Empty<DirectoryInfo>();
        }
    }

    private void ThrottleChunk(int bytesRead, Stopwatch clock, CancellationToken token)
    {
        double targetSeconds = bytesRead / (Config.PrefetchMegabytesPerSecond * 1024d * 1024d);
        double remainingSeconds = targetSeconds - clock.Elapsed.TotalSeconds;
        if (remainingSeconds <= 0)
            return;

        int delayMilliseconds = (int)Math.Min(250, Math.Ceiling(remainingSeconds * 1000));
        if (delayMilliseconds > 0)
            token.WaitHandle.WaitOne(delayMilliseconds);
    }

    private void WaitWithPause(TimeSpan delay, CancellationToken token)
    {
        TimeSpan remaining = delay;
        while (remaining > TimeSpan.Zero)
        {
            token.ThrowIfCancellationRequested();
            PauseGate.Wait(token);
            int slice = remaining > TimeSpan.FromMilliseconds(250) ? 250 : Math.Max(1, (int)remaining.TotalMilliseconds);
            Stopwatch activeClock = Stopwatch.StartNew();
            token.WaitHandle.WaitOne(slice);
            remaining -= activeClock.Elapsed;
        }
    }

    private static string NormalizeExtension(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
            return string.Empty;
        return extension.StartsWith(".", StringComparison.Ordinal) ? extension : "." + extension;
    }

    private readonly record struct FileCandidate(string Path, long Length, int Priority);
}
