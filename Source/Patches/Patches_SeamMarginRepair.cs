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
    /// bug234 旧档修复：对齐 bug232 Margin 误保留在邻图覆盖区的地形/屋顶/自然岩体。
    ///
    /// 【问题】bug232 Margin 把 Band 外 Cheb2 的整圈外缘都保留为实地形；旧档（如 bug234.rws）里
    /// 这些 Margin 外圈会压在邻图 polygon/Band/非 void 覆盖区上（山图表现为 stone+rock roof 盖住
    /// 邻图草地），native 邻图渲染出虚假岩石/岩影。
    ///
    /// 【做法】读档后首次稳定帧（Map.FinalizeInit 收集，Game.UpdatePlay 在 LoadWindowGuard.StablePlaying
    /// 时一次性 flush；每图每次读档一次、幂等）：
    /// - 只扫描该图 rawMargin（Band 外 Cheb2）中、本图多边形外、本图实际非 void 的格；
    /// - 若某个已存在且已 finalize 的直接世界邻图在同一世界格非 void（邻图本地格地形非 void），
    ///   则把本图该格对齐到邻图三层：terrain=邻图 terrain（直接写 topGrid，不清物品/植物）、
    ///   roof=邻图 roof、自然岩体=邻图自然岩体（必要时 Destroy(Vanish) 本图自然岩、安全放置邻图岩体；
    ///   非自然岩 edifice / 其它 thing 不覆盖/不清）；不动邻图数据、不改成 void；
    /// - 目标选择：优先选本地格落在邻图 polygon 或 Band 内的“真覆盖者”（多个取最小 uniqueID）；
    ///   不存在真覆盖者时才回退到最小 uniqueID 的非 void 邻图（true gap / Margin-Margin 对齐）。
    ///   地图按 uniqueID 升序处理，保证互相覆盖的 Margin 收敛；
    /// - 时机：Map.FinalizeInit 只收集 pending，不在异步读档期修复；全部实际修复延后到
    ///   Game.UpdatePlay 的 LoadWindowGuard.StablePlaying 主线程稳定帧执行（每图每次读档一次、幂等）；
    /// - 写入在 SeamLiveMirror.RunWithoutMirroring 内执行，避免触发 SeamLiveMirror 级联；
    /// - 若本图三层已经等于邻图则跳过（幂等）。
    /// </summary>
    internal static class SeamMarginRepair
    {
        private sealed class RepairStats
        {
            public int Scanned;
            public int FixedCells;
            public int TerrainWrites;
            public int RoofWrites;
            public int RockWrites;
            public int SkippedRock;
        }

        private sealed class NeighborTarget
        {
            public PlanetTile tile;
            public Map map;
            public IntVec3 offset;
            public List<Vector2> polygon;
            public SeamlessPolygonGeometry.SeamBandInfo band;

            internal bool IsTrueCover(IntVec3 local)
            {
                if (polygon != null && SeamlessPolygonGeometry.ContainsPointAt(
                        polygon, local.x + 0.5f, local.z + 0.5f))
                    return true;
                return band != null && band.Band != null && band.Band.Contains(local);
            }
        }

        private static Game repairGame;
        private static readonly object pendingLock = new object();
        private static readonly List<Map> pending = new List<Map>();
        private static readonly HashSet<int> pendingIds = new HashSet<int>();
        private static readonly List<PlanetTile> neighborScratch = new List<PlanetTile>();
        private static bool waterFieldResolved;
        private static AccessTools.FieldRef<TerrainGrid, HashSet<IntVec3>> waterCellsRef;
        private static int failureReports;

        private static void ResetIfGameChanged()
        {
            var game = Current.Game;
            if (ReferenceEquals(repairGame, game)) return;
            repairGame = game;
            lock (pendingLock)
            {
                pending.Clear();
                pendingIds.Clear();
            }
            failureReports = 0;
        }

        internal static void OnMapFinalized(Map map)
        {
            if (!VertexPatch.Active) return;
            if (map == null || map.Disposed) return;
            try
            {
                ResetIfGameChanged();
                // 与 VoidThingCleanup 相同：保证 Map.FinalizeInit 后 finalized 状态可见（重复调用幂等）。
                SeamLiveMirror.MarkFinalized(map);
                var generating = VertexPatch.IsGeneratingMapNow(map);
                // 新生成图走过滤后的 generationKeepMargin；不做旧档对齐（避免干预新档生成结果）。
                if (!generating && !map.IsPocketMap && map.Tile.Valid)
                {
                    lock (pendingLock)
                    {
                        if (pendingIds.Add(map.uniqueID)) pending.Add(map);
                    }
                }
                // 不在 Map.FinalizeInit/异步读档线程修复；所有实际写入统一延后到
                // Game.UpdatePlay + LoadWindowGuard.StablePlaying 的主线程稳定帧（TryFlush）。
            }
            catch (Exception ex)
            {
                ReportFailure("finalize map=" + map.uniqueID, ex);
            }
        }

        /// <summary>首个稳定帧主线程 flush 待修复的读档地图（每图一次、按 uniqueID 升序、幂等）。</summary>
        internal static void TryFlush()
        {
            ResetIfGameChanged();
            if (!VertexPatch.Active) return;
            if (!LoadWindowGuard.StablePlaying) return;
            FlushPending();
        }

        private static void FlushPending()
        {
            List<Map> maps;
            lock (pendingLock)
            {
                if (pending.Count == 0) return;
                maps = new List<Map>(pending);
                pending.Clear();
                pendingIds.Clear();
            }
            maps.Sort((a, b) => (a == null ? int.MaxValue : a.uniqueID)
                .CompareTo(b == null ? int.MaxValue : b.uniqueID));

            var mapsDone = 0;
            var mapsSkipped = 0;
            var scanned = 0;
            var fixedCells = 0;
            var terrainWrites = 0;
            var roofWrites = 0;
            var rockWrites = 0;
            var skippedRock = 0;
            for (var i = 0; i < maps.Count; i++)
            {
                var map = maps[i];
                if (map == null || map.Disposed || map.IsPocketMap || !map.Tile.Valid
                    || VertexPatch.IsGeneratingMapNow(map))
                {
                    mapsSkipped++;
                    continue;
                }
                try
                {
                    RepairStats stats = null;
                    SeamLiveMirror.RunWithoutMirroring(() => { stats = RepairMap(map); });
                    if (stats == null) continue;
                    mapsDone++;
                    scanned += stats.Scanned;
                    fixedCells += stats.FixedCells;
                    terrainWrites += stats.TerrainWrites;
                    roofWrites += stats.RoofWrites;
                    rockWrites += stats.RockWrites;
                    skippedRock += stats.SkippedRock;
                }
                catch (Exception ex)
                {
                    ReportFailure("repair map=" + map.uniqueID, ex);
                }
            }
            if (fixedCells > 0 || terrainWrites > 0 || roofWrites > 0 || rockWrites > 0 || skippedRock > 0)
            {
                Log.Message("[RimExodus.Borderless] seam margin repair: maps=" + mapsDone
                    + " skipped=" + mapsSkipped + " scanned=" + scanned + " fixedCells=" + fixedCells
                    + " terrain=" + terrainWrites + " roof=" + roofWrites + " rock=" + rockWrites
                    + " skipRock=" + skippedRock);
            }
        }

        private static RepairStats RepairMap(Map map)
        {
            var stats = new RepairStats();
            var tile = map.Tile;
            var mapSize = map.Size.x;
            var band = VertexPatch.GetSeamBand(tile, mapSize);
            if (band == null) return stats;
            var raw = VertexPatch.GetRawSeamMargin(band, tile, mapSize);
            if (raw == null || raw.Count == 0) return stats;
            if (!VertexPatch.TryPolygon(tile, mapSize, out var selfPoly)) return stats;
            var voidDef = DefDatabase<TerrainDef>.GetNamedSilentFail("RimExodus_Void");
            if (voidDef == null) return stats;

            neighborScratch.Clear();
            try { Find.WorldGrid.GetTileNeighbors(tile, neighborScratch); }
            catch { return stats; }
            var neighbors = new List<NeighborTarget>();
            for (var i = 0; i < neighborScratch.Count; i++)
            {
                var nbTile = neighborScratch[i];
                if (!nbTile.Valid || nbTile == tile) continue;
                var nb = VertexPatch.FindMapFor(nbTile, mapSize);
                if (!VertexPatch.IsValidNeighborMap(map, nb)) continue;
                if (!SeamLiveMirror.IsFinalized(nb)) continue;
                if (VertexPatch.IsGeneratingMapNow(nb)) continue;
                var target = new NeighborTarget
                {
                    tile = nbTile,
                    map = nb,
                    offset = SeamlessViewProjection.StableNeighborOffset(nb, map)
                };
                if (VertexPatch.TryPolygon(nbTile, mapSize, out var nbPoly)) target.polygon = nbPoly;
                target.band = VertexPatch.GetSeamBand(nbTile, mapSize);
                neighbors.Add(target);
            }
            if (neighbors.Count == 0) return stats;
            neighbors.Sort((a, b) => a.map.uniqueID.CompareTo(b.map.uniqueID));

            stats.Scanned = raw.Count;
            foreach (var cell in raw)
            {
                // 本图多边形内是自家核心地形，不是 Margin 误保留；跳过避免覆盖核心区。
                if (SeamlessPolygonGeometry.ContainsPointAt(selfPoly, cell.x + 0.5f, cell.z + 0.5f)) continue;
                // 只修本图实际非 void 的格（void 不动）。
                if (VertexPatch.IsVoidTerrainCell(map, cell)) continue;

                // B2：先找邻图 polygon/Band 内的真覆盖者（按 uniqueID 升序取最小）；没有才回退到最小 uniqueID 的非 void 邻图。
                NeighborTarget chosen = null;
                var chosenLocal = default(IntVec3);
                TerrainDef chosenTerrain = null;
                for (var pass = 0; pass < 2 && chosen == null; pass++)
                {
                    var requireTrueCover = pass == 0;
                    for (var i = 0; i < neighbors.Count; i++)
                    {
                        var nb = neighbors[i];
                        var local = cell - nb.offset;
                        if (!local.InBounds(nb.map)) continue;
                        if (VertexPatch.IsVoidTerrainCell(nb.map, local)) continue; // 邻图是 void 跳过
                        if (requireTrueCover && !nb.IsTrueCover(local)) continue;
                        var terr = nb.map.terrainGrid.TopTerrainAt(local);
                        if (terr == null || terr == voidDef) continue;
                        chosen = nb;
                        chosenLocal = local;
                        chosenTerrain = terr;
                        break;
                    }
                }
                if (chosen == null) continue;

                var targetMap = chosen.map;
                var targetLocal = chosenLocal;
                var targetTerrain = chosenTerrain;
                var changed = false;
                var targetRock = NaturalRockDefAt(targetMap, targetLocal);
                var rockChanged = ApplyNaturalRock(map, cell, targetRock, out var skippedRock);
                if (rockChanged)
                {
                    stats.RockWrites++;
                    changed = true;
                }
                else if (skippedRock)
                {
                    stats.SkippedRock++;
                }

                var currentTerrain = map.terrainGrid.TopTerrainAt(cell);
                if (!ReferenceEquals(currentTerrain, targetTerrain))
                {
                    WriteTerrainSafe(map, cell, currentTerrain, targetTerrain);
                    stats.TerrainWrites++;
                    changed = true;
                }

                var targetRoof = targetMap.roofGrid.RoofAt(targetLocal);
                if (map.roofGrid.RoofAt(cell) != targetRoof)
                {
                    map.roofGrid.SetRoof(cell, targetRoof);
                    stats.RoofWrites++;
                    changed = true;
                }

                if (changed) stats.FixedCells++;
            }
            return stats;
        }

        private static ThingDef NaturalRockDefAt(Map map, IntVec3 cell)
        {
            var edifice = cell.GetEdifice(map);
            if (edifice == null || edifice.def == null) return null;
            var building = edifice.def.building;
            return building != null && building.isNaturalRock ? edifice.def : null;
        }

        private static bool ApplyNaturalRock(Map map, IntVec3 cell, ThingDef targetRock, out bool skipped)
        {
            skipped = false;
            var existing = cell.GetEdifice(map);
            var selfRock = existing != null && existing.def != null && existing.def.building != null
                           && existing.def.building.isNaturalRock
                ? existing.def
                : null;
            if (ReferenceEquals(selfRock, targetRock)) return false;

            // B3：只允许在“没有 pawn/植物/物品/污物/非自然 edifice/其它 thing”的干净格做岩体写入。
            // 自身自然岩允许作为待替换/待移除的 existing；其余任何 thing 都跳过 rock 写入（terrain/roof 仍对齐）。
            var allowedExisting = selfRock != null ? existing : null;
            if (HasOtherThings(map, cell, allowedExisting))
            {
                skipped = true;
                return false;
            }

            if (targetRock == null)
            {
                if (selfRock != null && existing != null)
                {
                    existing.Destroy(DestroyMode.Vanish);
                    return true;
                }
                return false;
            }
            if (selfRock != null)
            {
                existing?.Destroy(DestroyMode.Vanish);
                // 销毁后若仍出现其它 thing（极端情况）则不放置；否则安全放置。
                if (HasOtherThings(map, cell, null))
                {
                    skipped = true;
                    return false;
                }
                SpawnNaturalRock(map, cell, targetRock);
                return true;
            }
            // 本图无自然岩且无任何其它 thing（HasOtherThings 已过）：安全放置。
            SpawnNaturalRock(map, cell, targetRock);
            return true;
        }

        private static bool HasOtherThings(Map map, IntVec3 cell, Thing allowedExisting)
        {
            if (map == null || !cell.InBounds(map)) return true;
            var list = map.thingGrid?.ThingsListAt(cell);
            if (list == null) return false;
            for (var i = 0; i < list.Count; i++)
            {
                var thing = list[i];
                if (thing == null || thing.Destroyed) continue;
                if (allowedExisting != null && ReferenceEquals(thing, allowedExisting)) continue;
                return true;
            }
            return false;
        }

        /// <summary>干净空格才调用：不 wipe、不走 ThingDef 带 wipe 的 Spawn 入口，按读档恢复语义 Spawn。</summary>
        private static void SpawnNaturalRock(Map map, IntVec3 cell, ThingDef targetRock)
        {
            var thing = ThingMaker.MakeThing(targetRock);
            if (thing == null) return;
            GenSpawn.Spawn(thing, cell, map, Rot4.North, WipeMode.Vanish, respawningAfterLoad: true);
        }

        private static void EnsureWaterRef()
        {
            if (waterFieldResolved) return;
            waterFieldResolved = true;
            try { waterCellsRef = AccessTools.FieldRefAccess<TerrainGrid, HashSet<IntVec3>>("waterCells"); }
            catch { waterCellsRef = null; }
        }

        /// <summary>
        /// 安全写 terrain：直接改 topGrid（照 RE SeamOverride 复制区语义，避免 SetTerrain 的植物/污物/蓝图清理副作用），
        /// 并同步 waterCells/glow/color、标脏 Terrain 网格、刷新该格 perceived path cost。
        /// </summary>
        private static void WriteTerrainSafe(Map map, IntVec3 cell, TerrainDef oldTerrain, TerrainDef newTerrain)
        {
            var grid = map.terrainGrid;
            if (grid == null || newTerrain == null) return;
            var idx = map.cellIndices.CellToIndex(cell);
            if (idx < 0 || idx >= grid.topGrid.Length) return;
            grid.topGrid[idx] = newTerrain;
            if (grid.colorGrid != null && idx < grid.colorGrid.Length) grid.colorGrid[idx] = null;
            try
            {
                EnsureWaterRef();
                var water = waterCellsRef != null ? waterCellsRef.Invoke(grid) : null;
                if (water != null)
                {
                    if (oldTerrain != null && oldTerrain.IsWater) water.Remove(cell);
                    if (newTerrain.IsWater) water.Add(cell);
                }
            }
            catch
            {
            }
            try
            {
                if (oldTerrain != null && oldTerrain.glowRadius > 0f) map.glowGrid.DeregisterTerrain(cell);
                if (newTerrain.glowRadius > 0f) map.glowGrid.RegisterTerrain(cell);
            }
            catch
            {
            }
            try
            {
                map.mapDrawer.MapMeshDirty(cell, MapMeshFlagDefOf.Terrain,
                    regenAdjacentCells: true, regenAdjacentSections: false);
            }
            catch
            {
            }
            try { map.pathing.RecalculatePerceivedPathCostAt(cell); }
            catch
            {
            }
            try { map.fertilityGrid?.Drawer?.SetDirty(); }
            catch
            {
            }
        }

        private static void ReportFailure(string where, Exception ex)
        {
            if (failureReports++ >= 3) return;
            try { Log.Warning("[RimExodus.Borderless] seam margin repair " + where + " failed: " + ex.Message); }
            catch
            {
            }
        }
    }

    [HarmonyPatch(typeof(Map), nameof(Map.FinalizeInit))]
    internal static class Patch_SeamMarginRepair_FinalizeInit
    {
        private static void Postfix(Map __instance) => SeamMarginRepair.OnMapFinalized(__instance);
    }

    [HarmonyPatch(typeof(Game), nameof(Game.UpdatePlay))]
    internal static class Patch_SeamMarginRepair_Flush
    {
        [HarmonyPriority(Priority.First)]
        private static void Prefix() => SeamMarginRepair.TryFlush();
    }
}