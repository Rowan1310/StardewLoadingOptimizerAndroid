# Changelog

## 0.5.0-rc.18 - 2026-08-07

- Re-enabled Fast Warp in known online multiplayer sessions (online host/farmhand) through a new `EnableFastWarpTransitionsInMultiplayer` switch, default on. Unknown sessions stay fail-closed. The re-enable rests on the confirmed and fixed scene-change black-edge root cause (rc.17) and the static multiplayer audit: Fast Warp only speeds the ordinary fade after an already-authorized warp, keeps every native abort boundary (events, minigames, forced remote warps, new day, festivals, world not ready) plus the 8-second watchdog, and writes no position or network state.
- Added `EnableDeferredTileSheetsInMultiplayer`, default off: deferred non-current tilesheet warmup is allowed in known online sessions only when explicitly enabled; unknown sessions always use native tilesheet loading.
- Background decoded-image preparation remains disabled for online sessions; single-player and local split-screen behavior is unchanged.
- GMCM adds the two multiplayer switches; when absent, config.json keys `EnableFastWarpTransitionsInMultiplayer` and `EnableDeferredTileSheetsInMultiplayer` default to `true`/`false`.

### 中文说明

- 联机（在线主机/客机）重新放开快速传送：新增开关 `EnableFastWarpTransitionsInMultiplayer`，默认开；未知会话仍 fail-closed。依据是黑边根因已证实并修复（rc.17）与多人静态审计：快速传送只加速已获准传送的普通淡入淡出，保留事件/小游戏/强制远程传送/新一天/节日/世界未就绪等全部原生中止边界和 8 秒看门狗，不写位置或网络状态。
- 新增 `EnableDeferredTileSheetsInMultiplayer`，默认关：仅在明确开启时允许在线会话延后非当前图集；未知会话始终使用原生图集加载。
- 后台图片准备仍不在联机会话中运行；单人与本地分屏行为不变。
- GMCM 增加两个联机开关；config.json 缺失时新键 `EnableFastWarpTransitionsInMultiplayer`/`EnableDeferredTileSheetsInMultiplayer` 默认 `true`/`false`。

## 0.5.0-rc.17 - 2026-08-07

- Fixed the scene-change black-edge root cause: the compiled-map cache hit path loaded cache entries whose stored tile size multiplied by xTile's process-wide zoom into a polluted 256px static, so the map display size was computed at 4x while drawing stayed at 64px (clamping/drawing desync exposed Game1's background color on the right/bottom map edges).
- R0: after restoring the tile contract on a cache hit, recompute the map's display size via xTile's internal `Map.UpdateDisplaySize()` so clamping always uses the same 64px tile size that drawing uses. A low-frequency diagnostic logs a mismatch if the repair ever fails to take effect.
- R1: cache entries are now stored with the 16px stored tile form (the native TMX tile size) so every reload yields the correct 64px contract; the cache schema moved from `map-cache-v1` to `map-cache-v2` and the retired schema is removed once, so existing polluted entries are discarded and rebuilt safely on the first launch.

### 中文说明

- 修复换图黑边根因：编译地图缓存命中路径在加载缓存 tbin 时，存盘瓦片尺寸乘 xTile 进程级 zoom 会把全局静态写成 256px，地图 display 因此按 4 倍计算而绘制仍是 64px，钳制与绘制脱节，右/下边缘露出游戏清屏底色（黑边）。
- R0：命中路径恢复瓦片契约后，通过 xTile 内部 `Map.UpdateDisplaySize()` 重算地图 display，使钳制始终与 64px 绘制一致；若修复未生效，低频诊断会记录一次不匹配。
- R1：缓存条目统一按 16px 存盘形式写入（原生 TMX 瓦片尺寸），重载恒为正确的 64px 契约；缓存目录由 `map-cache-v1` 迁移到 `map-cache-v2`，首次启动一次性移除旧目录并安全重建，废弃已有污染条目。

## 0.5.0-rc.16 - 2026-08-07

