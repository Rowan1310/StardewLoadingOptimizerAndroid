# Stardew Loading Optimizer

English is the default documentation language. 中文说明见下半部分。

## English

### What it does

Stardew Loading Optimizer reduces long waits on heavily modded Stardew Valley installations while keeping graphics and game-state work on the game thread.

Its guarded optimizations include:

- removing the native 2.15-second save-slot activation delay without replacing `SaveFileSlot.Activate`;
- bounded raw-file prefetch, a synchronous compiled-map disk cache, and a bounded decoded-image cache;
- parallel construction and atomic publication of SpaceCore's independent serializers, with native fallback on any contract mismatch;
- an exact-empty SpaceCore sidecar shortcut which leaves non-empty, unknown, or changed serialization data on SpaceCore's original path;
- shorter visual warp fades without moving `Texture2D`, `GraphicsDevice`, or map display work to worker threads.

Save deserialization, runtime location construction, state transfer, and lifecycle remain owned by Stardew Valley and the active save-serializer mod. Missing, corrupt, or incompatible independent resource caches fall back to the native path.

### Requirements and tested scope

- Stardew Valley 1.6.15;
- SMAPI 4.5.0 or later;
- Windows was used for the current runtime validation;
- Content Patcher, SpaceCore, and Generic Mod Config Menu are optional integrations, not required dependencies.

### Compatibility with SinZational Speedy Solutions

If SinZational Speedy Solutions is installed, rc.13 disables its optimization behavior at startup so the bounded SLO map and decoded-image paths remain the only optimizer paths for those resources. This prevents the image-data type conflict which can block save loading. SLO removes Speedy's registered Harmony patches once, then tries to unregister its low-frequency bookkeeping callbacks. If SMAPI doesn't allow a callback to be removed on a particular installation, a fallback empty handler runs only for that rare event; its overhead is extremely low, but it is not mathematically zero. No per-image, per-map, per-audio, per-Warp, or per-frame Speedy check is installed.

### Compatibility with ZeroXPatch performance mods

When these optional ZeroXPatch mods are installed, SLO applies one startup compatibility policy in the current process and never edits their files or configs:

- `LocationPreload`, `TextureCachePurge`, `StardewStabilizer`, and `BackgroundTickThrottler`: their overlapping map-preload, forced-cleanup, and NPC-tick paths are retired because they can change native ownership or interrupt SLO's bounded resource lifecycle.
- `StardewHighPriority`, `StardewCpuAffinity`, `NPCMapLocationsPerformancePatch`, `AutomateNoMoreLag`, and `FasterMenuLoad`: their separate ownership is preserved. `FasterMenuLoad` may self-disable when UI Info Suite 2 is present.
- The legacy `EnableBackgroundMapPreparation` setting is always fail-closed; the safe synchronous compiled-map cache remains available with native TMX fallback.

In unknown multiplayer sessions every sensitive feature fails closed. In known online host/farmhand sessions, Fast Warp is enabled by default (switch `EnableFastWarpTransitionsInMultiplayer`), deferred tilesheet warmup is off by default (switch `EnableDeferredTileSheetsInMultiplayer`), and background image preparation stays off; native game loading and local cache fallbacks remain authoritative. The policy is process-local and doesn't affect another computer.

### Multiplayer safety

SLO adds no custom multiplayer message, NetField, handshake field, or host-state writer. Static review found no network protocol conflict, so host-only, client-only, and both-sides installation are structurally acceptable. Runtime acceptance of those three combinations is still pending.

In an online host or farmhand session, SLO re-enables Fast Warp through the dedicated `EnableFastWarpTransitionsInMultiplayer` switch (default on); deferred non-current tilesheet warmup requires the separate `EnableDeferredTileSheetsInMultiplayer` switch (default off), and background decoded-image preparation remains disabled online. The ordinary decoded-image cache, synchronous compiled-map disk cache, and other local read-only paths keep their native fallbacks. Unknown session state always fails closed; local split-screen is treated like single-player and keeps all features enabled. Speedy suppression is process-local and cannot affect the other computer.

