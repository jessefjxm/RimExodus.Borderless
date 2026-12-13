using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RimExodus;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 海岸/接缝**生成期**取证探针（2026-12-13）。默认关闭，**只在门控文件存在时**才写任何字节。
    ///
    /// 【为什么要有它】现有日志只能回答"跑了没有 / 写了多少格"（`CoastalEdgeFill` 一行聚合 +
    /// `RimExodusLog.Generation` 门控；Borderless `GlobalCoast` 的 `%TEMP%\rex-coast` 也只有聚合数），
    /// **回答不了"哪一条海洋边被整条写成深水"**——缺的量见
    /// `docs/problems/2026-12-13-coastal-probe-gap-audit.md` §3：
    /// 每条边自己的 neighborTile / 顶点 / 阈值 / 写入前后地形计数 / Rand 复算种子 / 谁接管（RE 原生 vs GlobalCoast）。
    ///
    /// 【做什么】两个只读挂点（**只读 + 只写文件**，不改任何游戏状态）：
    /// 1. `CoastalEdgeFill.Apply(Map, PlanetTile)` 的 Prefix(priority 900) / Postfix：
    ///    - 按与 Apply **同一套几何**把全图每格归属到"最近的海洋边"（`edgeOf[]` + `dMin[]`）；
    ///    - BEGIN：每条海洋边的 neighbor/顶点/阈值、**写入前**该边的 Deep/Shallow/Sand/Other 计数；
    ///    - END：**写入后**同样的计数 + 该边实际被改写的格数（PRE/POST 逐格 diff，精确）；
    ///    - Rand：记录 Apply 入口的 `Rand.Seed`，并用 `Rand.PushState()` 空跑两次 `Rand.Int`
    ///      预测 RE 会抽到的 `seedA/seedB`（**不改状态**，PopState 还原）；GlobalCoast 路径不抽 Rand，
    ///      它用世界种子派生，两条都记。
    /// 2. `GenStep_SeamOverride.Generate`（order=392）的 Prefix/Postfix：
    ///    - 接缝带内被 392 改写的格数、同时刻已加载的全部地图（tile / tileOrigin / 是否 MapParent_SeamlessTile），
    ///      用来回答"392 抄了哪张邻图、offset 是多少、改了多少格"。
    ///
    /// 【输出】
    /// - `<savedatafolder>\rex-coast-probe.txt`：主报告（一次生成一个 BEGIN/END 块，追加写）。
    /// - `<savedatafolder>\rex-coast-probe.cells.txt`：逐格明细（门控文件里含 `cells=1` 才写）。
    ///   主报告写不出来时回落 `%TEMP%\rex-coast-probe.txt`（只打一行提示）。
    ///
    /// 【怎么开/关】见 `docs/problems/2026-12-13-coastal-probe-gap-audit.md` §4：
    /// 在 `-savedatafolder` 根目录 `New-Item rex-coast-probe.txt`（重启或等 ≤180 帧生效），
    /// 生成地图后读报告；关 = 删掉那个文件。
    ///
    /// 【纪律】不 `Log.Message`（dev 模式每条都会弹日志窗）；任何异常都吞掉并写一行 `error=`；
    /// 门控关时唯一的成本是每 180 帧一次 `File.Exists`，不碰地形、不改 Rand、不影响生成结果。
    /// </summary>
    internal static class CoastGenProbe
    {
        private const string GateName = "rex-coast-probe.txt";
        private const string ReportName = "rex-coast-probe.txt.report";
        private const string CellsName = "rex-coast-probe.cells.txt";

        /// <summary>Prefix 优先级：必须高于 GlobalCoast 的默认优先级，才能拿到"接管前"的真值。</summary>
        private const int PrePrefixPriority = 900;

        private static bool installed;
        private static bool gateOn;
        private static bool wantCells;
        private static int gateFrame = -99999;
        private static string outDir;
        private static bool warnedNoDir;

        // ---- 反射句柄（RE internal / RimWorld private）----
        private static MethodInfo buildPolygonPlanetTile;   // SeamlessPolygonGeometry.BuildPolygonVertices(PlanetTile,int)
        private static MethodInfo buildPolygonInt;          // SeamlessPolygonGeometry.BuildPolygonVertices(int,int)
        private static MethodInfo getMapWorldTile;          // SeamlessTileRegistry.GetMapWorldTile(Map)
        private static MethodInfo buildSeamBand;            // SeamlessPolygonGeometry.BuildSeamBand(PlanetTile,int)
        private static FieldInfo tmpGenStepsField;          // MapGenerator.tmpGenSteps
        private static MethodInfo getSeedPartMethod;        // MapGenerator.GetSeedPart (private static)
        private static bool reflectionDone;
        private static string reflectionError;

        // ---- 一次 Apply 的暂存 ----
        private sealed class EdgeInfo
        {
            internal int index;
            internal PlanetTile neighbor;
            internal string biomeName;
            internal bool ocean;
            internal Vector2 v0, v1;
            internal float length;
        }

        private sealed class Capture
        {
            internal Map map;
            internal PlanetTile worldTile;
            internal int mapSize;
            internal TerrainDef[] pre;
            internal int[] edgeOf;
            internal float[] dMin;
            internal List<EdgeInfo> edges;
            internal List<EdgeInfo> oceanEdges;
            internal float deepT, shallowT, sandT;
            internal float deepR, shallowR, sandR;
            internal int randSeed;
            internal int derivedRandSeed;
            internal int genStepIndex = -1;
            internal int effectiveSeedPart = -1;
            internal int predSeedA, predSeedB;
            internal string path;
            internal float startedAt;
        }

        private static readonly Dictionary<int, Capture> pending = new Dictionary<int, Capture>();
        private static readonly Dictionary<int, TerrainDef[]> seamPre = new Dictionary<int, TerrainDef[]>();
        private static readonly Dictionary<int, List<int>> seamCells = new Dictionary<int, List<int>>();

        // ------------------------------------------------------------------
        // 安装
        // ------------------------------------------------------------------

        internal static void Install(Harmony harmony)
        {
            if (installed) return;
            installed = true;
            try
            {
                var apply = AccessTools.Method(typeof(CoastalEdgeFill), "Apply",
                    new[] { typeof(Map), typeof(PlanetTile) });
                if (apply == null)
                {
                    Log.Warning("[RimExodus.Borderless] coast gen probe: CoastalEdgeFill.Apply(Map,PlanetTile) missing.");
                }
                else
                {
                    // priority 900：排在任何默认优先级的 Prefix 之前（GlobalCoast 的接管 Prefix 是默认优先级）。
                    harmony.Patch(apply,
                        prefix: new HarmonyMethod(
                            AccessTools.Method(typeof(CoastGenProbe), nameof(CoastPrefix))) { priority = PrePrefixPriority },
                        postfix: new HarmonyMethod(
                            AccessTools.Method(typeof(CoastGenProbe), nameof(CoastPostfix))));
                }

                var seamStep = AccessTools.Method(typeof(GenStep_SeamOverride), "Generate",
                    new[] { typeof(Map), typeof(GenStepParams) });
                if (seamStep == null)
                {
                    Log.Warning("[RimExodus.Borderless] coast gen probe: GenStep_SeamOverride.Generate missing.");
                }
                else
                {
                    harmony.Patch(seamStep,
                        prefix: new HarmonyMethod(
                            AccessTools.Method(typeof(CoastGenProbe), nameof(SeamPrefix))) { priority = PrePrefixPriority },
                        postfix: new HarmonyMethod(
                            AccessTools.Method(typeof(CoastGenProbe), nameof(SeamPostfix))));
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[RimExodus.Borderless] coast gen probe install failed: " + ex.Message);
            }
        }

        // ------------------------------------------------------------------
        // 门控
        // ------------------------------------------------------------------

        private static bool Gate()
        {
            try
            {
                var frame = Time.frameCount;
                if (Mathf.Abs(frame - gateFrame) < 180 && frame >= gateFrame) return gateOn;
                gateFrame = frame;

                var dir = SafeSaveDir();
                var on = false;
                var cells = false;
                var candidates = new List<string>();
                if (!string.IsNullOrEmpty(dir)) candidates.Add(Path.Combine(dir, GateName));
                candidates.Add(Path.Combine(Path.GetTempPath(), GateName));
                foreach (var c in candidates)
                {
                    if (!File.Exists(c)) continue;
                    on = true;
                    try
                    {
                        var text = File.ReadAllText(c);
                        if (text.IndexOf("cells=1", StringComparison.OrdinalIgnoreCase) >= 0) cells = true;
                    }
                    catch
                    {
                    }
                    if (!string.IsNullOrEmpty(dir)) outDir = dir;
                    break;
                }
                if (!on && !string.IsNullOrEmpty(dir)) outDir = dir;   // 门控开时优先 savedatafolder
                gateOn = on;
                wantCells = cells;
                return gateOn;
            }
            catch
            {
                return false;
            }
        }

        private static string SafeSaveDir()
        {
            try
            {
                var dir = GenFilePaths.SaveDataFolderPath;
                if (!string.IsNullOrEmpty(dir)) return dir;
            }
            catch
            {
            }
            return null;
        }

        private static void Emit(string fileName, string text, bool cellsFile = false)
        {
            if (cellsFile && !wantCells) return;
            try
            {
                var dir = outDir;
                if (!string.IsNullOrEmpty(dir))
                {
                    try
                    {
                        Directory.CreateDirectory(dir);
                        File.AppendAllText(Path.Combine(dir, fileName), text, Encoding.UTF8);
                        return;
                    }
                    catch (Exception e)
                    {
                        if (!warnedNoDir)
                        {
                            warnedNoDir = true;
                            Log.Warning("[RimExodus.Borderless] coast gen probe: savedatafolder write failed ("
                                        + e.Message + "), falling back to %TEMP%.");
                        }
                    }
                }
                File.AppendAllText(Path.Combine(Path.GetTempPath(), fileName), text, Encoding.UTF8);
            }
            catch
            {
            }
        }

        private static void EmitMain(string text) => Emit(ReportName, text);

        // ------------------------------------------------------------------
        // 反射
        // ------------------------------------------------------------------

        private static void EnsureReflection()
        {
            if (reflectionDone) return;
            reflectionDone = true;
            try
            {
                var poly = typeof(SeamlessPolygonGeometry);
                buildPolygonPlanetTile = AccessTools.Method(poly, "BuildPolygonVertices",
                    new[] { typeof(PlanetTile), typeof(int) });
                buildPolygonInt = AccessTools.Method(poly, "BuildPolygonVertices",
                    new[] { typeof(int), typeof(int) });
                buildSeamBand = AccessTools.Method(poly, "BuildSeamBand",
                    new[] { typeof(PlanetTile), typeof(int) });
                getMapWorldTile = AccessTools.Method(typeof(SeamlessTileRegistry), "GetMapWorldTile",
                    new[] { typeof(Map) });
                tmpGenStepsField = AccessTools.Field(typeof(MapGenerator), "tmpGenSteps");
                getSeedPartMethod = AccessTools.Method(typeof(MapGenerator), "GetSeedPart");
            }
            catch (Exception ex)
            {
                reflectionError = ex.Message;
            }
        }

        private static PlanetTile WorldTileOf(Map map)
        {
            try
            {
                EnsureReflection();
                if (getMapWorldTile == null) return default;
                var value = getMapWorldTile.Invoke(null, new object[] { map });
                return value is PlanetTile t ? t : default;
            }
            catch
            {
                return default;
            }
        }

        private static List<Vector2> Polygon(PlanetTile worldTile, int mapSize)
        {
            try
            {
                EnsureReflection();
                if (buildPolygonPlanetTile != null)
                    return buildPolygonPlanetTile.Invoke(null, new object[] { worldTile, mapSize }) as List<Vector2>;
                if (buildPolygonInt != null)
                    return buildPolygonInt.Invoke(null, new object[] { worldTile.tileId, mapSize }) as List<Vector2>;
            }
            catch (Exception ex)
            {
                reflectionError = ex.Message;
            }
            return null;
        }

        // ------------------------------------------------------------------
        // CoastalEdgeFill 探针
        // ------------------------------------------------------------------

        private static void CoastPrefix(Map map, PlanetTile worldTile)
        {
            try
            {
                if (map == null || !worldTile.Valid) return;
                if (!Gate()) return;
                EnsureReflection();

                var mapSize = map.Size.x;
                var verts = Polygon(worldTile, mapSize);
                if (verts == null || verts.Count < 3) return;

                var neighborTiles = new List<PlanetTile>();
                Find.WorldGrid.GetTileNeighbors(worldTile, neighborTiles);

                var edges = new List<EdgeInfo>(verts.Count);
                var ocean = new List<EdgeInfo>(verts.Count);
                for (var j = 0; j < verts.Count; j++)
                {
                    var info = new EdgeInfo
                    {
                        index = j,
                        v0 = verts[j],
                        v1 = verts[(j + 1) % verts.Count],
                        ocean = false,
                        biomeName = "-",
                        neighbor = default,
                    };
                    info.length = Vector2.Distance(info.v0, info.v1);
                    if (j < neighborTiles.Count)
                    {
                        info.neighbor = neighborTiles[j];
                        try
                        {
                            var biome = Find.WorldGrid[info.neighbor].PrimaryBiome;
                            info.biomeName = biome != null ? biome.defName : "-";
                            info.ocean = biome == BiomeDefOf.Ocean;
                        }
                        catch
                        {
                        }
                    }
                    edges.Add(info);
                    if (info.ocean) ocean.Add(info);
                }

                var settings = RimExodusMod.Settings;
                var deepR = settings?.coastalEdgeDeepWaterDistance ?? 0.15f;
                var shallowR = settings?.coastalEdgeShallowWaterDistance ?? 0.25f;
                var sandR = settings?.coastalEdgeBeachSandDistance ?? 0.35f;
                var deepT = deepR * mapSize;
                var shallowT = shallowR * mapSize;
                var sandT = sandR * mapSize;

                var cap = new Capture
                {
                    map = map,
                    worldTile = worldTile,
                    mapSize = mapSize,
                    edges = edges,
                    oceanEdges = ocean,
                    deepT = deepT,
                    shallowT = shallowT,
                    sandT = sandT,
                    deepR = deepR,
                    shallowR = shallowR,
                    sandR = sandR,
                    startedAt = Time.realtimeSinceStartup,
                };

                cap.pre = map.terrainGrid.topGrid != null ? (TerrainDef[])map.terrainGrid.topGrid.Clone() : null;

                // 每格归属到最近的海洋边（与 Apply 同一套 DistanceToEdge），无海洋边则不归属（-1）。
                var cells = map.cellIndices.NumGridCells;
                cap.edgeOf = new int[cells];
                cap.dMin = new float[cells];
                for (var i = 0; i < cells; i++) { cap.edgeOf[i] = -1; cap.dMin[i] = float.MaxValue; }
                if (ocean.Count > 0)
                {
                    for (var x = 0; x < mapSize; x++)
                    {
                        for (var z = 0; z < mapSize; z++)
                        {
                            var idx = map.cellIndices.CellToIndex(new IntVec3(x, 0, z));
                            var center = new Vector2(x + 0.5f, z + 0.5f);
                            var best = -1;
                            var bestD = float.MaxValue;
                            for (var k = 0; k < ocean.Count; k++)
                            {
                                var d = SeamlessPolygonGeometry.DistanceToEdge(center, ocean[k].v0, ocean[k].v1);
                                if (d < bestD) { bestD = d; best = k; }
                            }
                            cap.edgeOf[idx] = best;
                            cap.dMin[idx] = bestD;
                        }
                    }
                }

                // Rand 复算：记录入口状态，并用 PushState 空跑两次 Int 预测 RE 会抽到的 seedA/seedB。
                // `Rand.Seed` 是只写属性 ⇒ 反射读 state.seed；取不到就用 genStep 公式现算（两者应当相等）。
                cap.randSeed = ReadRandSeed();
                cap.derivedRandSeed = CoastStepSeed(map, out var stepIndex, out var effectiveSeedPart);
                cap.genStepIndex = stepIndex;
                cap.effectiveSeedPart = effectiveSeedPart;
                try
                {
                    Rand.PushState();
                    try
                    {
                        cap.predSeedA = Rand.Int;
                        cap.predSeedB = Rand.Int + 1;
                    }
                    finally
                    {
                        Rand.PopState();
                    }
                }
                catch
                {
                    cap.predSeedA = 0;
                    cap.predSeedB = 0;
                }

                // 谁接管：deterministicCoast 开 + 反射可用 + 非 WorldRaster ⇒ GlobalCoast 的 Prefix 会 return false。
                var detCoast = false;
                try { detCoast = BorderlessSettings.MasterEnabled && (BorderlessMod.Settings?.deterministicCoast ?? false); }
                catch
                {
                }
                cap.path = detCoast ? "borderless.global(intended)" : "re.native";

                pending[map.uniqueID] = cap;

                var sb = new StringBuilder();
                var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                sb.AppendLine();
                sb.AppendLine("########## " + now + "  map=" + map.uniqueID + " wt=" + worldTile.tileId + "  phase=BEGIN");
                sb.Append("surface=").Append(map.Parent != null ? map.Parent.GetType().Name : "-")
                  .Append(" mapSize=").Append(mapSize)
                  .Append(" mapSeed=").Append(SafeMapSeed(map))
                  .Append(" worldSeed=").Append(Find.World != null ? Find.World.info.Seed.ToString(CultureInfo.InvariantCulture) : "-")
                  .Append(" seedString=").Append(OneLine(Find.World != null ? Find.World.info.seedString : "-"))
                  .AppendLine();
                sb.Append("planetCoverage=").Append(Find.World != null ? Find.World.info.planetCoverage.ToString("0.###", CultureInfo.InvariantCulture) : "-")
                  .Append(" pollution=").Append(Find.World != null ? Find.World.info.pollution.ToString("0.###", CultureInfo.InvariantCulture) : "-")
                  .Append(" tileLayer=").Append(worldTile.Layer.LayerID)
                  .Append(" tileHash=").Append(worldTile.GetHashCode())
                  .AppendLine();
                sb.Append("tileOrigin=").Append(OriginOf(map))
                  .Append(" randSeedAtApply=").Append(cap.randSeed)
                  .Append(" derivedRandSeed=").Append(cap.derivedRandSeed)
                  .Append(" genStepIndex=").Append(cap.genStepIndex)
                  .Append(" effectiveSeedPart=").Append(cap.effectiveSeedPart)
                  .Append(" predictedSeedA=").Append(cap.predSeedA)
                  .Append(" predictedSeedB=").Append(cap.predSeedB)
                  .Append(" path=").Append(cap.path)
                  .AppendLine();
                sb.Append("thresholds deep=").Append(F1(deepT)).Append('(').Append(F2(deepR)).Append(')')
                  .Append(" shallow=").Append(F1(shallowT)).Append('(').Append(F2(shallowR)).Append(')')
                  .Append(" sand=").Append(F1(sandT)).Append('(').Append(F2(sandR)).Append(')')
                  .Append(" oceanEdges=").Append(ocean.Count).Append('/').Append(edges.Count)
                  .AppendLine();
                sb.Append("gensteps=").Append(GenStepChain(map)).AppendLine();
                sb.Append("neighborMaps=").Append(NeighborMaps()).AppendLine();

                for (var k = 0; k < ocean.Count; k++)
                {
                    var e = ocean[k];
                    sb.Append("edge").Append(k)
                      .Append(" polyEdge=").Append(e.index)
                      .Append(" neighborTile=").Append(e.neighbor.Valid ? e.neighbor.tileId.ToString(CultureInfo.InvariantCulture) : "-")
                      .Append(" biome=").Append(e.biomeName)
                      .Append(" v0=").Append(Pt(e.v0))
                      .Append(" v1=").Append(Pt(e.v1))
                      .Append(" len=").Append(F1(e.length))
                      .Append(" pre=").Append(CountFor(cap, k))
                      .AppendLine();
                }

                EmitMain(sb.ToString());
            }
            catch (Exception ex)
            {
                try { EmitMain("error=CoastPrefix " + ex.GetType().Name + ": " + OneLine(ex.Message) + "\n"); } catch { }
            }
        }

        private static void CoastPostfix(Map map, PlanetTile worldTile)
        {
            try
            {
                if (map == null || !worldTile.Valid) return;
                if (!Gate()) return;
                if (!pending.TryGetValue(map.uniqueID, out var cap)) return;
                pending.Remove(map.uniqueID);
                if (cap.pre == null || cap.edgeOf == null) return;

                var post = map.terrainGrid.topGrid;
                var cells = map.cellIndices.NumGridCells;

                var writesPerEdge = new int[cap.oceanEdges.Count];
                var changed = 0;
                var detail = wantCells ? new StringBuilder() : null;
                if (detail != null)
                    detail.AppendLine("# " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                                      + " map=" + map.uniqueID + " wt=" + worldTile.tileId
                                      + "  cols: x z edge dMin preDef postDef");
                if (post != null)
                {
                    for (var i = 0; i < cells && i < post.Length && i < cap.pre.Length; i++)
                    {
                        if (ReferenceEquals(post[i], cap.pre[i])) continue;
                        changed++;
                        var e = cap.edgeOf[i];
                        if (e >= 0 && e < writesPerEdge.Length) writesPerEdge[e]++;
                        if (detail != null)
                        {
                            var c = map.cellIndices.IndexToCell(i);
                            detail.Append(c.x).Append(' ').Append(c.z).Append(' ').Append(e).Append(' ')
                                  .Append(F1(cap.dMin[i])).Append(' ')
                                  .Append(cap.pre[i] != null ? cap.pre[i].defName : "null").Append(' ')
                                  .Append(post[i] != null ? post[i].defName : "null").AppendLine();
                        }
                    }
                }

                var sb = new StringBuilder();
                sb.Append("phase=END map=").Append(map.uniqueID).Append(" wt=").Append(worldTile.tileId)
                  .Append(" changedCellsTotal=").Append(changed)
                  .Append(" elapsedMs=").Append(((Time.realtimeSinceStartup - cap.startedAt) * 1000f).ToString("F0", CultureInfo.InvariantCulture))
                  .AppendLine();
                for (var k = 0; k < cap.oceanEdges.Count; k++)
                {
                    var e = cap.oceanEdges[k];
                    sb.Append("edge").Append(k)
                      .Append(" polyEdge=").Append(e.index)
                      .Append(" neighborTile=").Append(e.neighbor.Valid ? e.neighbor.tileId.ToString(CultureInfo.InvariantCulture) : "-")
                      .Append(" post=").Append(CountFor(cap, k))
                      .Append(" writes=").Append(writesPerEdge[k])
                      .AppendLine();
                }
                sb.AppendLine("########## end map=" + map.uniqueID);
                EmitMain(sb.ToString());

                if (detail != null) Emit(CellsName, detail.ToString(), true);
            }
            catch (Exception ex)
            {
                try { EmitMain("error=CoastPostfix " + ex.GetType().Name + ": " + OneLine(ex.Message) + "\n"); } catch { }
            }
        }

        /// <summary>某条海洋边范围内的地形计数（deep/shallow/sand/other/cells）。</summary>
        private static string CountFor(Capture cap, int edgeIndex)
        {
            try
            {
                var grid = cap.map.terrainGrid.topGrid;
                if (grid == null) return "deep=- shallow=- sand=- other=- cells=-";
                var deep = 0;
                var shallow = 0;
                var sand = 0;
                var other = 0;
                var total = 0;
                var limit = cap.sandT;
                for (var i = 0; i < cap.edgeOf.Length && i < grid.Length; i++)
                {
                    if (cap.edgeOf[i] != edgeIndex) continue;
                    if (cap.dMin[i] > limit) continue;   // 只数可能被铺到的带内格
                    total++;
                    var def = grid[i];
                    if (def == null) { other++; continue; }
                    if (def.IsWater)
                    {
                        if (def.defName.IndexOf("Deep", StringComparison.OrdinalIgnoreCase) >= 0) deep++;
                        else shallow++;
                    }
                    else if (def.defName.IndexOf("Sand", StringComparison.OrdinalIgnoreCase) >= 0) sand++;
                    else other++;
                }
                return "deep=" + deep + " shallow=" + shallow + " sand=" + sand + " other=" + other + " cells=" + total;
            }
            catch
            {
                return "deep=? shallow=? sand=? other=? cells=?";
            }
        }

        // ------------------------------------------------------------------
        // 392（SeamOverride）探针
        // ------------------------------------------------------------------

        private static void SeamPrefix(Map map, GenStepParams parms)
        {
            try
            {
                if (map == null) return;
                if (!Gate()) return;
                EnsureReflection();

                var worldTile = WorldTileOf(map);
                if (!worldTile.Valid) return;

                List<int> cells = null;
                try
                {
                    if (buildSeamBand != null)
                    {
                        var band = buildSeamBand.Invoke(null, new object[] { worldTile, map.Size.x });
                        var bandCells = AccessTools.Property(band?.GetType(), "Band")?.GetValue(band)
                                        ?? AccessTools.Field(band?.GetType(), "Band")?.GetValue(band);
                        if (bandCells is IEnumerable<IntVec3> seq)
                        {
                            cells = new List<int>();
                            foreach (var c in seq) cells.Add(map.cellIndices.CellToIndex(c));
                        }
                    }
                }
                catch (Exception ex)
                {
                    reflectionError = "band: " + ex.Message;
                }

                if (cells == null)
                {
                    // 取不到接缝带就退化成全图（更慢但不会漏，62500 格一次生成只有一回）。
                    cells = new List<int>(map.cellIndices.NumGridCells);
                    for (var i = 0; i < map.cellIndices.NumGridCells; i++) cells.Add(i);
                }

                var grid = map.terrainGrid.topGrid;
                if (grid == null) return;
                var snapshot = new TerrainDef[grid.Length];
                Array.Copy(grid, snapshot, grid.Length);
                seamPre[map.uniqueID] = snapshot;
                seamCells[map.uniqueID] = cells;
            }
            catch (Exception ex)
            {
                try { EmitMain("error=SeamPrefix " + ex.GetType().Name + ": " + OneLine(ex.Message) + "\n"); } catch { }
            }
        }

        private static void SeamPostfix(Map map, GenStepParams parms)
        {
            try
            {
                if (map == null) return;
                if (!Gate()) return;
                if (!seamPre.TryGetValue(map.uniqueID, out var pre)) return;
                seamPre.Remove(map.uniqueID);
                seamCells.TryGetValue(map.uniqueID, out var cells);
                seamCells.Remove(map.uniqueID);

                var grid = map.terrainGrid.topGrid;
                if (grid == null || pre == null) return;

                var changed = 0;
                var toWater = 0;
                var fromWater = 0;
                var toVoid = 0;
                if (cells != null)
                {
                    for (var k = 0; k < cells.Count; k++)
                    {
                        var i = cells[k];
                        if (i < 0 || i >= grid.Length || i >= pre.Length) continue;
                        if (ReferenceEquals(grid[i], pre[i])) continue;
                        changed++;
                        var a = pre[i];
                        var b = grid[i];
                        if (b != null && b.IsWater) toWater++;
                        if (a != null && a.IsWater && !(b != null && b.IsWater)) fromWater++;
                        if (b != null && b.defName.IndexOf("Void", StringComparison.OrdinalIgnoreCase) >= 0) toVoid++;
                    }
                }

                var sb = new StringBuilder();
                sb.Append("seam392 map=").Append(map.uniqueID)
                  .Append(" wt=").Append(WorldTileOf(map).tileId)
                  .Append(" bandCells=").Append(cells?.Count ?? -1)
                  .Append(" changed=").Append(changed)
                  .Append(" toWater=").Append(toWater)
                  .Append(" fromWater=").Append(fromWater)
                  .Append(" toVoid=").Append(toVoid)
                  .AppendLine();
                sb.Append("seam392.origin=").Append(OriginOf(map))
                  .Append(" loadedMaps=").Append(NeighborMaps())
                  .AppendLine();
                EmitMain(sb.ToString());
            }
            catch (Exception ex)
            {
                try { EmitMain("error=SeamPostfix " + ex.GetType().Name + ": " + OneLine(ex.Message) + "\n"); } catch { }
            }
        }

        // ------------------------------------------------------------------
        // 公用小工具
        // ------------------------------------------------------------------

        private static string GenStepChain(Map map)
        {
            try
            {
                var steps = StepList();
                if (steps == null) return "-";
                var baseSeed = SafeMapSeed(map);
                var sb = new StringBuilder();
                for (var i = 0; i < steps.Count; i++)
                {
                    var def = steps[i];
                    if (def?.genStep == null) continue;
                    var seedPart = def.genStep.SeedPart;
                    var count = 0;
                    for (var k = 0; k < i; k++)
                    {
                        var prev = steps[k];
                        if (prev?.genStep != null && prev.genStep.SeedPart == seedPart) count++;
                    }
                    var effective = seedPart + count;
                    if (sb.Length > 0) sb.Append(" | ");
                    sb.Append(i).Append(':').Append(def.defName)
                      .Append("(order=").Append(def.order)
                      .Append(",seedPart=").Append(seedPart)
                      .Append(",eff=").Append(effective)
                      .Append(",randSeed=").Append(Gen.HashCombineInt(baseSeed, effective)).Append(')');
                }
                return sb.Length == 0 ? "-" : sb.ToString();
            }
            catch (Exception ex)
            {
                return "unavailable(" + OneLine(ex.Message) + ")"
                       + (reflectionError != null ? " reflect=" + OneLine(reflectionError) : "");
            }
        }

        /// <summary>genStep 链（反射 `MapGenerator.tmpGenSteps` 的 def 列表）。</summary>
        private static List<GenStepDef> StepList()
        {
            try
            {
                EnsureReflection();
                if (tmpGenStepsField == null) return null;
                if (!(tmpGenStepsField.GetValue(null) is System.Collections.IList list)) return null;
                var result = new List<GenStepDef>(list.Count);
                for (var i = 0; i < list.Count; i++)
                {
                    var item = list[i];
                    if (item == null) { result.Add(null); continue; }
                    result.Add(AccessTools.Field(item.GetType(), "def")?.GetValue(item) as GenStepDef);
                }
                return result;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>`CoastalEdgeFill` 那一步的 Rand 种子（= baseSeed ⊕ 有效 SeedPart），并带回序号/SeedPart。</summary>
        private static int CoastStepSeed(Map map, out int stepIndex, out int effectiveSeedPart)
        {
            stepIndex = -1;
            effectiveSeedPart = -1;
            try
            {
                var steps = StepList();
                if (steps == null) return -1;
                var baseSeed = SafeMapSeed(map);
                for (var i = 0; i < steps.Count; i++)
                {
                    var def = steps[i];
                    if (def?.genStep == null) continue;
                    if (!(def.genStep is GenStep_CoastalEdgeFill)) continue;
                    var seedPart = def.genStep.SeedPart;
                    var count = 0;
                    for (var k = 0; k < i; k++)
                    {
                        var prev = steps[k];
                        if (prev?.genStep != null && prev.genStep.SeedPart == seedPart) count++;
                    }
                    stepIndex = i;
                    effectiveSeedPart = seedPart + count;
                    return Gen.HashCombineInt(baseSeed, effectiveSeedPart);
                }
            }
            catch
            {
            }
            return -1;
        }

        /// <summary>读 `Rand.Seed`（只写属性）⇒ 反射 `Rand.state` 的 `seed` 字段；取不到返回 -1。</summary>
        private static int ReadRandSeed()
        {
            try
            {
                var stateField = AccessTools.Field(typeof(Rand), "state");
                if (stateField == null) return -1;
                var state = stateField.GetValue(null);
                if (state == null) return -1;
                var seedField = AccessTools.Field(state.GetType(), "seed");
                if (seedField != null && seedField.GetValue(state) is int direct) return direct;
                // RandState 可能是「object[] 栈 + 当前结构」形态：再试一次内层。
                var inner = AccessTools.Field(state.GetType(), "state")?.GetValue(state);
                if (inner != null)
                {
                    var innerSeed = AccessTools.Field(inner.GetType(), "seed");
                    if (innerSeed != null && innerSeed.GetValue(inner) is int nested) return nested;
                }
            }
            catch
            {
            }
            return -1;
        }

        private static string NeighborMaps()
        {
            try
            {
                var sb = new StringBuilder();
                var count = 0;
                for (var i = 0; i < Find.Maps.Count; i++)
                {
                    var m = Find.Maps[i];
                    if (m == null) continue;
                    if (count > 0) sb.Append(" ; ");
                    sb.Append("uid=").Append(m.uniqueID)
                      .Append(",tile=").Append(m.Tile.tileId)
                      .Append(",parent=").Append(m.Parent != null ? m.Parent.GetType().Name : "-")
                      .Append(",origin=").Append(OriginOf(m));
                    count++;
                }
                return count == 0 ? "-" : sb.ToString();
            }
            catch
            {
                return "-";
            }
        }

        private static string OriginOf(Map map)
        {
            try
            {
                if (map?.Parent is MapParent_SeamlessTile seamless)
                    return "(" + F1(seamless.tileOrigin.x) + "," + F1(seamless.tileOrigin.y) + ")";
            }
            catch
            {
            }
            return "(na)";
        }

        private static int SafeMapSeed(Map map)
        {
            try { return Gen.HashCombineInt(Find.World.info.Seed, map.Tile.GetHashCode()); }
            catch { return 0; }
        }

        private static string Pt(Vector2 v) => "(" + F1(v.x) + "," + F1(v.y) + ")";

        private static string F1(float v) => v.ToString("F1", CultureInfo.InvariantCulture);
        private static string F2(float v) => v.ToString("F2", CultureInfo.InvariantCulture);

        private static string OneLine(string s)
        {
            if (string.IsNullOrEmpty(s)) return "-";
            return s.Replace("\r", " ").Replace("\n", " ");
        }
    }
}
