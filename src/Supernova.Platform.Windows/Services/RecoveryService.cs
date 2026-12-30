using Supernova.Core.Models;
using Supernova.Core.Stores;
using Supernova.Platform.Windows.Files;
using Supernova.Platform.Windows.Vault;

namespace Supernova.Platform.Windows.Services;

/// <summary>图形界面、单条和批量恢复共用的逐项恢复入口。</summary>
public sealed class RecoveryService(LedgerStore store)
{
    /// <summary>只解除指定对象的保护。传入预览记录时拒绝已变化的目标。</summary>
    public async Task<OperationResult> RestoreAsync(string id, ProtectedItem? preview = null)
    {
        try
        {
            using var lease = store.Enter();
            var item = store.RequireHealthy().Find(id);
            if (item == null) return OperationResult.Fail("未找到记录");
            if (preview != null && System.Text.Json.JsonSerializer.Serialize(preview) !=
                System.Text.Json.JsonSerializer.Serialize(item))
                return OperationResult.Fail("预览后记录发生变化，请重新核对");
            return item.Mode switch
            {
                ProtectMode.Timer or ProtectMode.ReadOnly =>
                    await new AclLockService(store).UnlockAsync(id).ConfigureAwait(false),
                ProtectMode.Hidden or ProtectMode.HiddenLocked or ProtectMode.Password =>
                    await new VaultService(store).RestoreAsync(id).ConfigureAwait(false),
                _ => OperationResult.Fail("未知模式，请人工核对")
            };
        }
        catch (Exception ex) { return OperationResult.Fail(ex.Message); }
    }

    /// <summary>只读核对历史记录。调用方预览与确认后，持锁重验才可提交。</summary>
    public static string ReviewLegacy(LedgerStore store, Ledger ledger, ProtectedItem item)
    {
        PathGuard.CheckTarget(item.OriginalPath, ledger, store.DataDirectory, item.Id);
        if (item.State is LockState.Failed or LockState.Migrating) throw new IOException("异常记录需人工核对");
        var path = item.OriginalPath;
        if (item.Mode is ProtectMode.Hidden or ProtectMode.HiddenLocked or ProtectMode.Password)
        {
            PathGuard.CheckLayout(item);
            bool original = File.Exists(path) || Directory.Exists(path);
            if (original == (File.Exists(item.VaultPath) || Directory.Exists(item.VaultPath)) ||
                original != (item.Mode == ProtectMode.Password && item.State == LockState.Unlocked))
                throw new IOException("旧记录位置不一致");
            if (!original) path = item.VaultPath!;
            var manifest = VaultLayout.GetManifestPath(item.VaultPath!);
            PathGuard.CheckChain(manifest);
            item.LegacyManifest = true;
            if (File.ReadAllText(manifest) != VaultManifest.FromItem(item).ToJson())
                throw new IOException("清单归属不明确");
        }
        if (item.Mode is ProtectMode.Timer or ProtectMode.ReadOnly or ProtectMode.HiddenLocked)
            Acl.AclService.VerifyLegacy(item, path);
        if ((item.Kind == ItemKind.Directory) != Directory.Exists(path)) throw new IOException("对象类型冲突");
        var identity = PathGuard.Identity(path);
        if (item.ObjectId != null && item.ObjectId != identity) throw new IOException("核对后对象发生变化");
        item.ObjectId = identity;
        return path;
    }

    /// <summary>只接受位置、身份、名称和模式完整匹配的清单。重建项仅用于取回原始数据。</summary>
    public static ProtectedItem InspectManifest(string file)
    {
        file = Path.GetFullPath(file);
        PathGuard.CheckChain(file);
        var m = VaultManifest.TryRead(file) ?? throw new IOException("无法读取清单");
        if (!Guid.TryParseExact(m.Id, "D", out _) || !Path.IsPathFullyQualified(m.OriginalPath) ||
            m.Mode is not (ProtectMode.Hidden or ProtectMode.Password or ProtectMode.HiddenLocked) ||
            m.Name != Path.GetFileName(m.OriginalPath) || !DateTimeOffset.TryParse(m.CreatedAt, out _))
            throw new IOException("清单字段不完整");
        var vault = VaultLayout.GetVaultPath(m.OriginalPath, m.Id);
        if (!string.Equals(file, VaultLayout.GetManifestPath(vault), StringComparison.OrdinalIgnoreCase) ||
            !Enum.IsDefined(m.Kind) || !(m.Kind == ItemKind.Directory ? Directory.Exists(vault) : File.Exists(vault)) ||
            File.Exists(m.OriginalPath) || Directory.Exists(m.OriginalPath))
            throw new IOException("清单位置、内容类型或原位冲突");
        if (m.Mode == ProtectMode.HiddenLocked) throw new IOException("缺少 ACL 基线，仅列出待人工核对");
        var item = new ProtectedItem
        {
            Id = m.Id, Kind = m.Kind, Mode = m.Mode, ObjectId = m.ObjectId,
            OriginalPath = m.OriginalPath, VaultPath = vault, CreatedAt = m.CreatedAt,
            TriggerPath = m.Mode == ProtectMode.Password ? VaultLayout.GetTriggerPath(m.OriginalPath) : null,
            State = LockState.Failed, Note = ProtectedItem.RecoveryNote
        };
        PathGuard.CheckLayout(item);
        PathGuard.Verify(item, vault);
        if (File.ReadAllText(file) != VaultManifest.FromItem(item).ToJson()) throw new IOException("清单需要人工核对");
        return item;
    }
}
