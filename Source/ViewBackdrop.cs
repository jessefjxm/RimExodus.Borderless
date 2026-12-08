using System;
using System.Collections.Generic;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 补画格数据出口（2026-12-08 退役后**只剩空集合**）。
    ///
    /// 历史：这里原本是 Borderless 自己算的「视野空洞补画」格集合（38 KB 的
    /// `Patches_ViewBackdrop.cs`），给 RE 的 `CollectSkyTintRects` 追加不透明地形 quad。
    /// 后来 RE 自带 `SeamlessTileRenderer.CollectViewBackdrop` 做同一件事，Borderless 侧
    /// 检测到就整体让位、一格都不产（`HostPaintsBackdrop` 分支），即**长期空转**。
    /// 2026-12-08 按用户确认退役，补画统一由 RE 负责。
    ///
    /// 保留原因：Waves 兼容包用反射找 `RimExodusBorderless.SeamlessViewBackdrop` 并在
    /// `WaveBackdropOverlay` 里读 `Cells`；那个类型转发到这里。类型缺失会让 Waves 打
    /// `SeamlessViewBackdrop not found` 并停用补画浪层，所以**不要删这两个类型**。
    /// 之前也一直是空集合（让位后不产格），因此行为不变。
    /// </summary>
    internal static class ViewBackdrop
    {
        /// <summary>补画格集合：退役后恒为空。</summary>
        internal static IReadOnlyList<IntVec3> BackdropCells { get; } = Array.Empty<IntVec3>();
    }
}
