
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Serialization;
using HarmonyLib;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Quests;

namespace StardewLoadingOptimizer.Services;

/// <summary>
/// Preserves SpaceCore's serializer set and commit semantics, but constructs independent XmlSerializer
/// instances concurrently before publishing any of them. A reflection mismatch or construction failure
/// leaves SpaceCore's original sequential initializer fully in control.
/// </summary>
internal sealed class SpaceCoreSerializerParallelizer
{
    private const string SpaceCoreHarmonyId = "spacechase0.SpaceCore";
    private static readonly object SerializerGate = new();
    private static SpaceCoreSerializerParallelizer? Instance;

    private readonly ModConfig Config;
    private readonly ConcurrentQueue<WorkerMessage> Messages = new();
    private Type? ManagerType;
    private FieldInfo? InitializedField;
    private FieldInfo? HasPyTkField;
    private FieldInfo? SerializerDictionaryField;
    private FieldInfo? ModTypesField;
    private MethodInfo? NotifyPyTkMethod;
    private MethodInfo? InitializeAllMethod;
    private FieldInfo? SerializerManagerInstanceField;
    private SerializerDefinition[] Definitions = Array.Empty<SerializerDefinition>();
    private int PatchedMethods;
    private long Attempts;
    private long Successes;
    private long OriginalFallbacks;
    private long AlreadyInitialized;
    private long ConstructedSerializers;
    private long ParallelWallMilliseconds;
    private long ConstructionMilliseconds;

    public SpaceCoreSerializerParallelizer(ModConfig config)
    {
        Config = config;
    }

    public void Apply(Harmony harmony)
    {
        Instance = this;
        if (!Config.EnableSpaceCoreParallelSerializerInitialization)
        {
            Messages.Enqueue(new WorkerMessage("[SPACECORE PARALLEL SERIALIZERS] enabled=False.", LogLevel.Info));
            return;
        }

        if (!TryCaptureContract(out MethodInfo? initializeAll, out MethodInfo? initializeOne))
        {
            Messages.Enqueue(new WorkerMessage(
                "[SPACECORE PARALLEL SERIALIZERS] required SpaceCore 1.28.4 serializer contract was not found; original initialization remains active.",
                LogLevel.Info
            ));
            return;
        }

        harmony.Patch(
            initializeAll,
            prefix: new HarmonyMethod(AccessTools.Method(typeof(SpaceCoreSerializerParallelizer), nameof(InitializeAllPrefix)))
            {
                priority = Priority.First,
                before = [SpaceCoreHarmonyId]
            }
        );
        PatchedMethods++;

        harmony.Patch(
            initializeOne,
            prefix: new HarmonyMethod(AccessTools.Method(typeof(SpaceCoreSerializerParallelizer), nameof(InitializeOneLockPrefix)))
            {
                priority = Priority.First,
                before = [SpaceCoreHarmonyId]
            },
            finalizer: new HarmonyMethod(AccessTools.Method(typeof(SpaceCoreSerializerParallelizer), nameof(InitializeOneLockFinalizer)))
            {
                priority = Priority.Last,
                after = [SpaceCoreHarmonyId]
            }
        );
        PatchedMethods++;

        Messages.Enqueue(new WorkerMessage(
            $"[SPACECORE PARALLEL SERIALIZERS] enabled=True, patchedMethods={PatchedMethods}, definitions={Definitions.Length}, contract=same-types-and-extras+atomic-publish+original-fallback.",
            LogLevel.Info
        ));
    }

    public void Snapshot(string reason)
    {
        Messages.Enqueue(new WorkerMessage(
            GetStatus().Replace(" STATUS]", $" SNAPSHOT] reason={reason},", StringComparison.Ordinal),
            LogLevel.Info
        ));
    }

    public string GetStatus()
    {
        return $"[SPACECORE PARALLEL SERIALIZERS STATUS] enabled={Config.EnableSpaceCoreParallelSerializerInitialization}, patchedMethods={PatchedMethods}, attempts={Attempts}, successes={Successes}, originalFallbacks={OriginalFallbacks}, alreadyInitialized={AlreadyInitialized}, constructed={ConstructedSerializers}, parallelWallTime={ParallelWallMilliseconds} ms, summedConstructionTime={ConstructionMilliseconds} ms.";
    }

