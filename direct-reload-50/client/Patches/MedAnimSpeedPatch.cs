using System;
using System.Reflection;
using HarmonyLib;
using SPTushonka.Reflection.Patching;

namespace RZDirectReload.Client.Patches;

/// <summary>
/// 诊断用（只观察，不改值）：记录游戏自己写进 FirearmsAnimator.SetUseTimeMultiplier 的原始倍率。
/// </summary>
internal class MedAnimSpeedPatch : ModulePatch
{
    protected override MethodBase GetTargetMethod()
    {
        return AccessTools.Method(typeof(FirearmsAnimator), nameof(FirearmsAnimator.SetUseTimeMultiplier), new[] { typeof(float) })
               ?? throw new InvalidOperationException(
                   "[DirectReload] Method 'FirearmsAnimator.SetUseTimeMultiplier(float)' not found — game version mismatch?");
    }

    [PatchPrefix]
    private static void Prefix(float speed)
    {
        if (!Plugin.DebugLog.Value || !Plugin.EnableMedAnimSync.Value)
        {
            return;
        }

        try
        {
            Plugin.Log.LogInfo($"[DirectReload] MedAnim: SetUseTimeMultiplier(game) = {speed:0.000} (pass-through)");
        }
        catch
        {
            // 诊断日志失败不影响游戏
        }
    }
}
