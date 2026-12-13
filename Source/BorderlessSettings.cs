using Verse;

namespace RimExodusBorderless
{
    /// <summary>本包设置（可单独关闭做 A/B；默认值见各字段注释）。</summary>
    public class BorderlessSettings : ModSettings
    {
        // ===== 总开关 =====

        /// <summary>
        /// 无边世界总开关（2026-12-04 移植自 RimExodus 分支，默认 **true** = 本包全部功能生效）。
        ///
        /// 为什么要一个总开关：本包有一部分补丁挂的是**原版方法**（`SectionLayer_Terrain.Regenerate`、
        /// `SectionLayer_LightingOverlay.Regenerate`、`Pawn.ExitMap` 等），它们会在所有地图上被调用。
        /// 关掉总开关后，这些补丁在入口处直接放行原版行为——不会出现「功能关了、补丁还在改别的图」
        /// 的情况（RimExodus 作者 2026-12-04 明确指出的风险）。
        /// </summary>
        public bool endlessWorldEnabled = true;

        // ===== 接缝渲染修复 =====

        /// <summary>
        /// 接缝 void 垫底（2026-12-03 修「地图边界黑带/白线」）。
        /// 在 `SectionLayer_Terrain.Regenerate` 前后把「本图 void、且邻图覆盖到」的格临时写成邻图地形，
        /// 让原版按那块材质烘焙，随后立即还原——不改地形数据、不刷寻路、不影响存档。
        /// 只对无缝地块图生效（`MapParent_SeamlessTile`）。默认开；可用于性能 A/B。
        /// </summary>
        public bool seamBakeEnabled = true;

        /// <summary>
        /// 关掉「空洞地形」上的 `MatBases.ShadowMask` 暗影 quad（2026-12-04 实验，**默认关**）。
        ///
        /// 原版 `SectionLayer_Terrain.Regenerate` 会给 `dontRender` 地形提交一块半透明近黑的占位 quad；
        /// 在接缝图上它可能压在邻图地形上形成黑带。但同一会话实测「开着反而制造整片黑」，原因未定，
        /// 所以只保留开关与代码，默认不启用。只对无缝地块图生效。
        /// </summary>
        public bool hideHoleShadow = false;

        /// <summary>
        /// 剔掉「空洞地形」上的光照覆盖层 quad（2026-12-04 实验，**默认关**）。
        /// 实测：只关光照层绘制，视野内纯黑像素从 22 万降到 356——说明这段 void 黑带的真正来源是
        /// 光照层在 void 格上的全黑 quad。但同会话开/关对比又有反复（448k vs 356k），先保留开关。
        /// 只对无缝地块图生效。
        /// </summary>
        public bool hideVoidLighting = false;

        /// <summary>
        /// 视野空洞补画（2026-12-04 移植自 RE 分支，默认开）：给「没有任何正在被画的地图覆盖、
        /// 且紧邻已画地形」的格子补一块不透明地形 quad，消除接缝顶点那种 1–2 格的黑缝。
        ///
        /// 只改绘制、不改地形数据；材质取本图 terrain 层的真实地形材质（void/水面材质单独画 quad 会出纯黑）。
        /// 注意：RE 的「原生邻图渲染」开关（`nativeNeighborRendering`）打开时，本包不经过 RE 的邻图收集器，
        /// 补画不生效——那条路径由 REF 的渲染计划接管。
        /// </summary>

        // ===== 降频地图的 tick 白名单（2026-12-13 自 Waves 兼容包迁入，归属 Borderless） =====

        /// <summary>
        /// 天气 / 温度 / 风 全速 tick（默认开）：被 RimExodus 降频跳过的 MapPre/PostTick 里补跑
        /// 风、温度、WeatherManagerTick、WeatherDeciderTick 以及 <c>SteadyEnvironmentEffectsTick</c>
        /// （降雪/融雪的真正落点）。邻图降雪/融雪/天气推进不再慢 N 倍。0% 凝固与休眠图不动。
        /// </summary>
        public bool whitelistWeather = true;

