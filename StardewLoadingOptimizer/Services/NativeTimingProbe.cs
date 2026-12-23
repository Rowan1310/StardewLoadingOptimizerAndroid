
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Audio;
using StardewValley.Pathfinding;
using StardewValley.Network;
using xTile;
using xTile.Display;

namespace StardewLoadingOptimizer.Services;

internal sealed class NativeTimingProbe
{
    private static NativeTimingProbe? Instance;

    private readonly ModConfig Config;
    private readonly MultiplayerSessionState Session;
    private readonly ConcurrentQueue<WorkerMessage> Messages = new();
    private readonly ConcurrentDictionary<string, PhaseAggregate> Aggregates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<ContentPatcherHotspotKey, PhaseAggregate> ContentPatcherHotspots = new();
    private readonly HashSet<string> PatchedMethodKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> UnavailableMarkers = new(StringComparer.Ordinal);
    private int PatchedMethods;
    private int ContentPatcherPatchUpdateMethods;
    private long MarkerSequence;

    [ThreadStatic]
    private static Stack<ContentPatcherScopeState>? ContentPatcherScopes;

    public NativeTimingProbe(ModConfig config, MultiplayerSessionState session)
    {
        Config = config;
        Session = session;
    }

    public void Apply(Harmony harmony)
    {
        if (!Config.EnableDetailedDiagnostics)
        {
            Messages.Enqueue(new WorkerMessage(
                "[NATIVE PROBE] detailed diagnostics are disabled; no native or multiplayer markers were registered.",
                LogLevel.Debug
            ));
            return;
        }

        Instance = this;
        Patch(harmony, AccessTools.Method(typeof(SaveGame), nameof(SaveGame.Load), [typeof(string)]));
        Patch(harmony, AccessTools.Method(typeof(SaveGame), nameof(SaveGame.TryReadSaveFile), [typeof(string), typeof(string), typeof(string).MakeByRefType()]));
        Patch(harmony, AccessTools.Method(typeof(SaveGame), nameof(SaveGame.loadDataToFarmer), [typeof(Farmer)]));
        Patch(harmony, AccessTools.Method(typeof(SaveGame), nameof(SaveGame.loadDataToLocations), [typeof(List<GameLocation>)]));
        Patch(harmony, AccessTools.Method(typeof(Game1), nameof(Game1.loadForNewGame), [typeof(bool)]));
        Patch(harmony, AccessTools.Method(typeof(Game1), "resetVariables", Type.EmptyTypes));
        Patch(harmony, AccessTools.Method(typeof(Game1), nameof(Game1.AddLocations), Type.EmptyTypes));
        Patch(harmony, AccessTools.Method(typeof(Game1), nameof(Game1.setGraphicsForSeason), [typeof(bool)]));
        Patch(harmony, AccessTools.Method(typeof(Game1), "performWarpFarmer", [typeof(LocationRequest), typeof(int), typeof(int), typeof(int)]));
        Patch(harmony, AccessTools.Method(typeof(Game1), "onFadeToBlackComplete", Type.EmptyTypes));
        Patch(harmony, AccessTools.Method(typeof(GameLocation), nameof(GameLocation.loadMap), [typeof(string), typeof(bool)]));
        Patch(harmony, AccessTools.Method(typeof(GameLocation), nameof(GameLocation.AddDefaultBuildings), [typeof(bool)]));
        Patch(harmony, AccessTools.Method(typeof(GameLocation), nameof(GameLocation.resetForPlayerEntry), Type.EmptyTypes));
        Patch(harmony, AccessTools.Method(typeof(GameLocation), "resetSharedState", Type.EmptyTypes));
        Patch(harmony, AccessTools.Method(typeof(GameLocation), "resetLocalState", Type.EmptyTypes));
        Patch(harmony, AccessTools.Method(typeof(GameLocation), nameof(GameLocation.cleanupBeforePlayerExit), Type.EmptyTypes));
        Patch(harmony, AccessTools.Method(typeof(GameLocation), nameof(GameLocation.MakeMapModifications), [typeof(bool)]));
        Patch(harmony, AccessTools.Method(typeof(Farm), nameof(Farm.AddDefaultBuildings), [typeof(bool)]));
        Patch(harmony, AccessTools.Method(typeof(Farm), "onNewGame", Type.EmptyTypes));
        Patch(harmony, AccessTools.Method(typeof(Farm), "resetSharedState", Type.EmptyTypes));
        Patch(harmony, AccessTools.Method(typeof(Farm), "resetLocalState", Type.EmptyTypes));
        Patch(harmony, AccessTools.Method(typeof(Farm), nameof(Farm.MakeMapModifications), [typeof(bool)]));
        Patch(harmony, AccessTools.Method(typeof(WarpPathfindingCache), nameof(WarpPathfindingCache.PopulateCache), Type.EmptyTypes));
        PatchByName(harmony, "StardewModdingAPI.Framework.SModHooks", "SaveAddedLocations");
        Patch(harmony, AccessTools.Method(typeof(Map), nameof(Map.LoadTileSheets), [typeof(IDisplayDevice)]));
        Type? tmxFormatType = AccessTools.TypeByName("TMXTile.TMXFormat");
        Patch(harmony, tmxFormatType is null ? null : AccessTools.Method(tmxFormatType, "Load", [typeof(Stream)]));
        PatchOptionalMarker(
            harmony,
            AccessTools.Method(typeof(LocationRequest), nameof(LocationRequest.Loaded), [typeof(GameLocation)]),
            "LocationRequest.Loaded"
        );
        PatchOptionalMarker(
            harmony,
            AccessTools.Method(typeof(LocationRequest), nameof(LocationRequest.Warped), [typeof(GameLocation)]),
            "LocationRequest.Warped"
        );
        PatchOptionalMarker(
            harmony,
            AccessTools.Method(typeof(Game1), "notifyServerOfWarp", [typeof(bool)]),
            "Game1.notifyServerOfWarp"
        );
        PatchOptionalMarker(
            harmony,
            AccessTools.Method(typeof(Multiplayer), "readActiveLocation", [typeof(IncomingMessage)]),
            "Multiplayer.readActiveLocation"
        );

        Messages.Enqueue(new WorkerMessage($"[NATIVE PROBE] patchedMethods={PatchedMethods}.", LogLevel.Info));
    }

