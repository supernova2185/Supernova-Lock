using System.Windows.Forms;
using Supernova.Platform.Windows.Installer;

namespace Supernova.Setup;

/// <summary>卸载确认窗口：二次确认 + 后果说明，前置检查有保护项时阻止卸载。</summary>
internal sealed class UninstallForm : Form
{
    private readonly bool _quiet;
    private readonly UninstallCheck _check;
    private readonly CheckBox _ack;
    private readonly TextBox _input;
    private readonly TextBox _log;
    private readonly Button _confirm;

    public UninstallForm(bool quiet)
    {
        _quiet = quiet;
        _check = InstallService.CheckUninstall();

        Text = "卸载 Supernova Lock";
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ClientSize = new System.Drawing.Size(560, 400);
        Font = new System.Drawing.Font("Microsoft YaHei UI", 9F);

        var warning = new Label
        {
            Location = new System.Drawing.Point(24, 18),
            Size = new System.Drawing.Size(510, 78),
            Text = "卸载将删除：安装目录中的程序文件，以及本软件创建的右键菜单、开机自启、触发器关联与卸载入口。\r\n"
                   + "卸载不会删除：账本、日志、保险库中的受保护数据（%LOCALAPPDATA%\\Supernova\\）。\r\n"
                   + "如果仍有受保护项，卸载会被阻止，请先用 snv recover --all --yes 还原。",
        };
        Controls.Add(warning);

        var blockers = new Label
        {
            Location = new System.Drawing.Point(24, 104),
            Size = new System.Drawing.Size(510, 46),
            ForeColor = _check.CanUninstall ? System.Drawing.Color.DarkGreen : System.Drawing.Color.DarkRed,
            Text = _check.CanUninstall
                ? "前置检查通过：" + _check.Message
                : _check.Message + "\r\n" + string.Join("\r\n", _check.BlockingItems),
        };
        Controls.Add(blockers);

        _ack = new CheckBox
        {
            Location = new System.Drawing.Point(24, 160),
            Size = new System.Drawing.Size(510, 24),
            Text = "我已了解：账本、日志与保险库数据会保留，后续可用便携版或应急工具恢复。",
            Checked = quiet,
            Enabled = !quiet,
        };
        _ack.CheckedChanged += (_, _) => UpdateConfirm();
        Controls.Add(_ack);

        var inputLabel = new Label
        {
            Location = new System.Drawing.Point(24, 192),
            Size = new System.Drawing.Size(90, 24),
            Text = "输入「卸载」确认：",
        };
        Controls.Add(inputLabel);

        _input = new TextBox
        {
            Location = new System.Drawing.Point(118, 189),
            Size = new System.Drawing.Size(120, 25),
            Text = quiet ? "卸载" : string.Empty,
            Enabled = !quiet,
        };
        _input.TextChanged += (_, _) => UpdateConfirm();
        Controls.Add(_input);

        _log = new TextBox
        {
            Location = new System.Drawing.Point(24, 226),
            Size = new System.Drawing.Size(510, 96),
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
        };
        Controls.Add(_log);

        _confirm = new Button
        {
            Location = new System.Drawing.Point(24, 336),
            Size = new System.Drawing.Size(120, 32),
            Text = "确认卸载",
        };
        _confirm.Click += OnConfirmClick;
        Controls.Add(_confirm);

        var cancel = new Button
        {
            Location = new System.Drawing.Point(414, 336),
            Size = new System.Drawing.Size(120, 32),
            Text = "取消",
        };
        cancel.Click += (_, _) => Close();
        Controls.Add(cancel);

        UpdateConfirm();
        Shown += async (_, _) =>
        {
            if (_quiet)
            {
                await RunUninstallAsync();
            }
        };
    }

    private void UpdateConfirm()
        => _confirm.Enabled = _check.CanUninstall
                              && _ack.Checked
                              && string.Equals(_input.Text.Trim(), "卸载", StringComparison.Ordinal);

    private async void OnConfirmClick(object? sender, EventArgs e)
        => await RunUninstallAsync();

    private async Task RunUninstallAsync()
    {
        _confirm.Enabled = false;
        _ack.Enabled = false;
        _input.Enabled = false;

        var progress = new Progress<string>(AppendLog);
        try
        {
            var result = await InstallService.UninstallAsync(progress);
            if (!_quiet)
            {
                MessageBox.Show(this, result.Message, result.Success ? "卸载完成" : "卸载失败",
                    MessageBoxButtons.OK, result.Success ? MessageBoxIcon.Information : MessageBoxIcon.Error);
            }
            else
            {
                AppendLog(result.Message);
                Environment.ExitCode = result.Success ? 0 : 1;
            }

            if (result.Success)
            {
                DialogResult = DialogResult.OK;
                Close();
                return;
            }
        }
        catch (Exception ex)
        {
            if (_quiet)
            {
                AppendLog($"卸载过程出现未预期错误：{ex.Message}");
                Environment.ExitCode = 1;
            }
            else
            {
                MessageBox.Show(this, $"卸载过程出现未预期错误：{ex.Message}", "卸载失败",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        _ack.Enabled = !_quiet;
        _input.Enabled = !_quiet;
        UpdateConfirm();
    }

    private void AppendLog(string line)
        => _log.AppendText($"[{DateTime.Now:HH:mm:ss}] {line}{Environment.NewLine}");
}
