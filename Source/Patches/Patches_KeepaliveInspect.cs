using System;
using System.Collections.Generic;
using System.Text;
using HarmonyLib;
using RimExodus;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 地图活跃原因检查（2026-12-24；按上游作者在 RE PR #30 反馈中给出的方向实现）：
    /// 不引入持续轮询、不新增常驻告警；玩家在世界地图选中一张仍在活跃的地块图时，
    /// 通过 gizmo 按需生成一份「为何保持活跃」报告，并在检查面板追加一行摘要。
    ///
    /// 报告基于原版当前状态即时计算（只在点击 gizmo / 绘制检查面板时读取）：
    /// - 是否当前聚焦地图 / 是否玩家家园；
    /// - 玩家阵营 spawned 单位：殖民者、动物、机械体、其它（与 RE
    ///   `SeamlessMapGovernance.HasPlayerPawn` 的 Faction == OfPlayer 口径一致）；
    /// - 是否存在活跃威胁（GenHostility 增量缓存，不遍历全图）；
    /// - 未休眠但没有以上已知原因时，明确提示可能由其它保活规则/事件/模组保持。
    /// </summary>
    internal static class KeepaliveReport
    {
        internal static bool ShouldShow(MapParent parent)
        {
            if (!BorderlessSettings.MasterEnabled) return false;
            if (!(parent is MapParent_SeamlessTile)) return false;
            var map = parent.Map;
            if (map == null || map.Disposed) return false;
            return !SeamlessDormancyManager.IsDormant(map);
        }

        internal static Gizmo MakeGizmo(MapParent parent)
        {
            return new Command_Action
            {
                defaultLabel = "RimExodusBorderless_KeepaliveGizmoLabel".Translate(),
                defaultDesc = "RimExodusBorderless_KeepaliveGizmoDesc".Translate(),
                icon = TexButton.Info,
                action = () => Show(parent)
            };
        }

        internal static void Show(MapParent parent)
        {
            try
            {
                var title = "RimExodusBorderless_KeepaliveReportTitle".Translate(parent.LabelCap).ToString();
                var text = BuildReport(parent);
                Find.WindowStack.Add(new Dialog_MessageBox(text, "OK".Translate(), null, null, null,
                    title, false, null, null, WindowLayer.Dialog));
            }
            catch (Exception ex)
            {
                Log.Warning("[RimExodus.Borderless] keepalive report failed: " + ex.Message);
            }
        }

        internal static string BuildReport(MapParent parent)
        {
            var map = parent.Map;
            if (map == null || map.Disposed) return "RimExodusBorderless_KeepaliveNotLoaded".Translate();
            var sb = new StringBuilder();
            sb.AppendLine("RimExodusBorderless_KeepaliveMapLabel".Translate(parent.LabelCap));
            sb.AppendLine("RimExodusBorderless_KeepaliveFocusLine".Translate(Find.CurrentMap == map
                ? "RimExodusBorderless_KeepaliveYes".Translate()
                : "RimExodusBorderless_KeepaliveNo".Translate()));
            sb.AppendLine("RimExodusBorderless_KeepaliveHomeLine".Translate(map.IsPlayerHome
                ? "RimExodusBorderless_KeepaliveYes".Translate()
                : "RimExodusBorderless_KeepaliveNo".Translate()));

            int colonists = 0, animals = 0, mechanoids = 0, others = 0;
            var names = new List<string>();
            var player = Faction.OfPlayerSilentFail;
            if (player != null)
            {
                var pawns = map.mapPawns?.AllPawnsSpawned;
                if (pawns != null)
                {
                    for (int i = 0; i < pawns.Count; i++)
                    {
                        var pawn = pawns[i];
                        if (pawn == null || pawn.Faction != player) continue;
                        if (pawn.RaceProps.IsMechanoid) mechanoids++;
                        else if (pawn.RaceProps.Animal) animals++;
                        else if (pawn.RaceProps.Humanlike) colonists++;
                        else others++;
                        if (names.Count < 12)
                        {
                            var name = pawn.LabelShortCap;
                            if (!string.IsNullOrEmpty(name)) names.Add(name);
                        }
                    }
                }
            }
            int total = colonists + animals + mechanoids + others;
            if (total == 0)
            {
                sb.AppendLine("RimExodusBorderless_KeepaliveUnitsNone".Translate());
            }
            else
            {
                sb.AppendLine("RimExodusBorderless_KeepaliveUnitsLine".Translate(total, colonists, animals,
                    mechanoids, others));
                if (names.Count > 0)
                {
                    var list = string.Join(", ", names);
                    if (total > names.Count) list += " ...";
                    sb.AppendLine("RimExodusBorderless_KeepaliveUnitsList".Translate(list));
                }
            }

            bool threat = false;
            try { threat = GenHostility.AnyHostileActiveThreatToPlayer(map, true, false); }
            catch { }
            sb.AppendLine("RimExodusBorderless_KeepaliveThreatLine".Translate(threat
                ? "RimExodusBorderless_KeepaliveYes".Translate()
                : "RimExodusBorderless_KeepaliveNo".Translate()));

            var reasons = new List<string>();
            if (Find.CurrentMap == map) reasons.Add("RimExodusBorderless_KeepaliveReasonFocus".Translate());
            if (map.IsPlayerHome) reasons.Add("RimExodusBorderless_KeepaliveReasonHome".Translate());
            if (total > 0) reasons.Add("RimExodusBorderless_KeepaliveReasonUnits".Translate());
            if (threat) reasons.Add("RimExodusBorderless_KeepaliveReasonThreat".Translate());
            if (reasons.Count == 0)
                sb.Append("RimExodusBorderless_KeepaliveConclusionUnknown".Translate());
            else
                sb.Append("RimExodusBorderless_KeepaliveConclusion".Translate(string.Join("；", reasons)));
            return sb.ToString();
        }

        internal static string ShortReason(Map map)
        {
            if (map == null || map.Disposed) return null;
            var player = Faction.OfPlayerSilentFail;
            int colonists = 0, animals = 0, mechanoids = 0, others = 0;
            if (player != null)
            {
                var pawns = map.mapPawns?.AllPawnsSpawned;
                if (pawns != null)
                {
                    for (int i = 0; i < pawns.Count; i++)
                    {
                        var pawn = pawns[i];
                        if (pawn == null || pawn.Faction != player) continue;
                        if (pawn.RaceProps.IsMechanoid) mechanoids++;
                        else if (pawn.RaceProps.Animal) animals++;
                        else if (pawn.RaceProps.Humanlike) colonists++;
                        else others++;
                    }
                }
            }
            int total = colonists + animals + mechanoids + others;
            if (total == 0) return null;
            return "RimExodusBorderless_KeepaliveInspectLine".Translate(total, colonists, animals, mechanoids,
                others).ToString();
        }

        [HarmonyPatch(typeof(MapParent_SeamlessTile), nameof(MapParent_SeamlessTile.GetGizmos))]
        private static class Patch_SeamlessTile_GetGizmos
        {
            private static void Postfix(MapParent_SeamlessTile __instance, ref IEnumerable<Gizmo> __result)
            {
                if (!ShouldShow(__instance)) return;
                var original = __result;
                __result = Append(original, __instance);
            }

            private static IEnumerable<Gizmo> Append(IEnumerable<Gizmo> original, MapParent parent)
            {
                if (original != null)
                    foreach (var gizmo in original) yield return gizmo;
                yield return KeepaliveReport.MakeGizmo(parent);
            }
        }

        [HarmonyPatch(typeof(MapParent), nameof(MapParent.GetInspectString))]
        private static class Patch_MapParent_GetInspectString
        {
            private static void Postfix(MapParent __instance, ref string __result)
            {
                if (!ShouldShow(__instance)) return;
                var line = ShortReason(__instance.Map);
                if (string.IsNullOrEmpty(line)) return;
                __result = string.IsNullOrEmpty(__result) ? line : __result + "\n" + line;
            }
        }
    }
}