    public void ApplyOptionalModPatches(Harmony harmony)
    {
        if (!Config.EnableDetailedDiagnostics)
            return;

        PatchByName(harmony, "ContentPatcher.Framework.ScreenManager", "Initialize");
        PatchByName(harmony, "ContentPatcher.Framework.ScreenManager", "LoadContentPacks");
        PatchByName(harmony, "ContentPatcher.Framework.ScreenManager", "OnWarped");
        PatchByName(harmony, "ContentPatcher.Framework.ScreenManager", "UpdateContext");
        PatchContentPatcherScope(harmony, "ContentPatcher.Framework.PatchManager", "UpdateContext");
        PatchByName(harmony, "ContentPatcher.Framework.PatchManager", "GetPatchesToUpdate");
        PatchByName(harmony, "ContentPatcher.Framework.TokenManager", "UpdateContext");
        PatchContentPatcherScope(harmony, "ContentPatcher.Framework.PatchLoader", "LoadPatches");
        PatchContentPatcherScope(harmony, "ContentPatcher.Framework.PatchManager", "Add");
        ContentPatcherPatchUpdateMethods = PatchContentPatcherPatchImplementations(harmony);
        PatchByName(harmony, "StardewValley.Audio.AudioCueModificationManager", "ApplyAllCueModifications");
        PatchByName(harmony, "StardewValley.Audio.AudioCueModificationManager", "ApplyCueModification");
        PatchByName(harmony, "StardewValley.SoundBankWrapper", "AddCue");
        PatchByName(harmony, "StardewValley.Locations.Town", "getMapLoader");
        Type? gameContentHelper = AccessTools.TypeByName("StardewModdingAPI.Framework.ModHelpers.GameContentHelper");
        Patch(harmony, gameContentHelper is null ? null : AccessTools.Method(gameContentHelper, "InvalidateCache", [typeof(Func<IAssetInfo, bool>)]));
        Messages.Enqueue(new WorkerMessage($"[OPTIONAL NATIVE PROBE] patchedMethods={PatchedMethods}, contentPatcherPatchUpdateMethods={ContentPatcherPatchUpdateMethods} after optional mods initialized.", LogLevel.Info));
    }

