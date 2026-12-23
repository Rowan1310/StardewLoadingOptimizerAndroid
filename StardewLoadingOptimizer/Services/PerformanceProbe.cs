using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using StardewModdingAPI;
using StardewModdingAPI.Enums;
using StardewModdingAPI.Utilities;
using StardewValley;

namespace StardewLoadingOptimizer.Services;

internal sealed class PerformanceProbe
{
    private readonly IMonitor Monitor;
    private readonly ModConfig Config;
    private readonly PerScreen<ProbeState> States = new(() => new ProbeState());
    private readonly ConcurrentDictionary<string, AssetRequestState> PendingAssets = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, TimingAggregate> AssetTimings = new(StringComparer.OrdinalIgnoreCase);

    public PerformanceProbe(IMonitor monitor, ModConfig config)
    {
        Monitor = monitor;
        Config = config;
    }

    public void OnGameLaunched()
    {
        long now = Stopwatch.GetTimestamp();
        ProbeState state = States.Value;
        state.LastTickEnded = now;
        state.StageStarted = now;
    }

    public void OnNativeSaveLoadStarted(string saveFile)
    {
        ProbeState state = States.Value;
        long now = Stopwatch.GetTimestamp();
        state.SaveLoadStarted = now;
        state.StageStarted = now;
        state.CurrentStage = LoadStage.None;
        state.SaveFile = saveFile;
        Monitor.Log($"[SAVE LOAD START] file={saveFile}, screen={Context.ScreenId}.", LogLevel.Info);
    }

    public void OnLoadStageChanged(LoadStage oldStage, LoadStage newStage)
    {
        ProbeState state = States.Value;
        long now = Stopwatch.GetTimestamp();
        if (state.StageStarted != 0)
        {
            double previousStageMilliseconds = GetElapsedMilliseconds(state.StageStarted, now);
            Monitor.Log(
                $"[LOAD STAGE] {oldStage} -> {newStage}; previousStage={previousStageMilliseconds:F1} ms, save={state.SaveFile ?? "unknown"}, screen={Context.ScreenId}.",
                previousStageMilliseconds >= Config.NativePhaseWarningMilliseconds ? LogLevel.Info : LogLevel.Debug
            );
        }

        if (oldStage == LoadStage.None && newStage != LoadStage.None && state.SaveLoadStarted == 0)
            state.SaveLoadStarted = now;

        state.CurrentStage = newStage;
        state.StageStarted = now;
    }

    public void OnSaveLoaded()
    {
        ProbeState state = States.Value;
        if (state.SaveLoadStarted != 0)
        {
            double elapsedMilliseconds = GetElapsedMilliseconds(state.SaveLoadStarted, Stopwatch.GetTimestamp());
            Monitor.Log($"[SAVE LOAD TOTAL] {elapsedMilliseconds:F1} ms from SaveGame.Load through SaveLoaded, save={state.SaveFile ?? "unknown"}, screen={Context.ScreenId}.", LogLevel.Info);
        }

        LogAssetSummary("save-loaded");
    }

    public void OnSaving()
    {
        ProbeState state = States.Value;
        state.SaveWriteStarted = Stopwatch.GetTimestamp();
        Monitor.Log($"[SAVE WRITE START] location={GetLocationName()}, screen={Context.ScreenId}.", LogLevel.Info);
    }

    public void OnSaved()
    {
        ProbeState state = States.Value;
        if (state.SaveWriteStarted == 0)
        {
            Monitor.Log($"[SAVE WRITE TOTAL] start-missing, location={GetLocationName()}, screen={Context.ScreenId}.", LogLevel.Debug);
            return;
        }

        double elapsedMilliseconds = GetElapsedMilliseconds(state.SaveWriteStarted, Stopwatch.GetTimestamp());
        state.SaveWriteStarted = 0;
        Monitor.Log(
            $"[SAVE WRITE TOTAL] {elapsedMilliseconds:F1} ms from SMAPI Saving through Saved, location={GetLocationName()}, screen={Context.ScreenId}.",
            LogLevel.Info
        );
    }

    public void OnReturnedToTitle()
    {
        ProbeState state = States.Value;
        state.SaveLoadStarted = 0;
        state.SaveWriteStarted = 0;
        state.SaveFile = null;
        state.CurrentStage = LoadStage.None;
        RemovePendingAssetsForScreen(Context.ScreenId);
    }

