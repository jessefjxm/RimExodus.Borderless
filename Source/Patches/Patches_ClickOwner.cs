using HarmonyLib;
using RimExodus;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 点击归属按**渲染顺序**取最上层邻居（2026-12-06 实测修复"点右下石块却切到右上"）。
    ///
    /// 渲染器 `SeamlessTileRenderer` 按 `SeamlessTileGraph.PopulateNeighbors` 的顺序画邻图，
    /// 后画的在上；接缝拐角处同一个格可能同时落在两张邻图的多边形里。主 mod 的
    /// `SeamlessMapUtility` 用 `MapCellSpace` 的正序（先画的先命中）决定归属，于是
    /// **视觉上在最上层的图反而选不中**——实机：地图 3 的石块落在回家地图的东南角，
    /// 点它，归属却返回地图 2。
    ///
    /// 这里只接管鼠标拾取：从后往前遍历邻图，第一个多边形包含该格的图就是屏幕上最上层的图。
    /// 当前图在界内且非 void 时仍然让原方法处理（原版优先当前图）。
    /// </summary>
    internal static class Patch_ClickOwnerTopmost
    {
        internal static bool Prefix(Vector3 mouseMapPosition, Map currentMap,
            ref Map targetMap, ref IntVec3 targetLocalCell, ref bool __result)
        {
            if (!BorderlessSettings.MasterEnabled) return true;
            if (currentMap == null || currentMap.Disposed) return true;

            var cell = IntVec3.FromVector3(mouseMapPosition);
            // 与 SeamlessMapUtility.TryResolveNeighborCell 的入口条件保持一致：
            // 当前图界内、非 void 的格归当前图，不接管。
            if (cell.InBounds(currentMap)
                && currentMap.terrainGrid != null
                && currentMap.terrainGrid.TerrainAt(cell) is TerrainDef terrain
                && terrain.defName != "RimExodus_Void")
                return true;

            var neighbors = SeamlessTileGraph.GetAllNeighbors(currentMap);
            for (var i = neighbors.Count - 1; i >= 0; i--)
            {
                var n = neighbors[i];
                if (n.map == null || n.map.Disposed) continue;
                var local = cell - n.offset;
                if (!local.InBounds(n.map)) continue;
                var tile = n.map.Tile;
                if (!tile.Valid) continue;
                try
                {
                    var polygon = SeamlessPolygonGeometry.BuildPolygonVertices(tile.tileId, n.map.Size.x);
                    if (!SeamlessPolygonGeometry.ContainsPoint(polygon, n.map.Size.x, local)) continue;
                    targetMap = n.map;
                    targetLocalCell = local;
                    __result = true;
                    return false;
                }
                catch
                {
                    // 几何失败就走原方法，不阻断点击
                    return true;
                }
            }

            return true;
        }
    }
}
