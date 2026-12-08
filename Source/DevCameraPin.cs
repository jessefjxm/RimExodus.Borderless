// dev-only：发布构建用 `#if RIMEXODUS_DEV_PROBES` 排除（构建时 -p:DevProbes=true 才编进来）。
#if RIMEXODUS_DEV_PROBES
using System;
using System.Globalization;
using System.IO;
using HarmonyLib;
using RimExodus;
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
        private static float worldX = float.NaN;
        private static float worldZ;
        private static float worldSize;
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

                if (!float.IsNaN(worldX))
                {
                    var map = Find.CurrentMap;
                    if (map != null && !map.Disposed)
                    {
                        var origin = map.Parent is MapParent_SeamlessTile tp ? tp.tileOrigin : Vector2.zero;
                        targetX = worldX - origin.x;
                        targetZ = worldZ - origin.y;
                        targetSize = Mathf.Max(1f, worldSize);
                    }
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
                worldX = float.NaN;
                foreach (var line in File.ReadAllLines(path))
                {
                    var text = line.Trim();
                    // `worldCam=x,z,size`：世界坐标系钉住（跨图切焦点时同一机位不变），
                    // 用于 A/B "从两侧看同一块接缝" —— 2026-12-08 bug35。
                    if (text.StartsWith("worldCam=", StringComparison.Ordinal))
                    {
                        var wp = text.Substring(9).Split(',');
                        if (wp.Length >= 3
                            && float.TryParse(wp[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var wx)
                            && float.TryParse(wp[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var wz)
                            && float.TryParse(wp[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var ws))
                        {
                            worldX = wx;
                            worldZ = wz;
                            worldSize = Math.Max(1f, ws);
                        }
                        continue;
                    }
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
#endif
