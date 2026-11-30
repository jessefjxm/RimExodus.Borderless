# RimExodus Borderless — 无边世界

## **视野里永远不会出现黑色虚空：镜头走到哪里，哪里就有地图。**

RimExodus 本体把地图的硬边界变成了接缝，让单位可以走过去。但只要镜头靠近边界、拉远、或者切一次焦点，
画面四角或整屏仍会露出**没被画出来的黑色虚空**——因为"能走过去"和"眼睛看不到墙外"是两件事。

本包做的就是后一件：**把视野覆盖满，让世界真的看起来无边无际。** 没有黑边、没有黑角、没有整屏闪黑，
镜头可以一路平移过一张又一张地图，看到的永远是连着的地形。

> 一句话对比：RimExodus 让边境**可以走过去**；RimExodus Borderless 让镜头**永远看不到墙外**。

### 这个"不露虚空"由四层一起保证

| 层 | 做法 | 不这么做会怎样 |
|---|---|---|
| ① 地图先铺好 | 每张有效地图（有玩家单位 / 玩家家园）周围 0–5 圈空白地块**提前**生成 | 镜头附近没有已加载的图 → 直接是黑的 |
| ② 镜头只走已画区域 | 可移动范围 = 已加载地图方框的并集；越界就夹回最近合法矩形 | 镜头能被推到图外 → 露黑 |
| ③ 切图那一帧也不掉图 | 帧内切图时让"这一帧的画面"和"镜头坐标系"保持一致，补收集渲染计划 | 过缝/切焦点瞬间黑一帧（"半闪"） |
| ④ 角落也兜住 | 视野四角 9 点采样，超出已渲染地图就先挪镜头、再收视野（最多 40%） | 拉远时四角露出一点黑 |

这四层里，②③④ 都是本包补的；②③ 还顺带修掉了 RimExodus 本体几个帧级渲染时序缺陷（详见第二节 patch 清单）。

---

**依赖**：Harmony（`brrainz.harmony`）→ RimExodus Framework（`RimExodus.Framework`）→
RimExodus — Seamless World（`RimExodus.SeamlessWorld`）→ 本包（`RimExodus.Borderless`）。
**支持** 1.6 / 1.7。**构建标记** `build=switchrepair-v15`（见 `Player.log` 里 `[RimExodus.Borderless] build=` 一行）。

- **源码仓库**：<https://github.com/jessefjxm/RimExodus.Borderless>
- **Steam 创意工坊**：<https://steamcommunity.com/sharedfiles/filedetails/?id=3848488538>
- **许可证**：MIT（见 [LICENSE](LICENSE)）

---

## 一分钟看懂


| 事项 | 性质 | 说明 |
|---|---|---|
| 自动补周边地图 | **新增** | 本体只在玩家下令/走近边界时补对端图；本包提前把一整圈空白地块生成好 |
| 连续摄像头 | **新增** | 镜头可跨地图边界连续平移（本体仍按单图 `[2, size-2]` 夹取） |
| 地图栏隐藏无人图 | **新增** | 本体会在顶部殖民者栏为每张图留一个分组框，本包把"无人且非家园"的隐藏 |
| 接缝扣留 | **改变本体行为**（可关） | 本体走到边境线会进远行队；本包改为停在接缝上 |
| 帧级黑屏修复（4 条） | **修复主体时序缺陷**（可关） | 过缝半闪 / 切焦点露黑 / 整屏黑一帧 / 休眠翻转缺图 |
| 家园一圈保活 | **改变本体行为**（可关） | 本体按"有无玩家 pawn"滚动删除，唯一 pawn 死后会删掉家园一圈 |
| 视野覆盖守卫 | **新增**（可关） | 视野四角超出已渲染地图时挪镜头/收视野 |

功能全部默认开启；除"规范化邻居偏移"外都能在设置里单独关掉做 A/B。

<img width="1920" height="1080" alt="2026-11-29 23-18-49" src="https://github.com/user-attachments/assets/a0f60013-af37-4016-9d46-e06ffcd5a024" />

---

## 一、相比 RimExodus 新增的能力（本体没有的）

### 1. 自动生成周边地图（`Source/AutoNeighborLoader.cs`）

每张**有效地图**周围 N 圈（设置项，0–5，默认 1）的空白地块，排队交给本体预加载队列分帧生成。

- 有效地图口径 = **本体标准**：`Map.IsPlayerHome || 图上有玩家阵营 spawned pawn`
  （与 `RimExodus.SeamlessMapGovernance.HasPlayerPawn` 同口径，本包不另立标准）。