        /// <summary>
        /// 水面结冰 全速 tick（默认开）：被降频跳过时补跑原版河流/湖泊结冰与融冰
        /// （<c>Map.tempTerrain.Tick()</c> → <c>FreezeManager</c>，Odyssey 生效），以及结冰组件
        /// （Weather Reimagined 的 <c>Vereisung</c> 等，按类型名匹配 Freeze/Ice/Eis）。
        /// </summary>
        public bool whitelistWater = true;

        // ===== 交互 =====

        /// <summary>
        /// 连续摄像头（2026-12-04 移植，默认开）：镜头可跨接缝连续平移，活动范围 = 所有**有效地图**
        /// （家园 / 有玩家阵营 pawn）方框的并集，而不是当前地图的 `[2, size-2]`。
        /// 镜头中心进入另一张有效地图的方框时，焦点自动跟随（走原版 CurrentMap setter）。
        /// 关闭 = 完全回到原版 `[2, size-2]` 夹取与焦点语义（其余功能不受影响）。
        /// </summary>
        public bool continuousCamera = true;

        /// <summary>
        /// pawn 走到地图边境线时不再被原版送进远行队（默认开）。
        /// 原版语义是"走出地图 = 组/进远行队"；无缝世界里地图边界是接缝，玩家预期是继续走向邻图，
        /// 而不是突然被踢到大地图。开启后取消这次离场、把 pawn 停在原地（对端没生成就顺手排队生成），
        /// 真正过缝仍由 RimExodus 的跨缝行走/跨图下令接管。
        /// </summary>
        public bool holdPawnAtSeam = true;

        /// <summary>
        /// 切焦点后镜头防露黑（2026-11-30，默认开）：渲染只画"当前图 + 直接邻图"。
        /// 切图后如果当前视野已经不被这些图覆盖（典型：镜头在图 A 边界，通过顶部 UI 把焦点切到图 B），
        /// 把镜头移到新图的记忆位置（= 原版切图的镜头语义）；视野仍被覆盖时不动，保留主 mod 的
        /// "跨图选中不甩镜头"手感。
        /// </summary>
        public bool focusSwitchCamera = true;

        /// <summary>
        /// 当前图的直接邻图不许休眠（2026-11-30，默认开）。
        /// 主 mod 按"玩家 pawn 的 BFS 距离"决定休眠，与"当前图是谁"无关：pawn 跨出当前图时，
        /// 当前图另外几个邻图一步跨到距离 2 → 当 tick 休眠 → 它们填在接缝两端的像素当帧变黑
        /// （用户实测"pawn 离开那张图的瞬间半闪"，回程不闪）。开启后，正在被画的邻图改休眠为降频冻结。
        /// </summary>
        public bool keepVisibleRingAwake = true;

        /// <summary>
        /// 规范化邻居偏移（2026-11-29 用户定夺，**默认关闭**）：主 mod 的邻居偏移按方向各自取整，
        /// 同一张图从两侧看会差 1 格（A→B 与 B→A 不是严格相反）。开启后本包缓存每对地图第一次
        /// 观察到的平移量，反方向一律取其相反数，保证两边一致。属于接管主 mod 行为，故默认关。
        /// </summary>

        /// <summary>
        /// 邻图 section 重建分帧预算（2026-12-06 用户要求）：首次把镜头移到新区域时，RimExodus 会在
        /// 一两秒里重建几十个邻图 section（terrain/things/lighting/fog 网格），实测 draw 从 1.8ms/帧
        /// 涨到 ~11ms/帧。开启后每帧最多重建 <see cref="neighborSectionBudgetPerFrame"/> 个邻图 section，
        /// 其余保持 dirty 下一帧继续；当前图不受影响。默认开。
        /// </summary>
        public bool neighborSectionBudget = true;

