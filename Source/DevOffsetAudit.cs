// dev-only：发布构建用 `#if RIMEXODUS_DEV_PROBES` 排除（构建时 -p:DevProbes=true 才编进来）。
//
// bug61「不同地图视角邻图偏移一格」取证：门控 `%TEMP%\rex-offset-audit`。
// 每 ~120 帧把当前图与每个邻图的**双向邻居表 offset** 打出来，检查 A→B 是否严格等于 −(B→A)。
// 不相等 = 邻居表本身不对称（换焦点就会错一格）；相等但画面仍错位 = 相机/渲染侧。
#if RIMEXODUS_DEV_PROBES
using System.Collections.Generic;
using System.IO;
using System.Text;
using HarmonyLib;
using RimExodus;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    [HarmonyPatch(typeof(Game), nameof(Game.UpdatePlay))]
    internal static class DevOffsetAudit
    {
        private static int lastFrame = -9999;
        private static readonly List<SeamlessTileGraph.NeighborInfo> neighbors =
            new List<SeamlessTileGraph.NeighborInfo>();

        private static void Postfix()
        {
            if (Time.frameCount - lastFrame < 120) return;
            lastFrame = Time.frameCount;
            var dir = Path.GetTempPath();
            var gate = Path.Combine(dir, "rex-offset-audit");
            if (!File.Exists(gate)) return;
            var host = Find.CurrentMap;
            if (host == null) return;
            var sb = new StringBuilder();
            sb.Append("[OffsetAudit] host=").Append(host.uniqueID)
              .Append(" root=").Append(Find.CameraDriver != null ? CameraPan.RootPosition(Find.CameraDriver).ToString("F2") : "-");
            neighbors.Clear();
            SeamlessTileGraph.PopulateNeighbors(host, neighbors);
            for (var i = 0; i < neighbors.Count; i++)
            {
                var map = neighbors[i].map;
                if (map == null || map.Disposed) continue;
                var forward = neighbors[i].offset;
                var back = SeamlessTileGraph.GetAllNeighbors(map);
                var found = false;
                for (var j = 0; j < back.Count; j++)
                {
                    if (back[j].map != host) continue;
                    found = true;
                    var backward = back[j].offset;
                    var symmetric = forward.x == -backward.x && forward.z == -backward.z;
                    sb.Append(" | m").Append(map.uniqueID)
                      .Append(" fwd=").Append(forward)
                      .Append(" bwd=").Append(backward)
                      .Append(symmetric ? " OK" : " **ASYMMETRIC**");
                    break;
                }
                if (!found) sb.Append(" | m").Append(map.uniqueID).Append(" reverse-link MISSING");
            }
            try { File.AppendAllText(gate + ".txt", sb.Append('\n').ToString()); } catch { }
        }
    }
}
#endif
