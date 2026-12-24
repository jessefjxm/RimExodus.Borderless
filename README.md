# RimExodus Borderless — 无边世界

## **视野里永远不会出现黑色虚空：镜头走到哪里，哪里就有地图。**

RimExodus 本体把地图的硬边界变成了接缝，让单位可以走过去。但只要镜头靠近边界、拉远、或者切一次焦点，
画面四角或整屏仍会露出**没被画出来的黑色虚空**——因为"能走过去"和"眼睛看不到墙外"是两件事。

本包做的就是后一件：**把视野覆盖满，让世界真的看起来无边无际。** 没有黑边、没有黑角、没有整屏闪黑，
镜头可以一路平移过一张又一张地图，看到的永远是连着的地形。

> 一句话对比：RimExodus 让边境**可以走过去**；RimExodus Borderless 让镜头**永远看不到墙外**。

### 这个"不露虚空"由三层一起保证

| 层 | 做法 | 不这么做会怎样 |
|---|---|---|
| ① 地图先铺好 | 每张有效地图（有玩家单位 / 玩家家园）周围 0–5 圈空白地块**提前**生成，逐圈推进 | 镜头附近没有已加载的图 → 直接是黑的 |
| ② 镜头只走有立足点的地方 | 可移动范围 = 所有**有效地图**方框的并集；越界就夹回最近合法矩形，**任何情况下都不改缩放** | 镜头能被推到图外 → 露黑 |
| ③ 接缝本身也不留缝 | 虚空格在**烘焙地形层的那一刻**临时垫上邻图地形，随后立即还原；顶点处 1–2 格由 RE 的补画 / 本包的顶点裁决兜住 | 邻图水面边缘渐隐露底 → 沿接缝一条黑带/亮线；顶点处露黑 |

②③ 是本包补的；③ 的垫底逻辑现在由 RE 本体执行（Borderless 保留让位副本与单图闸门）。帧级的"整屏黑一帧/帧中切图缺图"自
**RimExodus Framework 1.0.8** 起由框架的帧事务接管，本包不再重复打补丁（见第二节）。

这三层只解释“不露虚空”；完整功能是下面的五块（铺图 / 镜头 / 接缝视觉 / 接缝内容 / 防呆）。

---

**依赖**：Harmony（`brrainz.harmony`）→ RimExodus Framework（`RimExodus.Framework`）→
RimExodus — Seamless World（`RimExodus.SeamlessWorld`）→ 本包（`RimExodus.Borderless`）。
**支持** 1.6 / 1.7。**构建标记** `build=backport-1.1.0`（见 `Player.log` 里 `[RimExodus.Borderless] build=` 一行）。

**支持范围**：RimExodus 需开启「使用 REF 地图底层」(`frameworkBackendEnabled=true`) +「高兼容性原版邻图渲染」(`nativeNeighborRendering=true`)。这是本包唯一支持/验收的路径；RimExodus 的 legacy 后端只作回退，legacy 下出现的接缝/渲染问题不在支持范围（不保证、不修）。

- **源码仓库**：<https://github.com/jessefjxm/RimExodus.Borderless>
- **Steam 创意工坊**：<https://steamcommunity.com/sharedfiles/filedetails/?id=3848488538>
- **许可证**：MIT（见 [LICENSE](LICENSE)）

---

## 实机图库与宣传片

**宣传片（YouTube，4 分 38 秒，1080p60）**：<https://www.youtube.com/watch?v=XeTB0w0v5QU>

- 7 张活跃地图连续跨图一镜到底（1 倍速未暂停、UI 全程开启，焦点/殖民者栏随镜头切换）
- 雪天绕家园地图一圈一镜到底（1 倍速未暂停、存档原始倍率未修改、回到起点）
- 干净的 4K 全景：草原 / 温带森林 / 针叶林 / 热带雨林 / 荧光森林 / 沙漠 / 苔原 / 海岸与河流

> 图片均来自工坊图库与 `workshop/screenshots/`；点击可看大图。

<table>
<tr>
<td width="50%"><img src="workshop/screenshots/01-coast-mixed.jpg" width="480"><br><sub>海岸与混合地形</sub></td>
<td width="50%"><img src="workshop/screenshots/02-grasslands.jpg" width="480"><br><sub>草原（void-aware 重拼）</sub></td>
</tr>
<tr>
<td width="50%"><img src="workshop/screenshots/03-temperate-forest.jpg" width="480"><br><sub>温带森林</sub></td>
<td width="50%"><img src="workshop/screenshots/04-boreal-forest.jpg" width="480"><br><sub>针叶林（修补湖面截断）</sub></td>
</tr>
<tr>
<td width="50%"><img src="workshop/screenshots/05-tundra.jpg" width="480"><br><sub>苔原（无雪裁切）</sub></td>
<td width="50%"><img src="workshop/screenshots/06-desert.jpg" width="480"><br><sub>沙漠（同群系黄褐裁切）</sub></td>
</tr>
<tr>
<td width="50%"><img src="workshop/screenshots/07-tropical-rainforest.jpg" width="480"><br><sub>热带雨林</sub></td>
<td width="50%"><img src="workshop/screenshots/08-glowforest.jpg" width="480"><br><sub>荧光森林</sub></td>
</tr>
<tr>
<td width="50%"><img src="workshop/screenshots/09-river.jpg" width="480"><br><sub>河流</sub></td>
<td width="50%"><img src="workshop/screenshots/10-focus-switch.jpg" width="480"><br><sub>焦点与 UI 同步切换</sub></td>
</tr>
<tr>
<td width="50%"><img src="workshop/screenshots/11-seam.jpg" width="480"><br><sub>接缝连续</sub></td>
<td width="50%"><img src="workshop/screenshots/12-sky.jpg" width="480"><br><sub>共享天空</sub></td>
</tr>
<tr>
<td width="50%"><img src="workshop/screenshots/13-motion.gif" width="480"><br><sub>跨图焦点切换 GIF</sub></td>
<td width="50%"><img src="workshop/screenshots/14-motion-poster.jpg" width="480"><br><sub>一镜到底海报</sub></td>
</tr>
<tr>
<td width="50%"><img src="workshop/screenshots/15-snow-loop.gif" width="480"><br><sub>雪天绕家园地图一圈 GIF</sub></td>
<td width="50%"><img src="workshop/screenshots/16-snow-loop-poster.jpg" width="480"><br><sub>雪天环线海报</sub></td>
</tr>
</table>

