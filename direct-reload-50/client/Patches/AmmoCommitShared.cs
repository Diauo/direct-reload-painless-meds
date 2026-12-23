using System;
using System.Collections.Generic;
using System.Linq;
using EFT;
using EFT.InventoryLogic;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using SPTushonka.Reflection.Il2Cpp;

namespace RZDirectReload.Client.Patches;

/// <summary>
/// 装填 / 补膛共享提交逻辑 — SPT 5.0 IL2CPP 版（强类型）。
/// Fika 的物品 ID 序列在客户端与宿主之间锁步同步：
///   · 客户端：使用原生 controller 作为 ID 生成器，每次 SplitResult 成功后记录 ResultItem.Id；
///   · 宿主镜像：通过原生 IL2CPP 类型 <see cref="SplitOperationDescriptor.SplitIdGenerator"/>
///     按客户端顺序强制生成相同 MongoID（零 IL2CPP 接口注入风险）。
/// 弹药堆按物品 ID 排序，保证两端选取顺序完全确定。
///
/// Credit: the "every successful commit must send its envelope, including an empty created-ID
/// list" rule was adopted from txvicious's reviewed companion packet (GitHub issue #1, MIT) —
/// https://github.com/Diauo/direct-reload-painless-meds/issues/1 . See ACKNOWLEDGEMENTS.md.
/// </summary>
internal static class AmmoCommit
{
    internal readonly struct DirectLoadResult
    {
        public DirectLoadResult(int requested, int available, int loaded, string? error)
        {
            Requested = requested;
            Available = available;
            Loaded = loaded;
            Error = error;
        }

        public int Requested { get; }
        public int Available { get; }
        public int Loaded { get; }
        public string? Error { get; }
        public bool Failed => Error != null;
    }

    /// <summary>
    /// 跨端 ID 对齐跟踪器（纯托管辅助 + 原生 SplitIdGenerator）：
    ///   · 客户端模式（createdIdsSink != null）：始终透传 controller，Split 成功后记录 ResultItem.Id；
    ///   · 宿主镜像模式（forcedIds != null）：每次需要新建 ID 时构造原生 SplitIdGenerator(new MongoID(raw))。
    /// </summary>
    internal sealed class CommitIdTracker
    {
        private readonly InventoryController _controller;
        private readonly List<string>? _sink;
        private readonly IReadOnlyList<string>? _forcedIds;
        private int _index;
        private bool _exhaustWarned;

        internal CommitIdTracker(
            InventoryController controller,
            List<string>? createdIdsSink,
            IReadOnlyList<string>? forcedIds)
        {
            _controller = controller;
            _sink = createdIdsSink;
            _forcedIds = forcedIds;
        }

        internal IDatabaseIdGenerator DefaultGenerator => _controller.Cast<IDatabaseIdGenerator>();

        /// <summary>仅在即将执行会消费 1 个新 ID 的 Split 操作前调用。</summary>
        internal IDatabaseIdGenerator NextForSplit()
        {
            if (_forcedIds != null && _forcedIds.Count > 0)
            {
                if (_index < _forcedIds.Count)
                {
                    var raw = _forcedIds[_index++];
                    try
                    {
                        return new SplitOperationDescriptor.SplitIdGenerator(new MongoID(raw))
                            .Cast<IDatabaseIdGenerator>();
                    }
                    catch (Exception ex)
                    {
                        SoftcoreReloadPatch.Dbg($"forced id parse failed ({raw}): {ex.Message}");
                    }
                }
                else if (!_exhaustWarned)
                {
                    _exhaustWarned = true;
                    Plugin.Log.LogWarning(
                        "[DirectReload] host mirror: forced id list exhausted — falling back to random ids (possible drift)");
                }
            }

            return DefaultGenerator;
        }

        /// <summary>客户端：若本次操作实际产生了 SplitResult，记录其新建物品 ID。</summary>
        internal void RecordIfSplit(IItemOperationResult? operation)
        {
            if (_sink == null || operation == null)
            {
                return;
            }

            var split = Il2CppCompat.TryCast<SplitResult>(operation);
            var createdId = split?.ResultItem?.Id;
            if (!string.IsNullOrEmpty(createdId))
            {
                _sink.Add(createdId);
            }
        }
    }

