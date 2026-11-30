using System;
using HarmonyLib;
using RimExodus;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 当前图的直接邻图不许休眠（2026-11-30，修"pawn 离开那张图的瞬间半闪"）。
    ///
    /// 【为什么】渲染只画"当前图 + 非休眠直接邻图"（`SeamlessNativeRendering.CollectViews` 与
    /// `SeamlessTileRenderer` 都按 `SeamlessTileGraph` 的休眠口径过滤）。主 mod 的休眠判据是
    /// **玩家 pawn 的 BFS 距离**（`d >= sleepHops`，sleepHops 最小 2），跟"当前图是谁"无关。
    /// 于是这个时序会必然出黑：
    ///   1. 镜头留在地图 A 的边界（玩家在看 pawn 过缝，镜头没动），A 仍是 CurrentMap；
    ///   2. pawn 这一步跨进邻图 B —— 位置变动触发同 tick 的 governor 扫描；
    ///   3. A 的其它邻图（接缝两端的 C/D）相对 pawn 变成距离 2 → 当 tick `Sleep`；
    ///   4. 这一帧渲染：A 的邻图少了几张，接缝两端那几块本来由 C/D 填的像素直接黑掉。
    /// 回程方向不闪：回程时同一 tick 内先唤醒再绘制，所以看起来是"每次离开都闪、进入不闪"。
    ///
    /// 【修复】给 `Sleep` 加 Prefix：只要这张图是**当前图的直接邻图**（= 这一帧正在被画），就拒绝休眠，
    /// 改用主 mod 自己的降频入口把它冻住（`SeamlessTickThrottle.Throttle`，0% 时同样会摘 Thing tick），
    /// 画面留得住、模拟照样省 CPU。等它不再是当前图的邻图（焦点/镜头挪开），下一次扫描自然睡下去。
    /// </summary>
    internal static class VisibleRingGuard
    {
        private static bool Enabled => BorderlessMod.Settings == null || BorderlessMod.Settings.keepVisibleRingAwake;

        /// <summary>map 是否属于"当前图这一帧会画的那一圈"（当前图的非休眠直接邻图）。</summary>
        internal static bool IsVisibleNeighbor(Map map)
        {
            if (!Enabled) return false;
            if (map == null || map.Disposed) return false;
            var current = Find.CurrentMap;
            if (current == null || current.Disposed || current == map) return false;
            try
            {
                var neighbors = SeamlessTileGraph.GetAllNeighbors(current);
                for (var i = 0; i < neighbors.Count; i++)
                    if (neighbors[i].map == map) return true;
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
        /// 每 60 帧最多跑一次，切图时立即跑。
        /// </summary>
        internal static void EnsureRingAwake(Map current)
        {
            if (!Enabled || current == null || current.Disposed) return;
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
                    Log.Message("[RimExodus.Borderless] ring wake: map " + map.uniqueID
                        + " was dormant but is a neighbor of current map " + current.uniqueID);
                }
            }
            catch (System.Exception ex)
            {
                Log.ErrorOnce("[RimExodus.Borderless] ring wake failed: " + ex, 0x0B0D6A02);
            }
        }

        private static int lastPrewarmTick = -1000;
        private static int lastPrewakeLogTick = -1000;

        /// <summary>
        /// 把 map 的邻圈里**休眠中的**图唤醒（跳过手动休眠）。用于"即将进入的对端图"：
        /// 邻图合成在帧前半（UIRootUpdate）按当时的休眠状态建好，pawn 在 tick 里跨过去才触发
        /// `dist=1` 唤醒——那一帧的合成里就没有这几张图，接缝两侧直接黑一帧（用户 2026-11-30 实测：
        /// 闪黑时刻与 map 7/8/9 的 SLEEP/WAKE 一一对应）。提前把对端图的邻圈唤醒，合成就带上了。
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
                    if (Find.TickManager != null && Find.TickManager.TicksGame - lastPrewakeLogTick > 120)
                    {
                        lastPrewakeLogTick = Find.TickManager.TicksGame;
                        Log.Message("[RimExodus.Borderless] prewake: woke map " + neighbor.uniqueID
                            + " (neighbor of approach target " + map.uniqueID + ")");
                    }
                }
            }
            catch (System.Exception ex)
            {
                Log.ErrorOnce("[RimExodus.Borderless] prewake failed: " + ex.Message, 0x0B0D6A04);
            }
        }

        /// <summary>
        /// 到达前预热（2026-11-30）：玩家 pawn 靠近地图边界时，把**那个方向的邻图**从降频冻结里解出来。
        /// 主 mod 对"没有玩家 pawn 的活跃圈地图"是 0% 冻结（Thing 从 tick 表里摘掉），玩家一脚跨过去时
        /// 才在到达的那一 tick 里整表恢复——重活全压在过缝帧上，正是"到空图才闪、回有 pawn 的图不闪"的
        /// 不对称来源。提前 30 tick 的节拍把它解冻，到达帧就只剩切图本身。休眠图不在这里处理（见
        /// <see cref="EnsureRingAwake"/>）。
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
                var pawns = map.mapPawns.SpawnedPawnsInFaction(player);
                if (pawns == null || pawns.Count == 0) continue;

                float nx = 0f, nz = 0f;
                var near = false;
                for (var p = 0; p < pawns.Count && !near; p++)
                {
                    var cell = pawns[p].Position;
                    nx = 0f; nz = 0f;
                    if (cell.x <= Edge) { nx = -1f; near = true; }
                    else if (cell.x >= map.Size.x - 1 - Edge) { nx = 1f; near = true; }
                    if (cell.z <= Edge) { nz = -1f; near = true; }
                    else if (cell.z >= map.Size.z - 1 - Edge) { nz = 1f; near = true; }
                }
                if (!near) continue;

                System.Collections.Generic.List<SeamlessTileGraph.NeighborInfo> neighbors;
                try { neighbors = SeamlessTileGraph.GetAllNeighbors(map); }
                catch { continue; }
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
                    catch (System.Exception ex)
                    {
                        Log.ErrorOnce("[RimExodus.Borderless] prewarm failed: " + ex.Message, 0x0B0D6A03);
                    }
                }
            }
        }

        /// <summary>拿主 mod 自己的降频入口把图冻住（和"活跃圈内无玩家 pawn 的空图"同一档）。</summary>
        internal static void FreezeInstead(Map map)
        {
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

    /// <summary>
    /// 休眠状态变化计数（native 后端据此在帧内重收集渲染计划）+ 现场记录。
    /// 记录内容：变化的地图是不是"当前图的直接邻图"（= 这一帧会不会被画）、当前图、帧号。
    /// 用户 2026-11-30 实测闪黑与 map 7/8/9 的 SLEEP/WAKE 一一对应，这一行就是用来把
    /// "闪黑时刻"和"变化的地图是否可见"对上的。
    /// </summary>
    internal static class DormancyEpoch
    {
        internal static int Value { get; private set; }

        internal static void Bump(Map map, string kind)
        {
            Value++;
            if (map == null || Current.Game == null) return;
            try
            {
                var current = Find.CurrentMap;
                var visible = current != null && !current.Disposed
                              && map != current
                              && SeamlessTileGraph.AreNeighbors(current, map);
                Log.Message("[RimExodus.Borderless] dormancy flip: map " + map.uniqueID + " " + kind
                    + " current=" + (current != null ? current.uniqueID.ToString() : "-")
                    + " visibleNeighbor=" + visible
                    + " frame=" + Time.frameCount);
            }
            catch { }
        }
    }

    /// <summary>唤醒 = 休眠集合变化：让 native 后端在帧内重收集计划/让合成知道要补图。</summary>
    [HarmonyPatch(typeof(SeamlessDormancyManager), nameof(SeamlessDormancyManager.Wake))]
    internal static class Patch_Dormancy_WakeEpoch
    {
        private static void Postfix(Map map) => DormancyEpoch.Bump(map, "WAKE");
    }

    /// <summary>`SeamlessDormancyManager.Sleep` 的前置拦截：正在被画的邻图改休眠为降频冻结。</summary>
    [HarmonyPatch(typeof(SeamlessDormancyManager), nameof(SeamlessDormancyManager.Sleep),
        new[] { typeof(Map), typeof(string), typeof(bool) })]
    internal static class Patch_Dormancy_KeepVisibleRing
    {
        private static int lastLogTick = -1000;

        private static bool Prefix(Map map, string reason, bool manual)
        {
            if (manual) return true; // 玩家手动休眠是显式操作，尊重（此时黑边是本人选择的结果）。
            // 帧中休眠统一延到帧末：这一帧的计划/合成是 tick 之前建的，当帧生效会让绘制与计划不一致。
            if (FrameRepair.ShouldDeferSleep())
            {
                FrameRepair.QueueSleep(map, reason, false);
                return false;
            }
            if (!VisibleRingGuard.IsVisibleNeighbor(map))
            {
                DormancyEpoch.Bump(map, "SLEEP");
                return true;
            }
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
