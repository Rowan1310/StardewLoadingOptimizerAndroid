using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using xTile;
using xTile.Display;
using xTile.Tiles;

namespace StardewLoadingOptimizer.Services;

/// <summary>Defers non-current location tile-sheet materialization during initial bulk location construction.</summary>
internal sealed class DeferredTileSheetLoader
{
    private static DeferredTileSheetLoader? Instance;

    [ThreadStatic]
    private static int ThreadDeferralDepth;

    [ThreadStatic]
    private static BulkLoadKind ThreadBulkLoadKind;

    private readonly ModConfig Config;
    private readonly MultiplayerSessionState Session;
    private readonly object Sync = new();
    private readonly ConcurrentQueue<WorkerMessage> Messages = new();
    private readonly Dictionary<int, ScreenWarmupState> ScreenStates = new();
    private readonly HashSet<string> SkippedSources = new(StringComparer.OrdinalIgnoreCase);
    private int DeferralDepth;
    private long SkippedCalls;
    private long MainSaveSkippedCalls;
    private long SecondaryScreenSkippedCalls;
    private long WarmedSources;
    private long WarmedReferences;
    private long StaleReferences;
    private long Failures;
    private long WarmupMilliseconds;
    private int PatchedMethods;

    public DeferredTileSheetLoader(ModConfig config, MultiplayerSessionState session)
    {
        Config = config;
        Session = session;
    }

    public void Apply(Harmony harmony)
    {
        Instance = this;
        MethodInfo? loadForNewGame = AccessTools.Method(typeof(Game1), nameof(Game1.loadForNewGame), [typeof(bool)]);
        MethodInfo? loadTileSheet = AccessTools.Method(typeof(XnaDisplayDevice), nameof(XnaDisplayDevice.LoadTileSheet), [typeof(TileSheet)]);
        if (loadForNewGame is null || loadTileSheet is null)
        {
            Messages.Enqueue(new WorkerMessage("[DEFERRED TILE SHEETS] Required game/xTile methods were not found; feature is inactive.", LogLevel.Warn));
            return;
        }

        harmony.Patch(
            loadForNewGame,
            prefix: new HarmonyMethod(AccessTools.Method(typeof(DeferredTileSheetLoader), nameof(BeginBulkLoadPrefix)))
            {
                priority = Priority.First
            },
            finalizer: new HarmonyMethod(AccessTools.Method(typeof(DeferredTileSheetLoader), nameof(EndBulkLoadFinalizer)))
            {
                priority = Priority.Last
            }
        );
        PatchedMethods++;

        harmony.Patch(
            loadTileSheet,
            prefix: new HarmonyMethod(AccessTools.Method(typeof(DeferredTileSheetLoader), nameof(LoadTileSheetPrefix)))
            {
                priority = Priority.First
            }
        );
        PatchedMethods++;
        Messages.Enqueue(new WorkerMessage(
            $"[DEFERRED TILE SHEETS] patchedMethods={PatchedMethods}, configured={Config.EnableDeferredNonCurrentTileSheets}, effective=known-sessions-with-multiplayer-opt-in, scope=main-save-and-secondary-local-screen-bulk-load, graphicsThread=game-thread, warmupState=per-screen.",
            LogLevel.Info
        ));
    }

