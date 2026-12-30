using Supernova.Core.Crypto;
using Supernova.Core.Stores;
using Xunit;

namespace Supernova.Tests;

/// <summary>账本读写与防呆回退的单元测试。</summary>
public sealed class LedgerStoreTests : IDisposable
{
    private readonly string _directory;

    private readonly LedgerStore _store;

    public LedgerStoreTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "snv-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _store = new LedgerStore(_directory);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private static Supernova.Core.Models.ProtectedItem Hidden(string path, string? note = null)
    {
        var item = new Supernova.Core.Models.ProtectedItem
        {
            OriginalPath = path, ObjectId = "00000001-0000000000000001-0000000000000001", Note = note
        };
        item.VaultPath = Path.Combine(Path.GetDirectoryName(path)!, ".snvault", item.Id, Path.GetFileName(path));
        return item;
    }

    [Fact]
    public void Save_ThenLoad_往返一致()
    {
        var ledger = new Supernova.Core.Models.Ledger();
        ledger.Items.Add(Hidden(@"D:\工作\合同"));
        _store.Save(ledger);
        var loaded = _store.Load().Ledger;

        Assert.Single(loaded.Items);
        Assert.Equal(@"D:\工作\合同", loaded.Items[0].OriginalPath);
        Assert.Equal(Supernova.Core.Models.ProtectMode.Hidden, loaded.Items[0].Mode);
    }

    [Fact]
    public void Save_生成轮转备份()
    {
        for (var i = 0; i < 3; i++)
        {
            var ledger = _store.Load().Ledger;
            ledger.Items.Add(Hidden(Path.Combine(_directory, i.ToString()), $"第 {i} 版"));
            _store.Save(ledger);
        }

        Assert.True(File.Exists(Path.Combine(_directory, LedgerStore.BackupName(1))));
        Assert.True(File.Exists(Path.Combine(_directory, LedgerStore.BackupName(2))));
    }

    [Fact]
    public void Load_主账本损坏时回退到备份()
    {
        var ledger = new Supernova.Core.Models.Ledger();
        ledger.Items.Add(Hidden(@"C:\数据\备份中的记录"));
        _store.Save(ledger);

        // 写入第二次产生备份，再破坏主账本
        ledger.Items[0].Note = "第二版";
        _store.Save(ledger);
        File.WriteAllText(_store.LedgerPath, "这不是 JSON，故意损坏");

        var result = _store.Load();

        Assert.True(result.RecoveredFromBackup);
        Assert.Single(result.Ledger.Items);
        Assert.Equal(@"C:\数据\备份中的记录", result.Ledger.Items[0].OriginalPath);
    }

    [Fact]
    public void Load_无账本时返回空账本且不抛异常()
    {
        var result = _store.Load();

        Assert.False(_store.Exists());
        Assert.NotNull(result.Ledger);
        Assert.Empty(result.Ledger.Items);
    }

    [Fact]
    public void PasswordHasher_校验正确与错误口令()
    {
        var salt = PasswordHasher.CreateSalt();
        var verifier = PasswordHasher.Derive("123456", salt);

        Assert.True(PasswordHasher.Verify("123456", salt, verifier));
        Assert.False(PasswordHasher.Verify("1234567", salt, verifier));
    }

    [Fact]
    public void RecoveryCode_格式与归一化正确()
    {
        var code = RecoveryCode.Generate();

        Assert.True(RecoveryCode.LooksValid(code));
        Assert.Equal(code.Replace("-", string.Empty).Length, RecoveryCode.Normalize(code).Length);
        Assert.True(RecoveryCode.LooksValid(code.ToLowerInvariant().Replace("-", " ")));
    }
}
