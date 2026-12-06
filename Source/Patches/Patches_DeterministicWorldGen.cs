using System;
using System.Linq;
using HarmonyLib;
using RimExodus;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.Noise;

namespace RimExodusBorderless
{
    /// <summary>
    /// **实验**：世界坐标确定性的地形高度/肥力生成（2026-12-06，用户要求验证）。
    ///
    /// 【问题】原版 `GenStep_ElevationFertility` 每个地图用 `Rand` 随机一组 Perlin 参数、且按**地图本地坐标**
    /// 采样，所以两张相邻的 RimExodus 地图在重叠区各长各的：同一世界位置的地形/岩体形状不同，
    /// 六边形边上就会出现"岩石被切断、礁石浪圈错位"。RimExodus 目前只在 3 圈接缝带里靠 SeamOverride
    /// 单向照抄邻图数据来掩盖，带外无法一致。
    ///
    /// 【做法】Prefix 接管 `GenStep_ElevationFertility.Generate`：
    /// 1. 用**固定参数**（固定 seed/频率/旋转/细节强度）构建同一条噪声链（Perlin → 位移细节 → 拉伸 →
    ///    旋转 → 位移扭曲 → 拉伸 → 旋转 → ScaleBias），所有地图共用同一套参数；
    /// 2. 采样点用**世界坐标** = `本地格 + tileOrigin`（tileOrigin 是 RimExodus 的每图全局原点：
    ///    家园 (0,0)，邻图 = 生成源原点 + 邻居偏移；存盘、不重算）；
    /// 3. 结果写回 `MapGenerator.Elevation/Fertility`，然后跳过原方法。
    ///
    /// 这样所有地图在重叠区采到的是同一个连续场 ⇒ 由高度决定的海岸线/岩体形状天然对齐。
    ///
    /// 【限制/风险（默认关，实验）】
    /// - 山下高度系数（`HillinessForElevationGen`）和水面夹取仍是逐 tile 的：不同 hilliness 的相邻图
    ///   在接缝处会有高度台阶（接缝带的 SeamOverride 混合会盖掉一部分）；
    /// - 岩石**类型**仍由 `RockNoises` 按 tile 决定（形状对齐、贴图可能不同）；
    /// - 已生成的旧地图不会追溯，只有开启后新生成的地图生效；
    /// - 跳过原方法会改变 Rand 序列，同一地图与未开时生成的内容不同（设置项默认关）。
    /// </summary>
    internal static class DeterministicWorldGen
    {
        private const int SeedSalt = 0x5EA17;
        private static int probeLogged;

        /// <summary>世界种子（同一世界内所有地图一致；不同世界地形不同）。读不到时退回常量。</summary>
        internal static int WorldSeed()
        {
            try
            {
                var seedString = Current.Game?.World?.info?.seedString;
                if (!string.IsNullOrEmpty(seedString)) return GenText.StableStringHash(seedString) ^ SeedSalt;
            }
            catch { }
            return SeedSalt;
        }