    public bool TryDequeueMessage(out WorkerMessage message)
    {
        return Messages.TryDequeue(out message);
    }

    public string GetStatus()
    {
        return $"[NATIVE PROBE STATUS] patchedMethods={PatchedMethods}, contentPatcherPatchUpdateMethods={ContentPatcherPatchUpdateMethods}, multiplayerMarkersUnavailable={UnavailableMarkers.Count}, pendingMessages={Messages.Count}, aggregatePhases={Aggregates.Count}, contentPatcherHotspots={ContentPatcherHotspots.Count}.";
    }

    public void RecordSmapiWarped(string? source, string? destination)
    {
        if (!Config.EnableDetailedDiagnostics)
            return;

        long sequence = Interlocked.Increment(ref MarkerSequence);
        Messages.Enqueue(new WorkerMessage(
            $"[NATIVE MARKER] role={Session.Role}, screen={GetScreenId()}, source={source ?? "unknown"}, destination={destination ?? "unknown"}, stage=SMAPI.Warped, sequence={sequence}, elapsed=0.0 ms.",
            LogLevel.Debug
        ));
    }

    public void FlushSummary(string reason)
    {
        PhaseSummary[] summaries = Aggregates
            .Select(pair => pair.Value.TakeSnapshot(pair.Key))
            .Where(summary => summary.Count > 0)
            .OrderByDescending(summary => summary.TotalMilliseconds)
            .ToArray();
        if (summaries.Length == 0)
            return;

        string phases = string.Join(", ", summaries.Select(summary => $"{summary.Name}:count={summary.Count},total={summary.TotalMilliseconds:F1}ms,max={summary.MaxMilliseconds:F1}ms"));
        Messages.Enqueue(new WorkerMessage($"[NATIVE SUMMARY] reason={reason}, phases={phases}.", LogLevel.Info));
        FlushContentPatcherHotspots(reason);
    }

    private void Patch(Harmony harmony, MethodInfo? original)
    {
        if (original is null)
        {
            Messages.Enqueue(new WorkerMessage("[NATIVE PROBE] A required method was not found; that phase will not be measured.", LogLevel.Warn));
            return;
        }

        if (!TryRegisterPatchedMethod(original))
            return;

        harmony.Patch(
            original,
            prefix: new HarmonyMethod(AccessTools.Method(typeof(NativeTimingProbe), nameof(GenericPrefix)))
            {
                priority = Priority.First
            },
            postfix: new HarmonyMethod(AccessTools.Method(typeof(NativeTimingProbe), nameof(GenericPostfix)))
            {
                priority = Priority.Last
            }
        );
    }

    private void PatchByName(Harmony harmony, string typeName, string methodName)
    {
        Type? type = AccessTools.TypeByName(typeName);
        if (type is null)
            return;
        Patch(harmony, AccessTools.Method(type, methodName));
    }

    private void PatchOptionalMarker(Harmony harmony, MethodInfo? original, string marker)
    {
        if (original is null)
        {
            lock (UnavailableMarkers)
            {
                if (UnavailableMarkers.Add(marker))
                {
                    Messages.Enqueue(new WorkerMessage(
                        $"[MULTIPLAYER MARKER UNAVAILABLE] marker={marker}, action=continue-without-marker.",
                        LogLevel.Warn
                    ));
                }
            }
            return;
        }

        Patch(harmony, original);
    }

    private void PatchContentPatcherScope(Harmony harmony, string typeName, string methodName)
    {
        Type? type = AccessTools.TypeByName(typeName);
        MethodInfo? original = type is null ? null : AccessTools.Method(type, methodName);
        if (original is null || !TryRegisterPatchedMethod(original))
            return;

        harmony.Patch(
            original,
            prefix: new HarmonyMethod(AccessTools.Method(typeof(NativeTimingProbe), nameof(ContentPatcherScopePrefix))) { priority = Priority.First },
            postfix: new HarmonyMethod(AccessTools.Method(typeof(NativeTimingProbe), nameof(ContentPatcherScopePostfix))) { priority = Priority.Last }
        );
    }

