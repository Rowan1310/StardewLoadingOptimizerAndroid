using System;

namespace StardewLoadingOptimizer;

internal sealed class ModConfig
{
    public const int CurrentProfileVersion = 12;
    public const string LowMemoryProfile = "LowMemory";
    public const string BalancedProfile = "Balanced";
    public const string HighMemoryProfile = "HighMemory";

    public int OptimizationProfileVersion { get; set; }

    /// <summary>The public resource preset. New installs use the balanced preset.</summary>
    public string ResourceProfile { get; set; } = BalancedProfile;

    /// <summary>Enable development-only timing, stack, and periodic diagnostic output.</summary>
    public bool EnableDetailedDiagnostics { get; set; }

    /// <summary>Enable low-frequency comparison markers without installing detailed timing probes.</summary>
    public bool EnablePerformanceMeasurement { get; set; }

    /// <summary>Persistently suspend every optimizer path while the player removes the mod.</summary>
    public bool PrepareToUninstall { get; set; }

    public bool EnableBackgroundFilePrefetch { get; set; } = true;

    public int PrefetchStartDelaySeconds { get; set; } = 3;

    public int PrefetchMegabytesPerSecond { get; set; } = 24;

    public int PrefetchMaximumMegabytes { get; set; } = 256;

    public bool PrefetchRecentSaveFiles { get; set; } = true;

    public int RecentSaveCount { get; set; } = 3;

    public string[] PrefetchExtensions { get; set; } = [".tmx", ".tbin", ".png", ".json"];

    public string[] ExcludedDirectoryNames { get; set; } =
    [
        ".git",
        "Backups",
        "Backup",
        "cache",
        "bin",
        "obj",
        "RuntimeEvidence"
    ];

    public bool PausePrefetchDuringSaveLoading { get; set; } = true;

    public bool EnableCompiledMapCache { get; set; } = true;

    public int CompiledMapCacheMaximumMegabytes { get; set; } = 1024;

    public int CompiledMapCacheMinimumSourceBytes { get; set; } = 4096;

    /// <summary>
    /// Retired compatibility field. Background xTile.Map creation is never enabled; the
    /// synchronous disk cache hit remains available through the native TMX load boundary.
    /// </summary>
    public bool EnableBackgroundMapPreparation { get; set; }

    public int BackgroundMapPreparationMaximumMegabytes { get; set; } = 128;

    public bool EnableDecodedImageCache { get; set; } = true;

    public bool EnableBackgroundImagePreparation { get; set; } = true;

    public int BackgroundImagePreparationMaximumMegabytes { get; set; } = 192;

    public int DecodedImageCacheMaximumMegabytes { get; set; } = 384;

    public int DecodedImageCacheMaximumEntryMegabytes { get; set; } = 64;

    public int BackgroundImageRuntimeJoinMilliseconds { get; set; } = 500;

    public int DecodedImageCacheWorkingSetSoftLimitMegabytes { get; set; } = 4096;

    public bool ClearDecodedImageCacheOnReturnToTitle { get; set; } = true;

    public bool EnableDeferredNonCurrentTileSheets { get; set; } = true;

    public bool EnableSpaceCoreEmptySidecarFastPath { get; set; } = true;

    public bool EnableSpaceCoreParallelSerializerInitialization { get; set; } = true;

    public bool RemoveSaveSelectionDelay { get; set; } = true;

    public bool EnableFastWarpTransitions { get; set; } = true;

    /// <summary>
    /// Allows Fast Warp in known online host/farmhand sessions. Unknown sessions always
    /// fail closed; local split-screen and single-player follow the base switch.
    /// </summary>
    public bool EnableFastWarpTransitionsInMultiplayer { get; set; } = true;

    /// <summary>
    /// Allows deferred non-current tilesheet warmup in known online sessions. Defaults off
    /// because it intercepts the native bulk-load boundary; enable after Fast Warp proves
    /// stable in the target co-op setup.
    /// </summary>
    public bool EnableDeferredTileSheetsInMultiplayer { get; set; }

    public double FastWarpTransitionMultiplier { get; set; } = 6.5;

    public int DeferredTileSheetWarmupStartDelaySeconds { get; set; } = 3;

    public int DeferredTileSheetWarmupIdleSeconds { get; set; } = 2;

    public int AutomaticDiagnosticSnapshotSeconds { get; set; }

