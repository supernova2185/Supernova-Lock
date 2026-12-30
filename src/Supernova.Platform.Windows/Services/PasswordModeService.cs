using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Supernova.Core.Models;
using Supernova.Core.Security;
using Supernova.Core.Stores;
using Supernova.Platform.Windows.Files;
using Supernova.Platform.Windows.Security;
using Supernova.Platform.Windows.Vault;

namespace Supernova.Platform.Windows.Services;

/// <summary>
/// 密码模式（F5）：主密码 / 独立密码校验、临时解锁会话、到期自动回保护与异常自愈。
/// 防呆准则：密码只用于「开门」，绝不作为数据解密密钥 —— 任何情况下 CLI 都能直接还原数据。
/// </summary>
public sealed class PasswordModeService
{
    /// <summary>默认会话时长：5 分钟无操作后自动恢复保护。</summary>
    public static readonly TimeSpan DefaultSessionDuration = TimeSpan.FromMinutes(5);

    private readonly LedgerStore _store;

    private readonly VaultService _vault;

    private readonly MasterPasswordService _master;

    private readonly ISecretProtector _protector;

    private Ledger _ledger;

    public PasswordModeService(LedgerStore store, ISecretProtector? protector = null)
    {
        _store = store;
        _vault = new VaultService(store);
        _master = new MasterPasswordService(store);
        _protector = protector ?? new DpapiSecretProtector();
        _ledger = _store.Load().Ledger;
    }

    public Ledger Ledger => _ledger;

    public IReadOnlyList<ProtectedItem> Items => _ledger.Items;

    public void Refresh()
    {
        _vault.Refresh();
        _ledger = _store.Load().Ledger;
    }

    /// <summary>设置密码保护：独立密码以 DPAPI 加密后入账本，主密码只记录来源。</summary>
    public async Task<OperationResult> ProtectAsync(
        string path,
        PasswordSource source,
        string? password = null,
        string? note = null,
        IProgress<MoveProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        using var lease = _store.Enter();
        _store.RequireHealthy();
        // 主密码可能刚由「主密码设置」窗口写入，先重载避免用旧快照误判
        Refresh();

        string? secret = null;
        if (source == PasswordSource.Independent)
        {
            if (string.IsNullOrWhiteSpace(password))
            {
                return OperationResult.Fail("请输入独立密码");
            }

            secret = Convert.ToBase64String(_protector.Protect(Encoding.UTF8.GetBytes(password)));
        }
        else if (source == PasswordSource.Master)
        {
            if (!MasterPasswordService.IsEnabled(_ledger))
            {
                return OperationResult.Fail("尚未设置主密码，请先在设置中配置主密码");
            }
        }
        else
        {
            return OperationResult.Fail("请选择密码来源");
        }

        var result = await _vault.HideAsync(
            path,
            note: note,
            progress: progress,
            cancellationToken: cancellationToken,
            mode: ProtectMode.Password,
            passwordSource: source,
            secret: secret).ConfigureAwait(false);

        Refresh();
        return result;
    }

    /// <summary>校验密码是否正确（不产生任何磁盘副作用）。</summary>
    public bool Verify(string id, string password)
    {
        // 主密码可能已被恢复码重设或关闭，校验必须用最新账本
        Refresh();
        var item = _ledger.Find(id);
        return item is not null && VerifyCore(item, password);
    }

