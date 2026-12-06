using System.IO;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 邻图 section 重建**分帧预算**（2026-12-06，用户要求：首次把镜头移到新区域会卡 ~1s）。
    ///
    /// 【问题】RimExodus 的 `SeamlessTileRenderer.CollectNeighborLayers` 对每个脏 section 调
    /// `Section.TryUpdate(waterDepthView)`，一次重建 terrain / things / lighting / fog 多层网格。
    /// 镜头第一次移到新区域时，几十个 section 在同一两秒内全部重建，实测 `MapComponentDraw` 从
    /// 1.8ms/帧涨到 ~11ms/帧（掉到 ~40fps），随后恢复。
    ///
    /// 【做法】只限制**邻图**（`section.map != Find.CurrentMap`）的 TryUpdate 每帧次数；当前图完全不受影响。
    /// 超出预算的 section 保持 dirty，下一帧继续（RE 每帧都会再来问）。新进视野的 section 会分几帧
    /// 建出来——跳变越大，边缘那几格晚出现几帧（~0.1–0.3s），换取不再有明显卡顿。
    ///
    /// 关闭：设置项 `neighborSectionBudget`（默认开）；`%TEMP%\rex-no-section-budget` 可运行时临时关掉做 A/B。
    ///
    /// 【为什么不是提前预热】单段重建实测 ~6ms，即使每帧只预热 1 段也会让静止帧率掉到 ~50；
    /// 分帧预算把同一批工作摊到用户已经在看新区域的那几帧，代价最小。
    /// </summary>
    [HarmonyPatch(typeof(Section), nameof(Section.TryUpdate))]
    internal static class Patch_SectionRebuildBudget
    {
        private static int frame = -1;
        private static int used;
        private static int devOffFrame = -9999;
        private static bool devOff;

        private static bool Prefix(Section __instance)
        {
            if (!BorderlessSettings.MasterEnabled) return true;
            var settings = BorderlessMod.Settings;
            if (settings == null || !settings.neighborSectionBudget) return true;
            if (__instance == null) return true;
            var map = __instance.map;
            if (map == null) return true;
            if (map == Find.CurrentMap) return true;   // 当前图不限制
            if (DevOff()) return true;

            if (Time.frameCount != frame)
            {
                frame = Time.frameCount;
                used = 0;
            }

            var budget = settings.neighborSectionBudgetPerFrame;
            if (budget <= 0) return true;
            if (used >= budget) return false;
            used++;
            return true;
        }

        private static bool DevOff()
        {
            if (Time.frameCount - devOffFrame <= 30) return devOff;
            devOffFrame = Time.frameCount;
            try
            {
                devOff = File.Exists(Path.Combine(Path.GetTempPath(), "rex-no-section-budget"));
            }
            catch
            {
                devOff = false;
            }
            return devOff;
        }
    }
}
