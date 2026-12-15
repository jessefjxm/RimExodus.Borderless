using System.Collections.Generic;
using RimExodus;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// native 天色网格：把视野切成 8 格网格，顶点色按到各图多边形的距离混合该图 sky。
    ///
    /// 2026-12-12 从 RE 移回 Borderless。只依赖 RE 公开面：
    /// - `SeamlessTileGraph.PopulateNeighbors`
    /// - `SeamlessPolygonGeometry.BuildPolygonVertices` / `ContainsPointAt`
    /// - `SeamlessViewProjection.TryProject`（link.offset）
    /// - `SeamlessDormancyManager.IsDormant` / `IncrementalMapGenerator.IsGenerating`
    ///
    /// 全视野网格直接覆盖 host + 参与的有效邻居，是这一组可见地图的唯一色彩通道：
    /// **所有地图**（含 host）的 `SectionLayer_LightingOverlay` 都由视觉单 owner 换成 glow-only 材质，
    /// 不是 host 保留完整光照；本网格避免每图各染一层造成 double tint。
    ///
    /// 门控（2026-12-15，见 <see cref="NativeSkyGate"/>）：EH 激活、1.7 下 host 或任一参与邻居
    /// `!IsRootSurface`（如 GravTide 海底图）、host pocket/无效/非根/Space 时 `Build` 返回 false，
    /// 整组关闭（不提交网格，`Patch_NativeVisualOwner` 也不接管），退回上游/原版路径。
    /// 跨 biome 混合、24 格融合带、8 格步长与缓存逻辑保持不变。
    ///
    /// 同帧一致性：`Build` 成功 + `Patch_NativeSkyTint` 真正 `DrawMesh` 提交后调用
    /// <see cref="MarkActive"/> 记录 `activeFrame` 与网格实际覆盖的图集合；
    /// `Patch_NativeVisualOwner` 仅在 `activeFrame == Time.frameCount` 且当前图层 map 属于该集合时
    /// 才剥离/跳过原版天空，否则一律放行（Build 失败/未提交时旧帧号不匹配，自然退回原版）。
    /// </summary>
    internal static class NativeSkyMesh
    {
        private const float GridStep = 8f;
        private const float BlendWidth = 24f;

        private struct MapEntry
        {
            internal readonly Map map;
            internal readonly List<Vector2> polygon;
            internal readonly Color sky;
            internal readonly Vector2 offset;

            internal MapEntry(Map map, List<Vector2> polygon, Color sky, Vector2 offset)
            {
                this.map = map;
                this.polygon = polygon;
                this.sky = sky;
                this.offset = offset;
            }
        }

        private static readonly List<SeamlessTileGraph.NeighborInfo> neighbors =
            new List<SeamlessTileGraph.NeighborInfo>();
        private static readonly List<MapEntry> maps = new List<MapEntry>();
        private static readonly List<Vector3> verts = new List<Vector3>();
        private static readonly List<Color32> vertexColors = new List<Color32>();
        private static readonly List<int> tris = new List<int>();
        private static readonly Dictionary<int, (int tile, int size, List<Vector2> polygon)> polygonCache =
            new Dictionary<int, (int, int, List<Vector2>)>();

        private static Mesh mesh;
        private static int lastGeometrySignature;
        private static int lastColorFrame = -9999;
        private static bool cacheValid;

        private static int activeFrame = -1;
        private static Map activeHost;
        private static readonly HashSet<int> activeMapIds = new HashSet<int>();

        internal static Mesh Mesh => mesh;

        /// <summary>
        /// 本帧网格已实际提交后由 <see cref="Patch_NativeSkyTint"/> 调用：记录帧号与网格实际覆盖的
        /// 地图集合（host + 参与网格的邻居）。只有该集合内的地图在本帧才会被视觉单 owner 接管；
        /// 任何 Build 失败/门控关闭/未提交都不会刷新 activeFrame，`Patch_NativeVisualOwner` 放行原版。
        /// </summary>
        internal static void MarkActive(Map hostMap)
        {
            activeFrame = -1;
            activeHost = null;
            activeMapIds.Clear();
            try
            {
                if (hostMap == null || hostMap.Disposed) return;
                // 缓存命中时 maps 保留上一次成功构建的条目，必须与 host 对应；拿不准就不接管。
                if (maps.Count == 0 || !ReferenceEquals(maps[0].map, hostMap)) return;
                for (var i = 0; i < maps.Count; i++)
                {
                    var map = maps[i].map;
                    if (map == null || map.Disposed) continue;
                    activeMapIds.Add(map.uniqueID);
                }
                if (activeMapIds.Count == 0) return;
                activeHost = hostMap;
                activeFrame = Time.frameCount;
            }
            catch
            {
                activeFrame = -1;
                activeHost = null;
                activeMapIds.Clear();
            }
        }

        /// <summary>本帧是否已成功提交天空网格（activeFrame == Time.frameCount）。</summary>
        internal static bool ActiveThisFrame
        {
            get
            {
                try
                {
                    return activeFrame == Time.frameCount && activeHost != null;
                }
                catch
                {
                    return false;
                }
            }
        }

        /// <summary>当前帧该 map 是否属于已提交天空网格的覆盖图（host 或参与邻居）。</summary>
        internal static bool IsActiveMapForCurrentFrame(Map map)
        {
            try
            {
                if (map == null || map.Disposed) return false;
                if (activeFrame != Time.frameCount || activeHost == null) return false;
                return activeMapIds.Contains(map.uniqueID);
            }
            catch
            {
                return false;
            }
        }

        internal static bool Build(Map hostMap)
        {
            if (hostMap == null || hostMap.Disposed) return false;
            // EH 激活 / host 非根层 / pocket / 无效 tile / Space → 整组关闭（见 NativeSkyGate）。
            if (!NativeSkyGate.CanOwnNativeSky(hostMap)) return false;
            if (!DebugViewSettings.drawLightingOverlay) return false;

            var driver = Find.CameraDriver;
            if (driver == null) return false;

            if (mesh == null)
            {
                mesh = new Mesh { name = "RimExodusBorderless_NativeSkyTint" };
                mesh.MarkDynamic();
            }

            neighbors.Clear();
            SeamlessTileGraph.PopulateNeighbors(hostMap, neighbors);
            for (var i = 0; i < neighbors.Count; i++)
            {
                var neighbor = neighbors[i];
                if (neighbor.map == null || neighbor.map.Disposed) continue;
                // 参与网格的任一有效邻居都必须是非 pocket/Space 的根地表图（1.7 IsRootSurface）；
                // 任一不满足就整组关闭，绝不把非根层图混进 root 多边形。
                if (!NativeSkyGate.IsEligibleSkyMap(neighbor.map)) return false;
#if RIMWORLD_1_7
                if (neighbor.map.Tile.Layer != hostMap.Tile.Layer) return false;
#endif
            }

            var view = driver.CurrentViewRect;
            var signature = GeometrySignature(hostMap, view);
            if (cacheValid && signature == lastGeometrySignature && mesh != null
                && Time.frameCount - lastColorFrame < 30)
                return true;

            var hostPoly = PolygonOf(hostMap);
            if (hostPoly == null || hostPoly.Count < 3) return false;

            // 只有确定要重建时才清空 maps：缓存命中时保留上次成功构建的图集合，
            // 供 MarkActive 记录 Mesh 实际覆盖的 host/邻居（不要提前 Clear）。
            maps.Clear();
            maps.Add(new MapEntry(hostMap, hostPoly, SkyOf(hostMap), Vector2.zero));

            for (var i = 0; i < neighbors.Count; i++)
            {
                var neighbor = neighbors[i];
                if (neighbor.map == null || neighbor.map.Disposed) continue;
                if (SeamlessDormancyManager.IsDormant(neighbor.map)) continue;
                if (IncrementalMapGenerator.IsGenerating(neighbor.map)) continue;
                if (!SeamlessViewProjection.TryProject(neighbor.map, Vector3.zero, hostMap, out var projected))
                    continue;
                var polygon = PolygonOf(neighbor.map);
                if (polygon == null || polygon.Count < 3) continue;
                maps.Add(new MapEntry(neighbor.map, polygon, SkyOf(neighbor.map),
                    new Vector2(projected.x, projected.z)));
            }

            var raw = view;
            var marginX = 8;
            var marginZ = 8;
            var minX = (float)raw.minX - marginX;
            var maxX = (float)raw.maxX + marginX;
            var minZ = (float)raw.minZ - marginZ;
            var maxZ = (float)raw.maxZ + marginZ;
            var y = AltitudeLayer.LightingOverlay.AltitudeFor();

            var cols = Mathf.Clamp(Mathf.CeilToInt((maxX - minX) / GridStep), 1, 512);
            var rows = Mathf.Clamp(Mathf.CeilToInt((maxZ - minZ) / GridStep), 1, 512);
            var stepX = (maxX - minX) / cols;
            var stepZ = (maxZ - minZ) / rows;

            verts.Clear();
            vertexColors.Clear();
            tris.Clear();
            for (var r = 0; r <= rows; r++)
            {
                var z = minZ + r * stepZ;
                for (var c = 0; c <= cols; c++)
                {
                    var x = minX + c * stepX;
                    verts.Add(new Vector3(x, y, z));
                    vertexColors.Add(SkyAt(new Vector2(x, z)));
                }
            }

            for (var r = 0; r < rows; r++)
            {
                for (var c = 0; c < cols; c++)
                {
                    var i0 = r * (cols + 1) + c;
                    var i1 = i0 + 1;
                    var i2 = i0 + cols + 1;
                    var i3 = i2 + 1;
                    tris.Add(i0); tris.Add(i2); tris.Add(i3);
                    tris.Add(i0); tris.Add(i3); tris.Add(i1);
                }
            }

            var colors = new Color32[verts.Count];
            for (var i = 0; i < colors.Length; i++) colors[i] = vertexColors[i];

            mesh.Clear();
            mesh.SetVertices(verts);
            mesh.colors32 = colors;
            mesh.SetTriangles(tris, 0);
            mesh.RecalculateBounds();
            lastGeometrySignature = signature;
            lastColorFrame = Time.frameCount;
            cacheValid = true;
            return true;
        }

        private static int GeometrySignature(Map hostMap, CellRect view)
        {
            unchecked
            {
                var hash = 17;
                hash = hash * 31 + hostMap.uniqueID;
                hash = hash * 31 + hostMap.Tile.tileId;
                hash = hash * 31 + hostMap.Size.x;
                hash = hash * 31 + view.minX;
                hash = hash * 31 + view.minZ;
                hash = hash * 31 + view.Width;
                hash = hash * 31 + view.Height;
                for (var i = 0; i < neighbors.Count; i++)
                {
                    var map = neighbors[i].map;
                    if (map == null || map.Disposed) continue;
                    if (SeamlessDormancyManager.IsDormant(map)) continue;
                    if (IncrementalMapGenerator.IsGenerating(map)) continue;
                    hash = hash * 31 + map.uniqueID;
                    hash = hash * 31 + map.Tile.tileId;
                    hash = hash * 31 + map.Size.x;
                }
                return hash;
            }
        }

        private static List<Vector2> PolygonOf(Map map)
        {
            if (map == null || map.Disposed) return null;
            var tile = map.Tile;
            if (!tile.Valid) return null;
            var size = map.Size.x;
            if (polygonCache.TryGetValue(map.uniqueID, out var cached) && cached.tile == tile.tileId && cached.size == size)
                return cached.polygon;

            var polygon = SeamlessPolygonGeometry.BuildPolygonVertices(tile.tileId, size);
            if (polygon == null || polygon.Count < 3) return null;
            polygonCache[map.uniqueID] = (tile.tileId, size, polygon);
            return polygon;
        }

        private static Color SkyOf(Map map)
        {
            if (map == null || map.Disposed) return Color.white;
            if (map.Biome != null && map.Biome.disableSkyLighting) return Color.white;
            return map.skyManager != null ? map.skyManager.CurSky.colors.sky : Color.white;
        }

        private static Color SkyAt(Vector2 p)
        {
            if (maps.Count == 0) return Color.white;
            var r = 0f; var g = 0f; var b = 0f; var sum = 0f;
            var nearest = float.MaxValue;
            var nearestSky = maps[0].sky;
            for (var i = 0; i < maps.Count; i++)
            {
                var entry = maps[i];
                var local = p - entry.offset;
                var inside = SeamlessPolygonGeometry.ContainsPointAt(entry.polygon, local.x, local.y);
                var d = inside ? 0f : DistanceToPolygon(p, entry.polygon, entry.offset);
                if (d < nearest) { nearest = d; nearestSky = entry.sky; }
                var w = inside ? 1f : Mathf.Max(0f, 1f - d / BlendWidth);
                if (w <= 0f) continue;
                r += entry.sky.r * w; g += entry.sky.g * w; b += entry.sky.b * w; sum += w;
            }

            if (sum <= 1e-5f) return nearestSky;
            return new Color(r / sum, g / sum, b / sum, 1f);
        }

        private static float DistanceToPolygon(Vector2 p, List<Vector2> polygon, Vector2 offset)
        {
            var best = float.MaxValue;
            for (var i = 0; i < polygon.Count; i++)
            {
                var j = (i + 1) % polygon.Count;
                var a = new Vector2(polygon[i].x + offset.x, polygon[i].y + offset.y);
                var b = new Vector2(polygon[j].x + offset.x, polygon[j].y + offset.y);
                var ab = b - a;
                var len2 = ab.sqrMagnitude;
                var t = len2 > 1e-6f ? Mathf.Clamp01(Vector2.Dot(p - a, ab) / len2) : 0f;
                var d = (p - (a + ab * t)).sqrMagnitude;
                if (d < best) best = d;
            }

            return best >= float.MaxValue ? float.MaxValue : Mathf.Sqrt(best);
        }
    }
}
