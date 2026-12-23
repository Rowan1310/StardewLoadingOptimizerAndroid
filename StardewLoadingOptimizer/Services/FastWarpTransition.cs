using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewModdingAPI.Utilities;
using StardewValley;
using StardewValley.BellsAndWhistles;

namespace StardewLoadingOptimizer.Services;

/// <summary>
/// Shortens only the visual fade around an already-authorized ordinary world warp. The
/// native warp request, location commit, callbacks, player reset and movement restoration
/// remain the sole owners of their behavior.
/// </summary>
internal sealed class FastWarpTransition
{
    private const float NativeOrdinaryFadeRate = 0.0019f;
    private const double MaximumArmedSeconds = 8d;
    private static readonly FieldInfo? ForcedRemoteWarpField = AccessTools.Field(typeof(Game1), "warpingForForcedRemoteEvent");
    private static readonly FieldInfo? NewDayField = AccessTools.Field(typeof(Game1), "newDay");
    private static readonly FieldInfo? EventOverField = AccessTools.Field(typeof(Game1), "eventOver");
    private static readonly FieldInfo? ExitToTitleField = AccessTools.Field(typeof(Game1), "exitToTitle");
    private static readonly FieldInfo? KillScreenField = AccessTools.Field(typeof(Game1), "killScreen");
    private static readonly FieldInfo? FestivalLocationField = AccessTools.Field(typeof(Game1), "whereIsTodaysFest");
    private static FastWarpTransition? Instance;

    private readonly ModConfig Config;
    private readonly MultiplayerSessionState Session;
    private readonly PerScreen<WarpFadeState> States = new(() => new WarpFadeState());
    private readonly ConcurrentQueue<WorkerMessage> Messages = new();
    private long Armed;
    private long Completed;
    private long SafetyExcluded;
    private long SafetyAborted;
    private long BlackPhaseMilliseconds;
    private long ClearPhaseMilliseconds;

    public FastWarpTransition(ModConfig config, MultiplayerSessionState session)
    {
        Config = config;
        Session = session;
    }

    public void Apply(Harmony harmony)
    {
        Instance = this;
        MethodInfo? performWarp = AccessTools.Method(
            typeof(Game1),
            "performWarpFarmer",
            [typeof(LocationRequest), typeof(int), typeof(int), typeof(int)]
        );
        MethodInfo? updateFadeAlpha = AccessTools.Method(
            typeof(ScreenFade),
            nameof(ScreenFade.UpdateFadeAlpha),
            [typeof(GameTime)]
        );
        if (performWarp is null || updateFadeAlpha is null)
        {
            Messages.Enqueue(new WorkerMessage(
                $"[FAST WARP DISABLED] performWarpFound={performWarp is not null}, updateFadeAlphaFound={updateFadeAlpha is not null}.",
                LogLevel.Warn
            ));
            return;
        }

        harmony.Patch(
            performWarp,
            postfix: new HarmonyMethod(AccessTools.Method(typeof(FastWarpTransition), nameof(PerformWarpPostfix)))
            {
                priority = Priority.Last
            }
        );
        harmony.Patch(
            updateFadeAlpha,
            postfix: new HarmonyMethod(AccessTools.Method(typeof(FastWarpTransition), nameof(UpdateFadeAlphaPostfix)))
            {
                priority = Priority.Last
            }
        );
    }

    public void Snapshot(string reason)
    {
        Messages.Enqueue(new WorkerMessage(
            GetStatus().Replace("[FAST WARP STATUS]", $"[FAST WARP SNAPSHOT] reason={reason},", StringComparison.Ordinal),
            LogLevel.Info
        ));
    }

    public string GetStatus()
    {
        long completed = Interlocked.Read(ref Completed);
        double averageBlack = completed == 0 ? 0 : Interlocked.Read(ref BlackPhaseMilliseconds) / (double)completed;
        double averageClear = completed == 0 ? 0 : Interlocked.Read(ref ClearPhaseMilliseconds) / (double)completed;
        return $"[FAST WARP STATUS] enabled={Config.EnableFastWarpTransitions}, configured={Config.EnableFastWarpTransitions}, effective={IsEffective}, reason={Session.EffectiveReason}, multiplier={Config.FastWarpTransitionMultiplier:F1}x, armed={Interlocked.Read(ref Armed)}, completed={completed}, safetyExcluded={Interlocked.Read(ref SafetyExcluded)}, safetyAborted={Interlocked.Read(ref SafetyAborted)}, averageBlack={averageBlack:F1} ms, averageClear={averageClear:F1} ms, active={States.Value.Active}.";
    }

