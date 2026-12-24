using HarmonyLib;
using RimExodus;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 玩家点击邻图实体触发选图时，通知 Borderless 的镜头/焦点 owner：
    /// 切图当帧 2 帧免夹 + 标记为手动点击（避免被自动跟随规则立刻改回）。
    ///
    /// 2026-12-24 起上游已用浮点相机快照接管「点击不丢小数」与跨图镜头精度（PR #15 / d5e0281），
    /// 这里删除了旧版“记录小数镜头再覆盖上游取整值”的兼容逻辑，只保留 Borderless 自己的 owner 通知。
    /// </summary>
    [HarmonyPatch(typeof(Selector), "SelectInternal")]
    internal static class Patch_SelectorClickNotify
    {
        private static void Prefix(object obj)
        {
            if (!LoadWindowGuard.StablePlaying) return;
            if (!BorderlessSettings.MasterEnabled || !CameraPan.Ready) return;
            var thing = obj as Thing;
            var current = Find.CurrentMap;
            if (thing == null || current == null) return;
            var target = thing.MapHeld;
            if (target == null || target == current) return;
            if (!SeamlessViewProjection.TryProject(target, Vector3.zero, current, out _)) return;

            // 点击当帧的坐标系切换只需要 2 帧免夹；之后镜头回到有效图并集里。
            CameraRange.SuppressClampFor(2);
            // 告诉焦点 owner：这次 CurrentMap 变化是玩家点击，不是 pawn 过缝/自动跟随。
            CameraFocusFollow.NoteManualClickSwitch();
        }
    }
}
