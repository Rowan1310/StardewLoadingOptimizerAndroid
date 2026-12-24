
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using StardewModdingAPI;
using StardewModdingAPI.Utilities;
using StardewValley;

namespace StardewLoadingOptimizer.Services;

/// <summary>
/// Pure observer for the multiplayer scene-change offset report ("black edge"). It only
/// reads viewport/map/player state after native updates settle and never changes the
/// viewport, map, camera, or draw path. Markers are low-frequency and remain visible even
/// when detailed diagnostics are disabled.
/// </summary>
internal sealed class ViewportObserver
{
    private const double WarpSnapshotDelaySeconds = 1d;
    private const double MinimumOutOfBoundsLogIntervalSeconds = 2d;
    private const int MaximumSnapshotRetries = 10;

    // Must match UltraSmoothAndroid camera compensation.
    private const float LeftToolbarCompensation = 96f;
    private const float RoundingTolerance = 2f;

    private readonly PerScreen<ScreenObservation> Observations =
        new(() => new ScreenObservation());

    private readonly ConcurrentQueue<WorkerMessage> Messages = new();

    private long Sequence;

    public void OnWarped(string? oldLocation, string? newLocation)
    {
        try
        {
            ScreenObservation observation = Observations.Value;

            observation.PendingSnapshotAt =
                Stopwatch.GetTimestamp()
                + (long)(WarpSnapshotDelaySeconds * Stopwatch.Frequency);

            observation.PendingSnapshotAttempts = 0;
            observation.LastDestination =
                newLocation ?? oldLocation ?? "unknown";

            Interlocked.Increment(ref Sequence);
        }
        catch
        {
            // The observer must never break the game loop.
        }
    }

    public void OnOneSecondUpdate()
    {
        try
        {
            long now = Stopwatch.GetTimestamp();
            ScreenObservation observation = Observations.Value;

            if (observation.PendingSnapshotAt != 0
                && now >= observation.PendingSnapshotAt)
            {
                observation.PendingSnapshotAttempts++;

                if (TrySample(
                    observation.LastDestination,
                    out string sample,
                    out bool outOfBounds))
                {
                    observation.PendingSnapshotAt = 0;

                    Messages.Enqueue(
                        new WorkerMessage(sample, LogLevel.Info)
                    );

                    if (outOfBounds)
                        observation.LastOutOfBoundsLoggedAt = now;
                }
                else if (observation.PendingSnapshotAttempts
                    >= MaximumSnapshotRetries)
                {
                    observation.PendingSnapshotAt = 0;

                    Messages.Enqueue(
                        new WorkerMessage(
                            $"[SLO-VIEWPORT SNAPSHOT] boundary=warp-retries-exhausted, screen={GetScreenId()}, location=unavailable.",
                            LogLevel.Info
                        )
                    );
                }
                else
                {
                    observation.PendingSnapshotAt =
                        now
                        + (long)(WarpSnapshotDelaySeconds * Stopwatch.Frequency);
                }
            }

            if (TrySample(
                    null,
                    out string periodicSample,
                    out bool periodicOutOfBounds)
                && periodicOutOfBounds
                && now - observation.LastOutOfBoundsLoggedAt
                    >= (long)(
                        MinimumOutOfBoundsLogIntervalSeconds
                        * Stopwatch.Frequency))
            {
                observation.LastOutOfBoundsLoggedAt = now;

                Messages.Enqueue(
                    new WorkerMessage(
                        $"[SLO-VIEWPORT OOB] detected=periodic, {periodicSample.Substring("[SLO-VIEWPORT SNAPSHOT] ".Length)}",
                        LogLevel.Info
                    )
                );
            }
        }
        catch
        {
            // The observer must never break the game loop.
        }
    }

    public void Snapshot(string reason)
    {
        if (TrySample(reason, out string sample, out _))
        {
            Messages.Enqueue(
                new WorkerMessage(sample, LogLevel.Info)
            );
        }
    }

    public bool TryDequeueMessage(out WorkerMessage message)
    {
        return Messages.TryDequeue(out message);
    }

