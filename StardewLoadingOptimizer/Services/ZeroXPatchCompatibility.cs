using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using StardewModdingAPI;
using StardewModdingAPI.Events;

namespace StardewLoadingOptimizer.Services;

/// <summary>Applies the safe coexistence policy for the audited ZeroXPatch performance mods.</summary>
internal sealed class ZeroXPatchCompatibility
{
    private const string LocationPreloadId = "ZeroXPatch.LocationPreload";
    private const string TextureCachePurgeId = "ZeroXPatch.TextureCachePurge";
    private const string StabilizerId = "ZeroXPatch.StardewStabilizer";
    private const string BackgroundTickThrottlerId = "ZeroXPatch.BackgroundTickThrottler";
    private const string HighPriorityId = "ZeroXPatch.StardewHighPriority";
    private const string CpuAffinityId = "ZeroXPatch.StardewCpuAffinity";
    private const string NpcMapLocationsPatchId = "ZeroXPatch.NPCMapLocationsPerformancePatch";
    private const string FasterMenuLoadId = "ZeroXPatch.FasterMenuLoad";
    private const string UiInfoSuiteId = "Annosz.UiInfoSuite2";

    private readonly IModHelper Helper;
    private readonly IMonitor Monitor;
    private readonly ModConfig Config;
    private readonly HashSet<string> DisabledFeatures = new(StringComparer.Ordinal);
    private readonly HashSet<string> PreservedFeatures = new(StringComparer.Ordinal);
    private bool Applied;

    public ZeroXPatchCompatibility(IModHelper helper, IMonitor monitor, ModConfig config)
    {
        Helper = helper;
        Monitor = monitor;
        Config = config;
    }

    public void Apply(Harmony harmony)
    {
        SuppressIfLoaded(harmony);
    }

    public void SuppressIfLoaded(Harmony harmony)
    {
        if (Applied)
            return;

        SuppressLocationPreload(harmony);
        SuppressTextureCachePurge(harmony);
        SuppressStabilizer(harmony);
        SuppressBackgroundTickThrottler(harmony);
        RecordPreservedMods();
        Applied = true;
    }

    public string GetStatus()
    {
        string disabled = DisabledFeatures.Count == 0
            ? "none"
            : string.Join(",", DisabledFeatures.OrderBy(value => value, StringComparer.Ordinal));
        string preserved = PreservedFeatures.Count == 0
            ? "none"
            : string.Join(",", PreservedFeatures.OrderBy(value => value, StringComparer.Ordinal));
        return $"[ZEROXPATCH COMPATIBILITY STATUS] applied={Applied}, disabled={disabled}, preserved={preserved}, policy=unsafe-overlap-retired-safe-independent-paths-preserved-single-startup-check.";
    }

    private void SuppressLocationPreload(Harmony harmony)
    {
        if (!Helper.ModRegistry.IsLoaded(LocationPreloadId))
            return;

        IMod? mod = GetLoadedMod(LocationPreloadId);
        int ownedPatches = RemoveHarmonyPatches(harmony, LocationPreloadId);
        HandlerRetirement result = RetireHandlers(
            mod,
            harmony,
            "LocationPreload.ModEntry",
            [
                new("GameLoop", "GameLaunched", "OnGameLaunched"),
                new("GameLoop", "DayStarted", "OnDayStarted"),
                new("Player", "Warped", "OnWarped"),
                new("GameLoop", "UpdateTicked", "OnUpdateTicked")
            ],
            ["OnDayStarted", "OnWarped", "OnUpdateTicked", "ProcessPreloadQueue"],
            ["OnDayStarted", "OnWarped", "OnUpdateTicked", "ProcessPreloadQueue"]
        );
        bool configDisabled = TrySetConfigBoolean(mod, "Enabled", false);
        if (!result.Safe)
        {
            Config.EnableCompiledMapCache = false;
            Config.EnableBackgroundMapPreparation = false;
            Config.EnableDeferredNonCurrentTileSheets = false;
        }

        DisabledFeatures.Add(LocationPreloadId);
        Monitor.Log(
            $"[COMPATIBILITY] retired {LocationPreloadId} map preloading because it overlaps the native map/cache lifecycle; removedHarmonyPatches={ownedPatches}, removedEvents={result.RemovedEvents}, fallbackPatches={result.FallbackPatches}, configDisabled={configDisabled}, retiredSafely={result.Safe}, sloCompiledMapCache={(Config.EnableCompiledMapCache ? "preserved" : "fail-closed")}, sloBackgroundMapPreparation=retired.",
            result.Safe ? LogLevel.Info : LogLevel.Warn
        );
    }