    public void OnUpdateTicking()
    {
        ProbeState state = States.Value;
        long now = Stopwatch.GetTimestamp();
        if (state.LastTickEnded != 0)
        {
            double gapMilliseconds = GetElapsedMilliseconds(state.LastTickEnded, now);
            if (gapMilliseconds >= Config.SlowTickWarningMilliseconds)
            {
                Monitor.Log(
                    $"[STALL BETWEEN TICKS] {gapMilliseconds:F1} ms, stage={state.CurrentStage}, location={GetLocationName()}, screen={Context.ScreenId}.",
                    LogLevel.Warn
                );
            }
        }

        state.TickStarted = now;
    }

    public void OnWarped(string? oldLocation, string? newLocation)
    {
        Monitor.Log(
            $"[WARP EVENT] {oldLocation ?? "?"}->{newLocation ?? "?"}, screen={Context.ScreenId}; this SMAPI event is raised after the native warp commit.",
            LogLevel.Debug
        );
    }

    public void OnUpdateTicked()
    {
        ProbeState state = States.Value;
        long now = Stopwatch.GetTimestamp();
        if (state.TickStarted != 0)
        {
            double elapsedMilliseconds = GetElapsedMilliseconds(state.TickStarted, now);
            if (elapsedMilliseconds >= Config.SlowTickWarningMilliseconds)
            {
                using Process process = Process.GetCurrentProcess();
                Monitor.Log(
                    $"[SLOW UPDATE] {elapsedMilliseconds:F1} ms, stage={state.CurrentStage}, location={GetLocationName()}, managed={GC.GetTotalMemory(false) / 1024d / 1024d:F1} MB, workingSet={process.WorkingSet64 / 1024d / 1024d:F1} MB, screen={Context.ScreenId}.",
                    LogLevel.Warn
                );
            }
        }

        state.LastTickEnded = now;
    }

    public void OnAssetRequested(IAssetName name, Type dataType)
    {
        int screenId = Context.ScreenId;
        string assetName = name.Name;
        string key = GetAssetKey(screenId, assetName);
        PendingAssets[key] = new AssetRequestState(Stopwatch.GetTimestamp(), dataType.Name, screenId, assetName);
    }

