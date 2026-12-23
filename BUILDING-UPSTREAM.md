# Building Stardew Loading Optimizer

## Requirements

- Stardew Valley 1.6.15 installed locally;
- SMAPI 4.5.0 or newer installed into that game directory;
- .NET 6 SDK.

The game, SMAPI, and their DLLs are not included in this source package. They remain subject to their own licenses.

## Build

In PowerShell, run from this repository root:

```powershell
dotnet build .\StardewLoadingOptimizer\StardewLoadingOptimizer.csproj -c Release -p:GamePath="C:\Path\To\Stardew Valley"
```

`GamePath` must contain `StardewModdingAPI.dll`, `Stardew Valley.dll`, the `smapi-internal` directory, and the other game-managed assemblies. The resulting mod files are written to:

```text
StardewLoadingOptimizer\bin\Release\net6.0
```

Copy the contents of that output directory into a new `StardewLoadingOptimizer` folder under the game's `Mods` directory. Do not copy a personal `config.json` into a public release.

## Validation boundary

The public source package deliberately excludes local saves, runtime logs, game files, built binaries, deployment backups, and unattended test drivers. Runtime safety and performance claims must be reproduced against a real save; a successful build alone is not runtime proof.

## License

This project is licensed under GPL-3.0-only. See [LICENSE](LICENSE).