---

## 五块功能地图（先看这个）

> 玩家向的完整说明看本节和下面的“一、逐项说明”；**agent 向的功能地图、owner 分工、设置项口径**看
> 本机工作区 `docs/design/borderless-feature-map.md`（该文件在 rimworld-mod-lab 仓库，不在本 mod 仓库）。

| 核心块 | 玩家看到什么 | 主要细分 |
|---|---|---|
| **铺图** | 镜头附近一直有图，不会推到黑里 | 0–5 圈、只给有效图、逐圈推进、封存前哨恢复、邻圈不休眠、切图预热 + 分帧预算 |
| **镜头** | 能连续走、自动换图、能往外看邻居 | 有效图并集范围、绝不强制缩放、焦点三规则、空图回焦、点击归属、点击不跳格 |
| **接缝视觉** | 两张图之间看不出缝 | void 垫底、顶点裁决、单图不垫假地形 |
| **接缝内容** | 两边是同一个世界，不是两张各画各的 | 地形/屋顶/岩/建筑/污物厚度镜像、污物补齐、物品只留一份、影子只读、建筑过滤、void 清理 |
| **防呆** | 不红字、不刷屏、不被踢出地图 | 接缝扣留、跨图近战兜底、特殊树、信件防刷屏、殖民者栏隐藏空图、旧档空壳 |

> 另有 **降频地图的 tick 白名单**（2026-12-13 自视觉兼容包迁入，`Source/TickWhitelist.cs`）：
> **让下雪、结冰等影响地面视觉效果的 Tick 不再因为性能优化而减速，邻居地图也能同步下雪、结冰**；
> 代价是少量性能损耗。实现上是在降频跳过的 tick 里补跑天气 / 温度 / 风 / 积雪 / 结冰（见 §一.11）。

### 你这套配置里，谁在干活

| 层 | 谁 |
|---|---|
| 帧宿主 / 合成 / 邻图绘制 | RE + REF |
| 光照 / 天色 | 光照层 = 上游 RE/REF 原版路径（各图原版 `SectionLayer_LightingOverlay`，不换材质/不建网格）；共享天空 tint 由本包 `SkyTintBlend` 按相机位置 24 格权重混合各参与图自己的天空色 + 切焦 0.25s 缓动（2026-12-16） |
| 镜头范围 / 自动切图 / 点击归属 | Borderless |
| 铺图 / 接缝内容 / 防呆 | Borderless |
| 接缝 void 垫底 | RE 本体（Borderless 旧副本自动让位，只加“单图不垫”闸门） |
| legacy 的补画 / 帧修复 | 已退役 / 让位；native 下不跑 |

**设置页**：2026-12-12 起 RE 已换成干净 main 构建（无「无边世界」页/旧相机类），日常只动
`RimExodus Borderless` 页。旧 `feature/endless-view` 构建才有那个页（已归档）；不要再按旧页找开关。

**新档 vs 旧档**：顶点裁决、整图生成一致（调试）只影响之后新生成的地图；旧档地形已经固化，
靠垫底、补画、镜像遮。REF 底层要重启；原版邻图渲染立即生效。

功能默认值：Borderless 页大多默认开，视觉实验与整图生成调试项默认关；另有一批 2026-12 的新功能写死常开，
设置页里没有开关（完整清单见上面的 agent 文档）。

<img width="1920" height="1080" alt="2026-11-29 23-18-49" src="https://github.com/user-attachments/assets/a0f60013-af37-4016-9d46-e06ffcd5a024" />

---

## 一、逐项说明（玩家版）

> 这里保留 2026-11 之前的主要项；2026-12 新增的接缝内容一致、防呆、点击、顶点裁决、整图生成一致（调试）等，
> 见上面的“五块功能地图”和 `docs/design/borderless-feature-map.md`。

### 0. 总开关（`BorderlessSettings.endlessWorldEnabled`）

本包有相当一部分补丁挂的是**原版方法**（`SectionLayer_Terrain.Regenerate`、
`SectionLayer_LightingOverlay.Regenerate`、`Pawn.ExitMap`、`CameraDriver.Update`…），它们会在所有地图上被调用。
总开关关闭后，这些补丁在入口处直接放行原版——不会出现"功能关了、补丁还在改别的图"。
这是 RimExodus 作者 2026-12-04 拒绝 PR 时明确指出的风险，本包按"总开关 → 单项设置 → 只作用于无缝图"
三道门处理。

### 1. 自动生成周边地图（`Source/AutoNeighborLoader.cs`）

每张**有效地图**周围 N 圈（设置项，0–5，默认 1）的空白地块，排队交给本体预加载队列分帧生成。

