using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using EFT;
using EFT.InventoryLogic;
using HarmonyLib;
using SPT.Reflection.Patching;

namespace RZDirectReload.Client.Patches;

/// <summary>
/// 「枪拿不出来 / 装备动画放完枪消失」诊断探针。
///
/// 只读、不改行为，三处挂钩正好对应三条失效路径：
///   1) <see cref="InventoryController.ProcessActivity"/> — ActiveEvents 是否残留
///      （Begin 登记了、Succeed 没把对应事件摘掉；残留事件会让 CheckItemAction 返回 PlayerIsBusyError）
///   2) <c>Player.TrySetInHands</c> — 装备请求发出时手上到底压着哪些活动事件
///   3) <c>EFT.Player+AbstractProcess.Abort</c> — 谁把当前手部流程中止了（Abort → DestroyController + SetEmptyHands）
///
/// 输出统一前缀 [HandsDiag]，开关 Plugin.HandsDiagLog（默认开）。
/// 打点策略是「只在非正常状态落笔」，一次换弹最多两三条，不会刷屏。
/// </summary>
internal static class HandsDiag
{
    internal static string Ref(Item? item)
    {
        try
        {
            return item == null ? "null" : item.Id.ToString();
        }
        catch
        {
            return "?";
        }
    }

    internal static string Describe(List<ItemEventArgs>? active, int max = 6)
    {
        if (active == null)
        {
            return "<null>";
        }

        try
        {
            return string.Join(" | ", active.Take(max).Select(e => $"{e.GetType().Name}:{Ref(e.Item)}"));
        }
        catch
        {
            return "?";
        }
    }
}

/// <summary>ActiveEvents 增删探针：集合非空时记录，残留会一直现形。</summary>
internal class HandsDiagProcessActivityPatch : ModulePatch
{
    protected override MethodBase GetTargetMethod()
        => AccessTools.Method(typeof(InventoryController), nameof(InventoryController.ProcessActivity))
           ?? throw new InvalidOperationException("InventoryController.ProcessActivity not found");

    [PatchPostfix]
    private static void Postfix(InventoryController __instance, ItemEventArgs args)
    {
        if (!Plugin.HandsDiagLog.Value || args == null)
        {
            return;
        }

        try
        {
            var active = __instance.ActiveEvents;
            if (active == null || active.Count == 0)
            {
                return;
            }

            Plugin.Log.LogInfo(
                $"[HandsDiag] ProcessActivity {args.Status} {args.GetType().Name} item={HandsDiag.Ref(args.Item)} " +
                $"-> active={active.Count} [{HandsDiag.Describe(active)}]");
        }
        catch (Exception ex)
        {
            Plugin.Log.LogWarning($"[HandsDiag] ProcessActivity probe failed: {ex.Message}");
        }
    }
}

/// <summary>装备请求探针：请求发出时 ActiveEvents 非空 = 这次很可能被 PlayerIsBusyError 拒。</summary>
internal class HandsDiagSetInHandsPatch : ModulePatch
{
    protected override MethodBase GetTargetMethod()
        => AccessTools.Method(typeof(Player), "TrySetInHands")
           ?? throw new InvalidOperationException("Player.TrySetInHands not found");

    [PatchPrefix]
    private static void Prefix(Player __instance, Item item, ItemAddress to)
    {
        if (!Plugin.HandsDiagLog.Value)
        {
            return;
        }

        try
        {
            var active = __instance.InventoryController?.ActiveEvents;
            if (active == null || active.Count == 0)
            {
                return;
            }

            var container = "?";
            try
            {
                container = to?.Container?.ID.ToString() ?? "?";
            }
            catch
            {
                // 地址不可读时保持 "?"
            }

            Plugin.Log.LogWarning(
                $"[HandsDiag] TrySetInHands while busy: want={HandsDiag.Ref(item)} to={container} " +
                $"active={active.Count} [{HandsDiag.Describe(active)}]");
        }
        catch (Exception ex)
        {
            Plugin.Log.LogWarning($"[HandsDiag] TrySetInHands probe failed: {ex.Message}");
        }
    }
}

/// <summary>
/// 空手探针：Abort 最后会走到 SetEmptyHands（DestroyController 之后），
/// 而正常换枪走的是 TrySetLastEquippedWeapon，不会经过这里 ——
/// 所以这里每响一次，就代表玩家被强制变成了空手。
/// 注：直接 patch `Player+AbstractProcess.Abort` 会撞 BadImageFormatException（抽象方法无 IL），故改挂这个具体副作用点。
/// </summary>
internal class HandsDiagEmptyHandsPatch : ModulePatch
{
    protected override MethodBase GetTargetMethod()
        => AccessTools.Method(typeof(Player), "SetEmptyHands")
           ?? throw new InvalidOperationException("Player.SetEmptyHands not found");

    [PatchPrefix]
    private static void Prefix(Player __instance)
    {
        if (!Plugin.HandsDiagLog.Value)
        {
            return;
        }

        try
        {
            var active = __instance.InventoryController?.ActiveEvents;
            var frames = new System.Diagnostics.StackTrace(1, false)
                .GetFrames()
                ?.Take(5)
                .Select(f => f.GetMethod()?.Name)
                .Where(n => !string.IsNullOrEmpty(n));

            Plugin.Log.LogWarning(
                $"[HandsDiag] SetEmptyHands (forced empty hands): active={(active?.Count ?? -1)} " +
                $"callers={string.Join(" <- ", frames ?? Enumerable.Empty<string>())}");
        }
        catch (Exception ex)
        {
            Plugin.Log.LogWarning($"[HandsDiag] SetEmptyHands probe failed: {ex.Message}");
        }
    }
}
