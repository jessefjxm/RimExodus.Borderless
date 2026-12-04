using System.Collections.Generic;
using HarmonyLib;
using RimExodus;
using RimWorld;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 接缝「黑洞格」垫底烘焙（2026-12-03 移植自 RimExodus 分支；修「六边形地图之间露出黑色虚空」）。
    ///
    /// 【现象】沿六边形接缝有一条 1–2 格宽的深棕/近黑锯齿带，只在聚焦某张图时出现。
    ///
    /// 【成因】当前图多边形外铺 `RimExodus_Void`（`dontRender`），那些格当前图**什么都不画**；
    /// 邻图是之后才画的、画在当前图之上，若邻图在那里是水面（`TerrainWater` 边缘 alpha 渐隐、
    /// 且本身透明），背后没有任何不透明内容 → 露出相机清色 = 黑带。邻居是陆地时看不出来。
    ///
    /// 【做法】在 `SectionLayer_Terrain.Regenerate` 前后做一次**临时地形替换**：把本段里「是 void、
    /// 且邻图覆盖到」的格临时写成要垫的地形，让原版按那块材质烘焙，Postfix 立即还原。
    /// 不改地形数据（只在调用栈内改 topGrid）、不刷 PathGrid、不标 dirty、不影响存档。
    ///
    /// 【垫什么】优先级：邻图非水实体地形 → 本段最近的本图实体地形 → 邻图水面（兜底）→
    /// 本段最常见地形 → `Gravel`。**水面不能优先**：本图 terrain 层在那里没有水深 RT，
    /// `TerrainWater` 会渲染成纯黑（RE 分支 2026-12-04 实测 28 万黑像素）。
    ///
    /// 【门控】总开关 → `seamBakeEnabled` → 该图必须有无缝邻居（`SeamlessTileGraph` 空表直接放行）。
    /// 这样普通存档（没有任何无缝邻图）上本补丁等价于不存在。
    ///
    /// 手动绑定（带 `out` 状态的 Prefix/Postfix 必须成对）：见 <see cref="BorderlessMod.RegisterManualPatches"/>。
    /// </summary>
    internal static class Patch_SeamGapBake
    {
        private static readonly AccessTools.FieldRef<MapDrawLayer, Map> mapRef =
            AccessTools.FieldRefAccess<MapDrawLayer, Map>("map");

        private static readonly AccessTools.FieldRef<SectionLayer, Section> sectionRef =
            AccessTools.FieldRefAccess<SectionLayer, Section>("section");

        private static readonly List<SeamlessTileGraph.NeighborInfo> neighbors =
            new List<SeamlessTileGraph.NeighborInfo>();

        private static TerrainDef voidDef;
        private static TerrainDef landFallback;
        private static bool announced;

        private static TerrainDef LandFallback
            => landFallback ??= DefDatabase<TerrainDef>.GetNamedSilentFail("Gravel");

        /// <summary>本段（section）里出现最多的非 void、可渲染地形；全段都是 void 时返回 Gravel。</summary>
        private static readonly Dictionary<TerrainDef, int> sectionTally = new Dictionary<TerrainDef, int>();

        /// <summary>本趟 Prefix 里已经写进 topGrid 的格。`NearestHostTerrain` 必须跳过它们：
        /// 否则前面几十格先被垫成「邻图的海」，后面的格就把这片海当成「最近的实地表」继续垫海，
        /// 整条 void 带于是全变成水面材质（本图没有那块的水深 RT → 渲染成黑）。</summary>
        private static readonly HashSet<int> bakedThisPass = new HashSet<int>();
        private static TerrainDef sectionFallback;
        private static TerrainDef sectionNearTerrain;
        private static bool sectionNearComputed;
        private static bool sectionFallbackComputed;

        private static bool Active
        {
            get
            {
                if (!BorderlessSettings.MasterEnabled) return false;
                return BorderlessMod.Settings == null || BorderlessMod.Settings.seamBakeEnabled;
            }
        }

        private static TerrainDef SectionFallback(SectionLayer_Terrain layer, Map map)
        {
            if (sectionFallbackComputed) return sectionFallback;
            sectionFallbackComputed = true;
            sectionFallback = null;
            try
            {
                sectionTally.Clear();
                var section = sectionRef(layer);
                var topGrid = map.terrainGrid.topGrid;
                var indices = map.cellIndices;
                foreach (var cell in section.CellRect)
                {
                    var index = indices.CellToIndex(cell);
                    if (index < 0 || index >= topGrid.Length) continue;
                    var def = topGrid[index];
                    if (def == null || def == voidDef || def.dontRender) continue;
                    sectionTally.TryGetValue(def, out var count);
                    sectionTally[def] = count + 1;
                }

                var best = 0;
                foreach (var pair in sectionTally)
                {
                    if (pair.Value <= best) continue;
                    best = pair.Value;
                    sectionFallback = pair.Key;
                }
            }
            catch
            {
                sectionFallback = null;
            }

            return sectionFallback ?? LandFallback;
        }

        internal static void Prefix(SectionLayer_Terrain __instance, out List<KeyValuePair<int, TerrainDef>> __state)
        {
            __state = null;
            sectionFallbackComputed = false;
            if (!Active) return;

            List<KeyValuePair<int, TerrainDef>> changed = null;
            TerrainDef[] topGrid = null;
            try
            {
                var map = mapRef(__instance);
                var section = sectionRef(__instance);
                if (map?.terrainGrid == null || section == null) return;
                voidDef ??= DefDatabase<TerrainDef>.GetNamedSilentFail("RimExodus_Void");
                if (voidDef == null) return;

                topGrid = map.terrainGrid.topGrid;
                var indices = map.cellIndices;
                bakedThisPass.Clear();
                sectionNearTerrain = null;
                sectionNearComputed = false;
                neighbors.Clear();
                SeamlessTileGraph.PopulateNeighbors(map, neighbors);
                if (neighbors.Count == 0) return; // 口袋图 / 未接入无缝层：原版行为

                foreach (var cell in section.CellRect)
                {
                    var index = indices.CellToIndex(cell);
                    if (index < 0 || index >= topGrid.Length) continue;
                    if (topGrid[index] != voidDef) continue;
                    if (!TryGetBackdropTerrain(cell, __instance, map, out var backdrop)) continue;
                    changed ??= new List<KeyValuePair<int, TerrainDef>>();
                    changed.Add(new KeyValuePair<int, TerrainDef>(index, topGrid[index]));
                    topGrid[index] = backdrop;
                    bakedThisPass.Add(index);
                }

                if (changed != null && !announced)
                {
                    announced = true;
                    Log.Message("[RimExodus.Borderless] seam-gap bake active (接缝空洞垫底已生效).");
                }

                __state = changed;
            }
            catch (System.Exception ex)
            {
                // Prefix 中途失败时 topGrid 可能已经被改过：必须自己还原，不能把"临时垫底"留在内存里
                // （地形是玩法权威：通行/建造/存档都读它）。
                Restore(topGrid, changed);
                __state = null;
                bakedThisPass.Clear();
                sectionNearTerrain = null;
                sectionNearComputed = false;
                Log.WarningOnce("[RimExodus.Borderless] seam-gap bake prefix failed: " + ex, 0x0B0D9A01);
            }
        }

        internal static void Postfix(List<KeyValuePair<int, TerrainDef>> __state, SectionLayer_Terrain __instance)
        {
            if (__state == null) return;
            try
            {
                Restore(mapRef(__instance)?.terrainGrid?.topGrid, __state);
            }
            catch (System.Exception ex)
            {
                Log.WarningOnce("[RimExodus.Borderless] seam-gap bake postfix failed: " + ex, 0x0B0D9A02);
            }
        }

        /// <summary>把 Prefix 临时改写的 topGrid 还原。</summary>
        private static void Restore(TerrainDef[] topGrid, List<KeyValuePair<int, TerrainDef>> changed)
        {
            if (topGrid == null || changed == null) return;
            for (var i = 0; i < changed.Count; i++)
            {
                var entry = changed[i];
                if (entry.Key >= 0 && entry.Key < topGrid.Length) topGrid[entry.Key] = entry.Value;
            }
        }

        /// <summary>本图最近的、非 void 的实体地形（向外 24 格内第一圈）。照抄本图地表，缝就不跳色。</summary>
        private static TerrainDef NearestHostTerrain(IntVec3 cell, Map map)
        {
            if (map?.terrainGrid == null) return null;
            var topGrid = map.terrainGrid.topGrid;
            var indices = map.cellIndices;
            var size = map.Size;
            for (var radius = 1; radius <= 24; radius++)
            {
                for (var dx = -radius; dx <= radius; dx++)
                {
                    for (var dz = -radius; dz <= radius; dz++)
                    {
                        if (System.Math.Abs(dx) != radius && System.Math.Abs(dz) != radius) continue;
                        var x = cell.x + dx;
                        var z = cell.z + dz;
                        if (x < 0 || z < 0 || x >= size.x || z >= size.z) continue;
                        var index = indices.CellToIndex(new IntVec3(x, 0, z));
                        if (index < 0 || index >= topGrid.Length || bakedThisPass.Contains(index)) continue;
                        var def = topGrid[index];
                        if (def == null || def == voidDef || def.dontRender) continue;
                        return def;
                    }
                }
            }

            return null;
        }

        /// <summary>
        /// 这个 void 格垫什么：邻图非水实体地形 → 本段最近本图地形 → 邻图水面 → 本段最常见 → Gravel。
        /// </summary>
        private static bool TryGetBackdropTerrain(IntVec3 cell, SectionLayer_Terrain layer, Map hostMap,
            out TerrainDef backdrop)
        {
            backdrop = null;
            TerrainDef waterCover = null;
            TerrainDef solidCover = null;
            for (var i = 0; i < neighbors.Count; i++)
            {
                var neighbor = neighbors[i];
                var neighborMap = neighbor.map;
                if (neighborMap == null || neighborMap.Disposed) continue;
                var local = new IntVec3(cell.x - neighbor.offset.x, 0, cell.z - neighbor.offset.z);
                if (!local.InBounds(neighborMap)) continue;
                var def = neighborMap.terrainGrid.TerrainAt(local);
                if (def == null || def.dontRender || def == voidDef) continue;
                // 水面不能当垫底材质（本图没有水深 RT → TerrainWater 纯黑）。只记下、不优先。
                if (def.IsWater) { waterCover ??= def; continue; }
                solidCover ??= def;
            }

            // 性能：最近实地表按**段**缓存一次（半径 24 的环扫描每格都做的话，一段 289 格要扫几十万次）。
            if (sectionNearTerrain == null && !sectionNearComputed)
            {
                sectionNearComputed = true;
                sectionNearTerrain = NearestHostTerrain(cell, hostMap);
            }

            backdrop = solidCover ?? sectionNearTerrain ?? waterCover ?? SectionFallback(layer, hostMap);
            return backdrop != null;
        }
    }
}