- 有效地图口径 = **本体标准**：`Map.IsPlayerHome || 图上有玩家阵营 spawned pawn`
  （与 `RimExodus.SeamlessMapGovernance.HasPlayerPawn` 同口径，本包不另立标准）。
- **逐圈推进**（2026-12-04 移植）：目标地块必须已经贴着某张已加载地图才会排队——保证新图生成时
  总有参考邻图参与接缝混合（代价是每圈多等约 3 秒）。
- 只补世界里**还没有任何 MapParent** 的空白地块：派系基地、任务地点、营地、已加载/休眠邻图一律跳过
  （不生成、不唤醒）。
- 同一 (源图, 目标地块) 失败后 2500 tick 退避；单次扫描最多排队 24 张（5 环也不会一次刷爆）。

### 2. 连续摄像头（`Source/Camera/CameraRange.cs`、`Source/Patches/Patches_CameraDriver.cs`）

原版 `CameraDriver.Update` 把镜头夹在当前地图 `[2, size-2]`。本包把它们放宽成
**"所有有效地图的正方形并集"**（每张图贡献自己的 `[2, size-2]`，按 `SeamlessViewProjection` 平移到宿主坐标系），
夹取 = "点在任一矩形内，否则夹到最近矩形"。

- 只在**有效地图**上扩展：一张没人没家的新图周围只有无人邻图时，活动范围必须与纯原版完全一致——
  这样周围一圈邻图正好盖住黑底。当前图若是无效图（点进空邻图观察），**不计入范围**。
- transpiler 只原地修改 `CameraDriver.Update` 里正好两个 `Mathf.Clamp(float,float,float)` 的 operand
  （不替换 `CodeInstruction`，避免丢 labels）；数量不对只记一条 Warning 并原样返回。
- Postfix 夹取后必须同时：写回私有 `rootPos`、立刻 `ApplyPositionToGameObject`、
  作废 `lastViewRectGetFrame`（否则本帧邻图渲染按旧视野裁剪 = 一帧黑）。
- **不再有视野覆盖守卫**：2026-12-04 用户实机明确要求"任何情况下都不强制缩放"
  （RE 分支曾把 `RootSize` 60 → 55.1 → 44.5 一路压下来）。镜头只由玩家输入 + 有效地图并集决定。

### 3. 焦点跟着镜头走（`Source/Patches/Patches_CameraFocusFollow.cs`）

镜头中心进入另一张**有效地图**自己的六边形时切 `CurrentMap`，并把镜头平移到新图坐标系里的同一世界位置。
三条规则（2026-12-04 用户定稿）：

- 镜头移动、中心进入有效地图 ⇒ 强制切（有效→有效、无效→有效都一样）；按地图自己的六边形判，不按方框；
- 玩家**点击**无效地图里的 tile/实体切过去的焦点 ⇒ 不自动切走，直到镜头中心离开那张无效图自己的多边形（点中缝上实体另有 8 格锚点容差）；
- 在无效地图内移动、没进入有效地图 ⇒ 不切。

不再有多帧静默/回切冷却：自动切图后只保留 1 帧重入保护（挡同一帧重复调用）；任何 10/90 帧冷却都会表现成“停下来一秒才切”（2026-12-08 用户复现）。
调用点是 `Game.UpdatePlay` 前缀（帧起点，早于 REF 冻结本帧宿主）。

### 4. 地图栏隐藏无人图（`Source/Patches/Patches_ColonistBar.cs`）

顶部殖民者栏里"非玩家家园 + 没有玩家阵营 spawned pawn"的分组框从 cache 里移除，并重建三个派生缓存
（`cachedDrawLocs` / `cachedReorderableGroups` / `cachedScale`）。

- 家园（含暂时无人的家）始终保留。
- `hideCurrentEmptyMapGroup`（默认开）：正在看的空邻图也一起隐藏——点进空邻图不该先冒一个空框、
  焦点跟随切走后又消失。关掉后当前图始终保留（v1.0.0 口径）。
- 三个实现细节见文件头注释（内层过滤会算错缩放、必须用构造器重建 `Entry`、必须重建派生缓存），回退会立刻出视觉 bug。

### 5. 接缝扣留（`Source/Patches/Patches_SeamExitHold.cs`）

原版"走出地图 = 进/组远行队"在无缝世界里会把走到边境线的玩家 pawn 踢到大地图。开启后取消这次离场、
`StopDead+StopAll` 停在原地；对端没生成就顺手排队生成。只处理挂 `SeamlessTileManager` 的接缝地图上的
玩家阵营 pawn；任务传送门、运输舱、被俘等其它离场路径保持原版。

### 6. 接缝一圈虚空垫底（`Source/Patches/Patches_SeamGapBake.cs`，默认开）

每张无缝图的多边形外都铺着透明的 `RimExodus_Void`（`dontRender`）——那些格当前图什么都不画；
邻图是之后才画的，若邻图在那里是水面（边缘 alpha 渐隐、本身透明），背后没有不透明内容，
镜头清色就透出来，成为沿接缝的一条深色带/亮线。

本包在 `SectionLayer_Terrain.Regenerate` 前后做一次**临时地形替换**：把「本段里是 void、且邻图覆盖到」的格
临时写成要垫的地形，让原版按那块材质烘焙，Postfix 立即还原。

- 不改地形数据（只在调用栈内改 `topGrid`）、不刷 PathGrid、不标 dirty、不影响存档。
- 垫什么：邻图非水实体地形 → 本段最近的本图实体地形 → 邻图水面（兜底）→ 本段最常见地形 → `Gravel`。
  **水面不能优先**：本图 terrain 层在那里没有水深 RT，`TerrainWater` 会渲染成纯黑。