Multiplayer session role (single-player / split-screen / online host / online farmhand) is logged on every change as `[MULTIPLAYER SESSION]`, and a low-frequency viewport observer logs `[SLO-VIEWPORT SNAPSHOT]` after each scene change plus `[SLO-VIEWPORT OOB]` if the camera is left outside the map (the reported "black edge" geometry). These markers stay visible even when detailed diagnostics are disabled; they read state only and never change game behavior.

### Current performance scope

Each project is reported separately. The figures below use the same save and installed environment, but most feature probes used one run per condition. A one-pair observation is directional evidence, not a stable guarantee.

- **Save-selection wait (the `SaveFileSlot.Activate` delay):** technology: set the slot's built-in wait to zero by changing `ActivateDelay` after the slot is created, without replacing `SaveFileSlot.Activate` or `SaveGame.Load`. Result: `2,380.8 ms` without the rc.12 switch versus `214.5 ms` with it, an observed reduction of `2,166.2 ms` or `91.0%` at the click-to-`SAVE LOAD START` boundary. This is not a complete save-load percentage.
- **Overall save-load boundary (the shared native `getLoadEnumerator()` boundary, not complete `SaveLoaded`):** technology attribution: no single feature can be isolated safely; this is the outer boundary with all safe features together. rc.13 uses the same already measured rc.12 candidate path; the prior `24.3%` to `26.6%` difference below two no-Mod observations remains descriptive only. This is not a causal per-feature claim or a strict `SaveLoaded`-to-`SaveLoaded` comparison.
- **Warp to the Mines (scene transition, `Warp`):** technology: speed only the ordinary black-screen fade after `Game1.performWarpFarmer` is authorized, through `ScreenFade.UpdateFadeAlpha`; native Warp and location ownership remain unchanged. Fast Warp was about `1,026.7 ms` off and `480.8 ms` on in one direct pair, an observed reduction of about `545.9 ms` or `53.2%`. This is preliminary and route-specific.
- **Compiled map cache (`compiled-map cache`):** technology: reuse compatible parsed maps around `TMXFormat.Load(Stream)` with compatibility fingerprints and fallback. One pair observed `2,119.0 ms` or `8.2%` less with the cache enabled. Directional only; already enabled in rc.13.
- **Background map preparation (`background map preparation`):** the old worker-created `xTile.Map` path is retired in rc.13 and the legacy setting is forced off. The synchronous compiled-map disk cache remains available at the native TMX boundary; the old one-pair timing is historical evidence only, not an active rc.13 feature.
- **Decoded image cache (`decoded-image cache`):** technology: reuse CPU-decoded image data at `ModContentManager.LoadRawImageData`; cache hits return SMAPI-compatible raw image objects, and GPU texture creation remains on the game thread. One pair observed `3,604.2 ms` or `13.3%` less with the cache enabled. Directional only; already enabled in rc.13.
- **Background image preparation (`background image preparation`):** after `SaveLoaded`, warm CPU-decoded image data only when the session is confirmed single-player; it is disabled for online and unknown sessions. The observed direction reversed between bounded pairs, so no stable percentage is published.
- **Background file prefetch (`background file prefetch`):** technology: after `SaveLoaded`, read selected resources at bounded rate and size to warm the operating-system file cache. The raw pair differed by `1,336.2 ms` or `5.3%`, but prefetch starts after `SaveLoaded`; it is not a save-load improvement claim.
- **Deferred non-current tilesheets (`deferred non-current tilesheets`):** defer off-screen tilesheets only in the guarded bulk-load path; known online sessions require the multiplayer opt-in switch (default off) and unknown sessions always use native tilesheet loading. The load-only pair differed by `777.2 ms` or `3.2%`, while the valid Warp pair went in the opposite direction. No stable percentage is published.
- **SpaceCore empty-sidecar fast path (`empty-sidecar fast path`):** technology: only confirmed empty sidecars skip SpaceCore's full XML round trip; other data stays on SpaceCore's original path. One pair observed `340.6 ms` or `1.4%` less. This is below the confirmation threshold and remains unproven as a stable contribution.
- **Parallel SpaceCore serializer initialization (`serializer initialization`):** technology: build independent `XmlSerializer` instances concurrently and publish them atomically, with full fallback on mismatch. The on observation was `874.0 ms` or `3.8%` slower in one ordered pair; no benefit is claimed.
- **Direct crossover, only SLO vs only other performance mods (2026-08-07 redo, run 36-44):** with the same save and identical per-condition mod sets, only-SLO loaded the save about 3.4 s faster in both cache states (cold 22,578.4 vs 25,983.8 ms, -13.1%; hot 22,207.1 vs 25,659.6 ms, -13.5%) and reached the interactive state after debug warp Mine about 1.1 s /  .9 s faster (cold -1,071.4 ms, -81.8%; hot -855.7 ms, -77.4%). The two conditions intentionally have different common mod sets, so the cross-stack deltas are descriptive evidence, not a statistical proof; within-condition repeat spreads (47-492 ms) are far below the ~3.4 s delta. An earlier batch of these runs was invalidated by browser-video CPU interference and archived *-INVALID-video-interference; this redo reproduces the pre-interference baseline within <0.5%.
- **FastSave:** the full-save object-substitution path is retired, unsafe, and not part of rc.13.

