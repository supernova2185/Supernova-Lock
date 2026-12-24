using Supernova.Platform.Windows;
using Xunit;

namespace Supernova.Platform.Tests;

/// <summary>开机自启（HKCU Run）开关验证：测试结束会还原用户原本的状态。</summary>
public sealed class StartupServiceTests : IDisposable
{
    private readonly bool _wasEnabled;

    private readonly string? _originalCommand;

    public StartupServiceTests()
    {
        _wasEnabled = StartupService.IsEnabled();
        _originalCommand = StartupService.GetCommand();
    }

    public void Dispose()
    {
        // 还原用户原本的自启设置，绝不留下副作用
        if (_wasEnabled && !string.IsNullOrWhiteSpace(_originalCommand))
        {
            StartupService.Enable(_originalCommand.Trim('"'));
        }
        else if (!_wasEnabled)
        {
            StartupService.Disable();
        }
    }

    [Fact]
    public void Enable_写入后可读回且开关为真()
    {
        var result = StartupService.Enable(@"C:\Program Files\Supernova\Supernova.UI.exe");

        Assert.True(result.Success, result.Message);
        Assert.True(StartupService.IsEnabled());
        Assert.Contains("Supernova.UI.exe", StartupService.GetCommand() ?? string.Empty);
    }

    [Fact]
    public void Disable_关闭后开关为假()
    {
        StartupService.Enable(@"C:\Program Files\Supernova\Supernova.UI.exe");

        var result = StartupService.Disable();

        Assert.True(result.Success, result.Message);
        Assert.False(StartupService.IsEnabled());
    }

    [Fact]
    public void Disable_未开启时也不会报错()
    {
        StartupService.Disable();

        var result = StartupService.Disable();

        Assert.True(result.Success, result.Message);
    }
}
