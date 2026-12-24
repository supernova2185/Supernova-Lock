using Supernova.Core.Models;
using Supernova.Core.Stores;
using Supernova.Platform.Windows.Acl;
using Supernova.Platform.Windows.Services;
using Xunit;

namespace Supernova.Platform.Tests;

/// <summary>只读（F3）与隐藏+锁定（F4）的端到端行为与防呆验证。</summary>
public sealed class ReadOnlyAndHiddenLockedTests : IDisposable
{
    private readonly string _root;

    private readonly LedgerStore _store;

    private readonly AclLockService _aclService;

    private readonly VaultService _vaultService;

    public ReadOnlyAndHiddenLockedTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "snv-readonly-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _store = new LedgerStore(_root);
        _aclService = new AclLockService(_store);
        _vaultService = new VaultService(_store);
    }

    public void Dispose()
    {
        try
        {
            foreach (var item in _aclService.Items.ToList())
            {
                _aclService.UnlockAsync(item.Id).GetAwaiter().GetResult();
            }

            foreach (var item in _vaultService.Items.ToList())
            {
                _vaultService.RestoreAsync(item.Id).GetAwaiter().GetResult();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 清理失败不影响断言结果
        }

        foreach (var directory in Directory.EnumerateDirectories(_root, "*", SearchOption.AllDirectories))
        {
            try
            {
                File.SetAttributes(directory, FileAttributes.Directory | FileAttributes.NotContentIndexed);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // 属性恢复失败忽略
            }
        }

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task 只读_可读但不可写入和删除()
    {
        var file = Path.Combine(_root, "只读文件.txt");
        await File.WriteAllTextAsync(file, "原始内容");

        var result = await _aclService.LockAsync(file, ProtectMode.ReadOnly);

        Assert.True(result.Success, result.Message);
        Assert.Equal("原始内容", await File.ReadAllTextAsync(file));
        Assert.Throws<UnauthorizedAccessException>(() => File.WriteAllText(file, "改了"));

        // 删除是否成功比异常类型更重要：只要文件还在，就说明「不可删」成立
        try
        {
            File.Delete(file);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            // 预期：删除被拒绝
        }

        Assert.True(File.Exists(file), "只读必须阻止删除");

        var item = Assert.Single(_aclService.Items);
        Assert.Equal(ProtectMode.ReadOnly, item.Mode);
        Assert.Null(item.UnlockAt);
    }

    [Fact]
    public async Task 只读_目录内不能新建和删除文件()
    {
        var directory = Path.Combine(_root, "只读目录");
        Directory.CreateDirectory(directory);
        var existing = Path.Combine(directory, "已有.txt");
        await File.WriteAllTextAsync(existing, "已有内容");

        await _aclService.LockAsync(directory, ProtectMode.ReadOnly);

        Assert.Throws<UnauthorizedAccessException>(() => File.WriteAllText(Path.Combine(directory, "新建.txt"), "x"));
        Assert.Throws<UnauthorizedAccessException>(() => File.Delete(existing));
        Assert.True(File.Exists(existing), "只读目录内的文件必须删不掉");
        Assert.Equal("已有内容", await File.ReadAllTextAsync(existing));
    }

    [Fact]
    public async Task 只读_解锁后恢复可写()
    {
        var file = Path.Combine(_root, "解除只读.txt");
        await File.WriteAllTextAsync(file, "内容");
        var lockResult = await _aclService.LockAsync(file, ProtectMode.ReadOnly);

        var result = await _aclService.UnlockAsync(lockResult.Item!.Id);

        Assert.True(result.Success, result.Message);
        await File.WriteAllTextAsync(file, "可以改了");
        Assert.Equal("可以改了", await File.ReadAllTextAsync(file));
        Assert.Empty(_aclService.Items);
    }

    [Fact]
    public async Task 隐藏加锁定_搬入保险库后内容被拒绝访问()
    {
        var target = Path.Combine(_root, "机密目录");
        Directory.CreateDirectory(target);
        await File.WriteAllTextAsync(Path.Combine(target, "文件.txt"), "机密");

        var result = await _vaultService.HideAsync(target, lockAlso: true);

        Assert.True(result.Success, result.Message);
        Assert.False(Directory.Exists(target), "原位必须消失");
        var item = Assert.Single(_vaultService.Items);
        Assert.Equal(ProtectMode.HiddenLocked, item.Mode);
        Assert.NotNull(item.VaultPath);
        Assert.True(AclService.IsDenied(item.VaultPath!));
        Assert.Throws<UnauthorizedAccessException>(() => File.ReadAllText(Path.Combine(item.VaultPath!, "文件.txt")));
    }

    [Fact]
    public async Task 隐藏加锁定_还原后数据完整且可读可写()
    {
        var target = Path.Combine(_root, "来回目录");
        Directory.CreateDirectory(target);
        await File.WriteAllTextAsync(Path.Combine(target, "文件.txt"), "完好");
        var hide = await _vaultService.HideAsync(target, lockAlso: true);

        var result = await _vaultService.RestoreAsync(hide.Item!.Id);

        Assert.True(result.Success, result.Message);
        Assert.True(Directory.Exists(target));
        Assert.Equal("完好", await File.ReadAllTextAsync(Path.Combine(target, "文件.txt")));
        Assert.False(AclService.IsDenied(target));
        await File.WriteAllTextAsync(Path.Combine(target, "文件.txt"), "可写回");
        Assert.Equal("可写回", await File.ReadAllTextAsync(Path.Combine(target, "文件.txt")));
        Assert.Empty(_vaultService.Items);
    }

    [Fact]
    public async Task 纯隐藏_不改动访问权限()
    {
        var target = Path.Combine(_root, "仅隐藏目录");
        Directory.CreateDirectory(target);

        var result = await _vaultService.HideAsync(target);

        var item = Assert.Single(_vaultService.Items);
        Assert.Equal(ProtectMode.Hidden, item.Mode);
        Assert.True(result.Success, result.Message);
        Assert.False(AclService.IsDenied(item.VaultPath!), "纯隐藏模式不应加拒绝访问 ACE");
    }
}
