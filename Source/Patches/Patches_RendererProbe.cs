using HarmonyLib;
using RimExodus;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 只读探针（`-borderlesslog` 下生效）：记录切图前后几帧里主 mod 渲染组件的调用情况，
    /// 用来定位"切图帧世界被清空"到底发生在哪一步。**不改变任何行为**。
    /// </summary>
    [HarmonyPatch(typeof(SeamlessTileRenderer), nameof(SeamlessTileRenderer.MapComponentDraw))]
    internal static class Patch_RendererProbe
    {
        internal static bool Enabled = CameraRange.ProbeEnabled;
        internal static void Toggle() => Enabled = !Enabled;
        private static int lastMapId = -1;
        private static int switchFrame = -1000;
        private static int switchMapId = -1;

        private static void Prefix(SeamlessTileRenderer __instance)
        {
            if (!Enabled) return;
            try
            {
                var current = Find.CurrentMap;
                var currentId = current != null ? current.uniqueID : -1;
                if (currentId != lastMapId)
                {
                    lastMapId = currentId;
                    switchFrame = UnityEngine.Time.frameCount;
                    switchMapId = currentId;
                    Log.Message("[RimExodus.Borderless] render probe: SWITCH to map=" + currentId
                        + " frame=" + switchFrame + " rendererMap=" + __instance.map.uniqueID);
                }
                var age = UnityEngine.Time.frameCount - switchFrame;
                if (age >= 0 && age <= 2)
                {
                    var vr = Find.CameraDriver != null ? Find.CameraDriver.CurrentViewRect : CellRect.Empty;
                    var nb = -1;
                    try { var list = SeamlessTileGraph.GetAllNeighbors(__instance.map); nb = list != null ? list.Count : -1; } catch { }
                    Log.Message("[RimExodus.Borderless] render probe: map=" + __instance.map.uniqueID
                        + " current=" + currentId + " age=" + age
                        + " neighbors=" + nb
                        + " viewRect=" + vr.minX + "," + vr.minZ + " " + vr.Width + "x" + vr.Height
                        + " viewInMap=" + (vr.minX >= 0 && vr.minZ >= 0
                            && vr.maxX <= __instance.map.Size.x && vr.maxZ <= __instance.map.Size.z));
                }
            }
            catch (System.Exception ex)
            {
                Log.ErrorOnce("[RimExodus.Borderless] render probe failed: " + ex.Message, 0x0B0D4D01);
            }
        }
    }
}
