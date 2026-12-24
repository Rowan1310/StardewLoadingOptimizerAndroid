
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using HarmonyLib;
using StardewModdingAPI;
using StardewValley.Menus;

namespace StardewLoadingOptimizer.Services;

/// <summary>
/// Tracks the save slot selected in the native Load Game menu so the bounded raw-file
/// prefetcher can prioritize it. This does not intercept or replace Stardew's load pipeline.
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
    private int PatchedMethods;

    public SaveSelectionTracker(
        string savesPath,
        string stateDirectoryPath,
        Action<string> onSaveLoadStarting)
    {
        SavesPath = savesPath;
        SelectionStatePath = Path.Combine(
            stateDirectoryPath,
            "last-selected-save.txt"
        );

        OnSaveLoadStarting = onSaveLoadStarting;
    }

    public void Apply(Harmony harmony)
    {
        Instance = this;

        // Hook the actual UI action for the selected save slot.
        // The old SaveGame.getLoadEnumerator(string) lookup isn't present
        // in the Android API.
        var activate = AccessTools.Method(
            typeof(LoadGameMenu.SaveFileSlot),
            "Activate"
        );

        if (activate is null)
        {
            State = "patch-missing";

            Messages.Enqueue(new WorkerMessage(
                "[SAVE PREFETCH] LoadGameMenu.SaveFileSlot.Activate was not found; last-save tracking is disabled.",
                LogLevel.Warn
            ));

            return;
        }

        harmony.Patch(
            activate,
            prefix: new HarmonyMethod(
                AccessTools.Method(
                    typeof(SaveSelectionTracker),
                    nameof(SaveFileSlotActivatePrefix)
                )
            )
            {
                priority = Priority.First
            }
        );

        PatchedMethods = 1;
        State = "hook-installed";

        Messages.Enqueue(new WorkerMessage(
            "[SAVE PREFETCH] hook installed: LoadGameMenu.SaveFileSlot.Activate; native SaveGame.Load pipeline remains unchanged.",
            LogLevel.Info
        ));
    }

    public string? ArmLastSelectedSave()
    {
        string[] candidates;

        try
        {
            candidates = FindValidSaveNames();
        }
        catch (Exception ex) when (
            ex is IOException or UnauthorizedAccessException)
        {
            State = "save-scan-failed";

            Messages.Enqueue(new WorkerMessage(
                $"[SAVE PREFETCH ERROR] save scan failed: {ex.Message}",
                LogLevel.Warn
            ));

            return null;
        }

        string? persisted = ReadLastSelectedSave();

        string? selected = persisted is null
            ? null
            : candidates.FirstOrDefault(name =>
                name.Equals(
                    persisted,
                    StringComparison.OrdinalIgnoreCase
                )
            );

        string source;

        if (selected is not null)
        {
            source = "last-selected";
            SelectionPersisted = true;
        }
        else if (candidates.Length == 1)
        {
            selected = candidates[0];

            source = persisted is null
                ? "only-save-bootstrap"
                : "missing-selection-only-save-fallback";

            SelectionPersisted = false;
        }
        else
        {
            LastSelectedSave = null;

            State = persisted is null
                ? "awaiting-first-selection"
                : "last-selection-missing";

            Messages.Enqueue(new WorkerMessage(
                persisted is null
                    ? $"[SAVE PREFETCH ARMED] no recorded selection among {candidates.Length} valid saves; waiting for actual selection."
                    : $"[SAVE PREFETCH ARMED] recorded save '{persisted}' is unavailable among {candidates.Length} valid saves; waiting for actual selection.",
                LogLevel.Info
            ));

            return null;
        }

        LastSelectedSave = selected;
        State = "raw-prefetch-armed";

        Messages.Enqueue(new WorkerMessage(
            $"[SAVE PREFETCH ARMED] file={selected}, source={source}, validSaves={candidates.Length}; raw file-system cache warming only.",
            LogLevel.Info
        ));

        return selected;
    }

    public void Clear(string reason)
    {
        State = "cleared";

        Messages.Enqueue(new WorkerMessage(
            $"[SAVE PREFETCH CLEAR] reason={reason}.",
            LogLevel.Debug
        ));
    }

    public string GetStatus()
    {
        return
            $"[SAVE PREFETCH STATUS] state={State}, hook=LoadGameMenu.SaveFileSlot.Activate, patchedMethods={PatchedMethods}, selected={LastSelectedSave ?? "none"}, selectionWrites={SelectionWrites}, backgroundSaveObjects=disabled.";
    }

    public void Snapshot(string reason)
    {
        Messages.Enqueue(new WorkerMessage(
            GetStatus().Replace(
                "[SAVE PREFETCH STATUS]",
                $"[SAVE PREFETCH SNAPSHOT] reason={reason},",
                StringComparison.Ordinal
            ),
            LogLevel.Info
        ));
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
        string path = Path.Combine(
            directory.FullName,
            directory.Name
        );

        return File.Exists(path) || File.Exists(path + ".xml");
    }

    private string? ReadLastSelectedSave()
    {
        try
        {
            if (!File.Exists(SelectionStatePath))
                return null;

            string value = File.ReadAllText(SelectionStatePath).Trim();

            return string.IsNullOrWhiteSpace(value)
                ? null
                : value;
        }
        catch (Exception ex) when (
            ex is IOException or UnauthorizedAccessException)
        {
            Messages.Enqueue(new WorkerMessage(
                $"[SAVE PREFETCH STATE] couldn't read last selection: {ex.Message}",
                LogLevel.Warn
            ));

            return null;
        }
    }

    private void RecordSelectedSave(string file)
    {
        if (string.IsNullOrWhiteSpace(file))
            return;

        if (!Path.GetFileName(file).Equals(
            file,
            StringComparison.Ordinal))
        {
            return;
        }

        if (SelectionPersisted
            && string.Equals(
                LastSelectedSave,
                file,
                StringComparison.OrdinalIgnoreCase
            ))
        {
            return;
        }

        try
        {
            string? directory = Path.GetDirectoryName(
                SelectionStatePath
            );

            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            string temporaryPath = SelectionStatePath + ".tmp";

            File.WriteAllText(temporaryPath, file);

            File.Move(
                temporaryPath,
                SelectionStatePath,
                overwrite: true
            );

            LastSelectedSave = file;
            SelectionPersisted = true;

            SelectionWrites++;
            State = "selection-recorded";

            Messages.Enqueue(new WorkerMessage(
                $"[SAVE PREFETCH STATE] recorded last selected save={file}.",
                LogLevel.Info
            ));
        }
        catch (Exception ex) when (
            ex is IOException or UnauthorizedAccessException)
        {
            Messages.Enqueue(new WorkerMessage(
                $"[SAVE PREFETCH STATE] couldn't persist selection={file}: {ex.Message}",
                LogLevel.Warn
            ));
        }
    }

    private static void SaveFileSlotActivatePrefix(
        LoadGameMenu.SaveFileSlot __instance)
    {
        SaveSelectionTracker? tracker = Instance;

        if (tracker is null)
            return;

        string? selectedSave = __instance.Farmer?.slotName;

        if (string.IsNullOrWhiteSpace(selectedSave)
            || !Path.GetFileName(selectedSave).Equals(
                selectedSave,
                StringComparison.Ordinal
            ))
        {
            return;
        }

        tracker.OnSaveLoadStarting(selectedSave);
        tracker.RecordSelectedSave(selectedSave);
    }
}
