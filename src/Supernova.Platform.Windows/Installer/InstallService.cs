using System.Diagnostics;
using Supernova.Core.Stores;
using Supernova.Platform.Windows.Services;
using Supernova.Platform.Windows.Shell;

namespace Supernova.Platform.Windows.Installer;

/// <summary>安装向导的用户选项。</summary>
/// <param name="AutoStart">是否写入 HKCU 开机自启。</param>
/// <param name="ContextMenu">是否注册经典右键菜单。</param>
/// <param name="TriggerAssociation">是否注册 .snvault 触发器关联。</param>
/// <param name="WriteRegistry">是否写 HKCU；自动化测试传 false 以隔离真实用户设置。</param>
public sealed record InstallOptions(bool AutoStart, bool ContextMenu, bool TriggerAssociation, bool WriteRegistry = true);

/// <summary>卸载前置检查结果。</summary>
/// <param name="CanUninstall">是否允许继续卸载。</param>
/// <param name="BlockingItems">阻止原因列表（受保护项或运行中进程）。</param>
/// <param name="Message">给用户的说明。</param>
public sealed record UninstallCheck(bool CanUninstall, IReadOnlyList<string> BlockingItems, string Message);

/// <summary>
/// 安装版的安装 / 卸载服务（M6）。固定安装到 <c>%LOCALAPPDATA%\Supernova\App</c>，
/// 全程只写 HKCU；所有磁盘改动先写 install-intent.json，失败按快照逆序回滚。
/// 卸载只清理程序文件与自建注册，绝不删除账本、日志与保险库数据。
/// </summary>
public static class InstallService
{
    private const string UiName = "Supernova.UI.exe";
    private const string CliName = "snv.exe";
    private const string AppFolderName = "App";

    /// <summary>软件数据目录（账本、日志、意图记录）。</summary>
    public static string DataDirectory => SupernovaPaths.DataDirectory;

    /// <summary>安装目录。</summary>
    public static string InstallDirectory => DirectoryFor(DataDirectory);

    /// <summary>安装后的主程序路径。</summary>
    public static string UiPath => Path.Combine(InstallDirectory, UiName);

    /// <summary>安装后的命令行工具路径。</summary>
    public static string CliPath => Path.Combine(InstallDirectory, CliName);

    /// <summary>安装 / 卸载意图文件路径。</summary>
    public static string IntentPath => Path.Combine(DataDirectory, "install-intent.json");

    /// <summary>按给定数据目录计算安装目录（供自动化测试隔离使用）。</summary>
    public static string DirectoryFor(string dataDirectory) => Path.Combine(dataDirectory, AppFolderName);

    /// <summary>按给定数据目录计算意图文件路径。</summary>
    public static string IntentFor(string dataDirectory) => Path.Combine(dataDirectory, "install-intent.json");

    /// <summary>是否已安装（两个主可执行文件都存在）。</summary>
    public static bool IsInstalled(string? dataDirectory = null)
    {
        var installDir = DirectoryFor(dataDirectory ?? DataDirectory);
        return File.Exists(Path.Combine(installDir, UiName)) && File.Exists(Path.Combine(installDir, CliName));
    }