    private void SuppressTextureCachePurge(Harmony harmony)
    {
        if (!Helper.ModRegistry.IsLoaded(TextureCachePurgeId))
            return;

        IMod? mod = GetLoadedMod(TextureCachePurgeId);
        int ownedPatches = RemoveHarmonyPatches(harmony, TextureCachePurgeId);
        HandlerRetirement result = RetireHandlers(
            mod,
            harmony,
            "TextureCachePurge.ModEntry",
            [
                new("GameLoop", "GameLaunched", "OnGameLaunched"),
                new("Input", "ButtonPressed", "OnButtonPressed"),
                new("GameLoop", "DayEnding", "OnDayEnding"),
                new("GameLoop", "UpdateTicked", "OnUpdateTicked")
            ],
            ["OnButtonPressed", "OnDayEnding", "OnUpdateTicked", "PerformCacheClear"],
            ["OnButtonPressed", "OnDayEnding", "OnUpdateTicked", "PerformCacheClear"]
        );
        bool autoSleepDisabled = TrySetConfigBoolean(mod, "AutoClearAtSleep", false);
        bool ramThresholdDisabled = TrySetConfigBoolean(mod, "EnableRamThreshold", false);
        if (!result.Safe)
        {
            Config.EnableDecodedImageCache = false;
            Config.EnableBackgroundImagePreparation = false;
        }

        DisabledFeatures.Add(TextureCachePurgeId);
        Monitor.Log(
            $"[COMPATIBILITY] retired {TextureCachePurgeId} texture invalidation and forced-GC paths because they can invalidate live assets during SLO image/map use; removedHarmonyPatches={ownedPatches}, removedEvents={result.RemovedEvents}, fallbackPatches={result.FallbackPatches}, autoSleepDisabled={autoSleepDisabled}, ramThresholdDisabled={ramThresholdDisabled}, retiredSafely={result.Safe}, sloDecodedImageCache={(Config.EnableDecodedImageCache ? "preserved" : "fail-closed")}, sloBackgroundImagePreparation=configured={Config.EnableBackgroundImagePreparation}.",
            result.Safe ? LogLevel.Info : LogLevel.Warn
        );
    }

    private void SuppressStabilizer(Harmony harmony)
    {
        if (!Helper.ModRegistry.IsLoaded(StabilizerId))
            return;

        IMod? mod = GetLoadedMod(StabilizerId);
        int ownedPatches = RemoveHarmonyPatches(harmony, StabilizerId);
        HandlerRetirement result = RetireHandlers(
            mod,
            harmony,
            "StardewStabilizer.ModEntry",
            [
                new("GameLoop", "GameLaunched", "OnGameLaunched"),
                new("GameLoop", "SaveLoaded", "OnSaveLoaded"),
                new("GameLoop", "DayStarted", "OnDayStarted"),
                new("GameLoop", "ReturnedToTitle", "OnReturnedToTitle"),
                new("GameLoop", "OneSecondUpdateTicked", "OnOneSecondUpdateTicked"),
                new("Input", "ButtonsChanged", "OnButtonsChanged"),
                new("Display", "RenderedHud", "OnRenderedHud")
            ],
            [
                "OnSaveLoaded",
                "OnDayStarted",
                "OnReturnedToTitle",
                "OnOneSecondUpdateTicked",
                "OnButtonsChanged",
                "OnRenderedHud",
                "OnCmdSoftClean",
                "OnCmdHardClean",
                "RunSoftCleanup",
                "RunHardCleanup"
            ],
            [
                "OnSaveLoaded",
                "OnDayStarted",
                "OnReturnedToTitle",
                "OnOneSecondUpdateTicked",
                "OnButtonsChanged",
                "OnRenderedHud",
                "RunSoftCleanup",
                "RunHardCleanup"
            ]
        );
        bool enabledDisabled = TrySetConfigBoolean(mod, "Enabled", false);
        bool automaticCleanupDisabled = TrySetConfigBoolean(mod, "AutoCleanup", false);
        if (!result.Safe)
            Config.EnableFastWarpTransitions = false;

        DisabledFeatures.Add(StabilizerId);
        Monitor.Log(
            $"[COMPATIBILITY] retired {StabilizerId} automatic/manual GC and working-set cleanup because it can interrupt SLO image preparation or Warp timing; removedHarmonyPatches={ownedPatches}, removedEvents={result.RemovedEvents}, fallbackPatches={result.FallbackPatches}, enabledDisabled={enabledDisabled}, automaticCleanupDisabled={automaticCleanupDisabled}, retiredSafely={result.Safe}, sloFastWarp={(Config.EnableFastWarpTransitions ? "preserved" : "fail-closed") }.",
            result.Safe ? LogLevel.Info : LogLevel.Warn
        );
    }

