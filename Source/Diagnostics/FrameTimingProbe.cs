// dev-only（-p:DevProbes=true）：逐帧 wall time + 切图帧分段归因。
// 门控 = `%TEMP%\rex-frametime.txt` 存在；日志追加写同一文件（先建空文件再开测，测完移进 work/）。
// 每行：f/dt/up/early/ref/body/focus/tint/pw/pwn/map/cam/cd/t/gc/fw/fs/fpv/frc/clip/clipc/bld/bldc/frz/frzc/mu/muc/dsp/ce/cv
//   dt    = 与上一帧 UpdatePlay 起点的墙钟差（≈帧时间）
//   up    = 本帧 Game.UpdatePlay 前缀(p950)→postfix 的总墙钟
//   early = p950→p90（焦点切换、FrameRepair、tint 提交等所有早于 REF 的前缀）
//   ref   = p90→REF(Last)之后（REF BeginFrame + 更晚的前缀）
//   body  = REF 之后→UpdatePlay 结束（tick、所有图的 MapUpdate/绘制提交）
//   focus = CameraFocusFollow.Tick 内部耗时
//   tint  = NativeSkyMesh.Build 耗时
//   pw    = Patch_CurrentMap_Prewarm.Prewarm 内部循环耗时，pwn = 实际重建的 section 数
//   fw/fs/fpv/frc = Tick 内 EnsureRingAwake / CurrentMap setter(含其前后缀) / PrewarmView / RecollectPlans
//   clip/clipc = REF MapOverlayClipper.Clip 总耗时/调用数（含其内部 Build）
//   bld/bldc   = REF MapOverlayClipper.Build 耗时/调用数（cache miss 重建）
//   frz/frzc   = REF MapShaderState.Freeze 耗时/调用数；mu/muc = 所有 Map.MapUpdate 耗时/次数
//   dsp        = 本帧 MapOverlayClipper.Dispose 次数（切图 footprint 引用变化会整份清缓存）
//   ce/cv      = 采样时全部 clipper 的 entries 总数 / 已缓存网格顶点总数（内存口径）
// 2026-12-13 临时诊断设施：定位完成后随本轮一起退役，不要扩展成长期功能。
#if RIMEXODUS_DEV_PROBES
using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Reflection;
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
        private static double focusWakeMs;
        private static double focusSetMs;
        private static double focusPrewarmMs;
        private static double focusRecollectMs;
        private static double clipMs;
        private static int clipCalls;
        private static double buildMs;
        private static int buildCalls;
        private static double freezeMs;
        private static int freezeCalls;
        private static double mapUpdateMs;
        private static int mapUpdateCalls;
        private static int disposeCalls;
        private static int clipperEntries;
        private static int clipperVertices;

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

        internal static long FocusWakeBegin() => Active ? Stopwatch.GetTimestamp() : 0L;
        internal static void FocusWakeEnd(long start) { if (start != 0L) focusWakeMs += ToMs(Stopwatch.GetTimestamp() - start); }
        internal static long FocusSetBegin() => Active ? Stopwatch.GetTimestamp() : 0L;
        internal static void FocusSetEnd(long start) { if (start != 0L) focusSetMs += ToMs(Stopwatch.GetTimestamp() - start); }
        internal static long FocusPrewarmBegin() => Active ? Stopwatch.GetTimestamp() : 0L;
        internal static void FocusPrewarmEnd(long start) { if (start != 0L) focusPrewarmMs += ToMs(Stopwatch.GetTimestamp() - start); }
        internal static long FocusRecollectBegin() => Active ? Stopwatch.GetTimestamp() : 0L;
        internal static void FocusRecollectEnd(long start) { if (start != 0L) focusRecollectMs += ToMs(Stopwatch.GetTimestamp() - start); }

        internal static bool Active => frameValid;

        internal static long TimedBegin() => Active ? Stopwatch.GetTimestamp() : 0L;
        internal static void ClipEnd(long start, bool isBuild)
        {
            if (start == 0L) return;
            var ms = ToMs(Stopwatch.GetTimestamp() - start);
            if (isBuild) { buildMs += ms; buildCalls++; }
            else { clipMs += ms; clipCalls++; }
        }
        internal static void FreezeEnd(long start)
        {
            if (start == 0L) return;
            freezeMs += ToMs(Stopwatch.GetTimestamp() - start);
            freezeCalls++;
        }
        internal static void MapUpdateEnd(long start)
        {
            if (start == 0L) return;
            mapUpdateMs += ToMs(Stopwatch.GetTimestamp() - start);
            mapUpdateCalls++;
        }
        internal static void NoteDispose()
        {
            if (Active) disposeCalls++;
        }

        private static Type clipperType;
        private static Type runtimeType;
        private static FieldInfo renderingField;
        private static PropertyInfo runtimeCurrent;
        private static FieldInfo clippersField;
        private static FieldInfo entriesField;
        private static FieldInfo maskedEntriesField;
        private static FieldInfo entryMeshField;
        private static PropertyInfo meshVertexCount;
        private static bool statsResolved;
        private static bool statsFailed;

        private static void SampleClipperStats()
        {
            clipperEntries = 0;
            clipperVertices = 0;
            try
            {
                if (!statsResolved)
                {
                    statsResolved = true;
                    runtimeType = AccessTools.TypeByName("RimExodus.Maps.MapRuntime");
                    clipperType = AccessTools.TypeByName("RimExodus.Maps.MapOverlayClipper");
                    renderingField = runtimeType?.GetField("Rendering", BindingFlags.Public | BindingFlags.Instance);
                    runtimeCurrent = runtimeType?.GetProperty("Current", BindingFlags.Public | BindingFlags.Static);
                    entriesField = clipperType?.GetField("entries", BindingFlags.Instance | BindingFlags.NonPublic);
                    maskedEntriesField = clipperType?.GetField("maskedEntries", BindingFlags.Instance | BindingFlags.NonPublic);
                    var entryType = clipperType?.GetNestedType("Entry", BindingFlags.NonPublic);
                    entryMeshField = entryType?.GetField("Mesh", BindingFlags.Instance | BindingFlags.NonPublic);
                    var meshType = AccessTools.TypeByName("Waylith.Graphics.Meshes.Mesh");
                    meshVertexCount = meshType?.GetProperty("VertexCount", BindingFlags.Public | BindingFlags.Instance);
                    if (runtimeType == null || clipperType == null || renderingField == null || runtimeCurrent == null
                        || entriesField == null || entryMeshField == null || meshVertexCount == null)
                        statsFailed = true;
                }
                if (statsFailed) return;
                if (clippersField == null)
                {
                    var runtime = runtimeCurrent.GetValue(null);
                    var service = runtime == null ? null : renderingField.GetValue(runtime);
                    clippersField = service?.GetType().GetField("clippers", BindingFlags.Instance | BindingFlags.NonPublic);
                }
                if (clippersField == null) return;
                var rt = runtimeCurrent.GetValue(null);
                var rendering = rt == null ? null : renderingField.GetValue(rt);
                if (rendering == null) return;
                var dict = clippersField.GetValue(rendering) as IDictionary;
                if (dict == null) return;
                foreach (var clipper in dict.Values)
                {
                    if (clipper == null) continue;
                    AccumulateStore(entriesField.GetValue(clipper) as IDictionary);
                    AccumulateStore(maskedEntriesField?.GetValue(clipper) as IDictionary);
                }
            }
            catch { statsFailed = true; }
        }

        private static void AccumulateStore(IDictionary store)
        {
            if (store == null) return;
            clipperEntries += store.Count;
            foreach (var value in store.Values)
            {
                if (value == null) continue;
                var mesh = entryMeshField.GetValue(value);
                if (mesh == null) continue;
                try { clipperVertices += Convert.ToInt32(meshVertexCount.GetValue(mesh)); } catch { }
            }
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
            focusWakeMs = focusSetMs = focusPrewarmMs = focusRecollectMs = 0.0;
            clipMs = buildMs = freezeMs = mapUpdateMs = 0.0;
            clipCalls = buildCalls = freezeCalls = mapUpdateCalls = disposeCalls = 0;
            clipperEntries = clipperVertices = 0;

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
            if (switched || frameDt > 25f || Time.frameCount % 60 == 0) SampleClipperStats();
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
                .Append(" fw=").Append(focusWakeMs.ToString("F2"))
                .Append(" fs=").Append(focusSetMs.ToString("F2"))
                .Append(" fpv=").Append(focusPrewarmMs.ToString("F2"))
                .Append(" frc=").Append(focusRecollectMs.ToString("F2"))
                .Append(" clip=").Append(clipMs.ToString("F2"))
                .Append(" clipc=").Append(clipCalls)
                .Append(" bld=").Append(buildMs.ToString("F2"))
                .Append(" bldc=").Append(buildCalls)
                .Append(" frz=").Append(freezeMs.ToString("F2"))
                .Append(" frzc=").Append(freezeCalls)
                .Append(" mu=").Append(mapUpdateMs.ToString("F2"))
                .Append(" muc=").Append(mapUpdateCalls)
                .Append(" dsp=").Append(disposeCalls)
                .Append(" ce=").Append(clipperEntries)
                .Append(" cv=").Append(clipperVertices)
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
                    File.AppendAllText(Path, "# rex-frametime v2 f dt up early ref body focus tint pw pwn map cam cd t gc fw fs fpv frc clip clipc bld bldc frz frzc mu muc dsp ce cv\n");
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

    /// <summary>REF 覆盖层裁切（命中/重建总耗时）；Build 单独计时看 cache miss。</summary>
    [HarmonyPatch]
    internal static class Patch_FrameTimingProbe_ClipperClip
    {
        private static MethodBase TargetMethod()
        {
            var type = AccessTools.TypeByName("RimExodus.Maps.MapOverlayClipper");
            return type == null ? null : AccessTools.Method(type, "Clip");
        }
        private static void Prefix(out long __state) => __state = FrameTimingProbe.TimedBegin();
        private static void Postfix(long __state) => FrameTimingProbe.ClipEnd(__state, false);
    }

    [HarmonyPatch]
    internal static class Patch_FrameTimingProbe_ClipperBuild
    {
        private static MethodBase TargetMethod()
        {
            var type = AccessTools.TypeByName("RimExodus.Maps.MapOverlayClipper");
            return type == null ? null : AccessTools.Method(type, "Build");
        }
        private static void Prefix(out long __state) => __state = FrameTimingProbe.TimedBegin();
        private static void Postfix(long __state) => FrameTimingProbe.ClipEnd(__state, true);
    }

    [HarmonyPatch]
    internal static class Patch_FrameTimingProbe_ClipperDispose
    {
        private static MethodBase TargetMethod()
        {
            var type = AccessTools.TypeByName("RimExodus.Maps.MapOverlayClipper");
            return type == null ? null : AccessTools.Method(type, "Dispose");
        }
        private static void Postfix() => FrameTimingProbe.NoteDispose();
    }

    [HarmonyPatch]
    internal static class Patch_FrameTimingProbe_Freeze
    {
        private static MethodBase TargetMethod()
        {
            var type = AccessTools.TypeByName("RimExodus.Maps.MapShaderState");
            return type == null ? null : AccessTools.Method(type, "Freeze");
        }
        private static void Prefix(out long __state) => __state = FrameTimingProbe.TimedBegin();
        private static void Postfix(long __state) => FrameTimingProbe.FreezeEnd(__state);
    }

    [HarmonyPatch(typeof(Map), nameof(Map.MapUpdate))]
    internal static class Patch_FrameTimingProbe_MapUpdate
    {
        private static void Prefix(out long __state) => __state = FrameTimingProbe.TimedBegin();
        private static void Postfix(long __state) => FrameTimingProbe.MapUpdateEnd(__state);
    }

    [HarmonyPatch(typeof(Game), nameof(Game.UpdatePlay))]
    internal static class Patch_FrameTimingProbe_End
    {
        [HarmonyPriority(-1000)]
        private static void Postfix() => FrameTimingProbe.EndFrame();
    }
}
#endif
