using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 连续摄像头：放宽 `CameraDriver.Update` 里两个 `Mathf.Clamp(rootPos.x/z, 2, size-2)`。
    ///
    /// 原版每帧把镜头夹在当前地图的 `[2, size-2]` 内。这里换成"有效地图方框并集"的包围盒，
    /// 真正的形状判定交给 Postfix（落到矩形并集外就夹回最近的矩形）——只在边界停住，不回正、不甩镜头。
    ///
    /// transpiler 的纪律：只**原地**修改 `CodeInstruction` 的 opcode/operand，不替换对象（会丢 labels）；
    /// 只认"正好两个 `Mathf.Clamp(float,float,float)`"这一种原版形状，数量不对就只记一条 Warning
    /// 并原样返回——安全降级 = 原版行为。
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
            var clampX = AccessTools.Method(typeof(Patch_CameraDriver_Update_CrossMapClamp), nameof(ClampX));
            var clampZ = AccessTools.Method(typeof(Patch_CameraDriver_Update_CrossMapClamp), nameof(ClampZ));
            var seen = 0;
            for (var i = 0; i < list.Count && seen < 2; i++)
            {
                var instruction = list[i];
                if (instruction.opcode != OpCodes.Call && instruction.opcode != OpCodes.Callvirt) continue;
                if (!Equals(instruction.operand, clampFloat)) continue;
                // 原地改（不 new CodeInstruction）：保留原有 labels/blocks。
                instruction.opcode = OpCodes.Call;
                instruction.operand = seen == 0 ? clampX : clampZ;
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
            if (!LoadWindowGuard.StablePlaying)
            {
                // 游戏内同步长事件排队的瞬间仍保持连续镜头（用上一稳定帧缓存，不碰 Map）；
                // 读档/生成阶段缓存已复位且 ProgramState != Playing，回到原版方框。
                if (LoadWindowGuard.PlayingLoaded
                    && CameraRange.TryGetCachedBounds(out var cx0, out var cx1, out _, out _))
                    return Mathf.Clamp(value, cx0, cx1);
                return Mathf.Clamp(value, min, max);
            }
            var map = Find.CurrentMap;
            if (map == null || !CameraRange.Enabled || !CameraPan.Ready) return Mathf.Clamp(value, min, max);
            CameraRange.Bounds(map, out var lo, out var hi, out _, out _);
            return Mathf.Clamp(value, lo, hi);
        }

        /// <summary>transpiler：第 2 个 clamp（z 轴）。</summary>
        internal static float ClampZ(float value, float min, float max)
        {
            if (!LoadWindowGuard.StablePlaying)
            {
                if (LoadWindowGuard.PlayingLoaded
                    && CameraRange.TryGetCachedBounds(out _, out _, out var cz0, out var cz1))
                    return Mathf.Clamp(value, cz0, cz1);
                return Mathf.Clamp(value, min, max);
            }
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
    ///
    /// 2026-12-04：**不再调用视野覆盖守卫**。用户实机明确要求任何情况下都不强制缩放
    /// （RE 分支 2026-12-04 11:32–11:35 的 rootSize 60 → 55.1 → 44.5 就是它造成的）；
    /// 镜头只由玩家输入 + 有效地图并集决定。视野里的接缝空洞由接缝垫底/邻圈唤醒处理。
    /// </summary>
    [HarmonyPatch(typeof(CameraDriver), nameof(CameraDriver.Update))]
    internal static class Patch_CameraDriver_Update_UnionGuard
    {
        private static int lastProbeFrame = -1000;

        private static void Postfix(CameraDriver __instance)
        {
            if (__instance == null) return;
            // 异步读档期间 Unity 仍每帧调用 CameraDriver.Update（主线程），而读档线程正在
            // Map.FinalizeLoading 写 MapPawns；本 Postfix 的焦点/邻圈/Prewarm/范围逻辑都会碰
            // Map/MapPawns，必须先过统一门禁。读档/新游戏阶段只复位节流/旧图缓存。
            if (!LoadWindowGuard.StablePlaying)
            {
                LoadWindowGuard.NoteUnstableFrame();
                return;
            }
            if (!BorderlessSettings.MasterEnabled) return;

            // 当前地图"没人了"时的一次性焦点回退（自身有 focusSwitchCamera 门控）。
            CameraFocusFallback.Tick();
            // 休眠邻圈：进图时已唤醒一次，这里每秒补一次（镜头移动/守卫之后又被睡下的情况）。
            VisibleRingGuard.EnsureRingAwakePeriodic();
            // 靠近接缝时提前解冻对端，避免"到空图才闪、回有 pawn 的图不闪"的不对称。
            VisibleRingGuard.PrewarmApproach();

            if (!CameraRange.Enabled || !CameraPan.Ready) return;

            var pos = CameraPan.RootPosition(__instance);
            if (CameraRange.TryClampIntoUnion(pos, out var clamped)
                && (clamped - pos).sqrMagnitude >= 0.0001f)
            {
                CameraPan.SetRootPosition(__instance, clamped);
                CameraPan.ApplyToTransform(__instance);
                CameraPan.InvalidateViewRect();
            }

            if (CameraRange.ProbeEnabled && Time.frameCount - lastProbeFrame > 45)
            {
                lastProbeFrame = Time.frameCount;
                var probe = CameraPan.RootPosition(__instance);
                Log.Message("[RimExodus.Borderless] cam probe pos=(" + probe.x.ToString("F1") + "," + probe.z.ToString("F1")
                    + ") enabled=" + CameraRange.Enabled + " valid=" + CameraRange.RangeValid
                    + " rects=" + CameraRange.RectCount + " bbox=" + CameraRange.BboxString()
                    + " " + CameraRange.FrameString()
                    + " map=" + Find.CurrentMap.uniqueID + " size=" + Find.CurrentMap.Size.x);
            }
        }
    }
}