- 只补世界里**还没有任何 MapParent** 的空白地块：派系基地、任务地点、营地、已加载/休眠邻图一律跳过
  （不生成、不唤醒）。
- 同一 (源图, 目标地块) 失败后 2500 tick 退避；单次扫描最多排队 24 张（5 环也不会一次刷爆）。
- 环数调大能覆盖更宽的视野（高分辨率/超宽屏），代价是每多一圈多若干张 250×250 地图的生成与常驻。

### 2. 连续摄像头（`Source/Camera/CameraRange.cs`、`Source/Patches/Patches_CameraDriver.cs`）

原版 `CameraDriver.Update` 把镜头夹在当前地图 `[2, size-2]`。本包把它们放宽成
**"所有有效地图的正方形并集"**（每张图贡献自己的 `[2, size-2]`，按 `SeamlessViewProjection` 平移到宿主坐标系），
夹取 = "点在任一矩形内，否则夹到最近矩形"。

- transpiler 只替换 `CameraDriver.Update` 里正好两个 `Mathf.Clamp(float,float,float)`；
  找不到就只记一条 Warning 并原样返回（安全降级 = 原版）。
- Postfix 夹取后必须同时：写回私有 `rootPos`、立刻 `ApplyPositionToGameObject`、
  作废 `lastViewRectGetFrame`（否则本帧邻图渲染按旧视野裁剪 = 一帧黑）。
- 范围按"地图集合 + 视野档位"签名缓存，不每帧重建。

### 3. 地图栏隐藏无人图（`Source/Patches/Patches_ColonistBar.cs`）

顶部殖民者栏里"非玩家家园 + 没有玩家阵营 spawned pawn + 不是当前地图"的分组框从 cache 里移除，
并重建三个派生缓存（`cachedDrawLocs` / `cachedReorderableGroups` / `cachedScale`）。
家园（含暂时无人的家）与当前地图始终保留。三个实现细节见文件头注释（内层过滤会算错缩放、
必须用构造器重建 `Entry`、必须重建派生缓存），回退会立刻出视觉 bug。

### 4. 接缝扣留（`Source/Patches/Patches_SeamExitHold.cs`）

原版"走出地图 = 进/组远行队"在无缝世界里会把走到边境线的玩家 pawn 踢到大地图。开启后取消这次离场、
`StopDead+StopAll` 停在原地；对端没生成就顺手排队生成。只处理挂 `SeamlessTileManager` 的接缝地图上的
玩家阵营 pawn；任务传送门、运输舱、被俘等其它离场路径保持原版。

### 5. 帧级黑屏修复（`Source/Camera/FrameRepair.cs`，默认开）

这四个是本包最有价值的部分——它们修的都是"本体渲染时序"的缺陷，而不是玩法：

| 现象 | 成因 | 修复 |
|---|---|---|
| 过缝"半闪"（离开方向） | 合成在帧前半按旧图坐标系建好，`Map.MapUpdate` 的绘制门控用 `Find.CurrentMap == this`；tick 内切图后旧图当帧不画自己 | transpiler 把绘制门控的 `Find.CurrentMap` 换成"本帧合成时的宿主图" |
| 整屏黑一帧（native 后端） | `MapRenderService.GetView` 在 `host != Find.CurrentMap` 时对全部地图返回 null | 帧内第一次 `MapUpdate` 前补收集一次渲染计划 |
| 整屏黑一帧（坐标系错位） | 合成/网格是 tick 之前按旧图坐标系做的，切图立刻把镜头改写到新图坐标系（差一个地图偏移 ≈200 格） | 这一帧把镜头锁回旧图坐标系，**下一帧** `CameraDriver.Update` 再恢复（帧末恢复无效：引擎抓帧在 `Game.UpdatePlay` 之后） |
| 休眠翻转那一帧缺图 | 休眠状态在 tick 里翻转，合成/计划都在 tick 之前建好 | ①靠近边界提前唤醒对端图的邻圈（在 `CameraDriver.Update`，早于同帧合成）②帧中休眠延迟到帧末 ③native 计划重收集加"休眠变化"触发 |

另有两个配套修复：`focusSwitchCamera`（焦点切走但视野没被覆盖时把镜头移到新图记忆位置）、
`keepVisibleRingAwake`（当前图的可见邻图拒绝休眠，改用本体降频入口冻结）。

### 6. 视野覆盖守卫（`Source/Camera/CameraCoverageGuard.cs`）

视野矩形 9 个采样点（四角 + 四边中点 + 中心）逐点检查是否落在**已渲染地图**（当前图 + 非休眠直接邻图）内：
露出去先找"能整个装下视野的图"把镜头挪进去（位移 ≤24 格），挪不动再把 `RootSize` 二分收到刚好覆盖（最多 40%）。

