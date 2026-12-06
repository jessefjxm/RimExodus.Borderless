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
| ③ 接缝本身也不留缝 | 虚空格在**烘焙地形层的那一刻**临时垫上邻图地形，随后立即还原；顶点处 1–2 格谁都不画的空洞再补一块地形 quad | 邻图水面边缘渐隐露底 → 沿接缝一条黑带/亮线；顶点处露黑 |

②③ 是本包补的；③ 还顺带修掉了本体的接缝黑带缺陷。帧级的"整屏黑一帧/帧中切图缺图"自
**RimExodus Framework 1.0.8** 起由框架的帧事务接管，本包不再重复打补丁（见第二节）。

---

**依赖**：Harmony（`brrainz.harmony`）→ RimExodus Framework（`RimExodus.Framework`）→
RimExodus — Seamless World（`RimExodus.SeamlessWorld`）→ 本包（`RimExodus.Borderless`）。
**支持** 1.6 / 1.7。**构建标记** `build=backport-1.1.0`（见 `Player.log` 里 `[RimExodus.Borderless] build=` 一行）。

- **源码仓库**：<https://github.com/jessefjxm/RimExodus.Borderless>
- **Steam 创意工坊**：<https://steamcommunity.com/sharedfiles/filedetails/?id=3848488538>
- **许可证**：MIT（见 [LICENSE](LICENSE)）

---

## 一分钟看懂

| 事项 | 性质 | 说明 |
|---|---|---|
| **总开关** | **门控全部功能** | 关掉后每一项都不生效，所有补丁在入口放行原版（包括挂原版方法的那些） |
| 自动补周边地图 | **新增** | 本体只在玩家下令/走近边界时补对端图；本包逐圈把周围空白地块生成好 |
| 连续摄像头 | **新增** | 镜头可在"有效地图方框并集"里连续平移；本体仍按单图 `[2, size-2]` 夹取 |
| 地图栏隐藏无人图 | **新增** | 本体会在顶部殖民者栏为每张图留一个分组框，本包把"无人且非家园"的隐藏（当前空图可选） |
| 接缝扣留 | **改变本体行为**（可关） | 本体走到边境线会进远行队；本包改为停在接缝上 |
| 接缝一圈虚空垫底 | **修复渲染缺陷**（可关） | 消除沿接缝的深色带 / 边界亮线 |
| 过缝不闪 | **改变本体行为**（可关） | 可见邻图只降频不休眠 + 靠近接缝提前解冻对端 + 镜头移动时周期补唤醒 |
| 家园一圈保活 | **改变本体行为**（可关） | 本体按"有无玩家 pawn"滚动删除，唯一 pawn 死后会删掉家园一圈 |

功能全部默认开启；除"规范化邻居偏移"和两个实验项外都能在设置里单独关掉做 A/B。

<img width="1920" height="1080" alt="2026-11-29 23-18-49" src="https://github.com/user-attachments/assets/a0f60013-af37-4016-9d46-e06ffcd5a024" />

---

## 一、相比 RimExodus 新增的能力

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

镜头中心进入另一张**有效地图**方框时切 `CurrentMap`，并把镜头平移到新图坐标系里的同一世界位置。
三条规则（2026-12-04 用户定稿）：

- 镜头移动、中心进入有效地图 ⇒ 强制切（有效→有效、无效→有效都一样）；
- 玩家**点击**无效地图里的 tile/实体切过去的焦点 ⇒ 不自动切走，直到镜头中心离开那张无效图的方框；
- 在无效地图内移动、没进入有效地图 ⇒ 不切。

另有 10 帧静默期 + 90 帧回切冷却（两张相邻图方框有大块重叠，没有冷却会来回弹）。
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

### 7. 视野空洞补画（`Source/Patches/Patches_ViewBackdrop.cs`，默认开）

六边形拼接的顶点处会有一两格既不在本图多边形内、也不在任何邻图多边形内（投影残差），谁都不画，
露出的就是相机清色 = 接缝黑缝。

本包在 RE 每帧收集 drawCommands 的最后一步（`SeamlessTileRenderer.CollectSkyTintRects`）之后，
把这类格子的补画命令**追加进 RE 自己的 `drawCommands`**，由 RE 原有的框架/即时提交路径原样处理
（矩阵就是宿主格坐标，与邻图收集口径一致）。

- 只补「没有任何**正在被画**的地图覆盖、且距已画地形 ≤2 格」的格；休眠/生成中的邻图不算已画。
  世界之外的大片虚空不铺假地表（用户 2026-12-04 明示不处理）。
