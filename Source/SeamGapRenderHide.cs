using System.Collections.Generic;
using HarmonyLib;
using RimExodus;
using RimWorld;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 接缝补水后的「不叠画」补丁（2026-12-06）。
    ///
    /// <see cref="SeamGapWater"/> 会把本图多边形外的整圈 void（≤24 格）写成真实海水，
    /// 目的是让宿主自己的 Waves `ShoreField` 在整条接缝带里都看到海——否则它会在
    /// "本图水/void" 的边界上画一圈假海岸（亮带）。
    ///
    /// 但邻图在自己的多边形里也会画那片海；宿主再画一遍就是双层透明水面。所以这里在
    /// `SectionLayer_Terrain.Regenerate` 前后做一次**临时隐藏**：本段里凡是
    /// 「几何上属于 void 圈（`IsVoidCell` 为真）但现在被我方写成水」且「邻图这一格会画」
    /// 的格，Regenerate 期间临时改回 void，Postfix 立刻还原。
    ///
    /// - 不隐藏**未被邻图覆盖**的格：那是接缝本体，必须由本图画出来，否则露黑。
    /// - 不改 `terrainGrid` 的长期状态：岸线场仍然读得到水。
    /// - 只对无缝地块图生效；`seamGapWater` 关闭时整段跳过。
    /// </summary>
    [HarmonyPatch(typeof(SectionLayer_Terrain), nameof(SectionLayer_Terrain.Regenerate))]
    internal static class Patch_SeamGapRenderHide
    {
        private static readonly AccessTools.FieldRef<MapDrawLayer, Map> mapRef =
            AccessTools.FieldRefAccess<MapDrawLayer, Map>("map");

        private static readonly AccessTools.FieldRef<SectionLayer, Section> sectionRef =
            AccessTools.FieldRefAccess<SectionLayer, Section>("section");

        private static readonly List<SeamlessTileGraph.NeighborInfo> neighbors =
            new List<SeamlessTileGraph.NeighborInfo>();

        private static TerrainDef voidDef;

        private static void Prefix(SectionLayer_Terrain __instance, out List<KeyValuePair<int, TerrainDef>> __state)
        {
            __state = null;
            if (!BorderlessSettings.MasterEnabled) return;
            var settings = BorderlessMod.Settings;
            if (settings != null && !settings.seamGapWater) return;

            List<KeyValuePair<int, TerrainDef>> changed = null;
            TerrainDef[] topGrid = null;
            try
            {
                var map = mapRef(__instance);
                var section = sectionRef(__instance);
                if (map == null || section == null || map.terrainGrid == null) return;
                voidDef ??= DefDatabase<TerrainDef>.GetNamedSilentFail("RimExodus_Void");
                if (voidDef == null) return;
                var tile = map.Tile;
                if (!tile.Valid) return;

                neighbors.Clear();
                SeamlessTileGraph.PopulateNeighbors(map, neighbors);
                if (neighbors.Count == 0) return;

                var band = SeamlessPolygonGeometry.BuildSeamBand(tile.tileId, map.Size.x);
                if (band == null || band.Band == null) return;

                var grid = map.terrainGrid;
                topGrid = grid.topGrid;
                var indices = map.cellIndices;

                foreach (var cell in section.CellRect)
                {
                    var def = grid.TerrainAt(cell);
                    if (def == null || !def.IsWater) continue;
                    // 只处理我们补出来的那批：几何上属于 void 圈，现在却是水。
                    if (!SeamlessPolygonGeometry.IsVoidCell(band, tile.tileId, map.Size.x, cell)) continue;
                    if (!CoveredByNeighbour(cell)) continue;

                    var index = indices.CellToIndex(cell);
                    if (index < 0 || index >= topGrid.Length) continue;
                    changed ??= new List<KeyValuePair<int, TerrainDef>>();
                    changed.Add(new KeyValuePair<int, TerrainDef>(index, topGrid[index]));
                    topGrid[index] = voidDef;
                }

                __state = changed;
            }
            catch (System.Exception ex)
            {
                Restore(topGrid, changed);
                __state = null;
                Log.WarningOnce("[RimExodus.Borderless] seam-water render hide failed: " + ex, 0x0B0D9B02);
            }
        }

        private static void Postfix(List<KeyValuePair<int, TerrainDef>> __state, SectionLayer_Terrain __instance)
        {
            if (__state == null) return;
            try
            {
                Restore(mapRef(__instance)?.terrainGrid?.topGrid, __state);
            }
            catch (System.Exception ex)
            {
                Log.WarningOnce("[RimExodus.Borderless] seam-water render hide restore failed: " + ex, 0x0B0D9B03);
            }
        }

        private static void Restore(TerrainDef[] topGrid, List<KeyValuePair<int, TerrainDef>> changed)
        {
            if (topGrid == null || changed == null) return;
            for (var i = 0; i < changed.Count; i++)
            {
                var entry = changed[i];
                if (entry.Key >= 0 && entry.Key < topGrid.Length) topGrid[entry.Key] = entry.Value;
            }
        }

        /// <summary>这一格是否会被某张**正在绘制**的邻图画出实体地形（是则不用本图再画一层）。</summary>
        private static bool CoveredByNeighbour(IntVec3 cell)
        {
            for (var i = 0; i < neighbors.Count; i++)
            {
                var nm = neighbors[i].map;
                if (nm == null || nm.Disposed) continue;
                // 不加休眠/生成判定：RE 的邻图收集器本身不跳过休眠邻图（`CollectNeighborLayers`
                // 无 IsDormant 分支），这里按"邻图会画"保守隐藏，否则会叠出双层水面的 z-fighting 噪点。

                var offset = neighbors[i].offset;
                var local = new IntVec3(cell.x - offset.x, 0, cell.z - offset.z);
                if (!local.InBounds(nm)) continue;

                TerrainDef def;
                try { def = nm.terrainGrid.TerrainAt(local); }
                catch { continue; }
                if (def == null || def.dontRender || def == voidDef) continue;
                return true;
            }

            return false;
        }
    }
}
