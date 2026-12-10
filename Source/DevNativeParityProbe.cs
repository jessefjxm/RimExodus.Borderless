// dev-only：发布构建用 `#if RIMEXODUS_DEV_PROBES` 排除（-p:DevProbes=true 才编进来）。
// 只读诊断探针：不改变渲染/焦点行为，只把 native 帧计划、provider views、邻居休眠、
// 两个 focus Tick 的切图归属、两个 CameraRange 的夹取状态写成 JSONL，供 Task A 诊断。
#if RIMEXODUS_DEV_PROBES
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RimExodus;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    internal static class NativeParityProbe
    {
        private const string GateFile = "rex-native-parity";
        private const string ReportFile = "native-parity-probe.jsonl";
        private const string ShotDir = "native-parity-shots";

        private static bool gateChecked;
        private static bool active;
        private static StreamWriter writer;
        private static string baseDir;
        private static string shotDir;

        private static bool booted;
        private static bool readyLogged;
        private static int lastSampleFrame = -1000;
        private static int lastMapId = -1;
        private static int switchFrame = -1;
        private static string switchOwner = "-";
        private static Map switchFrom;
        private static Map switchTo;
        private static Vector3 switchCamAfter;
        private static bool hourGateChecked;
        private static int hourTarget = -1;
        private static int hourSetFrame = -1;
        private static bool layerTest;
        private static int layerStage;
        private static int layerNextFrame;
        private static bool layerFog;
        private static bool layerLight;
        private static bool clearWeatherGate;

        // 脚本化镜头：bug41 档从 (206,182) size60 向家园中心每帧推 0.8 格。
        private static int phase; // 0=等待, 1=停留, 2=推进, 3=收尾
        private static int phaseStartFrame;
        private static Vector3 pinPos;
        private static float pinSize = 60f;
        private static Map pinMap;
        private static Vector3 moveDir;
        private static int moveFrames;

        // focus Tick 归属
        private static bool inTick;
        private static string tickOwner = "-";
        private static Map tickFrom;
        private static Vector3 tickCamBefore;
        private static int lastBlTickFrame = -1;
        private static int lastReTickFrame = -1;

        private static readonly List<Map> neighborBuffer = new List<Map>();
        private static readonly StringBuilder line = new StringBuilder(1024);

        /// <summary>诊断探针不依赖 RenderBackend（Task A 不改适配代码）。</summary>
        private static bool NativeEnabled => RimExodusMod.Settings?.nativeNeighborRendering == true;

        // reflection
        private static bool resolved;
        private static PropertyInfo runtimeCurrent;
        private static FieldInfo renderingField;
        private static FieldInfo serviceHostField;
        private static FieldInfo serviceFrameField;
        private static FieldInfo serviceViewsField;
        private static FieldInfo plansHostField;
        private static FieldInfo compositeHostField;
        private static FieldInfo compositeHostFrameField;
        private static FieldInfo drawnNeighborsField;
        private static FieldInfo selfDrawnField;
        private static PropertyInfo reRangeValid;
        private static PropertyInfo reRangeCount;

        private static Type reFocusType;

        private static void Resolve()
        {
            if (resolved) return;
            resolved = true;
            try
            {
                var runtimeType = AccessTools.TypeByName("RimExodus.Maps.MapRuntime");
                if (runtimeType != null)
                {
                    runtimeCurrent = runtimeType.GetProperty("Current",
                        BindingFlags.Public | BindingFlags.Static);
                    renderingField = runtimeType.GetField("Rendering",
                        BindingFlags.Public | BindingFlags.Instance);
                }
                var serviceType = AccessTools.TypeByName("RimExodus.Maps.MapRenderService");
                if (serviceType != null)
                {
                    serviceHostField = serviceType.GetField("host",
                        BindingFlags.Instance | BindingFlags.NonPublic);
                    serviceFrameField = serviceType.GetField("frame",
                        BindingFlags.Instance | BindingFlags.NonPublic);
                    serviceViewsField = serviceType.GetField("views",
                        BindingFlags.Instance | BindingFlags.NonPublic);
                }
                plansHostField = AccessTools.Field(typeof(FrameRepair), "plansHost");
                compositeHostField = AccessTools.Field(typeof(FrameRepair), "compositeHost");
                compositeHostFrameField = AccessTools.Field(typeof(FrameRepair), "compositeHostFrame");
                drawnNeighborsField = AccessTools.Field(typeof(FrameRepair), "drawnNeighbors");
                selfDrawnField = AccessTools.Field(typeof(FrameRepair), "selfDrawn");
                var reRangeType = AccessTools.TypeByName("RimExodus.SeamlessCameraRange");
                if (reRangeType != null)
                {
                    reRangeValid = reRangeType.GetProperty("RangeValid",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    reRangeCount = reRangeType.GetProperty("RectCount",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                }
                reFocusType = AccessTools.TypeByName("RimExodus.SeamlessCameraFocusFollow");
                Log.Message("[RimExodus.Borderless] native parity probe resolve: rangeType="
                    + (reRangeType != null ? "yes" : "null")
                    + " rangeProps=" + (reRangeValid != null && reRangeCount != null ? "yes" : "no")
                    + " focusType=" + (reFocusType != null ? "yes" : "null"));
            }
            catch (Exception ex)
            {
                Log.Warning("[RimExodus.Borderless] native parity probe resolve failed: " + ex.Message);
            }
        }

        internal static void Install(Harmony harmony)
        {
            if (harmony == null) return;
            try
            {
                Resolve();
                harmony.Patch(AccessTools.Method(typeof(Game), nameof(Game.UpdatePlay)),
                    prefix: new HarmonyMethod(typeof(NativeParityProbe), nameof(UpdatePlayPrefix))
                    { priority = 950 },
                    postfix: new HarmonyMethod(typeof(NativeParityProbe), nameof(UpdatePlayPostfix))
                    { priority = Priority.Last });
                harmony.Patch(AccessTools.Method(typeof(CameraFocusFollow), "Tick"),
                    prefix: new HarmonyMethod(typeof(NativeParityProbe), nameof(BorderlessTickPrefix)),
                    postfix: new HarmonyMethod(typeof(NativeParityProbe), nameof(BorderlessTickPostfix)));
                var reTick = reFocusType != null ? AccessTools.Method(reFocusType, "Tick") : null;
                if (reTick != null)
                {
                    harmony.Patch(reTick,
                        prefix: new HarmonyMethod(typeof(NativeParityProbe), nameof(ReTickPrefix)),
                        postfix: new HarmonyMethod(typeof(NativeParityProbe), nameof(ReTickPostfix)));
                    Log.Message("[RimExodus.Borderless] native parity probe: RE focus Tick patched.");
                }
                else
                {
                    Log.Warning("[RimExodus.Borderless] native parity probe: RE focus Tick NOT found (type="
                        + (reFocusType != null ? reFocusType.FullName : "null") + ").");
                }
                Log.Message("[RimExodus.Borderless] native parity probe installed (dev-only).");
            }
            catch (Exception ex)
            {
                Log.Warning("[RimExodus.Borderless] native parity probe install failed: " + ex.Message);
            }
        }

        // ------------------------------------------------------------------ Harmony hooks

        private static void UpdatePlayPrefix()
        {
            if (!EnsureActive()) return;
            var driver = Find.CameraDriver;
            if (driver == null || Current.Game == null || Find.CurrentMap == null) return;
            var current = Find.CurrentMap;
            if (!booted)
            {
                if (!ApplyHourGate()) return;
                if (!ReadyToBoot()) return;
                Boot(current);
            }
            if (pinMap != current)
            {
                // 切图后镜头坐标系换成新图；不要用旧图坐标去覆盖。
                pinMap = current;
                pinPos = CameraPan.RootPosition(driver);
                pinSize = driver.RootSize;
            }

            var frame = Time.frameCount;
            if (clearWeatherGate)
            {
                try
                {
                    var wm = Find.CurrentMap.weatherManager;
                    if (wm != null)
                    {
                        wm.curWeather = WeatherDefOf.Clear;
                        wm.lastWeather = WeatherDefOf.Clear;
                        wm.curWeatherAge = 0;
                    }
                }
                catch
                {
                }
            }
            if (phase == 1 && frame - phaseStartFrame >= 120)
            {
                BeginMove(current);
            }
            else if (phase == 2)
            {
                pinPos += moveDir * 0.8f;
                moveFrames++;
                if (switchFrame >= 0 && frame - switchFrame >= 30)
                {
                    phase = 3;
                    phaseStartFrame = frame;
                    Shot("after_switch");
                }
                else if (moveFrames > 240)
                {
                    phase = 3;
                    phaseStartFrame = frame;
                    Shot("move_timeout");
                }
            }

            if (phase != 0)
            {
                CameraPan.SetRootPosition(driver, new Vector3(pinPos.x, 0f, pinPos.z));
                CameraPan.ApplyToTransform(driver);
                CameraPan.InvalidateViewRect();
            }

            if (phase == 1 && Time.frameCount - lastSampleFrame >= 30)
                Shot("hold");
        }

        private static void UpdatePlayPostfix()
        {
            if (!EnsureActive() || !booted) return;
            if (Current.Game == null || Find.CurrentMap == null || Find.TickManager == null) return;
            var current = Find.CurrentMap;
            if (lastMapId >= 0 && current.uniqueID != lastMapId)
            {
                lastMapId = current.uniqueID;
                switchFrame = Time.frameCount;
                switchTo = current;
                var driver = Find.CameraDriver;
                switchCamAfter = driver != null ? CameraPan.RootPosition(driver) : Vector3.zero;
                WriteSwitch("frame");
                Shot("switch");
            }
            else if (lastMapId < 0)
            {
                lastMapId = current.uniqueID;
            }

            var frame = Time.frameCount;
            if (layerTest && frame >= layerNextFrame) AdvanceLayerTest(frame);
            if (frame - lastSampleFrame >= 15 || frame == switchFrame || frame == switchFrame + 1)
            {
                lastSampleFrame = frame;
                WriteSample(current, frame);
            }
            if (!readyLogged && phase >= 1)
            {
                readyLogged = true;
                Log.Warning("[RimExodus.Borderless] native parity probe: ready current=" + current.uniqueID
                    + " frame=" + frame + " native=" + NativeEnabled);
            }
        }

        private static void BorderlessTickPrefix()
        {
            if (!active) return;
            inTick = true;
            tickOwner = "borderless";
            tickFrom = Find.CurrentMap;
            var driver = Find.CameraDriver;
            tickCamBefore = driver != null ? CameraPan.RootPosition(driver) : Vector3.zero;
            lastBlTickFrame = Time.frameCount;
        }

        private static void BorderlessTickPostfix()
        {
            if (!active || !inTick) return;
            inTick = false;
            if (Find.CurrentMap != tickFrom)
            {
                switchOwner = tickOwner;
                switchFrom = tickFrom;
                switchTo = Find.CurrentMap;
                var driver = Find.CameraDriver;
                switchCamAfter = driver != null ? CameraPan.RootPosition(driver) : Vector3.zero;
                WriteSwitch("tick");
            }
        }

        private static void ReTickPrefix()
        {
            if (!active) return;
            inTick = true;
            tickOwner = "rimexodus";
            tickFrom = Find.CurrentMap;
            var driver = Find.CameraDriver;
            tickCamBefore = driver != null ? CameraPan.RootPosition(driver) : Vector3.zero;
            lastReTickFrame = Time.frameCount;
        }

        private static void ReTickPostfix()
        {
            if (!active || !inTick) return;
            inTick = false;
            if (Find.CurrentMap != tickFrom)
            {
                switchOwner = tickOwner;
                switchFrom = tickFrom;
                switchTo = Find.CurrentMap;
                var driver = Find.CameraDriver;
                switchCamAfter = driver != null ? CameraPan.RootPosition(driver) : Vector3.zero;
                WriteSwitch("tick");
            }
        }

        // ------------------------------------------------------------------ boot / script

        private static bool EnsureActive()
        {
            if (gateChecked) return active;
            gateChecked = true;
            try
            {
                baseDir = GenFilePaths.SaveDataFolderPath;
                if (string.IsNullOrEmpty(baseDir)) baseDir = Path.GetTempPath();
                active = File.Exists(Path.Combine(baseDir, GateFile));
                if (!active) return false;
                clearWeatherGate = File.Exists(Path.Combine(baseDir, "rex-clear-weather"));
                shotDir = Path.Combine(baseDir, ShotDir);
                Directory.CreateDirectory(shotDir);
                writer = new StreamWriter(Path.Combine(baseDir, ReportFile), false, new UTF8Encoding(false));
                writer.AutoFlush = true;
                Resolve();
                return true;
            }
            catch (Exception ex)
            {
                active = false;
                Log.Warning("[RimExodus.Borderless] native parity probe gate failed: " + ex.Message);
                return false;
            }
        }

        private static void AdvanceLayerTest(int frame)
        {
            try
            {
                if (layerStage == 0)
                {
                    Shot("layer_lighting_off");
                    DebugViewSettings.drawLightingOverlay = layerLight;
                    DebugViewSettings.drawFog = false;
                    layerStage = 1;
                    layerNextFrame = frame + 30;
                }
                else if (layerStage == 1)
                {
                    Shot("layer_fog_off");
                    DebugViewSettings.drawFog = layerFog;
                    layerStage = 2;
                    layerNextFrame = frame + 30;
                }
                else
                {
                    Shot("layer_baseline");
                    DebugViewSettings.drawLightingOverlay = layerLight;
                    DebugViewSettings.drawFog = layerFog;
                    layerTest = false;
                }
            }
            catch
            {
                layerTest = false;
            }
        }

        /// <summary>dev：profile 根目录 `rex-set-hour`（0–23）把时间推到指定小时，用于夜景 A/B。</summary>
        private static bool ApplyHourGate()
        {
            if (!hourGateChecked)
            {
                hourGateChecked = true;
                try
                {
                    var path = Path.Combine(baseDir, "rex-set-hour");
                    if (File.Exists(path) && int.TryParse(File.ReadAllText(path).Trim(), out var h))
                        hourTarget = Mathf.Clamp(h, 0, 23);
                }
                catch
                {
                    hourTarget = -1;
                }
            }

            if (hourTarget < 0) return true;
            var map = Find.CurrentMap;
            if (map == null || Find.TickManager == null) return false;
            if (hourSetFrame >= 0) return Time.frameCount - hourSetFrame >= 30;
            if (GenLocalDate.HourInteger(map) == hourTarget)
            {
                hourSetFrame = Time.frameCount;
                return false;
            }

            Find.TickManager.DebugSetTicksGame(Find.TickManager.TicksGame + 2500);
            return false;
        }

        private static bool ReadyToBoot()
            => Find.TickManager != null && Find.TickManager.TicksGame >= 120
               && Current.ProgramState == ProgramState.Playing
               && Find.Maps != null && Find.Maps.Count > 1;

        private static void Boot(Map current)
        {
            booted = true;
            phase = 1;
            phaseStartFrame = Time.frameCount;
            var driver = Find.CameraDriver;
            pinMap = current;
            pinPos = driver != null ? CameraPan.RootPosition(driver) : Vector3.zero;
            pinSize = driver != null ? driver.RootSize : 60f;
            lastMapId = current.uniqueID;
            lastSampleFrame = Time.frameCount;

            line.Length = 0;
            line.Append("{\"type\":\"boot\",\"time\":\"").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"))
                .Append("\",\"native\":").Append(NativeEnabled ? "true" : "false")
                .Append(",\"master\":").Append(BorderlessSettings.MasterEnabled ? "true" : "false")
                .Append(",\"repairSetting\":").Append(BorderlessMod.Settings != null && BorderlessMod.Settings.repairMidFrameSwitch ? "true" : "false")
                .Append(",\"repairOn\":").Append(FrameRepair.RepairOn ? "true" : "false")
                .Append(",\"continuousCamera\":").Append(BorderlessMod.Settings != null && BorderlessMod.Settings.continuousCamera ? "true" : "false")
                .Append(",\"current\":").Append(current.uniqueID)
                .Append(",\"camera\":[").Append(pinPos.x.ToString("F2")).Append(',')
                .Append(pinPos.z.ToString("F2")).Append(',').Append(pinSize.ToString("F2")).Append(']')
                .Append(",\"maps\":");
            AppendMaps();
            line.Append('}');
            WriteRaw(line.ToString());
            WriteSample(current, Time.frameCount);
            Shot("boot");

            try
            {
                if (File.Exists(Path.Combine(baseDir, "rex-layer-test")))
                {
                    layerTest = true;
                    layerStage = 0;
                    layerFog = DebugViewSettings.drawFog;
                    layerLight = DebugViewSettings.drawLightingOverlay;
                    DebugViewSettings.drawLightingOverlay = false;
                    layerNextFrame = Time.frameCount + 30;
                }
            }
            catch
            {
                layerTest = false;
            }
        }

        private static void BeginMove(Map current)
        {
            phase = 2;
            phaseStartFrame = Time.frameCount;
            moveFrames = 0;
            switchFrame = -1;
            Map target = null;
            for (var i = 0; i < Find.Maps.Count; i++)
            {
                var m = Find.Maps[i];
                if (m == null || m.Disposed || m == current) continue;
                if (!BorderlessAutoNeighborLoader.IsEffectiveMap(m)) continue;
                target = m;
                break;
            }
            if (target == null)
            {
                phase = 3;
                return;
            }
            Vector3 offset;
            if (!SeamlessViewProjection.TryProject(target, Vector3.zero, current, out offset))
            {
                phase = 3;
                return;
            }
            var targetCenter = new Vector3(offset.x + target.Size.x * 0.5f, 0f, offset.z + target.Size.z * 0.5f);
            moveDir = targetCenter - pinPos;
            moveDir.y = 0f;
            if (moveDir.sqrMagnitude < 0.01f)
            {
                phase = 3;
                return;
            }
            moveDir.Normalize();
            WriteRaw("{\"type\":\"move\",\"frame\":" + Time.frameCount
                + ",\"from\":" + current.uniqueID + ",\"target\":" + target.uniqueID
                + ",\"start\":[" + pinPos.x.ToString("F2") + "," + pinPos.z.ToString("F2") + "]"
                + ",\"center\":[" + targetCenter.x.ToString("F2") + "," + targetCenter.z.ToString("F2") + "]}");
        }

        // ------------------------------------------------------------------ records

        private static void WriteSwitch(string source)
        {
            if (!active || writer == null) return;
            line.Length = 0;
            var fromId = switchFrom != null ? switchFrom.uniqueID : -1;
            var toId = switchTo != null ? switchTo.uniqueID : -1;
            WriteRaw("{\"type\":\"switch\",\"source\":\"" + source + "\",\"owner\":\"" + switchOwner
                + "\",\"frame\":" + Time.frameCount
                + ",\"tick\":" + (Find.TickManager != null ? Find.TickManager.TicksGame : -1)
                + ",\"from\":" + fromId + ",\"to\":" + toId
                + ",\"camBefore\":[" + tickCamBefore.x.ToString("F2") + "," + tickCamBefore.z.ToString("F2") + "]"
                + ",\"camAfter\":[" + switchCamAfter.x.ToString("F2") + "," + switchCamAfter.z.ToString("F2") + "]"
                + ",\"views\":");
            AppendViews();
            line.Append(",\"neighbors\":");
            AppendNeighbors();
            line.Append('}');
            WriteRaw(line.ToString());
        }

        private static void WriteSample(Map current, int frame)
        {
            if (!active || writer == null) return;
            var driver = Find.CameraDriver;
            var cam = driver != null ? CameraPan.RootPosition(driver) : Vector3.zero;
            var plansHost = plansHostField != null ? plansHostField.GetValue(null) as Map : null;
            var compositeHost = compositeHostField != null ? compositeHostField.GetValue(null) as Map : null;
            var compositeFrame = compositeHostFrameField != null ? (int)compositeHostFrameField.GetValue(null) : -1;
            var drawn = drawnNeighborsField != null
                ? drawnNeighborsField.GetValue(null) as HashSet<Map> : null;
            var self = selfDrawnField != null
                ? selfDrawnField.GetValue(null) as HashSet<Map> : null;

            line.Length = 0;
            line.Append("{\"type\":\"sample\",\"frame\":").Append(frame)
                .Append(",\"tick\":").Append(Find.TickManager != null ? Find.TickManager.TicksGame : -1)
                .Append(",\"native\":").Append(NativeEnabled ? "true" : "false")
                .Append(",\"repairOn\":").Append(FrameRepair.RepairOn ? "true" : "false")
                .Append(",\"current\":").Append(current.uniqueID)
                .Append(",\"plansHost\":").Append(plansHost != null ? plansHost.uniqueID : -1)
                .Append(",\"compositeHost\":").Append(compositeHost != null && compositeFrame == frame ? compositeHost.uniqueID : -1)
                .Append(",\"cam\":[").Append(cam.x.ToString("F2")).Append(',')
                .Append(cam.z.ToString("F2")).Append(',').Append((driver != null ? driver.RootSize : 0f).ToString("F2")).Append(']')
                .Append(",\"blTickFrame\":").Append(lastBlTickFrame)
                .Append(",\"reTickFrame\":").Append(lastReTickFrame)
                .Append(",\"blRange\":[").Append(CameraRange.RectCount).Append(',')
                .Append(CameraRange.RangeValid ? "true" : "false").Append(']')
                .Append(",\"reRange\":");
            AppendReRange();
            line.Append(",\"views\":");
            AppendViews();
            line.Append(",\"drawn\":");
            AppendIds(drawn);
            line.Append(",\"self\":");
            AppendIds(self);
            line.Append(",\"neighbors\":");
            AppendNeighbors();
            var pos = new Vector3(cam.x, 0f, cam.z);
            Vector3 clamped;
            var outside = CameraRange.TryClampIntoUnion(pos, out clamped);
            line.Append(",\"blOutside\":").Append(outside ? "true" : "false");
            if (outside)
            {
                line.Append(",\"blClampDelta\":")
                    .Append((clamped - pos).magnitude.ToString("F2"));
            }
            line.Append('}');
            WriteRaw(line.ToString());
        }

        private static void AppendReRange()
        {
            if (reRangeCount == null || reRangeValid == null)
            {
                line.Append("null");
                return;
            }
            try
            {
                line.Append('[').Append(reRangeCount.GetValue(null, null)).Append(',')
                    .Append((bool)reRangeValid.GetValue(null, null) ? "true" : "false").Append(']');
            }
            catch
            {
                line.Append("null");
            }
        }

        private static void AppendViews()
        {
            line.Append('[');
            var first = true;
            try
            {
                var runtime = runtimeCurrent?.GetValue(null, null);
                var service = runtime != null ? renderingField?.GetValue(runtime) : null;
                var views = service != null ? serviceViewsField?.GetValue(service) as System.Collections.IDictionary : null;
                if (views != null)
                {
                    foreach (var key in views.Keys)
                    {
                        var map = key as Map;
                        if (map == null) continue;
                        if (!first) line.Append(',');
                        first = false;
                        line.Append(map.uniqueID);
                    }
                }
            }
            catch
            {
            }
            line.Append(']');
        }

        private static void AppendMaps()
        {
            line.Append('[');
            for (var i = 0; i < Find.Maps.Count; i++)
            {
                var m = Find.Maps[i];
                if (m == null || m.Disposed) continue;
                if (i > 0) line.Append(',');
                line.Append("{\"id\":").Append(m.uniqueID)
                    .Append(",\"tile\":").Append(m.Tile.Valid ? m.Tile.tileId : -1)
                    .Append(",\"size\":").Append(m.Size.x)
                    .Append(",\"effective\":").Append(BorderlessAutoNeighborLoader.IsEffectiveMap(m) ? "true" : "false")
                    .Append(",\"dormant\":").Append(SeamlessDormancyManager.IsDormant(m) ? "true" : "false")
                    .Append(",\"manualDormant\":").Append(SeamlessDormancyManager.IsManuallyDormant(m) ? "true" : "false")
                    .Append('}');
            }
            line.Append(']');
        }

        private static void AppendNeighbors()
        {
            line.Append('[');
            var first = true;
            try
            {
                var current = Find.CurrentMap;
                neighborBuffer.Clear();
                if (current != null && !current.Disposed)
                {
                    var list = SeamlessTileGraph.GetAllNeighbors(current);
                    for (var i = 0; i < list.Count; i++)
                        if (list[i].map != null && !list[i].map.Disposed)
                            neighborBuffer.Add(list[i].map);
                }
                for (var i = 0; i < neighborBuffer.Count; i++)
                {
                    var m = neighborBuffer[i];
                    if (!first) line.Append(',');
                    first = false;
                    line.Append("{\"id\":").Append(m.uniqueID)
                        .Append(",\"effective\":").Append(BorderlessAutoNeighborLoader.IsEffectiveMap(m) ? "true" : "false")
                        .Append(",\"dormant\":").Append(SeamlessDormancyManager.IsDormant(m) ? "true" : "false")
                        .Append(",\"manualDormant\":").Append(SeamlessDormancyManager.IsManuallyDormant(m) ? "true" : "false")
                        .Append('}');
                }
            }
            catch
            {
            }
            line.Append(']');
        }

        private static void AppendIds(HashSet<Map> set)
        {
            line.Append('[');
            if (set != null)
            {
                var first = true;
                foreach (var map in set)
                {
                    if (map == null || map.Disposed) continue;
                    if (!first) line.Append(',');
                    first = false;
                    line.Append(map.uniqueID);
                }
            }
            line.Append(']');
        }

        private static void Shot(string tag)
        {
            if (!active) return;
            try
            {
                var path = Path.Combine(shotDir, tag + "_f" + Time.frameCount + "_map"
                    + (Find.CurrentMap != null ? Find.CurrentMap.uniqueID.ToString() : "-") + ".png");
                ScreenCapture.CaptureScreenshot(path);
            }
            catch (Exception ex)
            {
                Log.WarningOnce("[RimExodus.Borderless] native parity shot failed: " + ex.Message, 0x0B0DAD01);
            }
        }

        private static void WriteRaw(string text)
        {
            try { writer.WriteLine(text); }
            catch (Exception ex) { Log.WarningOnce("[RimExodus.Borderless] native parity write failed: " + ex.Message, 0x0B0DAD02); }
        }
    }
}
#endif
