// dev-only：把相机钉到邻图一块岩石/建筑上，让真实鼠标点击屏幕中心即可走
// Selector.SelectInternal 的跨图路径。门控：profile 根目录 `rex-real-click-helper`。
// 报告：`rex-real-click.txt`。发布构建不包含。
#if RIMEXODUS_DEV_PROBES
using System;
using System.IO;
using System.Text;
using HarmonyLib;
using RimExodus;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    internal static class DevRealClickHelper
    {
        private const string GateFile = "rex-real-click-helper";
        private const string ReportFile = "rex-real-click.txt";

        private static bool initialized;
        private static bool active;
        private static bool armed;
        private static bool done;
        private static bool screenReady;
        private static int startFrame;
        private static float readyAt = -1f;
        private static Map from;
        private static Map targetMap;
        private static Thing targetThing;
        private static Vector3 targetWorld;
        private static string shotDir;
        private static bool beforeShot;
        private static float switchAt = -1f;
        private static bool shot1, shot10, shot60;

        private static void Capture(string name)
        {
            if (shotDir == null) return;
            try
            {
                ScreenCapture.CaptureScreenshot(Path.Combine(shotDir, name + ".png"));
                File.AppendAllText(Path.Combine(shotDir, "timeline.txt"),
                    name + " current=" + (Find.CurrentMap != null ? Find.CurrentMap.uniqueID : -1)
                    + " root=" + (Find.CameraDriver != null ? CameraPan.RootPosition(Find.CameraDriver).ToString() : "-")
                    + "\n");
            }
            catch { }
        }

        private static void Timeline()
        {
            if (switchAt < 0f) return;
            var elapsed = Time.realtimeSinceStartup - switchAt;
            if (!shot1 && elapsed >= 1f) { shot1 = true; Capture("after1"); }
            if (!shot10 && elapsed >= 10f) { shot10 = true; Capture("after10"); }
            if (!shot60 && elapsed >= 60f) { shot60 = true; Capture("after60"); }
        }

        internal static bool SuppressFocus => active && !done;
        internal static bool Active => active;

        [HarmonyPatch(typeof(Game), nameof(Game.UpdatePlay))]
        private static class GameTick
        {
            private static void Postfix() => Tick();
        }

        [HarmonyPatch(typeof(CameraDriver), nameof(CameraDriver.Update))]
        private static class CameraTick
        {
            private static void Postfix(CameraDriver __instance) => Pin(__instance);
        }

        [HarmonyPatch(typeof(Selector), "SelectInternal")]
        private static class ClickProbe
        {
            private static Vector3 preRoot;
            private static int preMap = -1;

            private static void Prefix(object obj)
            {
                if (!active || done) return;
                var driver = Find.CameraDriver;
                if (driver == null) return;
                preRoot = CameraPan.RootPosition(driver);
                preMap = Find.CurrentMap != null ? Find.CurrentMap.uniqueID : -1;
                var thing = obj as Thing;
                Line("CLICK before root=" + preRoot + " current=" + preMap
                     + " thing=" + (thing != null ? thing.def.defName + "@" + thing.Position
                         + " map=" + thing.MapHeld.uniqueID : "-"));
            }

            private static void Postfix()
            {
                if (!active || done) return;
                var driver = Find.CameraDriver;
                Line("CLICK after root=" + (driver != null ? CameraPan.RootPosition(driver) : Vector3.zero)
                     + " current=" + (Find.CurrentMap != null ? Find.CurrentMap.uniqueID : -1));
                Flush();
            }
        }

        private static void Tick()
        {
            if (!initialized)
            {
                initialized = true;
                try
                {
                    active = File.Exists(Path.Combine(GenFilePaths.SaveDataFolderPath, GateFile));
                    if (active)
                    {
                        Line("RimExodus real-click helper");
                        Line("time=" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                        Flush();
                        shotDir = Path.Combine(GenFilePaths.SaveDataFolderPath, "matrix-shots");
                        Directory.CreateDirectory(shotDir);
                    }
                }
                catch { active = false; }
            }

            if (!active) return;
            Timeline();
            if (done) return;
            if (Current.Game == null || Find.CurrentMap == null || Find.TickManager == null) return;
            if (Find.TickManager.TicksGame < 1800) return;

            try
            {
                if (!armed)
                {
                    if (!WorldRendererUtility.DrawingMap) return;
                    if (readyAt < 0f) readyAt = Time.realtimeSinceStartup;
                    if (Time.realtimeSinceStartup - readyAt < 2f) return;
                    from = Find.CurrentMap;
                    if (!FindTarget()) { done = true; Line("SKIP no neighbor thing"); Flush(); return; }

                    var projected = targetWorld;
                    var driver = Find.CameraDriver;
                    if (driver == null) return;
                    // 原机位 before：在钉住相机之前截，避免 loading 画面/钉住后的目标机位。
                    Capture("before");
                    driver.SetRootPosAndSize(new Vector3(projected.x, 0f, projected.z), 18f);
                    CameraPan.ApplyToTransform(driver);
                    CameraPan.InvalidateViewRect();
                    armed = true;
                    startFrame = Time.frameCount;
                    Line("target map=" + targetMap.uniqueID + " thing=" + targetThing.def.defName
                         + "@" + targetThing.Position + " world=" + projected
                         + " screen_center=" + (Screen.width / 2) + "," + (Screen.height / 2));
                    Flush();
                    return;
                }

                if (Find.CurrentMap != from)
                {
                    if (switchAt < 0f) switchAt = Time.realtimeSinceStartup;
                    done = true;
                    Line("PASS current=" + Find.CurrentMap.uniqueID + " target=" + targetMap.uniqueID
                         + " root=" + CameraPan.RootPosition(Find.CameraDriver));
                    Flush();
                    return;
                }

                if (!screenReady && Time.frameCount - startFrame >= 5)
                {
                    var driver = Find.CameraDriver;
                    if (driver != null)
                    {
                        var view = driver.CurrentViewRect;
                        if (view.Width > 0 && view.Height > 0)
                        {
                            var sx = (targetWorld.x - view.minX) / (float)view.Width * Screen.width;
                            var sy = (view.maxZ - targetWorld.z) / (float)view.Height * Screen.height;
                            screenReady = true;
                            Line("screen_target=" + sx.ToString("F0") + "," + sy.ToString("F0")
                                 + " view=" + view + " root=" + CameraPan.RootPosition(driver)
                                 + " viewActive=" + "-"
                                 + " mouseCell=" + UI.MouseCell
                                 + " selected=" + (Find.Selector != null
                                     ? Find.Selector.SingleSelectedThing?.def?.defName ?? "-" : "-"));
                            Flush();
                        }
                    }
                }
                if (Time.frameCount - startFrame > 36000)
                {
                    done = true;
                    Line("TIMEOUT no switch current=" + from.uniqueID + " target=" + targetMap.uniqueID);
                    Flush();
                }
            }
            catch (Exception ex)
            {
                done = true;
                Line("FAIL " + ex);
                Flush();
            }
        }

        private static void Pin(CameraDriver driver)
        {
            if (!active || !armed || done || driver == null) return;
            if (Find.CurrentMap != from) return;
            try
            {
                // 屏幕中心始终压在目标 thing 上；焦点切换前不被 FocusFollow 抢走。
                driver.SetRootPosAndSize(new Vector3(targetWorld.x, 0f, targetWorld.z), 18f);
                CameraPan.ApplyToTransform(driver);
                CameraPan.InvalidateViewRect();
            }
            catch { }
        }

        private static bool FindTarget()
        {
            var neighbors = SeamlessTileGraph.GetAllNeighbors(from);
            Thing fallback = null;
            Map fallbackMap = null;
            for (var i = 0; i < neighbors.Count; i++)
            {
                var n = neighbors[i];
                if (n.map == null || n.map.Disposed) continue;
                if (SeamlessDormancyManager.IsDormant(n.map) || IncrementalMapGenerator.IsGenerating(n.map)) continue;
                var things = n.map.listerThings?.AllThings;
                if (things == null) continue;
                for (var j = 0; j < things.Count; j++)
                {
                    var thing = things[j];
                    if (thing == null || thing.Destroyed || !thing.Spawned) continue;
                    if (thing.def == null || !thing.def.mineable) continue;
                    if (n.map.fogGrid != null && n.map.fogGrid.IsFogged(thing.Position)) continue;
                    if (n.map.roofGrid != null && n.map.roofGrid.Roofed(thing.Position)) continue;
                    if (!SeamlessViewProjection.TryProject(n.map, thing.Position, from, out var projected)) continue;
                    // 相机钉住点必须落在 host 图内，否则会被范围夹取拉走，屏幕中心和 target 不一致。
                    if (projected.x < 10f || projected.z < 10f
                        || projected.x > from.Size.x - 10f || projected.z > from.Size.z - 10f) continue;
                    if (thing is Pawn)
                    {
                        targetMap = n.map; targetThing = thing;
                        targetWorld = new Vector3(projected.x, 0f, projected.z);
                        return true;
                    }
                    if (fallback == null) { fallback = thing; fallbackMap = n.map; }
                }
            }
            if (fallback != null)
            {
                if (!SeamlessViewProjection.TryProject(fallbackMap, fallback.Position, from, out var projected)) return false;
                targetMap = fallbackMap; targetThing = fallback;
                targetWorld = new Vector3(projected.x, 0f, projected.z);
                return true;
            }
            return false;
        }

        private static string ReportPath
        {
            get
            {
                try { return Path.Combine(GenFilePaths.SaveDataFolderPath, ReportFile); }
                catch { return Path.Combine(Path.GetTempPath(), ReportFile); }
            }
        }

        private static readonly StringBuilder report = new StringBuilder();
        private static void Line(string text) { report.AppendLine(text); }
        private static void Flush()
        {
            try { File.WriteAllText(ReportPath, report.ToString()); } catch { }
            try { Log.Warning("[RimExodus.Borderless] real-click helper: " + report.ToString().Trim().Replace("\n", " | ")); } catch { }
        }
    }
}
#endif
