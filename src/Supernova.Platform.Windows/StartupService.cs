using Microsoft.Win32;
using Supernova.Platform.Windows.Services;

namespace Supernova.Platform.Windows;

/// <summary>
/// 开机自启：写 HKCU\...\Run（当前用户级，不需要管理员权限）。
/// 便携版与安装版共用同一开关，写入的是当前可执行文件的完整路径。
/// </summary>
public static class StartupService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    private const string ValueName = "SupernovaLock";

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            var value = key?.GetValue(ValueName) as string;
            return !string.IsNullOrWhiteSpace(value);
        }
        catch (Exception e) when (e is System.Security.SecurityException or ObjectDisposedException or IOException)
        {
            return false;
        }
    }

    public static string? GetCommand()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(ValueName) as string;
        }
        catch (Exception e) when (e is System.Security.SecurityException or ObjectDisposedException or IOException)
        {
            return null;
        }
    }

    /// <summary>开启自启。<paramref name="executablePath"/> 为 exe 完整路径；为空时使用当前进程主模块路径。</summary>
    public static OperationResult Enable(string? executablePath = null)
    {
        try
        {
            var command = string.IsNullOrWhiteSpace(executablePath)
                ? Shell.UiExecutableResolver.Resolve()
                : executablePath;

            if (string.IsNullOrWhiteSpace(command))
            {
                return new OperationResult(false, "无法确定可执行文件路径");
            }

            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
            key.SetValue(ValueName, $"\"{command}\" --startup");
            return new OperationResult(true, $"已开启开机自启：{command}");
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return new OperationResult(false, $"写入注册表失败：{e.Message}");
        }
    }

    public static OperationResult Disable()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key is null)
            {
                return new OperationResult(true, "自启项不存在，无需关闭");
            }

            if (key.GetValue(ValueName) is null)
            {
                return new OperationResult(true, "自启项不存在，无需关闭");
            }

            key.DeleteValue(ValueName, throwOnMissingValue: false);
            return new OperationResult(true, "已关闭开机自启");
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return new OperationResult(false, $"修改注册表失败：{e.Message}");
        }
    }
}
