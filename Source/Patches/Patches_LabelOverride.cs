using HarmonyLib;
using RimExodus;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 大地图/世界对象面板上的「Seamless Tile Map」是 RimExodus 在 C# 里**硬编码**的
    /// （<c>MapParent_SeamlessTile.Label =&gt; "Seamless Tile Map"</c>），DefInjected 改不到它。
    /// 这里补一个 getter Postfix 换成 Keyed 词条（中英都有；其它语言取不到词条时保留原文）。
    /// </summary>
    [HarmonyPatch(typeof(MapParent_SeamlessTile), "get_Label")]
    internal static class Patch_SeamlessTileMap_Label
    {
        private const string Key = "RimExodusBorderless_SeamlessTileMapLabel";

        private static void Postfix(ref string __result)
        {
            var text = Key.Translate();
            if (!text.NullOrEmpty() && text != Key) __result = text;
        }
    }
}
