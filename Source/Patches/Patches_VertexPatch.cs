using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using RimExodus;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 三图交点「顶点裁决」（2026-12-08，Phase 1）。
    ///
    /// 【问题】每张图的多边形都由**自己中心**的切平面投影得到；三个 tile 共享同一个世界顶点，
    /// 但三条边不会精确交于同一点（offset 取整 + 逐 tile 投影残差），顶点附近留下 **1–2 格三角形**，
    /// 格中心同时落在三个多边形外。RE 对"多边形外且不在接缝带"的格铺 `RimExodus_Void`（dontRender），
    /// 于是三张图都不画那一小块 —— 数据层无主，只有渲染层的补画/垫底在遮。
    ///
    /// 【做法】按 tile id 选**唯一 owner**，owner 图把这几格当真实地形：
    ///   1. 每个顶点 j 的三张图 = {本图, 邻居[j-1], 邻居[j]}（RE 口径：边 j ↔ 邻居 j，顶点 j 由边 j-1/j 共享）；
    ///   2. 邻居偏移用中点公式 round(midSource − midTarget)（与 `SeamlessNeighborRegistry.ComputeNeighborOffset`
    ///      同一公式；生成期 392 时邻居表还没登记，不能读表）；
    ///   3. 顶点 Cheb 半径 2 内、格中心同时落在三张多边形外的格 = 顶点缝格；
    ///   4. owner = 三张里 tileId 最小者（三张图各算一次，结果必然一致）。
    ///
    /// 【效果】`IsVoidCell` 对 owner 图的缝格返回 false → 389 不铺 void、不清 roof、不清实体 ——
    /// 这些格**保留自己的生成结果**（自然地形/岩石/屋顶），而不是事后抄一份。旧档不会重跑 389，
    /// 所以旧档继续由补画/垫底兜底；只有之后新生成的图才有数据层修复。
    ///
    /// 【认主】`TryGetOwnerNeighbor`：本图缝格 → false（归本图）；本图坐标下属于邻图的缝格 → 返回该邻图
    /// 与本地坐标（`cell − offset`）。这是"每个缝格唯一 owner"的运行时出口。
    ///
    /// 【明确不做】不往 `band.Band` / `band.TransportRing` 里塞（那两个集合同时被 exit grid、preload、
    /// 传送圈、`SeamGapBake` 消费，塞进去会把顶点缝变成出口格/预加载格）；不改 `ContainsPoint`。
    ///
    /// 【依赖】`SeamlessPolygonGeometry.BuildPolygonVertices(PlanetTile,int)` 是 internal，用一次反射
    /// 取成委托（同 `SeamTerrainDump` 的既有做法）。反射失败 → 整个补丁不生效并打一条 Warning，
    /// 行为退回原版（无回归）。`SeamlessPolygonGeometry` / `SeamBandInfo` 本身是 public。
    ///
    /// 【与 WorldRaster 互斥】raster 用固定 lattice 并关掉了 SeamOverride，二者同开会让本方案的语义失效；
    /// 检测到 `RimExodus.WorldRaster` 激活时本补丁整体让位。
    /// </summary>
    internal static class VertexPatch
    {
        /// <summary>顶点周围搜索半径（切比雪夫格）。缝三角实测 1–2 格，取 2 覆盖取整误差。</summary>
        private const int VertexSearchRadius = 2;

        private delegate List<Vector2> BuildPolygonFn(PlanetTile tile, int mapSize);

        private static BuildPolygonFn buildPolygon;
        private static string reflectionError;

        private static readonly Dictionary<(PlanetTile tile, int mapSize), VertexSet> cache =
            new Dictionary<(PlanetTile, int), VertexSet>();

        private static readonly List<PlanetTile> neighborScratch = new List<PlanetTile>();
        private static readonly List<PlanetTile> neighborScratch2 = new List<PlanetTile>();
        private static TerrainDef voidDef;
        private static bool? worldRasterActive;
        private static int installedLogOnce;

        /// <summary>一张图在其各三图顶点处发现的缝格归谁。几何量，与地图存活无关，进程内永久有效。</summary>
        internal sealed class VertexSet
        {
            /// <summary>本图作为 owner 的缝格（`IsVoidCell` 要让它们不 void）。</summary>
            public readonly HashSet<IntVec3> Owned = new HashSet<IntVec3>();

            /// <summary>本图坐标下归邻图的缝格 → (owner tile, 本图到 owner 的 offset)。</summary>
            public readonly Dictionary<IntVec3, OwnerRef> Foreign = new Dictionary<IntVec3, OwnerRef>();

            // 诊断计数（gap=0 时用来判断是"几何没有缝"还是"根本没算出来"）。
            public int PolygonVertices;
            public int NeighborCount;
            public int OffsetFailures;
            public int CandidateCells;
            public int VertexGaps;
        }

        internal struct OwnerRef
        {
            public PlanetTile tile;
            public IntVec3 offset;
        }

        internal static bool Active
        {
            get
            {
                if (!BorderlessSettings.MasterEnabled) return false;
                var settings = BorderlessMod.Settings;
                if (settings != null && !settings.vertexPatch) return false;
                return !WorldRasterActive;
            }
        }

        /// <summary>WorldRaster 与固定 lattice 互斥；命中一次后缓存（mod 列表只在启动时变）。</summary>
        private static bool WorldRasterActive
        {
            get
            {
                if (worldRasterActive.HasValue) return worldRasterActive.Value;
                var active = false;
                try
                {
                    active = ModLister.GetActiveModWithIdentifier("RimExodus.WorldRaster", true) != null;
                }
                catch
                {
                    // ModLister 极早期不可用：按"未开启"处理，与默认一致。
                }
                worldRasterActive = active;
                if (active)
                {
                    Log.Warning("[RimExodus.Borderless] vertex patch disabled: RimExodus.WorldRaster is active "
                                + "(fixed lattice + no SeamOverride, mutually exclusive).");
                }
                return active;
            }
        }

        // ------------------------------------------------------------------
        // 安装
        // ------------------------------------------------------------------

        internal static void Install(Harmony harmony)
        {
            EnsureReflection();
            if (buildPolygon == null)
            {
                Log.Warning("[RimExodus.Borderless] vertex patch not installed: " + reflectionError);
                WriteInstallMarker("vertex patch: reflection failed (" + reflectionError + ")");
                return;
            }

            var bound = 0;
            try
            {
                var isVoid = AccessTools.Method(typeof(SeamlessPolygonGeometry), "IsVoidCell",
                    new[]
                    {
                        typeof(SeamlessPolygonGeometry.SeamBandInfo), typeof(PlanetTile), typeof(int), typeof(IntVec3)
                    });
                if (isVoid == null) Log.Warning("[RimExodus.Borderless] vertex patch target missing: IsVoidCell(PlanetTile)");
                else
                {
                    harmony.Patch(isVoid, prefix: new HarmonyMethod(
                        AccessTools.Method(typeof(VertexPatch), nameof(IsVoidCellPrefix))));
                    bound++;
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[RimExodus.Borderless] vertex patch IsVoidCell bind failed: " + ex.Message);
            }

            try
            {
                var owner = AccessTools.Method(typeof(SeamlessTileRegistry), nameof(SeamlessTileRegistry.TryGetOwnerNeighbor),
                    new[] { typeof(Map), typeof(IntVec3), typeof(Map).MakeByRefType(), typeof(IntVec3).MakeByRefType() });
                if (owner == null) Log.Warning("[RimExodus.Borderless] vertex patch target missing: TryGetOwnerNeighbor");
                else
                {
                    harmony.Patch(owner, prefix: new HarmonyMethod(
                        AccessTools.Method(typeof(VertexPatch), nameof(TryGetOwnerNeighborPrefix))));
                    bound++;
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[RimExodus.Borderless] vertex patch TryGetOwnerNeighbor bind failed: " + ex.Message);
            }

            if (bound > 0)
                Log.Message("[RimExodus.Borderless] vertex patch bound (" + bound + " patch points).");
            WriteInstallMarker("vertex patch: bound=" + bound + "/2");
        }

        /// <summary>安装结果落文件（dev 用）：`Log.Message` 在某些加载环境下不出现在 Player.log。</summary>
        private static void WriteInstallMarker(string line)
        {
            try
            {
                var flag = Path.Combine(Path.GetTempPath(), "rex-vertexdump");
                if (!File.Exists(flag)) return;
                File.AppendAllText(Path.Combine(Path.GetTempPath(), "rex-patch-install.txt"), line + "\n");
            }
            catch
            {
            }
        }

        private static void EnsureReflection()
        {
            if (buildPolygon != null || reflectionError != null) return;
            try
            {
                var method = AccessTools.Method(typeof(SeamlessPolygonGeometry), "BuildPolygonVertices",
                    new[] { typeof(PlanetTile), typeof(int) });
                if (method == null)
                {
                    reflectionError = "SeamlessPolygonGeometry.BuildPolygonVertices(PlanetTile,int) not found";
                    return;
                }
                buildPolygon = (BuildPolygonFn)Delegate.CreateDelegate(typeof(BuildPolygonFn), method);
            }
            catch (Exception ex)
            {
                reflectionError = "BuildPolygonVertices delegate failed: " + ex.Message;
            }
        }

        // ------------------------------------------------------------------
        // Harmony 入口
        // ------------------------------------------------------------------

        /// <summary>owner 图的顶点缝格不再算 void：389 因此跳过铺 void / 清 roof / 清实体。</summary>
        private static bool IsVoidCellPrefix(SeamlessPolygonGeometry.SeamBandInfo band, PlanetTile worldTile,
            int mapSize, IntVec3 cell, ref bool __result)
        {
            if (!Active) return true;
            VertexSet set;
            try
            {
                set = Ensure(worldTile, mapSize);
            }
            catch (Exception ex)
            {
                ReportFailure("IsVoidCell", ex);
                return true;
            }
            if (set == null || set.Owned.Count == 0 || !set.Owned.Contains(cell)) return true;
            __result = false;
            return false;
        }

        /// <summary>本图缝格归本图（返回 false）；本图坐标下属于邻图的缝格返回该邻图。</summary>
        private static bool TryGetOwnerNeighborPrefix(Map currentMap, IntVec3 currentCell,
            ref Map ownerMap, ref IntVec3 ownerLocalCell, ref bool __result)
        {
            if (!Active || currentMap == null) return true;

            PlanetTile tile;
            int mapSize;
            try
            {
                tile = currentMap.Tile;
                if (!tile.Valid) return true;
                mapSize = currentMap.Size.x;
            }
            catch
            {
                return true;
            }

            VertexSet set;
            try
            {
                set = Ensure(tile, mapSize);
            }
            catch (Exception ex)
            {
                ReportFailure("TryGetOwnerNeighbor", ex);
                return true;
            }
            if (set == null) return true;

            // 本图是 owner：该格归本图（false = 本图）。
            if (set.Owned.Count > 0 && set.Owned.Contains(currentCell))
            {
                ownerMap = null;
                ownerLocalCell = default(IntVec3);
                __result = false;
                return false;
            }

            if (set.Foreign.Count == 0) return true;
            if (!set.Foreign.TryGetValue(currentCell, out var entry)) return true;

            var map = FindMapFor(entry.tile, mapSize);
            if (map == null) return true;

            var local = currentCell - entry.offset;
            if (!local.InBounds(map)) return true;
            // owner 图自己还没把这块写成实地形（旧档 / 尚未生成）→ 不要凭空认主，交回原版逻辑。
            if (IsVoidTerrain(map, local)) return true;

            ownerMap = map;
            ownerLocalCell = local;
            __result = true;
            return false;
        }

        // ------------------------------------------------------------------
        // 几何
        // ------------------------------------------------------------------

        internal static VertexSet Ensure(PlanetTile tile, int mapSize)
        {
            var key = (tile, mapSize);
            if (cache.TryGetValue(key, out var cached)) return cached;

            VertexSet built;
            try
            {
                built = Build(tile, mapSize);
            }
            catch (Exception ex)
            {
                // 失败也缓存一个空集合：避免每个格都重试一次几何计算。
                built = new VertexSet();
                ReportFailure("Build(" + tile + "," + mapSize + ")", ex);
            }
            cache[key] = built;
            DumpBuilt(tile, mapSize, built);
            return built;
        }

        /// <summary>
        /// 构造 tile 的顶点缝格归属表。纯几何：只依赖 tile id 与 mapSize，不需要地图实例、不需要地图已加载。
        /// </summary>
        private static VertexSet Build(PlanetTile tile, int mapSize)
        {
            var set = new VertexSet();
            if (mapSize < 8 || buildPolygon == null) return set;

            var verts = buildPolygon(tile, mapSize);
            if (verts.Count < 3) return set;

            neighborScratch.Clear();
            Find.WorldGrid.GetTileNeighbors(tile, neighborScratch);
            var n = verts.Count;
            set.PolygonVertices = n;
            set.NeighborCount = neighborScratch.Count;
            // RE 口径：边 j ↔ 邻居 j；顶点 j 由边 j-1 与边 j 共享。五边形（n=5）同样成立。
            if (neighborScratch.Count != n) return set;

            for (var j = 0; j < n; j++)
            {
                var nbA = neighborScratch[(j - 1 + n) % n];
                var nbB = neighborScratch[j];
                if (nbA == nbB || nbA == tile || nbB == tile) continue;

                if (!TryComputeOffset(tile, mapSize, nbA, mapSize, out var offA)) { set.OffsetFailures++; continue; }
                if (!TryComputeOffset(tile, mapSize, nbB, mapSize, out var offB)) { set.OffsetFailures++; continue; }

                var polyA = buildPolygon(nbA, mapSize);
                var polyB = buildPolygon(nbB, mapSize);
                if (polyA.Count < 3 || polyB.Count < 3) continue;

                // owner = 三张里 tileId 最小者；三张图各算一次必然一致。
                var ownerIsSelf = true;
                var owner = nbA;
                var ownerOffset = offA;
                if (nbB.tileId < owner.tileId)
                {
                    owner = nbB;
                    ownerOffset = offB;
                }
                if (owner.tileId < tile.tileId) ownerIsSelf = false;

                var vertex = verts[j];
                var cx = Mathf.RoundToInt(vertex.x);
                var cz = Mathf.RoundToInt(vertex.y);
                for (var dz = -VertexSearchRadius; dz <= VertexSearchRadius; dz++)
                {
                    for (var dx = -VertexSearchRadius; dx <= VertexSearchRadius; dx++)
                    {
                        var x = cx + dx;
                        var z = cz + dz;
                        if (x < 0 || z < 0 || x >= mapSize || z >= mapSize) continue;

                        var px = x + 0.5f;
                        var pz = z + 0.5f;
                        set.CandidateCells++;
                        if (SeamlessPolygonGeometry.ContainsPointAt(verts, px, pz)) continue;
                        if (SeamlessPolygonGeometry.ContainsPointAt(polyA, px - offA.x, pz - offA.z)) continue;
                        if (SeamlessPolygonGeometry.ContainsPointAt(polyB, px - offB.x, pz - offB.z)) continue;

                        set.VertexGaps++;
                        var cell = new IntVec3(x, 0, z);
                        if (ownerIsSelf) set.Owned.Add(cell);
                        else set.Foreign[cell] = new OwnerRef { tile = owner, offset = ownerOffset };
                    }
                }
            }

            return set;
        }

        /// <summary>
        /// 相邻两图 offset：offset = round(midSource − midTarget)，两端各用**自己**多边形上那条共享边的
        /// 连续边中点（RE 口径：边 j ↔ 邻居 j）。与 `SeamlessNeighborRegistry.ComputeNeighborOffset` /
        /// `SeamlessMapTopology.TryOffset` 同一公式。
        ///
        /// 注意**不能**用"中点在两图里最近的一对边"来配对：两张图的多边形各自建在自己的本地坐标系里、
        /// 中心都是 (mapSize/2, mapSize/2)，同一索引的边中点本来就几乎重合，最近对恒为同索引、结果恒 (0,0)。
        /// 共享边的两侧索引一般不同（六边形相对方形地图的朝向按环向旋转），必须靠邻居表定位。
        /// </summary>
        internal static bool TryComputeOffset(PlanetTile source, int sourceSize, PlanetTile target, int targetSize,
            out IntVec3 offset)
        {
            offset = IntVec3.Zero;
            if (source == target) return false;

            neighborScratch2.Clear();
            Find.WorldGrid.GetTileNeighbors(source, neighborScratch2);
            var sourceEdge = IndexOfTile(neighborScratch2, target);
            if (sourceEdge < 0) return false;
            return TryOffsetByEdge(source, sourceSize, sourceEdge, target, targetSize, out offset);
        }

        /// <summary>按"源侧边索引"算 offset：目标侧边索引 = 目标邻居表里指向源图的那一条。</summary>
        private static bool TryOffsetByEdge(PlanetTile source, int sourceSize, int sourceEdge,
            PlanetTile target, int targetSize, out IntVec3 offset)
        {
            offset = IntVec3.Zero;
            var from = buildPolygon(source, sourceSize);
            var to = buildPolygon(target, targetSize);
            if (from.Count < 3 || to.Count < 3) return false;

            neighborScratch2.Clear();
            Find.WorldGrid.GetTileNeighbors(target, neighborScratch2);
            var targetEdge = IndexOfTile(neighborScratch2, source);
            if (targetEdge < 0) return false;

            if (sourceEdge >= from.Count || targetEdge >= to.Count) return false;
            var midFrom = (from[sourceEdge] + from[(sourceEdge + 1) % from.Count]) * 0.5f;
            var midTo = (to[targetEdge] + to[(targetEdge + 1) % to.Count]) * 0.5f;
            var delta = midFrom - midTo;
            offset = new IntVec3(Mathf.RoundToInt(delta.x), 0, Mathf.RoundToInt(delta.y));
            return true;
        }

        private static int IndexOfTile(List<PlanetTile> tiles, PlanetTile tile)
        {
            for (var i = 0; i < tiles.Count; i++)
            {
                if (tiles[i].tileId == tile.tileId) return i;
            }
            return -1;
        }

        // ------------------------------------------------------------------
        // 辅助
        // ------------------------------------------------------------------

        /// <summary>dev 探针用：取多边形顶点（反射不可用时返回 false）。</summary>
        internal static bool TryPolygon(PlanetTile tile, int mapSize, out List<Vector2> verts)
        {
            verts = null;
            EnsureReflection();
            if (buildPolygon == null) return false;
            try
            {
                verts = buildPolygon(tile, mapSize);
                return verts != null && verts.Count >= 3;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 该格在本图坐标下归**另一张图**（顶点裁决的 owner）。
        /// `SeamGapWater` 用它避让：归邻图的缝格由邻图负责画，本图再写水就是双画。
        /// 开关关掉时恒 false，`SeamGapWater` 行为与之前完全一致。
        /// </summary>
        internal static bool IsForeignOwned(PlanetTile tile, int mapSize, IntVec3 cell)
        {
            if (!Active) return false;
            try
            {
                var set = Ensure(tile, mapSize);
                return set != null && set.Foreign.Count > 0 && set.Foreign.ContainsKey(cell);
            }
            catch
            {
                return false;
            }
        }

        private static readonly Dictionary<(PlanetTile tile, int mapSize), Map> mapByTile =
            new Dictionary<(PlanetTile, int), Map>();

        /// <summary>按 tile 找活地图（缓存；地图数量变化即整体失效，地图极少变化）。</summary>
        private static Map FindMapFor(PlanetTile tile, int mapSize)
        {
            var key = (tile, mapSize);
            if (mapByTile.TryGetValue(key, out var cached) && cached != null && !cached.Disposed) return cached;

            var maps = Find.Maps;
            for (var i = 0; i < maps.Count; i++)
            {
                var map = maps[i];
                if (map == null || map.Disposed || map.Size.x != mapSize) continue;
                if (map.Tile != tile) continue;
                mapByTile[key] = map;
                return map;
            }
            return null;
        }

        private static bool IsVoidTerrain(Map map, IntVec3 cell)
        {
            if (map == null || !cell.InBounds(map)) return true;
            if (voidDef == null) voidDef = DefDatabase<TerrainDef>.GetNamedSilentFail("RimExodus_Void");
            if (voidDef == null) return false;
            return map.terrainGrid.TerrainAt(cell) == voidDef;
        }

        private static void ReportFailure(string where, Exception ex)
        {
            if (installedLogOnce++ > 4) return;
            Log.Warning("[RimExodus.Borderless] vertex patch " + where + " failed: " + ex.Message);
        }

        /// <summary>dev 探针输出（`%TEMP%\rex-vertexdump` 门控）：不刷 Log.Message。</summary>
        private static void DumpBuilt(PlanetTile tile, int mapSize, VertexSet set)
        {
            try
            {
                var flag = Path.Combine(Path.GetTempPath(), "rex-vertexdump");
                if (!File.Exists(flag)) return;
                var path = Path.Combine(Path.GetTempPath(), "rex-vertex.txt");
                File.AppendAllText(path, "built tile=" + tile.tileId + " size=" + mapSize
                    + " owned=" + set.Owned.Count + " foreign=" + set.Foreign.Count
                    + " verts=" + set.PolygonVertices + " neighbours=" + set.NeighborCount
                    + " offsetFail=" + set.OffsetFailures + " candidates=" + set.CandidateCells
                    + " vertexGaps=" + set.VertexGaps + "\n");
            }
            catch
            {
                // dev 探针失败不影响游戏
            }
        }
    }
}
