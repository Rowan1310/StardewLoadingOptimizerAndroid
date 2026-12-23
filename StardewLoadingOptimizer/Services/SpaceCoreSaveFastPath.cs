using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Xml;
using HarmonyLib;
using StardewModdingAPI;
using StardewValley.SaveSerialization;

namespace StardewLoadingOptimizer.Services;

/// <summary>
/// Removes SpaceCore's full-save XmlDocument/OuterXml round trip only when its sidecar is confirmed empty.
/// All unknown and non-empty sidecars continue through SpaceCore's original deserializer.
/// </summary>
internal sealed class SpaceCoreSaveFastPath
{
    private const string SpaceCoreHarmonyId = "spacechase0.SpaceCore";
    private const string DefaultMainSidecarName = "spacecore-serialization.json";
    private const string DefaultFarmerSidecarName = "spacecore-serialization-farmer.json";

    private static SpaceCoreSaveFastPath? Instance;

    private readonly ModConfig Config;
    private readonly string SavesPath;
    private readonly ConcurrentQueue<WorkerMessage> Messages = new();
    private readonly ConcurrentDictionary<Type, Func<Stream, string, bool, object>> OriginalDeserializers = new();
    private FieldInfo? SerializerManagerField;
    private FieldInfo? LoadFileContextField;
    private string MainSidecarName = DefaultMainSidecarName;
    private string FarmerSidecarName = DefaultFarmerSidecarName;
    private int PatchedMethods;
    private int RewrittenCallSites;
    private long Candidates;
    private long Hits;
    private long MissingSidecarHits;
    private long EmptySidecarHits;
    private long NonEmptyFallbacks;
    private long UnknownFallbacks;
    private long DirectFailures;
    private long DirectMilliseconds;
    private long OriginalFallbackMilliseconds;

    public SpaceCoreSaveFastPath(string savesPath, ModConfig config)
    {
        SavesPath = savesPath;
        Config = config;
    }

