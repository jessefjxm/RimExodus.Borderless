// dev-only：发布构建用 `#if RIMEXODUS_DEV_PROBES` 排除（构建时 -p:DevProbes=true 才编进来）。
#if RIMEXODUS_DEV_PROBES
using System;
using System.IO;
using HarmonyLib;
using UnityEngine;
using RimWorld;
using Verse;
using Verse.AI;

namespace RimExodusBorderless
{
    /// <summary>
    /// dev 专用：**真实搬运一轮**（`docs/design/seam-one-copy-two-views.md` §7.2）。
    ///
    /// 前面 `canAuto=1` 只证明"原版门槛放行"，这轮要把东西真的搬进仓库并核对资源只加一次。
    /// 流程（`%TEMP%\rex-hauljob.txt` 存在即触发，内容变化才执行）：
    /// 1. 找小人 + 可达的接缝带格（自己多边形外），放一份**唯一**银币（20）；
    /// 2. 诊断 `HaulToStorageJob` 为 null 的原因（仓库/可达/预留/禁止/材料容量）；
    /// 3. 有仓库就建 haul 作业并交给小人，然后逐帧观察；
    /// 4. 完成或超时后报告：该 def 的**跨图总量**变化、物品是否已进仓库、`blockedByUs`。
    ///
    /// 只在 `%TEMP%\rex-vertexdump` 存在时工作。
    /// </summary>
    [HarmonyPatch(typeof(CameraDriver), nameof(CameraDriver.Update))]
    public static class DevHaulJobTest
    {
        private static string lastToken = string.Empty;
        private static bool running;
        private static int startFrame;
        private static int beforeTotal;
        private static Pawn worker;
        private static Thing target;
        private static string diagnosis = string.Empty;

