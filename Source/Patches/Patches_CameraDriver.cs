using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 连续摄像头：放宽 `CameraDriver.Update` 里那两个 `Mathf.Clamp(rootPos.x/z, 2, size-2)`。
    ///
    /// 原版每帧把镜头夹在当前地图的 `[2, size-2]` 内。这里换成"可活动范围并集的包围盒"，
    /// 真正的形状判定交给 <see cref="Patch_CameraDriver_Update_UnionGuard"/> 的 Postfix：
    /// 范围是若干矩形的并集（宿主矩形 + 花矩形），落到台阶外就夹到最近的那个矩形里——
    /// 只在边界停住，不回正、不甩镜头，但必须立刻重刷 transform 并作废视野缓存。
    ///
    /// 找不到正好两个 `Mathf.Clamp(float,float,float)`（原版改了实现/被别的 mod transpile 过）时
    /// 只记一条 Warning 并**原样返回**：安全降级 = 原版行为。
    /// </summary>
    [HarmonyPatch(typeof(CameraDriver), nameof(CameraDriver.Update))]
    internal static class Patch_CameraDriver_Update_CrossMapClamp
    {
        private static bool reported;

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var list = new List<CodeInstruction>(instructions);
            var clampFloat = AccessTools.Method(typeof(Mathf), nameof(Mathf.Clamp),
                new[] { typeof(float), typeof(float), typeof(float) });
            var mapX = AccessTools.Method(typeof(Patch_CameraDriver_Update_CrossMapClamp), nameof(ClampX));
            var mapZ = AccessTools.Method(typeof(Patch_CameraDriver_Update_CrossMapClamp), nameof(ClampZ));
            var seen = 0;
            for (var i = 0; i < list.Count && seen < 2; i++)
            {
                var ci = list[i];
                if (ci.opcode != System.Reflection.Emit.OpCodes.Call && ci.opcode != System.Reflection.Emit.OpCodes.Callvirt) continue;
                if (!Equals(ci.operand, clampFloat)) continue;
                list[i] = new CodeInstruction(System.Reflection.Emit.OpCodes.Call, seen == 0 ? mapX : mapZ);
                seen++;
            }
            if (seen != 2 && !reported)
            {
                reported = true;
                Log.Warning("[RimExodus.Borderless] continuous camera: found " + seen
                    + " Mathf.Clamp(float) calls in CameraDriver.Update (expected 2); staying vanilla.");
            }
            return list;
        }

        /// <summary>transpiler：第 1 个 clamp（x 轴）。</summary>
        internal static float ClampX(float value, float min, float max)
        {
            var map = Find.CurrentMap;
            if (map == null || !CameraRange.Enabled || !CameraPan.Ready) return Mathf.Clamp(value, min, max);
            CameraRange.Bounds(map, out var lo, out var hi, out _, out _);
            return Mathf.Clamp(value, lo, hi);
        }

        /// <summary>transpiler：第 2 个 clamp（z 轴）。</summary>
        internal static float ClampZ(float value, float min, float max)
        {
            var map = Find.CurrentMap;
            if (map == null || !CameraRange.Enabled || !CameraPan.Ready) return Mathf.Clamp(value, min, max);
            CameraRange.Bounds(map, out _, out _, out var lo, out var hi);
            return Mathf.Clamp(value, lo, hi);
        }
    }

    /// <summary>
    /// 并集约束（`CameraDriver.Update` 的 Postfix）：包围盒放宽之后，矩形并集有台阶，落到台阶外就退回最近合法矩形。
    /// `ApplyPositionToGameObject` 在原方法末尾已经跑过，只改字段 = 本帧仍按越界位置渲染 ⇒ 必须立刻重刷，
    /// 并作废 `CurrentViewRect` 缓存（否则本帧的邻图渲染仍按旧视野裁剪，看起来是"镜头过去了但那边黑着"）。
    /// </summary>
    [HarmonyPatch(typeof(CameraDriver), nameof(CameraDriver.Update))]
    internal static class Patch_CameraDriver_Update_UnionGuard
    {
        private static int lastProbeFrame = -1000;

        private static void Postfix(CameraDriver __instance)
        {
            if (__instance == null || Find.CurrentMap == null) return;
            // 上一帧若为了"帧内切图"把镜头锁在旧图坐标系，这里（早于同帧邻图合成）恢复。
            FrameRepair.RestoreAlignedCameraIfPending();
            // 关键时序（2026-11-30）：CameraDriver.Update 跑在 UIRootUpdate 开头，**早于**同一帧的
            // MapInterfaceUpdate（邻图合成）。把"即将进入的对端图邻圈"提前唤醒放在这里，
            // 同一帧的合成就带上了这几张即将醒来的图——放在 Game.UpdatePlay 里就已经晚了。
            CameraFocusFallback.Tick();
            VisibleRingGuard.PrewarmApproach();
            CameraTestDriver.MaybeSwitchLoop();
            CameraTestDriver.MaybeCoverageTest();
            if (CameraRange.ProbeEnabled && Time.frameCount - lastProbeFrame > 45 && CameraPan.Ready)
            {
                lastProbeFrame = Time.frameCount;
                var probe = CameraPan.RootPosition(__instance);
                Log.Message("[RimExodus.Borderless] cam probe pos=(" + probe.x.ToString("F1") + "," + probe.z.ToString("F1")
                    + ") enabled=" + CameraRange.Enabled + " valid=" + CameraRange.RangeValid
                    + " rects=" + CameraRange.RectCount + " bbox=" + CameraRange.BboxString()
                    + " " + CameraRange.FrameString()
                    + " " + CameraCoverageGuard.ProbeString()
                    + " map=" + Find.CurrentMap.uniqueID + " size=" + Find.CurrentMap.Size.x);
            }
            if (!CameraRange.Enabled || !CameraPan.Ready) return;

            var pos = CameraPan.RootPosition(__instance);
            if (CameraRange.TryClampIntoUnion(pos, out var clamped)
                && (clamped - pos).sqrMagnitude >= 0.0001f)
            {
                CameraPan.SetRootPosition(__instance, clamped);
                CameraPan.ApplyToTransform(__instance);
                CameraPan.InvalidateViewRect();
            }
            // 视野四角是否仍在"已渲染地图"里；露出去就先挪镜头、再缩视野（2026-11-30 用户要求）。
            CameraCoverageGuard.Tick(__instance);
        }
    }
}
