using System.Windows.Forms;
using Supernova.Platform.Windows;
using Supernova.Platform.Windows.Installer;
using Supernova.Platform.Windows.Services;
using Supernova.Platform.Windows.Shell;

namespace Supernova.Setup;

/// <summary>安装向导：固定安装目录、可选项、执行日志与卸载入口。</summary>
internal sealed class SetupForm : Form
{
    private readonly CheckBox _autoStart;
    private readonly CheckBox _contextMenu;
    private readonly CheckBox _trigger;
    private readonly TextBox _log;
    private readonly Button _install;
    private readonly Button _uninstall;

    public SetupForm()
    {
        Text = "Supernova Lock 1.0.0 — 安装";
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ClientSize = new System.Drawing.Size(580, 450);
        Font = new System.Drawing.Font("Microsoft YaHei UI", 9F);

        var title = new Label
        {
            Text = "Supernova Lock / 超新星文件锁",
            Location = new System.Drawing.Point(24, 20),
            Size = new System.Drawing.Size(430, 28),
            Font = new System.Drawing.Font("Microsoft YaHei UI", 15F, System.Drawing.FontStyle.Bold),
        };
        Controls.Add(title);

        var summary = new Label
        {
            Text = "安装到当前用户目录，无需管理员权限；不会修改 HKLM / HKCR。",
            Location = new System.Drawing.Point(24, 52),
            Size = new System.Drawing.Size(520, 22),
        };
        Controls.Add(summary);

        var options = new GroupBox
        {
            Text = "安装选项",
            Location = new System.Drawing.Point(24, 86),
            Size = new System.Drawing.Size(530, 118),
        };
        _autoStart = new CheckBox
        {
            Text = "开机自启（写 HKCU\\Run，静默驻留托盘）",
            Location = new System.Drawing.Point(16, 26),
            Size = new System.Drawing.Size(490, 22),
            Checked = StartupService.IsEnabled(),
        };
        _contextMenu = new CheckBox
        {
            Text = "资源管理器右键菜单（Win11 需「显示更多选项」）",
            Location = new System.Drawing.Point(16, 54),
            Size = new System.Drawing.Size(490, 22),
            Checked = ContextMenuRegistration.IsEnabled(),
        };
        _trigger = new CheckBox
        {
            Text = ".snvault 密码触发器双击关联",
            Location = new System.Drawing.Point(16, 82),
            Size = new System.Drawing.Size(490, 22),
            Checked = TriggerAssociation.IsEnabled(),
        };
        options.Controls.AddRange([_autoStart, _contextMenu, _trigger]);
        Controls.Add(options);

        var pathLabel = new Label
        {
            Text = $"安装目录：{InstallService.InstallDirectory}",
            Location = new System.Drawing.Point(24, 214),
            Size = new System.Drawing.Size(530, 22),
        };
        Controls.Add(pathLabel);

        var dataLabel = new Label
        {
            Text = $"数据目录（不随卸载删除）：{InstallService.DataDirectory}",
            Location = new System.Drawing.Point(24, 238),
            Size = new System.Drawing.Size(530, 22),
        };
        Controls.Add(dataLabel);

        _log = new TextBox
        {
            Location = new System.Drawing.Point(24, 270),
            Size = new System.Drawing.Size(530, 118),
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            BackColor = System.Drawing.Color.White,
        };
        Controls.Add(_log);

        _install = new Button
        {
            Text = "开始安装",
            Location = new System.Drawing.Point(24, 402),
            Size = new System.Drawing.Size(120, 32),
        };
        _install.Click += OnInstallClick;
        Controls.Add(_install);

        _uninstall = new Button
        {
            Text = "卸载…",
            Location = new System.Drawing.Point(156, 402),
            Size = new System.Drawing.Size(100, 32),
            Enabled = InstallService.IsInstalled() || UninstallRegistration.IsEnabled(),
        };
        _uninstall.Click += (_, _) =>
        {
            using var form = new UninstallForm(quiet: false);
            if (form.ShowDialog(this) == DialogResult.OK)
            {
                _uninstall.Enabled = InstallService.IsInstalled() || UninstallRegistration.IsEnabled();
            }
        };
        Controls.Add(_uninstall);

        var close = new Button
        {
            Text = "关闭",
            Location = new System.Drawing.Point(434, 402),
            Size = new System.Drawing.Size(120, 32),
        };
        close.Click += (_, _) => Close();
        Controls.Add(close);

        AppendLog(InstallService.IsInstalled() ? "检测到已安装，可直接重新安装（会保留账本与数据）。" : "尚未安装，请确认选项后点击「开始安装」。");
    }

    private async void OnInstallClick(object? sender, EventArgs e)
    {
        _install.Enabled = false;
        _uninstall.Enabled = false;

        var progress = new Progress<string>(AppendLog);
        var source = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        var options = new InstallOptions(_autoStart.Checked, _contextMenu.Checked, _trigger.Checked);

        try
        {
            var result = await InstallService.InstallAsync(source, options, progress);
            MessageBox.Show(this, result.Message, result.Success ? "安装完成" : "安装失败",
                MessageBoxButtons.OK, result.Success ? MessageBoxIcon.Information : MessageBoxIcon.Error);
            if (result.Success)
            {
                _uninstall.Enabled = true;
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"安装过程出现未预期错误：{ex.Message}", "安装失败",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _install.Enabled = true;
            _uninstall.Enabled = InstallService.IsInstalled() || UninstallRegistration.IsEnabled();
        }
    }

    private void AppendLog(string line)
        => _log.AppendText($"[{DateTime.Now:HH:mm:ss}] {line}{Environment.NewLine}");
}
