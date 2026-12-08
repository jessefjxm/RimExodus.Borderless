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
            if (!BorderlessSettings.MasterEnabled || !CameraPan.Ready) return;
            var thing = obj as Thing;
            var current = Find.CurrentMap;
            if (thing == null || current == null) return;
            var target = thing.MapHeld;
            if (target == null || target == current) return;
            if (!SeamlessViewProjection.TryProject(target, Vector3.zero, current, out var offset)) return;
            var driver = Find.CameraDriver;
            if (driver == null) return;

            floatCamPos = CameraPan.RootPosition(driver);
            floatCamSize = driver.RootSize;
            crossMapOffset = offset;
            active = true;
        }

        /// <summary>挂在 RimExodus 的 Postfix 上：保证在它用取整位置覆盖完之后再写小数位置。</summary>
        [HarmonyPatch(typeof(RimExodus.Patch_Selector_SelectInternal), "Postfix")]
        internal static class FloatPostfix
        {
            private static void Postfix()
            {
                if (!active) return;
                active = false;
                var driver = Find.CameraDriver;
                if (driver == null || !CameraPan.Ready) return;
                var targetPos = floatCamPos - crossMapOffset;
                driver.SetRootPosAndSize(new Vector3(targetPos.x, 0f, targetPos.z), floatCamSize);
                CameraPan.ApplyToTransform(driver);
                CameraPan.InvalidateViewRect();

                // 点击发生在 OnGUI，帧内切图时这一帧的合成还是旧图坐标系；FrameRepair 原先要等
                // 下一帧 Map.MapUpdate 才对齐镜头，黑屏已经发生了。这里立刻把镜头按旧图落位，
                // 下一帧 CameraDriver.Update 再恢复 targetPos（2026-12-08 bug40）。
                FrameRepair.AlignCameraWithComposite();
            }
        }
    }
}
