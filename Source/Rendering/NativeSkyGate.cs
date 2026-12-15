using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// native 天色三件套（<see cref="NativeSkyMesh"/> / <see cref="Patch_NativeSkyTint"/> /
    /// <see cref="Patch_NativeVisualOwner"/>）的共享作用域门控（2026-12-15）。
    ///
    /// 三件套必须**整组同开同关**，保持跨 biome 混合算法不变，只决定这一帧能不能接管天色：
    /// - **EH 门控**：Endless Horizon 激活（至少 `ModsConfig.IsActive("jongsh.endlesshorizon")`；
    ///   若 RE 的 `RimExodus.SeamlessEndlessHorizonCompat` 已 ready 也视为激活）→ 整组关闭，
    ///   不提交网格、不剥离原版 LightOverlay 天色、不跳过 ExteriorLightingOverlay，退回 RE/EH 路径，
    ///   避免与 EH 独立天色重复染色。
    /// - **GravTide / 非根图层门控**：1.7 下 host 或参与网格的邻居若
    ///   `map.Tile.Layer.IsRootSurface == false`（如 GravTide 海底图）→ 整组关闭；root 多边形坐标系
    ///   （`BuildPolygonVertices(tile.tileId, size)`）无法表达非根层图，禁止混合。1.6 不编译该 layer
    ///   判定（`#if RIMWORLD_1_7`），只做其余检查，保证 1.6 编译/安全降级。
    /// - **非无缝/独立绘制门控**：host 必须是有效、非 pocket、非 Space、非 Disposed 的根地表图
    ///   （`map.Tile.Valid && !map.IsPocketMap && !map.Disposed` 等）。
    ///
    /// 任一不满足或读取异常（拿不准）都返回 false = 放行原版/上游路径。门控只读地图/模组状态，
    /// 不写任何持久数据；纯反射只探测一次，不进入热路径循环。
    /// </summary>
    internal static class NativeSkyGate
    {
        internal const string EndlessHorizonPackageId = "jongsh.endlesshorizon";
        private const string EndlessHorizonCompatTypeName = "RimExodus.SeamlessEndlessHorizonCompat";

        private static bool compatChecked;
        private static bool compatReady;
        private static FieldInfo compatReadyField;

        /// <summary>Build 的统一入口门控：EH 未激活且 host 是有效根地表图。</summary>
        internal static bool CanOwnNativeSky(Map hostMap)
            => !EndlessHorizonActive && IsEligibleSkyMap(hostMap);

        internal static bool EndlessHorizonActive
        {
            get
            {
                try
                {
                    if (ModsConfig.IsActive(EndlessHorizonPackageId)) return true;
                }
                catch
                {
                    // 模组列表都读不到时按 “EH 在场” 处理：宁可关闭本组，也绝不重复染色。
                    return true;
                }

                return EndlessHorizonCompatReady;
            }
        }

        /// <summary>
        /// RE 的 EH 兼容层是否已进入 ready（1.7 才存在该类型）。`Register` 在启动长事件收尾执行，
        /// 第一次渲染时已经稳定；只探测一次，ModsConfig 检查仍是主判据（EH API 缺失时 RE 不 ready，
        /// 但 EH 模组本身仍可能画天色，所以绝不能只看 ready）。
        /// </summary>
        private static bool EndlessHorizonCompatReady
        {
            get
            {
                if (compatChecked) return compatReady;
                compatChecked = true;
                try
                {
                    var type = AccessTools.TypeByName(EndlessHorizonCompatTypeName);
                    compatReadyField = type?.GetField("ready",
                        BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                    if (compatReadyField != null && compatReadyField.GetValue(null) is bool ready && ready)
                        compatReady = true;
                }
                catch
                {
                    // 兼容类型/字段缺失或读取失败：不因此关闭普通地图的 native 天色（EH 激活会被上一步捕获）。
                    compatReady = false;
                }

                return compatReady;
            }
        }

        /// <summary>
        /// 地图是否可作为该组天空覆盖的参与图（host 与参与网格的邻居共用同一口径）：
        /// 有效、非 pocket、非 Space、根地表层（1.7 用 `IsRootSurface` 判定）。
        /// 1.6 不编译 layer 门控，只做其余检查。
        /// </summary>
        internal static bool IsEligibleSkyMap(Map map)
        {
            try
            {
                if (map == null || map.Disposed) return false;
                if (map.IsPocketMap) return false;
                if (map.Parent is SpaceMapParent) return false;
                var tile = map.Tile;
                if (!tile.Valid) return false;
#if RIMWORLD_1_7
                var layer = tile.Layer;
                if (layer == null || !layer.IsRootSurface) return false;
#endif
                return true;
            }
            catch
            {
                // 任何读取异常都视为不可接管，整组退回原版/上游路径。
                return false;
            }
        }
    }
}
