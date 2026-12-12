using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 2026-12-12：**邻图也执行了 RE 的接缝垫底（seam bake）**，把邻图自己的 void 环烤成真实地形，
    /// 这些 quad 会随邻图一起被画出来 ⇒ 外观是“六边形外本应遮住的卷积带地板”（用户圈的那块矩形/斜带）。
    ///
    /// 依据：
    /// - RE `Patch_SectionLayerTerrain_BakeSeamGap.Prefix` 对**任何** map 都跑（只判 `SeamlessTileGraph` 有无邻图）；
    /// - 1.7 的邻图绘制走 `SeamlessTileRenderer`（`neighborView = hostViewRect - offset` 再 `ClipInsideMap`，
    ///   只裁到**方形**，不裁六边形），所以邻图 void 环里的垫底 quad 会真的出现在画面上；
    /// - 该补丁是 `Regenerate` 前后临时写地形、事后还原，但**网格已经生成**，还原不会删掉那些 quad。
    ///
    /// 修法（Borderless 侧、不改 RE 源码）：给 RE 那个 `Prefix` 再挂一层前缀：**非当前图直接跳过**，
    /// 并把它的 `out` 状态置 null，让它的 Postfix 什么都不做。
    /// 开关：`%TEMP%\rex-no-neighbour-bake` 存在时不绑定（A/B 用）。
    /// </summary>
    internal static class Patches_NeighbourSeamBakeGuard
    {
        internal const string OffSwitch = "rex-no-neighbour-bake";
        private static bool announcedSkip;
        private static readonly AccessTools.FieldRef<MapDrawLayer, Map> mapRef =
            AccessTools.FieldRefAccess<MapDrawLayer, Map>("map");

        internal static void Install(Harmony harmony)
        {
            try
            {
                if (System.IO.File.Exists(System.IO.Path.Combine(System.IO.Path.GetTempPath(), OffSwitch)))
                {
                    Log.Warning("[RimExodus.Borderless] neighbour seam-bake guard DISABLED by " + OffSwitch);
                    return;
                }
                var target = AccessTools.Method(typeof(Patch_SeamGapBake), "Prefix");
                if (target == null)
                {
                    Log.Warning("[RimExodus.Borderless] neighbour seam-bake guard: Borderless bake Prefix not found.");
                    return;
                }
                harmony.Patch(target, prefix: new HarmonyMethod(
                    AccessTools.Method(typeof(Patches_NeighbourSeamBakeGuard), nameof(Prefix))));
                Log.Message("[RimExodus.Borderless] neighbour seam-bake guard bound (bake only on the current map).");
            }
            catch (Exception error)
            {
                Log.Warning("[RimExodus.Borderless] neighbour seam-bake guard install failed: " + error.Message);
            }
        }

        private static bool Prefix(SectionLayer_Terrain __0, object[] __args)
        {
            try
            {
                if (!BorderlessSettings.MasterEnabled) return true;
                if (__0 == null) return true;
                var map = mapRef(__0);
                if (map == null || map.Disposed) return true;
                var host = Find.CurrentMap;
                if (host == null || host.Disposed) return true;
                if (map == host) return true;              // 当前图照常垫底
                if (__args != null && __args.Length > 1) __args[1] = null;   // out 状态置空
                if (!announcedSkip)
                {
                    announcedSkip = true;
                    Log.Message("[RimExodus.Borderless] neighbour seam-bake skip active: map=" + map.uniqueID + " host=" + host.uniqueID);
                }
                return false;                              // 邻图跳过垫底
            }
            catch
            {
                return true;
            }
        }
    }
}
