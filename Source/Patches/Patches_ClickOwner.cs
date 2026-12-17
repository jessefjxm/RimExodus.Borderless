using HarmonyLib;
using RimExodus;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 点击归属按**渲染顺序**取最上层邻居（2026-12-06 实测修复"点右下石块却切到右上"）+
    /// 「一个数据副本 + 两份视角」的**点击路由**（2026-12-08）。
    ///
    /// 渲染器 `SeamlessTileRenderer` 按 `SeamlessTileGraph.PopulateNeighbors` 的顺序画邻图，
    /// 后画的在上；接缝拐角处同一个格可能同时落在两张邻图的多边形里。主 mod 的
    /// `SeamlessMapUtility` 用 `MapCellSpace` 的正序（先画的先命中）决定归属，于是
    /// **视觉上在最上层的图反而选不中**——实机：地图 3 的石块落在回家地图的东南角，
    /// 点它，归属却返回地图 2。
    ///
    /// 2026-12-08 追加（`docs/design/seam-one-copy-two-views.md` §4.4）：
    /// 可搬运物品只保留**一份数据**（在它所在的那张图上），所以会出现"当前图这一格没有实体、
    /// 邻图有"。这时点击必须路由到**有实体的那张邻图**，否则玩家点不到那件物品。
    ///
    /// 优先级：
    /// 1. 当前图这一格**有** spawned 实体 / 或格在本图多边形内且非 void → 交给原方法（原版优先当前图）；
    /// 2. 否则按渲染顺序（后画的在上）找第一个**多边形包含该格且该格确有实体**的邻图 → 路由过去；
    /// 3. 都不满足 → 按渲染顺序取最上层邻图（保持 2026-12-06 的行为）；
    /// 4. 仍没有 → 走原方法。
    /// </summary>
    internal static class Patch_ClickOwnerTopmost
    {
        internal static bool Prefix(Vector3 mouseMapPosition, Map currentMap,
            ref Map targetMap, ref IntVec3 targetLocalCell, ref bool __result)
        {
            if (TryRoute(mouseMapPosition, currentMap, out var routedMap, out var routedCell))
            {
                targetMap = routedMap;
                targetLocalCell = routedCell;
                __result = true;
                return false;
            }
            return true;
        }

        /// <summary>
        /// 路由决策本体（前缀与 dev 探针共用）：返回 true 表示"这一格应归 <paramref name="map"/>"。
        /// 注意它只回答归属，不改变渲染、不切 CurrentMap。
        /// </summary>
        internal static bool TryRoute(Vector3 mouseMapPosition, Map currentMap,
            out Map map, out IntVec3 localCell)
        {
            map = null;
            localCell = IntVec3.Invalid;
            if (!BorderlessSettings.MasterEnabled) return false;
            if (currentMap == null || currentMap.Disposed) return false;

            var cell = IntVec3.FromVector3(mouseMapPosition);
            var currentIsReal = cell.InBounds(currentMap)
                                && currentMap.terrainGrid != null
                                && currentMap.terrainGrid.TerrainAt(cell) is TerrainDef terr
                                && terr.defName != "RimExodus_Void";

            // 当前图这一格有实体 → 不接管。
            // 2026-12-10：去掉 currentIsReal 前置——多边形外的 void 格里被画出来的石块（世界地表
            // 物体不按多边形裁剪）同样要能点，否则“看得见点不到”。
            if (HasSpawnedThing(currentMap, cell)) return false;

            var neighbors = SeamlessTileGraph.GetAllNeighbors(currentMap);
            if (neighbors == null || neighbors.Count == 0) return false;

            // 先找"这一格确实有实体"的邻图（从最上层往下找）。
            for (var i = neighbors.Count - 1; i >= 0; i--)
            {
                var n = neighbors[i];
                if (n.map == null || n.map.Disposed) continue;
                if (!SeamlessViewProjection.TryProject(currentMap, cell, n.map, out var local)) continue;
                if (!local.InBounds(n.map)) continue;
                if (!n.map.Tile.Valid) continue;
                try
                {
                    // 2026-12-10 撤回「统一成层感知多边形」：那会把邻图的覆盖范围外扩，
                    // 让路由先命中下层图的空地/植物，反而点不到上层图的岩块（实测回归）。
                    // 层感知多边形只用于渲染裁剪（RE 侧），归属仍用这份 layer=-1 的几何。
                    var polygon = SeamlessPolygonGeometry.BuildPolygonVertices(n.map.Tile.tileId, n.map.Size.x);
                    if (!SeamlessPolygonGeometry.ContainsPoint(polygon, n.map.Size.x, local)) continue;
                    if (!HasSpawnedThing(n.map, local)) continue;
                    map = n.map;
                    localCell = local;
                    return true;
                }
                catch (System.Exception ex)
                {
                    // 某张邻图的多边形建不出来时只跳过它，不能中止整个路由：
                    // 否则后面的「方形内确有实体」兜底永远到不了（bug61 边缘石块点不到的路径）。
                    Log.WarningOnce("[RimExodusBorderless] click route polygon failed for map "
                        + n.map.uniqueID + ": " + ex.Message, n.map.uniqueID ^ 0x5ea1f14);
                    continue;
                }
            }

            if (currentIsReal) return false;

            // 2026-12-10：多边形**外**、但方形内且这一格真有实体 → 也要能点。
            // 接缝带/void 里的石块由邻图的 section 网格照常画出（不按多边形裁剪），
            // 但按上面的多边形判定会被全部跳过 → 表现为“那里什么都没有”。
            for (var i = neighbors.Count - 1; i >= 0; i--)
            {
                var n = neighbors[i];
                if (n.map == null || n.map.Disposed) continue;
                if (!SeamlessViewProjection.TryProject(currentMap, cell, n.map, out var local)) continue;
                if (!local.InBounds(n.map)) continue;
                if (!HasSpawnedThing(n.map, local)) continue;
                map = n.map;
                localCell = local;
                return true;
            }

            // 兜底：最上层邻图（不看实体），保持 2026-12-06 行为。
            for (var i = neighbors.Count - 1; i >= 0; i--)
            {
                var n = neighbors[i];
                if (n.map == null || n.map.Disposed) continue;
                if (!SeamlessViewProjection.TryProject(currentMap, cell, n.map, out var local)) continue;
                if (!local.InBounds(n.map)) continue;
                if (!n.map.Tile.Valid) continue;
                try
                {
                    var polygon = SeamlessPolygonGeometry.BuildPolygonVertices(n.map.Tile.tileId, n.map.Size.x);
                    if (!SeamlessPolygonGeometry.ContainsPoint(polygon, n.map.Size.x, local)) continue;
                    map = n.map;
                    localCell = local;
                    return true;
                }
                catch (System.Exception ex)
                {
                    Log.WarningOnce("[RimExodusBorderless] click route fallback polygon failed for map "
                        + n.map.uniqueID + ": " + ex.Message, n.map.uniqueID ^ 0x5ea1f15);
                    continue;
                }
            }
            return false;
        }

        private static bool PrefixOld(Vector3 mouseMapPosition, Map currentMap,
            ref Map targetMap, ref IntVec3 targetLocalCell, ref bool __result)
        {
            if (!BorderlessSettings.MasterEnabled) return true;
            if (currentMap == null || currentMap.Disposed) return true;

            var cell = IntVec3.FromVector3(mouseMapPosition);

            // 当前图界内、非 void ⇒ 归当前图（沿用原判据，不接管）。
            var currentIsReal = cell.InBounds(currentMap)
                                && currentMap.terrainGrid != null
                                && currentMap.terrainGrid.TerrainAt(cell) is TerrainDef terr
                                && terr.defName != "RimExodus_Void";

            // 当前图这一格**有实体**时一律让原方法处理（普通点击不受影响）。
            if (currentIsReal && HasSpawnedThing(currentMap, cell)) return true;

            var neighbors = SeamlessTileGraph.GetAllNeighbors(currentMap);
            if (neighbors == null || neighbors.Count == 0) return true;

            // 先找"这一格确实有实体"的邻图（从最上层往下找）。
            for (var i = neighbors.Count - 1; i >= 0; i--)
            {
                var n = neighbors[i];
                if (n.map == null || n.map.Disposed) continue;
                if (!SeamlessViewProjection.TryProject(currentMap, cell, n.map, out var local)) continue;
                if (!local.InBounds(n.map)) continue;
                if (!n.map.Tile.Valid) continue;
                try
                {
                    var polygon = SeamlessPolygonGeometry.BuildPolygonVertices(n.map.Tile.tileId, n.map.Size.x);
                    if (!SeamlessPolygonGeometry.ContainsPoint(polygon, n.map.Size.x, local)) continue;
                    if (!HasSpawnedThing(n.map, local)) continue;
                    targetMap = n.map;
                    targetLocalCell = local;
                    __result = true;
                    return false;
                }
                catch
                {
                    return true;
                }
            }

            // 当前图这一格是实地形（说明是"空地"），且没有任何邻图在这一格有实体 ⇒ 原方法。
            if (currentIsReal) return true;

            // 兜底：沿用 2026-12-06 的行为（最上层邻图，不看有没有实体）。
            for (var i = neighbors.Count - 1; i >= 0; i--)
            {
                var n = neighbors[i];
                if (n.map == null || n.map.Disposed) continue;
                if (!SeamlessViewProjection.TryProject(currentMap, cell, n.map, out var local)) continue;
                if (!local.InBounds(n.map)) continue;
                if (!n.map.Tile.Valid) continue;
                try
                {
                    var polygon = SeamlessPolygonGeometry.BuildPolygonVertices(n.map.Tile.tileId, n.map.Size.x);
                    if (!SeamlessPolygonGeometry.ContainsPoint(polygon, n.map.Size.x, local)) continue;
                    targetMap = n.map;
                    targetLocalCell = local;
                    __result = true;
                    return false;
                }
                catch
                {
                    return true;
                }
            }

            return true;
        }

        /// <summary>
        /// 该格是否有**可绘制**的已 spawned 实体。
        /// 必须是"看得见"的：`RimExodus_SeamlessEnterSpot` 这类 `drawerType=None` 的隐形实体不能让
        /// 点击路由抢在最上层规则前面（2026-12-08 焦点验收台实测：2 条 resolve 断言因此失败）。
        /// </summary>
        private static bool HasSpawnedThing(Map map, IntVec3 cell)
        {
            try
            {
                var list = map.thingGrid?.ThingsListAt(cell);
                if (list == null) return false;
                for (var i = 0; i < list.Count; i++)
                {
                    var t = list[i];
                    if (t == null || t.Destroyed || !t.Spawned) continue;
                    if (t.def != null && t.def.drawerType == DrawerType.None) continue;
                    // 2026-12-10：只认“玩家能选中”的东西。接缝带里的 Filth_RubbleRock 之类
                    // 不可选中物会挡住整个路由（bug61 边缘石块点不到的直接原因）。
                    if (t.def != null && !t.def.selectable) continue;
                    return true;
                }
                return false;
            }
            catch
            {
                return false;
            }
        }
    }
}
