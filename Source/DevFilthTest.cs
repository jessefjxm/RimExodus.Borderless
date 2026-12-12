// dev-only：发布构建用 `#if RIMEXODUS_DEV_PROBES` 排除（构建时 -p:DevProbes=true 才编进来）。
#if RIMEXODUS_DEV_PROBES
using System;
using System.Globalization;
using System.IO;
using HarmonyLib;
using RimExodus;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// dev：**污物厚度镜像**验收（`%TEMP%\rex-filthtest.txt` = `x,z`）。
    ///
    /// 在 (x,z) 找一块污物，调原版 `ThickenFilth()`（雨/清理走的就是它），然后读覆盖同一世界格的
    /// 其它图上同 def 污物的厚度，验证厚度被镜像（之前只镜像生成/销毁，厚度不同步）。
    ///
    /// 输出 `filthTest map=x,z def=.. thickness=before->after other=mN:thickness;...`
    /// 只在 `%TEMP%\rex-vertexdump` 存在时工作；内容变化才执行一次。
    /// </summary>
    [HarmonyPatch(typeof(CameraDriver), nameof(CameraDriver.Update))]
    public static class DevFilthTest
    {
        private static string lastToken = string.Empty;
        private static string reportedToken = string.Empty;
        private static int lastAttemptFrame = -9999;

        public static void Postfix()
        {
            try
            {
                var dir = Path.GetTempPath();
                if (!File.Exists(Path.Combine(dir, "rex-vertexdump"))) return;
                var path = Path.Combine(dir, "rex-filthtest.txt");
                if (!File.Exists(path)) return;
                var text = File.ReadAllText(path).Trim();
                if (string.IsNullOrEmpty(text) || text == lastToken) return;
                if (Time.frameCount - lastAttemptFrame < 30) return;
                lastAttemptFrame = Time.frameCount;
                var map = Find.CurrentMap;
                if (map == null || map.Disposed) return;

                var auto = text.Trim().StartsWith("auto", StringComparison.OrdinalIgnoreCase);
                var make = text.Trim().StartsWith("make", StringComparison.OrdinalIgnoreCase);
                var x = 0;
                var z = 0;
                if (make)
                {
                    // make[,x,z]：给了坐标就用坐标（省得猜），没给就自动找
                    var mp = text.Split(',');
                    if (mp.Length >= 3
                        && int.TryParse(mp[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var mx)
                        && int.TryParse(mp[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var mz))
                    {
                        var forced = new IntVec3(mx, 0, mz);
                        if (forced.InBounds(map))
                        {
                            lastToken = text;
                            var defF = DefDatabase<ThingDef>.GetNamedSilentFail("Filth_Dirt");
                            if (defF == null) { Log2(dir, "filthTest make defMissing"); return; }
                            var lf = EnsureFilth(map, forced, defF);
                            var desc = FindCovering(map, forced, defF, out var spawnedOther);
                            var f0 = lf.thickness;
                            var of0 = Describe(lf, map, forced);
                            lf.ThickenFilth();
                            var f1 = lf.thickness;
                            var of1 = Describe(lf, map, forced);
                            Log2(dir, "filthTest make cell=" + mx + "," + mz + " def=" + lf.def.defName
                                       + " otherSide=" + desc + " otherSpawned=" + (spawnedOther ? 1 : 0)
                                       + " own=" + f0 + "->" + f1
                                       + " othersBefore=[" + of0 + "] othersAfter=[" + of1 + "]");
                            return;
                        }
                    }
                }
                if (!auto && !make)
                {
                    var parts = text.Split(',');
                    if (parts.Length < 2) return;
                    if (!int.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out x)) return;
                    if (!int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out z)) return;
                }
                var cell = new IntVec3(x, 0, z);
                if (!auto && !make && !cell.InBounds(map)) return;

                Filth filth = null;
                var list = map.thingGrid?.ThingsListAt(cell);
                if (list != null)
                {
                    for (var i = 0; i < list.Count; i++)
                    {
                        if (list[i] is Filth f && f.Spawned && !f.Destroyed) { filth = f; break; }
                    }
                }
                if (make)
                {
                    // make：自己在"可达带格 + 对侧映射格"上各造一块同 def 污物，才能验证厚度镜像
                    Filth local = SpawnPair(map, out var otherDesc);
                    if (local == null)
                    {
                        if (reportedToken != text) { reportedToken = text; Log2(dir, "filthTest makeFailed (waiting for neighbour maps)"); }
                        return;
                    }
                    var b0 = local.thickness;
                    var o0 = Describe(local, map, local.PositionHeld);
                    local.ThickenFilth();
                    var b1 = local.thickness;
                    var o1 = Describe(local, map, local.PositionHeld);
                    lastToken = text;
                    Log2(dir, "filthTest make cell=" + local.PositionHeld.x + "," + local.PositionHeld.z
                               + " def=" + local.def.defName
                               + " otherSide=" + (string.IsNullOrEmpty(otherDesc) ? "NONE" : otherDesc)
                               + " own=" + b0 + "->" + b1
                               + " othersBefore=[" + o0 + "]" + " othersAfter=[" + o1 + "]");
                    return;
                }
                if (filth == null && auto)
                {
                    // auto：找本图第一块"对侧也有同 def 污物"的污物（没有对侧就没法验证镜像）
                    var all = map.listerThings?.AllThings;
                    if (all != null)
                    {
                        for (var i = 0; i < all.Count; i++)
                        {
                            if (!(all[i] is Filth f) || f.Destroyed || !f.Spawned) continue;
                            if (string.IsNullOrEmpty(Describe(f, map, f.PositionHeld))) continue;
                            filth = f;
                            cell = f.PositionHeld;
                            break;
                        }
                    }
                }
                if (filth == null)
                {
                    if (reportedToken != text) { reportedToken = text; Log2(dir, "filthTest noFilthAt " + (auto ? "auto" : x + "," + z) + " (will retry)"); }
                    return;
                }

                lastToken = text;
                var before = filth.thickness;
                var othersBefore = Describe(filth, map, cell);
                filth.ThickenFilth();
                var after = filth.thickness;
                var othersAfter = Describe(filth, map, cell);
                Log2(dir, "filthTest map=" + map.uniqueID + " cell=" + x + "," + z + " def=" + filth.def.defName
                           + " own=" + before + "->" + after
                           + " othersBefore=[" + othersBefore + "]"
                           + " othersAfter=[" + othersAfter + "]");
            }
            catch (Exception ex)
            {
                try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "rex-filthtest.log"), "filthTest failed " + ex.GetType().Name + ":" + ex.Message + "\n"); }
                catch { }
            }
        }

        /// <summary>
        /// 找一格"本图 + 某张覆盖同一世界格的邻图都是实地形"的位置，两边各 spawn 一块 Dirt。
        /// 厚度镜像只要求两图覆盖同一世界格，**不要求**在接缝带里（早期版本错用了带格，
        /// 结果挑到一处没有邻图方形覆盖的带格，otherSide 恒为 NONE）。
        /// </summary>
        private static Filth SpawnPair(Map map, out string otherDesc)
        {
            otherDesc = string.Empty;
            try
            {
                var def = DefDatabase<ThingDef>.GetNamedSilentFail("Filth_Dirt");
                if (def == null) return null;

                Map other = null;
                var offset = IntVec3.Zero;
                var cell = IntVec3.Invalid;
                var maps = Find.Maps;
                for (var x = 30; x < map.Size.x - 30 && !cell.IsValid; x += 7)
                for (var z = 30; z < map.Size.z - 30 && !cell.IsValid; z += 7)
                {
                    var c = new IntVec3(x, 0, z);
                    var ta = map.terrainGrid.TerrainAt(c);
                    if (ta == null || ta.defName == "RimExodus_Void") continue;
                    if (!c.Walkable(map)) continue;
                    for (var i = 0; i < maps.Count; i++)
                    {
                        var m = maps[i];
                        if (m == null || m.Disposed || m == map || m.IsPocketMap || !m.Tile.Valid) continue;
                        if (m.Size.x != map.Size.x) continue;
                        if (!VertexPatch.TryComputeOffset(map.Tile, map.Size.x, m.Tile, m.Size.x, out var off)) continue;
                        var lc = new IntVec3(x - off.x, 0, z - off.z);
                        if (!lc.InBounds(m)) continue;
                        var tb = m.terrainGrid.TerrainAt(lc);
                        if (tb == null || tb.defName == "RimExodus_Void") continue;
                        other = m; offset = off; cell = c;
                        break;
                    }
                }
                if (!cell.IsValid || other == null) return null;

                var localCell = new IntVec3(cell.x - offset.x, 0, cell.z - offset.z);
                var local = EnsureFilth(map, cell, def);
                EnsureFilth(other, localCell, def);
                otherDesc = "m" + other.uniqueID + "@" + localCell.x + "," + localCell.z;
                return local;
            }
            catch (Exception ex)
            {
                otherDesc = "failed:" + ex.GetType().Name;
                return null;
            }
        }

        /// <summary>在覆盖该世界格的邻图上确保有同 def 污物，返回描述。</summary>
        private static string FindCovering(Map map, IntVec3 cell, ThingDef def, out bool spawned)
        {
            spawned = false;
            try
            {
                var maps = Find.Maps;
                for (var i = 0; i < maps.Count; i++)
                {
                    var m = maps[i];
                    if (m == null || m.Disposed || m == map || m.IsPocketMap || !m.Tile.Valid) continue;
                    if (m.Size.x != map.Size.x) continue;
                    if (!VertexPatch.TryComputeOffset(map.Tile, map.Size.x, m.Tile, m.Size.x, out var off)) continue;
                    var lc = new IntVec3(cell.x - off.x, 0, cell.z - off.z);
                    if (!lc.InBounds(m)) continue;
                    var existed = false;
                    var list = m.thingGrid?.ThingsListAt(lc);
                    if (list != null)
                    {
                        for (var k = 0; k < list.Count; k++)
                            if (list[k] is Filth f && f.Spawned && !f.Destroyed && f.def == def) { existed = true; break; }
                    }
                    if (!existed)
                    {
                        var nf = (Filth)ThingMaker.MakeThing(def);
                        GenSpawn.Spawn(nf, lc, m);
                        spawned = true;
                    }
                    return "m" + m.uniqueID + "@" + lc.x + "," + lc.z;
                }
            }
            catch { }
            return "NONE";
        }

        private static Filth EnsureFilth(Map map, IntVec3 cell, ThingDef def)
        {
            var list = map.thingGrid?.ThingsListAt(cell);
            if (list != null)
            {
                for (var i = 0; i < list.Count; i++)
                    if (list[i] is Filth f && f.Spawned && !f.Destroyed && f.def == def) return f;
            }
            var spawned = (Filth)ThingMaker.MakeThing(def);
            GenSpawn.Spawn(spawned, cell, map);
            return spawned;
        }

        private static string Describe(Filth source, Map map, IntVec3 cell)
        {
            var sb = new System.Text.StringBuilder();
            try
            {
                var maps = Find.Maps;
                for (var i = 0; i < maps.Count; i++)
                {
                    var other = maps[i];
                    if (other == null || other.Disposed || other == map || other.IsPocketMap || !other.Tile.Valid) continue;
                    if (other.Size.x != map.Size.x) continue;
                    if (!VertexPatch.TryComputeOffset(map.Tile, map.Size.x, other.Tile, other.Size.x, out var offset)) continue;
                    var local = new IntVec3(cell.x - offset.x, 0, cell.z - offset.z);
                    if (!local.InBounds(other)) continue;
                    var list = other.thingGrid?.ThingsListAt(local);
                    if (list == null) continue;
                    for (var k = 0; k < list.Count; k++)
                    {
                        if (!(list[k] is Filth f) || f.Destroyed || f.def != source.def) continue;
                        sb.Append("m").Append(other.uniqueID).Append(':').Append(f.thickness).Append(';');
                    }
                }
            }
            catch { }
            return sb.ToString();
        }

        private static void Log2(string dir, string line)
        {
            try { File.AppendAllText(Path.Combine(dir, "rex-filthtest.log"), line + "\n"); }
            catch { }
        }
    }
}
#endif