    private int PatchContentPatcherPatchImplementations(Harmony harmony)
    {
        int before = PatchedMethods;
        string[] typeNames =
        [
            "ContentPatcher.Framework.Patches.Patch",
            "ContentPatcher.Framework.Patches.EditDataPatch",
            "ContentPatcher.Framework.Patches.IncludePatch"
        ];
        foreach (string typeName in typeNames)
        {
            Type? type = AccessTools.TypeByName(typeName);
            if (type is null)
                continue;
            foreach (MethodInfo method in type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                         .Where(method => method.Name == "UpdateContext"))
            {
                PatchContentPatcherScope(harmony, method);
            }
        }
        return PatchedMethods - before;
    }

    private void PatchContentPatcherScope(Harmony harmony, MethodInfo original)
    {
        if (!TryRegisterPatchedMethod(original))
            return;
        harmony.Patch(
            original,
            prefix: new HarmonyMethod(AccessTools.Method(typeof(NativeTimingProbe), nameof(ContentPatcherScopePrefix))) { priority = Priority.First },
            postfix: new HarmonyMethod(AccessTools.Method(typeof(NativeTimingProbe), nameof(ContentPatcherScopePostfix))) { priority = Priority.Last }
        );
    }

    private bool TryRegisterPatchedMethod(MethodInfo original)
    {
        string key = original.Module.ModuleVersionId + ":" + original.MetadataToken;
        lock (PatchedMethodKeys)
        {
            if (!PatchedMethodKeys.Add(key))
                return false;
            PatchedMethods++;
            return true;
        }
    }

    private static void ContentPatcherScopePrefix(MethodBase __originalMethod, object? __instance, object[] __args, out ContentPatcherScopeState? __state)
    {
        NativeTimingProbe? probe = Instance;
        if (probe is null)
        {
            __state = null;
            return;
        }

        ContentPatcherHotspotKey key = probe.CreateContentPatcherScopeKey(__originalMethod, __instance, __args);
        __state = new ContentPatcherScopeState(Stopwatch.GetTimestamp(), key);
        (ContentPatcherScopes ??= new Stack<ContentPatcherScopeState>()).Push(__state);
    }

    private static void ContentPatcherScopePostfix(ContentPatcherScopeState? __state)
    {
        Instance?.CompleteContentPatcherScope(__state);
    }

    private void CompleteContentPatcherScope(ContentPatcherScopeState? state)
    {
        if (state is null || state.Completed)
            return;

        state.Completed = true;
        long elapsedTicks = Stopwatch.GetTimestamp() - state.Started;
        if (ContentPatcherScopes is { Count: > 0 } && ReferenceEquals(ContentPatcherScopes.Peek(), state))
        {
            ContentPatcherScopes.Pop();
            if (ContentPatcherScopes.Count > 0)
                ContentPatcherScopes.Peek().ChildTicks += elapsedTicks;
        }
        else
        {
            ContentPatcherScopes?.Clear();
        }

        long exclusiveTicks = Math.Max(0, elapsedTicks - state.ChildTicks);
        double milliseconds = exclusiveTicks * 1000d / Stopwatch.Frequency;
        ContentPatcherHotspotKey exclusiveKey = state.Key with { Scope = "scope-exclusive:" + state.Key.Scope };
        ContentPatcherHotspots
            .GetOrAdd(exclusiveKey, _ => new PhaseAggregate())
            .Add(milliseconds, string.Empty);
    }

    private ContentPatcherHotspotKey CreateContentPatcherScopeKey(MethodBase method, object? instance, object[] args)
    {
        string declaringType = method.DeclaringType?.FullName ?? string.Empty;
        bool isConcretePatchUpdate = declaringType.StartsWith("ContentPatcher.Framework.Patches.", StringComparison.Ordinal)
            && method.Name == "UpdateContext";
        string parentScope = ContentPatcherScopes is { Count: > 0 }
            ? ContentPatcherScopes.Peek().Key.Scope
            : "update-unknown";
        string scope = isConcretePatchUpdate
            ? (parentScope.StartsWith("patch-", StringComparison.Ordinal) ? parentScope : "patch-" + parentScope)
            : declaringType switch
        {
            "ContentPatcher.Framework.PatchLoader" when method.Name == "LoadPatches" => "load-patches",
            "ContentPatcher.Framework.PatchManager" when method.Name == "Add" => "add",
            "ContentPatcher.Framework.PatchManager" when method.Name == "UpdateContext" => "update-" + (GetArg<object>(args, 2)?.ToString() ?? "unknown"),
            _ => method.Name
        };
        ContentPatcherIdentity identity = isConcretePatchUpdate
            ? GetContentPatcherIdentity(instance)
            : args.Length > 0
            ? GetContentPatcherIdentity(args[0])
            : ContentPatcherIdentity.Empty;
        return new ContentPatcherHotspotKey(scope, identity.Pack, identity.PatchType);
    }

