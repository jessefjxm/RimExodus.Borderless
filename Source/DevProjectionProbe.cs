#if RIMEXODUS_DEV_PROBES
using System;
using System.IO;
using System.Text;
using RimExodus;
using Verse;
using UnityEngine;

namespace RimExodusBorderless
{
    internal static class DevProjectionProbe
    {
        private static bool initialized;
        private static bool active;
        private static bool ran;
        private static readonly StringBuilder report = new StringBuilder();

        private static string BaseDir => GenFilePaths.SaveDataFolderPath;

        internal static void Tick()
        {
            if (!initialized)
            {
                initialized = true;
                try { active = File.Exists(Path.Combine(BaseDir, "rex-projection")); }
                catch { active = false; }
                if (!active) return;
            }
            if (!active || ran) return;
            if (Current.Game == null || Find.TickManager == null || Find.TickManager.TicksGame < 120) return;
            ran = true;
            try
            {
                var maps = Find.Maps;
                report.AppendLine("maps=" + (maps != null ? maps.Count : 0));
                var pairs = 0;
                var maxErr = 0f;
                if (maps != null)
                {
                    for (var i = 0; i < maps.Count; i++)
                    {
                        var a = maps[i];
                        var ns = SeamlessTileGraph.GetAllNeighbors(a);
                        for (var j = 0; j < ns.Count; j++)
                        {
                            var b = ns[j].map;
                            if (b == null || b.Disposed) continue;
                            pairs++;
                            foreach (var p in new[] { new Vector3(1f, 0f, 1f), new Vector3(a.Size.x / 2f, 0f, a.Size.z / 2f) })
                            {
                                if (!SeamlessViewProjection.TryProject(a, p, b, out var ab)) continue;
                                if (!SeamlessViewProjection.TryProject(b, ab, a, out var back)) continue;
                                var err = Mathf.Max(Mathf.Abs(back.x - p.x), Mathf.Abs(back.z - p.z));
                                if (err > maxErr) maxErr = err;
                            }
                        }
                    }
                }
                var ok = pairs > 0 && maxErr < 0.01f;
                report.AppendLine((ok ? "PASS" : "FAIL") + " projection pairs=" + pairs + " maxErr=" + maxErr.ToString("0.###"));
                File.WriteAllText(Path.Combine(BaseDir, "rex-projection.txt"), report.ToString());
                Log.Warning("[RimExodus.Borderless] projection probe: " + (ok ? "pass" : "fail")
                    + " maps=" + (maps != null ? maps.Count : 0) + " pairs=" + pairs + " maxErr=" + maxErr.ToString("0.###"));
            }
            catch (Exception ex)
            {
                report.AppendLine("FAIL exception: " + ex);
                try { File.WriteAllText(Path.Combine(BaseDir, "rex-projection.txt"), report.ToString()); } catch { }
                Log.Warning("[RimExodus.Borderless] projection probe: fail " + ex.Message);
            }
        }
    }

    [HarmonyLib.HarmonyPatch(typeof(Game), nameof(Game.UpdatePlay))]
    internal static class Patch_DevProjectionProbe
    {
        private static void Postfix() => DevProjectionProbe.Tick();
    }
}
#endif
