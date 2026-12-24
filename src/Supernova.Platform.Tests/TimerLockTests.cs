using Supernova.Core.Models;
using Supernova.Core.Stores;
using Supernova.Platform.Windows.Acl;
using Supernova.Platform.Windows.Services;
using Xunit;

namespace Supernova.Platform.Tests;

/// <summary>计时锁（F2）端到端行为与防呆验证：可见 / 拒绝访问 / 到点必解锁。</summary>
public sealed class TimerLockTests : IDisposable
{
    private readonly string _root;

    private readonly LedgerStore _store;

    private readonly AclLockService _service;

    public TimerLockTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "snv-timer-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _store = new LedgerStore(_root);
        _service = new AclLockService(_store);
    }

    public void Dispose()
    {
        // 测试清理：先解掉所有计时锁，再删目录
        try
        {
            foreach (var item in _service.Items.ToList())
            {
                _service.UnlockAsync(item.Id).GetAwaiter().GetResult();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 清理失败不影响断言结果
        }

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task LockAsync_对象仍在原位但被拒绝访问()
    {
        var file = Path.Combine(_root, "计时锁文件.txt");
        await File.WriteAllTextAsync(file, "锁住的内容");

        var result = await _service.LockAsync(file, ProtectMode.Timer, DateTimeOffset.Now.AddMinutes(10));

        Assert.True(result.Success, result.Message);
        Assert.True(File.Exists(file), "计时锁不搬移数据，对象必须仍在原位");
        Assert.True(AclService.IsDenied(file));
        Assert.Throws<UnauthorizedAccessException>(() => File.ReadAllText(file));

        var item = Assert.Single(_service.Items);
        Assert.Equal(ProtectMode.Timer, item.Mode);
        Assert.False(string.IsNullOrEmpty(item.AclBackup), "加锁前必须备份 ACL");
    }

    [Fact]
    public async Task LockAsync_到期时间必须晚于当前时间()
    {
        var file = Path.Combine(_root, "过去时间.txt");
        await File.WriteAllTextAsync(file, "x");

        var result = await _service.LockAsync(file, ProtectMode.Timer, DateTimeOffset.Now.AddMinutes(-5));

        Assert.False(result.Success);
        Assert.Empty(_service.Items);
        Assert.Equal("x", await File.ReadAllTextAsync(file));
    }

    [Fact]
    public async Task UnlockAsync_手动解锁后恢复可读()
    {
        var file = Path.Combine(_root, "手动解锁.txt");
        await File.WriteAllTextAsync(file, "解开了");
        var lockResult = await _service.LockAsync(file, ProtectMode.Timer, DateTimeOffset.Now.AddMinutes(10));

        var result = await _service.UnlockAsync(lockResult.Item!.Id);

        Assert.True(result.Success, result.Message);
        Assert.Equal("解开了", await File.ReadAllTextAsync(file));
        Assert.False(AclService.IsDenied(file));
        Assert.Empty(_service.Items);
    }

    [Fact]
    public async Task UnlockAsync_立即落盘_重载后不残留条目()
    {
        var file = Path.Combine(_root, "落盘验证.txt");
        await File.WriteAllTextAsync(file, "内容");
        var lockResult = await _service.LockAsync(file, ProtectMode.Timer, DateTimeOffset.Now.AddMinutes(10));

        await _service.UnlockAsync(lockResult.Item!.Id);

        // 换一个新 Store 实例读盘，模拟「下次启动 / CLI 再次执行」
        var reloaded = new LedgerStore(_root).Load().Ledger;
        Assert.Empty(reloaded.Items);
    }

    [Fact]
    public async Task UnlockExpiredAsync_未到点不解锁()
    {
        var file = Path.Combine(_root, "未到点.txt");
        await File.WriteAllTextAsync(file, "还在锁");
        await _service.LockAsync(file, ProtectMode.Timer, DateTimeOffset.Now.AddMinutes(10));

        var messages = await _service.UnlockExpiredAsync();

        Assert.Empty(messages);
        Assert.Single(_service.Items);
        Assert.Throws<UnauthorizedAccessException>(() => File.ReadAllText(file));
    }

    [Fact]
    public async Task UnlockExpiredAsync_已到点立即解锁()
    {
        var file = Path.Combine(_root, "已到点.txt");
        await File.WriteAllTextAsync(file, "时间到");
        await _service.LockAsync(file, ProtectMode.Timer, DateTimeOffset.Now.AddMinutes(1));

        // 模拟时间流逝：直接以「未来时间」作为 now 做扫描
        var messages = await _service.UnlockExpiredAsync(DateTimeOffset.Now.AddMinutes(2));

        Assert.Single(messages);
        Assert.Contains("已到点解锁", messages[0]);
        Assert.Empty(_service.Items);
        Assert.Equal("时间到", await File.ReadAllTextAsync(file));
    }

    [Fact]
    public async Task UnlockExpiredAsync_拒绝写入损坏时间并保留原锁()
    {
        var file = Path.Combine(_root, "损坏时间.txt");
        await File.WriteAllTextAsync(file, "宁可解锁");
        var lockResult = await _service.LockAsync(file, ProtectMode.Timer, DateTimeOffset.Now.AddMinutes(10));

        lockResult.Item!.UnlockAt = "这不是时间";
        Assert.Throws<IOException>(() => _store.Save(_service.Ledger));
        Assert.Empty(await _service.UnlockExpiredAsync());
        Assert.Single(_service.Items);
        Assert.True((await _service.UnlockAsync(lockResult.Item.Id)).Success);
        Assert.Equal("宁可解锁", await File.ReadAllTextAsync(file));
    }

    [Fact]
    public async Task ExtendAsync_修改到期时间且不改变锁定状态()
    {
        var file = Path.Combine(_root, "延期.txt");
        await File.WriteAllTextAsync(file, "延期测试");
        var lockResult = await _service.LockAsync(file, ProtectMode.Timer, DateTimeOffset.Now.AddMinutes(10));
        var id = lockResult.Item!.Id;

        var newTime = DateTimeOffset.Now.AddMinutes(60);
        var result = await _service.ExtendAsync(id, newTime);

        Assert.True(result.Success, result.Message);
        Assert.Equal(newTime.ToString("O"), _service.Ledger.Find(id)!.UnlockAt);
        Assert.True(AclService.IsDenied(file));

        // 清理，避免残留锁定
        await _service.UnlockAsync(id);
    }

    [Fact]
    public async Task 重复加锁被拒绝且数据不动()
    {
        var file = Path.Combine(_root, "重复.txt");
        await File.WriteAllTextAsync(file, "内容");
        await _service.LockAsync(file, ProtectMode.Timer, DateTimeOffset.Now.AddMinutes(5));

        var second = await _service.LockAsync(file, ProtectMode.Timer, DateTimeOffset.Now.AddMinutes(10));

        Assert.False(second.Success);
        Assert.Single(_service.Items);
    }
}
