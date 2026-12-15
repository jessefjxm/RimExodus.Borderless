using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 顶部殖民者栏（"地图栏"）隐藏无人图（2026-11-29 用户需求；2026-12-04 增加"当前空图"选项）。
    ///
    /// 原版 <c>ColonistBar.CheckRecacheEntries</c> 遍历 <c>Find.Maps</c> **每图一组**——即使组里
    /// 没有玩家单位也会画一个空分组框，点一下就会切到那张图。RimExodus 的无缝世界会常驻一圈
    /// **用来遮住虚空的无人邻图**，这些框既挤占栏位，又让玩家能直接点进无人图、看见边界外的景象
    /// （正是"露馅"）。本补丁在 recache 收尾时把这些组从 cache 里移除，并重建三个派生缓存
    /// （drawLocs / reorderableGroups / scale），使布局按过滤后的组数重排。
    ///
    /// 口径（2026-12-04 与 RE 分支合并后）：
    /// - 总开关关 / `hideEmptyMapGroups` 关 → 不过滤；
    /// - 非玩家家园、没有玩家阵营 spawned pawn 的图整组隐藏；
    /// - 当前地图默认也隐藏（`hideCurrentEmptyMapGroup`，默认开）——点进空邻图不该先冒一个空框；
    ///   关掉后当前图始终保留（Borderless v1.0.0 口径）。家园始终保留。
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
        private static readonly FieldInfo CachedReorderableGroupsField =
            AccessTools.Field(typeof(ColonistBar), "cachedReorderableGroups");
        private static readonly FieldInfo CachedScaleField = AccessTools.Field(typeof(ColonistBar), "cachedScale");
        private static readonly FieldInfo DrawLocsFinderField = AccessTools.Field(typeof(ColonistBar), "drawLocsFinder");

        private static void Prefix(bool ___entriesDirty, out bool __state)
        {
            __state = ___entriesDirty;
        }

        private static void Postfix(ColonistBar __instance, bool __state)
        {
            if (!__state) return;
            if (!BorderlessSettings.MasterEnabled) return;
            // 读档/长事件窗口不碰 MapPawns（CheckRecacheEntries 正常只在 UI 帧跑，这层是防其它调用路径）。
            if (!LoadWindowGuard.StablePlaying) return;
            if (BorderlessMod.Settings != null && !BorderlessMod.Settings.hideEmptyMapGroups) return;
            if (!(CachedEntriesField?.GetValue(__instance) is List<ColonistBar.Entry> entries)) return;
            if (!TryGetDerivedCaches(__instance, out var groups, out var drawLocs, out var finder)) return;

            var includeCurrent = BorderlessMod.Settings == null || BorderlessMod.Settings.hideCurrentEmptyMapGroup;
            var removed = entries.RemoveAll(e => ShouldHideEmpty(e.map, includeCurrent));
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

        /// <summary>
        /// 单条空组口径：非玩家家园 + 当前没有玩家阵营 spawned pawn（+ 默认排除正在看的图）。
        /// 家园（含暂时无人的家）保留 = 原版"空家仍显示、当前图可点"语义。
        /// </summary>
        internal static bool ShouldHideEmpty(Map map, bool includeCurrentMap)
        {
            if (map == null) return false;
            if (map.IsPlayerHome) return false;
            if (!includeCurrentMap && map == Find.CurrentMap) return false;
            return !HasPlayerPawn(map);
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
