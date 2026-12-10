// dev-only：bug51 真实选择路径探针（Selector.Select → SelectInternal）。
// 门控：profile 根目录 `rex-click-switch`；报告 `rex-click-switch.txt`。
#if RIMEXODUS_DEV_PROBES
using System;
using System.IO;
using System.Text;
using RimExodus;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    internal static class DevClickSwitchProbe
    {
        private const string GateFile = "rex-click-switch";
        private const string ReportFile = "rex-click-switch.txt";

        private static bool initialized;
        private static bool active;
        private static bool started;
        private static bool done;
        private static int startFrame;
        private static float switchAt = -1f;
        private static bool shot1;
        private static bool shot10;
        private static bool shot60;
        private static string shotDir;
        private static bool beforeCaptured;
        private static float readyAt = -1f;
        private static Vector3 beforeRoot;
        private static float beforeSize;
        private static Map from;
        private static Map target;
        private static string thingDesc = "-";

        internal static void Tick()
        {
            if (!initialized)
            {
                initialized = true;
                try
                {
                    var dir = GenFilePaths.SaveDataFolderPath;
                    active = File.Exists(Path.Combine(dir, GateFile));
                    if (active)
                    {
                        Line("RimExodus Borderless click-switch probe");
                        Line("time=" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                        Flush();
                        try
                        {
                            shotDir = Path.Combine(GenFilePaths.SaveDataFolderPath, "matrix-shots");
                            Directory.CreateDirectory(shotDir);
                            Capture("before");
                        }
                        catch { shotDir = null; }
                    }
                }
                catch
                {
                    active = false;
                }
                if (!active) return;
            }

            if (!active) return;
            CaptureTimeline();
            if (done) return;
            if (Current.Game == null || Find.CurrentMap == null || Find.Selector == null) return;
            if (Find.TickManager == null || Find.TickManager.TicksGame < 1800) return;
            if (!beforeCaptured)
            {
                if (!WorldRendererUtility.DrawingMap) return;
                if (readyAt < 0f) readyAt = Time.realtimeSinceStartup;
                if (Time.realtimeSinceStartup - readyAt < 2f) return;
                beforeRoot = CameraPan.RootPosition(Find.CameraDriver);
                beforeSize = Find.CameraDriver.RootSize;
                Capture("before");
                beforeCaptured = true;
            }

            try
            {
                if (!started)
                {
                    from = Find.CurrentMap;
                    Thing chosen = null;
                    var neighbors = SeamlessTileGraph.GetAllNeighbors(from);
                    for (var i = 0; i < neighbors.Count && chosen == null; i++)
                    {
                        var n = neighbors[i];
                        if (n.map == null || n.map.Disposed) continue;
                        // 有效图优先，但不再只限有效图：bug52/54 点的是无人邻图。
                        var things = n.map.listerThings?.AllThings;
                        if (things == null) continue;
                        for (var j = 0; j < things.Count; j++)
                        {
                            var thing = things[j];
                            if (thing == null || thing.Destroyed || !thing.Spawned) continue;
                            if (!(thing is Building) && (thing.def == null || !thing.def.mineable)) continue;
                            chosen = thing;
                            target = n.map;
                            break;
                        }
                    }

                    if (chosen == null)
                    {
                        done = true;
                        Line("SKIP no neighbor with building/rock (from=" + from.uniqueID + ")");
                        Flush();
                        Log.Warning("[RimExodus.Borderless] click switch probe: skip (no neighbor thing)");
                        return;
                    }

                    thingDesc = chosen.def.defName + "@" + chosen.Position + " map=" + target.uniqueID;
                    Line("click thing=" + thingDesc + " from=" + from.uniqueID + " target=" + target.uniqueID);
                    Find.Selector.Select(chosen, true, false);
                    started = true;
                    switchAt = Time.realtimeSinceStartup;
                    startFrame = Time.frameCount;
                    return;
                }

                if (Time.frameCount - startFrame < 5) return;
                done = true;
                var current = Find.CurrentMap;
                var ok = current == target;
                var neighborList = target != null ? SeamlessTileGraph.GetAllNeighbors(target) : null;
                var ns = neighborList != null ? neighborList.Count : -1;
                if (neighborList != null)
                {
                    for (var i = 0; i < neighborList.Count; i++)
                    {
                        var ni = neighborList[i];
                        Line("neighbor[" + i + "] uid=" + (ni.map != null ? ni.map.uniqueID : -1)
                            + " offset=" + ni.offset + " dormant=" + (ni.map != null && SeamlessDormancyManager.IsDormant(ni.map))
                            + " parent=" + (ni.map?.Parent?.GetType().Name ?? "-"));
                    }
                }
                try
                {
                    var worldNeighbors = new System.Collections.Generic.List<RimWorld.Planet.PlanetTile>();
                    Find.WorldGrid.GetTileNeighbors(target.Tile, worldNeighbors);
                    Line("worldNeighbors=" + worldNeighbors.Count);
                    for (var w = 0; w < worldNeighbors.Count; w++)
                    {
                        var wt = worldNeighbors[w];
                        var wp = wt.Valid ? Find.World.worldObjects.MapParentAt(wt) : null;
                        Line("world[" + w + "] valid=" + wt.Valid + " parent=" + (wp?.GetType().Name ?? "-")
                            + " hasMap=" + (wp?.Map != null) + " destroyed=" + (wp?.Destroyed.ToString() ?? "-"));
                    }
                }
                catch (Exception wex) { Line("worldNeighbors error " + wex.Message); }
                Line("maps=" + Find.Maps.Count);
                Line("target parent=" + (target?.Parent?.GetType().Name ?? "-") + " pocket=" + (target?.IsPocketMap.ToString() ?? "-")
                    + " size=" + (target?.Size.ToString() ?? "-") + " neighbors=" + ns
                    + " view=" + (Find.CameraDriver != null ? Find.CameraDriver.CurrentViewRect.ToString() : "-")
                    + " root=" + (Find.CameraDriver != null ? CameraPan.RootPosition(Find.CameraDriver).ToString() : "-")
                    + " mapPos=" + (Find.CameraDriver != null ? Find.CameraDriver.MapPosition.ToString() : "-"));
                Line((ok ? "PASS" : "FAIL") + " click-switch thing=" + thingDesc
                    + " current=" + (current != null ? current.uniqueID.ToString() : "-")
                    + " target=" + target.uniqueID);
                Flush();
                Log.Warning("[RimExodus.Borderless] click switch probe: " + (ok ? "pass" : "fail")
                    + " thing=" + thingDesc + " current="
                    + (current != null ? current.uniqueID.ToString() : "-") + " target=" + target.uniqueID);
            }
            catch (Exception ex)
            {
                done = true;
                Line("FAIL exception: " + ex);
                Flush();
                Log.Warning("[RimExodus.Borderless] click switch probe: fail " + ex.Message);
            }
        }

        private static void CaptureTimeline()
        {
            if (shotDir == null || switchAt < 0f) return;
            var elapsed = Time.realtimeSinceStartup - switchAt;
            if (!shot1 && elapsed >= 1f) { shot1 = true; Capture("after1"); }
            if (!shot10 && elapsed >= 10f) { shot10 = true; Capture("after10"); }
            if (!shot60 && elapsed >= 60f) { shot60 = true; Capture("after60"); }
        }

        private static void Capture(string name)
        {
            if (shotDir == null) return;
            try
            {
                var current = Find.CurrentMap != null ? Find.CurrentMap.uniqueID : -1;
                var root = Find.CameraDriver != null ? CameraPan.RootPosition(Find.CameraDriver).ToString() : "-";
                var path = Path.Combine(shotDir, name + ".png");
                ScreenCapture.CaptureScreenshot(path);
                File.AppendAllText(Path.Combine(shotDir, "timeline.txt"),
                    name + " current=" + current + " root=" + root + " time="
                    + DateTime.Now.ToString("HH:mm:ss") + "\n");
            }
            catch
            {
            }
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

        private static void Line(string text) => report.AppendLine(text);

        private static void Flush()
        {
            try { File.WriteAllText(ReportPath, report.ToString()); }
            catch
            {
            }
        }
    }

    [HarmonyLib.HarmonyPatch(typeof(Game), nameof(Game.UpdatePlay))]
    internal static class Patch_DevClickSwitchProbe
    {
        private static void Postfix() => DevClickSwitchProbe.Tick();
    }
}
#endif