See the separate rc.13 Nexus release page and TestGuide archive for the complete bilingual player copy, evidence boundaries, and reproduction steps.

An earlier prototype measured `22.2368 seconds -> 11.3166 seconds`, or `49.1%`, on one 218-location save. That result depended on the retired FastSave object cache, which runtime and static evidence showed did not preserve the complete XML object graph. It is not an rc.13 result. The project does not claim a 70% or 99% reduction.

### License

This project is licensed under **GPL-3.0-only**. See [LICENSE](LICENSE). Stardew Valley, SMAPI, and their runtime assemblies are not included and remain under their own licenses.

### Build from source

See [BUILDING.md](BUILDING.md). The project expects a local SMAPI game installation supplied through the `GamePath` build property; no personal machine path is embedded in the source project.

### Installation

1. Install SMAPI.
2. Extract the `StardewLoadingOptimizer` folder into `Stardew Valley/Mods`.
3. Start the game once.
4. Optionally install Generic Mod Config Menu to switch memory profiles in-game.

Do not install `StardewLoadingOptimizer-UnattendedTestDriver`; that is a local development tool and is not part of the release.

### Memory profiles

The default is **Balanced**. Profile changes require a full game restart.

- **Low memory usage**: smaller preparation and decoded-image budgets for lower-memory systems.
- **Balanced**: recommended default for most players.
- **High memory usage (best performance)**: preserves larger budgets for the local read-only caches; it does not re-enable retired background map-object creation.

Generic Mod Config Menu also exposes faster warp transitions, **Low-overhead measurement markers**, **Prepare decoded images after loading (single-player only)**, and detailed **Performance logs**. The measurement markers log only comparison boundaries and don't install detailed native, asset, or per-tick probes. The decoded-image switch is for controlled A/B testing; it starts only after `SaveLoaded` and never moves GPU texture creation off the game thread. All changes require a full restart.

### Save ownership and caches

Every load uses the complete native/SpaceCore save source. The optimizer does not deserialize or publish a replacement SaveGame/location graph. rc.13 removes any legacy `FastSaves` cache from this mod's dedicated ModData directory without reading or modifying save files.

The cache is stored under:

`%AppData%/StardewValley/ModData/neoiw.StardewLoadingOptimizer`

It is not stored in the save folder and is not scanned as a SMAPI mod.

### Saving and uninstalling

The mod does not directly rewrite the native save XML and does not add a required custom field to it. Stardew Valley and the installed save-owning mods remain responsible for normal saving.

With Generic Mod Config Menu installed, open this mod's config from the title screen, enable **Clean caches and prepare to uninstall**, then click Save. The action persists a disabled state, removes this mod's Harmony patches, waits for background writers, releases runtime caches, and deletes the entire dedicated ModData directory. After it reports completion, close the game and remove the mod folder. If cleanup can't safely finish, all optimization remains suspended and cleanup retries at the next title screen.

