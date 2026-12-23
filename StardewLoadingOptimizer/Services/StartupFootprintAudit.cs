using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using StardewModdingAPI;

namespace StardewLoadingOptimizer.Services;

internal sealed class StartupFootprintAudit
{
    private readonly string ModsPath;
    private readonly ModConfig Config;
    private readonly object Sync = new();
    private readonly ConcurrentQueue<WorkerMessage> Messages = new();
    private Task? Worker;
    private volatile string State = "idle";

    public StartupFootprintAudit(string modsPath, ModConfig config)
    {
        ModsPath = modsPath;
        Config = config;
    }

    public void Start()
    {
        lock (Sync)
        {
            if (Worker is { IsCompleted: false })
                return;
            State = "auditing";
            Worker = Task.Run(Audit);
        }
    }

    public string GetStatus()
    {
        return $"[STARTUP FOOTPRINT STATUS] state={State}.";
    }

    public bool TryDequeueMessage(out WorkerMessage message)
    {
        return Messages.TryDequeue(out message);
    }

    public bool StopAndWait(TimeSpan timeout)
    {
        Task? worker;
        lock (Sync)
            worker = Worker;
        return worker is null || worker.IsCompleted || SpinWait.SpinUntil(() => worker.IsCompleted, timeout);
    }

    private void Audit()
    {
        try
        {
            string backupDirectory = Path.Combine(ModsPath, "SaveRescue-BadTextures", "Backups");
            if (!Directory.Exists(backupDirectory))
            {
                State = "no-known-large-directories";
                return;
            }

            FileInfo[] entries = new DirectoryInfo(backupDirectory).EnumerateFiles("*", SearchOption.AllDirectories).ToArray();
            long bytes = entries.Sum(file => file.Length);
            long threshold = Config.LargeNonRuntimeDirectoryWarningMegabytes * 1024L * 1024L;
            State = bytes >= threshold ? "large-directory-found" : "clean";
            if (bytes >= threshold)
            {
                Messages.Enqueue(new WorkerMessage(
                    $"[STARTUP FOOTPRINT] {backupDirectory} contains {entries.Length} backup files ({bytes / 1024d / 1024d:F1} MB). SMAPI scans this before any mod can optimize startup; move backups outside Mods only through the rescue mod's own storage migration.",
                    LogLevel.Warn
                ));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            State = "failed";
            Messages.Enqueue(new WorkerMessage($"[STARTUP FOOTPRINT ERROR] {ex.GetType().Name}: {ex.Message}", LogLevel.Warn));
        }
    }
}
