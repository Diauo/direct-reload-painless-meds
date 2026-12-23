using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Il2CppInterop.Runtime;
using RZDirectReload.Client.Patches;

namespace RZDirectReload.Client.Fika;

/// <summary>
/// Fika 选择同步桥（零编译依赖，全反射；SPT 5.0 / Fika 3.0.0 适配）：
///   · 客户端：换弹开始瞬间把「本轮选择」发给宿主（在 ReloadMag 之前，同一通道有序）；
///   · 宿主：惰性注册接收器，按玩家存储选择；镜像提交时取用（缺失 → 跳过，绝不幽灵提交）。
///   · Fika 3.0.0（IL2CPP）下网络管理器挂载在 Fika.Core.Main.Utils.FikaGlobals.NetworkManager，
///     而非 Comfort.Common.Singleton&lt;IFikaNetworkManager&gt;（IL2CPP 泛型 Singleton 无法容纳托管接口）。
///   · 每换弹票据 / 空清单提交信封的设计参考 txvicious 的维护包（GitHub issue #1, MIT）；见 ACKNOWLEDGEMENTS.md。
/// 单机 / 无 Fika 时全部为空操作。
/// </summary>
internal static class FikaAmmoSelectionBridge
{
    private sealed class StoredSelection
    {
        internal string? TemplateId;
        internal bool IsAuto;
        internal string? IdsCsv;
    }

    private static readonly Dictionary<string, StoredSelection> _store = new();

    /// <summary>每换弹票据（选择与提交 ID 绑定，隔离重叠换弹）。</summary>
    internal static readonly ReloadTickets Tickets = new();

    private static bool _resolutionDone;
    private static Type? _managerInterfaceType;
    private static PropertyInfo? _globalsNetworkManagerProp;
    private static MethodInfo? _sendDataOpenGeneric;
    private static MethodInfo? _sendDataClosed;
    private static MethodInfo? _registerOpenGeneric;
    private static object? _reliableOrdered;
    private static PropertyInfo? _propOwnerId;
    private static PropertyInfo? _propTemplateId;
    private static PropertyInfo? _propIsAuto;
    private static PropertyInfo? _propIds;

    private static object? _registeredManager;
    private static bool _registerWarned;
    private static bool _sendWarned;

    /// <summary>Fika 管理器接口类型（无 Fika → false）。</summary>
    internal static bool FikaPresent
    {
        get
        {
            EnsureResolution();
            return _managerInterfaceType != null;
        }
    }

    /// <summary>管理器解析节流间隔（秒）：无会话时绝不做每帧扫描（性能红线）。</summary>
    private const float ManagerRetrySeconds = 2f;

    private static float _nextManagerAttempt;

    /// <summary>每帧（Plugin.Update）：宿主侧惰性注册接收器（管理器解析按 ManagerRetrySeconds 节流）。</summary>
    internal static void Tick()
    {
        EnsureResolution();
        if (_managerInterfaceType == null)
        {
            return;
        }

        try
        {
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (now < _nextManagerAttempt)
            {
                return;
            }

            _nextManagerAttempt = now + ManagerRetrySeconds;

            var manager = GetManager();
            if (manager == null)
            {
                _registeredManager = null;
                return;
            }

            if (ReferenceEquals(manager, _registeredManager))
            {
                return;
            }

            _registeredManager = manager;

            if (_registerWarned || !IsServer())
            {
                return; // 仅宿主注册
            }

            var packetType = FikaPacketEmitter.PacketType;
            if (packetType == null || _registerOpenGeneric == null)
            {
                WarnOnce(ref _registerWarned, $"ammo-selection register skipped: {FikaPacketEmitter.Failure ?? "packet type unavailable"}");
                return;
            }

            var register = _registerOpenGeneric.MakeGenericMethod(packetType);
            var handler = typeof(FikaAmmoSelectionBridge)
                .GetMethod(nameof(OnPacketReceivedGeneric), BindingFlags.NonPublic | BindingFlags.Static)!
                .MakeGenericMethod(packetType);
            var actionType = typeof(Action<>).MakeGenericType(packetType);
            var del = Delegate.CreateDelegate(actionType, handler);
            register.Invoke(manager, new object[] { del });
            Plugin.Log.LogInfo("[DirectReload] ammo-selection packet registered on Fika host");
        }
        catch (Exception ex)
        {
            _registerWarned = true;
            Plugin.Log.LogWarning($"[DirectReload] ammo-selection register failed (sync disabled this session): {ex.Message}");
        }
    }

