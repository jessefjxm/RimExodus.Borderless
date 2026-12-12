using System;
using System.IO;
using System.Reflection;
using HarmonyLib;
using RimExodus;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// bug102：换图焦点后邻图偏一格。
    ///
    /// RE 干净 main 的 `SeamlessViewProjection.TryProject` 只用邻居表里的 `link.offset`；
    /// 旧版 `TryGetViewOffset` 会优先用两图 `tileOrigin` 差的整数，只有差超过 6 格才回退 link。
    /// 邻居登记按两端连续边中点取整，250 格图会留下 0~1 格系统误差。
    ///
    /// **边界：这是 Borderless 的运行时兼容补丁，不改 RE/REF 源码。**
    /// 用 Harmony 前缀替换两个 `TryProject` 重载；不命中邻居/同图时完全放行原方法。
    /// 开关：总开关关闭时放行；`%TEMP%\rex-no-view-origin-fix` 存在时放行（A/B）。
    /// </summary>
    internal static class ViewProjectionOrigin
    {
        private const string OffSwitch = "rex-no-view-origin-fix";
        private const int Tolerance = 6;
        private static bool installed;

        internal static void Install(Harmony harmony)
        {
            if (installed) return;
            try
            {
                var intVec3Out = typeof(IntVec3).MakeByRefType();
                var vector3Out = typeof(Vector3).MakeByRefType();
                var intTarget = AccessTools.Method(typeof(SeamlessViewProjection), "TryProject",
                    new[] { typeof(Map), typeof(IntVec3), typeof(Map), intVec3Out });
                var vecTarget = AccessTools.Method(typeof(SeamlessViewProjection), "TryProject",
                    new[] { typeof(Map), typeof(Vector3), typeof(Map), vector3Out });
                if (intTarget == null || vecTarget == null)
                {
                    Log.Warning("[RimExodus.Borderless] view projection origin: TryProject overloads not found; compat not installed.");
                    return;
                }

                harmony.Patch(intTarget, prefix: new HarmonyMethod(
                    AccessTools.Method(typeof(ViewProjectionOrigin), nameof(IntPrefix))));
                harmony.Patch(vecTarget, prefix: new HarmonyMethod(
                    AccessTools.Method(typeof(ViewProjectionOrigin), nameof(VectorPrefix))));
                installed = true;
                Log.Message("[RimExodus.Borderless] view projection origin compat bound (tileOrigin correction, RE untouched).");
            }
            catch (Exception ex)
            {
                Log.Warning("[RimExodus.Borderless] view projection origin compat install failed: " + ex.Message);
            }
        }

        private static bool Disabled()
        {
            try
            {
                if (File.Exists(System.IO.Path.Combine(System.IO.Path.GetTempPath(), OffSwitch))) return true;
            }
            catch { }
            return !BorderlessSettings.MasterEnabled;
        }

        private static bool TryGetViewOffset(Map sourceMap, Map destinationMap, out IntVec3 offset)
        {
            offset = IntVec3.Zero;
            if (!SeamlessTileGraph.TryGetNeighborLink(destinationMap, sourceMap, out var info)) return false;
            offset = info.offset;
            try
            {
                var type = AccessTools.TypeByName("RimExodus.SeamlessMapData");
                var method = type == null ? null : AccessTools.Method(type, "TileOrigin");
                if (method == null) return true;
                var a = (Vector2)method.Invoke(null, new object[] { sourceMap });
                var b = (Vector2)method.Invoke(null, new object[] { destinationMap });
                var view = new IntVec3(Mathf.RoundToInt(a.x - b.x), 0, Mathf.RoundToInt(a.y - b.y));
                if (Mathf.Abs(view.x - offset.x) <= Tolerance && Mathf.Abs(view.z - offset.z) <= Tolerance)
                    offset = view;
            }
            catch
            {
                // 反射失败时保留 link.offset，不阻断原方法。
            }
            return true;
        }

        private static bool IntPrefix(Map sourceMap, IntVec3 sourceLocal, Map destinationMap,
            ref IntVec3 projected, ref bool __result)
        {
            if (Disabled()) return true;
            if (!TryGetViewOffset(sourceMap, destinationMap, out var offset)) return true;
            projected = sourceLocal + offset;
            __result = true;
            return false;
        }

        private static bool VectorPrefix(Map sourceMap, Vector3 sourceLocal, Map destinationMap,
            ref Vector3 projected, ref bool __result)
        {
            if (Disabled()) return true;
            if (!TryGetViewOffset(sourceMap, destinationMap, out var offset)) return true;
            projected = sourceLocal + new Vector3(offset.x, 0f, offset.z);
            __result = true;
            return false;
        }
    }
}
