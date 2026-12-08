using System.Collections.Generic;
using HarmonyLib;
using RimExodus;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 规范化邻居偏移（设置项 `normalizeNeighborOffsets`，**默认关闭**；属于接管主 mod 行为）。
    ///
    /// 主 mod 的 `SeamlessViewProjection.TryProject` 按方向各自算平移：A→B 与 B→A 因为取整可能
    /// 不是严格相反（实测同一张图从两侧看差 1 格）。开启本项后：
    /// ① Prefix 命中缓存就直接给结果（`sourceLocal + 缓存的平移`）；
    /// ② 未命中先让原方法算，Postfix 把"平移量"和它的相反数按 (源, 目标) 一起写进缓存。
    /// 于是**任意一对地图只要被用过一次，之后两个方向都一致**，且不影响主 mod 源码。
    /// </summary>
    // 注意：`Vector3&` 参数类型没法写成特性实参（CS0182），所以在 BorderlessMod 构造器里手动注册。
    internal static class Patch_OffsetNormalize_Vector3
    {
        private static readonly Dictionary<long, Vector3> cache = new Dictionary<long, Vector3>();

        private static long Key(Map a, Map b) => ((long)a.uniqueID << 32) | (uint)b.uniqueID;

        internal static bool Prefix(Map sourceMap, Vector3 sourceLocal, Map destinationMap, ref bool __result,
            ref Vector3 projected)
        {
            if (!BorderlessSettings.MasterEnabled) return true;
            if (BorderlessMod.Settings?.normalizeNeighborOffsets != true) return true;
            if (sourceMap == null || destinationMap == null || sourceMap == destinationMap) return true;
            if (!cache.TryGetValue(Key(sourceMap, destinationMap), out var delta)) return true;
            projected = sourceLocal + delta;
            __result = true;
            return false;
        }

        internal static void Postfix(Map sourceMap, Vector3 sourceLocal, Map destinationMap, bool __result,
            Vector3 projected)
        {
            if (!BorderlessSettings.MasterEnabled) return;
            if (!__result || BorderlessMod.Settings?.normalizeNeighborOffsets != true) return;
            if (sourceMap == null || destinationMap == null || sourceMap == destinationMap) return;
            var key = Key(sourceMap, destinationMap);
            if (cache.ContainsKey(key)) return;
            var delta = projected - sourceLocal;
            cache[key] = delta;
            cache[Key(destinationMap, sourceMap)] = -delta;
            if (CameraRange.ProbeEnabled)
                Log.Message("[RimExodus.Borderless] offset normalize: " + sourceMap.uniqueID + "->" + destinationMap.uniqueID
                    + " cap=(" + delta.x.ToString("F1") + "," + delta.z.ToString("F1") + ")");
        }

        /// <summary>地图全部 FinalizeInit 后清一次：地图生成/读档途中算出的偏移可能还没定稿，
        /// 一旦缓存就会让 A→B 与 B→A 不一致（2026-12-08 bug41：过缝镜头落到目标图尽头）。</summary>
        internal static void ClearCache() => cache.Clear();

        internal static bool TryGetCached(Map from, Map to, out Vector3 delta)
        {
            delta = Vector3.zero;
            if (from == null || to == null) return false;
            return cache.TryGetValue(Key(from, to), out delta);
        }

        private static void PostfixUnused()
        {
        }
    }

    [HarmonyPatch(typeof(Verse.Map), nameof(Verse.Map.FinalizeInit))]
    internal static class Patch_OffsetNormalize_ClearOnMapReady
    {
        private static void Postfix() => Patch_OffsetNormalize_Vector3.ClearCache();
    }
}
