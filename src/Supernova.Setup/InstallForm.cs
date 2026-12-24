using System.Windows.Forms;
using Supernova.Platform.Windows.Installer;

namespace Supernova.Setup;

/// <summary>命令行触发的静默安装窗口：只显示进度与结果，结束后以退出码回报调用方。</summary>
internal sealed class InstallForm : Form
{
    private readonly InstallOptions _options;
    private readonly TextBox _log;

    public InstallForm(InstallOptions options)
    {
        _options = options;

        Text = "Supernova Lock — 正在安装";
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ClientSize = new System.Drawing.Size(520, 190);
        Font = new System.Drawing.Font("Microsoft YaHei UI", 9F);

        var label = new Label
        {
            Location = new System.Drawing.Point(20, 16),
            Size = new System.Drawing.Size(480, 24),
            Text = "正在安装 Supernova Lock，请勿关闭窗口。",
        };
        Controls.Add(label);

        _log = new TextBox
        {
            Location = new System.Drawing.Point(20, 46),
            Size = new System.Drawing.Size(480, 122),
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
        };
        Controls.Add(_log);

        Shown += OnShown;
    }

    private async void OnShown(object? sender, EventArgs e)
    {
        try
        {
            var source = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
            var result = await InstallService.InstallAsync(source, _options, new Progress<string>(AppendLog));
            AppendLog(result.Message);
            Environment.ExitCode = result.Success ? 0 : 1;
        }
        catch (Exception ex)
        {
            AppendLog($"安装过程出现未预期错误：{ex.Message}");
            Environment.ExitCode = 1;
        }

        DialogResult = Environment.ExitCode == 0 ? DialogResult.OK : DialogResult.Cancel;
        Close();
    }

    private void AppendLog(string line)
        => _log.AppendText($"[{DateTime.Now:HH:mm:ss}] {line}{Environment.NewLine}");
}
