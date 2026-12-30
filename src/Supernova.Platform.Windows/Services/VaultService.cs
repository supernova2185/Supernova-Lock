using Supernova.Core.Models;
using Supernova.Core.Stores;
using Supernova.Platform.Windows.Acl;
using Supernova.Platform.Windows.Files;
using Supernova.Platform.Windows.Vault;

namespace Supernova.Platform.Windows.Services;

/// <summary>
/// 隐藏模式的保护 / 还原服务（F1）。
/// 防呆准则：
/// 1) 先记账本意图（Migrating / Locked），再动磁盘；
/// 2) 仅允许同卷移动，无法确认时停止；
/// 3) 任何阶段失败都至少保留一份可达数据，并尝试把已搬走的部分搬回原位；
/// 4) 还原只清理经校验的本条目元数据。
/// </summary>
public sealed class VaultService
{
    private readonly LedgerStore _store;

    private readonly FileMover _mover = new();

    private Ledger _ledger;

    public VaultService(LedgerStore store)
    {
        _store = store;
        _ledger = _store.Load().Ledger;
    }

    public Ledger Ledger => _ledger;

    public IReadOnlyList<ProtectedItem> Items => _ledger.Items;

    public void Refresh() => _ledger = _store.Load().Ledger;

    /// <summary>隐藏保护：把目标搬入同父目录的保险库，原位消失。</summary>
    /// <param name="lockAlso">是否同时加拒绝访问 ACE（隐藏 + 锁定 F4）。非 NTFS 分区会被拒绝。</param>
    /// <param name="mode">实际保护模式；密码模式（F5）复用同一条搬运与记账路径。</param>
    /// <param name="passwordSource">密码模式的密码来源。</param>
    /// <param name="secret">独立密码的 DPAPI 密文（Base64），仅独立密码模式需要。</param>
    public async Task<OperationResult> HideAsync(
        string originalPath,
        bool lockAlso = false,
        string? note = null,
        IProgress<MoveProgress>? progress = null,
        CancellationToken cancellationToken = default,
        ProtectMode mode = ProtectMode.Hidden,
        PasswordSource passwordSource = PasswordSource.None,
        string? secret = null)
    {
        using var lease = _store.Enter();
        ProtectedItem? changed = null;
        string? pending = null;
        try
        {
            _ledger = _store.RequireHealthy();
            var path = Normalize(originalPath);
            var validation = ValidateForHide(path);
            if (validation is not null)
            {
                return OperationResult.Fail(validation);
            }

            PathGuard.CheckTarget(path, _ledger, _store.DataDirectory);
            var effectiveMode = mode != ProtectMode.Hidden
                ? mode
                : lockAlso ? ProtectMode.HiddenLocked : ProtectMode.Hidden;

            string? triggerPath = null;
            if (effectiveMode == ProtectMode.Password)
            {
                if (passwordSource == PasswordSource.None)
                {
                    return OperationResult.Fail("密码模式必须指定密码来源");
                }

                if (passwordSource == PasswordSource.Master
                    && (!_ledger.Master.Enabled || string.IsNullOrWhiteSpace(_ledger.Master.Verifier)))
                {
                    return OperationResult.Fail("尚未设置主密码，请先在设置中配置主密码");
                }

                if (passwordSource == PasswordSource.Independent && string.IsNullOrWhiteSpace(secret))
                {
                    return OperationResult.Fail("独立密码缺少加密后的机密");
                }

                triggerPath = VaultLayout.GetTriggerPath(path);
                TriggerFile.Check(triggerPath, null);
            }

            if ((lockAlso || effectiveMode == ProtectMode.HiddenLocked) && !AclService.IsSupported(path))
            {
                return OperationResult.Fail("该分区不支持 ACL（仅 NTFS 支持），隐藏+锁定不可用");
            }

            var isDirectory = Directory.Exists(path);
            var item = new ProtectedItem
            {
                OriginalPath = path,
                Kind = isDirectory ? ItemKind.Directory : ItemKind.File,
                Mode = effectiveMode,
                State = LockState.Migrating,
                Note = note,
                TriggerPath = triggerPath,
                PasswordSource = effectiveMode == ProtectMode.Password ? passwordSource : PasswordSource.None,
                Secret = effectiveMode == ProtectMode.Password && passwordSource == PasswordSource.Independent
                    ? secret
                    : null,
            };
            item.VaultPath = VaultLayout.GetVaultPath(path, item.Id);

            item.ObjectId = PathGuard.Identity(path);
            if (item.Mode == ProtectMode.HiddenLocked)
            {
                PathGuard.CheckLayout(item);
                AclService.Prepare(item, path);
            }
            item.Begin("hide");
            // 意图先行：即使下一步崩溃，账本也记录了「正在搬到这里」
            _ledger.Items.Add(item);
            _store.Save(_ledger);

            changed = item;
            pending = item.Pending;
            if (item.Mode == ProtectMode.HiddenLocked)
            {
                AclOperation.Check(_store, _ledger, item);
                cancellationToken.ThrowIfCancellationRequested();
                PathGuard.CheckLayout(item);
                Directory.CreateDirectory(Path.GetDirectoryName(item.VaultPath!)!);
                PathGuard.CheckLayout(item);
                AclService.VerifyRestored(item, path);
                AclService.VerifyDestination(item);
            }
            PathGuard.CheckLayout(item);
            PathGuard.Verify(item, path);
            if (effectiveMode == ProtectMode.Password) TriggerFile.Check(triggerPath!, null);

            await _mover.MoveAsync(path, item.VaultPath!, isDirectory, progress, cancellationToken).ConfigureAwait(false);

            PathGuard.Verify(item, item.VaultPath!);
            if (item.Mode == ProtectMode.HiddenLocked)
                AclService.VerifyRestored(item, item.VaultPath!);
            WriteManifest(item);
            SnvAttributes.Hide(VaultLayout.GetContainerPath(path));

            if (effectiveMode == ProtectMode.Password)
            {
                TriggerFile.Write(triggerPath!, item.Id);
            }
            else if (effectiveMode == ProtectMode.HiddenLocked)
            {
                // 库内权限须与搬运前的基线一致，不以搬运后的新权限覆盖原始证据。
                AclOperation.Check(_store, _ledger, item);
                AclService.Transition(item, item.VaultPath!, false);
                AclOperation.Check(_store, _ledger, item);
            }

            item.Pending = null;
            item.State = LockState.Locked;
            item.LastError = null;
            item.Touch();
            _store.Save(_ledger);

            if (item.Mode == ProtectMode.HiddenLocked) AclOperation.Check(_store, _ledger, item);
            var message = effectiveMode switch
            {
                ProtectMode.Password => $"已设为密码保护：{Path.GetFileName(path)}（双击触发器输入密码）",
                ProtectMode.HiddenLocked => $"已隐藏并锁定：{Path.GetFileName(path)}",
                _ => $"已隐藏：{Path.GetFileName(path)}",
            };
            return OperationResult.Ok(message, item);
        }
        catch (Exception e)
        {
            if (changed == null) return OperationResult.Fail(e.Message);
            if (changed.Mode is ProtectMode.HiddenLocked or ProtectMode.Password &&
                _store.Load().Ledger.Find(changed.Id)?.Pending != pending)
                return OperationResult.Fail($"条目 {changed.Id} 仍可能受限，提交状态待核对：{e.Message}");
            if (changed.Mode == ProtectMode.Password && Exists(changed.VaultPath))
                return PasswordModeService.Incomplete(_store, changed, pending, e);
            var rolled = await RestoreAsync(changed.Id).ConfigureAwait(false);
            return OperationResult.Fail($"保护失败：{e.Message}。回滚结果：{rolled.Message}");
        }
    }