    public bool EnsureInitialized(string reason)
    {
        if (!Config.EnableSpaceCoreParallelSerializerInitialization)
            return GetSaveGameSerializer() is not null;

        try
        {
            object? manager = SerializerManagerInstanceField?.GetValue(null);
            if (manager is null || InitializeAllMethod is null || InitializedField is null)
            {
                Messages.Enqueue(new WorkerMessage(
                    $"[SPACECORE PARALLEL SERIALIZER EAGER] reason={reason}, ready=False, detail=manager-contract-unavailable; native trigger remains authoritative.",
                    LogLevel.Debug
                ));
                return false;
            }

            if (InitializedField.GetValue(manager) is not true)
                InitializeAllMethod.Invoke(manager, null);

            bool ready = InitializedField.GetValue(manager) is true && GetSaveGameSerializer() is not null;
            int modTypes = (ModTypesField?.GetValue(null) as List<Type>)?.Count ?? -1;
            Messages.Enqueue(new WorkerMessage(
                $"[SPACECORE PARALLEL SERIALIZER EAGER] reason={reason}, ready={ready}, modTypes={modTypes}, owner=SpaceCore.SerializerManager, action={(ready ? "published" : "native-trigger-fallback")}.",
                ready ? LogLevel.Info : LogLevel.Warn
            ));
            return ready;
        }
        catch (Exception ex)
        {
            Messages.Enqueue(new WorkerMessage(
                $"[SPACECORE PARALLEL SERIALIZER EAGER] reason={reason}, ready=False, detail={ex.GetBaseException().GetType().Name}:{ex.GetBaseException().Message}; native trigger remains authoritative.",
                LogLevel.Warn
            ));
            return false;
        }
    }

    public bool TryDequeueMessage(out WorkerMessage message)
    {
        return Messages.TryDequeue(out message);
    }

    private static object? GetSaveGameSerializer()
    {
        try
        {
            FieldInfo? field = AccessTools.Field(typeof(SaveGame), "serializer");
            return field?.GetValue(null);
        }
        catch
        {
            return null;
        }
    }

