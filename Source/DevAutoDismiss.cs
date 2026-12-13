// dev-only：发布构建用 `#if RIMEXODUS_DEV_PROBES` 排除（构建时 -p:DevProbes=true 才编进来）。
#if RIMEXODUS_DEV_PROBES
using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// **dev-only** 自动关闭读档时弹出的交互对话框：`%TEMP%\rex-dismiss-dialogs` 存在时，
    /// 每帧把窗口栈里的 `Dialog_NodeTree*` / `Dialog_MessageBox` / `Page_*` 关掉。
    ///
    /// 为什么需要：用户的整合包读档会连续弹十几个"新派系"对话（每个都暂停游戏、挡住屏幕中心），
    /// 鼠标点完一批又冒一批，实机上根本拿不到接缝截图；而且对话框开着时 `0 TPS`，
    /// 新区块的 section 不重建，缩远看就是整屏黑。
    ///
    /// 实现要点（2026-12-08 反编译核对）：`WindowStack` **没有** `TryRemove`；
    /// 正确出口是 `Window.Close(bool)`（public virtual），栈视图用 public 的 `Windows`（IList 只读）。
    /// 之前按 `TryRemove` 反射解析，`AccessTools.Method` 返回 null 就静默失效了。
    /// </summary>
    [HarmonyPatch(typeof(CameraDriver), nameof(CameraDriver.Update))]
    internal static class Patch_DevAutoDismiss
    {
        private static int lastCheckFrame = -9999;
        private static readonly List<Window> scratch = new List<Window>();
        private static bool autoOpenDisabled;

        private static void Postfix()
        {
            try
            {
                if (Time.frameCount - lastCheckFrame < 20) return;
                lastCheckFrame = Time.frameCount;

                var flag = Path.Combine(Path.GetTempPath(), "rex-dismiss-dialogs");
                if (!File.Exists(flag)) return;

                // 只关一次不够：RE 的 PerfProbe 每 600 ticks 写日志，日志窗口会按 canAutoOpen
                // 再次自动弹出，弹着的时候 WindowsPreventCameraMotion=true，键盘平移整段失效。
                // 这里顺手把 canAutoOpen 静态开关关掉（等价于 UI 上点一次 "Auto-open is ON"）。
                if (!autoOpenDisabled)
                {
                    autoOpenDisabled = true;
                    try
                    {
                        var logType = AccessTools.TypeByName("LudeonTK.EditWindow_Log");
                        var field = logType != null ? AccessTools.Field(logType, "canAutoOpen") : null;
                        if (field != null) field.SetValue(null, false);
                    }
                    catch { }
                }

                var stack = Find.WindowStack;
                if (stack == null || stack.Count == 0) return;

                scratch.Clear();
                var windows = stack.Windows;
                for (var i = 0; i < windows.Count; i++)
                {
                    var window = windows[i];
                    if (window == null) continue;
                    var name = window.GetType().Name;
                    // VEF（Vanilla Expanded Framework）的派系补全对话继承的是 `Window` 而不是
                    // `Dialog_NodeTree`，按类名/基类都容易漏 —— 直接用它的类名匹配（2026-12-08 实测：
                    // 之前只匹配 Dialog_NodeTree*，所以用户整合包里"一直关不掉"的就是它）。
                    if (name == "Dialog_NewFactionSpawning" || name == "Dialog_NewFactionSpawningSettlements"
                        || name == "Dialog_NodeTree" || name == "Dialog_NodeTreeWithFactionInfo"
                        || name == "Dialog_MessageBox" || name == "Dialog_ChooseMemes"
                        || name == "Dialog_ChooseIdeoSymbols"
                        || name.StartsWith("Page_", StringComparison.Ordinal)
                        || name.StartsWith("EditWindow_Log", StringComparison.Ordinal))
                        scratch.Add(window);
                }

                for (var i = 0; i < scratch.Count; i++)
                {
                    try { scratch[i].Close(false); } catch { }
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
