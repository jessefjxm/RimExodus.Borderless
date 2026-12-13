using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using HarmonyLib;
using UnityEngine;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 主图地形**持久写入**探针（2026-12-13，bug109 立案）。
    ///
    /// 【为什么】bug109 的异常是**数据里真实存在**的 1 格宽水带（map0 x=60, z=36..78，
    /// 两侧都是 GrasslandSoil），不是渲染。要指名"谁写的、在第几张小邻居加载时写的"，
    /// 就不能只盯某一个写入点（`SetTerrain` / 392 / bake 直接写 topGrid 都能改），
    /// 而要**机制无关**地看地形数组本身有没有变。
    ///
    /// 【做法】每 20 帧对 `Find.Maps` 里每张图的 `terrainGrid.topGrid` 做一次快照比对：
    /// 数组引用/长度变了就重新快照；逐格不同就写一条 `WRITE` 块，列出
    /// `frame / maps / mapUid / tile / generating / finalized / 变化格数` 以及每格的 `pre -> post`。
    /// bake 那种"Regenerate 前后临时改再还原"的写入如果跨越了采样帧也会被记下来，
    /// 所以它能同时回答"是持久写入还是临时垫底"。
    ///
    /// 【门控】`<savedatafolder>\rex-terrain-writes.txt` 存在才工作（也接受 `%TEMP%` 同名文件）；
    /// 每 180 帧检查一次门控；删文件即关。默认零开销（每 180 帧一次 File.Exists）。
    ///
    /// 【输出】`<savedatafolder>\rex-terrain-writes.log`（追加写）；写不进时回落 `%TEMP%`。
    /// 不 `Log.Message`（dev 模式会弹日志窗）。
    /// </summary>
    internal static class TerrainWriteProbe
    {
        private const string GateName = "rex-terrain-writes.txt";
        private const string LogName = "rex-terrain-writes.log";
        private const int CheckEveryFrames = 20;
        private const int GateEveryFrames = 180;
        private const int MaxCellsPerBlock = 400;

        private static bool installed;
        private static bool gateOn;
        private static int gateFrame = -99999;
        private static int lastFrame = -99999;
        private static readonly StringBuilder pending = new StringBuilder();
        private static int lastFlushFrame = -99999;
        private static string logPath;
        private static readonly Dictionary<int, TerrainDef[]> snapshot = new Dictionary<int, TerrainDef[]>();

        internal static void Install(Harmony harmony)
        {
            if (installed) return;
            installed = true;
            try
            {
                var update = AccessTools.Method(typeof(Root_Play), nameof(Root_Play.Update));
                if (update == null)
                {
                    Log.Warning("[RimExodus.Borderless] terrain write probe: Root_Play.Update not found.");
                    return;
                }
                harmony.Patch(update, postfix: new HarmonyMethod(
                    AccessTools.Method(typeof(TerrainWriteProbe), nameof(UpdatePostfix))));

                var setTerrain = AccessTools.Method(typeof(TerrainGrid), nameof(TerrainGrid.SetTerrain),
                    new[] { typeof(IntVec3), typeof(TerrainDef) });
                if (setTerrain != null)
                {
                    harmony.Patch(setTerrain, postfix: new HarmonyMethod(
                        AccessTools.Method(typeof(TerrainWriteProbe), nameof(SetTerrainPostfix))));
                }
                else Log.Warning("[RimExodus.Borderless] terrain write probe: TerrainGrid.SetTerrain not found.");

                // 时序：Map.FinalizeInit 与 MapGenerator.GenerateMap 的先后，是"跨图镜像是否触发"的关键变量。
                var fin = AccessTools.Method(typeof(Map), nameof(Map.FinalizeInit));
                if (fin != null)
                    harmony.Patch(fin, postfix: new HarmonyMethod(
                        AccessTools.Method(typeof(TerrainWriteProbe), nameof(FinalizeInitPostfix))));

                var gen = AccessTools.Method(typeof(MapGenerator), "GenerateMap");
                if (gen != null)
                {
                    harmony.Patch(gen,
                        prefix: new HarmonyMethod(AccessTools.Method(typeof(TerrainWriteProbe), nameof(GenerateMapPrefix))),
                        postfix: new HarmonyMethod(AccessTools.Method(typeof(TerrainWriteProbe), nameof(GenerateMapPostfix))));
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[RimExodus.Borderless] terrain write probe install failed: " + ex.Message);
            }
        }

        private static void UpdatePostfix()
        {
            try
            {
                var frame = Time.frameCount;
                if (frame - lastFrame < CheckEveryFrames) return;
                lastFrame = frame;
                if (!Gate(frame)) return;

                if (frame - lastFlushFrame >= 60) { lastFlushFrame = frame; Flush(); }

                var maps = Find.Maps;
                if (maps == null) return;

                for (var i = 0; i < maps.Count; i++)
                {
                    var map = maps[i];
                    if (map?.terrainGrid?.topGrid == null) continue;
                    var grid = map.terrainGrid.topGrid;
                    TerrainDef[] prev;
                    if (!snapshot.TryGetValue(map.uniqueID, out prev) || prev == null || prev.Length != grid.Length)
                    {
                        snapshot[map.uniqueID] = (TerrainDef[])grid.Clone();
                        continue;
                    }
                    if (ReferenceEquals(prev, grid))
                    {
                        // 同一数组：逐格比较
                        var changed = DiffAndReport(map, prev, grid, frame, maps.Count);
                        if (changed > 0) Array.Copy(grid, prev, grid.Length);
                        continue;
                    }
                    snapshot[map.uniqueID] = (TerrainDef[])grid.Clone();
                }

                // 清理已经不在 Find.Maps 里的图
                if (snapshot.Count > maps.Count)
                {
                    var alive = new HashSet<int>();
                    for (var i = 0; i < maps.Count; i++) if (maps[i] != null) alive.Add(maps[i].uniqueID);
                    var dead = new List<int>();
                    foreach (var kv in snapshot) if (!alive.Contains(kv.Key)) dead.Add(kv.Key);
                    for (var i = 0; i < dead.Count; i++) snapshot.Remove(dead[i]);
                }
            }
            catch (Exception ex)
            {
                Log.WarningOnce("[RimExodus.Borderless] terrain write probe failed: " + ex, 0x0B0D9B01);
            }
        }

        private static int DiffAndReport(Map map, TerrainDef[] prev, TerrainDef[] grid, int frame, int mapsCount)
        {
            var changed = 0;
            StringBuilder sb = null;
            var size = map.Size;
            for (var z = 0; z < size.z; z++)
            {
                for (var x = 0; x < size.x; x++)
                {
                    var idx = (z * size.x) + x;
                    if (idx < 0 || idx >= grid.Length || idx >= prev.Length) continue;
                    if (ReferenceEquals(prev[idx], grid[idx])) continue;
                    changed++;
                    if (changed <= MaxCellsPerBlock)
                    {
                        sb ??= new StringBuilder();
                        sb.Append("  (").Append(x).Append(',').Append(z).Append(") ")
                            .Append(prev[idx]?.defName ?? "null").Append(" -> ")
                            .Append(grid[idx]?.defName ?? "null").Append('\n');
                    }
                }
            }
            if (changed == 0) return 0;
            var head = "WRITE frame=" + frame + " maps=" + mapsCount
                       + " uid=" + map.uniqueID + " tile=" + map.Tile
                       + " gen=" + MapGenerator.mapBeingGenerated?.uniqueID
                       + " changed=" + changed + "\n";
            Append(head + (sb?.ToString() ?? string.Empty));
            return changed;
        }

        private static bool Gate(int frame)
        {
            if (frame - gateFrame < GateEveryFrames) return gateOn;
            gateFrame = frame;
            gateOn = false;
            foreach (var dir in new[] { SafeSaveDir(), System.IO.Path.GetTempPath() })
            {
                if (string.IsNullOrEmpty(dir)) continue;
                try
                {
                    var gate = System.IO.Path.Combine(dir, GateName);
                    if (File.Exists(gate))
                    {
                        gateOn = true;
                        logPath = System.IO.Path.Combine(dir, LogName);
                        break;
                    }
                }
                catch { }
            }
            if (!gateOn) logPath = null;
            else Append("PROBE ON frame=" + frame + " maps=" + (Find.Maps?.Count ?? -1)
                        + " saveDir=" + SafeSaveDir() + "\n");
            return gateOn;
        }

        private static string SafeSaveDir()
        {
            try { return GenFilePaths.SaveDataFolderPath; }
            catch { return null; }
        }

        private static void SetTerrainPostfix(TerrainGrid __instance, IntVec3 c, TerrainDef newTerr)
        {
            if (!gateOn || __instance == null) return;
            try
            {
                Map map = null;
                var maps = Find.Maps;
                if (maps != null)
                    for (var i = 0; i < maps.Count; i++)
                        if (maps[i]?.terrainGrid == __instance) { map = maps[i]; break; }
                var gen = MapGenerator.mapBeingGenerated;
                // 跨图写入（写的是别的图，或该图不是正在生成的那个）才抓调用栈：正常生成期每格都会写，抓栈太贵。
                var crossMap = gen != null && map != null && map.uniqueID != gen.uniqueID;
                var sb = new System.Text.StringBuilder();
                sb.Append("SETTERRAIN frame=").Append(Time.frameCount)
                  .Append(" map=").Append(map?.uniqueID.ToString() ?? "?")
                  .Append(" tile=").Append(map?.Tile.ToString() ?? "?")
                  .Append(" cell=").Append(c)
                  .Append(" -> ").Append(newTerr?.defName ?? "null")
                  .Append(" gen=").Append(gen?.uniqueID.ToString() ?? "-");
                if (crossMap) sb.Append(" caller=").Append(Caller());
                sb.Append("\n");
                Append(sb.ToString());
            }
            catch { }
        }

        // 只取我们这层之外的 3 帧，用来"指名写入者"（例如 SeamLiveMirror / VertexPatch / RE）
        private static string Caller()
        {
            try
            {
                var st = new System.Diagnostics.StackTrace(false);
                var parts = new List<string>();
                for (var i = 0; i < st.FrameCount && parts.Count < 3; i++)
                {
                    var m = st.GetFrame(i)?.GetMethod();
                    if (m == null) continue;
                    var name = m.DeclaringType?.Name + "." + m.Name;
                    if (name.StartsWith("TerrainWriteProbe")) continue;
                    if (name.StartsWith("TerrainGrid.SetTerrain")) continue;
                    parts.Add(name);
                }
                return string.Join(" <- ", parts);
            }
            catch { return "?"; }
        }

        private static void FinalizeInitPostfix(Map __instance)
        {
            if (!gateOn || __instance == null) return;
            try
            {
                var g = MapGenerator.mapBeingGenerated;
                Emit("FINALIZE frame=" + Time.frameCount + " map=" + __instance.uniqueID
                    + " tile=" + __instance.Tile
                    + " gen=" + (g?.uniqueID.ToString() ?? "-") + "\n");
            }
            catch { }
        }

        private static void GenerateMapPrefix(MapParent parent, MapGeneratorDef mapGenerator)
        {
            if (!gateOn) return;
            try
            {
                Emit("GENSTART frame=" + Time.frameCount + " parent=" + (parent?.GetType().Name ?? "-")
                    + " tile=" + (parent?.Tile.ToString() ?? "-")
                    + " def=" + (mapGenerator?.defName ?? "-") + "\n");
            }
            catch { }
        }

        private static void GenerateMapPostfix(Map __result)
        {
            if (!gateOn) return;
            try
            {
                Emit("GENEND frame=" + Time.frameCount + " map=" + (__result?.uniqueID.ToString() ?? "-")
                    + " tile=" + (__result?.Tile.ToString() ?? "-") + "\n");
            }
            catch { }
        }

        private static void Flush()
        {
            if (pending.Length == 0) return;
            var text = pending.ToString();
            pending.Length = 0;
            var path = logPath;
            if (string.IsNullOrEmpty(path))
            {
                try { path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), LogName); }
                catch { return; }
            }
            try { File.AppendAllText(path, text, Encoding.UTF8); }
            catch { }
        }

        internal static void Emit(string text)
        {
            if (!gateOn) return;
            Append(text.EndsWith("\n") ? text : text + "\n");
        }

        private static void Append(string text)
        {
            pending.Append(text);
            if (pending.Length > 200000) Flush();
            return;
#pragma warning disable CS0162
            var path = logPath;
            if (string.IsNullOrEmpty(path))
            {
                try { path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), LogName); }
                catch { return; }
            }
            try { File.AppendAllText(path, text, Encoding.UTF8); }
            catch { }
#pragma warning restore CS0162
        }
    }
}
