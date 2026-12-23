using System;
using System.Collections.Concurrent;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Menus;

namespace StardewLoadingOptimizer.Services;

/// <summary>Removes the fixed cosmetic delay between choosing a save slot and calling SaveGame.Load.</summary>
internal sealed class SaveMenuDelayOptimizer
{
    private static SaveMenuDelayOptimizer? Instance;

    private readonly ModConfig Config;
    private readonly ConcurrentQueue<WorkerMessage> Messages = new();
    private int PatchedMethods;
    private long SlotsAdjusted;
    private long RemovedMilliseconds;

    public SaveMenuDelayOptimizer(ModConfig config)
    {
        Config = config;
    }

    public void Apply(Harmony harmony)
    {
        Instance = this;
        if (!Config.RemoveSaveSelectionDelay)
        {
            Messages.Enqueue(new WorkerMessage("[SAVE MENU DELAY] enabled=False; native slot delay remains active.", LogLevel.Info));
            return;
        }

        ConstructorInfo? constructor = AccessTools.Constructor(
            typeof(LoadGameMenu.SaveFileSlot),
            [typeof(LoadGameMenu), typeof(Farmer), typeof(int?)]
        );
        if (constructor is null)
        {
            Messages.Enqueue(new WorkerMessage("[SAVE MENU DELAY] SaveFileSlot constructor was not found; native delay remains active.", LogLevel.Warn));
            return;
        }

        harmony.Patch(
            constructor,
            postfix: new HarmonyMethod(AccessTools.Method(typeof(SaveMenuDelayOptimizer), nameof(ConstructorPostfix)))
        );
        PatchedMethods = 1;
        Messages.Enqueue(new WorkerMessage(
            "[SAVE MENU DELAY] enabled=True, contract=SaveFileSlot.ActivateDelay-only, effectiveDelay=0ms; SaveGame.Load ownership is unchanged.",
            LogLevel.Info
        ));
    }

    public string GetStatus()
    {
        return $"[SAVE MENU DELAY STATUS] enabled={Config.RemoveSaveSelectionDelay}, patchedMethods={PatchedMethods}, slotsAdjusted={SlotsAdjusted}, removed={RemovedMilliseconds} ms.";
    }

    public bool TryDequeueMessage(out WorkerMessage message)
    {
        return Messages.TryDequeue(out message);
    }

    private static void ConstructorPostfix(LoadGameMenu.SaveFileSlot __instance)
    {
        SaveMenuDelayOptimizer? owner = Instance;
        if (owner is null || !owner.Config.RemoveSaveSelectionDelay)
            return;

        int original = Math.Max(0, __instance.ActivateDelay);
        __instance.ActivateDelay = 0;
        Interlocked.Increment(ref owner.SlotsAdjusted);
        Interlocked.Add(ref owner.RemovedMilliseconds, original);
        owner.Messages.Enqueue(new WorkerMessage(
            $"[SAVE MENU DELAY APPLIED] slot={__instance.Farmer?.slotName ?? "unknown"}, original={original} ms, effective=0 ms.",
            LogLevel.Info
        ));
    }
}
