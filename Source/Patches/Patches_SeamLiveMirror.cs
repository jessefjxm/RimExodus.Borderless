using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using RimExodus;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 接缝带**运行时地形镜像**（2026-12-08，接缝全内容一致的第一步）。
    ///
    /// 【为什么】`SeamlessSeamOverride` 只在生成期 392 单向照抄 3 圈地形/岩/屋顶。生成之后，
    /// 玩家在 A 图挖/铺了一格地形，B 图对应格仍是老样子 —— 从两侧看接缝就不是同一幅画面。
    ///
    /// 【做什么】Postfix `TerrainGrid.SetTerrain`：把这次改动按 offset 复制到**覆盖同一世界格**的
    /// 所有已加载无缝邻居。
    ///   - 只复制到"已经 FinalizeInit 完成"的图（见 `MarkFinalized`）：生成期那一大堆 SetTerrain
    ///     （389 铺 void、392 混合、CoastalEdgeFill）不走这条，避免和生成器互相覆盖；
    ///   - 目标格是 `RimExodus_Void` 时不写（那是对方的"多边形外"，写了会破坏 void 语义）；
    ///   - 递归保护：镜像写入本身会再次触发本补丁，用 `mirroring` 静态标志挡掉。
    ///
    /// 【边界（2026-12-08 更新）】现在覆盖：**地形 / 屋顶 / 岩体·矿脉 / 非岩体建筑 / 污物厚度**。
    /// **可搬运物品不镜像** —— `seam-one-copy-two-views` 方案下物品只留一份，另一侧靠邻图渲染
    /// 看到、靠点击路由交互；复制会变成"两张图各搬一次"的刷资源漏洞。
    ///
    /// 门控：总开关 + `vertexPatch` + `seamLiveMirror`（默认开）。
    /// </summary>
    internal static class SeamLiveMirror
    {
        private const string VoidDefName = "RimExodus_Void";

        private static readonly HashSet<int> finalizedMaps = new HashSet<int>();
        private static TerrainDef voidDef;
        private static int mirrored;
        private static int failures;
        private static int roofMirrored;
        private static int roofFailures;
        private static int rockMirrored;
        private static string destroyErrs = string.Empty;
        private static string spawnErr = string.Empty;
        private static string thickErrs = string.Empty;
        private static int thicknessMirrored;
        private static int thingsMirrored;

        private static readonly AccessTools.FieldRef<TerrainGrid, Map> mapOfGrid =
            AccessTools.FieldRefAccess<TerrainGrid, Map>("map");

        private static readonly List<Map> mapBuffer = new List<Map>();
        /// <summary>(源图, 目标图) → offset。地形批量改动（铺地板、mod 灌地形）时避免每次都重算几何。</summary>
        private static readonly Dictionary<long, IntVec3> offsetCache = new Dictionary<long, IntVec3>();

        [ThreadStatic] private static bool mirroring;

        private static bool? allowGenWrites;
        private static bool AllowGenerationWrites
        {
            get
            {
                if (allowGenWrites.HasValue) return allowGenWrites.Value;
                var on = false;
                try
                {
                    var name = "rex-mirror-allow-gen-writes";
                    var a = System.IO.Path.Combine(GenFilePaths.SaveDataFolderPath, name);
                    var b = System.IO.Path.Combine(System.IO.Path.GetTempPath(), name);
                    on = System.IO.File.Exists(a) || System.IO.File.Exists(b);
                }
                catch { }
                allowGenWrites = on;
                return on;
            }
        }

        /// <summary>
        /// 可靠的 `RimExodus_Void` 地形判定缓存（2026-12-16，bug225）。
        /// 旧实现只在 `SetTerrainPostfix` / `SetRoofPostfix` 里懒初始化 `voidDef`；新进程读档后
        /// 若还没发生地形/屋顶镜像，`SpawnSetupPostfix` 里的 `voidDef` 仍是 null，检查就 fail-open，
        /// 镜像副本被生成到邻图的 void 格上（幽灵副本）；下次读档时 `VoidThingCleanup` 销毁
        /// 幽灵副本又会经 `DestroyPrefix` 级联删掉对侧真建筑。这里直接按 defName 取，不依赖
        /// 谁先调用过；若 def 确实不存在（非无缝/无该 def）返回 null，维持原有行为。
        /// </summary>
        private static TerrainDef VoidDefNow()
        {
            if (voidDef == null) voidDef = DefDatabase<TerrainDef>.GetNamedSilentFail(VoidDefName);
            return voidDef;
        }

        /// <summary>
        /// 只在本图销毁、**不**镜像到其它地图（2026-12-16，bug225）。
        /// `VoidThingCleanup` 清理 void 格上的幽灵副本时调用：临时置位 `mirroring` 守卫，
        /// 让 `DestroyPrefix` 直接放行，避免把清理动作传播成对侧真建筑的删除。
        /// 异常由调用方逐项 try/catch 保持（单个失败不中断其余清理）。
        /// </summary>
        internal static void DestroyLocalThing(Thing t)
        {
            if (t == null) return;
            var prev = mirroring;
            mirroring = true;
            try
            {
                t.Destroy(DestroyMode.Vanish);
            }
            finally
            {
                mirroring = prev;
            }
        }

        /// <summary>由 `Map.FinalizeInit` 补丁调用：只有完成初始化的图才参与运行时镜像。</summary>
        internal static void MarkFinalized(Map map)
        {
            if (map == null) return;
            finalizedMaps.Add(map.uniqueID);
        }

        internal static void Install(Harmony harmony)
        {
            try
            {
                var target = AccessTools.Method(typeof(TerrainGrid), nameof(TerrainGrid.SetTerrain),
                    new[] { typeof(IntVec3), typeof(TerrainDef) });
                if (target == null)
                {
                    Log.Warning("[RimExodus.Borderless] seam live mirror not installed: TerrainGrid.SetTerrain not found");
                    return;
                }
                harmony.Patch(target, postfix: new HarmonyMethod(
                    AccessTools.Method(typeof(SeamLiveMirror), nameof(SetTerrainPostfix))));

                var roofTarget = AccessTools.Method(typeof(RoofGrid), nameof(RoofGrid.SetRoof),
                    new[] { typeof(IntVec3), typeof(RoofDef) });
                var spawnTarget = AccessTools.Method(typeof(Thing), nameof(Thing.SpawnSetup),
                    new[] { typeof(Map), typeof(bool) });
                var spawnOk = false;
                if (spawnTarget != null)
                {
                    try
                    {
                        harmony.Patch(spawnTarget, postfix: new HarmonyMethod(
                            AccessTools.Method(typeof(SeamLiveMirror), nameof(SpawnSetupPostfix))));
                        spawnOk = true;
                    }
                    catch (Exception spawnEx)
                    {
                        spawnErr = spawnEx.GetType().Name + ":" + spawnEx.Message;
                    }
                }

                var destroyTarget = AccessTools.Method(typeof(Thing), nameof(Thing.Destroy),
                    new[] { typeof(DestroyMode) });
                var destroyOk = false;
                if (destroyTarget != null)
                {
                    try
                    {
                        // 必须是 **Prefix**：Postfix 时 `MapHeld`/`PositionHeld` 已经失效（实测拿到 null，
                        // 镜像永远不触发，而且没有任何报错）。
                        harmony.Patch(destroyTarget, prefix: new HarmonyMethod(
                            AccessTools.Method(typeof(SeamLiveMirror), nameof(DestroyPrefix))));
                        destroyOk = true;
                    }
                    catch (Exception destroyEx)
                    {
                        destroyErrs = destroyEx.GetType().Name + ":" + destroyEx.Message;
                    }
                }

                var thickOk = false;
                foreach (var name in new[] { "ThickenFilth", "ThinFilth" })
                {
                    try
                    {
                        var m = AccessTools.Method(typeof(Filth), name);
                        if (m == null) continue;
                        harmony.Patch(m, postfix: new HarmonyMethod(
                            AccessTools.Method(typeof(SeamLiveMirror), nameof(FilthThicknessPostfix))));
                        thickOk = true;
                    }
                    catch (Exception thickEx)
                    {
                        thickErrs += name + ":" + thickEx.GetType().Name + ";";
                    }
                }

                var roofOk = false;
                var roofErr = roofTarget == null ? "target-not-found" : string.Empty;
                if (roofTarget != null)
                {
                    try
                    {
                        harmony.Patch(roofTarget, postfix: new HarmonyMethod(
                            AccessTools.Method(typeof(SeamLiveMirror), nameof(SetRoofPostfix))));
                        roofOk = true;
                    }
                    catch (Exception roofEx)
                    {
                        roofErr = roofEx.GetType().Name + ":" + roofEx.Message;
                    }
                }
                try
                {
                    if (File.Exists(Path.Combine(Path.GetTempPath(), "rex-vertexdump")))
                        if (SeamLiveMirrorDiag.Enabled) File.AppendAllText(Path.Combine(Path.GetTempPath(), "rex-livemirror-install.txt"),
                            "terrain=1 roof=" + (roofOk ? 1 : 0) + " roofTargetFound=" + (roofTarget != null ? 1 : 0)
                            + " roofErr=" + (roofErr == string.Empty ? "none" : roofErr)
                            + " destroy=" + (destroyOk ? 1 : 0)
                            + " destroyErr=" + (destroyErrs == string.Empty ? "none" : destroyErrs)
                            + " spawn=" + (spawnOk ? 1 : 0)
                            + " spawnErr=" + (spawnErr == string.Empty ? "none" : spawnErr)
                            + " filthThickness=" + (thickOk ? 1 : 0)
                            + " thickErr=" + (thickErrs == string.Empty ? "none" : thickErrs) + "\n");
                }
                catch
                {
                }
                Log.Message("[RimExodus.Borderless] seam live mirror bound (runtime terrain edits mirror across the seam).");
            }
            catch (Exception ex)
            {
                Log.Warning("[RimExodus.Borderless] seam live mirror bind failed: " + ex.Message);
            }
        }

        private static bool Active
        {
            get
            {
                if (!BorderlessSettings.MasterEnabled) return false;
                var settings = BorderlessMod.Settings;
                if (settings != null && !settings.vertexPatch) return false;
                if (settings != null && !settings.seamLiveMirror) return false;
                return true;
            }
        }

        private static void SetTerrainPostfix(TerrainGrid __instance, IntVec3 c, TerrainDef newTerr)
        {
            if (mirroring) return;
            if (!Active) return;
            if (__instance == null || newTerr == null) return;

            Map map;
            try { map = mapOfGrid(__instance); }
            catch { return; }
            if (map == null || map.Disposed || map.IsPocketMap || !map.Tile.Valid) return;

            // 2026-12-13（bug109/112/113 定因，实证 93MB 写入日志）：
            // 生成器自己的 `SetTerrain` **不是玩家改动**，绝不能镜像到别的图。
            // 旧守卫只看 `finalizedMaps`，而邻图在 `MapGenerator` 生成期间就已经在里面了，
            // 于是邻图 genstep 的几万次写入被抄进家图（实测：neighbour 生成期写家图
            // 13705 次，其中 WaterOceanDeep 2114 / Shallow 1947 / Sand 1756，
            // 对应家图深水 13961→17201、土壤 11553→9082）。
            // A/B 开关（2026-12-13）：`%TEMP%\rex-mirror-allow-gen-writes` 存在时恢复旧行为
            // （把生成期写入也镜像出去），只用于回归/复现测试；正常游玩不要建这个文件。
            if (map == MapGenerator.mapBeingGenerated && !AllowGenerationWrites) return;

            if (!finalizedMaps.Contains(map.uniqueID)) return;   // 非生成期也要求已 finalize
            var voidTerr = VoidDefNow();
            if (voidTerr != null && newTerr == voidTerr) return;   // void 是"多边形外"的标记，不跨图复制

            mirroring = true;
            try
            {
                mapBuffer.Clear();
                var maps = Find.Maps;
                for (var i = 0; i < maps.Count; i++)
                {
                    var other = maps[i];
                    if (other == null || other.Disposed || other == map || other.IsPocketMap) continue;
                    if (!other.Tile.Valid || other.Tile.Layer != map.Tile.Layer) continue;
                    if (!finalizedMaps.Contains(other.uniqueID)) continue;
                    if (other.Size.x != map.Size.x) continue;
                    var key = ((long)map.uniqueID << 32) | (uint)other.uniqueID;
                    if (!offsetCache.TryGetValue(key, out var offset))
                    {
                        if (!VertexPatch.TryComputeOffset(map.Tile, map.Size.x, other.Tile, other.Size.x, out offset))
                        {
                            offsetCache[key] = new IntVec3(int.MinValue, 0, 0); // 缓存"不相邻"
                            continue;
                        }
                        if (!OffsetIsSane(map, other, offset))
                        {
                            // 2026-12-12：偏移算出来必须等于「两图世界原点差」，否则说明
                            // VertexPatch.TryComputeOffset 的边索引用到了非共享边（两张六边形同形时
                            // 会算出 (0,0)），照写就会把 A 的地形按同一局部坐标搬进 B
                            // ——实测表现是出生图里出现"硬切直角"的同坐标地形条带。
                            WarnOffsetOnce(map, other, offset);
                            offsetCache[key] = new IntVec3(int.MinValue, 0, 0);
                            continue;
                        }
                        offsetCache[key] = offset;
                    }
                    if (offset.x == int.MinValue) continue;
                    var local = new IntVec3(c.x - offset.x, 0, c.z - offset.z);
                    if (!local.InBounds(other)) continue;
                    var current = other.terrainGrid.TerrainAt(local);
                    if (current == newTerr) continue;
                    if (voidTerr != null && current == voidTerr) continue;   // 对方那格是 void：保护
                    try
                    {
                        TerrainWriteProbe.Emit("MIRROR frame=" + UnityEngine.Time.frameCount
                            + " src=" + map.uniqueID + " dst=" + other.uniqueID
                            + " cell=" + c + " local=" + local
                            + " -> " + (newTerr?.defName ?? "null")
                            + " gen=" + (MapGenerator.mapBeingGenerated?.uniqueID.ToString() ?? "-"));
                        other.terrainGrid.SetTerrain(local, newTerr);
                        mirrored++;
                    }
                    catch (Exception ex)
                    {
                        if (failures++ < 3)
                            Log.Warning("[RimExodus.Borderless] seam live mirror write failed: " + ex.Message);
                    }
                }
                if (mirrored > 0 && (mirrored % 64) < 8) Report(map, c, newTerr);
            }
            finally
            {
                mirroring = false;
            }
        }

        /// <summary>
        /// 该图在世界坐标系里的原点（RE 的 tileOrigin；家园/普通图为 (0,0)）。
        /// </summary>
        private static Vector2 OriginOf(Map map)
        {
            try
            {
                if (map != null && map.Parent is MapParent_SeamlessTile parent) return parent.tileOrigin;
            }
            catch
            {
            }
            return Vector2.zero;
        }

        /// <summary>
        /// 偏移合理性（2026-12-12）：必须等于「对方原点 − 本源原点」（±1 格），且不能塌到原点附近
        /// （真邻居至少隔数十格）。`VertexPatch.TryComputeOffset` 用「共享边中点差」算偏移，而本世界
        /// 实测 7 张图的本地六边形同形同朝向——一旦相邻两图把对方放在同一个邻居索引上，两条中线
        /// 中点相同就会算出 (0,0)，照写就是把 A 的地形按同一局部坐标搬进 B（出生图里"硬切直角"条带）。
        /// 这里做一道对账，宁可少同步，不可把数据搬到错误格子。
        /// </summary>
        private static bool OffsetIsSane(Map source, Map target, IntVec3 offset)
        {
            var a = OriginOf(source);
            var b = OriginOf(target);
            var dx = Mathf.RoundToInt(b.x - a.x);
            var dz = Mathf.RoundToInt(b.y - a.y);
            if (Mathf.Abs(offset.x - dx) > 1 || Mathf.Abs(offset.z - dz) > 1) return false;
            if (Mathf.Abs(offset.x) < 8 && Mathf.Abs(offset.z) < 8) return false;
            return true;
        }

        private static readonly HashSet<long> offsetWarned = new HashSet<long>();

        private static void WarnOffsetOnce(Map source, Map target, IntVec3 offset)
        {
            try
            {
                var key = ((long)source.uniqueID << 32) | (uint)target.uniqueID;
                if (!offsetWarned.Add(key)) return;
                var a = OriginOf(source);
                var b = OriginOf(target);
                Log.Warning("[RimExodus.Borderless] seam live mirror: rejected insane offset "
                            + offset + " for map " + source.uniqueID + "->" + target.uniqueID
                            + " (origin delta " + (b.x - a.x).ToString("0") + "," + (b.y - a.y).ToString("0")
                            + "); terrain mirror skipped for this pair.");
            }
            catch
            {
            }
        }

        private static readonly AccessTools.FieldRef<RoofGrid, Map> mapOfRoofGrid =
            AccessTools.FieldRefAccess<RoofGrid, Map>("map");
        /// <summary>屋顶同款镜像（玩家盖/拆屋顶时两侧一致）。</summary>
        private static int roofCalls;

        private static void SetRoofPostfix(RoofGrid __instance, IntVec3 c, RoofDef def)
        {
            if (roofCalls < 5)
            {
                roofCalls++;
                try
                {
                    if (SeamLiveMirrorDiag.Enabled) File.AppendAllText(Path.Combine(Path.GetTempPath(), "rex-livemirror.txt"),
                        "roofCalled cell=" + c.x + "," + c.z + " def=" + (def?.defName ?? "null")
                        + " mirroring=" + (mirroring ? 1 : 0) + " active=" + (Active ? 1 : 0) + "\n");
                }
                catch { }
            }
            if (mirroring) return;
            if (!Active) return;
            if (__instance == null) return;
            Map map;
            try { map = mapOfRoofGrid(__instance); }
            catch { return; }
            if (map == null || map.Disposed || map.IsPocketMap || !map.Tile.Valid) return;
            if (!finalizedMaps.Contains(map.uniqueID)) return;
            var voidTerr = VoidDefNow();

            mirroring = true;
            try
            {
                var maps = Find.Maps;
                for (var i = 0; i < maps.Count; i++)
                {
                    var other = maps[i];
                    if (other == null || other.Disposed || other == map || other.IsPocketMap) continue;
                    if (!other.Tile.Valid || other.Tile.Layer != map.Tile.Layer) continue;
                    if (!finalizedMaps.Contains(other.uniqueID)) continue;
                    if (other.Size.x != map.Size.x) continue;
                    var key = ((long)map.uniqueID << 32) | (uint)other.uniqueID;
                    if (!offsetCache.TryGetValue(key, out var offset))
                    {
                        if (!VertexPatch.TryComputeOffset(map.Tile, map.Size.x, other.Tile, other.Size.x, out offset))
                        {
                            offsetCache[key] = new IntVec3(int.MinValue, 0, 0);
                            continue;
                        }
                        offsetCache[key] = offset;
                    }
                    if (offset.x == int.MinValue) continue;
                    var local = new IntVec3(c.x - offset.x, 0, c.z - offset.z);
                    if (!local.InBounds(other)) continue;
                    if (voidTerr != null && other.terrainGrid.TerrainAt(local) == voidTerr) continue;
                    if (other.roofGrid.RoofAt(local) == def) continue;
                    try
                    {
                        other.roofGrid.SetRoof(local, def);
                        roofMirrored++;
                    }
                    catch (Exception ex)
                    {
                        if (roofFailures++ < 5)
                        {
                            try
                            {
                                if (SeamLiveMirrorDiag.Enabled) File.AppendAllText(Path.Combine(Path.GetTempPath(), "rex-livemirror.txt"),
                                    "roofWriteFailed map=" + other.uniqueID + " cell=" + local.x + "," + local.z
                                    + " err=" + ex.GetType().Name + ":" + ex.Message + "\n");
                            }
                            catch { }
                        }
                    }
                }
            }
            finally
            {
                mirroring = false;
            }
        }

        /// <summary>
        /// 哪些实体参与"接缝内容镜像"。只做**看得见的地图内容**：
        /// 污物、掉落物/物品、非岩体的建筑。Pawn 不做（跨图移动由 RE transfer 负责）。
        /// </summary>
        private static bool IsMirroredThing(Thing t)
        {
            if (t == null || t.Destroyed) return false;
            if (t is Pawn) return false;
            var def = t.def;
            if (def == null) return false;
            // 2026-12-08「一个数据副本 + 两份视角」：**可搬运物品不再镜像**。
            // 物品不阻挡移动、不参与寻路，只需要"被看见"和"被交互"：
            // 被看见靠邻图渲染（SeamlessTileRenderer 会把邻居 things 层按 offset 画出来），
            // 被交互靠点击路由（Patches_ClickOwner）。复制会刷资源，所以只留一份。
            if (t is Filth) return true;
            if (def.building != null && !def.building.isNaturalRock && !def.mineable) return true;
            return false;
        }

        /// <summary>遍历覆盖同一世界格的其它图，返回映射后的本地格。</summary>
        private static IEnumerable<Map> CoveringMaps(Map map, out List<IntVec3> locals)
        {
            var result = new List<Map>();
            locals = new List<IntVec3>();
            return result;
        }

        /// <summary>
        /// 实体生成镜像：A 图上刷出来的**非岩体建筑**（含污物以外的阻挡物），
        /// 覆盖同一世界格的 B/C 图也补一份同 def 同材料。
        /// 幂等：同格已有同 def+同 stuff 的实体就跳过（重复读档不会越堆越多）。
        /// **可搬运物品不在镜像集合里**（见 `IsMirroredThing`）：one-copy 下物品只留一份，
        /// 复制会导致两张图各搬一次 = 刷资源。
        /// </summary>
        private static void SpawnSetupPostfix(Thing __instance, Map map, bool respawningAfterLoad)
        {
            if (mirroring) return;
            if (!Active) return;
            if (__instance == null) return;
            if (!IsMirroredThing(__instance)) return;
            if (map == null || map.Disposed || map.IsPocketMap || !map.Tile.Valid) return;
            if (!finalizedMaps.Contains(map.uniqueID)) return;
            var cell = __instance.PositionHeld;
            if (!cell.InBounds(map)) return;
            // 2026-12-16（bug225）：用可靠判定（VoidDefNow），不再依赖 SetTerrain/SetRoof 先调用过。
            // 目标格是 `RimExodus_Void` 时绝不生成镜像副本，否则读档后会在邻图 void 格留下幽灵副本。
            var voidTerr = VoidDefNow();

            mirroring = true;
            try
            {
                var maps = Find.Maps;
                for (var i = 0; i < maps.Count; i++)
                {
                    var other = maps[i];
                    if (other == null || other.Disposed || other == map || other.IsPocketMap) continue;
                    if (!other.Tile.Valid || other.Tile.Layer != map.Tile.Layer) continue;
                    if (!finalizedMaps.Contains(other.uniqueID)) continue;
                    if (other.Size.x != map.Size.x) continue;
                    var key = ((long)map.uniqueID << 32) | (uint)other.uniqueID;
                    if (!offsetCache.TryGetValue(key, out var offset))
                    {
                        if (!VertexPatch.TryComputeOffset(map.Tile, map.Size.x, other.Tile, other.Size.x, out offset))
                        {
                            offsetCache[key] = new IntVec3(int.MinValue, 0, 0);
                            continue;
                        }
                        offsetCache[key] = offset;
                    }
                    if (offset.x == int.MinValue) continue;
                    var local = new IntVec3(cell.x - offset.x, 0, cell.z - offset.z);
                    if (!local.InBounds(other)) continue;
                    if (voidTerr != null && other.terrainGrid.TerrainAt(local) == voidTerr) continue;
                    if (HasSameThing(other, local, __instance)) continue;
                    try
                    {
                        Thing copy;
                        if (__instance.def.MadeFromStuff && __instance.Stuff != null)
                            copy = ThingMaker.MakeThing(__instance.def, __instance.Stuff);
                        else
                            copy = ThingMaker.MakeThing(__instance.def);
                        GenSpawn.Spawn(copy, local, other);
                        thingsMirrored++;
                    }
                    catch { }
                }
                if (thingsMirrored > 0 && (thingsMirrored % 32) < 4)
                {
                    try
                    {
                        if (SeamLiveMirrorDiag.Enabled) File.AppendAllText(Path.Combine(Path.GetTempPath(), "rex-livemirror.txt"),
                            "thingMirrored def=" + __instance.def.defName + " cell=" + cell.x + "," + cell.z
                            + " total=" + thingsMirrored + "\n");
                    }
                    catch { }
                }
            }
            finally
            {
                mirroring = false;
            }
        }

        private static bool HasSameThing(Map map, IntVec3 cell, Thing like)
        {
            var list = map.thingGrid.ThingsListAt(cell);
            if (list == null) return false;
            for (var i = 0; i < list.Count; i++)
            {
                var t = list[i];
                if (t == null || t.Destroyed) continue;
                if (t.def != like.def) continue;
                if (like.def.MadeFromStuff && t.Stuff != like.Stuff) continue;
                return true;
            }
            return false;
        }

        /// <summary>
        /// 岩体/建筑/污物的运行时**销毁**镜像。玩家在 A 图挖掉一块自然岩（或拆掉一个非岩体建筑、
        /// 清掉一坨污物），覆盖同一世界格的 B/C 图也必须没有它 —— 否则两侧观感分叉，
        /// 而且 B 图上那件"幽灵物"还能再处理一次。
        /// 判据与生成镜像共用 `IsMirroredThing`（岩/矿脉 + 污物 + 非岩体建筑；**可搬运物品不在内**，
        /// 它只存在一份，没有"对侧那份"可删）。
        /// </summary>
        private static void DestroyPrefix(Thing __instance, DestroyMode mode)
        {
            if (mirroring) return;
            if (!Active) return;
            if (__instance == null) return;
            var def = __instance.def;
            if (def == null) return;
            // 岩体/矿脉 + 污物/非岩体建筑：凡是 `IsMirroredThing` 认的实体，A 删掉 B 也必须没有。
            // （可搬运物品已不在镜像集合里 —— one-copy 方案下它只存在一份，没有"对侧那份"可删。）
            var rockLike = def.building != null && (def.building.isNaturalRock || def.mineable);
            if (!rockLike && !IsMirroredThing(__instance)) return;

            Map map;
            IntVec3 cell;
            try
            {
                map = __instance.MapHeld;
                cell = __instance.PositionHeld;
            }
            catch { return; }
            if (map == null || map.Disposed || map.IsPocketMap || !map.Tile.Valid) return;
            if (!finalizedMaps.Contains(map.uniqueID)) return;
            if (!cell.InBounds(map)) return;
            // 2026-12-16（bug225）：被销毁实体自己站在 `RimExodus_Void` 上 → 它是幽灵副本，
            // 不是玩家在真实地形上拆除，不得镜像/级联到覆盖同一世界格的其它图。否则
            // VoidThingCleanup 读档清理邻图 void 副本时，会把对侧已 finalized 的真建筑
            // （25 Wall + 7 冰箱 + 1 Autodoor + 1 Column + 1 FloodLight）一并销毁。
            var voidTerr = VoidDefNow();
            if (voidTerr != null && map.terrainGrid.TerrainAt(cell) == voidTerr) return;

            mirroring = true;
            try
            {
                var maps = Find.Maps;
                for (var i = 0; i < maps.Count; i++)
                {
                    var other = maps[i];
                    if (other == null || other.Disposed || other == map || other.IsPocketMap) continue;
                    if (!other.Tile.Valid || other.Tile.Layer != map.Tile.Layer) continue;
                    if (!finalizedMaps.Contains(other.uniqueID)) continue;
                    if (other.Size.x != map.Size.x) continue;
                    var key = ((long)map.uniqueID << 32) | (uint)other.uniqueID;
                    if (!offsetCache.TryGetValue(key, out var offset))
                    {
                        if (!VertexPatch.TryComputeOffset(map.Tile, map.Size.x, other.Tile, other.Size.x, out offset))
                        {
                            offsetCache[key] = new IntVec3(int.MinValue, 0, 0);
                            continue;
                        }
                        offsetCache[key] = offset;
                    }
                    if (offset.x == int.MinValue) continue;
                    var local = new IntVec3(cell.x - offset.x, 0, cell.z - offset.z);
                    if (!local.InBounds(other)) continue;
                    var edifice = local.GetEdifice(other);
                    if (edifice == null || edifice.def == null) continue;
                    var edificeRockLike = edifice.def.building != null
                                          && (edifice.def.building.isNaturalRock || edifice.def.mineable);
                    if (!edificeRockLike && !IsMirroredThing(edifice)) continue;
                    try
                    {
                        edifice.Destroy(DestroyMode.Vanish);
                        rockMirrored++;
                    }
                    catch { }
                }
                if (rockMirrored > 0 && (rockMirrored % 16) < 4)
                {
                    try
                    {
                        if (SeamLiveMirrorDiag.Enabled) File.AppendAllText(Path.Combine(Path.GetTempPath(), "rex-livemirror.txt"),
                            "rockMirrored cell=" + cell.x + "," + cell.z + " def=" + def.defName
                            + " total=" + rockMirrored + "\n");
                    }
                    catch { }
                }
            }
            finally
            {
                mirroring = false;
            }
        }

        /// <summary>
        /// 污物**厚度**镜像（2026-12-08 复核补齐）：雨/清理只改 `Filth.thickness` 而不销毁，
        /// 之前的镜像只在生成/销毁时发生，所以两份厚度会不同步（影响美观/清洁度/疾病/房间统计）。
        /// 入口是 `ThickenFilth` / `ThinFilth`（原版加厚/变薄都走它们），Postfix 里把厚度抄到对侧。
        /// 厚度降到 0 时 `ThinFilth` 会 `Destroy()`，那条已经由 `DestroyPrefix` 镜像，这里不重复做。
        /// </summary>
        private static void FilthThicknessPostfix(Filth __instance)
        {
            if (mirroring) return;
            if (!Active) return;
            if (__instance == null || __instance.Destroyed || !__instance.Spawned) return;
            var map = __instance.MapHeld;
            if (map == null || map.Disposed || map.IsPocketMap || !map.Tile.Valid) return;
            if (!finalizedMaps.Contains(map.uniqueID)) return;
            var cell = __instance.PositionHeld;
            if (!cell.InBounds(map)) return;

            mirroring = true;
            try
            {
                var maps = Find.Maps;
                for (var i = 0; i < maps.Count; i++)
                {
                    var other = maps[i];
                    if (other == null || other.Disposed || other == map || other.IsPocketMap) continue;
                    if (!other.Tile.Valid || other.Tile.Layer != map.Tile.Layer) continue;
                    if (!finalizedMaps.Contains(other.uniqueID)) continue;
                    if (other.Size.x != map.Size.x) continue;
                    var key = ((long)map.uniqueID << 32) | (uint)other.uniqueID;
                    if (!offsetCache.TryGetValue(key, out var offset))
                    {
                        if (!VertexPatch.TryComputeOffset(map.Tile, map.Size.x, other.Tile, other.Size.x, out offset))
                        {
                            offsetCache[key] = new IntVec3(int.MinValue, 0, 0);
                            continue;
                        }
                        offsetCache[key] = offset;
                    }
                    if (offset.x == int.MinValue) continue;
                    var local = new IntVec3(cell.x - offset.x, 0, cell.z - offset.z);
                    if (!local.InBounds(other)) continue;
                    var list = other.thingGrid?.ThingsListAt(local);
                    if (list == null) continue;
                    for (var k = 0; k < list.Count; k++)
                    {
                        if (!(list[k] is Filth otherFilth)) continue;
                        if (otherFilth.Destroyed || otherFilth.def != __instance.def) continue;
                        if (otherFilth.thickness == __instance.thickness) continue;
                        try
                        {
                            otherFilth.thickness = __instance.thickness;
                            thicknessMirrored++;
                        }
                        catch { }
                    }
                }
            }
            finally
            {
                mirroring = false;
            }
        }

        /// <summary>dev 探针（`%TEMP%\rex-vertexdump` 门控）。</summary>
        private static void Report(Map map, IntVec3 cell, TerrainDef def)
        {
            try
            {
                if (!File.Exists(Path.Combine(Path.GetTempPath(), "rex-vertexdump"))) return;
                if (SeamLiveMirrorDiag.Enabled) File.AppendAllText(Path.Combine(Path.GetTempPath(), "rex-livemirror.txt"),
                    "map=" + map.uniqueID + " cell=" + cell.x + "," + cell.z + " def=" + def.defName
                    + " totalMirrored=" + mirrored + "\n");
            }
            catch
            {
            }
        }
    }
}