    /// <summary>客户端侧：发送本轮选择（在 hands.ReloadMag 之前调用）。</summary>
    internal static void SendSelection(string ownerId, AmmoSelectionSnapshot selection)
    {
        try
        {
            EnsureResolution();
            if (_managerInterfaceType == null || _sendDataOpenGeneric == null)
            {
                return; // 无 Fika：单机本地路径，无需发送
            }

            if (string.IsNullOrEmpty(ownerId))
            {
                return;
            }

            var isClient = ReadBackendFlag("IsClient");
            if (isClient != true)
            {
                return; // 仅客户端发送（宿主自身玩家为本地提交）
            }

            var packetType = FikaPacketEmitter.PacketType;
            if (packetType == null)
            {
                WarnOnce(ref _sendWarned, $"ammo-selection send skipped: {FikaPacketEmitter.Failure ?? "packet type unavailable"}");
                return;
            }

            var manager = GetManager();
            if (manager == null)
            {
                return;
            }

            var packet = Activator.CreateInstance(packetType);
            if (packet == null)
            {
                return;
            }

            // 开票：本次换弹的选择与随后的提交 ID 共用同一票据键（并发换弹互不混淆）
            ownerId = Tickets.BeginLocal(ownerId);

            _propOwnerId?.SetValue(packet, ownerId);
            _propTemplateId?.SetValue(packet, selection.TemplateId ?? string.Empty);
            _propIsAuto?.SetValue(packet, selection.Mode == AmmoSelectionMode.Auto);

            if (_reliableOrdered == null || _sendDataClosed == null)
            {
                WarnOnce(ref _sendWarned, "ammo-selection send skipped: DeliveryMethod or SendData not resolved");
                return;
            }

            _sendDataClosed.Invoke(manager, new object[] { packet!, _reliableOrdered, false });
        }
        catch (Exception ex)
        {
            WarnOnce(ref _sendWarned, $"ammo-selection send failed (host mirror may fall back to auto): {ex.Message}");
        }
    }

    /// <summary>客户端侧：提交完成后发送本次新建物品 ID 清单（版本化信封；空清单也发——整堆移动不产生新 ID）。</summary>
    internal static void SendIds(string ownerId, IReadOnlyList<string> ids)
    {
        try
        {
            EnsureResolution();
            if (_managerInterfaceType == null || _sendDataOpenGeneric == null)
            {
                return; // 无 Fika：单机无需发送
            }

            if (string.IsNullOrEmpty(ownerId))
            {
                return;
            }

            var isClient = ReadBackendFlag("IsClient");
            if (isClient != true)
            {
                return; // 仅客户端发送
            }

            if (!Tickets.TakeLocal(ownerId, out var ticket))
            {
                WarnOnce(ref _sendWarned, "commit has no matching local reload ticket; not sent");
                return;
            }

            var packetType = FikaPacketEmitter.PacketType;
            if (packetType == null)
            {
                WarnOnce(ref _sendWarned, $"ids send skipped: {FikaPacketEmitter.Failure ?? "packet type unavailable"}");
                return;
            }

            var manager = GetManager();
            if (manager == null)
            {
                return;
            }

            var packet = Activator.CreateInstance(packetType);
            if (packet == null)
            {
                return;
            }

            _propOwnerId?.SetValue(packet, ticket);
            _propTemplateId?.SetValue(packet, string.Empty);
            _propIsAuto?.SetValue(packet, true);
            _propIds?.SetValue(packet, CommitIds.Encode(ids));

            if (_reliableOrdered == null || _sendDataClosed == null)
            {
                return;
            }

            _sendDataClosed.Invoke(manager, new object[] { packet!, _reliableOrdered, false });
        }
        catch (Exception ex)
        {
            WarnOnce(ref _sendWarned, $"ids send failed: {ex.Message}");
        }
    }