    private void SuppressBackgroundTickThrottler(Harmony harmony)
    {
        if (!Helper.ModRegistry.IsLoaded(BackgroundTickThrottlerId))
            return;

        IMod? mod = GetLoadedMod(BackgroundTickThrottlerId);
        int ownedPatches = RemoveHarmonyPatches(harmony, BackgroundTickThrottlerId);
        HandlerRetirement result = RetireHandlers(
            mod,
            harmony,
            "BackgroundTickThrottler.ModEntry",
            [
                new("GameLoop", "GameLaunched", "OnGameLaunched"),
                new("GameLoop", "UpdateTicked", "OnUpdateTicked")
            ],
            ["OnUpdateTicked"],
            ["OnUpdateTicked"]
        );
        bool enabledDisabled = TrySetConfigBoolean(mod, "Enabled", false);
        if (!result.Safe)
        {
            Config.EnableBackgroundFilePrefetch = false;
            Config.EnableBackgroundMapPreparation = false;
            Config.EnableBackgroundImagePreparation = false;
        }

        DisabledFeatures.Add(BackgroundTickThrottlerId);
        Monitor.Log(
            $"[COMPATIBILITY] retired {BackgroundTickThrottlerId} NPC update throttling because it changes native NPC behavior and can break modded schedules; removedHarmonyPatches={ownedPatches}, removedEvents={result.RemovedEvents}, fallbackPatches={result.FallbackPatches}, enabledDisabled={enabledDisabled}, retiredSafely={result.Safe}, sloFilePrefetch={(Config.EnableBackgroundFilePrefetch ? "preserved" : "fail-closed")}, sloBackgroundMapPreparation=retired, sloBackgroundImagePreparation=configured={Config.EnableBackgroundImagePreparation}.",
            result.Safe ? LogLevel.Info : LogLevel.Warn
        );
    }

    private void RecordPreservedMods()
    {
        RecordPreserved(HighPriorityId, "process priority only; no SLO ownership overlap");
        RecordPreserved(CpuAffinityId, "process affinity only; retain the user's CPU scheduling choice");
        RecordPreserved(NpcMapLocationsPatchId, "NPC Map Locations-only update gate; no SLO map ownership overlap");
if (Helper.ModRegistry.IsLoaded(FasterMenuLoadId))
        {
            if (Helper.ModRegistry.IsLoaded(UiInfoSuiteId))
                Monitor.Log($"[COMPATIBILITY] preserved {FasterMenuLoadId}; UI Info Suite 2 is present and the other mod self-disables its lazy menu behavior.", LogLevel.Info);
            else
                Monitor.Log($"[COMPATIBILITY] preserved {FasterMenuLoadId}; SLO save-menu and Warp patches target different methods.", LogLevel.Info);
            PreservedFeatures.Add(FasterMenuLoadId);
        }
    }

    private void RecordPreserved(string modId, string reason)
    {
        if (!Helper.ModRegistry.IsLoaded(modId))
            return;

        PreservedFeatures.Add(modId);
        Monitor.Log($"[COMPATIBILITY] preserved {modId}: {reason}.", LogLevel.Info);
    }

    private HandlerRetirement RetireHandlers(
        IMod? mod,
        Harmony harmony,
        string typeName,
        EventHandlerSpec[] events,
        string[] fallbackMethods,
        string[] requiredMethods
    )
    {
        HashSet<string> retired = new(StringComparer.Ordinal);
        int removedEvents = 0;
        if (mod is not null)
        {
            foreach (EventHandlerSpec spec in events)
            {
                if (TryUnregisterEventHandler(mod, spec))
                {
                    removedEvents++;
                    retired.Add(spec.MethodName);
                }
            }
        }

        int fallbackPatches = 0;
        foreach (string methodName in fallbackMethods.Distinct(StringComparer.Ordinal))
        {
            if (PatchVoidHandler(harmony, typeName, methodName) > 0)
            {
                fallbackPatches++;
                retired.Add(methodName);
            }
        }

        bool safe = requiredMethods.All(retired.Contains);
        return new HandlerRetirement(removedEvents, fallbackPatches, safe);
    }

