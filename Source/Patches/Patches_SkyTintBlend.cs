using HarmonyLib;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// native 共享天空 tint 混合（方案 1，2026-12-16）：
    /// 只在 `SkyManager.SkyManagerUpdate` 的 Postfix 里、**晚于** RE 的 `NeighborSkyPatch`
    /// （Harmony ID `RimExodus.SeamlessWorld`，Priority.Last）覆盖 `MatBases.LightOverlay.color`。
    /// 暂停时 `Game.UpdatePlay → Map.MapUpdate → SkyManager.SkyManagerUpdate` 仍每帧执行，
    /// 缓动照常推进；每张图本帧绘制命令在其 SkyManagerUpdate 之后冻结，因此宿主与邻图
    /// 读到的都是同一份混合/缓动值。逻辑与门控见 <see cref="SkyTintBlend"/>。
    /// </summary>
    [HarmonyPatch(typeof(SkyManager), nameof(SkyManager.SkyManagerUpdate))]
    [HarmonyAfter("RimExodus.SeamlessWorld")]
    internal static class Patch_SkyManager_SkyTintBlend
    {
        [HarmonyPriority(Priority.Last)]
        private static void Postfix(SkyManager __instance)
        {
            SkyTintBlend.OnSkyManagerUpdate(__instance);
        }
    }

    /// <summary>
    /// `Game.UpdatePlay` Priority 100 前缀：晚于焦点跟随 (900) 与 FrameRepair.BeforePlans (800)，
    /// 早于 REF `MapRenderService.BeginFrame` (Priority.Last=0)，记录本帧宿主图与相机中心，
    /// 与 REF 冻结的帧宿主/坐标口径一致。
    /// </summary>
    [HarmonyPatch(typeof(Game), nameof(Game.UpdatePlay))]
    internal static class Patch_UpdatePlay_SkyTintBlend
    {
        [HarmonyPriority(100)]
        [HarmonyBefore("RimExodus.Maps")]
        private static void Prefix()
        {
            SkyTintBlend.CaptureFrame();
        }
    }
}