    /// <summary>解除隐藏：把数据搬回原位，账本移除该条目。</summary>
    public async Task<OperationResult> RestoreAsync(
        string id,
        IProgress<MoveProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        using var lease = _store.Enter();
        ProtectedItem? aclTarget = null;
        ProtectedItem? passwordTarget = null;
        string? passwordOperation = null;
        var stage = "核对位置和权限基线";
        string? operation = null;
        try
        {
            _ledger = _store.RequireHealthy();
            var item = _ledger.Find(id);
            var hasAcl = item?.Mode == ProtectMode.HiddenLocked;
            if (hasAcl) aclTarget = item;
            if (item?.Mode == ProtectMode.Password) passwordTarget = item;
            if (item is null)
            {
                return OperationResult.Fail("账本中找不到该条目");
            }

            if (string.IsNullOrEmpty(item.VaultPath))
            {
                throw new IOException("该条目没有保险库记录，请核对实际位置");
            }

            if (item.Mode is not (ProtectMode.Hidden or ProtectMode.HiddenLocked or ProtectMode.Password))
                throw new IOException("需按原位锁恢复");
            PathGuard.CheckTarget(item.OriginalPath, _ledger, _store.DataDirectory, item.Id);
            PathGuard.CheckLayout(item);
            var originalExists = Exists(item.OriginalPath);
            var vaultExists = Exists(item.VaultPath);
            if (originalExists == vaultExists)
                throw new IOException("原位与库内同时存在或均不可见，请人工核对");
            var location = vaultExists ? item.VaultPath : item.OriginalPath;
            PathGuard.Verify(item, location);
            if (hasAcl && (item.AclBackup == null || item.AppliedAcl == null))
                throw new IOException("缺少权限基线，请保留现场");
            stage = "保存还原意图";
            if (passwordTarget != null) TriggerFile.Check(item.TriggerPath!, item.Id);
            if (hasAcl || passwordTarget != null) AclOperation.BeginRestore(item, "restore");
            else item.Begin("restore");
            _store.Save(_ledger);
            if (passwordTarget != null)
            {
                passwordOperation = item.Pending;
                TriggerFile.Check(item.TriggerPath!, item.Id);
            }
            if (hasAcl)
            {
                operation = item.Pending;
                AclOperation.Check(_store, _ledger, item);
                stage = "核对并撤销权限";
                AclService.Transition(item, location, true);
            }
            stage = "核对并搬回原位";
            if (vaultExists)
                await _mover.MoveAsync(item.VaultPath, item.OriginalPath, item.Kind == ItemKind.Directory,
                    progress, cancellationToken).ConfigureAwait(false);
            PathGuard.Verify(item, item.OriginalPath);

            // 密码模式的触发器只是软件元数据，随还原一并清理；只删确认属于本条目的文件
            if (item.Mode == ProtectMode.Password && !string.IsNullOrEmpty(item.TriggerPath))
            {
                TriggerFile.DeleteOwned(item.TriggerPath, item.Id);
            }

            if (hasAcl || passwordTarget != null)
            {
                stage = "核对原位权限和提交还原结果";
                if (hasAcl) AclService.VerifyRestored(item, item.OriginalPath);
                AclOperation.Check(_store, _ledger, item);
                CleanupEmptyContainers(item, validateOnly: true);
            }
            else
            {
                CleanupEmptyContainers(item);
                item.VaultPath = null;
            }
            item.LastError = null;
            item.Touch();
            _ledger.Items.Remove(item);
            _store.Save(_ledger);

            if (hasAcl || passwordTarget != null)
            {
                AclOperation.CheckRemoved(_store, _ledger, item.Id);
                try
                {
                    CleanupEmptyContainers(item);
                    item.VaultPath = null;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return OperationResult.Fail($"条目 {id} 已还原，元数据清理未完成：{ex.Message}");
                }
            }
            return OperationResult.Ok($"已还原：{item.OriginalPath}", item);
        }
        catch (Exception e)
        {
            if (passwordTarget != null && passwordOperation != null)
                return PasswordModeService.Incomplete(_store, passwordTarget, passwordOperation, e);
            if (aclTarget != null)
            {
                var failure = AclOperation.Failure(_store, aclTarget, operation, stage, e);
                Refresh();
                return failure;
            }
            return OperationResult.Fail($"还原未完成，请核对记录：{e.Message}");
        }
    }