    private void FlushContentPatcherHotspots(string reason)
    {
        ContentPatcherHotspotSummary[] summaries = ContentPatcherHotspots
            .Select(pair => new ContentPatcherHotspotSummary(
                pair.Key,
                pair.Value.TakeSnapshot(pair.Key.Scope + ":" + pair.Key.Pack + ":" + pair.Key.PatchType)
            ))
            .Where(summary => summary.Value.Count > 0)
            .OrderByDescending(summary => summary.Value.TotalMilliseconds)
            .Take(Config.ContentPatcherHotspotSummaryLimit)
            .ToArray();
        if (summaries.Length == 0)
            return;

        string details = string.Join(
            " | ",
            summaries.Select(summary =>
                $"scope={summary.Key.Scope},pack={summary.Key.Pack},patch={summary.Key.PatchType},count={summary.Value.Count},total={summary.Value.TotalMilliseconds:F1}ms,max={summary.Value.MaxMilliseconds:F1}ms"
            )
        );
        Messages.Enqueue(new WorkerMessage(
            $"[CONTENT PATCHER HOTSPOTS] reason={reason}, top={details}.",
            LogLevel.Info
        ));
    }

    private static ContentPatcherIdentity GetContentPatcherIdentity(object? value)
    {
        if (value is null)
            return ContentPatcherIdentity.Empty;

        object? contentPack = GetMemberValue(value, "ContentPack") ?? value;
        object? manifest = GetMemberValue(contentPack, "Manifest");
        string pack = GetMemberValue(manifest, "UniqueID")?.ToString()
            ?? GetMemberValue(manifest, "Name")?.ToString()
            ?? "unknown";
        string patchType = GetMemberValue(value, "Type")?.ToString()
            ?? (value.GetType().FullName?.Contains("Patches.", StringComparison.Ordinal) == true
                ? value.GetType().Name
                : "all");
        return new ContentPatcherIdentity(SanitizeHotspotValue(pack), SanitizeHotspotValue(patchType));
    }

    private static object? GetMemberValue(object? instance, string name)
    {
        if (instance is null)
            return null;

        try
        {
            Type type = instance.GetType();
            PropertyInfo? property = type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (property is not null && property.GetIndexParameters().Length == 0)
                return property.GetValue(instance);
            FieldInfo? field = type.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            return field?.GetValue(instance);
        }
        catch
        {
            return null;
        }
    }

    private static string SanitizeHotspotValue(string value)
    {
        return value.Replace('|', '/').Replace(',', ';');
    }

    private static void GenericPrefix(MethodBase __originalMethod, object? __instance, object[] __args, out PhaseState __state)
    {
        NativeTimingProbe? probe = Instance;
        if (probe is null)
        {
            __state = default;
            return;
        }

        __state = probe.CreateState(__originalMethod, __instance, __args);
    }

    private static void GenericPostfix(PhaseState __state)
    {
        if (__state.Started == 0)
            return;
        Instance?.Record(__state);
    }

