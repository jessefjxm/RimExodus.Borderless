using System;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 相机底层读写（2026-11-29）。`CameraDriver` 的位置字段是私有的：
    /// - `rootPos`：小数格坐标（`MapPosition` 是取整的 transform 位置，跨图/夹取会丢小数，不能拿来写）；
    /// - `ApplyPositionToGameObject`：把 rootPos 写进相机 transform 的唯一入口；
    /// - `lastViewRectGetFrame`（static）：`CurrentViewRect` 的每帧缓存标记。移动相机后必须作废，
    ///   否则本帧渲染仍按**移动前**的视野裁剪 —— 玩家看到的是"镜头已经过去了、那边还没画出来"的一帧黑。
    /// </summary>
    internal static class CameraPan
    {
        private static bool resolved;
        private static AccessTools.FieldRef<CameraDriver, Vector3> rootPosRef;
        private static System.Reflection.MethodInfo applyPosition;
        private static System.Reflection.FieldInfo viewRectFrameField;

        private static void Resolve()
        {
            if (resolved) return;
            resolved = true;
            try
            {
                rootPosRef = AccessTools.FieldRefAccess<CameraDriver, Vector3>("rootPos");
                applyPosition = AccessTools.Method(typeof(CameraDriver), "ApplyPositionToGameObject");
                viewRectFrameField = AccessTools.Field(typeof(CameraDriver), "lastViewRectGetFrame");
                if (rootPosRef == null || applyPosition == null)
                    Log.ErrorOnce("[RimExodus.Borderless] CameraDriver internals not resolved; continuous camera disabled.", 0x0B0D2E01);
            }
            catch (Exception ex)
            {
                Log.ErrorOnce("[RimExodus.Borderless] CameraDriver internals threw: " + ex.Message, 0x0B0D2E02);
            }
        }

        internal static bool Ready
        {
            get { Resolve(); return rootPosRef != null && applyPosition != null; }
        }

        /// <summary>读小数 rootPos（取整的 `MapPosition` 不能用于跨图/夹取）。</summary>
        internal static Vector3 RootPosition(CameraDriver driver)
        {
            Resolve();
            return rootPosRef != null ? rootPosRef(driver) : Vector3.zero;
        }

        internal static void SetRootPosition(CameraDriver driver, Vector3 pos)
        {
            if (rootPosRef == null) return;
            rootPosRef(driver) = pos;
        }

        /// <summary>把 rootPos 立刻写进相机 transform（本帧就生效）。</summary>
        internal static void ApplyToTransform(CameraDriver driver)
        {
            Resolve();
            try
            {
                applyPosition?.Invoke(driver, null);
            }
            catch (Exception ex)
            {
                Log.ErrorOnce("[RimExodus.Borderless] ApplyPositionToGameObject failed: " + ex.Message, 0x0B0D2E03);
            }
        }

        /// <summary>作废 `CameraDriver.CurrentViewRect` 的每帧缓存（移动相机后必须调用）。</summary>
        /// <summary>把镜头中心夹进指定地图的 [2, size-2] 方框（切图后确保新图第一帧渲染器有内容）。</summary>
        internal static void ClampIntoMap(CameraDriver driver, Map map)
        {
            if (driver == null || map == null || !Ready) return;
            try
            {
                var p = RootPosition(driver);
                var x = Mathf.Clamp(p.x, 2f, map.Size.x - 2f);
                var z = Mathf.Clamp(p.z, 2f, map.Size.z - 2f);
                if (Mathf.Abs(x - p.x) < 0.01f && Mathf.Abs(z - p.z) < 0.01f) return;
                driver.SetRootPosAndSize(new Vector3(x, 0f, z), driver.RootSize);
                ApplyToTransform(driver);
                InvalidateViewRect();
            }
            catch { }
        }

        internal static void InvalidateViewRect()
        {
            Resolve();
            try
            {
                viewRectFrameField?.SetValue(null, -1);
            }
            catch
            {
                // 字段拿不到就只影响一帧的绘制范围，不值得报错。
            }
        }
    }
}
