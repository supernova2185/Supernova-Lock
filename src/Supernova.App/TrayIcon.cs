using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace Supernova.App;

/// <summary>
/// 托盘常驻（U4）：主窗口关闭后进程不退出，继续负责计时锁到期解锁。
/// 托盘图标本身也在 App 层，Platform / Core 不感知 UI。
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private readonly NotifyIcon _notifyIcon;

    public TrayIcon()
    {
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Resources", "Supernova.ico");

        _notifyIcon = new NotifyIcon
        {
            Icon = File.Exists(iconPath) ? new Icon(iconPath) : SystemIcons.Application,
            Text = "Supernova Lock — 超新星文件锁",
            Visible = true,
            ContextMenuStrip = BuildMenu(),
        };

        _notifyIcon.DoubleClick += (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty);
    }

    public event EventHandler? OpenRequested;

    public event EventHandler? UnlockExpiredRequested;

    public event EventHandler? ExitRequested;

    public void ShowBalloon(string message, string title = "Supernova Lock")
    {
        _notifyIcon.ShowBalloonTip(5000, title, message, ToolTipIcon.Info);
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
    }

    private ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip();

        var openItem = new ToolStripMenuItem("打开主界面");
        openItem.Click += (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(openItem);

        var unlockItem = new ToolStripMenuItem("解锁已到点的计时锁");
        unlockItem.Click += (_, _) => UnlockExpiredRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(unlockItem);

        menu.Items.Add(new ToolStripSeparator());

        var exitItem = new ToolStripMenuItem("退出");
        exitItem.Click += (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(exitItem);

        return menu;
    }
}