    private PhaseState CreateState(MethodBase method, object? instance, object[] args)
    {
        string name = method.Name;
        string phase = name;
        string detail = string.Empty;
        bool alwaysLog = false;

        if (method.DeclaringType == typeof(SaveGame))
        {
            switch (name)
            {
                case nameof(SaveGame.Load):
                    phase = "SaveLoadRequest";
                    detail = $"file={GetArg<string>(args, 0) ?? "unknown"}";
                    alwaysLog = true;
                    break;
                case nameof(SaveGame.TryReadSaveFile):
                {
                    phase = "SaveReadDeserialize";
                    string file = GetArg<string>(args, 0) ?? "unknown";
                    string? suffix = GetArg<string>(args, 1);
                    long bytes = GetSaveFileLength(file, suffix);
                    detail = $"file={file}, suffix={suffix ?? "(main)"}, bytes={bytes}";
                    alwaysLog = true;
                    break;
                }
                case nameof(SaveGame.loadDataToFarmer):
                {
                    phase = "LoadDataToFarmer";
                    Farmer? farmer = GetArg<Farmer>(args, 0);
                    detail = $"farmer={farmer?.Name ?? "unknown"}, items={farmer?.Items.Count ?? 0}";
                    alwaysLog = true;
                    break;
                }
                case nameof(SaveGame.loadDataToLocations):
                    phase = "LoadDataToLocations";
                    detail = $"locations={GetArg<List<GameLocation>>(args, 0)?.Count ?? 0}";
                    alwaysLog = true;
                    break;
            }
        }
        else if (method.DeclaringType == typeof(Game1))
        {
            if (name == nameof(Game1.loadForNewGame))
            {
                phase = "LoadForNewGame";
                detail = $"loadedGame={GetArg<bool>(args, 0)}";
                alwaysLog = true;
            }
            else if (name == "resetVariables")
            {
                phase = "LoadResetVariables";
                alwaysLog = true;
            }
            else if (name == nameof(Game1.AddLocations))
            {
                phase = "LoadAddLocations";
                alwaysLog = true;
            }
            else if (name == nameof(Game1.setGraphicsForSeason))
            {
                phase = "SetGraphicsForSeason";
                detail = $"onLoad={GetArg<bool>(args, 0)}, locations={Game1.locations.Count}";
                alwaysLog = true;
            }
            else if (name == "performWarpFarmer")
            {
                phase = "WarpRequest";
                LocationRequest? request = GetArg<LocationRequest>(args, 0);
                detail = $"source={Game1.currentLocation?.NameOrUniqueName ?? "unknown"}, destination={request?.Name ?? "unknown"}, locationReady={request?.Location is not null}, tile={GetArg<int>(args, 1)},{GetArg<int>(args, 2)}";
                alwaysLog = true;
            }
            else if (name == "onFadeToBlackComplete" && Game1.locationRequest is not null)
            {
                phase = "WarpCommit";
                detail = $"source={Game1.currentLocation?.NameOrUniqueName ?? "unknown"}, destination={Game1.locationRequest.Name}, locationReady={Game1.locationRequest.Location is not null}";
                alwaysLog = true;
            }
            else if (name == "onFadeToBlackComplete")
            {
                phase = "FadeCommitNonWarp";
            }
            else if (name == "notifyServerOfWarp")
            {
                phase = "Game1.notifyServerOfWarp";
                detail = $"needsLocationInfo={GetArg<bool>(args, 0)}, source={Game1.currentLocation?.NameOrUniqueName ?? "unknown"}, destination={Game1.locationRequest?.Name ?? "unknown"}";
                alwaysLog = true;
            }
        }
        else if (method.DeclaringType == typeof(LocationRequest))
        {
            LocationRequest? request = instance as LocationRequest;
            phase = name == nameof(LocationRequest.Loaded)
                ? "LocationRequest.Loaded"
                : name == nameof(LocationRequest.Warped)
                    ? "LocationRequest.Warped"
                    : name;
            detail = $"role={Session.Role}, source={Game1.currentLocation?.NameOrUniqueName ?? "unknown"}, destination={request?.Name ?? "unknown"}, clientBoundary={Game1.IsClient}";
            alwaysLog = true;
        }
        else if (method.DeclaringType == typeof(Multiplayer) && name == "readActiveLocation")
        {
            phase = "Multiplayer.readActiveLocation";
            detail = $"role={Session.Role}, source={Game1.currentLocation?.NameOrUniqueName ?? "unknown"}, destination={Game1.locationRequest?.Name ?? "unknown"}, clientBoundary={Game1.IsClient}";
            alwaysLog = true;
        }
        else if (instance is GameLocation location && method.DeclaringType is not null && typeof(GameLocation).IsAssignableFrom(method.DeclaringType))
        {
            detail = $"location={location.NameOrUniqueName}, mapPath={location.mapPath.Value ?? "(none)"}";
            if (name == nameof(GameLocation.loadMap))
            {
                phase = "GameLocationLoadMap";
                detail += $", requested={GetArg<string>(args, 0) ?? "unknown"}, force={GetArg<bool>(args, 1)}";
            }
            else if (name == nameof(GameLocation.resetForPlayerEntry))
                phase = "ResetForPlayerEntry";
            else if (name == nameof(GameLocation.AddDefaultBuildings))
                phase = method.DeclaringType == typeof(Farm) ? "FarmAddDefaultBuildings" : "AddDefaultBuildings";
            else if (name == "onNewGame" && method.DeclaringType == typeof(Farm))
                phase = "FarmOnNewGame";
            else if (name == "resetSharedState")
                phase = method.DeclaringType == typeof(Farm) ? "FarmResetSharedState" : "ResetSharedState";
            else if (name == "resetLocalState")
                phase = method.DeclaringType == typeof(Farm) ? "FarmResetLocalState" : "ResetLocalState";
            else if (name == nameof(GameLocation.cleanupBeforePlayerExit))
                phase = "CleanupBeforePlayerExit";
            else if (name == nameof(GameLocation.MakeMapModifications))
            {
                phase = method.DeclaringType == typeof(Farm) ? "FarmMakeMapModifications" : "MakeMapModifications";
                detail += $", force={GetArg<bool>(args, 0)}";
            }
        }
        else if (method.DeclaringType == typeof(WarpPathfindingCache) && name == nameof(WarpPathfindingCache.PopulateCache))
        {
            phase = "WarpPathfindingPopulateCache";
            alwaysLog = true;
        }
        else if (method.DeclaringType?.FullName == "StardewModdingAPI.Framework.SModHooks" && name == "SaveAddedLocations")
        {
            phase = "SmapiSaveAddedLocations";
            alwaysLog = true;
        }
        else if (method.DeclaringType == typeof(Map) && instance is Map map)
        {
            phase = "LoadTileSheets";
            string sources = string.Join("|", map.TileSheets.Take(6).Select(sheet => sheet.ImageSource));
            detail = $"tileSheets={map.TileSheets.Count}, sources={sources}";
        }
        else if (method.DeclaringType?.FullName == "ContentPatcher.Framework.ScreenManager")
        {
            if (name == "Initialize")
            {
                phase = "ContentPatcherScreenInitialize";
                alwaysLog = true;
            }
            else if (name == "LoadContentPacks")
            {
                phase = "ContentPatcherLoadContentPacks";
                alwaysLog = true;
            }
            else if (name == "OnWarped")
            {
                phase = "ContentPatcherOnWarped";
                detail = $"location={Game1.currentLocation?.NameOrUniqueName ?? "unknown"}";
                alwaysLog = true;
            }
            else if (name == "UpdateContext")
            {
                phase = "ContentPatcherScreenUpdateContext";
                detail = $"updateType={GetArg<object>(args, 0)?.ToString() ?? "unknown"}";
            }
        }
        else if (method.DeclaringType?.FullName == "ContentPatcher.Framework.PatchManager" && name == "UpdateContext")
        {
            phase = "ContentPatcherPatchUpdateContext";
            detail = $"updateType={GetArg<object>(args, 2)?.ToString() ?? "unknown"}";
        }
        else if (method.DeclaringType?.FullName == "ContentPatcher.Framework.PatchManager" && name == "GetPatchesToUpdate")
        {
            phase = "ContentPatcherSelectPatches";
            detail = $"updateType={GetArg<object>(args, 1)?.ToString() ?? "unknown"}";
        }
        else if (method.DeclaringType?.FullName == "ContentPatcher.Framework.TokenManager" && name == "UpdateContext")
        {
            phase = "ContentPatcherTokenUpdateContext";
        }
        else if (method.DeclaringType?.FullName == "StardewModdingAPI.Framework.ModHelpers.GameContentHelper" && name == "InvalidateCache")
        {
            phase = "GameContentInvalidatePredicate";
        }
        else if (method.DeclaringType?.FullName == "TMXTile.TMXFormat" && name == "Load")
        {
            phase = "TMXMapDecode";
            Stream? stream = GetArg<Stream>(args, 0);
            detail = $"stream={(stream as FileStream)?.Name ?? stream?.GetType().Name ?? "unknown"}";
        }
        else if (method.DeclaringType == typeof(AudioCueModificationManager))
        {
            if (name == nameof(AudioCueModificationManager.ApplyAllCueModifications))
            {
                phase = "AudioApplyAllCues";
                alwaysLog = true;
            }
            else if (name == nameof(AudioCueModificationManager.ApplyCueModification))
            {
                phase = "AudioApplyCue";
                detail = $"key={GetArg<string>(args, 0) ?? "unknown"}";
            }
        }
        else if (method.DeclaringType?.FullName == "StardewValley.SoundBankWrapper"
            && name == "AddCue")
        {
            phase = "AudioAddCue";
        }
        else if (method.DeclaringType?.FullName == "StardewValley.Locations.Town" && name == "getMapLoader")
        {
            phase = "TownGetMapLoader";
        }

        return new PhaseState(
            Stopwatch.GetTimestamp(),
            phase,
            detail,
            alwaysLog,
            GetScreenId(),
            Session.Role,
            Interlocked.Increment(ref MarkerSequence)
        );
    }