        /// <summary>每帧最多重建多少个邻图 section（默认 6）。越小越平滑、新区域边缘出现得越晚。</summary>
        public int neighborSectionBudgetPerFrame = 6;

        /// <summary>
        /// **调试（默认关）**：世界坐标确定性的高度/肥力生成（2026-12-06）。
        /// 2026-12-12 用户定：这类“生成确定性”开关会改掉原版生成结果（高度/肥力/贴片/岩石/Rand 序列），
        /// 和同种子原版地图不一致；**默认关**。
        /// 它只让**整张新图**的生成结果成为世界坐标的纯函数；接缝处可见的地形/海岸/岩石连续
        /// 由 RE 的 `SeamlessSeamOverride`（3 圈照抄邻图 + 过渡带混合）和本包的运行时镜像负责，
        /// **不依赖本项**。只有需要整图逐格一致（调试/对比）时才手动开。
        /// 原版每张图用随机 Perlin 参数、按本地坐标采样；开启后所有无缝图共用一套固定参数、
        /// 按 `本地格 + tileOrigin` 的世界坐标采样，重叠区的地形/岩体形状天然对齐。
        /// 只影响开启后**新生成**的地块图；岩石类型、玩家修改仍按各自地图独立。
        /// </summary>
        public bool deterministicWorldGen = false;

        /// <summary>
        /// 自动加载环数（2026-11-30，默认 1，范围 0–5）。0 = 不预生成（纯主 mod 行为）；
        /// 1 = 只补当前有效地图的一圈直接邻图；2–5 = 向外的第 2..5 圈也预先排队生成空白地块。
        ///
        /// 2026-12-04 移植后改为**逐圈推进**：目标地块必须已经贴着某张已加载地图才会排队，
        /// 保证新图生成时总有参考邻图参与接缝混合（代价是每圈多等约 3 秒）。
        /// </summary>
        public int autoLoadRing = 1;

        /// <summary>
        /// 视野覆盖守卫（2026-11-30 加入，**2026-12-04 退役**）。
        /// 它会为"视野越出已画地形"而自动挪镜头、并把 RootSize 压到最多 60%。用户实机明确要求
        /// **任何情况下都不强制缩放**，所以该守卫已移除；字段保留仅为兼容旧档设置（不再读写行为）。
        /// </summary>
        public bool clampCameraToCoverage = true;

        /// <summary>
        /// 家园一圈保活（**2026-12-12 退役**）：原先用来挡住"唯一 pawn 死后，主 mod 按无穷远把家园
        /// 周围那圈遮虚空的地块图滚动删除"。复核后的口径是：删无人的邻图**符合设计**，临时地图就该
        /// 按临时地图清理（用户 2026-12-12 定）；真正要处理的只是"当前帧正在画的那一圈"，而当前图
        /// 本身已由主 mod 的 `m == current` 保活覆盖。
        /// 字段与 Scribe 保留只为旧设置文件兼容（同 <see cref="clampCameraToCoverage"/> 的做法），
        /// 已无 UI 项、无行为消费点。
        /// </summary>
        public bool keepHomeRingAlive = true;
        public bool repairMidFrameSwitch = true;

        /// <summary>
        /// 隐藏无人的地图分组（2026-11-29，默认开）：顶部殖民者栏不再为"没有玩家 pawn、不是家园"的
        /// 图留一个空框。地图本身仍在、仍可从世界图进入，只是不占栏位。
        /// </summary>
        public bool hideEmptyMapGroups = true;

        /// <summary>
        /// 查看空邻图时连当前图一起隐藏（2026-12-04 移植，默认开，只在 hideEmptyMapGroups 生效时追加）：
        /// 当前图若是"非玩家家园且没有玩家 pawn"的空邻图，不给它留空分组框——避免点进空邻图先冒一个
        /// 空框、焦点跟随切走后又消失的闪烁。家园始终保留；关掉后当前图始终保留分组框（原版口径）。
        /// </summary>
        public bool hideCurrentEmptyMapGroup = true;