    public int SlowTickWarningMilliseconds { get; set; } = 1000;

    public int NativePhaseWarningMilliseconds { get; set; } = 200;

    public int ContentPatcherHotspotSummaryLimit { get; set; } = 8;

    public int SlowAssetWarningMilliseconds { get; set; } = 250;

    public int AssetRequestMaximumCorrelationSeconds { get; set; } = 30;

    public int InvalidatedAssetNamesLimit { get; set; }

    public int LargeNonRuntimeDirectoryWarningMegabytes { get; set; } = 512;

    public bool Normalize()
    {
        int previousVersion = OptimizationProfileVersion;
        bool migrated = previousVersion < CurrentProfileVersion;

        if (previousVersion == 0)
        {
            // A new install starts directly on stable defaults instead of replaying experimental migrations.
            ResourceProfile = BalancedProfile;
        }
        else if (previousVersion < CurrentProfileVersion)
        {
            ResourceProfile = InferLegacyProfile();
        }

        if (!IsKnownProfile(ResourceProfile))
            ResourceProfile = previousVersion is > 0 and < CurrentProfileVersion ? InferLegacyProfile() : BalancedProfile;

        OptimizationProfileVersion = CurrentProfileVersion;

        ApplyResourceProfile();

        // rc.12 could request worker-created xTile.Map instances. Keep the JSON field for
        // deserialization, but make the unsafe behavior permanently fail closed.
        EnableBackgroundMapPreparation = false;

        PrefetchStartDelaySeconds = Math.Clamp(PrefetchStartDelaySeconds, 0, 120);
        PrefetchMegabytesPerSecond = Math.Clamp(PrefetchMegabytesPerSecond, 1, 512);
        PrefetchMaximumMegabytes = Math.Clamp(PrefetchMaximumMegabytes, 16, 8192);
        RecentSaveCount = Math.Clamp(RecentSaveCount, 0, 20);
        CompiledMapCacheMaximumMegabytes = Math.Clamp(CompiledMapCacheMaximumMegabytes, 32, 32768);
        CompiledMapCacheMinimumSourceBytes = Math.Clamp(CompiledMapCacheMinimumSourceBytes, 0, 16 * 1024 * 1024);
        BackgroundMapPreparationMaximumMegabytes = Math.Clamp(BackgroundMapPreparationMaximumMegabytes, 32, 4096);
        DecodedImageCacheMaximumMegabytes = Math.Clamp(DecodedImageCacheMaximumMegabytes, 16, 4096);
        BackgroundImagePreparationMaximumMegabytes = Math.Clamp(BackgroundImagePreparationMaximumMegabytes, 16, DecodedImageCacheMaximumMegabytes);
        DecodedImageCacheMaximumEntryMegabytes = Math.Clamp(DecodedImageCacheMaximumEntryMegabytes, 1, DecodedImageCacheMaximumMegabytes);
        BackgroundImageRuntimeJoinMilliseconds = Math.Clamp(BackgroundImageRuntimeJoinMilliseconds, 0, 2000);
        DecodedImageCacheWorkingSetSoftLimitMegabytes = Math.Clamp(DecodedImageCacheWorkingSetSoftLimitMegabytes, 512, 32768);
        FastWarpTransitionMultiplier = Math.Clamp(FastWarpTransitionMultiplier, 1d, 12d);
        DeferredTileSheetWarmupStartDelaySeconds = Math.Clamp(DeferredTileSheetWarmupStartDelaySeconds, 0, 120);
        DeferredTileSheetWarmupIdleSeconds = Math.Clamp(DeferredTileSheetWarmupIdleSeconds, 1, 60);
        AutomaticDiagnosticSnapshotSeconds = EnableDetailedDiagnostics && AutomaticDiagnosticSnapshotSeconds > 0
            ? Math.Clamp(AutomaticDiagnosticSnapshotSeconds, 15, 600)
            : 0;
        SlowTickWarningMilliseconds = Math.Clamp(SlowTickWarningMilliseconds, 50, 10000);
        NativePhaseWarningMilliseconds = Math.Clamp(NativePhaseWarningMilliseconds, 5, 5000);
        ContentPatcherHotspotSummaryLimit = Math.Clamp(ContentPatcherHotspotSummaryLimit, 1, 100);
        SlowAssetWarningMilliseconds = Math.Clamp(SlowAssetWarningMilliseconds, 5, 10000);
        AssetRequestMaximumCorrelationSeconds = Math.Clamp(AssetRequestMaximumCorrelationSeconds, 5, 120);
        InvalidatedAssetNamesLimit = Math.Clamp(InvalidatedAssetNamesLimit, 0, 100);
        LargeNonRuntimeDirectoryWarningMegabytes = Math.Clamp(LargeNonRuntimeDirectoryWarningMegabytes, 32, 32768);
        PrefetchExtensions ??= Array.Empty<string>();
        ExcludedDirectoryNames ??= Array.Empty<string>();
        if (PrepareToUninstall)
            ApplyUninstallState();
        return migrated;
    }

