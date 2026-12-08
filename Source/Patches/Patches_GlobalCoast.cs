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
using Verse.Noise;

namespace RimExodusBorderless
{
    /// <summary>
    /// 全球海岸线（2026-12-08，Phase 2）：把 `CoastalEdgeFill` 的 Perlin 位移改成「世界种子 + 世界坐标」。
    ///
    /// 【问题】上游 `Source/Generation/CoastalEdgeFill.cs`（**上游文件，本地不改**，见 AGENTS §2.5）
    /// 里两处让相邻两张图各长各的海岸线：
    ///   1. `var seedA = Rand.Int; var seedB = Rand.Int + 1;` —— 每张图随机；
    ///   2. `dispX.GetValue(cellCenter)` —— `cellCenter` 是**本图本地坐标**。
    /// 位移幅度 `mapSize * 0.04f`（250 图约 ±10 格），而接缝带只抄 3 圈 + 过渡带第一圈，
    /// 抄不回 10 格的差 → 带内是 A 的海岸线、带外是 B 自己的，带边界处断裂。
    ///
    /// 【做法】Prefix 接管 `CoastalEdgeFill.Apply(Map, PlanetTile)`（`return false` 取代原方法），
    /// 逻辑逐行镜像上游，只改上面两处：
    ///   1. 种子从**世界种子**派生（`DeterministicWorldGen.WorldSeed()`，同一世界内所有图一致）；
    ///   2. 噪声采样点用**世界坐标** = `本地格中心 + SeamlessMapData.TileOrigin(map)`
    ///      （与 `Patches_DeterministicWorldGen` 对 elevation/fertility 用的是同一套公式）。
    /// 这样两图在同一世界位置取到同一个噪声值 ⇒ 位移量相同 ⇒ 海岸线在世界空间对齐，
    /// 剩下只有"到海洋边的距离"在多边形取整上 ≤1 格的差，接缝带足以吸收。
    ///
    /// 【为什么是 Prefix 重写而不是 Transpiler】两处差异都要显式可读、可 A/B、失败可整体让位；
    /// Transpiler 改 IL 在这两处（局部变量 + 两处调用点）比镜像更难验证。代价是上游这 80 行逻辑
    /// 在本文件里有一份镜像——**上游改动时要同步本文件**（`Source/Generation/CoastalEdgeFill.cs`
    /// @ upstream 7946759）。上游若再改阈值/海洋边判定，本文件是唯一的漂移点。
    ///
    /// 【让位条件】总开关关 / `deterministicCoast` 关 / WorldRaster 激活 / 海洋补全地图 /
    /// 反射取不到 `SeamlessOceanMapSupport.Handles` / 几何异常 → 一律 `return true`，原方法照跑。
    /// 只影响**之后新生成**的地图；旧档不追溯。
    /// </summary>
    internal static class GlobalCoast
    {
        private const int CoastSeedSalt = 0x5EA1C0A5;

        private delegate List<Vector2> BuildPolygonFn(PlanetTile tile, int mapSize);

        private static BuildPolygonFn buildPolygon;
        private static Func<Map, bool> oceanHandled;
        private static string reflectionError;
        private static bool? worldRasterActive;

        private const int LogSalt = 0x0C0A57A1;

