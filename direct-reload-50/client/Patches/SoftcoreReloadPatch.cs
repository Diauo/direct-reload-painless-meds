using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Comfort.Common;
using EFT;
using EFT.Communications;
using EFT.InventoryLogic;
using EFT.Settings;
using HarmonyLib;
using RZDirectReload.Client.Fika;
using RZDirectReload.Client.Inputs;
using SPTushonka.Reflection.Patching;

namespace RZDirectReload.Client.Patches;

/// <summary>
/// 潜行者式装填 — SPT 5.0 IL2CPP 版（强类型）。
/// 目标：EFT.FirearmHandsInputTranslator.ReloadExternalMagazine(Weapon, bool)
/// 覆盖模式：ExternalMagazine + EXWIRS；纯弹仓武器保持原版。
///
/// 两段式输入：
///   · 轮盘关闭 → 现役行为（按下即装）；
///   · 轮盘开启 → 按下只挂起；轻按（松开 &lt; 阈值）= 直装；长按（≥ 阈值）= 弹药选择轮盘（只选不装）；
///   · tap 后仍须交原版的情况 → 一次性护栏 + 缓存方法转发（防前缀重入）。
/// </summary>
internal class SoftcoreReloadPatch : ModulePatch
{
    private static MethodBase? _targetMethod;

    /// <summary>转发原版时的一次性护栏（防止 Invoke 重入本前缀形成死循环）。</summary>
    [ThreadStatic]
    private static bool _vanillaForward;

    protected override MethodBase GetTargetMethod()
    {
        _targetMethod = AccessTools.Method(
                   typeof(FirearmHandsInputTranslator),
                   "ReloadExternalMagazine",
                   new[] { typeof(Weapon), typeof(bool) })
               ?? throw new InvalidOperationException(
                   "[DirectReload] FirearmHandsInputTranslator.ReloadExternalMagazine not found — game version mismatch?");
        return _targetMethod;
    }