    private bool TryCaptureContract(out MethodInfo? initializeAll, out MethodInfo? initializeOne)
    {
        initializeAll = null;
        initializeOne = null;
        try
        {
            ManagerType = AccessTools.TypeByName("SpaceCore.Framework.SerializerManager");
            Type? spaceCoreType = AccessTools.TypeByName("SpaceCore.SpaceCore");
            if (ManagerType is null || spaceCoreType is null)
                return false;

            initializeAll = AccessTools.Method(ManagerType, "InitializeSerializers");
            initializeOne = AccessTools.Method(ManagerType, "InitializeSerializer", [typeof(Type), typeof(Type[])]);
            InitializedField = AccessTools.Field(ManagerType, "InitializedSerializers");
            HasPyTkField = AccessTools.Field(ManagerType, "HasPyTk");
            SerializerDictionaryField = AccessTools.Field(ManagerType, "serializersAlreadyDone");
            ModTypesField = AccessTools.Field(spaceCoreType, "ModTypes");
            NotifyPyTkMethod = AccessTools.Method(ManagerType, "NotifyPyTk", [typeof(XmlSerializer)]);
            InitializeAllMethod = initializeAll;

            Type? saveGamePatcherType = AccessTools.TypeByName("SpaceCore.Patches.SaveGamePatcher");
            SerializerManagerInstanceField = saveGamePatcherType is null
                ? null
                : AccessTools.Field(saveGamePatcherType, "SerializerManager");

            FieldInfo? mainTypes = AccessTools.Field(ManagerType, "VanillaMainTypes");
            FieldInfo? farmerTypes = AccessTools.Field(ManagerType, "VanillaFarmerTypes");
            FieldInfo? locationTypes = AccessTools.Field(ManagerType, "VanillaGameLocationTypes");
            FieldInfo? descriptionTypes = AccessTools.Field(ManagerType, "VanillaDescriptionElementTypes");
            FieldInfo? legacyDescriptionTypes = AccessTools.Field(ManagerType, "VanillaLegacyDescriptionElementTypes");

            if (initializeAll is null
                || initializeOne is null
                || InitializedField?.FieldType != typeof(bool)
                || HasPyTkField?.FieldType != typeof(bool)
                || SerializerDictionaryField?.FieldType != typeof(Dictionary<Type, XmlSerializer>)
                || ModTypesField is null
                || NotifyPyTkMethod is null
                || SerializerManagerInstanceField is null
                || mainTypes?.FieldType != typeof(Type[])
                || farmerTypes?.FieldType != typeof(Type[])
                || locationTypes?.FieldType != typeof(Type[])
                || descriptionTypes?.FieldType != typeof(Type[])
                || legacyDescriptionTypes?.FieldType != typeof(Type[]))
            {
                return false;
            }

            FieldInfo? mainSerializer = AccessTools.Field(typeof(SaveGame), "serializer");
            FieldInfo? farmerSerializer = AccessTools.Field(typeof(SaveGame), "farmerSerializer");
            FieldInfo? locationSerializer = AccessTools.Field(typeof(SaveGame), "locationSerializer");
            FieldInfo? descriptionElementSerializer = AccessTools.Field(typeof(SaveGame), "descriptionElementSerializer");
            FieldInfo? legacySerializer = AccessTools.Field(typeof(SaveGame), "legacyDescriptionElementSerializer");

            Definitions =
            [
                new SerializerDefinition(typeof(SaveGame), mainTypes, mainSerializer),
                new SerializerDefinition(typeof(Farmer), farmerTypes, farmerSerializer),
                new SerializerDefinition(typeof(GameLocation), locationTypes, locationSerializer),
                new SerializerDefinition(typeof(DescriptionElement), descriptionTypes, descriptionElementSerializer)
            ];

            if (Definitions.Any(definition => definition.TargetField is null) || legacySerializer is null)
                return false;

            Definitions[^1] = Definitions[^1] with
            {
                SecondaryTargetField = legacySerializer,
                SecondaryExtraTypesField = legacyDescriptionTypes
            };

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool InitializeAllPrefix(object __instance)
    {
        SpaceCoreSerializerParallelizer? owner = Instance;
        if (owner is null || owner.PatchedMethods == 0)
            return true;

        return owner.InitializeAll(__instance);
    }

    private bool InitializeAll(object manager)
    {
        Interlocked.Increment(ref Attempts);

        lock (SerializerGate)
        {
            try
            {
                if ((bool)(InitializedField?.GetValue(manager) ?? false))
                {
                    Interlocked.Increment(ref AlreadyInitialized);
                    return false;
                }

                List<Type>? modTypes = ModTypesField?.GetValue(null) as List<Type>;
                bool hasPyTk = (bool)(HasPyTkField?.GetValue(manager) ?? false);

                if (modTypes is null)
                    return FallBack("mod-types-unavailable");

                if (modTypes.Count == 0 && !hasPyTk)
                {
                    InitializedField!.SetValue(manager, true);
                    Interlocked.Increment(ref Successes);

                    Messages.Enqueue(new WorkerMessage(
                        "[SPACECORE PARALLEL SERIALIZER INIT] skipped: SpaceCore has no registered mod types and PyTK is absent.",
                        LogLevel.Debug
                    ));

                    return false;
                }

                Dictionary<Type, XmlSerializer>? serializers =
                    SerializerDictionaryField?.GetValue(manager) as Dictionary<Type, XmlSerializer>;

                if (serializers is null)
                    return FallBack("serializer-dictionary-unavailable");

                Type[] modTypeSnapshot = modTypes.ToArray();
                List<PreparedDefinition> prepared = new(Definitions.Length);

                foreach (SerializerDefinition definition in Definitions)
                {
                    if (serializers.TryGetValue(definition.BaseType, out XmlSerializer? existing))
                    {
                        prepared.Add(new PreparedDefinition(definition, existing, 0, IsNew: false));
                        continue;
                    }

                    Type[]? extras = definition.ExtraTypesField.GetValue(manager) as Type[];

                    if (extras is null)
                        return FallBack($"extra-types-unavailable:{definition.BaseType.Name}");

                    prepared.Add(new PreparedDefinition(
                        definition,
                        null,
                        0,
                        IsNew: true,
                        extras.Concat(modTypeSnapshot).ToArray()
                    ));
                }

                long wallStarted = Stopwatch.GetTimestamp();

                PreparedDefinition[] buildTargets = prepared
                    .Where(item => item.IsNew)
                    .ToArray();

                Task<PreparedDefinition>[] tasks = buildTargets
                    .Select(item => Task.Run(() => BuildSerializer(item)))
                    .ToArray();

                Task.WaitAll(tasks);

                Dictionary<Type, PreparedDefinition> built = tasks
                    .Select(task => task.Result)
                    .ToDictionary(item => item.Definition.BaseType);

                double wallElapsed = GetElapsedMilliseconds(wallStarted);

                for (int i = 0; i < prepared.Count; i++)
                {
                    PreparedDefinition item = prepared[i];

                    if (item.IsNew)
                        prepared[i] = built[item.Definition.BaseType];
                }

                foreach (PreparedDefinition item in prepared)
                {
                    XmlSerializer serializer = item.Serializer
                        ?? throw new InvalidOperationException(
                            $"No serializer was built for {item.Definition.BaseType.FullName}."
                        );

                    if (item.IsNew)
                    {
                        serializers.Add(item.Definition.BaseType, serializer);
                        NotifyPyTkMethod!.Invoke(manager, [serializer]);

                        Interlocked.Increment(ref ConstructedSerializers);
                        Interlocked.Add(
                            ref ConstructionMilliseconds,
                            (long)Math.Round(item.ElapsedMilliseconds)
                        );
                    }

                    item.Definition.TargetField!.SetValue(null, serializer);
                    item.Definition.SecondaryTargetField?.SetValue(null, serializer);
                }

                InitializedField!.SetValue(manager, true);

                Interlocked.Increment(ref Successes);
                Interlocked.Add(ref ParallelWallMilliseconds, (long)Math.Round(wallElapsed));

                string details = string.Join(
                    ",",
                    prepared.Select(item =>
                        $"{item.Definition.BaseType.Name}:{item.ElapsedMilliseconds:F1}ms:{(item.IsNew ? "new" : "cached")}"
                    )
                );

                Messages.Enqueue(new WorkerMessage(
                    $"[SPACECORE PARALLEL SERIALIZER INIT] success=True, modTypes={modTypeSnapshot.Length}, constructed={buildTargets.Length}, wall={wallElapsed:F1} ms, summed={prepared.Sum(item => item.ElapsedMilliseconds):F1} ms, details={details}, thread={Environment.CurrentManagedThreadId}.",
                    LogLevel.Info
                ));

                return false;
            }
            catch (Exception ex)
            {
                return FallBack(
                    $"{ex.GetBaseException().GetType().Name}:{ex.GetBaseException().Message}"
                );
            }
        }
    }

    private bool FallBack(string reason)
    {
        Interlocked.Increment(ref OriginalFallbacks);

        Messages.Enqueue(new WorkerMessage(
            $"[SPACECORE PARALLEL SERIALIZER FALLBACK] reason={reason}; SpaceCore's original sequential initializer will run.",
            LogLevel.Warn
        ));

        return true;
    }

    private static PreparedDefinition BuildSerializer(PreparedDefinition item)
    {
        long started = Stopwatch.GetTimestamp();

        XmlSerializer serializer = new(
            item.Definition.BaseType,
            item.ConstructorTypes!
        );

        return item with
        {
            Serializer = serializer,
            ElapsedMilliseconds = GetElapsedMilliseconds(started)
        };
    }

    private static void InitializeOneLockPrefix(ref bool __state)
    {
        Monitor.Enter(SerializerGate);
        __state = true;
    }

    private static Exception? InitializeOneLockFinalizer(Exception? __exception, bool __state)
    {
        if (__state)
            Monitor.Exit(SerializerGate);

        return __exception;
    }

    private static double GetElapsedMilliseconds(long started)
    {
        return (Stopwatch.GetTimestamp() - started) * 1000d / Stopwatch.Frequency;
    }

    private sealed record SerializerDefinition(
        Type BaseType,
        FieldInfo ExtraTypesField,
        FieldInfo? TargetField,
        FieldInfo? SecondaryTargetField = null,
        FieldInfo? SecondaryExtraTypesField = null
    );

    private sealed record PreparedDefinition(
        SerializerDefinition Definition,
        XmlSerializer? Serializer,
        double ElapsedMilliseconds,
        bool IsNew,
        Type[]? ConstructorTypes = null
    );
}
