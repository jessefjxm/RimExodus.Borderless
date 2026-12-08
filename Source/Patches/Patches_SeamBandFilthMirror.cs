using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using RimExodus;
using RimWorld;
using Verse;
using Verse.AI;

namespace RimExodusBorderless
{
    /// <summary>
    /// 接缝带**污物镜像**（2026-12-08，bug35）：让"从任意一侧看接缝，看到的东西一致"。
    ///
    /// 【问题】`SectionLayer_Things` 不按多边形裁剪，所以夹缝带里 A 图的一堆碎石会画在 B 图的地形上；
    /// 一旦把焦点切到 B，B 变成**当前图**（先画、在下层），A 的图变成邻图（后画、在上层）——
    /// A 的碎石要么被 B 的地形盖住，要么盖住 B 的地形，两侧看到的不是同一幅画面。
    ///
    /// 【修法】不是删掉，而是**同步**：读档/生成完成时，把邻图在重叠区里的污物（`Filth`，含 `Filth_RubbleRock`
    /// 这种碎石）按 offset 映射，缺的补一份到本图。两侧都跑一遍 ⇒ 两侧内容一致。
    ///
    /// 【只镜像污物（Filth），不镜像可搬运的物品】**：可搬运物品（石块 chunk、资源、尸体…）镜像会造成
    /// **跨图双份**——在 A 搬走一份，B 还有一份，等于凭空刷资源。污物不可搬运、没有玩法价值，
    /// 镜像只影响观感，是安全的那一半。
    /// 物品层改由 `seam-one-copy-two-views` 处理：**只留一份** + 邻图渲染 + 点击路由，
    /// 见 `IsMirroredThing` 注释与 `docs/design/seam-one-copy-two-views.md`。
    ///
    /// 【幂等】同一格已有同 def 的污物就不再补，读档重复跑不会越堆越多。
    /// 【门控】总开关 + `vertexPatch`；只对**有无缝邻居**的图生效（普通图没有偏移概念）。
    /// </summary>
    internal static class SeamBandFilthMirror
    {
        private const string VoidDefName = "RimExodus_Void";
        private static TerrainDef voidDef;
        private static int runs;

        private static readonly List<SeamlessTileGraph.NeighborInfo> neighbors =
            new List<SeamlessTileGraph.NeighborInfo>();
        private static readonly List<ThingDef> pendingDefs = new List<ThingDef>();
        private static readonly List<IntVec3> pendingCells = new List<IntVec3>();

        internal static void Install(Harmony harmony)
        {
            try
            {
                var target = AccessTools.Method(typeof(Map), nameof(Map.FinalizeInit));
                if (target == null)
                {
                    Log.Warning("[RimExodus.Borderless] seam filth mirror not installed: Map.FinalizeInit not found");
                    return;
                }
                harmony.Patch(target, postfix: new HarmonyMethod(
                    AccessTools.Method(typeof(SeamBandFilthMirror), nameof(Postfix))));
                Log.Message("[RimExodus.Borderless] seam filth mirror bound (seam filth is mirrored to neighbours).");
            }
            catch (Exception ex)
            {
                Log.Warning("[RimExodus.Borderless] seam filth mirror bind failed: " + ex.Message);
            }
        }

        private static bool Active
        {
            get
            {
                if (!BorderlessSettings.MasterEnabled) return false;
                var settings = BorderlessMod.Settings;
                return settings == null || settings.vertexPatch;
            }
        }

        private static void Postfix(Map __instance)
        {
            if (!Active) return;
            if (__instance == null || __instance.Disposed) return;
            try
            {
                if (voidDef == null) voidDef = DefDatabase<TerrainDef>.GetNamedSilentFail(VoidDefName);
                if (voidDef == null) return;

                // **对全部已加载图各做一遍**，而不只是刚完成的那张：先完成的图（家园/旧图）在邻居还不存在时
                // 就跑过 FinalizeInit，只做自己会永久漏掉"只存在于邻图"的那一半（2026-12-08 实测：
                // map0 neighbours=0，而新图各自 mirrored 29–68）。新图每完成一次就把全体刷一遍，
                // 单次成本是"图数²×实体数"，只在生成期发生。
                var allMaps = Find.Maps;
                for (var t = 0; t < allMaps.Count; t++)
                {
                    var target = allMaps[t];
                    if (target == null || target.Disposed || target.IsPocketMap) continue;
                    if (!target.Tile.Valid) continue;
                    MirrorInto(target);
                }
                return;
            }
            catch (Exception ex)
            {
                if (runs++ < 3)
                    Log.Warning("[RimExodus.Borderless] seam filth mirror failed: " + ex.Message);
            }
        }

