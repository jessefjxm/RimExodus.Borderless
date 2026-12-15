using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// native 视觉单 owner：native + 总开关开启且门控通过时，**所有参与地图**（host 与参与天空网格的邻图）
    /// 的 `SectionLayer_LightingOverlay` 都只保留 glow/roof 顶点色（不是 host 保留完整光照），
    /// 并跳过各自的 `MapDrawLayer_ExteriorLightingOverlay`；天色由 <see cref="Patch_NativeSkyTint"/> 的
    /// 全视野网格统一提交。
    ///
    /// 同帧门控（2026-12-15）：仅当本帧 <see cref="NativeSkyMesh.Build"/> 成功并实际提交
    /// （`activeFrame == Time.frameCount`），且当前 `MapDrawLayer` 的 map 属于网格覆盖的 host/邻居集合时
    /// 才剥离原版天空；否则一律返回 true 放行原版。因此 EH 激活、1.7 非根图层（GravTide 海底图）、
    /// pocket/无效/非根/Space host、Build 失败时，三项补丁整组不接管（不会出现网格未提交但天空被剥掉）。
    /// `MapDrawLayer.map` 通过 FieldRef 安全读取，读取失败/为 null 同样放行原版。
    ///
    /// 2026-12-12 从 RE 移回 Borderless：RE 只保留上游 + PR #8，不再带 native 视觉产品逻辑。
    /// 只在 Borderless 总开关 + native 后端同时开启时生效；legacy 完全走原路径。
    /// </summary>
    internal static class Patch_NativeVisualOwner
    {
        private struct State
        {
            internal bool changed;
            internal List<(LayerSubMesh mesh, Material material)> replaced;
        }

        private static readonly AccessTools.FieldRef<MapDrawLayer, List<LayerSubMesh>> subMeshesRef =
            AccessTools.FieldRefAccess<MapDrawLayer, List<LayerSubMesh>>("subMeshes");

        private static AccessTools.FieldRef<MapDrawLayer, Map> mapRef;
        private static Material glowMaterial;
        private static bool announced;

        /// <summary>安全取 MapDrawLayer 的私有 map 字段；缺失/异常/为 null 返回 null（调用方放行原版）。</summary>
        private static Map MapOf(MapDrawLayer layer)
        {
            try
            {
                if (layer == null) return null;
                if (mapRef == null) mapRef = AccessTools.FieldRefAccess<MapDrawLayer, Map>("map");
                return mapRef(layer);
            }
            catch
            {
                return null;
            }
        }

        private static Material GlowMaterial
        {
            get
            {
                if (glowMaterial == null)
                {
                    glowMaterial = new Material(MatBases.LightOverlay)
                    {
                        name = "RimExodusBorderless_NeighborGlowOnly",
                        color = new Color(1f, 1f, 1f, 0f)
                    };
                }

                return glowMaterial;
            }
        }

        private static bool Prefix(MapDrawLayer __instance, out State __state)
        {
            __state = default;
            if (!BorderlessSettings.MasterEnabled || !RenderBackend.Native) return true;
            if (!(__instance is SectionLayer_LightingOverlay)
                && !(__instance is MapDrawLayer_ExteriorLightingOverlay)) return true;

            // 与 NativeSkyMesh/Patch_NativeSkyTint 同帧一致：只有本帧网格真正提交、且当前层属于其覆盖
            // 图集合时才接管；否则（EH/非根层/pocket/无效 host/Build 失败/拿不到 map）直接放行原版。
            if (!NativeSkyMesh.ActiveThisFrame) return true;
            var map = MapOf(__instance);
            if (!NativeSkyMesh.IsActiveMapForCurrentFrame(map)) return true;

            // 天色由一张全视野网格统一提供；所有地图的光照叠加层只保留 glow/roof。
            if (__instance is MapDrawLayer_ExteriorLightingOverlay) return false;
            if (!announced)
            {
                announced = true;
                Log.Message("[RimExodus.Borderless] native visual owner active: all visible maps glow-only; full-view sky grid owns sky.");
            }

            var subs = subMeshesRef(__instance);
            var glow = GlowMaterial;
            if (subs == null || glow == null) return true;

            var replaced = new List<(LayerSubMesh mesh, Material material)>();
            for (var i = 0; i < subs.Count; i++)
            {
                var sub = subs[i];
                if (sub?.material != MatBases.LightOverlay) continue;
                replaced.Add((sub, sub.material));
                sub.material = glow;
            }

            if (replaced.Count == 0) return true;
            __state.changed = true;
            __state.replaced = replaced;
            return true;
        }

        private static void Postfix(State __state)
        {
            if (!__state.changed || __state.replaced == null) return;
            for (var i = 0; i < __state.replaced.Count; i++)
            {
                var item = __state.replaced[i];
                if (item.mesh != null) item.mesh.material = item.material;
            }
        }
    }
}