### 7. 家园一圈保活（`Source/Patches/Patches_HomeRingKeepAlive.cs`）

本体距离源只有 `HasPlayerPawn`。唯一的 pawn 死后源集合为空 → 全部地图按"无穷远"处理 →
家园周围那圈遮虚空的地块图被**滚动删除**（不可逆），玩家眼前变黑。本包拦截
`SeamlessTileManager.RemoveRollingMap`：与家园 / 当前地图世界相邻的 `MapParent_SeamlessTile` 不参与滚动删除
（仍可休眠）。原生家族（据点/营地/战场）的删除语义完全交回本体。

### 8. 汉化

`Languages/ChineseSimplified/DefInjected/` 给本体可见 Def 补中文；`MapParent_SeamlessTile.Label` 在 C# 里硬编码，
DefInjected 改不到，所以另有 `Patches_LabelOverride.cs`（getter Postfix → Keyed 词条）。

---

## 二、接管/修改了本体哪些地方（完整 patch 清单）

| 目标 | 类型 | 作用 | 关掉的后果 | 设置项 |
|---|---|---|---|---|
| `CameraDriver.Update` | transpiler | 放宽 x/z 两个 clamp 成并集包围盒 | 镜头被夹在当前图内 | — |
| `CameraDriver.Update` | Postfix | 并集夹取 + 回焦/预唤醒/覆盖守卫 | 越界处会露黑 | `focusSwitchCamera` / `clampCameraToCoverage` |
| `Game.UpdatePlay` | Prefix/Postfix | 帧起点/帧末：重置本帧状态、应用延迟休眠、探针、恢复镜头 | 帧内切图修复失效 | `repairMidFrameSwitch` |
| `Map.MapUpdate` | Prefix + transpiler + Postfix | 帧内计划补收集、绘制门控替换、记录"谁画了自己" | 半闪/黑帧回来 | `repairMidFrameSwitch` |
| `Game.CurrentMap` setter | Prefix/Postfix | 切图标记、镜头对齐、镜头夹进新图、切图冻结 | 切图瞬间露黑/镜头停在图外 | 部分 |
| `SeamlessTileRenderer.MapComponentDraw` | Prefix/Postfix | 记录"合成宿主"、探针计数、取景覆盖 | 诊断失效（不影响玩法） | — |
| `SeamlessDormancyManager.Sleep` | Prefix | 可见邻图拒绝休眠（改降频冻结）/ 帧中休眠延迟 | 离开方向的半闪回来 | `keepVisibleRingAwake` |
| `SeamlessDormancyManager.Wake` | Postfix | 休眠状态计数（触发 native 计划重收集） | 唤醒帧可能缺图 | `keepVisibleRingAwake` |
| `SeamlessTileManager.RemoveRollingMap` | Prefix | 家园一圈禁止滚动删除 | 唯一 pawn 死后家园一圈被删 | `keepHomeRingAlive` |
| `SeamlessCameraFocus.TryAutoFocusOnArrival` | Prefix/Postfix | 到图自动聚焦的镜头漂移修正 | 到图瞬间抖一下 | — |
| `Pawn.ExitMap` | Prefix | 接缝扣留 | 走到边界会被踢进远行队 | `holdPawnAtSeam` |
| `JobGiver_AIFightEnemy.TryGiveJob` | Postfix (Priority.Last) | 只丢弃非玩家单位的跨图 AttackMelee 兜底；修 `10 jobs in one tick` | 跨图近战兜底 loop 回来 | `blockCrossMapMeleeFallback` |
| `GenStep_SpecialTrees.Generate` | Prefix | 无缝图且起始点未设置时跳过特殊树；修 1210 条 `Accessing player start spot` | 新殖民地无缝图生成继续刷 1210 error | `skipSpecialTreesOnSeamlessMaps` |
| `ColonistBar.CheckRecacheEntries` | Prefix/Postfix | 隐藏无人图分组 | 栏里出现可点进去的无人图 | — |
| `MapParent_SeamlessTile.get_Label` | Postfix | 硬编码 Label 的汉化 | 大地图上仍显示英文 | — |

> 全部补丁都有"拿不到目标就安全降级"的写法：找不到方法/字段只记 Warning，不改变原版行为。

---

## 三、设置项

