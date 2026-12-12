#if RIMEXODUS_DEV_PROBES
using System;
using System.IO;
using System.Text;
using HarmonyLib;
using RimExodus;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// bug74 取证（dev-only）：逐帧记录「镜头位置 / 当前图 / 活动范围并集状态 /
    /// 范围夹取是否被压制（免夹窗口 or manualFocus）/ 若现在夹取会移动多少」，
    /// 以及跨图点击（Selector.SelectInternal）前后的图与镜头。
    ///
    /// 门控：`%TEMP%\rex-bug74` 存在 → 写 `%TEMP%\rex-bug74.txt`。
    /// 每行：f/map/cam/size/manual/suppressUntil/range*/wouldClamp/delta。
    /// </summary>
    internal static class DevBug74Probe
    {
        private static readonly string Gate = Path.Combine(Path.GetTempPath(), "rex-bug74");
        private static readonly string PickGate = Path.Combine(Path.GetTempPath(), "rex-bug74-pick");
        private static bool enabled;
        private static int gateCheckedFrame = -1;
        private static readonly StringBuilder sb = new StringBuilder();
        private static int lastLogFrame = -1;

        private static float autoPanUntil = -1f;
        private static AccessTools.FieldRef<CameraDriver, Vector2> desiredDollyRef;
        private static bool dollyResolved;

        private static int clickFrame = -1;
        private static int clickFrom = -1;
        private static int clickTo = -1;
        private static string clickThing = "-";

        internal static bool EnabledNow()
        {
            if (Time.frameCount == gateCheckedFrame) return enabled;
            gateCheckedFrame = Time.frameCount;
            try { enabled = File.Exists(Gate); }
            catch { enabled = false; }
            return enabled;
        }

        /// <summary>Selector.SelectInternal Prefix：记录点击前的图与镜头。</summary>
        internal static void NoteClickBefore(object obj, Map before)
        {
            if (!EnabledNow()) return;
            var driver = Find.CameraDriver;
            var pos = driver != null ? CameraPan.RootPosition(driver) : Vector3.zero;
            var thing = obj as Thing;
            clickThing = thing != null
                ? (thing.def != null ? thing.def.defName : "thing") + "@" + (thing.MapHeld != null ? thing.MapHeld.uniqueID.ToString() : "-")
                : (obj != null ? obj.GetType().Name : "null");
            clickFrame = Time.frameCount;
            clickFrom = before != null ? before.uniqueID : -1;
            clickTo = thing != null && thing.MapHeld != null ? thing.MapHeld.uniqueID : -1;
            sb.Clear();
            sb.Append("[b74click] f=").Append(Time.frameCount)
              .Append(" before=").Append(clickFrom)
              .Append(" target=").Append(clickTo)
              .Append(" thing=").Append(clickThing)
              .Append(" cam=(").Append(pos.x.ToString("F1")).Append(',').Append(pos.z.ToString("F1")).Append(')')
              .Append('\n');
            try { File.AppendAllText(Gate + ".txt", sb.ToString()); } catch { }
        }

        internal static void NoteClickAfter()
        {
            if (!EnabledNow()) return;
            var map = Find.CurrentMap;
            var driver = Find.CameraDriver;
            var pos = driver != null ? CameraPan.RootPosition(driver) : Vector3.zero;
            sb.Clear();
            sb.Append("[b74click] f=").Append(Time.frameCount)
              .Append(" after=").Append(map != null ? map.uniqueID : -1)
              .Append(" cam=(").Append(pos.x.ToString("F1")).Append(',').Append(pos.z.ToString("F1")).Append(')')
              .Append(" suppressUntil=").Append(CameraRange.SuppressClampUntilFrame)
              .Append(" manual=").Append(CameraFocusFollow.ManualFocus ? 1 : 0)
              .Append('\n');
            try { File.AppendAllText(Gate + ".txt", sb.ToString()); } catch { }
        }

        /// <summary>
        /// 确定性复现用：`%TEMP%\\rex-bug74-pick` 存在时，挑一个**非当前图**上的可选中物体，
        /// 走原版 `Selector.Select` → `SelectInternal`（与点中物体同一条路径，含跨图点击的
        /// 免夹窗口/manualFocus 标记）。文件内容含 `invalid` 时只挑无效图。
        /// </summary>
        internal static void TryPick()
        {
            if (!EnabledNow()) return;
            if (!File.Exists(PickGate)) return;
            string request = "";
            try { request = File.ReadAllText(PickGate).Trim(); } catch { }
            try { File.Delete(PickGate); } catch { }
            var current = Find.CurrentMap;
            if (current == null || current.Disposed) return;
            var wantInvalid = request.IndexOf("invalid", StringComparison.OrdinalIgnoreCase) >= 0;
            Map bestMap = null;
            Thing bestThing = null;
            for (var i = 0; i < Find.Maps.Count && bestThing == null; i++)
            {
                var map = Find.Maps[i];
                if (map == null || map.Disposed || map == current || map.IsPocketMap) continue;
                if (!SeamlessViewProjection.TryProjectView(map, Vector3.zero, current, out _)) continue;
                var effective = BorderlessAutoNeighborLoader.IsEffectiveMap(map);
                if (wantInvalid && effective) continue;
                foreach (var thing in map.listerThings.AllThings)
                {
                    if (thing == null || !thing.Spawned || thing.def == null || !thing.def.selectable) continue;
                    if (thing is Pawn) continue;
                    bestMap = map;
                    bestThing = thing;
                    break;
                }
            }
            if (bestThing == null)
            {
                Log.Warning("[b74] pick: no selectable thing on a neighbor map");
                return;
            }
            Log.Warning("[b74] pick: select " + bestThing.def.defName + " on map " + bestMap.uniqueID
                + " current=" + current.uniqueID + " effective=" + BorderlessAutoNeighborLoader.IsEffectiveMap(bestMap)
                + " invalidOnly=" + wantInvalid);
            Find.Selector.Select(bestThing);
            // 点击后自动往上推 3.5 s（与用户“上移 2~3 秒”一致），全在游戏内完成，避免工具延迟错过窗口。
            autoPanUntil = Time.realtimeSinceStartup + 3.5f;
        }

        /// <summary>点击后 3.5 s 内把镜头往上推（与键盘 MapDolly_Up 同一个输入字段）。</summary>
        internal static void DriveAutoPan(CameraDriver driver)
        {
            if (autoPanUntil <= 0f || Time.realtimeSinceStartup > autoPanUntil) return;
            if (driver == null || driver.config == null) return;
            if (!dollyResolved)
            {
                dollyResolved = true;
                try { desiredDollyRef = AccessTools.FieldRefAccess<CameraDriver, Vector2>("desiredDolly"); }
                catch { }
            }
            if (desiredDollyRef == null) return;
            desiredDollyRef(driver) = new Vector2(0f, driver.config.dollyRateKeys);
        }

        /// <summary>dev 一次性（`%TEMP%\rex-save` 门控）：存档到当前 savedatafolder，便于离线比对生成结果。</summary>
        private static void DevSaveOnce()
        {
            try
            {
                var dir = Path.GetTempPath();
                var gate = Path.Combine(dir, "rex-save");
                if (!File.Exists(gate)) return;
                File.Delete(gate);
                var name = "rex-gen-check";
                try
                {
                    var info = new FileInfo(Path.Combine(dir, "rex-save-count.txt"));
                    var n = info.Exists ? int.Parse(File.ReadAllText(info.FullName).Trim()) + 1 : 1;
                    File.WriteAllText(info.FullName, n.ToString());
                    name = "rex-gen-check-" + n;
                }
                catch { }
                GameDataSaveLoader.SaveGame(name);
                File.WriteAllText(Path.Combine(dir, "rex-save.txt"), "saved=" + name + "\n");
            }
            catch (Exception ex)
            {
                try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "rex-save.txt"), "save failed: " + ex.Message + "\n"); } catch { }
            }
        }

        /// <summary>dev 一次性（`%TEMP%\rex-gen` 门控）：给"每张已加载图 + 它的一块空白邻接地块"
        /// 各排一个预加载请求（源图=真正相邻的图，走 `TryOffset` 能成功的组合），用来观察
        /// 生成路径是否真的跑起来、确定性世界生成有没有应用。</summary>
        private static void DevQueueGenerationOnce()
        {
            try
            {
                var dir = Path.GetTempPath();
                var gate = Path.Combine(dir, "rex-gen");
                if (!File.Exists(gate)) return;
                File.Delete(gate);
                var sb = new StringBuilder();
                var queued = 0;
                var neighbors = new System.Collections.Generic.List<RimWorld.Planet.PlanetTile>();
                for (var i = 0; i < Find.Maps.Count; i++)
                {
                    var map = Find.Maps[i];
                    if (map == null || map.Disposed || map.IsPocketMap || !map.Tile.Valid) continue;
                    neighbors.Clear();
                    Find.WorldGrid.GetTileNeighbors(map.Tile, neighbors);
                    for (var n = 0; n < neighbors.Count; n++)
                    {
                        var tile = neighbors[n];
                        if (!tile.Valid) continue;
                        if (Find.World.worldObjects.MapParentAt(tile) != null) continue;
                        SeamlessTilePreloader.QueuePreload(map, tile.tileId);
                        sb.Append("queue src=").Append(map.uniqueID).Append(" tile=").Append(tile.tileId).Append('\n');
                        queued++;
                    }
                }
                sb.Insert(0, "queued=" + queued + "\n");
                File.WriteAllText(Path.Combine(dir, "rex-gen.txt"), sb.ToString());
            }
            catch (Exception ex)
            {
                try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "rex-gen.txt"), "queue failed: " + ex.Message + "\n"); } catch { }
            }
        }

        /// <summary>dev 一次性（`%TEMP%\rex-del` 门控）：删掉一张地块图（默认 uniqueID=1）并立刻
        /// 从当前图重新排队生成——复现"开局时由家园图铺第一张邻图"的接缝条件，配合 RE 的
        /// `rex-ovr` 计数判断参考快照是否就位。</summary>
        private static void DevDeleteAndRegenerateOnce()
        {
            try
            {
                var dir = Path.GetTempPath();
                var gate = Path.Combine(dir, "rex-del");
                if (!File.Exists(gate)) return;
                File.Delete(gate);
                var sb = new StringBuilder();
                var current = Find.CurrentMap;
                Map victim = null;
                for (var i = 0; i < Find.Maps.Count; i++)
                {
                    var m = Find.Maps[i];
                    if (m == null || m.Disposed || m == current) continue;
                    if (m.uniqueID == 1 && m.Parent is MapParent_SeamlessTile) { victim = m; break; }
                }
                if (victim == null) { sb.Append("victim not found\n"); File.WriteAllText(Path.Combine(dir, "rex-del.txt"), sb.ToString()); return; }
                var parent = (MapParent_SeamlessTile)victim.Parent;
                var tile = victim.Tile.tileId;
                var mgr = current.GetComponent<SeamlessTileManager>();
                sb.Append("remove map=").Append(victim.uniqueID).Append(" tile=").Append(tile).Append(" mgr=").Append(mgr != null ? 1 : 0).Append('\n');
                try { mgr?.RemoveTileMap(parent); }
                catch (Exception ex) { sb.Append("remove failed: ").Append(ex.GetType().Name).Append(':').Append(ex.Message).Append('\n'); }
                sb.Append("maps after remove=").Append(Find.Maps.Count).Append('\n');
                try
                {
                    var home = Find.CurrentMap;
                    SeamlessTilePreloader.QueuePreload(home, tile);
                    sb.Append("queued regen from map=").Append(home.uniqueID).Append(" tile=").Append(tile).Append('\n');
                }
                catch (Exception ex) { sb.Append("queue failed: ").Append(ex.Message).Append('\n'); }
                File.WriteAllText(Path.Combine(dir, "rex-del.txt"), sb.ToString());
            }
            catch (Exception ex)
            {
                try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "rex-del.txt"), "del probe failed: " + ex + "\n"); } catch { }
            }
        }

        /// <summary>dev 一次性（`%TEMP%\rex-snap` 门控）：重建每张地块图的"基础快照"，再把它和
        /// 图自己的活地形比（多边形内、非 void 格），判断快照重建器是否忠实复现了原地形。
        /// 接缝覆写抄的就是这份快照——快照错 = 接缝两侧对不上（bug81/82）。</summary>
        private static void DevSnapshotCheckOnce()
        {
            try
            {
                var dir = Path.GetTempPath();
                var gate = Path.Combine(dir, "rex-snap");
                if (!File.Exists(gate)) return;
                File.Delete(gate);
                var sb = new StringBuilder();
                var dataType = AccessTools.TypeByName("RimExodus.SeamlessMapData");
                var regenType = AccessTools.TypeByName("RimExodus.SeamlessSnapshotRegenerator");
                var getSnap = dataType != null ? AccessTools.Method(dataType, "GetBaseTerrainSnapshot", new[] { typeof(Map) }) : null;
                var ensure = regenType != null ? AccessTools.Method(regenType, "EnsureSourceSnapshot") : null;
                sb.Append("dataType=").Append(dataType != null ? 1 : 0)
                  .Append(" regenType=").Append(regenType != null ? 1 : 0)
                  .Append(" getSnap=").Append(getSnap != null ? 1 : 0)
                  .Append(" ensure=").Append(ensure != null ? 1 : 0).Append('\n');
                for (var i = 0; i < Find.Maps.Count; i++)
                {
                    var map = Find.Maps[i];
                    if (map == null || map.Disposed || map.IsPocketMap || !map.Tile.Valid) continue;
                    if (!(map.Parent is MapParent_SeamlessTile)) continue;
                    if (getSnap == null || ensure == null) continue;
                    var before = getSnap.Invoke(null, new object[] { map }) as TerrainDef[];
                    var rebuilt = 0;
                    if (before == null && ensure != null)
                    {
                        rebuilt = 1;
                        ensure.Invoke(null, new object[] { map, map.Tile });
                    }
                    var snap = getSnap.Invoke(null, new object[] { map }) as TerrainDef[];
                    if (snap == null) { sb.Append("map ").Append(map.uniqueID).Append(" snapshot still null\n"); continue; }
                    var indices = map.cellIndices;
                    var compared = 0; var same = 0; var voidLive = 0;
                    foreach (var cell in map.AllCells)
                    {
                        var idx = indices.CellToIndex(cell);
                        if (idx < 0 || idx >= snap.Length) continue;
                        var live = map.terrainGrid.TerrainAt(cell);
                        if (live != null && live.defName == "RimExodus_Void") { voidLive++; continue; }
                        compared++;
                        if (live == snap[idx]) same++;
                    }
                    sb.Append("map ").Append(map.uniqueID)
                      .Append(" origin=").Append(((MapParent_SeamlessTile)map.Parent).tileOrigin)
                      .Append(" rebuilt=").Append(rebuilt)
                      .Append(" compared=").Append(compared)
                      .Append(" same=").Append(same)
                      .Append(" pct=").Append(compared > 0 ? (100.0 * same / compared).ToString("F1") : "-")
                      .Append(" voidLive=").Append(voidLive).Append('\n');
                }
                // 成对比较：两张图"重建后的快照"在同一世界位置是否一致。
                // 接缝覆写抄的就是这份快照；若重建器不忠实，这里会明显低于原始生成时的一致率。
                var snaps = new System.Collections.Generic.Dictionary<int, TerrainDef[]>();
                var origins = new System.Collections.Generic.Dictionary<int, Vector2>();
                for (var i = 0; i < Find.Maps.Count; i++)
                {
                    var map = Find.Maps[i];
                    if (map == null || map.Disposed || map.IsPocketMap || !map.Tile.Valid) continue;
                    var snap = getSnap.Invoke(null, new object[] { map }) as TerrainDef[];
                    if (snap == null) continue;
                    snaps[map.uniqueID] = snap;
                    origins[map.uniqueID] = map.Parent is MapParent_SeamlessTile tp ? tp.tileOrigin : Vector2.zero;
                }
                var ids = new System.Collections.Generic.List<int>(snaps.Keys);
                for (var i = 0; i < ids.Count; i++)
                {
                    for (var j = i + 1; j < ids.Count; j++)
                    {
                        var a = snaps[ids[i]]; var b = snaps[ids[j]];
                        var oa = origins[ids[i]]; var ob = origins[ids[j]];
                        var dx = (int)Math.Round(ob.x - oa.x); var dz = (int)Math.Round(ob.y - oa.y);
                        if (Math.Abs(dx) >= 250 || Math.Abs(dz) >= 250) continue;
                        var compared = 0; var same = 0;
                        for (var z = 0; z < 250; z += 2)
                            for (var x = 0; x < 250; x += 2)
                            {
                                var nx = x - dx; var nz = z - dz;
                                if (nx < 0 || nx >= 250 || nz < 0 || nz >= 250) continue;
                                var va = a[z * 250 + x]; var vb = b[nz * 250 + nx];
                                if (va == null || vb == null) continue;
                                compared++;
                                if (va == vb) same++;
                            }
                        if (compared >= 400)
                            sb.Append("snap ").Append(ids[i]).Append(" vs ").Append(ids[j])
                              .Append(" compared=").Append(compared)
                              .Append(" pct=").Append((100.0 * same / compared).ToString("F1")).Append('\n');
                    }
                }
                File.WriteAllText(Path.Combine(dir, "rex-snap.txt"), sb.ToString());
            }
            catch (Exception ex)
            {
                try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "rex-snap.txt"), "snap check failed: " + ex + "\n"); } catch { }
            }
        }

        /// <summary>dev 一次性（`%TEMP%\rex-maps` 门控）：把每张图的 tileOrigin/generator/biome/
        /// hilliness/waterCovered/mutators 写到 `%TEMP%\rex-maps.txt`，用来查"新图地形为什么和邻图不一致"。</summary>
        private static void DevDumpMapsOnce()
        {
            try
            {
                var dir = Path.GetTempPath();
                var gate = Path.Combine(dir, "rex-maps");
                if (!File.Exists(gate)) return;
                File.Delete(gate);
                var sb = new StringBuilder();
                sb.Append("maps=").Append(Find.Maps.Count).Append('\n');
                for (var i = 0; i < Find.Maps.Count; i++)
                {
                    var map = Find.Maps[i];
                    if (map == null || map.Disposed) continue;
                    var ti = map.TileInfo;
                    var origin = map.Parent is MapParent_SeamlessTile tileParent ? tileParent.tileOrigin : Vector2.zero;
                    sb.Append("map ").Append(map.uniqueID)
                      .Append(" parent=").Append(map.Parent != null ? map.Parent.GetType().Name : "-")
                      .Append(" tile=").Append(map.Tile.tileId)
                      .Append(" origin=(").Append(origin.x.ToString("F0")).Append(',').Append(origin.y.ToString("F0")).Append(')')
                      .Append(" gen=").Append(map.generatorDef != null ? map.generatorDef.defName : "-")
                      .Append(" biome=").Append(map.Biome != null ? map.Biome.defName : "-")
                      .Append(" hill=").Append(ti.HillinessForElevationGen)
                      .Append(" water=").Append(ti.WaterCovered ? 1 : 0)
                      .Append(" mgr=").Append(map.GetComponent<SeamlessTileManager>() != null ? 1 : 0)
                      .Append(" mutators=");
                    if (ti.Mutators != null)
                        for (var m = 0; m < ti.Mutators.Count; m++)
                            sb.Append(ti.Mutators[m] != null ? ti.Mutators[m].defName : "null").Append(';');
                    sb.Append('\n');
                }
                File.WriteAllText(Path.Combine(dir, "rex-maps.txt"), sb.ToString());
            }
            catch (Exception ex)
            {
                try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "rex-maps.txt"), "dump failed: " + ex.Message + "\n"); } catch { }
            }
        }

        /// <summary>帧末（相机更新与夹取都已发生）：记录本帧的最终状态。</summary>
        internal static void NoteFrameEnd()
        {
            if (!EnabledNow()) return;
            if (Time.frameCount == lastLogFrame) return;
            lastLogFrame = Time.frameCount;
            DevQueueGenerationOnce();
            DevDeleteAndRegenerateOnce();
            DevSaveOnce();
            DevSnapshotCheckOnce();
            DevDumpMapsOnce();
            var map = Find.CurrentMap;
            var driver = Find.CameraDriver;
            if (map == null || driver == null) return;
            var pos = CameraPan.RootPosition(driver);
            var suppressedByWindow = Time.frameCount <= CameraRange.SuppressClampUntilFrame;
            var manual = CameraFocusFollow.ManualFocus;
            var wouldClamp = CameraRange.TryClampIntoUnion(pos, out var clamped);
            var dx = clamped.x - pos.x;
            var dz = clamped.z - pos.z;
            sb.Clear();
            sb.Append("[b74] f=").Append(Time.frameCount)
              .Append(" map=").Append(map.uniqueID)
              .Append(" native=").Append(RenderBackend.Native ? 1 : 0)
              .Append(" cam=(").Append(pos.x.ToString("F1")).Append(',').Append(pos.z.ToString("F1")).Append(')')
              .Append(" size=").Append(driver.RootSize.ToString("F1"))
              .Append(" manual=").Append(manual ? 1 : 0)
              .Append(" suppressWin=").Append(suppressedByWindow ? 1 : 0)
              .Append(" suppressUntil=").Append(CameraRange.SuppressClampUntilFrame)
              .Append(" range=").Append(CameraRange.RangeValid ? CameraRange.RectCount.ToString() : "invalid")
              .Append(" bbox=").Append(CameraRange.BboxString())
              .Append(" wouldClamp=").Append(wouldClamp ? 1 : 0)
              .Append(" delta=(").Append(dx.ToString("F1")).Append(',').Append(dz.ToString("F1")).Append(')')
              .Append(" click=").Append(clickFrame).Append(':').Append(clickFrom).Append('>').Append(clickTo)
              .Append(" lastClickThing=").Append(clickThing)
              .Append('\n');
            try { File.AppendAllText(Gate + ".txt", sb.ToString()); } catch { }
        }
    }

    [HarmonyPatch(typeof(Selector), "SelectInternal")]
    internal static class DevBug74Probe_Click
    {
        private static void Prefix(object obj)
        {
            DevBug74Probe.NoteClickBefore(obj, Find.CurrentMap);
        }

        private static void Postfix()
        {
            DevBug74Probe.NoteClickAfter();
        }
    }

    [HarmonyPatch(typeof(CameraDriver), nameof(CameraDriver.Update))]
    internal static class DevBug74Probe_AutoPan
    {
        private static void Prefix(CameraDriver __instance) => DevBug74Probe.DriveAutoPan(__instance);
    }

    [HarmonyPatch(typeof(CameraDriver), nameof(CameraDriver.CameraDriverOnGUI))]
    internal static class DevBug74Probe_FrameEnd
    {
        private static void Postfix()
        {
            if (Event.current != null && Event.current.type != EventType.Repaint) return;
            DevBug74Probe.TryPick();
            DevBug74Probe.NoteFrameEnd();
        }
    }
}
#endif
