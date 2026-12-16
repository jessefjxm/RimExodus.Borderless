using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using RimExodus;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 清掉站在 `RimExodus_Void` 上的实体（2026-12-08，修 bug31「邻居海洋图里凭空出现一扇门」）。
    ///
    /// 【成因】RE 在 389 把多边形外铺成 void 时清过一次实体，但**之后**的 genStep 还会往回放东西：
    /// 定居点（400）、CriticalStructures（500）、mutator、以及 `SeamlessSeamOverride` 从邻图基础快照
    /// 复制过来的建筑。这些实体在 void 格上一样会被 `SectionLayer_Things` **画出来**（things 层不按多边形裁剪），
    /// 于是本图方框里、六边形外那一圈"谁都不归属"的格子上会出现孤零零的门/墙，落在邻图的画面里。
    /// 同一个原因也让点击落空：点在那种格子上时没有任何多边形包含它，`TryResolveMapPosition` 返回失败，
    /// 玩家看到"点得到却点不动"（用户报的 bug30 里的"点了没反应"）。
    ///
    /// 【修法】`Map.FinalizeInit`（读档/生成完成、第一帧绘制之前）扫一遍实体，位置地形是
    /// `RimExodus_Void` 的直接 `Destroy(Vanish)`。用**地形**判定而不是重算接缝带几何：
    /// 389 之后"void 地形 ⇔ 该格不属于本图且不在接缝带"，这是同一口径，且零额外内存/计算。
    ///
    /// 【保护】不动 Pawn；不动 `RimExodus_VoidRockLink`（它的职责就是站在 void 上给 LinkGrid 供岩 flag）；
    /// 不动任何非 void 格上的东西（含传送点：它们在接缝带里，地形不是 void）。
    ///
    /// 【门控】总开关 + `vertexPatch`（同属"归属/顶点"这一套新思路）。旧档读档时也会跑一次 ——
    /// 这正是修掉存档里已存在的那扇门的方式；不改地形、不重算网格，只 DeSpawn 实体。
    /// </summary>
    internal static class VoidThingCleanup
    {
        private const string LinkDefName = "RimExodus_VoidRockLink";
        private static int runs;

        internal static void Install(Harmony harmony)
        {
            try
            {
                var target = AccessTools.Method(typeof(Map), nameof(Map.FinalizeInit));
                if (target == null)
                {
                    Log.Warning("[RimExodus.Borderless] void thing cleanup not installed: Map.FinalizeInit not found");
                    return;
                }
                harmony.Patch(target, postfix: new HarmonyMethod(
                    AccessTools.Method(typeof(VoidThingCleanup), nameof(Postfix))));
                Log.Message("[RimExodus.Borderless] void thing cleanup bound (things on RimExodus_Void are removed).");
                WriteInstallMarker("void thing cleanup: bound=1/1");
            }
            catch (Exception ex)
            {
                Log.Warning("[RimExodus.Borderless] void thing cleanup bind failed: " + ex.Message);
            }
        }

        /// <summary>安装结果落文件（dev 用）：`Log.Message` 在本包加载环境里不出现在 Player.log。</summary>
        private static void WriteInstallMarker(string line)
        {
            try
            {
                if (!File.Exists(Path.Combine(Path.GetTempPath(), "rex-vertexdump"))) return;
                File.AppendAllText(Path.Combine(Path.GetTempPath(), "rex-patch-install.txt"), line + "\n");
            }
            catch
            {
            }
        }

        private static bool Active
        {
            get
            {
                if (!BorderlessSettings.MasterEnabled) return false;
                var settings = BorderlessMod.Settings;
                return settings == null || settings.vertexPatch;
            }
        }

        private static void Postfix(Map __instance)
        {
            if (!Active) return;
            var map = __instance;
            if (map == null || map.Disposed) return;
            try
            {
                var voidDef = DefDatabase<TerrainDef>.GetNamedSilentFail("RimExodus_Void");
                if (voidDef == null) return;

                // **必须是无缝世界的图**：普通地图的 `map.Tile` 也有效，但它的"多边形"是 RE 才有的概念；
                // 对普通图套用会把它方形框四个角的东西当"多边形外"删掉。判据用公开 API：
                // 没有无缝邻居 ⇒ 不在无缝世界里 ⇒ 直接跳过（2026-12-08 自查发现）。
                SeamLiveMirror.MarkFinalized(map);
                var neighborBuf = new List<SeamlessTileGraph.NeighborInfo>();
                try { SeamlessTileGraph.PopulateNeighbors(map, neighborBuf); }
                catch { neighborBuf.Clear(); }
                if (neighborBuf.Count == 0) return;

                var all = map.listerThings.AllThings;
                if (all == null || all.Count == 0) return;

                var victims = new List<Thing>();
                var outsidePoly = new List<string>();
                // 多边形（用于审计"实体在自己图的多边形外"——bug31 的门就属于这一类）。
                List<Vector2> polygon = null;
                var worldTile = map.Tile;
                if (worldTile.Valid)
                {
                    try
                    {
                        polygon = SeamlessPolygonGeometry.BuildPolygonVertices(worldTile.tileId, map.Size.x);
                    }
                    catch { polygon = null; }
                }

                for (var i = 0; i < all.Count; i++)
                {
                    var thing = all[i];
                    if (thing == null || thing.Destroyed) continue;
                    if (thing is Pawn) continue;
                    if (thing.def != null && thing.def.defName == LinkDefName) continue;
                    var cell = thing.PositionHeld;
                    if (!cell.InBounds(map)) continue;
                    var terrain = map.terrainGrid.TerrainAt(cell);
                    if (terrain == voidDef)
                    {
                        victims.Add(thing);
                        continue;
                    }
                    // 审计：不是 void，但格中心在这张图的多边形外 —— 这些实体照样会被本图的
                    // things 层画出来，却没有任何多边形认领它们（点不动、还会飘在邻图的画面上）。
                    if (polygon != null && polygon.Count >= 3 && outsidePoly.Count < 10
                        && !SeamlessPolygonGeometry.ContainsPoint(polygon, map.Size.x, cell))
                    {
                        outsidePoly.Add(thing.def?.defName + "@" + cell.x + "," + cell.z
                            + "(" + (terrain?.defName ?? "null") + ")");
                    }
                }

                for (var i = 0; i < victims.Count; i++)
                {
                    // 2026-12-16（bug225）：清理本图 void 幽灵副本时不得触发 SeamLiveMirror.DestroyPrefix
                    // 的镜像传播（否则会连带删掉覆盖同一世界格的其它图真建筑）。改走 DestroyLocalThing：
                    // 内部临时置位 mirroring 守卫；异常仍逐项吞掉，单个失败不中断其余清理。
                    try { SeamLiveMirror.DestroyLocalThing(victims[i]); } catch { }
                }

                Report(map, all.Count, victims, outsidePoly);
            }
            catch (Exception ex)
            {
                if (runs++ < 3) Log.Warning("[RimExodus.Borderless] void thing cleanup failed: " + ex.Message);
            }
        }

        /// <summary>dev 探针（`%TEMP%\rex-vertexdump` 门控）+ 一条正常日志（数量小、只在读档时出现）。</summary>
        private static void Report(Map map, int scanned, List<Thing> victims, List<string> outsidePoly)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append("map=").Append(map.uniqueID).Append(" scanned=").Append(scanned)
              .Append(" removed=").Append(victims.Count).Append(" defs=");
            var shown = 0;
            for (var i = 0; i < victims.Count && shown < 10; i++, shown++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(victims[i].def?.defName ?? "null");
            }
            if (outsidePoly.Count > 0)
            {
                sb.Append(" outsidePoly=").Append(outsidePoly.Count).Append(" [");
                for (var i = 0; i < outsidePoly.Count; i++)
                {
                    if (i > 0) sb.Append(' ');
                    sb.Append(outsidePoly[i]);
                }
                sb.Append(']');
            }
            var line = "[RimExodus.Borderless] void thing cleanup: " + sb;
            try
            {
                if (File.Exists(Path.Combine(Path.GetTempPath(), "rex-vertexdump")))
                    File.AppendAllText(Path.Combine(Path.GetTempPath(), "rex-voidcleanup.txt"), line + "\n");
            }
            catch
            {
            }
        }
    }
}