    public bool TryDequeueMessage(out WorkerMessage message)
    {
        return Messages.TryDequeue(out message);
    }

    private bool IsEffective =>
        Config.EnableFastWarpTransitions
        && !Session.DisableMultiplayerSensitiveFeatures
        && (!Session.IsOnlineMultiplayer || Config.EnableFastWarpTransitionsInMultiplayer);

    public void OnOneSecondUpdate()
    {
        if (!Config.EnableFastWarpTransitions)
            return;
        if (Session.DisableMultiplayerSensitiveFeatures
            || (Session.IsOnlineMultiplayer && !Config.EnableFastWarpTransitionsInMultiplayer))
        {
            States.Value.Reset();
            return;
        }
        WarpFadeState state = States.Value;
        if (!state.Active)
            return;
        double elapsed = GetElapsedMilliseconds(state.Started);
        if (elapsed <= MaximumArmedSeconds * 1000d)
            return;
        Abort(state, elapsed, "timeout-no-fade-updates");
    }

    public void OnSessionBoundary()
    {
        States.Value.Reset();
    }

    private static void PerformWarpPostfix(LocationRequest locationRequest)
    {
        FastWarpTransition? optimizer = Instance;
        if (optimizer is null || !optimizer.Config.EnableFastWarpTransitions)
            return;

        WarpFadeState state = optimizer.States.Value;
        state.Reset();
        if (!optimizer.CanArm(locationRequest, out string exclusion))
        {
            long excluded = Interlocked.Increment(ref optimizer.SafetyExcluded);
            if (excluded <= 12)
            {
                optimizer.Messages.Enqueue(new WorkerMessage(
                    $"[FAST WARP EXCLUDED] destination={locationRequest?.Name ?? "null"}, reason={exclusion}, screen={GetScreenId()}.",
                    LogLevel.Debug
                ));
            }
            return;
        }

        state.Active = true;
        state.Started = Stopwatch.GetTimestamp();
        state.Destination = locationRequest.Name;
        state.ScreenId = GetScreenId();
        Interlocked.Increment(ref optimizer.Armed);
        optimizer.Messages.Enqueue(new WorkerMessage(
            $"[FAST WARP ARMED] destination={state.Destination}, screen={state.ScreenId}, multiplier={optimizer.Config.FastWarpTransitionMultiplier:F1}x, nativeCommitOwner=unchanged.",
            LogLevel.Debug
        ));
    }

    private static void UpdateFadeAlphaPostfix(ScreenFade __instance, GameTime time)
    {
        FastWarpTransition? optimizer = Instance;
        if (optimizer is null || !optimizer.Config.EnableFastWarpTransitions)
            return;

        WarpFadeState state = optimizer.States.Value;
        if (optimizer.Session.DisableMultiplayerSensitiveFeatures
            || (optimizer.Session.IsOnlineMultiplayer && !optimizer.Config.EnableFastWarpTransitionsInMultiplayer))
        {
            state.Reset();
            return;
        }
        if (!state.Active)
            return;

        double elapsed = GetElapsedMilliseconds(state.Started);
        string reason;
        bool canContinue = elapsed <= MaximumArmedSeconds * 1000d
            ? optimizer.CanContinue(__instance, out reason)
            : SetTimeoutReason(out reason);
        if (!canContinue)
        {
            optimizer.Abort(state, elapsed, reason);
            return;
        }

        if (!__instance.fadeToBlack)
        {
            optimizer.Complete(state, elapsed);
            return;
        }

        int elapsedMilliseconds = Math.Clamp(time.ElapsedGameTime.Milliseconds, 0, 100);
        float extraRate = NativeOrdinaryFadeRate * (float)(optimizer.Config.FastWarpTransitionMultiplier - 1d);
        if (__instance.fadeIn)
        {
            __instance.fadeToBlackAlpha = Math.Min(1.101f, __instance.fadeToBlackAlpha + extraRate * elapsedMilliseconds);
            return;
        }

        if (state.BlackCompletedAt == 0)
        {
            state.BlackCompletedAt = Stopwatch.GetTimestamp();
            double blackMilliseconds = GetElapsedMilliseconds(state.Started);
            optimizer.Messages.Enqueue(new WorkerMessage(
                $"[FAST WARP BLACK COMPLETE] destination={state.Destination}, elapsed={blackMilliseconds:F1} ms, screen={state.ScreenId}.",
                LogLevel.Debug
            ));
        }
        __instance.fadeToBlackAlpha = Math.Max(-0.101f, __instance.fadeToBlackAlpha - extraRate * elapsedMilliseconds);
    }

