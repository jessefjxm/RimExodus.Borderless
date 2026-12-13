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
    /// bug102：换图焦点后邻图偏一格（RE 1.1.10 及更早）。
    ///
    /// RE 旧版 `SeamlessViewProjection.TryProject` 只用邻居表里的 `link.offset`；邻居登记按两端连续边
    /// 中点取整，250 格图实测会留下 0~1 格系统误差（实测 tileOrigin 差 (174,134)、link (173,134)）。
    /// 上游 PR #11 已把 `TryGetViewOffset`（tileOrigin 差校正）写进 RE；本文件是给旧版 RE 补的运行时
    /// 兼容层，**不改 RE/REF 源码**。
    ///
    /// 【保留策略，2026-12-13 用户定】上游只合并了 PR、还没发版，工坊 RE 仍是旧版；补丁先留在
    /// Borderless，等 RE 正式带上修复再删。是否生效由 <see cref="UpstreamFixes.ViewOffsetFixed"/> 判断：
    /// 装机 RE 已含 `TryGetViewOffset`（或精确浮点偏移）→ 本补丁不绑定、直接让位；
    /// 仍是旧版 → 用 Harmony 前缀替换两个 `TryProject` 重载，不命中邻居/同图时完全放行原方法。
    /// dev A/B：`%TEMP%\rex-no-view-origin-fix` 存在时放行；`%TEMP%\rex-force-upstream-compat`
    /// 存在时即使 RE 已修也强制绑定（验证补丁本身）。
    /// </summary>
    internal static class ViewProjectionOrigin
    {
        private const string OffSwitch = "rex-no-view-origin-fix";
        private const int Tolerance = 6;

        private static bool installed;
        private static MethodInfo tileOriginMethod;

        internal static void Install(Harmony harmony)
        {
            if (installed) return;

            if (UpstreamFixes.ViewOffsetFixed && !UpstreamFixes.ForceCompat)
            {
                Log.Message("[RimExodus.Borderless] view projection origin: RE already carries the fix "
                    + "(TryGetViewOffset); Borderless compat stands down.");
                return;
            }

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

                tileOriginMethod = AccessTools.Method(AccessTools.TypeByName("RimExodus.SeamlessMapData"),
                    "TileOrigin", new[] { typeof(Map) });

                harmony.Patch(intTarget, prefix: new HarmonyMethod(
                    AccessTools.Method(typeof(ViewProjectionOrigin), nameof(IntPrefix))));
                harmony.Patch(vecTarget, prefix: new HarmonyMethod(
                    AccessTools.Method(typeof(ViewProjectionOrigin), nameof(VectorPrefix))));
                installed = true;
                Log.Message("[RimExodus.Borderless] view projection origin compat bound (tileOrigin correction, RE untouched)."
                    + (UpstreamFixes.ForceCompat ? " [forced]" : string.Empty));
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
                if (File.Exists(Path.Combine(Path.GetTempPath(), OffSwitch))) return true;
            }
            catch
            {
            }
            return !BorderlessSettings.MasterEnabled;
        }

        /// <summary>
        /// 与上游 PR #11 同一口径：优先用两张图 `tileOrigin` 的整数差；它和 `link.offset` 相差超过
        /// 容差（真正不相邻/origin 退化）时回退 link。RE 源码里同名方法是 private，这里按同一算法
        /// 重写一份，通过反射取 `SeamlessMapData.TileOrigin`。
        /// </summary>
        private static bool TryGetViewOffset(Map sourceMap, Map destinationMap, out IntVec3 offset)
        {
            offset = IntVec3.Zero;
            if (!SeamlessTileGraph.TryGetNeighborLink(destinationMap, sourceMap, out var info)) return false;
            offset = info.offset;
            try
            {
                if (tileOriginMethod == null) return true;
                var a = (Vector2)tileOriginMethod.Invoke(null, new object[] { sourceMap });
                var b = (Vector2)tileOriginMethod.Invoke(null, new object[] { destinationMap });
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
            // 与 RE 的 MapTransform.Translate 等价：纯平移，endpoint 中点在浮点级重合。
            projected = sourceLocal + new Vector3(offset.x, 0f, offset.z);
            __result = true;
            return false;
        }
    }
}
