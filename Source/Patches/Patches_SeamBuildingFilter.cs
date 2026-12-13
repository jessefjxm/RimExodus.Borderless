using System;
using System.IO;
using HarmonyLib;
using RimExodus;
using RimWorld;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 接缝建筑同步只许复制**自然岩石**（2026-12-08，修 bug31「邻居海洋图里凭空出现一扇门」）。
    ///
    /// 【成因】`SeamlessSeamOverride.ReadReference(..., ReferenceLayer.Building)` 有两条分支：
    ///   - 活图分支走 `RockDefAt(map, cell)`，**只认 `building.isNaturalRock`**；
    ///   - 389 基础快照分支（`baseBuilding[idx]`）**不过滤** —— 快照是在 void 裁切前对整个方形
    ///     克隆的，里面包含玩家/远古定居点的门、墙、家具等一切 Building。
    /// 于是邻图边缘有一扇门时，本图对应格拿到了 `Door` 这个 def，`SyncRockBuildingTo` 把它当"岩体"，
    /// 在 `existing == null` 的格上 `GenSpawn.Spawn(Door, cell, map)` —— 门就被搬到接缝对面，
    /// 海洋图里孤立地立着一扇门（截图里那扇）。
    ///
    /// 【修法】Prefix 拦在**真正 spawn 的那一步**（`SyncRockBuildingTo` 参数全是公开类型）：
    /// `rockDef` 不是自然岩石 → 直接跳过（既不 spawn，也不因为对端有"非岩建筑"而 Destroy 本图岩体）。
    ///
    /// 为什么不改 `ReadReference`：它的签名里有 `NeighborRef`（private nested struct）与
    /// `ReferenceLayer`（private enum），Borderless 无法在补丁签名里写出这两个类型。
    /// 为什么不改 RE 源码：`SeamlessSeamOverride.cs` 是上游文件（AGENTS §2.5），只能走 Borderless 补丁。
    ///
    /// 【让位】上游 PR #14 已把 `ReadReference` 快照分支改成 `NaturalRockOrNull`；装机 RE 带了这个
    /// 修复时 <see cref="UpstreamFixes.SnapshotRockFixed"/> 会命中，本补丁直接不绑定。旧版 RE 上照常
    /// 生效；即使探测漏了，前缀对"已经是自然岩"的调用也是全部放行，不会产生副作用。
    /// </summary>
    internal static class SeamBuildingFilter
    {
        private static int blocked;
        private static int logged;

        internal static void Install(Harmony harmony)
        {
            if (UpstreamFixes.SnapshotRockFixed && !UpstreamFixes.ForceCompat)
            {
                Log.Message("[RimExodus.Borderless] seam building filter: RE snapshot already filters to natural rock; "
                    + "compat stands down.");
                return;
            }
            try
            {
                // 注意签名里有 `out int action`，反射必须把末尾的 `int&` 一起写全，否则永远找不到目标
                // （2026-12-08 实测：漏了它 → AccessTools 返回 null → 补丁静默未绑定）。
                var target = AccessTools.Method(typeof(SeamlessSeamOverride), "SyncRockBuildingTo",
                    new[] { typeof(Map), typeof(IntVec3), typeof(ThingDef), typeof(int).MakeByRefType() });
                if (target == null)
                {
                    Log.Warning("[RimExodus.Borderless] seam building filter not installed: SyncRockBuildingTo not found");
                    return;
                }
                harmony.Patch(target, prefix: new HarmonyMethod(
                    AccessTools.Method(typeof(SeamBuildingFilter), nameof(SyncRockBuildingToPrefix))));
                Log.Message("[RimExodus.Borderless] seam building filter bound (rock-only cross-seam spawn).");
                try
                {
                    if (File.Exists(Path.Combine(Path.GetTempPath(), "rex-vertexdump")))
                        File.AppendAllText(Path.Combine(Path.GetTempPath(), "rex-patch-install.txt"),
                            "seam building filter: bound=1/1\n");
                }
                catch { }
            }
            catch (Exception ex)
            {
                Log.Warning("[RimExodus.Borderless] seam building filter bind failed: " + ex.Message);
            }
        }

        /// <summary>非自然岩的跨缝建筑一律不处理（不 spawn、不 Destroy）。</summary>
        private static bool SyncRockBuildingToPrefix(Map map, IntVec3 cell, ThingDef rockDef, ref int action)
        {
            action = 0;
            if (rockDef == null) return true;                                  // 对端无参考 → 原逻辑（清岩）
            if (rockDef.building != null && rockDef.building.isNaturalRock) return true; // 正常岩体 → 原逻辑
            blocked++;
            Report(rockDef, cell);
            return false;
        }

        /// <summary>dev 探针（`%TEMP%\rex-vertexdump` 门控）：不刷 Log.Message。</summary>
        private static void Report(ThingDef def, IntVec3 cell)
        {
            if (logged++ > 12) return;
            try
            {
                var flag = Path.Combine(Path.GetTempPath(), "rex-vertexdump");
                if (!File.Exists(flag)) return;
                File.AppendAllText(Path.Combine(Path.GetTempPath(), "rex-seam-building.txt"),
                    "blocked non-rock cross-seam building: def=" + def.defName + " cell=" + cell.x + "," + cell.z
                    + " totalBlocked=" + blocked + "\n");
            }
            catch
            {
            }
        }
    }
}
