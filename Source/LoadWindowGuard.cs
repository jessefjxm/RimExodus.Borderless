using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 读档/长事件窗口统一门禁（2026-12-15，bug211 读档竞态）。
    ///
    /// 根因：`CameraDriver.Update` 是 Unity 消息，异步读档（`Game.LoadGame` 在
    /// `LongEventHandler` 后台线程执行）期间主线程仍每帧调用它；而读档线程在
    /// `Map.FinalizeLoading` 里 `RegisterPawn` 注册动物并写 `MapPawns.FactionDictionary`。
    /// 原版 `MapPawns.AssertMainThread()` 在 `LongEventHandler.AnyEventNowOrWaiting` 时
    /// 特意放行非主线程（读档线程），因此两边对 `MapPawns` 懒初始化字典/列表的访问没有互斥；
    /// 主线程任何一次 `mapPawns.SpawnedPawnsInFaction(...)` / `Map.IsPlayerHome` 都可能与读档线程
    /// 并发改坏 `MapPawns`（随后动物 spawn 抛 non-concurrent collections、alert/OnGUI 连锁异常）。
    ///
    /// 规则：Borderless 所有会在 `CameraDriver.Update` / `Game.CurrentMap` setter /
    /// `Game.UpdatePlay` 等入口触碰 Map / MapPawns / Dormancy 的逻辑，都先过
    /// <see cref="StablePlaying"/>：必须主线程、`ProgramState.Playing`、无 LongEventHandler
    /// （等待或排队中的异步/同步长事件都算）、当前 Game/World/TickManager/CurrentMap 已就绪。
    /// 读档/生成期间这些入口只做状态复位（清节流/清旧图缓存），不碰任何 Map；读档事件结束后的
    /// 第一帧它们恢复正常运行并立即补一次邻圈唤醒/Prewarm（见各 ResetForLoad 实现）。
    /// </summary>
    internal static class LoadWindowGuard
    {
        private static int stableCachedFrame = -1;
        private static bool stableCachedValue;

        /// <summary>
        /// 主线程热路径使用的门禁：同一渲染帧内只做一次完整判定，其余调用直接命中缓存。
        /// （Waylith 的帧间隔接近 66fps 上限，帧内 30+ 次完整判定已足够把帧推过 pacing 阈值——
        /// 2026-12-15 双峰回归的教训；读数本身只依赖静态属性，缓存后帧内开销为一次 Time.frameCount 比较。）
        /// </summary>
        internal static bool StablePlaying
        {
            get
            {
                var frame = Time.frameCount;
                if (frame == stableCachedFrame) return stableCachedValue;
                var value = EvaluateStablePlaying();
                stableCachedFrame = frame;
                stableCachedValue = value;
                return value;
            }
        }

        /// <summary>不走帧缓存的门禁：给可能在读档线程/非主线程执行的入口（CurrentMap setter 相关）用。</summary>
        internal static bool EvaluateStablePlaying()
        {
            try
            {
                if (!UnityData.IsInMainThread) return false;
                if (Current.ProgramState != ProgramState.Playing) return false;
                if (LongEventHandler.AnyEventNowOrWaiting) return false;
                if (Current.Game == null) return false;
                if (Find.CurrentMap == null || Find.CurrentMap.Disposed) return false;
                if (Find.World == null || Find.TickManager == null) return false;
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 仅“主线程 + 地图已加载且 ProgramState.Playing”，不要求无 LongEventHandler。
        /// 仅供镜头范围夹取的缓存回退使用（见 CameraDriver.ClampX/Z）：游戏内保存等同步长事件
        /// 排队的瞬间不能让连续镜头退回原版当前图方框；用上一稳定帧的 CameraRange 缓存
        /// （纯数学，不碰 Map/MapPawns）维持原并集夹取。读档/生成期间 ProgramState 不是 Playing，
        /// 且缓存已被复位，仍走原版方框。
        /// </summary>
        internal static bool PlayingLoaded
        {
            get
            {
                try
                {
                    if (!UnityData.IsInMainThread) return false;
                    if (Current.ProgramState != ProgramState.Playing) return false;
                    if (Current.Game == null) return false;
                    if (Find.CurrentMap == null || Find.CurrentMap.Disposed) return false;
                    if (Find.World == null || Find.TickManager == null) return false;
                    return true;
                }
                catch
                {
                    return false;
                }
            }
        }

        /// <summary>
        /// 不稳定帧调用：只在读档/新游戏/菜单阶段（ProgramState != Playing 或 Game 为空）复位
        /// Borderless 的节流/缓存状态。游戏内普通长事件（保存等，ProgramState 仍为 Playing）只跳过
        /// 本帧逻辑，不清运行态，避免改变正常游玩语义。
        /// </summary>
        internal static void NoteUnstableFrame()
        {
            try
            {
                if (Current.Game != null && Current.ProgramState == ProgramState.Playing) return;
                VisibleRingGuard.ResetForLoad();
                ThreatKeepaliveCache.ResetForLoad();
                CameraFocusFallback.ResetForLoad();
                CameraRange.ResetForLoad();
                FrameRepair.ResetForLoad();
                CameraFocusFollow.ResetForLoad();
                SkyTintBlend.ResetForLoad();
            }
            catch
            {
                // 门禁本身绝不抛异常影响主线程；异常时下一帧继续尝试。
            }
        }
    }
}
