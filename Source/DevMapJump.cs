// dev-only：发布构建用 `#if RIMEXODUS_DEV_PROBES` 排除（构建时 -p:DevProbes=true 才编进来）。
#if RIMEXODUS_DEV_PROBES
using System;
using System.Globalization;
using System.IO;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// **dev-only** 地图跳转：`%TEMP%\rex-goto.txt` 里写 `map=&lt;uniqueID&gt;`（也接受裸数字），切一次 CurrentMap。
    ///
    /// 为什么需要：bug30/32/33 的现象都出现在"从一环看二环"这类机位上，靠鼠标在座位里点世界地图
    /// 既慢又不可复现。有了它，配合 `rex-harness.txt` 的 `cam=x,z,size`（<see cref="Patch_DevCameraPin"/>）
    /// 就能把镜头精确停到任意一张图的任意坐标。
    ///
    /// 只在文件内容变化时动作一次；文件删掉即失效。切图用 `Current.Game.CurrentMap =`，
    /// 与焦点补丁/验收台同一写法。
    /// </summary>
    [HarmonyPatch(typeof(CameraDriver), nameof(CameraDriver.Update))]
    internal static class Patch_DevMapJump
    {
        private static string lastValue = string.Empty;
        private static int lastCheckFrame = -9999;

        private static void Postfix()
        {
            try
            {
                if (Time.frameCount - lastCheckFrame < 30) return;
                lastCheckFrame = Time.frameCount;

                var path = Path.Combine(Path.GetTempPath(), "rex-goto.txt");
                if (!File.Exists(path)) { lastValue = string.Empty; return; }
                var text = File.ReadAllText(path).Trim();
                if (string.IsNullOrEmpty(text) || text == lastValue) return;
                var eq = text.IndexOf('=');
                var idText = (eq >= 0 ? text.Substring(eq + 1) : text).Trim();
                if (!int.TryParse(idText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var uid)) return;
                // 注意：`lastValue` 必须在**成功切图之后**才写。读档期间 `Current.Game == null`，
                // 若先把文件标记成"已消费"，文件里预先写好的 goto 就永远不会生效（2026-12-08 踩过）。
                if (Current.Game == null) return;

                var maps = Find.Maps;
                for (var i = 0; i < maps.Count; i++)
                {
                    var map = maps[i];
                    if (map == null || map.Disposed || map.uniqueID != uid) continue;
                    Current.Game.CurrentMap = map;
                    lastValue = text;
                    return;
                }
            }
            catch
            {
                // dev 探针失败不影响游戏
            }
        }
    }
}
#endif
