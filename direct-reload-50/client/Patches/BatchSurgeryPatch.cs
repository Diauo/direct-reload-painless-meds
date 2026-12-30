using System;
using System.Reflection;
using EFT;
using EFT.HealthSystem;
using EFT.InventoryLogic;
using HarmonyLib;
using SPTushonka.Reflection.Patching;

namespace RZDirectReload.Client.Patches;

/// <summary>
/// 批量手术 — SPT 5.0 IL2CPP 版（强类型，纯战局非泛型挂载）。
/// 目标：EFT.Player.MedsController.Spawn(float, Il2CppSystem.Action)
///   （不碰泛型基类 BaseHealthController&lt;T&gt;.TryGetBodyPartToApply，避免 IL2CPP 泛型共享体
///     把仓库 OfflineHealthController 转发到 ActiveHealthController.Effect 元数据导致 0xC0000005 崩溃）。
/// 机制：本地玩家在战局中拉出手术包（且存在黑肢、耐久 &gt; 1）时挂 BodyPartRestoredEvent 恢复链；
/// 首个肢体恢复完成 → 一次性同步恢复所有剩余黑肢
/// （每个消耗 1 点耐久，先恢复再回读 IsBodyPartDestroyed，确认治好才扣）。
///
/// 耐久校验/退款思路参考：Kirisame dish (kirisamepositive) — RZMedTiming (MIT)
///   https://github.com/WYYQWQ1/SPT-RZMedTiming
/// </summary>
internal class BatchSurgeryPatch : ModulePatch
{
    /// <summary>手术包模板（CMS / Surv12 / Sanitar）</summary>
    private static readonly string[] SurgicalKitIds =
    {
        "5d02778e86f774203e7dedbe", // CMS
        "5d02797c86f774203f38e30a", // Surv12
        "5e99735686f7744bfc4af32c", // Sanitar's kit
    };

    private static PlayerHealthController? _controller;
    private static Meds? _kit;

    // IL2CPP 委托必须缓存同一实例，否则 remove_BodyPartRestoredEvent 无法匹配到之前的原生包装！
    private static readonly Il2CppSystem.Action<EBodyPart, ValueStruct> RestoredDelegate =
        new Action<EBodyPart, ValueStruct>(OnBodyPartRestored);

    // ── 手术中断判定（用于「取消退耐久」）────────────────────────
    private static float _armedResource = -1f;
    private static int _restoredInOp;
    private static bool _triggered;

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
    private static void Postfix(Player.MedsController __instance)
    {
        if (!Plugin.EnableBatchSurgery.Value)
        {
            return;
        }

        var player = __instance._player;
        if (player == null || !player.IsYourPlayer)
        {
            return; // 仅处理本地玩家，防止 AI bot / 远端玩家覆盖状态
        }

        var playerHealth = Il2CppCompat.TryCast<PlayerHealthController>(player.ActiveHealthController);
        if (playerHealth == null)
        {
            return;
        }

        var medical = Il2CppCompat.TryCast<Meds>(__instance.Item);
        if (medical == null || medical.MedKitComponent == null)
        {
            return;
        }

        if (!IsSurgicalKit(medical.StringTemplateId))
        {
            return;
        }

        // Surv12 也可以治骨折：若当前没有任何黑肢，不进入批量手术状态
        if (!HasAnyDestroyedBodyPart(playerHealth))
        {
            return;
        }

        // 耐久太少（<=1）时不做批量（留 1 点给当前这次手术）
        if (medical.MedKitComponent.HpResource <= 1)
        {
            return;
        }

        if (Plugin.DebugLog.Value)
        {
            Plugin.Log.LogInfo($"[DirectReload] Batch surgery armed (kit resource: {medical.MedKitComponent.HpResource})");
        }

        if (_controller != null && !Il2CppCompat.Same(_controller, playerHealth))
        {
            try
            {
                _controller.remove_BodyPartRestoredEvent(RestoredDelegate);
            }
            catch
            {
                // ignore
            }
        }

        _controller = playerHealth;
        _kit = medical;
        _armedResource = medical.MedKitComponent.HpResource;
        _restoredInOp = 0;
        _triggered = false;
        playerHealth.remove_BodyPartRestoredEvent(RestoredDelegate);
        playerHealth.add_BodyPartRestoredEvent(RestoredDelegate);
    }