    /// <summary>
    /// 启动自愈：修复上次运行崩溃留下的中间态（Migrating）与标记错乱。
    /// 只对位置、身份、权限和清单均确定的项提交状态修正。
    /// </summary>
    public Task<IReadOnlyList<string>> HealAsync(CancellationToken cancellationToken = default)
    {
        using var lease = _store.Enter();
        _ledger = _store.RequireHealthy();
        var messages = new List<string>();
        var changed = false;
        foreach (var item in _ledger.Items.Where(i => i.Mode is ProtectMode.Hidden or ProtectMode.HiddenLocked))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                PathGuard.CheckLayout(item);
                if (Exists(item.OriginalPath) || !Exists(item.VaultPath))
                    throw new IOException("位置不确定，请按 ID 核对恢复，记录已保留");
                PathGuard.Verify(item, item.VaultPath!);
                if (item.Mode == ProtectMode.HiddenLocked && !AclService.Matches(item, item.VaultPath!))
                    throw new IOException("隐藏项权限不符合预期");
                if (item.Pending?.StartsWith("restore:") == true)
                    throw new IOException("还原中断，请核对后重试");
                if (item.State == LockState.Locked && item.Pending == null) continue;
                var manifest = VaultManifest.TryRead(VaultLayout.GetManifestPath(item.VaultPath!));
                if (manifest?.Id != item.Id || manifest.ObjectId != (item.LegacyManifest ? null : item.ObjectId))
                    throw new IOException("清单缺失或不一致");
                item.State = LockState.Locked;
                item.Pending = null;
                item.LastError = null;
                item.Touch();
                changed = true;
                messages.Add($"✅ {item.OriginalPath}：保险库数据完好，已修正状态");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                var warning = item.Mode == ProtectMode.HiddenLocked
                    ? $"仍可能受限，{AclOperation.Visibility(item)}，" : string.Empty;
                messages.Add($"⚠️ {item.Id} {item.OriginalPath}：{warning}{ex.Message}");
            }
        }
        if (changed) _store.Save(_ledger);
        return Task.FromResult<IReadOnlyList<string>>(messages);
    }

    private string? ValidateForHide(string path)
    {
        if (!Exists(path))
        {
            return "路径不存在";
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
        if (string.IsNullOrEmpty(root) || string.Equals(Path.GetDirectoryName(path.TrimEnd('\\')), root, StringComparison.OrdinalIgnoreCase))
        {
            return "磁盘根目录下的对象不参与保护（避免破坏盘符结构）";
        }

        return null;
    }

    private static void WriteManifest(ProtectedItem item)
    {
        var path = VaultLayout.GetManifestPath(item.VaultPath!);
        PathGuard.CheckChain(path);
        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            file.Write(System.Text.Encoding.UTF8.GetBytes(VaultManifest.FromItem(item).ToJson()));
            file.Flush(true);
        }
        File.SetAttributes(path, FileAttributes.Hidden | FileAttributes.NotContentIndexed);
    }

    private static void CleanupEmptyContainers(ProtectedItem item, bool validateOnly = false)
    {
        PathGuard.CheckLayout(item);
        var path = VaultLayout.GetManifestPath(item.VaultPath!);
        PathGuard.CheckChain(path);
        if (File.Exists(path))
        {
            var expected = VaultManifest.FromItem(item);
            var actual = VaultManifest.TryRead(path);
            if (actual == null || actual.Id != expected.Id || actual.OriginalPath != expected.OriginalPath ||
                actual.Kind != expected.Kind || actual.Mode != expected.Mode || actual.Name != expected.Name ||
                actual.CreatedAt != expected.CreatedAt || actual.ObjectId != expected.ObjectId ||
                File.ReadAllText(path) != expected.ToJson())
                throw new IOException("清单内容或归属不符，已保留文件和记录。");
            if (!validateOnly) File.Delete(path);
        }
        if (validateOnly) return;
        var dir = Path.GetDirectoryName(path)!;
        if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
        var container = VaultLayout.GetContainerPath(item.OriginalPath);
        if (Directory.Exists(container) && !Directory.EnumerateFileSystemEntries(container).Any())
        {
            SnvAttributes.Unhide(container);
            Directory.Delete(container);
        }
    }

    private static bool Exists(string? path)
        => !string.IsNullOrEmpty(path) && (File.Exists(path) || Directory.Exists(path));

    private static string Normalize(string path)
        => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
}

/// <summary>操作结果。</summary>
public sealed record OperationResult(bool Success, string Message, ProtectedItem? Item = null)
{
    public static OperationResult Ok(string message, ProtectedItem? item = null) => new(true, message, item);

    public static OperationResult Fail(string message, ProtectedItem? item = null) => new(false, message, item);
}
