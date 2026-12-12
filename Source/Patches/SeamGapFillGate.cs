using System;
using HarmonyLib;
using RimExodus;
using RimWorld;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 2026-12-13：接缝 void 垫底的“无邻图”门控。
    ///
    /// 【问题】RE 的 `Patch_SectionLayerTerrain_BakeSeamGap` 在 `SectionLayer_Terrain.Regenerate`
    /// 前后把 void 格临时写成“最近地形”再烘焙。它的本意是给**已画出的邻图**垫底（邻图水面边缘
    /// alpha 渐隐会露黑）。但当**没有任何邻图加载**时，它仍会把整个 void 环涂成本图最近地形
    /// （靠海=灰蓝色水块、靠沙滩=沙块，按 section 分块 ⇒ 直角/台阶边），相机拉到 RootSize>60
    /// 的全景就能看到一整圈“假地形”。
    ///
    /// 【做法】不改 RE 源码，在 E 侧用 Harmony 给 RE 的 `TryGetBackdropTerrain` 加只读门控：
    /// - `Find.Maps.Count <= 1`（只有当前图，没有邻图可垫）→ 直接返回 false，不垫任何格；
    /// - 其余情况 **完全放行** RE 原逻辑（有邻图时接缝垫底行为不变）。
    ///
    /// 只影响渲染期烘焙（topGrid 临时改写，Postfix 还原），不影响地形数据/存档/寻路。
    /// </summary>
    internal static class SeamGapFillGate
    {
        private static bool announced;

        internal static void Install(Harmony harmony)
        {
            try
            {
                var type = AccessTools.TypeByName("RimExodus.Patch_SectionLayerTerrain_BakeSeamGap");
                if (type == null)
                {
                    Log.Warning("[RimExodus.Borderless] seam fill gate: RimExodus.Patch_SectionLayerTerrain_BakeSeamGap not found; gate not installed.");
                    return;
                }

                var target = AccessTools.Method(type, "TryGetBackdropTerrain");
                if (target == null)
                {
                    Log.Warning("[RimExodus.Borderless] seam fill gate: TryGetBackdropTerrain not found; gate not installed.");
                    return;
                }

                harmony.Patch(target, prefix: new HarmonyMethod(
                    AccessTools.Method(typeof(SeamGapFillGate), nameof(Prefix))));
                Log.Message("[RimExodus.Borderless] seam fill gate bound (no loaded neighbour -> void fill disabled).");
            }
            catch (Exception ex)
            {
                Log.Warning("[RimExodus.Borderless] seam fill gate install failed: " + ex.Message);
            }
        }

        private const int MaxDistToOwnTerrain = 3;
        private static TerrainDef voidDef;

        /// <summary>
        /// RE 的 `autoLoadRing`（2026-12-12：干净 RE main 里已经没有这个字段，自动铺图归 Borderless）。
        /// 用反射读，缺失按 0 处理——对着任一侧 RE 版本都能编过/跑过。
        /// </summary>
        private static bool reRingProbed;
        private static System.Reflection.FieldInfo reRingField;

        private static int ReAutoLoadRing()
        {
            if (!reRingProbed)
            {
                reRingProbed = true;
                try
                {
                    var settings = RimExodusMod.Settings;
                    if (settings != null) reRingField = AccessTools.Field(settings.GetType(), "autoLoadRing");
                }
                catch
                {
                }
            }
            if (reRingField == null) return 0;
            try
            {
                return (int)reRingField.GetValue(RimExodusMod.Settings);
            }
            catch
            {
                return 0;
            }
        }

        /// <summary>RE 原方法签名：TryGetBackdropTerrain(IntVec3 cell, SectionLayer_Terrain layer, Map hostMap, out TerrainDef backdrop)。</summary>
        private static bool Prefix(IntVec3 cell, Map hostMap, ref TerrainDef backdrop, ref bool __result)
        {
            try
            {
                if (!BorderlessSettings.MasterEnabled) return true;
                if (hostMap == null || hostMap.Disposed) return true;
                // dev A/B（2026-12-12）：存在该文件时整体放行 RE 原逻辑，用于对比“≤3 格才垫”是否造成台阶。
                try
                {
                    if (System.IO.File.Exists(System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                            "rex-no-seam-fill-gate"))) return true;
                }
                catch
                {
                }

                var reRing = ReAutoLoadRing();
                var blRing = BorderlessMod.Settings != null ? BorderlessMod.Settings.autoLoadRing : 0;
                var neighboursPossible = (Find.Maps != null && Find.Maps.Count > 1) || reRing > 0 || blRing > 0;

                if (!neighboursPossible)
                {
                    // 只有当前这一张图、且不会再自动铺邻图：void 环没有任何邻图会盖住，垫了就是假地形。
                    backdrop = null;
                    __result = false;
                    if (!announced)
                    {
                        announced = true;
                        Log.Message("[RimExodus.Borderless] seam fill gate active: single loaded map, void fill skipped.");
                    }

                    return false;
                }

                // 有邻图/会加载邻图：只垫“贴着本图地形 <=3 格”的接缝格。
                // 旧行为会把整个 void 环（离本图几十格）也垫成邻图地形，按 section 分块 ⇒ 直角大块假地形
                // （用户 2026-12-13 指出的“加载邻图后突然出现”的矩形/竖直水带即此）。
                if (NearOwnTerrain(hostMap, cell)) return true;

                backdrop = null;
                __result = false;
                return false;
            }
            catch
            {
                return true;
            }
        }

        private static bool NearOwnTerrain(Map map, IntVec3 cell)
        {
            voidDef ??= DefDatabase<TerrainDef>.GetNamedSilentFail("RimExodus_Void");
            if (voidDef == null) return true;
            var top = map.terrainGrid != null ? map.terrainGrid.topGrid : null;
            var indices = map.cellIndices;
            if (top == null) return true;
            for (var dz = -MaxDistToOwnTerrain; dz <= MaxDistToOwnTerrain; dz++)
            {
                for (var dx = -MaxDistToOwnTerrain; dx <= MaxDistToOwnTerrain; dx++)
                {
                    var c = new IntVec3(cell.x + dx, 0, cell.z + dz);
                    if (!c.InBounds(map)) continue;
                    var t = top[indices.CellToIndex(c)];
                    if (t != null && t != voidDef) return true;
                }
            }

            return false;
        }
    }
}
