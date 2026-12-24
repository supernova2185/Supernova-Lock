using Supernova.Core.Models;
using Supernova.Core.Stores;
using Xunit;

namespace Supernova.Tests;

/// <summary>界面偏好（右键上次模式）持久化测试。</summary>
public sealed class SettingsStoreTests : IDisposable
{
    private readonly string _directory;

    private readonly SettingsStore _store;

    public SettingsStoreTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "snv-settings-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _store = new SettingsStore(_directory);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public async Task Save_ThenLoad_往返一致()
    {
        await _store.SaveAsync(new ShellSettings { LastMode = ProtectMode.Timer, LastMinutes = 45 });

        var loaded = await _store.LoadAsync();

        Assert.Equal(ProtectMode.Timer, loaded.LastMode);
        Assert.Equal(45, loaded.LastMinutes);
    }

    [Fact]
    public async Task Load_无文件时返回默认值()
    {
        var loaded = await _store.LoadAsync();

        Assert.Equal(ProtectMode.Hidden, loaded.LastMode);
        Assert.Equal(30, loaded.LastMinutes);
    }

    [Fact]
    public async Task Load_文件损坏时回退默认值()
    {
        await File.WriteAllTextAsync(_store.SettingsPath, "这不是 JSON");

        var loaded = await _store.LoadAsync();

        Assert.Equal(ProtectMode.Hidden, loaded.LastMode);
        Assert.Equal(30, loaded.LastMinutes);
    }
}
