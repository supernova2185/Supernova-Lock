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
        try { return Run(args); }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"操作中止，请保留现场：{ex.Message}");
            return 1;
        }
    }

    private static int Run(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        SupernovaPaths.EnsureCreated();
        var store = new LedgerStore(SupernovaPaths.DataDirectory);

        if (args.Contains("--password") || args.Contains("--code"))
        {
            Console.Error.WriteLine("请使用遮蔽输入，禁止在参数中传递口令或恢复码。");
            return 2;
        }
        var health = store.Load();
        if (health.Problem != null)
        {
            Console.Error.WriteLine(health.Problem);
            if (args.Length == 0 || args[0] is not ("list" or "status" or "scan" or "help" or "review")) return 1;
        }
        return args.Length == 0
            ? Help()
            : args[0].ToLowerInvariant() switch
            {
                "list" => List(store),
                "status" => Status(store),
                "review" => Review(store, args),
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
              snv master set|verify|reset|status|remove   主密码与应急恢复码（交互输入）
              snv password "<路径>" --source master|independent
              snv open --id <id> [--no-open]  校验密码并临时解锁
              snv relock [--id <id>|--all]  临时会话恢复保护（默认只处理已到点）
              snv register on|off|status   .snvault 触发器文件关联（HKCU）
              snv shell on|off|status      资源管理器右键菜单（HKCU，免管理员）
              snv unlock-expired        解锁所有已到点的计时锁
              snv startup on|off|status 开机自启（写 HKCU，免管理员）
              snv unlock --id <id>      解除保护（计时锁立即解锁 / 隐藏搬回原位）
              snv heal                 自愈：修复崩溃留下的中间态
              snv review [--apply]     核对旧账本，可交互确认迁移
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

        if (action is "set" or "reset" or "remove")
        {
            if (Console.IsInputRedirected || Console.IsOutputRedirected)
                throw new IOException("主密码变更要求交互式终端，以免恢复码进入重定向输出。");
            foreach (var item in ledger.Items.Where(i => i.PasswordSource == PasswordSource.Master))
                Console.WriteLine($"受影响项 {item.Id} {item.OriginalPath}");
        }
        switch (action)
        {
            case "set":
            {
                if (MasterPasswordService.IsEnabled(ledger)
                    && !Confirm("主密码已启用；重设会作废旧恢复码并影响主密码条目。继续？"))
                {
                    Console.WriteLine("已取消。");
                    return 1;
                }

                var current = MasterPasswordService.IsEnabled(ledger) ? ReadPassword("输入当前主密码：") : null;
                var password = ReadPassword("输入新主密码：");
                var repeat = ReadPassword("再输入一次：");
                if (string.IsNullOrEmpty(password) || password != repeat)
                {
                    Console.WriteLine("❌ 两次输入不一致或密码为空。");
                    return 2;
                }

                try
                {
                    var result = MasterPasswordService.IsEnabled(ledger)
                        ? service.Change(ledger, current ?? string.Empty, password!)
                        : service.Set(ledger, password!);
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

                var ok = service.Verify(ledger, ReadPassword("输入主密码：") ?? string.Empty);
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

                var code = ReadPassword("输入应急恢复码：");
                if (string.IsNullOrWhiteSpace(code))
                {
                    Console.WriteLine("❌ 恢复码不能为空。");
                    return 2;
                }

                if (!Confirm("将作废旧主密码和恢复码，确认重设？")) return 1;
                var password = ReadPassword("输入新主密码：");
                var repeat = ReadPassword("再输入一次：");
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

                if (!service.Verify(ledger, ReadPassword("输入主密码以确认：") ?? string.Empty))
                {
                    Console.WriteLine("❌ 主密码错误，未做任何改动。");
                    return 1;
                }

                if (!Confirm("将关闭主密码并作废当前恢复码，继续？"))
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
                Console.WriteLine("用法：snv master set | verify | reset | status | remove");
                return 0;
        }
    }

    /// <summary>设置密码模式保护。</summary>
    private static int PasswordProtect(LedgerStore store, string[] args)
    {
        var path = args.Length > 1 && !args[1].StartsWith("--") ? args[1] : null;
        if (string.IsNullOrWhiteSpace(path))
        {
            Console.WriteLine("用法：snv password \"<路径>\" --source master|independent");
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
            password = ReadPassword("输入独立密码：");
            var repeat = ReadPassword("再输入一次：");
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
            Console.WriteLine("用法：snv open --id <id> | --trigger <触发器路径> [--no-open]");
            return 2;
        }

        var password = ReadPassword("输入密码：");
        ResidentGuard.Ensure();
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

        return messages.Any(m => m.StartsWith("❌") || m.StartsWith("⚠️")) ? 1 : 0;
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

    private static int Review(LedgerStore store, string[] args)
    {
        var result = store.Load();
        var ledger = result.Ledger;
        if (result.SourcePath != store.LedgerPath || ledger.Revision != 0 || ledger.Items.Count == 0)
        {
            Console.WriteLine("没有可自动核对的旧版主账本。");
            return result.Problem == null ? 0 : 1;
        }
        bool ok = true;
        foreach (var item in ledger.Items)
        {
            try { Console.WriteLine($"可核对 {item.Id} {item.Mode} {RecoveryService.ReviewLegacy(store, ledger, item)}"); }
            catch (Exception ex) { ok = false; Console.Error.WriteLine($"待人工处理 {item.Id}：{ex.Message}"); }
        }
        if (!ok) return 1;
        if (!args.Contains("--apply")) return 0;
        if (Console.IsInputRedirected || !Confirm("已逐项核对文件身份、权限和备份？") ||
            !Confirm("将备份原账本并绑定当前对象，启用新版保护，继续？")) return 1;
        using var lease = store.Enter();
        foreach (var item in ledger.Items) RecoveryService.ReviewLegacy(store, ledger, item);
        store.CommitReview(ledger);
        Console.WriteLine("迁移完成。旧账本及备份保存在数据目录的 review-* 子目录。");
        return 0;
    }

    private static int List(LedgerStore store)
    {
        var result = store.Load();
        var ledger = result.Ledger;
        if (ledger.Items.Count == 0)
        {
            if (result.Problem != null) return 1;
            Console.WriteLine("（账本为空，暂无受保护项）");
            return 0;
        }

        Console.WriteLine($"{"ID",-38} {"模式",-10} {"状态",-8} {"到期",-17} 原路径");
        foreach (var item in ledger.Items)
        {
            var unlock = string.IsNullOrEmpty(item.UnlockAt) ? "-" : DateTimeOffset.TryParse(item.UnlockAt, out var time) ? time.ToString("yyyy-MM-dd HH:mm") : "待核对";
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
            Console.WriteLine("⚠️  主账本损坏，已从备份回退，保持只读并核对差异，禁止覆盖原账本。");
        }

        Console.WriteLine($"账本版本：{ledger.Version}（支持版本 {Ledger.CurrentVersion}）");
        Console.WriteLine($"主密码：{(ledger.Master.Enabled ? "已启用" : "未启用")}");
        Console.WriteLine($"条目数：{ledger.Items.Count}");

        var missing = 0;
        var unresolved = false;
        foreach (var item in ledger.Items)
        {
            if (item.State is LockState.Failed or LockState.Migrating)
            {
                unresolved = true;
                Console.WriteLine($"⚠️  待核对：{item.Id} {item.Mode} {item.LastError ?? item.Note}");
            }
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

        if (result.Problem != null) return 1;
        Console.WriteLine(missing == 0 ? "✅ 未发现数据不可达的条目。" : $"❌ 发现 {missing} 条数据不可达条目。");
        return missing == 0 && expired == 0 && !unresolved ? 0 : 1;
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

        if (all && id != null) return 2;
        var ledger = store.RequireHealthy();
        var targets = ledger.Items.Where(i => all || string.Equals(i.Id, id, StringComparison.OrdinalIgnoreCase)).ToList();
        if (targets.Count == 0)
        {
            Console.WriteLine("没有符合要求的条目。");
            return 1;
        }
        foreach (var item in targets)
        {
            var conflict = item.VaultPath != null && (File.Exists(item.OriginalPath) || Directory.Exists(item.OriginalPath))
                && (File.Exists(item.VaultPath) || Directory.Exists(item.VaultPath));
            Console.WriteLine($"{item.Id} {item.Mode} {item.OriginalPath} {item.State} {(conflict ? "位置冲突" : "")}");
        }
        if (all && (Console.IsInputRedirected || !Confirm("将永久解除上述全部保护。失败项保留，确认范围？") ||
            !Confirm("已核对路径和后果，继续逐项恢复？"))) return 1;
        if (!all && !args.Contains("--yes") && !Confirm("确认永久解除此项保护？")) return 1;

        int success = 0;
        var recovery = new RecoveryService(store);
        foreach (var item in targets)
        {
            var result = recovery.RestoreAsync(item.Id, item).GetAwaiter().GetResult();
            if (result.Success) success++;
            Console.WriteLine($"{item.Id} {result.Message}");
        }
        Console.WriteLine($"完成：成功 {success} / 共 {targets.Count}。");
        return success == targets.Count ? 0 : 1;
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

        var result = new RecoveryService(store).RestoreAsync(id).GetAwaiter().GetResult();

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
        Console.WriteLine($"到期时间：{unlockAt:yyyy-MM-dd HH:mm}（需要托盘守护，退出后须重新启动或手动解锁）");
        if (!args.Contains("--yes") && !Confirm("确认继续？"))
        {
            Console.WriteLine("已取消，未做任何改动。");
            return 1;
        }

        ResidentGuard.Ensure();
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

        return messages.Any(m => m.StartsWith("❌") || m.StartsWith("⚠️")) ? 1 : 0;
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

        return messages.Any(m => m.StartsWith("❌") || m.StartsWith("⚠️")) ? 1 : 0;
    }

    private static int Scan(string[] args)
    {
        var root = args.Length > 1 ? args[1] : Directory.GetCurrentDirectory();
        if (!Directory.Exists(root))
        {
            Console.WriteLine($"目录不存在：{root}");
            return 2;
        }

        int found = 0, unknown = 0;
        foreach (var manifestPath in EnumerateManifests(Path.GetFullPath(root)))
        {
            try
            {
                var candidate = RecoveryService.InspectManifest(manifestPath);
                found++;
                Console.WriteLine($"候选 {candidate.Id} {candidate.Mode} {candidate.OriginalPath}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                unknown++;
                Console.Error.WriteLine($"待核对 {manifestPath}：{e.Message}");
            }
        }
        Console.WriteLine($"已检查范围内有 {found} 条内容候选，另有 {unknown} 条须人工核对。未写入账本。");
        return unknown == 0 ? 0 : 1;
    }

    private static int Rebuild(LedgerStore store, string[] args)
    {
        var root = args.Length > 1 && !args[1].StartsWith("--") ? args[1] : Directory.GetCurrentDirectory();
        root = Path.GetFullPath(root);

        var result = store.Load();
        var ledger = result.Ledger;
        var existing = ledger.Items.Select(i => i.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var rejected = 0;
        var candidates = new List<(string Path, ProtectedItem Item)>();
        var added = 0;
        foreach (var manifestPath in EnumerateManifests(root))
        {
            ProtectedItem item;
            try
            {
                item = RecoveryService.InspectManifest(manifestPath);
                if (existing.Contains(item.Id)) continue;
                PathGuard.CheckTarget(item.OriginalPath, ledger, store.DataDirectory);
            }
            catch (Exception ex)
            {
                rejected++;
                Console.Error.WriteLine($"待核对 {manifestPath}：{ex.Message}");
                continue;
            }
            ledger.Items.Add(item);
            candidates.Add((manifestPath, item));
            existing.Add(item.Id);
            added++;
            Console.WriteLine($"候选：{item.Id}  {item.OriginalPath}");
        }

        if (added == 0)
        {
            Console.WriteLine("没有可自动补充的条目。");
            return rejected == 0 ? 0 : 1;
        }

        if (!Confirm($"仅用于取回内容，不恢复密码或权限。将补充 {added} 条待恢复记录，确认？"))
        {
            Console.WriteLine("已取消。");
            return 1;
        }

        using var lease = store.Enter();
        foreach (var candidate in candidates)
        {
            var current = RecoveryService.InspectManifest(candidate.Path);
            if (current.Id != candidate.Item.Id || current.ObjectId != candidate.Item.ObjectId ||
                current.OriginalPath != candidate.Item.OriginalPath || current.Mode != candidate.Item.Mode)
                throw new IOException("清单在预览后变化，请重新核对");
        }
        store.Save(ledger);
        Console.WriteLine($"✅ 已补充 {added} 条。");
        return rejected == 0 ? 0 : 1;
    }

    private static IEnumerable<string> EnumerateManifests(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            PathGuard.CheckChain(current);
            foreach (var file in SafeEnumerate(() => Directory.GetFiles(current, "*" + VaultLayout.ManifestSuffix)))
            {
                yield return file;
            }

            foreach (var dir in SafeEnumerate(() => Directory.GetDirectories(current)))
            {
                try { PathGuard.CheckChain(dir); stack.Push(dir); }
                catch (Exception ex) { Console.Error.WriteLine($"跳过 {dir}：{ex.Message}"); }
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
            Console.Error.WriteLine($"目录未覆盖：{e.Message}");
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
