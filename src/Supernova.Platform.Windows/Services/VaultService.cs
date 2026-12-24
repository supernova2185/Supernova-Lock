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
/// 2) 跨卷搬运前校验可用空间，空间不足直接拒绝，绝不产生半成品；
/// 3) 任何阶段失败都至少保留一份可达数据，并尝试把已搬走的部分搬回原位；
/// 4) 唯一的删除点集中在 FileMover 的校验后清理，本服务不删用户数据。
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
        try
        {
            var path = Normalize(originalPath);
            var validation = ValidateForHide(path);
            if (validation is not null)
            {
                return OperationResult.Fail(validation);
            }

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
                if (File.Exists(triggerPath) && TriggerFile.TryReadId(triggerPath) is null)
                {
                    return OperationResult.Fail($"原位已存在同名非本软件文件，拒绝覆盖：{triggerPath}");
                }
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

            // 意图先行：即使下一步崩溃，账本也记录了「正在搬到这里」
            _ledger.Items.Add(item);
            _store.Save(_ledger);

            EnsureSpaceAvailable(path, item.VaultPath, isDirectory);

            await _mover.MoveAsync(path, item.VaultPath!, isDirectory, progress, cancellationToken).ConfigureAwait(false);

            WriteManifest(item);
            SnvAttributes.Hide(VaultLayout.GetContainerPath(path));

            if (effectiveMode == ProtectMode.Password)
            {
                TriggerFile.Write(triggerPath!, item.Id);
            }
            else if (lockAlso || effectiveMode == ProtectMode.HiddenLocked)
            {
                // 先备份 ACL 再拒绝访问；搬移已完成，即使加锁失败也不会影响数据
                item.AclBackup = Convert.ToBase64String(AclService.Backup(item.VaultPath!));
                AclService.DenyRead(item.VaultPath!);
            }

            item.State = LockState.Locked;
            item.LastError = null;
            item.Touch();
            _store.Save(_ledger);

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
            return await FailAndRollbackAsync(e, originalPath).ConfigureAwait(false);
        }
    }

    /// <summary>解除隐藏：把数据搬回原位，账本移除该条目。</summary>
    public async Task<OperationResult> RestoreAsync(
        string id,
        IProgress<MoveProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var item = _ledger.Find(id);
            if (item is null)
            {
                return OperationResult.Fail("账本中找不到该条目");
            }

            if (string.IsNullOrEmpty(item.VaultPath))
            {
                return OperationResult.Fail("该条目没有保险库记录，可能已在原位");
            }

            var originalExists = Exists(item.OriginalPath);
            var vaultExists = Exists(item.VaultPath);

            if (originalExists)
            {
                return OperationResult.Fail($"原位已存在同名对象，无法还原：{item.OriginalPath}");
            }

            if (!vaultExists)
            {
                item.State = LockState.Failed;
                item.LastError = "保险库中未找到数据";
                item.Touch();
                _store.Save(_ledger);
                return OperationResult.Fail("保险库中未找到数据，已标记为异常");
            }

            // 隐藏+锁定：先解除拒绝访问，否则搬不动（数据始终是同一份，只是访问权限变了）
            if (item.Mode == ProtectMode.HiddenLocked && !string.IsNullOrEmpty(item.AclBackup))
            {
                AclService.RevokeDeny(item.VaultPath);
                if (AclService.IsDenied(item.VaultPath))
                {
                    AclService.Restore(item.VaultPath, Convert.FromBase64String(item.AclBackup));
                }
            }

            item.State = LockState.Migrating;
            item.Touch();
            _store.Save(_ledger);

            await _mover.MoveAsync(item.VaultPath, item.OriginalPath, item.Kind == ItemKind.Directory, progress,
                cancellationToken).ConfigureAwait(false);

            // 密码模式的触发器只是软件元数据，随还原一并清理；只删确认属于本条目的文件
            if (item.Mode == ProtectMode.Password && !string.IsNullOrEmpty(item.TriggerPath))
            {
                TriggerFile.DeleteOwned(item.TriggerPath, item.Id);
            }

            item.VaultPath = null;
            item.LastError = null;
            item.Touch();
            _ledger.Items.Remove(item);
            CleanupEmptyContainers(item.OriginalPath, item.Id);
            _store.Save(_ledger);

            return OperationResult.Ok($"已还原：{item.OriginalPath}", item);
        }
        catch (Exception e)
        {
            return OperationResult.Fail($"还原失败（数据仍安全）：{e.Message}");
        }
    }

    /// <summary>
    /// 启动自愈：修复上次运行崩溃留下的中间态（Migrating）与标记错乱。
    /// 策略是「往安全的一侧收敛」——把数据放回用户能看到的地方，而不是继续隐藏。
    /// </summary>
    public Task<IReadOnlyList<string>> HealAsync(CancellationToken cancellationToken = default)
    {
        var messages = new List<string>();
        foreach (var item in _ledger.Items.ToList())
        {
            cancellationToken.ThrowIfCancellationRequested();

            // 密码模式的会话/触发器语义由 PasswordModeService.HealAsync 单独处理，避免两套策略互相覆盖
            if (item.Mode == ProtectMode.Password)
            {
                continue;
            }

            var originalExists = Exists(item.OriginalPath);
            var vaultExists = !string.IsNullOrEmpty(item.VaultPath) && Exists(item.VaultPath);

            if (originalExists && vaultExists)
            {
                // 两边都有：搬运只完成了一半（通常是复制模式），保留原位数据，清掉保险库中的重复副本风险由用户确认
                item.State = LockState.Locked;
                item.LastError = "检测到原位与保险库同时存在数据，请人工确认后再处理";
                messages.Add($"⚠️ {item.OriginalPath}：原位与保险库各有一份，已停止自动处理");
                continue;
            }

            if (!originalExists && vaultExists)
            {
                // 正常隐藏态：修正状态标记即可
                item.State = LockState.Locked;
                item.LastError = null;
                messages.Add($"✅ {item.OriginalPath}：保险库数据完好，标记已修正");
                continue;
            }

            if (originalExists && !vaultExists)
            {
                // 数据已在原位：视为已解除
                _ledger.Items.Remove(item);
                messages.Add($"✅ {item.OriginalPath}：数据已在原位，条目已清理");
                continue;
            }

            item.State = LockState.Failed;
            item.LastError = "原位与保险库均找不到数据";
            messages.Add($"❌ {item.OriginalPath}：数据不可达，请检查账本与磁盘");
        }

        if (_ledger.Items.Count > 0 || messages.Count > 0)
        {
            foreach (var item in _ledger.Items)
            {
                item.Touch();
            }

            _store.Save(_ledger);
        }

        return Task.FromResult<IReadOnlyList<string>>(messages);
    }

    /// <summary>隐藏失败时收敛：尽量把已搬走的数据搬回原位，并留下失败原因。</summary>
    private async Task<OperationResult> FailAndRollbackAsync(Exception e, string originalPath)
    {
        var path = Normalize(originalPath);
        var item = _ledger.Items.FirstOrDefault(i => string.Equals(i.OriginalPath, path, StringComparison.OrdinalIgnoreCase));
        if (item is not null)
        {
            item.State = LockState.Failed;
            item.LastError = e.Message;
            item.Touch();

            // 已搬进保险库但尚未完成：搬回原位，保证用户仍能直接看到数据
            if (!string.IsNullOrEmpty(item.VaultPath) && Exists(item.VaultPath) && !Exists(path))
            {
                try
                {
                    if (item.Mode == ProtectMode.HiddenLocked && !string.IsNullOrEmpty(item.AclBackup))
                    {
                        AclService.RevokeDeny(item.VaultPath);
                    }

                    await _mover.MoveAsync(item.VaultPath, path, item.Kind == ItemKind.Directory).ConfigureAwait(false);
                    if (item.Mode == ProtectMode.Password && !string.IsNullOrEmpty(item.TriggerPath))
                    {
                        TriggerFile.DeleteOwned(item.TriggerPath, item.Id);
                    }

                    item.VaultPath = null;
                    item.State = LockState.Unlocked;
                    _ledger.Items.Remove(item);
                }
                catch (Exception rollbackException)
                {
                    item.LastError = $"{e.Message}；回滚也失败：{rollbackException.Message}";
                }
            }

            _store.Save(_ledger);
        }

        var friendly = e is IOException or UnauthorizedAccessException
            ? $"可能被其它程序占用或无权限访问：{e.Message}"
            : e.Message;
        return OperationResult.Fail($"保护失败（数据未被改动）：{friendly}");
    }

    private string? ValidateForHide(string path)
    {
        if (!Exists(path))
        {
            return "路径不存在";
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
        if (string.IsNullOrEmpty(root) || string.Equals(Path.GetDirectoryName(path.TrimEnd('\\')), root, StringComparison.OrdinalIgnoreCase))
        {
            return "磁盘根目录下的对象不参与保护（避免破坏盘符结构）";
        }

        return null;
    }

    private void EnsureSpaceAvailable(string source, string destination, bool isDirectory)
    {
        if (FileMover.IsSameVolume(source, destination))
        {
            return; // 同卷搬运不占额外空间
        }

        var required = isDirectory ? FileMover.EstimateSize(source) : new FileInfo(source).Length;
        var root = Path.GetPathRoot(Path.GetFullPath(destination));
        if (string.IsNullOrEmpty(root))
        {
            return;
        }

        var drive = new DriveInfo(root);
        if (drive.AvailableFreeSpace <= required + (16L * 1024 * 1024))
        {
            throw new IOException($"目标卷可用空间不足（需要约 {required / 1024 / 1024} MB），已取消操作");
        }
    }

    private static void WriteManifest(ProtectedItem item)
    {
        if (string.IsNullOrEmpty(item.VaultPath))
        {
            return;
        }

        try
        {
            var manifestPath = VaultLayout.GetManifestPath(item.VaultPath);
            File.WriteAllText(manifestPath, VaultManifest.FromItem(item).ToJson());
            File.SetAttributes(manifestPath, FileAttributes.Hidden | FileAttributes.NotContentIndexed);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 冗余清单写失败不影响主流程（账本仍在），交由下一次操作补写
        }
    }

    private static void CleanupEmptyContainers(string originalPath, string id)
    {
        try
        {
            var container = VaultLayout.GetContainerPath(originalPath);
            var idDirectory = Path.Combine(container, id);
            if (Directory.Exists(idDirectory))
            {
                // 先清掉本软件自身的冗余清单（属临时元数据，非用户数据）
                foreach (var manifest in Directory.GetFiles(idDirectory, "*" + VaultLayout.ManifestSuffix))
                {
                    File.Delete(manifest);
                }
            }

            if (Directory.Exists(idDirectory) && !Directory.EnumerateFileSystemEntries(idDirectory).Any())
            {
                Directory.Delete(idDirectory);
            }

            if (Directory.Exists(container) && !Directory.EnumerateFileSystemEntries(container).Any())
            {
                SnvAttributes.Unhide(container);
                Directory.Delete(container);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 空目录清理失败无副作用，忽略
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
