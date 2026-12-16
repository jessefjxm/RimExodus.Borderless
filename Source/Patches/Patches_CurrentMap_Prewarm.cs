using HarmonyLib;
using RimExodus;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 切图前"预热"目标地图的 section（2026-11-29，替代抓屏冻结）。
    ///
    /// 切图那一帧闪黑/闪空的根因：新地图刚成为 CurrentMap 时，视野内的 section 还没按当前视区
    /// 重建过（它之前只作为邻图、按平移后的视区被收集过）。这里在 `Game.CurrentMap` 的 Prefix 里，
    /// 先把**切换后视野会覆盖到的、脏的** section 用 `Section.TryUpdate(视区)` 重建掉，等它真的成为
    /// 当前图时 mesh 已经就绪。成本只是把本来下一帧要做的事提前到这一帧做。
    ///
    /// 新视野怎么估：当前视野平移到目标地图坐标系（`SeamlessViewProjection.TryProject` 给平移量）。
    /// 拿不到平移就直接跳过（安全降级）。
    /// </summary>
    [HarmonyPatch(typeof(Game), nameof(Game.CurrentMap), MethodType.Setter)]
    internal static class Patch_CurrentMap_Prewarm
    {
        private static bool switchShot = GenCommandLine.CommandLineArgPassed("-borderlessswitchshot");
        internal static bool SwitchShotEnabled => switchShot;
        internal static void ToggleSwitchShot() => switchShot = !switchShot;
        private static int shotId;

        /// <summary>
        /// 验收探针：切图当帧让引擎在**帧末**截一张图（`ScreenCapture.CaptureScreenshot` 走真实 GPU 路径，
        /// 和 tick 里 ReadPixels 抓黑帧不是一回事）。用来判断"切图那一帧是不是黑/空"。
        /// </summary>
        private static readonly System.Reflection.MethodInfo mapMeshUpdate =
            AccessTools.Method(typeof(MapDrawer), "MapMeshDrawerUpdate_First");

        private static void Postfix(Map value)
        {
            if (!BorderlessSettings.MasterEnabled) return;
            // LoadGame 在后台线程设置 CurrentMap（ProgramState == MapInitializing）时也会走到这里；
            // 读档窗口内不能碰半初始化的邻图/Dormancy/World（见 LoadWindowGuard 说明）。
            if (!LoadWindowGuard.EvaluateStablePlaying()) return;
            // 2026-11-29 实测：手动调用 MapDrawer.MapMeshDrawerUpdate_First() 会在切图时抛
            // NullReferenceException（它依赖原生 Update 流程里已就绪的状态），已放弃这条路。
            if (value != null)
            {
                // 2026-12-09：native 下切图只换焦点，不移动镜头；范围夹取只留给 legacy 的
                // 旧相机事务。native 的世界位置连续性由 Patches_ClickCameraPrecision 保持。
                if (!RenderBackend.Native)
                    CameraPan.ClampIntoEffectiveUnion(Find.CameraDriver);
                // 进图就唤醒新当前图的休眠邻圈（之后由 EnsureRingAwakePeriodic 兜底补唤醒）：
                // 合成在 tick 之前建，晚一帧就会缺图。
                // 此时相机仍是新图 rememberedCameraPos（告警跳转/点击的最终镜头由调用方随后写入），
                // 因此只做威胁保活/可解析有效图判定；range 解析失败时以当前图为中心的唤醒留给
                // 下一帧相机落定后的 BeforePlans/Periodic（bug226，避免点击瞬态误判破坏 bug80）。
                VisibleRingGuard.EnsureRingAwake(value, cameraSettled: false);
            }
            if (!switchShot || value == null) return;
            SwitchShotDump(value);
        }

        /// <summary>MapDrawer.sections 是私有的（主 mod 渲染器同样用 FieldRef 读）。</summary>
        private static readonly AccessTools.FieldRef<MapDrawer, Section[,]> sectionsRef =
            AccessTools.FieldRefAccess<MapDrawer, Section[,]>("sections");

        private static void SwitchShotDump(Map value)
        {
            try
            {
                var dir = System.IO.Path.Combine(GenFilePaths.SaveDataFolderPath, "RimExodusSwitchShots");
                System.IO.Directory.CreateDirectory(dir);
                var path = System.IO.Path.Combine(dir, "switch_" + (++shotId).ToString("000") + "_map" + value.uniqueID + ".png");
                UnityEngine.ScreenCapture.CaptureScreenshot(path);
                Log.Message("[RimExodus.Borderless] switch shot -> " + path);
            }
            catch (System.Exception ex)
            {
                Log.Warning("[RimExodus.Borderless] switch shot failed: " + ex.Message);
            }
        }

        private static void Prefix(Map value)
        {
            if (!BorderlessSettings.MasterEnabled) return;
            // 读档线程/加载窗口内不预热、不碰相机与 section。读档完成后的第一帧由
            // CameraDriver.Update / FrameRepair.BeforePlans 的正常入口补邻圈唤醒。
            if (!LoadWindowGuard.EvaluateStablePlaying()) return;
            if (value == null) return;
            var current = Find.CurrentMap;
            if (current == null || current == value || value.Disposed) return;

            // bug226：切图前记下旧图/旧镜头世界坐标，下一帧相机落定后判定是否为“外部跳转”
            // （非连续）聚焦到非有效图，决定是否给当前 host 独立镜头范围。
            CameraRange.NoteFocusSwitch(current, value);

            // 切图前让 CameraDriver 的视野矩形缓存失效：新图第一帧渲染必须按**新图**重算视区，
            // 否则会拿着旧图的视区去裁剪 section，一帧什么都画不出来（实测切图帧整屏黑）。
            CameraPan.InvalidateViewRect();

            // 切图前先把目标地图的邻居图建好：主 mod 渲染器在"邻居表为空"时会走一条
            // **合法的清屏-only 分支**（源码注释：零邻居仍要清色）。切图当帧如果邻居表还没就绪，
            // 世界就会被清成黑底 —— 这很可能就是那 1 帧黑的来源。这里先解引用一遍把缓存建起来。
            try
            {
                var neighbors = RimExodus.SeamlessTileGraph.GetAllNeighbors(value);
                if (CameraRange.ProbeEnabled)
                    Log.Message("[RimExodus.Borderless] warm graph: map=" + value.uniqueID
                        + " neighbors=" + (neighbors != null ? neighbors.Count : -1));
            }
            catch (System.Exception ex)
            {
                Log.ErrorOnce("[RimExodus.Borderless] warm graph failed: " + ex.Message, 0x0B0D4C01);
            }
            if (Find.CameraDriver == null) return;
            try
            {
                var view = Find.CameraDriver.CurrentViewRect;
                if (view.Width <= 0 || view.Height <= 0) return;
                IntVec3 offset;
                if (seamlessProject(current, value, out offset))
                {
                    var targetView = view.MovedBy(-offset).ClipInsideMap(value);
                    Prewarm(value, targetView);
                }
            }
            catch (System.Exception ex)
            {
                Log.ErrorOnce("[RimExodus.Borderless] prewarm failed: " + ex.Message, 0x0B0D4A01);
            }
        }

        private static bool seamlessProject(Map from, Map to, out IntVec3 offset)
        {
            offset = IntVec3.Zero;
            try
            {
                return SeamlessViewProjection.TryProject(from, IntVec3.Zero, to, out offset);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>焦点跟随在切图后已经把镜头落到新图；用**新镜头**再预热一次目标视区。</summary>
        internal static void PrewarmView(Map map, CellRect view) => Prewarm(map, view);

        private static void Prewarm(Map map, CellRect view)
        {
            if (!LoadWindowGuard.EvaluateStablePlaying()) return;
            if (view.Width <= 0 || view.Height <= 0) return;
            var drawer = map.mapDrawer;
            if (drawer == null) return;
            var sections = sectionsRef(drawer);
            if (sections == null) return;
            var updated = 0;
#if RIMEXODUS_DEV_PROBES
            var probeT = FrameTimingProbe.PrewarmBegin();
#endif
            for (var x = 0; x < sections.GetLength(0); x++)
            {
                for (var z = 0; z < sections.GetLength(1); z++)
                {
                    var section = sections[x, z];
                    if (section == null || section.dirtyFlags == 0) continue;
                    if (!view.Overlaps(section.Bounds)) continue;
                    section.TryUpdate(view);
                    updated++;
                }
            }
#if RIMEXODUS_DEV_PROBES
            FrameTimingProbe.PrewarmEnd(probeT, updated);
#endif
            if (updated > 0 && CameraRange.ProbeEnabled)
                Log.Message("[RimExodus.Borderless] prewarm map=" + map.uniqueID + " sections=" + updated
                    + " view=" + view.minX + "," + view.minZ + " " + view.Width + "x" + view.Height);
        }
    }
}
