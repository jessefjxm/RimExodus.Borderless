// dev-only：发布构建用 `#if RIMEXODUS_DEV_PROBES` 排除（构建时 -p:DevProbes=true 才编进来）。
#if RIMEXODUS_DEV_PROBES
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RimExodus;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// DEV-ONLY 自动验收台：跨图焦点 / 镜头范围 / 点击归属。
    ///
    /// 为什么需要它：跨图焦点是"帧状态机 + 地图几何"的组合，人工只能看到最后一帧，
    /// 无法复现"点进空图 → 往回平移 → 应在哪一格切回来"。这里用脚本化镜头 + 逐帧断言，
    /// 把每个方向、每个接缝都跑一遍，并输出 `%TEMP%\rex-focus-report.txt`。
    ///
    /// 门控：`%TEMP%\rex-focus-harness` 存在才启动（内容不读）。删掉文件下次启动即关闭。
    /// 不写存档、不改设置、不进入发布行为；跑完把 PASS/FAIL 汇总写一行 `Log.Warning`
    /// （Log.Message 默认不进 Player.log，验收必须能被外部脚本读到）。
    ///
    /// 测试项：
    ///  1. 拓扑：每张图的直接邻居、偏移、有效性、双向偏移互为相反数；
    ///  2. 点击驻留：把 CurrentMap 切到空邻图（模拟点中该图 tile/实体）后，焦点必须留在该图；
    ///  3. 平移回切：从空邻图往有效图方向逐格推镜头，第一次切回有效图的位置必须
    ///     在"中心进入有效图方框"附近，而不是要等中心离开无效图方框（当前 bug 的形态）；
    ///  4. 点击归属：空邻图里的实体投影回宿主后，`SeamlessMapUtility.TryResolveMapPosition`
    ///     必须解析回实体自己那张图（专门抓"点右下却切到右上"）；
    ///  5. 目标选择：`CameraRange.TryFindValidMapAt` 在采样点上的目标必须与几何一致；
    ///  6. 焦点回退：不抑制 `CameraFocusFallback` 时，点进空图是否被立即拽回有效图。
    /// </summary>
    internal static class DevFocusHarness
    {
        private const string GateFile = "rex-focus-harness";
        private const string ReportFile = "rex-focus-report.txt";

        /// <summary>门控与报告写在 -savedatafolder 根目录（随测试档走，不依赖系统 TEMP）。</summary>
        private static string BaseDir
        {
            get
            {
                try
                {
                    var folder = GenFilePaths.SaveDataFolderPath;
                    if (!string.IsNullOrEmpty(folder)) return folder;
                }
                catch
                {
                }
                return Path.GetTempPath();
            }
        }

        private static string GatePath => Path.Combine(BaseDir, GateFile);
        private static string ReportPath => Path.Combine(BaseDir, ReportFile);
        private const int MaxPanSteps = 96;
        private const float PanStep = 4f;

        private static bool initialized;
        private static bool active;
        private static bool finished;
        private static int nextFrame;
        private static bool waiting;
        private static int pass;
        private static int fail;

        private static Map home;
        private static readonly List<Map> neighbors = new List<Map>();
        private static int neighborIndex;
        private static Map testNeighbor;
        private static readonly List<Vector3> panPath = new List<Vector3>();
        private static int panIndex;
        private static int panExpectedIndex = -1;
        private static bool panSwitched;
        private static int panSwitchIndex = -1;
        private static Vector3 panSwitchPoint;
        private static Vector3 panStepNeighborPos;
        private static bool panContinuityChecked;
        private static Map panStartMap;
        private static readonly StringBuilder report = new StringBuilder();

        // native 断言：切图帧黑像素 / 进入未加载 void / 当帧切图 / 往返
        private static int panStepFrame = -1;
        private static int panSwitchFrame = -1;
        private static int shotCaptureLeft;
        private static int shotCheckFrame = -1;
        private static int shotRetry;
        private static readonly List<string> shotPaths = new List<string>();
        private static bool panVoidReported;

        private static readonly List<Thing> thingsBuffer = new List<Thing>();
        private static readonly List<Vector2> homePolygon = new List<Vector2>();

        private enum Stage
        {
            Init,
            HoldObserve,
            PanStart,
            PanObserve,
            Resolve,
            Range,
            FallbackStart,
            FallbackObserve,
            Done
        }

        private static Stage stage;

        internal static void Tick()
        {
            if (!initialized)
            {
                initialized = true;
                try
                {
                    active = File.Exists(GatePath);
                }
                catch
                {
                    active = false;
                }

                if (!active) return;
                Line("RimExodus Borderless focus harness");
                Line("time=" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                Line("gate=" + GatePath);
                Flush();
            }

            if (!active || finished) return;
            if (Current.Game == null || Find.CurrentMap == null || Find.CameraDriver == null) return;
            if (Current.ProgramState != ProgramState.Playing) return;
            if (Find.TickManager == null || Find.TickManager.TicksGame < 60) return;
            if (shotCaptureLeft > 0) CaptureNextShot();
            if (shotCheckFrame > 0 && Time.frameCount >= shotCheckFrame) CheckSwitchShots();
            if (Time.frameCount < nextFrame) return;

            try
            {
                if (waiting)
                {
                    waiting = false;
                    Observe();
                }
                else
                {
                    Act();
                }
            }
            catch (Exception ex)
            {
                Fail("harness exception: " + ex);
                Finish();
            }
        }

        // ------------------------------------------------------------------ 状态机

        private static void Act()
        {
            switch (stage)
            {
                case Stage.Init:
                    Init();
                    break;
                case Stage.HoldObserve:
                    BeginHoldObserve();
                    break;
                case Stage.PanStart:
                    BeginPan();
                    break;
                case Stage.PanObserve:
                    NextPanStep();
                    break;
                case Stage.Resolve:
                    RunResolveForNeighbor();
                    stage = Stage.Range;
                    NextFrame(2);
                    break;
                case Stage.Range:
                    RunRangeForNeighbor();
                    AdvanceAfterRange();
                    break;
                case Stage.FallbackStart:
                    BeginFallbackAudit();
                    break;
                case Stage.FallbackObserve:
                    ObserveFallbackAudit();
                    break;
                case Stage.Done:
                    Finish();
                    break;
            }
        }

        private static void Observe()
        {
            switch (stage)
            {
                case Stage.HoldObserve:
                    ObserveHold();
                    break;
                case Stage.PanObserve:
                    ObservePan();
                    break;
                case Stage.FallbackObserve:
                    ObserveFallbackAudit();
                    break;
            }
        }

        private static void ScheduleObserve(int frames = 2)
        {
            waiting = true;
            nextFrame = Time.frameCount + Mathf.Max(1, frames);
        }

        private static void NextFrame(int frames = 1)
        {
            waiting = false;
            nextFrame = Time.frameCount + Mathf.Max(1, frames);
        }

        // ------------------------------------------------------------------ 初始化

        private static void Init()
        {
            Line("");
            Line("== maps ==");
            Line("current=" + Find.CurrentMap.uniqueID + " frame=" + Time.frameCount
                 + " tick=" + Find.TickManager.TicksGame);

            home = null;
            neighbors.Clear();
            for (var i = 0; i < Find.Maps.Count; i++)
            {
                var map = Find.Maps[i];
                if (map == null || map.Disposed || map.IsPocketMap) continue;
                var eff = BorderlessAutoNeighborLoader.IsEffectiveMap(map);
                if (eff && home == null) home = map;
                Line("map " + map.uniqueID + " tile=" + map.Tile + " size=" + map.Size.x
                     + " parent=" + (map.Parent != null ? map.Parent.GetType().Name : "null")
                     + " effective=" + (eff ? "1" : "0"));
                var list = SeamlessTileGraph.GetAllNeighbors(map);
                for (var j = 0; j < list.Count; j++)
                {
                    var n = list[j];
                    Line("  nb " + n.map.uniqueID + " tile=" + n.worldTile
                         + " off=(" + n.offset.x + "," + n.offset.z + ")"
                         + " eff=" + (BorderlessAutoNeighborLoader.IsEffectiveMap(n.map) ? "1" : "0"));
                }
            }

            if (home == null)
            {
                Fail("no effective map (home) found");
                Finish();
                return;
            }

            homePolygon.Clear();
            try
            {
                var verts = SeamlessPolygonGeometry.BuildPolygonVertices(home.Tile.tileId, home.Size.x);
                homePolygon.AddRange(verts);
            }
            catch (Exception ex)
            {
                Fail("home polygon failed: " + ex.Message);
            }

            var homeNeighbors = SeamlessTileGraph.GetAllNeighbors(home);
            for (var i = 0; i < homeNeighbors.Count; i++)
            {
                var m = homeNeighbors[i].map;
                if (m == null || m.Disposed || m == home || m.IsPocketMap) continue;
                neighbors.Add(m);
            }

            Line("");
            Line("home=" + home.uniqueID + " neighbors=" + neighbors.Count);
            if (neighbors.Count == 0)
            {
                Fail("home has no loaded direct neighbors");
                Finish();
                return;
            }

            CheckOffsetReciprocity();
            neighborIndex = 0;
            stage = Stage.HoldObserve;
            NextFrame(5);
        }

        private static void CheckOffsetReciprocity()
        {
            Line("");
            Line("== offset reciprocity ==");
            for (var i = 0; i < neighbors.Count; i++)
            {
                var nb = neighbors[i];
                var okA = SeamlessViewProjection.TryProject(nb, Vector3.zero, home, out var a);
                var okB = SeamlessViewProjection.TryProject(home, Vector3.zero, nb, out var b);
                if (!okA || !okB)
                {
                    Fail("project " + home.uniqueID + "<->" + nb.uniqueID
                         + " failed (" + okA + "/" + okB + ")");
                    continue;
                }

                var sum = a + b;
                var dist = Mathf.Sqrt(sum.x * sum.x + sum.z * sum.z);
                if (dist > 1.1f)
                    Fail("offset not reciprocal " + home.uniqueID + "<->" + nb.uniqueID
                         + " a=(" + F(a.x) + "," + F(a.z) + ") b=(" + F(b.x) + "," + F(b.z) + ")");
                else
                    Pass("offset reciprocal " + home.uniqueID + "<->" + nb.uniqueID
                         + " a=(" + F(a.x) + "," + F(a.z) + ")");
            }
        }

        // ------------------------------------------------------------------ 点击驻留

        private static void BeginHoldObserve()
        {
            if (neighborIndex >= neighbors.Count)
            {
                stage = Stage.Done;
                NextFrame(2);
                return;
            }

            testNeighbor = neighbors[neighborIndex];
            Line("");
            Line("== neighbor " + testNeighbor.uniqueID + " (" + (neighborIndex + 1) + "/" + neighbors.Count + ") ==");

            // 模拟"点击空邻图里的东西"：先补住 fallback，再切 CurrentMap，再放到两图重叠区。
            var suppressed = SuppressFallback(testNeighbor);
            if (!suppressed) Fail("fallback suppression failed (reflection) for " + testNeighbor.uniqueID);
            ResetFocus(testNeighbor);
            Current.Game.CurrentMap = testNeighbor;
            // 真实点击路径里 CurrentMap 是"别人切走的"：CameraFocusFollow 会把 manualFocus 置 true。
            // 这里先落镜头，再设置（锚点记录的是点击后的镜头位置）。
            var p = NeighborCenter(testNeighbor);
            SetCamera(p);
            SetManualFocus(true);
            stage = Stage.HoldObserve;
            ScheduleObserve(4);
        }

        private static void ObserveHold()
        {
            var current = Find.CurrentMap;
            if (current != testNeighbor)
            {
                Fail("click-hold map " + testNeighbor.uniqueID + " -> " + current.uniqueID
                     + " (should stay; fallback/auto-switch stole focus)");
            }
            else
            {
                Pass("click-hold map " + testNeighbor.uniqueID);
            }

            stage = Stage.PanStart;
            NextFrame(3);
        }

        // ------------------------------------------------------------------ 平移回切

        private static void BeginPan()
        {
            panPath.Clear();
            panIndex = 0;
            panSwitched = false;
            panContinuityChecked = false;
            panSwitchIndex = -1;
            panStartMap = testNeighbor;
            panStepFrame = -1;
            panSwitchFrame = -1;
            panVoidReported = false;
            shotCaptureLeft = 0;
            shotCheckFrame = -1;
            shotPaths.Clear();
            BuildPanPath();
            if (panPath.Count < 2)
            {
                Fail("pan path for " + testNeighbor.uniqueID + " too short");
                stage = Stage.Resolve;
                NextFrame(2);
                return;
            }

            SuppressFallback(testNeighbor);
            ResetFocus(testNeighbor);
            // 先落镜头，再设置锚点；CameraRange 会把它夹到有效图并集（规则 2）。
            SetCamera(panPath[0]);
            panStepFrame = Time.frameCount;
            panStepNeighborPos = CameraPan.RootPosition(Find.CameraDriver);
            SetManualFocus(true);
            stage = Stage.PanObserve;
            ScheduleObserve(3);

            Line("pan " + testNeighbor.uniqueID + " expectedSwitchStep=" + panExpectedIndex
                 + " path=" + panPath.Count + " start=" + V(panPath[0]) + " end=" + V(panPath[panPath.Count - 1]));
        }

        private static void NextPanStep()
        {
            if (panIndex >= panPath.Count)
            {
                Fail("pan " + testNeighbor.uniqueID + " never switched back to " + home.uniqueID);
                FinishPanCase();
                return;
            }

            SetCamera(panPath[panIndex]);
            panStepFrame = Time.frameCount;
            panStepNeighborPos = CameraPan.RootPosition(Find.CameraDriver);
            stage = Stage.PanObserve;
            ScheduleObserve(1);
        }

        private static void ObservePan()
        {
            var current = Find.CurrentMap;
            var actual = CameraPan.RootPosition(Find.CameraDriver);
            if (current == home)
            {
                if (!panSwitched)
                {
                    panSwitched = true;
                    panSwitchIndex = panIndex;
                    panSwitchPoint = actual;
                    panSwitchFrame = Time.frameCount;
                    if (RenderBackend.Native)
                    {
                        var delay = panStepFrame >= 0 ? panSwitchFrame - panStepFrame : -1;
                        if (delay >= 0 && delay <= 2)
                            Pass("focus-immediate " + testNeighbor.uniqueID + " delayFrames=" + delay);
                        else
                            Fail("focus-immediate " + testNeighbor.uniqueID + " delayFrames=" + delay);
                        StartSwitchShots();
                    }
                    // 切图当帧的镜头还被 FrameRepair 锁在旧图坐标系；等两帧恢复 postSwitch
                    // 后再做世界位置连续性回归，否则会拿旧图坐标误判。
                    NextFrame(2);
                    return;
                }

                if (!panContinuityChecked)
                {
                    panContinuityChecked = true;
                    if (SeamlessViewProjection.TryProject(testNeighbor, Vector3.zero, home, out var offset))
                    {
                        var expectedHome = panStepNeighborPos + offset;
                        var jump = (actual - expectedHome).magnitude;
                        var maxJump = RenderBackend.Native ? 2f : 8f;
                        if (jump > maxJump)
                        {
                            Fail("pan " + testNeighbor.uniqueID + " camera jumped on switch: neighborPos="
                                 + V(panStepNeighborPos) + " expectedHome=" + V(expectedHome)
                                 + " actual=" + V(actual) + " jump=" + jump.ToString("F1")
                                 + " max=" + maxJump.ToString("F1"));
                            FinishPanCase();
                            return;
                        }
                        if (RenderBackend.Native)
                            Pass("roundtrip " + testNeighbor.uniqueID + " A->B->A worldJump=" + jump.ToString("F2"));
                    }
                }

                if (panIndex == 0)
                {
                    Fail("pan " + testNeighbor.uniqueID + " started already on " + home.uniqueID
                         + " (click-hold did not stay)");
                    FinishPanCase();
                    return;
                }

                var expected = panExpectedIndex;
                if (expected < 0)
                {
                    Fail("pan " + testNeighbor.uniqueID + " switched but no expected entry point");
                }
                else if (panSwitchIndex > expected + 2)
                {
                    Fail("pan " + testNeighbor.uniqueID + " switched late at step " + panSwitchIndex
                         + " expected<=" + (expected + 2) + " point=" + V(panSwitchPoint)
                         + " (manual-focus release waits for invalid map's whole box)");
                }
                else if (panSwitchIndex + 2 < expected)
                {
                    Fail("pan " + testNeighbor.uniqueID + " switched early at step " + panSwitchIndex
                         + " expected>=" + (expected - 2) + " point=" + V(panSwitchPoint));
                }
                else
                {
                    Pass("pan " + testNeighbor.uniqueID + " switch at step " + panSwitchIndex
                         + " expected=" + expected + " point=" + V(panSwitchPoint));
                }

                FinishPanCase();
                return;
            }

            if (current != testNeighbor)
            {
                Fail("pan " + testNeighbor.uniqueID + " unexpected current=" + current.uniqueID
                     + " at step " + panIndex + " point=" + V(actual));
                FinishPanCase();
                return;
            }

            if (RenderBackend.Native && !panVoidReported
                && !PositionOnLoadedMap(actual, current, 12f))
            {
                panVoidReported = true;
                Fail("no-void pan " + testNeighbor.uniqueID + " step " + panIndex
                     + " point=" + V(actual) + " (camera center not inside any loaded map)");
            }

            panStepNeighborPos = actual;
            panIndex++;
            if (panIndex >= panPath.Count)
            {
                Fail("pan " + testNeighbor.uniqueID + " never switched back to " + home.uniqueID
                     + " (current still " + current.uniqueID + ")");
                FinishPanCase();
                return;
            }

            NextPanStep();
        }

        private static void FinishPanCase()
        {
            ClearFallback();
            Current.Game.CurrentMap = home;
            ResetFocus(home);
            SetCamera(new Vector3(home.Size.x * 0.5f, 0f, home.Size.z * 0.5f));
            stage = Stage.Resolve;
            NextFrame(3);
        }

        private static void BuildPanPath()
        {
            var o = ProjectOrZero(testNeighbor, Vector3.zero, home);
            var start = new Vector2(o.x + testNeighbor.Size.x * 0.5f, o.z + testNeighbor.Size.z * 0.5f);
            var target = new Vector2(home.Size.x * 0.5f, home.Size.z * 0.5f);
            var dir = (target - start).normalized;
            if (dir.sqrMagnitude < 0.01f) dir = new Vector2(0f, 1f);

            // 从重叠区里靠近无效图的一侧开始，往家园中心推；每 4 格一步。
            var p = start;
            var homeMin = 2f;
            var homeMaxX = home.Size.x - 2f;
            var homeMaxZ = home.Size.z - 2f;
            for (var i = 0; i < MaxPanSteps; i++)
            {
                // 无效图本地坐标（neighborLocal = homeLocal - origin）。
                panPath.Add(new Vector3(p.x - o.x, 0f, p.y - o.z));
                p += dir * PanStep;
                if ((p - target).sqrMagnitude < PanStep * PanStep) break;
            }

            panExpectedIndex = -1;
            // 期望：中心进入家园**多边形**（不是方形框）且离方框边 ≥6 格的那一步。
            for (var i = 0; i < panPath.Count; i++)
            {
                var h = new Vector2(panPath[i].x + o.x, panPath[i].z + o.z);
                var inPolygon = homePolygon.Count >= 3
                    && SeamlessPolygonGeometry.ContainsPointAt(homePolygon, h.x, h.y);
                var inBoxWithMargin = h.x >= homeMin + 6f && h.x <= homeMaxX - 6f
                                      && h.y >= homeMin + 6f && h.y <= homeMaxZ - 6f;
                if (inPolygon && inBoxWithMargin)
                {
                    panExpectedIndex = i;
                    break;
                }
            }
        }

        // ------------------------------------------------------------------ 点击归属

        private static void RunResolveForNeighbor()
        {
            var nb = neighbors[neighborIndex];
            Line("resolve " + nb.uniqueID + ":");
            var tested = 0;
            var failed = 0;
            var skipped = 0;
            try
            {
                thingsBuffer.Clear();
                thingsBuffer.AddRange(nb.listerThings.AllThings);
                for (var i = 0; i < thingsBuffer.Count && tested < 200; i++)
                {
                    var thing = thingsBuffer[i];
                    if (thing == null || thing.Destroyed || !thing.Spawned) continue;
                    if (!SeamlessViewProjection.TryProject(nb, thing.Position.ToVector3Shifted(), home, out var homePos))
                        continue;

                    var cell = IntVec3.FromVector3(homePos);
                    if (!cell.InBounds(home)) continue;
                    if (home.terrainGrid != null && home.terrainGrid.TerrainAt(cell) != null
                        && home.terrainGrid.TerrainAt(cell).defName != "RimExodus_Void")
                    {
                        // 家园自己认为这块地是实地形：原版会优先选中家园，跳过。
                        skipped++;
                        continue;
                    }

                    tested++;
                    // 屏幕上真正的归属 = 按渲染顺序最上层的邻图（后画的在上）。
                    var topmost = TopmostNeighborAt(cell);
                    if (topmost == null)
                    {
                        // 落在接缝空档：默认不该切图；但 2026-12-10 起，多边形外、方形内
                        // 确实有邻图实体的格（接缝 void 里画出来的石块等）允许路由过去。
                        if (SeamlessMapUtility.TryResolveMapPosition(homePos, home, out var gapTarget, out var gapLocal)
                            && gapTarget != null && gapTarget != home)
                        {
                            var hasThing = false;
                            var things = gapTarget.thingGrid != null ? gapTarget.thingGrid.ThingsAt(gapLocal) : null;
                            if (things != null)
                                foreach (var other in things)
                                    if (other != null && other.Spawned && !other.Destroyed) { hasThing = true; break; }
                            if (!hasThing)
                            {
                                failed++;
                                if (failed <= 8)
                                    Fail("resolve " + nb.uniqueID + " gap thing=" + thing.def.defName
                                         + " pos=" + thing.Position + " homePos=" + V(homePos)
                                         + " -> map " + gapTarget.uniqueID + " (no map owns this point)");
                            }
                        }
                        continue;
                    }

                    if (!SeamlessMapUtility.TryResolveMapPosition(homePos, home, out var target, out var local))
                    {
                        failed++;
                        if (failed <= 8)
                            Fail("resolve " + nb.uniqueID + " thing=" + thing.def.defName
                                 + " pos=" + thing.Position + " homePos=" + V(homePos)
                                 + " -> refused, topmost=" + topmost.uniqueID);
                        continue;
                    }

                    if (target != topmost)
                    {
                        failed++;
                        if (failed <= 8)
                            Fail("resolve " + nb.uniqueID + " thing=" + thing.def.defName
                                 + " pos=" + thing.Position + " homePos=" + V(homePos)
                                 + " -> map " + (target != null ? target.uniqueID.ToString() : "null")
                                 + " topmost=" + topmost.uniqueID
                                 + " (thing belongs map " + nb.uniqueID + ")");
                    }
                    else if (topmost == nb && (local - thing.Position).LengthHorizontalSquared > 9)
                    {
                        failed++;
                        if (failed <= 8)
                            Fail("resolve " + nb.uniqueID + " thing=" + thing.def.defName
                                 + " pos=" + thing.Position + " -> local=" + local + " (offset >3)");
                    }
                }
            }
            catch (Exception ex)
            {
                Fail("resolve " + nb.uniqueID + " threw: " + ex.Message);
            }

            Line("  tested=" + tested + " failed=" + failed + " skippedHomeTerrain=" + skipped
                 + " totalThings=" + thingsBuffer.Count);
            if (tested == 0 && skipped > 0)
                Line("  (no thing outside home terrain; this direction is not click-testable from home)");
        }

        /// <summary>按渲染顺序（后画的邻图在上）取覆盖该格的最上层邻图；当前图不参与（邻图画在它上面）。</summary>
        private static Map TopmostNeighborAt(IntVec3 homeCell)
        {
            var neighbors = SeamlessTileGraph.GetAllNeighbors(home);
            for (var i = neighbors.Count - 1; i >= 0; i--)
            {
                var n = neighbors[i];
                if (n.map == null || n.map.Disposed) continue;
                var local = homeCell - n.offset;
                if (!local.InBounds(n.map)) continue;
                try
                {
                    var polygon = SeamlessPolygonGeometry.BuildPolygonVertices(n.map.Tile.tileId, n.map.Size.x);
                    if (SeamlessPolygonGeometry.ContainsPoint(polygon, n.map.Size.x, local)) return n.map;
                }
                catch
                {
                }
            }
            // 顶点裁决/接缝带：多边形都不包含时，运行时归属由 VertexPatch/TryGetOwnerNeighbor 决定。
            try
            {
                if (SeamlessTileRegistry.TryGetOwnerNeighbor(home, homeCell, out var owner, out _)
                    && owner != null && !owner.Disposed)
                    return owner;
            }
            catch
            {
            }
            return null;
        }

        // ------------------------------------------------------------------ 目标选择

        private static void RunRangeForNeighbor()
        {
            var nb = neighbors[neighborIndex];
            var o = ProjectOrZero(nb, Vector3.zero, home);
            var samples = 0;
            var wrong = 0;
            var homeMin = 2f;
            var homeMaxX = home.Size.x - 2f;
            var homeMaxZ = home.Size.z - 2f;
            for (var i = 0; i < panPath.Count; i++)
            {
                // panPath 是 nb 本地坐标；判定目标时传 nb 本地，期望值换算回家园坐标。
                var h = new Vector2(panPath[i].x + o.x, panPath[i].z + o.z);
                var pos = new Vector3(panPath[i].x, 0f, panPath[i].z);
                samples++;
                var got = CameraRange.TryFindValidMapAt(pos, nb, out var target);
                // 2026-12-08 bug41：触发口径已从“家园方框内缩 6 格”改为“进入家园自己的多边形”；
                // 方框重叠 30–156 格会让切换晚半个边。
                var expected = homePolygon.Count >= 3
                               && SeamlessPolygonGeometry.ContainsPointAt(homePolygon, h.x, h.y);
                if (expected != got || (got && target != home))
                {
                    wrong++;
                    if (wrong <= 8)
                        Line("  range mismatch pos=(" + F(h.x) + "," + F(h.y) + ") expected="
                             + (expected ? home.uniqueID.ToString() : "none")
                             + " got=" + (got && target != null ? target.uniqueID.ToString() : "none"));
                }
            }

            if (wrong == 0)
                Pass("range " + nb.uniqueID + " samples=" + samples);
            else
                Fail("range " + nb.uniqueID + " mismatches=" + wrong + "/" + samples);
        }

        // ------------------------------------------------------------------ fallback 审计

        private static void BeginFallbackAudit()
        {
            if (neighborIndex >= neighbors.Count)
            {
                stage = Stage.Done;
                NextFrame(2);
                return;
            }

            testNeighbor = neighbors[neighborIndex];
            ClearFallback();
            ResetFocus(testNeighbor);
            Current.Game.CurrentMap = testNeighbor;
            // 压住焦点跟随，单独观察 CameraFocusFallback 是否把焦点抢走。
            SetCamera(NeighborCenter(testNeighbor));
            SetManualFocus(true);
            stage = Stage.FallbackObserve;
            ScheduleObserve(4);
        }

        private static void ObserveFallbackAudit()
        {
            var current = Find.CurrentMap;
            if (current == testNeighbor)
                Pass("fallback leaves clicked map " + testNeighbor.uniqueID + " alone");
            else
                Fail("fallback steals focus " + testNeighbor.uniqueID + " -> " + current.uniqueID
                     + " (clicking an empty map should not be reverted)");

            neighborIndex++;
            stage = neighborIndex < neighbors.Count ? Stage.FallbackStart : Stage.Done;
            if (neighborIndex < neighbors.Count)
                NextFrame(3);
            else
                NextFrame(2);
        }

        private static void AdvanceAfterRange()
        {
            neighborIndex++;
            ClearFallback();
            Current.Game.CurrentMap = home;
            ResetFocus(home);
            SetCamera(new Vector3(home.Size.x * 0.5f, 0f, home.Size.z * 0.5f));
            if (neighborIndex >= neighbors.Count)
            {
                neighborIndex = 0;
                stage = Stage.FallbackStart;
                NextFrame(5);
            }
            else
            {
                stage = Stage.HoldObserve;
                NextFrame(4);
            }
        }

        // ------------------------------------------------------------------ native 断言

        private static void StartSwitchShots()
        {
            if (!RenderBackend.Native) return;
            shotPaths.Clear();
            shotCaptureLeft = 3;
            shotCheckFrame = -1;
            shotRetry = 0;
        }

        private static void CaptureNextShot()
        {
            try
            {
                var dir = Path.Combine(BaseDir, "rex-focus-shots");
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, "switch_" + DateTime.Now.ToString("HHmmss_fff")
                    + "_" + shotPaths.Count + ".png");
                ScreenCapture.CaptureScreenshot(path, 1);
                shotPaths.Add(path);
                shotCaptureLeft--;
                if (shotCaptureLeft <= 0) shotCheckFrame = Time.frameCount + 6;
            }
            catch (Exception ex)
            {
                shotCaptureLeft = 0;
                Fail("no-black capture failed: " + ex.Message);
            }
        }

        private static void CheckSwitchShots()
        {
            if (shotPaths.Count == 0)
            {
                shotCheckFrame = -1;
                return;
            }

            var worst = 0f;
            var missing = false;
            for (var i = 0; i < shotPaths.Count; i++)
            {
                var path = shotPaths[i];
                if (!File.Exists(path)) { missing = true; continue; }
                Texture2D tex = null;
                try
                {
                    tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                    tex.LoadImage(File.ReadAllBytes(path));
                    var black = 0;
                    var total = 0;
                    const int cols = 32;
                    const int rows = 18;
                    for (var x = 0; x < cols; x++)
                    {
                        for (var y = 0; y < rows; y++)
                        {
                            var px = (int)((x + 0.5f) * tex.width / cols);
                            var py = (int)((y + 0.5f) * tex.height / rows);
                            var c = tex.GetPixel(px, py);
                            total++;
                            if ((c.r + c.g + c.b) / 3f < 0.04f) black++;
                        }
                    }
                    if (total > 0) worst = Mathf.Max(worst, black / (float)total);
                }
                catch
                {
                    missing = true;
                }
                finally
                {
                    if (tex != null) UnityEngine.Object.Destroy(tex);
                }
            }

            if (missing && shotRetry < 3)
            {
                shotRetry++;
                shotCheckFrame = Time.frameCount + 3;
                return;
            }
            shotCheckFrame = -1;
            if (missing)
            {
                Fail("no-black screenshots missing");
                return;
            }
            if (worst > 0.25f)
                Fail("no-black worstBlackRatio=" + worst.ToString("F3"));
            else
                Pass("no-black worstBlackRatio=" + worst.ToString("F3"));
        }

        /// <summary>镜头中心（任意地图坐标）是否落在某张已加载地图的多边形内（允许 slack 格）。</summary>
        private static bool PositionOnLoadedMap(Vector3 worldPos, Map from, float slack)
        {
            if (from == null || from.Disposed) return false;
            for (var i = 0; i < Find.Maps.Count; i++)
            {
                var m = Find.Maps[i];
                if (m == null || m.Disposed || m.IsPocketMap) continue;
                if (!m.Tile.Valid) continue;
                Vector3 local;
                if (!SeamlessViewProjection.TryProject(from, worldPos, m, out local)) continue;
                try
                {
                    var polygon = SeamlessPolygonGeometry.BuildPolygonVertices(m.Tile.tileId, m.Size.x);
                    if (SeamlessPolygonGeometry.ContainsPointAt(polygon, local.x, local.z)
                        || SeamlessPolygonGeometry.ContainsPointAt(polygon, local.x + slack, local.z)
                        || SeamlessPolygonGeometry.ContainsPointAt(polygon, local.x - slack, local.z)
                        || SeamlessPolygonGeometry.ContainsPointAt(polygon, local.x, local.z + slack)
                        || SeamlessPolygonGeometry.ContainsPointAt(polygon, local.x, local.z - slack))
                        return true;
                }
                catch
                {
                }
            }
            return false;
        }

        // ------------------------------------------------------------------ 收尾

        private static void Finish()
        {
            if (finished) return;
            finished = true;
            active = false;
            Line("");
            Line("RESULT pass=" + pass + " fail=" + fail + " frame=" + Time.frameCount);
            Flush();
            Log.Warning("[RimExodus.Borderless] focus harness: pass=" + pass + " fail=" + fail
                        + " report=" + ReportPath);
            try
            {
                Messages.Message("Borderless focus harness: pass=" + pass + " fail=" + fail,
                    MessageTypeDefOf.NeutralEvent, false);
            }
            catch
            {
                // UI 不在也无所谓
            }
        }

        private static void Flush()
        {
            try
            {
                File.WriteAllText(ReportPath, report.ToString());
            }
            catch
            {
                // 诊断文件失败不影响游戏
            }
        }

        private static void Line(string text)
        {
            report.AppendLine(text);
        }

        private static void Pass(string text)
        {
            pass++;
            Line("PASS " + text);
        }

        private static void Fail(string text)
        {
            fail++;
            Line("FAIL " + text);
            Log.Warning("[RimExodus.Borderless] focus harness FAIL: " + text);
            Flush();
        }

        // ------------------------------------------------------------------ 反射/几何工具

        private static void SetCamera(Vector3 local)
        {
            var driver = Find.CameraDriver;
            if (driver == null) return;
            driver.SetRootPosAndSize(new Vector3(local.x, 0f, local.z), driver.RootSize);
            CameraPan.ApplyToTransform(driver);
            CameraPan.InvalidateViewRect();
        }

        /// <summary>邻图中心：一定在它自己的多边形里；相机范围会把它夹进有效图方框，正好模拟点击点。</summary>
        private static Vector3 NeighborCenter(Map nb)
            => new Vector3(nb.Size.x * 0.5f, 0f, nb.Size.z * 0.5f);

        private static Vector3 OverlapCenterIn(Map nb)
        {
            // 家园方框与 nb 方框在 nb 本地坐标里的交叠中心；只用于"点击后的镜头位置"。
            var homeOrigin = ProjectOrZero(home, Vector3.zero, nb);
            var minX = Mathf.Max(2f, homeOrigin.x + 2f);
            var maxX = Mathf.Min(nb.Size.x - 2f, homeOrigin.x + home.Size.x - 2f);
            var minZ = Mathf.Max(2f, homeOrigin.z + 2f);
            var maxZ = Mathf.Min(nb.Size.z - 2f, homeOrigin.z + home.Size.z - 2f);
            if (maxX <= minX || maxZ <= minZ)
                return new Vector3(nb.Size.x * 0.5f, 0f, nb.Size.z * 0.5f);
            return new Vector3((minX + maxX) * 0.5f, 0f, (minZ + maxZ) * 0.5f);
        }

        private static Vector3 ProjectOrZero(Map from, Vector3 p, Map to)
        {
            return SeamlessViewProjection.TryProject(from, p, to, out var projected) ? projected : Vector3.zero;
        }

        private static bool SuppressFallback(Map map)
        {
            try
            {
                var field = typeof(CameraFocusFallback).GetField("handled", BindingFlags.NonPublic | BindingFlags.Static);
                var set = field?.GetValue(null) as HashSet<int>;
                if (set == null) return false;
                set.Add(map.uniqueID);
                return set.Contains(map.uniqueID);
            }
            catch
            {
                return false;
            }
        }

        private static void ClearFallback()
        {
            try
            {
                var field = typeof(CameraFocusFallback).GetField("handled", BindingFlags.NonPublic | BindingFlags.Static);
                var set = field?.GetValue(null) as HashSet<int>;
                set?.Clear();
            }
            catch
            {
            }
        }

        private static void ResetFocus(Map current)
        {
            SetStaticField("CameraFocusFollow", "suppressUntilFrame", 0);
            SetStaticField("CameraFocusFollow", "lastFromMapId", -1);
            SetStaticField("CameraFocusFollow", "noReturnUntilFrame", 0);
            SetManualFocus(false);
            SetStaticField("CameraFocusFollow", "lastSeenMapId", current != null ? current.uniqueID : -1);
        }

        private static void SetManualFocus(bool value)
        {
            // 走真实入口，同时记录/清除点击锚点（2026-12-08：缝上实体可能不在多边形内）。
            CameraFocusFollow.SetManualFocus(value);
        }

        private static void SetStaticField(string typeName, string fieldName, object value)
        {
            try
            {
                var type = typeof(DevFocusHarness).Assembly.GetType("RimExodusBorderless." + typeName);
                var field = type?.GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Static);
                field?.SetValue(null, value);
            }
            catch
            {
            }
        }

        private static string V(Vector3 v) => "(" + F(v.x) + "," + F(v.z) + ")";

        private static string F(float v) => v.ToString("F1");
    }

    /// <summary>dev-only 调用点：帧末执行，早于下一帧的焦点判定。</summary>
    [HarmonyPatch(typeof(Game), nameof(Game.UpdatePlay))]
    internal static class Patch_DevFocusHarness
    {
        private static void Postfix() => DevFocusHarness.Tick();
    }
}
#endif