- 只处理 `SeamlessTileGraph.PopulateNeighbors(map)` 非空的地图（= 参与无缝层）。
- `seamBakeEnabled` 可关：它在这些图每次重建地形层时都会跑，曾在超远视野下被怀疑拖帧（见"已知限制"）。

### 7. 视野空洞补画（**已退役**，2026-12-08）

历史上本包自己算「六边形顶点处 1–2 格谁都不画」的空洞、把补画命令追加进 RE 的 `drawCommands`。
**现在这一步由 RimExodus 自带的 `SeamlessTileRenderer.CollectViewBackdrop` 承担**，加上本包
`Patches_VertexPatch` 已经给这些顶点格指定了 owner（`voidNow=0 ownerless=0`），所以本包那份长期空转：

- 自 2026-12-05 起，检测到 RE 有 `CollectViewBackdrop` 就整体让位、一格不产；
- 2026-12-08 按用户确认退役，代码在 `_attic/retired-20261208-viewbackdrop-seamgap/`（不随包发布）；
- `viewBackdropEnabled` 设置项一并删除；
- **API 出口保留**：`SeamlessViewBackdrop` / `ViewBackdrop` 两个类型还在（`Cells` 恒为空集合），
  因为 Waves 兼容包用反射按名查找它们，类型缺失会让补画浪层停用。

若将来换回**没有** `CollectViewBackdrop` 的旧 RE，从 `_attic` 把 `Patches_ViewBackdrop.cs` 搬回来即可恢复。

### 8. 过缝不闪（`Source/Patches/Patches_DormancyVisibleRing.cs`）

- **可见邻图不休眠**：给 `SeamlessDormancyManager.Sleep` 加 Prefix，当前图的直接邻图拒绝休眠，
  改用本体降频入口 `SeamlessTickThrottle.Throttle` 冻结（画面留得住、模拟照样省 CPU）。
- **进图/镜头移动时唤醒休眠邻圈**：进图唤醒一次，镜头移动时每 60 帧补一次；手动休眠的尊重不动。
- **靠近接缝提前解冻对端**：玩家 pawn 距边界 ≤12 格时，把那个方向的邻图从降频里解出来，
  并补唤醒它自己的休眠邻圈——避免"到空图才闪、回有 pawn 的图不闪"的不对称。
- **native 几何第二圈预唤醒并保持（2026-12-15 bug211 过图焦点切换卡顿）**：native 邻图合成的
  footprint 几何集包含 visible 图的直接邻图（geometry-only 第二圈）。`EnsureRingAwake` 与 Sleep
  拦截把第二圈已加载图预唤醒并保持“醒着但冻结”（`FreezeInstead`），避免切焦点或休眠扫描时
  WAKE/SLEEP 改变几何集、导致 REF 裁切缓存整体失效重建；仅在 `RenderBackend.Native` 且正常
  `Playing` 帧（非读档/长事件窗口）生效，legacy 保持原行为，手动休眠仍尊重。
  回退：设置 `keepVisibleRingAwake=false` 关闭整个邻圈保活；或放置 `%TEMP%\rex-no-geometry-ring`
  临时关闭第二圈（默认不写文件，启动读取一次）。副作用是第二圈图从休眠变为 RE 降频（默认 50%）
  模拟，可用该门控做 A/B。

### 8.1 读档/长事件窗口门禁（2026-12-15，bug211 读档竞态）

- 异步读档（`Game.LoadGame` 在 `LongEventHandler` 后台线程执行）期间主线程仍每帧调用 `CameraDriver.Update`，而读档线程在 `Map.FinalizeLoading` 写 `MapPawns`；原版 `MapPawns.AssertMainThread` 在长事件期间特意放行读档线程。Borderless 的 `CameraDriver.Update` 前后缀/转译 `ClampX/Z`、`Game.CurrentMap` setter 前后缀、邻圈唤醒/Prewarm、焦点回退/跟随、相机范围等所有会触碰 Map/MapPawns/Dormancy 的入口，现在统一先过 `LoadWindowGuard`：仅在**主线程 + `ProgramState.Playing` + 无 `LongEventHandler`（`AnyEventNowOrWaiting`）+ Game/CurrentMap/World/TickManager 就绪且 CurrentMap 未 Dispose** 时执行。
- 读档/新游戏/菜单阶段只复位节流与旧图缓存，不碰 Map；读档事件结束后的第一稳定帧自动恢复并立即补一次邻圈唤醒/Prewarm。读档线程可达的 `Game.CurrentMap` setter 入口使用不缓存的 `EvaluateStablePlaying()`（第一道检查 `IsInMainThread`）。
- 门禁按渲染帧缓存（每帧只完整判定一次）；已被上层门禁覆盖的热路径（`IsEffectiveMap`、`CameraRange.*`、周期唤醒/Prewarm 等）不再重复判定，避免每帧 30+ 次完整判定把 66fps 帧推过 Waylith pacing 阈值（2026-12-15 曾因此出现 25ms/8ms 双峰回归）。
- 休眠拦截（`Sleep Prefix`/`IsVisibleNeighbor`/`FreezeInstead`）只按 `ProgramState == Playing` 门禁、不要求“无长事件”：`Prefs.PauseOnLoad` 的首个单 tick 在 `LongEventHandler.ExecuteWhenFinished` 回调里，仍按旧行为把休眠改为降频冻结，而不是先真睡再唤醒。
- 游戏内同步长事件（自动保存等，Playing 且长事件排队瞬间）不会把连续镜头退回原版当前图方框：`ClampX/ClampZ` 使用上一稳定帧的 `CameraRange` 纯数学并集缓存，事件结束恢复。
- 无新增设置项/`%TEMP%` 开关；回退旧行为可换回 Borderless `42b58d50acc90e5aedbda17e06618fb9`（或源码回退本次改动）。

