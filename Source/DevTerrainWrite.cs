// dev-only：发布构建用 `#if RIMEXODUS_DEV_PROBES` 排除（构建时 -p:DevProbes=true 才编进来）。
#if RIMEXODUS_DEV_PROBES
using System;
using System.Globalization;
using System.IO;
using HarmonyLib;
using RimExodus;
using RimWorld;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// dev 专用：把 `%TEMP%\rex-terrain-write.txt` 里的一行 `x,z,defName` 应用到**当前图**的那一格地形。
    /// 用于验证 `SeamLiveMirror`（接缝运行时地形镜像）是否真的把改动复制到了覆盖同一世界格的其它图。
    ///
    /// 用法：游戏进档后写这个文件，下一帧生效；改文件内容即再执行一次（同内容不重复执行）。
    /// 只在 `%TEMP%\rex-vertexdump` 存在时工作（与其它 dev 探针同一道门）。
    /// </summary>
    [HarmonyPatch(typeof(CameraDriver), nameof(CameraDriver.Update))]
    public static class DevTerrainWrite
    {
        private static string lastToken = string.Empty;

        public static void Postfix()
        {
            try
            {
                var dir = Path.GetTempPath();
                if (!File.Exists(Path.Combine(dir, "rex-vertexdump"))) return;
                var path = Path.Combine(dir, "rex-terrain-write.txt");
                if (!File.Exists(path)) return;

                var text = File.ReadAllText(path).Trim();
                if (string.IsNullOrEmpty(text) || text == lastToken) return;

                var map = Find.CurrentMap;
                if (map == null || map.Disposed) return;

                var parts = text.Split(',');
                if (parts.Length < 3) return;
                if (!int.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var x)) return;
                if (!int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var z)) return;
                var def = DefDatabase<TerrainDef>.GetNamedSilentFail(parts[2].Trim());
                if (def == null) return;
                var cell = new IntVec3(x, 0, z);
                if (!cell.InBounds(map)) return;

                lastToken = text;
                var before = map.terrainGrid.TerrainAt(cell);
                map.terrainGrid.SetTerrain(cell, def);
                // 第 4 段可选：屋顶 defName（`-` 表示拆掉屋顶）
                if (parts.Length >= 4)
                {
                    var roofName = parts[3].Trim();
                    var roof = roofName == "-" ? null : DefDatabase<RoofDef>.GetNamedSilentFail(roofName);
                    if (roofName == "-" || roof != null) map.roofGrid.SetRoof(cell, roof);
                }
                // 第 5 段可选：`1` 表示顺手销毁该格 edifice（验证岩体镜像）
                if (parts.Length >= 6 && !string.IsNullOrEmpty(parts[5].Trim()))
                {
                    var thingDef = DefDatabase<ThingDef>.GetNamedSilentFail(parts[5].Trim());
                    if (thingDef != null)
                    {
                        var t = ThingMaker.MakeThing(thingDef);
                        GenSpawn.Spawn(t, cell, map);
                        Report(map, cell, before, def, thingDef.defName);
                    }
                }
                if (parts.Length >= 5 && parts[4].Trim() == "1")
                {
                    var edifice = cell.GetEdifice(map);
                    if (edifice != null) edifice.Destroy(DestroyMode.Vanish);
                }
                Report(map, cell, before, def);
            }
            catch
            {
            }
        }

        private static void Report(Map map, IntVec3 cell, TerrainDef before, TerrainDef after, string extra = null)
        {
            try
            {
                File.AppendAllText(Path.Combine(Path.GetTempPath(), "rex-terrain-write.log"),
                    "map=" + map.uniqueID + " cell=" + cell.x + "," + cell.z
                    + " before=" + (before?.defName ?? "null") + " after=" + after.defName
                    + (extra == null ? string.Empty : " spawned=" + extra) + "\n");
            }
            catch
            {
            }
        }
    }
}
#endif