    /// <summary>
    /// Begin / Succeed 必须成对：只要 Begin 把事件登记进 InventoryController.ActiveEvents，
    /// 之后无论发生什么都必须再发一次 Succeed。漏发会让事件永久残留导致 PlayerIsBusyError。
    /// </summary>
    internal static void RaiseBeginSucceed(InventoryController controller, IItemOperationResult operation)
    {
        var owner = controller.Cast<IItemOwner>();
        try
        {
            operation.RaiseEvents(owner, CommandStatus.Begin);
        }
        catch (Exception ex)
        {
            Plugin.Log.LogWarning($"[DirectReload] event Begin raise failed: {ex.Message}");
        }

        try
        {
            operation.RaiseEvents(owner, CommandStatus.Succeed);
        }
        catch (Exception ex)
        {
            Plugin.Log.LogWarning(
                $"[DirectReload] event Succeed raise failed (active event may remain): {ex.Message}");
        }
    }

    /// <summary>可触及的兼容弹药堆（原生同源 FastAccessSlots + 腰带所在的手环槽），按物品 ID 排序保证跨端确定性。
    /// 兼容链 = 弹匣可装 ∧ 武器枪膛可接纳。</summary>
    internal static List<Ammo> FindReachablePiles(InventoryController controller, Magazine magazine, Weapon? weapon = null)
    {
        var il2cppPiles = new Il2CppSystem.Collections.Generic.List<Ammo>();
        var slots = BuildReachableSlots(controller);

        Il2CppSystem.Predicate<Ammo> predicate = new Func<Ammo, bool>(ammo =>
            ammo != null
            && ammo.StackObjectsCount > 0
            && controller.Examined(ammo)
            && ammo.CheckAction(null).Succeeded
            && magazine.CheckCompatibility(ammo)
            && WeaponAccepts(weapon, ammo));

        controller.GetAcceptableItemsNonAlloc(
            slots,
            il2cppPiles.Cast<Il2CppSystem.Collections.Generic.IList<Ammo>>(),
            predicate,
            null);

        var piles = new List<Ammo>(il2cppPiles.Count);
        for (int i = 0; i < il2cppPiles.Count; i++)
        {
            var ammo = il2cppPiles[i];
            if (ammo != null)
            {
                piles.Add(ammo);
            }
        }

        piles.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
        return piles;
    }

    /// <summary>可触及槽位 = 游戏原生 FastAccessSlots + 手环槽 ArmBand（BeltSlot 腰带占用此槽）。</summary>
    private static Il2CppStructArray<EquipmentSlot> BuildReachableSlots(InventoryController controller)
    {
        var wanted = new List<EquipmentSlot>();
        var baseSlots = Inventory.FastAccessSlots;
        if (baseSlots != null)
        {
            for (int i = 0; i < baseSlots.Length; i++)
            {
                var slot = baseSlots[i];
                if (!wanted.Contains(slot))
                {
                    wanted.Add(slot);
                }
            }
        }

        if (!wanted.Contains(EquipmentSlot.ArmBand))
        {
            wanted.Add(EquipmentSlot.ArmBand);
        }

        var equipment = controller.Inventory.Equipment;
        var reachable = new List<EquipmentSlot>(wanted.Count);
        foreach (var slot in wanted)
        {
            try
            {
                if (equipment.GetSlot(slot) != null)
                {
                    reachable.Add(slot);
                }
            }
            catch
            {
                // 当前装备无此槽 → 跳过
            }
        }

        return new Il2CppStructArray<EquipmentSlot>(reachable.ToArray());
    }

    internal static int CountLiveRounds(List<Ammo> piles)
    {
        var total = 0;
        foreach (var ammo in piles)
        {
            if (ammo != null && ammo.StackObjectsCount > 0 && ammo.CurrentAddress != null)
            {
                total += ammo.StackObjectsCount;
            }
        }

        return total;
    }

