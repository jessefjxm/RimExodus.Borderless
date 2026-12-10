using HarmonyLib;
using RimExodus;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 跨图自动聚焦时的"镜头偏一格"修复（旧版开发 mod 的同款修复）。
    ///
    /// RimExodus 的 `SeamlessCameraFocus.TryAutoFocusOnArrival` 用 `CameraDriver.MapPosition`（**取整**）
    /// 换算切换后的镜头位置，一次往返就丢 0~1 格 → 每次过缝镜头都会往某个方向偏不到一格。
    /// 附属 mod 不能改它，于是 Prefix 记下小数 rootPos 与切换前地图，Postfix 按同一条映射重新落位。
    ///
    /// ⚠️ Harmony 只允许一个 `__state`，用两个 `out __stateXxx` 会在 PatchAll 时抛
    /// "No parameter at requested index" 并让整个 mod 构造失败（2026-11-29 实测）。所以这里改用静态字段。
    /// </summary>
    [HarmonyPatch(typeof(SeamlessCameraFocus), nameof(SeamlessCameraFocus.TryAutoFocusOnArrival))]
    internal static class Patch_CameraFocusDrift
    {
        private static Map previousMap;
        private static Vector3 previousPos;

        private static void Prefix()
        {
            previousMap = Find.CurrentMap;
            previousPos = Vector3.zero;
            if (!CameraPan.Ready || Find.CameraDriver == null) return;
            previousPos = CameraPan.RootPosition(Find.CameraDriver);
        }

        private static void Postfix()
        {
            if (!BorderlessSettings.MasterEnabled) return;
            if (previousMap == null || !CameraPan.Ready) return;
            var driver = Find.CameraDriver;
            var newMap = Find.CurrentMap;
            if (driver == null || newMap == null || newMap == previousMap) return;
            if (!SeamlessViewProjection.TryProjectView(newMap, Vector3.zero, previousMap, out var offset)) return;

            var target = new Vector3(previousPos.x - offset.x, 0f, previousPos.z - offset.z);
            driver.SetRootPosAndSize(target, driver.RootSize);
            CameraPan.ApplyToTransform(driver);
            CameraPan.InvalidateViewRect();
            // 2026-12-08 修 bug30：原来这里 `ClampIntoMap(driver, newMap)` 会把镜头硬夹进**新图方框**。
            // 新图是空邻图时（用户报的场景），镜头就被从原来的有效图范围拽进邻居方形里
            // ——「镜头飞到很诡异的地方」+「移动范围被重置成邻居地图」两个症状都是它。
            // 单一活动范围口径只有一条：**有效地图并集**。夹进并集，不是夹进当前图。
            CameraPan.ClampIntoEffectiveUnion(driver);
        }
    }
}