    private void Complete(WarpFadeState state, double totalMilliseconds)
    {
        double blackMilliseconds = state.BlackCompletedAt == 0
            ? totalMilliseconds
            : GetElapsedMilliseconds(state.Started, state.BlackCompletedAt);
        double clearMilliseconds = Math.Max(0d, totalMilliseconds - blackMilliseconds);
        Interlocked.Increment(ref Completed);
        Interlocked.Add(ref BlackPhaseMilliseconds, (long)Math.Round(blackMilliseconds));
        Interlocked.Add(ref ClearPhaseMilliseconds, (long)Math.Round(clearMilliseconds));
        Messages.Enqueue(new WorkerMessage(
            $"[FAST WARP COMPLETE] destination={state.Destination}, black={blackMilliseconds:F1} ms, clear={clearMilliseconds:F1} ms, total={totalMilliseconds:F1} ms, screen={state.ScreenId}, movementRestoration=native.",
            LogLevel.Info
        ));
        state.Reset();
    }

    private void Abort(WarpFadeState state, double elapsed, string reason)
    {
        string destination = state.Destination;
        state.Reset();
        Interlocked.Increment(ref SafetyAborted);
        Messages.Enqueue(new WorkerMessage(
            $"[FAST WARP ABORT] destination={destination}, elapsed={elapsed:F1} ms, reason={reason}, nativeFadeContinues=true.",
            LogLevel.Debug
        ));
    }

    private bool CanArm(LocationRequest? request, out string reason)
    {
        if (Session.DisableMultiplayerSensitiveFeatures)
        {
            reason = "session-state-unknown";
            return false;
        }
        if (Session.IsOnlineMultiplayer && !Config.EnableFastWarpTransitionsInMultiplayer)
        {
            reason = "multiplayer-session";
            return false;
        }
        if (!Context.IsWorldReady || !Game1.hasLoadedGame || Game1.player is null || Game1.currentLocation is null)
        {
            reason = "world-not-ready";
            return false;
        }
        if (request?.Location is null)
        {
            reason = "destination-not-ready";
            return false;
        }
        if (Game1.eventUp || Game1.farmEvent is not null || Game1.currentMinigame is not null)
        {
            reason = "event-or-minigame";
            return false;
        }
        if (Game1.player.passedOut || Game1.globalFade || Game1.nonWarpFade)
        {
            reason = "non-ordinary-fade";
            return false;
        }
        if (ReadBoolean(ForcedRemoteWarpField) || ReadBoolean(NewDayField) || ReadBoolean(EventOverField)
            || ReadBoolean(ExitToTitleField) || ReadBoolean(KillScreenField))
        {
            reason = "protected-native-transition";
            return false;
        }
        if (FestivalLocationField?.GetValue(null) is string festivalLocation
            && !string.IsNullOrWhiteSpace(festivalLocation)
            && string.Equals(request.Name, festivalLocation, StringComparison.OrdinalIgnoreCase))
        {
            reason = "festival-location";
            return false;
        }

        reason = "ordinary-world-warp";
        return true;
    }

    private bool CanContinue(ScreenFade fade, out string reason)
    {
        if (Game1.eventUp || Game1.farmEvent is not null || Game1.currentMinigame is not null)
        {
            reason = "event-or-minigame-became-active";
            return false;
        }
        if (fade.globalFade || fade.nonWarpFade || ReadBoolean(ForcedRemoteWarpField)
            || ReadBoolean(NewDayField) || ReadBoolean(EventOverField) || ReadBoolean(ExitToTitleField))
        {
            reason = "protected-transition-became-active";
            return false;
        }

        reason = "ordinary-world-warp";
        return true;
    }

    private static bool ReadBoolean(FieldInfo? field)
    {
        return field?.GetValue(null) is true;
    }

    private static bool SetTimeoutReason(out string reason)
    {
        reason = "timeout-during-fade-updates";
        return false;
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

    private static double GetElapsedMilliseconds(long started, long? ended = null)
    {
        return ((ended ?? Stopwatch.GetTimestamp()) - started) * 1000d / Stopwatch.Frequency;
    }

    private sealed class WarpFadeState
    {
        public bool Active;
        public long Started;
        public long BlackCompletedAt;
        public string Destination = "none";
        public int ScreenId = -1;

        public void Reset()
        {
            Active = false;
            Started = 0;
            BlackCompletedAt = 0;
            Destination = "none";
            ScreenId = -1;
        }
    }
}
