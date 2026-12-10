// dev-only：发布构建用 `#if RIMEXODUS_DEV_PROBES` 排除（构建时 -p:DevProbes=true 才编进来）。
//
// 矩阵读数探针（2026-12-10）：只读 + 可选一次性相机指令，**不参与点击/切图**。
// - 门控：`<savedatafolder>\rex-matrix-probe`；报告：`<savedatafolder>\rex-matrix-readout.txt`。
// - 每秒一行：t / cur / root / size / view / native / maps，用来核对 CurrentMap 是否变化、镜头是否连续。
// - 首次 CurrentMap 变化时自动截图 after1 / after10 / after60 到 `<savedatafolder>\matrix-shots\`；
//   读档稳定 5s 后截一张 `before`（原机位，不移动相机）。
// - 可选一次性相机指令：`<savedatafolder>\rex-matrix-cam.txt` 内容 `cam=x,z,size`（当前图局部/世界浮点坐标），
//   应用后改名为 `.applied`，用于近景 ShadowMask / 顶部视野外黑带的定点验收。
#if RIMEXODUS_DEV_PROBES
using System;
using System.Globalization;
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
    internal static class DevMatrixProbe
    {
        private const string GateFile = "rex-matrix-probe";
        private const string ReportFile = "rex-matrix-readout.txt";
        private const string CamFile = "rex-matrix-cam.txt";

        private static bool initialized;
        private static bool active;
        private static string root;
        private static int lastSampleFrame = -9999;
        private static int lastMap = -9999;
        private static float firstReadyAt = -1f;
        private static float switchAt = -1f;
        private static bool beforeShot;
        private static bool shot1, shot10, shot60;
        private static bool camApplied;

        private static void Append(string line)
        {
            try { File.AppendAllText(Path.Combine(root, ReportFile), line + "\n", Encoding.UTF8); }
            catch { }
        }

        private static string Root()
        {
            var driver = Find.CameraDriver;
            return driver != null ? CameraPan.RootPosition(driver).ToString("F2") : "-";
        }

        private static void Capture(string name)
        {
            try
            {
                var dir = Path.Combine(root, "matrix-shots");
                Directory.CreateDirectory(dir);
                ScreenCapture.CaptureScreenshot(Path.Combine(dir, name + ".png"));
                Append("SHOT " + name + " cur=" + (Find.CurrentMap != null ? Find.CurrentMap.uniqueID : -1)
                    + " root=" + Root());
            }
            catch { }
        }

        private static void Tick()
        {
            if (!initialized)
            {
                initialized = true;
                try
                {
                    root = GenFilePaths.SaveDataFolderPath;
                    active = File.Exists(Path.Combine(root, GateFile));
                    if (active)
                    {
                        Append("=== matrix probe " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ===");
                        Append("native=" + SeamlessNativeRendering.Enabled + " maps=" + (Find.Maps?.Count ?? 0));
                    }
                }
                catch { active = false; }
            }
            if (!active) return;
            if (Current.Game == null || Find.CurrentMap == null || Find.CameraDriver == null) return;

            TryApplyCamera();

            var current = Find.CurrentMap.uniqueID;
            if (current != lastMap && lastMap != -9999)
            {
                Append("SWITCH from=" + lastMap + " to=" + current + " root=" + Root()
                    + " t=" + Time.realtimeSinceStartup.ToString("F1"));
                switchAt = Time.realtimeSinceStartup;
                shot1 = shot10 = shot60 = false;
            }
            lastMap = current;

            if (Time.frameCount - lastSampleFrame >= 60)
            {
                lastSampleFrame = Time.frameCount;
                var driver = Find.CameraDriver;
                Append("t=" + Time.realtimeSinceStartup.ToString("F1")
                    + " frame=" + Time.frameCount
                    + " cur=" + current
                    + " root=" + Root()
                    + " size=" + driver.RootSize.ToString("F1")
                    + " view=" + driver.CurrentViewRect
                    + " native=" + SeamlessNativeRendering.Enabled
                    + " maps=" + (Find.Maps?.Count ?? 0));
            }

            if (firstReadyAt < 0f && WorldRendererUtility.DrawingMap) firstReadyAt = Time.realtimeSinceStartup;
            if (!beforeShot && firstReadyAt > 0f && Time.realtimeSinceStartup - firstReadyAt > 5f)
            {
                beforeShot = true;
                Capture("before");
            }
            if (switchAt > 0f)
            {
                var elapsed = Time.realtimeSinceStartup - switchAt;
                if (!shot1 && elapsed >= 1f) { shot1 = true; Capture("after1"); }
                if (!shot10 && elapsed >= 10f) { shot10 = true; Capture("after10"); }
                if (!shot60 && elapsed >= 60f) { shot60 = true; Capture("after60"); }
            }
        }

        private static void TryApplyCamera()
        {
            if (camApplied) return;
            var path = Path.Combine(root, CamFile);
            if (!File.Exists(path)) return;
            camApplied = true;
            try
            {
                var text = File.ReadAllText(path).Trim();
                var driver = Find.CameraDriver;
                var values = new System.Collections.Generic.List<float>();
                foreach (var p in text.Split(new[] { '=', ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (p == "cam") continue;
                    if (float.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) values.Add(v);
                }
                if (values.Count >= 3)
                {
                    driver.SetRootPosAndSize(new UnityEngine.Vector3(values[0], 0f, values[1]), values[2]);
                    CameraPan.ApplyToTransform(driver);
                    CameraPan.InvalidateViewRect();
                    Append("CAM applied " + text + " root=" + Root() + " size=" + driver.RootSize.ToString("F1"));
                }
                else Append("CAM SKIP no numbers: " + text);
                File.Move(path, path + ".applied");
            }
            catch (Exception ex)
            {
                Append("CAM FAIL " + ex);
            }
        }

        [HarmonyPatch(typeof(Game), nameof(Game.UpdatePlay))]
        private static class GameTick
        {
            private static void Postfix() => Tick();
        }
    }
}
#endif