To uninstall:

1. close the game completely;
2. back up the save;
3. preferably use the Generic Mod Config Menu action above before closing the game;
4. remove only the `StardewLoadingOptimizer` folder from `Mods`;
5. start the game and load through the native path;
6. if the preparation action wasn't used, optionally delete this mod's independent `ModData` directory manually.

The first native load after uninstalling may be slower because the optimizer caches are no longer used. The entire `%AppData%/StardewValley/ModData/neoiw.StardewLoadingOptimizer` directory belongs to this mod and may be deleted after the game is closed.

Leaving ModData behind is harmless to game execution: SMAPI doesn't scan it as a mod, no code runs, and it consumes no RAM or CPU. The downsides are retained disk usage and local metadata such as `last-selected-save.txt`. rc.13 no longer creates binary save/location caches and removes the retired `FastSaves` directory when it starts.

Never remove a mod while the game is running. A save backup is recommended before changing any save-loading or save-owning mod. Source and static validation support this uninstall boundary; final release acceptance still includes loading and saving once with the optimizer, then removing it and loading the same save natively.

### Support logs

Normal mode keeps only startup configuration plus real errors and safety fallbacks. It doesn't install the native timing, Content Patcher per-patch attribution, asset-correlation, per-tick, exit-stack, or periodic-memory probes. For controlled performance comparisons, enable **Low-overhead measurement markers**, keep **Performance logs** disabled, fully restart, and provide `SMAPI-latest.txt`. Enable detailed **Performance logs** only for a bounded diagnostic reproduction; their timers and output add overhead.

Console commands:

```text
loading_optimizer status
loading_optimizer audit
loading_optimizer snapshot
loading_optimizer prefetch
loading_optimizer pause
loading_optimizer resume
```

## 中文

### 功能

星露谷加载优化器用于减少大型 Mod 环境中的启动、进档和场景切换等待，同时把图形设备与游戏状态操作保留在游戏线程。

主要功能包括：

- 移除原生选档槽固定的 2.15 秒等待，但不替换 `SaveFileSlot.Activate`；
- 有内存上限的原始文件预读、同步编译地图磁盘缓存和已解码图片缓存；
- 并行构造并原子发布 SpaceCore 的独立序列化器，契约不一致时完整回退原实现；
- 仅对严格空内容的 SpaceCore 侧车走快捷路径；非空、未知或已变化的数据继续使用 SpaceCore 原实现；
- 缩短场景切换的视觉淡入淡出，但不把 `Texture2D`、`GraphicsDevice` 或地图显示工作移入后台线程。

存档反序列化、运行时地点构造、状态转移和生命周期仍由星露谷及当前存档序列化 Mod 负责。独立资源缓存缺失、损坏或不兼容时会回退原生路径。

### 要求与实测范围

- Stardew Valley 1.6.15；
- SMAPI 4.5.0 或更高版本；
- 当前运行验收在 Windows 完成；
- Content Patcher、SpaceCore 和 Generic Mod Config Menu 都是可选集成，并非必需依赖。

### 与 SinZational Speedy Solutions 兼容

如果同时安装 SinZational Speedy Solutions，rc.13 会在启动时关闭它的优化行为，让有上限的 SLO 地图缓存和已解码图片路径成为这些资源的唯一优化路径，避免图片数据类型冲突导致无法进档。SLO 只在启动阶段一次性移除 Speedy 已注册的 Harmony 补丁，并尝试注销它的低频记录回调。如果某个安装环境不允许安全注销，才会对对应的低频事件使用空回调后备；开销极低，但不是数学意义上的零开销。图片、地图、音频、传送热路径和逐帧更新中都不会加入 Speedy 检查。

### 与 ZeroXPatch 性能模组兼容

安装以下可选 ZeroXPatch 模组时，SLO 只在当前进程启动阶段执行一次兼容策略，不会修改对方文件或配置：