    public void ApplyUninstallState()
    {
        PrepareToUninstall = true;
        EnableDetailedDiagnostics = false;
        EnablePerformanceMeasurement = false;
        EnableBackgroundFilePrefetch = false;
        PrefetchRecentSaveFiles = false;
        EnableCompiledMapCache = false;
        EnableBackgroundMapPreparation = false;
        EnableDecodedImageCache = false;
        EnableBackgroundImagePreparation = false;
        EnableDeferredNonCurrentTileSheets = false;
        EnableSpaceCoreEmptySidecarFastPath = false;
        EnableSpaceCoreParallelSerializerInitialization = false;
        RemoveSaveSelectionDelay = false;
        EnableFastWarpTransitions = false;
        EnableFastWarpTransitionsInMultiplayer = false;
        EnableDeferredTileSheetsInMultiplayer = false;
        AutomaticDiagnosticSnapshotSeconds = 0;
    }

    public void SetResourceProfile(string profile)
    {
        ResourceProfile = IsKnownProfile(profile) ? profile : BalancedProfile;
        ApplyResourceProfile();
    }

    public void ResetStableDefaults()
    {
        ModConfig defaults = new();
        defaults.Normalize();
        CopyFrom(defaults);
    }

    private string InferLegacyProfile()
    {
        return DecodedImageCacheMaximumMegabytes >= 768
            || BackgroundImagePreparationMaximumMegabytes >= 384
            || BackgroundMapPreparationMaximumMegabytes >= 384
                ? HighMemoryProfile
                : BalancedProfile;
    }

    private void ApplyResourceProfile()
    {
        switch (ResourceProfile)
        {
            case LowMemoryProfile:
                PrefetchMegabytesPerSecond = 16;
                PrefetchMaximumMegabytes = 128;
                BackgroundMapPreparationMaximumMegabytes = 64;
                BackgroundImagePreparationMaximumMegabytes = 96;
                DecodedImageCacheMaximumMegabytes = 256;
                DecodedImageCacheMaximumEntryMegabytes = 32;
                BackgroundImageRuntimeJoinMilliseconds = 250;
                DecodedImageCacheWorkingSetSoftLimitMegabytes = 3072;
                break;

            case HighMemoryProfile:
                PrefetchMegabytesPerSecond = 24;
                PrefetchMaximumMegabytes = 512;
                BackgroundMapPreparationMaximumMegabytes = 384;
                BackgroundImagePreparationMaximumMegabytes = 384;
                DecodedImageCacheMaximumMegabytes = 768;
                DecodedImageCacheMaximumEntryMegabytes = 64;
                BackgroundImageRuntimeJoinMilliseconds = 750;
                DecodedImageCacheWorkingSetSoftLimitMegabytes = 6144;
                break;

            default:
                ResourceProfile = BalancedProfile;
                PrefetchMegabytesPerSecond = 24;
                PrefetchMaximumMegabytes = 256;
                BackgroundMapPreparationMaximumMegabytes = 128;
                BackgroundImagePreparationMaximumMegabytes = 192;
                DecodedImageCacheMaximumMegabytes = 384;
                DecodedImageCacheMaximumEntryMegabytes = 64;
                BackgroundImageRuntimeJoinMilliseconds = 500;
                DecodedImageCacheWorkingSetSoftLimitMegabytes = 4096;
                break;
        }
    }

    private static bool IsKnownProfile(string? profile)
    {
        return profile is LowMemoryProfile or BalancedProfile or HighMemoryProfile;
    }

    private void CopyFrom(ModConfig source)
    {
        foreach (System.Reflection.PropertyInfo property in typeof(ModConfig).GetProperties())
        {
            if (property.CanRead && property.CanWrite)
                property.SetValue(this, property.GetValue(source));
        }
    }
}
