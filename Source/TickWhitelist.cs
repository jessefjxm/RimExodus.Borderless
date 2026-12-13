using System;
using System.Reflection;
using HarmonyLib;
using Verse;

namespace RimExodusBorderless
{
    /// <summary>
    /// 降频地图的 tick 白名单（2026-12-13 从 RimExodus Visual Compat / Waves 迁入，归属 Borderless）。
    ///
    /// 为什么归 Borderless：邻图是"无边世界看起来无边"的前提，而它们会被 RimExodus 按"降频地图 tick 比例"
    /// 跳过一部分 MapPre/PostTick——天气/温度/积雪/结冰随之慢 N 倍（下雪时邻图雪深不动、湖面不结冰）。
    /// 这是**模拟层**的问题（原版级天气/雪/冰推进），不是某个视觉层的渲染问题，所以不该由视觉兼容包背。
    ///
    /// RimExodus 有两条降频路径：
    ///   ① 主 mod（无 framework 后端）：<c>SeamlessTickThrottle</c> 把 MapPre/PostTick 按相位跳过；
    ///   ② RimExodus.Maps 框架后端：<c>MapPreTickPatch / MapPostTickPatch</c> 用
    ///      <c>MapTickRates.AllowsMap</c> 门控（用户滑条"降频地图 tick 比例"就是它）。
    ///
    /// 无论哪条，只要这一 tick 被跳过（Prefix 返回 false），本类挂在同方法上的 Postfix 仍会执行；
    /// 此时只补跑白名单子系统，其余图级系统（powerNet / 野生生成 / 事件）仍按降频节奏走：
    ///   PreTick : 风 + 温度（结冰/融雪依赖温度）
    ///   PostTick: WeatherManagerTick + WeatherDeciderTick + SteadyEnvironmentEffectsTick（降雪/融雪的真正落点）
    ///             + Map.tempTerrain.Tick（原版河流/湖泊结冰与融冰：TempTerrainManager.Tick → FreezeManager）
    ///             + 水面结冰组件（MapComponent 名字含 Vereisung / Freeze / Eis / Ice）
    /// 0% 凝固与休眠图不动（尊重"冻结"原意）。
    ///
    /// 总开关关闭时整条让位（与其它 Borderless 功能同口径：关掉总开关 = 放行原版）。
    /// </summary>
    internal static class TickWhitelist
    {
        // ---- 主 mod 路径 ----
        private static MethodInfo isThrottledMethod;
        private static MethodInfo mapSimulatesMethod;
        private static MethodInfo isDormantMethod;

        // ---- framework 路径 ----
        private static PropertyInfo runtimeCurrentProperty;
        private static FieldInfo tickRatesField;
        private static MethodInfo ratesContainsMethod;
        private static MethodInfo ratesAllowsMapMethod;
        private static MethodInfo ratesIsStoppedMethod;

        private static readonly string[] WaterComponentTokens =
        {
            "Vereisung", "Freeze", "Freezing", "Eisdecke", "IceSheet", "IceFormation"
        };

        private static bool errorLogged;

        /// <summary>
        /// 迁移兼容（2026-12-13）：已发布的 Visual Compat 1.7.0（工坊 3848620944）自己带一份
        /// <c>RimExodusWaves.TickWhitelist</c>。两边同时挂会在同一个被跳过的 tick 里补跑两遍
        /// 天气/雪/冰（模拟 2 倍速），所以检测到旧包就整体让位；它被重新发布（不再含该文件）后
        /// 本类的白名单自动接管。
        /// </summary>
        private static readonly bool legacyWavesOwnsWhitelist =
            AccessTools.TypeByName("RimExodusWaves.TickWhitelist") != null;

        internal static bool Available =>
            !legacyWavesOwnsWhitelist
            && ((isThrottledMethod != null && mapSimulatesMethod != null)
                || (tickRatesField != null && ratesAllowsMapMethod != null));

