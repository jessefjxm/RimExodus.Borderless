using System.Reflection;
using HarmonyLib;
using RimExodus;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.Noise;

namespace RimExodusBorderless
{
    /// <summary>
    /// 世界坐标确定性的**地形贴片**（2026-12-06 第二批）：沙地/苔藓/浅水这类 `TerrainPatchMaker` 补丁，
    /// 原版每张地图用 `Rand` 随机一个 Perlin 种子、并按**地图本地坐标**采样，所以两张相邻无缝图在接缝两侧
    /// 的贴片边界对不上（沙滩曲线断层、海水深浅分界错位、礁石外的沙环错位）。
    ///
    /// 做法：Postfix `TerrainPatchMaker.Init`，把它的私有 `noise` 换成
    /// 「固定种子 + 世界坐标（本地格 + tileOrigin）」的 Perlin；
    /// 种子 = 世界种子 ^ 该贴片目标地形 shortHash（同世界的所有地图一致）。
    ///
    /// 受 `deterministicWorldGen` 门控（默认开），只影响之后生成的地图；旧档不追溯。
    /// </summary>
    internal static class DeterministicTerrainPatches
    {
        private static FieldInfo noiseField;
        private static bool installTried;

        internal static void Install(Harmony harmony)
        {
            if (installTried) return;
            installTried = true;
            try
            {
                var target = AccessTools.Method(typeof(TerrainPatchMaker), "Init");
                if (target == null)
                {
                    Log.Warning("[RimExodus.Borderless] TerrainPatchMaker.Init not found; deterministic terrain patches disabled.");
                    return;
                }
                harmony.Patch(target, postfix: new HarmonyMethod(AccessTools.Method(typeof(DeterministicTerrainPatches), nameof(Postfix))));
                var rockInit = AccessTools.Method(typeof(RockNoises), nameof(RockNoises.Init));
                if (rockInit != null)
                {
                    harmony.Patch(rockInit, postfix: new HarmonyMethod(AccessTools.Method(typeof(DeterministicTerrainPatches), nameof(RockPostfix))));
                }
                Log.Warning("[RimExodus.Borderless] deterministic terrain patches installed");
            }
            catch (System.Exception error)
            {
                Log.Warning("[RimExodus.Borderless] deterministic terrain patches not installed: " + error.Message);
            }
        }

        private static void Postfix(TerrainPatchMaker __instance, Map map)
        {
            try
            {
                var settings = BorderlessMod.Settings;
                if (settings == null || !settings.deterministicWorldGen) return;
                if (!BorderlessSettings.MasterEnabled) return;
                if (__instance == null || map == null || map.Disposed) return;
                if (map.IsPocketMap) return;
                var thresholds = __instance.thresholds;
                if (thresholds == null || thresholds.Count == 0 || thresholds[0]?.terrain == null) return;

                noiseField = noiseField ?? AccessTools.Field(typeof(TerrainPatchMaker), "noise");
                if (noiseField == null) return;

                var origin = map.Parent is MapParent_SeamlessTile tileParent
                    ? tileParent.tileOrigin
                    : Vector2.zero;
                var seed = DeterministicWorldGen.WorldSeed() ^ (thresholds[0].terrain.shortHash * 31);

                ModuleBase perlin = new Perlin(
                    __instance.perlinFrequency,
                    __instance.perlinLacunarity,
                    __instance.perlinPersistence,
                    __instance.perlinOctaves,
                    seed,
                    QualityMode.Medium);
                noiseField.SetValue(__instance, new WorldOffsetModule(perlin, origin.x, origin.y));
            }
            catch (System.Exception error)
            {
                Log.WarningOnce("[RimExodus.Borderless] deterministic terrain patch failed: " + error.Message, 0x51A7C3D2);
            }
        }

        /// <summary>
        /// 岩石**种类**也逐图随机（`RockNoises.Init` 用 `Rand` 播种、按本地坐标采样）。
        /// 这里把每个 rockDef 的噪声换成固定种子 + 世界坐标；相邻 tile 的候选岩石集合相同时，
        /// 同一世界位置就会选到同一种岩石（集合不同是 tile 的世界属性，改不了）。
        /// </summary>
        private static void RockPostfix(Map map)
        {
            try
            {
                var settings = BorderlessMod.Settings;
                if (settings == null || !settings.deterministicWorldGen) return;
                if (!BorderlessSettings.MasterEnabled) return;
                if (map == null || map.Disposed || map.IsPocketMap) return;
                var list = RockNoises.rockNoises;
                if (list == null) return;

                var origin = map.Parent is MapParent_SeamlessTile tileParent
                    ? tileParent.tileOrigin
                    : Vector2.zero;
                var seed = DeterministicWorldGen.WorldSeed();

                // 候选岩石集合统一成**生成源地图**（当前图）的天然岩石：相邻 tile 的
                // `NaturalRockTypesIn` 常常不同，集合不同时同一世界位置必然选出不同种类
                // （用户 2026-12-06「岩石一致性」的残留）。11 月旧实验的
                // `Patches_NeighborRockMatch` 就是这个思路。
                var candidates = new System.Collections.Generic.List<ThingDef>();
                var mapRocks = Find.World?.NaturalRockTypesIn(map.Tile);
                if (mapRocks != null) candidates.AddRange(mapRocks);
                var source = Find.CurrentMap;
                if (source != null && !source.Disposed && source != map && source.Tile.Valid && map.Tile.Valid)
                {
                    var sourceRocks = Find.World?.NaturalRockTypesIn(source.Tile);
                    if (sourceRocks != null)
                    {
                        var sourceList = new System.Collections.Generic.List<ThingDef>(sourceRocks);
                        if (sourceList.Count > 0) candidates = sourceList;
                    }
                }
                if (candidates.Count == 0) return;

                var rebuilt = new System.Collections.Generic.List<RockNoises.RockNoise>(candidates.Count);
                for (var i = 0; i < candidates.Count; i++)
                {
                    var rockDef = candidates[i];
                    if (rockDef == null) continue;
                    var entry = new RockNoises.RockNoise
                    {
                        rockDef = rockDef,
                        noise = new WorldOffsetModule(
                            new Perlin(0.005, 2.0, 0.5, 6, seed ^ (rockDef.shortHash * 31), QualityMode.Medium),
                            origin.x, origin.y)
                    };
                    rebuilt.Add(entry);
                }
                if (rebuilt.Count > 0) RockNoises.rockNoises = rebuilt;
            }
            catch (System.Exception error)
            {
                Log.WarningOnce("[RimExodus.Borderless] deterministic rock noise failed: " + error.Message, 0x6B2D91A4);
            }
        }

        /// <summary>把「地图本地坐标」的采样点平移到「世界坐标」。</summary>
        private sealed class WorldOffsetModule : ModuleBase
        {
            private readonly ModuleBase inner;
            private readonly double offsetX;
            private readonly double offsetZ;

            internal WorldOffsetModule(ModuleBase inner, double offsetX, double offsetZ) : base(1)
            {
                this.inner = inner;
                this.offsetX = offsetX;
                this.offsetZ = offsetZ;
                modules[0] = inner;
            }

            public override double GetValue(double x, double y, double z)
                => inner.GetValue(x + offsetX, y, z + offsetZ);
        }
    }
}


