using System.Collections.Generic;
using LudeonTK;
using RimExodus;
using UnityEngine;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 开发工具（Dev mode → Debug actions → "RimExodus Borderless"），供人工复验用：
    /// ① 切到下一个接缝地图（模拟镜头/pawn 触发的切图，省去走位）；
    /// ② 切图截图开关（每切一次图，让引擎在帧末存一张 PNG，用来判断切图帧是否黑屏）；
    /// ③ 渲染探针开关（打印切图前后 3 帧的渲染器状态）。
    /// 只有开了 Dev mode 才可见，不影响正常游玩。
    /// </summary>
    public static class BorderlessDebugTools
    {
        private static int switchIndex;

        [DebugAction("RimExodus Borderless", "切到下一个接缝地图（测试）", allowedGameStates = AllowedGameStates.PlayingOnMap)]
        private static void SwitchToNextSeamlessMap()
        {
            if (Current.Game == null) return;
            var current = Find.CurrentMap;
            if (current == null) return;
            var candidates = new List<Map>();
            for (var i = 0; i < Find.Maps.Count; i++)
            {
                var m = Find.Maps[i];
                if (m == null || m == current || m.Disposed || m.IsPocketMap) continue;
                if (m.Tile.Layer != current.Tile.Layer) continue;
                candidates.Add(m);
            }
            if (candidates.Count == 0)
            {
                Log.Warning("[RimExodus.Borderless] 没有可切换的接缝地图。");
                return;
            }
            var target = candidates[switchIndex++ % candidates.Count];
            Current.Game.CurrentMap = target;
            var driver = Find.CameraDriver;
            if (driver != null)
            {
                driver.SetRootPosAndSize(new Vector3(target.Size.x * 0.5f, 0f, target.Size.z * 0.5f), driver.RootSize);
                CameraPan.ApplyToTransform(driver);
                CameraPan.InvalidateViewRect();
            }
            Log.Message("[RimExodus.Borderless] dev switch -> map " + target.uniqueID);
        }

        [DebugAction("RimExodus Borderless", "模拟过缝（切图但镜头不动）", allowedGameStates = AllowedGameStates.PlayingOnMap)]
        private static void SimulateSeamTransfer()
        {
            if (Current.Game == null) return;
            var current = Find.CurrentMap;
            if (current == null) return;
            var candidates = new List<Map>();
            for (var i = 0; i < Find.Maps.Count; i++)
            {
                var m = Find.Maps[i];
                if (m == null || m == current || m.Disposed || m.IsPocketMap) continue;
                if (m.Tile.Layer != current.Tile.Layer) continue;
                candidates.Add(m);
            }
            if (candidates.Count == 0) return;
            var target = candidates[switchIndex++ % candidates.Count];
            // 关键：**不移动镜头**。这正是 pawn 过缝后的状态（镜头停在缝附近、略在新图外），
            // 用来验证"焦点跟镜头"会不会把地图又切回去（切回去=闪两帧）。
            Current.Game.CurrentMap = target;
            Log.Message("[RimExodus.Borderless] dev simulate transfer -> map " + target.uniqueID
                + " rootPos=" + Find.CameraDriver.transform.position.x.ToString("F0")
                + "," + Find.CameraDriver.transform.position.z.ToString("F0"));
        }

        /// <summary>供命令行测试钩子复用：切到下一张接缝地图、**不移动镜头**。</summary>
        internal static bool SimulateTransferOnce()
        {
            if (Current.Game == null) return false;
            var current = Find.CurrentMap;
            if (current == null) return false;
            var candidates = new List<Map>();
            for (var i = 0; i < Find.Maps.Count; i++)
            {
                var m = Find.Maps[i];
                if (m == null || m == current || m.Disposed || m.IsPocketMap) continue;
                if (m.Tile.Layer != current.Tile.Layer) continue;
                candidates.Add(m);
            }
            if (candidates.Count == 0) return false;
            var target = candidates[switchIndex++ % candidates.Count];
            Current.Game.CurrentMap = target;
            Log.Message("[RimExodus.Borderless] simxfer -> map " + target.uniqueID);
            return true;
        }

        [DebugAction("RimExodus Borderless", "切图截图开关", allowedGameStates = AllowedGameStates.PlayingOnMap)]
        private static void ToggleSwitchShot()
        {
            Patch_CurrentMap_Prewarm.ToggleSwitchShot();
            Log.Message("[RimExodus.Borderless] 切图截图：" + (Patch_CurrentMap_Prewarm.SwitchShotEnabled ? "开" : "关"));
        }

        [DebugAction("RimExodus Borderless", "渲染探针开关", allowedGameStates = AllowedGameStates.PlayingOnMap)]
        private static void ToggleRenderProbe()
        {
            Patch_RendererProbe.Toggle();
            Log.Message("[RimExodus.Borderless] 渲染探针：" + (Patch_RendererProbe.Enabled ? "开" : "关"));
        }

        /// <summary>复现"帧中切图"：每 tick 在接缝上切一次图（镜头保持世界位置）。</summary>
        [DebugAction("RimExodus Borderless", "接缝切图循环（复现半闪）", allowedGameStates = AllowedGameStates.PlayingOnMap)]
        private static void ToggleSeamSwitchLoop()
        {
            CameraTestDriver.ToggleSeamLoop();
            Log.Message("[RimExodus.Borderless] 接缝切图循环：" + (CameraTestDriver.SeamLoop ? "开" : "关"));
        }
    }
}