- Diagnostic-only expansion of the viewport observer: `[SLO-VIEWPORT SNAPSHOT]` / `[SLO-VIEWPORT OOB]` markers now also sample `viewportFreeze`, active menu type, active minigame type, event state (`eventUp`/`farmEvent`/`CurrentEvent`), host pause state, warp state, `forceViewportPlayerFollow`, `viewportClampArea`, scripted-camera state (`viewportTarget`/`viewportCenter`/`viewportSpeed`/`viewportHold`), `currentViewportTarget`, `viewportPositionLerp`, and the player tile. This is a pure read-only observer expansion: no behavior, session policy, or optimization path changed. Purpose: identify the writer that freezes the host camera during the multiplayer scene-change black-edge report.

### 中文说明

- 纯诊断扩展视口观测器：`[SLO-VIEWPORT SNAPSHOT]` / `[SLO-VIEWPORT OOB]` 标记追加采样 `viewportFreeze`、活动菜单类型、活动小游戏类型、事件状态（`eventUp`/`farmEvent`/`CurrentEvent`）、主机暂停状态、传送状态、`forceViewportPlayerFollow`、`viewportClampArea`、脚本相机状态（`viewportTarget`/`viewportCenter`/`viewportSpeed`/`viewportHold`）、`currentViewportTarget`、`viewportPositionLerp` 与玩家瓦片。纯只读扩展：不改变任何行为、会话策略或优化路径。目的：在联机换图黑边报告中定位冻结主机相机的写入者。

## 0.5.0-rc.15 - 2026-08-07

- Fixed a diagnostic pipeline defect that swallowed all viewport-observer output: `DrainWorkerMessages()` never drained the `ViewportObserver` queue, so the `[SLO-VIEWPORT SNAPSHOT]` / `[SLO-VIEWPORT OOB]` markers were produced but never reached the SMAPI log. rc.14 LAN reproduction confirmed correct host/farmhand session classification on both sides, but both logs contained zero viewport markers, so the black-edge geometry could not be confirmed from logs. rc.15 only adds the missing drain loop; no behavior, session policy, or optimization path changed.

### 中文说明

- 修复诊断管道缺陷：`DrainWorkerMessages()` 此前漏排空 `ViewportObserver` 队列，`[SLO-VIEWPORT SNAPSHOT]` / `[SLO-VIEWPORT OOB]` 标记已生成但从未写入 SMAPI 日志。rc.14 局域网复现中两侧会话分类正确（主机 role=host、客机 role=farmhand），但两份日志的视口标记均为 0 条，黑边几何无法从日志证实。rc.15 仅补上缺失的排空循环，不改变任何行为、会话策略或优化路径。
- rc.15 联机复现已证实黑边第一分歧：SVE 地图 `FarmhouseTileFix.tbin`/`Mine.tbin` 的 `ViewportFollowPlayer` 属性触发原生 `Game1.UpdateViewPort` 的无钳制玩家居中跟随（FarmHouse 实测 viewport=玩家-中心、越界 96px 持续 4 分钟）；Mountain/Railroad/GrampletonFields 正常。SLO 零 viewport 写入、fail-closed 与两侧角色均复现 → 黑边与 SLO 无因果关系（详见 `AuditArtifacts/SLO-MULTIPLAYER-001-BLACKEDGE-ROOTCAUSE-20260807.md`）。

## 0.5.0-rc.14 - 2026-08-07

- Multiplayer session classification now refreshes on SMAPI `PeerConnected`/`PeerDisconnected` plus a per-second safety net, fixing a confirmed stale-state defect: when a farmhand joined mid-session, the host stayed classified `SinglePlayer` and Fast Warp / deferred tilesheets / background image preparation kept running on the host during the online session.
- Local split-screen is now treated like single-player and runs all sensitive features (Fast Warp, deferred tilesheets, background image preparation). Online host/farmhand and unknown sessions remain fail-closed while the scene-change black-edge root cause is unconfirmed.
- Added a pure-observer viewport diagnostic: `[SLO-VIEWPORT SNAPSHOT]` about one second after each SMAPI `Warped`, and `[SLO-VIEWPORT OOB]` when the viewport is outside the map clamp bounds (the black-edge geometry). It reads viewport/uiViewport/zoom/map/player state only and changes no behavior.
- `[MULTIPLAYER SESSION]` and `[SLO-VIEWPORT` markers are now always visible even when detailed diagnostics are disabled, so online sessions are verifiable from logs without enabling high-frequency probes.