    private IMod? GetLoadedMod(string modId)
    {
        IModInfo? info = Helper.ModRegistry.Get(modId);
        if (info is null)
            return null;

        try
        {
            PropertyInfo? property = info.GetType().GetProperty(
                "Mod",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic
            );
            return property?.GetValue(info) as IMod;
        }
        catch (Exception ex) when (ex is MemberAccessException or TargetInvocationException)
        {
            Monitor.Log($"[COMPATIBILITY] couldn't access loaded mod instance for {modId}: {ex.GetType().Name}; Harmony/event fallbacks will be used.", LogLevel.Warn);
            return null;
        }
    }

    private static bool TryUnregisterEventHandler(IMod mod, EventHandlerSpec spec)
    {
        try
        {
            IModHelper helper = mod.Helper;
            PropertyInfo? groupProperty = typeof(IModEvents).GetProperty(spec.EventGroup);
            object? eventGroup = groupProperty?.GetValue(helper.Events);
            EventInfo? eventInfo = groupProperty?.PropertyType.GetEvent(spec.EventName);
            MethodInfo? removeMethod = eventInfo?.GetRemoveMethod(nonPublic: true);
            Type? handlerType = eventInfo?.EventHandlerType;
            MethodInfo? handlerMethod = AccessTools.Method(mod.GetType(), spec.MethodName);
            if (eventGroup is null || removeMethod is null || handlerType is null || handlerMethod is null)
                return false;

            Delegate handler = handlerMethod.CreateDelegate(handlerType, mod);
            removeMethod.Invoke(eventGroup, [handler]);
            return true;
        }
        catch (Exception ex) when (
            ex is ArgumentException
            or InvalidOperationException
            or MemberAccessException
            or TargetInvocationException
            or NotSupportedException
        )
        {
            return false;
        }
    }

    private int RemoveHarmonyPatches(Harmony harmony, string ownerId)
    {
        int ownedPatches = 0;
        try
        {
            ownedPatches = Harmony.GetAllPatchedMethods()
                .Count(method => Harmony.GetPatchInfo(method)?.Owners.Contains(ownerId, StringComparer.Ordinal) == true);
            harmony.UnpatchAll(ownerId);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            Monitor.Log($"[COMPATIBILITY] couldn't remove Harmony owner {ownerId}: {ex.GetType().Name}; fail-closed paths will remain active.", LogLevel.Warn);
        }

        return ownedPatches;
    }

    private int PatchVoidHandler(Harmony harmony, string typeName, string methodName)
    {
        try
        {
            Type? type = AccessTools.TypeByName(typeName);
            MethodInfo? method = type is null ? null : AccessTools.Method(type, methodName);
            if (method is null || method.ReturnType != typeof(void))
                return 0;

            harmony.Patch(
                method,
                prefix: new HarmonyMethod(AccessTools.Method(typeof(ZeroXPatchCompatibility), nameof(SkipVoidHandler)))
            );
            return 1;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or MemberAccessException)
        {
            Monitor.Log($"[COMPATIBILITY] couldn't install fallback for {typeName}.{methodName}: {ex.GetType().Name}.", LogLevel.Warn);
            return 0;
        }
    }

    private static bool TrySetConfigBoolean(IMod? mod, string propertyName, bool value)
    {
        if (mod is null)
            return false;

        try
        {
            FieldInfo? configField = AccessTools.Field(mod.GetType(), "Config");
            object? config = configField?.GetValue(mod);
            PropertyInfo? property = config?.GetType().GetProperty(
                propertyName,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic
            );
            if (property?.PropertyType != typeof(bool) || !property.CanWrite)
                return false;

            property.SetValue(config, value);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or MemberAccessException)
        {
            return false;
        }
    }

    private static bool SkipVoidHandler()
    {
        return false;
    }

    private readonly record struct EventHandlerSpec(string EventGroup, string EventName, string MethodName);

    private readonly record struct HandlerRetirement(int RemovedEvents, int FallbackPatches, bool Safe);
}