        /// <summary>
        /// 跨图近战兜底拦截（2026-11-30，默认开）。RimExodus 的跨图近战 Prefix 在
        /// <c>SeamlessCrossMapOrders.CanBridgeTo</c> 为 false 时把目标交回原版；原版仍会生成一个
        /// targetA 在另一张图的 <c>AttackMelee</c>，JobDriver 跨不过图，同 tick 反复重选直到 10 次触发
        /// 原版保护（Spelopede 183 条 error 即此）。开启后只丢弃非玩家单位的这种跨图近战兜底；
        /// RimExodus 的桥接 Goto、远程跨图 Wait_Combat、玩家的跨图命令都不受影响。默认：开。
        /// </summary>
        public bool blockCrossMapMeleeFallback = true;

        /// <summary>
        /// 跳过无缝图上的特殊树生成（2026-11-30，默认开）。RimExodus 增量生成无缝图时会把
        /// <c>Verse.MapGenerator.PlayerStartSpot</c> 置为 Invalid；原版 <c>GenStep_SpecialTrees</c> 仍会为每个
        /// 候选格读它，触发 <c>Accessing player start spot before setting it.</c>（新殖民地 1210 条）。
        /// 开启后只在"无缝图 + 起始点未设置"（1.7）时跳过该 genStep；玩家起始图（非无缝/起始点有效）
        /// 照常生成特殊树。1.6 保留 seamless-parent 跳过。默认：开。
        /// </summary>
        public bool skipSpecialTreesOnSeamlessMaps = true;

        /// <summary>
        /// 接缝夹缝格「实体化」（2026-12-06，默认开）：把两张/三张六边形之间、谁的多边形都不含、
        /// 且确认是海的 1–2 格 void 写成**真实海水地形**（Impassable / changeable=false，不改通行与建造）。
        ///
        /// 目的不是画一条水，而是让 `terrainGrid` 的消费者（Waves 的岸线场/浪层、小地图、雪、其它 mod）
        /// 把它当正常地图格；纯渲染补丁永远进不了这些系统。
        /// 只处理距本图多边形 ≤3 格、且 5×5 采样里水占多数的格；更外围的 void 保持原样。
        /// 与 `seamBakeEnabled` 不冲突：写过的格不再是 void，烘焙会自然跳过。
        /// </summary>

        /// <summary>
        /// 三图交点顶点裁决（2026-12-08，默认开）：三张图共享同一世界顶点，但三条边不会精确交于同一点，
        /// 顶点附近留下 1–2 格三角形，格中心同时落在三个多边形外 —— 三张图都铺 `RimExodus_Void`，
        /// 谁都画不出东西。开启后按 tile id 选**唯一 owner**，owner 图把这几格当真实地形（不再铺 void），
        /// `TryGetOwnerNeighbor` 也认这个 owner。只影响**之后新生成**的地图；旧档继续由补画兜底。
        /// 与 `RimExodus.WorldRaster` 互斥（raster 用固定 lattice 关掉了 SeamOverride）。
        /// </summary>
        public bool vertexPatch = true;

        /// <summary>
        /// 全球海岸线（2026-12-08；**2026-12-12 起默认关**）：会改海岸位移噪声的种子/坐标，
        /// 与同种子原版地图不一致；**默认关**。它只是“整图生成确定性”调试项；
        /// 接缝可见海岸线由 RE `SeamlessSeamOverride` 的带内照抄 + 过渡带负责，不依赖本项。
        /// `CoastalEdgeFill` 原实现每张图各随机一组 Perlin 种子、
        /// 按**本地坐标**采样，相邻两图的海岸位移各自独立（±10 格），接缝带抄不回来 → 带边界处断裂。
        /// 开启后用**世界种子派生**的种子 + **世界坐标**（本地格 + tileOrigin）采样，两图在同一世界
        /// 位置取到同一噪声值。只影响**之后新生成**的地图。
        /// </summary>
        public bool deterministicCoast = false;