- **水缝不补**：最近一圈只有水面时不画（水面材质依赖 WaterDepth RT，单独画 quad 是纯黑——
  2026-12-05 实机日志 `baseMat=TerrainWater*` 就是这个回归）。补画只负责陆地边的空洞。
- 材质取本图 terrain 层里「带主贴图、非 ShadowMask」的真实子网格材质并缓存——
  RE 分支实测过，void 占位材质 / 现造材质 / 水面材质单独画 quad 都会渲染成纯黑。
- 格子集合与 boxed 命令只在视区/邻图/休眠状态变化时重算，每帧只做 `Add`。
  （RE 分支那次 1fps 就是"每帧每格找最近材质"造成的，这里刻意避开。）
- 内部结构解析失败 → 一条 Warning + 补画降级，其余功能不受影响。
- **限制**：RE 的「高兼容性原版邻图渲染」（`nativeNeighborRendering`，默认关）打开时不生效——
  那条路径会早退、不经过本包挂钩的邻图收集器。

### 8. 过缝不闪（`Source/Patches/Patches_DormancyVisibleRing.cs`）

- **可见邻图不休眠**：给 `SeamlessDormancyManager.Sleep` 加 Prefix，当前图的直接邻图拒绝休眠，
  改用本体降频入口 `SeamlessTickThrottle.Throttle` 冻结（画面留得住、模拟照样省 CPU）。
- **进图/镜头移动时唤醒休眠邻圈**：进图唤醒一次，镜头移动时每 60 帧补一次；手动休眠的尊重不动。
- **靠近接缝提前解冻对端**：玩家 pawn 距边界 ≤12 格时，把那个方向的邻图从降频里解出来，
  并补唤醒它自己的休眠邻圈——避免"到空图才闪、回有 pawn 的图不闪"的不对称。

### 9. 家园一圈保活（`Source/Patches/Patches_HomeRingKeepAlive.cs`）

本体距离源只有 `HasPlayerPawn`。唯一的 pawn 死后源集合为空 → 全部地图按"无穷远"处理 →
家园周围那圈遮虚空的地块图被**滚动删除**（不可逆），玩家眼前变黑。本包拦截
`SeamlessTileManager.RemoveRollingMap`：与家园 / 当前地图世界相邻的 `MapParent_SeamlessTile` 不参与滚动删除
（仍可休眠）。原生家族（据点/营地/战场）的删除语义完全交回本体。

### 10. 汉化

`Languages/ChineseSimplified/DefInjected/` 给本体可见 Def 补中文；`MapParent_SeamlessTile.Label` 在 C# 里硬编码，
DefInjected 改不到，所以另有 `Patches_LabelOverride.cs`（getter Postfix → Keyed 词条）。

---

## 二、接管/修改了本体哪些地方（完整 patch 清单）

| 目标 | 类型 | 作用 | 设置项 |
|---|---|---|---|
| `CameraDriver.Update` | transpiler | 放宽 x/z 两个 clamp 成有效地图并集包围盒 | `continuousCamera` |
| `CameraDriver.Update` | Postfix | 并集夹取 + 回焦 + 周期唤醒邻圈 + 接缝前预热 | `continuousCamera` / `keepVisibleRingAwake` / `focusSwitchCamera` |
| `Game.UpdatePlay` | Prefix | 帧起点：焦点跟随（早于 REF 冻结本帧宿主） | `continuousCamera` |
| `Game.CurrentMap` setter | Prefix/Postfix | 切图前作废旧视野缓存、预热目标图 section、镜头夹进新图 | 总开关 |
| `SectionLayer_Terrain.Regenerate` | Prefix + Postfix（手动绑定） | 接缝 void 垫底（成对绑定，Prefix 写 / Postfix 还原） | `seamBakeEnabled` |
| `SectionLayer_Terrain.Regenerate` | Postfix（手动绑定） | 实验：禁掉 void 格的 `MatBases.ShadowMask` 子网格 | `hideHoleShadow`（默认关） |
| `SectionLayer_LightingOverlay.Regenerate` | Postfix（手动绑定） | 实验：丢掉重心落在 void 格的三角形 | `hideVoidLighting`（默认关） |
| `SeamlessTileRenderer.CollectSkyTintRects` | Postfix | 在 RE 收集末尾追加"没人画到"的格子的补画命令 | `viewBackdropEnabled` |
| `SeamlessDormancyManager.Sleep` | Prefix | 可见邻图拒绝休眠（改降频冻结） | `keepVisibleRingAwake` |
| `SeamlessTileManager.RemoveRollingMap` | Prefix | 家园一圈禁止滚动删除 | `keepHomeRingAlive` |
| `SeamlessCameraFocus.TryAutoFocusOnArrival` | Prefix/Postfix | 到图自动聚焦的镜头漂移修正 | 总开关 |
| `Pawn.ExitMap` | Prefix | 接缝扣留 | `holdPawnAtSeam` |
| `JobGiver_AIFightEnemy.TryGiveJob` | Postfix (Priority.Last) | 只丢弃非玩家单位的跨图 AttackMelee 兜底；修 `10 jobs in one tick` | `blockCrossMapMeleeFallback` |
| `GenStep_SpecialTrees.Generate` | Prefix | 无缝图且起始点未设置时跳过特殊树；修 1210 条 `Accessing player start spot` | `skipSpecialTreesOnSeamlessMaps` |
| `ColonistBar.CheckRecacheEntries` | Prefix/Postfix | 隐藏无人图分组（可含当前空图） | `hideEmptyMapGroups` / `hideCurrentEmptyMapGroup` |
| `SeamlessViewProjection.TryProject(Vector3)` | Prefix/Postfix（手动绑定） | 规范化邻居偏移 | `normalizeNeighborOffsets` |
| `MapParent_SeamlessTile.get_Label` | Postfix | 硬编码 Label 的汉化 | — |