        static TickWhitelist()
        {
            try
            {
                var throttleType = AccessTools.TypeByName("RimExodus.SeamlessTickThrottle");
                if (throttleType != null)
                {
                    isThrottledMethod = AccessTools.Method(throttleType, "IsThrottled", new[] { typeof(Map) });
                    mapSimulatesMethod = AccessTools.Method(throttleType, "MapSimulatesThisTick", new[] { typeof(Map) });
                }
                var dormancy = AccessTools.TypeByName("RimExodus.SeamlessDormancyManager");
                if (dormancy != null) isDormantMethod = AccessTools.Method(dormancy, "IsDormant", new[] { typeof(Map) });
            }
            catch (Exception error) { Log.Warning("[RimExodus.Borderless] throttle lookup failed: " + error.Message); }

            try
            {
                var runtimeType = AccessTools.TypeByName("RimExodus.Maps.MapRuntime");
                var ratesType = AccessTools.TypeByName("RimExodus.Maps.MapTickRates");
                if (runtimeType != null && ratesType != null)
                {
                    runtimeCurrentProperty = AccessTools.Property(runtimeType, "Current");
                    tickRatesField = AccessTools.Field(runtimeType, "TickRates");
                    ratesContainsMethod = AccessTools.Method(ratesType, "Contains", new[] { typeof(Map) });
                    ratesAllowsMapMethod = AccessTools.Method(ratesType, "AllowsMap", new[] { typeof(Map), typeof(bool) });
                    ratesIsStoppedMethod = AccessTools.Method(ratesType, "IsStopped", new[] { typeof(Map) });
                }
            }
            catch (Exception error) { Log.Warning("[RimExodus.Borderless] framework tick-rate lookup failed: " + error.Message); }

            if (legacyWavesOwnsWhitelist)
                Log.Warning("[RimExodus.Borderless] old RimExodus Visual Compat still owns the tick whitelist;"
                    + " Borderless whitelist stands down (prevents double weather/ice ticks).");
            else if (Available)
                Log.Message("[RimExodus.Borderless] tick whitelist ready (weather="
                    + (BorderlessMod.Settings != null && BorderlessMod.Settings.whitelistWeather)
                    + " water=" + (BorderlessMod.Settings != null && BorderlessMod.Settings.whitelistWater)
                    + " framework=" + (tickRatesField != null) + ").");
            else
                Log.Warning("[RimExodus.Borderless] tick whitelist unavailable: no RimExodus throttle found.");
        }

        /// <summary>这一 tick 该图的 MapPre/PostTick 是否被降频跳过、且该图符合白名单条件。preTick 决定查哪个机会位。</summary>
        internal static bool ShouldRun(Map map, bool preTick)
        {
            if (map == null || map.Disposed) return false;
            var settings = BorderlessMod.Settings;
            if (settings == null || (!settings.whitelistWeather && !settings.whitelistWater)) return false;
            if (!BorderlessSettings.MasterEnabled) return false;
            if (!Available) return false;

            try
            {
                if (isDormantMethod != null && (bool)isDormantMethod.Invoke(null, new object[] { map })) return false;

                // framework 路径（用户滑条"降频地图 tick 比例"实际走这条）
                if (tickRatesField != null && ratesAllowsMapMethod != null)
                {
                    var runtime = runtimeCurrentProperty != null ? runtimeCurrentProperty.GetValue(null) : null;
                    var rates = runtime != null ? tickRatesField.GetValue(runtime) : null;
                    if (rates != null)
                    {
                        var contains = ratesContainsMethod == null || (bool)ratesContainsMethod.Invoke(rates, new object[] { map });
                        if (contains)
                        {
                            if (ratesIsStoppedMethod != null && (bool)ratesIsStoppedMethod.Invoke(rates, new object[] { map })) return false; // 0% 凝固尊重原意
                            var allows = (bool)ratesAllowsMapMethod.Invoke(rates, new object[] { map, preTick });
                            return !allows;
                        }
                    }
                }

                // 主 mod 路径
                if (isThrottledMethod != null && mapSimulatesMethod != null)
                {
                    if (!(bool)isThrottledMethod.Invoke(null, new object[] { map })) return false;
                    if ((bool)mapSimulatesMethod.Invoke(null, new object[] { map })) return false; // 这一 tick 原版跑了
                    return true;
                }

                return false;
            }
            catch (Exception error)
            {
                if (!errorLogged) { errorLogged = true; Log.Warning("[RimExodus.Borderless] tick whitelist predicate failed: " + error); }
                return false;
            }
        }

