using RimExodus;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 验收自动化：`-borderlesscamtest` 时每 30 tick 把镜头往东推 8 格，并打印推之前/之后的
    /// `rootPos` 与视野矩形。用来回答两个问题：①放宽后的夹取到底有没有生效（rootPos 能不能超过
    /// 地图右边界）；②夹住时的位置是不是并集矩形边界。正常游玩零行为。
    /// </summary>
    internal static class CameraTestDriver
    {
        internal static readonly bool Enabled = GenCommandLine.CommandLineArgPassed("-borderlesscamtest");

        /// <summary>`-borderlesssimxfer`：切图但不动镜头，模拟 pawn 过缝后的状态。</summary>
        internal static readonly bool SimXferEnabled = GenCommandLine.CommandLineArgPassed("-borderlesssimxfer");

        /// <summary>
        /// `-borderlessswitchloop`：**每帧**在两张接缝地图之间来回切，用来把"切图帧"变成常态画面。
        /// 如果切图帧真的是黑的，开启后整屏会持续黑（桌面截图能稳定抓到）；否则说明黑只是
        /// 引擎异步截图的错位伪影。
        /// </summary>
        internal static readonly bool SwitchLoopEnabled = GenCommandLine.CommandLineArgPassed("-borderlessswitchloop");
        private static int loopIndex;

        /// <summary>
        /// `-borderlessseamloop`（2026-11-30）：**每 tick** 在"镜头压在接缝上"的状态下切一次图
        /// （切图发生在 tick 内 = 帧中间，正是 pawn 过缝/首次到图自动聚焦的时序）。
        /// 这是唯一能把"帧中切图导致邻图计划整帧作废"变成持续画面的钩子：普通开关切图后镜头
        /// 被放到新图中心，视野全在新图内，丢了邻图也看不出来。
        /// </summary>
        internal static bool SeamLoop = GenCommandLine.CommandLineArgPassed("-borderlessseamloop");
        internal static void ToggleSeamLoop() => SeamLoop = !SeamLoop;
        private static Map seamA;
        private static Map seamB;

        internal static void MaybeSeamLoop()
        {
            if (!SeamLoop || Current.Game == null) return;
            var current = Find.CurrentMap;
            if (current == null || current.Disposed) return;
            var driver = Find.CameraDriver;
            if (driver == null || !CameraPan.Ready) return;

            // 固定一对相邻图，之后只在这两张之间往返（避免镜头被带着绕圈跑到环形外面去）。
            if (seamA == null || seamB == null || seamA.Disposed || seamB.Disposed
                || (current != seamA && current != seamB))
            {
                seamA = current;
                seamB = null;
                System.Collections.Generic.List<SeamlessTileGraph.NeighborInfo> all;
                try { all = SeamlessTileGraph.GetAllNeighbors(current); }
                catch { return; }
                for (var i = 0; i < all.Count; i++)
                {
                    var m = all[i].map;
                    if (m == null || m.Disposed || m == current) continue;
                    seamB = m;
                    break;
                }
                if (seamB == null) return;
            }

            var from = current;
            var to = current == seamA ? seamB : seamA;
            if (!SeamlessViewProjection.TryProject(to, IntVec3.Zero, from, out var off)) return;

            // 镜头正好压在两张图的接缝中点上：视野一半在本图、一半在对面图。
            // 帧中切图后如果邻图合成被丢掉，半个屏幕会直接黑掉——正是"过缝半闪"的可复现形态。
            var seam = new Vector3(
                Mathf.Clamp(from.Size.x * 0.5f + off.x * 0.5f, 2f, from.Size.x - 2f), 0f,
                Mathf.Clamp(from.Size.z * 0.5f + off.z * 0.5f, 2f, from.Size.z - 2f));
            driver.SetRootPosAndSize(seam, driver.RootSize);
            CameraPan.ApplyToTransform(driver);
            CameraPan.InvalidateViewRect();

            // 切图但保持同一世界位置（= RimExodus 首次到图自动聚焦的语义），且发生在 tick 内 = 帧中间。
            if (!SeamlessViewProjection.TryProject(from, seam, to, out var projected)) return;
            var size = driver.RootSize;
            Current.Game.CurrentMap = to;
            driver.SetRootPosAndSize(new Vector3(projected.x, 0f, projected.z), size);
            CameraPan.ApplyToTransform(driver);
            CameraPan.InvalidateViewRect();
        }

        /// <summary>
        /// `-borderlesssleepneighbor`（2026-11-30）：复现"pawn 离开当前图那一刻，邻图被休眠 → 接缝两端变黑"。
        /// 每 120 tick：把镜头压在当前图与一张直接邻图的接缝中点（**不切图**），再对那张邻图调用
        /// `SeamlessDormancyManager.Sleep`。开启"过缝时保持邻图不睡觉"时休眠会被拒绝（日志 dormancy hold），
        /// 画面完整；关掉时那张图当场消失，接缝一侧变黑。
        /// </summary>
        internal static readonly bool SleepNeighborTest = GenCommandLine.CommandLineArgPassed("-borderlesssleepneighbor");
        private static int sleepTestNextTick;

        internal static readonly bool CoverageTest = GenCommandLine.CommandLineArgPassed("-borderlesscoveragetest");
        private static int lastCoverageTestTick = -1000;
        private static int coverageCorner;

        /// <summary>
        /// `-borderlesscoveragetest`：把镜头依次丢到当前地图四个角、拉到最大缩放，
        /// 让"视野覆盖守卫"去处理，并打印处理前后的覆盖状态（2026-11-30 验收用）。
        /// </summary>
        internal static void MaybeCoverageTest()
        {
            if (!CoverageTest) return;
            if (Find.TickManager == null || Find.CurrentMap == null) return;
            var now = Find.TickManager.TicksGame;
            if (now - lastCoverageTestTick < 180) return;
            lastCoverageTestTick = now;
            var map = Find.CurrentMap;
            var driver = Find.CameraDriver;
            if (driver == null || !CameraPan.Ready) return;
            Log.Message("[RimExodus.Borderless] coveragetest pre: " + CameraCoverageGuard.ProbeString()
                + " corner=" + (coverageCorner % 4));
            // 一次性扫一圈"地图边界内侧 3 格"，按几个缩放看有多少位置会露黑角（验收数据）。
            if (coverageCorner == 8) // 等邻图都加载完再扫（前两次只有当前图）
            {
                var sizes = new[] { 60f, 55f, 50f, 45f };
                for (var si = 0; si < sizes.Length; si++)
                {
                    var bad = 0;
                    var total = 0;
                    for (var e = 0; e < 4; e++)
                    {
                        for (var k = 1; k <= 5; k++)
                        {
                            var f = k / 6f;
                            float px, pz;
                            if (e == 0) { px = 3f + f * (map.Size.x - 6f); pz = 3f; }
                            else if (e == 1) { px = map.Size.x - 3f; pz = 3f + f * (map.Size.z - 6f); }
                            else if (e == 2) { px = 3f + f * (map.Size.x - 6f); pz = map.Size.z - 3f; }
                            else { px = 3f; pz = 3f + f * (map.Size.z - 6f); }
                            total++;
                            if (!CameraCoverageGuard.EvaluateCovered(new Vector3(px, 0f, pz), sizes[si])) bad++;
                        }
                    }
                    Log.Message("[RimExodus.Borderless] coveragesweep: size=" + sizes[si].ToString("F0")
                        + " uncovered=" + bad + "/" + total);
                }
            }
            // 依次把镜头丢到"并集外沿"的四个方向：先被并集夹取拉回，再让覆盖守卫把视野挪进已画区域。
            // 第 10 次：强制制造"邻图缺失"（睡掉一个邻图），把镜头压到那一侧，
            // 用来验证覆盖守卫的"挪镜头/缩视野"分支真的会动手（正常情况这分支不触发）。
            if (coverageCorner == 10)
            {
                coverageCorner++;
                System.Collections.Generic.List<SeamlessTileGraph.NeighborInfo> ns = null;
                try { ns = SeamlessTileGraph.GetAllNeighbors(map); } catch { }
                if (ns != null && ns.Count > 0)
                {
                    var victim = ns[0].map;
                    if (victim != null && !victim.Disposed)
                    {
                        try { SeamlessDormancyManager.Sleep(victim, "coverage test"); } catch { }
                        float ox = 0f, oz = 0f;
                        if (SeamlessViewProjection.TryProject(victim, IntVec3.Zero, map, out var off))
                        {
                            ox = off.x; oz = off.z;
                        }
                        var tx = Mathf.Clamp(map.Size.x * 0.5f + ox * 0.5f, 2f, map.Size.x - 2f);
                        var tz = Mathf.Clamp(map.Size.z * 0.5f + oz * 0.5f, 2f, map.Size.z - 2f);
                        Log.Message("[RimExodus.Borderless] coveragetest forced: slept neighbor " + victim.uniqueID
                            + " proj=(" + ox.ToString("F0") + "," + oz.ToString("F0") + ")");
                        driver.SetRootPosAndSize(new Vector3(tx, 0f, tz), 60f);
                        CameraPan.ApplyToTransform(driver);
                        CameraPan.InvalidateViewRect();
                    }
                }
                return;
            }

            var dir = coverageCorner % 4;
            coverageCorner++;
            var dist = map.Size.x * 0.5f + 70f;
            var x = map.Size.x * 0.5f + (dir == 0 ? dist : dir == 2 ? -dist : 0f);
            var z = map.Size.z * 0.5f + (dir == 1 ? dist : dir == 3 ? -dist : 0f);
            driver.SetRootPosAndSize(new Vector3(x, 0f, z), 55f);
            CameraPan.ApplyToTransform(driver);
            CameraPan.InvalidateViewRect();
        }

        internal static void MaybeSleepNeighborTest()
        {
            if (!SleepNeighborTest || Current.Game == null || Find.TickManager == null) return;
            var now = Find.TickManager.TicksGame;
            if (now < sleepTestNextTick) return;
            sleepTestNextTick = now + 120;

            var current = Find.CurrentMap;
            if (current == null || current.Disposed) return;
            var driver = Find.CameraDriver;
            if (driver == null || !CameraPan.Ready) return;

            System.Collections.Generic.List<SeamlessTileGraph.NeighborInfo> all;
            try { all = SeamlessTileGraph.GetAllNeighbors(current); }
            catch { return; }
            Map target = null;
            var off = IntVec3.Zero;
            for (var i = 0; i < all.Count; i++)
            {
                var m = all[i].map;
                if (m == null || m.Disposed || m == current) continue;
                target = m;
                off = all[i].offset;
                break;
            }
            if (target == null) return;

            // 镜头压在接缝中点上：目标图有一半落在视野里。
            var seam = new Vector3(
                Mathf.Clamp(current.Size.x * 0.5f + off.x * 0.5f, 2f, current.Size.x - 2f), 0f,
                Mathf.Clamp(current.Size.z * 0.5f + off.z * 0.5f, 2f, current.Size.z - 2f));
            driver.SetRootPosAndSize(seam, driver.RootSize);
            CameraPan.ApplyToTransform(driver);
            CameraPan.InvalidateViewRect();

            SeamlessDormancyManager.Sleep(target, "borderless sleep test");
            Log.Message("[RimExodus.Borderless] sleeptest: Sleep(map " + target.uniqueID
                + ") current=" + current.uniqueID + " dormant=" + SeamlessDormancyManager.IsDormant(target)
                + " camera=(" + seam.x.ToString("F0") + "," + seam.z.ToString("F0") + ")");
        }

        /// <summary>
        /// `-borderlessfocustest`（2026-11-30）：复现"焦点切到 B、镜头还留在 A 的另一侧边界"。
        /// 每 180 tick：把镜头放到本图**背离邻图**的那条边上，再切到邻图并保持世界位置
        /// （= RimExodus 跨图选中/首次到图的行为）。镜头防露黑应当把镜头拉回新图。
        /// </summary>
        internal static readonly bool FocusTest = GenCommandLine.CommandLineArgPassed("-borderlessfocustest");
        private static int focusNextTick;
        private static Map focusA;
        private static Map focusB;

        internal static void MaybeFocusTest()
        {
            if (!FocusTest || Current.Game == null || Find.TickManager == null) return;
            var now = Find.TickManager.TicksGame;
            if (now < focusNextTick) return;
            focusNextTick = now + 180;

            var current = Find.CurrentMap;
            if (current == null || current.Disposed) return;
            var driver = Find.CameraDriver;
            if (driver == null || !CameraPan.Ready) return;

            if (focusA == null || focusB == null || focusA.Disposed || focusB.Disposed
                || (current != focusA && current != focusB))
            {
                focusA = current;
                focusB = null;
                System.Collections.Generic.List<SeamlessTileGraph.NeighborInfo> all;
                try { all = SeamlessTileGraph.GetAllNeighbors(current); }
                catch { return; }
                for (var i = 0; i < all.Count; i++)
                {
                    var m = all[i].map;
                    if (m == null || m.Disposed || m == current) continue;
                    focusB = m;
                    break;
                }
                if (focusB == null) return;
            }

            var from = current;
            var to = current == focusA ? focusB : focusA;
            if (!SeamlessViewProjection.TryProject(to, IntVec3.Zero, from, out var off)) return;

            // 背离 to 的那条边：center - off*0.5（= 接缝的对面）。
            var farSide = new Vector3(
                Mathf.Clamp(from.Size.x * 0.5f - off.x * 0.5f, 2f, from.Size.x - 2f), 0f,
                Mathf.Clamp(from.Size.z * 0.5f - off.z * 0.5f, 2f, from.Size.z - 2f));
            driver.SetRootPosAndSize(farSide, driver.RootSize);
            CameraPan.ApplyToTransform(driver);
            CameraPan.InvalidateViewRect();

            // 切图但保持世界位置：新图 B 的已画圈（B + 它的邻图）不覆盖这里 ⇒ 应该被镜头防露黑接管。
            if (!SeamlessViewProjection.TryProject(from, farSide, to, out var projected)) return;
            var size = driver.RootSize;
            Current.Game.CurrentMap = to;
            driver.SetRootPosAndSize(new Vector3(projected.x, 0f, projected.z), size);
            CameraPan.ApplyToTransform(driver);
            CameraPan.InvalidateViewRect();
            Log.Message("[RimExodus.Borderless] focustest: " + from.uniqueID + " -> " + to.uniqueID
                + " camera left at (" + projected.x.ToString("F0") + "," + projected.z.ToString("F0") + ")");
        }

        internal static void MaybeSwitchLoop()
        {
            if (!SwitchLoopEnabled) return;
            if (Current.Game == null) return;
            var current = Find.CurrentMap;
            if (current == null) return;
            Map target = null;
            for (var i = 0; i < Find.Maps.Count; i++)
            {
                var m = Find.Maps[i];
                if (m == null || m == current || m.Disposed || m.IsPocketMap) continue;
                if (m.Tile.Layer != current.Tile.Layer) continue;
                target = m;
                break;
            }
            if (target == null) return;
            Current.Game.CurrentMap = target;
            var driver = Find.CameraDriver;
            if (driver != null)
            {
                driver.SetRootPosAndSize(new UnityEngine.Vector3(target.Size.x * 0.5f, 0f, target.Size.z * 0.5f), driver.RootSize);
                CameraPan.ApplyToTransform(driver);
                CameraPan.InvalidateViewRect();
            }
            loopIndex++;
        }

        private static int nextTick;

        private static int switchIndex;

        /// <summary>测试钩子：在已加载的接缝地图之间轮换 CurrentMap，并保持镜头世界位置。</summary>
        private static bool TrySwitchMap()
        {
            if (Current.Game == null) return false;
            var current = Find.CurrentMap;
            if (current == null) return false;
            var candidates = new System.Collections.Generic.List<Map>();
            for (var i = 0; i < Find.Maps.Count; i++)
            {
                var m = Find.Maps[i];
                if (m == null || m == current || m.Disposed || m.IsPocketMap) continue;
                if (m.Tile.Layer != current.Tile.Layer) continue;
                candidates.Add(m);
            }
            if (candidates.Count == 0) return false;
            var target = candidates[switchIndex++ % candidates.Count];
            // 切过去后把镜头放到**目标地图自己的中心**（不是"旧图中心投影过去的位置"——那个点
            // 往往落在目标图外面，焦点跟随会立刻把地图切回去，测试就测不到东西）。
            var projected = new IntVec3(target.Size.x / 2, 0, target.Size.z / 2);
            Current.Game.CurrentMap = target;
            var p = Find.CameraDriver;
            p?.SetRootPosAndSize(new UnityEngine.Vector3(projected.x, 0f, projected.z), p.RootSize);
            CameraPan.ApplyToTransform(p);
            CameraPan.InvalidateViewRect();
            Log.Message("[RimExodus.Borderless] camtest switch: " + current.uniqueID + " -> " + target.uniqueID
                + " pos=(" + projected.x + "," + projected.z + ")");
            return true;
        }

        internal static void Tick()
        {
            if (!Enabled && !SimXferEnabled) return;
            if (Current.Game == null || Find.TickManager == null) return;
            var now = Find.TickManager.TicksGame;
            if (now < nextTick) return;
            nextTick = now + 30;

            var map = Find.CurrentMap;
            if (map == null) return;
            if (!CameraRange.Enabled || !CameraPan.Ready)
            {
                Log.Message("[RimExodus.Borderless] camtest skipped: enabled=" + CameraRange.Enabled
                    + " ready=" + CameraPan.Ready + " map=" + map.uniqueID);
                return;
            }

            // 模式 C（-borderlesssimxfer）：切图但**不动镜头**，模拟 pawn 过缝后的状态。
            if (SimXferEnabled && BorderlessDebugTools.SimulateTransferOnce())
            {
                nextTick = now + 120;
                return;
            }

            // 模式 B：有第二张可切的地图就轮流切，专测"切图冻结 + 偏移规范化"。
            if (TrySwitchMap())
            {
                nextTick = now + 120;
                return;
            }

            var driver = Find.CameraDriver;
            var before = CameraPan.RootPosition(driver);
            var target = new Vector3(before.x + 8f, before.y, before.z);
            CameraPan.SetRootPosition(driver, target);
            CameraPan.ApplyToTransform(driver);
            CameraPan.InvalidateViewRect();

            var after = CameraPan.RootPosition(driver);
            var view = driver.CurrentViewRect;
            Log.Message("[RimExodus.Borderless] camtest want=" + target.x.ToString("F1")
                + " got=" + after.x.ToString("F1") + " z=" + after.z.ToString("F1")
                + " viewX=[" + view.minX + "," + view.maxX + "] viewZ=[" + view.minZ + "," + view.maxZ + "]"
                + " map=" + map.uniqueID + " size=" + map.Size.x);
        }
    }
}
