using System.Linq;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// RimExodus Borderless — 无边世界。RimExodus 的配套扩展包：只走主 mod 的公开接口 + 本包自己的
    /// Harmony 补丁，不修改主 mod 的任何代码或资源。
    ///
    /// 功能（前两项常开，第三项在设置里）：
    /// ① 自动生成周边地图：<see cref="BorderlessAutoNeighborLoader"/>（GameComponent）。
    /// ② 地图栏隐藏无人图：<see cref="Patch_ColonistBar_CheckRecacheEntries"/>。
    /// ③ 连续摄像头：<see cref="CameraRange"/> + <see cref="Patches_CameraDriver"/>。
    /// ④ 接缝扣留（可关）：<see cref="Patch_SeamExitHold"/>。
    /// 另外附带 RimExodus 世界对象的简体中文词条（见 Languages/ChineseSimplified/DefInjected）。
    /// </summary>
    public class BorderlessMod : Mod
    {
        internal const string HarmonyId = "RimExodus.Borderless";

        internal static BorderlessSettings Settings;

        public BorderlessMod(ModContentPack content) : base(content)
        {
            Settings = GetSettings<BorderlessSettings>();
            var harmony = new Harmony(HarmonyId);
            harmony.PatchAll();
            // 规范化邻居偏移：TryProject 的 Vector3 重载带 `out`，没法用特性绑定，手动挂。
            try
            {
                var target = AccessTools.Method(typeof(RimExodus.SeamlessViewProjection), "TryProject",
                    new[] { typeof(Map), typeof(UnityEngine.Vector3), typeof(Map), typeof(UnityEngine.Vector3).MakeByRefType() });
                if (target != null)
                {
                    harmony.Patch(target,
                        new HarmonyMethod(AccessTools.Method(typeof(Patch_OffsetNormalize_Vector3), "Prefix")),
                        new HarmonyMethod(AccessTools.Method(typeof(Patch_OffsetNormalize_Vector3), "Postfix")));
                }
                else
                {
                    Log.Warning("[RimExodus.Borderless] TryProject(Vector3) not found; offset normalization unavailable.");
                }
            }
            catch (System.Exception ex)
            {
                Log.Warning("[RimExodus.Borderless] offset normalization patch failed: " + ex.Message);
            }
            FrameProbe.RegisterCaptureProbe(harmony);
            Patch_CrossMapMeleeGuard.Install(harmony);
            Patch_SpecialTreesSeamlessGuard.Install(harmony);
            Log.Message("[RimExodus.Borderless] build=switchrepair-v15 freezeForce=" + ScreenFreeze.ForceEnabled
                + " freezeFrames=" + ScreenFreeze.FreezeFrames + " dump=" + ScreenFreeze.DumpEnabled);
            Log.Message("[RimExodus.Borderless] loaded. GetPatchedMethods: "
                + harmony.GetPatchedMethods().Count() + " methods.");
        }

        public override string SettingsCategory() => "RimExodus Borderless";

        public override void DoSettingsWindowContents(Rect inRect)
        {
            var listing = new Listing_Standard();
            listing.Begin(inRect);
            var tmp = Settings.holdPawnAtSeam;
            listing.CheckboxLabeled("RimExodusBorderless_SettingsHoldPawnLabel".Translate(), ref tmp,
                "RimExodusBorderless_SettingsHoldPawnTip".Translate());
            if (tmp != Settings.holdPawnAtSeam) Settings.holdPawnAtSeam = tmp;
            listing.Gap(6f);
            var tmpCrossMapMelee = Settings.blockCrossMapMeleeFallback;
            listing.CheckboxLabeled("RimExodusBorderless_SettingsBlockCrossMapMeleeLabel".Translate(), ref tmpCrossMapMelee,
                "RimExodusBorderless_SettingsBlockCrossMapMeleeTip".Translate());
            if (tmpCrossMapMelee != Settings.blockCrossMapMeleeFallback) Settings.blockCrossMapMeleeFallback = tmpCrossMapMelee;
            listing.Gap(6f);
            var tmpSpecialTrees = Settings.skipSpecialTreesOnSeamlessMaps;
            listing.CheckboxLabeled("RimExodusBorderless_SettingsSkipSpecialTreesLabel".Translate(), ref tmpSpecialTrees,
                "RimExodusBorderless_SettingsSkipSpecialTreesTip".Translate());
            if (tmpSpecialTrees != Settings.skipSpecialTreesOnSeamlessMaps) Settings.skipSpecialTreesOnSeamlessMaps = tmpSpecialTrees;
            listing.Gap(6f);
            var tmpRepair = Settings.repairMidFrameSwitch;
            listing.CheckboxLabeled("RimExodusBorderless_SettingsRepairMidFrameLabel".Translate(), ref tmpRepair,
                "RimExodusBorderless_SettingsRepairMidFrameTip".Translate());
            if (tmpRepair != Settings.repairMidFrameSwitch) Settings.repairMidFrameSwitch = tmpRepair;
            listing.Gap(6f);
            var tmpFocus = Settings.focusSwitchCamera;
            listing.CheckboxLabeled("RimExodusBorderless_SettingsFocusSwitchCameraLabel".Translate(), ref tmpFocus,
                "RimExodusBorderless_SettingsFocusSwitchCameraTip".Translate());
            if (tmpFocus != Settings.focusSwitchCamera) Settings.focusSwitchCamera = tmpFocus;
            listing.Gap(6f);
            var tmpRing = Settings.keepVisibleRingAwake;
            listing.CheckboxLabeled("RimExodusBorderless_SettingsKeepRingLabel".Translate(), ref tmpRing,
                "RimExodusBorderless_SettingsKeepRingTip".Translate());
            if (tmpRing != Settings.keepVisibleRingAwake) Settings.keepVisibleRingAwake = tmpRing;
            listing.Gap(6f);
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
            listing.Gap(6f);
            var tmpCoverage = Settings.clampCameraToCoverage;
            listing.CheckboxLabeled("RimExodusBorderless_SettingsCoverageLabel".Translate(), ref tmpCoverage,
                "RimExodusBorderless_SettingsCoverageTip".Translate());
            if (tmpCoverage != Settings.clampCameraToCoverage) Settings.clampCameraToCoverage = tmpCoverage;
            listing.Gap(6f);
            var tmpHomeRing = Settings.keepHomeRingAlive;
            listing.CheckboxLabeled("RimExodusBorderless_SettingsKeepHomeRingLabel".Translate(), ref tmpHomeRing,
                "RimExodusBorderless_SettingsKeepHomeRingTip".Translate());
            if (tmpHomeRing != Settings.keepHomeRingAlive) Settings.keepHomeRingAlive = tmpHomeRing;
            listing.Gap(6f);
            var tmpNorm = Settings.normalizeNeighborOffsets;
            listing.CheckboxLabeled("RimExodusBorderless_SettingsNormalizeOffsetsLabel".Translate(), ref tmpNorm,
                "RimExodusBorderless_SettingsNormalizeOffsetsTip".Translate());
            if (tmpNorm != Settings.normalizeNeighborOffsets) Settings.normalizeNeighborOffsets = tmpNorm;
            listing.Gap(6f);
            listing.Label("RimExodusBorderless_SettingsNote".Translate());
            listing.End();
        }
    }
}
