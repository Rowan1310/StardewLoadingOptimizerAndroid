# StardewLoadingOptimizer-Android (alpha scaffold)

Android-focused fork/port based on upstream Stardew Loading Optimizer 0.5.0-rc.18.

- New ID: `Rowan1310.StardewLoadingOptimizerAndroid`
- Target framework: .NET 9
- Intended runtime: Stardew Valley 1.6.15 + SMAPI Android 4.3.2
- Automate No More Lag dependency and its compatibility-preservation marker removed.
- Upstream attribution and GPL-3.0 license are retained. See `NOTICE` and `LICENSE`.

## Important status

This is a **porting scaffold**, not a tested Android release. The original source targets SMAPI 4.5.0 and desktop-style game references. The minimum API declaration and target framework have been adjusted, but every Harmony target, graphics path, threading path, and SMAPI API still needs Android validation. Do not install this build in a live save until it compiles against the exact Android `game-libs` and passes the staged tests.

## Build

Place the Android SMAPI 4.3.2 / Stardew 1.6.15 reference assemblies in `game-libs/` at repository root, then run: `dotnet build StardewLoadingOptimizer/StardewLoadingOptimizer.csproj -c Release`.

The workflow builds the same project on GitHub Actions.
