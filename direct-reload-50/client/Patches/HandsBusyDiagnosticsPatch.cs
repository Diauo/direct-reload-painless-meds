using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using EFT;
using EFT.InventoryLogic;
using HarmonyLib;
using SPTushonka.Reflection.Patching;

namespace RZDirectReload.Client.Patches;

/// <summary>
/// 「枪拿不出来 / 装备动画放完枪消失」诊断探针（SPT 5.0 IL2CPP 版）。
/// 只读、不改行为，输出统一前缀 [HandsDiag]，开关 Plugin.HandsDiagLog。
/// </summary>
internal static class HandsDiag
{
    internal static string Ref(Item? item)
    {
        try
        {
            return item == null ? "null" : item.Id;
        }
        catch
        {
            return "?";
        }
    }

    internal static string Describe(Il2CppSystem.Collections.Generic.List<ItemEventArgs>? active, int max = 6)
    {
        if (active == null)
        {
            return "<null>";
        }

        try
        {
            var parts = new List<string>(Math.Min(active.Count, max));
            for (int i = 0; i < active.Count && i < max; i++)
            {
                var e = active[i];
                if (e != null)
                {
                    parts.Add($"{e.GetIl2CppType().Name}:{Ref(e.Item)}");
                }
            }

            return string.Join(" | ", parts);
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
        => AccessTools.Method(typeof(ItemController), nameof(ItemController.ProcessActivity))
           ?? throw new InvalidOperationException("ItemController.ProcessActivity not found");

    [PatchPostfix]
    private static void Postfix(ItemController __instance, ItemEventArgs args)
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
                $"[HandsDiag] ProcessActivity {args.Status} {args.GetIl2CppType().Name} item={HandsDiag.Ref(args.Item)} " +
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
                container = to?.Container?.ID ?? "?";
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

/// <summary>空手探针：Abort 走到 SetEmptyHands 时记录调用栈。</summary>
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
