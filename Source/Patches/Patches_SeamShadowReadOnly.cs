using System;
using System.Collections.Generic;
using HarmonyLib;
using RimExodus;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace RimExodusBorderless
{
    /// <summary>
    /// 接缝**影子实体只读**（2026-12-08，阶段 C 收尾）。
    ///
    /// 【问题】接缝带（本图多边形之外、但对侧多边形之内）里的实体只有视觉效果：那格真正的主人是
    /// 覆盖它的那张图。为了"两侧看到同一批东西"，`SeamBandFilthMirror` / `SeamLiveMirror` 会把它们
    /// 复制到对侧 —— 于是同一件物品在两图上各有一份，两边都能搬 = 刷资源。
    ///
    /// 【判据】不需要登记表、也不加任何可见标记（红叉会破坏"两侧一致"的外观）：
    /// **实体在自己地图的多边形之外 ⇒ 它是影子**。这条判据是纯几何的、可重算的、不依赖存档，
    /// 而且正对"多边形外的格本图只是替对侧画"这个事实。
    ///
    /// 【做法】只在**动手路径**上拦：影子不可被自动搬运/强制搬运。看得见、摸得到（能被选中查看），
    /// 但搬不走；真正能搬的是多边形内那份（也就是主人图上的那一份）。
    ///
    /// 【范围】只拦搬运。建造/拆除/攻击暂不拦（建筑目前不参与镜像，见 `IsMirroredThing`）。
    ///
    /// 门控：总开关 + `vertexPatch` + `seamShadowReadOnly`（默认开）。
    /// </summary>
    internal static class SeamShadowReadOnly
    {
        private const string VoidDefName = "RimExodus_Void";
        private static TerrainDef voidDef;

        private static readonly Dictionary<int, List<Vector2>> polygons = new Dictionary<int, List<Vector2>>();
        private static readonly Dictionary<int, bool> polygonFailed = new Dictionary<int, bool>();
        /// <summary>被拦下的搬运判定次数（dev 探针用，验证补丁真的生效）。</summary>
        internal static int blockedCount;

        internal static void Install(Harmony harmony)
        {
            try
            {
                var target = AccessTools.Method(typeof(HaulAIUtility), nameof(HaulAIUtility.PawnCanAutomaticallyHaul),
                    new[] { typeof(Pawn), typeof(Thing), typeof(bool) });
                if (target == null)
                {
                    Log.Warning("[RimExodus.Borderless] seam shadow read-only not installed: PawnCanAutomaticallyHaul not found");
                    return;
                }
                harmony.Patch(target, prefix: new HarmonyMethod(
                    AccessTools.Method(typeof(SeamShadowReadOnly), nameof(PawnCanAutomaticallyHaulPrefix))));
                Log.Message("[RimExodus.Borderless] seam shadow read-only bound (things outside their own polygon can't be hauled).");
            }
            catch (Exception ex)
            {
                Log.Warning("[RimExodus.Borderless] seam shadow read-only bind failed: " + ex.Message);
            }
        }

        private static bool Active
        {
            get
            {
                if (!BorderlessSettings.MasterEnabled) return false;
                var settings = BorderlessMod.Settings;
                if (settings != null && !settings.vertexPatch) return false;
                if (settings != null && !settings.seamShadowReadOnly) return false;
                return true;
            }
        }

        /// <summary>实体是否落在自己地图的多边形之外（= 接缝带里的影子）。</summary>
        internal static bool IsShadow(Thing thing)
        {
            if (thing == null || thing.Destroyed || !thing.Spawned) return false;
            var map = thing.MapHeld;
            if (map == null || map.Disposed || map.IsPocketMap) return false;
            var cell = thing.PositionHeld;
            if (!cell.InBounds(map)) return false;
            var poly = PolygonFor(map);
            if (poly == null || poly.Count < 3) return false;
            bool outsideOwn;
            try
            {
                outsideOwn = !SeamlessPolygonGeometry.ContainsPoint(poly, map.Size.x, cell);
            }
            catch
            {
                return false;
            }
            if (!outsideOwn) return false;
            // 2026-12-08 修正（one-copy 之后）：**多边形外只是必要条件，不是充分条件**。
            // one-copy 下接缝带里那件物品往往是世界上唯一的一份，把它判成"影子"会让小人搬不动
            // （DevHaulTest 用 DeSpawn 模拟搬走，没走原版搬运判定，之前没抓到这个冲突）。
            // 真正的影子 = 多边形外 **且** 对侧同一世界格上确实还有一份同样的东西（旧档双份形态）。
            return HasCounterpartOnOtherMap(thing, map, cell);
        }

        /// <summary>对侧（覆盖同一世界格的其它图）是否有同 def/同材料的对应实体。</summary>
        private static bool HasCounterpartOnOtherMap(Thing thing, Map map, IntVec3 cell)
        {
            try
            {
                var maps = Find.Maps;
                for (var i = 0; i < maps.Count; i++)
                {
                    var other = maps[i];
                    if (other == null || other.Disposed || other == map || other.IsPocketMap) continue;
                    if (!other.Tile.Valid || !map.Tile.Valid) continue;
                    if (other.Size.x != map.Size.x) continue;
                    if (!VertexPatch.TryComputeOffset(map.Tile, map.Size.x, other.Tile, other.Size.x, out var offset))
                        continue;
                    var local = new IntVec3(cell.x - offset.x, 0, cell.z - offset.z);
                    if (!local.InBounds(other)) continue;
                    var list = other.thingGrid?.ThingsListAt(local);
                    if (list == null) continue;
                    for (var k = 0; k < list.Count; k++)
                    {
                        var o = list[k];
                        if (o == null || o.Destroyed || o.def != thing.def) continue;
                        if (thing.def.MadeFromStuff && o.Stuff != thing.Stuff) continue;
                        return true;
                    }
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>dev 探针用：该格是否在本图多边形内。</summary>
        internal static int InsideOwnPolygon(Map map, IntVec3 cell)
        {
            var poly = PolygonFor(map);
            if (poly == null) return -1;
            try { return SeamlessPolygonGeometry.ContainsPoint(poly, map.Size.x, cell) ? 1 : 0; }
            catch { return -1; }
        }

        private static List<Vector2> PolygonFor(Map map)
        {
            if (polygons.TryGetValue(map.uniqueID, out var cached)) return cached;
            if (polygonFailed.ContainsKey(map.uniqueID)) return null;
            List<Vector2> poly = null;
            try
            {
                if (map.Tile.Valid)
                    poly = SeamlessPolygonGeometry.BuildPolygonVertices(map.Tile.tileId, map.Size.x);
            }
            catch
            {
                poly = null;
            }
            if (poly == null || poly.Count < 3)
            {
                polygonFailed[map.uniqueID] = true;
                return null;
            }
            polygons[map.uniqueID] = poly;
            return poly;
        }

        private static bool PawnCanAutomaticallyHaulPrefix(Thing t, ref bool __result)
        {
            try
            {
                if (!Active) return true;
                if (t == null || t.def == null || t.def.category != ThingCategory.Item) return true;
                if (voidDef == null) voidDef = DefDatabase<TerrainDef>.GetNamedSilentFail(VoidDefName);
                if (!IsShadow(t)) return true;
                __result = false;
                blockedCount++;
                return false;
            }
            catch
            {
                return true;
            }
        }

        /// <summary>dev 探针共用：在 pawn 附近找一格"自己多边形外 + 非 void + 可站立 + CanReach"的带格。</summary>
        internal static bool TryFindReachableBandCell(Map map, Pawn pawn, out IntVec3 found)
        {
            found = IntVec3.Invalid;
            try
            {
                var poly = PolygonFor(map);
                if (poly == null || pawn == null) return false;
                if (voidDef == null) voidDef = DefDatabase<TerrainDef>.GetNamedSilentFail(VoidDefName);
                var origin = pawn.PositionHeld;
                for (var r = 2; r <= 130 && !found.IsValid; r++)
                {
                    for (var dx = -r; dx <= r && !found.IsValid; dx++)
                    for (var dz = -r; dz <= r && !found.IsValid; dz++)
                    {
                        if (dx != -r && dx != r && dz != -r && dz != r) continue;
                        var c = new IntVec3(origin.x + dx, 0, origin.z + dz);
                        if (!c.InBounds(map)) continue;
                        var terr = map.terrainGrid.TerrainAt(c);
                        if (terr == null || (voidDef != null && terr == voidDef)) continue;
                        if (!c.Walkable(map)) continue;
                        if (SeamlessPolygonGeometry.ContainsPoint(poly, map.Size.x, c)) continue;
                        if (!pawn.CanReach(c, PathEndMode.OnCell, Danger.Deadly)) continue;
                        found = c;
                    }
                }
                return found.IsValid;
            }
            catch { return false; }
        }

        /// <summary>
        /// dev 探针：在**可达的接缝带格**（自己多边形外）上放一件**唯一**物品，
        /// 然后用原版判定问"小人能不能自动搬走它"。这是 one-copy 的关键断言：
        /// 接缝带里的唯一一份必须可搬。
        ///
        /// 输出：`bandCell=x,z walkable=1 isShadow=0 canAuto=1 canJob=1 blockedByUs=0`
        /// </summary>
        internal static string VerifyWithPawn(Map map)
        {
            try
            {
                var poly = PolygonFor(map);
                if (poly == null) return "noPolygon";
                Pawn pawn = null;
                var allPawns = map.mapPawns?.AllPawnsSpawned;
                if (allPawns != null && allPawns.Count > 0) pawn = allPawns[0];
                if (pawn == null) return "noPawn";
                if (voidDef == null) voidDef = DefDatabase<TerrainDef>.GetNamedSilentFail(VoidDefName);

                var bandCell = IntVec3.Invalid;
                TryFindReachableBandCell(map, pawn, out bandCell);
                if (!bandCell.IsValid) return "noReachableBandCell";

                var def = ThingDefOf.Silver;
                Thing thing = null;
                var list = map.thingGrid.ThingsListAt(bandCell);
                if (list != null)
                {
                    for (var i = 0; i < list.Count; i++)
                    {
                        var t = list[i];
                        if (t != null && !t.Destroyed && t.def == def) { thing = t; break; }
                    }
                }
                if (thing == null)
                {
                    thing = ThingMaker.MakeThing(def);
                    thing.stackCount = 20;
                    GenSpawn.Spawn(thing, bandCell, map);
                }

                var before = blockedCount;
                var shadow = IsShadow(thing);
                var canAuto = HaulAIUtility.PawnCanAutomaticallyHaul(pawn, thing, false);
                var canJob = false;
                try { canJob = HaulAIUtility.HaulToStorageJob(pawn, thing, false) != null; } catch { }
                // 收尾：把探针放的那堆删掉，别污染地图
                try { if (thing.Spawned) thing.DeSpawn(); } catch { }

                return "bandCell=" + bandCell.x + "," + bandCell.z
                       + " walkable=1 isShadow=" + (shadow ? 1 : 0)
                       + " canAuto=" + (canAuto ? 1 : 0)
                       + " canJob=" + (canJob ? 1 : 0)
                       + " blockedByUs=" + (blockedCount - before);
            }
            catch (System.Exception ex)
            {
                return "failed:" + ex.GetType().Name;
            }
        }

        /// <summary>dev 探针：某张图上"多边形外的物品"数量（影子物品数）。</summary>
        internal static int CountShadowItems(Map map)
        {
            try
            {
                var poly = PolygonFor(map);
                if (poly == null) return 0;
                var all = map.listerThings.AllThings;
                if (all == null) return 0;
                var n = 0;
                for (var i = 0; i < all.Count; i++)
                {
                    var t = all[i];
                    if (t == null || t.Destroyed || !t.Spawned) continue;
                    if (t.def == null || t.def.category != ThingCategory.Item) continue;
                    var c = t.PositionHeld;
                    if (!c.InBounds(map)) continue;
                    if (!SeamlessPolygonGeometry.ContainsPoint(poly, map.Size.x, c)) n++;
                }
                return n;
            }
            catch
            {
                return -1;
            }
        }
    }
}
