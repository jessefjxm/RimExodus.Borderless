#if RIMEXODUS_DEV_PROBES
using System.IO;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>dev-only：%TEMP%\rex-no-debuglog 存在时，关闭日志自动弹窗并持续关掉已开的日志窗。</summary>
    [StaticConstructorOnStartup]
    internal static class DevNoDebugLog
    {
        static DevNoDebugLog()
        {
            try
            {
                if (!File.Exists(Path.Combine(Path.GetTempPath(), "rex-no-debuglog"))) return;
                var field = AccessTools.Field("LudeonTK.EditWindow_Log:canAutoOpen");
                if (field != null) field.SetValue(null, false);
            }
            catch { }
        }
    }

    [HarmonyPatch(typeof(CameraDriver), nameof(CameraDriver.Update))]
    internal static class Patch_DevNoDebugLog
    {
        private static int lastFrame = -9999;
        private static void Postfix()
        {
            try
            {
                if (Time.frameCount - lastFrame < 20) return;
                lastFrame = Time.frameCount;
                if (!File.Exists(Path.Combine(Path.GetTempPath(), "rex-no-debuglog"))) return;
                var stack = Find.WindowStack;
                if (stack == null) return;
                var windows = stack.Windows;
                for (var i = windows.Count - 1; i >= 0; i--)
                {
                    var w = windows[i];
                    if (w == null) continue;
                    if (w.GetType().FullName == "LudeonTK.EditWindow_Log") w.Close(false);
                }
            }
            catch { }
        }
    }
}
#endif