    /// <summary>批量装填弹匣：按优先级计算取量，反向入匣保证优先弹药位于栈顶（最先击发）。</summary>
    internal static DirectLoadResult FillMagazine(
        InventoryController controller,
        Magazine magazine,
        List<Ammo> sourcePiles,
        int maxLoad,
        CommitIdTracker? idTracker = null)
    {
        var livePiles = new List<Ammo>();
        var available = 0;
        foreach (var ammo in sourcePiles)
        {
            if (ammo == null || ammo.StackObjectsCount <= 0 || ammo.CurrentAddress == null)
            {
                continue;
            }

            livePiles.Add(ammo);
            available += ammo.StackObjectsCount;
        }

        var space = Math.Max(0, magazine.MaxCount - magazine.Count);
        var requested = Math.Min(space, maxLoad);
        if (requested <= 0 || available <= 0)
        {
            return new DirectLoadResult(requested, available, 0, null);
        }

        var beforeAll = magazine.Count;

        // 1) 按优先级计算取量计划
        var plan = new List<(Ammo Pile, int Take)>();
        var remaining = requested;
        foreach (var ammo in livePiles)
        {
            if (remaining <= 0)
            {
                break;
            }

            var take = Math.Min(remaining, ammo.StackObjectsCount);
            if (take > 0)
            {
                plan.Add((ammo, take));
                remaining -= take;
            }
        }

        // 2) 反向执行装填（低优先级先入匣 = 堆底；优先弹药最后入匣 = 堆顶）
        var step = 0;
        for (var p = plan.Count - 1; p >= 0; p--)
        {
            var (pile, take) = plan[p];
            var remainingTake = take;
            while (remainingTake > 0)
            {
                var beforeStep = magazine.Count;
                var loadOp = LoadStack(controller, magazine, pile, remainingTake, idTracker, out var loadError, out var moved);

                if (loadOp == null || loadError != null)
                {
                    return new DirectLoadResult(
                        requested,
                        available,
                        magazine.Count - beforeAll,
                        $"LoadStack step {step} failed: {loadError ?? "unknown error"}");
                }

                RaiseBeginSucceed(controller, loadOp);

                if (moved <= 0 || magazine.Count - beforeStep != moved)
                {
                    return new DirectLoadResult(
                        requested,
                        available,
                        magazine.Count - beforeAll,
                        $"LoadStack step {step} expected {moved} rounds but magazine changed by {magazine.Count - beforeStep}");
                }

                step++;
                remainingTake -= moved;
            }
        }

        return new DirectLoadResult(requested, available, magazine.Count - beforeAll, null);
    }

    /// <summary>
    /// 单次批量装填：同型顶部弹堆可合时 Merge / TransferExact，否则整堆 Move 或 SplitExact 分段。
    /// </summary>
    private static IItemOperationResult? LoadStack(
        InventoryController controller,
        Magazine magazine,
        Ammo pile,
        int count,
        CommitIdTracker? idTracker,
        out string? error,
        out int moved)
    {
        moved = count;
        error = null;

        var top = Il2CppCompat.TryCast<Ammo>(magazine.Cartridges.Last);
        if (top != null && top.TemplateId.ToString() == pile.TemplateId.ToString() && top.IsUsed == pile.IsUsed)
        {
            var mergeCount = Math.Min(count, Math.Max(0, top.StackMaxSize - top.StackObjectsCount));
            if (mergeCount > 0)
            {
                if (mergeCount == pile.StackObjectsCount)
                {
                    var merge = ItemManipulator.Merge(pile, top, controller, simulate: false);
                    if (merge.Succeeded)
                    {
                        moved = mergeCount;
                        return merge.Value.Cast<IItemOperationResult>();
                    }
                }
                else
                {
                    var transfer = ItemManipulator.TransferExact(pile, mergeCount, top, controller, simulate: false);
                    if (transfer.Succeeded)
                    {
                        moved = mergeCount;
                        return transfer.Value.Cast<IItemOperationResult>();
                    }
                }
            }
        }

        var address = magazine.Cartridges.CreateItemAddress();
        if (count == pile.StackObjectsCount)
        {
            var move = ItemManipulator.Move(pile, address, controller, simulate: false);
            if (move.Succeeded)
            {
                return move.Value.Cast<IItemOperationResult>();
            }

            error = move.Error?.ToString();
            return null;
        }

        var idGenerator = idTracker != null ? idTracker.NextForSplit() : controller.Cast<IDatabaseIdGenerator>();
        var split = ItemManipulator.SplitExact(pile, count, address, controller, idGenerator, simulate: false);
        if (split.Succeeded)
        {
            var op = split.Value.Cast<IItemOperationResult>();
            idTracker?.RecordIfSplit(op);
            return op;
        }

        error = split.Error?.ToString();
        return null;
    }

