using System.IO;
using System.Windows;

// 同时启用 WPF 与 WinForms（托盘需要 NotifyIcon），此处消解同名类型的二义性
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using Supernova.App.ViewModels;
using Supernova.App.Views;
using Supernova.Core.Models;
using Supernova.Core.Security;
using Supernova.Core.Stores;
using Supernova.Platform.Windows;
using Supernova.Platform.Windows.Services;
using Supernova.Platform.Windows.Shell;
using Supernova.Platform.Windows.Vault;

namespace Supernova.App;

/// <summary>应用程序入口：托盘常驻 + 主窗口生命周期管理。</summary>
public partial class App : Application
{
    private TrayIcon? _trayIcon;

    private MainWindow? _mainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        SupernovaPaths.EnsureCreated();

        // 关闭窗口不退出进程：守护继续负责到期解锁，只有托盘菜单「退出」才真正结束
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        // 双击 .snvault 触发器：此实例只负责验密、临时解锁，随后退出
        if (e.Args.Length >= 2 && e.Args[0].Equals("prompt", StringComparison.OrdinalIgnoreCase))
        {
            HandlePrompt(e.Args[1]);
            Shutdown();
            return;
        }

        // 右键菜单一键加锁：静默执行后气泡提示并延时退出
        if (e.Args.Length >= 3 && e.Args[0].Equals("shell-protect", StringComparison.OrdinalIgnoreCase))
        {
            HandleShellProtect(e.Args[1], e.Args[2]);
            return;
        }

        _trayIcon = new TrayIcon();
        _trayIcon.OpenRequested += (_, _) => ShowMainWindow();
        _trayIcon.UnlockExpiredRequested += OnUnlockExpiredRequested;
        _trayIcon.ExitRequested += (_, _) => ShutdownSafely();

        // 已有密码保护项时确保触发器关联已注册，双击即可唤起密码框（HKCU，免管理员）
        try
        {
            var store = new LedgerStore(SupernovaPaths.DataDirectory);
            if (store.Load().Ledger.Items.Any(i => i.Mode == ProtectMode.Password)
                && !TriggerAssociation.IsEnabled())
            {
                TriggerAssociation.Enable();
            }
        }
        catch (Exception)
        {
            // 注册失败不影响主程序；用户可通过 CLI `snv register on` 手动补注册
        }

