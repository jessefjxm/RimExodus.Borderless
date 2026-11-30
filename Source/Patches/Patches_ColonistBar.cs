using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 顶部殖民者栏（"地图栏"）隐藏无人图（2026-11-29 用户需求）。
    ///
    /// 原版 <c>ColonistBar.CheckRecacheEntries</c> 遍历 <c>Find.Maps</c> **每图一组**——即使组里
    /// 没有玩家单位也会画一个空分组框，点一下就会切到那张图。RimExodus 的无缝世界会常驻一圈
    /// **用来遮住虚空的无人邻图**，这些框既挤占栏位，又让玩家能直接点进无人图、看见边界外的景象
    /// （正是"露馅"）。本补丁在 recache 收尾时把这些组从 cache 里移除，并重建三个派生缓存
    /// （drawLocs / reorderableGroups / scale），使布局按过滤后的组数重排。
    ///
    /// 口径：非玩家家、没有玩家阵营 spawned pawn、且不是当前正在看的地图 → 隐藏。
    /// 玩家家园（含暂时无人的家）与当前地图始终保留。
    ///
    /// 两个必须遵守的实现细节（2026-08 主 mod 踩过）：
    /// ① 只在**外层**调用（进门前 <c>entriesDirty == true</c>）过滤。原版一进门就清脏，末尾
    ///    <c>CalculateDrawLocs</c> 又读 Entries 触发嵌套调用；在内层过滤会让外层手里的组数
    ///    仍是过滤前的值，接着按过多的空组算缩放——头像会缩小并挤向左侧。用 Prefix 抓状态、
    ///    内层直接跳过。
    /// ② 必须用构造器重建 Entry：`Entry.reorderAction`/`extraDraggedItemOnGUI` 闭包捕获了构造时
    ///    的 group；直接改字段会让拖动跨组排序写错组。
    /// </summary>
    [HarmonyPatch(typeof(ColonistBar), "CheckRecacheEntries")]
    internal static class Patch_ColonistBar_CheckRecacheEntries
    {
        private static readonly FieldInfo CachedEntriesField = AccessTools.Field(typeof(ColonistBar), "cachedEntries");
        private static readonly FieldInfo CachedDrawLocsField = AccessTools.Field(typeof(ColonistBar), "cachedDrawLocs");
        private static readonly FieldInfo CachedReorderableGroupsField = AccessTools.Field(typeof(ColonistBar), "cachedReorderableGroups");
        private static readonly FieldInfo CachedScaleField = AccessTools.Field(typeof(ColonistBar), "cachedScale");
        private static readonly FieldInfo DrawLocsFinderField = AccessTools.Field(typeof(ColonistBar), "drawLocsFinder");

        private static void Prefix(bool ___entriesDirty, out bool __state)
        {
            __state = ___entriesDirty;
        }

        private static void Postfix(ColonistBar __instance, bool __state)
        {
            if (!__state) return;
            if (!(CachedEntriesField?.GetValue(__instance) is List<ColonistBar.Entry> entries)) return;
            if (!TryGetDerivedCaches(__instance, out var groups, out var drawLocs, out var finder)) return;

            var current = Find.CurrentMap;
            var removed = entries.RemoveAll(e => e.map != null
                && e.map != current
                && !e.map.IsPlayerHome
                && !HasPlayerPawn(e.map));
            if (removed <= 0) return;

            var lastOriginal = int.MinValue;
            var newGroup = -1;
            for (var i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                if (e.group != lastOriginal)
                {
                    lastOriginal = e.group;
                    newGroup++;
                }
                entries[i] = new ColonistBar.Entry(e.pawn, e.map, newGroup);
            }

            RebuildDerivedCaches(__instance, entries, newGroup + 1, groups, drawLocs, finder);
        }

        private static bool HasPlayerPawn(Map map)
        {
            var player = Faction.OfPlayerSilentFail;
            if (player == null || map.mapPawns == null) return false;
            var pawns = map.mapPawns.SpawnedPawnsInFaction(player);
            return pawns != null && pawns.Count > 0;
        }

        private static bool TryGetDerivedCaches(ColonistBar instance, out List<int> groups,
            out List<Vector2> drawLocs, out ColonistBarDrawLocsFinder finder)
        {
            groups = CachedReorderableGroupsField?.GetValue(instance) as List<int>;
            drawLocs = CachedDrawLocsField?.GetValue(instance) as List<Vector2>;
            finder = DrawLocsFinderField?.GetValue(instance) as ColonistBarDrawLocsFinder;
            if (groups != null && drawLocs != null && finder != null && CachedScaleField != null) return true;

            Log.ErrorOnce("[RimExodus.Borderless] ColonistBar cache fields could not be resolved; " +
                "map-group filtering was skipped.", 0x4D28E92);
            return false;
        }

        /// <summary>
        /// 原版体已用过滤前 entries 算完三个派生缓存；条目变短后必须整体重建，否则绘制层按索引访问会错位。
        /// </summary>
        private static void RebuildDerivedCaches(ColonistBar instance, List<ColonistBar.Entry> entries,
            int groupCount, List<int> groups, List<Vector2> drawLocs, ColonistBarDrawLocsFinder finder)
        {
            groups.Clear();
            for (var i = 0; i < entries.Count; i++) groups.Add(-1);

            finder.CalculateDrawLocs(drawLocs, out var scale, groupCount);
            CachedScaleField.SetValue(instance, scale);
        }
    }
}
