// 2026-12-10：接缝实时镜像的诊断输出改为**默认关闭**。
// 原来 4 处 File.AppendAllText 无门控，生产版每局都会往 %TEMP% 写 rex-livemirror*.txt，
// 与「生产不留调试垃圾」的纪律冲突。需要排查时建 %TEMP%\rex-livemirror-probe 即可恢复。
using System.IO;

namespace RimExodusBorderless
{
    internal static class SeamLiveMirrorDiag
    {
        internal static bool Enabled
            => File.Exists(Path.Combine(Path.GetTempPath(), "rex-livemirror-probe"));
    }
}
