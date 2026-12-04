using System;
using HarmonyLib;
using RimExodus;
using RimWorld;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 无缝图特殊树生成守卫（2026-11-30，默认开，设置项 <see cref="BorderlessSettings.skipSpecialTreesOnSeamlessMaps"/>）。
    ///
    /// 【为什么】RimExodus 的增量生成器（<c>IncrementalMapGenerator</c>）每开始生成一张无缝图，都会显式把
    /// 进程级静态 <c>Verse.MapGenerator.PlayerStartSpot</c> 置为 <c>IntVec3.Invalid</c>（防止上一张图的坐标残留）。
    /// 随后原版 <c>GenStep_SpecialTrees.Generate</c> 仍会跑，并在 <c>CanSpawnAt</c> 里经
    /// <c>Reachability.CanReachFactionBase</c> 读 <c>MapGenerator.PlayerStartSpot</c>；getter 发现 Invalid 就
    /// 每候选格打一条 <c>Accessing player start spot before setting it.</c>（2026-11-30 新殖民地 1210 条，
    /// 栈：GenStep_SpecialTrees.Generate ← RimExodus.IncrementalMapGenerator.RunOneGenStep）。
    ///
    /// 【最小修复】只对"无缝图 + 起始点未设置"的生成跳过这个 genStep：
    /// - 1.7：<c>map.Parent is MapParent_SeamlessTile</c> 且 <c>!MapGenerator.PlayerStartSpotValid</c> 才跳过；
    ///   起始点有效时不拦（此时原版不会报错，特殊树照常长）。
    /// - 1.6：保留 seamless-parent 跳过（1.6 的 PlayerStartSpotValid API 存在与否不作为依赖；玩家起始图
    ///   不是无缝图，不受影响）。
    /// - 玩家起始图（非 seamless / 起始点有效）必须正常生成特殊树。
    /// - 设置可关；Prefix 全 try/catch；目标方法找不到只 Warning 降级。
    /// </summary>
    internal static class Patch_SpecialTreesSeamlessGuard
    {
        private static int lastLogTick = -99999;
        private static int skipped;

        internal static void Install(Harmony harmony)
        {
            try
            {
                var target = AccessTools.Method(typeof(GenStep_SpecialTrees), "Generate",
                    new[] { typeof(Map), typeof(GenStepParams) });
                var prefix = AccessTools.Method(typeof(Patch_SpecialTreesSeamlessGuard), nameof(Prefix));
                if (target == null || prefix == null)
                {
                    Log.Warning("[RimExodus.Borderless] special-trees guard target not found; guard disabled.");
                    return;
                }
                harmony.Patch(target, prefix: new HarmonyMethod(prefix));
                Log.Message("[RimExodus.Borderless] special-trees seamless guard bound: "
                    + target.DeclaringType?.FullName + ".Generate");
            }
            catch (Exception ex)
            {
                Log.Warning("[RimExodus.Borderless] special-trees guard install failed: " + ex.Message);
            }
        }

        /// <summary>返回 false = 跳过原版 GenStep_SpecialTrees.Generate。</summary>
        public static bool Prefix(Map map, GenStepParams parms)
        {
            try
            {
                if (map == null) return true;
                if (!BorderlessSettings.MasterEnabled) return true;
                if (BorderlessMod.Settings != null && !BorderlessMod.Settings.skipSpecialTreesOnSeamlessMaps) return true;
                if (!(map.Parent is MapParent_SeamlessTile)) return true;

#if RIMWORLD_1_7
                // 只有起始点未设置时才会报错；起始点有效时让原版正常跑。
                if (MapGenerator.PlayerStartSpotValid) return true;
#else
                // 1.6：保守地按 seamless-parent 跳过；玩家起始图不是无缝图，不受影响。
#endif

                skipped++;
                var now = Find.TickManager != null ? Find.TickManager.TicksGame : 0;
                if (now - lastLogTick >= 300)
                {
                    lastLogTick = now;
                    Log.Message("[RimExodus.Borderless] special trees skipped on seamless map " + map.uniqueID
                        + " (player start spot invalid during incremental generation), total=" + skipped);
                }
                return false;
            }
            catch (Exception ex)
            {
                // 守卫绝不能把生成搞崩：任何异常吞掉并放行原版，只留一次 ErrorOnce。
                Log.ErrorOnce("[RimExodus.Borderless] special-trees guard failed: " + ex, 0x0B0D6E01);
                return true;
            }
        }
    }
}
