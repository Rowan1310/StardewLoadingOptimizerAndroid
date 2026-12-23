using System;
using System.Diagnostics;
using System.IO;
using HarmonyLib;
using StardewLoadingOptimizer.Services;
using StardewModdingAPI;
using StardewModdingAPI.Enums;
using StardewModdingAPI.Events;

namespace StardewLoadingOptimizer;

internal sealed class ModEntry : Mod
{
    private ModConfig Config = null!;
    private BackgroundFilePrefetcher Prefetcher = null!;
    private SaveSelectionTracker SaveSelection = null!;
    private CompiledMapCache MapCache = null!;
    private DecodedImageCache ImageCache = null!;
    private BackgroundPreparationCoordinator BackgroundPreparation = null!;
    private DeferredTileSheetLoader DeferredTileSheets = null!;
    private SpaceCoreSerializerParallelizer SpaceCoreSerializerParallelizer = null!;
    private SpaceCoreSaveFastPath SpaceCoreSaveFastPath = null!;
    private SaveMenuDelayOptimizer SaveMenuDelayOptimizer = null!;
    private FastWarpTransition FastWarpTransition = null!;
    private StartupFootprintAudit FootprintAudit = null!;
    private PerformanceProbe PerformanceProbe = null!;
    private NativeTimingProbe NativeTimingProbe = null!;
    private MultiplayerSessionState MultiplayerSession = null!;
    private ViewportObserver ViewportObserver = null!;
    private ExitDiagnostics ExitDiagnostics = null!;
    private GenericModConfigMenuIntegration ConfigMenu = null!;
    private SpeedySolutionsCompatibility SpeedyCompatibility = null!;
    private ZeroXPatchCompatibility ZeroXPatchCompatibility = null!;
    private UninstallPreparationService UninstallPreparation = null!;
    private Harmony Harmony = null!;
    private Harmony CompatibilityHarmony = null!;
    private long LastAutomaticSnapshot;
    private bool ConfigMigrated;
    private bool DetailedDiagnosticsEnabled;
    private bool PerformanceMeasurementEnabled;
    private bool StartupSecondaryWorkStarted;

    public override void Entry(IModHelper helper)
    {
        Config = helper.ReadConfig<ModConfig>();
        ConfigMigrated = Config.Normalize();
        DetailedDiagnosticsEnabled = Config.EnableDetailedDiagnostics;
        PerformanceMeasurementEnabled = Config.EnablePerformanceMeasurement;
        if (ConfigMigrated)
            helper.WriteConfig(Config);

        string modsPath = Directory.GetParent(helper.DirectoryPath)?.FullName ?? helper.DirectoryPath;
        string savesPath = GetSavesPath();
        string modDataPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "StardewValley",
            "ModData",
            ModManifest.UniqueID
        );
        RetiredFastSaveCacheCleanup.Run(modDataPath, (message, level) => Monitor.Log(message, level));
        MultiplayerSession = new MultiplayerSessionState();
        ViewportObserver = new ViewportObserver();
        Prefetcher = new BackgroundFilePrefetcher(modsPath, savesPath, Config);
        SaveSelection = new SaveSelectionTracker(
            savesPath,
            modDataPath,
            OnSaveLoadStarting
        );
        Harmony = new Harmony(ModManifest.UniqueID);
        CompatibilityHarmony = new Harmony(ModManifest.UniqueID + ".Compatibility");
        if (!Config.PrepareToUninstall)
        {
            SaveSelection.Apply(Harmony);
            string? initialSelectedSave = SaveSelection.ArmLastSelectedSave();
            Prefetcher.SetPreferredSave(initialSelectedSave);
        }

