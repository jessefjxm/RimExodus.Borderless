using HarmonyLib;
using RimExodus;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 接缝扣留（设置项 <see cref="BorderlessSettings.holdPawnAtSeam"/>，默认开）：
    /// **pawn 走到边境线时不再被原版送进远行队**。
    ///
    /// 原版语义：pawn 走出地图 = 进/组远行队（`Pawn.ExitMap(allowedToJoinOrCreateCaravan: true)`）。
    /// 无缝世界里地图边界就是接缝，玩家预期是继续走进邻图；RimExodus 只在对端已加载时接管跨缝，
    /// 对端还没生成时 pawn 就会被原版踢到大地图——用户明确要求"无论如何都不要因为走到边境线变远行队"。
    ///
    /// 本补丁取消这次离场、`StopDead`+`StopAll` 把 pawn 停在原地；对端没生成就顺手把那个
    /// 世界地块排进 RimExodus 的预加载队列（正常有自动邻图时对端通常已就绪）。
    /// 只做"扣住"，**不自动续走**：过缝继续走仍由 RimExodus 的跨缝行走 / 跨图下令接管。
    ///
    /// 只处理接缝地图（挂着 <see cref="SeamlessTileManager"/> 的图）上的玩家阵营 pawn，
    /// 且必须能反查到最近接缝对应的世界地块——非接缝离场（任务传送门等）保持原版行为。
    /// </summary>
    [HarmonyPatch(typeof(Pawn), nameof(Pawn.ExitMap))]
    internal static class Patch_SeamExitHold
    {
        private const int SpotSearchRadius = 6;

        private static bool Prefix(Pawn __instance, bool allowedToJoinOrCreateCaravan)
        {
            if (!allowedToJoinOrCreateCaravan) return true;
            if (!BorderlessSettings.MasterEnabled) return true;
            if (BorderlessMod.Settings?.holdPawnAtSeam != true) return true;

            var pawn = __instance;
            var map = pawn?.Map;
            if (map == null || map.Disposed) return true;
            if (pawn.Faction != Faction.OfPlayer) return true;
            if (map.GetComponent<SeamlessTileManager>() == null) return true;   // 不在无缝网里

            var target = SeamTargetTile(map, pawn.Position);
            if (!target.Valid) return true;

            if (Find.WorldObjects.MapParentAt(target)?.Map == null)
                SeamlessTilePreloader.QueuePreload(map, target.tileId);

            try
            {
                pawn.pather?.StopDead();
                pawn.jobs?.StopAll();
            }
            catch
            {
                // 停不下来也不影响"取消离场"这个主目的。
            }
            Log.Message("[RimExodus.Borderless] seam exit held: " + pawn.LabelShort
                + " wt=" + target.tileId + " (walk-off map blocked; use a cross-map order or the world map).");
            return false;   // 取消原版离场
        }

        /// <summary>用最近的接缝传送点反查"这个位置通向哪个世界地块"（传送点的 targetWorldTile 就是它）。</summary>
        private static PlanetTile SeamTargetTile(Map map, IntVec3 cell)
        {
            var def = DefDatabase<ThingDef>.GetNamedSilentFail("RimExodus_SeamlessEnterSpot");
            if (def == null || map.listerThings == null) return PlanetTile.Invalid;
            var spots = map.listerThings.ThingsOfDef(def);
            if (spots == null) return PlanetTile.Invalid;

            var bestDist = int.MaxValue;
            var bestTile = -1;
            for (var i = 0; i < spots.Count; i++)
            {
                var spot = spots[i];
                if (spot == null || !spot.Spawned) continue;
                var comp = spot.TryGetComp<CompSeamlessTileEnterSpot>();
                if (comp == null || comp.targetWorldTile < 0) continue;
                var dist = (spot.Position - cell).LengthHorizontalSquared;
                if (dist >= bestDist) continue;
                bestDist = dist;
                bestTile = comp.targetWorldTile;
            }
            if (bestTile < 0 || bestDist > SpotSearchRadius * SpotSearchRadius) return PlanetTile.Invalid;
            return new PlanetTile(bestTile, map.Tile.Layer);
        }
    }
}
