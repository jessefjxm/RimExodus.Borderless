using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// native 视觉单 owner：host 保留完整光照（LightOverlay + ShadowMask），邻图只保留 glow 顶点色、
    /// 跳过自己的 ExteriorLightingOverlay。天色由 <see cref="Patch_NativeSkyTint"/> 统一提交。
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

        private static Material glowMaterial;
        private static bool announced;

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

            // 天色由一张全视野网格统一提供；所有地图的光照叠加层只保留 glow/roof。
            if (__instance is MapDrawLayer_ExteriorLightingOverlay) return false;
            if (!(__instance is SectionLayer_LightingOverlay)) return true;
            if (!announced)
            {
                announced = true;
                Log.Message("[RimExodus.Borderless] native visual owner active: host lighting kept, neighbour glow-only.");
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