| 设置 | 默认 | 说明 |
|---|---|---|
| 接缝扣留 | 开 | pawn 走到边界不送进远行队，停在接缝上 |
| 跨图近战兜底拦截 | 开 | 只丢弃非玩家单位的跨图 AttackMelee 兜底，修 "started 10 jobs in one tick"；保留桥接 Goto 与远程跨图射击 |
| 跳过无缝图特殊树生成 | 开 | 无缝图 + 起始点未设置时跳过 GenStep_SpecialTrees；玩家起始图照常生成；修 "Accessing player start spot" 1210 条 |
| 修复帧中切图黑帧 | 开 | 帧内切图时补计划 + 画面/镜头坐标系对齐 |
| 切焦点后镜头防露黑 | 开 | 焦点切走后视野没被覆盖就把镜头移到新图记忆位置；当前图没人时一次性回焦到活人地图 |
| 可见邻图不休眠 | 开 | 当前图的直接邻图只降频、不整图休眠 |
| 自动加载环数 | 1（0–5） | 围绕有效地图预生成几圈空白图；高分辨率/超宽屏可调大 |
| 视野覆盖守卫 | 开 | 视野四角超出已渲染地图时，先挪镜头、再收视野（最多 40%） |
| 家园一圈保活 | 开 | 与家园/当前地图相邻的地块图不参与"滚动删除" |
| 规范化邻居偏移 | 关 | 接管本体邻居偏移取整，保证双向一致（属于接管本体行为，故默认关） |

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

## 五、验收与诊断开关

全部是命令行开关，正常游玩零日志：

| 开关 | 用途 |
|---|---|
| `-borderlesslog` | 打开本包的诊断输出（相机范围、覆盖状态、休眠翻转） |
| `-borderlessframeprobe` | 逐帧记录 `host/composite/self/nb/light/sky/gen/cam`，并给引擎 `CaptureFrame` 挂探针 |
| `-borderlesstransfertest` | 让同一只 pawn 在"基地 ↔ 同一张空图"之间反复真实过缝（复现过缝帧） |
| `-borderlesscoveragetest` | 把镜头丢到并集外沿，验证覆盖守卫 |
| `-borderlessdeathtest` | 读档 2000 tick 后杀掉当前图全部玩家 pawn（验证家园一圈保活/回焦） |
| `-borderlessseamloop` / `-borderlessfocustest` / `-borderlesssleepneighbor` | 更早的 A/B 钩子（合成/焦点/休眠） |

桌面 60fps 抓帧脚本：`tools/capture60fps.py`（Pillow，只抓屏幕中心区，帧均值突降就存那一帧）。
2026-11-30 用它抓到"整屏黑一帧"：整帧只有 5 种颜色（主体 `#212121`），从而定位到坐标系错位。

**关键日志**：`cam align:`（镜头坐标系对齐）、`dormancy flip:`（休眠翻转 + 是否可见）、
`coverage clamp:`（覆盖守卫动手）、`keep home ring:`（拒绝滚动删除）、
`frame repair:` / `draw anomaly:` / `capture NULL:` / `frame hitch Nms`。

---

## 六、已知限制

- 自动环数 ≥3 时，单张有效图会排 18+ 张 250×250 地图，生成时间/内存显著上升；只有"24 张/次 + 2500 tick 退避"，
  没有"总地图数"硬上限。
- 视野覆盖守卫的"挪镜头/缩视野"两条分支只在真正露黑时触发，常规存档里可能从未触发（属正常）。
- `keepHomeRingAlive` / `CameraFocusFallback` 依赖"当前图没人且不是家园"这一状态，座位里只验证过
  家园图（仍有效、不触发），"野外图最后一人死亡"这条组合没有实机触发证据。
- native（REF）与 legacy（`SeamlessTileRenderer`）两条渲染路径都覆盖了修复，但抓帧验证主要在 legacy。

---

## 七、给 RimExodus 作者 / agent 的接入指南

如果你想把其中某条改动直接并进 RimExodus 本体，**不用照抄本包**——按下表找到"本体里的落点"，把逻辑搬过去即可；
本包的补丁都写成"拿不到目标就安全降级"，搬过去后可以把降级分支删掉。

### 7.1 建议的阅读顺序（给 agent 的开场话）

> 这个仓库是 RimExodus 的配套包。先读 `README.md` 的"一分钟看懂"和"patch 清单"两张表，
> 再读 `交接文档.md` 里对应轮次的记录（每轮的"真因 → 修复 → 验证数据"都在），
> 最后看 `Source/Camera/FrameRepair.cs` 的类注释（时序全在那）和 `Source/Patches/` 下各文件的头部注释。
> 不要先读代码再看文档：每条修复的时间窗口（帧前半 / tick / 帧后半 / 抓帧）都在注释里，先有它才能看懂代码。

### 7.2 每条改动的本体落点建议