    public void OnSaveLoaded()
    {
        if (!Config.EnableDeferredNonCurrentTileSheets || !Context.IsWorldReady || Session.DisableMultiplayerSensitiveFeatures || (Session.IsOnlineMultiplayer && !Config.EnableDeferredTileSheetsInMultiplayer))
        {
            Clear("save-loaded-policy");
            return;
        }

        int screenId = GetScreenId();
        GameLocation? current = Game1.currentLocation;
        var groups = Game1.locations
            .Where(location => location is not null && !ReferenceEquals(location, current))
            .SelectMany(location =>
            {
                Map map = location.Map;
                return map.TileSheets.Select(sheet => new WarmupReference(location, map, sheet));
            })
            .GroupBy(reference => reference.TileSheet.ImageSource ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .Where(group => !string.IsNullOrWhiteSpace(group.Key))
            .Select(group => new WarmupGroup(group.Key, group.ToArray()))
            .OrderByDescending(group => group.References.Length)
            .ThenBy(group => group.ImageSource, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        ScreenWarmupState state = new(Game1.mapDisplayDevice, groups, Stopwatch.GetTimestamp());
        lock (Sync)
            ScreenStates[screenId] = state;

        Messages.Enqueue(new WorkerMessage(
            $"[DEFERRED TILE SHEETS ARMED] screen={screenId}, sources={groups.Length}, references={groups.Sum(group => group.References.Length)}, excludedCurrent={current?.NameOrUniqueName ?? "unknown"}, startDelay={Config.DeferredTileSheetWarmupStartDelaySeconds}s, idleRequired={Config.DeferredTileSheetWarmupIdleSeconds}s.",
            LogLevel.Info
        ));
    }

    public void OnOneSecondUpdate()
    {
        if (!Config.EnableDeferredNonCurrentTileSheets)
            return;
        if (Session.DisableMultiplayerSensitiveFeatures
            || (Session.IsOnlineMultiplayer && !Config.EnableDeferredTileSheetsInMultiplayer))
        {
            Clear("session-policy");
            return;
        }

        int screenId = GetScreenId();
        ScreenWarmupState? state;
        lock (Sync)
            ScreenStates.TryGetValue(screenId, out state);
        if (state is null)
            return;

        if (!CanWarmNow())
        {
            lock (Sync)
            {
                state.StableSeconds = 0;
                state.HasLastPlayerPosition = false;
            }
            return;
        }

        WarmupGroup? group;
        lock (Sync)
        {
            if (state.Queue.Count == 0)
                return;
            double armedSeconds = (Stopwatch.GetTimestamp() - state.ArmedAt) / (double)Stopwatch.Frequency;
            if (armedSeconds < Config.DeferredTileSheetWarmupStartDelaySeconds)
                return;

            Vector2 position = Game1.player.Position;
            if (!state.HasLastPlayerPosition || position != state.LastPlayerPosition)
            {
                state.LastPlayerPosition = position;
                state.HasLastPlayerPosition = true;
                state.StableSeconds = 0;
                return;
            }

            state.StableSeconds++;
            if (state.StableSeconds < Config.DeferredTileSheetWarmupIdleSeconds)
                return;
            group = state.Queue.Dequeue();
        }

        long started = Stopwatch.GetTimestamp();
        int warmed = 0;
        int stale = 0;
        int failed = 0;
        foreach (WarmupReference reference in group.References)
        {
            if (!IsLive(reference))
            {
                stale++;
                continue;
            }

            try
            {
                state.DisplayDevice.LoadTileSheet(reference.TileSheet);
                warmed++;
            }
            catch (Exception ex)
            {
                failed++;
                Messages.Enqueue(new WorkerMessage(
                    $"[DEFERRED TILE SHEET FAILURE] screen={screenId}, source={group.ImageSource}, location={reference.Location.NameOrUniqueName}, reason={ex.GetType().Name}; native Warp/draw fallback remains active.",
                    LogLevel.Warn
                ));
            }
        }

        double elapsed = (Stopwatch.GetTimestamp() - started) * 1000d / Stopwatch.Frequency;
        int remaining;
        lock (Sync)
        {
            WarmedSources++;
            WarmedReferences += warmed;
            StaleReferences += stale;
            Failures += failed;
            WarmupMilliseconds += (long)Math.Round(elapsed);
            remaining = state.Queue.Count;
        }

        if (elapsed >= Config.NativePhaseWarningMilliseconds || failed > 0 || remaining == 0)
        {
            Messages.Enqueue(new WorkerMessage(
                $"[DEFERRED TILE SHEET WARM] screen={screenId}, source={group.ImageSource}, references={warmed}, stale={stale}, failed={failed}, elapsed={elapsed:F1} ms, remainingSources={remaining}.",
                elapsed >= Config.SlowTickWarningMilliseconds ? LogLevel.Warn : LogLevel.Info
            ));
        }
    }

    public void OnReturnedToTitle()
    {
        Clear("returned-to-title");
    }

    public void Clear(string reason)
    {
        int clearedScreens;
        int clearedSources;
        lock (Sync)
        {
            clearedScreens = ScreenStates.Count;
            clearedSources = ScreenStates.Values.Sum(state => state.Queue.Count);
            ScreenStates.Clear();
            DeferralDepth = 0;
        }
        ThreadDeferralDepth = 0;
        ThreadBulkLoadKind = BulkLoadKind.None;
        if (clearedScreens > 0 || clearedSources > 0)
        {
            Messages.Enqueue(new WorkerMessage(
                $"[DEFERRED TILE SHEETS CLEAR] reason={reason}, screens={clearedScreens}, queuedSources={clearedSources}.",
                LogLevel.Debug
            ));
        }
    }

    public void Snapshot(string reason)
    {
        Messages.Enqueue(new WorkerMessage(GetStatus().Replace(" STATUS]", $" SNAPSHOT] reason={reason},", StringComparison.Ordinal), LogLevel.Info));
    }

    public string GetStatus()
    {
        lock (Sync)
        {
            int queuedSources = ScreenStates.Values.Sum(state => state.Queue.Count);
            int queuedScreens = ScreenStates.Values.Count(state => state.Queue.Count > 0);
            return $"[DEFERRED TILE SHEETS STATUS] configured={Config.EnableDeferredNonCurrentTileSheets}, effective={Config.EnableDeferredNonCurrentTileSheets && !Session.DisableMultiplayerSensitiveFeatures && (!Session.IsOnlineMultiplayer || Config.EnableDeferredTileSheetsInMultiplayer)}, reason={Session.EffectiveReason}, patchedMethods={PatchedMethods}, deferralDepth={DeferralDepth}, skippedCalls={SkippedCalls}, mainSaveSkippedCalls={MainSaveSkippedCalls}, secondaryScreenSkippedCalls={SecondaryScreenSkippedCalls}, skippedSources={SkippedSources.Count}, queuedScreens={queuedScreens}, queuedSources={queuedSources}, warmedSources={WarmedSources}, warmedReferences={WarmedReferences}, staleReferences={StaleReferences}, failures={Failures}, warmupTime={WarmupMilliseconds} ms.";
        }
    }

    public bool TryDequeueMessage(out WorkerMessage message)
    {
        return Messages.TryDequeue(out message);
    }

    private static void BeginBulkLoadPrefix(bool loadedGame, out ScopeState __state)
    {
        DeferredTileSheetLoader? loader = Instance;
        BulkLoadKind previous = ThreadBulkLoadKind;
        BulkLoadKind kind = BulkLoadKind.None;
        if (loader is not null)
        {
            // This is a single load-boundary decision. Refresh while startup is unknown or
            // when the native boundary identifies an online client/host. Local split-screen
            // is classified at GameLaunched/SaveLoaded through LocalMultiplayer; unknown
            // state remains fail-closed.
            if (!loader.Session.IsKnown || Game1.IsClient || Game1.IsServer)
                loader.Session.Refresh("loadForNewGame");
            if (loader.Config.EnableDeferredNonCurrentTileSheets && !loader.Session.DisableMultiplayerSensitiveFeatures && (!loader.Session.IsOnlineMultiplayer || loader.Config.EnableDeferredTileSheetsInMultiplayer))
                kind = DetermineBulkLoadKind(loadedGame, loader.Session.IsLocalMultiplayer, GetScreenId());
        }

        __state = new ScopeState(kind, previous);
        if (kind == BulkLoadKind.None || loader is null)
            return;

        ThreadDeferralDepth++;
        ThreadBulkLoadKind = kind;
        Interlocked.Increment(ref loader.DeferralDepth);
    }

    private static Exception? EndBulkLoadFinalizer(Exception? __exception, ScopeState __state)
    {
        DeferredTileSheetLoader? loader = Instance;
        if (__state.Kind != BulkLoadKind.None && loader is not null)
        {
            ThreadDeferralDepth = Math.Max(0, ThreadDeferralDepth - 1);
            ThreadBulkLoadKind = __state.PreviousKind;
            Interlocked.Decrement(ref loader.DeferralDepth);
        }
        return __exception;
    }

    private static bool LoadTileSheetPrefix(TileSheet tileSheet)
    {
        DeferredTileSheetLoader? loader = Instance;
        if (loader is null || loader.Session.DisableMultiplayerSensitiveFeatures || (loader.Session.IsOnlineMultiplayer && !loader.Config.EnableDeferredTileSheetsInMultiplayer) || ThreadDeferralDepth <= 0)
            return true;

        Interlocked.Increment(ref loader.SkippedCalls);
        if (ThreadBulkLoadKind == BulkLoadKind.MainSave)
            Interlocked.Increment(ref loader.MainSaveSkippedCalls);
        else if (ThreadBulkLoadKind == BulkLoadKind.SecondaryLocalScreen)
            Interlocked.Increment(ref loader.SecondaryScreenSkippedCalls);
        lock (loader.Sync)
            loader.SkippedSources.Add(tileSheet.ImageSource ?? string.Empty);
        return false;
    }

    private static BulkLoadKind DetermineBulkLoadKind(bool loadedGame, bool isLocalMultiplayer, int screenId)
    {
        if (loadedGame)
            return BulkLoadKind.MainSave;
        if (isLocalMultiplayer && screenId > 0)
            return BulkLoadKind.SecondaryLocalScreen;
        return BulkLoadKind.None;
    }

    private static bool CanWarmNow()
    {
        try
        {
            return Context.IsWorldReady
                && Game1.player is not null
                && Game1.player.CanMove
                && Game1.activeClickableMenu is null
                && Game1.currentMinigame is null
                && !Game1.eventUp
                && !Game1.fadeToBlack
                && Game1.locationRequest is null
                && !SaveGame.IsProcessing;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsLive(WarmupReference reference)
    {
        try
        {
            return ReferenceEquals(reference.Location.Map, reference.Map)
                && reference.Map.TileSheets.Contains(reference.TileSheet);
        }
        catch
        {
            return false;
        }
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

    private enum BulkLoadKind
    {
        None,
        MainSave,
        SecondaryLocalScreen
    }

    private readonly record struct ScopeState(BulkLoadKind Kind, BulkLoadKind PreviousKind);

    private sealed class ScreenWarmupState
    {
        public IDisplayDevice DisplayDevice { get; }
        public Queue<WarmupGroup> Queue { get; }
        public long ArmedAt { get; }
        public Vector2 LastPlayerPosition { get; set; }
        public bool HasLastPlayerPosition { get; set; }
        public int StableSeconds { get; set; }

        public ScreenWarmupState(IDisplayDevice displayDevice, IEnumerable<WarmupGroup> groups, long armedAt)
        {
            DisplayDevice = displayDevice;
            Queue = new Queue<WarmupGroup>(groups);
            ArmedAt = armedAt;
        }
    }

    private sealed record WarmupGroup(string ImageSource, WarmupReference[] References);

    private sealed record WarmupReference(GameLocation Location, Map Map, TileSheet TileSheet);
}
