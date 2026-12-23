using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using StardewModdingAPI;
using StardewModdingAPI.Events;

namespace StardewLoadingOptimizer.Services;

/// <summary>Retires the unsafe, overlapping Harmony and event behavior from Speedy Solutions when both mods are installed.</summary>
internal sealed class SpeedySolutionsCompatibility
{
    private const string SpeedySolutionsId = "SinZ.SpeedySolutions";
    private readonly IModHelper Helper;
    private readonly IMonitor Monitor;
    private bool Applied;

    public SpeedySolutionsCompatibility(IModHelper helper, IMonitor monitor)
    {
        Helper = helper;
        Monitor = monitor;
    }

    public void Apply(Harmony harmony)
    {
        SuppressIfLoaded(harmony);
    }

    public void SuppressIfLoaded(Harmony harmony)
    {
        if (Applied || !Helper.ModRegistry.IsLoaded(SpeedySolutionsId))
            return;

        int ownedPatches = Harmony.GetAllPatchedMethods()
            .Count(method => Harmony.GetPatchInfo(method)?.Owners.Contains(SpeedySolutionsId, StringComparer.Ordinal) == true);
        harmony.UnpatchAll(SpeedySolutionsId);

        int tbinSavingUnregistered = TryUnregisterStaticHandler(
            "SinZ.SpeedySolutions.TBinMapper",
            "GameLoop_Saving",
            "helper",
            "GameLoop",
            "Saving"
        );
        int audioReadyUnregistered = TryUnregisterStaticHandler(
            "SinZ.SpeedySolutions.AudioCueModifications",
            "Content_AssetReady",
            "helper",
            "Content",
            "AssetReady"
        );
        int unregisteredHandlers = tbinSavingUnregistered + audioReadyUnregistered;

        int fallbackHandlers = 0;
        fallbackHandlers += PatchVoidHandler(harmony, "SinZ.SpeedySolutions.ModEntry", "OnGameLaunched");
        if (tbinSavingUnregistered == 0)
            fallbackHandlers += PatchVoidHandler(harmony, "SinZ.SpeedySolutions.TBinMapper", "GameLoop_Saving");
        if (audioReadyUnregistered == 0)
            fallbackHandlers += PatchVoidHandler(harmony, "SinZ.SpeedySolutions.AudioCueModifications", "Content_AssetReady");

        Applied = true;
        Monitor.Log(
            $"[COMPATIBILITY] disabled {SpeedySolutionsId} behavior: removedHarmonyPatches={ownedPatches}, unregisteredEventHandlers={unregisteredHandlers}, fallbackEventHandlers={fallbackHandlers}, path=StardewLoadingOptimizer; no per-asset check, continuous patch scan, or per-frame Mod check is installed. fallback event handlers are low-frequency and extremely low overhead, not mathematically zero overhead.",
            LogLevel.Info
        );
    }

    private static int TryUnregisterStaticHandler(
        string typeName,
        string methodName,
        string helperFieldName,
        string eventGroupName,
        string eventName
    )
    {
        try
        {
            Type? type = AccessTools.TypeByName(typeName);
            FieldInfo? helperField = type is null ? null : AccessTools.Field(type, helperFieldName);
            MethodInfo? handlerMethod = type is null ? null : AccessTools.Method(type, methodName);
            if (helperField is null || handlerMethod is null)
                return 0;

            object? helper = helperField.GetValue(null);
            if (helper is null)
                return 0;

            object? modEvents = typeof(IModHelper).GetProperty(nameof(IModHelper.Events))?.GetValue(helper);
            PropertyInfo? groupProperty = typeof(IModEvents).GetProperty(eventGroupName);
            object? eventGroup = groupProperty?.GetValue(modEvents);
            EventInfo? eventInfo = groupProperty?.PropertyType.GetEvent(eventName);
            MethodInfo? removeMethod = eventInfo?.GetRemoveMethod(nonPublic: true);
            Type? handlerType = eventInfo?.EventHandlerType;
            if (eventGroup is null || removeMethod is null || handlerType is null)
                return 0;

            Delegate? handler = Delegate.CreateDelegate(handlerType, handlerMethod, throwOnBindFailure: true);
            if (handler is null)
                return 0;
            removeMethod.Invoke(eventGroup, [handler]);
            return 1;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or MemberAccessException or TargetInvocationException)
        {
            return 0;
        }
    }

    private static int PatchVoidHandler(Harmony harmony, string typeName, string methodName)
    {
        Type? type = AccessTools.TypeByName(typeName);
        MethodInfo? method = type is null ? null : AccessTools.Method(type, methodName);
        if (method is null || method.ReturnType != typeof(void))
            return 0;

        harmony.Patch(method, prefix: new HarmonyMethod(AccessTools.Method(typeof(SpeedySolutionsCompatibility), nameof(SkipVoidHandler))));
        return 1;
    }

    private static bool SkipVoidHandler()
    {
        return false;
    }
}
