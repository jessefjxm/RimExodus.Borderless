using System.Collections.Generic;
using HarmonyLib;
using RimExodus;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 让「空洞地形」（`RimExodus_Void` 这类 `dontRender` 地形）不画那块 `MatBases.ShadowMask` 占位暗影。
    ///
    /// 【现象】原版 `SectionLayer_Terrain.Regenerate` 会给每个 `dontRender` 格提交一块半透明近黑的
    /// `MatBases.ShadowMask` quad（本来只是「这里没有地形」的占位）。在接缝图上这一圈 void 压在其他图
    /// 画过来的地形上面，一旦某处没有别的地形压着，就变成沿接缝的深棕/近黑锯齿带。
    ///
    /// 【门控（2026-12-04 按 RimExodus 作者的意见收紧）】
    /// - 总开关关闭 → 直接放行原版（**不再影响任何地图**）；
    /// - `hideHoleShadow` 默认 **false**：RE 分支同会话实测「开着反而制造整片黑」，原因未定；
    /// - 只处理 `MapParent_SeamlessTile`（无缝地块图），原生地图/派系基地一律不碰。
    ///
    /// 手动绑定（同接缝垫底补丁）：见 <see cref="BorderlessMod.RegisterManualPatches"/>。
    /// </summary>
    internal static class Patch_HideHoleShadow
    {
        private static readonly AccessTools.FieldRef<MapDrawLayer, Map> mapRef =
            AccessTools.FieldRefAccess<MapDrawLayer, Map>("map");

        private static readonly HashSet<Material> holeMaterials = new HashSet<Material>();
        private static int probeCount;

        private static bool Active
        {
            get
            {
                if (!BorderlessSettings.MasterEnabled) return false;
                if (BorderlessMod.Settings == null || !BorderlessMod.Settings.hideHoleShadow) return false;
                return !HostAlreadyHides;
            }
        }

        private static bool? hostAlreadyHides;

        private static bool HostAlreadyHides
            => hostAlreadyHides ??= AccessTools.TypeByName("RimExodus.Patch_SectionLayerTerrain_HideHoleShadow") != null;

        private static void Postfix(SectionLayer_Terrain __instance)
        {
            if (!Active) return;
            try
            {
                if (__instance?.subMeshes == null || __instance.subMeshes.Count == 0) return;
                var map = mapRef(__instance);
                if (!(map?.Parent is MapParent_SeamlessTile)) return;
                EnsureMaterials();
                var killed = 0;
                for (var i = 0; i < __instance.subMeshes.Count; i++)
                {
                    var subMesh = __instance.subMeshes[i];
                    if (subMesh?.material != null && holeMaterials.Contains(subMesh.material))
                    {
                        subMesh.disabled = true;
                        killed++;
                    }
                }

                if (killed > 0 && probeCount++ < 5)
                {
                    Log.Message("[RimExodus.Borderless] hide-hole-shadow: disabled=" + killed + "/"
                                + __instance.subMeshes.Count + " materials=" + holeMaterials.Count);
                }
            }
            catch (System.Exception ex)
            {
                Log.WarningOnce("[RimExodus.Borderless] hide-hole-shadow failed: " + ex, 0x0B0D9A03);
            }
        }

        /// <summary>
        /// 收集「空洞地形」的材质：所有 `dontRender` 地形的 normal / polluted 材质，
        /// 加上原版给它们用的 `MatBases.ShadowMask` 占位材质。Def 数据库就绪后只算一次。
        /// </summary>
        private static void EnsureMaterials()
        {
            if (holeMaterials.Count > 0) return;
            foreach (var terrainDef in DefDatabase<TerrainDef>.AllDefsListForReading)
            {
                if (terrainDef == null || !terrainDef.dontRender) continue;
                if (terrainDef.DrawMatSingle != null) holeMaterials.Add(terrainDef.DrawMatSingle);
                if (terrainDef.DrawMatPolluted != null) holeMaterials.Add(terrainDef.DrawMatPolluted);
            }

            if (MatBases.ShadowMask != null) holeMaterials.Add(MatBases.ShadowMask);
        }
    }
}
