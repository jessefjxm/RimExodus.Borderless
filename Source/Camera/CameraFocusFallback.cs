using System.Collections.Generic;
using RimExodus;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 当前地图"没人了"时的一次性焦点回退（2026-11-30 用户实测）。
    ///
    /// 场景：玩家看着一张**不是家园**的图，图上最后一个玩家 pawn 死掉。本包与主 mod 都按
    /// "没有玩家 pawn"处理它（见 <see cref="BorderlessAutoNeighborLoader.IsEffectiveMap"/> 的口径），
    /// 但镜头还停在那里——周围邻图随后会被休眠/清理，玩家看到的就是"整片地图失效、四周变黑"。
    ///
    /// 处理：只在**状态变化的那一刻**动一次（每张图只处理一次，玩家手动切回去不再被拽走），
    /// 把 `CurrentMap` 切到世界图里最近的"有效地图"（有玩家 pawn 或家园），走原版切图路径，
    /// 镜头随原版语义恢复。没有有效地图（全员死光且无家园）时什么也不做。
    /// </summary>
    internal static class CameraFocusFallback
    {
        /// <summary>已经处理过的地图（uniqueID）：仅防重复触发，不做持久化。测试台也用它抑制回退。</summary>
        private static readonly HashSet<int> handled = new HashSet<int>();
        private static readonly List<PlanetTile> tileBuffer = new List<PlanetTile>();

        /// <summary>上一帧的当前地图 / 它当时是否有效：用于识别"有效 → 无效"这一刻。</summary>
        private static int lastMapId = -1;
        private static bool lastEffective;

        /// <summary>读档/新游戏窗口清掉上一局的焦点回退状态（uniqueID 可能复用）。</summary>
        internal static void ResetForLoad()
        {
            lastMapId = -1;
            lastEffective = false;
            handled.Clear();
        }

        internal static void Tick()
        {
            if (!BorderlessSettings.MasterEnabled) return;
            if (BorderlessMod.Settings != null && !BorderlessMod.Settings.focusSwitchCamera) return;
            if (Current.Game == null || Find.World == null) return;
            var current = Find.CurrentMap;
            if (current == null || current.Disposed) return;

            var effectiveNow = BorderlessAutoNeighborLoader.IsEffectiveMap(current);

            // 只处理"当前图从有效变成无效"的那一次（最后一个玩家 pawn 死亡）。
            // 玩家点进一张从来就没有 pawn 的空邻图时，lastEffective 在切图这一帧就是 false，
            // 下一帧不能把焦点抢回有效图——这是焦点规则 2（点击无效图后 2.1 不生效）。
            if (lastMapId != current.uniqueID)
            {
                lastMapId = current.uniqueID;
                lastEffective = effectiveNow;
                return;
            }

            if (effectiveNow)
            {
                lastEffective = true;
                handled.Remove(current.uniqueID); // 又重新有效（pawn 回来了）：允许下次再触发
                return;
            }

            if (!lastEffective) return; // 本来就是空图：玩家点进来观察，不是"人死光了"
            lastEffective = false;
            if (!handled.Add(current.uniqueID)) return; // 这张图已经处理过了

            var target = FindNearestEffective(current);
            if (target == null || target == current) return;

            Log.Message("[RimExodus.Borderless] focus fallback: map " + current.uniqueID
                + " has no player pawn and is not a home; switching to map " + target.uniqueID);
            try { Current.Game.CurrentMap = target; }
            catch (System.Exception ex)
            {
                Log.ErrorOnce("[RimExodus.Borderless] focus fallback switch failed: " + ex, 0x0B0D7A01);
            }
            finally
            {
                // bug226：显式回退切图后清除 host 独立范围/待判定状态（不把跳转范围带回有效图）。
                CameraRange.ClearExternalRange();
            }
        }

        /// <summary>先找当前图的世界邻居（最近），再退化为全区扫描。</summary>
        private static Map FindNearestEffective(Map current)
        {
            try
            {
                tileBuffer.Clear();
                Find.WorldGrid.GetTileNeighbors(current.Tile, tileBuffer);
                for (var i = 0; i < tileBuffer.Count; i++)
                {
                    var t = tileBuffer[i];
                    if (!t.Valid) continue;
                    var m = Find.World.worldObjects.MapParentAt(t)?.Map;
                    if (m != null && !m.Disposed && m != current && BorderlessAutoNeighborLoader.IsEffectiveMap(m))
                        return m;
                }
            }
            catch { }

            Map best = null;
            var bestScore = int.MaxValue;
            var maps = Find.Maps;
            for (var i = 0; i < maps.Count; i++)
            {
                var m = maps[i];
                if (m == null || m.Disposed || m.IsPocketMap || m == current) continue;
                if (!BorderlessAutoNeighborLoader.IsEffectiveMap(m)) continue;
                var score = SeamlessTileGraph.AreNeighbors(current, m) ? 0 : 1;
                if (score >= bestScore) continue;
                bestScore = score;
                best = m;
            }
            return best;
        }
    }
}