    public void Apply(Harmony harmony)
    {
        Instance = this;
        if (!Config.EnableSpaceCoreEmptySidecarFastPath)
        {
            Messages.Enqueue(new WorkerMessage("[SPACECORE SAVE FAST PATH] enabled=False.", LogLevel.Info));
            return;
        }

        Type? patcherType = AccessTools.TypeByName("SpaceCore.Patches.SaveGamePatcher");
        MethodInfo? getTargets = patcherType is null ? null : AccessTools.Method(patcherType, "GetLoadEnumeratorMethods");
        MethodInfo? proxyDefinition = patcherType?.GetMethod("DeserializeProxy", BindingFlags.Static | BindingFlags.NonPublic);
        SerializerManagerField = patcherType?.GetField("SerializerManager", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        object? serializerManager = SerializerManagerField?.GetValue(null);
        if (serializerManager is not null)
            CaptureSerializerManagerContract(serializerManager.GetType(), serializerManager);

        if (getTargets is null || proxyDefinition is null)
        {
            Messages.Enqueue(new WorkerMessage(
                "[SPACECORE SAVE FAST PATH] SpaceCore serialization methods were not found; feature is inactive.",
                LogLevel.Info
            ));
            return;
        }

        MethodInfo transpiler = AccessTools.Method(typeof(SpaceCoreSaveFastPath), nameof(RewriteSpaceCoreDeserializeCall));
        IEnumerable<MethodBase> targets;
        try
        {
            targets = ((IEnumerable<MethodBase>?)getTargets.Invoke(null, null) ?? Array.Empty<MethodBase>())
                .Where(method => method is not null)
                .Distinct()
                .ToArray();
        }
        catch (Exception ex)
        {
            Messages.Enqueue(new WorkerMessage(
                $"[SPACECORE SAVE FAST PATH] couldn't enumerate SpaceCore load targets ({ex.GetBaseException().GetType().Name}); feature is inactive.",
                LogLevel.Warn
            ));
            return;
        }

        foreach (MethodBase target in targets)
        {
            harmony.Patch(
                target,
                transpiler: new HarmonyMethod(transpiler)
                {
                    priority = Priority.Last,
                    after = [SpaceCoreHarmonyId]
                }
            );
            PatchedMethods++;
        }

        Messages.Enqueue(new WorkerMessage(
            $"[SPACECORE SAVE FAST PATH] enabled=True, patchedMethods={PatchedMethods}, rewrittenCallSites={RewrittenCallSites}, contract=confirmed-empty-sidecar-only, execution=native-load-task.",
            RewrittenCallSites > 0 ? LogLevel.Info : LogLevel.Warn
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
        return $"[SPACECORE SAVE FAST PATH STATUS] enabled={Config.EnableSpaceCoreEmptySidecarFastPath}, patchedMethods={PatchedMethods}, rewrittenCallSites={RewrittenCallSites}, candidates={Candidates}, hits={Hits}, missingSidecarHits={MissingSidecarHits}, emptySidecarHits={EmptySidecarHits}, nonEmptyFallbacks={NonEmptyFallbacks}, unknownFallbacks={UnknownFallbacks}, directFailures={DirectFailures}, directDeserializeTime={DirectMilliseconds} ms, originalFallbackTime={OriginalFallbackMilliseconds} ms.";
    }

    public bool TryDequeueMessage(out WorkerMessage message)
    {
        return Messages.TryDequeue(out message);
    }

    private static IEnumerable<CodeInstruction> RewriteSpaceCoreDeserializeCall(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        SpaceCoreSaveFastPath? fastPath = Instance;
        if (fastPath is null)
            return instructions;

        List<CodeInstruction> rewritten = instructions.ToList();
        int replacements = 0;
        foreach (CodeInstruction instruction in rewritten)
        {
            if (instruction.opcode != System.Reflection.Emit.OpCodes.Call || instruction.operand is not MethodInfo method)
                continue;
            if (!method.IsGenericMethod || method.Name != "DeserializeProxy" || method.DeclaringType?.FullName != "SpaceCore.Patches.SaveGamePatcher")
                continue;

            Type[] genericArguments = method.GetGenericArguments();
            if (genericArguments.Length != 1)
                continue;

            Func<Stream, string, bool, object> originalDeserializer;
            try
            {
                originalDeserializer = (Func<Stream, string, bool, object>)method.CreateDelegate(typeof(Func<Stream, string, bool, object>));
            }
            catch
            {
                continue;
            }

            Type serializedType = genericArguments[0];
            fastPath.OriginalDeserializers[serializedType] = originalDeserializer;
            instruction.operand = AccessTools.Method(typeof(SpaceCoreSaveFastPath), nameof(DeserializeWithFastPath))
                .MakeGenericMethod(serializedType);
            replacements++;
        }

        if (replacements > 0)
        {
            Interlocked.Add(ref fastPath.RewrittenCallSites, replacements);
            fastPath.Messages.Enqueue(new WorkerMessage(
                $"[SPACECORE SAVE FAST PATH CALLSITE] method={original.DeclaringType?.FullName}.{original.Name}, replacements={replacements}.",
                LogLevel.Debug
            ));
        }
        return rewritten;
    }

    private static object DeserializeWithFastPath<T>(Stream stream, string farmerPath, bool fromSaveGame)
    {
        SpaceCoreSaveFastPath fastPath = Instance ?? throw new InvalidOperationException("SpaceCore fast path is not initialized.");
        Interlocked.Increment(ref fastPath.Candidates);
        if (!fastPath.TryResolveConfirmedEmptySidecar(farmerPath, fromSaveGame, out string sidecarPath, out EmptySidecarKind emptyKind))
            return fastPath.CallOriginal<T>(stream, farmerPath, fromSaveGame);

        Interlocked.Increment(ref fastPath.Hits);
        if (emptyKind == EmptySidecarKind.Missing)
            Interlocked.Increment(ref fastPath.MissingSidecarHits);
        else
            Interlocked.Increment(ref fastPath.EmptySidecarHits);

        long started = Stopwatch.GetTimestamp();
        try
        {
            using XmlReader reader = XmlReader.Create(stream, new XmlReaderSettings { CloseInput = false });
            object? result = SaveSerializer.GetSerializer(typeof(T)).Deserialize(reader);
            if (result is null)
                throw new InvalidDataException($"The {typeof(T).Name} serializer returned null.");
            double elapsed = GetElapsedMilliseconds(started);
            Interlocked.Add(ref fastPath.DirectMilliseconds, (long)Math.Round(elapsed));
            fastPath.Messages.Enqueue(new WorkerMessage(
                $"[SPACECORE SAVE FAST PATH HIT] type={typeof(T).Name}, sidecar={emptyKind.ToString().ToLowerInvariant()}, sidecarFile={Path.GetFileName(sidecarPath)}, streamBytes={TryGetStreamLength(stream)}, elapsed={elapsed:F1} ms.",
                LogLevel.Info
            ));
            return result;
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref fastPath.DirectFailures);
            if (stream.CanSeek)
            {
                try
                {
                    stream.Position = 0;
                }
                catch
                {
                }
            }
            fastPath.Messages.Enqueue(new WorkerMessage(
                $"[SPACECORE SAVE FAST PATH FALLBACK] type={typeof(T).Name}, reason=direct-{ex.GetType().Name}; retrying SpaceCore's original path.",
                LogLevel.Warn
            ));
            return fastPath.CallOriginal<T>(stream, farmerPath, fromSaveGame);
        }
    }

    private object CallOriginal<T>(Stream stream, string farmerPath, bool fromSaveGame)
    {
        if (!OriginalDeserializers.TryGetValue(typeof(T), out Func<Stream, string, bool, object>? original))
            throw new InvalidOperationException($"SpaceCore's original {typeof(T).Name} deserializer wasn't captured.");

        long started = Stopwatch.GetTimestamp();
        try
        {
            return original(stream, farmerPath, fromSaveGame);
        }
        finally
        {
            Interlocked.Add(ref OriginalFallbackMilliseconds, (long)Math.Round(GetElapsedMilliseconds(started)));
        }
    }

    private bool TryResolveConfirmedEmptySidecar(string farmerPath, bool fromSaveGame, out string sidecarPath, out EmptySidecarKind kind)
    {
        sidecarPath = string.Empty;
        kind = EmptySidecarKind.Unknown;
        try
        {
            if (fromSaveGame)
            {
                string? context = GetLoadFileContext();
                if (string.IsNullOrWhiteSpace(context))
                {
                    Interlocked.Increment(ref UnknownFallbacks);
                    return false;
                }
                sidecarPath = Path.Combine(SavesPath, context, MainSidecarName);
            }
            else
            {
                string? directory = string.IsNullOrWhiteSpace(farmerPath) ? null : Path.GetDirectoryName(farmerPath);
                if (string.IsNullOrWhiteSpace(directory))
                {
                    Interlocked.Increment(ref UnknownFallbacks);
                    return false;
                }
                sidecarPath = Path.Combine(directory, FarmerSidecarName);
            }

            if (!File.Exists(sidecarPath))
            {
                kind = EmptySidecarKind.Missing;
                return true;
            }

            FileInfo before = new(sidecarPath);
            before.Refresh();
            if (!before.Exists || before.Length > 64)
            {
                Interlocked.Increment(ref NonEmptyFallbacks);
                return false;
            }

            string value = File.ReadAllText(sidecarPath).Trim().TrimStart('\uFEFF');
            FileInfo after = new(sidecarPath);
            after.Refresh();
            if (!after.Exists || after.Length != before.Length || after.LastWriteTimeUtc != before.LastWriteTimeUtc)
            {
                Interlocked.Increment(ref UnknownFallbacks);
                return false;
            }

            if (value is "[]" or "null")
            {
                kind = EmptySidecarKind.EmptyArray;
                return true;
            }

            Interlocked.Increment(ref NonEmptyFallbacks);
            return false;
        }
        catch (IOException)
        {
            Interlocked.Increment(ref UnknownFallbacks);
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            Interlocked.Increment(ref UnknownFallbacks);
            return false;
        }
    }

    private string? GetLoadFileContext()
    {
        object? serializerManager = SerializerManagerField?.GetValue(null);
        if (serializerManager is null)
            return null;
        if (LoadFileContextField is null || LoadFileContextField.DeclaringType != serializerManager.GetType())
            CaptureSerializerManagerContract(serializerManager.GetType(), serializerManager);
        return LoadFileContextField?.GetValue(serializerManager) as string;
    }

    private void CaptureSerializerManagerContract(Type managerType, object serializerManager)
    {
        LoadFileContextField = managerType.GetField("LoadFileContext", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        MainSidecarName = managerType.GetField("Filename", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(serializerManager) as string
            ?? DefaultMainSidecarName;
        FarmerSidecarName = managerType.GetField("FarmerFilename", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(serializerManager) as string
            ?? DefaultFarmerSidecarName;
    }

    private static long TryGetStreamLength(Stream stream)
    {
        try
        {
            return stream.CanSeek ? stream.Length : -1;
        }
        catch
        {
            return -1;
        }
    }

    private static double GetElapsedMilliseconds(long started)
    {
        return (Stopwatch.GetTimestamp() - started) * 1000d / Stopwatch.Frequency;
    }

    private enum EmptySidecarKind
    {
        Unknown,
        Missing,
        EmptyArray
    }
}
