using RimExodus;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 渲染后端判定（2026-12-09）。**只读** RimExodus 的设置，不缓存：RE 的设置可能在
    /// Borderless 构造前才加载完成；native/legacy 的语义本来就需要重启才切换
    /// （见 docs/aegis/plans/2026-12-08-borderless-native-parity.md §7）。
    ///
    /// owner 划分（native）：
    /// - 帧宿主/合成/邻图计划：RE `MapRenderService` + REF `MapRenderFrameCoordinator`；
    /// - 镜头/焦点/范围：Borderless（`CameraFocusFollow` / `CameraRange`）；
    /// - 地图生成/内容：Borderless。
    /// </summary>
    internal static class RenderBackend
    {
        internal static bool Native => RimExodusMod.Settings?.nativeNeighborRendering == true;

        internal static bool Legacy => !Native;

        internal static string Name => Native ? "native" : "legacy";

        /// <summary>启动时打一条，便于实机核对哪个 owner 在跑。</summary>
        internal static void LogStartup()
        {
            Log.Message("[RimExodus.Borderless] render backend=" + Name
                + ", focusOwner=borderless, frameOwner=" + (Native ? "RE/REF" : "borderless-legacy"));
        }
    }
}
