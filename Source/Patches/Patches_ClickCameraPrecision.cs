using HarmonyLib;
using RimExodus;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 跨图点击保留相机时，RimExodus 的 `Patch_Selector_SelectInternal` 用
    /// `Find.CameraDriver.MapPosition.ToVector3()` 记录镜头位置；`MapPosition` 是取整后的格子，
    /// 会把小数丢掉（用户 2026-12-08 bug40：先移动一点再点接缝两侧，切图后有微小位移）。
    ///
    /// 这里在 `SelectInternal` 的 Prefix 记录**小数 rootPos**，再在 RimExodus 自己的 Postfix
    /// **之后**覆盖一次；不修改主 mod 源码。RimExodus 若以后自己改成小数，本补丁写回同一值，无副作用。
    ///
    /// 【保留策略，2026-12-13】上游 PR #15 已改用 `MapRuntime.Current.Rendering.CameraPosition`；
    /// 装机 RE 带了这个修复时 <see cref="UpstreamFixes.SelectorFloatFixed"/> 命中，Prefix 跳过本包的
    /// “记录小数镜头 + Postfix 写回”，但仍保留 Borderless owner 的 2 帧免夹/manualFocus 通知，
    /// 避免两个 owner 各写一次镜头、同时不丢切图当帧的相机策略。
    /// </summary>
    [HarmonyPatch(typeof(Selector), "SelectInternal")]
    internal static class Patch_SelectorFloatPrefix
    {
        private static bool active;
        private static Vector3 floatCamPos;
        private static float floatCamSize;
        private static Vector3 crossMapOffset;

        private static void Prefix(object obj)
        {
            active = false;
            if (!LoadWindowGuard.StablePlaying) return;
            if (!BorderlessSettings.MasterEnabled || !CameraPan.Ready) return;
            var thing = obj as Thing;
            var current = Find.CurrentMap;
            if (thing == null || current == null) return;
            var target = thing.MapHeld;
            if (target == null || target == current) return;
            if (!SeamlessViewProjection.TryProject(target, Vector3.zero, current, out var offset)) return;
            var driver = Find.CameraDriver;
            if (driver == null) return;

            // 上游 PR #15 已接管“用浮点镜头位置覆盖 RE 的取整值”。此时只跳过本包自己的记录/覆盖
            // （FloatPostfix 靠 active 判断），下面两条 Borderless owner 的通知仍要发——否则切图当帧
            // 的免夹与 manualFocus 会丢，等于 bug74 回归。
            var upstreamFloat = UpstreamFixes.SelectorFloatFixed && !UpstreamFixes.ForceCompat;
            if (!upstreamFloat)
            {
                floatCamPos = CameraPan.RootPosition(driver);
                floatCamSize = driver.RootSize;
                crossMapOffset = offset;
                active = true;
            }

            // 点击当帧的坐标系切换（OnGUI 切图、旧帧合成对齐）只需要 2 帧免夹：下一帧的 Tick 会建立
            // manualFocus/恢复新图小数镜头，之后镜头就回到"有效图并集"里。2026-12-10 bug74：
            // 这里原来是 120 帧（约 2 秒），期间范围夹取整体失效——点进无效图 C 后镜头可以一直
            // 越出有效并集，窗口到期再被 29 格地"丢回来"。
            CameraRange.SuppressClampFor(2);
            // 告诉焦点 owner：这次 CurrentMap 变化是玩家点击，不是 pawn 过缝/自动跟随。
            CameraFocusFollow.NoteManualClickSwitch();
        }

        /// <summary>挂在 RimExodus 的 Postfix 上：保证在它用取整位置覆盖完之后再写小数位置。</summary>
        [HarmonyPatch(typeof(RimExodus.Patch_Selector_SelectInternal), "Postfix")]
        internal static class FloatPostfix
        {
            private static void Postfix()
            {
                if (!active) return;
                active = false;
                if (!LoadWindowGuard.StablePlaying) return;
                var driver = Find.CameraDriver;
                if (driver == null || !CameraPan.Ready) return;
                var targetPos = floatCamPos - crossMapOffset;
                // native 的相机事务归 REF；这里只把 targetPos 的**小数**写回，绝不夹取/移动
                // 到地图里。root 保持切图前的世界位置，视野越出地图由渲染补画负责。
                if (RenderBackend.Native)
                {
                    driver.SetRootPosAndSize(new Vector3(targetPos.x, 0f, targetPos.z), floatCamSize);
                    CameraPan.ApplyToTransform(driver);
                    CameraPan.InvalidateViewRect();
                    return;
                }
                // 点击发生在 OnGUI，帧内切图时这一帧的合成还是旧图坐标系；FrameRepair 原先要等
                // 下一帧 Map.MapUpdate 才对齐镜头，黑屏已经发生了。这里立刻把镜头按旧图落位，
                // 下一帧 CameraDriver.Update 再恢复 targetPos（2026-12-08 bug40）。
                FrameRepair.AlignCameraWithComposite();
            }
        }
    }
}
