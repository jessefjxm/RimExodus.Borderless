// dev-only：发布构建用 `#if RIMEXODUS_DEV_PROBES` 排除（构建时 -p:DevProbes=true 才编进来）。
//
// bug61「地图边缘的石块点不到」取证：门控 `%TEMP%\rex-clicklog`。
// 每 30 帧把「鼠标格 + 点击归属 TryRoute 的判定过程」写一行到 `%TEMP%\rex-clicklog.txt`：
// 当前图这格是否 real/有实体、每个邻图的 local 格/是否在多边形内/是否有实体、最终路由结果。
#if RIMEXODUS_DEV_PROBES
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
    [HarmonyPatch(typeof(Game), nameof(Game.UpdatePlay))]
    internal static class DevClickResolveLog
    {
        private static int lastFrame = -9999;


        private static float PolyArea(System.Collections.Generic.IReadOnlyList<Vector2> poly)
        {
            if (poly == null || poly.Count < 3) return 0f;
            var area = 0f;
            for (var i = 0; i < poly.Count; i++)
            {
                var a = poly[i];
                var b = poly[(i + 1) % poly.Count];
                area += a.x * b.y - b.x * a.y;
            }
            return Mathf.Abs(area) * 0.5f;
        }

        private static void Postfix()
        {
            if (Time.frameCount - lastFrame < 30) return;
            lastFrame = Time.frameCount;
            var dir = Path.GetTempPath();
            var gate = Path.Combine(dir, "rex-clicklog");
            if (!File.Exists(gate)) return;
            var host = Find.CurrentMap;
            if (host == null || Find.CameraDriver == null) return;
            Vector3 mouseWorld;
            try { mouseWorld = UI.MouseMapPosition(); }
            catch { return; }
            var cell = IntVec3.FromVector3(mouseWorld);
            var sb = new StringBuilder();
            // 殖民者位置（小数）+ 相机 root（小数）：点头像切焦点后两者之差 = 落点误差
            sb.Append("[Pawns] root=").Append(Find.CameraDriver != null
                    ? CameraPan.RootPosition(Find.CameraDriver).ToString("F2") : "-")
              .Append(" size=").Append(Find.CameraDriver != null
                    ? Find.CameraDriver.RootSize.ToString("F1") : "-");
            try
            {
                var pawns = PawnsFinder.AllMaps_FreeColonists;
                for (var pi = 0; pi < pawns.Count; pi++)
                {
                    var p0 = pawns[pi];
                    if (p0 == null || p0.MapHeld == null) continue;
                    sb.Append(" ").Append(p0.LabelShort).Append("@m").Append(p0.MapHeld.uniqueID)
                      .Append("=").Append(p0.DrawPos.ToString("F2"));
                }
            }
            catch { }
            // 一次性：邻图裁剪范围审计（证明 ClipNeighborFootprint 真的生效、幅度多大）
            try
            {
                var clipGate = Path.Combine(dir, "rex-footprint-audit");
                if (File.Exists(clipGate) && !File.Exists(clipGate + ".done"))
                {
                    var hostPoly = SeamlessPolygonGeometry.GetMapPolygon(host);
                    var ns2 = SeamlessTileGraph.GetAllNeighbors(host);
                    var sb2 = new System.Text.StringBuilder("[Footprint] host=" + host.uniqueID);
                    var tmp = new List<Vector2>();
                    var swap = new List<Vector2>();
                    for (var i = 0; i < ns2.Count; i++)
                    {
                        var m = ns2[i].map;
                        if (m == null || m.Disposed) continue;
                        var np = SeamlessPolygonGeometry.GetMapPolygon(m);
                        if (np == null || hostPoly == null) continue;
                        var origin = new Vector2(ns2[i].offset.x, ns2[i].offset.z);
                        var center = origin + new Vector2(m.Size.x * 0.5f, m.Size.z * 0.5f);
                        var clipped = SeamlessPolygonGeometry.ClipNeighborFootprint(hostPoly, np, origin, center, tmp, swap);
                        var a0 = PolyArea(np);
                        var a1 = PolyArea(clipped);
                        var maxMove = 0f;
                        for (var k = 0; k < np.Count; k++)
                        {
                            var best = float.MaxValue;
                            for (var j = 0; j < clipped.Count; j++) best = Mathf.Min(best, (np[k] - clipped[j]).sqrMagnitude);
                            maxMove = Mathf.Max(maxMove, Mathf.Sqrt(best));
                        }
                        sb2.Append(" | m").Append(m.uniqueID)
                           .Append(" in=").Append(np.Count).Append(" out=").Append(clipped.Count)
                           .Append(" area=").Append((a1 / Mathf.Max(1f, a0)).ToString("F3"))
                           .Append(" maxVertexMove=").Append(maxMove.ToString("F2"));
                    }
                    // 覆盖检查：宿主多边形内的格，还有多少被某个邻图（裁剪后）覆盖
                    {
                        var painted = 0; var insideHostCount = 0;
                        var clipTmp = new List<Vector2>();
                        var clipSwap = new List<Vector2>();
                        var footprints = new List<(int id, List<Vector2> poly, int size, IntVec3 off)>();
                        for (var i = 0; i < ns2.Count; i++)
                        {
                            var m = ns2[i].map;
                            if (m == null || m.Disposed) continue;
                            var np2 = SeamlessPolygonGeometry.GetMapPolygon(m);
                            if (np2 == null || hostPoly == null) continue;
                            var org = new Vector2(ns2[i].offset.x, ns2[i].offset.z);
                            var ctr = org + new Vector2(m.Size.x * 0.5f, m.Size.z * 0.5f);
                            var fp = SeamlessPolygonGeometry.ClipNeighborFootprint(hostPoly, np2, org, ctr, clipTmp, clipSwap);
                            var copy = new List<Vector2>(fp);
                            footprints.Add((m.uniqueID, copy, m.Size.x, ns2[i].offset));
                        }
                        for (var z = 0; z < host.Size.z; z += 1)
                        for (var x = 0; x < host.Size.x; x += 1)
                        {
                            var c = new IntVec3(x, 0, z);
                            if (!SeamlessPolygonGeometry.MapPolygonContains(host, c)) continue;
                            insideHostCount++;
                            for (var i = 0; i < footprints.Count; i++)
                            {
                                var fp2 = footprints[i];
                                var loc = new IntVec3(x - fp2.off.x, 0, z - fp2.off.z);
                                if (loc.x < 0 || loc.z < 0 || loc.x >= fp2.size || loc.z >= fp2.size) continue;
                                if (SeamlessPolygonGeometry.ContainsPoint(fp2.poly, fp2.size, loc)) { painted++; break; }
                            }
                        }
                        sb2.Append("\n[ClipCheck] cellsInsideHost=").Append(insideHostCount)
                           .Append(" stillPaintedByNeighbor=").Append(painted);
                    }
                    // 顶点级取证：只看第一个邻图，把 host/邻图顶点、offset、转换后的 host 顶点打出来
                    if (ns2.Count > 0 && ns2[0].map != null && !ns2[0].map.Disposed)
                    {
                        var m0 = ns2[0].map;
                        var np0 = SeamlessPolygonGeometry.GetMapPolygon(m0);
                        var off = ns2[0].offset;
                        sb2.Append("\n[FootprintDump] hostSize=").Append(host.Size.x)
                           .Append(" nb=").Append(m0.uniqueID).Append(" nbSize=").Append(m0.Size.x)
                           .Append(" offset=").Append(off);
                        var hostPolyDump = SeamlessPolygonGeometry.GetMapPolygon(host);
                        sb2.Append("\n  hostPoly=");
                        for (var k = 0; k < hostPolyDump.Count; k++)
                            sb2.Append('(').Append(hostPolyDump[k].x.ToString("F1")).Append(',').Append(hostPolyDump[k].y.ToString("F1")).Append(')');
                        sb2.Append("\n  nbPoly  =");
                        for (var k = 0; k < np0.Count; k++)
                            sb2.Append('(').Append(np0[k].x.ToString("F1")).Append(',').Append(np0[k].y.ToString("F1")).Append(')');
                        sb2.Append("\n  hostInNb=");
                        for (var k = 0; k < hostPolyDump.Count; k++)
                            sb2.Append('(').Append((hostPolyDump[k].x - off.x).ToString("F1")).Append(',')
                                       .Append((hostPolyDump[k].y - off.z).ToString("F1")).Append(')');
                        var aHost = PolyArea(hostPolyDump);
                        var aNb = PolyArea(np0);
                        sb2.Append("\n  areaHost=").Append(aHost.ToString("F0")).Append(" areaNb=").Append(aNb.ToString("F0"))
                           .Append(" hostCenterInNb=(").Append((host.Size.x * 0.5f - off.x).ToString("F1")).Append(',')
                           .Append((host.Size.z * 0.5f - off.z).ToString("F1")).Append(')');
                    }
                    File.AppendAllText(gate + ".txt", sb2.Append('\n').ToString());
                    File.WriteAllText(clipGate + ".done", "1");
                }
            }
            catch (System.Exception ex) { try { File.AppendAllText(gate + ".txt", "[Footprint] err " + ex.Message + "\n"); } catch { } }

            // 一次性：多边形拼接检查（相邻图各自的六边形是否铺满，有没有 1 格缝/重叠）
            try
            {
                var seamGate = Path.Combine(dir, "rex-poly-tile");
                if (File.Exists(seamGate) && !File.Exists(seamGate + ".done"))
                {
                    var ns = SeamlessTileGraph.GetAllNeighbors(host);
                    var ids = new System.Collections.Generic.List<int>();
                    var polys = new System.Collections.Generic.List<System.Collections.Generic.List<Vector2>>();
                    var sizes = new System.Collections.Generic.List<int>();
                    ids.Add(host.uniqueID);
                    polys.Add(SeamlessPolygonGeometry.BuildPolygonVertices(host.Tile.tileId, host.Size.x));
                    sizes.Add(host.Size.x);
                    for (var i = 0; i < ns.Count; i++)
                    {
                        var m = ns[i].map;
                        if (m == null || m.Disposed) continue;
                        ids.Add(m.uniqueID);
                        polys.Add(SeamlessPolygonGeometry.BuildPolygonVertices(m.Tile.tileId, m.Size.x));
                        sizes.Add(m.Size.x);
                    }
                    var gap = 0; var overlap = 0; var inside = 0; var total = 0;
                    var gapSamples = new System.Text.StringBuilder();
                    for (var z = 0; z < host.Size.z; z++)
                    for (var x = 0; x < host.Size.x; x++)
                    {
                        var hits = 0;
                        for (var pi = 0; pi < polys.Count; pi++)
                        {
                            var local = new IntVec3(x, 0, z);
                            if (pi > 0)
                            {
                                var off = ns[pi - 1].offset;
                                local = new IntVec3(x - off.x, 0, z - off.z);
                            }
                            if (local.x < 0 || local.z < 0 || local.x >= sizes[pi] || local.z >= sizes[pi]) continue;
                            if (SeamlessPolygonGeometry.ContainsPoint(polys[pi], sizes[pi], local)) hits++;
                        }
                        total++;
                        if (hits == 0) { gap++; if (gapSamples.Length < 160) gapSamples.Append('(').Append(x).Append(',').Append(z).Append(')'); }
                        else if (hits > 1) overlap++;
                        else inside++;
                    }
                    File.AppendAllText(gate + ".txt",
                        "[PolyTile] host=" + host.uniqueID + " maps=" + polys.Count + " total=" + total
                        + " inside=" + inside + " gap=" + gap + " overlap=" + overlap
                        + " gapSamples=" + gapSamples + "\n");
                    File.WriteAllText(seamGate + ".done", "1");
                }
            }
            catch (System.Exception ex) { try { File.AppendAllText(gate + ".txt", "[PolyTile] err " + ex.Message + "\n"); } catch { } }
            try { File.AppendAllText(gate + ".txt", sb.Append('\n').ToString()); } catch { }
            sb.Clear();
            sb.Append("[Mouse] asm=").Append(System.IO.Path.GetFileName(typeof(DevClickResolveLog).Assembly.Location))
              .Append('@').Append(System.IO.File.GetLastWriteTime(typeof(DevClickResolveLog).Assembly.Location).ToString("HH:mm:ss"))
              .Append(" master=").Append(BorderlessSettings.MasterEnabled)
              .Append(" host=").Append(host.uniqueID)
              .Append(" mouse=").Append(mouseWorld.ToString("F2"))
              .Append(" cell=").Append(cell);
            try
            {
                var real = cell.InBounds(host) && host.terrainGrid != null
                           && host.terrainGrid.TerrainAt(cell) != null
                           && host.terrainGrid.TerrainAt(cell).defName != "RimExodus_Void";
                sb.Append(" hostReal=").Append(real);
                for (var dz = -4; dz <= 4; dz++)
                for (var dx = -4; dx <= 4; dx++)
                {
                    var hc = new IntVec3(cell.x + dx, 0, cell.z + dz);
                    if (!hc.InBounds(host)) continue;
                    var hg = host.thingGrid;
                    if (hg == null) continue;
                    var anyH = false;
                    foreach (var th2 in hg.ThingsAt(hc))
                    {
                        if (th2 == null) continue;
                        if (!anyH) { sb.Append(" hostTh@(").Append(dx).Append(',').Append(dz).Append(")="); anyH = true; }
                        sb.Append(th2.def?.defName).Append(',');
                    }
                }
                var sel = Find.Selector?.SingleSelectedThing;
                sb.Append(" selected=").Append(sel == null ? "-" : (sel.def?.defName + "@" + sel.Position + " m" + (sel.MapHeld != null ? sel.MapHeld.uniqueID : -1)));
                var neighbors = SeamlessTileGraph.GetAllNeighbors(host);
                for (var i = neighbors.Count - 1; i >= 0; i--)
                {
                    var n = neighbors[i];
                    if (n.map == null || n.map.Disposed) continue;
                    var local = cell - n.offset;
                    sb.Append(" | m").Append(n.map.uniqueID).Append(" local=").Append(local);
                    if (!local.InBounds(n.map)) { sb.Append("(oob)"); continue; }
                    var terr = n.map.terrainGrid?.TerrainAt(local);
                    sb.Append(' ').Append(terr?.defName ?? "-");
                    // 最近实体（半径 40）：如果石头在别处，说明「看到的位置」和「数据位置」有系统性偏移。
                    {
                        Thing nearest = null;
                        var best = 9999;
                        try
                        {
                            var all = n.map.listerThings?.AllThings;
                            if (all != null)
                                for (var q = 0; q < all.Count; q++)
                                {
                                    var t = all[q];
                                    if (t == null || t.Destroyed || !t.Spawned) continue;
                                    var d = (t.Position - local).LengthHorizontalSquared;
                                    if (d < best) { best = d; nearest = t; }
                                }
                        }
                        catch { }
                        if (nearest != null && best <= 1600)
                            sb.Append(" nearest=").Append(nearest.def?.defName)
                              .Append('@').Append(nearest.Position)
                              .Append(" d=").Append(Mathf.Sqrt(best).ToString("F1"));
                    }
                    // 3x3 邻域扫实体：如果石头在隔壁一格，说明「看到的位置」和「路由查的位置」差 1 格。
                    for (var dz = -4; dz <= 4; dz++)
                    for (var dx = -4; dx <= 4; dx++)
                    {
                        var c2 = new IntVec3(local.x + dx, 0, local.z + dz);
                        if (!c2.InBounds(n.map)) continue;
                        var grid = n.map.thingGrid;
                        if (grid == null) continue;
                        var any = false;
                        foreach (var t2 in grid.ThingsAt(c2))
                        {
                            if (t2 == null) continue;
                            if (!any) { sb.Append(" th@(").Append(dx).Append(',').Append(dz).Append(")="); any = true; }
                            sb.Append(t2.def?.defName).Append(',');
                        }
                    }
                    try
                    {
                        var poly = SeamlessPolygonGeometry.BuildPolygonVertices(n.map.Tile.tileId, n.map.Size.x);
                        sb.Append(" inPoly=").Append(SeamlessPolygonGeometry.ContainsPoint(poly, n.map.Size.x, local));
                    }
                    catch { }
                }
                if (Patch_ClickOwnerTopmost.TryRoute(mouseWorld, host, out var routeMap, out var routeCell))
                    sb.Append(" ROUTE->m").Append(routeMap?.uniqueID ?? -1).Append(':').Append(routeCell);
                else sb.Append(" ROUTE->none");
            }
            catch (System.Exception ex)
            {
                sb.Append(" ERR ").Append(ex.Message);
            }
            try { File.AppendAllText(gate + ".txt", sb.Append('\n').ToString()); } catch { }
        }
    }
}
#endif
