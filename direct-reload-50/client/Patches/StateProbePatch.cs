using System;
using System.Reflection;
using EFT;
using EFT.InventoryLogic;
using HarmonyLib;
using SPTushonka.Reflection.Patching;

namespace RZDirectReload.Client.Patches;

/// <summary>
/// 诊断辅助（SPT 5.0 IL2CPP）：钩住 SearchController.GetObserverItemState，打印观察状态判定。
/// 仅在 DebugLog 开启时输出。
/// </summary>
internal class StateProbePatch : ModulePatch
{
    protected override MethodBase GetTargetMethod()
    {
        return AccessTools.Method(typeof(SearchController), nameof(SearchController.GetObserverItemState))
               ?? throw new InvalidOperationException("SearchController.GetObserverItemState not found");
    }

    [PatchPostfix]
    private static void Postfix(Item item, ItemAddress address, EObserverItemState __result)
    {
        if (!Plugin.DebugLog.Value)
        {
            return;
        }

        string containerInfo;
        try
        {
            var container = address?.Container;
            containerInfo = container == null
                ? "null"
                : $"{Il2CppCompat.TypeName(container)}({container.ID})";
        }
        catch
        {
            containerInfo = "?";
        }

        Plugin.Log.LogInfo(
            $"[DirectReload] DBG: probe: GetObserverItemState(item={item?.Name}({item?.Id}), " +
            $"addrContainer={containerInfo}) => {__result}");
    }
}

internal static class StateIdentityProbe
{
    /// <summary>打印控制器/搜索控制器的身份关系与地址链校验（仅调试）。</summary>
    internal static void Run(InventoryController controller, Item item, ItemAddress? magazineSlot, ItemAddress? freeAddress)
    {
        if (!Plugin.DebugLog.Value)
        {
            return;
        }

        try
        {
            var sc = controller.SearchController;
            Plugin.Log.LogInfo(
                $"[DirectReload] DBG: ident: controller={Il2CppCompat.TypeName(controller, fullName: true)}, " +
                $"scType={Il2CppCompat.TypeName(sc, fullName: true)}");

            var owner = magazineSlot?.GetOwnerOrNull();
            Plugin.Log.LogInfo($"[DirectReload] DBG: ident: addrOwner={Il2CppCompat.TypeName(owner, fullName: true)}");

            var baseSc = Il2CppCompat.TryCast<SearchController>(sc);
            if (baseSc != null)
            {
                if (magazineSlot != null)
                {
                    var changedSlot = baseSc.TryFindChangedContainer(magazineSlot, out var ch1);
                    Plugin.Log.LogInfo(
                        $"[DirectReload] DBG: ident: TryFindChangedContainer(magSlot)={changedSlot}, " +
                        $"changed={ch1?.GetIl2CppType().Name ?? "null"}");
                }

                if (freeAddress != null)
                {
                    var changedFree = baseSc.TryFindChangedContainer(freeAddress, out var ch2);
                    Plugin.Log.LogInfo(
                        $"[DirectReload] DBG: ident: TryFindChangedContainer(freeAddr)={changedFree}, " +
                        $"changed={ch2?.GetIl2CppType().Name ?? "null"}");
                }
            }

            if (freeAddress != null && sc != null)
            {
                var stateFree = sc.GetObserverItemState(item, freeAddress);
                var knownFree = sc.IsItemKnown(item, freeAddress);
                Plugin.Log.LogInfo($"[DirectReload] DBG: ident: stateAtFree={stateFree}, knownAtFree={knownFree}");
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.LogInfo($"[DirectReload] DBG: ident probe failed: {ex.Message}");
        }
    }
}
