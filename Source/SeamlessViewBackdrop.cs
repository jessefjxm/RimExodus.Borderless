using System.Collections.Generic;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 补画格子的只读出口（2026-12-05）。
    ///
    /// 主 mod（RimExodus）按"上游 + MR"规则不再携带非 MR 代码，所以原先 RE 分支里的同名 API 迁到这里。
    /// Waves 兼容包用它在补画格上追加浪层几何（`WaveBackdropOverlay`），按 `Version` 缓存网格。
    /// 只有 `viewBackdropEnabled` 打开且本包真的产出了补画格时才有内容。
    /// </summary>
    public static class SeamlessViewBackdrop
    {
        /// <summary>补画格集合每次重建后自增；消费方按它判断是否需要重建缓存。</summary>
        public static int Version { get; private set; }

        public static IReadOnlyList<IntVec3> Cells => ViewBackdrop.BackdropCells;

        internal static void Bumped() => Version++;
    }
}