    /// <summary>
    /// 直装适用性判定（与游戏自身的战局内移动规则同一把尺，ItemManipulator.MovePathCheck）：
    ///   ① 武器必须是外置弹匣类（ExternalMagazine / EXWIRS）；
    ///   ② 弹匣所在槽位不是"关键部件"（Required）——内置管仓（Marlin M1894 等）在战局内不可拆；
    ///   ③ 弹匣本体可战局内拆卸（RaidModdable）——转轮（RSH-12 等）不可；
    ///   ④ 无"战局内禁止从槽位移除"组件（CantRemoveFromSlotsDuringRaidComponent）。
    /// 不适用 → 保持原版逐发装填（绝不执行直装的"弹匣拆装舞蹈"）。
    /// </summary>
    internal static bool IsDirectLoadCapable(Weapon weapon)
    {
        try
        {
            if (weapon == null)
            {
                return false;
            }

            if (weapon.ReloadMode != Weapon.EReloadMode.ExternalMagazine
                && weapon.ReloadMode != Weapon.EReloadMode.ExternalMagazineWithInternalReloadSupport)
            {
                return false;
            }

            var magazine = weapon.GetCurrentMagazine();
            if (magazine == null)
            {
                return false;
            }

            var slot = Il2CppCompat.TryCast<Slot>(magazine.Parent?.Container);
            if (slot != null && slot.Required)
            {
                return false;
            }

            var mod = Il2CppCompat.TryCast<Mod>(magazine);
            if (mod != null && !mod.RaidModdable)
            {
                return false;
            }

            if (magazine.GetItemComponent<CantRemoveFromSlotsDuringRaidComponent>() != null)
            {
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            Dbg($"capability check failed ({ex.Message}) → vanilla");
            return false;
        }
    }

    [PatchPrefix]
    private static bool Prefix(FirearmHandsInputTranslator __instance, Weapon weapon, bool quickReload, ref bool __result)
    {
        if (_vanillaForward)
        {
            return true; // 原版转发中：直接放行原版体
        }

        try
        {
            if (!Plugin.EnableDirectLoad.Value)
            {
                Dbg("exit: feature disabled");
                return true;
            }

            if (weapon == null)
            {
                Dbg("exit: weapon null");
                return true;
            }

            if (!IsDirectLoadCapable(weapon))
            {
                Dbg($"exit: not direct-load capable (mode={weapon.ReloadMode}) → vanilla");
                return true;
            }

            if (!Plugin.EnableAmmoWheel.Value)
            {
                Dbg("wheel path: disabled → legacy");
                return TrySoftcoreReload(__instance, weapon, ref __result);
            }

            if (__instance._inventoryController == null)
            {
                Dbg("exit: controller null");
                return true;
            }

            if (weapon.GetCurrentMagazine() == null)
            {
                Dbg("exit: magazine null");
                return true;
            }

            AmmoWheelController.NoteCommand(__instance, weapon);
            Dbg("wheel: command consumed (gesture watcher drives)");
            __result = true;
            return false;
        }
        catch (Exception ex)
        {
            Plugin.Log.LogError($"[DirectReload] Reload prefix failed before takeover; falling back to vanilla: {ex}");
            return true;
        }
    }

    /// <summary>
    /// 轻按路径（以及轮盘关闭时的现役路径）：直装全流程。
    /// </summary>
    /// <returns>true = 应交原版执行（调用方负责转发）；false = 本 mod 已接管 __result。</returns>
    internal static bool TrySoftcoreReload(FirearmHandsInputTranslator instance, Weapon weapon, ref bool __result)
    {
        if (!Plugin.EnableDirectLoad.Value)
        {
            Dbg("exit: feature disabled");
            return true;
        }

        var controller = instance._inventoryController;
        var magazine = weapon.GetCurrentMagazine();
        if (controller == null)
        {
            Dbg("exit: controller null");
            return true;
        }

        if (magazine == null)
        {
            Dbg("exit: magazine null");
            return true;
        }

        if (!IsDirectLoadCapable(weapon))
        {
            Dbg("exit: not direct-load capable (guard) → vanilla");
            return true;
        }

        Dbg($"entered: mag={magazine.Count}/{magazine.MaxCount}, chamber={weapon.ChamberAmmoCount}");

        if (Plugin.DebugLog.Value)
        {
            try
            {
                var sc = controller.SearchController;
                var magState = sc?.GetObserverItemState(magazine, magazine.Parent);
                var magKnown = sc?.IsItemKnown(magazine, magazine.Parent) ?? false;
                var weaponKnown = weapon.Parent != null && (sc?.IsItemKnown(weapon, weapon.Parent) ?? false);
                var examined = controller.Examined(magazine);
                Plugin.Log.LogInfo(
                    $"[DirectReload] DBG: diag: sc={Il2CppCompat.TypeName(sc)}, magState={magState}, magKnown={magKnown}, " +
                    $"weaponKnown={weaponKnown}, magExamined={examined}, " +
                    $"magOwner={Il2CppCompat.TypeName(magazine.Parent?.GetOwner())}");
            }
            catch (Exception dex)
            {
                Plugin.Log.LogInfo($"[DirectReload] DBG: diag failed: {dex.Message}");
            }
        }

        List<Ammo> piles;
        int reachableRounds;
        try
        {
            piles = AmmoCommit.FindReachablePiles(controller, magazine, weapon);
            reachableRounds = AmmoCommit.CountLiveRounds(piles);
        }
        catch (Exception ex)
        {
            Dbg($"exit: reachable ammo scan failed: {ex.Message}");
            return true;
        }

        Dbg($"reachable compatible ammo: piles={piles.Count}, rounds={reachableRounds}");
        if (reachableRounds <= 0)
        {
            return true;
        }

        try
        {
            var hands = instance._controller;
            if (hands == null)
            {
                Dbg("exit: hands controller unavailable");
                return true;
            }

            if (!hands.CanStartReload())
            {
                FailTakeover(
                    ref __result,
                    "Cannot start a reload right now",
                    "当前状态无法开始换弹",
                    "CanStartReload=false");
                return false;
            }

            var freeAddress = FindFreeAddress(controller, magazine);
            Dbg($"temporary magazine address: {(freeAddress == null ? "NULL" : "found")}");
            StateIdentityProbe.Run(controller, magazine, magazine.Parent, freeAddress);

            if (freeAddress == null)
            {
                FailTakeover(
                    ref __result,
                    "No free slot to stow the current magazine — reload not performed",
                    "弹匣没有可用的暂存格，本次装填未执行",
                    "Free up a pocket/rig slot for the current magazine");
                return false;
            }

            var capturedSelection = AmmoSelectionState.Current.Snapshot();

            try
            {
                FikaAmmoSelectionBridge.SendSelection(controller.ID, capturedSelection);
            }
            catch (Exception sex)
            {
                Dbg($"selection send failed: {sex.Message}");
            }

            // 空仓 + 空匣的直装：动画前向弹匣顶部预置 1 发（选中弹药），让原版自己规划上膛与拉机柄动画。
            if (weapon.ChamberAmmoCount == 0 && magazine.Count == 0)
            {
                PreloadSingleRoundForChamber(controller, magazine, capturedSelection, piles);
            }

            Dbg($"calling ReloadMag (mag={magazine.Count}/{magazine.MaxCount})");

            // 物品观察系统：把在途弹匣标记为"临时已知"，动画回调后移除，避免 UnknownItemError。
            var activeSearch = Il2CppCompat.TryCast<ActiveSearchController>(controller.SearchController);
            var tempKnownSet = false;
            if (activeSearch != null)
            {
                try
                {
                    activeSearch.SetItemAsTemporaryKnown(magazine);
                    tempKnownSet = true;
                    Dbg("temporary-known set for stowed magazine");
                }
                catch (Exception tex)
                {
                    Dbg($"SetItemAsTemporaryKnown failed: {tex.Message}");
                }
            }
            else
            {
                Dbg($"search controller is {Il2CppCompat.TypeName(controller.SearchController)} — temporary-known skipped");
            }

            try
            {
                hands.ReloadMag(
                    magazine,
                    freeAddress,
                    (Callback)new Action<IResult>(reloadResult =>
                        HandleReloadFinished(weapon, controller, magazine, reloadResult, capturedSelection)));
            }
            catch
            {
                if (tempKnownSet)
                {
                    TryRemoveTemporaryKnown(activeSearch, magazine);
                }

                throw;
            }

            __result = true;
            return false;
        }
        catch (Exception ex)
        {
            FailTakeover(ref __result, "Direct load flow error", "直接装填流程异常", ex.ToString());
            return false;
        }
    }

    /// <summary>
    /// 空仓空匣直装前预置 1 发到弹匣顶部（选中弹药）：让原版换弹动画自带拉机柄段。
    /// </summary>
    private static void PreloadSingleRoundForChamber(
        InventoryController controller,
        Magazine magazine,
        AmmoSelectionSnapshot selection,
        List<Ammo> piles)
    {
        try
        {
            var ordered = AmmoCommit.OrderPiles(piles, selection);
            var pile = ordered.FirstOrDefault(a => a != null && a.StackObjectsCount > 0 && a.CurrentAddress != null);
            if (pile == null)
            {
                return;
            }

            var load = ItemManipulator.ApplySingleItemToAddress(
                pile,
                controller.Cast<IDatabaseIdGenerator>(),
                controller,
                magazine.Cartridges.CreateItemAddress());
            if (load.Failed)
            {
                Dbg($"preload chamber round failed: {load.Error}");
                return;
            }

            AmmoCommit.RaiseBeginSucceed(controller, load.Value);
            Dbg($"preloaded 1 round for chamber animation (template={pile.TemplateId})");
        }
        catch (Exception ex)
        {
            Dbg($"preload chamber round error: {ex.Message}");
        }
    }

    /// <summary>转发原版（tap 后仍须交原版的情况：如无弹药 → 原版备用弹匣流程）。</summary>
    internal static void ForwardToVanilla(FirearmHandsInputTranslator instance, Weapon weapon, bool quickReload)
    {
        var target = _targetMethod;
        if (target == null || instance == null || weapon == null)
        {
            return;
        }

        _vanillaForward = true;
        try
        {
            Dbg("forwarding reload to vanilla");
            target.Invoke(instance, new object[] { weapon, quickReload });
        }
        catch (Exception ex)
        {
            Plugin.Log.LogError($"[DirectReload] vanilla reload forward failed: {ex}");
        }
        finally
        {
            _vanillaForward = false;
        }
    }

    /// <summary>动画完成后的收尾：共享提交逻辑补填弹匣并补膛（Fika 会话下同步给宿主镜像）。</summary>
    private static void HandleReloadFinished(
        Weapon weapon,
        InventoryController controller,
        Magazine magazine,
        IResult? reloadResult,
        AmmoSelectionSnapshot capturedSelection)
    {
        try
        {
            if (reloadResult == null || reloadResult.Failed)
            {
                var detail = reloadResult?.Error ?? "ReloadMag callback returned null";
                NotifyReloadFailure("Reload transaction failed", "换弹事务失败", detail);
                return;
            }

            var createdIds = new List<string>();
            var result = AmmoCommit.CommitAfterReload(controller, magazine, weapon, "post-animation", capturedSelection, createdIds);
            if (result.Failed)
            {
                NotifyReloadFailure("Direct load after the animation failed", "动画完成后的装填失败", result.Error);
            }
            else
            {
                try
                {
                    FikaAmmoSelectionBridge.SendIds(controller.ID, createdIds);
                }
                catch (Exception sex)
                {
                    Dbg($"ids send failed: {sex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            NotifyReloadFailure("Reload callback error", "换弹回调异常", ex.ToString());
        }
        finally
        {
            TryRemoveTemporaryKnown(Il2CppCompat.TryCast<ActiveSearchController>(controller.SearchController), magazine);
        }
    }

    /// <summary>移除"临时已知"标记（事务/动画结束后调用；未设置时无害）。</summary>
    private static void TryRemoveTemporaryKnown(ActiveSearchController? activeSearch, Magazine magazine)
    {
        if (activeSearch == null)
        {
            return;
        }

        try
        {
            activeSearch.RemoveItemFromTemporaryKnown(magazine);
            Dbg("temporary-known removed");
        }
        catch (Exception ex)
        {
            Dbg($"RemoveItemFromTemporaryKnown failed: {ex.Message}");
        }
    }

    /// <summary>
    /// 原版同款临时落点搜索：GetPrioritizedGridsForUnloadedObject（仅 弹挂 + 口袋），
    /// 逐网格 FindLocationForItem(弹匣)，取面积最小的非空落点。
    /// </summary>
    private static GridItemAddress? FindFreeAddress(InventoryController controller, Magazine magazine)
    {
        try
        {
            var equipment = controller.Inventory.Equipment;
            GridItemAddress? best = null;
            var bestArea = int.MaxValue;
            var candidateCount = 0;

            var grids = Il2CppCompat.Enumerate(
                InventoryEquipmentExtension.GetPrioritizedGridsForUnloadedObject(equipment, false));
            foreach (var grid in grids)
            {
                if (grid == null)
                {
                    continue;
                }

                candidateCount++;
                var location = grid.FindLocationForItem(magazine);
                if (location == null)
                {
                    continue;
                }

                var area = grid.GridWidth * grid.GridHeight;
                if (Plugin.DebugLog.Value)
                {
                    Plugin.Log.LogInfo(
                        $"[DirectReload] DBG: drop candidate #{candidateCount}: " +
                        $"parent={grid.ParentItem?.Name ?? "?"}, area={area}");
                }

                if (area < bestArea)
                {
                    bestArea = area;
                    best = location;
                }
            }

            Dbg($"drop-off candidates checked: {candidateCount}, picked={best != null}");
            return best;
        }
        catch (Exception ex)
        {
            Dbg($"FindFreeAddress failed: {ex.Message}");
            return null;
        }
    }

    private static void FailTakeover(ref bool result, string reasonEn, string reasonZh, string? detail = null)
    {
        result = true;
        NotifyReloadFailure(reasonEn, reasonZh, detail);
    }

    /// <summary>
    /// 仅在已确认可触及位置存在兼容弹药之后调用。
    /// 通知文本按游戏界面语言自动本地化（中文界面 → 中文；其他 → 英文）。
    /// </summary>
    internal static void NotifyReloadFailure(string reasonEn, string reasonZh, string? detail = null)
    {
        Plugin.Log.LogWarning(
            $"[DirectReload] Direct reload failed: {reasonEn}" +
            (string.IsNullOrEmpty(detail) ? string.Empty : $" | {detail}"));

        if (!Plugin.EnableReloadFailureNotification.Value)
        {
            return;
        }

        try
        {
            var message = IsChineseGameLanguage()
                ? $"装填失败：{reasonZh}"
                : $"Reload failed: {reasonEn}";
            NotificationManager.DisplaySingletonWarningNotification(message);
        }
        catch (Exception ex)
        {
            Plugin.Log.LogError($"[DirectReload] Failed to display reload notification: {ex}");
        }
    }

    /// <summary>游戏界面语言是否为中文（"ch"）。读取失败时回退英文。</summary>
    private static bool IsChineseGameLanguage()
    {
        try
        {
            var language = Singleton<SettingsManager>.Instance?.Game?.Settings?.Language?.Value;
            return string.Equals(language, "ch", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    internal static void LogDirectLoad(string stage, Magazine magazine, AmmoCommit.DirectLoadResult result)
    {
        Dbg(
            $"{stage}: requested={result.Requested}, available={result.Available}, " +
            $"loaded={result.Loaded}, mag={magazine.Count}/{magazine.MaxCount}, error={result.Error ?? "none"}");
    }

    internal static void Dbg(string message)
    {
        if (Plugin.DebugLog.Value)
        {
            Plugin.Log.LogInfo($"[DirectReload] DBG: {message}");
        }
    }
}
