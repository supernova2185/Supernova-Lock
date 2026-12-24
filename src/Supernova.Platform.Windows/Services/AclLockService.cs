using Supernova.Platform.Windows.Files;
using Supernova.Core.Models;
using Supernova.Core.Stores;
using Supernova.Platform.Windows.Acl;
using Supernova.Platform.Windows.Vault;

namespace Supernova.Platform.Windows.Services;

/// <summary>
/// 基于 ACL 的原位锁：计时锁（F2，拒绝读取）与只读（F3，拒绝写入 / 删除 / 新建）。
/// 防呆准则：
/// 1) 数据不搬移，只改 ACL —— 任何失败都不会导致数据丢失；
/// 2) 加锁前备份 ACL，撤销失败时可用备份精确还原；
/// 3) 托盘定时扫描到期项，重启后继续，命令行可手动触发；
/// 4) 非 NTFS 分区直接拒绝，不做无效加锁。
/// </summary>
public sealed class AclLockService
{
    private readonly LedgerStore _store;

    private Ledger _ledger;

    public AclLockService(LedgerStore store)
    {
        _store = store;
        _ledger = _store.Load().Ledger;
    }

    public Ledger Ledger => _ledger;

    public IReadOnlyList<ProtectedItem> Items => _ledger.Items;

    public void Refresh() => _ledger = _store.Load().Ledger;

    /// <summary>
    /// 原位加锁。<paramref name="mode"/> 为 <see cref="ProtectMode.Timer"/> 时必须给出晚于当前的到期时间；
    /// 为 <see cref="ProtectMode.ReadOnly"/> 时无需到期时间（一直保持只读直到手动解除）。
    /// </summary>
    public Task<OperationResult> LockAsync(
        string path,
        ProtectMode mode,
        DateTimeOffset? unlockAt = null,
        string? note = null)
    {
        using var lease = _store.Enter();
        ProtectedItem? changed = null;
        try
        {
            _ledger = _store.RequireHealthy();
            var full = Normalize(path);
            var validation = Validate(full, mode, unlockAt);
            if (validation is not null)
            {
                return Task.FromResult(OperationResult.Fail(validation));
            }

            if (!AclService.IsSupported(full))
            {
                return Task.FromResult(OperationResult.Fail("该分区不支持 ACL（仅 NTFS 支持），此保护方式不可用"));
            }

            PathGuard.CheckTarget(full, _ledger, _store.DataDirectory);
            var isDirectory = Directory.Exists(full);
            var item = new ProtectedItem
            {
                OriginalPath = full,
                Kind = isDirectory ? ItemKind.Directory : ItemKind.File,
                Mode = mode,
                State = LockState.Locked,
                UnlockAt = unlockAt?.ToString("O"),
                Note = note,
            };

            item.ObjectId = PathGuard.Identity(full);
            AclService.Prepare(item, full);
            item.Begin("lock");
            _ledger.Items.Add(item);
            _store.Save(_ledger);
            changed = item;
            SaveRecovery(item);
            AclService.Transition(item, full, false);
            item.State = LockState.Locked;
            item.Pending = null;
            _store.Save(_ledger);

            var message = mode == ProtectMode.Timer
                ? $"已上计时锁：{Path.GetFileName(full)}（{unlockAt:MM-dd HH:mm} 自动解锁）"
                : $"已设为只读：{Path.GetFileName(full)}（可浏览，不可改 / 删 / 增）";
            return Task.FromResult(OperationResult.Ok(message, item));
        }
        catch (Exception e)
        {
            if (changed != null)
            {
                var rollback = UnlockInternal(changed, "已撤销未完成的加锁");
                return Task.FromResult(OperationResult.Fail($"加锁失败：{e.Message}。{rollback.Message}"));
            }
            var friendly = e is UnauthorizedAccessException or IOException
                ? $"权限不足或目标被占用：{e.Message}"
                : e.Message;
            return Task.FromResult(OperationResult.Fail($"加锁失败：{friendly}"));
        }
    }

    /// <summary>立即解锁（计时锁不等到期 / 只读恢复可写）。</summary>
    public Task<OperationResult> UnlockAsync(string id)
    {
        using var lease = _store.Enter();
        _ledger = _store.RequireHealthy();
        var item = _ledger.Find(id);
        if (item is null)
        {
            return Task.FromResult(OperationResult.Fail("账本中找不到该条目"));
        }

        return Task.FromResult(UnlockInternal(item, "已手动解锁"));
    }

    /// <summary>修改计时锁到期时间。</summary>
    public Task<OperationResult> ExtendAsync(string id, DateTimeOffset unlockAt)
    {
        using var lease = _store.Enter();
        _ledger = _store.RequireHealthy();
        var item = _ledger.Find(id);
        if (item is null)
        {
            return Task.FromResult(OperationResult.Fail("账本中找不到该条目"));
        }

        if (item.Mode != ProtectMode.Timer || unlockAt <= DateTimeOffset.Now)
        {
            return Task.FromResult(OperationResult.Fail("到期时间必须晚于当前时间"));
        }

        item.UnlockAt = unlockAt.ToString("O");
        item.Touch();
        _store.Save(_ledger);
        return Task.FromResult(OperationResult.Ok($"到期时间已改为 {unlockAt:MM-dd HH:mm}", item));
    }

