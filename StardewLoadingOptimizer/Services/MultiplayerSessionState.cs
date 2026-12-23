using System;
using System.Collections.Concurrent;
using System.Threading;
using StardewModdingAPI;
using StardewValley;

namespace StardewLoadingOptimizer.Services;

/// <summary>
/// Owns the cached multiplayer decision used by safety-sensitive features. The state is
/// refreshed only at lifecycle/load boundaries; hot paths read the resulting booleans.
/// </summary>
internal sealed class MultiplayerSessionState
{
    private readonly ConcurrentQueue<WorkerMessage> Messages = new();
    private int KindValue = (int)SessionKind.Unknown;
    private int Known;
    private long RefreshCount;
    private string LastBoundary = "startup";

    public bool IsKnown => Volatile.Read(ref Known) != 0;

    public bool IsMultiplayer => (SessionKind)Volatile.Read(ref KindValue) is not SessionKind.SinglePlayer;

    public bool IsOnlineMultiplayer
    {
        get
        {
            SessionKind kind = (SessionKind)Volatile.Read(ref KindValue);
            return kind is SessionKind.OnlineHost or SessionKind.OnlineFarmhand;
        }
    }

    public bool IsLocalMultiplayer => (SessionKind)Volatile.Read(ref KindValue) == SessionKind.LocalSplitScreen;

    /// <summary>
    /// Unknown sessions fail closed. Online host/farmhand sessions are allowed per
    /// feature switch; local split-screen is player-accepted as equivalent to
    /// single-player because it shares one process and one host-owned game world with no
    /// network path.
    /// </summary>
    public bool DisableMultiplayerSensitiveFeatures => !IsKnown;

    /// <summary>
    /// Single-player and local split-screen follow the base config; online sessions also
    /// require the per-feature multiplayer switch to be on. Unknown stays fail-closed.
    /// </summary>
    public bool AllowFeatureInCurrentSession(bool onlineSwitch)
    {
        return IsKnown && (!IsOnlineMultiplayer || onlineSwitch);
    }

    public bool AllowSinglePlayerBackgroundPreparation => IsKnown && !IsOnlineMultiplayer;

    public string Role
    {
        get
        {
            return (SessionKind)Volatile.Read(ref KindValue) switch
            {
                SessionKind.OnlineHost => "host",
                SessionKind.OnlineFarmhand => "farmhand",
                SessionKind.LocalSplitScreen => "local-split-screen",
                SessionKind.SinglePlayer => "single-player",
                _ => "unknown"
            };
        }
    }

    public string EffectiveReason
    {
        get
        {
            SessionKind kind = (SessionKind)Volatile.Read(ref KindValue);
            return kind switch
            {
                SessionKind.SinglePlayer => "single-player-session",
                SessionKind.OnlineHost or SessionKind.OnlineFarmhand => "multiplayer-session",
                SessionKind.LocalSplitScreen => "split-screen-session",
                _ => "session-state-unknown"
            };
        }
    }

    public void Refresh(string boundary)
    {
        if (TryClassify(out SessionKind kind, out string? detail))
            SetState(kind, boundary, detail);
    }

    /// <summary>
    /// Re-checks the native session flags on the game thread without emitting a marker
    /// when nothing changed. Used as a low-frequency safety net because lifecycle
    /// boundaries alone can miss a mid-session peer connect or disconnect.
    /// </summary>
    public void RefreshIfClassificationChanged(string boundary)
    {
        SessionKind current = (SessionKind)Volatile.Read(ref KindValue);
        if (TryClassify(out SessionKind kind, out _) && kind != current)
            SetState(kind, boundary, null);
    }

    private static bool TryClassify(out SessionKind kind, out string? detail)
    {
        bool local;
        bool client;
        bool server;
        bool multiplayer;
        try
        {
            local = LocalMultiplayer.IsLocalMultiplayer();
            client = Game1.IsClient;
            server = Game1.IsServer;
            multiplayer = Game1.IsMultiplayer;
        }
        catch (Exception ex)
        {
            kind = SessionKind.Unknown;
            detail = $"api-error:{ex.GetType().Name}";
            return true;
        }

        if (local)
            kind = SessionKind.LocalSplitScreen;
        else if (client)
            kind = SessionKind.OnlineFarmhand;
        else if (server || multiplayer)
            kind = SessionKind.OnlineHost;
        else
            kind = SessionKind.SinglePlayer;

        detail = null;
        return true;
    }

    public void Reset(string boundary)
    {
        SetState(SessionKind.Unknown, boundary, null);
    }

    public string GetStatus()
    {
        SessionKind kind = (SessionKind)Volatile.Read(ref KindValue);
        return $"[MULTIPLAYER SESSION STATUS] known={IsKnown}, role={Role}, online={IsOnlineMultiplayer}, local={IsLocalMultiplayer}, unknownFailClosed={DisableMultiplayerSensitiveFeatures}, reason={EffectiveReason}, boundary={LastBoundary}, refreshes={Interlocked.Read(ref RefreshCount)}.";
    }

    public bool TryDequeueMessage(out WorkerMessage message)
    {
        return Messages.TryDequeue(out message);
    }

    private void SetState(SessionKind kind, string boundary, string? detail)
    {
        SessionKind previous = (SessionKind)Interlocked.Exchange(ref KindValue, (int)kind);
        bool wasKnown = Volatile.Read(ref Known) != 0;
        Volatile.Write(ref Known, kind != SessionKind.Unknown ? 1 : 0);
        LastBoundary = boundary;
        long refresh = Interlocked.Increment(ref RefreshCount);
        if (previous == kind && wasKnown == (kind != SessionKind.Unknown))
            return;

        string suffix = string.IsNullOrWhiteSpace(detail) ? string.Empty : $", detail={detail}";
        Messages.Enqueue(new WorkerMessage(
            $"[MULTIPLAYER SESSION] role={Role}, screen={GetScreenId()}, online={IsOnlineMultiplayer}, local={IsLocalMultiplayer}, known={IsKnown}, boundary={boundary}, unknownFailClosed={DisableMultiplayerSensitiveFeatures}, reason={EffectiveReason}, sequence={refresh}{suffix}.",
            LogLevel.Info
        ));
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

    private enum SessionKind
    {
        Unknown,
        SinglePlayer,
        OnlineHost,
        OnlineFarmhand,
        LocalSplitScreen
    }
}
