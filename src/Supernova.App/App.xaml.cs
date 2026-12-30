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
    private readonly System.Windows.Threading.DispatcherTimer _heartbeat = new() { Interval = TimeSpan.FromSeconds(10) };
    private EventWaitHandle? _ready;
    private bool _scanning;
    private string? _lastWarning;
    private TrayIcon? _trayIcon;

    private MainWindow? _mainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, error) =>
        {
            if (error.Exception is IOException or UnauthorizedAccessException)
            {
                MessageBox.Show(error.Exception.Message, "操作未完成，请核对账本");
                error.Handled = true;
            }
        };
        SupernovaPaths.EnsureCreated();
        var initial = new LedgerStore(SupernovaPaths.DataDirectory);
        try { initial.InitializeIfNew(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(ex.Message, "账本只读，无法初始化，已停止启动");
            Shutdown();
            return;
        }
        if (initial.Load().Problem is string problem)
        {
            MessageBox.Show(problem, "账本只读，已暂停自动操作");
            Shutdown();
            return;
        }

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

        _heartbeat.Tick += OnUnlockExpiredRequested;
        _heartbeat.Start();
        _ready = ResidentGuard.Ready();
        OnUnlockExpiredRequested(this, EventArgs.Empty);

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
        if (_scanning) return;
        _scanning = true;
        try
        {
            var store = new LedgerStore(SupernovaPaths.DataDirectory);
            var messages = new List<string>(await new AclLockService(store).UnlockExpiredAsync());
            messages.AddRange(await new PasswordModeService(store).RelockExpiredAsync());
            if (messages.Count > 0)
            {
                _trayIcon?.ShowBalloon(string.Join("\n", messages));
                if (_mainWindow?.DataContext is MainViewModel vm) vm.Refresh();
            }
            else if (sender is TrayIcon) _trayIcon?.ShowBalloon("没有到期项目。");
            _lastWarning = null;
        }
        catch (Exception ex)
        {
            if (_lastWarning != ex.Message) _trayIcon?.ShowBalloon($"检查到期项目失败：{ex.Message}");
            _lastWarning = ex.Message;
        }
        finally { _scanning = false; }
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
                MessageBox.Show("无法识别该触发器，或账本中已无对应记录。请先用 snv status 和 snv list 核对条目，保留触发器与保险库。",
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

            ResidentGuard.Ensure();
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
        WriteShellLog("收到右键保护请求");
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

            if (mode == ProtectMode.Timer) ResidentGuard.Ensure();
            var viewModel = new MainViewModel { Mode = mode, Minutes = settings.LastMinutes };
            var result = viewModel.ProtectAsync(normalized, passwordSource, password).GetAwaiter().GetResult();
            WriteShellLog($"结果：Success={result.Success}");
            tray.ShowBalloon(result.Message);
        }
        catch (Exception ex)
        {
            WriteShellLog($"异常类型：{ex.GetType().Name}");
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
        string? warning = null;
        try
        {
            var store = new LedgerStore(SupernovaPaths.DataDirectory);
            var failures = new PasswordModeService(store).RelockAllAsync().GetAwaiter().GetResult()
                .Where(m => m.StartsWith("❌")).ToList();
            if (store.RequireHealthy().Items.Any(i => i.Mode == ProtectMode.Timer))
                failures.Add("托盘退出后，计时锁将等待下次启动或手动解除。");
            if (failures.Count > 0) warning = string.Join("\n", failures);
        }
        catch (Exception ex) { warning = "检查或回锁失败：" + ex.Message; }
        if (warning != null && MessageBox.Show(warning + "\n仍要退出？选择否可保留守护并重试。",
            "尚有未完成的任务", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        _heartbeat.Stop();
        _ready?.Dispose();

        _trayIcon?.Dispose();
        _trayIcon = null;
        Shutdown();
    }
}