    /// <summary>宿主镜像侧：该玩家的 ID 清单是否已到达。</summary>
    internal static bool HasIdsForMirror(string ownerId)
    {
        try
        {
            return !string.IsNullOrEmpty(ownerId)
                   && _store.TryGetValue(ownerId, out var stored)
                   && stored != null
                   && !string.IsNullOrEmpty(stored.IdsCsv);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>宿主镜像侧：取走该玩家的 ID 清单（一次性消费）。</summary>
    internal static bool TakeIdsForMirror(string ownerId, out string? csv)
    {
        csv = null;
        try
        {
            if (!string.IsNullOrEmpty(ownerId)
                && _store.TryGetValue(ownerId, out var stored)
                && stored != null
                && !string.IsNullOrEmpty(stored.IdsCsv))
            {
                csv = stored.IdsCsv;
                stored.IdsCsv = null;
                return true;
            }
        }
        catch
        {
            // ignore
        }

        return false;
    }

    /// <summary>
    /// 宿主镜像侧：从该玩家最近的待定选择开票；返回 false = 没有待定选择票据
    /// （不是本 mod 的直装换弹——原版换弹 / 选择未到达）→ 调用方应完全跳过镜像（绝不幽灵提交）。
    /// </summary>
    internal static bool TryGetForMirror(string ownerId, out AmmoSelectionSnapshot snapshot, out string? ticket)
    {
        snapshot = AmmoSelectionSnapshot.Auto;
        ticket = null;
        try
        {
            if (string.IsNullOrEmpty(ownerId) || !Tickets.PrepareSchedule(ownerId, out var key))
            {
                return false;
            }

            ticket = key;
            if (_store.TryGetValue(key, out var stored) && stored != null)
            {
                snapshot = stored.IsAuto
                    ? AmmoSelectionSnapshot.Auto
                    : new AmmoSelectionSnapshot(AmmoSelectionMode.Explicit, stored.TemplateId);
            }

            return true;
        }
        catch
        {
            if (ticket != null)
            {
                Tickets.Finish(ticket);
                ticket = null;
            }

            return false;
        }
    }

    /// <summary>宿主镜像收尾：票据完成 + 清理存储（镜像协程 finally 调用）。</summary>
    internal static void FinishMirror(string ticket)
    {
        try
        {
            Tickets.Finish(ticket);
            _store.Remove(ticket);
        }
        catch
        {
            // ignore
        }
    }

    /// <summary>战局边界清空（AmmoSelectionState.ResetAll 调用）。</summary>
    internal static void ClearStore()
    {
        try
        {
            _store.Clear();
            Tickets.Clear();
        }
        catch
        {
            // ignore
        }
    }

    // ── 内部 ────────────────────────────────────────────────

    private static void OnPacketReceivedGeneric<T>(T packet)
    {
        try
        {
            if (packet is IRzAmmoSelectionPacket selection)
            {
                var key = selection.OwnerId ?? string.Empty;
                if (key.Length == 0)
                {
                    return;
                }

                if (string.IsNullOrEmpty(selection.Ids))
                {
                    // 选择消息（owner 字段 = 票据键）：新选择顶替孤儿选择（旧票据未排定镜像则清理）
                    var orphan = Tickets.ReceiveSelection(key);
                    if (orphan != null && !Tickets.IsScheduled(orphan))
                    {
                        _store.Remove(orphan);
                    }

                    _store[key] = new StoredSelection
                    {
                        TemplateId = selection.TemplateId,
                        IsAuto = selection.IsAuto,
                    };
                    SoftcoreReloadPatch.Dbg($"selection packet received: key={key}, template={selection.TemplateId}, auto={selection.IsAuto}");
                }
                else
                {
                    // 提交 ID 信封（勿覆盖选择字段）
                    if (!_store.TryGetValue(key, out var stored) || stored == null)
                    {
                        stored = new StoredSelection();
                        _store[key] = stored;
                    }

                    stored.IdsCsv = selection.Ids;
                    SoftcoreReloadPatch.Dbg($"commit ids received: key={key}, payload={selection.Ids}");
                }
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.LogWarning($"[DirectReload] ammo-selection packet handling failed: {ex.Message}");
        }
    }

    private static void EnsureResolution()
    {
        if (_resolutionDone)
        {
            return;
        }

        _resolutionDone = true;

        try
        {
            _managerInterfaceType = FikaPacketEmitter.FindType("Fika.Core.Networking.IFikaNetworkManager");
            if (_managerInterfaceType == null)
            {
                return;
            }

            // Fika 3.0.0（SPT 5.0 IL2CPP）：静态入口为 FikaGlobals.NetworkManager
            var globalsType = FikaPacketEmitter.FindType("Fika.Core.Main.Utils.FikaGlobals");
            _globalsNetworkManagerProp = globalsType?.GetProperty("NetworkManager", BindingFlags.Public | BindingFlags.Static);

            _sendDataOpenGeneric = _managerInterfaceType
                .GetMethods()
                .FirstOrDefault(m => m.Name == "SendData" && m.IsGenericMethodDefinition && m.GetParameters().Length == 3);
            _registerOpenGeneric = _managerInterfaceType
                .GetMethods()
                .FirstOrDefault(m => m.Name == "RegisterPacket" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1);

            var deliveryType = FikaPacketEmitter.FindType("Fika.Core.Networking.LiteNetLib.DeliveryMethod");
            if (deliveryType != null)
            {
                try
                {
                    _reliableOrdered = Enum.Parse(deliveryType, "ReliableOrdered");
                }
                catch
                {
                    _reliableOrdered = null;
                }
            }

            var packetType = FikaPacketEmitter.PacketType;
            if (packetType != null)
            {
                _propOwnerId = packetType.GetProperty("OwnerId", BindingFlags.Public | BindingFlags.Instance);
                _propTemplateId = packetType.GetProperty("TemplateId", BindingFlags.Public | BindingFlags.Instance);
                _propIsAuto = packetType.GetProperty("IsAuto", BindingFlags.Public | BindingFlags.Instance);
                _propIds = packetType.GetProperty("Ids", BindingFlags.Public | BindingFlags.Instance);
                if (_sendDataOpenGeneric != null)
                {
                    _sendDataClosed = _sendDataOpenGeneric.MakeGenericMethod(packetType);
                }
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.LogWarning($"[DirectReload] Fika bridge resolution failed: {ex.Message}");
            _managerInterfaceType = null;
        }
    }

    private static Il2CppSystem.Type? _fikaClientIl2CppType;
    private static Il2CppSystem.Type? _fikaServerIl2CppType;
    private static bool _fallbackTypesResolved;

    private static object? GetManager()
    {
        // 主路径：Fika 3.0.0 静态属性 FikaGlobals.NetworkManager（零场景扫描，无会话时直接返回 null）
        if (_globalsNetworkManagerProp != null)
        {
            try
            {
                var instance = _globalsNetworkManagerProp.GetValue(null);
                if (instance is UnityEngine.Object unityObject)
                {
                    return unityObject != null ? instance : null;
                }

                return instance;
            }
            catch
            {
                return null;
            }
        }

        // 备用路径：仅当 FikaGlobals 不可用时（调用侧已按 2 秒节流）
        try
        {
            if (!_fallbackTypesResolved)
            {
                _fallbackTypesResolved = true;
                var clientType = FikaPacketEmitter.FindType("Fika.Core.Networking.FikaClient");
                var serverType = FikaPacketEmitter.FindType("Fika.Core.Networking.FikaServer");
                if (clientType != null)
                {
                    _fikaClientIl2CppType = Il2CppType.From(clientType, false);
                }

                if (serverType != null)
                {
                    _fikaServerIl2CppType = Il2CppType.From(serverType, false);
                }
            }

            if (_fikaClientIl2CppType != null)
            {
                var found = UnityEngine.Object.FindObjectOfType(_fikaClientIl2CppType);
                if (found != null)
                {
                    return found;
                }
            }

            if (_fikaServerIl2CppType != null)
            {
                var found = UnityEngine.Object.FindObjectOfType(_fikaServerIl2CppType);
                if (found != null)
                {
                    return found;
                }
            }
        }
        catch
        {
            // ignore
        }

        return null;
    }

    private static Func<bool>? _isServerGetter;
    private static Func<bool>? _isClientGetter;
    private static bool _backendPropsResolved;

    private static void EnsureBackendGetters()
    {
        if (_backendPropsResolved)
        {
            return;
        }

        _backendPropsResolved = true;
        try
        {
            var type = FikaPacketEmitter.FindType("Fika.Core.Main.Utils.FikaBackendUtils");
            var serverGet = type?.GetProperty("IsServer", BindingFlags.Public | BindingFlags.Static)?.GetGetMethod(true);
            var clientGet = type?.GetProperty("IsClient", BindingFlags.Public | BindingFlags.Static)?.GetGetMethod(true);
            if (serverGet != null)
            {
                _isServerGetter = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), serverGet);
            }

            if (clientGet != null)
            {
                _isClientGetter = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), clientGet);
            }
        }
        catch
        {
            _isServerGetter = null;
            _isClientGetter = null;
        }
    }

    private static bool? ReadBackendFlag(string propertyName)
    {
        try
        {
            EnsureBackendGetters();
            var getter = propertyName == "IsServer" ? _isServerGetter : _isClientGetter;
            return getter != null ? getter() : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>快速宿主判定（一次编译委托缓存，调用零反射、零装箱、零堆分配）。</summary>
    internal static bool IsServerHost()
    {
        EnsureBackendGetters();
        if (_isServerGetter == null)
        {
            return false;
        }

        try
        {
            return _isServerGetter();
        }
        catch
        {
            return false;
        }
    }

    private static bool IsServer() => IsServerHost();

    private static void WarnOnce(ref bool warned, string message)
    {
        if (warned)
        {
            return;
        }

        warned = true;
        Plugin.Log.LogWarning($"[DirectReload] {message}");
    }
}
