using System;
using System.IO;
using System.Linq;
using StardewModdingAPI;

namespace StardewLoadingOptimizer.Services;

internal static class RetiredFastSaveCacheCleanup
{
    private const string LegacyDirectoryName = "FastSaves";

    public static void Run(string modDataPath, Action<string, LogLevel> log)
    {
        string root = Path.GetFullPath(modDataPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string legacyPath = Path.GetFullPath(Path.Combine(root, LegacyDirectoryName));
        string requiredPrefix = root + Path.DirectorySeparatorChar;
        if (!legacyPath.StartsWith(requiredPrefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Retired FastSave cache path escaped the dedicated ModData directory.");

        if (!Directory.Exists(legacyPath))
        {
            log("[FAST SAVE RETIRED] legacyCache=absent, saveSourceOwner=native+SpaceCore, saveFilesChanged=False.", LogLevel.Info);
            return;
        }

        try
        {
            FileInfo[] files = new DirectoryInfo(legacyPath).EnumerateFiles("*", SearchOption.AllDirectories).ToArray();
            long bytes = files.Sum(file => file.Length);
            Directory.Delete(legacyPath, recursive: true);
            log(
                $"[FAST SAVE RETIRED] legacyCache=removed, files={files.Length}, bytes={bytes}, saveSourceOwner=native+SpaceCore, saveFilesChanged=False.",
                LogLevel.Info
            );
        }
        catch (Exception ex)
        {
            log(
                $"[FAST SAVE RETIRED] legacyCache=cleanup-failed, saveSourceOwner=native+SpaceCore, saveFilesChanged=False, detail={ex.GetType().Name}: {ex.Message}",
                LogLevel.Warn
            );
        }
    }
}
