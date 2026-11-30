using HarmonyLib;
using RimExodus;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 焦点跟着镜头走（用户定夺 2026-11-29）：镜头中心落进另一张**有效地图**的方框时，把 CurrentMap
    /// 切过去，并把镜头平移到新地图坐标系里的同一世界位置。
    ///
    /// 为什么这样就不漏黑：RimExodus 只画**当前地图**的一圈邻图。镜头在 A 图里推到 B 图深处时，
    /// 视野外侧压着"B 的邻图"，那不是 A 的邻图，不会被画（见 SeamlessTileRenderer 只收直接邻居）。
    /// 切到 B 之后，这一圈就变成 B 的邻图，立刻有东西可画——黑色自然消失，不需要改主 mod 的渲染。
    ///
    /// 只在两张图都是有效地图（有玩家单位/家园/居住区）之间切换；镜头中心必须进入对方方框内 6 格以上
    /// （迟滞），避免贴着边界来回跳图。
    /// </summary>
    [HarmonyPatch(typeof(CameraDriver), nameof(CameraDriver.Update))]
    internal static class Patch_CameraFocusFollow
    {
        private static int lastLogTick = -1000;

        /// <summary>
        /// 切图后的静默期：任何来源（本补丁、主 mod 过缝、测试钩子）刚切完图，30 帧内不再改 CurrentMap。
        /// 否则"镜头中心落在重叠区"会让焦点在两张图之间来回弹——每次弹都是一次切图，
        /// 也就是每弹一次闪一帧（2026-11-29 实测：camtest 切到 map4 后立刻被弹回 map0，
        /// 渲染探针里 map4 的渲染器一次都没被调用）。
        /// </summary>
        private static int suppressUntilFrame;

        /// <summary>回切冷却：刚离开的图在 N 帧内不再被自动切回（pawn 过缝后镜头停在缝上时会触发回切，
        /// 回切 = 再切一次图 = 用户看到的"过缝闪一下"）。</summary>
        private static int lastFromMapId = -1;
        private static int noReturnUntilFrame;
        private const int NoReturnFrames = 90;

        internal static void SuppressFor(int frames = 10)
        {
            suppressUntilFrame = UnityEngine.Time.frameCount + frames;
        }

        /// <summary>
        /// 跨图偏移记忆（2026-11-29 用户实测：同一张图从两侧看坐标差 1 格——主 mod 的邻居偏移是
        /// 按方向各自取整的，`A→B` 与 `B→A` 不一定严格相反）。这里把每一次**实际切图**用到的偏移
        /// 记下来（含反向），下次同方向往返直接复用，保证镜头来回切换不会漂 1 格。
        /// </summary>
        private static readonly System.Collections.Generic.Dictionary<long, Vector3> pairOffset
            = new System.Collections.Generic.Dictionary<long, Vector3>();

        private static long PairKey(int from, int to) => ((long)from << 32) | (uint)to;

        private static void Postfix(CameraDriver __instance)
        {
            if (__instance == null || Current.Game == null) return;
            if (UnityEngine.Time.frameCount < suppressUntilFrame) return;
            if (!CameraRange.Enabled || !CameraPan.Ready) return;
            var current = Find.CurrentMap;
            if (current == null || current.Disposed) return;

            var pos = CameraPan.RootPosition(__instance);
            if (!CameraRange.TryFindValidMapAt(pos, current, out var target)) return;
            if (target == null || target == current) return;

            if (target.uniqueID == lastFromMapId && UnityEngine.Time.frameCount < noReturnUntilFrame)
                return;

            var key = PairKey(current.uniqueID, target.uniqueID);
            Vector3 delta;
            if (pairOffset.TryGetValue(key, out var remembered))
            {
                delta = remembered;
            }
            else
            {
                if (!SeamlessViewProjection.TryProject(current,
                        new IntVec3(Mathf.RoundToInt(pos.x), 0, Mathf.RoundToInt(pos.z)), target, out var projected))
                    return;
                delta = new Vector3(projected.x, 0f, projected.z) - new Vector3(pos.x, 0f, pos.z);
                pairOffset[key] = delta;
                pairOffset[PairKey(target.uniqueID, current.uniqueID)] = -delta;
            }

            var newPos = new Vector3(pos.x + delta.x, 0f, pos.z + delta.z);
            var size = __instance.RootSize;
            var oldId = current.uniqueID;
            SuppressFor(10);
            lastFromMapId = current.uniqueID;
            noReturnUntilFrame = UnityEngine.Time.frameCount + NoReturnFrames;
            Current.Game.CurrentMap = target;
            __instance.SetRootPosAndSize(newPos, size);
            CameraPan.ApplyToTransform(__instance);
            CameraPan.InvalidateViewRect();

            if (CameraRange.ProbeEnabled && Find.TickManager != null
                && Find.TickManager.TicksGame - lastLogTick > 120)
            {
                lastLogTick = Find.TickManager.TicksGame;
                Log.Message("[RimExodus.Borderless] focus follow: map " + oldId + " -> " + target.uniqueID
                    + " pos=(" + newPos.x.ToString("F0") + "," + newPos.z.ToString("F0") + ")");
            }
        }
    }
}
