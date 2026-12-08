// dev-only：发布构建用 `#if RIMEXODUS_DEV_PROBES` 排除（构建时 -p:DevProbes=true 才编进来）。
#if RIMEXODUS_DEV_PROBES
using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using RimExodus;
using RimWorld;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// dev：**旧档物品双份报告**（只报告，不删除、不移动）。
    ///
    /// 背景：`seam-one-copy-two-views` 只保证**新图**从生成起就只有一份；旧档里上一版
    /// `SpawnSetup` 镜像产生的双份仍然存在。这里给出一份清单，让用户先看数量再决定要不要清理。
    ///
    /// 规则（按复核意见）：
    /// - 只认"世界格 + def + stuff + 堆叠数"全部相同的**精确重复**；
    /// - 堆叠数不同 → 只计入 `diffStack`，不当作可删重复（可能是玩家搬过/合并过）；
    /// - 保留多边形内那份（owner），把多边形外那份标为候选删除；两边都在/都不在多边形内 →
    ///   记为 `ambiguous`，同样不删。
    ///
    /// 门控：`%TEMP%\rex-dedup-report`（存在才扫，一次会话一次）；**任何情况下都不删除**。
    /// `%TEMP%\rex-dedup-apply` 目前**不生效**，只会在日志里写一行说明（apply 分支等用户确认后再做）。
    /// </summary>
    [HarmonyPatch(typeof(CameraDriver), nameof(CameraDriver.Update))]
    public static class DevDedupReport
    {
        private static bool scanned;

        public static void Postfix()
        {
            try
            {
                var dir = Path.GetTempPath();
                if (!File.Exists(Path.Combine(dir, "rex-vertexdump"))) return;
                if (!File.Exists(Path.Combine(dir, "rex-dedup-report"))) return;
                if (scanned) return;
                if (Find.Maps == null || Find.Maps.Count < 4) return;

                var sb = new System.Text.StringBuilder();
                var maps = Find.Maps;
                var pairs = 0;
                var exact = 0;
                var diffStack = 0;
                var ambiguous = 0;
                var samples = new List<string>(10);

                for (var i = 0; i < maps.Count; i++)
                {
                    var a = maps[i];
                    if (a == null || a.Disposed || a.IsPocketMap || !a.Tile.Valid) continue;
                    for (var j = 0; j < maps.Count; j++)
                    {
                        var b = maps[j];
                        if (b == null || b.Disposed || b.IsPocketMap || b == a || !b.Tile.Valid) continue;
                        if (b.uniqueID <= a.uniqueID) continue;
                        if (b.Size.x != a.Size.x) continue;
                        if (!VertexPatch.TryComputeOffset(a.Tile, a.Size.x, b.Tile, b.Size.x, out var offset)) continue;
                        pairs++;

                        for (var x = 0; x < a.Size.x; x++)
                        for (var z = 0; z < a.Size.z; z++)
                        {
                            var local = new IntVec3(x - offset.x, 0, z - offset.z);
                            if (!local.InBounds(b)) continue;
                            var cell = new IntVec3(x, 0, z);
                            var la = a.thingGrid?.ThingsListAt(cell);
                            var lb = b.thingGrid?.ThingsListAt(local);
                            if (la == null || lb == null || la.Count == 0 || lb.Count == 0) continue;

                            for (var p = 0; p < la.Count; p++)
                            {
                                var ta = la[p];
                                if (!IsCandidate(ta)) continue;
                                for (var q = 0; q < lb.Count; q++)
                                {
                                    var tb = lb[q];
                                    if (!IsCandidate(tb)) continue;
                                    if (ta.def != tb.def) continue;
                                    if (ta.def.MadeFromStuff && ta.Stuff != tb.Stuff) continue;

                                    if (ta.stackCount != tb.stackCount)
                                    {
                                        diffStack++;
                                        if (samples.Count < 10)
                                            samples.Add("diffStack " + ta.def.defName + " a=" + a.uniqueID + "@" + x + "," + z
                                                        + "(" + ta.stackCount + ") b=" + b.uniqueID + "@" + local.x + "," + local.z
                                                        + "(" + tb.stackCount + ")");
                                        continue;
                                    }

                                    var inA = SeamShadowReadOnly.InsideOwnPolygon(a, cell);
                                    var inB = SeamShadowReadOnly.InsideOwnPolygon(b, local);
                                    string keep;
                                    string drop;
                                    if (inA == 1 && inB == 0) { exact++; keep = "a"; drop = "b"; }
                                    else if (inB == 1 && inA == 0) { exact++; keep = "b"; drop = "a"; }
                                    else
                                    {
                                        ambiguous++;
                                        if (samples.Count < 10)
                                            samples.Add("ambiguous " + ta.def.defName + " a=" + a.uniqueID + "@" + x + "," + z
                                                        + " inPolyA=" + inA + " b=" + b.uniqueID + "@" + local.x + "," + local.z
                                                        + " inPolyB=" + inB);
                                        continue;
                                    }

                                    if (samples.Count < 10)
                                        samples.Add("exact " + ta.def.defName + " stack=" + ta.stackCount
                                                    + " keep=" + keep + " drop=" + drop
                                                    + " a=" + a.uniqueID + "@" + x + "," + z
                                                    + " b=" + b.uniqueID + "@" + local.x + "," + local.z);
                                    break;
                                }
                            }
                        }
                    }
                }

                if (pairs == 0) return;   // 邻居表还没就绪，下次再试
                scanned = true;

                sb.Append("dedupReport pairs=").Append(pairs)
                  .Append(" exact=").Append(exact)
                  .Append(" diffStack=").Append(diffStack)
                  .Append(" ambiguous=").Append(ambiguous)
                  .Append(" apply=").Append(File.Exists(Path.Combine(dir, "rex-dedup-apply")) ? "REQUESTED-BUT-NOT-IMPLEMENTED" : "off")
                  .Append('\n');
                for (var i = 0; i < samples.Count; i++) sb.Append("  ").Append(samples[i]).Append('\n');
                File.WriteAllText(Path.Combine(dir, "rex-dedup-report.txt"), sb.ToString());
            }
            catch (Exception ex)
            {
                try
                {
                    File.AppendAllText(Path.Combine(Path.GetTempPath(), "rex-dedup-report.txt"),
                        "dedupReport failed " + ex.GetType().Name + ":" + ex.Message + "\n");
                }
                catch { }
            }
        }

        private static bool IsCandidate(Thing t)
        {
            if (t == null || t.Destroyed || !t.Spawned) return false;
            if (t.def == null) return false;
            if (t is Pawn) return false;
            if (t is Filth) return false;   // 污物是有意的两份，不参与去重报告
            return t.def.category == ThingCategory.Item
                   || (t.def.building != null && !t.def.building.isNaturalRock && !t.def.mineable);
        }
    }
}
#endif