### 中文说明

- 多人会话分类现在会在 SMAPI `PeerConnected`/`PeerDisconnected` 时刷新，并增加每秒分类安全网；修复已证实的陈旧状态缺陷：农场主中途加入后，主机仍被分类为 `SinglePlayer`，Fast Warp/延后图集/后台图片准备在在线会话中继续运行。
- 本地分屏现在与单人同等对待，运行全部敏感功能；在线主机/农工与未知会话在黑边根因证实前仍 fail-closed。
- 新增纯只读视口侦测：每次 SMAPI `Warped` 后约 1 秒输出 `[SLO-VIEWPORT SNAPSHOT]`，视口越出地图钳制范围时输出 `[SLO-VIEWPORT OOB]`（黑边几何判据）；只读取 viewport/uiViewport/zoom/map/player 状态，不改变任何行为。
- `[MULTIPLAYER SESSION]` 与 `[SLO-VIEWPORT` 标记在详细诊断关闭时也始终可见，联机状态无需开启高频探针即可从日志验证。

### 2026-08-07 direct crossover: only SLO vs only other performance mods

- Redo of run 28-35 (invalidated and archived *-INVALID-video-interference because browser video playback saturated one CPU core): run 36-44, same save 农场_412578067, per-condition mod sets byte-identical to the earlier accepted rounds. Only-SLO loaded the save about 3.4 s faster in both cache states (cold 22,578.4 vs 25,983.8 ms, -13.1%; hot 22,207.1 vs 25,659.6 ms, -13.5%) and reached the interactive state after debug warp Mine about 1.1 s /  .9 s faster (cold -1,071.4 ms, -81.8%; hot -855.7 ms, -77.4%). Cross-stack deltas are descriptive only (the two conditions intentionally have different common mod sets); within-condition spreads (47-492 ms) are far below the ~3.4 s delta. The redo values match the pre-interference baseline within <0.5%. All 8 runs: debug-warp-complete, Interactive=True, zero save writes, byte-identical save.

### 2026-08-07 直接对决：只装 SLO vs 只装其他性能 Mod

- run 28-35 首轮因浏览器视频 CPU 干扰作废（已归档 *-INVALID-video-interference），本轮在关闭视频后重跑（run 36-44），同一存档 农场_412578067，各条件 Mod 集与先前有效轮次逐字节一致。只装 SLO 的进档在冷热缓存下均约快 3.4 秒（冷 22,578.4 vs 25,983.8 ms，-13.1%；热 22,207.1 vs 25,659.6 ms，-13.5%），debug warp Mine 后进入可操作状态约快 1.1 秒/ .9 秒（冷 -1,071.4 ms，-81.8%；热 -855.7 ms，-77.4%）。跨集差值仅描述性（两个条件故意使用不同的公共 Mod 集）；组内重复波动（47-492 ms）远小于约 3.4 秒的差值。重做值与干扰前有效基线偏差 <0.5%。8 轮全部 debug-warp-complete、Interactive=True、0 存档写入、存档逐字节一致。

### 2026-08-06 comparison note

- A same-save, common-mod-set comparison recorded two load-only runs without SLO (mean `25,399.3 ms`) and two with rc.13 SLO (mean `21,946.9 ms`), a descriptive difference of `3,452.5 ms` (`13.6%`). This is not an end-to-end release performance claim: the run order and cache labels were not counterbalanced, and none of the four runs observed the required `debug warp Mine` command or a Warp completion boundary. The next comparison must use the recorded SMAPI-console route and activate the real game window after Enter before it may report Mine Warp timing.

### 2026-08-06 对比说明

