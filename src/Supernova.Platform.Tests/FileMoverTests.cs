using Supernova.Core.Models;
using Supernova.Platform.Windows.Files;
using Supernova.Platform.Windows.Vault;
using Xunit;

namespace Supernova.Platform.Tests;

/// <summary>平台层（搬运器 / 保险库布局 / 冗余清单）的稳定性与防呆行为验证。</summary>
public sealed class FileMoverTests : IDisposable
{
    private readonly string _root;

    public FileMoverTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "snv-platform-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task MoveAsync_同卷移动目录_内容完整且源消失()
    {
        var source = Path.Combine(_root, "源目录");
        Directory.CreateDirectory(Path.Combine(source, "子目录"));
        await File.WriteAllTextAsync(Path.Combine(source, "子目录", "文件.txt"), "内容");
        var destination = Path.Combine(_root, "目标", "搬过来的目录");

        await new FileMover().MoveAsync(source, destination, isDirectory: true);

        Assert.False(Directory.Exists(source));
        Assert.True(Directory.Exists(destination));
        Assert.Equal("内容", await File.ReadAllTextAsync(Path.Combine(destination, "子目录", "文件.txt")));
    }

    [Fact]
    public async Task MoveAsync_同卷移动单文件_内容完整()
    {
        var source = Path.Combine(_root, "源.txt");
        await File.WriteAllTextAsync(source, "单文件内容");
        var destination = Path.Combine(_root, "目标.txt");

        await new FileMover().MoveAsync(source, destination, isDirectory: false);

        Assert.False(File.Exists(source));
        Assert.Equal("单文件内容", await File.ReadAllTextAsync(destination));
    }

    [Fact]
    public async Task MoveAsync_目标已存在时拒绝覆盖且源保留()
    {
        var source = Path.Combine(_root, "A");
        Directory.CreateDirectory(source);
        var destination = Path.Combine(_root, "B");
        Directory.CreateDirectory(destination);

        await Assert.ThrowsAsync<IOException>(() => new FileMover().MoveAsync(source, destination, isDirectory: true));

        Assert.True(Directory.Exists(source), "失败时必须保留源数据");
    }

    [Fact]
    public async Task MoveAsync_源不存在时抛出且不做任何改动()
    {
        var source = Path.Combine(_root, "不存在");
        var destination = Path.Combine(_root, "不会创建");

        await Assert.ThrowsAsync<FileNotFoundException>(
            () => new FileMover().MoveAsync(source, destination, isDirectory: true));

        Assert.False(Directory.Exists(destination));
    }

    [Fact]
    public void VaultLayout_路径计算符合约定()
    {
        var original = @"D:\工作\合同";

        var vault = VaultLayout.GetVaultPath(original, "abc-123");
        var expected = Path.Combine(@"D:\工作", ".snvault", "abc-123", "合同");
        Assert.Equal(expected, vault);
        Assert.Equal(Path.Combine(@"D:\工作", ".snvault"), VaultLayout.GetContainerPath(original));
        Assert.Equal(@"D:\工作\合同.snvault", VaultLayout.GetTriggerPath(original));
    }

    [Fact]
    public void VaultManifest_读写往返一致()
    {
        var item = new ProtectedItem
        {
            OriginalPath = @"D:\工作\合同",
            Kind = ItemKind.Directory,
            Mode = ProtectMode.Hidden,
        };
        var manifestPath = Path.Combine(_root, "合同.snvmanifest.json");
        File.WriteAllText(manifestPath, VaultManifest.FromItem(item).ToJson());

        var manifest = VaultManifest.TryRead(manifestPath);

        Assert.NotNull(manifest);
        Assert.Equal(item.Id, manifest!.Id);
        Assert.Equal("合同", manifest.Name);
        Assert.Equal(ProtectMode.Hidden, manifest.Mode);
    }

    [Fact]
    public void IsSameVolume_同盘符判定为同卷()
    {
        Assert.True(FileMover.IsSameVolume(@"C:\a\b", @"C:\x\y"));
        Assert.False(FileMover.IsSameVolume(@"C:\a\b", @"D:\x\y"));
    }
}
