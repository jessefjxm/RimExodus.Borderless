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
    ///   2. 邻居偏移用 RE 稳定原点差 `SeamlessViewProjection.StableNeighborOffset(target, source)`
    ///      = round(O(target) − O(source))（bug232；与 link.offset / TryProject 一致）。只有邻居地图
    ///      尚未生成/不可用时才回退到共享边中点差（生成期/外圈缺口），且地图集合签名变化后会重建缓存；
    ///   3. 顶点 Cheb 半径 4（旧 2 格取整余量 + 拟合残差 2 格）内、格中心同时落在三张多边形外的格 = 顶点缝格；
    ///   4. owner = 三张里 tileId 最小者（三张图各算一次，结果必然一致）。
    ///
    /// 【生成期保守保留（bug232 B1）】生成期 389 铺 void 时邻图可能尚未生成，偏移只能走中点 fallback，
    /// 与后续稳定原点差可差 0~2 格；389 不会重跑，所以 owner 图必须在生成期为「本图多边形外、且不被
    /// 已存在邻图多边形覆盖」的保守超集（半径 2+2=4）不铺 void，记录在 `Kept` 并跨重建保留。
    /// `Kept` 只保证地形非 void / IsVoidCell 一致，不参与运行时认主；运行时认主仍用稳定原点精确
    /// `Owned`/`Foreign`，Kept 中落选精确集的格交回原版多边形判定。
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
    /// </summary>
    internal static class VertexPatch
    {
        /// <summary>精确顶点缝搜索半径（切比雪夫格）。旧 2 格覆盖取整误差；bug232 稳定原点拟合残差
        /// 允许 0~2 格，投影后邻图多边形可再偏 0~2 格，故取 2+2=4 覆盖稳定 gap；精确集合仍要求落在
        /// 三个多边形之外，不会把邻图多边形内的重叠格算进来。</summary>
        private const int VertexSearchRadius = 4;

        /// <summary>生成期 owner 保守保留半径（同样 2+2=4）：只在本图多边形外且未被已存在邻图多边形覆盖时保留。</summary>
        private const int GenerationKeepRadius = 4;

        /// <summary>
        /// 接缝带外缘保守非 void 余量半径（Cheb 格）：稳定原点拟合残差 0~2 格，SeamBandInfo.Band
        /// 外扩不足以覆盖所有边；新档 389 对所有地图把 Band 外 1~2 格也保留为实地形（不多余保留则
        /// 可能出现两图都 void 的 1~2 格洞）。旧档不追溯（运行时仅在实际地形非 void 时返回非 void）。
        /// </summary>
        private const int SeamMarginRadius = 2;

        private delegate List<Vector2> BuildPolygonFn(PlanetTile tile, int mapSize);
        private delegate SeamlessPolygonGeometry.SeamBandInfo BuildBandFn(PlanetTile tile, int mapSize);

        private static BuildPolygonFn buildPolygon;
        private static BuildBandFn buildBand;
        private static string reflectionError;
        private static bool reflectionResolved;

        private static readonly Dictionary<(PlanetTile tile, int mapSize), VertexSet> cache =
            new Dictionary<(PlanetTile, int), VertexSet>();
        /// <summary>每 (tile, mapSize) 的 rawMargin：Band 外 Cheb ≤ SeamMarginRadius 的图界内格（运行时按实际地形判）。</summary>
        private static readonly Dictionary<(PlanetTile tile, int mapSize), HashSet<IntVec3>> seamMarginCache =
            new Dictionary<(PlanetTile, int), HashSet<IntVec3>>();
        /// <summary>每 (tile, mapSize) 的 generationKeepMargin：过滤后仅保留真实 gap 的 389 生成期 Margin；按地图签名缓存。</summary>
        private static readonly Dictionary<(PlanetTile tile, int mapSize), GenerationMarginEntry> seamGenerationMarginCache =
            new Dictionary<(PlanetTile, int), GenerationMarginEntry>();
        private sealed class GenerationMarginEntry
        {
            public HashSet<IntVec3> Cells;
            public long MapsSignature;
        }
        private static Game cacheGame;

        private static readonly List<PlanetTile> neighborScratch = new List<PlanetTile>();
        private static readonly List<PlanetTile> neighborScratch2 = new List<PlanetTile>();
        private static TerrainDef voidDef;
        private static int installedLogOnce;

        /// <summary>一张图在其各三图顶点处发现的缝格归谁。几何量，与地图存活无关，进程内永久有效。</summary>
        internal sealed class VertexSet
        {
            /// <summary>本图作为 owner 的精确缝格（按当前有效偏移；`TryGetOwnerNeighbor` 认主用）。</summary>
            public readonly HashSet<IntVec3> Owned = new HashSet<IntVec3>();

            /// <summary>本图坐标下归邻图的缝格 → (owner tile, 本图到 owner 的 offset)。</summary>
            public readonly Dictionary<IntVec3, OwnerRef> Foreign = new Dictionary<IntVec3, OwnerRef>();

            /// <summary>
            /// 生成期 389 保守保留的格（仅 owner 图；本图多边形外且未被已存在邻图覆盖的半径 4 超集）。
            /// 跨 VertexSet 重建按 tile+Game 保留；只用于「不铺 void / IsVoidCell 返回非 void」，
            /// 不作为运行时认主 Owned（避免抢邻图多边形内的格）。
            /// </summary>
            public readonly HashSet<IntVec3> Kept = new HashSet<IntVec3>();

            // 诊断计数（gap=0 时用来判断是"几何没有缝"还是"根本没算出来"）。
            public int PolygonVertices;
            public int NeighborCount;
            public int OffsetFailures;
            public int CandidateCells;
            public int VertexGaps;

            // 稳定原点契约（bug232）：本次构建有边因邻图尚未加载而走了逐对中点 fallback。
            // 地图集合签名变化后允许重建一次，让已加载邻图改用稳定原点差。
            internal bool UsedFallback;
            internal long MapsSignatureAtBuild;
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
                return true;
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
            if (reflectionResolved) return;
            reflectionResolved = true;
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
                return;
            }
            try
            {
                var bandMethod = AccessTools.Method(typeof(SeamlessPolygonGeometry), "BuildSeamBand",
                    new[] { typeof(PlanetTile), typeof(int) });
                if (bandMethod != null)
                    buildBand = (BuildBandFn)Delegate.CreateDelegate(typeof(BuildBandFn), bandMethod);
            }
            catch
            {
                buildBand = null;
            }
        }

        /// <summary>层感知的接缝带几何（内部 PlanetTile 重载；反射失败时回退 public int 重载）。</summary>
        internal static SeamlessPolygonGeometry.SeamBandInfo GetSeamBand(PlanetTile tile, int mapSize)
        {
            if (!tile.Valid || mapSize <= 0) return null;
            EnsureReflection();
            if (buildBand != null)
            {
                try { return buildBand(tile, mapSize); }
                catch { }
            }
            try { return SeamlessPolygonGeometry.BuildSeamBand(tile.tileId, mapSize); }
            catch { return null; }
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
            if (set == null) return true;
            var owned = set.Owned.Count > 0 && set.Owned.Contains(cell);
            var kept = !owned && set.Kept.Count > 0 && set.Kept.Contains(cell);
            if (!owned && !kept)
            {
                // 接缝带外缘保守余量（bug232 追加）：生成期 389 直接保留；运行时只对实际已是实地形的
                // 新档格返回非 void（旧档此处仍是 void 时交回原版判定，避免假报非 void）。
                if (!IsSeamMarginNonVoid(band, worldTile, mapSize, cell)) return true;
            }
            __result = false;
            return false;
        }

        /// <summary>
        /// 该格是否位于接缝带外缘余量且应视为非 void：
        /// - 生成期（当前地图正在生成）直接 true，让 389 不铺 void；
        /// - 运行时仅在 map 存在且该格实际地形不是 RimExodus_Void 时 true（新档已保留的格）；
        /// - 旧档该格实际是 void / map 不存在 → false（退回原版 IsVoidCell 判定）。
        /// 不读 Find.Maps 全表：只在首次构建余量时按 (tile,mapSize) 缓存，运行时用 mapByTile 缓存。
        /// </summary>
        private static bool IsSeamMarginNonVoid(SeamlessPolygonGeometry.SeamBandInfo band, PlanetTile worldTile,
            int mapSize, IntVec3 cell)
        {
            var raw = GetSeamMargin(band, worldTile, mapSize);
            if (raw.Count == 0 || !raw.Contains(cell)) return false;

            var map = FindMapFor(worldTile, mapSize);
            if (map == null || map.Disposed) return false;
            if (IsGeneratingMap(map))
            {
                // 生成期 389 只用过滤后的 generationKeepMargin：只填真实 gap，不保留邻图覆盖区/外圈 apron。
                var gen = GetGenerationMargin(band, worldTile, mapSize);
                return gen.Count > 0 && gen.Contains(cell);
            }
            // 运行时：新档已保留的格/旧档实际非 void 的 margin 格均返回非 void；旧档仍为 void 则交回原版判定。
            return !IsVoidTerrain(map, cell);
        }

        /// <summary>
        /// generationKeepMargin（bug234）：从 rawMargin 过滤，仅保留真实 gap 候选：
        /// - 不属于本图 polygon/Band；
        /// - 最近边（FindClosestEdgeIndex）对应的世界邻居 Map 已存在；
        /// - 不在任何已存在世界相邻图的 polygon 或 Band 内（稳定原点差换算邻图本地坐标）；
        /// - 距某个已存在邻图 Band ≤ 2（即位于该邻图 rawMargin 内，两者 Margin 环交叠的真实缝隙）。
        /// 每 (tile,mapSize) 构建一次并带地图签名缓存；换档清空。
        /// </summary>
        private static HashSet<IntVec3> GetGenerationMargin(SeamlessPolygonGeometry.SeamBandInfo band,
            PlanetTile worldTile, int mapSize)
        {
            ResetCachesIfGameChanged();
            var key = (worldTile, mapSize);
            var signature = ComputeMapsSignature();
            if (seamGenerationMarginCache.TryGetValue(key, out var cached)
                && cached != null && cached.MapsSignature == signature)
                return cached.Cells;

            var cells = BuildGenerationMargin(GetSeamMargin(band, worldTile, mapSize), worldTile, mapSize);
            seamGenerationMarginCache[key] = new GenerationMarginEntry { Cells = cells, MapsSignature = signature };
            return cells;
        }

        private static HashSet<IntVec3> BuildGenerationMargin(HashSet<IntVec3> raw, PlanetTile worldTile, int mapSize)
        {
            var result = new HashSet<IntVec3>();
            if (raw == null || raw.Count == 0) return result;
            var selfMap = FindMapFor(worldTile, mapSize);
            if (selfMap == null || selfMap.Disposed) return result;
            if (!TryPolygon(worldTile, mapSize, out var selfPoly)) return result;

            neighborScratch.Clear();
            try { Find.WorldGrid.GetTileNeighbors(worldTile, neighborScratch); }
            catch { return result; }
            var n = selfPoly.Count;
            if (n < 3 || neighborScratch.Count != n) return result;

            var existing = new bool[n];
            var offsets = new IntVec3[n];
            var neighborMaps = new Map[n];
            var polygons = new List<Vector2>[n];
            var bands = new SeamlessPolygonGeometry.SeamBandInfo[n];
            var neighborRaw = new HashSet<IntVec3>[n];
            for (var e = 0; e < n; e++)
            {
                var nbTile = neighborScratch[e];
                if (!nbTile.Valid || nbTile == worldTile) continue;
                var nbMap = FindMapFor(nbTile, mapSize);
                if (!IsValidNeighborMap(selfMap, nbMap)) continue;
                existing[e] = true;
                neighborMaps[e] = nbMap;
                offsets[e] = SeamlessViewProjection.StableNeighborOffset(nbMap, selfMap);
                if (TryPolygon(nbTile, mapSize, out var nbPoly)) polygons[e] = nbPoly;
                var nbBand = GetSeamBand(nbTile, mapSize);
                bands[e] = nbBand;
                if (nbBand != null && nbBand.Band != null)
                    neighborRaw[e] = GetSeamMargin(nbBand, nbTile, mapSize);
            }

            foreach (var cell in raw)
            {
                var px = cell.x + 0.5f;
                var pz = cell.z + 0.5f;
                if (SeamlessPolygonGeometry.ContainsPointAt(selfPoly, px, pz)) continue;
                var closestEdge = SeamlessPolygonGeometry.FindClosestEdgeIndex(selfPoly, px, pz);
                if (closestEdge < 0 || closestEdge >= n || !existing[closestEdge]) continue;

                var covered = false;
                var nearExistingBand = false;
                for (var e = 0; e < n; e++)
                {
                    if (!existing[e]) continue;
                    var local = cell - offsets[e];
                    // 邻图实际非 void（含其 polygon/Band/已保留的真实 gap）即已覆盖，避免两图重复保留出 overlay。
                    if (!IsVoidTerrain(neighborMaps[e], local))
                    {
                        covered = true;
                        break;
                    }
                    if (polygons[e] != null && SeamlessPolygonGeometry.ContainsPointAt(
                            polygons[e], local.x + 0.5f, local.z + 0.5f))
                    {
                        covered = true;
                        break;
                    }
                    if (bands[e]?.Band != null && bands[e].Band.Contains(local))
                    {
                        covered = true;
                        break;
                    }
                    if (!nearExistingBand && neighborRaw[e] != null && neighborRaw[e].Contains(local))
                        nearExistingBand = true;
                }
                if (covered || !nearExistingBand) continue;
                result.Add(cell);
            }
            return result;
        }

        internal static HashSet<IntVec3> GetRawSeamMargin(SeamlessPolygonGeometry.SeamBandInfo band,
            PlanetTile worldTile, int mapSize)
            => GetSeamMargin(band, worldTile, mapSize);

        private static HashSet<IntVec3> GetSeamMargin(SeamlessPolygonGeometry.SeamBandInfo band,
            PlanetTile worldTile, int mapSize)
        {
            ResetCachesIfGameChanged();
            var key = (worldTile, mapSize);
            if (seamMarginCache.TryGetValue(key, out var cached)) return cached;
            var margin = new HashSet<IntVec3>();
            if (band?.Band != null && mapSize > 0)
            {
                // 只缓存 Band 外、Cheb 半径 K 内的图界内格（Band 自身已由 RE 判定非 void）。
                foreach (var bandCell in band.Band)
                {
                    var x0 = Math.Max(0, bandCell.x - SeamMarginRadius);
                    var x1 = Math.Min(mapSize - 1, bandCell.x + SeamMarginRadius);
                    var z0 = Math.Max(0, bandCell.z - SeamMarginRadius);
                    var z1 = Math.Min(mapSize - 1, bandCell.z + SeamMarginRadius);
                    for (var z = z0; z <= z1; z++)
                    {
                        for (var x = x0; x <= x1; x++)
                        {
                            var cell = new IntVec3(x, 0, z);
                            if (band.Band.Contains(cell)) continue;
                            margin.Add(cell);
                        }
                    }
                }
            }
            seamMarginCache[key] = margin;
            return margin;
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

            // 本图是 owner：该格归本图（false = 本图）。只认精确 Owned，不把生成期保守 Kept 当 Owned。
            if (set.Owned.Count > 0 && set.Owned.Contains(currentCell))
            {
                ownerMap = null;
                ownerLocalCell = default(IntVec3);
                __result = false;
                return false;
            }

            // 不在精确 Owned/Foreign 的 Kept 格（或普通格）交回原版 RE 多边形判定。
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
            ResetCachesIfGameChanged();
            var key = (tile, mapSize);
            VertexSet previous = null;
            if (cache.TryGetValue(key, out var cached))
            {
                if (cached == null || !cached.UsedFallback
                    || cached.MapsSignatureAtBuild == ComputeMapsSignature())
                    return cached;
                // 构建时缺邻图（用了中点 fallback）；地图集合（count + 最大 uniqueID）变化后重建，
                // 切换到稳定原点差；previous.Kept 由 Build 复制，继续保证已保留地形非 void。
                previous = cached;
                cache.Remove(key);
            }

            VertexSet built;
            try
            {
                built = Build(tile, mapSize, previous);
            }
            catch (Exception ex)
            {
                // 失败也缓存一个空集合：避免每个格都重试一次几何计算；已有 Kept 仍保留。
                built = new VertexSet();
                if (previous != null && previous.Kept.Count > 0) built.Kept.UnionWith(previous.Kept);
                ReportFailure("Build(" + tile + "," + mapSize + ")", ex);
            }
            cache[key] = built;
            DumpBuilt(tile, mapSize, built);
            return built;
        }

        /// <summary>
        /// 构造 tile 的顶点缝格归属表。纯几何：依赖 tile id、mapSize 与当前已加载地图的稳定原点；
        /// 生成期（tile 正在生成）缺邻图走 fallback 时额外计算保守 `Kept` 超集。
        /// </summary>
        private static VertexSet Build(PlanetTile tile, int mapSize, VertexSet previous)
        {
            var set = new VertexSet();
            set.MapsSignatureAtBuild = ComputeMapsSignature();
            if (previous != null && previous.Kept.Count > 0) set.Kept.UnionWith(previous.Kept);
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

            var generatingSelf = IsGeneratingSelf(tile, mapSize);

            // B1（bug234 fix2）：顶点缝候选额外排除“任一已存在邻图 Band 内”的格。
            // 之前 Owned/Foreign/Kept 只排除邻图 polygon；邻图 Band 已是非 void，再保留会造成顶点处双图重叠。
            var existingBandSets = new HashSet<IntVec3>[neighborScratch.Count];
            var existingBandOffsets = new IntVec3[neighborScratch.Count];
            var selfMapForBand = FindMapFor(tile, mapSize);
            for (var i = 0; i < neighborScratch.Count; i++)
            {
                var nbTile = neighborScratch[i];
                if (!nbTile.Valid || nbTile == tile) continue;
                var nbMap = FindMapFor(nbTile, mapSize);
                if (nbMap == null || nbMap.Disposed || nbMap.IsPocketMap) continue;
                if (selfMapForBand != null && !IsValidNeighborMap(selfMapForBand, nbMap)) continue;
                if (!TryComputeOffset(tile, mapSize, nbTile, mapSize, out var nbOff)) continue;
                var nbBand = GetSeamBand(nbTile, mapSize);
                if (nbBand?.Band == null || nbBand.Band.Count == 0) continue;
                existingBandSets[i] = nbBand.Band;
                existingBandOffsets[i] = nbOff;
            }

            for (var j = 0; j < n; j++)
            {
                var nbA = neighborScratch[(j - 1 + n) % n];
                var nbB = neighborScratch[j];
                if (nbA == nbB || nbA == tile || nbB == tile) continue;

                if (!TryComputeOffset(tile, mapSize, nbA, mapSize, out var offA, out var stableA)) { set.OffsetFailures++; continue; }
                if (!stableA) set.UsedFallback = true;
                if (!TryComputeOffset(tile, mapSize, nbB, mapSize, out var offB, out var stableB)) { set.OffsetFailures++; continue; }
                if (!stableB) set.UsedFallback = true;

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
                        if (InExistingNeighborBand(existingBandSets, existingBandOffsets, x, z)) continue;

                        set.VertexGaps++;
                        var cell = new IntVec3(x, 0, z);
                        if (ownerIsSelf) set.Owned.Add(cell);
                        else set.Foreign[cell] = new OwnerRef { tile = owner, offset = ownerOffset };
                    }
                }

                // 生成期保守保留（bug232 B1）：当前 tile 正在跑 389，且任一邻图尚未生成 → 偏移用了
                // 中点 fallback，未来稳定原点差最多再偏 2 格。owner 在半径 2+2=4 内、本图多边形外、
                // 未被已存在邻图多边形覆盖的格都不铺 void（缺图邻图的未来多边形不参与排除）。
                if (generatingSelf && ownerIsSelf && (!stableA || !stableB))
                {
                    var hasMapA = FindMapFor(nbA, mapSize) != null;
                    var hasMapB = FindMapFor(nbB, mapSize) != null;
                    for (var dz = -GenerationKeepRadius; dz <= GenerationKeepRadius; dz++)
                    {
                        for (var dx = -GenerationKeepRadius; dx <= GenerationKeepRadius; dx++)
                        {
                            var x = cx + dx;
                            var z = cz + dz;
                            if (x < 0 || z < 0 || x >= mapSize || z >= mapSize) continue;
                            var px = x + 0.5f;
                            var pz = z + 0.5f;
                            if (SeamlessPolygonGeometry.ContainsPointAt(verts, px, pz)) continue;
                            if (hasMapA && SeamlessPolygonGeometry.ContainsPointAt(polyA, px - offA.x, pz - offA.z)) continue;
                            if (hasMapB && SeamlessPolygonGeometry.ContainsPointAt(polyB, px - offB.x, pz - offB.z)) continue;
                            if (InExistingNeighborBand(existingBandSets, existingBandOffsets, x, z)) continue;
                            set.Kept.Add(new IntVec3(x, 0, z));
                        }
                    }
                }
            }

            return set;
        }

        private static bool InExistingNeighborBand(HashSet<IntVec3>[] bandSets, IntVec3[] offsets,
            int x, int z)
        {
            if (bandSets == null || offsets == null) return false;
            for (var i = 0; i < bandSets.Length; i++)
            {
                var band = bandSets[i];
                if (band == null) continue;
                var off = offsets[i];
                if (band.Contains(new IntVec3(x - off.x, 0, z - off.z))) return true;
            }
            return false;
        }

        /// <summary>当前 tile 的地图是否正处在生成流程（同步/增量 389 铺 void 期间）。</summary>
        private static bool IsGeneratingSelf(PlanetTile tile, int mapSize)
        {
            var map = FindMapFor(tile, mapSize);
            return map != null && IsGeneratingMap(map);
        }

        internal static bool IsGeneratingMapNow(Map map) => IsGeneratingMap(map);

        private static bool IsGeneratingMap(Map map)
        {
            if (map == null || map.Disposed) return false;
            try
            {
                if (MapGenerator.mapBeingGenerated == map) return true;
                return IncrementalMapGenerator.IsGenerating(map);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>地图集合签名：Count + 最大 uniqueID（同帧删一图增一图也会变化）。</summary>
        private static long ComputeMapsSignature()
        {
            var maps = Find.Maps;
            if (maps == null) return 0;
            var maxId = 0;
            for (var i = 0; i < maps.Count; i++)
            {
                var map = maps[i];
                if (map == null) continue;
                var id = map.uniqueID;
                if (id > maxId) maxId = id;
            }
            return ((long)maps.Count << 32) | (uint)maxId;
        }

        /// <summary>
        /// 相邻两图 offset（契约 neighborLocal + offset = sourceLocal）：
        /// - 先确认两端是世界网格上的真实邻居，并对齐层级/尺寸；非邻居返回 false；
        /// - 两端 Map 都存在时用 RE 稳定原点差 `SeamlessViewProjection.StableNeighborOffset(target, source)`
        ///   = round(O(target) − O(source))（bug232 唯一契约，与 link.offset / TryProject 一致）；
        /// - 邻居图尚未生成/不可用时才回退到原来的共享边中点差 round(midSource − midTarget)。
        ///   注意**不能**用"中点在两图里最近的一对边"来配对：两张图的多边形各自建在自己的本地坐标系里、
        ///   中心都是 (mapSize/2, mapSize/2)，同一索引的边中点本来就几乎重合，最近对恒为同索引、结果恒 (0,0)。
        ///   共享边的两侧索引一般不同（六边形相对方形地图的朝向按环向旋转），必须靠邻居表定位。
        /// </summary>
        internal static bool TryComputeOffset(PlanetTile source, int sourceSize, PlanetTile target, int targetSize,
            out IntVec3 offset)
            => TryComputeOffset(source, sourceSize, target, targetSize, out offset, out _);

        private static bool TryComputeOffset(PlanetTile source, int sourceSize, PlanetTile target, int targetSize,
            out IntVec3 offset, out bool usedStableOrigin)
        {
            offset = IntVec3.Zero;
            usedStableOrigin = false;
            if (source == target) return false;

            neighborScratch2.Clear();
            Find.WorldGrid.GetTileNeighbors(source, neighborScratch2);
            var sourceEdge = IndexOfTile(neighborScratch2, target);
            if (sourceEdge < 0) return false;

            // 保持原语义：两端都必须是世界网格上的真实邻居（镜像/污物/影子遍历 Find.Maps 时靠它排除非邻居）。
            neighborScratch2.Clear();
            Find.WorldGrid.GetTileNeighbors(target, neighborScratch2);
            if (IndexOfTile(neighborScratch2, source) < 0) return false;

            // 生成期地图在第一个 genStep 前已写入稳定原点并加入 Find.Maps（增量/同步路径均如此）；
            // 这里按同 tile + 同尺寸 + 非口袋图确定性解析两张地图（uniqueID 最小者优先）。
            var sourceMap = FindMapFor(source, sourceSize);
            var targetMap = FindMapFor(target, targetSize);
            if (sourceMap != null && targetMap != null)
            {
                offset = SeamlessViewProjection.StableNeighborOffset(targetMap, sourceMap);
                usedStableOrigin = true;
                return true;
            }

            // 未生成邻居/生成期缺图 fallback：保留原逐对中点取整公式，仅在稳定原点不可用时使用。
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
                // 用 PlanetTile 相等性（含层；根层 -1 与 0 等价），避免不同层同 tileId 误判为邻居。
                if (tiles[i] == tile) return i;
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


        private static readonly Dictionary<(PlanetTile tile, int mapSize), Map> mapByTile =
            new Dictionary<(PlanetTile, int), Map>();

        private static void ResetCachesIfGameChanged()
        {
            var game = Current.Game;
            if (ReferenceEquals(cacheGame, game)) return;
            cacheGame = game;
            cache.Clear();
            mapByTile.Clear();
            seamMarginCache.Clear();
            seamGenerationMarginCache.Clear();
        }

        private static bool IsUsableMap(Map map, PlanetTile tile, int mapSize)
        {
            if (map == null || map.Disposed || map.IsPocketMap) return false;
            if (map.Size.x != mapSize) return false;
            var mapTile = map.Tile;
            if (!mapTile.Valid) return false;
            // PlanetTile 相等性含层（根层 -1 与 0 等价），排除另一层同 tileId 的地图。
            return mapTile == tile;
        }

        internal static bool IsValidNeighborMap(Map selfMap, Map neighborMap)
        {
            if (selfMap == null || selfMap.Disposed || neighborMap == null || neighborMap.Disposed) return false;
            if (neighborMap.IsPocketMap || selfMap.IsPocketMap) return false;
            if (!selfMap.Tile.Valid || !neighborMap.Tile.Valid) return false;
            return neighborMap.Tile.Layer == selfMap.Tile.Layer;
        }

        /// <summary>
        /// 按 tile 找活地图（缓存；地图实例失效/换档时重查）。确定性：同 tile/size 多张时选 uniqueID 最小者，
        /// 与 Find.Maps 顺序无关（临时快照图 uniqueID 更新，不会压过真实地图）。
        /// </summary>
        internal static Map FindMapFor(PlanetTile tile, int mapSize)
        {
            ResetCachesIfGameChanged();
            if (!tile.Valid || mapSize <= 0) return null;
            var key = (tile, mapSize);
            if (mapByTile.TryGetValue(key, out var cached))
            {
                if (cached != null && !cached.Disposed && IsUsableMap(cached, tile, mapSize)) return cached;
                mapByTile.Remove(key);
            }

            Map best = null;
            var maps = Find.Maps;
            if (maps != null)
            {
                for (var i = 0; i < maps.Count; i++)
                {
                    var map = maps[i];
                    if (!IsUsableMap(map, tile, mapSize)) continue;
                    if (best != null && map.uniqueID >= best.uniqueID) continue;
                    best = map;
                }
            }
            if (best != null) mapByTile[key] = best;
            return best;
        }

        internal static bool IsVoidTerrainCell(Map map, IntVec3 cell) => IsVoidTerrain(map, cell);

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
                    + " kept=" + set.Kept.Count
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