- `LocationPreload`、`TextureCachePurge`、`StardewStabilizer`、`BackgroundTickThrottler`：它们与 SLO 重叠的地图预加载、强制清理和 NPC Tick 路径会被退休，避免改变原生所有权或打断 SLO 的有界资源生命周期。
- `StardewHighPriority`、`StardewCpuAffinity`、`NPCMapLocationsPerformancePatch`、`AutomateNoMoreLag`、`FasterMenuLoad`：因所有权边界独立而保留；检测到 UI Info Suite 2 时，`FasterMenuLoad` 可能自行关闭。
- 旧的 `EnableBackgroundMapPreparation` 设置始终 fail-closed；安全的同步编译地图缓存仍可用，异常时回退原生 TMX 加载。

在未知多人会话中，所有敏感优化始终关闭。在已识别的在线主机/客机会话中，快速传送默认开启（开关 `EnableFastWarpTransitionsInMultiplayer`），延后图集默认关闭（开关 `EnableDeferredTileSheetsInMultiplayer`），后台图片预热保持关闭；原生游戏加载和本地缓存回退仍是权威路径。该策略只作用于当前进程，不会影响另一台电脑。

### 多人安全边界

SLO 不增加自定义多人消息、NetField、握手字段或主机权威状态写入者。静态审计没有发现网络协议冲突，因此双方安装、只装主机、只装客机在结构上都可以运行；这三种组合的真实验收仍未完成。

在线主机或客机中，SLO 通过独立开关重新放开快速传送（`EnableFastWarpTransitionsInMultiplayer`，默认开）；延后加载非当前图集需要单独开关（`EnableDeferredTileSheetsInMultiplayer`，默认关）；进档前后台图片准备仍保持关闭。普通已解码图片缓存、同步编译地图磁盘缓存以及其他本地只读路径保留原生回退。会话状态未知时按关闭处理；本地分屏与单人同等放开全部功能。Speedy 的抑制只作用于当前电脑，不能影响另一台电脑。联机会话角色变化会输出 `[MULTIPLAYER SESSION]`，每次换图后输出 `[SLO-VIEWPORT SNAPSHOT]`，视口越出地图（黑边几何）时输出 `[SLO-VIEWPORT OOB]`；这些低频标记在详细诊断关闭时也可见，只读取状态、不改变游戏行为。

### 当前性能口径

下面每个项目单独报告。数字来自同一个存档和安装环境，但大多数功能只做了每种条件一次的对比；单次对比是方向性证据，不是稳定保证。

