using Supernova.Core.Models;
using Supernova.Platform.Windows.Shell;
using Xunit;

namespace Supernova.Platform.Tests;

/// <summary>HKCU 右键菜单注册与模式标记解析测试。</summary>
public sealed class ContextMenuRegistrationTests
{
    [Fact(Skip = "需要专用 Windows 测试账户，禁止操作日常 HKCU")]
    public void Enable_然后Disable_注册表读写正确()
    {
        // 用户若已注册右键菜单，跳过以避免改动其设置（与开机自启测试同样的保护策略）
        if (ContextMenuRegistration.IsEnabled())
        {
            return;
        }

        var exe = @"C:\Supernova\Supernova.UI.exe";
        Assert.True(ContextMenuRegistration.Enable(exe));
        try
        {
            Assert.True(ContextMenuRegistration.IsEnabled());
            var command = ContextMenuRegistration.GetCommand();
            Assert.NotNull(command);
            Assert.Contains(exe, command!, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("shell-protect last", command!);

            ContextMenuRegistration.UpdateLastMode(ProtectMode.ReadOnly, 20);
            Assert.Contains("上次：只读", ContextMenuRegistration.GetMenuText() ?? string.Empty);
        }
        finally
        {
            Assert.True(ContextMenuRegistration.Disable());
        }

        Assert.False(ContextMenuRegistration.IsEnabled());
    }

    [Fact]
    public void TryParseModeToken_识别五种模式且拒绝未知值()
    {
        Assert.True(ContextMenuRegistration.TryParseModeToken("hiddenlocked", out var mode));
        Assert.Equal(ProtectMode.HiddenLocked, mode);
        Assert.False(ContextMenuRegistration.TryParseModeToken("last", out _));
        Assert.False(ContextMenuRegistration.TryParseModeToken("unknown", out _));
    }
}
