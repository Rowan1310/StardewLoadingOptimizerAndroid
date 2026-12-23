using System;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;

namespace StardewLoadingOptimizer.Services;

/// <summary>Records the one-shot call chain which causes the game loop to end.</summary>
internal sealed class ExitDiagnostics
{
    private static ExitDiagnostics? Instance;

    private readonly IMonitor Monitor;
    private int ExitRequests;
    private int ExitEvents;

    public ExitDiagnostics(IMonitor monitor)
    {
        Monitor = monitor;
    }

    public void Apply(Harmony harmony)
    {
        Instance = this;
        Patch(harmony, AccessTools.Method(typeof(Game), nameof(Game.Exit), Type.EmptyTypes), nameof(GameExitPrefix));

        Type? runnerType = AccessTools.TypeByName("StardewModdingAPI.Framework.SGameRunner");
        Patch(harmony, runnerType is null ? null : AccessTools.Method(runnerType, "OnExiting"), nameof(GameRunnerOnExitingPrefix));
    }

    private void Patch(Harmony harmony, MethodInfo? original, string prefixName)
    {
        if (original is null)
        {
            Monitor.Log($"[PROCESS EXIT DIAGNOSTIC] couldn't patch {prefixName}; that exit boundary won't have a call chain.", LogLevel.Warn);
            return;
        }

        harmony.Patch(
            original,
            prefix: new HarmonyMethod(AccessTools.Method(typeof(ExitDiagnostics), prefixName))
            {
                priority = Priority.First
            }
        );
    }

    private static void GameExitPrefix()
    {
        ExitDiagnostics? instance = Instance;
        if (instance is null || Interlocked.Increment(ref instance.ExitRequests) != 1)
            return;
        instance.LogExit("Game.Exit", skipFrames: 2);
    }

    private static void GameRunnerOnExitingPrefix()
    {
        ExitDiagnostics? instance = Instance;
        if (instance is null || Interlocked.Increment(ref instance.ExitEvents) != 1)
            return;
        instance.LogExit("SGameRunner.OnExiting", skipFrames: 2);
    }

    private void LogExit(string boundary, int skipFrames)
    {
        try
        {
            string stack = new StackTrace(skipFrames, fNeedFileInfo: false)
                .ToString()
                .Replace("\r", string.Empty, StringComparison.Ordinal)
                .Replace("\n", " <- ", StringComparison.Ordinal)
                .Trim();
            if (stack.Length > 6000)
                stack = stack[..6000] + "...";

            Monitor.Log(
                $"[PROCESS EXIT REQUEST] boundary={boundary}, worldReady={Context.IsWorldReady}, screen={Context.ScreenId}, location={Game1.currentLocation?.NameOrUniqueName ?? "none"}, workingSet={Process.GetCurrentProcess().WorkingSet64 / 1024d / 1024d:F1} MB, thread={Environment.CurrentManagedThreadId}, stack={stack}",
                LogLevel.Warn
            );
        }
        catch (Exception ex)
        {
            Monitor.Log($"[PROCESS EXIT REQUEST] boundary={boundary}, diagnosticFailure={ex.GetType().Name}: {ex.Message}", LogLevel.Warn);
        }
    }
}