### 9. 家园一圈保活（**已退役**，2026-12-12）

原先拦截 `SeamlessTileManager.RemoveRollingMap`，阻止唯一 pawn 死后家园周围那圈遮虚空的地块图被滚动删除。
复核后的口径：**删无人的邻图符合设计，临时地图就该按临时地图清理**（用户 2026-12-12 定）；
当前图本身由本体 `m == current` 保活覆盖。代码与设置项已移除，`keepHomeRingAlive` 字段只为旧档兼容保留。

### 10. 汉化

`Languages/ChineseSimplified/DefInjected/` 给本体可见 Def 补中文；本包设置页文案在 `Languages/*/Keyed/`。

### 11. 降频地图的 tick 白名单（`Source/TickWhitelist.cs`，2026-12-13 自 Waves 兼容包迁入）

**用户视角**：让下雪、结冰等影响地面视觉效果的 Tick 不再因为性能优化而减速，邻居地图也能同步下雪、结冰；代价是少量性能损耗。

RimExodus 会按「降频地图 tick 比例」跳过邻图的一部分 `MapPreTick` / `MapPostTick`，天气 / 积雪 / 结冰
随之慢 N 倍（下雪时邻图雪深不动）。这是**模拟层**问题，不是视觉层，所以归 Borderless：

- 两条降频路径都认：主 mod 的 `SeamlessTickThrottle`、框架后端的 `MapTickRates.AllowsMap`；
  Prefix 跳过原方法时本包的 **Postfix 仍执行**，只补白名单子系统。
- PreTick：风 + 温度；PostTick：`WeatherManagerTick` + `WeatherDeciderTick` +
  `SteadyEnvironmentEffectsTick`（降雪/融雪的真正落点）+ `Map.tempTerrain.Tick()`（原版河流/湖泊结冰与融冰，
  `TempTerrainManager.Tick` → `FreezeManager`）+ 水面结冰组件。
- 0% 凝固与休眠图不动；其余图级系统（电力网 / 野生生成 / 事件）仍按降频节奏。
- **旧版 Visual Compat 互斥**：工坊上的 Waves 兼容 1.7.0 自带同名白名单；检测到它就整体让位，
  避免同一 tick 补跑两遍（Waves 重新发布后自动接管）。
- 两个开关：`whitelistWeather`（默认开）、`whitelistWater`（默认开）；受总开关门控。

### 12. 跨图人工光照连续（`Source/Rendering/CrossMapGlow.cs`，2026-12-24）

上游 RE 在 PR #26 反馈中把“接缝两侧人工光照连续”明确留给 Borderless。本包在光照覆盖层生成期间
临时合并直接已加载邻居同一世界格的原始 `GlowGrid` 光照（经 `SeamlessViewProjection.TryProject` 实时偏移），
只影响 `VisualGlowAt` 的返回值/光照网格顶点色：不改持久 glow、玩法、存档或工具提示；灯变化会把对应
邻图 `GroundGlow` 分区标脏；Endless Horizon 激活、非根表层、legacy 或异常时自动退回每图原光。

### 13. 按需检查“为何保持活跃”（`Source/Patches/Patches_KeepaliveInspect.cs`，2026-12-24）

上游 RE 拒绝了 PR #30 的 250-tick 常驻告警；按作者建议改为按需报告：世界地图选中仍在活跃的地块图时，
gizmo 栏出现「检查为何保持活跃」，点击后按当前状态列出当前聚焦/玩家家园、玩家阵营单位（殖民者/动物/
机械体/其它及名单）与活跃威胁；检查面板同时追加一行玩家单位摘要。**没有轮询、没有常驻告警、没有新缓存**。


---

## 二、主要接管点（完整功能地图见 `docs/design/borderless-feature-map.md`）