| 本包位置 | 若并入本体，建议落点 |
|---|---|
| 帧内切图三个修复 | `RimWorldWaylith` 的帧循环里"计划收集 / 绘制 / 抓帧"三段之间；或在 `Map.MapUpdate` 的绘制门控处直接用"本帧合成宿主" |
| 休眠翻转缺图 | `SeamlessDormancyGovernor` 的扫描改成"帧起点生效"或把休眠/唤醒推迟到帧末；`SeamlessTileRenderer`/`CollectViews` 的邻图集合改成"按帧快照" |
| 家园一圈保活 | `SeamlessMapGovernance.CanRollingDelete` 增加"与家园/当前图相邻则拒绝" |
| 连续摄像头 | `CameraDriver.Update` 的 clamp 换成本体自己的并集查询（本包的 `CameraRange` 可直接搬） |
| 自动补周边地图 | `SeamlessTilePreloader` 增加一个"按环数补齐"的周期性入口（本包的 BFS 逻辑可搬） |
| 地图栏隐藏无人图 | `ColonistBar.CheckRecacheEntries` 的过滤（注意三个实现细节，见上） |

### 7.3 搬代码时必须遵守的不变量（都是实测踩出来的）

1. **帧的四个时间点要分清**：`UIRootUpdate`（合成）→ `Game.UpdatePlay` 前缀（native 计划）→ tick → `Map.MapUpdate`（网格）→ **抓帧**。
   任何"这一帧用什么地图集合/坐标系"的判定都必须在同一时间点取值。
2. 移动镜头后必须：写私有 `rootPos` → `ApplyPositionToGameObject` → 作废 `lastViewRectGetFrame`，三者缺一就是"镜头过去了那边还黑"。
3. 切图的**帧内**不能改镜头坐标系，也不能在帧末恢复——引擎抓帧在 `Game.UpdatePlay` 之后。
4. 休眠/唤醒属于"帧内状态"，在 tick 里改就会造成当帧缺图；要么提前一帧、要么延后到帧末。
5. `MapRenderService.GetView` 对 `host != Find.CurrentMap` 一票否决，任何帧内切图都要补一次计划收集。
6. `ColonistBar` 的条目必须用构造器重建，派生缓存必须重建；只在最外层过滤。
7. 所有对本体的反射/补丁都要"拿不到就降级为原版行为"，绝不抛异常。
8. 引擎级探针（如 `CaptureFrame` 的 Postfix）在主菜单阶段也会被调用，`Find.World` 可能为 null——必须整体 try/catch，否则开局崩溃。
9. `RootSize` 是**半高**（格）：视野 = `2*RootSize` 高、`2*RootSize*aspect` 宽。
10. 验证"黑一帧"必须用**桌面 60fps 抓帧**：游戏内 `ReadPixels` 返回黑、`CaptureScreenshot` 是异步的，都会骗人。

### 7.4 交接材料

- `交接文档.md`：按轮次记录（每轮 = 现象 → 排查方法 → 真因 → 修复 → A/B 数据 → 未覆盖范围）。
- `Source/Camera/FrameRepair.cs`：帧内切图/坐标系/休眠翻转的全部时序逻辑与注释。
- `MapShots/`：A/B 截图与"黑一帧"的抓帧证据。

---

## English summary

**RimExodus Borderless — the view is never filled with black void: wherever the camera goes, there is map.**
RimExodus (Seamless World) lets pawns cross map borders, but the camera near a border, zoomed out, or
after a focus switch still reveals unwritten black void. This pack covers it, so the world really looks
endless: no black edges, no black corners, no full-black frame.

Mechanically, it is a companion pack for RimExodus (Seamless World). It adds what the base mod
doesn't do (background generation of the surrounding ring of blank tile maps, a continuous camera across
map borders, hiding unmanned map groups in the colonist bar, holding pawns at seams, and a view-coverage
guard), and it fixes four frame-level rendering defects in the base mod (half-black flash when leaving a
map, black corners after a focus switch, a full-black frame on mid-frame map switches caused by a
coordinate-space mismatch between the neighbour composite and the camera, and missing maps on dormancy
flips). Every patch degrades safely to vanilla behaviour when its target cannot be found.

If you maintain RimExodus and want to fold a fix into the core mod, see section 7 (中文) — it lists the
suggested integration point for each change and the invariants that were learned the hard way
(frame phases: UIRootUpdate → UpdatePlay prefix → tick → MapUpdate → capture; camera writes need
rootPos + ApplyPositionToGameObject + view-rect invalidation; dormancy changes must not land mid-frame).

---

## License

MIT — see [LICENSE](LICENSE). You may copy, modify and redistribute this code
(including folding the fixes into RimExodus itself); keep the copyright notice.
