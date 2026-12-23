using System;
using System.Reflection;
using Comfort.Common;
using EFT;
using EFT.InventoryLogic;
using HarmonyLib;
using RZDirectReload.Client.Fika;
using SPTushonka.Reflection.Patching;

namespace RZDirectReload.Client.Patches;

/// <summary>
/// Fika 宿主端镜像提交 — SPT 5.0 IL2CPP 版（兼容 Fika 3.0.0）。
/// 拦截 ObservedFirearmController.ReloadMag，识别软核特征（弹匣本体已在枪上），
/// 等待本票据对应的客户端提交信封后，在宿主副本上执行完全一致的卸弹/填装/补膛与 ID 对齐。
/// </summary>
internal class FikaHostReloadMirrorPatch : ModulePatch
{
    private const string ObservedControllerTypeName =
        "Fika.Core.Main.ObservedClasses.HandsControllers.ObservedFirearmController";

    protected override MethodBase GetTargetMethod()
    {
        var type = AccessTools.TypeByName(ObservedControllerTypeName)
                   ?? throw new InvalidOperationException(
                       "[DirectReload] Fika ObservedFirearmController not found — Fika absent or version mismatch?");

        return AccessTools.Method(
                   type,
                   "ReloadMag",
                   new[] { typeof(Magazine), typeof(ItemAddress), typeof(Callback) })
               ?? throw new InvalidOperationException(
                   "[DirectReload] ObservedFirearmController.ReloadMag not found — Fika version mismatch?");
    }

    [PatchPostfix]
    private static void Postfix(Magazine magazine, ItemAddress itemAddress)
    {
        // 最快早退闸门：关闭功能或非 Fika 宿主（纯联机客户端 / 单机）时零 IL2CPP、零反射立即返回，
        // 避免战局内大量 AI 与远端玩家换弹触发 ObservedFirearmController.ReloadMag 时产生任何帧开销。
        if (!Plugin.EnableDirectLoad.Value || !IsFikaServer())
        {
            return;
        }

        if (magazine == null || magazine.Pointer == IntPtr.Zero)
        {
            return;
        }

        try
        {
            // 软核特征：弹匣本体就在枪上（原版换弹换的是口袋/弹挂里的备用弹匣）。
            var parent = magazine.Parent;
            if (parent == null)
            {
                return;
            }

            var slot = Il2CppCompat.TryCast<Slot>(parent.Container);
            var weapon = Il2CppCompat.TryCast<Weapon>(slot?.ParentItem);
            if (slot == null || weapon == null)
            {
                return;
            }

            var controller = Il2CppCompat.TryCast<InventoryController>(parent.GetOwner());
            if (controller == null)
            {
                SoftcoreReloadPatch.Dbg("host mirror skipped: controller not resolvable from magazine owner");
                return;
            }

            // 宿主自己的玩家不做镜像（其换弹走本地输入路径、已在回调里自行提交）。
            var mainPlayer = Singleton<GameWorld>.Instance?.MainPlayer;
            if (mainPlayer != null && Il2CppCompat.Same(controller, mainPlayer.InventoryController))
            {
                return;
            }

            Plugin.Log.LogInfo($"[DirectReload] host mirror armed: mag={magazine.Id}, weapon={weapon.Id}");

            // 解析该玩家的待定选择票据：没有票据 = 不是本 mod 的直装换弹（原版换弹）→ 不镜像
            var ownerId = controller.ID;
            if (!FikaAmmoSelectionBridge.TryGetForMirror(ownerId, out var selection, out var ticket)
                || ticket == null)
            {
                SoftcoreReloadPatch.Dbg($"host mirror skipped: no pending selection ticket (owner={ownerId})");
                return;
            }

            Plugin.Log.LogInfo(
                $"[DirectReload] host mirror armed (ticket={ticket}): selection=" +
                $"{(selection.Mode == AmmoSelectionMode.Explicit ? selection.TemplateId : "auto")}");
            Plugin.Instance.ScheduleMirrorCommit(controller, weapon, magazine, selection, ticket);
        }
        catch (Exception ex)
        {
            Plugin.Log.LogError($"[DirectReload] Host reload mirror postfix failed: {ex}");
        }
    }

    /// <summary>Fika 宿主判定（复用桥接层一次解析的静态委托缓存，调用零反射零装箱）。</summary>
    internal static bool IsFikaServer() => FikaAmmoSelectionBridge.IsServerHost();
}