        public static void Postfix()
        {
            try
            {
                var dir = Path.GetTempPath();
                if (!File.Exists(Path.Combine(dir, "rex-vertexdump"))) return;

                if (running)
                {
                    Tick();
                    return;
                }

                var path = Path.Combine(dir, "rex-hauljob.txt");
                if (!File.Exists(path)) return;
                var text = File.ReadAllText(path).Trim();
                if (string.IsNullOrEmpty(text) || text == lastToken) return;
                // 只在真的开始之后才消费 token：读档早期 map/pawn 还没就绪时会空跑，
                // 旧写法把 token 吃掉就再也不触发了（上一轮踩过）。
                if (Begin(dir)) lastToken = text;
            }
            catch (Exception ex)
            {
                try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "rex-hauljob.log"), "failed " + ex.GetType().Name + ":" + ex.Message + "\n"); }
                catch { }
            }
        }

        private static bool Begin(string dir)
        {
            var map = Find.CurrentMap;
            if (map == null || map.Disposed) return false;
            var pawns = map.mapPawns?.AllPawnsSpawned;
            if (pawns == null || pawns.Count == 0) return false;
            worker = pawns[0];

            if (!SeamShadowReadOnly.TryFindReachableBandCell(map, worker, out var cell))
            {
                Log2(dir, "noReachableBandCell");
                return false;
            }

            var def = ThingDefOf.Silver;
            target = null;
            var list = map.thingGrid.ThingsListAt(cell);
            if (list != null)
            {
                for (var i = 0; i < list.Count; i++)
                {
                    var t = list[i];
                    if (t != null && !t.Destroyed && t.def == def) { target = t; break; }
                }
            }
            if (target == null)
            {
                target = ThingMaker.MakeThing(def);
                target.stackCount = 20;
                GenSpawn.Spawn(target, cell, map);
            }

            // 新殖民地常常没有仓库区 → HaulToStorageJob 永远 null，测不出"真搬走"。
            // 这里（dev-only）在 pawn 旁边建一个 3×3 默认仓库，专门用来跑这条验收。
            var stockpiles = CountStockpiles(map);
            if (stockpiles == 0 && TryMakeStockpile(map, worker, out var zoneCell))
                stockpiles = CountStockpiles(map);

            beforeTotal = CountAll(def);
            var canAuto = HaulAIUtility.PawnCanAutomaticallyHaul(worker, target, false);
            var job = HaulAIUtility.HaulToStorageJob(worker, target, false);
            diagnosis = "cell=" + cell.x + "," + cell.z
                        + " canAuto=" + (canAuto ? 1 : 0)
                        + " job=" + (job != null ? 1 : 0)
                        + " forbidden=" + (target.IsForbidden(worker) ? 1 : 0)
                        + " reachable=" + (worker.CanReach(target, PathEndMode.ClosestTouch, Danger.Deadly) ? 1 : 0)
                        + " stockpiles=" + stockpiles
                        + " totalBefore=" + beforeTotal;

            if (job == null)
            {
                Log2(dir, "noJob " + diagnosis);
                return true;
            }

            // 带格离殖民者通常几十格，20 秒走不到（上一轮 frames=1200 超时）。dev 下把小人
            // 直接挪到带格旁边，把"能不能搬"和"走得快不快"解耦。
            try
            {
                var near = CellFinder.StandableCellNear(cell, map, 6f);
                if (near.IsValid && near != worker.PositionHeld)
                {
                    worker.DeSpawn();
                    GenSpawn.Spawn(worker, near, map);
                    Log2(dir, "workerMoved to " + near.x + "," + near.z);
                }
            }
            catch { }

            worker.jobs.TryTakeOrderedJob(job, JobTag.Misc, false);
            running = true;
            startFrame = Time.frameCount;
            Log2(dir, "started " + diagnosis);
            return true;
        }

        private static void Tick()
        {
            var elapsed = Time.frameCount - startFrame;
            // 判据只看**真的进了仓库**：`curJob==null` 在作业刚建立那一帧就成立，
            // 之前用它当完成条件，1 帧就报 finished（2026-12-08 踩过）。
            var inStorage = target != null && !target.Destroyed && target.Spawned && target.IsInAnyStorage();
            if (!inStorage && elapsed < 3000) return;

            running = false;
            var dir = Path.GetTempPath();
            var total = CountAll(ThingDefOf.Silver);
            var carried = worker != null && worker.carryTracker != null && worker.carryTracker.CarriedThing != null;
            var workerPos = worker != null ? worker.PositionHeld : IntVec3.Invalid;
            Log2(dir, "finished frames=" + elapsed
                       + " verdict=" + (inStorage ? "STORED" : "TIMEOUT")
                       + " inStorage=" + (inStorage ? 1 : 0)
                       + " carried=" + (carried ? 1 : 0)
                       + " worker=" + workerPos.x + "," + workerPos.z
                       + " totalAfter=" + total
                       + " delta=" + (total - beforeTotal)
                       + " blockedByUs=" + SeamShadowReadOnly.blockedCount);
        }

        /// <summary>dev：在 pawn 附近建一个 3×3 默认仓库（允许银币），返回是否建成。</summary>
        private static bool TryMakeStockpile(Map map, Pawn pawn, out IntVec3 anchor)
        {
            anchor = IntVec3.Invalid;
            try
            {
                var origin = pawn.PositionHeld;
                for (var r = 1; r <= 12 && !anchor.IsValid; r++)
                {
                    for (var dx = -r; dx <= r && !anchor.IsValid; dx++)
                    for (var dz = -r; dz <= r && !anchor.IsValid; dz++)
                    {
                        if (dx != -r && dx != r && dz != -r && dz != r) continue;
                        var c = new IntVec3(origin.x + dx, 0, origin.z + dz);
                        if (!c.InBounds(map) || !c.Walkable(map)) continue;
                        var ok = true;
                        for (var ox = 0; ox < 3 && ok; ox++)
                        for (var oz = 0; oz < 3 && ok; oz++)
                        {
                            var cc = new IntVec3(c.x + ox, 0, c.z + oz);
                            if (!cc.InBounds(map) || !cc.Walkable(map)) ok = false;
                        }
                        if (ok) anchor = c;
                    }
                }
                if (!anchor.IsValid) return false;

                var zone = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, map.zoneManager);
                map.zoneManager.RegisterZone(zone);
                for (var ox = 0; ox < 3; ox++)
                for (var oz = 0; oz < 3; oz++)
                {
                    var cc = new IntVec3(anchor.x + ox, 0, anchor.z + oz);
                    if (cc.InBounds(map)) zone.AddCell(cc);
                }
                try { zone.settings.filter.SetAllow(ThingDefOf.Silver, true); } catch { }
                Log2(Path.GetTempPath(), "stockpileCreated at " + anchor.x + "," + anchor.z);
                return true;
            }
            catch (Exception ex)
            {
                Log2(Path.GetTempPath(), "stockpileFailed " + ex.GetType().Name + ":" + ex.Message);
                return false;
            }
        }

        private static int CountStockpiles(Map map)
        {
            try
            {
                var n = 0;
                foreach (var z in map.zoneManager.AllZones)
                {
                    if (z is Zone_Stockpile) n++;
                }
                return n;
            }
            catch { return -1; }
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

        private static void Log2(string dir, string line)
        {
            try { File.AppendAllText(Path.Combine(dir, "rex-hauljob.log"), "haulJob " + line + "\n"); }
            catch { }
        }
    }
}
#endif
