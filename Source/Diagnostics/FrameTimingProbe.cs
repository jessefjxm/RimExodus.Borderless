// dev-only（-p:DevProbes=true）：逐帧 wall time + 切图帧分段归因。
// 门控 = `%TEMP%\rex-frametime.txt` 存在；日志追加写同一文件（先建空文件再开测，测完移进 work/）。
// 每行：f/dt/up/early/ref/body/focus/tint/pw/pwn/map/cam/cd/t/gc
//   dt    = 与上一帧 UpdatePlay 起点的墙钟差（≈帧时间）
//   up    = 本帧 Game.UpdatePlay 前缀(p950)→postfix 的总墙钟
//   early = p950→p90（焦点切换、FrameRepair、tint 提交等所有早于 REF 的前缀）
//   ref   = p90→REF(Last)之后（REF BeginFrame + 更晚的前缀）
//   body  = REF 之后→UpdatePlay 结束（tick、所有图的 MapUpdate/绘制提交）
//   focus = CameraFocusFollow.Tick 内部耗时
//   tint  = NativeSkyMesh.Build 耗时
//   pw    = Patch_CurrentMap_Prewarm.Prewarm 内部循环耗时，pwn = 实际重建的 section 数
// 2026-12-13 临时诊断设施：定位完成后随本轮一起退役，不要扩展成长期功能。
#if RIMEXODUS_DEV_PROBES
using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    internal static class FrameTimingProbe
    {
        private static readonly string Path =
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rex-frametime.txt");

        private static bool enabled;
        private static int gateCheckedFrame = -99999;
        private static readonly StringBuilder buffer = new StringBuilder(16384);
        private static int buffered;
        private static bool headerWritten;

        private static long frameStart;
        private static long markerEarly;
        private static long markerAfterRef;
        private static float lastRealtime = -1f;
        private static float frameDt;
        private static bool frameValid;

        private static int lastMapId = -1;
        private static float lastCamX;
        private static float lastCamZ;
        private static bool lastCamValid;

        private static int frameMapId = -1;
        private static int frameTicks = -1;
        private static int frameGc0 = -1;
        private static float frameCamX;
        private static float frameCamZ;
        private static bool frameCamValid;
        private static float frameCamDelta;

        private static double focusMs;
        private static double tintMs;
        private static double prewarmMs;
        private static double refMs;
        private static int prewarmSections;

        private static bool Gate
        {
            get
            {
                var f = Time.frameCount;
                if (f - gateCheckedFrame < 15) return enabled;
                gateCheckedFrame = f;
                try { enabled = File.Exists(Path); } catch { enabled = false; }
                return enabled;
            }
        }

        private static bool InMapView
        {
            get
            {
                try
                {
                    return Current.ProgramState == ProgramState.Playing
                        && Find.CurrentMap != null && !Find.CurrentMap.Disposed
                        && WorldRendererUtility.DrawingMap;
                }
                catch { return false; }
            }
        }

        /// <summary>门控存在且当前在画地图：其余仪器点只在此时计时。</summary>
        internal static bool Sampling => Gate && InMapView;

        private static double ToMs(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

        // ---------------- 仪器点（调用方 #if RIMEXODUS_DEV_PROBES 包裹） ----------------

        internal static long FocusBegin()
        {
            if (!Sampling) return 0L;
            return Stopwatch.GetTimestamp();
        }

        internal static void FocusEnd(long start)
        {
            if (start == 0L) return;
            focusMs += ToMs(Stopwatch.GetTimestamp() - start);
        }

        internal static long TintBegin()
        {
            if (!Sampling) return 0L;
            return Stopwatch.GetTimestamp();
        }

        internal static void TintEnd(long start)
        {
            if (start == 0L) return;
            tintMs += ToMs(Stopwatch.GetTimestamp() - start);
        }

        internal static long PrewarmBegin()
        {
            if (!Sampling) return 0L;
            return Stopwatch.GetTimestamp();
        }

        internal static void PrewarmEnd(long start, int sections)
        {
            if (start == 0L) return;
            prewarmMs += ToMs(Stopwatch.GetTimestamp() - start);
            prewarmSections += sections;
        }

        internal static long RefBegin()
        {
            if (!Sampling) return 0L;
            return Stopwatch.GetTimestamp();
        }

        internal static void RefEnd(long start)
        {
            if (start == 0L) return;
            refMs += ToMs(Stopwatch.GetTimestamp() - start);
        }

        // ---------------- 帧边界 ----------------

        internal static void BeginFrame()
        {
            frameStart = 0L;
            markerEarly = 0L;
            markerAfterRef = 0L;
            frameValid = false;
            focusMs = tintMs = prewarmMs = refMs = 0.0;
            prewarmSections = 0;

            if (!Sampling)
            {
                lastRealtime = -1f;
                lastMapId = -1;
                lastCamValid = false;
                return;
            }

            var now = Time.realtimeSinceStartup;
            frameDt = lastRealtime < 0f ? 0f : (now - lastRealtime) * 1000f;
            lastRealtime = now;
            frameStart = Stopwatch.GetTimestamp();
            frameValid = true;

            frameMapId = Find.CurrentMap.uniqueID;
            frameTicks = Find.TickManager != null ? Find.TickManager.TicksGame : -1;
            frameGc0 = GC.CollectionCount(0);

            frameCamValid = false;
            frameCamDelta = 0f;
            var driver = Find.CameraDriver;
            if (driver != null && CameraPan.Ready)
            {
                try
                {
                    var p = CameraPan.RootPosition(driver);
                    frameCamX = p.x;
                    frameCamZ = p.z;
                    frameCamValid = true;
                    if (lastCamValid)
                    {
                        var dx = p.x - lastCamX;
                        var dz = p.z - lastCamZ;
                        frameCamDelta = Mathf.Sqrt(dx * dx + dz * dz);
                    }
                }
                catch { frameCamValid = false; }
            }

            if (frameCamValid) { lastCamX = frameCamX; lastCamZ = frameCamZ; lastCamValid = true; }
            else lastCamValid = false;
        }

        internal static void MarkEarly()
        {
            if (frameStart == 0L) return;
            markerEarly = Stopwatch.GetTimestamp();
        }

        internal static void MarkAfterRef()
        {
            if (frameStart == 0L) return;
            markerAfterRef = Stopwatch.GetTimestamp();
        }

        internal static void EndFrame()
        {
            if (!frameValid || frameStart == 0L) return;
            var end = Stopwatch.GetTimestamp();
            var up = ToMs(end - frameStart);
            var early = markerEarly == 0L ? up : ToMs(markerEarly - frameStart);
            var refWin = refMs;
            var body = Math.Max(0.0, up - early - refWin);
            var gc = frameGc0 < 0 ? 0 : GC.CollectionCount(0) - frameGc0;
            var switched = lastMapId >= 0 && lastMapId != frameMapId;
            lastMapId = frameMapId;
            frameValid = false;

            buffer.Append("f=").Append(Time.frameCount)
                .Append(" dt=").Append(frameDt.ToString("F1"))
                .Append(" up=").Append(up.ToString("F2"))
                .Append(" early=").Append(early.ToString("F2"))
                .Append(" ref=").Append(refWin.ToString("F2"))
                .Append(" body=").Append(body.ToString("F2"))
                .Append(" focus=").Append(focusMs.ToString("F2"))
                .Append(" tint=").Append(tintMs.ToString("F2"))
                .Append(" pw=").Append(prewarmMs.ToString("F2"))
                .Append(" pwn=").Append(prewarmSections)
                .Append(" map=").Append(frameMapId)
                .Append(switched ? " SW" : "")
                .Append(" cam=").Append(frameCamValid ? frameCamX.ToString("F2") + "," + frameCamZ.ToString("F2") : "-")
                .Append(" cd=").Append(frameCamValid ? frameCamDelta.ToString("F3") : "-")
                .Append(" t=").Append(frameTicks)
                .Append(" gc=").Append(gc)
                .Append('\n');
            buffered++;

            // 切图帧、明显尖峰立即落盘，其余每 30 帧一批（避免每帧开关文件干扰计时）。
            if (switched || frameDt > 25f || buffered >= 30) Flush();
        }

        private static void Flush()
        {
            if (buffered == 0) return;
            try
            {
                if (!headerWritten)
                {
                    headerWritten = true;
                    File.AppendAllText(Path, "# rex-frametime v1 f dt up early ref body focus tint pw pwn map cam cd t gc\n");
                }
                File.AppendAllText(Path, buffer.ToString());
            }
            catch { /* dev 探针不影响游戏 */ }
            buffer.Length = 0;
            buffered = 0;
        }
    }

    // ---------------- Harmony 挂点（只排帧序，不改行为） ----------------

    [HarmonyPatch(typeof(Game), nameof(Game.UpdatePlay))]
    internal static class Patch_FrameTimingProbe_Begin
    {
        [HarmonyPriority(950)]
        private static void Prefix() => FrameTimingProbe.BeginFrame();
    }

    /// <summary>p90：早于 REF 的所有前缀都跑完（焦点 900 / FrameRepair 800 / tint 100）。</summary>
    [HarmonyPatch(typeof(Game), nameof(Game.UpdatePlay))]
    internal static class Patch_FrameTimingProbe_EarlyMarker
    {
        [HarmonyPriority(90)]
        private static void Prefix() => FrameTimingProbe.MarkEarly();
    }

    /// <summary>REF 的帧计划收集本体（RE 的 `MapRenderService.BeginFrame`），直接计耗时。</summary>
    [HarmonyPatch]
    internal static class Patch_FrameTimingProbe_RefBeginFrame
    {
        private static System.Reflection.MethodBase TargetMethod() =>
            AccessTools.Method(AccessTools.TypeByName("RimExodus.Maps.MapRenderService"), "BeginFrame");

        private static void Prefix(out long __state) => __state = FrameTimingProbe.RefBegin();

        private static void Postfix(long __state) => FrameTimingProbe.RefEnd(__state);
    }

    [HarmonyPatch(typeof(Game), nameof(Game.UpdatePlay))]
    internal static class Patch_FrameTimingProbe_End
    {
        [HarmonyPriority(-1000)]
        private static void Postfix() => FrameTimingProbe.EndFrame();
    }
}
#endif