    public void OnAssetReady(IAssetName name)
    {
        int screenId = Context.ScreenId;
        string assetName = name.Name;
        string key = GetAssetKey(screenId, assetName);
        if (!PendingAssets.TryRemove(key, out AssetRequestState request))
        {
            KeyValuePair<string, AssetRequestState>? fallback = PendingAssets
                .Where(pair => pair.Value.AssetName.Equals(assetName, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(pair => pair.Value.Started)
                .Cast<KeyValuePair<string, AssetRequestState>?>()
                .FirstOrDefault();
            if (!fallback.HasValue || !PendingAssets.TryRemove(fallback.Value.Key, out request))
                return;
        }

        double elapsedMilliseconds = GetElapsedMilliseconds(request.Started, Stopwatch.GetTimestamp());
        if (elapsedMilliseconds > Config.AssetRequestMaximumCorrelationSeconds * 1000d)
        {
            Monitor.Log(
                $"[ASSET PROBE UNPAIRED] discarded stale request/ready pair after {elapsedMilliseconds:F1} ms, asset={assetName}, requestedScreen={request.ScreenId}, readyScreen={screenId}.",
                LogLevel.Debug
            );
            return;
        }
        AssetTimings.GetOrAdd(assetName, _ => new TimingAggregate()).Add(elapsedMilliseconds);
        if (elapsedMilliseconds >= Config.SlowAssetWarningMilliseconds)
        {
            Monitor.Log(
                $"[SLOW ASSET] {elapsedMilliseconds:F1} ms, asset={assetName}, type={request.DataType}, requestedScreen={request.ScreenId}, readyScreen={screenId}, location={GetLocationName()}.",
                LogLevel.Warn
            );
        }
    }

    public void OnAssetsInvalidated(IReadOnlySet<IAssetName> names)
    {
        string[] ordered = names.Select(name => name.Name).OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
        string listed = Config.InvalidatedAssetNamesLimit <= 0
            ? "(names disabled)"
            : string.Join(", ", ordered.Take(Config.InvalidatedAssetNamesLimit));
        if (ordered.Length > Config.InvalidatedAssetNamesLimit && Config.InvalidatedAssetNamesLimit > 0)
            listed += $", ... +{ordered.Length - Config.InvalidatedAssetNamesLimit}";

        Monitor.Log(
            $"[ASSETS INVALIDATED] count={ordered.Length}, screen={Context.ScreenId}, location={GetLocationName()}, names={listed}.",
            ordered.Length > 0 ? LogLevel.Info : LogLevel.Debug
        );
    }

    public void OnOneSecondUpdate()
    {
        long cutoff = Stopwatch.GetTimestamp() - Stopwatch.Frequency * 120L;
        int removed = 0;
        foreach (KeyValuePair<string, AssetRequestState> pair in PendingAssets)
        {
            if (pair.Value.Started < cutoff && PendingAssets.TryRemove(pair.Key, out _))
                removed++;
        }
        if (removed > 0)
            Monitor.Log($"[ASSET PROBE] discarded {removed} request-only entries older than 120 seconds.", LogLevel.Debug);
    }

    public void LogAssetSummary(string reason)
    {
        var samples = AssetTimings
            .Select(pair => new { Name = pair.Key, Snapshot = pair.Value.TakeSnapshot() })
            .Where(item => item.Snapshot.Count > 0)
            .OrderByDescending(item => item.Snapshot.MaxMilliseconds)
            .ToArray();
        if (samples.Length == 0)
            return;

        long count = samples.Sum(item => item.Snapshot.Count);
        double total = samples.Sum(item => item.Snapshot.TotalMilliseconds);
        string slowest = string.Join(", ", samples.Take(8).Select(item => $"{item.Name}={item.Snapshot.MaxMilliseconds:F1}ms"));
        Monitor.Log($"[ASSET SUMMARY] reason={reason}, readyCount={count}, totalObserved={total:F1} ms, slowest={slowest}.", LogLevel.Info);
    }

    public void LogProcessSnapshot(string reason)
    {
        using Process process = Process.GetCurrentProcess();
        ThreadPool.GetAvailableThreads(out int availableWorkers, out int availableIo);
        ThreadPool.GetMaxThreads(out int maximumWorkers, out int maximumIo);
        Monitor.Log(
            $"[PROCESS SNAPSHOT] reason={reason}, managed={GC.GetTotalMemory(false) / 1024d / 1024d:F1} MB, workingSet={process.WorkingSet64 / 1024d / 1024d:F1} MB, private={process.PrivateMemorySize64 / 1024d / 1024d:F1} MB, gc={GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}, threadPoolWorkers={maximumWorkers - availableWorkers}/{maximumWorkers}, threadPoolIo={maximumIo - availableIo}/{maximumIo}, currentScreen={Context.ScreenId}.",
            LogLevel.Info
        );
    }

    private void RemovePendingAssetsForScreen(int screenId)
    {
        string prefix = screenId + "|";
        foreach (string key in PendingAssets.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)))
            PendingAssets.TryRemove(key, out _);
    }

    private static string GetAssetKey(int screenId, string assetName)
    {
        return screenId + "|" + assetName;
    }

    private static string GetLocationName()
    {
        return Context.IsWorldReady ? Game1.currentLocation?.NameOrUniqueName ?? "unknown" : "not-ready";
    }

    private static double GetElapsedMilliseconds(long start, long end)
    {
        return (end - start) * 1000d / Stopwatch.Frequency;
    }

    private sealed class ProbeState
    {
        public long TickStarted;
        public long LastTickEnded;
        public long StageStarted;
        public long SaveLoadStarted;
        public long SaveWriteStarted;
        public LoadStage CurrentStage = LoadStage.None;
        public string? SaveFile;
    }

    private readonly record struct AssetRequestState(long Started, string DataType, int ScreenId, string AssetName);

    private sealed class TimingAggregate
    {
        private readonly object Sync = new();
        private long Count;
        private double TotalMilliseconds;
        private double MaxMilliseconds;

        public void Add(double milliseconds)
        {
            lock (Sync)
            {
                Count++;
                TotalMilliseconds += milliseconds;
                MaxMilliseconds = Math.Max(MaxMilliseconds, milliseconds);
            }
        }

        public TimingSnapshot TakeSnapshot()
        {
            lock (Sync)
            {
                TimingSnapshot result = new(Count, TotalMilliseconds, MaxMilliseconds);
                Count = 0;
                TotalMilliseconds = 0;
                MaxMilliseconds = 0;
                return result;
            }
        }
    }

    private readonly record struct TimingSnapshot(long Count, double TotalMilliseconds, double MaxMilliseconds);
}
