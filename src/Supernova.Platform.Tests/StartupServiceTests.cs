using Supernova.Platform.Windows;
using Xunit;

namespace Supernova.Platform.Tests;

/// <summary>开机自启（HKCU Run）开关验证：只供隔离环境人工验证。</summary>
public sealed class StartupServiceTests
{
    [Fact(Skip = "需要专用 Windows 测试账户，禁止修改当前用户 Run 项")]
    public void Enable_写入后可读回且开关为真()
    {
        var result = StartupService.Enable(@"C:\Program Files\Supernova\Supernova.UI.exe");

        Assert.True(result.Success, result.Message);
        Assert.True(StartupService.IsEnabled());
        Assert.Contains("Supernova.UI.exe", StartupService.GetCommand() ?? string.Empty);
    }

    [Fact(Skip = "需要专用 Windows 测试账户，禁止修改当前用户 Run 项")]
    public void Disable_关闭后开关为假()
    {
        StartupService.Enable(@"C:\Program Files\Supernova\Supernova.UI.exe");

        var result = StartupService.Disable();

        Assert.True(result.Success, result.Message);
        Assert.False(StartupService.IsEnabled());
    }

    [Fact(Skip = "需要专用 Windows 测试账户，禁止修改当前用户 Run 项")]
    public void Disable_未开启时也不会报错()
    {
        StartupService.Disable();

        var result = StartupService.Disable();

        Assert.True(result.Success, result.Message);
    }
}
