using Supernova.Core.Models;
using Supernova.Core.Stores;
using Supernova.Platform.Windows.Installer;
using Xunit;

namespace Supernova.Platform.Tests;

/// <summary>
/// 安装 / 卸载服务的隔离测试：使用临时数据目录且不写 HKCU，
/// 不触碰用户真实账本、注册表与程序目录。
/// </summary>
public sealed class InstallServiceTests : IDisposable
{
    private readonly string _root;
    private readonly string _data;
    private readonly string _source;

    public InstallServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "snv-install-test-" + Guid.NewGuid().ToString("N"));
        _data = Path.Combine(_root, "data");
        _source = Path.Combine(_root, "source");
        Directory.CreateDirectory(_data);
        Directory.CreateDirectory(_source);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 临时目录清理失败不影响断言结果
        }
    }

    [Fact]
    public async Task 安装卸载往返_清理程序但保留数据目录()
    {
        CreateFakeRelease();

        var installed = await InstallService.InstallAsync(
            _source, new InstallOptions(false, false, false, false), dataDirectory: _data);
        Assert.True(installed.Success, installed.Message);

        var installDir = InstallService.DirectoryFor(_data);
        Assert.True(File.Exists(Path.Combine(installDir, "Supernova.UI.exe")));
        Assert.True(File.Exists(Path.Combine(installDir, "snv.exe")));
        Assert.True(File.Exists(Path.Combine(installDir, "dependency.dll")));
        Assert.False(File.Exists(InstallService.IntentFor(_data)));

        var uninstalled = await InstallService.UninstallAsync(dataDirectory: _data, writeRegistry: false);
        Assert.True(uninstalled.Success, uninstalled.Message);
        Assert.False(Directory.Exists(installDir));
        Assert.True(Directory.Exists(_data));
        Assert.False(File.Exists(InstallService.IntentFor(_data)));
    }

    [Fact]
    public async Task 存在受保护项时阻止卸载()
    {
        var store = new LedgerStore(_data);
        var target = Path.Combine(_root, "keep-me");
        await File.WriteAllTextAsync(target, "keep");
        Assert.True((await new Windows.Services.VaultService(store).HideAsync(target)).Success);

        var check = InstallService.CheckUninstall(_data);

        Assert.False(check.CanUninstall);
        Assert.Single(check.BlockingItems);
        Assert.DoesNotContain("--yes", check.Message);
    }

    [Fact]
    public void 路径白名单拒绝前缀相似的越界目录()
    {
        var installDir = Path.Combine(_root, "App");

        Assert.True(InstallService.IsPathInsideInstallDirectory(Path.Combine(installDir, "sub", "a.dll"), installDir));
        Assert.False(InstallService.IsPathInsideInstallDirectory(installDir + "_evil\\a.dll", installDir));
        Assert.False(InstallService.IsPathInsideInstallDirectory(Path.Combine(_root, "other", "a.dll"), installDir));
    }

    [Fact]
    public async Task 意图记录可原子往返()
    {
        var path = InstallService.IntentFor(_data);
        var intent = new InstallIntent
        {
            Kind = "install",
            Status = "running",
            InstallDirectory = InstallService.DirectoryFor(_data),
            AutoStart = true,
            CompletedSteps = ["复制程序文件"],
        };

        await InstallIntentStore.SaveAsync(path, intent);
        var loaded = await InstallIntentStore.LoadAsync(path);

        Assert.NotNull(loaded);
        Assert.Equal("install", loaded.Kind);
        Assert.True(loaded.AutoStart);
        Assert.Contains("复制程序文件", loaded.CompletedSteps);
    }

    [Fact]
    public async Task 旧意图来源不明时停止且保留文件()
    {
        CreateFakeRelease();
        var installDir = InstallService.DirectoryFor(_data);
        Directory.CreateDirectory(installDir);
        var staleFile = Path.Combine(installDir, "stale.txt");
        await File.WriteAllTextAsync(staleFile, "old");

        await InstallIntentStore.SaveAsync(InstallService.IntentFor(_data), new InstallIntent
        {
            Kind = "install",
            Status = "running",
            InstallDirectory = installDir,
            HadInstallDirectoryBefore = false,
        });

        var result = await InstallService.InstallAsync(
            _source, new InstallOptions(false, false, false, false), dataDirectory: _data);

        Assert.False(result.Success);
        Assert.True(File.Exists(staleFile));
        Assert.False(File.Exists(Path.Combine(installDir, "Supernova.UI.exe")));
    }

    [Theory]
    [InlineData("notes.txt")]
    [InlineData("snv.exe")]
    [InlineData(".snvault/sentinel")]
    public async Task 覆盖和卸载均保留未知或被改动的内容(string name)
    {
        CreateFakeRelease();
        var options = new InstallOptions(false, false, false, false);
        Assert.True((await InstallService.InstallAsync(_source, options, dataDirectory: _data)).Success);
        var file = Path.Combine(InstallService.DirectoryFor(_data), name);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "不可丢失");
        Assert.False((await InstallService.InstallAsync(_source, options, dataDirectory: _data)).Success);
        Assert.False((await InstallService.UninstallAsync(dataDirectory: _data, writeRegistry: false)).Success);
        Assert.Equal("不可丢失", File.ReadAllText(file));
    }

    [Fact]
    public async Task 覆盖安装_完成后可正常卸载()
    {
        CreateFakeRelease();
        var options = new InstallOptions(false, false, false, false);
        Assert.True((await InstallService.InstallAsync(_source, options, dataDirectory: _data)).Success);
        var update = await InstallService.InstallAsync(_source, options, dataDirectory: _data);
        Assert.True(update.Success, update.Message);
        Assert.True((await InstallService.UninstallAsync(dataDirectory: _data, writeRegistry: false)).Success);
    }

    [Fact]
    public async Task 损坏意图阻止覆盖且不删除()
    {
        CreateFakeRelease();
        var path = InstallService.IntentFor(_data);
        File.WriteAllText(path, "{");
        var r = await InstallService.InstallAsync(_source, new(false, false, false, false), dataDirectory: _data);
        Assert.False(r.Success);
        Assert.Equal("{", File.ReadAllText(path));
    }

    [Fact]
    public async Task 已备份后断电_恢复原目录再继续()
    {
        CreateFakeRelease();
        var options = new InstallOptions(false, false, false, false);
        Assert.True((await InstallService.InstallAsync(_source, options, dataDirectory: _data)).Success);
        var op = Guid.NewGuid().ToString("N");
        string app = InstallService.DirectoryFor(_data), backup = Path.Combine(_data, "App.backup-" + op);
        var intent = new InstallIntent { Version = 2, Kind = "install-v2", InstallDirectory = app, BackupDirectory = backup,
            OperationId = op, HadInstallDirectoryBefore = true, Status = "running" };
        await InstallIntentStore.SaveAsync(InstallService.IntentFor(_data), intent);
        Directory.Move(app, backup);
        Directory.CreateDirectory(app);
        File.WriteAllText(Path.Combine(app, "unknown"), "保留");
        var r = await InstallService.InstallAsync(_source, options, dataDirectory: _data);
        Assert.True(r.Success, r.Message);
        Assert.True(InstallService.IsInstalled(_data));
        Assert.Equal("保留", File.ReadAllText(Path.Combine(_data, "App.pending-" + op, "unknown")));
    }

    private void CreateFakeRelease()
    {
        File.WriteAllText(Path.Combine(_source, "Supernova.UI.exe"), "ui");
        File.WriteAllText(Path.Combine(_source, "snv.exe"), "cli");
        File.WriteAllText(Path.Combine(_source, "dependency.dll"), "lib");
        var hashes = Directory.GetFiles(_source).ToDictionary(f => Path.GetFileName(f),
            f => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f))));
        File.WriteAllText(Path.Combine(_source, "snv-release.json"), System.Text.Json.JsonSerializer.Serialize(hashes));
    }
}