        internal static bool Active
        {
            get
            {
                if (!BorderlessSettings.MasterEnabled) return false;
                var settings = BorderlessMod.Settings;
                if (settings != null && !settings.deterministicCoast) return false;
                return !WorldRasterActive;
            }
        }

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
                }
                worldRasterActive = active;
                if (active)
                {
                    Log.Warning("[RimExodus.Borderless] global coast disabled: RimExodus.WorldRaster is active "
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
                Log.Warning("[RimExodus.Borderless] global coast not installed: " + reflectionError);
                return;
            }

            try
            {
                // 上游两个重载：Apply(Map,int) 与 Apply(Map,PlanetTile)（genStep 走后者）。
                var target = AccessTools.Method(typeof(CoastalEdgeFill), "Apply",
                    new[] { typeof(Map), typeof(PlanetTile) });
                if (target == null)
                {
                    Log.Warning("[RimExodus.Borderless] global coast target missing: CoastalEdgeFill.Apply(Map,PlanetTile)");
                    return;
                }
                harmony.Patch(target, prefix: new HarmonyMethod(
                    AccessTools.Method(typeof(GlobalCoast), nameof(Prefix))));
                Log.Message("[RimExodus.Borderless] global coast bound (CoastalEdgeFill.Apply).");
                WriteInstallMarker("global coast: bound=1/1");
            }
            catch (Exception ex)
            {
                Log.Warning("[RimExodus.Borderless] global coast bind failed: " + ex.Message);
                WriteInstallMarker("global coast: bind failed (" + ex.Message + ")");
            }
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
                var polygon = AccessTools.Method(typeof(SeamlessPolygonGeometry), "BuildPolygonVertices",
                    new[] { typeof(PlanetTile), typeof(int) });
                if (polygon == null)
                {
                    reflectionError = "SeamlessPolygonGeometry.BuildPolygonVertices(PlanetTile,int) not found";
                    return;
                }
                buildPolygon = (BuildPolygonFn)Delegate.CreateDelegate(typeof(BuildPolygonFn), polygon);

                // 内部类型：SeamlessOceanMapSupport.Handles(Map)（海洋本体由内置补全铺深海时让位）。
                var oceanType = AccessTools.TypeByName("RimExodus.SeamlessOceanMapSupport");
                var handles = oceanType == null ? null : AccessTools.Method(oceanType, "Handles", new[] { typeof(Map) });
                if (handles != null)
                    oceanHandled = (Func<Map, bool>)Delegate.CreateDelegate(typeof(Func<Map, bool>), handles);
                // Handles 取不到不算致命：运行时按"不属于海洋补全地图"处理并在入口拦一次。
            }
            catch (Exception ex)
            {
                reflectionError = "coast reflection failed: " + ex.Message;
            }
        }

        // ------------------------------------------------------------------
        // Prefix
        // ------------------------------------------------------------------

        /// <summary>返回 false = 已用全球海岸线逻辑取代原方法；返回 true = 原方法照跑。</summary>
        private static bool Prefix(Map map, PlanetTile worldTile)
        {
            if (!Active) return true;
            if (map == null || !worldTile.Valid) return true;
            if (oceanHandled == null) return true; // 取不到海洋补全判定就不接管，避免踩到纯海图。

            try
            {
                if (oceanHandled(map)) return true;
                if (!ApplyGlobal(map, worldTile)) return true;
                return false;
            }
            catch (Exception ex)
            {
                // 已开始改写地形就不要再让原方法跑一遍（两套噪声会互相覆盖）；异常只记一次。
                Log.WarningOnce("[RimExodus.Borderless] global coast failed, keeping its partial result: " + ex.Message,
                    LogSalt);
                return false;
            }
        }

        /// <summary>镜像 upstream CoastalEdgeFill.Apply(Map, PlanetTile)，差异只有种子与采样坐标。</summary>
        private static bool ApplyGlobal(Map map, PlanetTile worldTile)
        {
            var settings = RimExodusMod.Settings;
            var deepRatio = settings?.coastalEdgeDeepWaterDistance ?? 0.15f;
            var shallowRatio = settings?.coastalEdgeShallowWaterDistance ?? 0.25f;
            var sandRatio = settings?.coastalEdgeBeachSandDistance ?? 0.35f;
            // 三档都关 = 上游语义里的"关闭海岸补铺"；交回原方法（它同样立即返回）。
            if (deepRatio <= 0f && shallowRatio <= 0f && sandRatio <= 0f) return false;
            if (shallowRatio < deepRatio) shallowRatio = deepRatio;
            if (sandRatio < shallowRatio) sandRatio = shallowRatio;

            var mapSize = map.Size.x;
            var deepThreshold = deepRatio * mapSize;
            var shallowThreshold = shallowRatio * mapSize;
            var sandThreshold = sandRatio * mapSize;

            var verts = buildPolygon(worldTile, mapSize);
            if (verts.Count < 3) return false;

            var worldNeighbors = new List<PlanetTile>();
            Find.WorldGrid.GetTileNeighbors(worldTile, worldNeighbors);

            var oceanEdges = new List<(Vector2 v0, Vector2 v1)>();
            for (var j = 0; j < verts.Count && j < worldNeighbors.Count; j++)
            {
                var neighborTile = Find.WorldGrid[worldNeighbors[j]];
                if (neighborTile.PrimaryBiome == BiomeDefOf.Ocean)
                {
                    oceanEdges.Add((verts[j], verts[(j + 1) % verts.Count]));
                }
            }
            if (oceanEdges.Count == 0)
            {
                // 内陆地块：仍然记一行，用来区分「没接管」和「接管了但没有海洋边」。
                DumpSummary(worldTile, map, 0, deepThreshold, shallowThreshold, sandThreshold, 0, 0, 0,
                    map.Parent is MapParent_SeamlessTile inlandParent ? inlandParent.tileOrigin : Vector2.zero,
                    0, 0, "inland");
                return false;
            }

            var dispFreq = 0.02f;
            var dispStrength = mapSize * 0.04f;
            // 差异 ①：种子从世界种子派生（同一世界所有图同一条噪声）。
            var seedBase = DeterministicWorldGen.WorldSeed() ^ CoastSeedSalt;
            var seedA = seedBase & 0x7FFFFFFF;
            var seedB = (seedBase ^ 0x1B3D5F) & 0x7FFFFFFF;
            if (seedB == seedA) seedB = seedA == 0 ? 1 : seedA + 1;
            var dispX = new Perlin(dispFreq, 2.0, 0.5, 4, seedA, QualityMode.Medium);
            var dispZ = new Perlin(dispFreq, 2.0, 0.5, 4, seedB, QualityMode.Medium);

            // 差异 ②：采样坐标全球化。tileOrigin 是 RE 的每图全局原点（家园 (0,0)，邻图沿邻居链累加）。
            var origin = map.Parent is MapParent_SeamlessTile parent ? parent.tileOrigin : Vector2.zero;

            var terrainGrid = map.terrainGrid;
            var size = map.Size;
            var deepCount = 0;
            var shallowCount = 0;
            var sandCount = 0;

            for (var x = 0; x < size.x; x++)
            {
                for (var z = 0; z < size.z; z++)
                {
                    var cell = new IntVec3(x, 0, z);
                    var cellCenter = new Vector2(x + 0.5f, z + 0.5f);

                    var dMin = float.MaxValue;
                    for (var i = 0; i < oceanEdges.Count; i++)
                    {
                        var d = SeamlessPolygonGeometry.DistanceToEdge(cellCenter, oceanEdges[i].v0, oceanEdges[i].v1);
                        if (d < dMin) dMin = d;
                    }

                    // 世界坐标（本地格中心 + tileOrigin）；距离仍用本地坐标（差 ≤1 格，带能吸收）。
                    var worldPoint = cellCenter + origin;
                    var offsetX = (float)dispX.GetValue(worldPoint);
                    var offsetZ = (float)dispZ.GetValue(worldPoint);
                    var displaced = dMin + (offsetX + offsetZ) * dispStrength * 0.5f;

                    TerrainDef coastDef = null;
                    if (displaced < deepThreshold)
                    {
                        coastDef = MapGenUtility.DeepOceanWaterTerrainAt(cell, map);
                    }
                    else if (displaced < shallowThreshold)
                    {
                        coastDef = MapGenUtility.ShallowOceanWaterTerrainAt(cell, map);
                    }
                    else if (displaced < sandThreshold && MapGenUtility.ShouldGenerateBeachSand(cell, map))
                    {
                        coastDef = MapGenUtility.BeachTerrainAt(cell, map);
                    }

                    if (coastDef == null) continue;

                    var current = cell.GetTerrain(map);
                    if (current == null) continue;
                    if (current == coastDef) continue;

                    // 覆盖判定与上游一致：非 Stone 可覆盖；Stone 仅当"无 edifice 且新地形是水"才覆盖。
                    if (current.categoryType == TerrainDef.TerrainCategoryType.Stone
                        && !(cell.GetEdifice(map) == null && coastDef.IsWater))
                    {
                        continue;
                    }

                    terrainGrid.SetTerrain(cell, coastDef);
                    if (coastDef.IsWater)
                    {
                        if (displaced < deepThreshold) deepCount++;
                        else shallowCount++;
                    }
                    else sandCount++;
                }
            }

            DumpSummary(worldTile, map, oceanEdges.Count, deepThreshold, shallowThreshold, sandThreshold,
                deepCount, shallowCount, sandCount, origin, seedA, seedB);
            return true;
        }

        /// <summary>dev 探针输出（`%TEMP%\rex-coast` 门控）：不刷 Log.Message。</summary>
        private static void DumpSummary(PlanetTile worldTile, Map map, int oceanEdges, float deep, float shallow,
            float sand, int deepCells, int shallowCells, int sandCells, Vector2 origin,
            int seedA, int seedB, string tag = null)
        {
            try
            {
                var flag = Path.Combine(Path.GetTempPath(), "rex-coast");
                if (!File.Exists(flag)) return;
                var path = Path.Combine(Path.GetTempPath(), "rex-coast.txt");
                File.AppendAllText(path, "[global" + (tag != null ? ":" + tag : "") + "] wt=" + worldTile.tileId
                    + " map=" + map.uniqueID
                    + " origin=" + origin.x.ToString("F1") + "," + origin.y.ToString("F1")
                    + " seedA=" + seedA + " seedB=" + seedB
                    + " oceanEdges=" + oceanEdges
                    + " deep=" + deep.ToString("F1") + " shallow=" + shallow.ToString("F1")
                    + " sand=" + sand.ToString("F1")
                    + " deepCells=" + deepCells + " shallowCells=" + shallowCells + " sandCells=" + sandCells
                    + "\n");
            }
            catch
            {
            }
        }
    }
}
