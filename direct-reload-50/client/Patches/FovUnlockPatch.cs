using System;
using System.Reflection;
using Bsg.GameSettings;
using Comfort.Common;
using EFT.Settings;
using EFT.Settings.Game;
using EFT.UI.Settings;
using HarmonyLib;
using SPTushonka.Reflection.Patching;
using UnityEngine;

namespace RZDirectReload.Client.Patches;

/// <summary>
/// FOV 解锁（SPT 5.0 IL2CPP）：允许在游戏设置里选择高于原版上限（75）的视野值。
/// 两处补丁：
///   1) FovClampPatch —— 替换 GameSettingsGroup.__c.__ctor_b__41_0(int)（FieldOfView 的数值钳制）为可配置区间；
///   2) FovSliderPatch —— 拦截 SettingFloatSlider.BindTo(GameSetting&lt;int&gt;, int, int)，
///      针对 FieldOfView 设置项把滑条上下限（原版 50..75）改写为可配置区间（支持原设置与克隆副本）。
/// </summary>
internal class FovClampPatch : ModulePatch
{
    protected override MethodBase GetTargetMethod()
    {
        return AccessTools.Method(typeof(GameSettingsGroup.__c), nameof(GameSettingsGroup.__c.__ctor_b__41_0), new[] { typeof(int) })
               ?? throw new InvalidOperationException(
                   "[DirectReload] GameSettingsGroup.__c.__ctor_b__41_0(int) not found — game version mismatch?");
    }

    [PatchPostfix]
    private static void Postfix(int x, ref int __result)
    {
        if (!Plugin.EnableFovUnlock.Value)
        {
            return;
        }

        var min = Plugin.FovMin.Value;
        var max = Plugin.FovMax.Value;
        if (min > max)
        {
            min = 50;
            max = 75;
        }

        __result = Mathf.Clamp(x, min, max);
    }
}

/// <summary>设置界面的 FOV 滑条范围重绑定（SPT 5.0 改用动态创建的 SettingFloatSlider.BindTo）。</summary>
internal class FovSliderPatch : ModulePatch
{
    protected override MethodBase GetTargetMethod()
    {
        return AccessTools.Method(
                   typeof(SettingFloatSlider),
                   nameof(SettingFloatSlider.BindTo),
                   new[] { typeof(GameSetting<int>), typeof(int), typeof(int) })
               ?? throw new InvalidOperationException(
                   "[DirectReload] SettingFloatSlider.BindTo(GameSetting<int>, int, int) not found — game version mismatch?");
    }

    [PatchPrefix]
    private static void Prefix(GameSetting<int> setting, ref int minValue, ref int maxValue)
    {
        if (!Plugin.EnableFovUnlock.Value || setting == null)
        {
            return;
        }

        try
        {
            var isFov = Il2CppCompat.Same(setting, Singleton<SettingsManager>.Instance?.Game?.Settings?.FieldOfView)
                        || (setting.Key != null
                            && setting.Key.IndexOf("FieldOfView", StringComparison.OrdinalIgnoreCase) >= 0);
            if (!isFov)
            {
                return;
            }

            var min = Plugin.FovMin.Value;
            var max = Plugin.FovMax.Value;
            if (min > max)
            {
                min = 50;
                max = 75;
            }

            minValue = min;
            maxValue = max;
        }
        catch (Exception ex)
        {
            Plugin.Log.LogError($"[DirectReload] FOV slider range override failed: {ex.Message}");
        }
    }
}
