using System.Collections.Generic;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 补画格子的只读出口（2026-12-05）。
    ///
    /// 主 mod（RimExodus）按"上游 + MR"规则不再携带非 MR 代码，所以原先 RE 分支里的同名 API 迁到这里。
    /// Waves 兼容包用它在补画格上追加浪层几何（`WaveBackdropOverlay`），按 `Version` 缓存网格。
    /// 2026-12-08 起补画由 RE 自带的 `CollectViewBackdrop` 承担，本包不再产格 ⇒ `Cells` 恒为空；
    /// 但**类型必须保留**（Waves 用反射按名查找），否则 Waves 会打 `not found` 并停用补画浪层。
    /// </summary>
    public static class SeamlessViewBackdrop
    {
        /// <summary>补画格集合每次重建后自增；消费方按它判断是否需要重建缓存。</summary>
        public static int Version { get; private set; }

        public static IReadOnlyList<IntVec3> Cells => ViewBackdrop.BackdropCells;

        internal static void Bumped() => Version++;
    }
}
