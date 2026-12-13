using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 上游修复探测（2026-12-13）。
    ///
    /// 【为什么需要】2026-12-12 给上游 RimExodus 提了 4 个最小修复 PR（#11 视图偏移、#13 地块图名
    /// 本地化、#14 快照只认自然岩石、#15 跨图点击用浮点镜头）。这些修复一旦进了装机 RE，Borderless
    /// 里对应的兼容补丁就是"重复 patch"；但上游合并/发布的时间不确定，直接删补丁会让用旧版 RE 的
    /// 玩家丢修复（bug102 就是这么被删了 Borderless 侧、而工坊 RE 还没有的）。
    ///
    /// 【策略】补丁**留在 Borderless**，运行时按装机 RE 的实际内容决定是否生效：
    ///   - RE 已含修复 → 补丁不绑定 / 入口直接放行，日志写明"上游已修，本包让位"；
    ///   - RE 未含修复 → 补丁照常生效；
    ///   - 探测失败 → 按"未修"处理（这些补丁对已修版本是幂等的，宁可多挂一次，不能少挂）。
    /// 上游正式发布（工坊版本带修复）后再删掉对应补丁文件；删之前本探测继续兜底。
    ///
    /// 【怎么判】只看元数据/IL，不执行 RE 代码，也不依赖 RE 版本号（版本号要等作者发版才变）：
    ///   - 视图偏移：`SeamlessViewProjection` 出现名字含 `ViewOffset` 的静态方法，或 `TryProject` 的
    ///     IL 调用了这类方法（覆盖 #11 与本地 9619c0f 的浮点精确偏移）。
    ///   - 地块图名：`MapParent_SeamlessTile.get_Label` 的 IL 里不再有硬编码字面量 "Seamless Tile Map"。
    ///   - 快照岩体：`SeamlessSeamOverride` 出现 `NaturalRockOrNull`，或 `ReadReference` 的 IL 直接
    ///     引用 `isNaturalRock` / `NaturalRockOrNull`。
    ///   - 点击镜头：RE 的 `Patch_Selector_SelectInternal.Prefix` 的 IL 引用 `CameraPosition`
    ///     （旧版引用的是取整的 `CameraDriver.MapPosition`）。
    ///
    /// 【dev 覆盖】`%TEMP%\rex-force-upstream-compat` 存在时强制所有兼容补丁生效，用来在"已修"的
    /// 本地 RE 上验证补丁本身没坏（A/B 用，正式构建不要带）。
    /// </summary>
    internal static class UpstreamFixes
    {
        private const BindingFlags StaticFlags =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

        private const string ForceSwitch = "rex-force-upstream-compat";

        private static readonly Dictionary<ushort, OpCode> OpCodesByValue = BuildOpCodeMap();

        private static bool probed;
        private static bool forceCompat;
        private static bool viewOffsetFixed;
        private static bool labelLocalized;
        private static bool snapshotRockFixed;
        private static bool selectorFloatFixed;

        /// <summary>dev 覆盖：强制把兼容补丁当成"上游未修"来绑定（用于 A/B 验证补丁本身）。</summary>
        internal static bool ForceCompat
        {
            get
            {
                Probe();
                return forceCompat;
            }
        }

        /// <summary>RE 已接管视图偏移（#11 / 精确浮点偏移）→ `<see cref="ViewProjectionOrigin"/>` 让位。</summary>
        internal static bool ViewOffsetFixed
        {
            get
            {
                Probe();
                return viewOffsetFixed;
            }
        }

        /// <summary>RE 的地块图名已走 Keyed 词条 → 本包标签补丁让位。</summary>
        internal static bool LabelLocalized
        {
            get
            {
                Probe();
                return labelLocalized;
            }
        }

        /// <summary>RE 的快照岩体分支已只认自然岩石 → 本包建筑过滤补丁让位。</summary>
        internal static bool SnapshotRockFixed
        {
            get
            {
                Probe();
                return snapshotRockFixed;
            }
        }

        /// <summary>RE 的跨图点击已用浮点镜头位置 → 本包点击精度补丁让位。</summary>
        internal static bool SelectorFloatFixed
        {
            get
            {
                Probe();
                return selectorFloatFixed;
            }
        }

        /// <summary>启动时打一行探测结果，实机日志里能直接看出哪个兼容补丁让位了。</summary>
        internal static void LogReport()
        {
            Probe();
            Log.Message("[RimExodus.Borderless] upstream-fix probe: "
                + "view-offset=" + Describe(viewOffsetFixed)
                + ", tile-label=" + Describe(labelLocalized)
                + ", snapshot-rock=" + Describe(snapshotRockFixed)
                + ", click-camera=" + Describe(selectorFloatFixed)
                + (forceCompat ? " (forced by %TEMP%\\" + ForceSwitch + ")" : string.Empty));
        }

        private static string Describe(bool fixedUpstream)
            => fixedUpstream ? "RE-has-fix/compat-stand-down" : "RE-lacks-fix/compat-active";

        private static void Probe()
        {
            if (probed) return;
            probed = true;
            forceCompat = FileExistsInTemp(ForceSwitch);
            viewOffsetFixed = ProbeViewOffset();
            labelLocalized = ProbeLabelLocalized();
            snapshotRockFixed = ProbeSnapshotRock();
            selectorFloatFixed = ProbeSelectorFloat();
        }

        // ------------------------------------------------------------------ 视图偏移

        private static bool ProbeViewOffset()
        {
            try
            {
                var type = FindType("RimExodus.SeamlessViewProjection");
                if (type == null) return false;

                var methods = type.GetMethods(StaticFlags);
                foreach (var method in methods)
                {
                    if (method.Name.IndexOf("ViewOffset", StringComparison.Ordinal) >= 0) return true;
                }

                // 以后若把精确偏移的 helper 挪到别的类型（例如 SeamlessMapTopology.TryOffsetPrecise），
                // TryProject 的 IL 里仍能看到那个调用。
                foreach (var method in methods)
                {
                    if (method.Name != "TryProject") continue;
                    if (IlReferencesMember(method, name =>
                        name.IndexOf("ViewOffset", StringComparison.Ordinal) >= 0
                        || name.IndexOf("OffsetPrecise", StringComparison.Ordinal) >= 0)) return true;
                }
            }
            catch
            {
            }
            return false;
        }

        // ------------------------------------------------------------------ 地块图名

        private static bool ProbeLabelLocalized()
        {
            try
            {
                var type = FindType("RimExodus.MapParent_SeamlessTile");
                if (type == null) return false;
                var getter = type.GetMethod("get_Label", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (getter == null) return false;
                // 读到 IL 且确认硬编码字面量没了，才算“上游已改 Keyed”；读不到 IL 按未修处理。
                return StringLiteralPresence(getter, "Seamless Tile Map") == false;
            }
            catch
            {
            }
            return false;
        }

        // ------------------------------------------------------------------ 快照岩体

        private static bool ProbeSnapshotRock()
        {
            try
            {
                var type = FindType("RimExodus.SeamlessSeamOverride");
                if (type == null) return false;
                if (type.GetMethod("NaturalRockOrNull", StaticFlags) != null) return true;

                var readReference = FindMethod(type, "ReadReference");
                if (readReference == null) return false;
                return IlReferencesMember(readReference, name =>
                    name == "NaturalRockOrNull" || name == "get_isNaturalRock");
            }
            catch
            {
            }
            return false;
        }

        // ------------------------------------------------------------------ 点击镜头

        private static bool ProbeSelectorFloat()
        {
            try
            {
                var type = FindType("RimExodus.Patch_Selector_SelectInternal");
                if (type == null) return false;
                var prefix = type.GetMethod("Prefix", StaticFlags);
                if (prefix == null) return false;
                return IlReferencesMember(prefix, name => name.IndexOf("CameraPosition", StringComparison.Ordinal) >= 0);
            }
            catch
            {
            }
            return false;
        }

        // ------------------------------------------------------------------ 元数据 / IL 工具

        /// <summary>
        /// 在所有已加载程序集里按全名找类型。不用 <c>AccessTools.TypeByName</c>：探测本身要能在
        /// 最小测试宿主里复用（只依赖 BCL），也避免 Harmony 的可选依赖参与判断。
        /// </summary>
        private static Type FindType(string fullName)
        {
            try
            {
                var direct = Type.GetType(fullName + ", RimExodus", false);
                if (direct != null) return direct;
            }
            catch
            {
            }

            var assemblies = AppDomain.CurrentDomain.GetAssemblies();
            foreach (var assembly in assemblies)
            {
                try
                {
                    var type = assembly.GetType(fullName, false);
                    if (type != null) return type;
                }
                catch
                {
                }
            }
            return null;
        }

        private static MethodBase FindMethod(Type type, string name)
        {
            var methods = type.GetMethods(StaticFlags);
            foreach (var method in methods)
            {
                if (method.Name == name) return method;
            }
            return null;
        }

        private static bool FileExistsInTemp(string name)
        {
            try
            {
                return File.Exists(Path.Combine(Path.GetTempPath(), name));
            }
            catch
            {
                return false;
            }
        }

        /// <summary>扫描方法 IL 的成员调用；读不到 IL 时返回 false（调用方按“上游未修”处理）。</summary>
        private static bool IlReferencesMember(MethodBase method, Func<string, bool> matches)
        {
            if (!TryReadInstructions(method, out var instructions)) return false;
            var module = method.Module;
            foreach (var instruction in instructions)
            {
                if (instruction.Key.OperandType != OperandType.InlineMethod) continue;
                MemberInfo member;
                try
                {
                    member = module.ResolveMethod(instruction.Value);
                }
                catch
                {
                    continue;
                }
                if (member != null && matches(member.Name)) return true;
            }
            return false;
        }

        /// <summary>方法 IL 里是否有指定字符串字面量；读不到 IL 时返回 null（探测失败 ≠ 没有）。</summary>
        private static bool? StringLiteralPresence(MethodBase method, string value)
        {
            if (!TryReadInstructions(method, out var instructions)) return null;
            var module = method.Module;
            foreach (var instruction in instructions)
            {
                if (instruction.Key != OpCodes.Ldstr) continue;
                try
                {
                    if (module.ResolveString(instruction.Value) == value) return true;
                }
                catch
                {
                }
            }
            return false;
        }

        /// <summary>
        /// 把方法体摊平成「指令 + token」。任何一步读不通都返回 false，由调用方降级为“上游未修”，
        /// 避免把“读不到”误判成“已修”。
        /// </summary>
        private static bool TryReadInstructions(MethodBase method, out List<KeyValuePair<OpCode, int>> instructions)
        {
            instructions = null;
            try
            {
                var body = method.GetMethodBody();
                var il = body == null ? null : body.GetILAsByteArray();
                if (il == null) return false;

                var result = new List<KeyValuePair<OpCode, int>>();
                var index = 0;
                while (index < il.Length)
                {
                    ushort value = il[index++];
                    if (value == 0xFE && index < il.Length) value = (ushort)(0xFE00 | il[index++]);
                    if (!OpCodesByValue.TryGetValue(value, out var opCode)) return false;

                    var token = 0;
                    switch (opCode.OperandType)
                    {
                        case OperandType.InlineNone:
                            break;
                        case OperandType.ShortInlineBrTarget:
                        case OperandType.ShortInlineI:
                        case OperandType.ShortInlineVar:
                            index += 1;
                            break;
                        case OperandType.InlineVar:
                            index += 2;
                            break;
                        case OperandType.InlineBrTarget:
                        case OperandType.InlineI:
                        case OperandType.InlineSig:
                        case OperandType.ShortInlineR:
                            index += 4;
                            break;
                        case OperandType.InlineI8:
                        case OperandType.InlineR:
                            index += 8;
                            break;
                        case OperandType.InlineSwitch:
                        {
                            if (index + 4 > il.Length) return false;
                            var count = BitConverter.ToInt32(il, index);
                            index += 4;
                            if (count < 0 || count > 0x3FFFFFF) return false;
                            index += count * 4;
                            break;
                        }
                        case OperandType.InlineMethod:
                        case OperandType.InlineField:
                        case OperandType.InlineString:
                        case OperandType.InlineTok:
                        case OperandType.InlineType:
                        {
                            if (index + 4 > il.Length) return false;
                            token = BitConverter.ToInt32(il, index);
                            index += 4;
                            break;
                        }
                        default:
                            return false;
                    }

                    if (index > il.Length) return false;
                    result.Add(new KeyValuePair<OpCode, int>(opCode, token));
                }

                instructions = result;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static Dictionary<ushort, OpCode> BuildOpCodeMap()
        {
            var map = new Dictionary<ushort, OpCode>();
            foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                if (field.FieldType != typeof(OpCode)) continue;
                var opCode = (OpCode)field.GetValue(null);
                map[(ushort)opCode.Value] = opCode;
            }
            return map;
        }
    }
}
