using System;
using System.Collections.Generic;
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
        /// <summary>只处理接缝带外侧这么多格以内的 void（夹缝本体是 1–2 格）。</summary>
        private const float StripRadius = 3f;

        /// <summary>判海/取水地形的采样半径（切比雪夫）。</summary>
        private const int SampleRadius = 2;

        private static readonly List<SeamlessTileGraph.NeighborInfo> neighbors =
            new List<SeamlessTileGraph.NeighborInfo>();

        private static readonly List<Vector2> hostVerts = new List<Vector2>();
        private static readonly Dictionary<int, List<Vector2>> neighborVerts = new Dictionary<int, List<Vector2>>();

        private static TerrainDef fallbackWater;

        /// <summary>把一张图的夹缝 void 格实体化。返回写入格数；返回 -1 表示这张图不适用（无地块/无邻图/异常）。</summary>
        internal static int Normalize(Map map)
        {
            if (map == null || map.Disposed) return -1;
            var tile = map.Tile;
            if (!tile.Valid) return -1;
            var grid = map.terrainGrid;
            if (grid == null || grid.topGrid == null) return -1;

            var worldTile = tile.tileId;
            var size = map.Size.x;
            if (size <= 0) return -1;

            var band = SeamlessPolygonGeometry.BuildSeamBand(worldTile, size);
            if (band == null || band.Band == null) return -1;

            hostVerts.Clear();
            var hv = SeamlessPolygonGeometry.BuildPolygonVertices(worldTile, size);
            if (hv == null || hv.Count < 3) return -1;
            hostVerts.AddRange(hv);

            neighbors.Clear();
            SeamlessTileGraph.PopulateNeighbors(map, neighbors);
            if (neighbors.Count == 0) return 0;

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
            var cells = map.AllCells;
            foreach (var cell in cells)
            {
                if (!SeamlessPolygonGeometry.IsVoidCell(band, worldTile, size, cell)) continue;

                var px = cell.x + 0.5f;
                var pz = cell.z + 0.5f;
                var dSelf = DistanceToPolygon(hostVerts, px, pz);
                if (dSelf > StripRadius) continue;

                if (!OwnedBySelf(map, cell, dSelf)) continue;
                if (!TryPickWater(map, cell, dSelf, out var water)) continue;
                if (water == null) continue;

                var index = map.cellIndices.CellToIndex(cell);
                if (index < 0 || index >= grid.topGrid.Length) continue;
                Write(map, cell, water);
                CopyLook(map, cell, index);
                written++;
            }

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
            for (var dz = -2; dz <= 2; dz++)
            for (var dx = -2; dx <= 2; dx++)
            {
                var c = new IntVec3(cell.x + dx, 0, cell.z + dz);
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

            if (color != null && grid.colorGrid != null && index < grid.colorGrid.Length)
                grid.colorGrid[index] = color;

            if (map.pollutionGrid != null && water > 0)
            {
                var polluted = pollutedWater * 2 >= water;
                if (map.pollutionGrid.IsPolluted(cell) != polluted)
                    map.pollutionGrid.SetPolluted(cell, polluted, true);
            }
        }

        /// <summary>按"到各自多边形的距离"判归属：邻图更近（或在邻图多边形内）就不写，交给邻图画。</summary>
        private static bool OwnedBySelf(Map map, IntVec3 cell, float dSelf)
        {
            for (var i = 0; i < neighbors.Count; i++)
            {
                var nm = neighbors[i].map;
                if (nm == null || nm.Disposed) continue;
                if (!neighborVerts.TryGetValue(nm.uniqueID, out var vs) || vs.Count < 3) continue;

                var offset = neighbors[i].offset;
                var local = new IntVec3(cell.x - offset.x, 0, cell.z - offset.z);
                if (!local.InBounds(nm)) continue;

                var lx = local.x + 0.5f;
                var lz = local.z + 0.5f;
                // 邻图多边形内：邻图会正常画这块地形，不需要我们补。
                if (SeamlessPolygonGeometry.ContainsPointAt(vs, lx, lz)) return false;

                var dOther = DistanceToPolygon(vs, lx, lz);
                if (dOther < dSelf - 0.05f) return false;
                // 距离相同（中线上）时用 uniqueID 定序，保证只写一次。
                if (Mathf.Abs(dOther - dSelf) <= 0.05f && nm.uniqueID < map.uniqueID) return false;
            }

            return true;
        }

        /// <summary>
        /// 这一格该不该写成水：采样本图 + 各邻图的真实地形（跳过 void/dontRender），
        /// 只有"水占多数"才写（海岸/陆地夹缝仍交给烘焙兜底，避免在岸上铺水）。
        /// </summary>
        private static bool TryPickWater(Map map, IntVec3 cell, float dSelf, out TerrainDef water)
        {
            water = null;
            var waterCount = 0;
            var landCount = 0;

            Sample(map, cell, ref waterCount, ref landCount, ref water);

            for (var i = 0; i < neighbors.Count; i++)
            {
                var nm = neighbors[i].map;
                if (nm == null || nm.Disposed) continue;
                var offset = neighbors[i].offset;
                var local = new IntVec3(cell.x - offset.x, 0, cell.z - offset.z);
                if (!local.InBounds(nm)) continue;

                // 邻图在这一世界格的地形若是水，优先用它：保证和邻图接下来画的那一侧材质一致。
                var exact = SafeTerrainAt(nm, local);
                if (IsSafeWater(exact)) water = exact;

                Sample(nm, local, ref waterCount, ref landCount, ref water);
            }

            if (water == null)
            {
                fallbackWater ??= SafeWaterByName("WaterOceanDeep") ?? SafeWaterByName("WaterDeep");
                water = fallbackWater;
            }

            if (water == null || !water.IsWater) return false;
            return waterCount >= 3 && waterCount >= landCount;
        }

        /// <summary>
        /// 只能写"深水"：`IsWater` 但可通行/可架桥的水（`WaterShallow` / `WaterOceanShallow` 一类，
        /// 带 Walkable/Bridgeable affordance）会把夹缝格变成可走，等于在六边形边界上开口子。
        /// </summary>
        private static bool IsSafeWater(TerrainDef def)
        {
            return def != null
                   && !def.dontRender
                   && def.IsWater
                   && def.passability == Traversability.Impassable
                   && !def.forcePassableByFlyingPawns;
        }

        private static TerrainDef SafeWaterByName(string defName)
        {
            var def = DefDatabase<TerrainDef>.GetNamedSilentFail(defName);
            return IsSafeWater(def) ? def : null;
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
                    // 只把"深水/不可通行"的水当候选；浅水可走，不能写进夹缝。
                    if (firstWater == null && IsSafeWater(def)) firstWater = def;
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
    /// 接缝夹缝格实体化的调度器：每张图只跑一次（读档/新图后自动重跑；已写过的格不是 void，天然幂等）。
    /// </summary>
    public class BorderlessSeamGapWater : GameComponent
    {
        private const int IntervalTicks = 120;

        private readonly HashSet<int> normalized = new HashSet<int>();
        private int nextTick;
        private int lastTicks = -1;

        public BorderlessSeamGapWater(Game game) { }

        public override void ExposeData()
        {
            // 运行态：读档后从零开始，已写进存档的水格会被 IsVoidCell 过滤掉。
            normalized.Clear();
            nextTick = 0;
            lastTicks = -1;
        }

        public override void GameComponentTick()
        {
            if (!BorderlessSettings.MasterEnabled) return;
            var settings = BorderlessMod.Settings;
            if (settings == null || !settings.seamGapWater) return;
            if (Current.Game == null || Find.Maps == null || Find.TickManager == null) return;

            var now = Find.TickManager.TicksGame;
            if (now < lastTicks) normalized.Clear();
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
                    var written = SeamGapWater.Normalize(map);
                    if (written < 0) continue;
                    normalized.Add(map.uniqueID);
                    // 每张图都留一行（含 0）：A/B 时能从日志确认"到底跑没跑、跑了几格"。
                    Log.Message("[RimExodus.Borderless] seam-gap water: map " + map.uniqueID
                                + " worldTile=" + map.Tile.tileId
                                + " wrote " + written + " cell(s).");
                }
                catch (Exception ex)
                {
                    normalized.Add(map.uniqueID);
                    Log.WarningOnce("[RimExodus.Borderless] seam-gap water failed: " + ex, 0x0B0D9B01);
                }
            }
        }
    }
}
