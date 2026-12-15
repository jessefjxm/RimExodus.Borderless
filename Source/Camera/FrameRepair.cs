using System;
using System.Collections.Generic;
using System.IO;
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
    /// 切图帧修复（2026-11-30，修"过缝偶发半闪"与"切焦点露黑"两类问题）。
    ///
    /// 【问题 1：帧中切图会让 RimExodus 的邻图合成整帧消失】
    /// RimExodus 的原生邻图渲染每帧只在 `Game.UpdatePlay` 开头收集一次"渲染计划"
    /// （`MapRenderService.BeginFrame`，host = 当时的 CurrentMap），随后 `GetView(map)` 一旦发现
    /// `host != Find.CurrentMap` 就对**所有地图**返回 null。于是任何**帧中切图**都会让这一帧的
    /// 邻图合成整体不画：
    ///   - tick 内切图（`SeamlessCameraFocus` 首次到图自动聚焦、跨图选中、发队等）；
    ///   - 这些切图发生在 BeginFrame 之后、`Map.MapUpdate` 绘制循环之前。
    /// 结果：画面里"新图之外"的部分没有东西可画 → 黑一帧 = 用户看到的"过缝半闪"。
    /// 为什么以前的测试钩子复现不出来：`-borderlessswitchloop` 在 `CameraDriver.Update` 里切图
    /// （早于 BeginFrame，计划是新图的）；`-borderlesssimxfer` / `-borderlesscamtest` 在
    /// GameComponentTick 里切图后**把镜头放到目标图中心**，视野整个落在新图内，丢掉邻图也看不出来。
    /// 只有"镜头压在接缝上 + tick 内切图"才可见 —— 正好是 pawn 过缝的场景。
    /// 修复 = 在第一次 `Map.MapUpdate` 之前，发现 host 变了就重跑一次计划收集（只补这一帧，
    /// 不改主 mod 的渲染决策；拿不到内部方法时安全降级为原行为）。
    ///
    /// 【问题 2：焦点切走但镜头没跟，已画的邻图整圈不画】
    /// 渲染只画"当前图 + 直接邻图"。焦点切到 B、镜头却停在 A 的边界时，原来围着 A 的那圈图不再被
    /// 画，黑底重新露出（用户实测）。切图后检查"当前视野是否仍被会画的图覆盖"，覆盖 → 什么都不做
    /// （保留 RimExodus"跨图选中不甩镜头"的手感）；不覆盖 → 把镜头移到新图的记忆位置
    /// （= 原版切图的镜头语义），并在必要时再夹到"整屏都在本图内"的安全矩形。
    /// 该兜底在 legacy 与 native 后端都启用（2026-12-15 bug212：native 下曾被提前返回跳过而复发）。
    /// 调用点在 `Game.UpdatePlay` 的 Priority.First(800) 前缀（`BeforePlans`）：晚于焦点跟随(900)、
    /// 早于 `Patch_NativeSkyTint`(100) 与 REF `MapRenderService.BeginFrame`(Priority.Last=0)，因此
    /// native 下镜头移动发生在 REF 按视野收集本帧计划之前。连续过缝/自动焦点跟随
    /// （`MarkPreservedCameraSwitch`）仍跳过本兜底；legacy 旧帧锁相机路径不做额外动作。
    /// </summary>
    internal static class FrameRepair
    {
        /// <summary>dev A/B 开关：%TEMP%\\frame-repair-on 存在时启用；用于复跑 2026-11-30 的 13 次切换验证。</summary>
        internal static bool RepairOn =>
            (BorderlessMod.Settings == null || BorderlessMod.Settings.repairMidFrameSwitch)
            && !File.Exists(Path.Combine(Path.GetTempPath(), "frame-repair-off"));

        /// <summary>native 恒执行 BeforePlans（焦点切换覆盖兜底 + 邻圈预唤醒）；legacy 按 RepairOn 决定是否修帧。</summary>
        internal static bool BeforePlansActive => RenderBackend.Native || RepairOn;

        /// <summary>读档/新游戏窗口复位上一局的帧修复/切图挂起状态（旧 Map 引用全部丢弃）。</summary>
        internal static void ResetForLoad()
        {
            plansHost = null;
            pending = false;
            pendingTarget = null;
            pendingPreservedCamera = false;
            nextSwitchPreservesCamera = false;
            preservedSwitchFrame = -1;
            preSwitchCameraMap = null;
            camAligned = false;
            alignSuppressedUntilFrame = -1;
            focusTargetCameraMap = null;
            focusTargetCameraSet = false;
            ringCheckedMap = null;
            lastRingFrame = -1000;
            queuedSleeps.Clear();
            frameStarted = -1;
            drawnNeighbors.Clear();
            selfDrawn.Clear();
            expectedNeighbors.Clear();
        }

        /// <summary>帧末诊断是否需要跑；native 生产路径不再每帧做 legacy 诊断（dev 探针单独记录）。</summary>
        internal static bool DiagnosticsActive => !RenderBackend.Native && RepairOn;

        /// <summary>覆盖判定与绘制裁切之间的余量（格）：与 `CameraRange` 同口径。</summary>
        private const float CoverInset = 2f;

        // ---------------- 计划 host / 待验证切图 ----------------

        /// <summary>本帧 `MapRenderService.BeginFrame` 收集计划时用的 host（= 当时的 CurrentMap）。</summary>
        private static Map plansHost;

        /// <summary>有一次切图等着做"视野覆盖"验证。</summary>
        private static bool pending;
        private static Map pendingTarget;
        private static bool pendingPreservedCamera;
        private static bool nextSwitchPreservesCamera;
        private static int preservedSwitchFrame = -1;

        /// <summary>切图前目标图的记忆镜头位置（原版 `Notify_SwitchedMap` 会跳到这里）。</summary>
        private static Vector3 pendingFallback;

        private struct CoverRect
        {
            public float minX, maxX, minZ, maxZ;
            public bool Contains(float x, float z) => x >= minX && x <= maxX && z >= minZ && z <= maxZ;
        }

        private static readonly List<CoverRect> covered = new List<CoverRect>();
        private static readonly List<SeamlessTileGraph.NeighborInfo> neighborBuffer = new List<SeamlessTileGraph.NeighborInfo>();

        private static BorderlessSettings Settings => BorderlessMod.Settings;

        // ---------------- 对外入口 ----------------

        /// <summary>切图前调用（`Game.CurrentMap` setter 的 Prefix）：记下目标图的记忆镜头位置。</summary>
        // 帧内切图时"这一帧的画面"是按旧图坐标系做的（合成在 tick 之前建好），
        // 但镜头会被切图立刻改写到新图坐标系（同一世界位置、不同坐标数字）。
        // 两者差一个地图偏移（约 200 格）⇒ 整幅画面被推到屏幕外 = 用户看到的整屏黑。
        // 记录切图前的镜头值，在这一帧里把镜头"锁回旧图坐标系"，帧末再恢复。
        private static Map preSwitchCameraMap;
        private static Vector3 preSwitchCameraPos;
        private static float preSwitchCameraSize;
        private static Vector3 postSwitchCameraPos;
        private static float postSwitchCameraSize;
        private static bool camAligned;
        private static int alignSuppressedUntilFrame = -1;

        // 焦点切图的目标镜头（小数、新图坐标）。不能只靠 Align 时读 driver：切图 setter
        // 的延迟 ApplyPositionToGameObject / CameraRange 可能已经把它覆盖成旧图坐标。
        private static Vector3 focusTargetCameraPos;
        private static float focusTargetCameraSize;
        private static Map focusTargetCameraMap;
        private static bool focusTargetCameraSet;

        /// <summary>
        /// 下一次切图是 CameraFocusFollow 自己做的“保持世界位置”切图：不要再做视野覆盖兜底。
        /// 连续镜头过缝时相机本来就压在接缝/邻图边缘，兜底把镜头甩到记忆位置只会制造跳变
        /// （2026-12-08 bug41）。
        /// </summary>
        internal static void MarkPreservedCameraSwitch() => nextSwitchPreservesCamera = true;

        internal static void SetFocusTargetCamera(Map map, Vector3 pos, float size)
        {
            focusTargetCameraMap = map;
            focusTargetCameraPos = pos;
            focusTargetCameraSize = size;
            focusTargetCameraSet = true;
        }

        /// <summary>
        /// 焦点在帧起点切图后，强制按新 host/新镜头重收集一次渲染计划。
        /// 只依赖 FrameRepair.BeforePlans 的 hostChanged 判断不够：如果 RimExodus 的 BeginFrame
        /// 已经在切图前跑过，plansHost 仍是新图，hostChanged=false，旧计划会留一整帧
        /// （2026-12-08 bug41 截图：切图帧左侧邻图整块黑、下一帧恢复）。
        /// </summary>
        internal static void RecollectPlansForFocusSwitch()
        {
            if (RenderBackend.Native) return; // native 计划由 REF 在下一帧 BeginFrame 统一收
            if (!RepairOn || !SeamlessNativeRendering.Enabled) return;
            if (Current.Game == null || Find.CurrentMap == null) return;
            var ok = TryRecollectPlans();
            plansHost = Find.CurrentMap;
            plansEpoch = DormancyEpoch.Value;
            repairedFrame = Time.frameCount;
            hostCheckedFrame = Time.frameCount;
            hostPlanOk = true;
            if (ok && Time.frameCount - lastRepairLogFrame > 120)
            {
                lastRepairLogFrame = Time.frameCount;
                Log.Message("[RimExodus.Borderless] focus plans recollected for map "
                    + plansHost.uniqueID + " frame=" + Time.frameCount);
            }
        }

        internal static void MarkSwitch(Map target)
        {
            pendingPreservedCamera = nextSwitchPreservesCamera;
            nextSwitchPreservesCamera = false;
            if (pendingPreservedCamera)
            {
                preservedSwitchFrame = Time.frameCount;
                // 连续过缝不再做旧帧对齐：镜头由 CameraFocusFollow 直接落到新图坐标，
                // 这一帧和后续两帧都禁止 AlignCameraWithComposite 把它锁回旧图。
                alignSuppressedUntilFrame = Time.frameCount + 5;
            }
            if (target == null || target.Disposed) return;
            try
            {
                var driver = Find.CameraDriver;
                if (driver != null && CameraPan.Ready && Current.Game != null)
                {
                    preSwitchCameraMap = Find.CurrentMap;
                    preSwitchCameraPos = CameraPan.RootPosition(driver);
                    preSwitchCameraSize = driver.RootSize;
                    camAligned = false;
                }
            }
            catch { }
            pending = true;
            pendingTarget = target;
            try { pendingFallback = target.rememberedCameraPos.rootPos; }
            catch { pendingFallback = new Vector3(target.Size.x * 0.5f, 0f, target.Size.z * 0.5f); }
        }

        /// <summary>
        /// 每帧绘制阶段的起点（`Game.UpdatePlay` 的 Prefix，早于 RimExodus 的 BeginFrame）：
        /// 先修镜头，再让主 mod 按修好的视野收集计划。
        /// </summary>
        internal static void BeforePlans()
        {
            if (!LoadWindowGuard.StablePlaying)
            {
                plansHost = null;
                pending = false;
                pendingTarget = null;
                pendingPreservedCamera = false;
                ringCheckedMap = null;
                lastRingFrame = -1000;
                queuedSleeps.Clear();
                return;
            }
            if (Current.Game == null)
            {
                plansHost = null;
                pending = false;
                pendingTarget = null;
                pendingPreservedCamera = false;
                return;
            }
            drawnNeighbors.Clear();
            selfDrawn.Clear();
            FrameProbe.ResetFrameMeshCount();
            frameStarted = Time.frameCount;
            // native 也启用焦点切换覆盖兜底（2026-12-15 bug212）；此处晚于焦点跟随(900)、早于
            // NativeSkyTint(100) 与 REF BeginFrame(Last)，镜头移动先于本帧计划收集。
            ValidateFocusSwitch();
            var current = Find.CurrentMap;
            VisibleRingGuard.PrewarmApproach();
            // 邻圈休眠补洞（2026-11-30）：休眠图不会被画。切图时立即补，平时每 60 帧兜一次底。
            if (current != ringCheckedMap || Time.frameCount - lastRingFrame > 60)
            {
                ringCheckedMap = current;
                lastRingFrame = Time.frameCount;
                VisibleRingGuard.EnsureRingAwake(current);
                current = Find.CurrentMap;
            }
            plansHost = current;
            plansEpoch = DormancyEpoch.Value;
        }

        private static int plansEpoch;
        private static int frameStarted = -1;

        // 帧中休眠延迟队列：主 mod 的休眠判据随 pawn 位置变化，会在 tick 里（帧中）触发。
        // 这一帧的计划/合成是 tick 之前建的，休眠当帧生效就会和第 1 帧的绘制打架
        // （native 后端：计划在、GetView 因 StoppedByPolicy 返回 null → 那张图当帧不画）。
        // 软休眠晚一帧生效没有副作用，统一挪到帧末执行。
        private struct QueuedSleep
        {
            public Map map;
            public string reason;
            public bool manual;
        }
        private static readonly List<QueuedSleep> queuedSleeps = new List<QueuedSleep>();

        internal static bool ShouldDeferSleep()
            => frameStarted == Time.frameCount && Current.Game != null;

        internal static void QueueSleep(Map map, string reason, bool manual)
            => queuedSleeps.Add(new QueuedSleep { map = map, reason = reason, manual = manual });

        /// <summary>帧末（Game.UpdatePlay Postfix，绘制循环之后）把延迟的休眠真正执行。</summary>
        internal static void ApplyQueuedSleeps()
        {
            frameStarted = -1;
            if (!LoadWindowGuard.StablePlaying)
            {
                queuedSleeps.Clear();
                return;
            }
            if (queuedSleeps.Count == 0) return;
            var list = new List<QueuedSleep>(queuedSleeps);
            queuedSleeps.Clear();
            for (var i = 0; i < list.Count; i++)
            {
                var q = list[i];
                if (q.map == null || q.map.Disposed) continue;
                try { SeamlessDormancyManager.Sleep(q.map, q.reason, q.manual); }
                catch (Exception ex) { Log.ErrorOnce("[RimExodus.Borderless] deferred sleep failed: " + ex, 0x0B0D6C01); }
            }
        }
        private static Map ringCheckedMap;
        private static int lastRingFrame = -1000;

        // ---------------- 每帧"邻图真的被画了吗"采集 ----------------
        // REF 的 native 路径会给每张有计划的邻图建 MapRenderScope，并在 Postfix 里补一次
        // MapComponentUtility.MapComponentOnDraw(邻图)。我们的 SeamlessTileRenderer 是 MapComponent，
        // 于是"这一帧画了哪些邻图"可以被逐一记下来，和"应该画哪些"（非休眠直接邻图）对照。
        private static readonly HashSet<Map> drawnNeighbors = new HashSet<Map>();
        private static readonly HashSet<Map> expectedNeighbors = new HashSet<Map>();
        private static int lastMissFrame = -1000;

        internal static void BeginFrameCollect() => drawnNeighbors.Clear();

        // ---- 探针访问器（FrameProbe 用，只读） ----
        internal static Map CompositeHostForProbe => compositeHostFrame == Time.frameCount ? compositeHost : null;

        internal static string CompositeHostForProbeId
            => compositeHostFrame == Time.frameCount && compositeHost != null ? compositeHost.uniqueID.ToString() : "-";

        internal static string SelfDrawnForProbe
        {
            get
            {
                if (selfDrawn.Count == 0) return "";
                var sb = new System.Text.StringBuilder();
                foreach (var m in selfDrawn) { if (sb.Length > 0) sb.Append(','); sb.Append(m.uniqueID); }
                return sb.ToString();
            }
        }

        /// <summary>
        /// REF 后端专用：本帧 `MapRenderService.views` 里有哪些地图（= 这一帧真的会被画的图）。
        /// 邻图不在里面 = 那一块黑。返回 null 表示读不出来（不判定）。
        /// </summary>
        internal static HashSet<Map> ViewsForProbe()
        {
            try
            {
                if (!reflectChecked) { reflectChecked = true; ResolveReflection(); }
                if (reflectFailed || renderingField == null) return null;
                var runtime = runtimeCurrent?.GetValue(null);
                if (runtime == null) return null;
                var service = renderingField.GetValue(runtime);
                if (service == null) return null;
                var viewsField = service.GetType().GetField("views", BindingFlags.Instance | BindingFlags.NonPublic);
                var dict = viewsField?.GetValue(service) as System.Collections.IDictionary;
                if (dict == null) return null;
                var set = new HashSet<Map>();
                foreach (var key in dict.Keys) if (key is Map m) set.Add(m);
                return set;
            }
            catch { return null; }
        }

        internal static string DrawnNeighborsForProbe
        {
            get
            {
                if (drawnNeighbors.Count == 0) return "";
                var sb = new System.Text.StringBuilder();
                foreach (var m in drawnNeighbors) { if (sb.Length > 0) sb.Append(','); sb.Append(m.uniqueID); }
                return sb.ToString();
            }
        }

        internal static void NoteSelfDrawn(Map map)
        {
            if (map == null || map.Disposed) return;
            if (CurrentMapForDraw() == map) selfDrawn.Add(map);
        }

        /// <summary>
        /// 帧末判定：这一帧做邻图合成的那张图，自己有没有被画出来。
        /// 没画 = 它的格子这一帧没有 mesh → 屏幕上那块就是黑的（用户看到的"离开那张图的黑闪"）。
        /// 帧中切图（tick 内切 CurrentMap）就会造成这个：合成按旧图做，绘制按新图判。
        /// </summary>
        private static void CheckCompositeHostDrawn()
        {
            if (compositeHost == null || compositeHostFrame != Time.frameCount) return;
            if (compositeHost.Disposed) return;
            if (selfDrawn.Contains(compositeHost)) return;
            if (drawAnomalyLogs >= 200) return;
            drawAnomalyLogs++;
            Log.Message("[RimExodus.Borderless] draw anomaly: composite host map " + compositeHost.uniqueID
                + " did not draw itself this frame (current="
                + (Find.CurrentMap != null ? Find.CurrentMap.uniqueID.ToString() : "-")
                + " selfDrawn=" + selfDrawn.Count + " frame=" + Time.frameCount + ")");
        }

        // ---------------- 帧内宿主图（修"帧中切图后旧图当帧不画自己"） ----------------
        // 原版 `Map.MapUpdate` 只在 `Find.CurrentMap == this` 时画这张图的 mesh。而 RimExodus 的
        // 邻图合成是在同一帧更早的 UIRootUpdate（MapInterfaceUpdate → MapComponentOnDraw）里、
        // 按**当时的**当前图建好的。pawn 过缝时 RE 会在 tick 里切 CurrentMap（tick 在合成之后）：
        //   · 合成 = 旧宿主 A + A 的邻图（含新图 B）；
        //   · 绘制 = B 画自己，A 因为"不再是 CurrentMap"**当帧不画自己** → A 那半屏直接黑一帧。
        // 修复：记录合成时的宿主图，在 `Map.MapUpdate` 的绘制判定里把"当前图"换成它——
        // 这一帧继续按合成时的组合出图，下一帧自然切到新主图的合成。只影响绘制，不动模拟。
        private static Map compositeHost;
        private static int compositeHostFrame = -1;
        private static readonly HashSet<Map> selfDrawn = new HashSet<Map>();
        private static int drawAnomalyLogs;

        /// <summary>绘制判定专用：`Map.MapUpdate` 里那句 `Find.CurrentMap == this` 用这张图。</summary>
        internal static Map CurrentMapForDraw()
        {
            // native：REF 的 MapRenderScope 会在每张图的 MapUpdate 里把 Find.CurrentMap getter
            // 临时指向 plan.Source，让邻图也画自己。这里必须原样返回这个 getter 的值，
            // 不能再拿 legacy 的 compositeHost 去判“谁是这一帧的宿主”。
            if (RenderBackend.Native) return Find.CurrentMap;
            if (Settings != null && !Settings.repairMidFrameSwitch) return Find.CurrentMap;
            if (compositeHost != null && compositeHostFrame == Time.frameCount && !compositeHost.Disposed)
                return compositeHost;
            return Find.CurrentMap;
        }

        /// <summary>由 Patch_RenderCoverage 调用（每个 MapComponentOnDraw 一次）。</summary>
        internal static void NoteComponentDraw(Map map)
        {
            if (map == null || map.Disposed) return;
            if (RenderBackend.Native)
            {
                // native：MapRenderScope 内 Find.CurrentMap 就等于 map，不能再用它判“宿主”。
                // 这里只记录“这张图真的走到了 component draw”，供诊断对照。
                drawnNeighbors.Add(map);
                return;
            }
            var current = Find.CurrentMap;
            if (current == null) return;
            if (map == current)
            {
                // 当前图的 component draw = 邻图合成时刻（UIRootUpdate 里），记住这一帧的宿主。
                if (compositeHost != map || compositeHostFrame != Time.frameCount)
                {
                    compositeHost = map;
                    compositeHostFrame = Time.frameCount;
                }
                return;
            }
            drawnNeighbors.Add(map);
        }

        /// <summary>
        /// 帧末对照：本帧"应该画"的邻图里，有哪些一次 component draw 都没拿到。
        /// 只做诊断，低频率打日志（真正丢图时才有输出）。
        /// </summary>
        private static int lastRefCoverageLog = -1000;

        /// <summary>
        /// REF 后端：把"当前图 + 非休眠直接邻图"和本帧 `views` 对照。任何一张应该在画面里、
        /// 却不在 views 的图 = 那一块会黑。只报第一张，每 120 帧最多一条。
        /// </summary>
        private static void CheckRefCoverage()
        {
            if (!SeamlessNativeRendering.Enabled) return;
            var current = Find.CurrentMap;
            if (current == null || current.Disposed) return;
            // 先把节流判断放前面：反射读 views 会分配 HashSet，不要每帧做。
            if (Time.frameCount - lastRefCoverageLog < 120) return;
            var views = ViewsForProbe();
            if (views == null) return;
            if (!views.Contains(current))
            {
                lastRefCoverageLog = Time.frameCount;
                Log.Message("[RimExodus.Borderless] coverage miss: current map " + current.uniqueID
                    + " has no render view (views=" + views.Count + " frame=" + Time.frameCount + ")");
                return;
            }
            List<SeamlessTileGraph.NeighborInfo> list;
            try { list = SeamlessTileGraph.GetAllNeighbors(current); }
            catch { return; }
            for (var i = 0; i < list.Count; i++)
            {
                var m = list[i].map;
                if (m == null || m.Disposed || views.Contains(m)) continue;
                lastRefCoverageLog = Time.frameCount;
                Log.Message("[RimExodus.Borderless] coverage miss: neighbor map " + m.uniqueID
                    + " omitted from render views (current=" + current.uniqueID
                    + " views=" + views.Count + " frame=" + Time.frameCount + ")");
                return;
            }
        }

        private static int lastNativeCoverageLog = -1000;

        /// <summary>native 只读诊断：当前图必须有一份渲染计划；邻居由 CollectViews 按视区正常裁剪。</summary>
        private static void CheckNativeCurrentView()
        {
            var current = Find.CurrentMap;
            if (current == null || current.Disposed) return;
            if (Time.frameCount - lastNativeCoverageLog < 120) return;
            var views = ViewsForProbe();
            if (views == null) return;
            if (views.Contains(current)) return;
            lastNativeCoverageLog = Time.frameCount;
            Log.Message("[RimExodus.Borderless] native coverage miss: current map " + current.uniqueID
                + " has no render view (views=" + views.Count + " frame=" + Time.frameCount + ")");
        }

        private static bool lastFrameRenderable = true;
        private static float lastFrameRealtime = -1f;

        /// <summary>
        /// 帧级诊断（2026-11-30）：`MapRenderFeature.CaptureFrame` 在
        /// `!DrawingMap || 长事件 || MapGenerator.mapBeingGenerated`（非增量/当前图）时整帧返回 null，
        /// 那一帧地图**一帧都不画** → 用户看到"全屏黑一下"。这里把同样的条件算一遍，
        /// 只在状态翻转时打一行（低噪）。顺带记 >300ms 的卡顿帧。
        /// </summary>
        private static void CheckFrameRenderable()
        {
            var now = Time.realtimeSinceStartup;
            if (lastFrameRealtime >= 0f)
            {
                var dt = now - lastFrameRealtime;
                if (dt > 0.3f)
                    Log.Message("[RimExodus.Borderless] frame hitch "
                        + (dt * 1000f).ToString("F0") + "ms tick="
                        + (Find.TickManager != null ? Find.TickManager.TicksGame.ToString() : "-")
                        + " current=" + (Find.CurrentMap != null ? Find.CurrentMap.uniqueID.ToString() : "-"));
            }
            lastFrameRealtime = now;

            bool renderable;
            string why = null;
            if (!WorldRendererUtility.DrawingMap) { renderable = false; why = "world view"; }
            else if (LongEventHandler.ShouldWaitForEvent) { renderable = false; why = "long event"; }
            else
            {
                var generating = MapGenerator.mapBeingGenerated;
                if (generating == null) renderable = true;
                else
                {
                    // 与 RimExodus 的 1.7 渲染门 transpiler 同口径：非当前图的增量生成不拦渲染。
                    var incremental = generating != Find.CurrentMap && IncrementalMapGenerator.IsGenerating(generating);
                    renderable = incremental;
                    if (!incremental) why = "generating map " + generating.uniqueID;
                }
            }
            if (renderable == lastFrameRenderable) return;
            lastFrameRenderable = renderable;
            Log.Message("[RimExodus.Borderless] frame render " + (renderable ? "ON" : "OFF (" + why + ")")
                + " frame=" + Time.frameCount
                + " current=" + (Find.CurrentMap != null ? Find.CurrentMap.uniqueID.ToString() : "-"));
        }

        internal static void EndFrameCollect()
        {
            if (Current.Game == null || Find.World == null) return;
            CheckFrameRenderable();
            if (RenderBackend.Native)
            {
                // native：只做只读诊断。计划/宿主/相机归 REF，不能在这里重收集或对照全量邻居
                // （CollectViews 会正常裁掉视区外邻图，全量对照必然误报）。
                CheckNativeCurrentView();
                FrameProbe.Tick();
                FrameProbe.CheckBlackFrame();
                ApplyQueuedSleeps();
                return;
            }
            CheckRefCoverage();
            FrameProbe.Tick();
            FrameProbe.CheckBlackFrame();
            ApplyQueuedSleeps();
            if (!WorldRendererUtility.DrawingMap) return;
            CheckCompositeHostDrawn();
            var current = Find.CurrentMap;
            if (current == null || current.Disposed) return;
            if (!SeamlessNativeRendering.Enabled) return;

            expectedNeighbors.Clear();
            try
            {
                var list = SeamlessTileGraph.GetAllNeighbors(current);
                for (var i = 0; i < list.Count; i++)
                    if (list[i].map != null && !list[i].map.Disposed) expectedNeighbors.Add(list[i].map);
            }
            catch { return; }

            Map missing = null;
            foreach (var m in expectedNeighbors)
                if (!drawnNeighbors.Contains(m)) { missing = m; break; }
            if (missing == null) return;
            if (Time.frameCount - lastMissFrame < 120) return;
            lastMissFrame = Time.frameCount;

            // 区分两类：压根不在"会画集合"里（休眠/生成中），还是在集合里却没拿到渲染作用域。
            var dormant = SeamlessDormancyManager.IsDormant(missing);
            var generating = IncrementalMapGenerator.IsGenerating(missing);
            Log.Message("[RimExodus.Borderless] render miss: neighbor map " + missing.uniqueID
                + " expected but not drawn (current=" + current.uniqueID
                + " dormant=" + dormant + " generating=" + generating
                + " frame=" + Time.frameCount + ")");
        }

        /// <summary>
        /// 每张地图绘制前（`Map.MapUpdate` 的 Prefix，早于 RimExodus 的渲染作用域）：
        /// host 与本帧计划不一致 ⇒ 帧中切过图，补一次计划收集。
        /// </summary>
        /// <summary>
        /// 帧内切图后，这一帧的画面仍是旧图坐标系（合成/宿主都在 tick 之前定好），
        /// 把镜头也按旧图坐标系落位，整帧才一致；帧末再切回新图坐标系。
        /// </summary>
        internal static void AlignCameraWithComposite()
        {
            if (RenderBackend.Native) return; // 帧相机由 REF MapRenderFrameCoordinator 负责
            if (Settings != null && !Settings.repairMidFrameSwitch) return;
            // 连续过缝由 CameraFocusFollow 自己保持世界位置：不能再锁旧帧，否则镜头会晚一帧/被夹到目标图边缘。
            if (focusTargetCameraSet) return;
            if (preservedSwitchFrame == Time.frameCount) return;
            if (Time.frameCount <= alignSuppressedUntilFrame) return;
            if (camAligned) return;
            if (!CameraPan.Ready) return;
            var current = Find.CurrentMap;
            if (current == null || current.Disposed) return;
            if (compositeHost == null || compositeHostFrame != Time.frameCount) return;
            if (compositeHost == current) return;                  // 没有帧内切图
            if (preSwitchCameraMap == null || compositeHost != preSwitchCameraMap) return;
            var driver = Find.CameraDriver;
            if (driver == null) return;
            try
            {
                if (focusTargetCameraSet && focusTargetCameraMap == current)
                {
                    postSwitchCameraPos = focusTargetCameraPos;
                    postSwitchCameraSize = focusTargetCameraSize;
                }
                else
                {
                    postSwitchCameraPos = CameraPan.RootPosition(driver);
                    postSwitchCameraSize = driver.RootSize;
                }
                driver.SetRootPosAndSize(new Vector3(preSwitchCameraPos.x, 0f, preSwitchCameraPos.z), preSwitchCameraSize);
                CameraPan.ApplyToTransform(driver);
                CameraPan.InvalidateViewRect();
                camAligned = true;
                Log.Message("[RimExodus.Borderless] cam align: frame stays in map "
                    + compositeHost.uniqueID + " frame (current=" + current.uniqueID
                    + " frame=" + Time.frameCount + ")");
            }
            catch (Exception ex)
            {
                Log.ErrorOnce("[RimExodus.Borderless] cam align failed: " + ex, 0x0B0D6D01);
            }
        }

        /// <summary>
        /// 把镜头切回新图坐标系。**不能在帧末做**：引擎的抓帧发生在 Game.UpdatePlay 之后，
        /// 帧末一恢复，这一帧的网格（旧图坐标系）就会被新坐标系镜头渲染 = 整屏偏移变黑。
        /// 所以留到下一帧的 CameraDriver.Update（UIRootUpdate 开头，早于邻图合成）再恢复。
        /// </summary>
        internal static void RestoreAlignedCameraIfPending()
        {
            if (RenderBackend.Native)
            {
                // native 不需要 legacy 的“旧图锁帧/恢复”；清掉状态，避免下一次切到 legacy 时误用。
                camAligned = false;
                focusTargetCameraSet = false;
                return;
            }
            if (!camAligned && !focusTargetCameraSet) return;
            camAligned = false;
            // 恢复新图镜头后，旧 compositeHost 可能还会让 AlignCameraWithComposite 在后续帧
            // 再锁一次旧图；这会把镜头永久留在旧图坐标（目标图尽头）。压制几帧。
            alignSuppressedUntilFrame = Time.frameCount + 5;
            if (focusTargetCameraSet && focusTargetCameraMap == Find.CurrentMap)
            {
                postSwitchCameraPos = focusTargetCameraPos;
                postSwitchCameraSize = focusTargetCameraSize;
            }
            focusTargetCameraSet = false;
            var driver = Find.CameraDriver;
            if (driver == null || !CameraPan.Ready) return;
            try
            {
                driver.SetRootPosAndSize(new Vector3(postSwitchCameraPos.x, 0f, postSwitchCameraPos.z), postSwitchCameraSize);
                CameraPan.ApplyToTransform(driver);
                CameraPan.InvalidateViewRect();
            }
            catch (Exception ex)
            {
                Log.ErrorOnce("[RimExodus.Borderless] cam restore failed: " + ex, 0x0B0D6D02);
            }
        }

        internal static void RecollectIfHostChanged()
        {
            if (Current.Game == null) return;
            var current = Find.CurrentMap;
            if (current == null || current.Disposed) { plansHost = null; return; }
            if (RenderBackend.Native)
            {
                // native：帧宿主、计划、相机都由 REF 负责。这里只同步诊断字段，
                // 绝不 BeginFrame / 旧帧对齐（那会在帧中重置 REF 的计划与相机事务）。
                plansHost = current;
                plansEpoch = DormancyEpoch.Value;
                return;
            }
            if (Time.frameCount == repairedFrame) return; // 本帧已经补过一次

            AlignCameraWithComposite(); // legacy / native 都要（镜头坐标系与这一帧画面必须一致）
            if (!SeamlessNativeRendering.Enabled) return; // legacy 后端不消费渲染计划
            var hostChanged = current != plansHost;
            var dormancyChanged = DormancyEpoch.Value != plansEpoch;
            if ((hostChanged || dormancyChanged) && Time.frameCount - debugSwitchFrame > 30)
            {
                debugSwitchFrame = Time.frameCount;
                Log.Message("[RimExodus.Borderless] switch detect: plansHost="
                    + (plansHost != null ? plansHost.uniqueID.ToString() : "-")
                    + " current=" + current.uniqueID
                    + " dormancyChanged=" + dormancyChanged
                    + " repair=" + (Settings == null || Settings.repairMidFrameSwitch)
                    + " frame=" + Time.frameCount);
            }
            if (!hostChanged && !dormancyChanged)
            {
                // 每帧只查一次主 mod 的 GetView（反射有小开销，不要按地图重复查）。
                if (hostCheckedFrame != Time.frameCount)
                {
                    hostCheckedFrame = Time.frameCount;
                    hostPlanOk = HostPlanPresent(current) ?? true;
                }
                if (hostPlanOk && !NeighborPlanMissing(current)) return; // 正常帧
            }

            if (Settings != null && !Settings.repairMidFrameSwitch)
            {
                if (Time.frameCount - lastMissLogFrame > 120)
                {
                    lastMissLogFrame = Time.frameCount;
                    Log.Message("[RimExodus.Borderless] frame repair OFF: " +
                        (hostChanged ? "mid-frame switch " + plansHost?.uniqueID + " -> " + current.uniqueID
                                     : "host plan missing for map " + current.uniqueID)
                        + " (this frame draws without neighbor plans)");
                }
                return;
            }

            ValidateFocusSwitch();
            var ok = TryRecollectPlans();
            plansHost = Find.CurrentMap;
            plansEpoch = DormancyEpoch.Value;
            repairedFrame = Time.frameCount;
            hostCheckedFrame = Time.frameCount;
            hostPlanOk = true;
            if (Time.frameCount - lastRepairLogFrame > 120)
            {
                lastRepairLogFrame = Time.frameCount;
                Log.Message("[RimExodus.Borderless] frame repair: " +
                    (hostChanged ? "mid-frame switch" : dormancyChanged ? "dormancy changed" : "plan missing") +
                    ", plans recollected for map " + (plansHost != null ? plansHost.uniqueID.ToString() : "-")
                    + " ok=" + ok + " frame=" + Time.frameCount);
            }
        }

        private static int debugSwitchFrame = -1000;
        private static int lastMissLogFrame = -1;
        private static int lastRepairLogFrame = -1;
        private static int repairedFrame = -1;
        private static int hostCheckedFrame = -1;
        private static bool hostPlanOk = true;

        /// <summary>
        /// 这一帧有没有"应该画、但主 mod 没给渲染计划"的邻图（= 那一块会黑）。
        /// 只在 native 邻图渲染开启时检查；反射入口缺失时返回 false（不误触发）。
        /// </summary>
        private static bool NeighborPlanMissing(Map host)
        {
            if (!reflectChecked) { reflectChecked = true; ResolveReflection(); }
            if (reflectFailed || getView == null) return false;
            if (!WorldRendererUtility.DrawingMap || !SeamlessNativeRendering.Enabled) return false;
            neighborBuffer.Clear();
            try { SeamlessTileGraph.PopulateNeighbors(host, neighborBuffer); }
            catch { return false; }
            for (var i = 0; i < neighborBuffer.Count; i++)
            {
                var m = neighborBuffer[i].map;
                if (m == null || m.Disposed || m == host) continue;
                if (!PlanPresent(m)) return true;
            }
            return false;
        }

        private static int planDiagLeft = 3;

        private static void LogPlanDiagnostics(Map map)
        {
            if (planDiagLeft-- <= 0) return;
            try
            {
                var runtime = runtimeCurrent.GetValue(null);
                var service = runtime == null ? null : renderingField.GetValue(runtime);
                var hostField = service?.GetType().GetField("host", BindingFlags.Instance | BindingFlags.NonPublic);
                var frameField = service?.GetType().GetField("frame", BindingFlags.Instance | BindingFlags.NonPublic);
                var viewsField = service?.GetType().GetField("views", BindingFlags.Instance | BindingFlags.NonPublic);
                var views = viewsField?.GetValue(service) as System.Collections.IDictionary;
                Log.Message("[RimExodus.Borderless] plan diag: map=" + map.uniqueID
                    + " nativeEnabled=" + SeamlessNativeRendering.Enabled
                    + " host=" + ((hostField?.GetValue(service) as Map)?.uniqueID.ToString() ?? "-")
                    + " frame=" + (frameField?.GetValue(service)?.ToString() ?? "-")
                    + " nowFrame=" + Time.frameCount
                    + " views=" + (views != null ? views.Count.ToString() : "-")
                    + " hasHost=" + (views != null && views.Contains(map))
                    + " current=" + (Find.CurrentMap != null ? Find.CurrentMap.uniqueID.ToString() : "-"));
            }
            catch (System.Exception ex)
            {
                Log.Warning("[RimExodus.Borderless] plan diag failed: " + ex.Message);
            }
        }

        private static bool PlanPresent(Map map)
        {
            try
            {
                var runtime = runtimeCurrent.GetValue(null);
                if (runtime == null) return true;
                var service = renderingField.GetValue(runtime);
                if (service == null) return true;
                var plan = getView.Invoke(service, new object[] { map });
                if (plan == null) LogPlanDiagnostics(map);
                return plan != null;
            }
            catch { return true; }
        }

        /// <summary>
        /// 主 mod 这一帧有没有给 host 建立渲染计划（`MapRenderService.GetView(host)`）。
        /// null = 判断不了（反射入口缺失），按"有"处理，别误触发补收集。
        /// </summary>
        private static bool? HostPlanPresent(Map host)
        {
            if (!reflectChecked) { reflectChecked = true; ResolveReflection(); }
            if (reflectFailed || getView == null) return null;
            if (!WorldRendererUtility.DrawingMap) return null;
            try
            {
                return PlanPresent(host);
            }
            catch
            {
                return null;
            }
        }

        // ---------------- 焦点切换：视野覆盖检查 ----------------

        /// <summary>
        /// 焦点切换后检查当前视野是否仍被"当前图 + 非休眠直接邻图"覆盖；不覆盖才移动镜头。
        /// native 与 legacy 共用本逻辑；调用点在 BeforePlans（REF BeginFrame 之前）。
        /// </summary>
        private static void ValidateFocusSwitch()
        {
            // legacy 帧中切图后，AlignCameraWithComposite 会把镜头临时放回旧图坐标系；这时当前图与镜头
            // 坐标系本来就不同，不能拿它做“新图视野覆盖”判定，否则会把镜头甩到记忆位置
            // （2026-12-08 bug41：连续横移过缝时突然跳到出生图右上）。等下一帧恢复镜头后再验。
            // native 不做旧帧对齐（camAligned 恒为 false），焦点覆盖兜底与 legacy 共用本逻辑。
            if (camAligned) return;
            if (!pending) return;
            pending = false;
            if (pendingPreservedCamera)
            {
                pendingPreservedCamera = false;
                return;
            }
            if (Settings != null && !Settings.focusSwitchCamera) return;

            var current = Find.CurrentMap;
            if (current == null || current.Disposed || current != pendingTarget) return;
            var driver = Find.CameraDriver;
            if (driver == null || !CameraPan.Ready) return;
            if (!WorldRendererUtility.DrawingMap) return;

            try
            {
                // Notify_SwitchedMap 的 ApplyPositionToGameObject 是延迟执行的，先落盘再读视野。
                CameraPan.ApplyToTransform(driver);
                CameraPan.InvalidateViewRect();
                if (!CollectCoverage(current)) return;

                var view = driver.CurrentViewRect;
                if (IsCovered(view)) return; // 视野仍被"当前图 + 邻图"覆盖：保留无感切图手感。

                var size = driver.RootSize;
                var target = ClampInsideMap(pendingFallback, current);
                // 落点不仅要被"当前图 + 邻图"覆盖，还必须在当前图自己的六边形多边形内：
                // 存档里的 rememberedCameraPos 可能已越界（bug212），ClampInsideMap 夹到方形角落会落在
                // 六边形外；下一帧 CameraFocusFollow 会判为离开当前图并解除 manualFocus，把焦点切回去。
                if (!CameraFocusFollow.CurrentMapPolygonContains(current, target.x, target.z)
                    || !IsCovered(ViewAt(target, size)))
                    target = SafeInsideMap(current);
                if (!CameraFocusFollow.CurrentMapPolygonContains(current, target.x, target.z))
                    target = new Vector3(current.Size.x * 0.5f, 0f, current.Size.z * 0.5f);
                MoveTo(driver, target);
                Log.Message("[RimExodus.Borderless] focus guard: map=" + current.uniqueID
                    + " was=" + view.minX + "," + view.minZ + " " + view.Width + "x" + view.Height
                    + " camera -> (" + target.x.ToString("F0") + "," + target.z.ToString("F0") + ")");
            }
            catch (Exception ex)
            {
                Log.ErrorOnce("[RimExodus.Borderless] focus guard failed: " + ex, 0x0B0D5E01);
            }
        }

        /// <summary>把"这一帧真正会画出来的地图"（当前图 + 非休眠直接邻图）收成当前图坐标系里的矩形。</summary>
        private static bool CollectCoverage(Map current)
        {
            covered.Clear();
            AddCover(current, 0f, 0f);
            neighborBuffer.Clear();
            try { SeamlessTileGraph.PopulateNeighbors(current, neighborBuffer); }
            catch { return covered.Count > 0; }
            for (var i = 0; i < neighborBuffer.Count; i++)
            {
                var n = neighborBuffer[i];
                if (n.map == null || n.map.Disposed) continue;
                // 与 MapRenderService.GetView 的停止策略同口径：分帧生成中的邻图不会被画。
                if (IncrementalMapGenerator.IsGenerating(n.map)) continue;
                AddCover(n.map, n.offset.x, n.offset.z);
            }
            return covered.Count > 0;
        }

        private static void AddCover(Map map, float ox, float oz)
        {
            covered.Add(new CoverRect
            {
                minX = ox + CoverInset,
                maxX = ox + map.Size.x - CoverInset,
                minZ = oz + CoverInset,
                maxZ = oz + map.Size.z - CoverInset
            });
        }

        private static bool CoveredAt(float x, float z)
        {
            for (var i = 0; i < covered.Count; i++)
                if (covered[i].Contains(x, z)) return true;
            return false;
        }

        /// <summary>5×5 采样：单块矩形内部必被覆盖，网格足够发现接缝/台阶处的缺口。</summary>
        private static bool IsCovered(CellRect view)
        {
            if (covered.Count == 0 || view.Width <= 0 || view.Height <= 0) return false;
            const int steps = 4;
            for (var i = 0; i <= steps; i++)
            {
                var x = Mathf.Lerp(view.minX, view.maxX, i / (float)steps);
                for (var j = 0; j <= steps; j++)
                {
                    var z = Mathf.Lerp(view.minZ, view.maxZ, j / (float)steps);
                    if (!CoveredAt(x, z)) return false;
                }
            }
            return true;
        }

        /// <summary>与 `CameraDriver.CurrentViewRect` 同口径（取整 + 1 格余量），用于预算某个位置的视野。</summary>
        private static CellRect ViewAt(Vector3 pos, float rootSize)
        {
            var aspect = UI.screenHeight > 0 ? (float)UI.screenWidth / UI.screenHeight : 1.777f;
            var view = default(CellRect);
            view.minX = Mathf.FloorToInt(pos.x - rootSize * aspect - 1f);
            view.maxX = Mathf.CeilToInt(pos.x + rootSize * aspect);
            view.minZ = Mathf.FloorToInt(pos.z - rootSize - 1f);
            view.maxZ = Mathf.CeilToInt(pos.z + rootSize);
            return view;
        }

        private static Vector3 ClampInsideMap(Vector3 pos, Map map)
            => new Vector3(Mathf.Clamp(pos.x, 2f, map.Size.x - 2f), 0f, Mathf.Clamp(pos.z, 2f, map.Size.z - 2f));

        /// <summary>兜底：整屏都落在当前图内部的位置（连邻图都不需要）。</summary>
        private static Vector3 SafeInsideMap(Map map)
        {
            var hw = CameraRange.CurrentViewHalfW() + 2f;
            var hh = CameraRange.CurrentViewHalfH() + 2f;
            var loX = 2f + hw;
            var hiX = map.Size.x - 2f - hw;
            var loZ = 2f + hh;
            var hiZ = map.Size.z - 2f - hh;
            if (loX > hiX) { var cx = map.Size.x * 0.5f; loX = hiX = cx; }
            if (loZ > hiZ) { var cz = map.Size.z * 0.5f; loZ = hiZ = cz; }
            return new Vector3(Mathf.Clamp(pendingFallback.x, loX, hiX), 0f, Mathf.Clamp(pendingFallback.z, loZ, hiZ));
        }

        private static void MoveTo(CameraDriver driver, Vector3 pos)
        {
            driver.SetRootPosAndSize(pos, driver.RootSize);
            CameraPan.ApplyToTransform(driver);
            CameraPan.InvalidateViewRect();
        }

        // ---------------- 重收集渲染计划（反射主 mod 内部入口） ----------------

        private static Type mapRuntimeType;
        private static Type renderServiceType;
        private static PropertyInfo runtimeCurrent;
        private static FieldInfo renderingField;
        private static MethodInfo beginFrame;
        private static MethodInfo getView;
        private static bool reflectChecked;
        private static bool reflectFailed;

        private static bool TryRecollectPlans()
        {
            if (!reflectChecked) { reflectChecked = true; ResolveReflection(); }
            if (reflectFailed) return false;
            try
            {
                var runtime = runtimeCurrent.GetValue(null);
                if (runtime == null) return false;
                var service = renderingField.GetValue(runtime);
                if (service == null) return false;
                // 同帧重跑收集：views.Clear() 后按当前 host/镜头重建，等价于"这一帧晚一点收集"。
                beginFrame.Invoke(service, null);
                return true;
            }
            catch (Exception ex)
            {
                reflectFailed = true;
                Log.Warning("[RimExodus.Borderless] frame repair disabled after error: " + ex.Message);
                return false;
            }
        }

        private static void ResolveReflection()
        {
            mapRuntimeType = AccessTools.TypeByName("RimExodus.Maps.MapRuntime");
            renderServiceType = AccessTools.TypeByName("RimExodus.Maps.MapRenderService");
            if (mapRuntimeType != null) runtimeCurrent = mapRuntimeType.GetProperty("Current", BindingFlags.Public | BindingFlags.Static);
            if (mapRuntimeType != null) renderingField = mapRuntimeType.GetField("Rendering", BindingFlags.Public | BindingFlags.Instance);
            if (renderServiceType != null)
            {
                beginFrame = renderServiceType.GetMethod("BeginFrame",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                getView = renderServiceType.GetMethod("GetView",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(Map) }, null);
            }
            if (runtimeCurrent == null || renderingField == null || beginFrame == null)
            {
                reflectFailed = true;
                Log.Warning("[RimExodus.Borderless] RimExodus renderservice internals not found; "
                    + "mid-frame switch repair unavailable (vanilla black frame on seam crossings).");
            }
        }
    }

    /// <summary>切图前记下目标图的记忆镜头位置（`FrameRepair` 的兜底落点）。</summary>
    [HarmonyPatch(typeof(Game), nameof(Game.CurrentMap), MethodType.Setter)]
    internal static class Patch_CurrentMap_FocusGuard
    {
        private static void Prefix(Map value)
        {
            if (!FrameRepair.RepairOn) return;
            // 读档线程 LoadGame 设置 CurrentMap 时不要记切图挂起（旧/半初始化 Map 不参与切图修复）。
            if (!LoadWindowGuard.EvaluateStablePlaying()) return;
            if (value == null) return;
            var current = Find.CurrentMap;
            if (current == null || current == value) return;
            FrameRepair.MarkSwitch(value);
        }
    }

    /// <summary>
    /// 绘制阶段的第一个点：修镜头 + 记下本帧计划 host。
    /// 必须早于 RimExodus 的 `MapRenderService.BeginFrame`（它用当前镜头视野收集计划）。
    /// </summary>
    [HarmonyPatch(typeof(Game), nameof(Game.UpdatePlay))]
    internal static class Patch_UpdatePlay_FrameRepair
    {
        [HarmonyPriority(Priority.First)]
        private static void Prefix() { if (FrameRepair.BeforePlansActive) FrameRepair.BeforePlans(); }
    }

    /// <summary>
    /// 把 `Map.MapUpdate` 里那句 `Find.CurrentMap == this`（决定这张图画不画自己）换成
    /// <see cref="FrameRepair.CurrentMapForDraw"/>：帧中切图时继续按"合成时的宿主图"出这一帧。
    /// 只改绘制判定，不动模拟；找不到目标就原样返回（安全降级）。
    /// </summary>
    [HarmonyPatch(typeof(Map), nameof(Map.MapUpdate))]
    internal static class Patch_MapUpdate_DrawHost
    {
        private static readonly System.Reflection.MethodInfo replaceWith =
            AccessTools.Method(typeof(FrameRepair), nameof(FrameRepair.CurrentMapForDraw));

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            if (!FrameRepair.RepairOn || RenderBackend.Native) return instructions;
            var getter = AccessTools.PropertyGetter(typeof(Find), nameof(Find.CurrentMap));
            var list = new List<CodeInstruction>(instructions);
            if (getter == null || replaceWith == null) return list;
            var seen = 0;
            foreach (var ci in list)
            {
                if ((ci.opcode == System.Reflection.Emit.OpCodes.Call
                     || ci.opcode == System.Reflection.Emit.OpCodes.Callvirt)
                    && Equals(ci.operand, getter))
                {
                    ci.opcode = System.Reflection.Emit.OpCodes.Call;
                    ci.operand = replaceWith;
                    seen++;
                }
            }
            if (seen != 1)
                Log.Warning("[RimExodus.Borderless] Map.MapUpdate: found " + seen
                    + " Find.CurrentMap reads (expected 1); frame-consistent host draw disabled.");
            return list;
        }
    }

    /// <summary>记录"这一帧有哪些图真的画了自己"（`Map.MapUpdate` 的绘制判定通过）。</summary>
    [HarmonyPatch(typeof(Map), nameof(Map.MapUpdate))]
    internal static class Patch_MapUpdate_SelfDraw
    {
        private static void Postfix(Map __instance) { if (FrameRepair.DiagnosticsActive) FrameRepair.NoteSelfDrawn(__instance); }
    }

    /// <summary>记录"这一帧有哪些邻图真的走到了渲染回调"（诊断用，不改行为）。</summary>
    [HarmonyPatch(typeof(SeamlessTileRenderer), nameof(SeamlessTileRenderer.MapComponentDraw))]
    internal static class Patch_RenderCoverage
    {
        private static void Prefix(SeamlessTileRenderer __instance) { if (FrameRepair.DiagnosticsActive) FrameRepair.NoteComponentDraw(__instance.map); }
    }

    /// <summary>帧末对照"应该画的邻图"与"真的画了的邻图"；只在丢图时打一行。</summary>
    [HarmonyPatch(typeof(Game), nameof(Game.UpdatePlay))]
    internal static class Patch_UpdatePlay_RenderCoverage
    {
        private static void Postfix() { if (FrameRepair.DiagnosticsActive) FrameRepair.EndFrameCollect(); }
    }

    /// <summary>
    /// 每张地图绘制前检查计划 host：帧中切过图就补收集（早于 RimExodus 的渲染作用域，Priority.Last）。
    /// </summary>
    [HarmonyPatch(typeof(Map), nameof(Map.MapUpdate))]
    internal static class Patch_MapUpdate_PlansGuard
    {
        [HarmonyPriority(Priority.First)]
        private static void Prefix() { if (FrameRepair.RepairOn && !RenderBackend.Native) FrameRepair.RecollectIfHostChanged(); }
    }
}


namespace RimExodusBorderless
{
    // 2026-11-30 FrameRepair 退役时移除的探针/epoch；A/B 复跑只需要空实现。
    internal static class FrameProbe
    {
        internal static void ResetFrameMeshCount() { }
        internal static void Tick() { }
        internal static void CheckBlackFrame() { }
    }

    internal static class DormancyEpoch
    {
        internal static int Value => 0;
    }
}