| 目标 | 类型 | 作用 | 设置项 |
|---|---|---|---|
| `CameraDriver.Update` | transpiler | 放宽 x/z 两个 clamp 成有效地图并集包围盒 | `continuousCamera` |
| `CameraDriver.Update` | Postfix | 并集夹取 + 回焦 + 周期唤醒邻圈（native 含几何第二圈预唤醒）+ 接缝前预热 | `continuousCamera` / `keepVisibleRingAwake` / `focusSwitchCamera` |
| `Game.UpdatePlay` | Prefix | 帧起点：焦点跟随（早于 REF 冻结本帧宿主） | `continuousCamera` |
| `Game.CurrentMap` setter | Prefix/Postfix | 切图前作废旧视野缓存、预热目标图 section、唤醒邻圈；native 下不夹镜头（世界位置由点击精度保持） | 总开关 |
| `SectionLayer_Terrain.Regenerate` | Prefix + Postfix（手动绑定） | 接缝 void 垫底（成对绑定，Prefix 写 / Postfix 还原）；RE 有自己那份时整体让位 | `seamBakeEnabled` |
| `SectionLayer_Terrain.Regenerate` | Postfix（手动绑定） | 实验：禁掉 void 格的 `MatBases.ShadowMask` 子网格 | `hideHoleShadow`（默认关） |
| `SectionLayer_LightingOverlay.Regenerate` | Postfix（手动绑定） | 实验：丢掉重心落在 void 格的三角形 | `hideVoidLighting`（默认关） |
| `SeamlessDormancyManager.Sleep` | Prefix | 可见邻图及 native 几何第二圈拒绝休眠（改降频冻结；`%TEMP%\rex-no-geometry-ring` 可只关第二圈） | `keepVisibleRingAwake` |
| `SeamlessTileManager.RemoveRollingMap` | Prefix | 家园一圈禁止滚动删除 | `keepHomeRingAlive` |
| `SeamlessCameraFocus.TryAutoFocusOnArrival` | Prefix/Postfix | 到图自动聚焦的镜头漂移修正 | 总开关 |
| `Pawn.ExitMap` | Prefix | 接缝扣留 | `holdPawnAtSeam` |
| `JobGiver_AIFightEnemy.TryGiveJob` | Postfix (Priority.Last) | 只丢弃非玩家单位的跨图 AttackMelee 兜底；修 `10 jobs in one tick` | `blockCrossMapMeleeFallback` |
| `GenStep_SpecialTrees.Generate` | Prefix | 无缝图且起始点未设置时跳过特殊树；修 1210 条 `Accessing player start spot` | `skipSpecialTreesOnSeamlessMaps` |
| `ColonistBar.CheckRecacheEntries` | Prefix/Postfix | 隐藏无人图分组（可含当前空图） | `hideEmptyMapGroups` / `hideCurrentEmptyMapGroup` |

> 全部补丁都是"拿不到目标就安全降级"：找不到方法/字段只记 Warning，不改变原版行为。
> `[HarmonyPatch]` 类用**逐类**绑定（`PatchAllResilient`）——`harmony.PatchAll()` 在一个类失败时会把
> 后面的类整段跳过，本包 2026-12-04 起不再用它。
>
> 上表只是主要接管点。2026-12 新增的内容一致性/防呆补丁（顶点裁决、运行时镜像、污物镜像、
> 影子只读、建筑过滤、void 清理、点击归属、点击精度、单图闸门）多数写死常开，设置页没有开关；
> 完整清单、owner 分工与新档/旧档口径见 `docs/design/borderless-feature-map.md`。

---

## 三、设置项

| 设置 | 默认 | 说明 |
|---|---|---|
| **开启无边世界**（总开关） | 开 | 关掉后下面全部不生效，所有补丁放行原版；值保留，重开即恢复 |
| 连续摄像头 | 开 | 镜头在有效地图方框并集里连续平移 + 焦点跟随 |
| 接缝扣留 | 开 | pawn 走到边界不送进远行队，停在接缝上 |
| 跨图近战兜底拦截 | 开 | 只丢弃非玩家单位的跨图 AttackMelee 兜底；保留桥接 Goto 与远程跨图射击 |
| 跳过无缝图特殊树生成 | 开 | 无缝图 + 起始点未设置时跳过 GenStep_SpecialTrees；玩家起始图照常生成 |
| 切焦点后镜头防露黑 | 开 | 焦点切走后视野没被覆盖就把镜头移到新图记忆位置；当前图没人时一次性回焦到活人地图 |
| 可见邻图不休眠 | 开 | 当前图的直接邻图只降频、不整图休眠 |
| 家园一圈保活 | 开 | 与家园/当前地图相邻的地块图不参与"滚动删除" |
| 隐藏无人的地图分组 | 开 | 殖民者栏不再为无人图留空框 |
| 正在看的空图也一起隐藏 | 开 | 只在上一项生效时追加；关掉后当前图始终保留（v1.0.0 口径） |
| 接缝 void 垫底 | 开 | 修接缝黑带/亮线；RE 有自己那份时 Borderless 本就不跑；可关掉做性能 A/B |
| 自动加载环数 | 1（0–5） | 围绕有效地图预生成几圈空白图；逐圈推进 |
| 邻图 section 分帧预算 | 开 | 限制邻图（非当前图）`Section.TryUpdate` 每帧次数 |
| 每帧重建数量 | 6（2/4/6/8/12） | 越小越平滑、新区域边缘出现越晚 |
| 整图生成一致（调试）：世界坐标确定性地形 | 关 | 只影响之后新生成的地图；**接缝可见连续不依赖它**（由 392 + 运行时镜像负责） |
| 整图生成一致（调试）：世界坐标确定性海岸线 | 关 | 同上；会偏离同种子原版的海岸线形状 |
| 实验：虚空暗影 quad | 关 | 实测有时让整片视野变黑，原因未定 |
| 实验：虚空光照 quad | 关 | 开/关对比结果有反复，原因未定 |
| 天气 / 温度 / 风 全速 tick | 开 | 让下雪等影响地面视觉的 tick 不因性能优化减速；邻图雪与天气不再慢 N 倍（2026-12-13 自 Waves 迁入）；代价是少量性能损耗 |
| 水面结冰 全速 tick | 开 | 被降频跳过的 tick 里补跑原版河流/湖泊结冰与融冰（`Map.tempTerrain.Tick`）与结冰组件（WR `Vereisung` 等） |

> 写死常开、设置页没有开关的功能：顶点裁决、运行时镜像、污物镜像、影子只读、建筑过滤、
> void 实体清理、点击归属、点击精度、焦点三规则、信件防刷屏、切图预热、自动铺图（环数 0 可关）。完整清单见
> `docs/design/borderless-feature-map.md` §5.2。

---

## 四、构建与安装