        // 开机自启时静默驻留托盘，不弹主窗口
        if (!e.Args.Contains("--startup"))
        {
            ShowMainWindow();
        }
    }

    public void ShowMainWindow()
    {
        if (_mainWindow is null)
        {
            _mainWindow = new MainWindow();
            _mainWindow.Closed += (_, _) => _mainWindow = null;
        }

        _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = WindowState.Normal;
        }

        _mainWindow.Activate();
    }

    /// <summary>主窗口关闭后调用：提示已最小化到托盘。</summary>
    public void NotifyMinimized()
    {
        _trayIcon?.ShowBalloon("已最小化到托盘：计时锁到点仍会自动解锁。");
    }

    private async void OnUnlockExpiredRequested(object? sender, EventArgs e)
    {
        var store = new LedgerStore(SupernovaPaths.DataDirectory);
        var messages = new List<string>(await new AclLockService(store).UnlockExpiredAsync());
        messages.AddRange(await new PasswordModeService(store).RelockExpiredAsync());
        _trayIcon?.ShowBalloon(messages.Count == 0 ? "没有已到点的计时锁或密码会话。" : string.Join("\n", messages));
    }

    /// <summary>双击触发器：弹本软件密码框，校验通过后临时解锁并打开目标。</summary>
    private static void HandlePrompt(string triggerPath)
    {
        try
        {
            var store = new LedgerStore(SupernovaPaths.DataDirectory);
            var service = new PasswordModeService(store);
            var id = service.FindIdByTrigger(triggerPath);
            if (string.IsNullOrWhiteSpace(id))
            {
                MessageBox.Show("无法识别该触发器，或账本中已无对应记录。仍可使用命令行工具 snv recover --all 还原数据。",
                    "Supernova Lock", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var displayName = Path.GetFileName(triggerPath);
            const string suffix = ".snvault";
            if (displayName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                displayName = displayName[..^suffix.Length];
            }

            var prompt = new PasswordPromptWindow(
                $"请输入密码以临时打开：{displayName}\n会话到期后会自动恢复保护。");
            if (prompt.ShowDialog() != true)
            {
                return;
            }

            var result = service.OpenAsync(id, prompt.Password).GetAwaiter().GetResult();
            if (!result.Success)
            {
                MessageBox.Show(result.Message, "Supernova Lock", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"打开失败：{ex.Message}", "Supernova Lock", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>右键菜单静默执行保护：完成后托盘气泡提示，延时退出让提示可见。</summary>
    private static void HandleShellProtect(string modeToken, string path)
    {
        WriteShellLog($"收到右键保护请求：mode={modeToken}, path={path}");
        var tray = new TrayIcon();
        try
        {
            var dataDirectory = SupernovaPaths.DataDirectory;
            var settings = new SettingsStore(dataDirectory).LoadAsync().GetAwaiter().GetResult();
            var store = new LedgerStore(dataDirectory);

            ProtectMode mode;
            if (modeToken.Equals("last", StringComparison.OrdinalIgnoreCase))
            {
                mode = settings.LastMode;
            }
            else if (!ContextMenuRegistration.TryParseModeToken(modeToken, out mode))
            {
                tray.ShowBalloon($"无法识别的保护方式：{modeToken}");
                return;
            }

            if (string.IsNullOrWhiteSpace(path) || (!File.Exists(path) && !Directory.Exists(path)))
            {
                tray.ShowBalloon("目标已不存在，未做任何改动。");
                return;
            }

            var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (normalized.Contains(VaultLayout.ContainerName, StringComparison.OrdinalIgnoreCase)
                || normalized.EndsWith(".snvault", StringComparison.OrdinalIgnoreCase))
            {
                tray.ShowBalloon("保险库内部对象与触发器不可再次保护。");
                return;
            }

            var passwordSource = PasswordSource.None;
            string? password = null;
            if (mode == ProtectMode.Password)
            {
                var setup = new PasswordSetupWindow(MasterPasswordService.IsEnabled(store.Load().Ledger));
                if (setup.ShowDialog() != true)
                {
                    return;
                }

                passwordSource = setup.Source;
                password = setup.Password;
            }

            var viewModel = new MainViewModel { Mode = mode, Minutes = settings.LastMinutes };
            var result = viewModel.ProtectAsync(normalized, passwordSource, password).GetAwaiter().GetResult();
            WriteShellLog($"结果：Success={result.Success}, {result.Message}");
            tray.ShowBalloon(result.Message);
        }
        catch (Exception ex)
        {
            WriteShellLog($"异常：{ex}");
            tray.ShowBalloon($"保护失败：{ex.Message}");
        }
        finally
        {
            // 气泡由系统弹出，留出展示时间再释放托盘并退出进程
            _ = Task.Delay(TimeSpan.FromSeconds(4)).ContinueWith(_ =>
                Application.Current.Dispatcher.Invoke(() =>
                {
                    tray.Dispose();
                    Application.Current.Shutdown();
                }));
        }
    }

    private static void WriteShellLog(string message)
    {
        try
        {
            Directory.CreateDirectory(SupernovaPaths.LogDirectory);
            File.AppendAllText(
                Path.Combine(SupernovaPaths.LogDirectory, "shell-protect.log"),
                $"{DateTimeOffset.Now:O}  {message}{Environment.NewLine}");
        }
        catch (Exception)
        {
            // 日志失败不影响保护流程
        }
    }

    private void ShutdownSafely()
    {
        // 正常退出：收回所有临时会话（崩坏时由下次启动自愈继续，数据始终可还原）
        try
        {
            var store = new LedgerStore(SupernovaPaths.DataDirectory);
            new PasswordModeService(store).RelockAllAsync().GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            // 回保护失败不阻塞退出，账本记录完整，下次启动/CLI 可重试
        }

        _trayIcon?.Dispose();
        _trayIcon = null;
        Shutdown();
    }
}
