using HarmonyLib;
using RimExodus;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 实体点击路由（2026-12-24 适配上游 PR #19 之后的拾取重构）。
    ///
    /// 上游 `SeamlessMapUtility.TryResolveMapPosition` 现在按实际绘制计划逆序查询、按地形判断归属；
    /// Borderless 不再覆盖它的 Prefix。这里只补上游明确留给 Borderless 的部分：
    /// 可搬运物品只保留一份数据时，当前图这一格没有可选中实体、而邻图同一世界格有实体，
    /// 点击应路由到有实体的那张邻图。
    ///
    /// 优先级：
    /// 1. 当前图这一格有可选中实体 → 归当前图（原版优先）；
    /// 2. 上游已解析到邻图且该格有实体 → 接受；
    /// 3. 否则按渲染顺序（邻图列表逆序）找同一世界格确有可选中实体的邻图；
    /// 4. 都没有 → 保留上游结果（邻图地形或当前图）。
    /// </summary>
    internal static class Patch_ClickOwnerTopmost
    {
        internal static void Postfix(Vector3 mouseMapPosition, Map currentMap,
            ref Map targetMap, ref IntVec3 targetLocalCell, ref bool __result)
        {
            if (!BorderlessSettings.MasterEnabled) return;
            if (currentMap == null || currentMap.Disposed) return;

            var mouseCell = FloorCell(mouseMapPosition);
            if (targetMap == currentMap && HasSpawnedThing(currentMap, targetLocalCell)) return;
            if (__result && targetMap != null && HasSpawnedThing(targetMap, targetLocalCell)) return;

            // 当前图这一格有可见实体：原版优先当前图。
            if (HasSpawnedThing(currentMap, mouseCell))
            {
                targetMap = currentMap;
                targetLocalCell = mouseCell;
                __result = false;
                return;
            }

            if (TryRoute(mouseMapPosition, currentMap, out var routedMap, out var routedCell))
            {
                targetMap = routedMap;
                targetLocalCell = routedCell;
                __result = true;
            }
        }

        /// <summary>只做「邻图同世界格有实体」的查询；dev 探针共用。</summary>
        internal static bool TryRoute(Vector3 mouseMapPosition, Map currentMap,
            out Map map, out IntVec3 localCell)
        {
            map = null;
            localCell = IntVec3.Invalid;
            if (!BorderlessSettings.MasterEnabled) return false;
            if (currentMap == null || currentMap.Disposed) return false;
            if (HasSpawnedThing(currentMap, FloorCell(mouseMapPosition))) return false;

            var neighbors = SeamlessTileGraph.GetAllNeighbors(currentMap);
            if (neighbors == null || neighbors.Count == 0) return false;
            for (var i = neighbors.Count - 1; i >= 0; i--)
            {
                var n = neighbors[i];
                if (n.map == null || n.map.Disposed) continue;
                if (!SeamlessViewProjection.TryProject(currentMap, mouseMapPosition, n.map, out var localF)) continue;
                var local = FloorCell(localF);
                if (!local.InBounds(n.map)) continue;
                if (!HasSpawnedThing(n.map, local)) continue;
                map = n.map;
                localCell = local;
                return true;
            }
            return false;
        }

        private static IntVec3 FloorCell(Vector3 position)
            => new IntVec3(Mathf.FloorToInt(position.x), 0, Mathf.FloorToInt(position.z));

        /// <summary>
        /// 该格是否有**可绘制、可选中**的已 spawned 实体。
        /// `RimExodus_SeamlessEnterSpot` 这类 `drawerType=None` 的隐形实体与不可选中物不参与路由。
        /// </summary>
        private static bool HasSpawnedThing(Map map, IntVec3 cell)
        {
            try
            {
                if (map == null || !cell.InBounds(map)) return false;
                var list = map.thingGrid?.ThingsListAt(cell);
                if (list == null) return false;
                for (var i = 0; i < list.Count; i++)
                {
                    var t = list[i];
                    if (t == null || t.Destroyed || !t.Spawned) continue;
                    if (t.def != null && t.def.drawerType == DrawerType.None) continue;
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