> 全部补丁都是"拿不到目标就安全降级"：找不到方法/字段只记 Warning，不改变原版行为。
> `[HarmonyPatch]` 类用**逐类**绑定（`PatchAllResilient`）——`harmony.PatchAll()` 在一个类失败时会把
> 后面的类整段跳过，本包 2026-12-04 起不再用它。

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
| 接缝 void 垫底 | 开 | 修接缝黑带/亮线；可关掉做性能 A/B |
| 视野空洞补画 | 开 | 顶点处 1–2 格谁都不画的空洞补一块地形 quad；RE 原生邻图渲染下不生效 |
| 自动加载环数 | 1（0–5） | 围绕有效地图预生成几圈空白图；逐圈推进 |
| 规范化邻居偏移 | 关 | 接管本体邻居偏移取整，保证双向一致（属于接管本体行为，故默认关） |
| 实验：虚空暗影 quad | 关 | 实测有时让整片视野变黑，原因未定 |
| 实验：虚空光照 quad | 关 | 开/关对比结果有反复，原因未定 |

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

正常游玩零日志。更早的逐帧探针 / 自动过缝测试钩子（`-borderlessframeprobe`、
`-borderlesstransfertest` 等）随 v1.0.0 的 `FrameRepair`/`FrameProbe`/`CameraTestDriver` 一起退役，
需要时从 git 历史里取回。

---

## 六、已知限制

- 自动环数 ≥3 时，单张有效图会排 18+ 张 250×250 地图，生成时间/内存显著上升；只有"24 张/次 + 2500 tick 退避"，
  没有"总地图数"硬上限。
- 接缝垫底的**性能未复测**：RE 分支 WIP 的 perf 探针显示 `MapComponentDraw` 单帧 1840ms，并把该补丁列为
  头号嫌疑（因此保留 `seamBakeEnabled` 开关）。大视野 + 多邻图时若卡顿，先关它对比。
- 由于"任何情况下都不强制缩放"，极端缩放/超宽屏 + 接缝顶点处仍可能看到 1–2 格黑缝
  （RE 分支用"视野空洞补画"兜住，但那段在 RE 渲染器内部，本包无法安全移植；见
  lab 仓库 `docs/design/borderless-backport-and-mr-analysis.md` §3.2）。
- `keepHomeRingAlive` / `CameraFocusFallback` 依赖"当前图没人且不是家园"这一状态，座位里只验证过
  家园图（仍有效、不触发），"野外图最后一人死亡"这条组合没有实机触发证据。
- 帧级修复（帧中切图/整屏黑一帧）已由 RimExodus Framework 1.0.8 接管；本包 v1.1.0 移除了自己那份
  （`FrameRepair`）。如果实机发现切图黑帧回归，应优先查 REF 版本，而不是重新加本包的旧修复。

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

只有在 `viewBackdropEnabled` 打开且本包实际产出补画格时才有内容；主 mod 自带补画时本包会跳过，`Cells` 为空。
Waves 的 `WaveBackdropOverlay` 用它生成缝里的浪层几何；兼容旧分支 RE 时回退读 `RimExodus.SeamlessViewBackdrop`。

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
