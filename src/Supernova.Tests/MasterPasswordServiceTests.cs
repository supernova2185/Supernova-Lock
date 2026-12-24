using Supernova.Core.Models;
using Supernova.Core.Security;
using Supernova.Core.Stores;
using Xunit;

namespace Supernova.Tests;

/// <summary>主密码 / 应急恢复码的配置与校验（F5 / 防呆 N4）。</summary>
public sealed class MasterPasswordServiceTests : IDisposable
{
    private readonly string _directory;

    private readonly LedgerStore _store;

    private readonly MasterPasswordService _service;

    public MasterPasswordServiceTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "snv-master-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _store = new LedgerStore(_directory);
        _service = new MasterPasswordService(_store);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public void Set_然后校验主密码与恢复码()
    {
        var ledger = new Ledger();
        var setup = _service.Set(ledger, "MyPass123");

        Assert.True(MasterPasswordService.IsEnabled(ledger));
        Assert.True(_service.Verify(ledger, "MyPass123"));
        Assert.False(_service.Verify(ledger, "WrongPass"));
        Assert.True(_service.VerifyRecoveryCode(ledger, setup.RecoveryCode));
        Assert.True(_service.VerifyRecoveryCode(ledger, setup.RecoveryCode.Replace("-", " ").ToLowerInvariant()));
        Assert.False(_service.VerifyRecoveryCode(ledger, "AAAA-AAAA-AAAA"));

        // 落盘后重载仍然有效（只保存派生值）
        var reloaded = _store.Load().Ledger;
        Assert.True(_service.Verify(reloaded, "MyPass123"));
        Assert.DoesNotContain("MyPass123", File.ReadAllText(_store.LedgerPath));
        Assert.DoesNotContain(setup.RecoveryCode, File.ReadAllText(_store.LedgerPath));
    }

    [Fact]
    public void ResetWithRecoveryCode_作废旧码并生成新码()
    {
        var ledger = new Ledger();
        var first = _service.Set(ledger, "OldPass123");
        var second = _service.ResetWithRecoveryCode(ledger, first.RecoveryCode, "NewPass123");

        Assert.NotEqual(first.RecoveryCode, second.RecoveryCode);
        Assert.False(_service.Verify(ledger, "OldPass123"));
        Assert.True(_service.Verify(ledger, "NewPass123"));
        Assert.False(_service.VerifyRecoveryCode(ledger, first.RecoveryCode));
        Assert.True(_service.VerifyRecoveryCode(ledger, second.RecoveryCode));
    }

    [Fact]
    public void Reset_错误恢复码被拒绝且不改动账本()
    {
        var ledger = new Ledger();
        var setup = _service.Set(ledger, "MyPass123");

        Assert.Throws<InvalidOperationException>(() =>
            _service.ResetWithRecoveryCode(ledger, "AAAA-AAAA-AAAA", "NewPass123"));

        Assert.True(_service.Verify(ledger, "MyPass123"));
        Assert.True(_service.VerifyRecoveryCode(ledger, setup.RecoveryCode));
    }

    [Fact]
    public void 修改主密码需要旧密码_引用中禁止关闭()
    {
        var ledger = new Ledger();
        var first = _service.Set(ledger, "first");
        Assert.Throws<InvalidOperationException>(() => _service.Set(ledger, "overwrite"));
        Assert.Throws<InvalidOperationException>(() => _service.Change(ledger, "wrong", "next"));
        _service.Change(ledger, "first", "next");
        Assert.True(_service.Verify(ledger, "next"));
        Assert.False(_service.VerifyRecoveryCode(ledger, first.RecoveryCode));
        ledger.Items.Add(new ProtectedItem { PasswordSource = PasswordSource.Master });
        Assert.Throws<InvalidOperationException>(() => _service.Remove(ledger));
    }

    [Fact]
    public void Set_拒绝过短密码()
    {
        var ledger = new Ledger();

        Assert.Throws<ArgumentException>(() => _service.Set(ledger, "12"));
        Assert.False(MasterPasswordService.IsEnabled(ledger));
    }

    [Fact]
    public void Remove_清空主密码配置()
    {
        var ledger = new Ledger();
        _service.Set(ledger, "MyPass123");

        _service.Remove(ledger);

        Assert.False(MasterPasswordService.IsEnabled(ledger));
        Assert.False(_service.Verify(ledger, "MyPass123"));
    }

    [Fact]
    public void 账本校验字段损坏时不放行()
    {
        var ledger = new Ledger();
        _service.Set(ledger, "MyPass123");
        ledger.Master.Verifier = "这不是 Base64!";

        Assert.False(_service.Verify(ledger, "MyPass123"));
    }
}
