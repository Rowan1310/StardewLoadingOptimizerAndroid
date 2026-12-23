using System;
using StardewModdingAPI;

namespace StardewLoadingOptimizer;

internal sealed class GenericModConfigMenuIntegration
{
    private const string GenericModConfigMenuId = "spacechase0.GenericModConfigMenu";

    private readonly IModHelper Helper;
    private readonly IManifest Manifest;
    private readonly IMonitor Monitor;
    private readonly ModConfig Config;
    private readonly Action PrepareToUninstall;

    public GenericModConfigMenuIntegration(
        IModHelper helper,
        IManifest manifest,
        IMonitor monitor,
        ModConfig config,
        Action prepareToUninstall
    )
    {
        Helper = helper;
        Manifest = manifest;
        Monitor = monitor;
        Config = config;
        PrepareToUninstall = prepareToUninstall;
    }

    public void Register()
    {
        IGenericModConfigMenuApi? api = Helper.ModRegistry.GetApi<IGenericModConfigMenuApi>(GenericModConfigMenuId);
        if (api is null)
        {
            Monitor.Log("Generic Mod Config Menu is not installed; config.json remains available. / 未安装 Generic Mod Config Menu；仍可直接使用 config.json。", LogLevel.Debug);
            return;
        }

        api.Register(
            Manifest,
            reset: Config.ResetStableDefaults,
            save: Save,
            titleScreenOnly: true
        );
        api.AddParagraph(Manifest, () => Text("config.restart-required"));
        api.AddTextOption(
            Manifest,
            getValue: () => Config.ResourceProfile,
            setValue: Config.SetResourceProfile,
            name: () => Text("config.profile.name"),
            tooltip: () => Text("config.profile.tooltip"),
            allowedValues: [ModConfig.LowMemoryProfile, ModConfig.BalancedProfile, ModConfig.HighMemoryProfile],
            formatAllowedValue: FormatProfile,
            fieldId: "resource-profile"
        );
        api.AddBoolOption(
            Manifest,
            getValue: () => Config.EnableFastWarpTransitions,
            setValue: value => Config.EnableFastWarpTransitions = value,
            name: () => Text("config.fast-warp.name"),
            tooltip: () => Text("config.fast-warp.tooltip"),
            fieldId: "fast-warp"
        );
        api.AddBoolOption(
            Manifest,
            getValue: () => Config.EnableFastWarpTransitionsInMultiplayer,
            setValue: value => Config.EnableFastWarpTransitionsInMultiplayer = value,
            name: () => Text("config.fast-warp-multiplayer.name"),
            tooltip: () => Text("config.fast-warp-multiplayer.tooltip"),
            fieldId: "fast-warp-multiplayer"
        );
        api.AddBoolOption(
            Manifest,
            getValue: () => Config.EnableDeferredTileSheetsInMultiplayer,
            setValue: value => Config.EnableDeferredTileSheetsInMultiplayer = value,
            name: () => Text("config.deferred-multiplayer.name"),
            tooltip: () => Text("config.deferred-multiplayer.tooltip"),
            fieldId: "deferred-tilesheets-multiplayer"
        );
        api.AddBoolOption(
            Manifest,
            getValue: () => Config.EnableDetailedDiagnostics,
            setValue: value => Config.EnableDetailedDiagnostics = value,
            name: () => Text("config.diagnostics.name"),
            tooltip: () => Text("config.diagnostics.tooltip"),
            fieldId: "detailed-diagnostics"
        );
        api.AddSectionTitle(
            Manifest,
            text: () => Text("config.measurement.section"),
            tooltip: () => Text("config.measurement.section-tooltip")
        );
        api.AddBoolOption(
            Manifest,
            getValue: () => Config.EnablePerformanceMeasurement,
            setValue: value => Config.EnablePerformanceMeasurement = value,
            name: () => Text("config.measurement.name"),
            tooltip: () => Text("config.measurement.tooltip"),
            fieldId: "performance-measurement"
        );
        api.AddBoolOption(
            Manifest,
            getValue: () => Config.EnableBackgroundImagePreparation,
            setValue: value => Config.EnableBackgroundImagePreparation = value,
            name: () => Text("config.image-preparation.name"),
            tooltip: () => Text("config.image-preparation.tooltip"),
            fieldId: "background-image-preparation"
        );
        api.AddSectionTitle(
            Manifest,
            text: () => Text("config.uninstall.section"),
            tooltip: () => Text("config.uninstall.section-tooltip")
        );
        api.AddBoolOption(
            Manifest,
            getValue: () => Config.PrepareToUninstall,
            setValue: value => Config.PrepareToUninstall = value,
            name: () => Text("config.uninstall.name"),
            tooltip: () => Text("config.uninstall.tooltip"),
            fieldId: "prepare-to-uninstall"
        );
    }

    private void Save()
    {
        Config.Normalize();
        Helper.WriteConfig(Config);
        Monitor.Log($"[CONFIG SAVED] resourceProfile={Config.ResourceProfile}, performanceMeasurement={Config.EnablePerformanceMeasurement}, backgroundImagePreparation={Config.EnableBackgroundImagePreparation}, prepareToUninstall={Config.PrepareToUninstall}, restartRequired=true.", LogLevel.Info);
        if (Config.PrepareToUninstall)
            PrepareToUninstall();
    }

    private string FormatProfile(string value)
    {
        return value switch
        {
            ModConfig.LowMemoryProfile => Text("config.profile.low"),
            ModConfig.HighMemoryProfile => Text("config.profile.high"),
            _ => Text("config.profile.balanced")
        };
    }

    private string Text(string key)
    {
        return Helper.Translation.Get(key).ToString();
    }
}