- 使用相同存档和共同 Mod 集，本轮无 SLO 的两次仅加载运行平均为 `25,399.3 ms`，rc.13 SLO 的两次平均为 `21,946.9 ms`，描述性差异为 `3,452.5 ms`（`13.6%`）。这不是端到端的发布性能承诺：运行顺序和缓存标签没有平衡，四次运行都没有观测到必需的 `debug warp Mine` 命令或传送完成边界。下一轮只有按已记录的 SMAPI 控制台流程执行，并在回车后重新激活真实游戏窗口，才可以报告矿井传送时间。

## 0.5.0-rc.13 - 2026-08-04

- Fixed a release-blocking compatibility failure with SinZational Speedy Solutions. Its image-cache postfix cast SLO's old cache-hit object to SMAPI's concrete `RawTextureData`, which caused Content Patcher image loads to fail and could prevent saves from entering.
- Cache hits now create the current SMAPI-compatible raw image object through a one-time resolved constructor; if the SMAPI contract changes, the cache hit falls back to native image decoding.
- When Speedy Solutions is installed, SLO removes its Harmony optimization patches once at startup and tries to unregister its low-frequency bookkeeping callbacks. Only failed unregistrations use extremely low-overhead empty-handler fallbacks; there is no per-asset, per-frame, or continuous patch scan.
- Speedy's overlapping map/image/Town/audio optimization behavior is suppressed so SLO remains the sole optimizer on those boundaries. This release did not modify Speedy's files and was not runtime-tested in the game; build, static harness, and package checks are the validation boundary for this emergency replacement package.
- Retired background `xTile.Map` creation. The legacy `EnableBackgroundMapPreparation` setting now fails closed, while compatible binary map files remain a synchronous game-thread cache at the native TMX load boundary with native fallback.
- Added a cached multiplayer session policy: online host/farmhand and unknown sessions disable Fast Warp, deferred tilesheets, and background image preparation; the ordinary image cache and synchronous compiled-map cache remain local and fail-closed. No SLO protocol or custom network state was added.
- Moved optional background image preparation behind `SaveLoaded` and require a confirmed single-player session. Worker and profile-writer shutdown is awaited before image cache release.
- Added detailed-diagnostics-only markers for `LocationRequest.Loaded`, `LocationRequest.Warped`, `Game1.notifyServerOfWarp`, and SMAPI `Warped`; unavailable optional markers are logged once and do not change native behavior.

### 中文兼容性说明

- 修复与 SinZational Speedy Solutions 同时安装时的发布阻断问题。旧图片缓存命中对象被 Speedy 的后置补丁强转为 SMAPI 具体的 `RawTextureData`，导致 Content Patcher 图片加载失败，并可能无法进入存档。
- 图片缓存命中现在通过一次性解析出的当前 SMAPI 兼容构造函数创建原始图片对象；如果 SMAPI 契约变化，则回退原生图片读取。
- 检测到 Speedy Solutions 时，SLO 只在启动阶段一次性移除它的 Harmony 优化补丁，并尝试注销低频记录回调。只有注销失败时才使用极低开销的空回调后备；没有逐资源、逐帧或持续补丁扫描。
- Speedy 的重复地图/图片/Town/音频优化行为被抑制，使这些边界由 SLO 作为唯一优化器负责。本版本没有修改 Speedy 文件，也没有进入游戏做运行测试；验证边界是构建、只读静态 harness 和发布包检查。
- 已退休后台创建 `xTile.Map` 的路径。旧 `EnableBackgroundMapPreparation` 设置现在强制关闭；兼容的二进制地图文件仍在原生 TMX 边界由游戏线程同步读取，异常时回退原生 TMX。
- 增加缓存的多人会话策略：在线主机、客机和未知会话关闭快速传送、延后图集加载和后台图片准备；普通图片缓存与同步编译地图缓存仍是本地路径并保留原生回退。没有增加 SLO 网络协议或自定义网络状态。
- 后台图片准备改为 `SaveLoaded` 后再决定，并且只允许已确认的单人会话。释放图片缓存前会等待图片 worker 和配置写入 worker 退出。
- 详细诊断开启时才增加 `LocationRequest.Loaded`、`LocationRequest.Warped`、`Game1.notifyServerOfWarp` 与 SMAPI `Warped` 标记；可选方法不存在时只记录一次，不改变原生行为。

