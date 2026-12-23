using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Menus;

namespace StardewLoadingOptimizer.Services;

/// <summary>Coordinates post-load CPU-only cache preparation without owning map objects.</summary>
internal sealed class BackgroundPreparationCoordinator
{
    private readonly ModConfig Config;
    private readonly CompiledMapCache MapCache;
    private readonly DecodedImageCache ImageCache;
    private readonly MultiplayerSessionState Session;
    private readonly ConcurrentQueue<WorkerMessage> Messages = new();
    private LoadGameMenu? LastReadyMenu;
    private long GateHits;
    private long Starts;
    private long CycleStarted;
    private int StartedForCycle;

    public BackgroundPreparationCoordinator(
        ModConfig config,
        CompiledMapCache mapCache,
        DecodedImageCache imageCache,
        MultiplayerSessionState session
    )
    {
        Config = config;
        MapCache = mapCache;
        ImageCache = imageCache;
        Session = session;
    }

    public void Arm()
    {
        Messages.Enqueue(new WorkerMessage(
            "[BACKGROUND PREPARATION GATE] armedBoundary=SaveLoaded, mapPreparation=retired, imagePreparation=single-player-only, raw-prefetch=deferred-until-save-loaded.",
            LogLevel.Info
        ));
    }

    public void StartAfterSaveLoaded(string reason)
    {
        if (System.Threading.Interlocked.CompareExchange(ref StartedForCycle, 1, 0) != 0)
            return;
        long start = System.Threading.Interlocked.Increment(ref Starts);
        CycleStarted = Stopwatch.GetTimestamp();
        Messages.Enqueue(new WorkerMessage(
            $"[BACKGROUND PREPARATION START] count={start}, boundary={reason}, mapPreparation=configured={Config.EnableBackgroundMapPreparation}, effective=false, reason=retired-thread-affinity, imagePreparation=configured={Config.EnableBackgroundImagePreparation}, effective={Session.AllowSinglePlayerBackgroundPreparation}, reason={Session.EffectiveReason}.",
            LogLevel.Info
        ));
        // Disk map maintenance remains independent; no worker is allowed to create xTile.Map.
        MapCache.StartMaintenance();
        if (Session.AllowSinglePlayerBackgroundPreparation)
            ImageCache.StartBackgroundWarmup(delaySeconds: 1);
        else
            ImageCache.StopBackgroundWarmup($"{reason}:{Session.EffectiveReason}");
    }

    public void OnUpdateTicked()
    {
        LoadGameMenu? menu = Game1.activeClickableMenu as LoadGameMenu
            ?? TitleMenu.subMenu as LoadGameMenu;
        if (menu is null)
            return;
        if (ReferenceEquals(menu, LastReadyMenu) || menu.IsDoingTask() || menu.MenuSlots.Count == 0)
            return;

        LastReadyMenu = menu;
        long hit = System.Threading.Interlocked.Increment(ref GateHits);
        double elapsedMilliseconds = CycleStarted == 0
            ? 0d
            : (Stopwatch.GetTimestamp() - CycleStarted) * 1000d / Stopwatch.Frequency;
        Messages.Enqueue(new WorkerMessage(
            $"[BACKGROUND PREPARATION SAVE LIST READY] count={hit}, slots={menu.MenuSlots.Count}, elapsedSinceGameLaunched={elapsedMilliseconds:F1} ms, action=observer-only, preparationStarts={Starts}.",
            LogLevel.Info
        ));
    }

    public void Reset(string reason)
    {
        LastReadyMenu = null;
        CycleStarted = 0;
        System.Threading.Volatile.Write(ref StartedForCycle, 0);
        Messages.Enqueue(new WorkerMessage($"[BACKGROUND PREPARATION GATE RESET] reason={reason}.", LogLevel.Debug));
    }

    public string GetStatus()
    {
            return $"[BACKGROUND PREPARATION GATE STATUS] harmonyPatches=0, starts={Starts}, startedForCycle={System.Threading.Volatile.Read(ref StartedForCycle) != 0}, gateHits={GateHits}, saveListReadyHits={GateHits}, readyMenuObserved={LastReadyMenu is not null}, mapConfigured={Config.EnableBackgroundMapPreparation}, mapEffective=false, mapReason=retired-thread-affinity, imageConfigured={Config.EnableBackgroundImagePreparation}, imageEffective={Session.AllowSinglePlayerBackgroundPreparation}, imageReason={Session.EffectiveReason}.";
    }

    public bool TryDequeueMessage(out WorkerMessage message)
    {
        return Messages.TryDequeue(out message);
    }

}
