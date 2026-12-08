// dev-only：发布构建用 `#if RIMEXODUS_DEV_PROBES` 排除（构建时 -p:DevProbes=true 才编进来）。
#if RIMEXODUS_DEV_PROBES
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using HarmonyLib;
using RimExodus;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// **dev-only** 三图交点顶点缝探针（`%TEMP%\rex-vertexdump` 存在时，每 300 帧写一次
    /// `%TEMP%\rex-vertexdump.txt`）。
    ///
    /// 回答"顶点裁决到底生效了没有"，不依赖截图也能量化：
    ///   - `gap`       本图各多边形顶点 Cheb 2 内、三张多边形都不含中心的格（缝三角的全部格）；
    ///   - `owned`     owner 是本图的缝格（VertexPatch 认领）；
    ///   - `foreign`   owner 是邻图的缝格；
    ///   - `voidNow`   其中**当前**被 RE 判成 void 的格数（修复前应等于 gap，修复后应为 0）；
    ///   - `painted`   其中被某个已加载地图真正画了地形的格数（不靠补画兜底）；
    ///   - `ownerless` `TryGetOwnerNeighbor` 既不说本图也不说邻图的格数（修复前 = 全部）。
    ///
    /// 几何来自 <see cref="VertexPatch.Ensure"/>（纯几何，与开关无关），所以**开关关着也能取基线**。
    /// 不写 Log.Message（每条都会触发 dev 日志自动弹窗）。
    /// </summary>
    internal static class SeamVertexDump
    {
        private static readonly string FlagPath = Path.Combine(Path.GetTempPath(), "rex-vertexdump");
        private static readonly string OutPath = Path.Combine(Path.GetTempPath(), "rex-vertexdump.txt");
        private static int lastFrame = -9999;
        private static readonly List<SeamlessTileGraph.NeighborInfo> neighbors =
            new List<SeamlessTileGraph.NeighborInfo>();

        internal static void Install(Harmony harmony)
        {
            try
            {
                var target = AccessTools.Method(typeof(CameraDriver), nameof(CameraDriver.Update));
                if (target == null) return;
                harmony.Patch(target, postfix: new HarmonyMethod(
                    AccessTools.Method(typeof(SeamVertexDump), nameof(Postfix))));
            }
            catch (Exception error)
            {
                Log.Warning("[RimExodus.Borderless] seam vertex dump not installed: " + error.Message);
            }
        }

        private static string lastRescanToken = string.Empty;

        /// <summary>dev：改 `%TEMP%\rex-rescan.txt` 的内容即可让"一次性"全图扫描重跑（世界生成完之后用）。</summary>
        private static void MaybeResetScans()
        {
            try
            {
                var path = Path.Combine(Path.GetTempPath(), "rex-rescan.txt");
                if (!File.Exists(path)) return;
                var token = File.ReadAllText(path).Trim();
                if (string.IsNullOrEmpty(token) || token == lastRescanToken) return;
                lastRescanToken = token;
                scannedIsolatedWater = false;
                scannedLiveDiff = false;
            }
            catch
            {
            }
        }

        private static readonly Dictionary<int, List<Vector2>> polyCache = new Dictionary<int, List<Vector2>>();
        private static readonly Dictionary<int, bool> polyFail = new Dictionary<int, bool>();

        private static List<Vector2> PolygonOf(Map map)
        {
            if (polyCache.TryGetValue(map.uniqueID, out var cached)) return cached;
            if (polyFail.ContainsKey(map.uniqueID)) return null;
            try
            {
                if (!map.Tile.Valid) { polyFail[map.uniqueID] = true; return null; }
                var poly = SeamlessPolygonGeometry.BuildPolygonVertices(map.Tile.tileId, map.Size.x);
                if (poly == null || poly.Count < 3) { polyFail[map.uniqueID] = true; return null; }
                polyCache[map.uniqueID] = poly;
                return poly;
            }
            catch
            {
                polyFail[map.uniqueID] = true;
                return null;
            }
        }

        private static int InPoly(Map map, IntVec3 cell)
        {
            var poly = PolygonOf(map);
            if (poly == null) return -1;
            try { return SeamlessPolygonGeometry.ContainsPoint(poly, map.Size.x, cell) ? 1 : 0; }
            catch { return -1; }
        }

        private static void Postfix()
        {
            if (Time.frameCount - lastFrame < 300) return;
            lastFrame = Time.frameCount;
            MaybeResetScans();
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

        private static void Dump()
        {
            var host = Find.CurrentMap;
            if (host == null || host.Disposed) return;
            var tile = host.Tile;
            if (!tile.Valid) return;

            var size = host.Size.x;
            var set = VertexPatch.Ensure(tile, size);
            if (set == null) return;

            neighbors.Clear();
            SeamlessTileGraph.PopulateNeighbors(host, neighbors);

            var sb = new StringBuilder();
            var vertexCount = 0;
            if (VertexPatch.TryPolygon(tile, size, out var verts)) vertexCount = verts.Count;

            sb.Append("# vertex dump t=").Append(Time.realtimeSinceStartup.ToString("F1"))
              .Append(" map=").Append(host.uniqueID)
              .Append(" tile=").Append(tile.tileId)
              .Append(" size=").Append(size)
              .Append(" vertices=").Append(vertexCount)
              .Append(" neighbours=").Append(neighbors.Count)
              .Append(" vertexPatchOn=").Append(VertexPatch.Active ? 1 : 0)
              .Append(" coastOn=").Append(GlobalCoast.Active ? 1 : 0)
              .Append(" maps=").Append(Find.Maps.Count)
              .Append(" shadowItems=").Append(SeamShadowReadOnly.CountShadowItems(host))
              .Append(" shadowHaul=").Append(SeamShadowReadOnly.VerifyWithPawn(host))
              .Append(" clickRoute=").Append(ProbeClickRoute(host))
              .Append(" totals=").Append(ProbeTotals());
            // 相机世界位置（bug30 用）：切图前后比这个数就能判断镜头有没有被夹走。
            if (CameraPan.Ready)
            {
                var cam = CameraPan.RootPosition(Find.CameraDriver);
                sb.Append(" cam=").Append(cam.x.ToString("F2")).Append(',').Append(cam.z.ToString("F2"));
            }
            // 镜头中心格的地形：用来给"黑色水体 / 诡异纹理"定性（bug32/33）。
            try
            {
                var camMap = Find.CurrentMap;
                if (camMap != null && !camMap.Disposed && CameraPan.Ready)
                {
                    var c = CameraPan.RootPosition(Find.CameraDriver);
                    var cx = Mathf.RoundToInt(c.x);
                    var cz = Mathf.RoundToInt(c.z);
                    var cell = new IntVec3(cx, 0, cz);
                    if (cell.InBounds(camMap))
                    {
                        var def = camMap.terrainGrid.TerrainAt(cell);
                        sb.Append(" camCell=").Append(cx).Append(',').Append(cz)
                          .Append(" terrain=").Append(def?.defName ?? "null")
                          .Append(" isWater=").Append(def != null && def.IsWater ? 1 : 0)
                          .Append(" dontRender=").Append(def != null && def.dontRender ? 1 : 0)
                          .Append(" depthShader=").Append(def?.waterDepthShader ?? "none");
                    }
                }
            }
            catch
            {
            }
            // bug35：镜头中心那个**世界位置**在每张图上的本地格 / 地形 / 实体 —— 判断
            // "这块石头到底只存在于哪张图"（夹缝带里两侧内容不对称时，谁画在上面谁说话）。
            try
            {
                var camMap2 = Find.CurrentMap;
                if (camMap2 != null && !camMap2.Disposed && CameraPan.Ready)
                {
                    var c2 = CameraPan.RootPosition(Find.CameraDriver);
                    var probe = new IntVec3(Mathf.RoundToInt(c2.x), 0, Mathf.RoundToInt(c2.z));
                    if (probe.InBounds(camMap2))
                    {
                        sb.Append(" atHost=").Append(probe.x).Append(',').Append(probe.z);
                        var mapsAll = Find.Maps;
                        for (var mi = 0; mi < mapsAll.Count; mi++)
                        {
                            var mm = mapsAll[mi];
                            if (mm == null || mm.Disposed || mm.IsPocketMap) continue;
                            float ox = 0f, oz = 0f;
                            if (mm != camMap2)
                            {
                                if (!SeamlessViewProjection.TryProject(mm, Vector3.zero, camMap2, out var off)) continue;
                                ox = off.x;
                                oz = off.z;
                            }
                            var local = new IntVec3(Mathf.RoundToInt(probe.x - ox), 0, Mathf.RoundToInt(probe.z - oz));
                            if (!local.InBounds(mm)) continue;
                            var t = mm.terrainGrid.TerrainAt(local);
                            var ed = local.GetEdifice(mm);
                            sb.Append(" | m").Append(mm.uniqueID)
                              .Append('(').Append(local.x).Append(',').Append(local.z).Append(")=")
                              .Append(t?.defName ?? "null")
                              .Append(ed != null ? "/" + ed.def.defName : "/-")
                              .Append(" poly=").Append(InPoly(mm, local))
                              .Append(" roof=").Append(mm.roofGrid.RoofAt(local)?.defName ?? "none")
                              .Append(" things=").Append(mm.thingGrid.ThingsListAt(local)?.Count ?? 0);
                        }
                    }
                }
            }
            catch
            {
            }
            sb.Append('\n');

            var gap = 0;
            var voidNow = 0;
            var painted = 0;
            var ownerless = 0;
            var samples = new List<string>(8);
            voidNow += CountCells(set.Owned, host, ref gap, ref painted, ref ownerless, samples);
            voidNow += CountCells(set.Foreign.Keys, host, ref gap, ref painted, ref ownerless, samples);

            sb.Append("summary gap=").Append(gap)
              .Append(" owned=").Append(set.Owned.Count)
              .Append(" foreign=").Append(set.Foreign.Count)
              .Append(" voidNow=").Append(voidNow)
              .Append(" painted=").Append(painted)
              .Append(" ownerless=").Append(ownerless)
              .Append(" verts=").Append(set.PolygonVertices)
              .Append(" neighbours=").Append(set.NeighborCount)
              .Append(" offsetFail=").Append(set.OffsetFailures)
              .Append(" candidates=").Append(set.CandidateCells)
              .Append('\n');

            DumpAllMapOffsets(sb);
            ScanRockAsymmetry(sb);
            ScanSeamRocks(sb);
            ScanDuplicateItems(sb);
            ScanRouteCandidates(sb);

            // 自检：本包算的 offset 必须与 RE 邻居表登记的 offset 完全一致，否则接缝几何整体错位。
            for (var i = 0; i < neighbors.Count; i++)
            {
                var nv = neighbors[i];
                if (nv.map == null || nv.map.Disposed) continue;
                var ok = VertexPatch.TryComputeOffset(host.Tile, size, nv.map.Tile, nv.map.Size.x, out var computed);
                sb.Append("offsetCheck nv=").Append(nv.map.uniqueID)
                  .Append(" table=").Append(nv.offset.x).Append(',').Append(nv.offset.z)
                  .Append(" computed=").Append(ok ? computed.x + "," + computed.z : "fail")
                  .Append(" ok=").Append(ok && computed.x == nv.offset.x && computed.z == nv.offset.z ? 1 : 0)
                  .Append('\n');
            }
            for (var i = 0; i < samples.Count; i++) sb.Append(samples[i]).Append('\n');

            File.WriteAllText(OutPath, sb.ToString());
        }

        private static int CountCells(IEnumerable<IntVec3> cells, Map host,
            ref int gap, ref int painted, ref int ownerless, List<string> samples)
        {
            var voidCount = 0;
            foreach (var cell in cells)
            {
                gap++;
                var def = host.terrainGrid.TerrainAt(cell);
                var isVoid = IsVoid(def);
                if (isVoid) voidCount++;
                var anyPainted = IsPaintedByAnyMap(host, cell);
                if (anyPainted) painted++;

                var ownedByNeighbor = SeamlessTileRegistry.TryGetOwnerNeighbor(host, cell, out var ownerMap, out _);
                if (!ownedByNeighbor && !IsVertexOwnedSelf(host, cell)) ownerless++;

                if (samples.Count < 8)
                {
                    samples.Add("  cell " + cell.x + "," + cell.z
                        + " void=" + (isVoid ? 1 : 0)
                        + " terrain=" + (def?.defName ?? "null")
                        + " painted=" + (anyPainted ? 1 : 0)
                        + " owner=" + (ownedByNeighbor ? (ownerMap?.uniqueID.ToString() ?? "null") : "self"));
                }
            }
            return voidCount;
        }

        /// <summary>
        /// bug35：接缝两侧**自然岩不对称**的直接度量 —— 每对相邻图，逐格看"只有一边有自然岩"的格数。
        /// 门控：`%TEMP%\rex-rockdiff` 存在才跑（很重，只在调 bug35 时开）。
        /// 输出每对一行 + 样例格，形如 `rockDiff a=0 b=1 both=.. onlyA=.. onlyB=.. sample=..`。
        /// </summary>
        /// <summary>
        /// dev（`%TEMP%\rex-dupitems` 门控）：量"接缝重叠区里物品跨图双份"的规模。
        /// 每对相邻图，统计重叠区内 def 同时出现在两侧同类格上的次数 —— 这是"刷资源"副作用的分母。
        /// 输出：`dupItems a=.. b=.. both=.. onlyA=.. onlyB=..`，并带 3 个样例格。
        /// </summary>
        /// <summary>
        /// dev：把镜头中心当作一次鼠标位置，问一次 `SeamlessMapUtility.TryResolveMapPosition` 的归属，
        /// 用来验证点击路由（当前图这一格没实体、邻图有 ⇒ 应返回邻图）。
        /// </summary>
        private static string ProbeClickRoute(Map host)
        {
            try
            {
                if (!CameraPan.Ready) return "noCam";
                var c = CameraPan.RootPosition(Find.CameraDriver);
                var probe = new IntVec3(Mathf.RoundToInt(c.x), 0, Mathf.RoundToInt(c.z));
                if (!probe.InBounds(host)) return "oob";
                var world = probe.ToVector3Shifted();
                // 直接验"点击路由决策"（与 Prefix 共用 TryRoute），而不是未打补丁的原方法。
                if (Patch_ClickOwnerTopmost.TryRoute(world, host, out var map, out var cell))
                    return (map == host ? "self" : "m" + map.uniqueID) + "@" + cell.x + "," + cell.z;
                return "vanilla";
            }
            catch (Exception ex)
            {
                return "failed:" + ex.GetType().Name;
            }
        }

        private static void ScanDuplicateItems(System.Text.StringBuilder sb)
        {
            try
            {
                if (!File.Exists(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rex-dupitems"))) return;
                var maps = Find.Maps;
                var buf = new List<SeamlessTileGraph.NeighborInfo>();
                for (var i = 0; i < maps.Count; i++)
                {
                    var a = maps[i];
                    if (a == null || a.Disposed || a.IsPocketMap || !a.Tile.Valid) continue;
                    buf.Clear();
                    SeamlessTileGraph.PopulateNeighbors(a, buf);
                    for (var k = 0; k < buf.Count; k++)
                    {
                        var nv = buf[k];
                        var b = nv.map;
                        if (b == null || b.Disposed || !b.Tile.Valid) continue;
                        if (b.uniqueID <= a.uniqueID) continue;
                        int both = 0, onlyA = 0, onlyB = 0;
                        var sample = string.Empty;
                        for (var x = 0; x < a.Size.x; x++)
                        for (var z = 0; z < a.Size.z; z++)
                        {
                            var local = new IntVec3(x - nv.offset.x, 0, z - nv.offset.z);
                            if (!local.InBounds(b)) continue;
                            var cell = new IntVec3(x, 0, z);
                            var la = CountItems(a, cell);
                            var lb = CountItems(b, local);
                            if (la > 0 && lb > 0)
                            {
                                both++;
                                if (sample.Length < 60) sample += " " + x + "," + z;
                            }
                            else if (la > 0) onlyA++;
                            else if (lb > 0) onlyB++;
                        }
                        sb.Append("dupItems a=").Append(a.uniqueID).Append(" b=").Append(b.uniqueID)
                          .Append(" both=").Append(both)
                          .Append(" onlyA=").Append(onlyA)
                          .Append(" onlyB=").Append(onlyB)
                          .Append(sample).Append('\n');
                    }
                }
            }
            catch (Exception ex)
            {
                sb.Append("dupItems failed: ").Append(ex.Message).Append('\n');
            }
        }

        private static int CountItems(Map map, IntVec3 cell)
        {
            var list = map.thingGrid.ThingsListAt(cell);
            if (list == null) return 0;
            var n = 0;
            for (var i = 0; i < list.Count; i++)
            {
                var t = list[i];
                if (t != null && !t.Destroyed && t.def != null && t.def.category == ThingCategory.Item) n++;
            }
            return n;
        }

        /// <summary>
        /// dev：找出"接缝上存在自然岩、且被 ≥2 张图覆盖"的世界格，输出坐标与各图的本地格/def。
        /// 门控 `%TEMP%\rex-rockfind`。用于验证岩体销毁镜像（阶段 B）。
        /// </summary>
        /// <summary>
        /// dev（`%TEMP%\rex-routeprobe` 门控）：找"两张图多边形都包含该格、且当前图这一格没有实体"的格，
        /// 用来验证点击路由的"路由到邻图（有实体）"分支。
        /// 输出 `routeCand a=.. b=.. cell=x,z local=x,z polyA=1 polyB=1 thingsA=.. thingsB=..`。
        /// </summary>
        /// <summary>
        /// dev：跨图关键 def 总量（银/钢/污物）。用来验"镜像不会在会话内持续增殖"：
        /// 同一会话多次 dump 的 totals 必须完全一致。
        /// </summary>
        private static string ProbeTotals()
        {
            try
            {
                var sb = new System.Text.StringBuilder();
                string[] names = { "Silver", "Steel", "Filth_Dirt" };
                for (var i = 0; i < names.Length; i++)
                {
                    var def = DefDatabase<ThingDef>.GetNamedSilentFail(names[i]);
                    if (def == null) continue;
                    var total = 0;
                    var maps = Find.Maps;
                    for (var m = 0; m < maps.Count; m++)
                    {
                        var map = maps[m];
                        if (map == null || map.Disposed) continue;
                        var list = map.listerThings?.ThingsOfDef(def);
                        if (list == null) continue;
                        for (var k = 0; k < list.Count; k++)
                        {
                            var t = list[k];
                            if (t == null || t.Destroyed || !t.Spawned) continue;
                            total += t.stackCount;
                        }
                    }
                    sb.Append(names[i]).Append('=').Append(total).Append(';');
                }
                return sb.ToString();
            }
            catch (Exception ex)
            {
                return "failed:" + ex.GetType().Name;
            }
        }

        private static void ScanRouteCandidates(System.Text.StringBuilder sb)
        {
            try
            {
                if (!File.Exists(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rex-routeprobe"))) return;
                var maps = Find.Maps;
                var found = 0;
                for (var i = 0; i < maps.Count && found < 4; i++)
                {
                    var a = maps[i];
                    if (a == null || a.Disposed || a.IsPocketMap || !a.Tile.Valid) continue;
                    var polyA = PolygonOf(a);
                    if (polyA == null) continue;
                    for (var j = 0; j < maps.Count && found < 4; j++)
                    {
                        var b = maps[j];
                        if (b == null || b.Disposed || b.IsPocketMap || b == a || !b.Tile.Valid) continue;
                        if (b.Size.x != a.Size.x) continue;
                        if (!VertexPatch.TryComputeOffset(a.Tile, a.Size.x, b.Tile, b.Size.x, out var offset)) continue;
                        var polyB = PolygonOf(b);
                        if (polyB == null) continue;
                        for (var x = 30; x < a.Size.x - 30 && found < 4; x += 7)
                        for (var z = 30; z < a.Size.z - 30 && found < 4; z += 7)
                        {
                            var cell = new IntVec3(x, 0, z);
                            if (!SeamlessPolygonGeometry.ContainsPoint(polyA, a.Size.x, cell)) continue;
                            var local = new IntVec3(x - offset.x, 0, z - offset.z);
                            if (!local.InBounds(b)) continue;
                            if (!SeamlessPolygonGeometry.ContainsPoint(polyB, b.Size.x, local)) continue;
                            var ta = a.terrainGrid.TerrainAt(cell);
                            var tb = b.terrainGrid.TerrainAt(local);
                            if (ta == null || ta.defName == "RimExodus_Void") continue;
                            if (tb == null || tb.defName == "RimExodus_Void") continue;
                            if (a.thingGrid.ThingsListAt(cell)?.Count > 0) continue;
                            sb.Append("routeCand a=").Append(a.uniqueID).Append(" b=").Append(b.uniqueID)
                              .Append(" cell=").Append(x).Append(',').Append(z)
                              .Append(" local=").Append(local.x).Append(',').Append(local.z)
                              .Append(" thingsA=").Append(a.thingGrid.ThingsListAt(cell)?.Count ?? 0)
                              .Append(" thingsB=").Append(b.thingGrid.ThingsListAt(local)?.Count ?? 0)
                              .Append('\n');
                            found++;
                        }
                    }
                }
                if (found == 0) sb.Append("routeCand none\n");
            }
            catch (Exception ex)
            {
                sb.Append("routeCand failed: ").Append(ex.Message).Append('\n');
            }
        }

        private static void ScanSeamRocks(System.Text.StringBuilder sb)
        {
            try
            {
                if (!File.Exists(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rex-rockfind"))) return;
                var maps = Find.Maps;
                var found = 0;
                for (var i = 0; i < maps.Count && found < 6; i++)
                {
                    var a = maps[i];
                    if (a == null || a.Disposed || a.IsPocketMap || !a.Tile.Valid) continue;
                    for (var j = 0; j < maps.Count && found < 6; j++)
                    {
                        var b = maps[j];
                        if (b == null || b.Disposed || b.IsPocketMap || !b.Tile.Valid || b == a) continue;
                        if (b.uniqueID <= a.uniqueID) continue;
                        if (b.Size.x != a.Size.x) continue;
                        if (!VertexPatch.TryComputeOffset(a.Tile, a.Size.x, b.Tile, b.Size.x, out var offset)) continue;
                        var things = a.listerThings.AllThings;
                        if (things == null) continue;
                        for (var k = 0; k < things.Count && found < 6; k++)
                        {
                            var t = things[k];
                            if (t == null || t.Destroyed || !t.Spawned) continue;
                            var d = t.def;
                            if (d == null || d.building == null || !d.building.isNaturalRock) continue;
                            var c = t.PositionHeld;
                            if (!c.InBounds(a)) continue;
                            var local = new IntVec3(c.x - offset.x, 0, c.z - offset.z);
                            if (!local.InBounds(b)) continue;
                            var eb = local.GetEdifice(b);
                            if (eb == null || eb.def?.building == null || !eb.def.building.isNaturalRock) continue;
                            sb.Append("seamRock a=").Append(a.uniqueID).Append('@').Append(c.x).Append(',').Append(c.z)
                              .Append('=').Append(d.defName)
                              .Append(" b=").Append(b.uniqueID).Append('@').Append(local.x).Append(',').Append(local.z)
                              .Append('=').Append(eb.def.defName).Append('\n');
                            found++;
                        }
                    }
                }
                if (found == 0) sb.Append("seamRock none\n");
            }
            catch (Exception ex)
            {
                sb.Append("seamRock failed: ").Append(ex.Message).Append('\n');
            }
        }

        private static void ScanRockAsymmetry(System.Text.StringBuilder sb)
        {
            try
            {
                if (!File.Exists(Path.Combine(Path.GetTempPath(), "rex-rockdiff"))) return;
                var maps = Find.Maps;
                var buf = new List<SeamlessTileGraph.NeighborInfo>();
                for (var i = 0; i < maps.Count; i++)
                {
                    var a = maps[i];
                    if (a == null || a.Disposed || a.IsPocketMap || !a.Tile.Valid) continue;
                    buf.Clear();
                    SeamlessTileGraph.PopulateNeighbors(a, buf);
                    for (var k = 0; k < buf.Count; k++)
                    {
                        var nv = buf[k];
                        var b = nv.map;
                        if (b == null || b.Disposed || !b.Tile.Valid) continue;
                        if (b.uniqueID <= a.uniqueID) continue;
                        int both = 0, onlyA = 0, onlyB = 0;
                        var sample = string.Empty;
                        for (var x = 0; x < a.Size.x; x++)
                        for (var z = 0; z < a.Size.z; z++)
                        {
                            var local = new IntVec3(x - nv.offset.x, 0, z - nv.offset.z);
                            if (!local.InBounds(b)) continue;
                            var cell = new IntVec3(x, 0, z);
                            var ta = a.terrainGrid.TerrainAt(cell);
                            var tb = b.terrainGrid.TerrainAt(local);
                            if (ta == null || ta.defName == "RimExodus_Void") continue;
                            if (tb == null || tb.defName == "RimExodus_Void") continue;
                            var ea = cell.GetEdifice(a);
                            var eb = local.GetEdifice(b);
                            var ra = ea != null && ea.def.building != null && ea.def.building.isNaturalRock;
                            var rb = eb != null && eb.def.building != null && eb.def.building.isNaturalRock;
                            if (ra && rb) both++;
                            else if (ra) { onlyA++; if (sample.Length < 90) sample += " A@" + x + "," + z; }
                            else if (rb) { onlyB++; if (sample.Length < 90) sample += " B@" + x + "," + z; }
                        }
                        sb.Append("rockDiff a=").Append(a.uniqueID).Append(" b=").Append(b.uniqueID)
                          .Append(" both=").Append(both)
                          .Append(" onlyA=").Append(onlyA)
                          .Append(" onlyB=").Append(onlyB)
                          .Append(sample).Append('\n');
                    }
                }
            }
            catch (Exception ex)
            {
                sb.Append("rockDiff failed: ").Append(ex.Message).Append('\n');
            }
        }

        private static bool scannedIsolatedWater;
        private static bool scannedLiveDiff;

        /// <summary>
        /// bug33：相邻两图的**活地形**逐格对比（不依赖 389 基础快照，读档档也能跑）。
        /// 只比"两图都不是 void"的格 —— void 是多边形裁切的结果，不代表生成内容。
        /// 一环↔一环 应该很低；二环若"生成器崩坏"，它与一环邻居的 diff 会明显抬高。
        /// </summary>
        private static void ScanAllMapsLiveDiff(System.Text.StringBuilder sb)
        {
            if (scannedLiveDiff) return;
            var maps = Find.Maps;
            if (maps.Count < 4) return;
            // 生成期"图已存在但邻居表还没登记"时 pairs=0；那种情况下不能点一次性标记，
            // 否则后面永远不再扫描（2026-12-08 实测：整轮都拿不到 liveDiff）。
            var pairsSeen = 0;
            var buf = new List<SeamlessTileGraph.NeighborInfo>();
            for (var i = 0; i < maps.Count; i++)
            {
                var a = maps[i];
                if (a == null || a.Disposed || a.IsPocketMap || !a.Tile.Valid) continue;
                buf.Clear();
                SeamlessTileGraph.PopulateNeighbors(a, buf);
                for (var k = 0; k < buf.Count; k++)
                {
                    var nv = buf[k];
                    var b = nv.map;
                    if (b == null || b.Disposed || !b.Tile.Valid) continue;
                    if (b.uniqueID <= a.uniqueID) continue; // 每对只算一次
                    pairsSeen++;
                    try
                    {
                        var compared = 0;
                        var same = 0;
                        var cleanCompared = 0;
                        var cleanSame = 0;
                        // bug35：接缝两侧"自然岩只有一边有"的格数 —— 夹缝带内容不对称的直接度量。
                        var rockOnlyA = 0;
                        var rockOnlyB = 0;
                        var rockBoth = 0;
                        for (var x = 0; x < a.Size.x; x++)
                        for (var z = 0; z < a.Size.z; z++)
                        {
                            var local = new IntVec3(x - nv.offset.x, 0, z - nv.offset.z);
                            if (!local.InBounds(b)) continue;
                            var ta = a.terrainGrid.TerrainAt(new IntVec3(x, 0, z));
                            if (ta == null || ta.defName == "RimExodus_Void") continue;
                            var tb = b.terrainGrid.TerrainAt(local);
                            if (tb == null || tb.defName == "RimExodus_Void") continue;
                            compared++;
                            if (ta == tb) same++;
                            // 干净口径：排除道路/桥/建筑地板 —— 玩家与定居点盖的东西本来就不该两侧一致，
                            // 混进来会把"接缝没混好"和"有人盖了房子"混成一个数（2026-12-08 踩过）。
                            if (ta.IsRoad || ta.bridge || tb.IsRoad || tb.bridge) continue;
                            if (new IntVec3(x, 0, z).GetEdifice(a) != null) continue;
                            if (local.GetEdifice(b) != null) continue;
                            cleanCompared++;
                            if (ta == tb) cleanSame++;
                            var ea = new IntVec3(x, 0, z).GetEdifice(a);
                            var eb = local.GetEdifice(b);
                            var ra = ea != null && ea.def.building != null && ea.def.building.isNaturalRock;
                            var rb = eb != null && eb.def.building != null && eb.def.building.isNaturalRock;
                            if (ra && rb) rockBoth++;
                            else if (ra) rockOnlyA++;
                            else if (rb) rockOnlyB++;
                        }
                        var dormA = SeamlessDormancyManager.IsDormant(a);
                        var dormB = SeamlessDormancyManager.IsDormant(b);
                        sb.Append("liveDiff a=").Append(a.uniqueID).Append(" b=").Append(b.uniqueID)
                          .Append(" dormA=").Append(dormA ? 1 : 0).Append(" dormB=").Append(dormB ? 1 : 0)
                          .Append(" compared=").Append(compared)
                          .Append(" same=").Append(same)
                          .Append(" diffPct=").Append((compared > 0 ? (compared - same) * 100.0 / compared : 0.0).ToString("F1"))
                          .Append(" cleanCompared=").Append(cleanCompared)
                          .Append(" rockBoth=").Append(rockBoth)
                          .Append(" rockOnlyA=").Append(rockOnlyA)
                          .Append(" rockOnlyB=").Append(rockOnlyB)
                          .Append(" cleanDiffPct=")
                          .Append((cleanCompared > 0 ? (cleanCompared - cleanSame) * 100.0 / cleanCompared : 0.0).ToString("F1"))
                          .Append('\n');
                    }
                    catch (Exception ex)
                    {
                        sb.Append("liveDiff a=").Append(a.uniqueID).Append(" b=").Append(b.uniqueID)
                          .Append(" failed: ").Append(ex.Message).Append('\n');
                    }
                }
            }
            // 只有真的处理到邻居对才点"一次性"标记；生成期表还没登记时不点，下次 dump 再试。
            if (pairsSeen > 0) scannedLiveDiff = true;
        }

        /// <summary>
        /// bug32：全图找"孤立水格"——地形是水，但 8 邻居里 ≥6 个不是水。
        /// 那正是"沙漠里冒出一小块海水"的形态（seamGapWater 老设计留下的水斑）。
        /// 一次会话只扫一遍（7 张图 × 62500 格，一次性成本可接受）。
        /// </summary>
        private static void ScanAllMapsIsolatedWater(System.Text.StringBuilder sb)
        {
            if (scannedIsolatedWater) return;
            var maps = Find.Maps;
            // 读档/开局前几帧只有 1 张图，那时扫描会把"一次性"标记点掉，后面永远不再跑。
            if (maps.Count < 4) return;
            scannedIsolatedWater = true;
            for (var m = 0; m < maps.Count; m++)
            {
                var map = maps[m];
                if (map == null || map.Disposed || map.IsPocketMap) continue;
                try
                {
                    var size = map.Size;
                    var water = new bool[size.x * size.z];
                    for (var x = 0; x < size.x; x++)
                    for (var z = 0; z < size.z; z++)
                    {
                        var def = map.terrainGrid.TerrainAt(new IntVec3(x, 0, z));
                        water[x + z * size.x] = def != null && def.IsWater;
                    }

                    var found = 0;
                    var samples = new List<string>(6);
                    for (var x = 0; x < size.x; x++)
                    for (var z = 0; z < size.z; z++)
                    {
                        if (!water[x + z * size.x]) continue;
                        var land = 0;
                        for (var dz = -1; dz <= 1; dz++)
                        for (var dx = -1; dx <= 1; dx++)
                        {
                            if (dx == 0 && dz == 0) continue;
                            var nx = x + dx;
                            var nz = z + dz;
                            if (nx < 0 || nz < 0 || nx >= size.x || nz >= size.z) { land++; continue; }
                            if (!water[nx + nz * size.x]) land++;
                        }
                        if (land < 6) continue;
                        found++;
                        if (samples.Count < 6)
                        {
                            var def = map.terrainGrid.TerrainAt(new IntVec3(x, 0, z));
                            samples.Add(x + "," + z + "=" + (def?.defName ?? "null"));
                        }
                    }

                    sb.Append("isolatedWater map=").Append(map.uniqueID)
                      .Append(" count=").Append(found)
                      .Append(" samples=").Append(string.Join(" ", samples.ToArray()))
                      .Append('\n');
                }
                catch (Exception ex)
                {
                    sb.Append("isolatedWater map=").Append(map.uniqueID).Append(" failed: ").Append(ex.Message).Append('\n');
                }
            }
        }

        /// <summary>
        /// 全图邻居偏移自检（bug33 用）：把**每张图**的每个直接邻居都算一遍 offset，与 RE 邻居表登记值比对。
        /// 二环图整体投射错位时，这里会直接暴露是哪一对图、差多少格。
        /// </summary>
        private static void DumpAllMapOffsets(StringBuilder sb)
        {
            var maps = Find.Maps;
            var pairs = 0;
            var failed = 0;
            var mismatches = 0;
            var shown = 0;
            var buf = new List<SeamlessTileGraph.NeighborInfo>();
            for (var i = 0; i < maps.Count; i++)
            {
                var m = maps[i];
                if (m == null || m.Disposed || m.IsPocketMap) continue;
                if (!m.Tile.Valid) continue;
                buf.Clear();
                SeamlessTileGraph.PopulateNeighbors(m, buf);
                for (var k = 0; k < buf.Count; k++)
                {
                    var nv = buf[k];
                    if (nv.map == null || nv.map.Disposed || !nv.map.Tile.Valid) continue;
                    pairs++;
                    var ok = VertexPatch.TryComputeOffset(m.Tile, m.Size.x, nv.map.Tile, nv.map.Size.x, out var computed);
                    if (!ok)
                    {
                        failed++;
                        if (shown++ < 8)
                            sb.Append("offsetAll FAIL map=").Append(m.uniqueID).Append(" tile=").Append(m.Tile.tileId)
                              .Append(" -> nv=").Append(nv.map.uniqueID).Append(" tile=").Append(nv.map.Tile.tileId)
                              .Append(" table=").Append(nv.offset.x).Append(',').Append(nv.offset.z).Append('\n');
                        continue;
                    }
                    if (computed.x == nv.offset.x && computed.z == nv.offset.z) continue;
                    mismatches++;
                    if (shown++ < 8)
                        sb.Append("offsetAll MISMATCH map=").Append(m.uniqueID).Append(" tile=").Append(m.Tile.tileId)
                          .Append(" -> nv=").Append(nv.map.uniqueID).Append(" tile=").Append(nv.map.Tile.tileId)
                          .Append(" table=").Append(nv.offset.x).Append(',').Append(nv.offset.z)
                          .Append(" computed=").Append(computed.x).Append(',').Append(computed.z)
                          .Append('\n');
                }
            }
            sb.Append("offsetAllSummary maps=").Append(maps.Count)
              .Append(" pairs=").Append(pairs)
              .Append(" failed=").Append(failed)
              .Append(" mismatches=").Append(mismatches).Append('\n');
        }

        /// <summary>本图的 VertexPatch 集合是否认领该格（不经过 Harmony，直接问几何表）。</summary>
        private static bool IsVertexOwnedSelf(Map host, IntVec3 cell)
        {
            var set = VertexPatch.Ensure(host.Tile, host.Size.x);
            return set != null && set.Owned.Contains(cell);
        }

        private static bool IsVoid(TerrainDef def)
        {
            if (def == null) return false;
            return def.defName == "RimExodus_Void";
        }

        private static bool IsPaintedByAnyMap(Map host, IntVec3 cell)
        {
            if (Paints(host, cell)) return true;
            for (var i = 0; i < neighbors.Count; i++)
            {
                var nb = neighbors[i];
                if (nb.map == null || nb.map.Disposed) continue;
                var local = new IntVec3(cell.x - nb.offset.x, 0, cell.z - nb.offset.z);
                if (!local.InBounds(nb.map)) continue;
                if (Paints(nb.map, local)) return true;
            }
            return false;
        }

        private static bool Paints(Map map, IntVec3 cell)
        {
            var def = map.terrainGrid.TerrainAt(cell);
            return def != null && !def.dontRender;
        }
    }
}
#endif
