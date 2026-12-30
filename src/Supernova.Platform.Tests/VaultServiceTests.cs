using Supernova.Core.Stores;
using Supernova.Platform.Windows.Services;
using Xunit;

namespace Supernova.Platform.Tests;

/// <summary>隐藏模式（F1）端到端行为与防呆验证。</summary>
public sealed class VaultServiceTests : IDisposable
{
    private readonly string _root;

    private readonly LedgerStore _store;

    private readonly VaultService _service;

    public VaultServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "snv-vault-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _store = new LedgerStore(_root);
        _service = new VaultService(_store);
    }

    public void Dispose()
    {
        // 测试清理：先解除隐藏属性，避免 Directory.Delete 失败
        foreach (var directory in Directory.EnumerateDirectories(_root, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(directory, FileAttributes.Directory | FileAttributes.NotContentIndexed);
        }

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task HideAsync_文件夹消失且数据进入保险库()
    {
        var target = Path.Combine(_root, "工作目录");
        Directory.CreateDirectory(Path.Combine(target, "子目录"));
        await File.WriteAllTextAsync(Path.Combine(target, "子目录", "文件.txt"), "内容");

        var result = await _service.HideAsync(target);

        Assert.True(result.Success, result.Message);
        Assert.False(Directory.Exists(target), "原位必须消失");
        var item = Assert.Single(_service.Items);
        Assert.NotNull(item.VaultPath);
        Assert.True(Directory.Exists(item.VaultPath));
        Assert.Equal("内容", await File.ReadAllTextAsync(Path.Combine(item.VaultPath!, "子目录", "文件.txt")));
        Assert.Equal(Supernova.Core.Models.LockState.Locked, item.State);
    }

    [Fact]
    public async Task HideAsync_容器被设为隐藏且不索引()
    {
        var target = Path.Combine(_root, "要保护的目录");
        Directory.CreateDirectory(target);

        await _service.HideAsync(target);

        var container = Path.Combine(_root, ".snvault");
        var attributes = File.GetAttributes(container);
        Assert.True(attributes.HasFlag(FileAttributes.Hidden));
        Assert.True(attributes.HasFlag(FileAttributes.System));
        Assert.True(attributes.HasFlag(FileAttributes.NotContentIndexed));
    }

    [Fact]
    public async Task HideAsync_写入冗余清单()
    {
        var target = Path.Combine(_root, "带清单的目录");
        Directory.CreateDirectory(target);

        var result = await _service.HideAsync(target);

        var item = Assert.Single(_service.Items);
        var manifestPath = Path.Combine(
            Path.GetDirectoryName(item.VaultPath!)!,
            Path.GetFileName(item.VaultPath) + ".snvmanifest.json");
        Assert.True(File.Exists(manifestPath));
        var manifest = Supernova.Platform.Windows.Vault.VaultManifest.TryRead(manifestPath);
        Assert.NotNull(manifest);
        Assert.Equal(target, manifest!.OriginalPath);
    }

    [Fact]
    public async Task HideAsync_重复保护被拒绝且数据不动()
    {
        var target = Path.Combine(_root, "重复保护");
        Directory.CreateDirectory(target);
        await _service.HideAsync(target);

        Directory.CreateDirectory(target); // 模拟用户手动重建同名目录
        var second = await _service.HideAsync(target);

        Assert.False(second.Success);
        Assert.True(Directory.Exists(target), "被拒绝时不得改动数据");
        Assert.Single(_service.Items);
    }

    [Fact]
    public async Task HideAsync_路径不存在时报错且不写账本()
    {
        var missing = Path.Combine(_root, "不存在的目录");

        var result = await _service.HideAsync(missing);

        Assert.False(result.Success);
        Assert.Empty(_service.Items);
    }

    [Fact]
    public async Task RestoreAsync_数据回到原位且内容一致()
    {
        var target = Path.Combine(_root, "来回搬运");
        Directory.CreateDirectory(target);
        await File.WriteAllTextAsync(Path.Combine(target, "文件.txt"), "回来啦");
        var hide = await _service.HideAsync(target);
        var id = hide.Item!.Id;

        var result = await _service.RestoreAsync(id);

        Assert.True(result.Success, result.Message);
        Assert.True(Directory.Exists(target));
        Assert.Equal("回来啦", await File.ReadAllTextAsync(Path.Combine(target, "文件.txt")));
        Assert.Empty(_service.Items);
        Assert.False(Directory.Exists(Path.Combine(_root, ".snvault")), "容器应被清理");
    }

    [Fact]
    public async Task HealAsync_中间态收敛到数据安全的一侧()
    {
        var target = Path.Combine(_root, "崩溃残留");
        Directory.CreateDirectory(target);
        var hide = await _service.HideAsync(target);

        // 人为制造「搬运中」的中间态：假装上次操作崩在一半
        hide.Item!.Begin("hide");
        _store.Save(_service.Ledger);

        var messages = await _service.HealAsync();

        var item = Assert.Single(_service.Items);
        Assert.Equal(Supernova.Core.Models.LockState.Locked, item.State);
        Assert.False(Directory.Exists(target));
        Assert.True(Directory.Exists(item.VaultPath));
        Assert.Contains("保险库数据完好", string.Join(" ", messages));
    }

    [Fact]
    public async Task HealAsync_数据在原位但身份无法核实时保留条目()
    {
        var target = Path.Combine(_root, "已在原位");
        Directory.CreateDirectory(target);
        var hide = await _service.HideAsync(target);

        // 模拟：数据被手工放回了原位，保险库残留失效
        await _service.RestoreAsync(hide.Item!.Id);
        var interrupted = new Supernova.Core.Models.ProtectedItem
        {
            OriginalPath = target, ObjectId = "00000001-0000000000000001-0000000000000001"
        };
        interrupted.VaultPath = Windows.Vault.VaultLayout.GetVaultPath(target, interrupted.Id);
        interrupted.Begin("hide");
        _service.Ledger.Items.Add(interrupted);
        _store.Save(_service.Ledger);

        var messages = await _service.HealAsync();

        Assert.Single(messages);
        Assert.Single(_service.Items);
    }
}
