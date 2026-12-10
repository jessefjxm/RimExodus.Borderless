using System;
using System.Reflection;
using HarmonyLib;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// native 下的“能力探测型”owner 兼容（2026-12-09）。
    ///
    /// 装机 RE 1.1.9 没有 `SeamlessCameraFocusFollow` / `SeamlessCameraRange`（这两个只存在于本地
    /// feature 分支源码）；所以这里的补丁在装机版上**什么都不做**，只打一条“未发现”日志。
    /// 若将来把带这两个类型的 RE 构建装进游戏，native 下会自动让出：
    /// - 焦点：跳过 RE 的 `SeamlessCameraFocusFollow.Tick`，Borderless `CameraFocusFollow` 是唯一 owner；
    /// - 范围：关闭 RE `SeamlessCameraRange.Enabled`（它的 Postfix 直接早退），并把 RE transpiler 的
    ///   ClampX/ClampZ 前缀改接到 Borderless `CameraRange`，避免两个范围 owner 叠加。
    /// 不改 RimExodus 源码，也不要求这些类型存在。
    /// </summary>
    internal static class NativeOwnerCompat
    {
        internal static void Install(Harmony harmony)
        {
            if (harmony == null) return;
            try
            {
                var focusType = AccessTools.TypeByName("RimExodus.SeamlessCameraFocusFollow");
                var focusTick = focusType != null ? AccessTools.Method(focusType, "Tick") : null;
                if (focusTick != null)
                {
                    harmony.Patch(focusTick, prefix: new HarmonyMethod(
                        typeof(NativeOwnerCompat), nameof(SkipFocusFollow)));
                    Log.Message("[RimExodus.Borderless] native owner compat: RE focus tick gated (Borderless owns focus).");
                }
                else
                {
                    Log.Message("[RimExodus.Borderless] native owner compat: no RE SeamlessCameraFocusFollow (upstream build).");
                }

                var rangeType = AccessTools.TypeByName("RimExodus.SeamlessCameraRange");
                if (rangeType != null)
                {
                    var getter = AccessTools.PropertyGetter(rangeType, "Enabled")
                                 ?? rangeType.GetProperty("Enabled",
                                     BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.GetGetMethod(true);
                    if (getter != null)
                    {
                        harmony.Patch(getter, postfix: new HarmonyMethod(
                            typeof(NativeOwnerCompat), nameof(DisableRangeInNative)));
                        Log.Message("[RimExodus.Borderless] native owner compat: RE camera range gated (Borderless owns range).");
                    }
                    else
                    {
                        Log.Warning("[RimExodus.Borderless] native owner compat: RE range found but Enabled getter missing.");
                    }
                }
                else
                {
                    Log.Message("[RimExodus.Borderless] native owner compat: no RE SeamlessCameraRange (upstream build).");
                }

                var clampType = AccessTools.TypeByName("RimExodus.Patch_CameraDriver_Update_ContinuousClamp");
                if (clampType != null)
                {
                    var clampX = AccessTools.Method(clampType, "ClampX");
                    var clampZ = AccessTools.Method(clampType, "ClampZ");
                    if (clampX != null)
                        harmony.Patch(clampX, prefix: new HarmonyMethod(
                            typeof(NativeOwnerCompat), nameof(ReClampXPrefix)));
                    if (clampZ != null)
                        harmony.Patch(clampZ, prefix: new HarmonyMethod(
                            typeof(NativeOwnerCompat), nameof(ReClampZPrefix)));
                    if (clampX != null || clampZ != null)
                        Log.Message("[RimExodus.Borderless] native owner compat: RE camera clamp redirected to Borderless range in native.");
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[RimExodus.Borderless] native owner compat install failed: " + ex.Message);
            }
        }

        private static bool SkipFocusFollow() => !RenderBackend.Native;

        private static void DisableRangeInNative(ref bool __result)
        {
            if (RenderBackend.Native) __result = false;
        }

        private static bool ReClampXPrefix(float value, float min, float max, ref float __result)
        {
            if (!RenderBackend.Native) return true;
            __result = Patch_CameraDriver_Update_CrossMapClamp.ClampX(value, min, max);
            return false;
        }

        private static bool ReClampZPrefix(float value, float min, float max, ref float __result)
        {
            if (!RenderBackend.Native) return true;
            __result = Patch_CameraDriver_Update_CrossMapClamp.ClampZ(value, min, max);
            return false;
        }
    }
}