## 0.5.0-rc.12 - 2026-08-04

- Retired rc.11's four detailed-only Harmony observers over closed-generic Content Patcher `Map` methods after two consecutive launches terminated inside CoreCLR with the identical `0xc0000005` failure signature. Detailed diagnostics keep the previously accepted rc.10 outer attribution boundaries.
- Made `AutomaticDiagnosticSnapshotSeconds=0` remain disabled when detailed diagnostics are enabled instead of silently changing it to 60 seconds. Positive values still use the bounded 15-600 second range.

### English measured release notes

- **Save-selection wait:** the fixed wait between clicking a save and actual load start was `91.0%` shorter in one direct boundary test, a reduction of `2,166.2 ms`. This is not a complete save-load percentage.
- **Overall save-load boundary:** rc.12 was `24.3%` to `26.6%` below two no-Mod observations at the shared native `getLoadEnumerator()` boundary. This is not a complete `SaveLoaded` comparison and is descriptive only, not causal or per-feature proof.
- **Warp to the Mines:** Fast Warp was about `53.2%` faster, or `545.9 ms`, in one direct `debug warp Mine` pair. This is preliminary and route-specific.
- **Compiled map cache:** one pair observed about `8.2%` or `2,119.0 ms` less with the cache enabled; directional only.
- **Background map preparation:** one pair observed about `6.8%` or `1,786.6 ms` less; directional only.
- **Decoded image cache:** one pair observed about `13.3%` or `3,604.2 ms` less; directional only.
- **Background image preparation:** the direction reversed between bounded pairs, so no stable percentage is published.
- **Background file prefetch:** the raw pair differed by about `5.3%`, but prefetch starts after `SaveLoaded` and is not a save-load improvement claim.
- **Deferred non-current tilesheets:** the load-only pair differed by about `3.2%`, while the valid Warp pair went the other way; no stable percentage is published.
- **SpaceCore empty-sidecar fast path:** one pair observed about `1.4%` or `340.6 ms` less, below the confirmation threshold.
- **Parallel SpaceCore serializer initialization:** the on observation was about `3.8%` slower in one ordered pair; no benefit is claimed.
- **FastSave:** the complete object-substitution path remains retired and is not part of rc.12. The historical `49.1%` prototype result and the `70%` target are not rc.12 release results.

The full project-by-project wording and evidence limits are in [`SLO-RC12-RELEASE-COPY-20260804.md`](AuditArtifacts/SLO-RC12-RELEASE-COPY-20260804.md).

### 中文发布测量说明

- **选档等待：** 点击存档到真正开始读档之间的固定等待，在一次直接边界测试中少了 `91.0%`，即 `2,166.2 ms`。这不是完整进档百分比。
- **总体进档边界：** 在共同原生 `getLoadEnumerator()` 边界，rc.12 比两次无 Mod 观察低 `24.3%–26.6%`。这不是完整 `SaveLoaded` 对比，只是描述性差异，不是因果或逐项目证据。
- **传送到矿井：** 一次直接 `debug warp Mine` 对比中，快速传送约少 `53.2%`、`545.9 ms`。这是初步且只针对该路线的观察。
- **编译地图缓存：** 一次对比开启后约少 `8.2%`、`2,119.0 ms`，仅方向性观察。
- **提前准备地图：** 一次对比开启后约少 `6.8%`、`1,786.6 ms`，仅方向性观察。
- **已解码图片缓存：** 一次对比开启后约少 `13.3%`、`3,604.2 ms`，仅方向性观察。
- **进档前提前准备图片：** 不同受控对比的方向相反，因此不发布稳定百分比。
- **后台预读文件：** 原始差异约 `5.3%`，但预读在 `SaveLoaded` 之后才开始，不能写成进档加速。
- **延后加载当前画面以外的图集：** 初始进档对比约 `3.2%`，但有效传送对比方向相反，因此不发布稳定百分比。
- **SpaceCore 空数据快捷通道：** 一次对比约少 `1.4%`、`340.6 ms`，低于确认门槛。
- **并行建立 SpaceCore 数据转换器：** 一次有序对比中开启反而慢约 `3.8%`，不宣传收益。
- **FastSave：** 完整对象替换路径已退休，不属于 rc.12。历史 `49.1%` 原型和 `70%` 目标都不是 rc.12 发布成绩。

