using System;
using HarmonyLib;
using RimExodus;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 当前图的直接邻图不许休眠（2026-11-30，修"pawn 离开那张图的瞬间半闪"；2026-12-04 与 RE 分支对齐）。
    ///
    /// 【为什么】渲染只画"当前图 + 非休眠直接邻图"（`SeamlessTileRenderer` 按 `SeamlessTileGraph` 的休眠
    /// 口径过滤）。主 mod 的休眠判据是**玩家 pawn 的 BFS 距离**（`d >= sleepHops`，sleepHops 最小 2），
    /// 跟"当前图是谁"无关。于是这个时序会必然出黑：
    ///   1. 镜头留在地图 A 的边界（玩家在看 pawn 过缝，镜头没动），A 仍是 CurrentMap；
    ///   2. pawn 这一步跨进邻图 B —— 位置变动触发同 tick 的 governor 扫描；
    ///   3. A 的其它邻图（接缝两端的 C/D）相对 pawn 变成距离 2 → 当 tick `Sleep`；
    ///   4. 这一帧渲染：A 的邻图少了几张，接缝两端那几块本来由 C/D 填的像素直接黑掉。
    /// 回程方向不闪：回程时同一 tick 内先唤醒再绘制，所以看起来是"每次离开都闪、进入不闪"。
    ///
    /// 【修复】给 `Sleep` 加 Prefix：只要这张图是**当前图的直接邻图**（= 这一帧正在被画），就拒绝休眠，
    /// 改用主 mod 自己的降频入口把它冻住（`SeamlessTickThrottle.Throttle`），画面留得住、模拟照样省 CPU。
    /// 等它不再是当前图的邻图（焦点/镜头挪开），下一次扫描自然睡下去。
    ///
    /// 【反向补洞】图已经是休眠状态、随后才变成"当前图的邻图"（镜头挪过去/切图/守卫又把邻圈睡下）：
    /// 进图时唤醒一次 + 每 60 帧补一次（`EnsureRingAwakePeriodic`）。
    /// </summary>
    internal static class VisibleRingGuard
    {
        private static bool Enabled
            => BorderlessSettings.MasterEnabled
               && (BorderlessMod.Settings == null || BorderlessMod.Settings.keepVisibleRingAwake);

        /// <summary>
        /// 2026-12-15（bug211 切焦点单帧卡顿）：native 邻图渲染的 footprint 几何集包含
        /// 「可见图的直接邻图」（`SeamlessNativeRendering.CollectViews` 的 geometry-only 环）。
        /// 若这些第二圈图休眠，host 切换时它们被唤醒/睡下会改变 footprint 集 → REF 裁切缓存
        /// 整体失效并在切图帧重建数百条 NativeMesh（首切 35ms WAKE + 207ms Build；SLEEP/WAKE
        /// 事件也有 45–56ms 尖峰）。这里把第二圈已加载图保持为“醒着但冻结”（Throttle），
        /// 让渲染几何集与缓存跨切换稳定；休眠判定仍尊重手动休眠。legacy 不走该几何集，保持原样。
        /// 回退：`%TEMP%\rex-no-geometry-ring`（启动读取一次）或设置 keepVisibleRingAwake=false。
        /// </summary>
        internal const string GeometryRingOptOut = "rex-no-geometry-ring";
        private static bool? geometryRingEnabled;

        private static bool GeometryRingEnabled
        {
            get
            {
                if (geometryRingEnabled.HasValue) return geometryRingEnabled.Value;
                var on = RenderBackend.Native;
                if (on)
                {
                    try
                    {
                        on = !System.IO.File.Exists(System.IO.Path.Combine(
                            System.IO.Path.GetTempPath(), GeometryRingOptOut));
                    }
                    catch { }
                }
                geometryRingEnabled = on;
                return on;
            }
        }

        /// <summary>map 是否属于“当前图这一帧会画的那一圈”（可见直接邻图）或 native footprint 的几何第二圈。</summary>
        internal static bool IsVisibleNeighbor(Map map)
        {
            if (!Enabled) return false;
            if (Current.ProgramState != ProgramState.Playing) return false;
            if (map == null || map.Disposed) return false;
            var current = Find.CurrentMap;
            if (current == null || current.Disposed || current == map) return false;
            try
            {
                var neighbors = SeamlessTileGraph.GetAllNeighbors(current);
                if (neighbors == null) return false;
                for (var i = 0; i < neighbors.Count; i++)
                    if (neighbors[i].map == map) return true;
                if (!GeometryRingEnabled) return false;
                // 第二圈：visible map 的直接邻图（geometry-only）。只经由仍醒着的可见图扩一圈，
                // 与 RE CollectViews / BuildSeamFootprints 的几何集口径一致。
                for (var i = 0; i < neighbors.Count; i++)
                {
                    var direct = neighbors[i].map;
                    if (direct == null || direct.Disposed || direct == current) continue;
                    if (SeamlessDormancyManager.IsDormant(direct)) continue;
                    if (direct.Tile.Valid == false || Find.WorldGrid == null) continue;
                    var around = new System.Collections.Generic.List<RimWorld.Planet.PlanetTile>();
                    Find.WorldGrid.GetTileNeighbors(direct.Tile, around);
                    for (var j = 0; j < around.Count; j++)
                    {
                        var tile = around[j];
                        if (!tile.Valid) continue;
                        var parent = Find.World.worldObjects.MapParentAt(tile);
                        if (parent?.Map == map) return true;
                    }
                }
            }
            catch
            {
                // 邻居表读不出来时保守放行主 mod 的休眠，不留半截状态。
            }

            return false;
        }

        /// <summary>
        /// 反方向补洞（2026-11-30）：图已经是休眠状态、随后才变成"当前图的邻图"（镜头挪过去/切图），
        /// 它不会被画 → 黑。这里把当前图这一圈的休眠图唤醒（手动休眠的尊重不动），再按降频冻结。
        ///
        /// bug226（2026-12-16）：
        /// - 当前图非有效时，只有两种情形改为**以当前图自己为中心**唤醒直接邻圈 + 几何第二圈：
        ///   ① 当前图 == 当前聚焦且处于 RE 威胁保活快照中（即使与有效图相邻、range owner 可解析）；
        ///   ② 相机已落定且 range 解析失败（镜头已不在任何有效图范围，典型是告警/外部跳转）。
        /// - 保留 bug80：普通无效图 + 镜头仍在有效范围 + 不在保活快照 → 仍解析到有效 range owner 唤醒。
        /// - cameraSettled=false：CurrentMap setter Postfix 时相机还没落到最终位置（仍是新图
        ///   rememberedCameraPos / 调用方随后才 JumpToCurrentMapLoc），range 解析失败不在此刻定性，
        ///   交给下一帧相机落定后的调用（BeforePlans / Periodic）；保活与可解析的有效图仍立即处理。
        /// </summary>
        internal static void EnsureRingAwake(Map current, bool cameraSettled = true)
        {
            if (!Enabled || !LoadWindowGuard.StablePlaying || current == null || current.Disposed) return;

            // bug80（2026-12-11，用户定案）：加载圈只跟**有效图**走。
            // 手动点进无人邻图时镜头本身没动（世界位置连续），决定镜头活动范围的仍是
            // "上一个有效图"；这里用镜头中心把 current 解析回那张有效图再唤醒。
            // 解析不出来的话什么都不唤醒——绝不把加载圈挪到被点中的无效图上
            // （否则出生点外的邻圈会被叫醒，玩家能顺着它把镜头推出已加载范围）。
#if RIMEXODUS_DEV_PROBES
            var requested = current;
#endif
            if (!BorderlessAutoNeighborLoader.IsEffectiveMap(current))
            {
                // bug226 ①：当前聚焦 + 威胁保活 → 无条件以当前图为中心（不解析回有效图）。
                var keepaliveFocused = ThreatKeepaliveCache.IsFocusedMapInSnapshot(current);
                if (!keepaliveFocused)
                {
                    var driver = Find.CameraDriver;
                    Map rangeOwner = null;
                    var resolved = driver != null
                                   && CameraRange.TryFindValidMapAt(CameraPan.RootPosition(driver), current, out rangeOwner)
                                   && rangeOwner != null && !rangeOwner.Disposed;
                    if (resolved)
                    {
                        current = rangeOwner;
                    }
                    else if (!cameraSettled)
                    {
                        // 切图瞬态：相机尚未落定，不能据此把加载圈挪到被点中的无效图（bug80）。
#if RIMEXODUS_DEV_PROBES
                        DevRingLog(requested, null);
#endif
                        return;
                    }
                    // bug226 ②：相机已落定且解析失败 → 保持 current，以当前图自己为中心继续。
                }
            }
#if RIMEXODUS_DEV_PROBES
            DevRingLog(requested, current);
#endif

            try
            {
                var currentTile = current.Tile;
                if (!currentTile.Valid || Find.WorldGrid == null) return;
                var around = new System.Collections.Generic.List<RimWorld.Planet.PlanetTile>();
                Find.WorldGrid.GetTileNeighbors(currentTile, around);
                for (var i = 0; i < around.Count; i++)
                {
                    var tile = around[i];
                    if (!tile.Valid) continue;
                    var parent = Find.World.worldObjects.MapParentAt(tile);
                    var map = parent?.Map;
                    if (map == null || map.Disposed || map == current) continue;
                    if (!SeamlessDormancyManager.IsDormant(map)) continue;
                    if (SeamlessDormancyManager.IsManuallyDormant(map)) continue;
                    SeamlessDormancyManager.Wake(map, "visible neighbor of current map (Borderless ring wake)");
                    FreezeInstead(map);
                    if (CameraRange.ProbeEnabled)
                        Log.Message("[RimExodus.Borderless] ring wake: map " + map.uniqueID
                                    + " was dormant but is a neighbor of current map " + current.uniqueID);
                }
                // 2026-12-15：native footprint 几何第二圈（visible 图的直接邻图）预唤醒并保持冻结，
                // 避免切图帧 WAKE/休眠集合变化导致 footprint 失效与整体裁切缓存重建。
                // 读档/长事件窗口已由函数入口的 LoadWindowGuard.StablePlaying 统一拦掉。
                if (GeometryRingEnabled)
                {
                    var second = new System.Collections.Generic.List<RimWorld.Planet.PlanetTile>();
                    for (var i = 0; i < around.Count; i++)
                    {
                        var tile = around[i];
                        if (!tile.Valid) continue;
                        var parent = Find.World.worldObjects.MapParentAt(tile);
                        var direct = parent?.Map;
                        if (direct == null || direct.Disposed || direct == current) continue;
                        if (SeamlessDormancyManager.IsDormant(direct)) continue;
                        if (!direct.Tile.Valid) continue;
                        second.Clear();
                        Find.WorldGrid.GetTileNeighbors(direct.Tile, second);
                        for (var j = 0; j < second.Count; j++)
                        {
                            var tile2 = second[j];
                            if (!tile2.Valid) continue;
                            var map2 = Find.World.worldObjects.MapParentAt(tile2)?.Map;
                            if (map2 == null || map2.Disposed || map2 == current || map2 == direct) continue;
                            if (!SeamlessDormancyManager.IsDormant(map2)) continue;
                            if (SeamlessDormancyManager.IsManuallyDormant(map2)) continue;
                            SeamlessDormancyManager.Wake(map2, "geometry neighbor ring (Borderless ring prewake)");
                            FreezeInstead(map2);
                            if (CameraRange.ProbeEnabled)
                                Log.Message("[RimExodus.Borderless] ring prewake: map " + map2.uniqueID
                                            + " was dormant geometry neighbor of map " + direct.uniqueID
                                            + " (current " + current.uniqueID + ")");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.ErrorOnce("[RimExodus.Borderless] ring wake failed: " + ex, 0x0B0D6A02);
            }
        }

        private static int lastRingEnsureFrame = -10000;

        /// <summary>读档/新游戏窗口清掉节流，保证读档完成后第一帧就补唤醒邻圈。</summary>
        internal static void ResetForLoad()
        {
            lastRingEnsureFrame = -10000;
            lastPrewarmTick = -1000;
            lastPrewakeLogTick = -1000;
        }

#if RIMEXODUS_DEV_PROBES
        /// <summary>dev-only（`%TEMP%\rex-ring` 门控）：记录每次 ring 唤醒请求的"请求图 → 解析后的有效图"
        /// 以及解析结果那一圈邻居的休眠状态，用来验收 bug80。</summary>
        private static void DevRingLog(Map requested, Map resolved)
        {
            try
            {
                var dir = System.IO.Path.GetTempPath();
                if (!System.IO.File.Exists(System.IO.Path.Combine(dir, "rex-ring"))) return;
                var sb = new System.Text.StringBuilder();
                sb.Append("f=").Append(UnityEngine.Time.frameCount)
                  .Append(" req=").Append(requested != null ? requested.uniqueID : -1)
                  .Append(" effReq=").Append(requested != null && BorderlessAutoNeighborLoader.IsEffectiveMap(requested) ? 1 : 0)
                  .Append(" resolved=").Append(resolved != null ? resolved.uniqueID : -1);
                if (resolved != null && resolved.Tile.Valid && Find.WorldGrid != null)
                {
                    var around = new System.Collections.Generic.List<RimWorld.Planet.PlanetTile>();
                    Find.WorldGrid.GetTileNeighbors(resolved.Tile, around);
                    for (var i = 0; i < around.Count; i++)
                    {
                        var parent = Find.World.worldObjects.MapParentAt(around[i]);
                        var map = parent?.Map;
                        if (map == null) { sb.Append(" [t").Append(around[i].tileId).Append(":none]"); continue; }
                        sb.Append(" [m").Append(map.uniqueID).Append(":dormant=")
                          .Append(SeamlessDormancyManager.IsDormant(map) ? 1 : 0).Append(']');
                    }
                }
                sb.Append('\n');
                System.IO.File.AppendAllText(System.IO.Path.Combine(dir, "rex-ring.txt"), sb.ToString());
            }
            catch { }
        }
#endif

        /// <summary>
        /// 镜头移动时的周期补唤醒（2026-12-04 移植自 RE 的 `EnsureVisibleRingAwake`）：
        /// 进图那一下已经唤醒过一次；但玩家在空图里把镜头推到边缘、或休眠守卫之后又把邻圈睡下时，
        /// 只靠"休眠拦截"不够（它只拦新的休眠，叫不醒已经睡下的）。这里每秒最多补唤醒一次。
        /// </summary>
        internal static void EnsureRingAwakePeriodic()
        {
            if (!Enabled) return;
            if (Current.Game == null) return;
            var frame = Time.frameCount;
            if (frame - lastRingEnsureFrame < 60) return;
            lastRingEnsureFrame = frame;
            EnsureRingAwake(Find.CurrentMap);
        }

        private static int lastPrewarmTick = -1000;
        private static int lastPrewakeLogTick = -1000;

        /// <summary>
        /// 把 map 的邻圈里**休眠中的**图唤醒（跳过手动休眠）。用于"即将进入的对端图"：
        /// 邻图合成在帧前半建好，pawn 在 tick 里跨过去才触发 `dist=1` 唤醒——那一帧的合成里就没有
        /// 这几张图，接缝两侧直接黑一帧。提前把对端图的邻圈唤醒，合成就带上了。
        /// </summary>
        private static void WakeRingAround(Map map, string why)
        {
            if (!Enabled || map == null || map.Disposed || Find.WorldGrid == null) return;
            try
            {
                var around = new System.Collections.Generic.List<RimWorld.Planet.PlanetTile>();
                Find.WorldGrid.GetTileNeighbors(map.Tile, around);
                for (var i = 0; i < around.Count; i++)
                {
                    var tile = around[i];
                    if (!tile.Valid) continue;
                    var parent = Find.World.worldObjects.MapParentAt(tile);
                    var neighbor = parent?.Map;
                    if (neighbor == null || neighbor.Disposed || neighbor == map) continue;
                    if (!SeamlessDormancyManager.IsDormant(neighbor)) continue;
                    if (SeamlessDormancyManager.IsManuallyDormant(neighbor)) continue;
                    SeamlessDormancyManager.Wake(neighbor, why);
                    if (CameraRange.ProbeEnabled && Find.TickManager != null
                        && Find.TickManager.TicksGame - lastPrewakeLogTick > 120)
                    {
                        lastPrewakeLogTick = Find.TickManager.TicksGame;
                        Log.Message("[RimExodus.Borderless] prewake: woke map " + neighbor.uniqueID
                                    + " (neighbor of approach target " + map.uniqueID + ")");
                    }
                }
            }
            catch (Exception ex)
            {
                Log.ErrorOnce("[RimExodus.Borderless] prewake failed: " + ex.Message, 0x0B0D6A04);
            }
        }

        /// <summary>
        /// 到达前预热（2026-11-30）：玩家 pawn 靠近地图边界时，把**那个方向的邻图**从降频冻结里解出来。
        /// 主 mod 对"没有玩家 pawn 的活跃圈地图"是 0% 冻结（Thing 从 tick 表里摘掉），玩家一脚跨过去时
        /// 才在到达的那一 tick 里整表恢复——重活全压在过缝帧上，正是"到空图才闪、回有 pawn 的图不闪"的
        /// 不对称来源。提前把那个方向的邻图解冻，到达帧就只剩切图本身。
        /// 休眠图不在这里处理（见 <see cref="EnsureRingAwake"/>）。
        /// </summary>
        internal static void PrewarmApproach()
        {
            if (!Enabled) return;
            if (Current.Game == null || Find.TickManager == null) return;
            var now = Find.TickManager.TicksGame;
            if (now - lastPrewarmTick < 10) return;
            lastPrewarmTick = now;
            var player = Faction.OfPlayerSilentFail;
            if (player == null) return;
            const int Edge = 12;
            var maps = Find.Maps;
            for (var i = 0; i < maps.Count; i++)
            {
                var map = maps[i];
                if (map == null || map.Disposed || map.mapPawns == null) continue;
                // 2026-12-12：生成/拆除窗口内 `MapPawns` 可能半更新，读 pawn 列表会抛
                // "non-concurrent collections ... corrupted"；当轮跳过这张图即可。
                if (MapGenerator.mapBeingGenerated != null && MapGenerator.mapBeingGenerated != map) continue;
                System.Collections.Generic.List<Pawn> pawns;
                try { pawns = map.mapPawns.SpawnedPawnsInFaction(player); }
                catch (System.InvalidOperationException) { continue; }
                if (pawns == null || pawns.Count == 0) continue;

                float nx = 0f, nz = 0f;
                var near = false;
                for (var p = 0; p < pawns.Count && !near; p++)
                {
                    var cell = pawns[p].Position;
                    nx = 0f;
                    nz = 0f;
                    if (cell.x <= Edge) { nx = -1f; near = true; }
                    else if (cell.x >= map.Size.x - 1 - Edge) { nx = 1f; near = true; }
                    if (cell.z <= Edge) { nz = -1f; near = true; }
                    else if (cell.z >= map.Size.z - 1 - Edge) { nz = 1f; near = true; }
                }
                if (!near) continue;

                System.Collections.Generic.List<SeamlessTileGraph.NeighborInfo> neighbors;
                try { neighbors = SeamlessTileGraph.GetAllNeighbors(map); }
                catch { continue; }
                if (neighbors == null) continue;
                for (var n = 0; n < neighbors.Count; n++)
                {
                    var target = neighbors[n].map;
                    if (target == null || target.Disposed) continue;
                    if (SeamlessDormancyManager.IsDormant(target)) continue; // 休眠走 ring wake
                    var ox = neighbors[n].offset.x;
                    var oz = neighbors[n].offset.z;
                    var towardX = nx != 0f && Mathf.Abs(ox) >= Mathf.Abs(oz) * 0.6f && Mathf.Sign(ox) == nx;
                    var towardZ = nz != 0f && Mathf.Abs(oz) >= Mathf.Abs(ox) * 0.6f && Mathf.Sign(oz) == nz;
                    if (!towardX && !towardZ) continue;
                    // 先把"过缝之后才会醒来"的那一圈提前唤醒：合成在 tick 之前建，晚了就黑一帧。
                    WakeRingAround(target, "neighbor of approach target (Borderless prewake)");
                    try { SeamlessTickThrottle.Unthrottle(target, "pawn approaching seam (Borderless prewarm)"); }
                    catch (Exception ex)
                    {
                        Log.ErrorOnce("[RimExodus.Borderless] prewarm failed: " + ex.Message, 0x0B0D6A03);
                    }
                }
            }
        }

        /// <summary>拿主 mod 自己的降频入口把图冻住（和"活跃圈内无玩家 pawn 的空图"同一档）。</summary>
        internal static void FreezeInstead(Map map)
        {
            if (Current.ProgramState != ProgramState.Playing) return;
            try
            {
                SeamlessTickThrottle.Throttle(map, "visible neighbor of current map (Borderless dormancy hold)");
            }
            catch (Exception ex)
            {
                Log.ErrorOnce("[RimExodus.Borderless] dormancy hold throttle failed: " + ex, 0x0B0D6A01);
            }
        }
    }

    /// <summary>`SeamlessDormancyManager.Sleep` 的前置拦截：正在被画的邻图改休眠为降频冻结。</summary>
    [HarmonyPatch(typeof(SeamlessDormancyManager), nameof(SeamlessDormancyManager.Sleep),
        new[] { typeof(Map), typeof(string), typeof(bool) })]
    internal static class Patch_Dormancy_KeepVisibleRing
    {
        private static int lastLogTick = -1000;

        private static bool Prefix(Map map, string reason, bool manual)
        {
            if (!BorderlessSettings.MasterEnabled) return true;
            // 休眠只由 tick 驱动；读档/生成长事件期间 Root 不跑 tick，这里只作防御。
            // 不能要求“无 LongEventHandler”：Prefs.PauseOnLoad 的首个单 tick 就在读档收尾回调里，
            // 那样会把这批仍在 active 状态的邻图放去真的 Sleep（随后又要 Wake，行为与旧版不一致）。
            if (Current.ProgramState != ProgramState.Playing) return true;
            if (manual) return true; // 玩家手动休眠是显式操作，尊重（此时黑边是本人选择的结果）。
            if (!VisibleRingGuard.IsVisibleNeighbor(map)) return true;
            VisibleRingGuard.FreezeInstead(map);
            if (CameraRange.ProbeEnabled && Find.TickManager != null
                && Find.TickManager.TicksGame - lastLogTick > 120)
            {
                lastLogTick = Find.TickManager.TicksGame;
                Log.Message("[RimExodus.Borderless] dormancy hold: map " + map.uniqueID
                            + " stays visible (neighbor of current map "
                            + (Find.CurrentMap != null ? Find.CurrentMap.uniqueID.ToString() : "-") + ") — " + reason);
            }

            return false;
        }
    }
}
