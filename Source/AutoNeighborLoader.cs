using System.Collections.Generic;
using RimExodus;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 自动生成周边地图（常开，无开关）。
    ///
    /// 语义：每张**有效地图**（有玩家阵营单位 / 玩家家园 / 有居住区格）周围一圈世界邻居，
    /// 如果是**世界里还没有任何 MapParent 的空白地块**，就排队交给 RimExodus 的唯一预加载入口
    /// <see cref="SeamlessTilePreloader.QueuePreload(Map, int, IntVec3?)"/> 分帧生成。
    /// 于是新建存档、读档第一轮就补齐当前地图一圈，单位跨进新地图时补齐那张图的一圈。
    ///
    /// 纪律（与主 mod 的自动邻图生成同口径，见主 mod AGENTS §6）：
    /// - 只补直接世界邻居，不扩散第二圈：邻图没有玩家单位，下一轮不会再触发，不会级联。
    /// - 只补空白地块：休眠图、派系基地、任务地点、营地、封存前哨都有 MapParent，一律跳过
    ///   （既不重复生成，也不唤醒——唤醒入口仍在主 mod 的进图/接缝/距离逻辑里）。
    /// - 失败退避：同一 (源图, 目标地块) 2500 tick 内不重复排队，避免每轮扫描刷进度提示。
    /// - 排队只登记，不生成：`QueuePreload` 由主 mod 的队列消费，忙态自动重排队。
    /// </summary>
    public class BorderlessAutoNeighborLoader : GameComponent
    {
        /// <summary>扫描间隔（ticks）：3 游戏秒。new game / 读档首轮立即跑一次（nextCheckTick 初值 0）。</summary>
        private const int CheckIntervalTicks = 180;

        /// <summary>同一 (源图, 目标地块) 两次尝试之间的最小间隔（ticks）：约 40 游戏秒 @1 倍速。</summary>
        private const int RetryIntervalTicks = 2500;

        private int nextCheckTick;
        private int lastPassTick = -1;

        /// <summary>失败退避表（运行态，不序列化）。key = 源 tileId &lt;&lt; 32 | 目标 tileId。</summary>
        private readonly Dictionary<long, int> nextAttemptTick = new Dictionary<long, int>();

        private static readonly List<PlanetTile> neighborBuffer = new List<PlanetTile>();
        private static readonly List<PlanetTile> ringFrontier = new List<PlanetTile>();
        private static readonly List<PlanetTile> ringNext = new List<PlanetTile>();
        private static readonly HashSet<int> ringSeen = new HashSet<int>();

        /// <summary>单次扫描最多排队多少张（防止 5 环 × 多张有效图时一帧刷出几百个生成任务）。</summary>
        private const int MaxQueuePerPass = 24;

        /// <summary>自动加载环数（0–5）：0 = 不预生成，1 = 旧行为（只补一圈直接邻图）。</summary>
        private static int LoadRing
        {
            get
            {
                var v = BorderlessMod.Settings != null ? BorderlessMod.Settings.autoLoadRing : 1;
                return v < 0 ? 0 : (v > 5 ? 5 : v);
            }
        }

        public BorderlessAutoNeighborLoader(Game game) { }

        public override void ExposeData()
        {
            // 全部是运行态：读档后从首 tick 重新收敛。
            nextCheckTick = 0;
            lastPassTick = -1;
        }

        /// <summary>切图冻结覆盖层（ScreenFreeze）：只在冻结窗口内画上一帧截图。</summary>
        public override void GameComponentOnGUI()
        {
            ScreenFreeze.DrawOnGUI();
        }

        public override void GameComponentTick()
        {
            CameraTestDriver.Tick();
            CameraTestDriver.MaybeSeamLoop();
            CameraTestDriver.MaybeFocusTest();
            CameraTestDriver.MaybeSleepNeighborTest();
            FrameProbe.MaybeTransferTest();
            FrameProbe.MaybeDeathTest();
            if (Current.Game == null || Find.WorldGrid == null || Find.TickManager == null) return;
            var now = Find.TickManager.TicksGame;
            if (now < nextCheckTick) return;
            nextCheckTick = now + CheckIntervalTicks;

            // 新档/读档：TicksGame 回退 ⇒ 上一局的退避表失效，整体清空。
            if (now < lastPassTick) nextAttemptTick.Clear();
            lastPassTick = now;

            try
            {
                EnsureAroundEffectiveMaps(now);
            }
            catch (System.Exception ex)
            {
                Log.ErrorOnce("[RimExodus.Borderless] auto neighbor pass failed: " + ex, 0x0B0D1E01);
            }
        }

        private void EnsureAroundEffectiveMaps(int now)
        {
            var rings = LoadRing;
            if (rings <= 0) return; // 0 = 不预生成，完全交回主 mod

            var maps = Find.Maps;
            var queued = 0;
            for (var i = 0; i < maps.Count && queued < MaxQueuePerPass; i++)
            {
                var map = maps[i];
                if (map == null || map.Disposed || map.IsPocketMap) continue;
                if (!IsEffectiveMap(map)) continue;

                var tile = map.Tile;
                if (!tile.Valid || tile.Layer != Find.WorldGrid.Surface) continue;

                // 从这张有效地图出发做世界网格 BFS，最多 rings 圈；只给"没有 MapParent 的空白地块"排队。
                // 中间经过的图（含敌袭图/前哨）照样允许穿过，因为 BFS 只走地块、不改它们。
                ringSeen.Clear();
                ringSeen.Add(tile.tileId);
                ringFrontier.Clear();
                ringFrontier.Add(tile);
                for (var ring = 1; ring <= rings && queued < MaxQueuePerPass; ring++)
                {
                    ringNext.Clear();
                    for (var f = 0; f < ringFrontier.Count && queued < MaxQueuePerPass; f++)
                    {
                        var from = ringFrontier[f];
                        neighborBuffer.Clear();
                        Find.WorldGrid.GetTileNeighbors(from, neighborBuffer);
                        for (var j = 0; j < neighborBuffer.Count && queued < MaxQueuePerPass; j++)
                        {
                            var target = neighborBuffer[j];
                            if (!target.Valid || !ringSeen.Add(target.tileId)) continue;
                            ringNext.Add(target);

                            // 世界层已有对象（派系基地/任务地点/营地/休眠图/封存前哨）：不生成、不唤醒。
                            if (Find.World.worldObjects.MapParentAt(target) != null) continue;

                            // 退避键用"源有效图 + 目标地块"：同一张空白地块不会被多张源图重复排队。
                            var key = ((long)tile.tileId << 32) | (uint)target.tileId;
                            if (nextAttemptTick.TryGetValue(key, out var retryAt) && now < retryAt) continue;

                            nextAttemptTick[key] = now + RetryIntervalTicks;
                            SeamlessTilePreloader.QueuePreload(map, target.tileId);
                            queued++;
                        }
                    }
                    ringFrontier.Clear();
                    ringFrontier.AddRange(ringNext);
                    if (ringFrontier.Count == 0) break;
                }
            }

            if (queued > 0)
                Log.Message("[RimExodus.Borderless] auto neighbor: queued " + queued
                    + " blank tile(s) via RimExodus preloader (rings=" + rings + ").");
        }

        /// <summary>
        /// 地图是否"有效"——**唯一出处 = 原版/RimExodus 本体口径**（2026-11-30 用户定夺）：
        /// ① 原版家园特权 `Map.IsPlayerHome`（开局家园/定居/逆重飞船降落/建了引力引擎的营地）；
        /// ② 图上有玩家阵营 spawned pawn（与 `RimExodus.SeamlessMapGovernance.HasPlayerPawn` 同口径：
        ///    遍历 `AllPawnsSpawned` 取 `Faction == OfPlayer`）。
        /// 本包不再使用"有居住区格"这类自造启发式——它会和本体对不上：唯一的 pawn 死后，
        /// 本包仍当它有效、本体却已按"无人"处理，两边行为打架。
        ///
        /// 注意：本判定**不含当前地图例外**；"当前地图始终特殊对待"由各消费方各自表达
        /// （相机范围、殖民者栏都显式排除当前地图）。
        /// </summary>
        internal static bool IsEffectiveMap(Map map)
        {
            if (map == null || map.Disposed) return false;
            if (map.IsPlayerHome) return true;
            var player = Faction.OfPlayerSilentFail;
            if (player == null || map.mapPawns == null) return false;
            var pawns = map.mapPawns.AllPawnsSpawned;
            if (pawns == null) return false;
            for (var i = 0; i < pawns.Count; i++)
            {
                var p = pawns[i];
                if (p != null && p.Faction == player) return true;
            }
            return false;
        }

    }
}
