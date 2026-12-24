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
/// 3) 「到点必解锁」不依赖软件是否在运行：启动时、心跳时与 CLI 都会做一次到期扫描；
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
        try
        {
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

            // 先备份 ACL，再改 ACL，最后落账本：任一步失败都不会留下「锁着但没记录」的状态
            item.AclBackup = Convert.ToBase64String(AclService.Backup(full));

            if (mode == ProtectMode.Timer)
            {
                AclService.DenyRead(full);
            }
            else
            {
                // 单文件先叠一层只读属性（必须在拒绝写入之前设置，否则自己也会被挡住）：
                // ACL 的「拒绝删除」可能被父目录的「删除子项」权限绕过，
                // 而 Windows 的删除接口对带只读属性的文件一律拒绝（弱防护下这层足够）
                if (!isDirectory)
                {
                    var attributes = File.GetAttributes(full);
                    item.OriginalAttributes = (int)attributes;
                    File.SetAttributes(full, attributes | FileAttributes.ReadOnly);
                }

                AclService.DenyWrite(full);
            }

            _ledger.Items.Add(item);
            _store.Save(_ledger);

            var message = mode == ProtectMode.Timer
                ? $"已上计时锁：{Path.GetFileName(full)}（{unlockAt:MM-dd HH:mm} 自动解锁）"
                : $"已设为只读：{Path.GetFileName(full)}（可浏览，不可改 / 删 / 增）";
            return Task.FromResult(OperationResult.Ok(message, item));
        }
        catch (Exception e)
        {
            var friendly = e is UnauthorizedAccessException or IOException
                ? $"权限不足或目标被占用：{e.Message}"
                : e.Message;
            return Task.FromResult(OperationResult.Fail($"加锁失败（数据未被改动）：{friendly}"));
        }
    }

    /// <summary>立即解锁（计时锁不等到期 / 只读恢复可写）。</summary>
    public Task<OperationResult> UnlockAsync(string id)
    {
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
        var item = _ledger.Find(id);
        if (item is null)
        {
            return Task.FromResult(OperationResult.Fail("账本中找不到该条目"));
        }

        if (unlockAt <= DateTimeOffset.Now)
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
    /// 软件启动、托盘心跳、CLI 都要调用它，保证「到点必解锁」不依赖任何常驻进程。
    /// </summary>
    public Task<IReadOnlyList<string>> UnlockExpiredAsync(DateTimeOffset? now = null)
    {
        var current = now ?? DateTimeOffset.Now;
        var messages = new List<string>();

        foreach (var item in _ledger.Items
                     .Where(i => i.Mode == ProtectMode.Timer && i.State == LockState.Locked)
                     .ToList())
        {
            var unlockAt = ParseUnlockAt(item.UnlockAt);
            if (unlockAt is null)
            {
                // 到期时间损坏：宁可解锁也不让用户被永久锁住
                var recovered = UnlockInternal(item, "到期时间无法解析，已按防呆策略解锁");
                messages.Add((recovered.Success ? "✅ " : "❌ ") + recovered.Message);
                continue;
            }

            if (unlockAt > current)
            {
                continue;
            }

            var result = UnlockInternal(item, $"已到点解锁：{item.OriginalPath}");
            messages.Add((result.Success ? "✅ " : "❌ ") + result.Message);
        }

        if (messages.Count > 0)
        {
            _store.Save(_ledger);
        }

        return Task.FromResult<IReadOnlyList<string>>(messages);
    }

    private OperationResult UnlockInternal(ProtectedItem item, string successMessage)
    {
        try
        {
            if (!File.Exists(item.OriginalPath) && !Directory.Exists(item.OriginalPath))
            {
                _ledger.Items.Remove(item);
                _store.Save(_ledger);
                return OperationResult.Ok($"目标已不存在，条目已清理：{item.OriginalPath}", item);
            }

            AclService.RevokeDeny(item.OriginalPath);
            RestoreAttributes(item);

            // 兜底：撤销失效时用加锁前的备份精确还原
            if (AclService.IsDenied(item.OriginalPath) && !string.IsNullOrEmpty(item.AclBackup))
            {
                AclService.Restore(item.OriginalPath, Convert.FromBase64String(item.AclBackup));
            }

            item.AclBackup = null;
            item.OriginalAttributes = null;
            _ledger.Items.Remove(item);
            _store.Save(_ledger);
            return OperationResult.Ok(successMessage, item);
        }
        catch (Exception e)
        {
            item.State = LockState.Failed;
            item.LastError = e.Message;
            item.Touch();
            return OperationResult.Fail($"解锁失败（可用 snv unlock --id {item.Id} 重试）：{e.Message}", item);
        }
    }

    private static void RestoreAttributes(ProtectedItem item)
    {
        if (item.OriginalAttributes is null || !File.Exists(item.OriginalPath))
        {
            return;
        }

        try
        {
            File.SetAttributes(item.OriginalPath, (FileAttributes)item.OriginalAttributes.Value);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 属性还原失败不影响访问权限恢复，忽略
        }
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

        if (path.Contains(VaultLayout.ContainerName, StringComparison.OrdinalIgnoreCase))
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
