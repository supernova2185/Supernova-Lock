using Microsoft.Win32;

namespace Supernova.Platform.Windows.Installer;

/// <summary>
/// 当前用户的「应用和功能」卸载入口（M6）。只写 HKCU，不需要管理员权限；
/// 卸载命令指向安装目录中的 Supernova.Setup.exe，由安装引导负责安全卸载。
/// </summary>
public static class UninstallRegistration
{
    /// <summary>产品显示名。</summary>
    public const string ProductName = "Supernova Lock";

    /// <summary>与发布脚本一致的产品版本。</summary>
    public const string Version = "1.0.0";

    private const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\SupernovaLock";

    /// <summary>卸载入口是否已存在。</summary>
    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
        return key?.GetValue("UninstallString") is not null;
    }

    /// <summary>写入或刷新卸载入口。<paramref name="uiExecutable"/> 为安装后的主程序完整路径。</summary>
    public static bool Enable(string uiExecutable)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uiExecutable);

        try
        {
            var directory = Path.GetDirectoryName(uiExecutable) ?? string.Empty;
            var setup = Path.Combine(directory, "Supernova.Setup.exe");

            using var key = Registry.CurrentUser.CreateSubKey(KeyPath);
            key.SetValue("DisplayName", $"{ProductName} {Version}（超新星文件锁）");
            key.SetValue("DisplayVersion", Version);
            key.SetValue("Publisher", "Supernova Lock");
            key.SetValue("DisplayIcon", $"{uiExecutable},0");
            key.SetValue("InstallLocation", directory);
            key.SetValue("UninstallString", $"\"{setup}\" --uninstall");
            key.SetValue("QuietUninstallString", $"\"{setup}\" --uninstall --yes");
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            return true;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return false;
        }
    }

    /// <summary>只删除本软件创建的卸载入口，不触碰其它程序条目。</summary>
    public static bool Disable()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
            if (key is null)
            {
                return true;
            }

            Registry.CurrentUser.DeleteSubKeyTree(KeyPath, throwOnMissingSubKey: false);
            return true;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return false;
        }
    }

    /// <summary>读取卸载命令（便于诊断）。</summary>
    public static string? GetUninstallCommand()
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
        return key?.GetValue("UninstallString") as string;
    }
}