先构建同级 RimExodus（`../RimExodus`）对应版本，再构建本包：

```bash
dotnet build Source/RimExodusBorderless.csproj -c Release -t:Rebuild \
  -p:RimWorldVersion=1.7 \
  -p:RimExodusReferenceDir="<workshop>/294100/3790423611/1.7/Assemblies" \
  -p:RimWorldDir="<RimWorld>" \
  -p:HarmonyPath="<workshop>/294100/2009463077/1.7/Assemblies/0Harmony.dll"
```

产物：`1.7/Assemblies/RimExodusBorderless.dll`（1.6 同理）。安装 = 把 `1.6/`、`1.7/`、`About/`、
`Languages/`、`LoadFolders.xml` 整个目录放进 `RimWorld/Mods/RimExodusBorderless`。

本仓库**不提交编译产物**（`.gitignore` 忽略 `1.7/`、`1.6/Assemblies/*.dll`）；工坊包里带二进制。

---

## 五、诊断开关

| 开关 | 用途 |
|---|---|
| `-borderlesslog` | 打开本包的诊断输出（相机范围、休眠扣留、邻圈唤醒、焦点跟随、接缝垫底） |
| `%TEMP%\rex-force-upstream-compat` | dev A/B：强制 3 项上游兼容补丁生效（在“已修”的本地 RE 上验证补丁本身） |
| `%TEMP%\rex-no-view-origin-fix` | dev A/B：单独放行视图偏移兼容补丁 |

启动日志里的 `[RimExodus.Borderless] upstream-fix probe:` 一行会说明 3 项上游兼容补丁当前是
`compat-active` 还是 `compat-stand-down`（RE 已带修复时让位）。对应上游 PR：视图偏移 #11、
快照岩体 #14、跨图点击镜头 #15。

正常游玩零日志。更早的逐帧探针 / 自动过缝测试钩子（`-borderlessframeprobe`、
`-borderlesstransfertest` 等）随 v1.0.0 的 `FrameRepair`/`FrameProbe`/`CameraTestDriver` 一起退役，
需要时从 git 历史里取回。

---

## 六、已知限制

- 自动环数 ≥3 时，单张有效图会排 18+ 张 250×250 地图，生成时间/内存显著上升；只有"24 张/次 + 2500 tick 退避"，
  没有"总地图数"硬上限。
- **性能口径**：以用户配置档（native、1080p、17 mod）为准；重 modpack/多水场景 native 可能低于 legacy。
  接缝垫底早期被 WIP 探针怀疑到 `MapComponentDraw` 单帧 1840ms，后续分帧预算/缓存改动已覆盖；
  卡顿时先看 `rex-perf` 的 root/collect/draw 分段，不要直接关垫底。
- 接缝顶点那 1–2 格现在由 **RE 自带的 `CollectViewBackdrop`** 与本包的 `Patches_VertexPatch`（顶点归属）
  共同兜住，本包自己那份补画已于 2026-12-08 退役（见 §7）。如果换回不带该方法的老 RE，从 `_attic` 恢复即可。
- `keepHomeRingAlive` / `CameraFocusFallback` 依赖"当前图没人且不是家园"这一状态，座位里只验证过
  家园图（仍有效、不触发），"野外图最后一人死亡"这条组合没有实机触发证据。
- 帧级修复（帧中切图/整屏黑一帧）已由 RimExodus Framework 1.0.8 接管；本包 v1.1.0 移除了自己那份
  （`FrameRepair`）。如果实机发现切图黑帧回归，应优先查 REF 版本，而不是重新加本包的旧修复。
- **旧档地形不追溯**：顶点裁决、整图生成一致（调试）只影响之后新生成的地图；旧档地形已经固化，
  靠垫底、补画、镜像遮。不要拿这些开关解释旧档接缝。
- **还没闭环**：1 格黑线（bug83）、旧档接缝数据不一致（bug87–91 那类）仍在收尾；多层兜底是遮不是根治。
- **设计非 bug**：接缝可搬运物品只有一份，只能在“主人图”那一侧搬；海岸补铺的直边/深海带是 RE 设计
  （边界必须是深海），不是 Borderless 接缝 bug。
- **天色现状（2026-12-16，方案 1）**：旧 native 天色三件套（光照层 glow-only 材质 + 全视野天空网格）已移除，
  室内局部灯光不再被天空色二次相乘，各图光照层保持原版材质/顶点合成。
  仅共享天空 tint（`MatBases.LightOverlay.color`）由 `Source/Rendering/SkyTintBlend.cs` 在 native 下改写：
  按相机中心在参与图多边形上的权重混合各图自己当前天空色（点在多边形内权重 1，否则 `max(0, 1 - 距离/24)`，归一化），
  切焦时按 `1-exp(-dt/0.25)` 缓动（读档/首次/地图列表变化/从停用恢复直接 snap）；
  门控不满足（legacy、总开关关、EH、pocket/Space/非根层/无效 tile/`disableSkyLighting`、参与邻居不合格）时退回上游聚焦图天空色，
  不换材质、不建网格、不新增 draw call、不每帧分配。

---

## 七、给 RimExodus 作者 / agent 的接入指南

本包的一部分能力**天然依赖本体核心**，附属包做不到干净，适合改走 MR（详细证据与建议见 lab 仓库
`docs/design/borderless-backport-and-mr-analysis.md`）：