        internal static void TickPre(Map map)
        {
            var settings = BorderlessMod.Settings;
            if (settings == null || !settings.whitelistWeather) return;
            try
            {
                map.windManager.WindManagerTick();
                map.mapTemperature.MapTemperatureTick();
            }
            catch (Exception error)
            {
                if (!errorLogged) { errorLogged = true; Log.Warning("[RimExodus.Borderless] weather pre-tick failed: " + error); }
            }
        }

        internal static void TickPost(Map map)
        {
            var settings = BorderlessMod.Settings;
            if (settings == null) return;

            if (settings.whitelistWeather)
            {
                try
                {
                    map.weatherManager.WeatherManagerTick();
                    map.weatherDecider.WeatherDeciderTick();
                    // 降雪 / 融雪真正的落点：SteadyEnvironmentEffectsTick 里按 SnowRate / 温度逐格 AddDepth。
                    // 不补这一条，天气 tick 再快邻图雪深也不动（2026-12-02 实测 neighbourMaxDepth 恒 0 的原因）。
                    if (map.steadyEnvironmentEffects != null) map.steadyEnvironmentEffects.SteadyEnvironmentEffectsTick();
                }
                catch (Exception error)
                {
                    if (!errorLogged) { errorLogged = true; Log.Warning("[RimExodus.Borderless] weather tick failed: " + error); }
                }
            }

            if (settings.whitelistWater)
            {
                // 原版河流/湖泊结冰不经过 SteadyEnvironmentEffectsTick：Map.MapPostTick 之后调用
                // Map.tempTerrain.Tick() → TempTerrainManager.Tick() → FreezeManager.DoCellSteadyEffects
                // → ThinIce 逐格冻结 / 融冰（仅 Odyssey 生效）。不补这一条，降频图的河面/湖面结冰会慢 N 倍。
                try
                {
                    if (map.tempTerrain != null) map.tempTerrain.Tick();
                }
                catch (Exception error)
                {
                    if (!errorLogged) { errorLogged = true; Log.Warning("[RimExodus.Borderless] temp terrain tick failed: " + error); }
                }
                TickWaterComponents(map);
            }
        }

        private static void TickWaterComponents(Map map)
        {
            var components = map.components;
            if (components == null) return;
            for (var i = 0; i < components.Count; i++)
            {
                var component = components[i];
                if (component == null) continue;
                if (!IsWaterComponent(component.GetType())) continue;
                try
                {
                    component.MapComponentTick();
                }
                catch (Exception error)
                {
                    if (!errorLogged) { errorLogged = true; Log.Warning("[RimExodus.Borderless] water component tick failed: " + error); }
                }
            }
        }

        private static bool IsWaterComponent(Type type)
        {
            var name = type.FullName ?? type.Name;
            for (var i = 0; i < WaterComponentTokens.Length; i++)
                if (name.IndexOf(WaterComponentTokens[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            return false;
        }
    }

    [HarmonyPatch(typeof(Map), nameof(Map.MapPreTick))]
    internal static class Patch_Map_MapPreTick_TickWhitelist
    {
        private static void Postfix(Map __instance)
        {
            try
            {
                if (TickWhitelist.ShouldRun(__instance, true)) TickWhitelist.TickPre(__instance);
            }
            catch (Exception error)
            {
                Log.ErrorOnce("[RimExodus.Borderless] whitelist pre-tick failed: " + error, 0x5EA0BE10);
            }
        }
    }

    [HarmonyPatch(typeof(Map), nameof(Map.MapPostTick))]
    internal static class Patch_Map_MapPostTick_TickWhitelist
    {
        private static void Postfix(Map __instance)
        {
            try
            {
                if (TickWhitelist.ShouldRun(__instance, false)) TickWhitelist.TickPost(__instance);
            }
            catch (Exception error)
            {
                Log.ErrorOnce("[RimExodus.Borderless] whitelist post-tick failed: " + error, 0x5EA0BE11);
            }
        }
    }
}
