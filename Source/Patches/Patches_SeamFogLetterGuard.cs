using HarmonyLib;
using RimExodus;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 环图生成期间的“发现区域”信件不是玩家探索，而是 RE 的接缝多根 FloodUnfog 触发的技术揭雾：
    /// 每根一次 NotifyAreaRevealed -> 每根一封 ReceiveLetter -> 刷屏（用户 2026-12-07 实机复现）。
    /// 只跳过“无缝图 + IncrementalMapGenerator.IsGenerating”这一种技术揭雾的信件；
    /// 玩家真实探索、正常新增地图的揭雾仍走原版，不做全局抑制。
    /// </summary>
    [HarmonyPatch(typeof(FogGrid), "NotifyAreaRevealed")]
    internal static class Patch_SeamFogLetterGuard
    {
        private static readonly AccessTools.FieldRef<FogGrid, Map> mapRef =
            AccessTools.FieldRefAccess<FogGrid, Map>("map");

        private static bool Prefix(FogGrid __instance)
        {
            try
            {
                Map map = mapRef(__instance);
                if (map == null) return true;
                if (!(map.Parent is MapParent_SeamlessTile)) return true;
                // 环图刚生成时（含 finalizing 阶段，IsGenerating 已为 false）RE 的接缝多根
                // FloodUnfog 会逐根触发 NotifyAreaRevealed。只压“生成窗口”内的技术信件；
                // 玩家之后在邻图正常探索仍保留原版提示。
                int age = Find.TickManager == null ? 0 : Find.TickManager.TicksGame - map.generationTick;
                if (age >= 0 && age < 900) return false;
                return true;
            }
            catch
            {
                return true;
            }
        }
    }
}
