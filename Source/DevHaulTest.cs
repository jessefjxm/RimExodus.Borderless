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
    /// dev 专用：接缝"资源只增加一次"脚本化验收（`docs/design/seam-one-copy-two-views.md` §7.2）。
    ///
    /// `%TEMP%\rex-haul-test.txt` = `x,z[,defName][,count]`（默认 `Silver,20`）。执行顺序：
    /// 1. 记录当前图的 `resourceCounter` 里的银币数（游戏自己的资源口径）；
    /// 2. 在该格生成 20 银币；
    /// 3. 再读一次计数 → 必须只 +20（若有第二份可被计入，就会 +40）；
    /// 4. 记录该格 `thingGrid` 的堆数；
    /// 5. 把这些银币 `DeSpawn()` 掉（模拟被搬走）→ 计数必须回到初始值；
    /// 6. 全过程写 `rex-haul-test.log`。
    ///
    /// 只在 `%TEMP%\rex-vertexdump` 存在时工作；内容变化才执行一次。
    /// </summary>
    [HarmonyPatch(typeof(CameraDriver), nameof(CameraDriver.Update))]
    public static class DevHaulTest
    {
        private static string lastToken = string.Empty;

        public static void Postfix()
        {
            try
            {
                var dir = Path.GetTempPath();
                if (!File.Exists(Path.Combine(dir, "rex-vertexdump"))) return;
                var path = Path.Combine(dir, "rex-haul-test.txt");
                if (!File.Exists(path)) return;

                var text = File.ReadAllText(path).Trim();
                if (string.IsNullOrEmpty(text) || text == lastToken) return;

                var parts = text.Split(',');
                if (parts.Length < 2) return;
                if (!int.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var x)) return;
                if (!int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var z)) return;
                var defName = parts.Length >= 3 && !string.IsNullOrEmpty(parts[2].Trim()) ? parts[2].Trim() : "Silver";
                var count = 20;
                if (parts.Length >= 4)
                    int.TryParse(parts[3].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out count);
                if (count < 1) count = 20;

                var map = Find.CurrentMap;
                if (map == null || map.Disposed) return;
                var cell = new IntVec3(x, 0, z);
                if (!cell.InBounds(map)) return;
                var def = DefDatabase<ThingDef>.GetNamedSilentFail(defName);
                if (def == null) return;

                lastToken = text;
                // 资源计数器是周期 tick 更新的，立刻读拿不到新值；这里直接用"各图该 def 的总堆叠数"，
                // 它既能证明"只增加一次"，也能直接暴露"另一张图是否多出一份"。
                var before = CountAll(def);

                // 真实掉落是"一个堆"，不是 count 个单件；单件会和格上已有堆合并、被 stackLimit 截断，
                // 量出来的 delta 就不等于 count 了（上一版踩过：800 -> 801）。
                var stackSize = Math.Min(count, Math.Max(1, def.stackLimit));
                try
                {
                    var stack = ThingMaker.MakeThing(def);
                    stack.stackCount = stackSize;
                    GenSpawn.Spawn(stack, cell, map);
                }
                catch { }
                count = stackSize;

                var afterSpawn = CountAll(def);
                var stacks = CountStacks(map, cell, def);
                var perMap = PerMapCounts(def);

                // 模拟"被搬走"：把这些堆从图上移走，计数必须落回初始值。
                var list = map.thingGrid.ThingsListAt(cell);
                if (list != null)
                {
                    var snapshot = new System.Collections.Generic.List<Thing>();
                    for (var i = 0; i < list.Count; i++)
                    {
                        var t = list[i];
                        if (t != null && !t.Destroyed && t.def == def) snapshot.Add(t);
                    }
                    for (var i = 0; i < snapshot.Count; i++)
                    {
                        try { snapshot[i].DeSpawn(); } catch { }
                    }
                }
                var afterRemove = CountAll(def);

                Log(map, cell, def, count,
                    "before=" + before,
                    "afterSpawn=" + afterSpawn,
                    "delta=" + (afterSpawn - before),
                    "stacks=" + stacks,
                    "afterRemove=" + afterRemove,
                    "perMap=" + perMap,
                    "verdict=" + ((afterSpawn - before) == count && afterRemove == before ? "ONCE" : "MISMATCH"));
            }
            catch (Exception ex)
            {
                try
                {
                    File.AppendAllText(Path.Combine(Path.GetTempPath(), "rex-haul-test.log"),
                        "failed " + ex.GetType().Name + ":" + ex.Message + "\n");
                }
                catch { }
            }
        }

        /// <summary>所有已加载图上该 def 的总堆叠数（跨图总量，用来证明"没有第二份"）。</summary>
        private static int CountAll(ThingDef def)
        {
            var total = 0;
            var maps = Find.Maps;
            for (var i = 0; i < maps.Count; i++)
            {
                var m = maps[i];
                if (m == null || m.Disposed) continue;
                total += CountOnMap(m, def);
            }
            return total;
        }

        private static int CountOnMap(Map map, ThingDef def)
        {
            var total = 0;
            try
            {
                var all = map.listerThings.ThingsOfDef(def);
                if (all == null) return 0;
                for (var i = 0; i < all.Count; i++)
                {
                    var t = all[i];
                    if (t == null || t.Destroyed || !t.Spawned) continue;
                    total += t.stackCount;
                }
            }
            catch { }
            return total;
        }

        private static string PerMapCounts(ThingDef def)
        {
            var sb = new System.Text.StringBuilder();
            var maps = Find.Maps;
            for (var i = 0; i < maps.Count; i++)
            {
                var m = maps[i];
                if (m == null || m.Disposed) continue;
                var n = CountOnMap(m, def);
                if (n <= 0 && maps.Count > 6) continue;
                sb.Append('m').Append(m.uniqueID).Append('=').Append(n).Append(';');
            }
            return sb.ToString();
        }

        private static int CountStacks(Map map, IntVec3 cell, ThingDef def)
        {
            var list = map.thingGrid.ThingsListAt(cell);
            if (list == null) return 0;
            var n = 0;
            for (var i = 0; i < list.Count; i++)
            {
                var t = list[i];
                if (t != null && !t.Destroyed && t.def == def) n++;
            }
            return n;
        }

        private static void Log(Map map, IntVec3 cell, ThingDef def, int count, params string[] parts)
        {
            try
            {
                var sb = new System.Text.StringBuilder();
                sb.Append("haulTest map=").Append(map.uniqueID)
                  .Append(" cell=").Append(cell.x).Append(',').Append(cell.z)
                  .Append(" def=").Append(def.defName)
                  .Append(" requested=").Append(count);
                for (var i = 0; i < parts.Length; i++) sb.Append(' ').Append(parts[i]);
                sb.Append('\n');
                File.AppendAllText(Path.Combine(Path.GetTempPath(), "rex-haul-test.log"), sb.ToString());
            }
            catch
            {
            }
        }
    }
}
#endif
