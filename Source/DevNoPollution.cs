// dev-only：发布构建用 `#if RIMEXODUS_DEV_PROBES` 排除（构建时 -p:DevProbes=true 才编进来）。
#if RIMEXODUS_DEV_PROBES
using System.IO;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// dev-only：`%TEMP%\rex-nopollution` 内容为 `on` 时让污染判定恒为 false，用来确认接缝色带
    /// 是不是"两张图污染状态不同"造成的。文件删掉或内容改成别的即恢复。
    /// </summary>
    [HarmonyPatch(typeof(PollutionGrid), nameof(PollutionGrid.IsPolluted))]
    internal static class Patch_DevNoPollution
    {
        private static readonly string Gate = Path.Combine(Path.GetTempPath(), "rex-nopollution");
        private static bool enabled;
        private static int lastCheck = -9999;

        private static bool Prefix(ref bool __result)
        {
            if (Time.frameCount - lastCheck > 60)
            {
                lastCheck = Time.frameCount;
                enabled = false;
                try
                {
                    if (File.Exists(Gate)) enabled = File.ReadAllText(Gate).Trim() == "on";
                }
                catch
                {
                    enabled = false;
                }
            }
            if (!enabled) return true;
            __result = false;
            return false;
        }
    }
}
#endif