- **点击存档到真正开始读档（`SaveFileSlot.Activate` 固定等待）：** 技术：选档槽创建后只把它自带的等待时间归零（修改 `ActivateDelay`），不替换真正读档（`SaveFileSlot.Activate`、`SaveGame.Load`）。结果：关闭为 `2,380.8 ms`，开启为 `214.5 ms`，点击到 `SAVE LOAD START` 的边界少 `2,166.2 ms`，约 `91.0%`。这不是完整进档百分比。
- **总体进档边界（共同原生 `getLoadEnumerator()`，不是完整 `SaveLoaded`）：** 技术归因：没有能安全单独拆出的功能；这是所有安全功能共同运行时的外层边界。rc.13 沿用已经测量的 rc.12 安全路径；之前比两次无 Mod 观察低 `24.3%–26.6%` 只是描述性差异，不是单一功能的因果收益，也不是严格的 `SaveLoaded` 对 `SaveLoaded`。
- **传送到矿井（场景切换，`Warp`）：** 技术：普通传送获准后只加快黑屏淡入淡出（`Game1.performWarpFarmer`、`ScreenFade.UpdateFadeAlpha`），原生传送和地点切换不变。一次直接对比中，快速传送关闭约 `1,026.7 ms`，开启约 `480.8 ms`，少约 `545.9 ms`，约 `53.2%`。这是初步且只针对这条路线的观察。
- **编译地图缓存（`compiled-map cache`）：** 技术：保存并复用兼容的地图解析结果（`TMXFormat.Load(Stream)` 缓存和兼容性指纹），不适用时回退。一次对比少 `2,119.0 ms`，约 `8.2%`。仅方向性观察，rc.13 已开启。
- **提前准备地图（`background map preparation`）：** rc.13 已退休后台创建 `xTile.Map` 的路径，并强制关闭旧设置。同步编译地图磁盘缓存仍在原生 TMX 边界使用；旧的一次对比只是历史证据，不代表 rc.13 仍在后台准备地图对象。
- **已解码图片缓存（`decoded-image cache`）：** 技术：在 `ModContentManager.LoadRawImageData` 处复用 CPU 已解码图片，命中时返回 SMAPI 兼容的原始图片对象，显卡贴图仍在游戏线程创建。一次对比少 `3,604.2 ms`，约 `13.3%`。仅方向性观察，rc.13 已开启。
- **进档后后台准备图片（`background image preparation`）：** 只有在 `SaveLoaded` 后确认是单人会话才预热 CPU 图片数据；在线或未知会话自动关闭，不在后台创建显卡贴图。不同受控对比的方向相反，因此不发布稳定百分比。
- **后台预读文件（`background file prefetch`）：** 技术：`SaveLoaded` 之后以有上限的速度和容量读取资源，预热系统文件缓存。原始差异为 `1,336.2 ms`，约 `5.3%`，但它在 `SaveLoaded` 之后才开始，不能写成进档加速。
- **延后加载当前画面以外的图集（`deferred non-current tilesheets`）：** 只在受保护的批量加载路径中延后；在线会话需要联机开关（默认关），未知会话始终使用原生图集加载。只看初始进档边界时差 `777.2 ms`，约 `3.2%`，而有效传送对比方向相反，因此不发布稳定百分比。
- **SpaceCore 空数据快捷通道（`empty-sidecar fast path`）：** 技术：只有确认附属文件为空时才跳过完整 XML 往返，其他数据继续走 SpaceCore 原路径。一次对比少 `340.6 ms`，约 `1.4%`，低于确认门槛，不能写成稳定收益。
- **并行建立 SpaceCore 数据转换器（`serializer initialization`）：** 技术：并行建立独立 `XmlSerializer` 后一次性发布，契约不符时完整回退。一次有序对比中开启反而慢 `874.0 ms`，约 `3.8%`，不宣传收益。
- **直接对决：只装 SLO vs 只装其他性能 Mod（2026-08-07 重做，run 36-44）：** 同一存档、各自条件 Mod 集逐轮一致。只装 SLO 的进档在冷热缓存下都约快 3.4 秒（冷 22,578.4 vs 25,983.8 ms，-13.1%；热 22,207.1 vs 25,659.6 ms，-13.5%），debug warp Mine 后进入可操作状态约快 1.1 秒/ .9 秒（冷 -1,071.4 ms，-81.8%；热 -855.7 ms，-77.4%）。两个条件故意使用不同的公共 Mod 集，跨集差值只作描述性证据，不是统计证明；组内重复波动（47-492 ms）远小于约 3.4 秒的跨组差值。本批首轮曾因浏览器视频 CPU 干扰作废并归档 *-INVALID-video-interference；重做值与干扰前有效基线偏差 <0.5%。
- **FastSave：** 完整存档对象替换技术已退休且不安全，不属于 rc.13。

完整双语发布页、证据边界和复现步骤见单独的 rc.13 Nexus 发布页与 TestGuide 压缩包。

早期原型曾在一个包含 218 个地点的存档上测得 `22.2368 秒 -> 11.3166 秒`，即 `49.1%`。该结果依赖后来退休的 FastSave 对象缓存；运行和静态证据证明它不能保留完整 XML 对象图，因此不是 rc.13 成绩。本项目不宣称减少 70% 或 99%。

### 许可证

本项目使用 **GPL-3.0-only** 许可证，见 [LICENSE](LICENSE)。星露谷、SMAPI 及其运行时程序集不包含在本项目中，仍适用各自的许可证。

### 从源码构建

见 [BUILDING.md](BUILDING.md)。项目通过 `GamePath` 构建属性使用你本机已安装的 SMAPI 游戏目录，不在源码项目中写入个人电脑路径。

### 安装