        MapCache = new CompiledMapCache(modDataPath, Config);
        ImageCache = new DecodedImageCache(modsPath, modDataPath, Config, MapCache.GetPrewarmedTileSheetSources, MultiplayerSession);
        BackgroundPreparation = new BackgroundPreparationCoordinator(Config, MapCache, ImageCache, MultiplayerSession);
        DeferredTileSheets = new DeferredTileSheetLoader(Config, MultiplayerSession);
        SpaceCoreSerializerParallelizer = new SpaceCoreSerializerParallelizer(Config);
        SpaceCoreSaveFastPath = new SpaceCoreSaveFastPath(savesPath, Config);
        SaveMenuDelayOptimizer = new SaveMenuDelayOptimizer(Config);
        FastWarpTransition = new FastWarpTransition(Config, MultiplayerSession);
        SpeedyCompatibility = new SpeedySolutionsCompatibility(helper, Monitor);
        ZeroXPatchCompatibility = new ZeroXPatchCompatibility(helper, Monitor, Config);
        FootprintAudit = new StartupFootprintAudit(modsPath, Config);
        PerformanceProbe = new PerformanceProbe(Monitor, Config);
        NativeTimingProbe = new NativeTimingProbe(Config, MultiplayerSession);
        ExitDiagnostics = new ExitDiagnostics(Monitor);
        UninstallPreparation = new UninstallPreparationService(
            modDataPath,
            Config,
            isWorldReady: () => Context.IsWorldReady,
            suspendRuntime: SuspendRuntimeEvents,
            removePatches: () => Harmony.UnpatchAll(Harmony.Id),
            quiesceWorkers:
            [
                Prefetcher.StopAndWait,
                MapCache.StopAndWait,
                ImageCache.StopAndWait,
                FootprintAudit.StopAndWait
            ],
            releaseRuntimeState: ReleaseRuntimeStateForUninstall,
            log: (message, level) => Monitor.Log(message, level)
        );
        if (!Config.PrepareToUninstall && DetailedDiagnosticsEnabled)
        {
            ExitDiagnostics.Apply(Harmony);
            NativeTimingProbe.Apply(Harmony);
        }
        if (!Config.PrepareToUninstall)
        {
            SpeedyCompatibility.Apply(Harmony);
            ZeroXPatchCompatibility.Apply(CompatibilityHarmony);
            MapCache.Apply(Harmony);
            ImageCache.Apply(Harmony);
            BackgroundPreparation.Arm();
            DeferredTileSheets.Apply(Harmony);
            SpaceCoreSerializerParallelizer.Apply(Harmony);
            SpaceCoreSaveFastPath.Apply(Harmony);
            SaveMenuDelayOptimizer.Apply(Harmony);
            FastWarpTransition.Apply(Harmony);
        }

        helper.Events.GameLoop.GameLaunched += OnGameLaunched;
        helper.Events.Multiplayer.PeerConnected += OnPeerConnected;
        helper.Events.Multiplayer.PeerDisconnected += OnPeerDisconnected;
        helper.Events.Specialized.LoadStageChanged += OnLoadStageChanged;
        helper.Events.GameLoop.SaveLoaded += OnSaveLoaded;
        helper.Events.GameLoop.Saving += OnSaving;
        helper.Events.GameLoop.Saved += OnSaved;
        helper.Events.GameLoop.ReturnedToTitle += OnReturnedToTitle;
        helper.Events.GameLoop.UpdateTicking += OnUpdateTicking;
        helper.Events.GameLoop.UpdateTicked += OnUpdateTicked;
        helper.Events.Player.Warped += OnWarped;
        helper.Events.GameLoop.OneSecondUpdateTicked += OnOneSecondUpdateTicked;
        helper.Events.Content.AssetRequested += OnAssetRequested;
        helper.Events.Content.AssetReady += OnAssetReady;
        helper.Events.Content.AssetsInvalidated += OnAssetsInvalidated;

