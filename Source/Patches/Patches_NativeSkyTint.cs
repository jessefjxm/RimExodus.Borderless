using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// native 天色提交：在 `MapComponentOnDraw` 的绘制窗口内，把 <see cref="NativeSkyMesh"/> 的
    /// 全视野网格用克隆的 LightOverlay 材质提交一次（同帧去重）。
    ///
    /// 2026-12-12 从 RE 移回 Borderless。只走原版方法，不依赖 RE 的 native 内部类。
    /// </summary>
    [StaticConstructorOnStartup]
    [HarmonyPatch(typeof(MapComponentUtility), nameof(MapComponentUtility.MapComponentOnDraw))]
    internal static class Patch_NativeSkyTint
    {
        private static int lastSubmitFrame = -1;
        private static Material tintMaterial;
        private static bool announced;

        private static void Postfix(Map map)
        {
            if (!BorderlessSettings.MasterEnabled || !RenderBackend.Native) return;
            if (!WorldRendererUtility.DrawingMap) return;
            var host = Find.CurrentMap;
            if (host == null || host.Disposed) return;
            if (Time.frameCount == lastSubmitFrame) return;
            if (!NativeSkyMesh.Build(host)) return;

            if (!announced)
            {
                announced = true;
                Log.Message("[RimExodus.Borderless] native sky tint active: full-view grid submitted.");
            }

            lastSubmitFrame = Time.frameCount;
            if (tintMaterial == null)
            {
                // 克隆材质，避免直接改 MatBases.LightOverlay 的属性范围。
                tintMaterial = new Material(MatBases.LightOverlay)
                {
                    name = "RimExodusBorderless_NativeSkyTint"
                };
            }

            // 天色由顶点色携带；材质色置零，shader 输出 vColor。
            tintMaterial.color = new Color(0f, 0f, 0f, 1f);
            tintMaterial.renderQueue = 4000;
            Graphics.DrawMesh(NativeSkyMesh.Mesh, Matrix4x4.identity, tintMaterial,
                0, null, 0, null, false, false);
        }
    }
}
