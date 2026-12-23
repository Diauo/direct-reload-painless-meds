using System;
using System.Reflection;
using EFT;
using EFT.InventoryLogic;
using HarmonyLib;
using SPTushonka.Reflection.Patching;

namespace RZDirectReload.Client.Patches;

/// <summary>
/// 全医疗动画真加速（SPT 5.0 IL2CPP）——直接写 Animator.speed，对整个动画剪辑生效。
/// 写入点：MedsController.Spawn —— 游戏刚用自身 animationSpeed 设过基线，我们在此基础上乘倍率与手术技能补偿。
/// 范围：只处理本地玩家（IsYourPlayer）。
/// </summary>
internal class MedAnimatorSpeedPatch : ModulePatch
{
    private const float MinScale = 0.1f;
    private const float MaxScale = 10f;

    protected override MethodBase GetTargetMethod()
    {
        return AccessTools.Method(
                   typeof(Player.MedsController),
                   nameof(Player.MedsController.Spawn),
                   new[] { typeof(float), typeof(Il2CppSystem.Action) })
               ?? throw new InvalidOperationException(
                   "[DirectReload] Player.MedsController.Spawn(float, Il2CppSystem.Action) not found — game version mismatch?");
    }

    [PatchPostfix]
    private static void Postfix(Player.MedsController __instance, float animationSpeed)
    {
        if (!Plugin.EnableMedAnimSync.Value)
        {
            return;
        }

        try
        {
            var player = __instance._player;
            if (player == null || !player.IsYourPlayer)
            {
                return; // bot / 远端玩家的控制器不参与
            }

            var scale = Plugin.MedAnimSpeedScale.Value;
            if (scale < MinScale)
            {
                scale = MinScale;
            }
            else if (scale > MaxScale)
            {
                scale = MaxScale;
            }

            if (Math.Abs(scale - 1f) < 0.001f)
            {
                return; // 1.0 = 原版，不写
            }

            var target = animationSpeed * scale;
            if (animationSpeed <= 0.01f)
            {
                target = scale;
            }

            target *= SkillRatio(player, __instance.Item);

            __instance.FirearmsAnimator?.SetAnimationSpeed(target);

            if (Plugin.DebugLog.Value)
            {
                Plugin.Log.LogInfo(
                    $"[DirectReload] MedAnim: {__instance.Item?.StringTemplateId} " +
                    $"animator speed {animationSpeed:0.000} -> {target:0.000} " +
                    $"(x{scale:0.00}, skillRatio {target / (scale * (animationSpeed <= 0.01f ? 1f : animationSpeed)):0.000})");
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.LogWarning($"[DirectReload] MedAnim animator speed apply failed: {ex.Message}");
        }
    }

    /// <summary>
    /// 手术技能的时长补偿比值：(1+s)/(1+s/100)，仅对能治黑肢的手术包生效。
    /// </summary>
    private static float SkillRatio(Player player, Item? item)
    {
        try
        {
            var meds = Il2CppCompat.TryCast<Meds>(item);
            if (meds == null || meds.HealthEffectsComponent == null)
            {
                return 1f;
            }

            if (!meds.HealthEffectsComponent.AffectsAny(new[] { EDamageEffectType.DestroyedPart }))
            {
                return 1f; // 非手术包：时长不含技能项
            }

            var skills = player.Skills;
            if (skills == null)
            {
                return 1f;
            }

            var bonus = skills.SurgerySpeed.Value;
            if (bonus <= 0f)
            {
                return 1f; // 读不到 / 0 级：不补偿
            }

            if (bonus > 0.5f)
            {
                bonus = 0.5f;
            }

            return (1f + bonus) / (1f + bonus / 100f);
        }
        catch
        {
            return 1f;
        }
    }
}