        internal static bool Apply(Map map)
        {
            try
            {
                var settings = BorderlessMod.Settings;
                if (settings != null && settings.deterministicWorldGen && probeLogged < 4)
                {
                    probeLogged++;
                    Log.Warning("[RimExodus.Borderless] det-worldgen probe: on=True parent=" + (map?.Parent?.GetType().Name ?? "null")
                                + " pocket=" + (map != null && map.IsPocketMap)
                                + " gen=" + (map?.generatorDef?.defName ?? "null"));
                }
                if (settings == null || !settings.deterministicWorldGen) return true;
                if (!BorderlessSettings.MasterEnabled) return true;
                if (map == null || map.Disposed) return true;
                if (!(map.Parent is MapParent_SeamlessTile parent))
                {
                    // 家园/普通地块图也是无缝世界的一份子（tileOrigin 视为 0）。
                    // 口袋图（载具内部/远行队临时图等）不参与，避免误伤。
                    if (map.IsPocketMap) return true;
                    parent = null;
                }
                if (map.generatorDef != null && map.generatorDef.isUnderground) return true;

                var tileInfo = map.TileInfo;
                if (!DevIgnoreMutators()
                    && tileInfo.Mutators != null && tileInfo.Mutators.Any(m => m != null && m.preventNaturalElevation))
                    return true;

                var origin = parent != null ? parent.tileOrigin : UnityEngine.Vector2.zero;
                var seed = WorldSeed();

                var elevation = BuildElevationModule(seed);
                var fertility = BuildFertilityModule(seed + 7);

                var elevationFactor = HillinessFactor(tileInfo.HillinessForElevationGen);
                var waterClamp = tileInfo.WaterCovered ? 0f : float.MaxValue;

                var elevationGrid = MapGenerator.Elevation;
                var fertilityGrid = MapGenerator.Fertility;
                foreach (var cell in map.AllCells)
                {
                    var wx = cell.x + origin.x;
                    var wz = cell.z + origin.y;
                    var h = (float)elevation.GetValue(wx, 0.0, wz) * elevationFactor;
                    elevationGrid[cell] = Math.Min(h, waterClamp);
                    fertilityGrid[cell] = (float)fertility.GetValue(wx, 0.0, wz);
                }

                Log.Message("[RimExodus.Borderless] deterministic world gen: map " + map.uniqueID
                            + " tileOrigin=(" + origin.x.ToString("F0") + "," + origin.y.ToString("F0") + ")");
                return false;   // 跳过原方法
            }
            catch (Exception error)
            {
                Log.WarningOnce("[RimExodus.Borderless] deterministic world gen failed, fallback to vanilla: " + error, 0x0D3E17A1);
                return true;
            }
        }

        private static ModuleBase BuildElevationModule(int seed)
        {
            ModuleBase module = new Perlin(0.0195, 2.0, 0.5, 3, seed, QualityMode.High);
            module = MapNoiseUtility.AddDisplacementNoise(module, 0.045f, 7.5f, 4, seed + 11);
            module = new Scale(1.07f, 1.0, 1.0, module);
            module = new Rotate(0.0, 37.0, 0.0, module);
            module = MapNoiseUtility.AddDisplacementNoise(module, 0.015f, 7.5f, 3, seed + 23);
            module = new Scale(1.07f, 1.0, 1.0, module);
            module = new Rotate(0.0, 83.0, 0.0, module);
            return new ScaleBias(0.5, 0.5, module);
        }

        private static ModuleBase BuildFertilityModule(int seed)
        {
            ModuleBase module = new Perlin(0.021, 2.0, 0.5, 6, seed, QualityMode.High);
            return new ScaleBias(0.5, 0.5, module);
        }

        private static float HillinessFactor(Hilliness hilliness)
        {
            switch (hilliness)
            {
                case Hilliness.Flat: return MapGenTuning.ElevationFactorFlat;
                case Hilliness.SmallHills: return MapGenTuning.ElevationFactorSmallHills;
                case Hilliness.LargeHills: return MapGenTuning.ElevationFactorLargeHills;
                case Hilliness.Mountainous: return MapGenTuning.ElevationFactorMountains;
                case Hilliness.Impassable: return MapGenTuning.ElevationFactorImpassableMountains;
                default: return 1f;
            }
        }

        /// <summary>dev（`%TEMP%\rex-ignore-elevation-mutators`）：测试时绕过 preventNaturalElevation 保护。</summary>
        private static int devFrame = -9999;
        private static bool devIgnore;

        private static bool DevIgnoreMutators()
        {
            if (Time.frameCount - devFrame <= 30) return devIgnore;
            devFrame = Time.frameCount;
            try
            {
                devIgnore = System.IO.File.Exists(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rex-ignore-elevation-mutators"));
            }
            catch
            {
                devIgnore = false;
            }
            return devIgnore;
        }
    }

    [HarmonyPatch(typeof(GenStep_ElevationFertility), nameof(GenStep_ElevationFertility.Generate))]
    internal static class Patch_DeterministicWorldGen
    {
        private static bool Prefix(Map map)
        {
            return DeterministicWorldGen.Apply(map);
        }
    }
}

