using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimExodus;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// RimExodus Borderless — 无边世界。RimExodus 的配套扩展包：只走主 mod 的公开接口 + 本包自己的
    /// Harmony 补丁，不修改主 mod 的任何代码或资源。
    ///
    /// 功能（全部受 <see cref="BorderlessSettings.endlessWorldEnabled"/> 总开关门控）：
    /// ① 自动生成周边地图：<see cref="BorderlessAutoNeighborLoader"/>（GameComponent）。
    /// ② 地图栏隐藏无人图：<see cref="Patch_ColonistBar_CheckRecacheEntries"/>。
    /// ③ 连续摄像头：<see cref="CameraRange"/> + <see cref="Patches_CameraDriver"/>。
    /// ④ 接缝扣留（可关）：<see cref="Patch_SeamExitHold"/>。
    /// ⑤ 接缝渲染修复（2026-12 移植）：接缝 void 垫底 / 空洞暗影 / void 光照层。
    /// ⑥ 降频地图的 tick 白名单（2026-12-13 自 Waves 兼容包迁入）：被降频跳过的 tick 里补跑
    ///    天气/温度/风/积雪/结冰，邻图的雪与冰不再慢 N 倍。
    /// 另外附带 RimExodus 世界对象的简体中文词条（见 Languages/ChineseSimplified/DefInjected）。
    ///
    /// 完整功能地图（五块：铺图 / 镜头 / 接缝视觉 / 接缝内容 / 防呆）与 native owner 分工见
    /// docs/design/borderless-feature-map.md；上面只是本类构造时注册的主要入口。
    ///
    /// 2026-12-04：RimExodus 分支 `feature/endless-view` 被上游拒绝后，把它相对 Borderless v1.0.0 的
    /// 改动全部搬回本包；上游不再需要任何改动即可配合本包工作。
    /// </summary>
    public class BorderlessMod : Mod
    {
        internal const string HarmonyId = "RimExodus.Borderless";

        /// <summary>dev A/B 用：`%TEMP%\rex-bl-skip-patches` 每一行一个补丁类名，命中就不绑定。</summary>
        internal static readonly HashSet<string> DevSkip = LoadDevSkip();

        private static HashSet<string> LoadDevSkip()
        {
            var set = new HashSet<string>();
            try
            {
                var file = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rex-bl-skip-patches");
                if (!System.IO.File.Exists(file)) return set;
                foreach (var line in System.IO.File.ReadAllLines(file))
                {
                    var name = line.Trim();
                    if (name.Length > 0 && !name.StartsWith("#")) set.Add(name);
                }
                Log.Warning("[RimExodus.Borderless] dev skip list: " + string.Join(", ", set));
            }
            catch
            {
            }
            return set;
        }

        internal static BorderlessSettings Settings;

        public BorderlessMod(ModContentPack content) : base(content)
        {
            Settings = GetSettings<BorderlessSettings>();
            var harmony = new Harmony(HarmonyId);

            // 不要用 `harmony.PatchAll()`：它在某个类绑定失败（歧义重载/目标缺失）时会抛异常并把
            // 后面的类整段跳过，整个构造函数也就此中断——本包其余手动绑定、日志、设置都不会执行。
            // 2026-12-04 RimExodus 侧在 132-mod 环境实测过这个失败模式（接缝补丁从未绑定）。
            try
            {
                PatchAllResilient(harmony);
            }
            catch (Exception ex)
            {
                Log.Error("[RimExodus.Borderless] patch registration failed (continuing): " + ex);
            }

            RegisterManualPatches(harmony);
            // 2026-12-13：单图（无加载邻图）时禁用 RE 的 seam-gap 垫底，避免全景下露出假地形环。
            SeamGapFillGate.Install(harmony);
            // 2026-12-13：上游 PR #11 的兼容补丁。装机 RE 已带修复时 UpstreamFixes 会让它整体让位；
            // 旧版 RE（工坊 1.1.10）照常绑定。上游发版后可删 Patches_ViewProjectionOrigin.cs 与这行调用。
            ViewProjectionOrigin.Install(harmony);
            Patches_NeighbourSeamBakeGuard.Install(harmony);
            // native 下让出 RE 的焦点/范围 owner（装机版没有这些类型时只是日志）。
            NativeOwnerCompat.Install(harmony);
            Patch_CrossMapMeleeGuard.Install(harmony);
            Patch_SpecialTreesSeamlessGuard.Install(harmony);
#if RIMEXODUS_DEV_PROBES
            SeamTerrainDump.Install(harmony);
            SeamVertexDump.Install(harmony);
            NativeParityProbe.Install(harmony);
#endif
            DeterministicTerrainPatches.Install(harmony);
            // 2026-12-08 接缝顶点裁决 + 全球海岸线（Phase 1/2）。两者都只影响之后新生成的地图。
            VertexPatch.Install(harmony);
            GlobalCoast.Install(harmony);
            // 2026-12-13：海岸/接缝**生成期**取证探针（默认关，`<savedatafolder>\rex-coast-probe.txt` 开启）。
            // 只读 + 只写报告文件；不挂就不产生任何开销，挂上但门控关时也只每 180 帧一次 File.Exists。
            CoastGenProbe.Install(harmony);
            // 2026-12-13（bug109）：机制无关的地形**持久写入**探针（门控 <savedatafolder>\rex-terrain-writes.txt）。
            TerrainWriteProbe.Install(harmony);
            SeamBuildingFilter.Install(harmony);
            VoidThingCleanup.Install(harmony);
            SeamBandFilthMirror.Install(harmony);
            SeamLiveMirror.Install(harmony);
            SeamShadowReadOnly.Install(harmony);

            Log.Message("[RimExodus.Borderless] build=backport-1.1.0");
            RenderBackend.LogStartup();
            // 2026-12-13：报告 3 项上游兼容补丁的探测结果（RE 已修 → 本包让位）。
            UpstreamFixes.LogReport();
            Log.Message("[RimExodus.Borderless] loaded. GetPatchedMethods: "
                + harmony.GetPatchedMethods().Count() + " methods; tickWeather=" + Settings.whitelistWeather
                + " tickWater=" + Settings.whitelistWater + ".");
        }

        /// <summary>
        /// 逐类绑定 <c>[HarmonyPatch]</c> 类，单个类失败只记 Warning，不影响其余类与构造器后续步骤。
        /// 成功/失败的数量与失败类名会打一行日志，便于实机核对"补丁到底有没有挂上"。
        /// </summary>
        private static void PatchAllResilient(Harmony harmony)
        {
            var bound = 0;
            var failed = new List<string>();
            Type[] types;
            try
            {
                types = typeof(BorderlessMod).Assembly.GetTypes();
            }
            catch (Exception ex)
            {
                Log.Error("[RimExodus.Borderless] could not enumerate patch classes: " + ex);
                return;
            }

            // dev A/B（2026-12-12）：%TEMP%\rex-bl-skip-patches 里每行一个类名，命中则不绑定该类。
            var skip = DevSkip;
            try
            {
                var skipFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rex-bl-skip-patches");
                if (System.IO.File.Exists(skipFile))
                    foreach (var line in System.IO.File.ReadAllLines(skipFile))
                    {
                        var name = line.Trim();
                        if (name.Length > 0 && !name.StartsWith("#")) skip.Add(name);
                    }
            }
            catch
            {
            }

            foreach (var type in types)
            {
                try
                {
                    if (type.GetCustomAttributes(typeof(HarmonyPatch), true).Length == 0) continue;
                    if (skip.Contains(type.Name))
                    {
                        Log.Warning("[RimExodus.Borderless] dev skip: " + type.Name);
                        continue;
                    }
                    harmony.CreateClassProcessor(type).Patch();
                    bound++;
                }
                catch (Exception ex)
                {
                    failed.Add(type.Name + " (" + ex.GetType().Name + ": " + ex.Message + ")");
                }
            }

            Log.Warning("[RimExodus.Borderless] harmony patches: " + bound + " classes bound, " + failed.Count
                + " failed"
                + (failed.Count > 0
                    ? "; first failures: " + string.Join(" | ", failed.GetRange(0, Math.Min(5, failed.Count)))
                    : string.Empty));
        }

        /// <summary>
        /// 不能用 <c>[HarmonyPatch]</c> 特性表达（带 <c>out</c> 参数 / 需要按设置决定是否绑定）的补丁。
        /// 每个都单独 try/catch：一个目标找不到不影响其它补丁。
        /// </summary>
        internal static void RegisterManualPatches(Harmony harmony)
        {
            // 鼠标拾取归属：按渲染顺序取最上层邻图（接缝拐角处主 mod 的正序会选到下面那张）。
            TryBind(harmony, "SeamlessMapUtility.TryResolveMapPosition (topmost owner)",
                () => AccessTools.Method(typeof(SeamlessMapUtility), nameof(SeamlessMapUtility.TryResolveMapPosition),
                    new[]
                    {
                        typeof(Vector3), typeof(Map), typeof(Map).MakeByRefType(), typeof(IntVec3).MakeByRefType()
                    }),
                typeof(Patch_ClickOwnerTopmost), "Prefix", null);

            // 接缝 void 垫底（2026-12-03 修黑带/白线）。Prefix 临时写 topGrid、Postfix 立即还原，
            // 所以必须成对绑定；只绑一半会留下被改写的地形。
            TryBind(harmony, "SectionLayer_Terrain.Regenerate (seam bake)",
                () => AccessTools.Method(typeof(SectionLayer_Terrain), nameof(SectionLayer_Terrain.Regenerate)),
                typeof(Patch_SeamGapBake), "Prefix", "Postfix");

            // 空洞地形上的 MatBases.ShadowMask 暗影 quad（默认关，开关在入口判）。
            TryBind(harmony, "SectionLayer_Terrain.Regenerate (hide hole shadow)",
                () => AccessTools.Method(typeof(SectionLayer_Terrain), nameof(SectionLayer_Terrain.Regenerate)),
                typeof(Patch_HideHoleShadow), null, "Postfix");

            // 空洞地形上的光照覆盖层 quad（默认关）。
            TryBind(harmony, "SectionLayer_LightingOverlay.Regenerate (hide void lighting)",
                () => AccessTools.Method(typeof(SectionLayer_LightingOverlay), nameof(SectionLayer_LightingOverlay.Regenerate)),
                typeof(Patch_HideVoidLighting), null, "Postfix");
            // native 视觉单 owner：所有地图光照层只留 glow，天色由全视野网格提供；只在 native + 总开关下生效。
            TryBind(harmony, "MapDrawLayer.DrawLayer (native visual owner)",
                () => AccessTools.Method(typeof(MapDrawLayer), nameof(MapDrawLayer.DrawLayer)),
                typeof(Patch_NativeVisualOwner), "Prefix", "Postfix");
        }

        /// <summary>绑定一个补丁类的方法；目标/方法缺失只记一条 Warning，安全降级 = 原版行为。</summary>
        private static void TryBind(Harmony harmony, string label, Func<MethodInfo> targetFactory,
            Type patchClass, string prefixName, string postfixName)
        {
            try
            {
                if (patchClass != null && DevSkip.Contains(patchClass.Name))
                {
                    Log.Warning("[RimExodus.Borderless] dev skip: " + label);
                    return;
                }
                var target = targetFactory();
                if (target == null)
                {
                    Log.Warning("[RimExodus.Borderless] manual patch target not found: " + label);
                    return;
                }

                var prefix = prefixName != null ? AccessTools.Method(patchClass, prefixName) : null;
                var postfix = postfixName != null ? AccessTools.Method(patchClass, postfixName) : null;
                if (prefix == null && postfix == null)
                {
                    Log.Warning("[RimExodus.Borderless] manual patch methods missing: " + label);
                    return;
                }

                harmony.Patch(target,
                    prefix != null ? new HarmonyMethod(prefix) : null,
                    postfix != null ? new HarmonyMethod(postfix) : null);
                Log.Message("[RimExodus.Borderless] manual patch bound: " + label);
            }
            catch (Exception ex)
            {
                Log.Warning("[RimExodus.Borderless] manual patch failed (" + label + "): " + ex.Message);
            }
        }

        public override string SettingsCategory() => "RimExodus Borderless";

        public override void DoSettingsWindowContents(Rect inRect)
        {
            var listing = new Listing_Standard();
            listing.Begin(inRect);

            // 总开关：一键回到原版。关掉后下面的功能全部不生效（值保留，重开即恢复）。
            var master = Settings.endlessWorldEnabled;
            listing.CheckboxLabeled("RimExodusBorderless_SettingsMasterLabel".Translate(), ref master,
                "RimExodusBorderless_SettingsMasterTip".Translate());
            if (master != Settings.endlessWorldEnabled) Settings.endlessWorldEnabled = master;
            if (!Settings.endlessWorldEnabled)
            {
                listing.Label("RimExodusBorderless_SettingsMasterOff".Translate());
            }
            listing.Gap(6f);
            // 变灰区域从总开关**下面**开始：总开关本身必须保持可点，否则关掉后再也打不开。
            var disabledTop = listing.CurHeight;

            var previousEnabled = GUI.enabled;
            var previousColor = GUI.color;
            GUI.enabled = Settings.endlessWorldEnabled;
            GUI.color = Settings.endlessWorldEnabled ? Color.white : new Color(1f, 1f, 1f, 0.45f);

            CheckRow(listing, "RimExodusBorderless_SettingsContinuousCameraLabel",
                "RimExodusBorderless_SettingsContinuousCameraTip",
                v => Settings.continuousCamera = v, Settings.continuousCamera);
            CheckRow(listing, "RimExodusBorderless_SettingsHoldPawnLabel",
                "RimExodusBorderless_SettingsHoldPawnTip",
                v => Settings.holdPawnAtSeam = v, Settings.holdPawnAtSeam);
            CheckRow(listing, "RimExodusBorderless_SettingsBlockCrossMapMeleeLabel",
                "RimExodusBorderless_SettingsBlockCrossMapMeleeTip",
                v => Settings.blockCrossMapMeleeFallback = v, Settings.blockCrossMapMeleeFallback);
            CheckRow(listing, "RimExodusBorderless_SettingsSkipSpecialTreesLabel",
                "RimExodusBorderless_SettingsSkipSpecialTreesTip",
                v => Settings.skipSpecialTreesOnSeamlessMaps = v, Settings.skipSpecialTreesOnSeamlessMaps);
            CheckRow(listing, "RimExodusBorderless_SettingsFocusSwitchCameraLabel",
                "RimExodusBorderless_SettingsFocusSwitchCameraTip",
                v => Settings.focusSwitchCamera = v, Settings.focusSwitchCamera);
            CheckRow(listing, "RimExodusBorderless_SettingsKeepRingLabel",
                "RimExodusBorderless_SettingsKeepRingTip",
                v => Settings.keepVisibleRingAwake = v, Settings.keepVisibleRingAwake);
            CheckRow(listing, "RimExodusBorderless_SettingsHideEmptyMapsLabel",
                "RimExodusBorderless_SettingsHideEmptyMapsTip",
                v =>
                {
                    Settings.hideEmptyMapGroups = v;
                    Find.ColonistBar?.MarkColonistsDirty();
                }, Settings.hideEmptyMapGroups);
            CheckRow(listing, "RimExodusBorderless_SettingsHideEmptyCurrentLabel",
                "RimExodusBorderless_SettingsHideEmptyCurrentTip",
                v =>
                {
                    Settings.hideCurrentEmptyMapGroup = v;
                    Find.ColonistBar?.MarkColonistsDirty();
                }, Settings.hideCurrentEmptyMapGroup);
            CheckRow(listing, "RimExodusBorderless_SettingsSeamBakeLabel",
                "RimExodusBorderless_SettingsSeamBakeTip",
                v => Settings.seamBakeEnabled = v, Settings.seamBakeEnabled);
            CheckRow(listing, "RimExodusBorderless_SettingsHideHoleShadowLabel",
                "RimExodusBorderless_SettingsHideHoleShadowTip",
                v => Settings.hideHoleShadow = v, Settings.hideHoleShadow);
            CheckRow(listing, "RimExodusBorderless_SettingsHideVoidLightingLabel",
                "RimExodusBorderless_SettingsHideVoidLightingTip",
                v => Settings.hideVoidLighting = v, Settings.hideVoidLighting);

            // 2026-12-13 自 Waves 兼容包迁入：邻图被降频跳过的 tick 里补跑天气/雪/结冰。
            listing.GapLine();
            listing.Label("RimExodusBorderless_SettingsTickWhitelistLabel".Translate());
            CheckRow(listing, "RimExodusBorderless_SettingsWhitelistWeatherLabel",
                "RimExodusBorderless_SettingsWhitelistWeatherTip",
                v => Settings.whitelistWeather = v, Settings.whitelistWeather);
            CheckRow(listing, "RimExodusBorderless_SettingsWhitelistWaterLabel",
                "RimExodusBorderless_SettingsWhitelistWaterTip",
                v => Settings.whitelistWater = v, Settings.whitelistWater);

            listing.Label("RimExodusBorderless_SettingsAutoLoadRingLabel".Translate(Settings.autoLoadRing));
            var ringRow = listing.GetRect(30f);
            for (var i = 0; i <= 5; i++)
            {
                var cell = new Rect(ringRow.x + i * 52f, ringRow.y, 48f, 30f);
                var selected = Settings.autoLoadRing == i;
                if (Widgets.ButtonText(cell, selected ? "[" + i + "]" : i.ToString()))
                    Settings.autoLoadRing = i;
            }
            listing.Gap(6f);

            CheckRow(listing, "RimExodusBorderless_SettingsSectionBudgetLabel",
                "RimExodusBorderless_SettingsSectionBudgetTip",
                v => Settings.neighborSectionBudget = v, Settings.neighborSectionBudget);

            listing.Label("RimExodusBorderless_SettingsSectionBudgetPerFrame".Translate(
                Settings.neighborSectionBudgetPerFrame));
            var budgetRow = listing.GetRect(30f);
            var budgetValues = new[] { 2, 4, 6, 8, 12 };
            for (var i = 0; i < budgetValues.Length; i++)
            {
                var cell = new Rect(budgetRow.x + i * 52f, budgetRow.y, 48f, 30f);
                var selected = Settings.neighborSectionBudgetPerFrame == budgetValues[i];
                if (Widgets.ButtonText(cell, selected ? "[" + budgetValues[i] + "]" : budgetValues[i].ToString()))
                    Settings.neighborSectionBudgetPerFrame = budgetValues[i];
            }
            listing.Gap(6f);

            // 2026-12-13：这两项只是“整图生成确定性”调试项，不是接缝一致性功能；
            // 单独分组，避免以后又被当成“不开发缝就对不上”的必备开关。
            listing.Gap(12f);
            listing.Label("RimExodusBorderless_SettingsDebugHeader".Translate());
            listing.Label("RimExodusBorderless_SettingsDebugNote".Translate());
            listing.Gap(6f);

            CheckRow(listing, "RimExodusBorderless_SettingsDetWorldGenLabel",
                "RimExodusBorderless_SettingsDetWorldGenTip",
                v => Settings.deterministicWorldGen = v, Settings.deterministicWorldGen);
            CheckRow(listing, "RimExodusBorderless_SettingsDetCoastLabel",
                "RimExodusBorderless_SettingsDetCoastTip",
                v => Settings.deterministicCoast = v, Settings.deterministicCoast);

            GUI.color = previousColor;
            GUI.enabled = previousEnabled;

            if (!Settings.endlessWorldEnabled)
            {
                // 与 RimExodus 侧同一观感：勾选贴图不跟随 GUI.color，再蒙一层薄暗让整页看起来是禁用的。
                Widgets.DrawBoxSolid(new Rect(0f, disabledTop, inRect.width, listing.CurHeight - disabledTop),
                    new Color(0f, 0f, 0f, 0.25f));
            }

            listing.Gap(6f);
            listing.Label("RimExodusBorderless_SettingsNote".Translate());
            listing.End();
        }

        private static void CheckRow(Listing_Standard listing, string labelKey, string tipKey,
            Action<bool> apply, bool value)
        {
            var tmp = value;
            listing.CheckboxLabeled(labelKey.Translate(), ref tmp, tipKey.Translate());
            if (tmp != value) apply(tmp);
        }
    }
}

