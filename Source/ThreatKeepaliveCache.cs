using System.Collections.Generic;
using RimExodus;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 威胁保活快照的只读桥（bug226）：
    /// - <see cref="IsFocusedMapInSnapshot"/>：当前聚焦 + 非有效 + 在 <see cref="SeamlessDormancyGovernor.ThreatKeepaliveSnapshot"/> 中
    ///   （EnsureRingAwake 用）；
    /// - <see cref="IsMapInSnapshot"/>：任意 map 是否在快照中（AutoNeighborLoader 第二轮用：所有非休眠威胁保活
    ///   非有效图都可作为铺环源，不再要求当前聚焦）。
    ///
    /// Snapshot 每次调用会 new List。本类只服务低频入口（EnsureRingAwake 每 60 帧/切图、
    /// AutoNeighborLoader 每 180 tick），并按渲染帧缓存快照，避免同一帧/同一轮扫描多处重复查询/分配；
    /// 不进入 CameraRange / CameraFocusFollow / CameraFocusFallback 等每帧路径。
    /// </summary>
    internal static class ThreatKeepaliveCache
    {
        private static int cachedFrame = -1;
        private static bool cached;
        private static List<Map> cachedSnapshot;

        /// <summary>map 是否“当前聚焦 + 非有效图 + 在 RE 威胁保活快照中”。</summary>
        internal static bool IsFocusedMapInSnapshot(Map map)
        {
            if (!BorderlessSettings.MasterEnabled) return false;
            if (map == null || map.Disposed) return false;
            if (!LoadWindowGuard.StablePlaying) return false;
            if (Find.CurrentMap != map) return false;
            if (BorderlessAutoNeighborLoader.IsEffectiveMap(map)) return false;
            var list = Snapshot();
            if (list == null) return false;
            for (var i = 0; i < list.Count; i++)
                if (list[i] == map) return true;
            return false;
        }

        /// <summary>
        /// map 是否在 RE 威胁保活快照中（不要求当前聚焦；调用方自行决定是否排除有效图）。
        /// 走同一按帧缓存快照：一轮 AutoNeighborLoader 扫描内多次查询只取一次快照、不重复分配 List。
        /// </summary>
        internal static bool IsMapInSnapshot(Map map)
        {
            if (!BorderlessSettings.MasterEnabled) return false;
            if (map == null || map.Disposed) return false;
            if (!LoadWindowGuard.StablePlaying) return false;
            var list = Snapshot();
            if (list == null) return false;
            for (var i = 0; i < list.Count; i++)
                if (list[i] == map) return true;
            return false;
        }

        private static List<Map> Snapshot()
        {
            var frame = UnityEngine.Time.frameCount;
            if (cached && cachedFrame == frame) return cachedSnapshot;
            var governor = Current.Game != null
                ? Current.Game.GetComponent<SeamlessDormancyGovernor>()
                : null;
            cachedFrame = frame;
            cached = true;
            cachedSnapshot = governor != null ? governor.ThreatKeepaliveSnapshot() : null;
            return cachedSnapshot;
        }

        internal static void ResetForLoad()
        {
            cachedFrame = -1;
            cached = false;
            cachedSnapshot = null;
        }
    }
}