    /// <summary>
    /// 到期扫描：解锁所有已到点的计时锁（只读锁不受影响）。
    /// 由应用级定时器和命令行调用。中断时保留记录以便重试。
    /// </summary>
    public Task<IReadOnlyList<string>> UnlockExpiredAsync(DateTimeOffset? now = null)
    {
        using var lease = _store.Enter();
        _ledger = _store.RequireHealthy();
        var current = now ?? DateTimeOffset.Now;
        var messages = new List<string>();

        foreach (var pending in _ledger.Items.Where(i => (i.Mode is ProtectMode.Timer or ProtectMode.ReadOnly)
                     && i.State == LockState.Migrating && (i.Pending?.StartsWith("unlock:") == true ||
                         i.Pending?.StartsWith("lock:") == true)).ToList())
        {
            var replay = UnlockInternal(_ledger.Find(pending.Id)!, "已恢复中断前的权限");
            messages.Add((replay.Success ? "✅ " : "❌ ") + replay.Message);
        }

        foreach (var item in _ledger.Items
                     .Where(i => i.Mode == ProtectMode.Timer && i.State == LockState.Locked)
                     .ToList())
        {
            var unlockAt = ParseUnlockAt(item.UnlockAt);
            if (unlockAt is null)
            {
                messages.Add("❌ 到期时间无效，需核对后手动解除");
                continue;
            }

            if (unlockAt > current)
            {
                continue;
            }

            var result = UnlockInternal(_ledger.Find(item.Id)!, $"已到点解锁：{item.OriginalPath}");
            messages.Add((result.Success ? "✅ " : "❌ ") + result.Message);
        }

        return Task.FromResult<IReadOnlyList<string>>(messages);
    }

    private OperationResult UnlockInternal(ProtectedItem item, string successMessage)
    {
        try
        {
            if (item.Mode is not (ProtectMode.Timer or ProtectMode.ReadOnly))
                throw new IOException("该项不是原位锁");
            PathGuard.CheckTarget(item.OriginalPath, _ledger, _store.DataDirectory, item.Id);
            PathGuard.Verify(item, item.OriginalPath);
            item.Begin("unlock");
            _store.Save(_ledger);
            AclService.Transition(item, item.OriginalPath, true);
            RemoveRecovery(item);
            _ledger.Items.Remove(item);
            _store.Save(_ledger);
            return OperationResult.Ok(successMessage, item);
        }
        catch (Exception e)
        {
            _ledger = _store.Load().Ledger;
            return OperationResult.Fail($"解锁失败，已保留恢复信息：{e.Message}", item);
        }
    }

    private string RecoveryPath(ProtectedItem item) =>
        Path.Combine(_store.DataDirectory, "acl-recovery", item.Id + ".json");

    private void SaveRecovery(ProtectedItem item)
    {
        var path = RecoveryPath(item);
        PathGuard.CheckChain(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        System.Text.Json.JsonSerializer.Serialize(file, item);
        file.Flush(true);
    }

    private void RemoveRecovery(ProtectedItem item)
    {
        var path = RecoveryPath(item);
        PathGuard.CheckChain(path);
        if (!File.Exists(path)) return;
        var record = System.Text.Json.JsonSerializer.Deserialize<ProtectedItem>(File.ReadAllText(path));
        if (record?.Id != item.Id || record.ObjectId != item.ObjectId ||
            record.OriginalPath != item.OriginalPath || record.AclBackup != item.AclBackup ||
            record.AppliedAcl != item.AppliedAcl) throw new IOException("权限恢复副本不匹配，已保留");
        File.Delete(path);
    }

    private string? Validate(string path, ProtectMode mode, DateTimeOffset? unlockAt)
    {
        if (mode is not (ProtectMode.Timer or ProtectMode.ReadOnly))
        {
            return "该模式不支持原位锁定";
        }

        if (!File.Exists(path) && !Directory.Exists(path))
        {
            return "路径不存在";
        }

        if (mode == ProtectMode.Timer && unlockAt is null)
        {
            return "计时锁必须指定到期时间";
        }

        if (unlockAt is not null && unlockAt <= DateTimeOffset.Now)
        {
            return "到期时间必须晚于当前时间";
        }

        if (path.Split(Path.DirectorySeparatorChar).Contains(VaultLayout.ContainerName, StringComparer.OrdinalIgnoreCase))
        {
            return "保险库内部对象不可再次保护";
        }

        if (_ledger.Items.Any(i => string.Equals(i.OriginalPath, path, StringComparison.OrdinalIgnoreCase)))
        {
            return "该对象已在保护列表中";
        }

        var root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root)
            || string.Equals(Path.GetDirectoryName(path.TrimEnd('\\')), root, StringComparison.OrdinalIgnoreCase))
        {
            return "磁盘根目录下的对象不参与保护（避免破坏盘符结构）";
        }

        return null;
    }

    private static DateTimeOffset? ParseUnlockAt(string? value)
        => DateTimeOffset.TryParse(value, out var parsed) ? parsed : null;

    private static string Normalize(string path)
        => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
}
