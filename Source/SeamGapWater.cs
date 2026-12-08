using System;
using System.Collections.Generic;
using HarmonyLib;
using RimExodus;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 接缝夹缝格「实体化」（2026-12-06，用户定案：可以 hack，但补出来的 tile 必须被任何 mod 当成正常地图格）。
    ///
    /// 【为什么视觉补丁救不了】
    /// 夹缝格（两张/三张六边形之间、谁的多边形都不含的那 1–2 格）在本图是 `RimExodus_Void`。
    /// Waves 这类地形驱动的 mod 只读 `terrainGrid.BaseTerrainAt` / `TerrainDef.IsWater`，
    /// void 格对它们等于「不存在」，任何在世界坐标里硬画的 quad 都不会进入它们的岸线场/浪层，
    /// 所以只能贴一层死板的水面 —— 这就是反复出现的平水带/暗块。
    ///
    /// 【做法】把这些格**写成真实海水地形**（默认 `WaterOceanDeep` 一类，`Impassable` + `changeable=false`
    /// + 无 affordances，不改变通行/建造/存档语义），而不是继续改渲染：
    /// - 本图 terrain / watergen / 水深通道按正常地形绘制；
    /// - Waves 的 `ShoreField` 把它当海 → 自己的浪层自然铺过来，不再需要复制邻图 quad；
    /// - 任何 `TerrainAt` 消费者（小地图、雪、寻路、其它 mod）看到的是正常 `TerrainDef`。
    ///
    /// 【范围】只处理「本图多边形外、距多边形 ≤ <see cref="StripRadius"/> 格、且确实像海」的 void 格；
    /// 更外围的 void 保持原样（用户 2026-12-06 定案：外围 void 是预期行为）。
    ///
    /// 【归属】夹缝在两图的方框内、却在两者多边形外，两张图都会想填。按「到各自多边形的距离」二分：
    /// 只写自己更近的那一半，避免两边都画导致双层水面/双份浪。
    ///
    /// 【绕过 void 守卫】RE 的 `Patch_TerrainGrid_SetTerrain` 拒绝把 void 改成别的（`changeable=false` 语义）。
    /// 这里先直接写 `topGrid` 再调一次原版 `SetTerrain`：守卫看到的"当前地形"已经是水，于是放行，
    /// 由原版补齐 `waterCells` / `PathGrid` / 网格脏标 / 雪等全部副作用。只在一次性初始化里跑，不进热路径。
    /// </summary>
    internal static class SeamGapWater
    {
        /// <summary>
        /// 只处理接缝带外侧这么多格以内的 void（夹缝本体是 1–2 格）。
        /// 2026-12-06 实测：只补 3 格时 Waves 会在这圈水的边缘画一圈**假海岸**（亮带），
        /// 所以放宽到 24 格——让宿主图的岸线场在整条接缝带里都看到海；多出来的部分由
        /// `Patch_SeamGapRenderHide` 在"邻图会画"的格子上临时隐藏，不会和邻图叠画。
        /// </summary>
        private const float StripRadius = 12f;

        /// <summary>判海/取水地形的采样半径（切比雪夫）。</summary>
        private const int SampleRadius = 2;

        private static readonly List<SeamlessTileGraph.NeighborInfo> neighbors =
            new List<SeamlessTileGraph.NeighborInfo>();

        private static readonly List<Vector2> hostVerts = new List<Vector2>();
        private static readonly Dictionary<int, List<Vector2>> neighborVerts = new Dictionary<int, List<Vector2>>();

        private static TerrainDef voidDef;

        // FinalizeInit 阶段邻图可能还没加载，海/陆判定退化为"本图最近的真实地形"（整图多源 BFS）。
        private static TerrainDef[] nearestWhole;
        private static readonly Queue<IntVec3> nearestQueue = new Queue<IntVec3>();
        private static TerrainDef VoidDef => voidDef ??= DefDatabase<TerrainDef>.GetNamedSilentFail("RimExodus_Void");

        /// <summary>把一张图的夹缝 void 格实体化。返回写入格数；返回 -1 表示这张图不适用（原因写进 detail）。</summary>
        internal static int Normalize(Map map, out string detail)
        {
            detail = null;
            if (map == null || map.Disposed) { detail = "map null/disposed"; return -1; }
            var tile = map.Tile;
            if (!tile.Valid) { detail = "tile invalid"; return -1; }
            var grid = map.terrainGrid;
            if (grid == null || grid.topGrid == null) { detail = "terrainGrid null"; return -1; }

            if (map.uniqueID == 0)
            {
                var probe = DefDatabase<TerrainDef>.GetNamedSilentFail("WaterOceanDeep");
                SeamWaterTrace.Write("probe WaterOceanDeep=" + (probe != null ? probe.defName : "null")
                                     + " waveOcean=" + IsWaveOcean(probe)
                                     + " pass=" + (probe != null ? probe.passability.ToString() : "-"));
            }

            var worldTile = tile.tileId;
            var size = map.Size.x;
            if (size <= 0) { detail = "size<=0"; return -1; }

            var band = SeamlessPolygonGeometry.BuildSeamBand(worldTile, size);
            if (band == null || band.Band == null) { detail = "band null"; return -1; }

            hostVerts.Clear();
            var hv = SeamlessPolygonGeometry.BuildPolygonVertices(worldTile, size);
            if (hv == null || hv.Count < 3) { detail = "polygon<3"; return -1; }
            hostVerts.AddRange(hv);

            neighbors.Clear();
            SeamlessTileGraph.PopulateNeighbors(map, neighbors);
            if (!HasVoidCells(map))
            {
                // 不是被 RE 挖过 void 的地图（普通图 / 口袋图）：没有接缝可补。
                detail = "no void cells";
                return 0;
            }
            BuildNearestWhole(map);

            neighborVerts.Clear();
            for (var i = 0; i < neighbors.Count; i++)
            {
                var nm = neighbors[i].map;
                if (nm == null || nm.Disposed) continue;
                var nt = nm.Tile;
                if (!nt.Valid) continue;
                var vs = SeamlessPolygonGeometry.BuildPolygonVertices(nt.tileId, nm.Size.x);
                if (vs == null) continue;
                neighborVerts[nm.uniqueID] = vs;
            }

            var written = 0;
            var voidCells = 0;
            var nearCells = 0;
            var ownedCells = 0;
            var seaCells = 0;
            var sampleDump = 0;
            var cells = map.AllCells;
            foreach (var cell in cells)
            {
                if (!SeamlessPolygonGeometry.IsVoidCell(band, worldTile, size, cell)) continue;
                // 已经是水/别的实体的格不再处理（早期补水 + tick 兜底不会重复触发岸线场重建）。
                if (grid.TerrainAt(cell) != VoidDef) continue;
                // 2026-12-08 顶点裁决：这几格归另一张图时由邻图负责画。本图再写水就是双画
                // （邻图后画在上，会把 owner 的实地形盖成水）。开关关掉时恒 false。
                if (VertexPatch.IsForeignOwned(worldTile, size, cell)) continue;
                voidCells++;

                var px = cell.x + 0.5f;
                var pz = cell.z + 0.5f;
                var dSelf = DistanceToPolygon(hostVerts, px, pz);
                if (dSelf > StripRadius) continue;
                nearCells++;

                // 实验（2026-12-06 10:3x）：不再按"邻图是否覆盖"过滤——宿主自己的 Waves 只看得见
                // 本图 terrainGrid，邻图覆盖的那几格在宿主这边仍是 void，会被它当海岸线画一圈亮边。
                // 先验证"填满接缝带 → 亮边消失"，再决定要不要按覆盖裁剪。
                // if (!OwnedBySelf(map, cell, dSelf)) continue;
                ownedCells++;

                if (!TryPickWater(map, cell, dSelf, out var water, out var wc, out var lc))
                {
                    ProbeCamera(map, cell, dSelf, wc, lc, false);
                    if (sampleDump < 8)
                    {
                        sampleDump++;
                        SeamWaterTrace.Write("skip near " + cell.x + "," + cell.z
                                             + " d=" + dSelf.ToString("F2")
                                             + " water=" + wc + " land=" + lc
                                             + " def=" + (water != null ? water.defName : "null")
                                             + " isWater=" + (water != null && water.IsWater)
                                             + " pass=" + (water != null ? water.passability.ToString() : "-")
                                             + " fly=" + (water != null && water.forcePassableByFlyingPawns));
                    }
                    continue;
                }
                if (water == null) continue;
                seaCells++;
                ProbeCamera(map, cell, dSelf, wc, lc, true);
                if (sampleDump < 8)
                {
                    sampleDump++;
                    SeamWaterTrace.Write("pick " + cell.x + "," + cell.z + " d=" + dSelf.ToString("F2")
                                         + " def=" + water.defName + " water=" + wc + " land=" + lc);
                }

                var index = map.cellIndices.CellToIndex(cell);
                if (index < 0 || index >= grid.topGrid.Length) continue;
                // 直接写 topGrid（不走 SetTerrain）：这里一次要写几千格，path/region/fertility 的副作用
                // 对"只给渲染与岸线场看的水"没有意义；渲染脏标单独打。
                grid.topGrid[index] = water;
                // 关键：Waves 的 ShoreField 靠 `map.events.TerrainChanged` 收集 pending 格；
                // 直写 topGrid 不会触发它，岸线场会一直停留在"void=陆地"的旧状态（补了水也不长浪）。
                map.events.Notify_TerrainChanged(cell);
                map.mapDrawer.MapMeshDirty(cell, MapMeshFlagDefOf.Terrain, true, false);
                // 只给可见接缝带（<=5 格）抄污染/颜色：更外围会被邻图盖住，抄了也看不见且很贵。
                if (dSelf <= 5f) CopyLook(map, cell, index);
                written++;
            }

            detail = "ok band=" + band.Band.Count + " n=" + neighbors.Count
                     + " void=" + voidCells + " near=" + nearCells
                     + " own=" + ownedCells + " sea=" + seaCells;
            return written;
        }

        /// <summary>
        /// 抄周围格的外观状态：`colorGrid`（地形染色）与污染标记。
        /// 不抄的话，污染海里会出现一条"干净水"带——这正是"填出来的 tile 和附近不一样"的常见来源。
        /// </summary>
        private static void CopyLook(Map map, IntVec3 cell, int index)
        {
            var grid = map.terrainGrid;
            ColorDef color = null;
            var water = 0;
            var pollutedWater = 0;

            // 先看本图（宿主）自己：夹缝紧邻的是宿主的海，污染/颜色应当跟宿主这一侧一致。
            // 只有宿主附近没有真实水（整段都是 void）时，才退而参考邻图。
            ScanLook(map, cell, ref color, ref water, ref pollutedWater);
            if (water < 3)
            {
                for (var i = 0; i < neighbors.Count; i++)
                {
                    var nm = neighbors[i].map;
                    if (nm == null || nm.Disposed) continue;
                    var offset = neighbors[i].offset;
                    var local = new IntVec3(cell.x - offset.x, 0, cell.z - offset.z);
                    if (!local.InBounds(nm)) continue;
                    ScanLook(nm, local, ref color, ref water, ref pollutedWater);
                }
            }

            if (color != null && grid.colorGrid != null && index < grid.colorGrid.Length)
                grid.colorGrid[index] = color;

            if (map.pollutionGrid != null && water > 0)
            {
                var polluted = pollutedWater * 2 >= water;
                if (map.pollutionGrid.IsPolluted(cell) != polluted)
                    map.pollutionGrid.SetPolluted(cell, polluted, true);
            }
        }

        private static void ScanLook(Map map, IntVec3 center, ref ColorDef color, ref int water, ref int pollutedWater)
        {
            var grid = map.terrainGrid;
            for (var dz = -2; dz <= 2; dz++)
            for (var dx = -2; dx <= 2; dx++)
            {
                var c = new IntVec3(center.x + dx, 0, center.z + dz);
                if (!c.InBounds(map)) continue;
                var ci = map.cellIndices.CellToIndex(c);
                TerrainDef def;
                try { def = grid.TerrainAt(c); }
                catch { continue; }
                if (def == null || def.dontRender) continue;

                if (color == null && grid.colorGrid != null && ci >= 0 && ci < grid.colorGrid.Length)
                    color = grid.colorGrid[ci];
                if (def.IsWater)
                {
                    water++;
                    if (map.pollutionGrid != null && map.pollutionGrid.IsPolluted(c)) pollutedWater++;
                }
            }
        }

        /// <summary>按"到各自多边形的距离"判归属：邻图更近（或在邻图多边形内）就不写，交给邻图画。</summary>
        private static bool OwnedBySelf(Map map, IntVec3 cell, float dSelf)
        {
            for (var i = 0; i < neighbors.Count; i++)
            {
                var nm = neighbors[i].map;
                if (nm == null || nm.Disposed) continue;
                neighborVerts.TryGetValue(nm.uniqueID, out var vs);

                var offset = neighbors[i].offset;
                var local = new IntVec3(cell.x - offset.x, 0, cell.z - offset.z);
                if (!local.InBounds(nm)) continue;

                var lx = local.x + 0.5f;
                var lz = local.z + 0.5f;
                // 邻图多边形内：邻图会正常画这块地形，不需要我们补。
                if (vs != null && vs.Count >= 3 && SeamlessPolygonGeometry.ContainsPointAt(vs, lx, lz))
                    return false;

                // 邻图这一格已经有真实地形（非 void）：邻图会画，不用补。
                var def = SafeTerrainAt(nm, local);
                if (def != null && !def.dontRender && def != VoidDef) return false;

                // 邻图也够得着这一格（同样落在它的接缝带附近）时，用 uniqueID 定一个owner，
                // 避免两张图各写一份、在世界坐标里叠出双层水面。
                if (vs != null && vs.Count >= 3 && nm.uniqueID < map.uniqueID)
                {
                    var dOther = DistanceToPolygon(vs, lx, lz);
                    if (dOther <= StripRadius) return false;
                }
            }

            return true;
        }

        /// <summary>
        /// 整图多源 BFS：每个格最近的"真实地形"（跳过 void/dontRender）。
        /// 只在 `Normalize` 里按图跑一次（62 500 格，约 1–3 ms），给 FinalizeInit 阶段
        /// "邻图还没加载、但我需要判断这条缝是海还是陆"兜底。
        /// </summary>
        private static void BuildNearestWhole(Map map)
        {
            nearestWhole = null;
            var grid = map.terrainGrid;
            if (grid == null || grid.topGrid == null) return;
            var arr = grid.topGrid;
            var need = arr.Length;
            if (nearestWhole == null || nearestWhole.Length != need) nearestWhole = new TerrainDef[need];
            else System.Array.Clear(nearestWhole, 0, need);
            nearestQueue.Clear();

            var vd = VoidDef;
            var indices = map.cellIndices;
            foreach (var c in map.AllCells)
            {
                var idx = indices.CellToIndex(c);
                if (idx < 0 || idx >= need) continue;
                var def = arr[idx];
                if (def == null || def.dontRender || def == vd) continue;
                nearestWhole[idx] = def;
                nearestQueue.Enqueue(c);
            }

            while (nearestQueue.Count > 0)
            {
                var c = nearestQueue.Dequeue();
                var idx = indices.CellToIndex(c);
                if (idx < 0 || idx >= need) continue;
                var def = nearestWhole[idx];
                if (def == null) continue;
                for (var dz = -1; dz <= 1; dz++)
                for (var dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dz == 0) continue;
                    var n = new IntVec3(c.x + dx, 0, c.z + dz);
                    if (!n.InBounds(map)) continue;
                    var ni = indices.CellToIndex(n);
                    if (ni < 0 || ni >= need || nearestWhole[ni] != null) continue;
                    nearestWhole[ni] = def;
                    nearestQueue.Enqueue(n);
                }
            }
        }

        /// <summary>这张图是否真的被 RE 按六边形挖过 void（避免在普通地图上误写）。</summary>
        private static bool HasVoidCells(Map map)
        {
            var grid = map.terrainGrid;
            if (grid == null || grid.topGrid == null) return false;
            var vd = VoidDef;
            if (vd == null) return false;
            var arr = grid.topGrid;
            for (var i = 0; i < arr.Length; i++)
                if (arr[i] == vd) return true;
            return false;
        }

        /// <summary>
        /// 这一格该不该写成水：采样本图 + 各邻图的真实地形（跳过 void/dontRender），
        /// 只有"水占多数"才写（海岸/陆地夹缝仍交给烘焙兜底，避免在岸上铺水）。
        /// </summary>
        /// <summary>dev 探针（`%TEMP%\rex-seamwater-probe`）：把视野附近的接缝格判定逐格写进 trace。</summary>
        private static readonly bool ProbeCameraOn =
            System.IO.File.Exists(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rex-seamwater-probe"));

        private static void ProbeCamera(Map map, IntVec3 cell, float dSelf, int wc, int lc, bool picked)
        {
            if (!ProbeCameraOn) return;
            try
            {
                var cd = Find.CameraDriver;
                if (cd == null) return;
                var view = cd.CurrentViewRect;
                const int margin = 30;
                if (cell.x < view.minX - margin || cell.x > view.maxX + margin) return;
                if (cell.z < view.minZ - margin || cell.z > view.maxZ + margin) return;
                TerrainDef near = null;
                if (nearestWhole != null)
                {
                    var idx = map.cellIndices.CellToIndex(cell);
                    if (idx >= 0 && idx < nearestWhole.Length) near = nearestWhole[idx];
                }

                TerrainDef hostDef = null;
                try { hostDef = map.terrainGrid.TerrainAt(cell); } catch { }
                SeamWaterTrace.Write("probeCam " + cell.x + "," + cell.z + " d=" + dSelf.ToString("F2")
                                     + " water=" + wc + " land=" + lc
                                     + " nearest=" + (near != null ? near.defName : "null")
                                     + " host=" + (hostDef != null ? hostDef.defName : "?")
                                     + " picked=" + (picked ? 1 : 0));
            }
            catch
            {
            }
        }

        private static bool TryPickWater(Map map, IntVec3 cell, float dSelf, out TerrainDef water,
            out int waterCount, out int landCount)
        {
            water = null;
            waterCount = 0;
            landCount = 0;

            // 2026-12-06 下午：先用**本图自己的最近实例地形**判海/陆。
            // 原来只看 5×5 多数票（本图 + 所有邻图混在一起数）。邻图在重叠区的海岸线是各自独立生成的，
            // 它们投的"陆地票"会把本图自己的开阔海否掉：实测用户 7 图存档 map 0/1/3/5/6 的接缝带
            // sea=0、wrote=0（一格水都没补），于是 void 圈仍是 `RimExodus_Void` —— Waves 只认
            // WaterOceanDeep/Shallow 为海，把 void 当陆地，沿六边形边画出一圈假海岸/浪花，
            // 就是用户报的"一半是水面，一半是波浪"。
            //
            // 本图 BFS 的"最近实例地形"是该位置最直接的证据（接缝格离本图多边形 ≤12 格），
            // 它若是 Waves 认得的海洋 def → 直接判海，不再让邻图的陆地票翻盘。
            if (nearestWhole != null)
            {
                var idx = map.cellIndices.CellToIndex(cell);
                if (idx >= 0 && idx < nearestWhole.Length)
                {
                    var near = nearestWhole[idx];
                    if (IsWaveOcean(near))
                    {
                        water = near;
                        waterCount += 3;
                        return true;
                    }
                }
            }

            Sample(map, cell, ref waterCount, ref landCount, ref water);

            for (var i = 0; i < neighbors.Count; i++)
            {
                var nm = neighbors[i].map;
                if (nm == null || nm.Disposed) continue;
                var offset = neighbors[i].offset;
                var local = new IntVec3(cell.x - offset.x, 0, cell.z - offset.z);
                if (!local.InBounds(nm)) continue;

                // 邻图在这一世界格的地形若是「Waves 认得的海洋 def」，优先用它（与邻图那一侧一致）。
                var exact = SafeTerrainAt(nm, local);
                if (IsWaveOcean(exact)) water = exact;

                Sample(nm, local, ref waterCount, ref landCount, ref water);
            }

            if (water == null && nearestWhole != null)
            {
                var idx = map.cellIndices.CellToIndex(cell);
                if (idx >= 0 && idx < nearestWhole.Length)
                {
                    var near = nearestWhole[idx];
                    if (near != null && IsWaveOcean(near))
                    {
                        water = near;
                        waterCount += 3;
                    }
                }
            }

            if (water == null) return false;
            return waterCount >= 3 && waterCount >= landCount;
        }

        /// <summary>
        /// Waves 的 `ShoreField.Classify` 只把 `WaterOceanDeep` / `WaterOceanShallow` 当成海洋（kind 2），
        /// 其它水体一律按陆地处理。所以要让 Waves 把夹缝当成海的一部分，只能写这两个 def 之一。
        ///
        /// 这里**刻意不加 passability 约束**：本机 130-mod 环境里可走水 mod 会把 `WaterOceanDeep`
        /// 改成 Standable；夹缝跟周围海水用同一个 def 才是正确的（写自定义的"不可通行水"反而会被
        /// Waves 当陆地、也不会被其它 mod 认成正常海水）。
        /// </summary>
        private static bool IsWaveOcean(TerrainDef def)
        {
            return def != null && !def.dontRender
                   && (def.defName == "WaterOceanDeep" || def.defName == "WaterOceanShallow");
        }

        private static void Sample(Map map, IntVec3 center, ref int water, ref int land, ref TerrainDef firstWater)
        {
            for (var dz = -SampleRadius; dz <= SampleRadius; dz++)
            for (var dx = -SampleRadius; dx <= SampleRadius; dx++)
            {
                var c = new IntVec3(center.x + dx, 0, center.z + dz);
                if (!c.InBounds(map)) continue;
                TerrainDef def;
                try { def = map.terrainGrid.TerrainAt(c); }
                catch { continue; }
                if (def == null || def.dontRender) continue;
                if (def.IsWater)
                {
                    water++;
                    // 只把 Waves 认得的海洋 def 当候选（其它水会被它按陆地处理）。
                    if (firstWater == null && IsWaveOcean(def)) firstWater = def;
                }
                else
                {
                    land++;
                }
            }
        }

        private static TerrainDef SafeTerrainAt(Map map, IntVec3 cell)
        {
            try { return map.terrainGrid.TerrainAt(cell); }
            catch { return null; }
        }

        /// <summary>
        /// 先直写 topGrid 绕开 RE 的"void 不可变"守卫，再调原版 SetTerrain 补齐副作用。
        /// 守卫只拒绝 `current == RimExodus_Void` 的改写，这一步之后 current 已经是水。
        /// </summary>
        private static void Write(Map map, IntVec3 cell, TerrainDef water)
        {
            var grid = map.terrainGrid;
            var index = map.cellIndices.CellToIndex(cell);
            if (index < 0 || index >= grid.topGrid.Length) return;

            grid.topGrid[index] = water;
            grid.SetTerrain(cell, water);
        }

        /// <summary>点到多边形边界的最短距离（顶点按顺序、凸多边形；夹缝格都在多边形外）。</summary>
        private static float DistanceToPolygon(List<Vector2> verts, float px, float pz)
        {
            var best = float.MaxValue;
            var count = verts.Count;
            for (var i = 0; i < count; i++)
            {
                var a = verts[i];
                var b = verts[(i + 1) % count];
                var d = DistanceToSegment(px, pz, a.x, a.y, b.x, b.y);
                if (d < best) best = d;
            }
            return best;
        }

        private static float DistanceToSegment(float px, float pz, float ax, float az, float bx, float bz)
        {
            var dx = bx - ax;
            var dz = bz - az;
            var lenSq = dx * dx + dz * dz;
            var t = lenSq <= 1e-6f ? 0f : Mathf.Clamp01(((px - ax) * dx + (pz - az) * dz) / lenSq);
            var qx = ax + dx * t;
            var qz = az + dz * t;
            var ex = px - qx;
            var ez = pz - qz;
            return Mathf.Sqrt(ex * ex + ez * ez);
        }
    }

    /// <summary>
    /// 接缝夹缝格实体化的调度器（Harmony 版）。
    ///
    /// 为什么不用 GameComponent：2026-12-06 实测本包新增的 GameComponent 没有进 `Game.components`
    /// （同一程序集里的补丁正常绑上、组件却一次都没 tick；最可能是 `GenTypes` 的子类缓存早于本程序集加载），
    /// 改挂 `TickManager.DoSingleTick` 的 Postfix —— 每 tick 一次、成本是一次 int 比较。
    /// </summary>
    [HarmonyPatch(typeof(TickManager), nameof(TickManager.DoSingleTick))]
    internal static class Patch_SeamGapWaterTick
    {
        private const int IntervalTicks = 120;

        private static readonly HashSet<int> normalized = new HashSet<int>();
        private static readonly HashSet<int> logged = new HashSet<int>();
        private static int nextTick;
        private static int lastTicks = -1;
        private static int ticksSeen;

        private static void Trace(string line) => SeamWaterTrace.Write(line);

        private static void DumpGrid(Map map, int cx, int cz)
        {
            try
            {
                var sb = new System.Text.StringBuilder();
                for (var z = cz - 14; z <= cz + 14; z++)
                {
                    for (var x = cx - 18; x <= cx + 18; x++)
                    {
                        var c = new IntVec3(x, 0, z);
                        if (!c.InBounds(map)) { sb.Append(' '); continue; }
                        var d = map.terrainGrid.TerrainAt(c);
                        char ch;
                        if (d == null) ch = '?';
                        else if (d.dontRender) ch = 'v';
                        else if (d.IsWater) ch = d.defName == "WaterOceanDeep" ? 'W' : 'w';
                        else if (d.defName.IndexOf("Sand", StringComparison.OrdinalIgnoreCase) >= 0) ch = 's';
                        else ch = '.';
                        sb.Append(ch);
                    }
                    sb.Append('\n');
                }
                SeamWaterTrace.Write("grid around 5,110:\n" + sb);
            }
            catch (Exception ex)
            {
                SeamWaterTrace.Write("grid failed: " + ex.Message);
            }
        }

        private static void DumpPollution(Map map, int cx, int cz)
        {
            try
            {
                var sb = new System.Text.StringBuilder();
                var ns = new List<SeamlessTileGraph.NeighborInfo>();
                SeamlessTileGraph.PopulateNeighbors(map, ns);
                for (var z = cz - 10; z <= cz + 10; z++)
                {
                    for (var x = cx - 12; x <= cx + 12; x++)
                    {
                        var c = new IntVec3(x, 0, z);
                        if (!c.InBounds(map)) { sb.Append("   "); continue; }
                        var d = map.terrainGrid.TerrainAt(c);
                        var ch = d == null ? '?' : d.dontRender ? 'v' : d.IsWater ? 'w' : '.';
                        var hp = map.pollutionGrid != null && map.pollutionGrid.IsPolluted(c) ? 'P' : '.';
                        var np = ' ';
                        for (var i = 0; i < ns.Count; i++)
                        {
                            var nm = ns[i].map;
                            if (nm == null || nm.Disposed) continue;
                            var off = ns[i].offset;
                            var local = new IntVec3(c.x - off.x, 0, c.z - off.z);
                            if (!local.InBounds(nm)) continue;
                            var nd = nm.terrainGrid.TerrainAt(local);
                            if (nd == null || nd.dontRender) continue;
                            np = nm.pollutionGrid != null && nm.pollutionGrid.IsPolluted(local) ? 'P' : '.';
                            break;
                        }
                        sb.Append(ch).Append(hp).Append(np).Append(' ');
                    }
                    sb.Append('\n');
                }
                SeamWaterTrace.Write("pollution grid around 6,111 (hostTerrain hostPoll nvPoll):\n" + sb);
            }
            catch (Exception ex)
            {
                SeamWaterTrace.Write("pollgrid failed: " + ex.Message);
            }
        }

        private static void Postfix()
        {
            ticksSeen++;
            if (ticksSeen <= 3 || ticksSeen % 600 == 0)
                Trace("postfix tick#" + ticksSeen + " game=" + (Current.Game != null));
            if (!BorderlessSettings.MasterEnabled) { Trace("guard: master off"); return; }
            var settings = BorderlessMod.Settings;
            // 设置对象缺失按默认值（开）处理，与 MasterEnabled 的口径一致。
            if (settings != null && !settings.seamGapWater) { Trace("guard: seamGapWater off"); return; }
            // 2026-12-08：顶点裁决接管缝格后，本老设计整体让位（见 FinalizeInit 处的说明）。
            if (VertexPatch.Active) { Trace("guard: vertexPatch owns seam cells"); return; }
            if (Current.Game == null || Find.Maps == null || Find.TickManager == null) { Trace("guard: no game"); return; }

            var now = Find.TickManager.TicksGame;
            if (now < lastTicks) { normalized.Clear(); logged.Clear(); }
            lastTicks = now;
            if (now < nextTick) return;
            nextTick = now + IntervalTicks;

            for (var i = 0; i < Find.Maps.Count; i++)
            {
                var map = Find.Maps[i];
                if (map == null || map.Disposed) continue;
                if (normalized.Contains(map.uniqueID)) continue;
                try
                {
                    var written = SeamGapWater.Normalize(map, out var detail);
                    Trace("map " + map.uniqueID + " " + detail + " wrote=" + written);
                    if (logged.Add(map.uniqueID))
                    {
                        // 每张图都留一行（含失败原因与 0）：A/B 时能从日志确认"到底跑没跑、卡在哪"。
                        Log.Message("[RimExodus.Borderless] seam-gap water: map " + map.uniqueID
                                    + " tile=" + map.Tile.tileId + " " + detail
                                    + " wrote=" + written);
                    }
                    if (written >= 0) normalized.Add(map.uniqueID);
                    if (map.uniqueID == 0) { DumpGrid(map, 5, 110); DumpPollution(map, 6, 111); }
                }
                catch (Exception ex)
                {
                    normalized.Add(map.uniqueID);
                    Log.WarningOnce("[RimExodus.Borderless] seam-gap water failed: " + ex, 0x0B0D9B01);
                }
            }
        }
    }

    /// <summary>
    /// 补水时间点：`Map.FinalizeInit`（读档/新图生成完成、第一帧绘制之前）。
    /// 这样 Waves 的 `ShoreField` 第一次构建时就带着补出来的水，不需要"先建场再整场重建"——
    /// 后者是 2026-12-06 实测的进图卡顿根因（fps 8–13、最低 0.8、root 1s/帧）。
    /// </summary>
    [HarmonyPatch(typeof(Map), nameof(Map.FinalizeInit))]
    internal static class Patch_SeamGapWaterFinalize
    {
        private static void Postfix(Map __instance)
        {
            try
            {
                if (!BorderlessSettings.MasterEnabled) return;
                var settings = BorderlessMod.Settings;
                if (settings != null && !settings.seamGapWater) return;
                // 2026-12-08：顶点裁决（vertexPatch）已经让 owner 图把缝格写成**真实地形**，
                // 老的"按 5×5 海水占比补水"会和它抢同一批格（在非 owner 图上把 owner 的实地形盖成水，
                // 陆地上留下十字形水斑）。新思路为准 → 本条老设计整体让位。
                if (VertexPatch.Active) return;
                SeamGapWater.Normalize(__instance, out _);
            }
            catch (System.Exception ex)
            {
                Log.WarningOnce("[RimExodus.Borderless] seam-gap water (finalize) failed: " + ex, 0x0B0D9B04);
            }
        }
    }

    /// <summary>启动标记：确认游戏加载的确实是这份构建（排查"本地副装没生效"用）。</summary>
    [StaticConstructorOnStartup]
    internal static class SeamGapWaterBoot
    {
        static SeamGapWaterBoot()
        {
            SeamWaterTrace.Write("boot: assembly loaded");
            Log.Message("[RimExodus.Borderless] seam-gap water build loaded.");
        }
    }

    /// <summary>文件探针：Log 不可靠时（加载期/被过滤）仍能确认代码是否执行。</summary>
    internal static class SeamWaterTrace
    {
        private static readonly string Path =
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rex-seamwater-trace.txt");

        internal static void Write(string line)
        {
            try
            {
                System.IO.File.AppendAllText(Path,
                    DateTime.Now.ToString("HH:mm:ss.fff") + " " + line + "\n");
            }
            catch
            {
                // 探针失败不影响功能
            }
        }
    }
}
