using HarmonyLib;
using RimExodus;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 跨图自动聚焦的**镜头收口**（换算 + 范围夹取）。不是上游 bug 的临时补丁：2026-12-12 复核，
    /// 上游 `SeamlessCameraFocus.TryAutoFocusOnArrival` 从 `7946759` 起已经用浮点的
    /// `MapRuntime.Current.Rendering.CameraPosition` 记录和换算镜头（不再用取整的 `CameraDriver.MapPosition`），
    /// 所以这里"按小数重新落位"的那半与上游算出的目标位置**等价**、幂等——保留它只为兜住上游回退、
    /// 以及 native/legacy 两条路径的差异，不再是在修上游的缺陷。
    ///
    /// 真正还在起作用的是后半段的 `CameraPan.ClampIntoEffectiveUnion`：镜头活动范围归 Borderless，
    /// 上游明确不承担（作者："RE 不再维护独立相机补丁"）。
    ///
    /// 历史：2026-11-29 之前上游用的是取整的 `MapPosition`，一次往返丢 0~1 格，当时整段都是必要的。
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
            if (!LoadWindowGuard.StablePlaying)
            {
                previousMap = null;
                previousPos = Vector3.zero;
                return;
            }
            previousMap = Find.CurrentMap;
            previousPos = Vector3.zero;
            if (!CameraPan.Ready || Find.CameraDriver == null) return;
            previousPos = CameraPan.RootPosition(Find.CameraDriver);
        }

        private static void Postfix()
        {
            if (!BorderlessSettings.MasterEnabled) return;
            if (!LoadWindowGuard.StablePlaying) return;
            if (previousMap == null || !CameraPan.Ready) return;
            var driver = Find.CameraDriver;
            var newMap = Find.CurrentMap;
            if (driver == null || newMap == null || newMap == previousMap) return;
            if (!SeamlessViewProjection.TryProject(newMap, Vector3.zero, previousMap, out var offset)) return;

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
