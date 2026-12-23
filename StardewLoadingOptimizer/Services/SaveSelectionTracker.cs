using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using StardewModdingAPI;
using StardewValley;

namespace StardewLoadingOptimizer.Services;

/// <summary>
/// Tracks the user's actual save selection so the bounded raw-file prefetcher can prioritize it.
/// This class intentionally does not construct a SaveGame on a background thread: save deserialization
/// can synchronously request SMAPI content and deadlock while the game loader waits for that task.
/// </summary>
internal sealed class SaveSelectionTracker
{
    private static SaveSelectionTracker? Instance;

    private readonly string SavesPath;
    private readonly string SelectionStatePath;
    private readonly Action<string> OnSaveLoadStarting;
    private readonly ConcurrentQueue<WorkerMessage> Messages = new();
    private string? LastSelectedSave;
    private bool SelectionPersisted;
    private volatile string State = "idle";
    private long SelectionWrites;

    public SaveSelectionTracker(string savesPath, string stateDirectoryPath, Action<string> onSaveLoadStarting)
    {
        SavesPath = savesPath;
        SelectionStatePath = Path.Combine(stateDirectoryPath, "last-selected-save.txt");
        OnSaveLoadStarting = onSaveLoadStarting;
    }

    public void Apply(Harmony harmony)
    {
        Instance = this;
        MethodInfo? loadSave = AccessTools.Method(typeof(SaveGame), nameof(SaveGame.Load), [typeof(string)]);
        if (loadSave is null)
        {
            State = "patch-missing";
            Messages.Enqueue(new WorkerMessage("[SAVE PREFETCH] SaveGame.Load was not found; last-save tracking is disabled.", LogLevel.Warn));
            return;
        }

        harmony.Patch(
            loadSave,
            prefix: new HarmonyMethod(AccessTools.Method(typeof(SaveSelectionTracker), nameof(SaveGameLoadPrefix)))
            {
                priority = Priority.First
            }
        );
    }

    public string? ArmLastSelectedSave()
    {
        string[] candidates;
        try
        {
            candidates = FindValidSaveNames();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            State = "save-scan-failed";
            Messages.Enqueue(new WorkerMessage($"[SAVE PREFETCH ERROR] save scan failed: {ex.Message}", LogLevel.Warn));
            return null;
        }

        string? persisted = ReadLastSelectedSave();
        string? selected = persisted is null
            ? null
            : candidates.FirstOrDefault(name => name.Equals(persisted, StringComparison.OrdinalIgnoreCase));
        string source;
        if (selected is not null)
        {
            source = "last-selected";
            SelectionPersisted = true;
        }
        else if (candidates.Length == 1)
        {
            selected = candidates[0];
            source = persisted is null ? "only-save-bootstrap" : "missing-selection-only-save-fallback";
            SelectionPersisted = false;
        }
        else
        {
            LastSelectedSave = null;
            State = persisted is null ? "awaiting-first-selection" : "last-selection-missing";
            Messages.Enqueue(new WorkerMessage(
                persisted is null
                    ? $"[SAVE PREFETCH ARMED] no recorded selection among {candidates.Length} valid saves; the next actual selection will establish it."
                    : $"[SAVE PREFETCH ARMED] recorded save '{persisted}' is unavailable among {candidates.Length} valid saves; the next actual selection will replace it.",
                LogLevel.Info
            ));
            return null;
        }

        LastSelectedSave = selected;
        State = "raw-prefetch-armed";
        Messages.Enqueue(new WorkerMessage(
            $"[SAVE PREFETCH ARMED] file={selected}, source={source}, validSaves={candidates.Length}; only raw file-system cache warming is enabled.",
            LogLevel.Info
        ));
        return selected;
    }

    public void Clear(string reason)
    {
        State = "cleared";
        Messages.Enqueue(new WorkerMessage($"[SAVE PREFETCH CLEAR] reason={reason}.", LogLevel.Debug));
    }

    public string GetStatus()
    {
        return $"[SAVE PREFETCH STATUS] state={State}, selected={LastSelectedSave ?? "none"}, selectionWrites={SelectionWrites}, backgroundSaveObjects=disabled.";
    }

    public void Snapshot(string reason)
    {
        Messages.Enqueue(new WorkerMessage(GetStatus().Replace("[SAVE PREFETCH STATUS]", $"[SAVE PREFETCH SNAPSHOT] reason={reason},", StringComparison.Ordinal), LogLevel.Info));
    }

    public bool TryDequeueMessage(out WorkerMessage message)
    {
        return Messages.TryDequeue(out message);
    }

    private string[] FindValidSaveNames()
    {
        if (!Directory.Exists(SavesPath))
            return Array.Empty<string>();

        return new DirectoryInfo(SavesPath)
            .EnumerateDirectories()
            .Where(IsValidSaveDirectory)
            .Select(directory => directory.Name)
            .ToArray();
    }

    private static bool IsValidSaveDirectory(DirectoryInfo directory)
    {
        string path = Path.Combine(directory.FullName, directory.Name);
        return File.Exists(path) || File.Exists(path + ".xml");
    }

    private string? ReadLastSelectedSave()
    {
        try
        {
            if (!File.Exists(SelectionStatePath))
                return null;
            string value = File.ReadAllText(SelectionStatePath).Trim();
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Messages.Enqueue(new WorkerMessage($"[SAVE PREFETCH STATE] couldn't read last selection: {ex.Message}", LogLevel.Warn));
            return null;
        }
    }

    private void RecordSelectedSave(string file)
    {
        if (string.IsNullOrWhiteSpace(file) || !Path.GetFileName(file).Equals(file, StringComparison.Ordinal))
            return;
        if (SelectionPersisted && string.Equals(LastSelectedSave, file, StringComparison.OrdinalIgnoreCase))
            return;

        try
        {
            string? directory = Path.GetDirectoryName(SelectionStatePath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            string temporaryPath = SelectionStatePath + ".tmp";
            File.WriteAllText(temporaryPath, file);
            File.Move(temporaryPath, SelectionStatePath, overwrite: true);
            LastSelectedSave = file;
            SelectionPersisted = true;
            SelectionWrites++;
            State = "selection-recorded";
            Messages.Enqueue(new WorkerMessage($"[SAVE PREFETCH STATE] recorded last selected save={file}.", LogLevel.Info));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Messages.Enqueue(new WorkerMessage($"[SAVE PREFETCH STATE] couldn't persist selection={file}: {ex.Message}", LogLevel.Warn));
        }
    }

    private static void SaveGameLoadPrefix(string filename)
    {
        SaveSelectionTracker? tracker = Instance;
        if (tracker is null || string.IsNullOrWhiteSpace(filename) || !Path.GetFileName(filename).Equals(filename, StringComparison.Ordinal))
            return;

        tracker.OnSaveLoadStarting(filename);
        tracker.RecordSelectedSave(filename);
    }
}
