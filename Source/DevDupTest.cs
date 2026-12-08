// dev-only：发布构建用 `#if RIMEXODUS_DEV_PROBES` 排除（构建时 -p:DevProbes=true 才编进来）。
#if RIMEXODUS_DEV_PROBES
using System;
using System.Globalization;
using System.IO;
using HarmonyLib;
using RimExodus;
using RimWorld;
using Verse;
using Verse.AI;

namespace RimExodusBorderless
{
    /// <summary>
    /// dev 专用：**旧档双份形态**的影子判定验收。
    ///
    /// `%TEMP%\rex-duptest.txt` = `x,z[,defName]`。在**当前图**的 (x,z) 和某个覆盖同一世界格的
    /// 邻图的映射格上各放一份同样的东西（这就是"旧档双份"的形态），然后报告两份各自的：
    /// 是否在本图多边形内 / 是否被判为影子 / 原版搬运判定结果 / 该 def 的跨图总量。
    ///
    /// 期望（修正后的判据）：
    /// - 多边形内那份 **不是** 影子 → 可搬；
    /// - 多边形外那份 **是** 影子 → 不可搬；
    /// - 所以"只搬得走一份、总量只加一次"。
    ///
    /// 只在 `%TEMP%\rex-vertexdump` 存在时工作；内容变化才执行一次。
    /// </summary>
    [HarmonyPatch(typeof(CameraDriver), nameof(CameraDriver.Update))]
    public static class DevDupTest
    {
        private static string lastToken = string.Empty;

        public static void Postfix()
        {
            try
            {
                var dir = Path.GetTempPath();
                if (!File.Exists(Path.Combine(dir, "rex-vertexdump"))) return;
                var path = Path.Combine(dir, "rex-duptest.txt");
                if (!File.Exists(path)) return;

                var text = File.ReadAllText(path).Trim();
                if (string.IsNullOrEmpty(text) || text == lastToken) return;
                var parts = text.Split(',');
                if (parts.Length < 2) return;
                if (!int.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var x)) return;
                if (!int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var z)) return;
                var defName = parts.Length >= 3 && !string.IsNullOrEmpty(parts[2].Trim()) ? parts[2].Trim() : "Silver";
                var def = DefDatabase<ThingDef>.GetNamedSilentFail(defName);
                if (def == null) return;

                var host = Find.CurrentMap;
                if (host == null || host.Disposed) return;
                var hostCell = new IntVec3(x, 0, z);
                if (!hostCell.InBounds(host)) return;

                // 找一张覆盖同一世界格的邻图
                Map other = null;
                var otherCell = IntVec3.Invalid;
                var maps = Find.Maps;
                for (var i = 0; i < maps.Count; i++)
                {
                    var m = maps[i];
                    if (m == null || m.Disposed || m == host || m.IsPocketMap || !m.Tile.Valid) continue;
                    if (m.Size.x != host.Size.x) continue;
                    if (!VertexPatch.TryComputeOffset(host.Tile, host.Size.x, m.Tile, m.Size.x, out var offset)) continue;
                    var local = new IntVec3(x - offset.x, 0, z - offset.z);
                    if (!local.InBounds(m)) continue;
                    other = m;
                    otherCell = local;
                    break;
                }
                if (other == null) return;

                lastToken = text;
                EnsureOne(host, hostCell, def);
                EnsureOne(other, otherCell, def);

                var sb = new System.Text.StringBuilder();
                sb.Append("dupTest host=").Append(host.uniqueID).Append('@').Append(x).Append(',').Append(z)
                  .Append(" other=").Append(other.uniqueID).Append('@').Append(otherCell.x).Append(',').Append(otherCell.z)
                  .Append(" def=").Append(def.defName)
                  .Append(" total=").Append(CountAll(def));
                AppendVerdict(sb, " hostVerdict", host, hostCell, def);
                AppendVerdict(sb, " otherVerdict", other, otherCell, def);
                sb.Append('\n');
                File.AppendAllText(Path.Combine(dir, "rex-duptest.log"), sb.ToString());
            }
            catch (Exception ex)
            {
                try
                {
                    File.AppendAllText(Path.Combine(Path.GetTempPath(), "rex-duptest.log"),
                        "failed " + ex.GetType().Name + ":" + ex.Message + "\n");
                }
                catch { }
            }
        }

        private static void AppendVerdict(System.Text.StringBuilder sb, string label, Map map, IntVec3 cell, ThingDef def)
        {
            var thing = FirstOfDef(map, cell, def);
            var insidePoly = SeamShadowReadOnly.InsideOwnPolygon(map, cell);
            if (thing == null)
            {
                sb.Append(label).Append("=none insidePoly=").Append(insidePoly);
                return;
            }
            var shadow = SeamShadowReadOnly.IsShadow(thing);
            var canAuto = -1;
            var pawn = FirstPawn(map);
            if (pawn != null)
            {
                try { canAuto = HaulAIUtility.PawnCanAutomaticallyHaul(pawn, thing, false) ? 1 : 0; }
                catch { }
            }
            sb.Append(label).Append("=insidePoly:").Append(insidePoly)
              .Append(" shadow:").Append(shadow ? 1 : 0)
              .Append(" canAuto:").Append(canAuto);
        }

        private static Pawn FirstPawn(Map map)
        {
            try
            {
                var all = map.mapPawns?.AllPawnsSpawned;
                return all != null && all.Count > 0 ? all[0] : null;
            }
            catch { return null; }
        }

        private static Thing FirstOfDef(Map map, IntVec3 cell, ThingDef def)
        {
            var list = map.thingGrid?.ThingsListAt(cell);
            if (list == null) return null;
            for (var i = 0; i < list.Count; i++)
            {
                var t = list[i];
                if (t != null && !t.Destroyed && t.def == def) return t;
            }
            return null;
        }

        private static void EnsureOne(Map map, IntVec3 cell, ThingDef def)
        {
            if (FirstOfDef(map, cell, def) != null) return;
            try
            {
                var t = ThingMaker.MakeThing(def);
                t.stackCount = Math.Min(20, Math.Max(1, def.stackLimit));
                GenSpawn.Spawn(t, cell, map);
            }
            catch { }
        }

        private static int CountAll(ThingDef def)
        {
            var total = 0;
            var maps = Find.Maps;
            for (var i = 0; i < maps.Count; i++)
            {
                var m = maps[i];
                if (m == null || m.Disposed) continue;
                var list = m.listerThings?.ThingsOfDef(def);
                if (list == null) continue;
                for (var k = 0; k < list.Count; k++)
                {
                    var t = list[k];
                    if (t == null || t.Destroyed || !t.Spawned) continue;
                    total += t.stackCount;
                }
            }
            return total;
        }
    }
}
#endif
