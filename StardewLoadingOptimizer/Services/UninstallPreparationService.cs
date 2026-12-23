using System;
using System.IO;
using System.Linq;
using StardewModdingAPI;

namespace StardewLoadingOptimizer.Services;

/// <summary>
/// Owns the one-way runtime transition from active optimization to a quiescent, cache-free
/// state which is safe for the player to remove on process exit.
/// </summary>
internal sealed class UninstallPreparationService
{
    private static readonly TimeSpan WorkerStopTimeout = TimeSpan.FromSeconds(10);

    private readonly object Sync = new();
    private readonly string ModDataPath;
    private readonly ModConfig Config;
    private readonly Func<bool> IsWorldReady;
    private readonly Action SuspendRuntime;
    private readonly Action RemovePatches;
    private readonly Func<TimeSpan, bool>[] QuiesceWorkers;
    private readonly Action ReleaseRuntimeState;
    private readonly Action<string, LogLevel> Log;
    private string State = "idle";

    public UninstallPreparationService(
        string modDataPath,
        ModConfig config,
        Func<bool> isWorldReady,
        Action suspendRuntime,
        Action removePatches,
        Func<TimeSpan, bool>[] quiesceWorkers,
        Action releaseRuntimeState,
        Action<string, LogLevel> log
    )
    {
        ModDataPath = Path.GetFullPath(modDataPath);
        Config = config;
        IsWorldReady = isWorldReady;
        SuspendRuntime = suspendRuntime;
        RemovePatches = removePatches;
        QuiesceWorkers = quiesceWorkers;
        ReleaseRuntimeState = releaseRuntimeState;
        Log = log;
    }

    public bool Prepare()
    {
        lock (Sync)
        {
            if (State == "preparing")
                return false;
            if (State == "prepared")
                return true;
            State = "preparing";
        }

        if (IsWorldReady())
        {
            lock (Sync)
                State = "blocked-world-ready";
            Log("[UNINSTALL PREPARE BLOCKED] reason=world-ready; return to the title screen before cleaning runtime caches.", LogLevel.Warn);
            return false;
        }

        Log($"[UNINSTALL PREPARE START] path={ModDataPath}, action=suspend-unpatch-quiesce-delete.", LogLevel.Info);
        try
        {
            Config.ApplyUninstallState();
            SuspendRuntime();
            RemovePatches();
        }
        catch (Exception ex)
        {
            lock (Sync)
                State = "suspend-failed";
            Log($"[UNINSTALL PREPARE FAILED] phase=suspend-or-unpatch, detail={ex.GetBaseException().GetType().Name}:{ex.GetBaseException().Message}; ModData was not deleted.", LogLevel.Warn);
            return false;
        }

        bool workersStopped = true;
        for (int index = 0; index < QuiesceWorkers.Length; index++)
        {
            bool stopped;
            try
            {
                stopped = QuiesceWorkers[index](WorkerStopTimeout);
            }
            catch (Exception ex)
            {
                stopped = false;
                Log($"[UNINSTALL PREPARE WORKER ERROR] worker={index}, detail={ex.GetBaseException().GetType().Name}:{ex.GetBaseException().Message}.", LogLevel.Warn);
            }
            workersStopped &= stopped;
            Log($"[UNINSTALL PREPARE QUIESCE] worker={index}, stopped={stopped}.", stopped ? LogLevel.Debug : LogLevel.Warn);
        }

        try
        {
            ReleaseRuntimeState();
        }
        catch (Exception ex)
        {
            lock (Sync)
                State = "release-failed";
            Log($"[UNINSTALL PREPARE FAILED] phase=release-runtime-state, detail={ex.GetBaseException().GetType().Name}:{ex.GetBaseException().Message}; ModData was not deleted.", LogLevel.Warn);
            return false;
        }
        if (!workersStopped)
        {
            lock (Sync)
                State = "suspended-cleanup-pending";
            Log("[UNINSTALL PREPARE PENDING] optimizationSuspended=true, patchesRemoved=true, reason=background-worker-timeout; ModData was not deleted and cleanup will retry at the next title screen.", LogLevel.Warn);
            return false;
        }

        try
        {
            (long files, long bytes) = MeasureModData();
            if (Directory.Exists(ModDataPath))
                Directory.Delete(ModDataPath, recursive: true);
            bool deleted = !Directory.Exists(ModDataPath);
            lock (Sync)
                State = deleted ? "prepared" : "delete-incomplete";
            Log(
                $"[UNINSTALL PREPARE COMPLETE] optimizationSuspended=true, patchesRemoved=true, modDataDeleted={deleted}, files={files}, bytes={bytes}, next=close-game-and-remove-mod-folder.",
                deleted ? LogLevel.Info : LogLevel.Warn
            );
            return deleted;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            lock (Sync)
                State = "delete-failed";
            Log($"[UNINSTALL PREPARE FAILED] optimizationSuspended=true, patchesRemoved=true, path={ModDataPath}, detail={ex.GetType().Name}:{ex.Message}.", LogLevel.Warn);
            return false;
        }
    }

    public string GetStatus()
    {
        lock (Sync)
            return $"[UNINSTALL PREPARE STATUS] requested={Config.PrepareToUninstall}, state={State}, modDataExists={Directory.Exists(ModDataPath)}, path={ModDataPath}.";
    }

    private (long Files, long Bytes) MeasureModData()
    {
        if (!Directory.Exists(ModDataPath))
            return (0, 0);
        FileInfo[] files = new DirectoryInfo(ModDataPath).EnumerateFiles("*", SearchOption.AllDirectories).ToArray();
        return (files.LongLength, files.Sum(file => file.Length));
    }
}