        /// <summary>把其它图的污物按 offset 镜像进 <paramref name="map"/>（幂等）。</summary>
        private static void MirrorInto(Map map)
        {
            try
            {

                // 注意：**不能用邻居表**。`RegisterNeighborBidirectional` 在 onComplete 才登记，
                // 而 `Map.FinalizeInit` 更早（2026-12-08 实测：用表拿到的邻居数恒为 0，整段被跳过）。
                // 这里改用"世界地图上的直接邻居 + 纯几何 offset"（与 SeamOverrie 生成期同一套算法）。
                var spawned = 0;
                var pairs = 0;
                var maps = Find.Maps;
                for (var i = 0; i < maps.Count; i++)
                {
                    var src = maps[i];
                    if (src == null || src.Disposed || src == map) continue;
                    if (src.IsPocketMap || !src.Tile.Valid || !map.Tile.Valid) continue;
                    if (src.Tile.Layer != map.Tile.Layer) continue;
                    if (map.Size.x != src.Size.x) continue;
                    if (!VertexPatch.TryComputeOffset(map.Tile, map.Size.x, src.Tile, src.Size.x, out var offset))
                        continue;
                    pairs++;
                    spawned += MirrorFrom(map, src, offset);
                }

                Report(map, spawned, pairs);
            }
            catch (Exception ex)
            {
                if (runs++ < 3)
                    Log.Warning("[RimExodus.Borderless] seam filth mirror failed: " + ex.Message);
            }
        }

        /// <summary>把 src 图上的污物按 offset 映射到 map；缺的补一份。返回补了多少个。</summary>
        private static int MirrorFrom(Map map, Map src, IntVec3 offset)
        {
            var all = src.listerThings.AllThings;
            if (all == null || all.Count == 0) return 0;

            pendingDefs.Clear();
            pendingCells.Clear();
            var srcGrid = src.terrainGrid;
            for (var i = 0; i < all.Count; i++)
            {
                // 只镜像**污物**（不可搬运、不会刷资源）。可搬运物品**不镜像**：
                // `seam-one-copy-two-views` 方案下物品只留一份，另一侧靠邻图渲染 + 点击路由看到/交互；
                // 复制物品会在两张图各搬一次 = 刷资源（2026-12-08 实测 `dupItems both` 曾因镜像抬到 17~24）。
                if (!(all[i] is Filth filth)) continue;
                if (filth.Destroyed || !filth.Spawned) continue;
                var srcCell = filth.PositionHeld;
                if (!srcCell.InBounds(src)) continue;
                // 对端那格是 void ⇒ 那是对端的"外面"，不参与镜像。
                if (srcGrid.TerrainAt(srcCell) == voidDef) continue;

                var cell = srcCell + offset;
                if (!cell.InBounds(map)) continue;
                if (map.terrainGrid.TerrainAt(cell) == voidDef) continue;
                if (HasSameFilth(map, cell, filth.def, filth)) continue;

                pendingDefs.Add(filth.def);
                pendingCells.Add(cell);
            }

            var spawned = 0;
            for (var i = 0; i < pendingDefs.Count; i++)
            {
                try
                {
                    var thing = ThingMaker.MakeThing(pendingDefs[i]);
                    GenSpawn.Spawn(thing, pendingCells[i], map);
                    spawned++;
                }
                catch
                {
                    // 单个失败不影响其余
                }
            }
            return spawned;
        }

        private static bool HasSameFilth(Map map, IntVec3 cell, ThingDef def, Thing like)
        {
            var list = map.thingGrid.ThingsListAt(cell);
            if (list == null) return false;
            for (var i = 0; i < list.Count; i++)
            {
                var t = list[i];
                if (t == null || t.Destroyed || t.def != def) continue;
                if (like.def.MadeFromStuff && like.Stuff != null && t.Stuff != like.Stuff) continue;
                return true;
            }
            return false;
        }

        /// <summary>dev 探针（`%TEMP%\rex-vertexdump` 门控）：不刷 Log.Message。</summary>
        private static void Report(Map map, int spawned, int neighborsCount)
        {
            try
            {
                if (!File.Exists(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rex-vertexdump"))) return;
                File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rex-filthmirror.txt"),
                    "map=" + map.uniqueID + " neighbours=" + neighborsCount + " mirrored=" + spawned + "\n");
            }
            catch
            {
            }
        }
    }
}
