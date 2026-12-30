using Microsoft.Win32;
using Supernova.Core.Models;

namespace Supernova.Platform.Windows.Shell;

/// <summary>
/// 资源管理器经典右键菜单注册（U2）。只写 HKCU，标准用户免管理员；
/// 用专用标记区分本软件与第三方菜单，反注册只删自己创建的部分。
/// </summary>
public static class ContextMenuRegistration
{
    internal const string MarkerName = "SupernovaRegistered";

    internal const string MarkerValue = "1";

    internal static readonly string[] _roots =
    [
        @"Software\Classes\*\shell\Supernova",
        @"Software\Classes\Directory\shell\Supernova",
    ];

    internal static readonly (string Token, ProtectMode Mode, string Text)[] _modes =
    [
        ("hidden", ProtectMode.Hidden, "隐藏（搬入保险库）"),
        ("hiddenlocked", ProtectMode.HiddenLocked, "隐藏+锁定（打不开）"),
        ("timer", ProtectMode.Timer, "计时锁（到点解锁）"),
        ("readonly", ProtectMode.ReadOnly, "只读（可看不可改）"),
        ("password", ProtectMode.Password, "密码（输入密码后临时打开）"),
    ];

    /// <summary>文件与文件夹两处菜单是否已由本软件注册。</summary>
    public static bool IsEnabled() => _roots.All(IsRegistered);

    /// <summary>读取顶层一键命令（便于诊断）。</summary>
    public static string? GetCommand()
    {
        using var key = Registry.CurrentUser.OpenSubKey(_roots[0] + @"\command");
        return key?.GetValue(string.Empty) as string;
    }

    /// <summary>读取顶层菜单文案。</summary>
    public static string? GetMenuText()
    {
        using var key = Registry.CurrentUser.OpenSubKey(_roots[0]);
        return key?.GetValue(string.Empty) as string;
    }

    /// <summary>注册右键菜单；若同路径已有第三方菜单则拒绝覆盖。</summary>
    public static bool Enable(string? uiExecutable = null)
    {
        try
        {
            foreach (var root in _roots)
            {
                using var existing = Registry.CurrentUser.OpenSubKey(root);
                if (existing?.GetValue(MarkerName) as string != MarkerValue
                    && existing?.GetValue(string.Empty) is not null)
                {
                    return false;
                }
            }

            var exe = ResolveExecutable(uiExecutable);
            foreach (var root in _roots)
            {
                using var key = Registry.CurrentUser.CreateSubKey(root);
                key.SetValue(string.Empty, "Supernova 加锁（上次模式）");
                key.SetValue(MarkerName, MarkerValue);
                key.SetValue("Icon", $"{exe},0");

                using (var command = key.CreateSubKey("command"))
                {
                    command.SetValue(string.Empty, CommandFor(exe, "last"));
                }

                foreach (var (token, _, text) in _modes)
                {
                    using var modeKey = key.CreateSubKey($@"shell\{token}");
                    modeKey.SetValue(string.Empty, text);
                    using var modeCommand = modeKey.CreateSubKey("command");
                    modeCommand.SetValue(string.Empty, CommandFor(exe, token));
                }
            }

            return true;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    /// <summary>只删除带本软件标记的菜单键；未注册时不做任何改动。</summary>
    public static bool Disable()
    {
        try
        {
            foreach (var root in _roots)
            {
                using (var key = Registry.CurrentUser.OpenSubKey(root))
                {
                    if (key?.GetValue(MarkerName) as string != MarkerValue)
                    {
                        continue;
                    }
                }

                Registry.CurrentUser.DeleteSubKeyTree(root, throwOnMissingSubKey: false);
            }

            return true;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    /// <summary>更新顶层「上次：XXX」文案；未注册时静默跳过。</summary>
    public static void UpdateLastMode(ProtectMode mode, int minutes)
    {
        if (!IsEnabled())
        {
            return;
        }

        var text = mode == ProtectMode.Timer
            ? $"Supernova 加锁（上次：计时锁 {minutes} 分钟）"
            : $"Supernova 加锁（上次：{EnumText.ToDisplay(mode)}）";

        try
        {
            foreach (var root in _roots)
            {
                using var key = Registry.CurrentUser.OpenSubKey(root, writable: true);
                key?.SetValue(string.Empty, text);
            }
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException)
        {
            // 文案更新失败不影响菜单功能
        }
    }

    /// <summary>把右键菜单模式标记解析为保护模式；"last" 由调用方读设置后解析。</summary>
    public static bool TryParseModeToken(string token, out ProtectMode mode)
    {
        foreach (var (candidate, value, _) in _modes)
        {
            if (string.Equals(candidate, token, StringComparison.OrdinalIgnoreCase))
            {
                mode = value;
                return true;
            }
        }

        mode = default;
        return false;
    }

    private static bool IsRegistered(string path)
    {
        using var key = Registry.CurrentUser.OpenSubKey(path);
        return key?.GetValue(MarkerName) as string == MarkerValue;
    }

    internal static string CommandFor(string exe, string token)
        => $"\"{exe}\" shell-protect {token} \"%1\"";

    private static string ResolveExecutable(string? uiExecutable)
        => UiExecutableResolver.Resolve(uiExecutable);
}
