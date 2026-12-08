// dev-only：发布构建用 `#if RIMEXODUS_DEV_PROBES` 排除（构建时 -p:DevProbes=true 才编进来）。
#if RIMEXODUS_DEV_PROBES
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RimExodus;
using RimWorld;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// **dev-only** 接缝内容一致性 dump（`%TEMP%\rex-seamdump` 存在时，每 300 帧写一次 `%TEMP%\rex-seamdump.txt`）。
    ///
    /// 【为什么比较 base snapshot】两张图的六边形多边形是**互斥**的（每个世界格只属于一张图），
    /// 活地形在对方多边形内被裁成 void，没法逐格比。RimExodus 在 389 裁 void 之前为每张图保留了
    /// **完整方形的基础快照**（terrain/building/roof），它才是"同一世界位置上两张图各自生成了什么"。
    /// 所以这里按 `local = hostCell - offset` 映射，比较两张图快照在重叠区的逐格内容。
    ///
    /// 输出每个邻居一行：terrain compared/same/diff/diffPct、rock same/diff + 3 个样例。
    /// 判据：世界坐标确定性生成开启后，diffPct 应显著低于关闭时（至少高度决定的地形/海岸线要一致）。
    /// </summary>
    internal static class SeamTerrainDump
    {
        private static readonly string FlagPath = Path.Combine(Path.GetTempPath(), "rex-seamdump");
        private static readonly string OutPath = Path.Combine(Path.GetTempPath(), "rex-seamdump.txt");
        private static int lastFrame = -9999;
        private static readonly List<SeamlessTileGraph.NeighborInfo> neighbors =
            new List<SeamlessTileGraph.NeighborInfo>();

        private static Type mapDataType;
        private static MethodInfo terrainSnapshotMethod;
        private static MethodInfo buildingSnapshotMethod;

        internal static void Install(Harmony harmony)
        {
            try
            {
                var target = AccessTools.Method(typeof(CameraDriver), nameof(CameraDriver.Update));
                if (target == null) return;
                harmony.Patch(target, postfix: new HarmonyMethod(AccessTools.Method(typeof(SeamTerrainDump), nameof(Postfix))));

                mapDataType = AccessTools.TypeByName("RimExodus.SeamlessMapData");
                if (mapDataType != null)
                {
                    terrainSnapshotMethod = AccessTools.Method(mapDataType, "GetBaseTerrainSnapshot", new[] { typeof(Map) });
                    buildingSnapshotMethod = AccessTools.Method(mapDataType, "GetBaseBuildingSnapshot", new[] { typeof(Map) });
                }
            }
            catch (Exception error)
            {
                Log.Warning("[RimExodus.Borderless] seam terrain dump not installed: " + error.Message);
            }
        }

        private static void Postfix()
        {
            if (UnityEngine.Time.frameCount - lastFrame < 300) return;
            lastFrame = UnityEngine.Time.frameCount;
            try
            {
                if (!File.Exists(FlagPath)) return;
                Dump();
            }
            catch (Exception error)
            {
                try { File.AppendAllText(OutPath, "dump failed: " + error.Message + "\n"); } catch { }
            }
        }

        private static TerrainDef[] Snapshot(Map map, MethodInfo method)
        {
            if (map == null || method == null) return null;
            try { return method.Invoke(null, new object[] { map }) as TerrainDef[]; }
            catch { return null; }
        }

        /// <summary>Waves 的岸线只看 ocean 类地形（深/浅海），湖/河不画海沫；这里用同一口径。</summary>
        private static bool IsOcean(TerrainDef terrain)
        {
            if (terrain == null) return false;
            var name = terrain.defName;
            return name != null && name.IndexOf("Ocean", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>岩石类地形（Granite_Rough 等）单独统计：它们的差异是岩石种类，不是贴片。</summary>
        private static bool IsRock(TerrainDef terrain)
        {
            if (terrain == null) return false;
            var name = terrain.defName;
            return name != null && name.EndsWith("_Rough", StringComparison.OrdinalIgnoreCase);
        }

        private static ThingDef[] BuildingSnapshot(Map map)
        {
            if (map == null || buildingSnapshotMethod == null) return null;
            try { return buildingSnapshotMethod.Invoke(null, new object[] { map }) as ThingDef[]; }
            catch { return null; }
        }

        private static void Dump()
        {
            var host = Find.CurrentMap;
            if (host == null || host.Disposed) return;
            var hostTile = host.Tile;
            if (!hostTile.Valid) return;

            neighbors.Clear();
            SeamlessTileGraph.PopulateNeighbors(host, neighbors);

            var sb = new StringBuilder();
            var water = 0;
            try
            {
                foreach (var cell in host.AllCells)
                {
                    var t = host.terrainGrid.TerrainAt(cell);
                    if (t != null && t.IsWater) water++;
                }
            }
            catch { }
            sb.Append("# seam snapshot dump t=").Append(UnityEngine.Time.realtimeSinceStartup.ToString("F1"))
              .Append(" host=").Append(host.uniqueID)
              .Append(" tile=").Append(hostTile.tileId)
              .Append(" water=").Append(water)
              .Append(" neighbours=").Append(neighbors.Count).Append(" biome=").Append(host.Biome?.defName ?? "null").Append('\n');

            var hostTerrain = Snapshot(host, terrainSnapshotMethod);
            var hostBuilding = BuildingSnapshot(host);
            if (hostTerrain == null)
            {
                sb.Append("host snapshot missing\n");
                File.WriteAllText(OutPath, sb.ToString());
                return;
            }

            var hostIndices = host.cellIndices;
            for (var n = 0; n < neighbors.Count; n++)
            {
                var nv = neighbors[n];
                var nb = nv.map;
                if (nb == null || nb.Disposed) continue;
                try
                {
                    var nbTerrain = Snapshot(nb, terrainSnapshotMethod);
                    var nbBuilding = BuildingSnapshot(nb);
                    if (nbTerrain == null)
                    {
                        sb.Append("nv=").Append(nb.uniqueID).Append(" snapshot missing\n");
                        continue;
                    }

                    var nbIndices = nb.cellIndices;
                    var tCompared = 0;
                    var tSame = 0;
                    var tDiff = 0;
                    var bCompared = 0;
                    var bSame = 0;
                    var bDiff = 0;
                    var waterComparison = 0;
                    var waterMismatch = 0;
                    var waterCell = new IntVec3(-1, 0, -1);
                    var oceanBoth = 0;
                    var oceanCell = new IntVec3(-1, 0, -1);
                    var tNoRock = 0;
                    var tNoRockDiff = 0;
                    var samples = new List<string>(4);

                    foreach (var cell in host.AllCells)
                    {
                        var local = new IntVec3(cell.x - nv.offset.x, 0, cell.z - nv.offset.z);
                        if (!local.InBounds(nb)) continue;
                        var hi = hostIndices.CellToIndex(cell);
                        var ni = nbIndices.CellToIndex(local);
                        if (hi < 0 || hi >= hostTerrain.Length || ni < 0 || ni >= nbTerrain.Length) continue;
                        var a = hostTerrain[hi];
                        var b = nbTerrain[ni];
                        if (a == null || b == null) continue;
                        tCompared++;
                        var isWater = a.IsWater || b.IsWater;
                        if (isWater)
                        {
                            waterComparison++;
                            if (waterCell.x < 0) waterCell = cell;
                        }
                        // 海岸 diff：两侧"水/陆"分类不一致的格（Phase 2 的直接判据）。
                        if (a.IsWater != b.IsWater) waterMismatch++;
                        if (IsOcean(a) && IsOcean(b))
                        {
                            oceanBoth++;
                            if (oceanCell.x < 0) oceanCell = cell;
                        }
                        if (a == b) tSame++;
                        else
                        {
                            tDiff++;
                            if (samples.Count < 3)
                                samples.Add("  tdiff@" + cell.x + "," + cell.z + " host=" + a.defName + " nb=" + b.defName);
                        }
                        if (!IsRock(a) && !IsRock(b))
                        {
                            tNoRock++;
                            if (a != b) tNoRockDiff++;
                        }

                        if (hostBuilding != null && nbBuilding != null && hi < hostBuilding.Length && ni < nbBuilding.Length)
                        {
                            var ba = hostBuilding[hi];
                            var bb = nbBuilding[ni];
                            bCompared++;
                            if (ba == bb) bSame++;
                            else
                            {
                                bDiff++;
                                if (samples.Count < 3)
                                    samples.Add("  bdiff@" + cell.x + "," + cell.z + " host=" + (ba?.defName ?? "null") + " nb=" + (bb?.defName ?? "null"));
                            }
                        }
                    }

                    var tp = tCompared > 0 ? tDiff * 100.0 / tCompared : 0.0;
                    var bp = bCompared > 0 ? bDiff * 100.0 / bCompared : 0.0;
                    sb.Append("nv=").Append(nb.uniqueID)
                      .Append(" biome=").Append(nb.Biome?.defName ?? "null")
                      .Append(" offset=").Append(nv.offset.x).Append(',').Append(nv.offset.z)
                      .Append(" terrain=").Append(tCompared).Append('/').Append(tSame).Append('/').Append(tDiff)
                      .Append(" tDiffPct=").Append(tp.ToString("F1"))
                      .Append(" waterSeam=").Append(waterComparison)
                      .Append(" waterDiff=").Append(waterMismatch)
                      .Append(" waterDiffPct=").Append((tCompared > 0 ? waterMismatch * 100.0 / tCompared : 0.0).ToString("F1"))
                      .Append(waterCell.x >= 0 ? " at=" + waterCell.x + "," + waterCell.z : "")
                      .Append(" oceanSeam=").Append(oceanBoth)
                      .Append(oceanCell.x >= 0 ? " oceanAt=" + oceanCell.x + "," + oceanCell.z : "")
                      .Append(" rock=").Append(bCompared).Append('/').Append(bSame).Append('/').Append(bDiff)
                      .Append(" bDiffPct=").Append(bp.ToString("F1"))
                      .Append(" nr=").Append(tNoRock).Append('/').Append(tNoRockDiff)
                      .Append(" nrDiffPct=").Append((tNoRock > 0 ? tNoRockDiff * 100.0 / tNoRock : 0.0).ToString("F1"))
                      .Append('\n');
                    for (var i = 0; i < samples.Count; i++) sb.Append(samples[i]).Append('\n');
                }
                catch (Exception error)
                {
                    sb.Append("nv=").Append(nb.uniqueID).Append(" dump failed: ").Append(error.Message).Append('\n');
                }
            }

            File.WriteAllText(OutPath, sb.ToString());
        }
    }
}
#endif