1. 安装 SMAPI；
2. 把 `StardewLoadingOptimizer` 文件夹解压到 `Stardew Valley/Mods`；
3. 启动一次游戏；
4. 可选安装 Generic Mod Config Menu，在游戏中切换内存档位。

不要安装 `StardewLoadingOptimizer-UnattendedTestDriver`；它只是本地开发测试工具，不属于发布包。

### 内存档位

默认选择 **平衡**。修改档位后需要完全退出并重新启动游戏。

- **低内存占用**：降低准备与图片缓存预算，适合内存较小的电脑；
- **平衡**：建议大多数玩家使用的默认档；
- **高内存占用（最优效果）**：为本地只读缓存保留较大预算，不会重新开启已退休的后台地图对象创建。

Generic Mod Config Menu 还可以开关更快的场景切换淡入淡出、**低开销测量标记**、**进档后准备已解码图片（仅单人）**和详细“性能日志”。低开销标记只记录对比边界，不安装原生方法、逐资源或逐帧探针；图片准备只在 `SaveLoaded` 后决定，且不会把 GPU 贴图创建移出游戏线程。修改后都需要完全重启游戏。

### 存档所有权与缓存

每次进档都使用完整的原生/SpaceCore 存档源图。本优化器不会反序列化或发布替代的 SaveGame/地点对象图。rc.13 会从本 Mod 专属 ModData 中删除旧 `FastSaves` 缓存，但不会读取或修改任何存档文件。

缓存目录：

`%AppData%/StardewValley/ModData/neoiw.StardewLoadingOptimizer`

缓存不在存档目录中，也不会被 SMAPI 当作 Mod 扫描。

### 保存与卸载

本 Mod 不直接改写原生存档 XML，也不会向存档加入必须依赖本 Mod 的自定义字段。正常保存仍由 Stardew Valley 和实际拥有存档数据的 Mod 负责。

如果安装了 Generic Mod Config Menu，请在标题界面打开本 Mod 设置，勾选 **清理缓存并准备卸载**，再点击保存。该操作会持久化全部禁用状态、移除本 Mod 的 Harmony 补丁、等待后台写入结束、释放运行时缓存，并删除整个专属 ModData。日志确认完成后，关闭游戏并删除 Mod 文件夹。如果暂时无法安全完成清理，全部优化仍会保持暂停，并在下一次标题界面自动重试。

卸载步骤：

1. 完全关闭游戏；
2. 备份存档；
3. 关闭游戏前，建议先使用上述 Generic Mod Config Menu 操作；
4. 只从 `Mods` 移除 `StardewLoadingOptimizer` 文件夹；
5. 启动游戏并通过原生路径读档；
6. 如果没有使用准备卸载操作，可手动删除本 Mod 独立的 `ModData` 目录。

卸载后的第一次原生读档可能较慢，因为优化缓存不再生效。整个 `%AppData%/StardewValley/ModData/neoiw.StardewLoadingOptimizer` 目录都属于本 Mod，完全关闭游戏后可以全部删除。

只删除 Mod 而保留 ModData 不会影响游戏运行：SMAPI 不会把它当作 Mod 扫描，不会执行代码，也不占用内存或 CPU。负面影响只有磁盘占用和 `last-selected-save.txt` 等本地元数据。rc.13 不再创建存档/地点二进制缓存，并会在启动时删除已退休的 `FastSaves` 目录。

不要在游戏运行时移除 Mod。修改任何存档加载或存档数据 Mod 前都建议备份。源码与静态验证已经支持上述卸载边界；正式发布前仍需完成一次“启用优化器读档并保存，然后移除优化器，再原生读取同一存档”的实测。

### 提供日志

普通模式只保留启动配置、真实错误和安全回退，不安装原生阶段计时、Content Patcher 逐补丁归属、资产关联、逐帧、退出调用栈或周期内存探针。做可比性能测试时，请开启**低开销测量标记**、关闭详细“性能日志”，完全重启后提供 `SMAPI-latest.txt`。详细性能日志只用于一次有界诊断复现，因为它的计时器与输出会产生额外开销。