    /// <summary>第一个肢体恢复完成 → 一次性恢复所有剩余黑肢（同步完成，无排队）</summary>
    private static void OnBodyPartRestored(EBodyPart body, ValueStruct health)
    {
        var controller = _controller;
        var kit = _kit;
        if (controller == null || kit?.MedKitComponent == null)
        {
            return;
        }

        // 摘钩：本次一次性处理所有肢体（内部恢复触发的事件不再回调，防止重入）
        controller.remove_BodyPartRestoredEvent(RestoredDelegate);
        _triggered = true;

        var penalty = GetSurgeryPenalty(kit);
        var restoredCount = 0;
        var medKit = kit.MedKitComponent;

        var realParts = HealthHelper.RealBodyParts;
        for (int i = 0; i < realParts.Count; i++)
        {
            var part = realParts[i];
            var before = medKit.HpResource;
            if (before < 2f)
            {
                if (Plugin.DebugLog.Value)
                {
                    Plugin.Log.LogInfo("[DirectReload] Batch surgery stopped: not enough resource");
                }

                break;
            }

            if (!controller.IsBodyPartDestroyed(part))
            {
                continue;
            }

            bool ok;
            try
            {
                ok = controller.RestoreBodyPart(part, penalty);
            }
            catch (Exception ex)
            {
                medKit.HpResource = before;
                Plugin.Log.LogError($"[DirectReload] Batch surgery: {part} threw -> resource kept at {before}: {ex.Message}");
                continue;
            }

            // 关键：以「回读」为准，而不是以返回值为准。
            var stillDestroyed = true;
            try
            {
                stillDestroyed = controller.IsBodyPartDestroyed(part);
            }
            catch
            {
                // 回读失败按「没恢复」处理，宁可少扣也不白扣
            }

            if (ok && !stillDestroyed)
            {
                medKit.HpResource = before - 1f;
                restoredCount++;
                _restoredInOp++;
                RefreshKit(medKit);

                if (Plugin.DebugLog.Value)
                {
                    Plugin.Log.LogInfo($"[DirectReload] Batch surgery: restored {part}, resource {before} -> {medKit.HpResource}");
                }
            }
            else
            {
                medKit.HpResource = before;

                if (Plugin.DebugLog.Value)
                {
                    Plugin.Log.LogWarning(
                        $"[DirectReload] Batch surgery: {part} NOT committed (ok={ok}, stillDestroyed={stillDestroyed}) -> resource kept at {before}");
                }
            }
        }

        if (Plugin.DebugLog.Value)
        {
            Plugin.Log.LogInfo($"[DirectReload] Batch surgery complete: {restoredCount} limb(s) restored, resource left {medKit.HpResource}");
        }
    }

    /// <summary>
    /// 操作收尾（正常完成 / 控制器销毁）：若本次 arm 过、却一个肢体都没治好而耐久已经掉了
    /// （= 被移动或取消打断），按配置退还游戏扣掉的那 1 点。默认关闭 = 原版行为。
    /// </summary>
    internal static void OnOperationTeardown(string reason)
    {
        try
        {
            if (_armedResource < 0)
            {
                return;
            }

            var medKit = _kit?.MedKitComponent;
            if (medKit == null)
            {
                return;
            }

            var now = medKit.HpResource;
            // _triggered 为 true 表示游戏至少已完成首个黑肢恢复（即使只有 1 个黑肢时 _restoredInOp 为 0）
            var healed = _triggered;
            var charged = now < _armedResource;
            var refunded = false;

            if (!healed && charged && Plugin.RefundSurgeryOnCancel.Value)
            {
                medKit.HpResource = now + 1f;
                RefreshKit(medKit);
                refunded = true;
            }

            if (Plugin.DebugLog.Value)
            {
                Plugin.Log.LogInfo(
                    $"[DirectReload] Batch surgery teardown: reason={reason}, armed={_armedResource}, extraRestored={_restoredInOp}, " +
                    $"resourceNow={now}, healed={healed}, charged={charged}, refunded={refunded}");
            }

            if (refunded)
            {
                Plugin.Log.LogInfo("[DirectReload] Batch surgery cancelled before healing — 1 durability refunded");
            }
        }
        catch (Exception ex)
        {
            if (Plugin.DebugLog.Value)
            {
                Plugin.Log.LogWarning($"[DirectReload] Batch surgery teardown failed: {ex.Message}");
            }
        }
        finally
        {
            ResetState();
        }
    }

