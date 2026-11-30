using System.Collections.Generic;
using RimExodus;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 连续摄像头的可活动范围（2026-11-29，按旧版开发 mod 的"逐图花矩形并集"重写）。
    ///
    /// 原版 `CameraDriver.Update` 把 `rootPos` 夹在当前地图的 `[2, size-2]` 里。RimExodus 会把当前地图
    /// **周围一圈已加载邻图**实时画进当前地图的坐标系里，所以"当前地图 + 一圈邻图"都是已画出来的像素。
    ///
    /// **算法（与旧版 `SeamlessCameraUnion` 同构，只是数据源换成公开 API）**：
    /// 1. "已画出来的图"集合 = 当前地图 + `SeamlessTileGraph.GetAllNeighbors` 返回的**活跃直接邻图**
    ///    （RimExodus 只画当前图的直接邻图，更远的活图**不算**——算进来就会把镜头放进没画的格子）。
    /// 2. 对集合里**每一张图**取它自己 + 它在集合内的世界邻居的六边形凸包（用
    ///    `SeamlessPolygonGeometry.BuildPolygonVertices`，与渲染同一份几何），按"当前视野半宽/半高"腐蚀，
    ///    再取以**该图自己的多边形中心**为锚的最大轴对齐内接矩形。
    /// 3. 所有矩形 + 原版矩形（仅当整块落在腐蚀后的凸包内）求并集 ⇒ 这就是镜头可活动的连续空间。
    ///
    /// 为什么是"逐图"而不是只看当前图（2026-11-29 用户实测"镜头不连续"后的修正）：只看当前图时，
    /// 并集只覆盖"本图 + 外扩一圈"，越过邻图中心就撞墙，看起来还是两张独立的图；逐图取花矩形后，
    /// 相邻几张图的花矩形互相重叠，镜头可以一路越过邻图边界连续平移（与旧版手感一致）。
    ///
    /// 不露虚空的保证来自几何本身：每个矩形都内接在"已画图的六边形并集"腐蚀掉当前视野之后的凸多边形里，
    /// 所以镜头停在该矩形内任意一点时，整个视野都落在画出来的像素上。
    /// </summary>
    internal static class CameraRange
    {
        /// <summary>接缝容差（格）：邻图整数偏移与真实接缝几何之间有残差，靠这层余量兜住细缝。</summary>
        private const float SeamMargin = 3f;

        /// <summary>视野外余量（格）：与 `CameraDriver.CurrentViewRect` 的取整对齐。</summary>
        private const float EdgeMargin = 2f;

        /// <summary>单图矩形的最小半边长（格）：太小的花矩形不参与并集（避免把镜头吸到奇怪的位置）。</summary>
        private const float MinHalfExtent = 24f;

        private struct UnionRect
        {
            public float minX, maxX, minZ, maxZ;
            public bool Contains(float x, float z) => x >= minX && x <= maxX && z >= minZ && z <= maxZ;
        }

        private struct DrawnHex
        {
            public PlanetTile tile;
            public int size;
            public float ox, oz;
            public List<Vector2> verts;
        }

        private static readonly List<UnionRect> rects = new List<UnionRect>();
        private static bool rangeValid;
        private static float bboxMinX, bboxMaxX, bboxMinZ, bboxMaxZ;

        private static int cacheSignature = int.MinValue;
        private static Map cacheMap;
        // 诊断：这一次重建用的基准图/平移量（-borderlesslog 打印）。
        private static int probeRefId = -1;
        private static float probeShiftX, probeShiftZ;
        // 本次重建使用的视野半宽/半高（判定"整个视野都在已画区域内"时要先按它膨胀矩形）。
        private static float curHalfW, curHalfH;

        private static readonly List<DrawnHex> hexes = new List<DrawnHex>();
        private static readonly List<Vector2> points = new List<Vector2>();
        private static readonly List<Vector2> hull = new List<Vector2>();
        private static readonly List<Vector3> planes = new List<Vector3>();
        private static readonly List<PlanetTile> neighborTiles = new List<PlanetTile>();

        /// <summary>验收开关：`-borderlesslog` 时每次重建范围打一行（正常游玩零日志）。</summary>
        internal static readonly bool ProbeEnabled = GenCommandLine.CommandLineArgPassed("-borderlesslog");

        /// <summary>
        /// **基准活动地图**（2026-11-29 用户定夺）：当前地图本身是"有效地图"就用它；否则（点选邻图里的物体
        /// 导致焦点切到无人邻图）改用**最近的、有玩家单位/居住区的直接邻图**作基准——镜头范围按那一套
        /// "活动地图并集"算，再平移到当前地图坐标系。这样焦点切走不会把可移动范围打回 250×250、露出虚空。
        /// 找不到就交还原版。
        /// </summary>
        internal static Map ResolveReferenceMap(Map map)
        {
            if (map == null || map.Disposed) return null;
            if (BorderlessAutoNeighborLoader.IsEffectiveMap(map)) return map;
            try
            {
                var neighbors = SeamlessTileGraph.GetAllNeighbors(map);
                if (neighbors == null) return null;
                for (var i = 0; i < neighbors.Count; i++)
                {
                    var m = neighbors[i].map;
                    if (m != null && !m.Disposed && BorderlessAutoNeighborLoader.IsEffectiveMap(m)) return m;
                }
            }
            catch
            {
                return null;
            }
            return null;
        }

        /// <summary>是否有至少一张有效地图：有就接管（并集里一定包含当前地图或它的邻图）。</summary>
        internal static bool Enabled
        {
            get
            {
                if (Current.Game == null) return false;
                var map = Find.CurrentMap;
                if (map == null || map.Disposed) return false;
                if (BorderlessAutoNeighborLoader.IsEffectiveMap(map)) return true;
                try
                {
                    var neighbors = SeamlessTileGraph.GetAllNeighbors(map);
                    if (neighbors == null) return false;
                    for (var i = 0; i < neighbors.Count; i++)
                    {
                        var m = neighbors[i].map;
                        if (m != null && !m.Disposed && BorderlessAutoNeighborLoader.IsEffectiveMap(m)) return true;
                    }
                }
                catch { }
                return false;
            }
        }

        private static bool HasLoadedNeighbor(Map map)
        {
            try
            {
                var neighbors = SeamlessTileGraph.GetAllNeighbors(map);
                return neighbors != null && neighbors.Count > 0;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>transpiler 用的包围盒（只用于放宽原版 clamp；真正的形状判定走 <see cref="InsideUnion"/>）。</summary>
        internal static void Bounds(Map host, out float minX, out float maxX, out float minZ, out float maxZ)
        {
            var sizeX = host != null ? host.Size.x : 250f;
            var sizeZ = host != null ? host.Size.z : 250f;
            EnsureRange(host);
            if (!rangeValid)
            {
                minX = 2f; maxX = sizeX - 2f;
                minZ = 2f; maxZ = sizeZ - 2f;
                return;
            }
            minX = Mathf.Min(2f, bboxMinX);
            maxX = Mathf.Max(sizeX - 2f, bboxMaxX);
            minZ = Mathf.Min(2f, bboxMinZ);
            maxZ = Mathf.Max(sizeZ - 2f, bboxMaxZ);
        }

        /// <summary>验收诊断（-borderlesslog）：当前是否接管、矩形数、包围盒。</summary>
        internal static bool RangeValid => rangeValid;

        internal static int RectCount => rects.Count;

        private static string HexDump()
        {
            var sb = new System.Text.StringBuilder();
            for (var i = 0; i < hexes.Count && i < 10; i++)
            {
                if (i > 0) sb.Append(' ');
                sb.Append(hexes[i].tile.tileId).Append(':')
                  .Append(hexes[i].ox.ToString("F0")).Append(',').Append(hexes[i].oz.ToString("F0"));
            }
            return sb.ToString();
        }

        internal static string FrameString()
            => "host=" + (Find.CurrentMap != null ? Find.CurrentMap.uniqueID.ToString() : "-")
               + " ref=" + probeRefId
               + " shift=(" + probeShiftX.ToString("F0") + "," + probeShiftZ.ToString("F0") + ")";

        internal static string BboxString()
            => rangeValid
                ? "x[" + bboxMinX.ToString("F0") + "," + bboxMaxX.ToString("F0") + "] z[" + bboxMinZ.ToString("F0") + "," + bboxMaxZ.ToString("F0") + "]"
                : "invalid";

        internal static bool InsideUnion(Vector3 pos)
        {
            EnsureRange(Find.CurrentMap);
            if (!rangeValid) return true;
            for (var i = 0; i < rects.Count; i++)
                if (rects[i].Contains(pos.x, pos.z)) return true;
            return false;
        }

        /// <summary>
        /// 镜头中心落在哪张**有效地图**的方框里（用于"焦点跟着镜头走"）。
        /// 只有整张图在有效集合里、且点落在它 [2,size-2] 内并留出边距时才算命中，避免边界来回跳图。
        /// </summary>
        internal static bool TryFindValidMapAt(Vector3 pos, Map host, out Map target)
        {
            target = null;
            if (host == null || host.Disposed) return false;

            // 真·迟滞：只要镜头中心还在**当前图的方框内**（留 2 格内边距）就绝不换图。
            // 两张相邻图的方框有约 34 格重叠，按"离边框最远"挑会在重叠区里来回弹，
            // 每弹一次就是一次切图、闪一帧（2026-11-29 实测）。
            if (BorderlessAutoNeighborLoader.IsEffectiveMap(host))
            {
                // 小死区（4 格）：镜头只要越过边界一小段就允许换图（用户要求恢复原来的手感），
                // 防"切过去又弹回来"改由 Patch_CameraFocusFollow 的"回切冷却"负责。
                const float keep = 4f;
                if (pos.x >= -keep && pos.x <= host.Size.x + keep
                    && pos.z >= -keep && pos.z <= host.Size.z + keep)
                    return false;
            }

            var bestMargin = float.MinValue;
            for (var i = 0; i < Find.Maps.Count; i++)
            {
                var m = Find.Maps[i];
                if (m == null || m.Disposed || m.IsPocketMap) continue;
                if (m.Tile.Layer != host.Tile.Layer) continue;
                if (!BorderlessAutoNeighborLoader.IsEffectiveMap(m)) continue;
                var ox = 0f;
                var oz = 0f;
                if (m != host)
                {
                    if (!SeamlessViewProjection.TryProject(m, IntVec3.Zero, host, out var off)) continue;
                    ox = off.x;
                    oz = off.z;
                }
                var minX = ox + 2f;
                var maxX = ox + m.Size.x - 2f;
                var minZ = oz + 2f;
                var maxZ = oz + m.Size.z - 2f;
                if (pos.x < minX || pos.x > maxX || pos.z < minZ || pos.z > maxZ) continue;
                // 命中的是"离边框最远"的那张（重叠区里选更深入的那个），并留 6 格迟滞。
                var margin = Mathf.Min(Mathf.Min(pos.x - minX, maxX - pos.x), Mathf.Min(pos.z - minZ, maxZ - pos.z));
                if (margin < 6f) continue;
                if (margin <= bestMargin) continue;
                bestMargin = margin;
                target = m;
            }
            return target != null && target != host;
        }

        /// <summary>把越界的镜头位置夹到最近的合法矩形；返回 true = 需要重刷相机变换。</summary>
        internal static bool TryClampIntoUnion(Vector3 pos, out Vector3 clamped)
        {
            clamped = pos;
            EnsureRange(Find.CurrentMap);
            if (!rangeValid || rects.Count == 0) return false;
            for (var i = 0; i < rects.Count; i++)
                if (rects[i].Contains(pos.x, pos.z)) return false;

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

        // ------------------------------------------------------------------ 重建

        private static void EnsureRange(Map host)
        {
            if (host == null || host.Disposed) { rangeValid = false; return; }

            var halfW = CurrentViewHalfW() + EdgeMargin + SeamMargin;
            var halfH = CurrentViewHalfH() + EdgeMargin + SeamMargin;
            if (halfW < 6f || halfH < 6f) { rangeValid = false; return; }

            // 量化到 4 格：缩放动画期间不必每帧重建。
            halfW = Mathf.Ceil(halfW / 4f) * 4f;
            halfH = Mathf.Ceil(halfH / 4f) * 4f;

            // ===== 纯矩形合并（用户定夺 2026-11-29，示意图 1/2）=====
            // 每张地图的"镜头中心可移动范围"就是它自己的 [2, size-2] 正方形（与原生 clamp 同口径）。
            // 叠加相邻地图时，把**所有已加载地图的正方形**并起来即可——不涉及六边形、不涉及凸包、
            // 不需要按视野腐蚀。例：0..250 的图 + 正南 0..500 的图 ⇒ 中心范围 0..250 × 0..500。
            if (Find.CurrentMap == null) { rangeValid = false; return; }
            if (!TryCollectHexes(host, out var signature))
            {
                rangeValid = false;
                cacheMap = host;
                cacheSignature = signature;
                return;
            }
            if (cacheMap == host && cacheSignature == signature) return;
            cacheMap = host;
            cacheSignature = signature;
            rects.Clear();
            for (var i = 0; i < hexes.Count; i++)
            {
                var hex = hexes[i];
                if (hex.size <= 0) continue;
                rects.Add(new UnionRect
                {
                    minX = hex.ox + 2f,
                    maxX = hex.ox + hex.size - 2f,
                    minZ = hex.oz + 2f,
                    maxZ = hex.oz + hex.size - 2f
                });
            }

            if (rects.Count == 0) return;

            bboxMinX = bboxMinZ = float.MaxValue;
            bboxMaxX = bboxMaxZ = float.MinValue;
            for (var i = 0; i < rects.Count; i++)
            {
                var r = rects[i];
                if (r.minX < bboxMinX) bboxMinX = r.minX;
                if (r.maxX > bboxMaxX) bboxMaxX = r.maxX;
                if (r.minZ < bboxMinZ) bboxMinZ = r.minZ;
                if (r.maxZ > bboxMaxZ) bboxMaxZ = r.maxZ;
            }
            rangeValid = true;

            if (ProbeEnabled)
                Log.Message("[RimExodus.Borderless] camera range: hexes=" + hexes.Count
                    + " rects=" + rects.Count
                    + " union x=[" + bboxMinX.ToString("F0") + "," + bboxMaxX.ToString("F0")
                    + "] z=[" + bboxMinZ.ToString("F0") + "," + bboxMaxZ.ToString("F0")
                    + "] viewHalf=(" + halfW.ToString("F0") + "," + halfH.ToString("F0") + ")"
                    + " " + FrameString() + " map=" + host.uniqueID + " tile=" + host.Tile.tileId
                    + " hexdump=" + HexDump());
        }

        /// <summary>
        /// 参与合并的地图 = **有效地图**：有玩家阵营 pawn / 玩家家园 / 有居住区格（用户定夺 2026-11-29）。
        /// 每张贡献它自己的 [2, size-2] 正方形（原生 clamp 同一口径），全部并集就是镜头中心活动范围。
        ///
        /// 判据（用户给的验收标准）：**一张没人没家的随机新地图、周围只有无人邻图时，活动范围必须
        /// 与纯原版完全一致**（就是 [2,size-2]²）——这样周围一圈邻图正好盖住黑底。只有当你真的
        /// 拥有第二张有效地图（走过去之后那张有 pawn，或自己的前哨有居住区）时才向它扩展。
        /// </summary>
        private static bool TryCollectHexes(Map host, out int signature)
        {
            hexes.Clear();
            signature = 17;
            var hostTile = host.Tile;
            if (!hostTile.Valid || Find.WorldGrid == null) return false;

            for (var i = 0; i < Find.Maps.Count; i++)
            {
                var m = Find.Maps[i];
                if (m == null || m.Disposed || m.IsPocketMap) continue;
                if (m.Tile.Layer != hostTile.Layer) continue;
                if (!BorderlessAutoNeighborLoader.IsEffectiveMap(m)) continue;
                float ox = 0f, oz = 0f;
                if (m != host)
                {
                    if (!SeamlessViewProjection.TryProject(m, IntVec3.Zero, host, out var off)) continue;
                    ox = off.x;
                    oz = off.z;
                }
                List<Vector2> verts = null;
                try { verts = SeamlessPolygonGeometry.BuildPolygonVertices(m.Tile.tileId, m.Size.x); } catch { }
                hexes.Add(new DrawnHex { tile = m.Tile, size = m.Size.x, ox = ox, oz = oz, verts = verts });
                signature = signature * 31 + m.Tile.tileId;
            }
            return hexes.Count > 0;
        }

        /// <summary>第 index 张图的花：它自己 + 集合内与它世界相邻的图；输出它自己多边形中心的宿主坐标。</summary>
        private static bool BuildFlowerHull(int index, out float anchorX, out float anchorZ)
        {
            points.Clear();
            if (!AppendHex(index, out anchorX, out anchorZ)) return false;

            neighborTiles.Clear();
            Find.WorldGrid.GetTileNeighbors(hexes[index].tile, neighborTiles);
            for (var n = 0; n < neighborTiles.Count; n++)
            {
                var want = neighborTiles[n];
                if (!want.Valid) continue;
                for (var j = 0; j < hexes.Count; j++)
                {
                    if (j == index || hexes[j].tile != want) continue;
                    if (AppendHex(j, out _, out _)) break;
                }
            }
            return points.Count >= 3;
        }

        private static bool AppendHex(int index, out float cx, out float cz)
        {
            cx = cz = 0f;
            var hex = hexes[index];
            List<Vector2> verts;
            try
            {
                verts = SeamlessPolygonGeometry.BuildPolygonVertices(hex.tile.tileId, hex.size);
            }
            catch
            {
                return false;
            }
            if (verts == null || verts.Count < 3) return false;
            for (var k = 0; k < verts.Count; k++)
            {
                var v = new Vector2(verts[k].x + hex.ox, verts[k].y + hex.oz);
                points.Add(v);
                cx += v.x;
                cz += v.y;
            }
            cx /= verts.Count;
            cz /= verts.Count;
            return true;
        }

        /// <summary>矩形边界是否整个落在"已画六边形并集"里（20 点采样）。</summary>
        private static bool RectBoundaryInside(float cx, float cz, float hx, float hz)
        {
            const int steps = 20;
            for (var i = 0; i <= steps; i++)
            {
                var t = -1f + 2f * i / steps;
                if (!AnyHexContains(cx + t * hx, cz - hz)) return false;
                if (!AnyHexContains(cx + t * hx, cz + hz)) return false;
                if (!AnyHexContains(cx - hx, cz + t * hz)) return false;
                if (!AnyHexContains(cx + hx, cz + t * hz)) return false;
            }
            return true;
        }

        private static bool AnyHexContains(float px, float pz)
        {
            for (var i = 0; i < hexes.Count; i++)
            {
                var hex = hexes[i];
                if (hex.verts == null) continue;
                try
                {
                    if (SeamlessPolygonGeometry.ContainsPointAt(hex.verts, px - hex.ox, pz - hex.oz)) return true;
                }
                catch { }
            }
            return false;
        }

        /// <summary>二分：固定另一轴，求"矩形边界仍在已画区域内"的最大半边长。</summary>
        private static float SearchHalf(float cx, float cz, float other, bool isX)
        {
            var lo = 0f;
            var hi = 300f;
            for (var i = 0; i < 14; i++)
            {
                var mid = (lo + hi) * 0.5f;
                var inside = isX
                    ? RectBoundaryInside(cx, cz, mid + curHalfW, other + curHalfH)
                    : RectBoundaryInside(cx, cz, other + curHalfW, mid + curHalfH);
                if (inside) lo = mid;
                else hi = mid;
            }
            return lo;
        }

        /// <summary>视野半宽/半高（格）：口径同 `CameraDriver.CurrentViewRect`（RootSize×宽高比 / RootSize）。</summary>
        internal static float CurrentViewHalfW()
        {
            var driver = Find.CameraDriver;
            if (driver == null) return 0f;
            var aspect = UI.screenHeight > 0 ? (float)UI.screenWidth / UI.screenHeight : 1.777f;
            return driver.RootSize * aspect;
        }

        internal static float CurrentViewHalfH()
        {
            var driver = Find.CameraDriver;
            return driver != null ? driver.RootSize : 0f;
        }

        // ------------------------------------------------------------------ 纯几何

        private static bool BuildHull(List<Vector2> input, List<Vector2> output)
        {
            output.Clear();
            if (input.Count < 3) return false;
            var sorted = new List<Vector2>(input);
            sorted.Sort((a, b) => a.x != b.x ? a.x.CompareTo(b.x) : a.y.CompareTo(b.y));
            var h = new List<Vector2>();
            foreach (var p in sorted)
            {
                while (h.Count >= 2 && Cross(h[h.Count - 2], h[h.Count - 1], p) <= 0) h.RemoveAt(h.Count - 1);
                h.Add(p);
            }
            var lower = h.Count + 1;
            for (var i = sorted.Count - 2; i >= 0; i--)
            {
                var p = sorted[i];
                while (h.Count >= lower && Cross(h[h.Count - 2], h[h.Count - 1], p) <= 0) h.RemoveAt(h.Count - 1);
                h.Add(p);
            }
            if (h.Count > 1) h.RemoveAt(h.Count - 1);
            output.AddRange(h);
            return output.Count >= 3;
        }

        private static float Cross(Vector2 o, Vector2 a, Vector2 b)
            => (a.x - o.x) * (b.y - o.y) - (a.y - o.y) * (b.x - o.x);

        /// <summary>凸多边形每条边内移"视野支撑距离"（hw·|nx| + hh·|nz|）⇒ 半平面 nx·x + nz·z ≤ c。</summary>
        private static bool BuildPlanes(List<Vector2> poly, float halfW, float halfH, List<Vector3> outPlanes)
        {
            outPlanes.Clear();
            var n = poly.Count;
            var area2 = 0f;
            for (var i = 0; i < n; i++)
            {
                var a = poly[i];
                var b = poly[(i + 1) % n];
                area2 += a.x * b.y - b.x * a.y;
            }
            if (Mathf.Abs(area2) < 1e-4f) return false;
            var reversed = area2 < 0f;

            var cx = 0f;
            var cz = 0f;
            for (var i = 0; i < n; i++) { cx += poly[i].x; cz += poly[i].y; }
            cx /= n;
            cz /= n;

            for (var i = 0; i < n; i++)
            {
                var a = reversed ? poly[(n - i) % n] : poly[i];
                var b = reversed ? poly[(n - i - 1 + n) % n] : poly[(i + 1) % n];
                var ex = b.x - a.x;
                var ez = b.y - a.y;
                var len = Mathf.Sqrt(ex * ex + ez * ez);
                if (len < 1e-4f) continue;
                var nx = -ez / len;
                var nz = ex / len;
                var c = nx * a.x + nz * a.y;
                if (nx * cx + nz * cz > c) { nx = -nx; nz = -nz; c = -c; }
                c -= halfW * Mathf.Abs(nx) + halfH * Mathf.Abs(nz);
                outPlanes.Add(new Vector3(nx, nz, c));
            }
            return outPlanes.Count >= 3;
        }

        private static void MaxRectAt(List<Vector3> planes, float cx, float cz, out float hx, out float hz)
        {
            var lo = 0f;
            var hi = 4000f;
            for (var i = 0; i < 40; i++)
            {
                var m1 = lo + (hi - lo) / 3f;
                var m2 = hi - (hi - lo) / 3f;
                if (m1 * MaxHalfZ(planes, cx, cz, m1) < m2 * MaxHalfZ(planes, cx, cz, m2)) lo = m1;
                else hi = m2;
            }
            hx = (lo + hi) * 0.5f;
            hz = MaxHalfZ(planes, cx, cz, hx);
        }

        private static float MaxHalfZ(List<Vector3> planes, float cx, float cz, float hx)
        {
            if (hx <= 0f) return 0f;
            if (!RectInside(planes, cx, cz, hx, 0f)) return 0f;
            var lo = 0f;
            var hi = 4000f;
            for (var i = 0; i < 32; i++)
            {
                var mid = (lo + hi) * 0.5f;
                if (RectInside(planes, cx, cz, hx, mid)) lo = mid;
                else hi = mid;
            }
            return lo;
        }

        private static bool RectInside(List<Vector3> planes, float cx, float cz, float hx, float hz)
        {
            for (var i = 0; i < planes.Count; i++)
            {
                var p = planes[i];
                var v = p.x * cx + p.y * cz + hx * Mathf.Abs(p.x) + hz * Mathf.Abs(p.y);
                if (v > p.z + 1e-3f) return false;
            }
            return true;
        }
    }
}