    private void Record(PhaseState state)
    {
        double milliseconds = (Stopwatch.GetTimestamp() - state.Started) * 1000d / Stopwatch.Frequency;
        Aggregates.GetOrAdd(state.Phase, _ => new PhaseAggregate()).Add(milliseconds, state.Detail);
        if (!state.AlwaysLog && milliseconds < Config.NativePhaseWarningMilliseconds)
            return;

        Messages.Enqueue(new WorkerMessage(
            $"[NATIVE PHASE] phase={state.Phase}, stage={state.Phase}, elapsed={milliseconds:F1} ms, role={state.Role}, screen={state.ScreenId}, sequence={state.Sequence}, {state.Detail}.",
            milliseconds >= Config.NativePhaseWarningMilliseconds ? LogLevel.Info : LogLevel.Debug
        ));
    }

    private static T? GetArg<T>(object[] args, int index)
    {
        if (index < 0 || index >= args.Length || args[index] is not T value)
            return default;
        return value;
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

    private static long GetSaveFileLength(string file, string? suffix)
    {
        try
        {
            string folder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "StardewValley",
                "Saves",
                file
            );
            string path = Path.Combine(folder, file + suffix);
            if (!File.Exists(path) && File.Exists(path + ".xml"))
                path += ".xml";
            return File.Exists(path) ? new FileInfo(path).Length : -1;
        }
        catch
        {
            return -1;
        }
    }