        /// <summary>
        /// 接缝运行时镜像（2026-12-08）：把接缝带里的地形改动按 offset 复制到覆盖同一世界格的其它图，
        /// 让"从两侧看接缝"是同一幅画面。与 WorldRaster 互斥（它会自己做 `Patch_EditMirror`）。
        /// </summary>
        public bool seamLiveMirror = true;

        /// <summary>
        /// 接缝影子实体只读（2026-12-08）：实体在自己地图的多边形之外时不允许搬运。
        ///
        /// 判据（2026-12-08 修正）：**多边形外 且 对侧同一世界格确实还有一份** 才算影子。
        /// one-copy 下接缝带里的唯一一份不会被误判；旧档双份里只拦多边形外那份，另一份照常可搬。
        /// </summary>
        public bool seamShadowReadOnly = true;

        /// <summary>总开关（设置对象缺失的极早期调用按"开"处理，与默认值一致）。</summary>
        internal static bool MasterEnabled => BorderlessMod.Settings == null || BorderlessMod.Settings.endlessWorldEnabled;

        public override void ExposeData()
        {
            Scribe_Values.Look(ref endlessWorldEnabled, "endlessWorldEnabled", true);
            Scribe_Values.Look(ref seamBakeEnabled, "seamBakeEnabled", true);
            Scribe_Values.Look(ref hideHoleShadow, "hideHoleShadow", false);
            Scribe_Values.Look(ref hideVoidLighting, "hideVoidLighting", false);
            // 2026-12-13 自 Waves 兼容包迁入。
            Scribe_Values.Look(ref whitelistWeather, "whitelistWeather", true);
            Scribe_Values.Look(ref whitelistWater, "whitelistWater", true);
            Scribe_Values.Look(ref continuousCamera, "continuousCamera", true);
            Scribe_Values.Look(ref holdPawnAtSeam, "holdPawnAtSeam", true);
            Scribe_Values.Look(ref focusSwitchCamera, "focusSwitchCamera", true);
            Scribe_Values.Look(ref keepVisibleRingAwake, "keepVisibleRingAwake", true);
            Scribe_Values.Look(ref autoLoadRing, "autoLoadRing", 1);
            // 旧档兼容：字段已退役，只读回不写行为（避免 Scribe 报「未知节点」以外的问题）。
            Scribe_Values.Look(ref clampCameraToCoverage, "clampCameraToCoverage", true);
            Scribe_Values.Look(ref keepHomeRingAlive, "keepHomeRingAlive", true);
            Scribe_Values.Look(ref repairMidFrameSwitch, "repairMidFrameSwitch", true);
            Scribe_Values.Look(ref hideEmptyMapGroups, "hideEmptyMapGroups", true);
            Scribe_Values.Look(ref hideCurrentEmptyMapGroup, "hideCurrentEmptyMapGroup", true);
            Scribe_Values.Look(ref blockCrossMapMeleeFallback, "blockCrossMapMeleeFallback", true);
            Scribe_Values.Look(ref skipSpecialTreesOnSeamlessMaps, "skipSpecialTreesOnSeamlessMaps", true);
            Scribe_Values.Look(ref neighborSectionBudget, "neighborSectionBudget", true);
            Scribe_Values.Look(ref neighborSectionBudgetPerFrame, "neighborSectionBudgetPerFrame", 6);
            Scribe_Values.Look(ref deterministicWorldGen, "deterministicWorldGen", false);
            Scribe_Values.Look(ref vertexPatch, "vertexPatch", true);
            Scribe_Values.Look(ref deterministicCoast, "deterministicCoast", false);
            Scribe_Values.Look(ref seamLiveMirror, "seamLiveMirror", true);
            Scribe_Values.Look(ref seamShadowReadOnly, "seamShadowReadOnly", true);
            autoLoadRing = autoLoadRing < 0 ? 0 : (autoLoadRing > 5 ? 5 : autoLoadRing);
            base.ExposeData();
        }
    }
}

