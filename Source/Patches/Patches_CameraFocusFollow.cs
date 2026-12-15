using HarmonyLib;
using RimExodus;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 焦点跟着镜头走（2026-12-04 移植自 RimExodus 分支；规则按用户 2026-12-04 定稿）。
    ///
    /// 连续摄像头允许镜头中心越过当前地图边界。RimExodus 只画**当前地图**的一圈邻图：
    /// 镜头在 A 图里推到 B 图深处时，视野外侧压着的是"B 的邻图"，那不是 A 的邻图，不会被画。
    /// 把 CurrentMap 切到 B 之后，这一圈就变成 B 的邻图，画面立刻有东西可画——黑色自然消失，
    /// 不需要改渲染层。
    ///
    /// 三条规则：
    /// - 2.1 镜头移动、中心进入**有效地图** ⇒ 强制切到有效地图（有效→有效、无效→有效都一样）；
    /// - 2.2 玩家**点击**无效地图里的 tile/实体切过去的焦点，此时 2.1 不生效，直到镜头中心离开那张
    ///       无效图**自己的多边形**（玩家正在观察它）；
    /// - 2.3 在无效地图内移动、没进入有效地图 ⇒ 不切。
    ///
    /// 判定 2.2 的边界：地图不是被我们自己切走的、且落在无效图上 ⇒ 玩家点入。
    /// 自动切图后只保留 1 帧重入保护（防同一帧重复切），不做多帧静默/回切冷却：
    /// 中心进入有效图必须立刻切，任何 10/90 帧冷却都会表现成“停下来一秒才切”（2026-12-08 用户复现）。
    ///
    /// 调用时点：`Game.UpdatePlay` 前缀（帧起点）。RimExodus Framework 在帧后半冻结"本帧宿主"，
    /// 放在帧起点则本帧的计划、宿主与相机从第一帧起就一致；放在 tick 中间切图会白花一帧。
    /// </summary>
    internal static class CameraFocusFollow
    {
        /// <summary>自动切图后的重入保护：只挡同一帧的重复调用，不延迟下一次切图。</summary>
        private const int SuppressFrames = 1;

        private static int suppressUntilFrame;
        private static int lastLogTick = -1000;

        // 静态镜头下不需要每帧重跑跨图焦点搜索：镜头中心没动时，规则 2.1 的
        // “进入另一张有效图”不可能发生。缓存上一帧的位置/地图，移动超过 0.1 格才重算。
        private static Vector3 lastSearchPos;
        private static int lastSearchMapId = -1;
        private static bool lastSearchValid;

        /// <summary>下一次 lastSeenMapId 变化来自玩家跨图点击（而不是 pawn 过缝/自动切图）。</summary>
        private static bool manualClickSwitch;

        /// <summary>由 Selector.SelectInternal 的跨图 Prefix 调用：标记这次切图是玩家点击。</summary>
        internal static void NoteManualClickSwitch() => manualClickSwitch = true;

        /// <summary>玩家点击切进邻图后、镜头中心离开该图前的观察窗口；此期间范围夹取不得把镜头拽回。</summary>
        internal static bool ManualFocus => manualFocus;

        /// <summary>上一帧看到的当前地图（识别"地图是被别人切走的" = 玩家点击切换）。</summary>
        private static int lastSeenMapId = -1;

        /// <summary>焦点是玩家点击切进无效图的：在镜头中心离开那张图的多边形之前，规则 2.1 不生效。</summary>
        private static bool manualFocus;

        /// <summary>
        /// 点击落点锚：无效图里的实体可能在多边形外（三图顶点缝 / 接缝带），此时只看多边形会
        /// 在点中的当帧就把焦点弹回去，画面表现为“镜头乱飞”。中心还在锚点附近时保持压制。
        /// </summary>
        private static Vector3 manualFocusAnchor;
        private static Map manualFocusAnchorMap;

        // 切图当帧/下一帧的“目标镜头”：在所有 LateUpdate/延迟 Apply 之后强制落位。
        private static Map forcedCameraMap;
        private static Vector3 forcedCameraPos;
        private static float forcedCameraSize;
        private static int forcedCameraUntil;

        // 切图当帧（= 强制窗口的第 1 帧）。之后两帧只给“静止镜头”兜底：
        // 玩家还按着平移/惯性滑行时把相机按回切图点，会连吃两帧输入（2026-12-13 实测切图后 cd=0 ×2）。
        private static int forcedCameraFrame = -1;

        // 相机速度（私有字段）：非零 = 这一帧镜头是被玩家输入/惯性推动的，强制回位只会撤销输入。
        private static readonly AccessTools.FieldRef<CameraDriver, Vector3> velocityRef =
            AccessTools.FieldRefAccess<CameraDriver, Vector3>("velocity");

        /// <summary>锚点容差（格）：点中缝上的东西后允许在原地附近观察，移动超过这个距离才放行。</summary>
        private const float ManualFocusSlack = 8f;

        /// <summary>读档/新游戏窗口复位上一局的焦点跟随/强制镜头状态，避免旧 Map 引用或 uniqueID 复用。</summary>
        internal static void ResetForLoad()
        {
            suppressUntilFrame = -1;
            manualClickSwitch = false;
            manualFocus = false;
            manualFocusAnchorMap = null;
            manualFocusAnchor = default(Vector3);
            forcedCameraMap = null;
            forcedCameraPos = default(Vector3);
            forcedCameraSize = 0f;
            forcedCameraUntil = -1;
            forcedCameraFrame = -1;
            lastSeenMapId = -1;
            lastSearchValid = false;
            lastSearchMapId = -1;
            lastSearchPos = default(Vector3);
        }

        /// <summary>设置 manualFocus；为 true 时把当前镜头位置记为“玩家正在观察”的锚点。</summary>
        internal static void SetManualFocus(bool value)
        {
            manualFocus = value;
            if (!value)
            {
                manualFocusAnchorMap = null;
                return;
            }
            manualFocusAnchorMap = Find.CurrentMap;
            var driver = Find.CameraDriver;
            manualFocusAnchor = driver != null && CameraPan.Ready
                ? CameraPan.RootPosition(driver)
                : Vector3.zero;
        }

        /// <summary>当前地图自己的六边形是否包含这个浮点位置（多边形进程级缓存，帧内 6 邻查询很轻）。
        /// 同时供 FrameRepair 焦点切换兜底校验落点（避免落点多边形外被 manualFocus 判为离开后自动切走）。</summary>
        internal static bool CurrentMapPolygonContains(Map map, float x, float z)
        {
            try
            {
                var tile = map.Tile;
                if (!tile.Valid) return true; // 拿不到几何时退回"压住"，避免误切
                var polygon = SeamlessPolygonGeometry.BuildPolygonVertices(tile.tileId, map.Size.x);
                return SeamlessPolygonGeometry.ContainsPointAt(polygon, x, z);
            }
            catch
            {
                return true;
            }
        }

        /// <summary>Game.UpdatePlay 末尾再强制一次目标镜头：此时 deferred ApplyPositionToGameObject
        /// 和旧 composite 的相机覆盖都已经发生，随后才真正绘制。
        ///
        /// 2026-12-13：切图后的第 2、3 帧，如果相机正被玩家推动（`CameraDriver.velocity != 0`），
        /// 不再强制回切图点——否则连续平移过缝时每次都会被按回两帧（实测 `cd=0` ×2，60 Hz 下 ~33 ms 冻结）。
        /// 切图当帧仍然强制；静止/点击切图仍是完整窗口，bug41 的保险不撤。</summary>
        internal static void EnforceForcedCamera()
        {
            if (!LoadWindowGuard.StablePlaying) return;
            if (forcedCameraMap == null || forcedCameraMap != Find.CurrentMap) return;
            if (Time.frameCount > forcedCameraUntil) return;
            var driver = Find.CameraDriver;
            if (driver == null || !CameraPan.Ready) return;
            if (Time.frameCount > forcedCameraFrame && PlayerIsMovingCamera(driver)) return;
            var p = CameraPan.RootPosition(driver);
            if ((p - forcedCameraPos).sqrMagnitude < 0.01f) return;
            driver.SetRootPosAndSize(new Vector3(forcedCameraPos.x, 0f, forcedCameraPos.z), forcedCameraSize);
            CameraPan.ApplyToTransform(driver);
            CameraPan.InvalidateViewRect();
        }

        /// <summary>镜头这一帧是否被玩家输入/惯性推动（CameraDriver.velocity 非零）。
        /// 反射拿不到时返回 false = 保持旧的“总是强制”，宁可不动也别漏 bug41 的保险。</summary>
        private static bool PlayerIsMovingCamera(CameraDriver driver)
        {
            try
            {
                return velocityRef != null && velocityRef(driver).sqrMagnitude > 0.01f; // > 0.1 格/秒
            }
            catch
            {
                return false;
            }
        }

        internal static void Tick()
        {
            if (!LoadWindowGuard.StablePlaying)
            {
                return;
            }
            // 上一帧为“旧图合成”把锁镜头的坐标恢复为目标图坐标；这一帧必须先恢复 postSwitch
            // （新图的小数世界位置）。原先只定义了 RestoreAlignedCameraIfPending 却没有调用点，
            // 镜头会以旧图坐标落在新图里，被 CameraRange 夹到目标图边缘（2026-12-08 bug41 老问题）。
            FrameRepair.RestoreAlignedCameraIfPending();
            if (!BorderlessSettings.MasterEnabled) return;
            if (!CameraRange.Enabled || !CameraPan.Ready) return;
            if (Current.Game == null) return;
#if RIMEXODUS_DEV_PROBES
            // dev 实机点击台：相机被钉在邻图目标上时，先禁止自动焦点抢走，等真实鼠标点击。
            if (DevRealClickHelper.SuppressFocus) return;
#endif
            if (Time.frameCount < suppressUntilFrame) return;
            var current = Find.CurrentMap;
            if (current == null || current.Disposed) return;

            var effectiveNow = BorderlessAutoNeighborLoader.IsEffectiveMap(current);
            if (lastSeenMapId != current.uniqueID)
            {
                var switchedByUs = Time.frameCount < suppressUntilFrame;
                var clicked = manualClickSwitch;
                manualClickSwitch = false;
                lastSeenMapId = current.uniqueID;
                // 点击有效/无效邻图都进入 manualFocus：镜头中心还在被点中的图上时，
                // 规则 2.1 不抢焦点；离开该图多边形/锚点后自动放行。
                SetManualFocus(!switchedByUs && (clicked || !effectiveNow));
            }
            // 不再在 effectiveNow 时无条件清 manualFocus：点击到有效邻图后，镜头中心仍停在
            // 旧图（点击不甩镜头），必须让 manualFocus 压住规则 2.1；否则会当帧弹回去。

            if (manualFocus)
            {
                var driverForBox = Find.CameraDriver;
                if (driverForBox == null) return;
                var p = CameraPan.RootPosition(driverForBox);
                // 2.2 / 2.3：镜头中心还落在当前那张无效图自己的多边形里（不是方形框）。
                // 2026-12-06 实测：用 [0,size] 方形框会让镜头必须先离开无效图的整个方形，
                // 而邻图方形与有效图重叠 30–156 格——回到有效图很长一段之后才切，用户看到
                // 的就是"回到出生点范围了但焦点不动"。地图本身是六边形，应该按多边形判。
                // 注意不能改成"进入有效图多边形就放行"：规则 2 把镜头夹在上一张有效图的
                // 范围里，中心通常一直在有效图多边形内，那样点击无效图会立刻被弹回去。
                if (CurrentMapPolygonContains(current, p.x, p.z)) return;
                // 点中的实体可能本身就在多边形外（顶点缝/接缝带）：只要中心还在点中位置附近，
                // 仍视为“玩家正在观察它”，不要同帧弹回（2026-12-08 bug34）。
                if (manualFocusAnchorMap == current
                    && (p - manualFocusAnchor).sqrMagnitude <= ManualFocusSlack * ManualFocusSlack)
                    return;
                SetManualFocus(false); // 离开无效图多边形，且已离开点中位置 ⇒ 放行规则 2.1
            }

            // 目标侧仍只认有效地图（TryFindValidMapAt 内部过滤），无效图永远不会被自动切进去。
            var driver = Find.CameraDriver;
            if (driver == null) return;

            var pos = CameraPan.RootPosition(driver);
            if (lastSearchValid && current.uniqueID == lastSearchMapId
                && (pos - lastSearchPos).sqrMagnitude < 0.01f
                && Time.frameCount > forcedCameraUntil)
                return;
            lastSearchValid = true;
            lastSearchMapId = current.uniqueID;
            lastSearchPos = pos;
            if (!CameraRange.TryFindValidMapAt(pos, current, out var target) || target == null || target == current)
                return;
            if (!SeamlessViewProjection.TryProject(current, pos, target, out var projected)) return;

            var size = driver.RootSize;
            var newPos = new Vector3(projected.x, 0f, projected.z);
            suppressUntilFrame = Time.frameCount + SuppressFrames;
            FrameRepair.SetFocusTargetCamera(target, newPos, size);
            forcedCameraMap = target;
            forcedCameraPos = newPos;
            forcedCameraSize = size;
            forcedCameraUntil = Time.frameCount + 2;
            forcedCameraFrame = Time.frameCount;

            // native 的 CollectViews 在切图后的下一次 BeginFrame 收集新 host 的计划；
            // 它按 SeamlessDormancyManager.IsDormant 跳过邻图。切图前先把新 host 的邻圈唤醒，
            // 保证第一帧计划就包含邻居，而不是等 60 帧一次的周期唤醒。
#if RIMEXODUS_DEV_PROBES
            var probeWake = FrameTimingProbe.FocusWakeBegin();
#endif
            if (RenderBackend.Native) VisibleRingGuard.EnsureRingAwake(target);
#if RIMEXODUS_DEV_PROBES
            FrameTimingProbe.FocusWakeEnd(probeWake);
#endif

            // 走原版 setter：它负责休眠唤醒、殖民者栏刷新、地图 UI 通知等一整套切图语义。
            // 原生相机位置随后覆盖为"同一世界位置在新图坐标系里的坐标"。
            // 告诉 FrameRepair：这次是保持世界位置的连续过缝，不要再按"视野没覆盖"把镜头甩回记忆位置。
#if RIMEXODUS_DEV_PROBES
            var probeSet = FrameTimingProbe.FocusSetBegin();
#endif
            FrameRepair.MarkPreservedCameraSwitch();
            Current.Game.CurrentMap = target;
            driver.SetRootPosAndSize(newPos, size);
            CameraPan.ApplyToTransform(driver);
            CameraPan.InvalidateViewRect();
#if RIMEXODUS_DEV_PROBES
            FrameTimingProbe.FocusSetEnd(probeSet);
#endif
            // setter 里的 Prewarm 用的是切图前镜头（目标图坐标系的旧位置）；这里按切图后的
            // 新镜头再预热目标 section，避免切图当帧新图地形还没重建（2026-12-08 bug41 的闪一下）。
            var view = driver.CurrentViewRect;
#if RIMEXODUS_DEV_PROBES
            var probePrewarm = FrameTimingProbe.FocusPrewarmBegin();
#endif
            if (view.Width > 0 && view.Height > 0)
                Patch_CurrentMap_Prewarm.PrewarmView(target, view);
#if RIMEXODUS_DEV_PROBES
            FrameTimingProbe.FocusPrewarmEnd(probePrewarm);
#endif
            // 切图后立刻按新 host/新镜头重收集渲染计划；否则切图帧可能还画上一帧的旧计划，
            // 表现为左侧邻图整块黑/场景偏移一帧（2026-12-08 bug41）。
#if RIMEXODUS_DEV_PROBES
            var probeRecollect = FrameTimingProbe.FocusRecollectBegin();
#endif
            FrameRepair.RecollectPlansForFocusSwitch();
#if RIMEXODUS_DEV_PROBES
            FrameTimingProbe.FocusRecollectEnd(probeRecollect);
#endif

            if (CameraRange.ProbeEnabled && Find.TickManager != null
                && Find.TickManager.TicksGame - lastLogTick >= 120)
            {
                lastLogTick = Find.TickManager.TicksGame;
                Log.Message("[RimExodus.Borderless] camera focus follows the view: map " + current.uniqueID
                    + " -> " + target.uniqueID + " at (" + newPos.x.ToString("F0") + ","
                    + newPos.z.ToString("F0") + ").");
            }
        }
    }

    /// <summary>帧起点调用 <see cref="CameraFocusFollow.Tick"/>（早于 REF 冻结本帧宿主）。</summary>
    [HarmonyPatch(typeof(Game), nameof(Game.UpdatePlay))]
    internal static class Patch_UpdatePlay_CameraFocusFollow
    {
        // 必须早于 FrameRepair.BeforePlans 和 RimExodus 的 BeginFrame：否则这一帧的计划还是旧图，
        // 切图后新图会闪一帧（2026-12-08 bug41）。
        [HarmonyPriority(900)]
        private static void Prefix()
        {
#if RIMEXODUS_DEV_PROBES
            var probeT = FrameTimingProbe.FocusBegin();
            CameraFocusFollow.Tick();
            FrameTimingProbe.FocusEnd(probeT);
#else
            CameraFocusFollow.Tick();
#endif
        }

        private static void Postfix() => CameraFocusFollow.EnforceForcedCamera();
    }
}
