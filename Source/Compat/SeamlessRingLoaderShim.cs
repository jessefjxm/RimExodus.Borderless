using Verse;

namespace RimExodus
{
    /// <summary>
    /// 旧测试档/旧分支存档里残留的 `RimExodus.SeamlessRingLoader` 组件节点。
    /// 当前部署的干净 RE 1.1.9 没有这个类，Scribe 读档会报一次
    /// `Could not find class RimExodus.SeamlessRingLoader`（AGENTS §2.5 记录）。
    /// 这里放一个同名空壳，只让 Scribe 认得；功能由 Borderless 的 AutoNeighborLoader 接管。
    /// 如果将来 RE 自己恢复了这个类，两边的同名类型只影响 Scribe 解析顺序；本壳不注册任何行为。
    /// </summary>
    public sealed class SeamlessRingLoader : GameComponent
    {
        public SeamlessRingLoader(Game game)
        {
        }
    }
}
