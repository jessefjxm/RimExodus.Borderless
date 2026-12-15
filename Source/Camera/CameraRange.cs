using System.Collections.Generic;
using RimExodus;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 连续摄像头的可活动范围（2026-12-04 与 RimExodus 分支对齐后的实现）。
    ///
    /// 原版 `CameraDriver.Update` 把 `rootPos` 夹在当前地图的 `[2, size-2]` 里。无缝世界里
    /// **有效地图**（家园 / 图上有玩家阵营 pawn）的方框都已经被画进同一坐标系，所以可活动范围就是
    /// 这些方框的并集：每张图贡献自己的 `[2, size-2]` 正方形，按 `SeamlessViewProjection` 平移到
    /// 宿主坐标系。
    ///
    /// 为什么只算**有效地图**（2026-12-03/04 用户两次定案）：
    /// - 一张没人没家的新图周围只有无人邻图时，活动范围必须与纯原版完全一致（就是 `[2,size-2]²`），
    ///   这样周围一圈邻图正好盖住黑底；
    /// - 当前地图若不是有效地图（玩家点进空邻图观察），**不计入范围**：镜头仍夹在最近的有效地图里，
    ///   不会被允许走到无效图四周没生成的地方。
    ///
    /// 夹取形状是**矩形并集**而不是包围盒：包围盒只用来放宽原版 clamp（transpiler 的 Bounds），
    /// 落到并集外的台阶处由 Postfix 夹回最近矩形；不回正、不甩镜头。
    /// </summary>
    internal static class CameraRange
    {
        private struct UnionRect
        {
            public float minX, maxX, minZ, maxZ;
            public bool Contains(float x, float z) => x >= minX && x <= maxX && z >= minZ && z <= maxZ;
        }

        private static readonly List<UnionRect> rects = new List<UnionRect>();
        private static readonly List<UnionRect> pending = new List<UnionRect>();
        private static Map cachedHost;
        private static int cachedSignature = int.MinValue;
        private static int cachedFrame = -1;
        private static bool valid;
        private static float cachedSizeX = 250f;
        private static float cachedSizeZ = 250f;

        /// <summary>点击跨图后短暂免夹窗口（帧号）；避免点击当帧 manualFocus 还未建立时被夹回旧图。</summary>
        internal static int SuppressClampUntilFrame = -1;

        internal static void SuppressClampFor(int frames)
        {
            SuppressClampUntilFrame = Time.frameCount + Mathf.Max(1, frames);
        }

        /// <summary>验收开关：`-borderlesslog` 时打诊断日志（正常游玩零日志）。</summary>
        internal static readonly bool ProbeEnabled = GenCommandLine.CommandLineArgPassed("-borderlesslog");

        internal static float CurrentViewHalfW()
        {
            var d = Find.CameraDriver;
            return d != null ? d.CurrentViewRect.Width * 0.5f : 0f;
        }

        internal static float CurrentViewHalfH()
        {
            var d = Find.CameraDriver;
            return d != null ? d.CurrentViewRect.Height * 0.5f : 0f;
        }

        internal static bool RangeValid => valid;

        internal static int RectCount => rects.Count;

        /// <summary>读档/新游戏窗口清掉旧图缓存与免夹窗口。</summary>
        internal static void ResetForLoad()
        {
            valid = false;
            rects.Clear();
            pending.Clear();
            cachedHost = null;
            cachedSignature = int.MinValue;
            cachedFrame = -1;
            cachedSizeX = 250f;
            cachedSizeZ = 250f;
            SuppressClampUntilFrame = -1;
        }

        /// <summary>连续摄像头是否接管（总开关 + continuousCamera + 当前地图有效 + 相机私有字段可解析）。</summary>
        internal static bool Enabled
        {
            get
            {
                if (!BorderlessSettings.MasterEnabled) return false;
                if (BorderlessMod.Settings != null && !BorderlessMod.Settings.continuousCamera) return false;
                if (Current.Game == null) return false;
                var map = Find.CurrentMap;
                if (map == null || map.Disposed) return false;
                return CameraPan.Ready;
            }
        }

        /// <summary>transpiler 用的包围盒：只用于放宽原版 clamp，真正的形状判定走 <see cref="TryClampIntoUnion"/>。</summary>
        internal static void Bounds(Map host, out float minX, out float maxX, out float minZ, out float maxZ)
        {
            var sizeX = host != null && !host.Disposed ? host.Size.x : 250f;
            var sizeZ = host != null && !host.Disposed ? host.Size.z : 250f;
            Ensure(host);
            if (!valid || rects.Count == 0)
            {
                minX = 2f;
                maxX = sizeX - 2f;
                minZ = 2f;
                maxZ = sizeZ - 2f;
                return;
            }

            var bboxMinX = float.MaxValue;
            var bboxMaxX = float.MinValue;
            var bboxMinZ = float.MaxValue;
            var bboxMaxZ = float.MinValue;
            for (var i = 0; i < rects.Count; i++)
            {
                var r = rects[i];
                if (r.minX < bboxMinX) bboxMinX = r.minX;
                if (r.maxX > bboxMaxX) bboxMaxX = r.maxX;
                if (r.minZ < bboxMinZ) bboxMinZ = r.minZ;
                if (r.maxZ > bboxMaxZ) bboxMaxZ = r.maxZ;
            }

            // 并集必须包含原版矩形：范围只许放宽，不许收窄（收窄会让原版 clamp 把镜头推得更里面）。
            minX = Mathf.Min(2f, bboxMinX);
            maxX = Mathf.Max(sizeX - 2f, bboxMaxX);
            minZ = Mathf.Min(2f, bboxMinZ);
            maxZ = Mathf.Max(sizeZ - 2f, bboxMaxZ);
        }

        /// <summary>
        /// 用上一稳定帧的并集缓存算包围盒（不访问任何 Map/MapPawns），供游戏内长事件排队瞬间的
        /// 镜头夹取兜底；缓存无效时返回 false。
        /// </summary>
        internal static bool TryGetCachedBounds(out float minX, out float maxX, out float minZ, out float maxZ)
        {
            minX = 2f; maxX = cachedSizeX - 2f; minZ = 2f; maxZ = cachedSizeZ - 2f;
            if (!valid || rects.Count == 0) return false;
            var bboxMinX = float.MaxValue;
            var bboxMaxX = float.MinValue;
            var bboxMinZ = float.MaxValue;
            var bboxMaxZ = float.MinValue;
            for (var i = 0; i < rects.Count; i++)
            {
                var r = rects[i];
                if (r.minX < bboxMinX) bboxMinX = r.minX;
                if (r.maxX > bboxMaxX) bboxMaxX = r.maxX;
                if (r.minZ < bboxMinZ) bboxMinZ = r.minZ;
                if (r.maxZ > bboxMaxZ) bboxMaxZ = r.maxZ;
            }
            minX = Mathf.Min(2f, bboxMinX);
            maxX = Mathf.Max(cachedSizeX - 2f, bboxMaxX);
            minZ = Mathf.Min(2f, bboxMinZ);
            maxZ = Mathf.Max(cachedSizeZ - 2f, bboxMaxZ);
            return true;
        }

        internal static string BboxString()
        {
            if (!valid || rects.Count == 0) return "invalid";
            var minX = float.MaxValue;
            var maxX = float.MinValue;
            var minZ = float.MaxValue;
            var maxZ = float.MinValue;
            for (var i = 0; i < rects.Count; i++)
            {
                var r = rects[i];
                if (r.minX < minX) minX = r.minX;
                if (r.maxX > maxX) maxX = r.maxX;
                if (r.minZ < minZ) minZ = r.minZ;
                if (r.maxZ > maxZ) maxZ = r.maxZ;
            }

            return "x[" + minX.ToString("F0") + "," + maxX.ToString("F0")
                   + "] z[" + minZ.ToString("F0") + "," + maxZ.ToString("F0") + "]";
        }

        internal static string FrameString()
            => "host=" + (Find.CurrentMap != null ? Find.CurrentMap.uniqueID.ToString() : "-")
               + " rects=" + rects.Count;

        /// <summary>把越界的镜头位置夹到最近的合法矩形；返回 true = 需要重刷相机变换。</summary>
        internal static bool TryClampIntoUnion(Vector3 pos, out Vector3 clamped)
        {
            clamped = pos;
            // 只有点击当帧的坐标系切换需要免夹（2 帧，见 Patches_ClickCameraPrecision）；**不能**
            // 用 `CameraFocusFollow.ManualFocus` 整段压制：文档规则 2 是"点击进无效图后，镜头活动范围
            // 仍由上一个有效图决定"，manualFocus 只管焦点不自动切走（2026-12-10 bug74：整段压制让
            // 镜头越出有效并集，窗口到期后被强制丢回，单帧跳 29 格）。
            if (Time.frameCount <= SuppressClampUntilFrame) return false;
            Ensure(Find.CurrentMap);
            if (!valid || rects.Count == 0) return false;
            for (var i = 0; i < rects.Count; i++)
                if (rects[i].Contains(pos.x, pos.z))
                    return false;

            var bestDist = float.MaxValue;
            var found = false;
            for (var i = 0; i < rects.Count; i++)
            {
                var r = rects[i];
                var cx = Mathf.Clamp(pos.x, r.minX, r.maxX);
                var cz = Mathf.Clamp(pos.z, r.minZ, r.maxZ);
                var d = (cx - pos.x) * (cx - pos.x) + (cz - pos.z) * (cz - pos.z);
                if (d >= bestDist) continue;
                bestDist = d;
                clamped = new Vector3(cx, pos.y, cz);
                found = true;
            }

            return found;
        }

        /// <summary>
        /// 镜头中心落进另一张**有效地图**的方框时返回它（焦点跟随用）。
        /// 迟滞：镜头中心还在当前图方框内（留 4 格死区）就绝不换图——两张相邻图的方框有约 34 格重叠，
        /// 按"离边框最远"挑会在重叠区里来回弹，每弹一次就是一次切图、闪一帧。
        /// 当前图是**无效图**时不做这个迟滞：规则要求"无效图 → 有效图"必须切，而镜头范围本就夹在
        /// 有效图并集里、中心通常还在无效图方框内，迟滞会把切换永久挡住。
        /// </summary>
        internal static bool TryFindValidMapAt(Vector3 pos, Map host, out Map target)
        {
            target = null;
            if (host == null || host.Disposed) return false;

            // 先看镜头中心是否还在当前图**自己的六边形**里。相邻地图的方框重叠 30–156 格，
            // 用方框会把“进入邻居”一直拖到离开当前方框（用户 2026-12-08 bug41：都过了半个边才切）。
            // 多边形是地图的真实边界；还在当前图里就不换，出了边界才让规则 2.1 接管。
            if (BorderlessAutoNeighborLoader.IsEffectiveMap(host)
                && MapPolygonContains(host, pos.x, pos.z))
                return false;

            for (var i = 0; i < Find.Maps.Count; i++)
            {
                var m = Find.Maps[i];
                if (m == null || m.Disposed || m.IsPocketMap || m == host) continue;
                if (!BorderlessAutoNeighborLoader.IsEffectiveMap(m)) continue;
                if (!m.Tile.Valid || m.Tile.Layer != host.Tile.Layer) continue;
                if (!SeamlessViewProjection.TryProject(m, Vector3.zero, host, out var offset)) continue;
                if (!MapPolygonContains(m, pos.x - offset.x, pos.z - offset.z)) continue;
                target = m;
                return true;
            }

            return false;
        }

        private static bool MapPolygonContains(Map map, float x, float z)
        {
            try
            {
                var polygon = SeamlessPolygonGeometry.BuildPolygonVertices(map.Tile.tileId, map.Size.x);
                return SeamlessPolygonGeometry.ContainsPointAt(polygon, x, z);
            }
            catch
            {
                return false;
            }
        }

        // ------------------------------------------------------------------ 重建

        /// <summary>
        /// 每帧最多重建一次；签名 = 有效地图集合（uniqueID + tile + 舍入后的平移）。
        /// 平移用 `SeamlessViewProjection` 的浮点结果：legacy/native 两条后端都经同一入口。
        /// </summary>
        private static void Ensure(Map host)
        {
            if (host == null || host.Disposed || !host.Tile.Valid)
            {
                valid = false;
                rects.Clear();
                cachedHost = null;
                cachedSignature = int.MinValue;
                cachedFrame = -1;
                return;
            }

            if (cachedFrame == Time.frameCount && cachedHost == host)
            {
                return;
            }

            pending.Clear();
            var signature = 17;
            for (var i = 0; i < Find.Maps.Count; i++)
            {
                var m = Find.Maps[i];
                if (m == null || m.Disposed || m.IsPocketMap) continue;
                // 只有有效地图（家园 / 有玩家 pawn）进入活动范围。当前地图若是无效邻图，焦点可以
                // 停在它上面（看接缝附近的生物/物体），但镜头仍夹在最近的有效地图里。
                if (!BorderlessAutoNeighborLoader.IsEffectiveMap(m)) continue;
                if (!m.Tile.Valid || m.Tile.Layer != host.Tile.Layer) continue;

                float ox = 0f, oz = 0f;
                if (m != host)
                {
                    if (!SeamlessViewProjection.TryProject(m, Vector3.zero, host, out var off)) continue;
                    ox = off.x;
                    oz = off.z;
                }

                pending.Add(new UnionRect
                {
                    minX = ox + 2f,
                    maxX = ox + m.Size.x - 2f,
                    minZ = oz + 2f,
                    maxZ = oz + m.Size.z - 2f
                });
                signature = signature * 31 + m.uniqueID;
                signature = signature * 31 + m.Tile.tileId;
                signature = signature * 31 + Mathf.RoundToInt(ox * 4f);
                signature = signature * 31 + Mathf.RoundToInt(oz * 4f);
            }

            cachedFrame = Time.frameCount;
            cachedSizeX = host.Size.x;
            cachedSizeZ = host.Size.z;
            if (cachedHost == host && cachedSignature == signature)
            {
                return;
            }
            cachedHost = host;
            cachedSignature = signature;
            rects.Clear();
            rects.AddRange(pending);
            valid = rects.Count > 0;

            if (ProbeEnabled && valid)
                Log.Message("[RimExodus.Borderless] camera range: rects=" + rects.Count
                            + " " + BboxString() + " " + FrameString()
                            + " map=" + host.uniqueID + " tile=" + host.Tile.tileId);
        }
    }
}
