// dev-only：发布构建用 `#if RIMEXODUS_DEV_PROBES` 排除（构建时 -p:DevProbes=true 才编进来）。
#if RIMEXODUS_DEV_PROBES
using System;
using System.Globalization;
using System.IO;
using HarmonyLib;
using RimWorld;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// dev 专用：把 `%TEMP%\rex-spawn.txt` 里的一行 `map,x,z,thingDefName` 生成到**指定地图**上。
    /// 用于验证「一个数据副本 + 两份视角」：物品只存在于其中一张图时，从另一张图看能不能看到它、
    /// 点击能不能路由过去。
    ///
    /// 只在 `%TEMP%\rex-vertexdump` 存在时工作（与其它 dev 探针同一道门）；内容变化才执行一次。
    /// </summary>
    [HarmonyPatch(typeof(CameraDriver), nameof(CameraDriver.Update))]
    public static class DevSpawnOnMap
    {
        private static string lastToken = string.Empty;

        public static void Postfix()
        {
            try
            {
                var dir = Path.GetTempPath();
                if (!File.Exists(Path.Combine(dir, "rex-vertexdump"))) return;
                var path = Path.Combine(dir, "rex-spawn.txt");
                if (!File.Exists(path)) return;

                var text = File.ReadAllText(path).Trim();
                if (string.IsNullOrEmpty(text) || text == lastToken) return;

                var parts = text.Split(',');
                if (parts.Length < 4) return;
                if (!int.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var mapId)) return;
                if (!int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var x)) return;
                if (!int.TryParse(parts[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var z)) return;
                var def = DefDatabase<ThingDef>.GetNamedSilentFail(parts[3].Trim());
                if (def == null) return;

                Map target = null;
                var maps = Find.Maps;
                for (var i = 0; i < maps.Count; i++)
                {
                    if (maps[i] != null && !maps[i].Disposed && maps[i].uniqueID == mapId) { target = maps[i]; break; }
                }
                if (target == null) return;
                var cell = new IntVec3(x, 0, z);
                if (!cell.InBounds(target)) return;

                lastToken = text;
                var count = 1;
                if (parts.Length >= 5)
                    int.TryParse(parts[4].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out count);
                if (count < 1) count = 1;
                if (count > 60) count = 60;
                var spawned = 0;
                for (var k = 0; k < count; k++)
                {
                    try
                    {
                        var thing = ThingMaker.MakeThing(def);
                        GenSpawn.Spawn(thing, cell, target);
                        spawned++;
                    }
                    catch { }
                }
                File.AppendAllText(Path.Combine(dir, "rex-spawn.log"),
                    "map=" + mapId + " cell=" + x + "," + z + " def=" + def.defName
                    + " count=" + spawned + "\n");
            }
            catch
            {
            }
        }
    }
}
#endif
