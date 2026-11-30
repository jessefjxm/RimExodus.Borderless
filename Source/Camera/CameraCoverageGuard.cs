using System.Collections.Generic;
using RimExodus;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 视野覆盖守卫（2026-11-30，用户提出）：**当前视野四角不一定被"已加载的地图"盖住**。
    ///
    /// 背景：连续摄像头的活动范围是按"地图方框并集"算的（<see cref="CameraRange"/>），但那只约束了
    /// **镜头中心**。屏幕上还能看到 `RootSize × 2` 高、`RootSize × aspect × 2` 宽的范围——在 1080p
    /// （aspect 1.78）横屏、地图六边形又转到某些角度时，四个角里的两个会**刚好越过**所有已加载图拼成的
    /// 多边形，露出黑底（原版那一圈"视野 + 活动范围"正好比已画区域大一点点）。
    ///
    /// 做法：把视野矩形的 9 个采样点（四角 + 四边中点 + 中心）各投到当前地图坐标系里，逐点检查是否
    /// 落在**已渲染地图**（当前图 + RimExodus 正在画的直接邻图）的方框内：
    /// - 全覆盖 ⇒ 什么都不做（绝大多数帧）；
    /// - 有角露出去 ⇒ 先试"把镜头往并集里挪一点"（复用 CameraRange 的夹取），挪完能全覆盖就只挪镜头；
    /// - 挪也不行（视野本身就比已画多边形大）⇒ **二分找最大的可用缩放**，把 RootSize 压到刚好全覆盖，
    ///   最多压到原来的 60%（再小就不值得为两个角牺牲视野，且世界边缘本来就没有邻图）。
    ///
    /// 只在"真的要露黑"时动手，正常帧零开销（一次采样 + 命中即返回）。
    /// </summary>
    internal static class CameraCoverageGuard
    {
        /// <summary>最多缩到原来的多少（防止在世界边缘把镜头压到贴脸）。</summary>
        private const float MinSizeFactor = 0.6f;

        /// <summary>方框内缩容差（格）：接缝两侧有 1–3 格残差，按缩完的方框判定更接近实际像素。</summary>
        private const float RectInset = 2.5f;

        /// <summary>连续多少帧都判定"修不了"才打一条日志（正常游玩零日志）。</summary>
        private const int WarnIntervalFrames = 600;

        /// <summary>允许为"把视野挪回已画区域"而移动镜头的最大距离（格）。超过就改成缩视野。</summary>
        private const float MaxNudgeCells = 24f;

        private struct Rect2
        {
            public float minX, maxX, minZ, maxZ;
            public bool Contains(float x, float z, float inset)
                => x >= minX + inset && x <= maxX - inset && z >= minZ + inset && z <= maxZ - inset;
        }

        private static readonly List<Rect2> drawRects = new List<Rect2>();
        private static int rectFrame = -1;
        private static Map rectMap;
        private static int rectSignature;

        private static int lastLogFrame = -1000;
        private static int lastWarnFrame = -1000;

        internal static bool Enabled
            => BorderlessMod.Settings == null || BorderlessMod.Settings.clampCameraToCoverage;

        /// <summary>`CameraDriver.Update` 之后调用（位置/缩放都已由原版与并集夹取写好）。</summary>
        internal static void Tick(CameraDriver driver)
        {
            if (!Enabled || driver == null || !CameraPan.Ready) return;
            var map = Find.CurrentMap;
            if (map == null || map.Disposed) return;
            var pos = CameraPan.RootPosition(driver);
            var size = driver.RootSize;
            if (size <= 4f) return;

            var aspect = UI.screenHeight > 0 ? (float)UI.screenWidth / UI.screenHeight : 16f / 9f;
            if (Covered(map, pos, size, aspect)) return;

            // 1) 先试"把镜头往内挪一点"：找一张能整个装下视野的图，把中心夹进去。
            //    只在需要的位移不大时采用（不超过 24 格），避免把镜头从玩家眼前拽走。
            if (TryFindFittingNudge(pos, size, aspect, out var nudge))
            {
                Apply(driver, nudge, size);
                LogOnce("coverage clamp: nudged camera " + (nudge - pos).magnitude.ToString("F1")
                    + " cells inward (view corners were outside drawn maps)");
                return;
            }

            // 2) 再试缩视野：二分找"刚好全被盖住"的最大 RootSize。
            var lo = size * MinSizeFactor;
            if (!Covered(map, pos, lo, aspect))
            {
                if (Time.frameCount - lastWarnFrame > WarnIntervalFrames)
                {
                    lastWarnFrame = Time.frameCount;
                    Log.Message("[RimExodus.Borderless] coverage: cannot fit view in drawn maps even at "
                        + lo.ToString("F1") + " (size=" + size.ToString("F1")
                        + " map=" + map.uniqueID + " corner-black unavoidable here)");
                }
                return;
            }
            var a = lo;
            var b = size;
            for (var i = 0; i < 12; i++)
            {
                var mid = (a + b) * 0.5f;
                if (Covered(map, pos, mid, aspect)) a = mid; else b = mid;
            }
            var target = a * 0.995f;
            if (size - target < 0.5f) return; // 差别太小，不值得动
            Apply(driver, pos, target);
            LogOnce("coverage clamp: zoom " + size.ToString("F1") + " -> " + target.ToString("F1")
                + " (view corners outside drawn maps)");
        }

        /// <summary>视野能整个装进"某张已渲染图"时，把镜头中心夹到那张图的可用范围内（取最近）。</summary>
        private static bool TryFindFittingNudge(Vector3 pos, float rootSize, float aspect, out Vector3 result)
        {
            result = pos;
            var halfH = rootSize;
            var halfW = rootSize * aspect;
            var best = float.MaxValue;
            var found = false;
            for (var i = 0; i < drawRects.Count; i++)
            {
                var r = drawRects[i];
                var minX = r.minX + halfW + RectInset;
                var maxX = r.maxX - halfW - RectInset;
                var minZ = r.minZ + halfH + RectInset;
                var maxZ = r.maxZ - halfH - RectInset;
                if (minX > maxX || minZ > maxZ) continue; // 视野比这张图还大，装不下
                var cx = Mathf.Clamp(pos.x, minX, maxX);
                var cz = Mathf.Clamp(pos.z, minZ, maxZ);
                var d = (cx - pos.x) * (cx - pos.x) + (cz - pos.z) * (cz - pos.z);
                if (d >= best) continue;
                best = d;
                result = new Vector3(cx, pos.y, cz);
                found = true;
            }
            return found && best <= MaxNudgeCells * MaxNudgeCells;
        }

        private static void Apply(CameraDriver driver, Vector3 pos, float size)
        {
            driver.SetRootPosAndSize(new Vector3(pos.x, 0f, pos.z), size);
            CameraPan.ApplyToTransform(driver);
            CameraPan.InvalidateViewRect();
        }

        private static void LogOnce(string msg)
        {
            if (Time.frameCount - lastLogFrame < 120) return;
            lastLogFrame = Time.frameCount;
            Log.Message("[RimExodus.Borderless] " + msg);
        }

        /// <summary>视野矩形（含四角/边中点/中心）是否全部落在已渲染地图的方框里。</summary>
        private static bool Covered(Map map, Vector3 pos, float rootSize, float aspect)
        {
            EnsureRects(map);
            if (drawRects.Count == 0) return true; // 拿不到就放行（不接管比乱缩安全）
            var halfH = rootSize;
            var halfW = rootSize * aspect;
            for (var i = -1; i <= 1; i++)
            {
                for (var j = -1; j <= 1; j++)
                {
                    var x = pos.x + i * halfW;
                    var z = pos.z + j * halfH;
                    if (!AnyRectContains(x, z)) return false;
                }
            }
            return true;
        }

        private static bool AnyRectContains(float x, float z)
        {
            for (var i = 0; i < drawRects.Count; i++)
                if (drawRects[i].Contains(x, z, RectInset)) return true;
            return false;
        }

        /// <summary>
        /// 已渲染地图 = 当前图 + RimExodus 正在画的直接邻图（`SeamlessTileGraph.GetAllNeighbors`，
        /// 休眠图不在其中）。按当前图坐标系投影成方框；每帧缓存一次。
        /// </summary>
        private static void EnsureRects(Map map)
        {
            if (rectFrame == Time.frameCount && rectMap == map) return;
            rectFrame = Time.frameCount;
            rectMap = map;
            drawRects.Clear();
            AddRect(map, 0f, 0f);
            List<SeamlessTileGraph.NeighborInfo> neighbors;
            try { neighbors = SeamlessTileGraph.GetAllNeighbors(map); }
            catch { return; }
            if (neighbors == null) return;
            var sig = 17;
            for (var i = 0; i < neighbors.Count; i++)
            {
                var n = neighbors[i];
                if (n.map == null || n.map.Disposed) continue;
                if (!SeamlessViewProjection.TryProject(n.map, IntVec3.Zero, map, out var off)) continue;
                AddRect(n.map, off.x, off.z);
                sig = sig * 31 + n.map.uniqueID;
            }
            rectSignature = sig;
        }

        private static void AddRect(Map m, float ox, float oz)
        {
            drawRects.Add(new Rect2
            {
                minX = ox,
                maxX = ox + m.Size.x,
                minZ = oz,
                maxZ = oz + m.Size.z
            });
        }

        /// <summary>验收用：直接评估"镜头在 pos、缩放 rootSize 时视野是否全被盖住"。</summary>
        internal static bool EvaluateCovered(Vector3 pos, float rootSize)
        {
            var map = Find.CurrentMap;
            if (map == null || map.Disposed) return true;
            var aspect = UI.screenHeight > 0 ? (float)UI.screenWidth / UI.screenHeight : 16f / 9f;
            return Covered(map, pos, rootSize, aspect);
        }

        /// <summary>诊断（-borderlesslog）：当前视野是否被覆盖 + 方框数量。</summary>
        internal static string ProbeString()
        {
            var driver = Find.CameraDriver;
            var map = Find.CurrentMap;
            if (driver == null || map == null) return "n/a";
            EnsureRects(map);
            var aspect = UI.screenHeight > 0 ? (float)UI.screenWidth / UI.screenHeight : 16f / 9f;
            var pos = CameraPan.RootPosition(driver);
            return "covered=" + Covered(map, pos, driver.RootSize, aspect)
                   + " rects=" + drawRects.Count
                   + " size=" + driver.RootSize.ToString("F1")
                   + " aspect=" + aspect.ToString("F2")
                   + " sig=" + rectSignature;
        }
    }
}
