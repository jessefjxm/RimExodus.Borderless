using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// native 天色提交：每帧把 <see cref="NativeSkyMesh"/> 的全视野网格用克隆的 LightOverlay 材质提交一次。
    ///
    /// **提交时机（bug73）**：必须在**本帧焦点切换之后、REF 冻结本帧宿主之前**。
    /// 焦点切换在 `Game.UpdatePlay` 的 Priority 900 前缀（<see cref="Patch_UpdatePlay_CameraFocusFollow"/>）；
    /// REF `MapRenderService.BeginFrame` 在同方法的 Priority.Last 前缀。这里用低优先级 100：
    /// 晚于焦点切换(900)和 FrameRepair(First=800)，早于 REF(Last=0)。
    ///
    /// 旧实现挂在 `MapComponentOnDraw`（`MapInterfaceUpdate` 的 UI 阶段，早于 `Game.UpdatePlay`）：
    /// 切图帧会拿旧 host/旧相机提交 tint，本帧却按新 host 坐标绘制 → 整帧没有天色
    /// （bug73 实测：切图帧全屏 luma 80.1，相邻帧 60.6，亮 +32%）。
    /// `lastSubmitFrame` 只做同帧去重；一旦早提交过，后一次正确 host 的提交会被去重挡掉，
    /// 所以**调用点本身**必须在切图之后。
    ///
    /// 门控（2026-12-15）：是否接管由 `NativeSkyMesh.Build` 内的 <see cref="NativeSkyGate"/> 判定——
    /// EH 激活、1.7 非根图层（如 GravTide 海底图）、pocket/无效/非根/Space host 时 Build 返回 false，
    /// 本补丁既不提交网格也不调用 MarkActive，`Patch_NativeVisualOwner` 因 activeFrame 不是本帧而放行原版。
    /// 提交成功后调用 <see cref="NativeSkyMesh.MarkActive"/> 记录本帧有效图集合，供同帧视觉单 owner 判定。
    /// </summary>
    [StaticConstructorOnStartup]
    [HarmonyPatch(typeof(Game), nameof(Game.UpdatePlay))]
    internal static class Patch_NativeSkyTint
    {
        private static int lastSubmitFrame = -1;
        private static Material tintMaterial;
        private static bool announced;

        [HarmonyPriority(100)]
        [HarmonyBefore("RimExodus.Maps")]
        private static void Prefix() => SubmitFrameTint();

        private static void SubmitFrameTint()
        {
            if (!BorderlessSettings.MasterEnabled || !RenderBackend.Native) return;
            if (!WorldRendererUtility.DrawingMap) return;
            var host = Find.CurrentMap;
            if (host == null || host.Disposed) return;
            if (Time.frameCount == lastSubmitFrame) return;
#if RIMEXODUS_DEV_PROBES
            var probeT = FrameTimingProbe.TintBegin();
            var built = NativeSkyMesh.Build(host);
            FrameTimingProbe.TintEnd(probeT);
            if (!built) return;
#else
            if (!NativeSkyMesh.Build(host)) return;
#endif

#if RIMEXODUS_DEV_PROBES
            Bug73Probe.OnSubmit(host);
#endif

            if (!announced)
            {
                announced = true;
                Log.Message("[RimExodus.Borderless] native sky tint active: full-view grid submitted.");
            }

            lastSubmitFrame = Time.frameCount;
            if (tintMaterial == null)
            {
                // 克隆材质，避免直接改 MatBases.LightOverlay 的属性范围。
                tintMaterial = new Material(MatBases.LightOverlay)
                {
                    name = "RimExodusBorderless_NativeSkyTint"
                };
            }

            // 天色由顶点色携带；材质色置零，shader 输出 vColor。
            tintMaterial.color = new Color(0f, 0f, 0f, 1f);
            tintMaterial.renderQueue = 4000;
            Graphics.DrawMesh(NativeSkyMesh.Mesh, Matrix4x4.identity, tintMaterial,
                0, null, 0, null, false, false);
            // 只有网格真正提交后才标记本帧生效；Build 失败/门控关闭时 activeFrame 不更新。
            NativeSkyMesh.MarkActive(host);
        }
    }

#if RIMEXODUS_DEV_PROBES
    /// <summary>
    /// bug73 验收探针（仅 `-p:DevProbes=true` 构建）：逐帧记录"提交 tint 的 host"与
    /// "本帧结束时 CurrentMap"是否一致。`%TEMP%\rex-bug73.txt` 存在才工作。
    /// </summary>
    internal static class Bug73Probe
    {
        private static readonly string Path =
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rex-bug73.txt");
        private static bool checkedOnce;
        private static bool enabled;
        private static int submitFrame = -1;
        private static int submitHost = -1;
        private static string submitView = "-";

        private static bool Enabled
        {
            get
            {
                if (!checkedOnce)
                {
                    checkedOnce = true;
                    try { enabled = System.IO.File.Exists(Path); } catch { enabled = false; }
                }
                return enabled;
            }
        }

        internal static void OnSubmit(Map host)
        {
            if (!Enabled) return;
            submitFrame = Time.frameCount;
            submitHost = host.uniqueID;
            var cam = Find.CameraDriver;
            if (cam != null)
            {
                var v = cam.CurrentViewRect;
                submitView = v.minX + "," + v.minZ + "," + v.Width + "x" + v.Height;
            }
        }

        internal static void OnFrameEnd()
        {
            if (!Enabled) return;
            var cur = Find.CurrentMap;
            var curId = (cur == null || cur.Disposed) ? -1 : cur.uniqueID;
            var submitted = submitFrame == Time.frameCount;
            var cam = Find.CameraDriver;
            var view = "-";
            if (cam != null)
            {
                var v = cam.CurrentViewRect;
                view = v.minX + "," + v.minZ + "," + v.Width + "x" + v.Height;
            }
            var line = "[b73] f=" + Time.frameCount
                + " cur=" + curId
                + " submit=" + (submitted ? submitHost.ToString() : "-")
                + " subView=" + (submitted ? submitView : "-")
                + " view=" + view
                + " mismatch=" + (submitted && submitHost != curId ? 1 : 0);
            try { System.IO.File.AppendAllText(Path, line + "\n"); } catch { }
        }
    }

    [HarmonyPatch(typeof(Game), nameof(Game.UpdatePlay))]
    internal static class Patch_UpdatePlay_Bug73Probe
    {
        private static void Postfix() => Bug73Probe.OnFrameEnd();
    }
#endif
}