    private readonly record struct PhaseState(long Started, string Phase, string Detail, bool AlwaysLog, int ScreenId, string Role, long Sequence);

    private readonly record struct ContentPatcherHotspotKey(string Scope, string Pack, string PatchType);

    private readonly record struct ContentPatcherIdentity(string Pack, string PatchType)
    {
        public static ContentPatcherIdentity Empty { get; } = new("unknown", "all");
    }

    private sealed class ContentPatcherScopeState
    {
        public ContentPatcherScopeState(long started, ContentPatcherHotspotKey key)
        {
            Started = started;
            Key = key;
        }

        public long Started { get; }

        public ContentPatcherHotspotKey Key { get; }

        public long ChildTicks { get; set; }

        public bool Completed { get; set; }
    }

    private readonly record struct ContentPatcherHotspotSummary(ContentPatcherHotspotKey Key, PhaseSummary Value);

    private sealed class PhaseAggregate
    {
        private readonly object Sync = new();
        private long Count;
        private double TotalMilliseconds;
        private double MaxMilliseconds;
        private string MaxDetail = string.Empty;

        public void Add(double milliseconds, string detail)
        {
            lock (Sync)
            {
                Count++;
                TotalMilliseconds += milliseconds;
                if (milliseconds > MaxMilliseconds)
                {
                    MaxMilliseconds = milliseconds;
                    MaxDetail = detail;
                }
            }
        }

        public PhaseSummary TakeSnapshot(string name)
        {
            lock (Sync)
            {
                PhaseSummary result = new(name, Count, TotalMilliseconds, MaxMilliseconds, MaxDetail);
                Count = 0;
                TotalMilliseconds = 0;
                MaxMilliseconds = 0;
                MaxDetail = string.Empty;
                return result;
            }
        }
    }

    private readonly record struct PhaseSummary(string Name, long Count, double TotalMilliseconds, double MaxMilliseconds, string MaxDetail);
}
