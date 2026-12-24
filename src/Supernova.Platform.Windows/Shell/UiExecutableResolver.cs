namespace Supernova.Platform.Windows.Shell;

/// <summary>定位 Supernova.UI.exe：右键 / 触发器命令必须指向 WPF 主程序而非 snv.exe。</summary>
internal static class UiExecutableResolver
{
    private const string UiName = "Supernova.UI.exe";

    public static string Resolve(string? explicitPath = null)
    {
        // 显式传入即视为调用方已确认，允许指向尚未部署的安装路径
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return Path.GetFullPath(explicitPath);
        }

        var installed = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Supernova", "App", UiName);

        foreach (var candidate in new[] { Path.Combine(AppContext.BaseDirectory, UiName), installed })
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        var running = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(running)
            && Path.GetFileName(running).Equals(UiName, StringComparison.OrdinalIgnoreCase))
        {
            return running;
        }

        // 都没找到时仍写出预期安装路径，便于安装版（M6）落地后自动生效
        return installed;
    }
}
