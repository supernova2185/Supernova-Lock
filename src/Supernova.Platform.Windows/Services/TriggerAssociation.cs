using Microsoft.Win32;
using Supernova.Platform.Windows.Shell;

namespace Supernova.Platform.Windows.Services;

/// <summary>
/// 把 <c>.snvault</c> 触发器注册到 HKCU（免管理员）：双击时唤起本软件密码框（F5）。
/// 只在当前用户下写入，不涉及 HKLM / HKCR。
/// </summary>
public static class TriggerAssociation
{
    public const string Extension = ".snvault";

    private const string KeyPath = @"Software\Classes\" + Extension;

    /// <summary>当前用户是否已注册触发器文件类型。</summary>
    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
        return key?.OpenSubKey(@"shell\open\command")?.GetValue(string.Empty) is not null;
    }

    /// <summary>注册触发器；<paramref name="uiExecutable"/> 省略时取当前 snv.exe 同目录的 Supernova.UI.exe。</summary>
    public static bool Enable(string? uiExecutable = null)
    {
        try
        {
            var exe = ResolveExecutable(uiExecutable);
            using var root = Registry.CurrentUser.CreateSubKey(KeyPath);
            root.SetValue(string.Empty, "Supernova Lock 密码触发器");
            using (var icon = root.CreateSubKey("DefaultIcon"))
            {
                // 文件夹图标：触发器视觉上尽量接近被保护的文件夹
                icon.SetValue(string.Empty, @"%SystemRoot%\System32\shell32.dll,3");
            }

            using (var command = root.CreateSubKey(@"shell\open\command"))
            {
                command.SetValue(string.Empty, $"\"{exe}\" prompt \"%1\"");
            }

            return true;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    /// <summary>注销触发器文件类型；不删除任何触发器文件本身。</summary>
    public static bool Disable()
    {
        try
        {
            if (Registry.CurrentUser.OpenSubKey(KeyPath) is null)
            {
                return true;
            }

            Registry.CurrentUser.DeleteSubKeyTree(KeyPath, throwOnMissingSubKey: false);
            return true;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    /// <summary>当前注册的打开命令（便于诊断）。</summary>
    public static string? GetCommand()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Classes\" + Extension + @"\shell\open\command");
        return key?.GetValue(string.Empty) as string;
    }

    private static string ResolveExecutable(string? uiExecutable)
        => UiExecutableResolver.Resolve(uiExecutable);
}