    /// <summary>基于当前账本中的条目校验，不重载账本（供已有最新引用的流程复用）。</summary>
    private bool VerifyCore(ProtectedItem item, string password)
    {
        if (item.Mode != ProtectMode.Password || string.IsNullOrEmpty(password))
        {
            return false;
        }

        if (item.PasswordSource == PasswordSource.Master)
        {
            return _master.Verify(_ledger, password);
        }

        if (item.PasswordSource == PasswordSource.Independent && !string.IsNullOrWhiteSpace(item.Secret))
        {
            try
            {
                var expected = Encoding.UTF8.GetString(_protector.Unprotect(Convert.FromBase64String(item.Secret)));
                return CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(expected),
                    Encoding.UTF8.GetBytes(password));
            }
            catch (Exception e) when (e is CryptographicException or FormatException)
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>根据触发器路径找到条目 id（只识别本软件写入的触发器）。</summary>
    public string? FindIdByTrigger(string triggerPath)
    {
        var id = TriggerFile.TryReadId(triggerPath);
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        var loaded = _store.Load();
        if (loaded.Problem != null) return null;
        var item = loaded.Ledger.Find(id);
        return item?.Mode == ProtectMode.Password && item.Id == id && item.State == LockState.Locked &&
            item.PasswordSource != PasswordSource.None &&
            string.Equals(item.TriggerPath, Path.GetFullPath(triggerPath), StringComparison.OrdinalIgnoreCase)
            ? item.Id : null;
    }

    /// <summary>密码正确后临时把数据搬回原位并打开；会话到期由到期扫描自动回保护。</summary>
    public async Task<OperationResult> OpenAsync(
        string id,
        string password,
        bool launchExplorer = true,
        TimeSpan? sessionDuration = null)
    {
        using var lease = _store.Enter();
        _store.RequireHealthy();
        // 主密码可能刚被重设；必须先重载再取条目引用，避免写到旧快照上
        Refresh();
        var item = _ledger.Find(id);
        if (item is null || item.Mode != ProtectMode.Password)
        {
            return OperationResult.Fail("账本中找不到该密码保护条目");
        }

        if (!VerifyCore(item, password)) return OperationResult.Fail("密码错误");
        if (item.State == LockState.Unlocked)
        {
            CheckItem(item);
            PathGuard.Verify(item, item.OriginalPath);
            if (Exists(item.VaultPath)) return OperationResult.Fail("原位与库内冲突，请核对");
            return OperationResult.Ok("该对象已处于解锁会话中", item);
        }
        if (item.State != LockState.Locked || item.Pending != null)
            return OperationResult.Fail("存在未完成操作，请先核对或恢复记录");

        if (string.IsNullOrWhiteSpace(item.VaultPath) || !Exists(item.VaultPath))
        {
            item.State = LockState.Failed;
            item.LastError = "保险库中未找到数据";
            item.Touch();
            _store.Save(_ledger);
            return OperationResult.Fail("保险库中未找到数据，已标记为异常");
        }

        var duration = sessionDuration ?? DefaultSessionDuration;
        string? operation = null;
        try
        {
            CheckItem(item);
            PathGuard.Verify(item, item.VaultPath);
            if (Exists(item.OriginalPath)) throw new IOException("原位存在同名内容");
            TriggerFile.Check(item.TriggerPath!, item.Id);
            item.Begin("open");
            _store.Save(_ledger);
            operation = item.Pending;
            TriggerFile.DeleteOwned(item.TriggerPath!, item.Id);
            await new FileMover()
                .MoveAsync(item.VaultPath, item.OriginalPath, item.Kind == ItemKind.Directory)
                .ConfigureAwait(false);
            PathGuard.Verify(item, item.OriginalPath);
            TriggerFile.Check(item.TriggerPath!, null);
            item.Pending = null;
            item.State = LockState.Unlocked;
            item.SessionExpiresAt = DateTimeOffset.Now.Add(duration).ToString("O");
            item.LastError = null;
            item.Touch();
            _store.Save(_ledger);
        }
        catch (Exception e)
        {
            return Incomplete(_store, item, operation, e);
        }

        if (launchExplorer)
        {
            Launch(item.OriginalPath);
        }

        return OperationResult.Ok($"已解锁：{item.OriginalPath}（{duration.TotalMinutes:0} 分钟后自动恢复保护）", item);
    }

    /// <summary>把临时解锁的会话重新收回保险库并重建触发器。</summary>
    public Task<OperationResult> RelockAsync(string id) => RelockAsync(id, null);

    internal async Task<OperationResult> RelockAsync(string id, IProgress<MoveProgress>? progress)
    {
        using var lease = _store.Enter();
        _ledger = _store.RequireHealthy();
        var item = _ledger.Find(id);
        if (item == null || item.Mode != ProtectMode.Password)
            return OperationResult.Fail("找不到密码条目");
        if (item.PasswordSource == PasswordSource.None || item.Pending?.StartsWith("restore:") == true)
            return OperationResult.Fail("请先核对永久恢复状态，已停止回锁");
        var operation = item.Pending;
        try
        {
            CheckItem(item);
            var original = Exists(item.OriginalPath);
            if (original == Exists(item.VaultPath))
                throw new IOException("两处均不可见或同时存在，请人工核对");
            PathGuard.Verify(item, original ? item.OriginalPath : item.VaultPath!);
            TriggerFile.Check(item.TriggerPath!, item.Id);
            if (item.Pending?.StartsWith("relock:") != true)
                item.Begin("relock");
            _store.Save(_ledger);
            operation = item.Pending;
            TriggerFile.Check(item.TriggerPath!, item.Id);
            PathGuard.Verify(item, original ? item.OriginalPath : item.VaultPath!);
            if (original)
                await new FileMover().MoveAsync(item.OriginalPath, item.VaultPath!, item.Kind == ItemKind.Directory, progress)
                    .ConfigureAwait(false);
            PathGuard.Verify(item, item.VaultPath!);
            TriggerFile.Write(item.TriggerPath!, item.Id);
            if (!TriggerFile.Check(item.TriggerPath!, item.Id)) throw new IOException("触发器补写后不可见");
            PathGuard.Verify(item, item.VaultPath!);
            if (Exists(item.OriginalPath)) throw new IOException("原位与库内冲突");
            item.State = LockState.Locked;
            item.Pending = null;
            item.SessionExpiresAt = null;
            item.LastError = null;
            item.Touch();
            _store.Save(_ledger);
            return OperationResult.Ok($"已恢复保护：{item.OriginalPath}", item);
        }
        catch (Exception ex)
        {
            var failure = Incomplete(_store, item, operation, ex);
            Refresh();
            return failure;
        }
    }

    // 始终从磁盘取仍属本操作的意图，不能用已在内存清空 Pending 的对象覆盖失败现场。
    internal static OperationResult Incomplete(LedgerStore store, ProtectedItem target,
        string? operation, Exception error)
    {
        var reason = $"密码项 {target.Id} 未完成，请核对数据和触发器。{error.Message}";
        try
        {
            var ledger = store.RequireHealthy();
            var item = ledger.Find(target.Id);
            if (item == null || item.ObjectId != target.ObjectId || item.Pending != operation)
                return OperationResult.Fail(reason + " 记录已变化，请重新核对。");
            try
            {
                PathGuard.CheckLayout(item);
                reason += (Exists(item.OriginalPath) ? " 原位可见" : " 原位不可见") +
                    (Exists(item.VaultPath) ? "，库内可见。" : "，库内不可见。");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                reason += " 位置无法确认，请保留两端。";
            }
            if (item.Pending == null) item.State = LockState.Failed;
            item.LastError = reason;
            store.Save(ledger);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            reason += $" 未能保存异常说明，保留已有记录。{e.Message}";
        }
        return OperationResult.Fail(reason);
    }

    private void CheckItem(ProtectedItem item)
    {
        PathGuard.CheckTarget(item.OriginalPath, _ledger, _store.DataDirectory, item.Id);
        PathGuard.CheckLayout(item);
    }

    /// <summary>到期扫描，同时列出不能自动处理的异常记录。</summary>
    public Task<IReadOnlyList<string>> RelockExpiredAsync(DateTimeOffset? now = null) =>
        ScanAsync(now ?? DateTimeOffset.Now, false);

    /// <summary>退出时收回可验证的会话，并列出全部未完成项。</summary>
    public Task<IReadOnlyList<string>> RelockAllAsync() => ScanAsync(DateTimeOffset.Now, true);

    private static bool NeedsReview(ProtectedItem item) =>
        item.PasswordSource == PasswordSource.None ||
        item.Pending?.StartsWith("restore:") == true ||
        item.Pending?.StartsWith("hide:") == true ||
        item.State == LockState.Failed && item.Pending == null;

    private static string Warning(ProtectedItem item) =>
        $"❌ {item.Id} {item.OriginalPath} 仍需核对，未自动搬运。{item.LastError ?? item.Note}";

    private async Task<IReadOnlyList<string>> ScanAsync(DateTimeOffset current, bool all)
    {
        var messages = new List<string>();
        using var lease = _store.Enter();
        _ledger = _store.RequireHealthy();
        foreach (var item in _ledger.Items.Where(i => i.Mode == ProtectMode.Password).ToList())
        {
            if (NeedsReview(item))
            {
                messages.Add(Warning(item));
                continue;
            }
            if (item.State == LockState.Locked) continue;
            if (!all && item.State == LockState.Unlocked &&
                DateTimeOffset.TryParse(item.SessionExpiresAt, out var expires) && expires > current)
                continue;

            var result = await RelockAsync(item.Id).ConfigureAwait(false);
            messages.Add((result.Success ? "✅ " : "❌ ") + result.Message);
        }
        return messages;
    }

    /// <summary>启动自愈：把密码模式崩溃留下的中间态收敛到「数据安全且保护有效」的一侧。</summary>
    public async Task<IReadOnlyList<string>> HealAsync()
    {
        using var lease = _store.Enter();
        _ledger = _store.RequireHealthy();
        var messages = new List<string>();
        foreach (var item in _ledger.Items.Where(i => i.Mode == ProtectMode.Password).ToList())
        {
            try
            {
                if (NeedsReview(item))
                {
                    messages.Add(Warning(item));
                    continue;
                }
                CheckItem(item);
                bool original = Exists(item.OriginalPath);
                if (original == Exists(item.VaultPath) || item.Pending?.StartsWith("restore:") == true)
                    throw new IOException("位置不确定或永久恢复中断，请核对");
                PathGuard.Verify(item, original ? item.OriginalPath : item.VaultPath!);
                if (original && item.State == LockState.Unlocked) continue;
                if (original && item.Pending == null)
                    throw new IOException("原位内容与会话记录不符");
                if (!original && item.State == LockState.Locked && item.TriggerPath != null &&
                    TriggerFile.TryReadId(item.TriggerPath) == item.Id) continue;
                var result = await RelockAsync(item.Id).ConfigureAwait(false);
                messages.Add(result.Success ? "✅ 触发器已补写，已恢复保护" : "❌ " + result.Message);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                messages.Add($"⚠️ {item.Id} {item.OriginalPath}：{ex.Message}");
            }
        }
        return messages;
    }

    private static void Launch(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch (Exception)
        {
            // 无法打开时数据已回到原位，用户可手动打开，不影响保护状态
        }
    }

    private static bool Exists(string? path)
        => !string.IsNullOrWhiteSpace(path) && (File.Exists(path) || Directory.Exists(path));
}
