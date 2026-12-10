// dev-only：发布构建用 `#if RIMEXODUS_DEV_PROBES` 排除（构建时 -p:DevProbes=true 才编进来）。
//
// 复现 bug61（不同地图视角邻图偏移一格）用：
// `%TEMP%\rex-spawn-colonist.txt` 内容 `map,x,z`（uniqueID + 格坐标），内容变化时在指定地图生成一名玩家殖民者。
// 殖民者栏会出现该图的头像分组；点头像切焦点即可复现「从别的图切过去」的路径。
// 门控与其它 dev 探针一致：需要 `%TEMP%\rex-vertexdump`。
#if RIMEXODUS_DEV_PROBES
using System;
using System.Globalization;
using System.IO;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    [HarmonyPatch(typeof(CameraDriver), nameof(CameraDriver.Update))]
    internal static class DevSpawnColonist
    {
        private static string lastToken = string.Empty;
        private static int lastCheckFrame = -9999;

        private static void Postfix()
        {
            try
            {
                if (Time.frameCount - lastCheckFrame < 30) return;
                lastCheckFrame = Time.frameCount;
                var dir = Path.GetTempPath();
                if (!File.Exists(Path.Combine(dir, "rex-vertexdump"))) return;
                var path = Path.Combine(dir, "rex-spawn-colonist.txt");
                if (!File.Exists(path)) return;

                var text = File.ReadAllText(path).Trim();
                if (string.IsNullOrEmpty(text) || text == lastToken) return;
                lastToken = text;

                var parts = text.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 3) return;
                if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mapId)) return;
                if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var x)) return;
                if (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var z)) return;

                Map map = null;
                foreach (var m in Find.Maps)
                {
                    if (m.uniqueID != mapId) continue;
                    map = m;
                    break;
                }
                if (map == null) { Log.Warning("[SpawnColonist] map not found: " + mapId); return; }
                var cell = new IntVec3(x, 0, z);
                if (!cell.InBounds(map)) { Log.Warning("[SpawnColonist] cell out of bounds: " + cell); return; }

                var pawn = PawnGenerator.GeneratePawn(new PawnGenerationRequest(
                    PawnKindDefOf.Colonist, Faction.OfPlayer, forceGenerateNewPawn: true));
                GenSpawn.Spawn(pawn, cell, map, WipeMode.Vanish);
                Log.Warning("[SpawnColonist] spawned " + pawn.LabelShort + " on map " + mapId + " at " + cell);
            }
            catch (Exception ex)
            {
                Log.Warning("[SpawnColonist] failed: " + ex);
            }
        }
    }
}
#endif
