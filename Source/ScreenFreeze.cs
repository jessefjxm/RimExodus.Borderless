using System;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 切图/过缝时的"画面冻结 1~2 帧"（用户定夺 2026-11-29，方案 A）：
    /// 切换 CurrentMap 的那一刻把当前画面抓成一张贴图，接下来 1~2 帧全屏贴回去。
    /// 这样"新地图首帧还没铺满/渲染器整体换一套"的那一下被旧画面盖住，看不出闪烁；
    /// 代价是这一两帧画面是静止的（失去焦点的旧地图光影会跟着定格，用户已接受）。
    ///
    /// 抓屏用 `Texture2D.ReadPixels`（读的是上一帧已渲染的后缓冲）；失败只记一条 ErrorOnce 并不冻结。
    /// </summary>
    [StaticConstructorOnStartup]
    internal static class ScreenFreeze
    {
        private static Texture2D frozen;
        private static int untilFrame = -1;
        private static bool reported;
        internal static readonly bool DumpEnabled = GenCommandLine.CommandLineArgPassed("-borderlessfreezedump");
        private static int freezeId;
        private static int drawnForFreeze = -1;

        /// <summary>
        /// ⚠️ 2026-11-29 实测：这套运行时里 `Texture2D.ReadPixels` 抓到的是**纯黑**帧（dump 出来全黑），
        /// 于是"冻结"反而变成每切一次图闪一下黑屏——比原来更糟。现在**默认完全不启用**，
        /// 只在显式传 `-borderlessfreezeforce` 时才会抓屏覆盖（留作将来换别的抓屏方案时复用）。
        /// </summary>
        internal static readonly bool ForceEnabled = GenCommandLine.CommandLineArgPassed("-borderlessfreezeforce");

        /// <summary>测试用：`-borderlessfreezeframes=180` 把冻结帧数调大，方便人工截图确认覆盖层内容。</summary>
        internal static int FreezeFrames
        {
            get
            {
                try
                {
                    foreach (var arg in System.Environment.GetCommandLineArgs())
                    {
                        if (arg != null && arg.StartsWith("-borderlessfreezeframes="))
                            return int.Parse(arg.Substring("-borderlessfreezeframes=".Length));
                    }
                }
                catch { }
                return 2;
            }
        }

        /// <summary>
        /// 2026-11-29 第 2 版：`Texture2D.ReadPixels` 在这套运行时里拿到纯黑，改用
        /// `ScreenCapture.CaptureScreenshotAsTexture()`（引擎截图路径，已实测可产出真实画面）。
        /// 它读的是"上一帧已经渲染完的后缓冲"，正好是切图那一刻屏幕上还显示的那一帧。
        /// </summary>
        internal static void CaptureAndFreeze() => CaptureAndFreeze(FreezeFrames);

        internal static void CaptureAndFreeze(int frames)
        {
            if (!ForceEnabled) return;
            try
            {
                var w = Screen.width;
                var h = Screen.height;
                if (w <= 0 || h <= 0) return;
                if (frozen == null || frozen.width != w || frozen.height != h)
                {
                    if (frozen != null) UnityEngine.Object.Destroy(frozen);
                    frozen = new Texture2D(w, h, TextureFormat.RGB24, false);
                }
                var shot = ScreenCapture.CaptureScreenshotAsTexture();
                if (shot == null)
                {
                    if (!reported)
                    {
                        reported = true;
                        Log.ErrorOnce("[RimExodus.Borderless] screen freeze: CaptureScreenshotAsTexture returned null.", 0x0B0D3F02);
                    }
                    return;
                }
                if (frozen != null) UnityEngine.Object.Destroy(frozen);
                frozen = shot;
                untilFrame = Time.frameCount + Mathf.Max(1, frames);
                if (CameraRange.ProbeEnabled)
                    Log.Message("[RimExodus.Borderless] freeze capture: frames=" + frames
                        + " now=" + Time.frameCount + " until=" + untilFrame);
                freezeId++;
                if (DumpEnabled)
                {
                    try
                    {
                        var dir = System.IO.Path.Combine(GenFilePaths.SaveDataFolderPath, "RimExodusFreezeDump");
                        System.IO.Directory.CreateDirectory(dir);
                        System.IO.File.WriteAllBytes(System.IO.Path.Combine(dir, "freeze_" + freezeId.ToString("000") + ".png"),
                            frozen.EncodeToPNG());
                    }
                    catch (Exception dex)
                    {
                        Log.Warning("[RimExodus.Borderless] freeze dump failed: " + dex.Message);
                    }
                }
            }
            catch (Exception ex)
            {
                if (!reported)
                {
                    reported = true;
                    Log.ErrorOnce("[RimExodus.Borderless] screen freeze capture failed: " + ex.Message, 0x0B0D3F01);
                }
            }
        }

        /// <summary>由 GameComponentOnGUI 调用：冻结窗口内把旧画面全屏画回去。</summary>
        internal static void DrawOnGUI()
        {
            if (frozen == null || Time.frameCount > untilFrame) return;
            try
            {
                if (CameraRange.ProbeEnabled && drawnForFreeze != freezeId)
                {
                    drawnForFreeze = freezeId;
                    Log.Message("[RimExodus.Borderless] freeze drawn id=" + freezeId
                        + " now=" + Time.frameCount + " until=" + untilFrame
                        + " size=" + Screen.width + "x" + Screen.height);
                }
                GUI.DrawTexture(new Rect(0f, 0f, Screen.width, Screen.height), frozen, ScaleMode.StretchToFill, false);
            }
            catch
            {
                untilFrame = -1;
            }
        }
    }
}