    /// <summary>清理挂钩与缓存引用（收尾 / 战局切换时调用）。</summary>
    internal static void ResetState()
    {
        if (_controller != null)
        {
            try
            {
                _controller.remove_BodyPartRestoredEvent(RestoredDelegate);
            }
            catch
            {
                // ignore
            }
        }

        _controller = null;
        _kit = null;
        _armedResource = -1f;
        _restoredInOp = 0;
        _triggered = false;
    }

    private static bool HasAnyDestroyedBodyPart(PlayerHealthController controller)
    {
        var realParts = HealthHelper.RealBodyParts;
        for (int i = 0; i < realParts.Count; i++)
        {
            if (controller.IsBodyPartDestroyed(realParts[i]))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>耐久变动后让库存 UI 立即刷新。</summary>
    private static void RefreshKit(MedKitComponent medKit)
    {
        try
        {
            medKit.Item?.RaiseRefreshEvent();
        }
        catch
        {
            // UI 刷新失败不影响手术本身
        }
    }

    /// <summary>读取手术包的"手术后保留比例"（与服务端模板一致：100/100 = 无惩罚）</summary>
    private static float GetSurgeryPenalty(Meds kit)
    {
        try
        {
            var effects = kit.HealthEffectsComponent?.DamageEffects;
            if (effects != null
                && effects.TryGetValue(EDamageEffectType.DestroyedPart, out var effect)
                && effect != null)
            {
                var min = (float)effect.HealthPenaltyMin;
                var max = (float)effect.HealthPenaltyMax;
                if (max > 0f || min > 0f)
                {
                    return UnityEngine.Random.Range(min, max) / 100f;
                }
            }
        }
        catch
        {
            // 读取失败时退回 1f（完全保留）
        }

        return 1f;
    }

    private static bool IsSurgicalKit(string templateId)
    {
        foreach (var id in SurgicalKitIds)
        {
            if (id == templateId)
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// 手术操作的收尾钩子：Finish（操作正常/取消结束）与 MedsController.Destroy（控制器销毁兜底）。
/// 两者均非泛型、无共享函数体、未被内联，且仅响应本地玩家。
/// </summary>
internal class SurgicalOperationFinishPatch : ModulePatch
{
    protected override MethodBase GetTargetMethod()
    {
        return AccessTools.Method(typeof(Player.MedsController.MedsInHandsOperation), nameof(Player.MedsController.MedsInHandsOperation.Finish))
               ?? throw new InvalidOperationException(
                   "[DirectReload] MedsInHandsOperation.Finish not found — game version mismatch?");
    }

    [PatchPrefix]
    private static void Prefix(Player.MedsController.MedsInHandsOperation __instance)
    {
        var player = __instance?._controller?._player;
        if (player == null || !player.IsYourPlayer)
        {
            return;
        }

        BatchSurgeryPatch.OnOperationTeardown("finish");
    }
}

internal class SurgicalControllerDestroyPatch : ModulePatch
{
    protected override MethodBase GetTargetMethod()
    {
        return AccessTools.Method(typeof(Player.MedsController), nameof(Player.MedsController.Destroy))
               ?? throw new InvalidOperationException(
                   "[DirectReload] Player.MedsController.Destroy not found — game version mismatch?");
    }

    [PatchPrefix]
    private static void Prefix(Player.MedsController __instance)
    {
        var player = __instance?._player;
        if (player == null || !player.IsYourPlayer)
        {
            return;
        }

        BatchSurgeryPatch.OnOperationTeardown("destroy");
    }
}