完整的项目拆分、白话术语和证据边界见[`SLO-RC12-RELEASE-COPY-20260804.md`](AuditArtifacts/SLO-RC12-RELEASE-COPY-20260804.md)。

## 0.5.0-rc.11 - 2026-08-01

- Added detailed-diagnostics-only nested timing for Content Patcher map `ApplyLoad`, raw content-pack `Load`, `ApplyEdits`, and concrete `EditMap` execution. The summary records exclusive time by target asset, source file, content pack, and patch type.
- The new observers distinguish raw TMX/TBIN loading, map validation/publication overhead, and map edits without changing asset values, patch order, cache behavior, or native location ownership.

## 0.5.0-rc.10 - 2026-08-01

- Added detailed-diagnostics-only Content Patcher attribution for the four installed patch `UpdateContext` implementations, grouped under their outer `add` or `update-*` scope and owning content pack/patch type.
- The new probes are prefix/postfix observers only. They do not modify patch results, context, invalidation sets, assets, or Content Patcher lifecycle, and are absent when detailed Performance logs are off.
- Recorded an early directional observation for Balanced decoded-image preparation; later balanced pairs reversed direction, so no stable percentage is published. Compiled-map preparation likewise remains directional under the current warm/unknown cache state.

## 0.5.0-rc.9 - 2026-08-01

- Added a title-screen-only **Low-overhead measurement markers** option which records only save-menu readiness, save-load, save-write, and completed/aborted Fast Warp boundaries without installing detailed native, per-asset, or per-tick probes.
- Added a Generic Mod Config Menu A/B switch for title-screen decoded-image preparation. The switch only controls the existing bounded CPU-pixel warmup; GPU texture creation, Content Patcher, and native save/location ownership are unchanged.
- Advanced the stable config profile to version 12 while preserving the selected memory profile, Fast Warp choice, and new performance-experiment choices across normalization.
- Kept detailed Performance logs as a separate diagnostic mode; final comparisons use detailed logs off and low-overhead markers on.

## 0.5.0-rc.8 - 2026-07-31

- Retired the FastSave SaveGame/location substitution pipeline after rc.7 failed at day end and a complete XML-versus-NetFields comparison found semantic differences in 69 of 218 location graphs, including nested animals, NPCs, and objects.
- Restored the active native/SpaceCore serializer as the sole source owner and native `(map, name)` locations as the sole runtime owners; removed all direct publication, self-transfer, deferred-map, callback, light, patio, seasonal, and lifecycle compensation owned by FastSave.
- Removed FastSave configuration and Generic Mod Config Menu options, advanced the stable config profile to version 11, and added bounded deletion of the retired `FastSaves` directory inside this mod's dedicated ModData without touching save files.
- Kept independently proven resource caches, prefetch, faster warp fades, SpaceCore serializer construction parallelization, and the exact-empty SpaceCore sidecar shortcut.
- Reclassified the former 49.1% result as a historical prototype measurement; rc.8 requires a new native/SpaceCore-source performance baseline.

## 0.5.0-rc.7 - 2026-07-31

- Added a title-screen-only Generic Mod Config Menu option, **Clean caches and prepare to uninstall**, which executes only when the config form is saved.
- Persistently disables every optimizer path, removes this mod's Harmony patches, stops runtime event handling, waits for background readers/writers, releases in-memory caches, and deletes the dedicated ModData directory.
- Keeps all optimization suspended and retries cleanup on the next title screen if a background worker or file lock prevents safe deletion.
- Documented that abandoned ModData is inert but retains disk space, the last selected save name, and `.slofast` binary save-cache content.

