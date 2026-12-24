using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

// 同时启用 WPF 与 WinForms（托盘需要 NotifyIcon），此处消解同名类型的二义性
using DragEventArgs = System.Windows.DragEventArgs;
using DragDropEffects = System.Windows.DragDropEffects;
using DataFormats = System.Windows.DataFormats;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using Supernova.App.ViewModels;
using Supernova.Core.Models;

namespace Supernova.App.Views;

/// <summary>主窗口：拖放加锁（隐藏 / 计时锁）、清单展示与解锁操作（M3）。</summary>
public partial class MainWindow
{
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(10);

    private readonly MainViewModel _viewModel;

    private readonly DispatcherTimer _heartbeat;

    public MainWindow()
    {
        InitializeComponent();
        _viewModel = (MainViewModel)DataContext;
        _heartbeat = new DispatcherTimer { Interval = HeartbeatInterval };
        _heartbeat.Tick += OnHeartbeat;
        _heartbeat.Start();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        // 启动即自愈：中间态收敛 + 到点的计时锁立即解锁
        var messages = await _viewModel.HealAsync();
        if (messages.Any(m => m.StartsWith("❌") || m.StartsWith("⚠️")))
        {
            MessageBox.Show(this, string.Join(Environment.NewLine, messages), "Supernova Lock — 自愈结果",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>心跳：解锁已到点的计时锁（到点必解锁，不依赖用户操作）。</summary>
    private async void OnHeartbeat(object? sender, EventArgs e)
    {
        if (_viewModel.IsBusy)
        {
            return;
        }

        var messages = await _viewModel.UnlockExpiredAsync();
        if (messages.Count > 0)
        {
            MessageBox.Show(this, string.Join(Environment.NewLine, messages), "Supernova Lock — 定时事件",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e) => _viewModel.Refresh();

    private async void OnHealClick(object sender, RoutedEventArgs e)
    {
        var messages = await _viewModel.HealAsync();
        MessageBox.Show(this, messages.Count == 0 ? "无需修复，账本状态一致。" : string.Join(Environment.NewLine, messages),
            "Supernova Lock — 自愈结果", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async void OnRestoreClick(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: string id })
        {
            return;
        }

        var confirm = MessageBox.Show(this, "确认立即解除该对象的保护？", "Supernova Lock — 解除保护",
            MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        var result = await _viewModel.RestoreAsync(id);
        MessageBox.Show(this, result.Message, "Supernova Lock",
            MessageBoxButton.OK, result.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private void OnOpenDataDirectoryClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = _viewModel.DataDirectory,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"无法打开数据目录：{ex.Message}", "Supernova Lock",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    /// <summary>关闭窗口 = 最小化到托盘：守护进程继续负责到期解锁。</summary>
    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        e.Cancel = true;
        Hide();
        ((App)System.Windows.Application.Current).NotifyMinimized();
    }

    private void OnMasterPasswordClick(object sender, RoutedEventArgs e)
    {
        var dialog = new MasterPasswordWindow { Owner = this };
        if (dialog.ShowDialog() == true)
        {
            _viewModel.Refresh();
        }
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            return;
        }

        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0)
        {
            return;
        }

        e.Handled = true;

        var isPassword = _viewModel.Mode == ProtectMode.Password;
        var passwordSource = PasswordSource.None;
        string? password = null;

        if (isPassword)
        {
            var setup = new PasswordSetupWindow(_viewModel.MasterEnabled) { Owner = this };
            if (setup.ShowDialog() != true)
            {
                return;
            }

            passwordSource = setup.Source;
            password = setup.Password;
        }

        var description = _viewModel.Mode switch
        {
            ProtectMode.Password => passwordSource == PasswordSource.Master
                ? "方式：密码（复用主密码）\n说明：内容搬入隐藏保险库，原位留下触发器；双击输入主密码后临时打开，超时自动恢复保护。"
                : "方式：密码（独立密码）\n说明：内容搬入隐藏保险库，原位留下触发器；双击输入该条目的独立密码后临时打开，超时自动恢复保护。",
            ProtectMode.Timer =>
                $"方式：计时锁（{_viewModel.Minutes} 分钟后自动解锁）\n说明：对象仍可见，但双击会被拒绝访问；到点自动解锁。",
            ProtectMode.ReadOnly =>
                "方式：只读\n说明：可以打开浏览，但不能改、删、新增；解除后恢复原样。",
            ProtectMode.HiddenLocked =>
                "方式：隐藏 + 锁定\n说明：原位消失，且即使找到保险库文件也打不开；可随时还原。",
            _ => "方式：隐藏（搬入保险库）\n说明：原位消失，资源管理器默认看不到；可随时还原。",
        };

        foreach (var path in paths)
        {
            var confirm = MessageBox.Show(this, $"即将保护：\n{path}\n\n{description}",
                "Supernova Lock — 添加保护", MessageBoxButton.YesNo, MessageBoxImage.Question);

            if (confirm != MessageBoxResult.Yes)
            {
                continue;
            }

            var result = await _viewModel.ProtectAsync(path, passwordSource, password);
            if (!result.Success)
            {
                MessageBox.Show(this, result.Message, "Supernova Lock", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _heartbeat.Stop();
        base.OnClosed(e);
    }
}
