// dev-only：扫描屏幕内可见的邻图目标，只报告坐标，不移动相机。
// 门控：profile 根目录 `rex-neighbor-target`；报告 `rex-neighbor-target.txt`。
#if RIMEXODUS_DEV_PROBES
using System;
using System.IO;
using System.Text;
using RimExodus;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    internal static class DevNeighborTarget
    {
        private const string GateFile = "rex-neighbor-target";
        private const string ReportFile = "rex-neighbor-target.txt";
        private static bool initialized;
        private static bool active;
        private static bool done;
        private static bool reported;
        private static Map from;
        private static float switchAt = -1f;
        private static bool shot1, shot10, shot60;
        private static string shotDir;

        private static void Report(Thing thing, Map map, Vector3 world, float sx, float sy,
            Map from, CameraDriver driver)
        {
            reported = true;
            var text = "target=" + thing.def.defName + "@" + thing.Position
                + " map=" + map.uniqueID + " world=" + world
                + " screen=" + sx.ToString("F0") + "," + sy.ToString("F0")
                + " from=" + from.uniqueID + " root=" + CameraPan.RootPosition(driver);
            File.WriteAllText(Path.Combine(GenFilePaths.SaveDataFolderPath, ReportFile), text);
            Capture("before");
            Log.Warning("[RimExodus.Borderless] neighbor target: " + text);
        }

        private static void Capture(string name)
        {
            if (shotDir == null) return;
            try
            {
                var current = Find.CurrentMap != null ? Find.CurrentMap.uniqueID : -1;
                var root = Find.CameraDriver != null ? CameraPan.RootPosition(Find.CameraDriver).ToString() : "-";
                ScreenCapture.CaptureScreenshot(Path.Combine(shotDir, name + ".png"));
                var map = Find.CurrentMap;
                var section = map?.mapDrawer?.SectionAt(map.Center);
                var lighting = section?.GetLayer(typeof(SectionLayer_LightingOverlay));
                Log.Warning("[MatrixShot] " + name + " current=" + (map != null ? map.uniqueID : -1)
                    + " glow=" + (map?.skyManager != null ? map.skyManager.CurSkyGlow : -1f)
                    + " color=" + MatBases.LightOverlay.color
                    + " draw=" + DebugViewSettings.drawLightingOverlay
                    + " lightLayer=" + (lighting != null)
                    + " visible=" + (lighting != null && lighting.Visible)
                    + " subs=" + (lighting != null ? lighting.subMeshes.Count : -1)
                    + " mat=" + (lighting != null && lighting.subMeshes.Count > 0
                        && lighting.subMeshes[0].material != null
                        ? lighting.subMeshes[0].material.name : "-")
                    + " matColor=" + (lighting != null && lighting.subMeshes.Count > 0
                        && lighting.subMeshes[0].material != null
                        ? lighting.subMeshes[0].material.color.ToString() : "-")
                    + " dirty=" + (section != null ? section.dirtyFlags : 0));
                File.AppendAllText(Path.Combine(shotDir, "timeline.txt"),
                    name + " current=" + current + " root=" + root + "\n");
            }
            catch { }
        }

        private static void Timeline()
        {
            if (!reported || switchAt < 0f) return;
            var elapsed = Time.realtimeSinceStartup - switchAt;
            if (!shot1 && elapsed >= 1f) { shot1 = true; Capture("after1"); }
            if (!shot10 && elapsed >= 10f) { shot10 = true; Capture("after10"); }
            if (!shot60 && elapsed >= 60f) { shot60 = true; Capture("after60"); }
        }

        internal static void Tick()
        {
            if (!initialized)
            {
                initialized = true;
                try
                {
                    active = File.Exists(Path.Combine(GenFilePaths.SaveDataFolderPath, GateFile));
                    if (active)
                    {
                        shotDir = Path.Combine(GenFilePaths.SaveDataFolderPath, "matrix-shots");
                        Directory.CreateDirectory(shotDir);
                    }
                }
                catch { active = false; }
            }
            if (!active) return;
            Timeline();
            if (done) return;
            if (Current.Game == null || Find.CurrentMap == null || Find.CameraDriver == null
                || Find.TickManager == null || Find.TickManager.TicksGame < 1800) return;

            try
            {
                if (reported)
                {
                    if (Find.CurrentMap != from && switchAt < 0f) switchAt = Time.realtimeSinceStartup;
                    return;
                }
                from = Find.CurrentMap;
                var driver = Find.CameraDriver;
                var view = driver.CurrentViewRect;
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
                        if (n.map.fogGrid != null && n.map.fogGrid.IsFogged(thing.Position)) continue;
                        if (!(thing is Pawn) && !(thing is Building)
                            && (thing.def == null || !thing.def.mineable)) continue;
                        if (!SeamlessViewProjection.TryProject(n.map, thing.Position.ToVector3(), from, out var world))
                            continue;
                        var sx = (world.x - view.minX) / (float)view.Width * Screen.width;
                        var sy = (view.maxZ - world.z) / (float)view.Height * Screen.height;
                        if (sx < 200f || sy < 160f || sx > Screen.width - 360f || sy > Screen.height - 260f) continue;
                        if (thing is Pawn)
                        {
                            Report(thing, n.map, world, sx, sy, from, driver);
                            return;
                        }
                        if (fallback == null) { fallback = thing; fallbackMap = n.map; }
                    }
                }
                if (fallback != null)
                {
                    if (SeamlessViewProjection.TryProject(fallbackMap, fallback.Position.ToVector3(), from, out var world))
                    {
                        var sx = (world.x - view.minX) / (float)view.Width * Screen.width;
                        var sy = (view.maxZ - world.z) / (float)view.Height * Screen.height;
                        Report(fallback, fallbackMap, world, sx, sy, from, driver);
                        return;
                    }
                }
                done = true;
                File.WriteAllText(Path.Combine(GenFilePaths.SaveDataFolderPath, ReportFile),
                    "SKIP no visible neighbor building/rock from=" + from.uniqueID + " view=" + view);
            }
            catch (Exception ex)
            {
                done = true;
                try
                {
                    File.WriteAllText(Path.Combine(GenFilePaths.SaveDataFolderPath, ReportFile),
                        "FAIL " + ex);
                }
                catch { }
            }
        }
    }

    [HarmonyLib.HarmonyPatch(typeof(Game), nameof(Game.UpdatePlay))]
    internal static class Patch_DevNeighborTarget
    {
        private static void Postfix() => DevNeighborTarget.Tick();
    }
}
#endif
