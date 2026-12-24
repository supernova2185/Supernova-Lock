using Supernova.Core.Models;
using Supernova.Core.Security;
using Supernova.Core.Stores;
using Supernova.Platform.Windows.Services;
using Supernova.Platform.Windows.Vault;
using Xunit;

namespace Supernova.Platform.Tests;

/// <summary>密码模式（F5）端到端行为与防呆验证。</summary>
public sealed class PasswordModeServiceTests : IDisposable
{
    private readonly string _root;

    private readonly LedgerStore _store;

    private readonly PasswordModeService _service;

    public PasswordModeServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "snv-password-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _store = new LedgerStore(_root);
        _service = new PasswordModeService(_store);
    }

    public void Dispose()
    {
        foreach (var directory in Directory.EnumerateDirectories(_root, "*", SearchOption.AllDirectories))
        {
            try
            {
                File.SetAttributes(directory, FileAttributes.Directory | FileAttributes.NotContentIndexed);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // 清理阶段的容错
            }
        }

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task ProtectAsync_独立密码_数据入保险库且原位留下触发器()
    {
        var target = CreateTarget("独立密码目录");
        await File.WriteAllTextAsync(Path.Combine(target, "文件.txt"), "机密内容");

        var result = await _service.ProtectAsync(target, PasswordSource.Independent, "Secret123");

        Assert.True(result.Success, result.Message);
        Assert.False(Directory.Exists(target), "原位必须消失");
        var item = Assert.Single(_service.Items);
        Assert.Equal(ProtectMode.Password, item.Mode);
        Assert.Equal(PasswordSource.Independent, item.PasswordSource);
        Assert.False(string.IsNullOrWhiteSpace(item.Secret), "独立密码应加密入账本");
        Assert.True(File.Exists(item.TriggerPath));
        Assert.Equal(item.Id, TriggerFile.TryReadId(item.TriggerPath!));
        Assert.Equal("机密内容", await File.ReadAllTextAsync(Path.Combine(item.VaultPath!, "文件.txt")));

        Assert.False(_service.Verify(item.Id, "WrongPass"));
        Assert.True(_service.Verify(item.Id, "Secret123"));
    }

    [Fact]
    public async Task OpenAsync_密码错误_数据状态不变()
    {
        var target = CreateTarget("错误密码目录");
        var id = (await _service.ProtectAsync(target, PasswordSource.Independent, "Secret123")).Item!.Id;
        var before = _service.Items.Single();

        var result = await _service.OpenAsync(id, "WrongPass", launchExplorer: false);

        Assert.False(result.Success);
        Assert.Equal(LockState.Locked, _service.Items.Single().State);
        Assert.True(File.Exists(before.TriggerPath!));
        Assert.True(Directory.Exists(before.VaultPath!));
        Assert.False(Directory.Exists(target));
    }

    [Fact]
    public async Task OpenAsync_密码正确_临时回到原位()
    {
        var target = CreateTarget("临时解锁目录");
        await File.WriteAllTextAsync(Path.Combine(target, "文件.txt"), "内容");
        var id = (await _service.ProtectAsync(target, PasswordSource.Independent, "Secret123")).Item!.Id;

        var result = await _service.OpenAsync(id, "Secret123", launchExplorer: false);

        Assert.True(result.Success, result.Message);
        Assert.True(Directory.Exists(target));
        Assert.Equal("内容", await File.ReadAllTextAsync(Path.Combine(target, "文件.txt")));
        var item = _service.Items.Single();
        Assert.Equal(LockState.Unlocked, item.State);
        Assert.False(File.Exists(item.TriggerPath!), "会话期间触发器应移除");
        Assert.NotNull(item.SessionExpiresAt);
    }

    [Fact]
    public async Task RelockExpiredAsync_到期后自动回到保险库并重建触发器()
    {
        var target = CreateTarget("到期回保护目录");
        var id = (await _service.ProtectAsync(target, PasswordSource.Independent, "Secret123")).Item!.Id;
        await _service.OpenAsync(id, "Secret123", launchExplorer: false);

        var messages = await _service.RelockExpiredAsync(DateTimeOffset.Now.AddMinutes(10));

        Assert.NotEmpty(messages);
        Assert.False(Directory.Exists(target));
        var item = _service.Items.Single();
        Assert.Equal(LockState.Locked, item.State);
        Assert.Null(item.SessionExpiresAt);
        Assert.True(File.Exists(item.TriggerPath!));
        Assert.True(Directory.Exists(item.VaultPath!));
    }

    [Fact]
    public async Task RelockAsync_被占用外的手动收回会话()
    {
        var target = CreateTarget("手动回保护目录");
        var id = (await _service.ProtectAsync(target, PasswordSource.Independent, "Secret123")).Item!.Id;
        await _service.OpenAsync(id, "Secret123", launchExplorer: false);

        var result = await _service.RelockAsync(id);

        Assert.True(result.Success, result.Message);
        Assert.False(Directory.Exists(target));
        Assert.Equal(LockState.Locked, _service.Items.Single().State);
        Assert.True(File.Exists(_service.Items.Single().TriggerPath!));
    }

    [Fact]
    public async Task ProtectAsync_主密码模式_使用主密码校验()
    {
        var target = CreateTarget("主密码目录");
        new MasterPasswordService(_store).Set(_store.Load().Ledger, "MasterPass123");

        var result = await _service.ProtectAsync(target, PasswordSource.Master);

        Assert.True(result.Success, result.Message);
        var item = Assert.Single(_service.Items);
        Assert.Equal(PasswordSource.Master, item.PasswordSource);
        Assert.Null(item.Secret);
        Assert.False(_service.Verify(item.Id, "Secret123"));
        Assert.True(_service.Verify(item.Id, "MasterPass123"));
    }

    [Fact]
    public async Task ProtectAsync_未设置主密码时拒绝()
    {
        var target = CreateTarget("无主密码目录");

        var result = await _service.ProtectAsync(target, PasswordSource.Master);

        Assert.False(result.Success);
        Assert.Empty(_service.Items);
        Assert.True(Directory.Exists(target), "被拒绝时数据不动");
    }

    [Fact]
    public async Task HealAsync_补写丢失的触发器()
    {
        var target = CreateTarget("触发器丢失目录");
        var id = (await _service.ProtectAsync(target, PasswordSource.Independent, "Secret123")).Item!.Id;
        var trigger = _service.Items.Single().TriggerPath!;
        File.Delete(trigger);

        var messages = await _service.HealAsync();

        Assert.Contains("触发器已补写", string.Join(" ", messages));
        Assert.True(File.Exists(trigger));
        Assert.Equal(id, TriggerFile.TryReadId(trigger));
        Assert.Equal(LockState.Locked, _service.Items.Single().State);
    }

    [Fact]
    public async Task RestoreAsync_永久解除保护时清理触发器()
    {
        var target = CreateTarget("永久解除目录");
        var result = await _service.ProtectAsync(target, PasswordSource.Independent, "Secret123");
        var item = result.Item!;

        var restored = await new VaultService(_store).RestoreAsync(item.Id);

        Assert.True(restored.Success, restored.Message);
        Assert.True(Directory.Exists(target));
        Assert.False(File.Exists(item.TriggerPath!));
        Assert.Empty(_store.Load().Ledger.Items);
    }

    private string CreateTarget(string name)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        return path;
    }
}
