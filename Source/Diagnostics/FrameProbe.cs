using System;
using System.Reflection;
using HarmonyLib;
using RimExodus;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 帧级探针与"过缝"自动复现（2026-11-30 第四轮）。
    ///
    /// 背景：用户实测"从有 pawn 的图走进没有 pawn 的图"时偶发**整屏**黑一帧，而三套已有探针
    /// （draw anomaly / render miss / dormancy hold）全 0 ⇒ 不是"某张图没画"。这种形态最可能是
    /// **引擎那一帧整帧没画地图**：`RimWorldWaylith.Rendering.MapRenderFeature.CaptureFrame` 返回 null
    /// （世界视图 / 长事件 / 正在生成的地图）。这里直接给 CaptureFrame 挂 Postfix 记录 null 帧，
    /// 并在复现窗口内逐帧记录"谁画了自己 / 谁作为邻图被画 / 光照色 / 天色"。
    ///
    /// `-borderlesstransfertest`：每 240 tick 把一名玩家 pawn 从"有 ≥2 名玩家 pawn 的图"
    /// 传送到"相邻的、0 名玩家 pawn 的图"靠近接缝的一格，并复刻 `AfterTransfer` 里那句
    /// `Unthrottle(arrivalMap, "player pawn transferred in")`（0% 冻结 → 全速要整表恢复 tick）。
    /// </summary>
    internal static class FrameProbe
    {
        internal static readonly bool Enabled = GenCommandLine.CommandLineArgPassed("-borderlessframeprobe");
        internal static readonly bool TransferTest = GenCommandLine.CommandLineArgPassed("-borderlesstransfertest");

        private static int window;
        private static int nextTransferTick;
        private static int captureNulls;

        // ---- 每帧 mesh 提交计数：一帧 0 条 = 地图什么都没画（= 用户看到的整屏黑） ----
        private static int meshCount;
        private static int lastBlackFrame = -1000;

        internal static void ResetFrameMeshCount() => meshCount = 0;

        /// <summary>`MeshDrawSubmission.Enqueue` 的 Prefix：统计这一帧提交了多少条 mesh。</summary>
        internal static void CountEnqueue()
        {
            meshCount++;
        }

        /// <summary>帧末判定：这一帧一条 mesh 都没提交 ⇒ 地图完全没画（整屏黑）。</summary>
        internal static void CheckBlackFrame()
        {
            if (meshCount > 0) return;
            if (Current.Game == null || Find.World == null || !WorldRendererUtility.DrawingMap) return;
            if (Time.frameCount - lastBlackFrame < 60) return;
            lastBlackFrame = Time.frameCount;
            var current = Find.CurrentMap;
            var sb = new System.Text.StringBuilder();
            try
            {
                if (current != null)
                {
                    var neighbors = new System.Collections.Generic.List<SeamlessTileGraph.NeighborInfo>();
                    SeamlessTileGraph.PopulateNeighbors(current, neighbors);
                    sb.Append(" neighbors=").Append(neighbors.Count);
                }
            }
            catch { }
            Log.Message("[RimExodus.Borderless] BLACK FRAME: no mesh submitted (frame=" + Time.frameCount
                + " current=" + (current != null ? current.uniqueID.ToString() : "-")
                + " composite=" + FrameRepair.CompositeHostForProbeId
                + " self=[" + FrameRepair.SelfDrawnForProbe + "]" + sb
                + " generating=" + (MapGenerator.mapBeingGenerated != null ? MapGenerator.mapBeingGenerated.uniqueID.ToString() : "-") + ")");
        }

        internal static void Arm(int frames) => window = Mathf.Max(window, frames);

        /// <summary>由 `BorderlessMod` 构造期手动挂：RimWorld.dll 的类型没有编译期引用。</summary>
        internal static void RegisterCaptureProbe(Harmony harmony)
        {
            try
            {
                var type = AccessTools.TypeByName("RimWorldWaylith.Rendering.MapRenderFeature");
                if (type == null)
                {
                    Log.Warning("[RimExodus.Borderless] MapRenderFeature not found; capture probe unavailable.");
                    return;
                }
                var target = type.GetMethod("CaptureFrame", BindingFlags.Public | BindingFlags.Instance);
                var postfix = AccessTools.Method(typeof(FrameProbe), nameof(CapturePostfix));
                if (target == null || postfix == null)
                {
                    Log.Warning("[RimExodus.Borderless] MapRenderFeature.CaptureFrame not found; capture probe unavailable.");
                    return;
                }
                harmony.Patch(target, postfix: new HarmonyMethod(postfix));
                Log.Message("[RimExodus.Borderless] capture probe bound: " + type.FullName + ".CaptureFrame");
                RegisterEnqueueProbe(harmony);
            }
            catch (Exception ex)
            {
                Log.Warning("[RimExodus.Borderless] capture probe failed: " + ex.Message);
            }
        }

        /// <summary>给 Waylith 的 mesh 提交入口挂计数（只读，不改行为）。</summary>
        private static void RegisterEnqueueProbe(Harmony harmony)
        {
            try
            {
                var type = AccessTools.TypeByName("Waylith.Rendering.MeshDrawSubmission");
                if (type == null) { Log.Warning("[RimExodus.Borderless] MeshDrawSubmission not found; black-frame probe off."); return; }
                System.Reflection.MethodInfo target = null;
                foreach (var m in type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.NonPublic))
                {
                    if (m.Name != "Enqueue") continue;
                    var ps = m.GetParameters();
                    if (ps.Length != 1) continue;
                    var pt = ps[0].ParameterType;
                    if (pt.IsByRef) pt = pt.GetElementType();
                    if (pt != null && pt.Name == "MeshDrawCommand") { target = m; break; }
                }
                var prefix = AccessTools.Method(typeof(FrameProbe), nameof(CountEnqueue));
                if (target == null || prefix == null) { Log.Warning("[RimExodus.Borderless] Enqueue not found; black-frame probe off."); return; }
                harmony.Patch(target, prefix: new HarmonyMethod(prefix));
                Log.Message("[RimExodus.Borderless] enqueue probe bound: " + type.FullName + "." + target.Name);
            }
            catch (Exception ex)
            {
                Log.Warning("[RimExodus.Borderless] enqueue probe failed: " + ex.Message);
            }
        }

        /// <summary>CaptureFrame 的 Postfix：这一帧到底画不画地图。</summary>
        internal static void CapturePostfix(object __result)
        {
            if (__result != null) return;
            try
            {
                // 主菜单/读档早期：Find.World 可能已存在但 renderer 还没建好，
                // WorldRendererUtility.CurrentWorldRenderMode 会直接解引用 Find.World.renderer。
                if (Current.Game == null || Find.World == null || Find.World.renderer == null) return;
                if (!WorldRendererUtility.DrawingMap) return;
                if (LongEventHandler.ShouldWaitForEvent) return;
                if (!Enabled && captureNulls >= 20) return; // 无探针时最多记 20 条，防刷屏
                captureNulls++;
                var generating = MapGenerator.mapBeingGenerated;
                Log.Message("[RimExodus.Borderless] capture NULL: this frame draws no map (frame=" + Time.frameCount
                    + " current=" + (Find.CurrentMap != null ? Find.CurrentMap.uniqueID.ToString() : "-")
                    + " generating=" + (generating != null ? generating.uniqueID.ToString() : "-")
                    + " longEventPending=" + LongEventHandler.ShouldWaitForEvent + ")");
            }
            catch
            {
                // 探针绝不能把游戏搞崩：任何异常一律吞掉。
            }
        }

        internal static string Id(Map map) => map != null ? map.uniqueID.ToString() : "-";

        private static string CamString()
        {
            try
            {
                var d = Find.CameraDriver;
                if (d == null || !CameraPan.Ready) return "-";
                var p = CameraPan.RootPosition(d);
                return p.x.ToString("F0") + "," + p.z.ToString("F0") + "/" + d.RootSize.ToString("F0");
            }
            catch { return "-"; }
        }

        /// <summary>帧末（Game.UpdatePlay Postfix）：复现窗口内逐帧记录合成组成与颜色。</summary>
        internal static void Tick()
        {
            if (!Enabled || window <= 0) return;
            window--;
            var host = Find.CurrentMap;
            var light = MatBases.LightOverlay != null ? MatBases.LightOverlay.color : Color.magenta;
            var sky = host?.skyManager != null ? host.skyManager.CurSky.colors.sky : Color.magenta;
            Log.Message("[RimExodus.Borderless] frame probe: f=" + Time.frameCount
                + " host=" + Id(host)
                + " composite=" + Id(FrameRepair.CompositeHostForProbe)
                + " self=[" + FrameRepair.SelfDrawnForProbe + "]"
                + " nb=[" + FrameRepair.DrawnNeighborsForProbe + "]"
                + " light=" + light.r.ToString("F2") + "," + light.g.ToString("F2") + "," + light.b.ToString("F2") + "," + light.a.ToString("F2")
                + " sky=" + sky.r.ToString("F2") + "," + sky.g.ToString("F2") + "," + sky.b.ToString("F2")
                + " gen=" + (MapGenerator.mapBeingGenerated != null ? MapGenerator.mapBeingGenerated.uniqueID.ToString() : "-")
                + " cam=" + CamString());
        }

        // ------------------------------------------------------------------ 过缝复现

        private static System.Reflection.MethodInfo tryTransfer;

        private static Map testHome;
        private static Map testEmpty;
        private static Pawn testMover;
        private static IntVec3 testArrival;
        private static Thing testSpot;
        private static CompSeamlessTileEnterSpot testSpotComp;
        private static bool testOutbound;

        private static bool deathTestDone;
        private static readonly bool DeathTest = GenCommandLine.CommandLineArgPassed("-borderlessdeathtest");

        /// <summary>
        /// `-borderlessdeathtest`：读档 2000 tick 后把当前地图上所有玩家阵营 pawn 杀掉（测试档副本），
        /// 用来验证"唯一/最后一批 pawn 死亡"时家园一圈保活与焦点回退是否按预期生效。
        /// </summary>
        internal static void MaybeDeathTest()
        {
            if (!DeathTest || deathTestDone || Current.Game == null || Find.TickManager == null) return;
            if (Find.TickManager.TicksGame < 2000) return;
            deathTestDone = true;
            var map = Find.CurrentMap;
            var player = Faction.OfPlayerSilentFail;
            if (map == null || player == null) return;
            var pawns = map.mapPawns.SpawnedPawnsInFaction(player);
            var killed = 0;
            for (var i = pawns.Count - 1; i >= 0; i--)
            {
                var p = pawns[i];
                if (p == null || p.Dead) continue;
                try { p.Kill(null); killed++; } catch { }
            }
            Log.Message("[RimExodus.Borderless] deathtest: killed " + killed
                + " player pawn(s) on map " + map.uniqueID + " (isHome=" + map.IsPlayerHome + ")");
        }

        internal static void MaybeTransferTest()
        {
            if (!TransferTest || Current.Game == null || Find.TickManager == null) return;
            var now = Find.TickManager.TicksGame;
            if (now < nextTransferTick) return;
            nextTransferTick = now + 180;

            var player = Faction.OfPlayerSilentFail;
            if (player == null) return;
            if (tryTransfer == null)
            {
                var t = AccessTools.TypeByName("RimExodus.SeamlessMapTransfer");
                tryTransfer = t?.GetMethod("TryTransferPawn", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (tryTransfer == null)
                {
                    Log.Warning("[RimExodus.Borderless] transfertest: TryTransferPawn not found.");
                    return;
                }
            }

            // 选一次"基地 ↔ 同一张空图"这对，之后在这两张之间来回（复刻用户手动测试的走法）。
            if (testHome == null || testEmpty == null || testHome.Disposed || testEmpty.Disposed || testMover == null
                || testMover.Dead || testMover.Map == null)
            {
                if (!PickPair(player)) return;
            }

            var from = testMover.Map;
            var to = from == testHome ? testEmpty : testHome;
            if (to == null || to.Disposed) { if (!PickPair(player)) return; from = testMover.Map; to = from == testHome ? testEmpty : testHome; }

            // 镜头压到两张图的接缝中点（复刻"边走边看"）。
            try
            {
                var driver = Find.CameraDriver;
                if (driver != null && CameraPan.Ready && SeamlessViewProjection.TryProject(to, IntVec3.Zero, from, out var off))
                {
                    var seam = new Vector3(
                        Mathf.Clamp(from.Size.x * 0.5f + off.x * 0.5f, 2f, from.Size.x - 2f), 0f,
                        Mathf.Clamp(from.Size.z * 0.5f + off.z * 0.5f, 2f, from.Size.z - 2f));
                    driver.SetRootPosAndSize(seam, driver.RootSize);
                    CameraPan.ApplyToTransform(driver);
                    CameraPan.InvalidateViewRect();
                }
            }
            catch { }

            try { Find.Selector?.Select(testMover, false, false); } catch { }

            // 出发图上的接缝入口点（指向目的地世界地块），到达坐标由它缓存。
            Thing spot = null;
            CompSeamlessTileEnterSpot comp = null;
            var things = from.listerThings.AllThings;
            for (var i = 0; i < things.Count; i++)
            {
                var c = things[i].TryGetComp<CompSeamlessTileEnterSpot>();
                if (c == null) continue;
                if (c.targetWorldTile != to.Tile.tileId) continue;
                if (!c.hasArrival) c.ComputeAndCacheArrival(from);
                if (!c.hasArrival) continue;
                spot = things[i];
                comp = c;
                break;
            }
            if (spot == null || comp == null) return;

            Log.Message("[RimExodus.Borderless] transfertest: " + testMover.LabelShort + " real transfer "
                + from.uniqueID + " -> " + to.uniqueID + " arrival=" + comp.cachedArrivalCell + " tick=" + now);
            Arm(150);
            try
            {
                object[] args = { testMover, spot, to, comp.cachedArrivalCell, null, false, false };
                var ok = (bool)tryTransfer.Invoke(null, args);
                var wasSelected = (bool)args[5];
                if (ok && wasSelected) Find.Selector?.Select(testMover, false, false);
                Log.Message("[RimExodus.Borderless] transfertest: ok=" + ok + " wasSelected=" + wasSelected
                    + " pawnOn=" + (testMover.Map != null ? testMover.Map.uniqueID.ToString() : "-")
                    + " now=" + Find.CurrentMap?.uniqueID);
            }
            catch (Exception ex)
            {
                Log.ErrorOnce("[RimExodus.Borderless] transfertest invoke failed: " + ex, 0x0B0D6B01);
            }
        }

        private static bool PickPair(Faction player)
        {
            testHome = null; testEmpty = null; testMover = null; testOutbound = true;
            for (var i = 0; i < Find.Maps.Count; i++)
            {
                var m = Find.Maps[i];
                if (m == null || m.Disposed || m.IsPocketMap) continue;
                var spawns = m.mapPawns.SpawnedPawnsInFaction(player);
                if (spawns == null || spawns.Count < 2) continue;
                Map empty = null;
                try
                {
                    var ns = SeamlessTileGraph.GetAllNeighbors(m);
                    for (var k = 0; k < ns.Count; k++)
                    {
                        var n = ns[k].map;
                        if (n == null || n.Disposed) continue;
                        var np = n.mapPawns.SpawnedPawnsInFaction(player);
                        if (np != null && np.Count == 0) { empty = n; break; }
                    }
                }
                catch { continue; }
                if (empty == null) continue;
                testHome = m;
                testEmpty = empty;
                testMover = spawns[0];
                Log.Message("[RimExodus.Borderless] transfertest: pair " + m.uniqueID + " <-> " + empty.uniqueID
                    + " pawn=" + testMover.LabelShort);
                return true;
            }
            return false;
        }

        private static int EmptyPawnCount(Map map, Faction player)
        {
            var spawns = map.mapPawns.SpawnedPawnsInFaction(player);
            return spawns != null ? spawns.Count : -1;
        }
    }
}
