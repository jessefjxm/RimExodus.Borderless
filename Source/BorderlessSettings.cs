using Verse;

namespace RimExodusBorderless
{
    /// <summary>本包设置（可单独关闭做 A/B；默认值见各字段注释）。</summary>
    public class BorderlessSettings : ModSettings
    {
        /// <summary>
        /// pawn 走到地图边境线时不再被原版送进远行队（默认开）。
        /// 原版语义是"走出地图 = 组/进远行队"；无缝世界里地图边界是接缝，玩家预期是继续走向邻图，
        /// 而不是突然被踢到大地图。开启后取消这次离场、把 pawn 停在原地（对端没生成就顺手排队生成），
        /// 真正过缝仍由 RimExodus 的跨缝行走/跨图下令接管。
        /// </summary>
        public bool holdPawnAtSeam = true;

        /// <summary>
        /// 修复"帧中切图"造成的黑帧（2026-11-30，默认开）。
        /// RimExodus 每帧只在 Game.UpdatePlay 开头收集一次渲染计划；tick 内切图（首次到图自动聚焦、
        /// 跨图选中）会让计划 host 与 CurrentMap 不一致，这一帧邻图整圈不画 ⇒ 过缝偶发"半闪"。
        /// 开启后在绘制前补一次计划收集。关掉 = 回到主 mod 原行为（便于 A/B 复现）。
        /// </summary>
        public bool repairMidFrameSwitch = true;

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
        public bool normalizeNeighborOffsets = false;

        /// <summary>
        /// 自动加载环数（2026-11-30，默认 1，范围 0–5）。0 = 不预生成（纯主 mod 行为）；
        /// 1 = 只补当前有效地图的一圈直接邻图（旧行为）；2–5 = 向外的第 2..5 圈也预先排队生成空白地块。
        /// 高分辨率/超宽屏玩家把镜头拉到最大时，视野可能比"一圈邻图"大，调大环数能把已画区域铺得更远
        /// （配合"视野覆盖守卫"减少角落黑底）。代价是每多一圈多若干个 250×250 地图的生成与内存。
        /// </summary>
        public int autoLoadRing = 1;

        /// <summary>
        /// 视野覆盖守卫（2026-11-30，默认开）：镜头视野的四角如果超出"当前图 + 已加载直接邻图"拼成的
        /// 多边形，就先把镜头往并集里挪、挪不动再把缩放收到刚好全覆盖（最多收 40%）。
        /// 关掉 = 允许看到角落黑底（原版行为）。
        /// </summary>
        public bool clampCameraToCoverage = true;

        /// <summary>
        /// 家园一圈保活（2026-11-30，默认开）：主 mod 的距离源只有"图上有玩家 pawn"，唯一的 pawn
        /// 死后源集合为空 → 它会按"无穷远"把家园周围那圈遮虚空的地块图**滚动删除**，玩家眼前立刻
        /// 变黑。开启后，与家园 / 当前地图世界相邻的地块图不参与滚动删除（仍可休眠）。
        /// </summary>
        public bool keepHomeRingAlive = true;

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

        public override void ExposeData()
        {
            Scribe_Values.Look(ref holdPawnAtSeam, "holdPawnAtSeam", true);
            Scribe_Values.Look(ref repairMidFrameSwitch, "repairMidFrameSwitch", true);
            Scribe_Values.Look(ref focusSwitchCamera, "focusSwitchCamera", true);
            Scribe_Values.Look(ref keepVisibleRingAwake, "keepVisibleRingAwake", true);
            Scribe_Values.Look(ref normalizeNeighborOffsets, "normalizeNeighborOffsets", false);
            Scribe_Values.Look(ref autoLoadRing, "autoLoadRing", 1);
            Scribe_Values.Look(ref clampCameraToCoverage, "clampCameraToCoverage", true);
            Scribe_Values.Look(ref keepHomeRingAlive, "keepHomeRingAlive", true);
            Scribe_Values.Look(ref blockCrossMapMeleeFallback, "blockCrossMapMeleeFallback", true);
            Scribe_Values.Look(ref skipSpecialTreesOnSeamlessMaps, "skipSpecialTreesOnSeamlessMaps", true);
            autoLoadRing = autoLoadRing < 0 ? 0 : (autoLoadRing > 5 ? 5 : autoLoadRing);
            base.ExposeData();
        }
    }
}
