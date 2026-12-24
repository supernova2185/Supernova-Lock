using System.Text;
using Supernova.Core;
using Supernova.Core.Models;
using Supernova.Core.Security;
using Supernova.Core.Stores;
using Supernova.Platform.Windows;
using Supernova.Platform.Windows.Files;
using Supernova.Platform.Windows.Services;
using Supernova.Platform.Windows.Shell;
using Supernova.Platform.Windows.Vault;

namespace Supernova.Cli;

/// <summary>
/// snv.exe —— 命令行工具，也是**防呆兜底**：即使 WPF 主程序无法启动，
/// 也能列出、检查并还原所有受保护项。
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        SupernovaPaths.EnsureCreated();
        var store = new LedgerStore(SupernovaPaths.DataDirectory);

        return args.Length == 0
            ? Help()
            : args[0].ToLowerInvariant() switch
            {
                "list" => List(store),
                "status" => Status(store),
                "recover" => Recover(store, args),
                "protect" => Protect(store, args),
                "unlock" => Unlock(store, args),
                "timer" => Timer(store, args),
                "readonly" => ReadOnly(store, args),
                "master" => Master(store, args),
                "password" => PasswordProtect(store, args),
                "open" => Open(store, args),
                "relock" => Relock(store, args),
                "register" => Register(args),
                "shell" => Shell(args),
                "unlock-expired" => UnlockExpired(store),
                "startup" => Startup(args),
                "heal" => Heal(store),
                "scan" => Scan(args),
                "rebuild" => Rebuild(store, args),
                "help" or "-h" or "--help" => Help(),
                _ => Unknown(args[0]),
            };
    }

    private static int Help()
    {
        Console.WriteLine("""
            Supernova Lock — 命令行工具 snv.exe

              snv list                 列出账本中的所有条目
              snv status               账本与健康检查
              snv protect <路径>        隐藏保护：搬入保险库，原位消失
              snv protect <路径> [--lock]   隐藏保护：搬入保险库；加 --lock 同时拒绝访问
              snv timer <路径> --minutes N   计时锁：可见但拒绝访问，到点自动解锁
              snv timer <路径> --at "2026-10-26 18:30"
              snv readonly <路径>        只读：可浏览，不可改 / 删 / 增
              snv master set|verify|reset|status|remove   主密码与应急恢复码（可加 --password 口令）
              snv password "<路径>" --source master|independent [--password 口令]
              snv open --id <id> [--password 口令] [--no-open]  校验密码并临时解锁
              snv relock [--id <id>|--all]  临时会话恢复保护（默认只处理已到点）
              snv register on|off|status   .snvault 触发器文件关联（HKCU）
              snv shell on|off|status      资源管理器右键菜单（HKCU，免管理员）
              snv unlock-expired        解锁所有已到点的计时锁
              snv startup on|off|status 开机自启（写 HKCU，免管理员）
              snv unlock --id <id>      解除保护（计时锁立即解锁 / 隐藏搬回原位）
              snv heal                 自愈：修复崩溃留下的中间态
              snv recover --all        将所有受保护项还原到原位
              snv recover --id <id>    还原指定条目
              snv scan <目录>           扫描目录下的保险库容器（只读）
              snv rebuild [目录] [确认]  从保险库清单重建账本

            数据目录：见 snv status 输出
            """);
        return 0;
    }

    private static int Unknown(string command)
    {
        Console.WriteLine($"未知命令：{command}。输入 snv help 查看用法。");
        return 2;
    }

    /// <summary>主密码与应急恢复码管理。</summary>
    private static int Master(LedgerStore store, string[] args)
    {
        var action = args.Length > 1 ? args[1].ToLowerInvariant() : "status";
        var service = new MasterPasswordService(store);
        var ledger = store.Load().Ledger;

        switch (action)
        {
            case "set":
            {
                if (MasterPasswordService.IsEnabled(ledger)
                    && !args.Contains("--yes")
                    && !Confirm("主密码已启用；重设会作废旧恢复码并影响主密码条目。继续？"))
                {
                    Console.WriteLine("已取消。");
                    return 1;
                }

                var supplied = ValueOf(args, "--password");
                var password = supplied ?? ReadPassword("输入新主密码：");
                var repeat = supplied ?? ReadPassword("再输入一次：");
                if (string.IsNullOrEmpty(password) || password != repeat)
                {
                    Console.WriteLine("❌ 两次输入不一致或密码为空。");
                    return 2;
                }

                try
                {
                    var result = service.Set(ledger, password!);
                    Console.WriteLine("✅ 主密码已设置。");
                    Console.WriteLine($"⚠️  应急恢复码：{result.RecoveryCode}");
                    Console.WriteLine("请立即手抄或截图保存到安全位置；忘记主密码后只能用它重设。");
                    return 0;
                }
                catch (ArgumentException e)
                {
                    Console.WriteLine($"❌ {e.Message}");
                    return 2;
                }
            }

            case "verify":
            {
                if (!MasterPasswordService.IsEnabled(ledger))
                {
                    Console.WriteLine("尚未设置主密码。");
                    return 1;
                }

                var ok = service.Verify(ledger, ValueOf(args, "--password") ?? ReadPassword("输入主密码：") ?? string.Empty);
                Console.WriteLine(ok ? "✅ 主密码正确。" : "❌ 主密码错误。");
                return ok ? 0 : 1;
            }

            case "reset":
            {
                if (!MasterPasswordService.IsEnabled(ledger))
                {
                    Console.WriteLine("尚未设置主密码，无需重设。");
                    return 1;
                }

                var code = ValueOf(args, "--code") ?? ReadPlain("输入应急恢复码：");
                if (string.IsNullOrWhiteSpace(code))
                {
                    Console.WriteLine("❌ 恢复码不能为空。");
                    return 2;
                }

                var suppliedReset = ValueOf(args, "--password");
                var password = suppliedReset ?? ReadPassword("输入新主密码：");
                var repeat = suppliedReset ?? ReadPassword("再输入一次：");
                if (string.IsNullOrEmpty(password) || password != repeat)
                {
                    Console.WriteLine("❌ 两次输入不一致或密码为空。");
                    return 2;
                }

                try
                {
                    var result = service.ResetWithRecoveryCode(ledger, code!, password!);
                    Console.WriteLine("✅ 主密码已用恢复码重设，旧恢复码已作废。");
                    Console.WriteLine($"⚠️  新的应急恢复码：{result.RecoveryCode}（请立即保存）");
                    return 0;
                }
                catch (InvalidOperationException e)
                {
                    Console.WriteLine($"❌ {e.Message}");
                    return 1;
                }
                catch (ArgumentException e)
                {
                    Console.WriteLine($"❌ {e.Message}");
                    return 2;
                }
            }

            case "remove":
            {
                if (!MasterPasswordService.IsEnabled(ledger))
                {
                    Console.WriteLine("尚未设置主密码。");
                    return 0;
                }

                if (!service.Verify(ledger, ValueOf(args, "--password") ?? ReadPassword("输入主密码以确认：") ?? string.Empty))
                {
                    Console.WriteLine("❌ 主密码错误，未做任何改动。");
                    return 1;
                }

                if (!args.Contains("--yes")
                    && !Confirm("关闭主密码后，使用主密码的条目将无法凭密码打开（数据仍可用本工具还原）。继续？"))
                {
                    Console.WriteLine("已取消。");
                    return 1;
                }

                service.Remove(ledger);
                Console.WriteLine("✅ 主密码已关闭。");
                return 0;
            }

            default:
                Console.WriteLine($"主密码：{(MasterPasswordService.IsEnabled(ledger) ? "已启用" : "未启用")}");
                Console.WriteLine("用法：snv master set | verify | reset --code <恢复码> | status | remove");
                return 0;
        }
    }

    /// <summary>设置密码模式保护。</summary>
    private static int PasswordProtect(LedgerStore store, string[] args)
    {
        var path = args.Length > 1 && !args[1].StartsWith("--") ? args[1] : null;
        if (string.IsNullOrWhiteSpace(path))
        {
            Console.WriteLine("用法：snv password \"<路径>\" --source master|independent [--password 口令]");
            return 2;
        }

        var sourceText = (ValueOf(args, "--source") ?? "independent").ToLowerInvariant();
        var source = sourceText switch
        {
            "master" => PasswordSource.Master,
            "independent" => PasswordSource.Independent,
            _ => PasswordSource.None,
        };
        if (source == PasswordSource.None)
        {
            Console.WriteLine("❌ --source 只能是 master 或 independent。");
            return 2;
        }

        var ledger = store.Load().Ledger;
        if (source == PasswordSource.Master && !MasterPasswordService.IsEnabled(ledger))
        {
            Console.WriteLine("❌ 尚未设置主密码，请先执行 snv master set。");
            return 1;
        }

        string? password = null;
        if (source == PasswordSource.Independent)
        {
            var fromArgument = ValueOf(args, "--password");
            password = fromArgument ?? ReadPassword("输入独立密码：");
            var repeat = fromArgument ?? ReadPassword("再输入一次：");
            if (string.IsNullOrWhiteSpace(password) || password != repeat)
            {
                Console.WriteLine("❌ 两次输入不一致或密码为空。");
                return 2;
            }
        }

        Console.WriteLine($"将要设为密码保护：{Path.GetFullPath(path)}");
        Console.WriteLine("说明：内容搬入隐藏保险库，原位留下触发器；双击触发器输入密码后临时打开，超时自动恢复保护。");
        if (!args.Contains("--yes") && !Confirm("确认继续？"))
        {
            Console.WriteLine("已取消，未做任何改动。");
            return 1;
        }

        var result = new PasswordModeService(store)
            .ProtectAsync(path, source, password)
            .GetAwaiter().GetResult();
        Console.WriteLine(result.Success ? $"✅ {result.Message}" : $"❌ {result.Message}");
        return result.Success ? 0 : 1;
    }

    /// <summary>校验密码并临时解锁（可指定 id 或触发器路径）。</summary>
    private static int Open(LedgerStore store, string[] args)
    {
        var service = new PasswordModeService(store);
        var id = ValueOf(args, "--id");
        var trigger = ValueOf(args, "--trigger") ?? (args.Length > 1 && !args[1].StartsWith("--") ? args[1] : null);
        if (string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(trigger))
        {
            id = service.FindIdByTrigger(trigger!);
        }

        if (string.IsNullOrWhiteSpace(id))
        {
            Console.WriteLine("用法：snv open --id <id> | --trigger <触发器路径> [--password 口令] [--no-open]");
            return 2;
        }

        var password = ValueOf(args, "--password") ?? ReadPassword("输入密码：");
        var result = service.OpenAsync(id, password ?? string.Empty, launchExplorer: !args.Contains("--no-open"))
            .GetAwaiter().GetResult();
        Console.WriteLine(result.Success ? $"✅ {result.Message}" : $"❌ {result.Message}");
        return result.Success ? 0 : 1;
    }

    private static int Relock(LedgerStore store, string[] args)
    {
        var service = new PasswordModeService(store);
        IReadOnlyList<string> messages;
        var id = ValueOf(args, "--id");
        if (!string.IsNullOrWhiteSpace(id))
        {
            var result = service.RelockAsync(id).GetAwaiter().GetResult();
            messages = [(result.Success ? "✅ " : "❌ ") + result.Message];
        }
        else if (args.Contains("--all"))
        {
            messages = service.RelockAllAsync().GetAwaiter().GetResult();
        }
        else
        {
            messages = service.RelockExpiredAsync().GetAwaiter().GetResult();
        }

        if (messages.Count == 0)
        {
            Console.WriteLine("没有需要恢复保护的密码会话。");
            return 0;
        }

        foreach (var message in messages)
        {
            Console.WriteLine(message);
        }

        return messages.Any(m => m.StartsWith("❌")) ? 1 : 0;
    }

    private static int Register(string[] args)
    {
        var action = args.Length > 1 ? args[1].ToLowerInvariant() : "status";
        switch (action)
        {
            case "on":
                var enabled = TriggerAssociation.Enable();
                Console.WriteLine(enabled ? "✅ 触发器文件关联已注册到 HKCU。" : "❌ 注册失败（权限不足）。");
                return enabled ? 0 : 1;
            case "off":
                var disabled = TriggerAssociation.Disable();
                Console.WriteLine(disabled ? "✅ 触发器文件关联已注销。" : "❌ 注销失败（权限不足）。");
                return disabled ? 0 : 1;
            default:
                Console.WriteLine($"触发器文件关联：{(TriggerAssociation.IsEnabled() ? "已注册" : "未注册")}");
                var command = TriggerAssociation.GetCommand();
                if (!string.IsNullOrEmpty(command))
                {
                    Console.WriteLine($"打开命令：{command}");
                }

                Console.WriteLine("用法：snv register on | off | status");
                return 0;
        }
    }

    /// <summary>资源管理器右键菜单注册（U2）。</summary>
    private static int Shell(string[] args)
    {
        var action = args.Length > 1 ? args[1].ToLowerInvariant() : "status";
        switch (action)
        {
            case "on":
            {
                var enabled = ContextMenuRegistration.Enable();
                if (enabled)
                {
                    var settings = new SettingsStore(SupernovaPaths.DataDirectory)
                        .LoadAsync().GetAwaiter().GetResult();
                    ContextMenuRegistration.UpdateLastMode(settings.LastMode, settings.LastMinutes);
                }

                Console.WriteLine(enabled
                    ? "✅ 右键菜单已注册到 HKCU（标准用户可用，无需管理员）。"
                    : "❌ 注册失败：权限不足，或同路径已有其它程序的菜单（拒绝覆盖）。");
                return enabled ? 0 : 1;
            }

            case "off":
                var disabled = ContextMenuRegistration.Disable();
                Console.WriteLine(disabled
                    ? "✅ 右键菜单已注销（触发器文件关联不受影响）。"
                    : "❌ 注销失败（权限不足）。");
                return disabled ? 0 : 1;

            default:
                Console.WriteLine($"右键菜单：{(ContextMenuRegistration.IsEnabled() ? "已注册" : "未注册")}");
                var command = ContextMenuRegistration.GetCommand();
                if (!string.IsNullOrEmpty(command))
                {
                    Console.WriteLine($"一键命令：{command}");
                }

                var text = ContextMenuRegistration.GetMenuText();
                if (!string.IsNullOrEmpty(text))
                {
                    Console.WriteLine($"菜单文案：{text}");
                }

                Console.WriteLine("用法：snv shell on | off | status");
                return 0;
        }
    }

    private static OperationResult RestorePasswordAsync(LedgerStore store, string id)
    {
        var service = new PasswordModeService(store);
        if (service.Ledger.Find(id)?.State == LockState.Unlocked)
        {
            var relock = service.RelockAsync(id).GetAwaiter().GetResult();
            if (!relock.Success)
            {
                return relock;
            }
        }

        return new VaultService(store).RestoreAsync(id).GetAwaiter().GetResult();
    }

    private static string? ReadPassword(string prompt)
    {
        Console.Write(prompt);
        if (Console.IsInputRedirected)
        {
            // PowerShell / cmd 管道可能带来行尾 CR，去掉后再比较
            return Console.ReadLine()?.TrimEnd('\r');
        }

        var builder = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.WriteLine();
                break;
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (builder.Length > 0)
                {
                    builder.Length--;
                    Console.Write("\b \b");
                }

                continue;
            }

            if (!char.IsControl(key.KeyChar))
            {
                builder.Append(key.KeyChar);
                Console.Write('*');
            }
        }

        return builder.ToString();
    }

    private static string? ReadPlain(string prompt)
    {
        Console.Write(prompt);
        return Console.ReadLine()?.TrimEnd('\r');
    }

    private static int List(LedgerStore store)
    {
        var result = store.Load();
        var ledger = result.Ledger;
        if (ledger.Items.Count == 0)
        {
            Console.WriteLine("（账本为空，暂无受保护项）");
            return 0;
        }

        Console.WriteLine($"{"ID",-38} {"模式",-10} {"状态",-8} {"到期",-17} 原路径");
        foreach (var item in ledger.Items)
        {
            var unlock = string.IsNullOrEmpty(item.UnlockAt) ? "-" : item.UnlockAt![..16].Replace("T", " ");
            Console.WriteLine($"{ShortId(item.Id),-38} {EnumText.ToDisplay(item.Mode),-10} {EnumText.ToDisplay(item.State),-8} {unlock,-17} {item.OriginalPath}");
        }

        Console.WriteLine($"共 {ledger.Items.Count} 条。");
        return 0;
    }

    private static int Status(LedgerStore store)
    {
        var result = store.Load();
        var ledger = result.Ledger;

        Console.WriteLine($"数据目录：{SupernovaPaths.DataDirectory}");
        Console.WriteLine($"账本文件：{store.LedgerPath}（存在：{store.Exists()}）");
        Console.WriteLine($"加载来源：{result.SourcePath ?? "无（首次启动或账本缺失）"}");
        if (result.RecoveredFromBackup)
        {
            Console.WriteLine("⚠️  主账本损坏，已从备份回退，请尽快执行一次操作以落盘。");
        }

        Console.WriteLine($"账本版本：{ledger.Version}（支持版本 {Ledger.CurrentVersion}）");
        Console.WriteLine($"主密码：{(ledger.Master.Enabled ? "已启用" : "未启用")}");
        Console.WriteLine($"条目数：{ledger.Items.Count}");

        var missing = 0;
        foreach (var item in ledger.Items)
        {
            var inOriginal = File.Exists(item.OriginalPath) || Directory.Exists(item.OriginalPath);
            var inVault = !string.IsNullOrEmpty(item.VaultPath)
                          && (File.Exists(item.VaultPath) || Directory.Exists(item.VaultPath));

            if (!inOriginal && !inVault)
            {
                missing++;
                Console.WriteLine($"⚠️  数据不可达：{item.Id} {item.OriginalPath}");
            }
            else if (!inOriginal && item.State == LockState.Migrating)
            {
                Console.WriteLine($"ℹ️  搬运未完成（可通过 recover 继续）：{item.Id}");
            }
        }

        var expired = ledger.Items.Count(i =>
            i.Mode == ProtectMode.Timer
            && i.State == LockState.Locked
            && DateTimeOffset.TryParse(i.UnlockAt, out var unlockAt)
            && unlockAt <= DateTimeOffset.Now);

        if (expired > 0)
        {
            Console.WriteLine($"⚠️  有 {expired} 个计时锁已到期待解锁（执行 snv unlock-expired 或启动主程序）");
        }

        Console.WriteLine(missing == 0 ? "✅ 未发现数据不可达的条目。" : $"❌ 发现 {missing} 条数据不可达条目。");
        return missing == 0 && expired == 0 ? 0 : 1;
    }

    private static int Recover(LedgerStore store, string[] args)
    {
        var all = args.Contains("--all");
        var id = ValueOf(args, "--id");

        if (!all && string.IsNullOrEmpty(id))
        {
            Console.WriteLine("用法：snv recover --all | snv recover --id <id>");
            return 2;
        }

        var ledger = store.Load().Ledger;
        var targets = all
            ? ledger.Items.Where(i => !string.IsNullOrEmpty(i.VaultPath)).ToList()
            : ledger.Items.Where(i => string.Equals(i.Id, id, StringComparison.OrdinalIgnoreCase)).ToList();

        if (targets.Count == 0)
        {
            Console.WriteLine("没有符合要求的条目。");
            return 1;
        }

        Console.WriteLine($"将还原 {targets.Count} 个条目到原位（数据在搬运完成前始终保持至少一份可达）：");
        foreach (var item in targets)
        {
            Console.WriteLine($"  - {item.OriginalPath}");
        }

        if (!args.Contains("--yes") && !Confirm("确认继续？"))
        {
            Console.WriteLine("已取消。");
            return 1;
        }

        var mover = new FileMover();
        var success = 0;
        foreach (var item in targets)
        {
            try
            {
                if (RestoreOne(mover, item))
                {
                    success++;
                    Console.WriteLine($"✅ {item.OriginalPath}");
                }
            }
            catch (Exception e)
            {
                item.LastError = e.Message;
                item.State = LockState.Failed;
                Console.WriteLine($"❌ {item.OriginalPath}：{e.Message}");
            }

            item.Touch();
        }

        // 只有完全还原成功的条目才从账本移除，失败的保留下来便于再次尝试
        ledger.Items.RemoveAll(i => i.State != LockState.Failed && string.IsNullOrEmpty(i.VaultPath));
        store.Save(ledger);

        Console.WriteLine($"完成：成功 {success} / 共 {targets.Count}。");
        return success == targets.Count ? 0 : 1;
    }

    /// <summary>把单个条目从保险库还原到原位。返回是否需要更新账本。</summary>
    private static bool RestoreOne(FileMover mover, ProtectedItem item)
    {
        if (string.IsNullOrEmpty(item.VaultPath))
        {
            return false;
        }

        var originalExists = File.Exists(item.OriginalPath) || Directory.Exists(item.OriginalPath);
        var vaultExists = File.Exists(item.VaultPath) || Directory.Exists(item.VaultPath);

        if (!vaultExists)
        {
            if (originalExists)
            {
                item.VaultPath = null;
                item.State = LockState.Unlocked;
                return true;
            }

            throw new IOException("保险库中未找到数据，原位也不存在，请检查账本");
        }

        if (originalExists)
        {
            Console.WriteLine($"⚠️  跳过（原位已存在同名对象）：{item.OriginalPath}");
            return false;
        }

        mover.MoveAsync(item.VaultPath, item.OriginalPath, item.Kind == ItemKind.Directory).GetAwaiter().GetResult();
        item.VaultPath = null;
        item.State = LockState.Unlocked;
        item.LastError = null;
        CleanContainerIfEmpty(item.OriginalPath);
        return true;
    }

    private static void CleanContainerIfEmpty(string originalPath)
    {
        try
        {
            var container = VaultLayout.GetContainerPath(originalPath);
            if (Directory.Exists(container) && !Directory.EnumerateFileSystemEntries(container).Any())
            {
                Directory.Delete(container);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 容器清理失败不影响数据，忽略
        }
    }

    private static int Protect(LedgerStore store, string[] args)
    {
        var path = args.Length > 1 ? args[1] : null;
        if (string.IsNullOrWhiteSpace(path))
        {
            Console.WriteLine("用法：snv protect \"<文件夹或文件完整路径>\"");
            return 2;
        }

        var service = new VaultService(store);
        var lockAlso = args.Contains("--lock");
        Console.WriteLine($"将要隐藏保护：{Path.GetFullPath(path)}{(lockAlso ? "（同时拒绝访问）" : string.Empty)}");
        Console.WriteLine(lockAlso
            ? "说明：对象会被搬入隐藏保险库，并且即使找到保险库也打不开；本工具随时可还原。"
            : "说明：对象会被搬入同父目录下的隐藏保险库，资源管理器默认不可见；本工具随时可还原。");
        if (!args.Contains("--yes") && !Confirm("确认继续？"))
        {
            Console.WriteLine("已取消，未做任何改动。");
            return 1;
        }

        var progress = new Progress<MoveProgress>(p =>
        {
            if (p.TotalBytes > 0)
            {
                Console.Write($"\r已搬运 {p.BytesCopied / 1024 / 1024} / {p.TotalBytes / 1024 / 1024} MB   ");
            }
        });

        var result = service.HideAsync(path, lockAlso, progress: progress).GetAwaiter().GetResult();
        Console.WriteLine();
        Console.WriteLine(result.Success ? $"✅ {result.Message}" : $"❌ {result.Message}");
        return result.Success ? 0 : 1;
    }

    private static int Unlock(LedgerStore store, string[] args)
    {
        var id = ValueOf(args, "--id") ?? (args.Length > 1 && !args[1].StartsWith("--") ? args[1] : null);
        if (string.IsNullOrWhiteSpace(id))
        {
            Console.WriteLine("用法：snv unlock --id <id>");
            return 2;
        }

        // 按模式分派：计时锁改的是 ACL，隐藏模式搬的是数据
        var ledger = store.Load().Ledger;
        var item = ledger.Find(id);
        OperationResult result = item?.Mode switch
        {
            ProtectMode.Timer or ProtectMode.ReadOnly => new AclLockService(store).UnlockAsync(id).GetAwaiter().GetResult(),
            ProtectMode.Password => RestorePasswordAsync(store, id),
            _ => new VaultService(store).RestoreAsync(id).GetAwaiter().GetResult(),
        };

        Console.WriteLine(result.Success ? $"✅ {result.Message}" : $"❌ {result.Message}");
        return result.Success ? 0 : 1;
    }

    private static int Timer(LedgerStore store, string[] args)
    {
        var path = args.Length > 1 && !args[1].StartsWith("--") ? args[1] : null;
        var minutesText = ValueOf(args, "--minutes");
        var atText = ValueOf(args, "--at");

        if (string.IsNullOrWhiteSpace(path) || (string.IsNullOrWhiteSpace(minutesText) && string.IsNullOrWhiteSpace(atText)))
        {
            Console.WriteLine("用法：snv timer \"<路径>\" --minutes 30");
            Console.WriteLine("      snv timer \"<路径>\" --at \"2026-10-26 18:30\"");
            return 2;
        }

        DateTimeOffset unlockAt;
        if (!string.IsNullOrWhiteSpace(atText))
        {
            if (!DateTimeOffset.TryParse(atText, out unlockAt))
            {
                Console.WriteLine($"无法解析到期时间：{atText}");
                return 2;
            }
        }
        else
        {
            if (!int.TryParse(minutesText, out var minutes) || minutes <= 0)
            {
                Console.WriteLine($"无效分钟数：{minutesText}");
                return 2;
            }

            unlockAt = DateTimeOffset.Now.AddMinutes(minutes);
        }

        Console.WriteLine($"将要上计时锁：{Path.GetFullPath(path)}");
        Console.WriteLine($"到期时间：{unlockAt:yyyy-MM-dd HH:mm}（到点自动解锁；软件未运行也会在下次启动/本命令执行时解锁）");
        if (!args.Contains("--yes") && !Confirm("确认继续？"))
        {
            Console.WriteLine("已取消，未做任何改动。");
            return 1;
        }

        var result = new AclLockService(store).LockAsync(path, ProtectMode.Timer, unlockAt).GetAwaiter().GetResult();
        Console.WriteLine(result.Success ? $"✅ {result.Message}" : $"❌ {result.Message}");
        return result.Success ? 0 : 1;
    }

    private static int ReadOnly(LedgerStore store, string[] args)
    {
        var path = args.Length > 1 && !args[1].StartsWith("--") ? args[1] : null;
        if (string.IsNullOrWhiteSpace(path))
        {
            Console.WriteLine("用法：snv readonly \"<文件夹或文件完整路径>\"");
            return 2;
        }

        Console.WriteLine($"将要设为只读：{Path.GetFullPath(path)}");
        Console.WriteLine("说明：可以打开浏览，但不能改、删、新增；解除后恢复原样。");
        if (!args.Contains("--yes") && !Confirm("确认继续？"))
        {
            Console.WriteLine("已取消，未做任何改动。");
            return 1;
        }

        var result = new AclLockService(store).LockAsync(path, ProtectMode.ReadOnly).GetAwaiter().GetResult();
        Console.WriteLine(result.Success ? $"✅ {result.Message}" : $"❌ {result.Message}");
        return result.Success ? 0 : 1;
    }

    private static int UnlockExpired(LedgerStore store)
    {
        var messages = new AclLockService(store).UnlockExpiredAsync().GetAwaiter().GetResult();
        if (messages.Count == 0)
        {
            Console.WriteLine("没有已到期的计时锁。");
            return 0;
        }

        foreach (var message in messages)
        {
            Console.WriteLine(message);
        }

        return messages.Any(m => m.StartsWith("❌")) ? 1 : 0;
    }

    private static int Startup(string[] args)
    {
        var command = args.Length > 1 ? args[1].ToLowerInvariant() : "status";
        switch (command)
        {
            case "on":
                // 允许显式指定 exe 路径（便携版/安装版各写各的）；省略时用当前进程路径
                var executable = args.Length > 2 ? args[2] : null;
                var enable = StartupService.Enable(executable);
                Console.WriteLine(enable.Success ? $"✅ {enable.Message}" : $"❌ {enable.Message}");
                return enable.Success ? 0 : 1;

            case "off":
                var disable = StartupService.Disable();
                Console.WriteLine(disable.Success ? $"✅ {disable.Message}" : $"❌ {disable.Message}");
                return disable.Success ? 0 : 1;

            default:
                Console.WriteLine($"开机自启：{(StartupService.IsEnabled() ? "已开启" : "未开启")}");
                var current = StartupService.GetCommand();
                if (!string.IsNullOrEmpty(current))
                {
                    Console.WriteLine($"启动命令：{current}");
                }

                Console.WriteLine("用法：snv startup on | off | status");
                return 0;
        }
    }

    private static int Heal(LedgerStore store)
    {
        var messages = new List<string>();
        messages.AddRange(new VaultService(store).HealAsync().GetAwaiter().GetResult());
        messages.AddRange(new PasswordModeService(store).HealAsync().GetAwaiter().GetResult());
        messages.AddRange(new PasswordModeService(store).RelockExpiredAsync().GetAwaiter().GetResult());
        messages.AddRange(new AclLockService(store).UnlockExpiredAsync().GetAwaiter().GetResult());

        if (messages.Count == 0)
        {
            Console.WriteLine("无需修复，账本状态一致。");
            return 0;
        }

        foreach (var message in messages)
        {
            Console.WriteLine(message);
        }

        return messages.Any(m => m.StartsWith("❌")) ? 1 : 0;
    }

    private static int Scan(string[] args)
    {
        var root = args.Length > 1 ? args[1] : Directory.GetCurrentDirectory();
        if (!Directory.Exists(root))
        {
            Console.WriteLine($"目录不存在：{root}");
            return 2;
        }

        var found = 0;
        foreach (var manifestPath in EnumerateManifests(root))
        {
            var manifest = VaultManifest.TryRead(manifestPath);
            if (manifest is null)
            {
                continue;
            }

            found++;
            Console.WriteLine($"{manifest.Id}  {EnumText.ToDisplay(manifest.Mode),-10} {manifest.OriginalPath}");
        }

        Console.WriteLine(found == 0 ? "未发现任何保险库清单。" : $"共发现 {found} 条可恢复记录。");
        return 0;
    }

    private static int Rebuild(LedgerStore store, string[] args)
    {
        var root = args.Length > 1 && !args[1].StartsWith("--") ? args[1] : Directory.GetCurrentDirectory();
        var autoYes = args.Contains("--yes");

        var result = store.Load();
        var ledger = result.Ledger;
        var existing = ledger.Items.Select(i => i.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var added = 0;
        foreach (var manifestPath in EnumerateManifests(root))
        {
            var manifest = VaultManifest.TryRead(manifestPath);
            if (manifest is null || existing.Contains(manifest.Id))
            {
                continue;
            }

            var item = new ProtectedItem
            {
                Id = manifest.Id,
                OriginalPath = manifest.OriginalPath,
                Kind = manifest.Kind,
                Mode = manifest.Mode,
                State = LockState.Locked,
                CreatedAt = manifest.CreatedAt,
                Note = "由 snv rebuild 从保险库清单重建",
            };

            // 保险库中的对象与清单同级
            var sibling = manifestPath[..^VaultLayout.ManifestSuffix.Length];
            item.VaultPath = Directory.Exists(sibling) || File.Exists(sibling) ? sibling : null;

            ledger.Items.Add(item);
            existing.Add(item.Id);
            added++;
            Console.WriteLine($"重建：{item.Id}  {item.OriginalPath}");
        }

        if (added == 0)
        {
            Console.WriteLine("没有需要补充的条目。");
            return 0;
        }

        if (!autoYes && !Confirm($"将向账本补充 {added} 条记录，确认？"))
        {
            Console.WriteLine("已取消。");
            return 1;
        }

        store.Save(ledger);
        Console.WriteLine($"✅ 已补充 {added} 条。");
        return 0;
    }

    private static IEnumerable<string> EnumerateManifests(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            foreach (var file in SafeEnumerate(() => Directory.GetFiles(current, "*" + VaultLayout.ManifestSuffix)))
            {
                yield return file;
            }

            foreach (var dir in SafeEnumerate(() => Directory.GetDirectories(current)))
            {
                stack.Push(dir);
            }
        }
    }

    /// <summary>目录枚举容错：跳过无权限 / 被占用的目录，不中断整体扫描。</summary>
    private static string[] SafeEnumerate(Func<string[]> action)
    {
        try
        {
            return action();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static bool Confirm(string message)
    {
        Console.Write($"{message} [y/N] ");
        var answer = Console.ReadLine();
        return string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase)
               || string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ValueOf(string[] args, string key)
    {
        var index = Array.IndexOf(args, key);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    private static string ShortId(string id) => id.Length <= 36 ? id : id[..36];
}