    /// <summary>
    /// 卸空弹匣：把弹匣内所有弹药堆依序移回装备容器（口袋/弹挂/背包）。
    /// </summary>
    internal static string? UnloadMagazine(InventoryController controller, Magazine magazine)
    {
        var moved = new List<IItemOperationResult>();
        var rolledBack = false;
        string? error = null;

        try
        {
            var targets = Il2CppConversions.AsIl2CppEnumerable<CompoundItem>(controller.Inventory.Equipment);
            var guard = 0;
            while (magazine.Cartridges.Count > 0 && guard++ < 64)
            {
                var ammo = Il2CppCompat.TryCast<Ammo>(magazine.Cartridges.Last);
                if (ammo == null)
                {
                    break;
                }

                var stackSize = SafeStackCount(ammo);

                var found = ItemManipulator.QuickFindAppropriatePlace(
                    ammo,
                    controller,
                    targets,
                    ItemManipulator.EMoveItemOrder.UnloadAmmo,
                    simulate: false);

                if (found.Failed)
                {
                    // 回滚必须后进先出（LIFO），防止弹堆顺序被打乱
                    for (var i = moved.Count - 1; i >= 0; i--)
                    {
                        try
                        {
                            moved[i].RollBack();
                        }
                        catch
                        {
                            // ignore
                        }
                    }

                    rolledBack = true;
                    error = found.Error?.ToString() ?? "no place for unloaded ammo";
                    break;
                }

                moved.Add(found.Value);
                SoftcoreReloadPatch.Dbg($"unload: moved a stack of {stackSize}");
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }

        if (!rolledBack && moved.Count > 0)
        {
            try
            {
                foreach (var op in moved)
                {
                    RaiseBeginSucceed(controller, op);
                }

                magazine.RaiseRefreshEvent();
            }
            catch (Exception ex)
            {
                SoftcoreReloadPatch.Dbg($"unload: event raise failed: {ex.Message}");
            }
        }

        return error;
    }

    private static int SafeStackCount(Ammo ammo)
    {
        try
        {
            return ammo.StackObjectsCount;
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>动画后补上膛（复刻原版空弹匣路径）：弹匣 -1、膛内 +1。两端各自本地执行（ID 对齐）。</summary>
    internal static void ChamberRound(
        Weapon weapon,
        InventoryController controller,
        Magazine magazine,
        CommitIdTracker? idTracker = null)
    {
        try
        {
            if (!weapon.HasChambers)
            {
                return;
            }

            var chamber = weapon.Chambers[0];
            if (chamber == null || chamber.ContainedItem != null || magazine.Count <= 0)
            {
                return;
            }

            var top = Il2CppCompat.TryCast<Ammo>(magazine.Cartridges.Last);
            if (top == null || top.StackObjectsCount <= 0)
            {
                return;
            }

            // 仅当顶部弹堆 > 1 发时 ApplySingleItemToAddress 才会 Split 并消费 1 个新 ID；
            // 仅剩 1 发时走 Move（不消费 ID），避免宿主镜像错位消耗 forcedId。
            var willSplit = top.StackObjectsCount > 1;
            var idGenerator = willSplit && idTracker != null
                ? idTracker.NextForSplit()
                : controller.Cast<IDatabaseIdGenerator>();

            var split = ItemManipulator.ApplySingleItemToAddress(
                top,
                idGenerator,
                controller,
                chamber.CreateItemAddress());
            if (split.Failed)
            {
                SoftcoreReloadPatch.Dbg($"chamber round failed: {split.Error}");
                return;
            }

            idTracker?.RecordIfSplit(split.Value);
            RaiseBeginSucceed(controller, split.Value);

            SoftcoreReloadPatch.Dbg(
                $"chambered after reload: mag={magazine.Count}/{magazine.MaxCount}, chamber={weapon.ChamberAmmoCount}");
        }
        catch (Exception ex)
        {
            Plugin.Log.LogError($"[DirectReload] Post-reload chambering failed: {ex}");
        }
    }

    /// <summary>
    /// 按选择快照排序取弹顺序（双端一致性硬约束）：
    ///   ① Explicit 模式：目标模板优先；
    ///   ② 穿深降序；
    ///   ③ itemId 字符串升序（决定性兜底）。
    /// </summary>
    internal static List<Ammo> OrderPiles(List<Ammo> piles, AmmoSelectionSnapshot selection)
    {
        var ordered = new List<Ammo>(piles);
        bool explicitMode = selection.Mode == AmmoSelectionMode.Explicit
                            && !string.IsNullOrEmpty(selection.TemplateId);

        ordered.Sort((a, b) =>
        {
            if (explicitMode)
            {
                bool aTarget = a.TemplateId.ToString() == selection.TemplateId;
                bool bTarget = b.TemplateId.ToString() == selection.TemplateId;
                if (aTarget != bTarget)
                {
                    return aTarget ? -1 : 1;
                }
            }

            int pen = b.PenetrationPower.CompareTo(a.PenetrationPower);
            if (pen != 0)
            {
                return pen;
            }

            return string.CompareOrdinal(a.Id, b.Id);
        });

        return ordered;
    }

    /// <summary>武器-弹药兼容（与官方装填预检一致：以枪膛口径为准）。异常时按允许处理。</summary>
    internal static bool WeaponAccepts(Weapon? weapon, Ammo ammo)
    {
        try
        {
            return weapon == null
                || !weapon.HasChambers
                || weapon.Chambers.Length == 0
                || ItemFilterExtension.CanAccept(weapon.Chambers[0].Cast<IContainer>(), ammo);
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// 卸空旧弹 → 重新取堆 → 按选择排序 → 填满弹匣 → 补膛 → 记录最后使用（客户端回调与 Fika 宿主镜像共用）。
    /// </summary>
    internal static DirectLoadResult CommitAfterReload(
        InventoryController controller,
        Magazine magazine,
        Weapon weapon,
        string stage,
        AmmoSelectionSnapshot selection,
        List<string>? createdIdsSink = null,
        IReadOnlyList<string>? forcedIds = null)
    {
        var idTracker = (createdIdsSink != null || (forcedIds != null && forcedIds.Count > 0))
            ? new CommitIdTracker(controller, createdIdsSink, forcedIds)
            : null;

        // 1) 先卸空弹匣：退出全部旧弹药
        var unloadError = UnloadMagazine(controller, magazine);
        if (unloadError != null)
        {
            SoftcoreReloadPatch.Dbg($"{stage}: magazine unload failed: {unloadError}");
            return new DirectLoadResult(0, 0, 0, $"magazine unload failed: {unloadError}");
        }

        // 2) 再按选择顺序填满（弹匣现在为空，容量即整匣）
        var piles = FindReachablePiles(controller, magazine, weapon);
        var ordered = OrderPiles(piles, selection);

        var firstLive = ordered.FirstOrDefault(
            a => a != null && a.StackObjectsCount > 0 && a.CurrentAddress != null);

        var result = FillMagazine(controller, magazine, ordered, int.MaxValue, idTracker);
        SoftcoreReloadPatch.LogDirectLoad(stage, magazine, result);
        if (result.Failed)
        {
            return result;
        }

        if (result.Loaded > 0 && firstLive != null)
        {
            AmmoSelectionState.MarkLastUsed(firstLive);
        }

        ChamberRound(weapon, controller, magazine, idTracker);
        return result;
    }
}