| 事项 | 为什么附属包做不了 |
|---|---|
| 接缝中心线在正式游玩里被画出来（`Patch_MapInterface_SeamOutline`） | 是本体自己的 patch 里 `GenDraw.DrawLineBetween`，只能在 C# 里改本体 |
| 视野空洞补画（`SeamlessTileRenderer.CollectViewBackdrop`） | 要读写渲染器私有 `drawCommands`/`cachedNeighbors`；且 1.7/Waylith 下自建 quad 出纯黑 |
| 构造器用 `harmony.PatchAll()` 会在某类失败后中断 | 是本体构造器；132-mod 环境实测接缝补丁从未绑定 |
| `SeamlessMapGovernance` / `SeamlessTileRegistry.GetMapWorldTile` 等是 `internal` | 附属包只能用公开面复刻，口径会漂移 |

### 7.1 搬代码时必须遵守的不变量（都是实测踩出来的）

1. **帧的四个时间点要分清**：`UIRootUpdate`（合成）→ `Game.UpdatePlay` 前缀（native 计划）→ tick →
   `Map.MapUpdate`（网格）→ **抓帧**。任何"这一帧用什么地图集合/坐标系"的判定都必须在同一时间点取值。
2. 移动镜头后必须：写私有 `rootPos` → `ApplyPositionToGameObject` → 作废 `lastViewRectGetFrame`，
   三者缺一就是"镜头过去了那边还黑"。
3. 切图的**帧内**不能改镜头坐标系，也不能在帧末恢复——引擎抓帧在 `Game.UpdatePlay` 之后。
4. 休眠/唤醒属于"帧内状态"，在 tick 里改就会造成当帧缺图；要么提前一帧、要么延后到帧末。
5. `MapRenderService.GetView` 对 `host != Find.CurrentMap` 一票否决，任何帧内切图都要补一次计划收集。
6. `ColonistBar` 的条目必须用构造器重建，派生缓存必须重建；只在最外层过滤。
7. 所有对本体的反射/补丁都要"拿不到就降级为原版行为"，绝不抛异常。
8. 挂**原版方法**的补丁必须受总开关门控，且尽量限定 `map.Parent is MapParent_SeamlessTile`——
   否则关掉功能后仍在改别的图。
9. `RootSize` 是**半高**（格）：视野 = `2*RootSize` 高、`2*RootSize*aspect` 宽。
10. 验证"黑一帧"必须用**桌面 60fps 抓帧**：游戏内 `ReadPixels` 返回黑、`CaptureScreenshot` 是异步的，都会骗人。

---

## 八、对外接口与运行时前提

### 8.1 公开只读接口 `RimExodusBorderless.SeamlessViewBackdrop`

给其它附属包（目前是 RimExodus Visual Compat / Waves）读取本包的补画格：

| 成员 | 含义 |
|---|---|
| `int Version` | 补画格集合每次重建后自增；消费方按它判断缓存是否失效 |
| `IReadOnlyList<IntVec3> Cells` | 当前补画格（世界格坐标） |

**2026-12-08 起 `Cells` 恒为空集合**：补画由 RE 自带实现负责，本包不再产格（退役细节见 §7）。
类型本身必须保留——Waves 的 `WaveBackdropOverlay` 用反射按名查找本类型并读 `Cells`，
缺了会打 `SeamlessViewBackdrop not found` 并停用补画浪层；兼容旧分支 RE 时回退读 `RimExodus.SeamlessViewBackdrop`。

### 8.2 运行时前提：本地 RimExodus = 上游 + 只含 MR

本包承担了**所有不会被上游接受的行为**。因此本地副装 `Mods/RimExodus` 必须是
"上游 + 只含要提 MR 的改动"（当前只有 PR #8 逐类注册），不要再装 `feature/endless-view` 那种整分支构建：

- 装整分支构建时，RE 自己也有补画/烘焙/相机等实现，会和本包**重复叠加**（本包虽有检测并跳过补画，但相机类仍会双打）；
- 装干净上游 + MR 时，本包是这些行为的唯一提供者，也是实机验证过的组合。
- 具体指纹与重建流程见工作区 `AGENTS.md` §2.5。

## English summary

**RimExodus Borderless — the view is never filled with black void: wherever the camera goes, there is map.**
RimExodus (Seamless World) lets pawns cross map borders, but the camera near a border, zoomed out, or
after a focus switch still reveals unwritten black void. This pack covers it, so the world really looks
endless: no black edges, no black corners, no full-black frame.

Mechanically, it is a companion pack for RimExodus (Seamless World). It adds what the base mod doesn't do
(background generation of the surrounding ring of blank tile maps, advanced one ring at a time; a
continuous camera inside the union of your foothold maps, with focus following; hiding unmanned map
groups in the colonist bar; holding pawns at seams; keeping the ring around your home alive; and
seam-crossing without flashes), and it fixes the dark band / bright line along a seam by temporarily
backfilling void cells with the covering neighbor's terrain while the terrain layer is baked (the save
file, pathfinding and terrain data are untouched).

Everything is gated by one master switch; turning it off makes every patch let vanilla run untouched,
including the patches that hook vanilla methods. Frame-level rendering defects (mid-frame map switch
black frames) are owned by RimExodus Framework 1.0.8+ and are no longer patched by this pack.

Some fixes cannot live in a companion mod (the seam centre line drawn by RimExodus itself, the
view-backdrop painter inside its renderer, its `PatchAll()` constructor, and `internal` governance APIs);
see the lab repository's `docs/design/borderless-backport-and-mr-analysis.md` for an MR proposal per item.

---

## License

MIT — see [LICENSE](LICENSE). You may copy, modify and redistribute this code
(including folding the fixes into RimExodus itself); keep the copyright notice.