## 0.5.0-rc.6 - 2026-07-31

- Replaced the Beach-only FastSave workaround with one exact-slot `mapPath` publication boundary: native `NetFields.ReadFull` still owns every derived callback while the live location keeps `mapPath` null, then the captured path is validated and published after all fields finish.
- Restored the original `NetString` object to the exact first `NetFields` slot in `finally`, including failed reads, without masking the native read exception.
- Retired the optimizer-owned `Beach.fixBridge` patch and replay path; Beach, Forest, island, and Volcano callbacks now rely on their native `mapPath != null` guards.
- Rejected persistent `MineShaft` sidecar records to native loading because its `mapImageSource` callback dereferences `Map` without a null guard.
- Added an eight-second one-second-tick watchdog which clears a stale Fast Warp arm when no fade updates arrive, leaving the native fade untouched.
- Documented the source-level safe-uninstall boundary and that the mod's entire dedicated ModData directory may be removed after the game is closed.

## 0.5.0-rc.5 - 2026-07-31

- Deferred the native `Beach.fixBridge` map mutation only while FastSave reconstructs a mapless location shell, then replayed the same native method when the Beach map is materialized.
- Kept all generic `NetFields.ReadFull` callbacks active, including the light-texture initialization restored in rc.4.
- Added bounded Beach bridge deferral/replay counters and a static reproduction of the exact `mapPath -> bridgeFixed -> fixBridge` callback chain.

## 0.5.0-rc.4 - 2026-07-31

- Restored native `NetFields.ReadFull` callback ownership in FastSave reconstruction instead of temporarily removing callbacks without replaying their consumed changes.
- Retired sidecar-restored `GameLocation.sharedLights`, which native XML intentionally treats as runtime-only, and left native object/furniture/ring/map lifecycle responsible for rebuilding it.
- Added native fallback when a reconstructed base-game light still has no texture, plus bounded post-lifecycle, player-entry, and pre-draw light identity diagnostics.
- Replaced the misleading `callbacksPreserved=True` message with an explicit native-callback and transient-light contract summary.

## 0.5.0-rc.3 - 2026-07-30

- Fixed Generic Mod Config Menu registration: its consumed API interface is now public, as required by SMAPI.
- Corrected the false "Generic Mod Config Menu is not installed" fallback which followed the rejected non-public API mapping.

## 0.5.0-rc.2 - 2026-07-30

- Replaced separate diagnostic/release builds with one DLL and a restart-required Performance logs option in Generic Mod Config Menu.
- Made the default logging-off path skip native timing, asset correlation, per-tick, exit-stack, footprint, and periodic snapshot probes instead of merely hiding their summaries.
- Moved the operational save-load boundary onto the existing last-selected-save hook, so diagnostics no longer own cache/prefetch behavior.
- Retired high-frequency per-patch Content Patcher `UpdateContext` instrumentation; diagnostic mode retains coarse Content Patcher boundaries, slow assets/ticks, cache state, and periodic process memory.
- Added managed, working-set, private-memory, GC, and thread-pool fields to periodic process snapshots.
- Added GPL-3.0-only licensing, portable `GamePath` build configuration, and a clean source-release package.

## 0.5.0-rc.1 - 2026-07-30

- Froze the prototype.33 performance architecture after a measured 49.1% save-load reduction on the reference setup.
- Added Low memory usage, Balanced, and High memory usage (best performance) profiles; new installs default to Balanced.
- Added English-first and Chinese Generic Mod Config Menu integration.
- Disabled the development sidecar validation probe and detailed periodic diagnostics by default.
- Made fast-save private-member contract drift disable the optimization and fall back to native loading instead of failing type initialization.
- Added current installation, cache, logging, performance-scope, save, and uninstall documentation.
- Retired the misleading 70%/99% performance claim from release naming and documentation.