    private bool TrySample(
        string? boundary,
        out string sample,
        out bool outOfBounds)
    {
        sample = string.Empty;
        outOfBounds = false;

        try
        {
            if (!Context.IsWorldReady
                || Game1.currentLocation is null
                || Game1.player is null)
            {
                return false;
            }

            GameLocation location = Game1.currentLocation;

            if (location.Map is null)
                return false;

            var viewport = Game1.viewport;
            var uiViewport = Game1.uiViewport;

            float zoom = Game1.options?.zoomLevel ?? 0f;

            int mapWidth = location.Map.DisplayWidth;
            int mapHeight = location.Map.DisplayHeight;

            int clampMaxX = Math.Max(
                0,
                mapWidth - viewport.Width
            );

            int clampMaxY = Math.Max(
                0,
                mapHeight - viewport.Height
            );

            // UltraSmoothAndroid camera boundary calculation.
            //
            // Large maps:
            // X may intentionally reach -96 px to compensate
            // for the Android toolbar.
            //
            // Small maps:
            // The camera centers the map and applies half
            // of the toolbar compensation.
            float minAllowedX;
            float maxAllowedX;

            if (mapWidth <= viewport.Width)
            {
                minAllowedX =
                    (mapWidth - viewport.Width) / 2f
                    - LeftToolbarCompensation / 2f;

                maxAllowedX = minAllowedX;
            }
            else
            {
                minAllowedX = -LeftToolbarCompensation;
                maxAllowedX = mapWidth - viewport.Width;
            }

            // Vertical camera boundary.
            // Small maps are centered vertically.
            float minAllowedY;
            float maxAllowedY;

            if (mapHeight <= viewport.Height)
            {
                minAllowedY =
                    (mapHeight - viewport.Height) / 2f;

                maxAllowedY = minAllowedY;
            }
            else
            {
                minAllowedY = 0f;
                maxAllowedY = mapHeight - viewport.Height;
            }

            // Allow a small tolerance for integer rounding
            // during camera interpolation.
            outOfBounds =
                viewport.X < minAllowedX - RoundingTolerance
                || viewport.Y < minAllowedY - RoundingTolerance
                || viewport.X > maxAllowedX + RoundingTolerance
                || viewport.Y > maxAllowedY + RoundingTolerance;

            int playerPixelX =
                (int)Game1.player.Position.X;

            int playerPixelY =
                (int)Game1.player.Position.Y;

            string boundaryText =
                string.IsNullOrWhiteSpace(boundary)
                    ? "periodic"
                    : boundary;

            string clampArea =
                Game1.viewportClampArea.IsEmpty
                    ? "empty"
                    : $"{Game1.viewportClampArea.X},{Game1.viewportClampArea.Y},{Game1.viewportClampArea.Width},{Game1.viewportClampArea.Height}";

            sample =
                $"[SLO-VIEWPORT SNAPSHOT] " +
                $"sequence={Interlocked.Read(ref Sequence)}, " +
                $"boundary={boundaryText}, " +
                $"screen={GetScreenId()}, " +
                $"location={location.NameOrUniqueName}, " +
                $"viewport={{X:{viewport.X} Y:{viewport.Y} W:{viewport.Width} H:{viewport.Height}}}, " +
                $"uiViewport={{X:{uiViewport.X} Y:{uiViewport.Y} W:{uiViewport.Width} H:{uiViewport.Height}}}, " +
                $"zoom={zoom:F2}, " +
                $"mapDisplay={mapWidth}x{mapHeight}, " +
                $"clampMax={{X:{clampMaxX} Y:{clampMaxY}}}, " +
                $"allowedX={{Min:{minAllowedX:F1} Max:{maxAllowedX:F1}}}, " +
                $"allowedY={{Min:{minAllowedY:F1} Max:{maxAllowedY:F1}}}, " +
                $"playerPixel={{X:{playerPixelX} Y:{playerPixelY}}}, " +
                $"playerScreen={{X:{playerPixelX - viewport.X} Y:{playerPixelY - viewport.Y}}}, " +
                $"viewportCenter={viewport.Width / 2}x{viewport.Height / 2}, " +
                $"outOfBounds={outOfBounds}, " +
                $"freeze={Game1.viewportFreeze}, " +
                $"menu={Game1.activeClickableMenu?.GetType().Name ?? "none"}, " +
                $"minigame={Game1.currentMinigame?.GetType().Name ?? "none"}, " +
                $"eventUp={Game1.eventUp}, " +
                $"farmEvent={Game1.farmEvent is not null}, " +
                $"currentEvent={Game1.CurrentEvent?.id ?? "-"}, " +
                $"hostPaused={Game1.HostPaused}, " +
                $"warping={Game1.isWarping}, " +
                $"forceFollow={location.forceViewportPlayerFollow}, " +
                $"clampArea={clampArea}, " +
                $"vpTarget={Game1.viewportTarget.X:F0},{Game1.viewportTarget.Y:F0}, " +
                $"vpCenter={Game1.viewportCenter.X},{Game1.viewportCenter.Y}, " +
                $"vpSpeed={Game1.viewportSpeed:F1}, " +
                $"vpHold={Game1.viewportHold}, " +
                $"currentTarget={Game1.currentViewportTarget.X:F0},{Game1.currentViewportTarget.Y:F0}, " +
                $"lerp={Game1.viewportPositionLerp.X:F0},{Game1.viewportPositionLerp.Y:F0}, " +
                $"playerTile={Game1.player.TilePoint.X},{Game1.player.TilePoint.Y}.";

            return true;
        }
        catch (Exception ex)
        {
            sample =
                $"[SLO-VIEWPORT SNAPSHOT] " +
                $"boundary={boundary ?? "periodic"}, " +
                $"screen={GetScreenId()}, " +
                $"error={ex.GetType().Name}:{ex.Message}.";

            return true;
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

    private sealed class ScreenObservation
    {
        public long PendingSnapshotAt;
        public int PendingSnapshotAttempts;
        public long LastOutOfBoundsLoggedAt;
        public string LastDestination = "unknown";
    }
}