    /// <summary>
    /// 判断路径是否位于安装目录内（路径白名单，防止卸载误删用户数据）。
    /// </summary>
    public static bool IsPathInsideInstallDirectory(string path, string? installDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var root = Path.GetFullPath(installDirectory ?? InstallDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(path);
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>主程序或命令行工具是否正在运行。</summary>
    public static bool IsRunning()
        => Process.GetProcessesByName("Supernova.UI").Length > 0 || Process.GetProcessesByName("snv").Length > 0;

    /// <summary>
    /// 卸载前置检查：账本仍有受保护项时阻止卸载，避免用户数据被留在保险库中。
    /// 不修改任何文件或注册表。
    /// </summary>
    public static UninstallCheck CheckUninstall(string? dataDirectory = null)
    {
        var ledger = new LedgerStore(dataDirectory ?? DataDirectory).Load().Ledger;
        var blockers = ledger.Items
            .Where(i => !string.IsNullOrWhiteSpace(i.OriginalPath))
            .Select(i => $"{i.Id}：{i.OriginalPath}")
            .ToList();

        return blockers.Count == 0
            ? new UninstallCheck(true, [], "账本中没有受保护项，可以继续卸载。")
            : new UninstallCheck(false, blockers, "仍有受保护项，已阻止卸载。请先执行 snv recover --all --yes 还原全部数据。");
    }

    /// <summary>执行安装：留痕 → 备份旧程序 → 复制文件 → 注册 HKCU → 清理备份。</summary>
    public static async Task<OperationResult> InstallAsync(
        string sourceDirectory,
        InstallOptions options,
        IProgress<string>? progress = null,
        string? dataDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        var data = NormalizeDataDirectory(dataDirectory);
        var installDir = DirectoryFor(data);
        var uiPath = Path.Combine(installDir, UiName);
        var cliPath = Path.Combine(installDir, CliName);
        var intentPath = IntentFor(data);

        try
        {
            var previousIntent = await InstallIntentStore.LoadAsync(intentPath);
            if (previousIntent is not null
                && !string.Equals(previousIntent.Status, "completed", StringComparison.OrdinalIgnoreCase))
            {
                var recovered = await RollbackAsync(previousIntent, intentPath, progress, options.WriteRegistry);
                if (!recovered.Success)
                {
                    return recovered;
                }
            }

            if (previousIntent is not null)
            {
                await DeleteFileAsync(intentPath);
            }

            var source = Path.GetFullPath(sourceDirectory);
            if (!File.Exists(Path.Combine(source, UiName)) || !File.Exists(Path.Combine(source, CliName)))
            {
                return new OperationResult(false, "发布目录中缺少 Supernova.UI.exe 或 snv.exe，无法安装。");
            }

            if (dataDirectory is null && IsRunning())
            {
                return new OperationResult(false, "Supernova 正在运行，请先从托盘退出后再安装。");
            }

            var intent = new InstallIntent
            {
                Kind = "install",
                Status = "running",
                SourceDirectory = source,
                InstallDirectory = installDir,
                BackupDirectory = BackupPath("backup", data),
                HadInstallDirectoryBefore = Directory.Exists(installDir),
                AutoStart = options.WriteRegistry && options.AutoStart,
                ContextMenu = options.WriteRegistry && options.ContextMenu,
                TriggerAssociation = options.WriteRegistry && options.TriggerAssociation,
                AutoStartWasEnabled = options.WriteRegistry && StartupService.IsEnabled(),
                AutoStartCommand = options.WriteRegistry ? StartupService.GetCommand() : null,
                ContextMenuWasEnabled = options.WriteRegistry && ContextMenuRegistration.IsEnabled(),
                ContextMenuCommand = options.WriteRegistry ? ContextMenuRegistration.GetCommand() : null,
                TriggerWasEnabled = options.WriteRegistry && TriggerAssociation.IsEnabled(),
                TriggerCommand = options.WriteRegistry ? TriggerAssociation.GetCommand() : null,
                UninstallEntryExisted = options.WriteRegistry && UninstallRegistration.IsEnabled(),
            };
            intent.Steps.AddRange(["复制程序文件", "注册开机自启", "注册右键菜单", "注册触发器关联", "写入卸载入口"]);
            await InstallIntentStore.SaveAsync(intentPath, intent);
            progress?.Report("已记录安装意图。");

            if (intent.HadInstallDirectoryBefore)
            {
                await Task.Run(() => Directory.Move(installDir, intent.BackupDirectory));
                progress?.Report("已备份原安装目录。");
            }

            await CopyDirectoryAsync(source, installDir, progress);
            await MarkStepAsync(intent, "复制程序文件", intentPath);

            if (options.WriteRegistry)
            {
                if (options.AutoStart)
                {
                    var startup = StartupService.Enable(uiPath);
                    if (!startup.Success)
                    {
                        throw new IOException($"写入开机自启失败：{startup.Message}");
                    }

                    await MarkStepAsync(intent, "注册开机自启", intentPath);
                }

                if (options.ContextMenu)
                {
                    if (!ContextMenuRegistration.Enable(uiPath))
                    {
                        throw new IOException("注册右键菜单失败（可能同路径已有其它程序菜单）");
                    }

                    await MarkStepAsync(intent, "注册右键菜单", intentPath);
                }

                if (options.TriggerAssociation)
                {
                    if (!TriggerAssociation.Enable(uiPath))
                    {
                        throw new IOException("注册触发器文件关联失败");
                    }

                    await MarkStepAsync(intent, "注册触发器关联", intentPath);
                }

                if (!UninstallRegistration.Enable(uiPath))
                {
                    throw new IOException("写入卸载入口失败");
                }

                await MarkStepAsync(intent, "写入卸载入口", intentPath);
            }

            if (Directory.Exists(intent.BackupDirectory))
            {
                await DeleteDirectoryAsync(intent.BackupDirectory);
                progress?.Report("已清理旧版本备份。");
            }

            intent.Status = "completed";
            await InstallIntentStore.SaveAsync(intentPath, intent);
            await DeleteFileAsync(intentPath);
            progress?.Report("安装完成。");
            return new OperationResult(true, $"安装完成：{installDir}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            var failed = await InstallIntentStore.LoadAsync(intentPath);
            var rollback = failed is null
                ? new OperationResult(true, "没有需要回滚的步骤。")
                : await RollbackAsync(failed, intentPath, progress, options.WriteRegistry);

            if (failed is null || rollback.Success)
            {
                await DeleteFileAsync(intentPath);
            }
            else
            {
                failed.Error = e.Message;
                failed.Status = "failed";
                await InstallIntentStore.SaveAsync(intentPath, failed);
            }

            return new OperationResult(false, rollback.Success
                ? $"安装失败：{e.Message}；已回滚，无残留半成品。"
                : $"安装失败：{e.Message}；回滚也未成功：{rollback.Message}。请保留 {intentPath} 以便人工恢复。");
        }
    }

    /// <summary>执行卸载：前置检查 → 留痕 → 备份程序 → 清 HKCU → 删备份；保留用户数据。</summary>
    public static async Task<OperationResult> UninstallAsync(
        IProgress<string>? progress = null,
        string? dataDirectory = null,
        bool writeRegistry = true)
    {
        var data = NormalizeDataDirectory(dataDirectory);
        var installDir = DirectoryFor(data);
        var uiPath = Path.Combine(installDir, UiName);
        var intentPath = IntentFor(data);

        var check = CheckUninstall(data);
        if (!check.CanUninstall)
        {
            return new OperationResult(false, $"{check.Message} {string.Join("；", check.BlockingItems)}");
        }

        if (dataDirectory is null && IsRunning())
        {
            return new OperationResult(false, "Supernova 正在运行，请先从托盘退出后再卸载。");
        }

        try
        {
            var previousIntent = await InstallIntentStore.LoadAsync(intentPath);
            if (previousIntent is not null
                && !string.Equals(previousIntent.Status, "completed", StringComparison.OrdinalIgnoreCase))
            {
                var recovered = await RollbackAsync(previousIntent, intentPath, progress, writeRegistry);
                if (!recovered.Success)
                {
                    return recovered;
                }
            }

            if (previousIntent is not null)
            {
                await DeleteFileAsync(intentPath);
            }

            var intent = new InstallIntent
            {
                Kind = "uninstall",
                Status = "running",
                InstallDirectory = installDir,
                BackupDirectory = BackupPath("uninstall-backup", data),
                HadInstallDirectoryBefore = Directory.Exists(installDir),
                AutoStartWasEnabled = writeRegistry && StartupService.IsEnabled(),
                AutoStartCommand = writeRegistry ? StartupService.GetCommand() : null,
                ContextMenuWasEnabled = writeRegistry && ContextMenuRegistration.IsEnabled(),
                ContextMenuCommand = writeRegistry ? ContextMenuRegistration.GetCommand() : null,
                TriggerWasEnabled = writeRegistry && TriggerAssociation.IsEnabled(),
                TriggerCommand = writeRegistry ? TriggerAssociation.GetCommand() : null,
                UninstallEntryExisted = writeRegistry && UninstallRegistration.IsEnabled(),
            };
            intent.Steps.AddRange(["备份程序目录", "清理 HKCU 注册", "删除程序备份"]);
            await InstallIntentStore.SaveAsync(intentPath, intent);
            progress?.Report("已记录卸载意图。");

            if (intent.HadInstallDirectoryBefore)
            {
                await Task.Run(() => Directory.Move(installDir, intent.BackupDirectory));
                await MarkStepAsync(intent, "备份程序目录", intentPath);
                progress?.Report("已备份程序目录。");
            }

            if (writeRegistry)
            {
                var cleared = UninstallRegistration.Disable()
                    & ContextMenuRegistration.Disable()
                    & TriggerAssociation.Disable()
                    & StartupService.Disable().Success;

                if (!cleared)
                {
                    throw new IOException("清理 HKCU 注册失败");
                }

                progress?.Report("已清理本软件的 HKCU 注册。");
            }

            await MarkStepAsync(intent, "清理 HKCU 注册", intentPath);

            if (Directory.Exists(intent.BackupDirectory))
            {
                await DeleteDirectoryAsync(intent.BackupDirectory);
                await MarkStepAsync(intent, "删除程序备份", intentPath);
            }

            intent.Status = "completed";
            await InstallIntentStore.SaveAsync(intentPath, intent);
            await DeleteFileAsync(intentPath);
            progress?.Report("卸载完成。");
            return new OperationResult(true, "已卸载；账本、日志与保险库数据保持不变。");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            var failed = await InstallIntentStore.LoadAsync(intentPath);
            var rollback = failed is null
                ? new OperationResult(true, "没有需要回滚的步骤。")
                : await RollbackAsync(failed, intentPath, progress, writeRegistry);

            if (failed is null || rollback.Success)
            {
                await DeleteFileAsync(intentPath);
            }
            else
            {
                failed.Error = e.Message;
                failed.Status = "failed";
                await InstallIntentStore.SaveAsync(intentPath, failed);
            }

            return new OperationResult(false, rollback.Success
                ? $"卸载失败：{e.Message}；已回滚到卸载前状态。"
                : $"卸载失败：{e.Message}；回滚也未成功：{rollback.Message}。请保留 {intentPath} 以便人工恢复。");
        }
    }

    private static string NormalizeDataDirectory(string? dataDirectory)
    {
        var data = string.IsNullOrWhiteSpace(dataDirectory) ? DataDirectory : Path.GetFullPath(dataDirectory);
        Directory.CreateDirectory(data);
        return data;
    }

    private static string BackupPath(string tag, string data)
        => Path.Combine(data, $"App.{tag}-{DateTimeOffset.Now:yyyyMMdd-HHmmss}");

    private static async Task MarkStepAsync(InstallIntent intent, string step, string intentPath)
    {
        if (!intent.CompletedSteps.Contains(step, StringComparer.OrdinalIgnoreCase))
        {
            intent.CompletedSteps.Add(step);
        }

        await InstallIntentStore.SaveAsync(intentPath, intent);
    }

    /// <summary>
    /// 按快照回滚：恢复 HKCU 注册到操作前状态，再把程序目录恢复到操作前形态。
    /// 所有步骤都做成幂等，可重复执行，不会删除数据目录。
    /// </summary>
    private static async Task<OperationResult> RollbackAsync(
        InstallIntent intent,
        string intentPath,
        IProgress<string>? progress,
        bool writeRegistry)
    {
        try
        {
            if (writeRegistry)
            {
                RestoreStartup(intent);
                RestoreContextMenu(intent);
                RestoreTrigger(intent);
                RestoreUninstallEntry(intent);
                progress?.Report("已恢复注册表到操作前状态。");
            }

            if (Directory.Exists(intent.BackupDirectory))
            {
                if (Directory.Exists(intent.InstallDirectory))
                {
                    await DeleteDirectoryAsync(intent.InstallDirectory);
                }

                await Task.Run(() => Directory.Move(intent.BackupDirectory, intent.InstallDirectory));
                progress?.Report("已还原原安装目录。");
            }
            else if (!intent.HadInstallDirectoryBefore && Directory.Exists(intent.InstallDirectory))
            {
                await DeleteDirectoryAsync(intent.InstallDirectory);
                progress?.Report("已清理未完成的安装目录。");
            }

            intent.Status = "failed";
            intent.Error ??= "已回滚到操作前状态。";
            await InstallIntentStore.SaveAsync(intentPath, intent);
            return new OperationResult(true, "回滚完成。");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return new OperationResult(false, e.Message);
        }
    }

    private static void RestoreStartup(InstallIntent intent)
    {
        if (!intent.AutoStartWasEnabled)
        {
            StartupService.Disable();
        }
        else
        {
            StartupService.Enable(ExeFromCommand(intent.AutoStartCommand) ?? UiPath);
        }
    }

    private static void RestoreContextMenu(InstallIntent intent)
    {
        if (!intent.ContextMenuWasEnabled)
        {
            ContextMenuRegistration.Disable();
        }
        else
        {
            ContextMenuRegistration.Enable(ExeFromCommand(intent.ContextMenuCommand) ?? UiPath);
        }
    }

    private static void RestoreTrigger(InstallIntent intent)
    {
        if (!intent.TriggerWasEnabled)
        {
            TriggerAssociation.Disable();
        }
        else
        {
            TriggerAssociation.Enable(ExeFromCommand(intent.TriggerCommand) ?? UiPath);
        }
    }

    private static void RestoreUninstallEntry(InstallIntent intent)
    {
        if (!intent.UninstallEntryExisted)
        {
            UninstallRegistration.Disable();
        }
        else
        {
            UninstallRegistration.Enable(UiPath);
        }
    }

    /// <summary>从注册表命令行中取出第一个 exe 路径（兼容带引号与不带引号）。</summary>
    private static string? ExeFromCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return null;
        }

        var text = command.TrimStart();
        if (text.StartsWith('"'))
        {
            var end = text.IndexOf('"', 1);
            return end > 1 ? text[1..end] : null;
        }

        var space = text.IndexOf(' ', StringComparison.Ordinal);
        return space > 0 ? text[..space] : text;
    }

    private static async Task CopyDirectoryAsync(string source, string target, IProgress<string>? progress)
    {
        Directory.CreateDirectory(target);
        var copied = 0;

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            var destination = Path.Combine(target, relative);
            if (!IsPathInsideInstallDirectory(destination, target))
            {
                throw new IOException($"检测到越界路径，已停止安装：{relative}");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await using var input = File.OpenRead(file);
            await using var output = File.Create(destination);
            await input.CopyToAsync(output);

            copied++;
            if (copied % 50 == 0)
            {
                progress?.Report($"已复制 {copied} 个文件。");
            }
        }
    }

    private static Task DeleteDirectoryAsync(string path)
        => Task.Run(() => Directory.Delete(path, recursive: true));

    private static Task DeleteFileAsync(string path)
        => Task.Run(() =>
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        });
}
