using System;
using System.Globalization;
using System.IO;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// dev-only 相机钉住：读 `%TEMP%\rex-harness.txt` 里的 `cam=x,z,size`，每帧把镜头推回该点。
    ///
    /// 为什么需要它：座位/读档后 RE 会把镜头夹回合法区域，每次落点都不一样，复现不了"用户报的那个机位"。
    /// 只在文件存在时生效；删掉文件立即恢复原版行为。文件门控，不写设置、不进正式发布行为。
    /// </summary>
    [HarmonyPatch(typeof(CameraDriver), nameof(CameraDriver.Update))]
    internal static class Patch_DevCameraPin
    {
        private static readonly AccessTools.FieldRef<CameraDriver, Vector3> rootPosRef =
            AccessTools.FieldRefAccess<CameraDriver, Vector3>("rootPos");

        private static readonly AccessTools.FieldRef<CameraDriver, float> desiredSizeRef =
            AccessTools.FieldRefAccess<CameraDriver, float>("desiredSize");

        private static float targetX = float.NaN;
        private static float targetZ;
        private static float targetSize;
        private static int lastCheckFrame = -9999;

        private static void Postfix(CameraDriver __instance)
        {
            try
            {
                if (Time.frameCount - lastCheckFrame > 30)
                {
                    lastCheckFrame = Time.frameCount;
                    ReadConfig();
                }

                if (float.IsNaN(targetX)) return;
                var root = rootPosRef(__instance);
                if (Math.Abs(root.x - targetX) < 0.01f && Math.Abs(root.z - targetZ) < 0.01f
                    && Math.Abs(__instance.RootSize - targetSize) < 0.01f) return;

                rootPosRef(__instance) = new Vector3(targetX, root.y, targetZ);
                desiredSizeRef(__instance) = targetSize;
            }
            catch
            {
                // dev 探针失败不影响游戏
            }
        }

        private static void ReadConfig()
        {
            try
            {
                var path = Path.Combine(Path.GetTempPath(), "rex-harness.txt");
                targetX = float.NaN;
                if (!File.Exists(path)) return;
                foreach (var line in File.ReadAllLines(path))
                {
                    var text = line.Trim();
                    if (string.IsNullOrEmpty(text) || !text.StartsWith("cam=")) continue;
                    var parts = text.Substring(4).Split(',');
                    if (parts.Length < 3) continue;
                    if (!float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)) continue;
                    if (!float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var z)) continue;
                    if (!float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var size)) continue;
                    targetX = x;
                    targetZ = z;
                    targetSize = Math.Max(1f, size);
                    return;
                }
            }
            catch
            {
                targetX = float.NaN;
            }
        }
    }
}
