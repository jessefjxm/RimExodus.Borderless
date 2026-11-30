using HarmonyLib;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 切图时触发"画面冻结"（ScreenFreeze）：切走的那一帧把上一帧画面抓成贴图，随后
    /// N 帧（默认 2）全屏贴回，盖住"切图帧世界没画"的黑屏。
    ///
    /// ⚠️ 2026-11-29 教训：这个触发点曾被整文件删掉，而 ScreenFreeze 本体还在，
    /// 导致后续所有"冻结测试"其实从未触发。改这里后务必确认启动日志里的 `freeze=on/off`。
    /// </summary>
    [HarmonyPatch(typeof(Game), nameof(Game.CurrentMap), MethodType.Setter)]
    internal static class Patch_MapSwitchFreeze
    {
        private static Map lastMap;

        private static void Postfix(Map value)
        {
            if (lastMap == null) { lastMap = value; return; }
            if (value == lastMap) return;
            lastMap = value;
            Patch_CameraFocusFollow.SuppressFor(30);
            ScreenFreeze.CaptureAndFreeze();
        }
    }
}
