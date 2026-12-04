using System;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace RimExodusBorderless
{
    /// <summary>
    /// 跨图近战兜底守卫（2026-11-30，默认开，设置项 <see cref="BorderlessSettings.blockCrossMapMeleeFallback"/>）。
    ///
    /// 【为什么】RimExodus 的跨图近战补丁（<c>Patch_JobGiver_AIFightEnemy_TryGiveJob_CrossMap</c>）在
    /// "跨图近战目标"上先尝试桥接 Goto；当 <c>SeamlessCrossMapOrders.CanBridgeTo</c> 为 false 时它
    /// <c>return true</c> 把目标交回原版。原版 <c>JobGiver_AIFightEnemy.TryGiveJob</c> 随后仍会为这个
    /// 跨图 enemyTarget 生成 <c>AttackMelee</c>：<c>JobDriver_AttackMelee</c> 不能跨图寻路/预约，job 当
    /// tick 立即失败 → JobTracker 同 tick 重新选 job，递归到 10 次触发原版
    /// "started 10 jobs in one tick"（2026-11-30 用户局 Spelopede 在 map 5 打 map 0 的 BigVee，183 条）。
    ///
    /// 【最小修复】只丢弃 <c>__result.def == JobDefOf.AttackMelee</c> 且 targetA 的 Thing 在另一张图的
    /// job，并且只对非玩家单位生效：
    /// - RimExodus 自己的桥接 Goto（def = Goto）放行——那是它本来的跨图推进路径；
    /// - 远程跨图 Wait_Combat（无跨图 target）放行——RimExodus 的跨图射击链能工作，不要破坏；
    /// - 玩家单位的跨图命令原样保留；
    /// - 异常/目标方法找不到时只 Warning，不崩；Postfix 内部全 try/catch。
    ///
    /// 工坊 RimExodus 1.1.8 与本地源码可能有细微差异，但守卫挂的是游戏本体
    /// <c>RimWorld.JobGiver_AIFightEnemy.TryGiveJob(Pawn)</c>，不依赖 RimExodus 具体版本；RimExodus 的
    /// Prefix/Postfix 先/后执行都不影响"最终结果是不是跨图 AttackMelee"这一判据。
    /// </summary>
    internal static class Patch_CrossMapMeleeGuard
    {
        private static int lastLogTick = -99999;
        private static int dropped;

        internal static void Install(Harmony harmony)
        {
            try
            {
                var target = AccessTools.Method(typeof(JobGiver_AIFightEnemy), "TryGiveJob", new[] { typeof(Pawn) });
                var postfix = AccessTools.Method(typeof(Patch_CrossMapMeleeGuard), nameof(Postfix));
                if (target == null || postfix == null)
                {
                    Log.Warning("[RimExodus.Borderless] cross-map melee guard target not found; guard disabled.");
                    return;
                }
                // Priority.Last（Harmony 3 → 0，最后执行）：等 RimExodus 自己的 Prefix/Postfix 都跑完，
                // 再看最终 job 是不是"跨图 AttackMelee 兜底"。
                harmony.Patch(target, postfix: new HarmonyMethod(postfix, Priority.Last));
                Log.Message("[RimExodus.Borderless] cross-map melee guard bound: "
                    + target.DeclaringType?.FullName + ".TryGiveJob");
            }
            catch (Exception ex)
            {
                Log.Warning("[RimExodus.Borderless] cross-map melee guard install failed: " + ex.Message);
            }
        }

        /// <summary>Priority.Last 的 Postfix；只看最终 job，不改变 RimExodus 的桥接/远程路径。</summary>
        public static void Postfix(Pawn pawn, ref Job __result)
        {
            try
            {
                if (__result == null || pawn == null) return;
                if (!BorderlessSettings.MasterEnabled) return;
                if (BorderlessMod.Settings != null && !BorderlessMod.Settings.blockCrossMapMeleeFallback) return;
                if (pawn.Map == null) return;

                // 玩家/玩家阵营（含殖民者、殖民地动物/机械体）的跨图行为原样保留。
                var faction = pawn.Faction;
                if (faction != null && faction.IsPlayer) return;

                // 只处理原版近战兜底。RimExodus 的桥接 Goto（Goto）、远程 Wait_Combat 都不动。
                if (__result.def != JobDefOf.AttackMelee) return;

                var target = __result.targetA;
                if (!target.HasThing) return;
                var thing = target.Thing;
                if (thing == null || thing.Map == null || thing.Map == pawn.Map) return;

                __result = null;
                dropped++;
                var now = Find.TickManager != null ? Find.TickManager.TicksGame : 0;
                if (now - lastLogTick >= 300)
                {
                    lastLogTick = now;
                    Log.Message("[RimExodus.Borderless] cross-map melee job dropped: " + pawn.LabelShort
                        + " (map " + pawn.Map.uniqueID + ") -> " + thing.LabelShort
                        + " (map " + thing.Map.uniqueID + "), total=" + dropped);
                }
            }
            catch (Exception ex)
            {
                // 守卫绝不能把游戏搞崩：任何异常吞掉，只留一次 ErrorOnce。
                Log.ErrorOnce("[RimExodus.Borderless] cross-map melee guard failed: " + ex, 0x0B0D6D01);
            }
        }
    }
}
