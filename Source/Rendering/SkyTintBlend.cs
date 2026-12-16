using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimExodus;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// native 共享天空 tint（`MatBases.LightOverlay.color`）的取值：
    /// 按相机中心在参与图多边形上的权重混合各图**自己**的当前天空色（24 格融合带），
    /// 并在目标 tint 变化（切焦/瞬移）时按指数缓动过渡（tau=0.25s）。
    ///
    /// 只改这一个材质色值：
    /// - 不改 `SectionLayer_LightingOverlay` 顶点色、不换材质、不建网格、不提交全屏天空层；
    /// - 不新增 draw call、不每帧分配（多边形/邻居/列表缓存复用；每帧 O(邻居数×边数)）；
    /// - 公式 `albedo*(sky*(1-a)+glow)` 完全不变（由原版 shader 消费）。
    ///
    /// 生效条件（任一不满足都**不覆盖**，让 RE/原版 tint 生效）：
    /// Borderless 总开关 on、`RenderBackend.Native` on、`WorldRendererUtility.DrawingMap`、
    /// 主线程稳定 Playing、不存在聚焦图时不覆盖；EH 激活（`jongsh.endlesshorizon` 或 RE 兼容层 ready）、
    /// host 或任一参与邻居不是有效根地表图（pocket/Space/无效 tile/1.7 非根层）、
    /// `Biome.disableSkyLighting`（整组退回，避免破坏上游 `(1,1,1,0)` 的 alpha 语义）、
    /// 参与邻居层不同/多边形拿不到/观测异常等不确定情况 → 整组退回上游 tint。
    ///
    /// 挂点与时序：
    /// - `Game.UpdatePlay` Priority 100 前缀（晚于焦点跟随 900 / FrameRepair 800，早于 REF
    ///   `MapRenderService.BeginFrame` Priority.Last=0）：记录本帧宿主图与相机中心（宿主本地坐标）。
    /// - `SkyManager.SkyManagerUpdate` Postfix，`[HarmonyAfter("RimExodus.SeamlessWorld")]` +
    ///   `[HarmonyPriority(Priority.Last)]`：在 RE 的 `NeighborSkyPatch` 之后覆盖 tint；
    ///   每张图 MapUpdate 里 SkyManagerUpdate 之后紧接着冻结/采集该图光照命令，
    ///   因此宿主与所有邻图本帧读到的都是本函数写入的同一值。暂停时 Game.UpdatePlay/MapUpdate
    ///   仍每帧运行，缓动照常推进；同一帧多次 SkyManagerUpdate 只推进一次缓动（frame guard）。
    ///
    /// 缓动：
    /// - 目标 tint 变化时 `k = 1 - exp(-dt/tau)`，`dt = clamp(Time.unscaledDeltaTime, 0, 0.25)`；
    ///   逐通道收敛到目标，差值 ≤ 0.01（约 2.5/255）时直接吸附。
    /// - 首次生效 / 读档或重开世界后 / 地图列表变化后 / 从停用（门控不通过）恢复 → 直接 snap。
    /// </summary>
    internal static class SkyTintBlend
    {
        internal const float BlendBand = 24f;
        internal const float TauSeconds = 0.25f;
        internal const float SnapEpsilon = 0.01f;
        internal const float MaxDeltaSeconds = 0.25f;
        internal const string EndlessHorizonPackageId = "jongsh.endlesshorizon";
        private const string EndlessHorizonCompatTypeName = "RimExodus.SeamlessEndlessHorizonCompat";

        private sealed class PolyEntry
        {
            internal int tileId;
            internal int mapSize;
            internal List<Vector2> vertices;
        }

        private static readonly Dictionary<int, PolyEntry> polygonCache = new Dictionary<int, PolyEntry>(8);
        private static readonly List<SeamlessTileGraph.NeighborInfo> neighbors =
            new List<SeamlessTileGraph.NeighborInfo>(8);
        private static readonly HashSet<Map> skyObserved = new HashSet<Map>();

        private static Game gameRef;
        private static int frameCaptured = -1;
        private static Map frameHost;
        private static float frameCamX;
        private static float frameCamZ;
        private static int mapListSignature;
        private static bool mapListValid;
        private static int lastEvalFrame = -1;
        private static bool frameActive;
        private static bool hasTint;
        private static Color targetColor;
        private static Color easedColor;
        private static bool announced;

        // EH 兼容层探测：与旧门控同口径，只探测一次（ModsConfig 检查仍是主判据）。
        private static bool compatChecked;
        private static bool compatReady;
        private static FieldInfo compatReadyField;

        internal static string DebugState
        {
            get
            {
                return "host=" + (frameHost != null && !frameHost.Disposed ? frameHost.uniqueID.ToString() : "-")
                    + " capturedFrame=" + frameCaptured
                    + " evalFrame=" + lastEvalFrame
                    + " active=" + frameActive
                    + " hasTint=" + hasTint
                    + " target=" + targetColor.ToString("F3")
                    + " eased=" + easedColor.ToString("F3")
                    + " cam=(" + frameCamX.ToString("F1") + "," + frameCamZ.ToString("F1") + ")";
            }
        }

        internal static Color DebugTarget => targetColor;
        internal static Color DebugEased => easedColor;
        internal static bool DebugActive => frameActive;

        /// <summary>读档/新游戏/回主菜单等不稳定窗口：丢弃全部运行态，下一次生效直接 snap。</summary>
        internal static void ResetForLoad()
        {
            gameRef = null;
            frameCaptured = -1;
            frameHost = null;
            frameCamX = 0f;
            frameCamZ = 0f;
            mapListSignature = 0;
            mapListValid = false;
            lastEvalFrame = -1;
            frameActive = false;
            hasTint = false;
            targetColor = Color.white;
            easedColor = Color.white;
            neighbors.Clear();
            skyObserved.Clear();
            polygonCache.Clear();
        }

        private static void Deactivate()
        {
            hasTint = false;
            frameActive = false;
        }

        private static void Fail(Exception ex)
        {
            Deactivate();
            Log.ErrorOnce("[RimExodus.Borderless] sky tint blend failed (falling back to upstream tint): " + ex,
                0x0B0D5B01);
        }

        /// <summary>`Game.UpdatePlay` Priority 100 前缀：记录本帧宿主图与相机中心（宿主本地坐标）。</summary>
        internal static void CaptureFrame()
        {
            try
            {
                frameHost = null;
                frameCaptured = -1;
                if (!LoadWindowGuard.StablePlaying)
                {
                    Deactivate();
                    return;
                }
                if (!BorderlessSettings.MasterEnabled || !RenderBackend.Native
                    || !WorldRendererUtility.DrawingMap)
                {
                    Deactivate();
                    return;
                }
                var game = Current.Game;
                if (game == null)
                {
                    Deactivate();
                    return;
                }
                if (!ReferenceEquals(game, gameRef))
                {
                    ResetForLoad();
                    gameRef = game;
                }
                var host = Find.CurrentMap;
                if (host == null || host.Disposed)
                {
                    Deactivate();
                    return;
                }
                var signature = ComputeMapListSignature();
                if (!mapListValid || signature != mapListSignature)
                {
                    mapListSignature = signature;
                    mapListValid = true;
                    polygonCache.Clear();
                    PruneObservedSkyMaps();
                    // 地图列表变化：状态重置，下一次生效直接 snap 到新目标。
                    hasTint = false;
                }
                frameHost = host;
                var driver = Find.CameraDriver;
                if (driver != null)
                {
                    var pos = CameraPan.Ready
                        ? CameraPan.RootPosition(driver)
                        : driver.MapPosition.ToVector3();
                    frameCamX = pos.x;
                    frameCamZ = pos.z;
                }
                else
                {
                    frameCamX = 0f;
                    frameCamZ = 0f;
                }
                frameCaptured = Time.frameCount;
            }
            catch (Exception ex)
            {
                Fail(ex);
            }
        }

        /// <summary>`SkyManager.SkyManagerUpdate` Postfix（在 RE `NeighborSkyPatch` 之后）。</summary>
        internal static void OnSkyManagerUpdate(SkyManager skyManager)
        {
            try
            {
                if (!BorderlessSettings.MasterEnabled || !RenderBackend.Native)
                {
                    Deactivate();
                    return;
                }
                if (!WorldRendererUtility.DrawingMap)
                {
                    Deactivate();
                    return;
                }
                if (!LoadWindowGuard.StablePlaying)
                {
                    Deactivate();
                    return;
                }
                var game = Current.Game;
                if (game == null)
                {
                    Deactivate();
                    return;
                }
                if (!ReferenceEquals(game, gameRef))
                {
                    ResetForLoad();
                    gameRef = game;
                }
                var frame = Time.frameCount;
                // 记录这张图的 CurSky 已在本帧更新（供暖机判断，不依赖 SkyManager 私有字段）。
                var updatedMap = FindMapForSkyManager(skyManager);
                if (updatedMap != null && !updatedMap.Disposed) skyObserved.Add(updatedMap);
                if (frameCaptured != frame || frameHost == null || frameHost.Disposed)
                {
                    Deactivate();
                    return;
                }
                if (lastEvalFrame != frame)
                {
                    lastEvalFrame = frame;
                    frameActive = Evaluate(frameHost, frame);
                }
                if (!frameActive) return;
                // 每次 SkyManagerUpdate 之后都要重写：RE 的 Postfix 每次都会把它覆盖成聚焦图天空色。
                MatBases.LightOverlay.color = easedColor;
            }
            catch (Exception ex)
            {
                Fail(ex);
            }
        }

        private static Map FindMapForSkyManager(SkyManager skyManager)
        {
            if (skyManager == null) return null;
            var maps = Find.Maps;
            if (maps == null) return null;
            for (var i = 0; i < maps.Count; i++)
            {
                var map = maps[i];
                if (map != null && ReferenceEquals(map.skyManager, skyManager)) return map;
            }
            return null;
        }

        private static int ComputeMapListSignature()
        {
            unchecked
            {
                var hash = 17;
                var maps = Find.Maps;
                if (maps == null) return 0;
                hash = hash * 31 + maps.Count;
                for (var i = 0; i < maps.Count; i++)
                {
                    var map = maps[i];
                    if (map == null)
                    {
                        hash = hash * 31 + 1;
                        continue;
                    }
                    hash = hash * 31 + map.uniqueID;
                    hash = hash * 31 + (map.Tile.Valid ? map.Tile.tileId : -1);
                    hash = hash * 31 + map.Size.x;
                }
                return hash;
            }
        }

        private static void PruneObservedSkyMaps()
        {
            if (skyObserved.Count == 0) return;
            skyObserved.RemoveWhere(map => map == null || map.Disposed);
        }

        private static bool Evaluate(Map host, int frame)
        {
            // 任何门控/不确定情况都整组退回上游（不覆盖 RE/原版 tint），并标记下次生效 snap。
            if (EndlessHorizonActive)
            {
                hasTint = false;
                return false;
            }
            if (!IsEligibleSkyMap(host))
            {
                hasTint = false;
                return false;
            }
            var hostPoly = PolygonOf(host);
            if (hostPoly == null || hostPoly.Count < 3)
            {
                hasTint = false;
                return false;
            }

            neighbors.Clear();
            try
            {
                SeamlessTileGraph.PopulateNeighbors(host, neighbors);
            }
            catch (Exception)
            {
                hasTint = false;
                return false;
            }
            // 参与邻居若出现不合格/层不同/非根层/pocket/Space/disableSkyLighting，整组退回上游。
            for (var i = 0; i < neighbors.Count; i++)
            {
                var neighborMap = neighbors[i].map;
                if (neighborMap == null || neighborMap.Disposed || !IsEligibleSkyMap(neighborMap))
                {
                    hasTint = false;
                    return false;
                }
#if RIMWORLD_1_7
                if (neighborMap.Tile.Layer != host.Tile.Layer)
                {
                    hasTint = false;
                    return false;
                }
#endif
            }
            if (!skyObserved.Contains(host))
            {
                // 暖机：本图 CurSky 尚未观测到（读档首帧等），先让上游 tint 生效，下一帧 snap。
                hasTint = false;
                return false;
            }

            var r = 0f;
            var g = 0f;
            var b = 0f;
            var a = 0f;
            var sum = 0f;
            Accumulate(host, hostPoly, 0f, 0f, ref r, ref g, ref b, ref a, ref sum);

            for (var i = 0; i < neighbors.Count; i++)
            {
                var neighborMap = neighbors[i].map;
                if (SeamlessDormancyManager.IsDormant(neighborMap)) continue;
                if (IncrementalMapGenerator.IsGenerating(neighborMap)) continue;
                if (!SeamlessViewProjection.TryProject(neighborMap, Vector3.zero, host, out var projected))
                    continue; // 与 RE CollectViews 同口径：投影失败的同图不参与 native 渲染，也不纳入混合
                var polygon = PolygonOf(neighborMap);
                if (polygon == null || polygon.Count < 3)
                {
                    // 渲染参与图拿不到多边形：不确定，整组退回上游。
                    hasTint = false;
                    return false;
                }
                if (!skyObserved.Contains(neighborMap))
                {
                    hasTint = false;
                    return false;
                }
                Accumulate(neighborMap, polygon, projected.x, projected.z, ref r, ref g, ref b, ref a, ref sum);
            }

            if (sum <= 1e-5f || float.IsNaN(sum) || float.IsInfinity(sum))
            {
                // 总权重≈0：不覆盖，退回聚焦图自己天空/上游 tint。
                hasTint = false;
                return false;
            }
            var target = new Color(r / sum, g / sum, b / sum, a / sum);
            targetColor = target;

            if (!hasTint)
            {
                // 首次 / 读档后 / 地图列表变化后 / 从停用恢复：直接 snap。
                easedColor = target;
                hasTint = true;
            }
            else
            {
                var dt = Time.unscaledDeltaTime;
                if (dt < 0f) dt = 0f;
                else if (dt > MaxDeltaSeconds) dt = MaxDeltaSeconds;
                var k = dt > 0f ? 1f - Mathf.Exp(-dt / TauSeconds) : 0f;
                var next = new Color(
                    easedColor.r + (target.r - easedColor.r) * k,
                    easedColor.g + (target.g - easedColor.g) * k,
                    easedColor.b + (target.b - easedColor.b) * k,
                    easedColor.a + (target.a - easedColor.a) * k);
                if (Mathf.Abs(next.r - target.r) <= SnapEpsilon
                    && Mathf.Abs(next.g - target.g) <= SnapEpsilon
                    && Mathf.Abs(next.b - target.b) <= SnapEpsilon
                    && Mathf.Abs(next.a - target.a) <= SnapEpsilon)
                {
                    next = target;
                }
                easedColor = next;
            }

            if (!announced)
            {
                announced = true;
                Log.Message("[RimExodus.Borderless] sky tint blend active: camera-weight mix band="
                    + BlendBand.ToString("F0") + " tau=" + TauSeconds.ToString("F2") + "s.");
            }
            return true;
        }

        private static void Accumulate(Map map, List<Vector2> polygon, float offsetX, float offsetZ,
            ref float r, ref float g, ref float b, ref float a, ref float sum)
        {
            var localX = frameCamX - offsetX;
            var localZ = frameCamZ - offsetZ;
            float weight;
            if (SeamlessPolygonGeometry.ContainsPointAt(polygon, localX, localZ))
            {
                weight = 1f;
            }
            else
            {
                var distance = DistanceToPolygon(polygon, offsetX, offsetZ);
                weight = 1f - distance / BlendBand;
                if (weight <= 0f) return;
            }
            var sky = SkyOf(map);
            r += sky.r * weight;
            g += sky.g * weight;
            b += sky.b * weight;
            a += sky.a * weight;
            sum += weight;
        }

        private static List<Vector2> PolygonOf(Map map)
        {
            if (map == null || map.Disposed) return null;
            var tile = map.Tile;
            if (!tile.Valid) return null;
            var size = map.Size.x;
            var id = map.uniqueID;
            if (polygonCache.TryGetValue(id, out var entry) && entry != null
                && entry.tileId == tile.tileId && entry.mapSize == size)
                return entry.vertices;
            try
            {
                var polygon = SeamlessPolygonGeometry.BuildPolygonVertices(tile.tileId, size);
                if (polygon == null || polygon.Count < 3) return null;
                if (entry == null)
                {
                    entry = new PolyEntry();
                    polygonCache[id] = entry;
                }
                entry.tileId = tile.tileId;
                entry.mapSize = size;
                entry.vertices = polygon;
                return polygon;
            }
            catch
            {
                return null;
            }
        }

        private static Color SkyOf(Map map)
        {
            var manager = map.skyManager;
            return manager != null ? manager.CurSky.colors.sky : Color.white;
        }

        private static float DistanceToPolygon(List<Vector2> polygon, float offsetX, float offsetZ)
        {
            var best = float.MaxValue;
            var count = polygon.Count;
            for (var i = 0; i < count; i++)
            {
                var j = (i + 1) % count;
                var ax = polygon[i].x + offsetX;
                var az = polygon[i].y + offsetZ;
                var bx = polygon[j].x + offsetX;
                var bz = polygon[j].y + offsetZ;
                var abx = bx - ax;
                var abz = bz - az;
                var len2 = abx * abx + abz * abz;
                var t = len2 > 1e-6f ? Mathf.Clamp01(((frameCamX - ax) * abx + (frameCamZ - az) * abz) / len2) : 0f;
                var dx = frameCamX - (ax + abx * t);
                var dz = frameCamZ - (az + abz * t);
                var d = dx * dx + dz * dz;
                if (d < best) best = d;
            }
            return best >= float.MaxValue ? float.MaxValue : Mathf.Sqrt(best);
        }

        /// <summary>host 与参与邻居共用同一资格口径：有效、非 pocket、非 Space、1.7 根地表层、非 disableSkyLighting、有 SkyManager。</summary>
        private static bool IsEligibleSkyMap(Map map)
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
                if (map.Biome != null && map.Biome.disableSkyLighting) return false;
                if (map.skyManager == null) return false;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool EndlessHorizonActive
        {
            get
            {
                try
                {
                    if (ModsConfig.IsActive(EndlessHorizonPackageId)) return true;
                }
                catch
                {
                    // 模组列表都读不到时按“EH 在场”处理：宁可退回上游，也绝不重复染色。
                    return true;
                }
                return EndlessHorizonCompatReady;
            }
        }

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
                    compatReady = false;
                }
                return compatReady;
            }
        }
    }
}
