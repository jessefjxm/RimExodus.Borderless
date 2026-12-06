using System.Reflection;
using HarmonyLib;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 让 `Map.NextGenSeed` **跨进程稳定**（2026-12-06，来自 11 月旧实验 `Patches_NextGenSeed.cs` 的结论）。
    ///
    /// 原版：`NextGenSeed => HashCode.Combine(tileHash, generatedId++, World.info.Seed)`。
    /// `System.HashCode` 的种子是**每进程随机**的，所以同一个地图在两个进程里生成的
    /// `NextGenSeed` 不同——所有用 `map.NextGenSeed` 播种的生成步骤（美术、污渍、散布）都会漂。
    ///
    /// 这里换成 FNV-1a（跨进程稳定），并保持原语义：每次读取 `generatedId` 自增一次。
    /// 受 `deterministicWorldGen` 门控（默认开）；旧档不受影响（只在生成时用到）。
    /// </summary>
    [HarmonyPatch(typeof(Map), "get_NextGenSeed")]
    internal static class Patch_NextGenSeed
    {
        private static FieldInfo generatedIdField;
        private static bool warned;

        private static bool Prefix(Map __instance, ref int __result)
        {
            try
            {
                var settings = BorderlessMod.Settings;
                if (settings == null || !settings.deterministicWorldGen) return true;
                if (__instance == null) return true;

                generatedIdField = generatedIdField ?? AccessTools.Field(typeof(Map), "generatedId");
                if (generatedIdField == null) return true;

                var tile = __instance.TileInfo.tile;
                var tileHash = tile.Valid ? tile.GetHashCode() : __instance.uniqueID;
                var generated = (int)generatedIdField.GetValue(__instance);
                generatedIdField.SetValue(__instance, generated + 1);

                var seed = Find.World?.info?.Seed ?? 0;
                var hash = Fnv(seed, tileHash, generated);
                __result = hash;
                return false;
            }
            catch (System.Exception error)
            {
                if (!warned)
                {
                    warned = true;
                    Log.Warning("[RimExodus.Borderless] NextGenSeed patch failed, fallback to vanilla: " + error.Message);
                }
                return true;
            }
        }

        /// <summary>FNV-1a over three ints, masked to a positive int (same as the 2026-11 experiment).</summary>
        private static int Fnv(int a, int b, int c)
        {
            var hash = 2166136261u;
            hash = Mix(hash, a);
            hash = Mix(hash, b);
            hash = Mix(hash, c);
            return (int)(hash & 0x7FFFFFFF);
        }

        private static uint Mix(uint hash, int value)
        {
            for (var i = 0; i < 4; i++)
            {
                hash ^= (byte)(value >> (i * 8));
                hash *= 16777619u;
            }
            return hash;
        }
    }
}
