using System.Collections.Generic;
using RimExodus;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 自动生成周边地图（受总开关与 <see cref="BorderlessSettings.autoLoadRing"/> 门控）。
    ///
    /// 语义：每张**有效地图**（有玩家阵营单位 / 玩家家园）周围 N 圈世界邻居，如果是**世界里还没有
    /// 任何 MapParent 的空白地块**，就排队交给 RimExodus 的唯一预加载入口
    /// <see cref="SeamlessTilePreloader.QueuePreload(Map, int, IntVec3?)"/> 分帧生成。
    ///
    /// 2026-12-04 移植 RE 分支的两处改进：
    /// ① **逐圈推进**：目标地块必须已经贴着某张已加载地图才排队——这样新图生成时总有参考邻图参与
    ///    接缝混合（Borderless v1.0.0 的多环是同一轮全排，参考邻图可能还不存在）。代价是每圈多等约 3 秒。
    /// ② 环数 0 时不扫描（完全交回主 mod 的按需预加载）。
    ///
    /// 纪律：只补空白地块；派系基地/任务地点/营地/休眠图/封存前哨一律跳过（不重复生成、不唤醒）；
    /// 同一 (源图, 目标地块) 失败后 2500 tick 内不重复排队（临时例外源 360 tick 快速重试补丢单）；
    /// 单次扫描最多排队 24 张；排队只登记、不在扫描栈里生成。
    /// </summary>
    public class BorderlessAutoNeighborLoader : GameComponent
    {
        /// <summary>扫描间隔（ticks）：3 游戏秒。新档/读档首轮立即跑一次（nextCheckTick 初值 0）。</summary>
        private const int CheckIntervalTicks = 180;

        /// <summary>同一 (源图, 目标地块) 两次尝试之间的最小间隔（ticks）：约 40 游戏秒 @1 倍速。</summary>
        private const int RetryIntervalTicks = 2500;

        /// <summary>
        /// 临时例外源（非有效威胁保活图）的快速重试间隔（ticks）：约 6 游戏秒 @1 倍速。
        /// RE SeamlessTilePreloader 偶发静默丢弃 pending 请求（不会自动重排队）；用 180 tick 扫描节拍
        /// 持续重发 QueuePreload，直到目标生成出 MapParent（已入队/正在生成时 RE 侧会去重/拒绝重复）。
        /// </summary>
        private const int TempRetryIntervalTicks = 360;

        /// <summary>单次扫描最多排队多少张（防止 5 环 × 多张有效图时一帧刷出几百个生成任务）。</summary>
        private const int MaxQueuePerPass = 24;

        private int nextCheckTick;
        private int lastPassTick = -1;

        /// <summary>
        /// 防套娃（bug226 后续）：记录由“当前聚焦威胁保活临时例外源”排队生成的邻图 tileId。
        /// 这些临时邻图即便之后自带敌人变成威胁保活并被聚焦，也不再作为铺环源继续向外生成；
        /// 必须随存档持久化（读档后仍记住，否则读档即可套娃）。只存 tileId，不存 Map 引用/不改有效图口径。
        /// </summary>
        private List<int> bug226TempGeneratedTiles = new List<int>();

        /// <summary>失败退避表（运行态，不序列化）。key = 源 tileId &lt;&lt; 32 | 目标 tileId。</summary>
        private readonly Dictionary<long, int> nextAttemptTick = new Dictionary<long, int>();

        private static readonly List<PlanetTile> ringNeighbors = new List<PlanetTile>();
        private static readonly List<PlanetTile> ringFrontier = new List<PlanetTile>();
        private static readonly List<PlanetTile> ringNext = new List<PlanetTile>();
        private static readonly HashSet<int> ringSeen = new HashSet<int>();

        /// <summary>**单独**的缓冲区：`HasLoadedWorldNeighbor` 会在 BFS 遍历中途被调用，
        /// 复用 `ringNeighbors` 会把外层正在迭代的列表清掉（RE 分支原版就是这个坑）。</summary>
        private static readonly List<PlanetTile> loadedCheckBuffer = new List<PlanetTile>();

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
            // 运行态：读档后从首 tick 重新收敛。
            nextCheckTick = 0;
            lastPassTick = -1;
            // 防套娃标记跨档保留（tileId 列表；旧档无此节点时归一为空表）。
            Scribe_Collections.Look(ref bug226TempGeneratedTiles, "bug226TempGeneratedTiles", LookMode.Value);
            if (bug226TempGeneratedTiles == null)
                bug226TempGeneratedTiles = new List<int>();
            if (Scribe.mode == LoadSaveMode.PostLoadInit && bug226TempGeneratedTiles.Count > 1)
            {
                var seen = new HashSet<int>();
                bug226TempGeneratedTiles.RemoveAll(tileId => !seen.Add(tileId));
            }
        }

        public override void GameComponentTick()
        {
            if (!BorderlessSettings.MasterEnabled) return;
            if (!LoadWindowGuard.StablePlaying) return;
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

            // bug226 第二轮（2026-12-16 用户反馈）：铺环源 = 有效图 + **所有非休眠威胁保活快照中的
            // 非有效图**（不再要求当前聚焦；有敌人所以 100% 速度的地图也像有玩家 pawn 的临时地图一样
            // 持续补缺失外邻，焦点切走/读档后也会继续扫描重试直到补齐）。
            // 防套娃（持久化标记）：由临时例外源排队生成的目标 tile 记入 bug226TempGeneratedTiles；
            // 之后这些临时邻图即便自带敌人成为威胁保活（无论是否被聚焦）也不再作为铺环源。
            // 真实 bug226 告警目标（map uid 9，world tile 7715，家园 ring2）不是临时生成的，仍可铺环。
            // 快照查询走 ThreatKeepaliveCache 按帧缓存（180 tick/次，非每帧路径）。
            // IsEffectiveMap 口径不变；有效图正常铺环逻辑不变。
            var maps = Find.Maps;
            var queued = 0;
            for (var i = 0; i < maps.Count && queued < MaxQueuePerPass; i++)
            {
                var map = maps[i];
                if (map == null || map.Disposed || map.IsPocketMap) continue;
                // 只给有效地图（家园 / 有玩家 pawn）铺环；焦点切换、平移、点进无人邻图
                // 都只是看，不得触发世界生成（bug60，用户 2026-12-09 明确）。
                // bug226 例外：威胁保活快照中的非有效图（且非本包临时生成标记）也作为铺环源。
                var isEffective = IsEffectiveMap(map);
                var keepalive = !isEffective && ThreatKeepaliveCache.IsMapInSnapshot(map);
                if (!isEffective && !(keepalive && !IsBug226TempGeneratedTile(map.Tile.tileId))) continue;
                var tempExceptionSource = !isEffective;

                var tile = map.Tile;
                if (!tile.Valid || tile.Layer != Find.WorldGrid.Surface) continue;

                // 从这张有效地图出发做世界网格 BFS，最多 rings 圈；只给"没有 MapParent 的空白地块"排队。
                // 中间经过的图（含敌袭图/前哨）允许穿过——BFS 只走地块、不改它们。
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
                        // bug81 附带（2026-12-11）：源图必须是**与目标真正相邻**的那张图。
                        // 旧代码对所有环都拿有效图当源；ring>=2 时源与目标不相邻，
                        // GenerateTileMap 里 TryOffset 直接失败、静默不生成（只入队不出图）。
                        var fromMap = Find.World.worldObjects.MapParentAt(from)?.Map;
                        if (fromMap == null || fromMap.Disposed) continue;
                        ringNeighbors.Clear();
                        Find.WorldGrid.GetTileNeighbors(from, ringNeighbors);
                        for (var j = 0; j < ringNeighbors.Count && queued < MaxQueuePerPass; j++)
                        {
                            var target = ringNeighbors[j];
                            if (!target.Valid || !ringSeen.Add(target.tileId)) continue;
                            ringNext.Add(target);

                            // 世界层已有对象：派系基地/任务地点/营地/休眠图/封存前哨默认不生成。
                            // 例外：密封的无缝前哨（MapParent_SeamlessTile 且 Map==null、preserveRecord!=null）
                            // 在焦点邻圈里要重新生成——否则切到它旁边时这一格直接是黑/空（bug52/54）。
                            var parentAt = Find.World.worldObjects.MapParentAt(target);
                            var restoreSealed = false;
                            if (parentAt != null)
                            {
                                if (!(parentAt is MapParent_SeamlessTile sealedTile)
                                    || sealedTile.Map != null
                                    || sealedTile.preserveRecord == null
                                    || sealedTile.Destroyed) continue;
                                restoreSealed = true;
                            }

                            // 逐圈推进：目标必须已经贴着某张已加载地图，接缝混合才有参考邻图。
                            if (!HasLoadedWorldNeighbor(target)) continue;

                            // 退避键用"源地块 + 目标地块"：同一张空白地块不会被多个源重复排队。
                            var key = ((long)from.tileId << 32) | (uint)target.tileId;
                            if (nextAttemptTick.TryGetValue(key, out var retryAt) && now < retryAt) continue;

                            // 临时例外源丢单/静默失败后快速重试；有效图保持原 2500 tick 退避。
                            nextAttemptTick[key] = now
                                + (tempExceptionSource ? TempRetryIntervalTicks : RetryIntervalTicks);
                            SeamlessTilePreloader.QueuePreload(fromMap, target.tileId);
                            // 只标记由临时例外源排出的目标；有效图正常铺环不标记。
                            if (tempExceptionSource)
                                MarkBug226TempGeneratedTile(target.tileId);
                            queued++;
                            if (restoreSealed)
                                Log.Message("[RimExodus.Borderless] auto neighbor: restoring sealed seamless tile "
                                            + target.tileId + " next to map " + fromMap.uniqueID);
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

        /// <summary>该世界地块是否与至少一张已加载的地图相邻（= 现在生成它，接缝有参考邻图）。</summary>
        private static bool HasLoadedWorldNeighbor(PlanetTile tile)
        {
            loadedCheckBuffer.Clear();
            Find.WorldGrid.GetTileNeighbors(tile, loadedCheckBuffer);
            for (var i = 0; i < loadedCheckBuffer.Count; i++)
            {
                if (!loadedCheckBuffer[i].Valid) continue;
                var parent = Find.World.worldObjects.MapParentAt(loadedCheckBuffer[i]);
                if (parent?.Map != null && !parent.Map.Disposed) return true;
            }

            return false;
        }

        /// <summary>该 tileId 是否由 bug226 临时例外源排队生成（防套娃）。</summary>
        private bool IsBug226TempGeneratedTile(int tileId)
            => bug226TempGeneratedTiles != null && bug226TempGeneratedTiles.Contains(tileId);

        /// <summary>记录 bug226 临时例外源排队生成的邻图 tileId（去重；跨档持久化）。</summary>
        private void MarkBug226TempGeneratedTile(int tileId)
        {
            if (bug226TempGeneratedTiles == null)
                bug226TempGeneratedTiles = new List<int>();
            if (!bug226TempGeneratedTiles.Contains(tileId))
                bug226TempGeneratedTiles.Add(tileId);
        }

        /// <summary>
        /// 地图是否"有效"——**唯一出处 = 原版/RimExodus 本体口径**（2026-11-30 用户定夺）：
        /// ① 原版家园特权 `Map.IsPlayerHome`；
        /// ② 图上有玩家阵营 spawned pawn（与 `RimExodus.SeamlessMapGovernance.HasPlayerPawn` 同口径）。
        /// 不使用"有居住区格"这类自造启发式——唯一的 pawn 死后会和本体对不上。
        /// 注意：本判定**不含当前地图例外**；"当前地图始终特殊对待"由各消费方各自表达。
        /// </summary>
        internal static bool IsEffectiveMap(Map map)
        {
            // 所有生产调用方（CameraRange/CameraFocusFollow/EnsureRingAwake/CameraFocusFallback/
            // GameComponentTick）都在入口先过了 LoadWindowGuard；这里不再重复做每帧门禁，
            // 避免 CameraRange.Ensure 的 Find.Maps 循环里再乘一次门禁开销。
            if (map == null || map.Disposed) return false;
            // 2026-12-12：地图正在生成/拆除期间（`DeinitAndRemoveMap` + `GenerateMap`），
            // `MapPawns` 的懒初始化集合可能正处于半更新状态；此时读 `SpawnedPawnsInFaction`
            // 会踩 .NET 的 "non-concurrent collections must have exclusive access ... corrupted"
            // （实测：重生成地图时 CameraDriver.Update / FrameRepair 每帧抛，游戏卡在异常循环）。
            // 生成窗口内直接当"无效图"，等生成收尾；异常也只影响这一帧。
            try
            {
                if (MapGenerator.mapBeingGenerated != null && MapGenerator.mapBeingGenerated != map)
                    return false;
            }
            catch
            {
            }

            if (map.IsPlayerHome) return true;
            var player = Faction.OfPlayerSilentFail;
            if (player == null || map.mapPawns == null) return false;
            try
            {
                var pawns = map.mapPawns.SpawnedPawnsInFaction(player);
                return pawns != null && pawns.Count > 0;
            }
            catch (System.InvalidOperationException)
            {
                return false;
            }
        }
    }
}
