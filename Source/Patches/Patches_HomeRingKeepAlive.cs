using System.Collections.Generic;
using HarmonyLib;
using RimExodus;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 家园一圈的地块图不许被"滚动删除"（2026-11-30 用户实测）。
    ///
    /// 背景：RimExodus 的距离源 = `SeamlessMapGovernance.HasPlayerPawn`（图上有没有玩家阵营 pawn）。
    /// 唯一的 pawn 死掉后，源集合空了 ⇒ 所有受管辖地图的距离都变成"无穷远" ⇒ governor 走
    /// `d >= deleteHops` 分支把**家园周围那一圈用来遮住虚空的地块图全部删掉**。玩家还站在家园图上，
    /// 四周立刻变成黑底；而且从 UI 还能切过去，看着就是"地图被误判无效、邻居全卸载"。
    ///
    /// 修复口径（与本包其余部分一致）：**家园特权（`Map.IsPlayerHome`）与当前地图属于"必须留着"的锚点**，
    /// 与它们世界相邻的空白地块图不参与滚动删除（仍可休眠/降频，只是不销毁）。这样 pawn 全灭时
    /// "家园 + 一圈"还在，玩家不会看到凭空出现的黑边；等玩家真的放弃这个基地（不再是家园），
    /// 守卫自然失效，本体照旧清理。
    ///
    /// 只拦 `MapParent_SeamlessTile`（本体自己的空白地块图）；原生家族（据点/营地/战场）的
    /// 删除语义完全交回本体，避免影响"全员离开即删图"的原版行为。
    /// </summary>
    [HarmonyPatch(typeof(SeamlessTileManager), nameof(SeamlessTileManager.RemoveRollingMap))]
    internal static class Patch_RemoveRollingMap_KeepHomeRing
    {
        private static int lastLogTick = -1000;

        private static bool Prefix(MapParent parent)
        {
            if (!BorderlessSettings.MasterEnabled) return true;
            if (BorderlessMod.Settings != null && !BorderlessMod.Settings.keepHomeRingAlive) return true;
            if (!(parent is MapParent_SeamlessTile)) return true;
            var map = parent.Map;
            if (map == null || map.Disposed) return true;
            if (map.IsPlayerHome) return true; // 家园自己由本体保活，不在这里处理

            if (!IsAnchorRing(map)) return true;

            if (Find.TickManager != null && Find.TickManager.TicksGame - lastLogTick > 300)
            {
                lastLogTick = Find.TickManager.TicksGame;
                Log.Message("[RimExodus.Borderless] keep home ring: refused rolling delete of map "
                    + map.uniqueID + " (tile " + map.Tile.tileId + ")");
            }
            return false;
        }

        /// <summary>这张图是否与"家园 / 当前地图"世界相邻（= 家园那一圈）。</summary>
        private static bool IsAnchorRing(Map map)
        {
            try
            {
                var around = new List<PlanetTile>();
                Find.WorldGrid.GetTileNeighbors(map.Tile, around);
                for (var i = 0; i < around.Count; i++)
                {
                    var t = around[i];
                    if (!t.Valid) continue;
                    var other = Find.World.worldObjects.MapParentAt(t)?.Map;
                    if (other == null || other.Disposed || other == map) continue;
                    if (other.IsPlayerHome) return true;
                    if (other == Find.CurrentMap) return true;
                    if (BorderlessAutoNeighborLoader.IsEffectiveMap(other)) return true;
                }
            }
            catch { }
            return false;
        }
    }
}
