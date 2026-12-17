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

        private static readonly bool skipDisabledForTest =
            System.IO.File.Exists(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rex-bake-skip-off"));

        private static int skippedCoveredCells;
        private static bool skippedReported;

        private static readonly List<SeamlessTileGraph.NeighborInfo> neighbors =
            new List<SeamlessTileGraph.NeighborInfo>();
        /// <summary>与 neighbors 同索引的稳定偏移（neighborLocal + offset = hostLocal），每段只解析一次。</summary>
        private static readonly List<IntVec3> neighborOffsets = new List<IntVec3>();

        private static TerrainDef voidDef;
        private static TerrainDef landFallback;
        private static bool announced;

        private static TerrainDef LandFallback
            => landFallback ??= DefDatabase<TerrainDef>.GetNamedSilentFail("Gravel");

        /// <summary>BFS 外扩范围（格）：段外扩这么多格取"最近真实地形"。</summary>
        private const int BfsMargin = 24;

        /// <summary>逐格最近地形表（多源 BFS 结果，按 bfsRect 索引）。</summary>
        private static TerrainDef[] bfsNearest =
            new TerrainDef[(17 + 2 * BfsMargin + 2) * (17 + 2 * BfsMargin + 2)];
        private static CellRect bfsRect;
        private static readonly Queue<IntVec3> bfsQueue = new Queue<IntVec3>();
        private static bool bfsValid;

        // 只含水的 BFS（判断"这条缝是海还是陆"），2026-12-06 新增。
        private static TerrainDef[] bfsNearestWater =
            new TerrainDef[0];
        private static readonly System.Collections.Generic.Queue<IntVec3> bfsWaterQueue =
            new System.Collections.Generic.Queue<IntVec3>();
        private static bool bfsWaterValid;

        private static bool Active
        {
            get
            {
                if (!BorderlessSettings.MasterEnabled) return false;
                if (BorderlessMod.Settings != null && !BorderlessMod.Settings.seamBakeEnabled) return false;
                // RE 自己已经带这个补丁（本地构建 / 未来上游）时不再叠加。
                return !HostAlreadyBakes;
            }
        }

        private static bool? hostAlreadyBakes;

        private static bool HostAlreadyBakes
            => hostAlreadyBakes ??= AccessTools.TypeByName("RimExodus.Patch_SectionLayerTerrain_BakeSeamGap") != null;

        internal static void Prefix(SectionLayer_Terrain __instance, out List<KeyValuePair<int, TerrainDef>> __state)
        {
            __state = null;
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
                BuildNearestTerrain(map, section);
                neighbors.Clear();
                neighborOffsets.Clear();
                SeamlessTileGraph.PopulateNeighbors(map, neighbors);
                if (neighbors.Count == 0) return; // 口袋图 / 未接入无缝层：原版行为
                // 统一到 RE 稳定原点契约（bug232）：每个邻图每段只解析一次偏移，避免每格调用 TryProject；
                // 与 link.offset / TryProject / TryGetStableOrigin 差一致。
                for (var i = 0; i < neighbors.Count; i++)
                {
                    var n = neighbors[i];
                    var offset = n.offset;
                    if (n.map != null && !n.map.Disposed)
                    {
                        try { offset = SeamlessViewProjection.StableNeighborOffset(n.map, map); }
                        catch { offset = n.offset; }
                    }
                    neighborOffsets.Add(offset);
                }

                foreach (var cell in section.CellRect)
                {
                    var index = indices.CellToIndex(cell);
                    if (index < 0 || index >= topGrid.Length) continue;
                    if (topGrid[index] != voidDef) continue;
                    if (!TryGetBackdropTerrain(cell, __instance, map, out var backdrop)) continue;
                    changed ??= new List<KeyValuePair<int, TerrainDef>>();
                    changed.Add(new KeyValuePair<int, TerrainDef>(index, topGrid[index]));
                    topGrid[index] = backdrop;
                }

                if (changed != null && !announced)
                {
                    announced = true;
                    Log.Message("[RimExodus.Borderless] seam-gap bake active (接缝空洞垫底已生效).");
                }

                if (skippedCoveredCells > 0 && !skippedReported)
                {
                    skippedReported = true;
                    Log.Warning("[RimExodus.Borderless] seam-gap bake skipped for awake neighbours: cells="
                        + skippedCoveredCells + " baked=" + (changed?.Count ?? 0));
                }

                __state = changed;
            }
            catch (System.Exception ex)
            {
                // Prefix 中途失败时 topGrid 可能已经被改过：必须自己还原，不能把"临时垫底"留在内存里
                // （地形是玩法权威：通行/建造/存档都读它）。
                Restore(topGrid, changed);
                __state = null;
                bfsValid = false;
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

        /// <summary>
        /// 建"本图方框内每一格最近的真实地形"表（多源 BFS，2026-12-05，与 RE 同步）。
        /// 之前按"本段第一个 void 格"整段取一个最近地形，海边会把陆地抹进海缝；改为逐格最近：
        /// 段外扩 24 格，非 void 格当种子做八邻 BFS，void 格继承最近种子。
        /// </summary>
        private static void BuildNearestTerrain(Map map, Section section)
        {
            bfsValid = false;
            if (map?.terrainGrid == null || section == null) return;
            var rect = section.CellRect.ExpandedBy(BfsMargin).ClipInsideMap(map);
            if (rect.Width <= 0 || rect.Height <= 0) return;
            var need = rect.Width * rect.Height;
            if (bfsNearest.Length < need) bfsNearest = new TerrainDef[need];
            else System.Array.Clear(bfsNearest, 0, need);
            bfsRect = rect;
            bfsQueue.Clear();

            var topGrid = map.terrainGrid.topGrid;
            var indices = map.cellIndices;
            foreach (var c in rect)
            {
                var idx = indices.CellToIndex(c);
                if (idx < 0 || idx >= topGrid.Length) continue;
                var def = topGrid[idx];
                if (def == null || def.dontRender || def == voidDef) continue;
                bfsNearest[(c.x - rect.minX) + (c.z - rect.minZ) * rect.Width] = def;
                bfsQueue.Enqueue(c);
            }

            while (bfsQueue.Count > 0)
            {
                var c = bfsQueue.Dequeue();
                var def = bfsNearest[(c.x - rect.minX) + (c.z - rect.minZ) * rect.Width];
                if (def == null) continue;
                for (var dz = -1; dz <= 1; dz++)
                for (var dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dz == 0) continue;
                    var n = new IntVec3(c.x + dx, 0, c.z + dz);
                    if (!rect.Contains(n)) continue;
                    var k = (n.x - rect.minX) + (n.z - rect.minZ) * rect.Width;
                    if (bfsNearest[k] != null) continue;
                    var idx = indices.CellToIndex(n);
                    if (idx < 0 || idx >= topGrid.Length) continue;
                    bfsNearest[k] = def;
                    bfsQueue.Enqueue(n);
                }
            }

            bfsValid = true;
            BuildNearestWater(map, section);
        }

        /// <summary>
        /// 只含"水"的多源 BFS：用来判断这条缝到底是海还是陆。
        /// 2026-12-06：两片海之间的缝若垫上"最近的陆地"（岸边礁石），就会在海上盖出一排不透明暗块，
        /// 正好压住邻图涌过来的浪 —— 用户反复报的"暗色锯齿 + 遮住邻居波浪"就是这个。
        /// </summary>
        private static void BuildNearestWater(Map map, Section section)
        {
            bfsWaterValid = false;
            if (map?.terrainGrid == null || section == null) return;
            var rect = bfsRect;
            var need = rect.Width * rect.Height;
            if (bfsNearestWater.Length < need) bfsNearestWater = new TerrainDef[need];
            else System.Array.Clear(bfsNearestWater, 0, need);
            bfsWaterQueue.Clear();

            var topGrid = map.terrainGrid.topGrid;
            var indices = map.cellIndices;
            foreach (var c in rect)
            {
                var idx = indices.CellToIndex(c);
                if (idx < 0 || idx >= topGrid.Length) continue;
                var def = topGrid[idx];
                if (def == null || def.dontRender || def == voidDef || !def.IsWater) continue;
                bfsNearestWater[(c.x - rect.minX) + (c.z - rect.minZ) * rect.Width] = def;
                bfsWaterQueue.Enqueue(c);
            }

            while (bfsWaterQueue.Count > 0)
            {
                var c = bfsWaterQueue.Dequeue();
                var def = bfsNearestWater[(c.x - rect.minX) + (c.z - rect.minZ) * rect.Width];
                if (def == null) continue;
                for (var dz = -1; dz <= 1; dz++)
                for (var dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dz == 0) continue;
                    var n = new IntVec3(c.x + dx, 0, c.z + dz);
                    if (!rect.Contains(n)) continue;
                    var k = (n.x - rect.minX) + (n.z - rect.minZ) * rect.Width;
                    if (bfsNearestWater[k] != null) continue;
                    bfsNearestWater[k] = def;
                    bfsWaterQueue.Enqueue(n);
                }
            }

            bfsWaterValid = true;
        }

        private static TerrainDef NearestTerrainFor(IntVec3 cell)
        {
            if (!bfsValid || !bfsRect.Contains(cell)) return null;
            return bfsNearest[(cell.x - bfsRect.minX) + (cell.z - bfsRect.minZ) * bfsRect.Width];
        }

        private static TerrainDef NearestWaterFor(IntVec3 cell)
        {
            if (!bfsWaterValid || !bfsRect.Contains(cell)) return null;
            return bfsNearestWater[(cell.x - bfsRect.minX) + (cell.z - bfsRect.minZ) * bfsRect.Width];
        }

        /// <summary>以 5×5 窗口判定这一格属于海还是陆：水格数 ≥ 陆格数就算海。</summary>
        private static bool LooksLikeSea(IntVec3 cell)
        {
            if (!bfsValid || !bfsRect.Contains(cell)) return false;
            var water = 0;
            var land = 0;
            for (var dz = -2; dz <= 2; dz++)
            for (var dx = -2; dx <= 2; dx++)
            {
                var n = new IntVec3(cell.x + dx, 0, cell.z + dz);
                if (!bfsRect.Contains(n)) continue;
                var def = bfsNearest[(n.x - bfsRect.minX) + (n.z - bfsRect.minZ) * bfsRect.Width];
                if (def == null) continue;
                if (def.IsWater) water++;
                else land++;
            }

            return water > 0 && water >= land;
        }

        /// <summary>
        /// 这个 void 格垫什么：邻图实体 → 邻图水面 → BFS 最近真实地形（水就水、陆就陆）→ 不垫。
        /// </summary>
        /// <summary>是否有"会被绘制"的邻图在这一格画出东西（非休眠、非生成中、地形不是 void）。</summary>
        private static bool AnyAwakeNeighbourCovers(IntVec3 cell)
        {
            // dev A/B：%TEMP%\rex-bake-skip-off 存在时退回旧行为（照烘不误），用来做同机位对照。
            if (skipDisabledForTest) return false;

            for (var i = 0; i < neighbors.Count; i++)
            {
                var neighbor = neighbors[i];
                var map = neighbor.map;
                if (map == null || map.Disposed) continue;
                if (SeamlessDormancyManager.IsDormant(map)) continue;
                if (IncrementalMapGenerator.IsGenerating(map)) continue;

                var offset = neighborOffsets[i];
                var local = new IntVec3(cell.x - offset.x, 0, cell.z - offset.z);
                if (!local.InBounds(map)) continue;
                TerrainDef def;
                try { def = map.terrainGrid.TerrainAt(local); }
                catch { continue; }
                if (def == null || def.dontRender || def == voidDef) continue;
                return true;
            }

            return false;
        }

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
                var offset = neighborOffsets[i];
                var local = new IntVec3(cell.x - offset.x, 0, cell.z - offset.z);
                if (!local.InBounds(neighborMap)) continue;
                var def = neighborMap.terrainGrid.TerrainAt(local);
                if (def == null || def.dontRender || def == voidDef) continue;
                if (def.IsWater) { waterCover ??= def; continue; }
                solidCover ??= def;
            }

            // 2026-12-05（用户实机复验）：邻图**会被绘制**时，这一格本来就有邻图自己的地形/水面/浪，
            // 本图再垫一层"邻图的陆地"只会变成沿六边形边的一排方块 tile，还会压住邻图的浪。
            // 只有邻图休眠/正在生成（不会画）时才需要垫底兜底，否则就会回到黑缝。
            if (AnyAwakeNeighbourCovers(cell))
            {
                skippedCoveredCells++;
                return false;
            }

            // 2026-12-13（bug108/109）：**只有邻图真的给出了地形才垫底**。
            // 之前这里在邻图采样全空（邻图那一圈还是 void / 尚未生成）时会退到
            // `NearestWaterFor(cell)`（BFS 找最近的水）与 `NearestTerrainFor(cell)`（BFS 找最近的地形，
            // 常常是一块岩石）——于是本图六边形外那一圈卷积带被整段写成"水"和"岩块"，
            // 表现为读档/邻图加载后突然出现的**矩形深海**与**海里突兀的岩石**（用户 bug108 右上/左下、bug109）。
            // 这块区域本来由邻图自己绘制覆盖；邻图没给地形就不该由本图猜。
            if (waterCover == null && solidCover == null)
            {
                return false;
            }

            if (LooksLikeSea(cell))
            {
                // 只允许用**邻图真实给出的水**，不再用 BFS 最近水（那会在纯陆/纯 void 段里凭空造海）。
                if (waterCover != null)
                {
                    backdrop = waterCover;
                    return true;
                }
            }

            if (solidCover != null) { backdrop = solidCover; return true; }
            if (waterCover != null) { backdrop = waterCover; return true; }
            // 邻图没有地形可给：不垫底（保持 void），由邻图自己的绘制覆盖。
            return false;
        }

    }
}