        helper.ConsoleCommands.Add(
            "loading_optimizer",
            "Stardew Loading Optimizer commands / 星露谷加载优化器指令: status / 状态 | audit / 检查 | snapshot / 快照 | prefetch / 预读 | pause / 暂停 | resume / 继续",
            OnCommand
        );
    }

    private void OnGameLaunched(object? sender, GameLaunchedEventArgs e)
    {
        MultiplayerSession.Refresh("GameLaunched");
        if (!Config.PrepareToUninstall)
        {
            SpeedyCompatibility.SuppressIfLoaded(Harmony);
            ZeroXPatchCompatibility.SuppressIfLoaded(CompatibilityHarmony);
        }
        ConfigMenu = new GenericModConfigMenuIntegration(Helper, ModManifest, Monitor, Config, () => UninstallPreparation.Prepare());
        ConfigMenu.Register();
        if (Config.PrepareToUninstall)
        {
            UninstallPreparation.Prepare();
            return;
        }
        if (DetailedDiagnosticsEnabled)
            NativeTimingProbe.ApplyOptionalModPatches(Harmony);
        if (DetailedDiagnosticsEnabled || PerformanceMeasurementEnabled)
            PerformanceProbe.OnGameLaunched();
        if (PerformanceMeasurementEnabled)
        {
            Monitor.Log(
                $"[PERFORMANCE MEASUREMENT] enabled=True, detailedDiagnostics={DetailedDiagnosticsEnabled}, highFrequencyProbes={DetailedDiagnosticsEnabled}, boundaries=save-menu-ready+save-load+save-write+fast-warp, backgroundImagePreparation=configured={Config.EnableBackgroundImagePreparation},effective={MultiplayerSession.AllowSinglePlayerBackgroundPreparation},reason={MultiplayerSession.EffectiveReason}.",
                LogLevel.Info
            );
        }
        LastAutomaticSnapshot = Stopwatch.GetTimestamp();
        string? selectedSave = SaveSelection.ArmLastSelectedSave();
        Prefetcher.SetPreferredSave(selectedSave);
        StartSecondaryWork("GameLaunched");
        Monitor.Log("Loading optimizer is active. File prefetch stays in the background; decoded images and compiled maps are reused on the game thread with bounded caches. / 加载优化器已启用。文件预读在后台运行；已解码图片和编译地图使用有上限的缓存，并在游戏线程复用。", LogLevel.Info);
        if (ConfigMigrated)
            Monitor.Log($"[OPTIMIZER CONFIG MIGRATION] profile={Config.OptimizationProfileVersion}, resourceProfile={Config.ResourceProfile}, reason=stable-profile-and-production-diagnostics, configPersisted=true.", LogLevel.Info);
        Monitor.Log(
                $"[OPTIMIZER CONFIG] profile={Config.OptimizationProfileVersion}, resourceProfile={Config.ResourceProfile}, prepareToUninstall={Config.PrepareToUninstall}, detailedDiagnostics={DetailedDiagnosticsEnabled}, performanceMeasurement={PerformanceMeasurementEnabled}, diagnosticsScope={(DetailedDiagnosticsEnabled ? "coarse-native+assets+periodic-memory" : PerformanceMeasurementEnabled ? "low-frequency-comparison-markers" : "errors-and-fallbacks-only")}, contentPatcherPerPatchProbe={DetailedDiagnosticsEnabled}, prefetch={Config.EnableBackgroundFilePrefetch}, prefetchStart=after-save-loaded, prefetchLimit={Config.PrefetchMaximumMegabytes} MB, prefetchRate={Config.PrefetchMegabytesPerSecond} MB/s, savePrefetchSelection=last-selected, saveSourceOwner=native+SpaceCore, backgroundSaveObjects=retired, fastSaveObjects=retired, removeSaveSelectionDelay={Config.RemoveSaveSelectionDelay}, mapCache={Config.EnableCompiledMapCache}, mapCacheLimit={Config.CompiledMapCacheMaximumMegabytes} MB, backgroundMapPreparation=configured={Config.EnableBackgroundMapPreparation},effective=false,reason=retired-thread-affinity, backgroundImagePreparation=configured={Config.EnableBackgroundImagePreparation},effective={MultiplayerSession.AllowSinglePlayerBackgroundPreparation},reason={MultiplayerSession.EffectiveReason}, backgroundPreparationGate=SaveLoaded, imageCache={Config.EnableDecodedImageCache}, imageCacheLimit={Config.DecodedImageCacheMaximumMegabytes} MB, imageEntryLimit={Config.DecodedImageCacheMaximumEntryMegabytes} MB, imageRuntimeJoin={Config.BackgroundImageRuntimeJoinMilliseconds} ms, imageSaveWindowAdmission=first-use, workingSetSoftLimit={Config.DecodedImageCacheWorkingSetSoftLimitMegabytes} MB, fastWarp=configured={Config.EnableFastWarpTransitions},effective={Config.EnableFastWarpTransitions && !MultiplayerSession.DisableMultiplayerSensitiveFeatures && (!MultiplayerSession.IsOnlineMultiplayer || Config.EnableFastWarpTransitionsInMultiplayer)},reason={MultiplayerSession.EffectiveReason}, fastWarpMultiplier={Config.FastWarpTransitionMultiplier:F1}x, deferredTileSheets=configured={Config.EnableDeferredNonCurrentTileSheets},effective={Config.EnableDeferredNonCurrentTileSheets && !MultiplayerSession.DisableMultiplayerSensitiveFeatures && (!MultiplayerSession.IsOnlineMultiplayer || Config.EnableDeferredTileSheetsInMultiplayer)},reason={MultiplayerSession.EffectiveReason}, deferredScope=main-save-and-secondary-local-screen, deferredWarmupDelay={Config.DeferredTileSheetWarmupStartDelaySeconds}s, deferredIdle={Config.DeferredTileSheetWarmupIdleSeconds}s, spaceCoreParallelSerializers={Config.EnableSpaceCoreParallelSerializerInitialization}, spaceCoreEmptySidecarFastPath={Config.EnableSpaceCoreEmptySidecarFastPath}, automaticSnapshot={Config.AutomaticDiagnosticSnapshotSeconds}s.",
            LogLevel.Info
        );
    }

    private void OnPeerConnected(object? sender, PeerConnectedEventArgs e)
    {
        MultiplayerSession.Refresh("PeerConnected");
        FastWarpTransition.OnSessionBoundary();
    }

    private void OnPeerDisconnected(object? sender, PeerDisconnectedEventArgs e)
    {
        MultiplayerSession.Refresh("PeerDisconnected");
        FastWarpTransition.OnSessionBoundary();
    }

    private void OnLoadStageChanged(object? sender, LoadStageChangedEventArgs e)
    {
        if (DetailedDiagnosticsEnabled)
            PerformanceProbe.OnLoadStageChanged(e.OldStage, e.NewStage);

        if (e.NewStage == LoadStage.CreatedInitialLocations)
            ImageCache.BeginSaveLoadWindow($"initial-locations-screen-{Context.ScreenId}");

        if (e.NewStage == LoadStage.SaveParsed)
        {
            MapCache.StopBackgroundWarmup("save-parsed", clearPrepared: false);
            ImageCache.StopBackgroundWarmup("save-parsed");
        }

        if (!Config.PausePrefetchDuringSaveLoading)
            return;

        bool isLoading = e.NewStage is not LoadStage.None and not LoadStage.Ready and not LoadStage.ReturningToTitle;
        if (isLoading)
            Prefetcher.Pause("save load stage " + e.NewStage);
        else if (e.NewStage is LoadStage.Ready or LoadStage.None)
            Prefetcher.Resume(afterSeconds: 2);
    }

    private void OnSaveLoaded(object? sender, SaveLoadedEventArgs e)
    {
        MultiplayerSession.Refresh("SaveLoaded");
        FastWarpTransition.OnSessionBoundary();
        if (DetailedDiagnosticsEnabled || PerformanceMeasurementEnabled)
            PerformanceProbe.OnSaveLoaded();
        MapCache.StopBackgroundWarmup("save-loaded", clearPrepared: true);
        ImageCache.StopBackgroundWarmup("save-loaded");
        ImageCache.CompleteSaveLoadWindow();
        DeferredTileSheets.OnSaveLoaded();
        BackgroundPreparation.StartAfterSaveLoaded("SaveLoaded");
        if (DetailedDiagnosticsEnabled)
            SnapshotAll("save-loaded");
        Prefetcher.Resume(afterSeconds: 2);
    }

    private void OnSaving(object? sender, SavingEventArgs e)
    {
        if (DetailedDiagnosticsEnabled || PerformanceMeasurementEnabled)
            PerformanceProbe.OnSaving();
    }

    private void OnSaved(object? sender, SavedEventArgs e)
    {
        if (DetailedDiagnosticsEnabled || PerformanceMeasurementEnabled)
            PerformanceProbe.OnSaved();
    }

    private void OnReturnedToTitle(object? sender, ReturnedToTitleEventArgs e)
    {
        MultiplayerSession.Reset("ReturnedToTitle");
        FastWarpTransition.OnSessionBoundary();
        if (DetailedDiagnosticsEnabled || PerformanceMeasurementEnabled)
            PerformanceProbe.OnReturnedToTitle();
        ImageCache.CancelSaveLoadWindow("returned-to-title");
        if (DetailedDiagnosticsEnabled)
            SnapshotAll("returned-to-title");
        DeferredTileSheets.OnReturnedToTitle();
        BackgroundPreparation.Reset("returned-to-title");
        MapCache.StopBackgroundWarmup("returned-to-title", clearPrepared: true);
        ImageCache.StopBackgroundWarmup("returned-to-title");
        SaveSelection.Clear("returned-to-title");
        string? selectedSave = SaveSelection.ArmLastSelectedSave();
        Prefetcher.SetPreferredSave(selectedSave);
        if (Config.ClearDecodedImageCacheOnReturnToTitle)
            ImageCache.Clear("returned-to-title");
        StartSecondaryWork("ReturnedToTitle");
        Prefetcher.Pause("title CPU preparation");
    }

    private void OnUpdateTicking(object? sender, UpdateTickingEventArgs e)
    {
        if (DetailedDiagnosticsEnabled)
            PerformanceProbe.OnUpdateTicking();
    }

    private void OnUpdateTicked(object? sender, UpdateTickedEventArgs e)
    {
        if (DetailedDiagnosticsEnabled)
            PerformanceProbe.OnUpdateTicked();
        BackgroundPreparation.OnUpdateTicked();
        DrainWorkerMessages();
    }

    private void StartSecondaryWork(string reason)
    {
        if (!StartupSecondaryWorkStarted)
        {
            StartupSecondaryWorkStarted = true;
            MapCache.StartMaintenance();
            if (DetailedDiagnosticsEnabled)
                FootprintAudit.Start();
        }
    }

    private void OnWarped(object? sender, WarpedEventArgs e)
    {
        ViewportObserver.OnWarped(e.OldLocation?.NameOrUniqueName, e.NewLocation?.NameOrUniqueName);
        if (DetailedDiagnosticsEnabled)
        {
            PerformanceProbe.OnWarped(e.OldLocation?.NameOrUniqueName, e.NewLocation?.NameOrUniqueName);
            NativeTimingProbe.RecordSmapiWarped(e.OldLocation?.NameOrUniqueName, e.NewLocation?.NameOrUniqueName);
        }
    }

    private void OnOneSecondUpdateTicked(object? sender, OneSecondUpdateTickedEventArgs e)
    {
        MultiplayerSession.RefreshIfClassificationChanged("periodic-check");
        ViewportObserver.OnOneSecondUpdate();
        if (DetailedDiagnosticsEnabled)
            PerformanceProbe.OnOneSecondUpdate();
        ImageCache.CheckMemoryPressure();
        FastWarpTransition.OnOneSecondUpdate();
        DeferredTileSheets.OnOneSecondUpdate();
        long now = Stopwatch.GetTimestamp();
        if (DetailedDiagnosticsEnabled
            && Config.AutomaticDiagnosticSnapshotSeconds > 0
            && (now - LastAutomaticSnapshot) / (double)Stopwatch.Frequency >= Config.AutomaticDiagnosticSnapshotSeconds)
        {
            LastAutomaticSnapshot = now;
            SnapshotAll("periodic");
        }
        DrainWorkerMessages();
    }

    private void OnAssetRequested(object? sender, AssetRequestedEventArgs e)
    {
        if (DetailedDiagnosticsEnabled)
            PerformanceProbe.OnAssetRequested(e.NameWithoutLocale, e.DataType);
    }

    private void OnAssetReady(object? sender, AssetReadyEventArgs e)
    {
        if (DetailedDiagnosticsEnabled)
            PerformanceProbe.OnAssetReady(e.NameWithoutLocale);
    }

    private void OnAssetsInvalidated(object? sender, AssetsInvalidatedEventArgs e)
    {
        if (DetailedDiagnosticsEnabled)
            PerformanceProbe.OnAssetsInvalidated(e.NamesWithoutLocale);
    }

    private void DrainWorkerMessages()
    {
        while (Prefetcher.TryDequeueMessage(out WorkerMessage prefetchMessage))
            LogWorkerMessage(prefetchMessage);

        while (SaveSelection.TryDequeueMessage(out WorkerMessage saveSelectionMessage))
            LogWorkerMessage(saveSelectionMessage);

        while (MapCache.TryDequeueMessage(out WorkerMessage mapCacheMessage))
            LogWorkerMessage(mapCacheMessage);

        while (ImageCache.TryDequeueMessage(out WorkerMessage imageCacheMessage))
            LogWorkerMessage(imageCacheMessage);

        while (BackgroundPreparation.TryDequeueMessage(out WorkerMessage backgroundPreparationMessage))
            LogWorkerMessage(backgroundPreparationMessage);

        while (MultiplayerSession.TryDequeueMessage(out WorkerMessage multiplayerMessage))
            LogWorkerMessage(multiplayerMessage);

        while (SpaceCoreSaveFastPath.TryDequeueMessage(out WorkerMessage spaceCoreMessage))
            LogWorkerMessage(spaceCoreMessage);

        while (SpaceCoreSerializerParallelizer.TryDequeueMessage(out WorkerMessage serializerMessage))
            LogWorkerMessage(serializerMessage);

        while (SaveMenuDelayOptimizer.TryDequeueMessage(out WorkerMessage delayMessage))
            LogWorkerMessage(delayMessage);

        while (FootprintAudit.TryDequeueMessage(out WorkerMessage footprintMessage))
            LogWorkerMessage(footprintMessage);

        while (NativeTimingProbe.TryDequeueMessage(out WorkerMessage nativeMessage))
            LogWorkerMessage(nativeMessage);

        while (DeferredTileSheets.TryDequeueMessage(out WorkerMessage deferredTileSheetMessage))
            LogWorkerMessage(deferredTileSheetMessage);

        while (FastWarpTransition.TryDequeueMessage(out WorkerMessage fastWarpMessage))
            LogWorkerMessage(fastWarpMessage);

        while (ViewportObserver.TryDequeueMessage(out WorkerMessage viewportMessage))
            LogWorkerMessage(viewportMessage);

    }

    private void LogWorkerMessage(WorkerMessage message)
    {
        if (DetailedDiagnosticsEnabled
            || message.Level >= LogLevel.Warn
            || ShouldLogPerformanceMeasurementMessage(message.Text)
            || ShouldLogAlwaysVisibleDiagnostic(message.Text))
            Monitor.Log(message.Text, message.Level);
    }

    private bool ShouldLogAlwaysVisibleDiagnostic(string message)
    {
        return message.StartsWith("[MULTIPLAYER SESSION]", StringComparison.Ordinal)
            || message.StartsWith("[SLO-VIEWPORT", StringComparison.Ordinal);
    }

    private void OnCommand(string command, string[] args)
    {
        string action = args.Length > 0 ? args[0].Trim().ToLowerInvariant() : "status";
        if (Config.PrepareToUninstall && action != "status")
        {
            Monitor.Log("[UNINSTALL PREPARE ACTIVE] All optimizer commands except status are disabled. Close the game and remove the mod folder, or reset the config and restart to cancel. / 除 status 外的优化器指令已禁用。请关闭游戏并移除 Mod 文件夹；如需取消，请重置配置并完全重启。", LogLevel.Warn);
            return;
        }
        switch (action)
        {
            case "status":
                Monitor.Log(Prefetcher.GetStatus(), LogLevel.Info);
                Monitor.Log(MultiplayerSession.GetStatus(), LogLevel.Info);
                Monitor.Log(ZeroXPatchCompatibility.GetStatus(), LogLevel.Info);
                Monitor.Log(SaveSelection.GetStatus(), LogLevel.Info);
                Monitor.Log(MapCache.GetStatus(), LogLevel.Info);
                Monitor.Log(ImageCache.GetStatus(), LogLevel.Info);
                Monitor.Log(BackgroundPreparation.GetStatus(), LogLevel.Info);
                Monitor.Log(SpaceCoreSaveFastPath.GetStatus(), LogLevel.Info);
                Monitor.Log(SpaceCoreSerializerParallelizer.GetStatus(), LogLevel.Info);
                Monitor.Log(SaveMenuDelayOptimizer.GetStatus(), LogLevel.Info);
                Monitor.Log(DeferredTileSheets.GetStatus(), LogLevel.Info);
                Monitor.Log(FootprintAudit.GetStatus(), LogLevel.Info);
                Monitor.Log(NativeTimingProbe.GetStatus(), LogLevel.Info);
                Monitor.Log(FastWarpTransition.GetStatus(), LogLevel.Info);
                Monitor.Log(UninstallPreparation.GetStatus(), LogLevel.Info);
                break;

            case "audit":
                MapCache.StartMaintenance();
                FootprintAudit.Start();
                break;

            case "prefetch":
                Prefetcher.Start(delaySeconds: 0, restartIfCompleted: true);
                break;

            case "snapshot":
                SnapshotAll("console");
                break;

            case "pause":
                Prefetcher.Pause("console command");
                break;

            case "resume":
                Prefetcher.Resume(afterSeconds: 0);
                break;

            default:
                Monitor.Log("Unknown action. Use: loading_optimizer status | audit | snapshot | prefetch | pause | resume. / 未知指令。请使用：loading_optimizer status | audit | snapshot | prefetch | pause | resume。", LogLevel.Warn);
                break;
        }
    }

    private void SnapshotAll(string reason)
    {
        MapCache.Snapshot(reason);
        ImageCache.Snapshot(reason);
        SpaceCoreSaveFastPath.Snapshot(reason);
        SpaceCoreSerializerParallelizer.Snapshot(reason);
        DeferredTileSheets.Snapshot(reason);
        SaveSelection.Snapshot(reason);
        NativeTimingProbe.FlushSummary(reason);
        PerformanceProbe.LogAssetSummary(reason);
        PerformanceProbe.LogProcessSnapshot(reason);
        FastWarpTransition.Snapshot(reason);
        ViewportObserver.Snapshot(reason);
    }

    private void OnSaveLoadStarting(string saveFile)
    {
        Prefetcher.SetPreferredSave(saveFile);
        ImageCache.BeginSaveLoadWindow(saveFile);
        Prefetcher.Pause("native SaveGame.Load");
        if (DetailedDiagnosticsEnabled || PerformanceMeasurementEnabled)
            PerformanceProbe.OnNativeSaveLoadStarted(saveFile);
    }

    private bool ShouldLogPerformanceMeasurementMessage(string message)
    {
        if (!PerformanceMeasurementEnabled)
            return false;
        return message.StartsWith("[BACKGROUND PREPARATION SAVE LIST READY]", StringComparison.Ordinal)
            || message.StartsWith("[FAST WARP COMPLETE]", StringComparison.Ordinal)
            || message.StartsWith("[FAST WARP ABORT]", StringComparison.Ordinal);
    }

    private void SuspendRuntimeEvents()
    {
        Helper.Events.GameLoop.GameLaunched -= OnGameLaunched;
        Helper.Events.Multiplayer.PeerConnected -= OnPeerConnected;
        Helper.Events.Multiplayer.PeerDisconnected -= OnPeerDisconnected;
        Helper.Events.Specialized.LoadStageChanged -= OnLoadStageChanged;
        Helper.Events.GameLoop.SaveLoaded -= OnSaveLoaded;
        Helper.Events.GameLoop.Saving -= OnSaving;
        Helper.Events.GameLoop.Saved -= OnSaved;
        Helper.Events.GameLoop.ReturnedToTitle -= OnReturnedToTitle;
        Helper.Events.GameLoop.UpdateTicking -= OnUpdateTicking;
        Helper.Events.GameLoop.UpdateTicked -= OnUpdateTicked;
        Helper.Events.Player.Warped -= OnWarped;
        Helper.Events.GameLoop.OneSecondUpdateTicked -= OnOneSecondUpdateTicked;
        Helper.Events.Content.AssetRequested -= OnAssetRequested;
        Helper.Events.Content.AssetReady -= OnAssetReady;
        Helper.Events.Content.AssetsInvalidated -= OnAssetsInvalidated;
    }

    private void ReleaseRuntimeStateForUninstall()
    {
        ImageCache.CancelSaveLoadWindow("prepare-to-uninstall");
        // Quiesce the image worker before releasing its in-memory entries. This method is
        // also called after the worker quiescence callbacks, so the order stays safe if
        // cleanup is retried or a late profile writer was still completing.
        ImageCache.StopBackgroundWarmup("prepare-to-uninstall");
        ImageCache.Clear("prepare-to-uninstall");
        MultiplayerSession.Reset("prepare-to-uninstall");
        FastWarpTransition.OnSessionBoundary();
        MapCache.StopBackgroundWarmup("prepare-to-uninstall", clearPrepared: true);
        DeferredTileSheets.OnReturnedToTitle();
        BackgroundPreparation.Reset("prepare-to-uninstall");
        SaveSelection.Clear("prepare-to-uninstall");
    }

    private static string GetSavesPath()
    {
        return System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "StardewValley",
            "Saves"
        );
    }
}
