using Supernova.Core.Models;
using Supernova.Core.Stores;
using Supernova.Platform.Windows.Installer;
using Supernova.Platform.Windows.Services;
using Supernova.Platform.Windows.Vault;
using Xunit;

namespace Supernova.Platform.Tests;

/// <summary>05 专项回归。每个用例有独立的测试账本和样本目录，不访问真实配置。</summary>
public sealed class SafetyRegressionTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("snv-regression-");
    private readonly LedgerStore _store;
    public SafetyRegressionTests() => _store = new LedgerStore(Path.Combine(_root.FullName, "state"));
    public void Dispose() => _root.Delete(true);

    private string Sample(string name = "文件.txt")
    {
        var path = Path.Combine(_root.FullName, name);
        File.WriteAllText(path, "原始数据");
        return path;
    }

    private static ProtectedItem Fixture(string path, ProtectMode mode = ProtectMode.Hidden)
    {
        // 结构完整但身份不匹配，恢复必须拒绝，不能改动真实样本。
        var item = new ProtectedItem { OriginalPath = path, Kind = ItemKind.File, Mode = mode,
            ObjectId = "00000001-0000000000000001-0000000000000001" };
        if (mode == ProtectMode.Hidden) item.VaultPath = VaultLayout.GetVaultPath(path, item.Id);
        else
        {
            item.AclBackup = Convert.ToBase64String(new FileInfo(path).GetAccessControl().GetSecurityDescriptorBinaryForm());
            item.AppliedAcl = "D:(D;;FR;;;BU)";
            item.OriginalAttributes = (int)File.GetAttributes(path);
            if (mode == ProtectMode.Timer) item.UnlockAt = DateTimeOffset.Now.AddHours(1).ToString("O");
        }
        return item;
    }

    [Fact]
    public void 旧快照拒绝写入_无变化不轮转()
    {
        var a = _store.Load().Ledger;
        var b = _store.Load().Ledger;
        a.Items.Add(Fixture(Sample()));
        _store.Save(a);
        _store.Save(a);
        Assert.False(File.Exists(_store.LedgerPath + ".bak1"));
        Assert.Throws<IOException>(() => _store.Save(b));
        Assert.Single(_store.Load().Ledger.Items);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("{\"Version\":99,\"Master\":{\"Enabled\":false},\"Items\":[]}")]
    public void 损坏或未知版本阻止写入和卸载(string json)
    {
        File.WriteAllText(_store.LedgerPath, json);
        Assert.False(InstallService.CheckUninstall(_store.DataDirectory).CanUninstall);
        Assert.Throws<IOException>(() => _store.Save(new Ledger()));
        Assert.Equal(json, File.ReadAllText(_store.LedgerPath));
    }

    [Fact]
    public void 回退仅供查看()
    {
        _store.InitializeIfNew();
        var ledger = _store.RequireHealthy();
        ledger.Items.Add(Fixture(Sample()));
        _store.Save(ledger);
        File.WriteAllText(_store.LedgerPath, "{");
        Assert.True(_store.Load().RecoveredFromBackup);
        Assert.Throws<IOException>(() => _store.RequireHealthy());
        Assert.False(InstallService.CheckUninstall(_store.DataDirectory).CanUninstall);
    }

    [Fact]
    public async Task 原位锁不被自愈清理_单项失败不动其他项()
    {
        var l = _store.Load().Ledger;
        l.Items.Add(Fixture(Sample("a"), ProtectMode.ReadOnly));
        l.Items.Add(Fixture(Sample("b"), ProtectMode.Timer));
        _store.Save(l);
        var initial = File.ReadAllBytes(_store.LedgerPath);
        Assert.Empty(await new VaultService(_store).HealAsync());
        Assert.Empty(await new PasswordModeService(_store).HealAsync());
        Assert.False((await new RecoveryService(_store).RestoreAsync(l.Items[0].Id)).Success);
        Assert.Equal(initial, File.ReadAllBytes(_store.LedgerPath));
    }

    [Fact]
    public async Task 旧服务不能清账或复活记录()
    {
        var observer = new PasswordModeService(_store);
        var vault = new VaultService(_store);
        var result = await vault.HideAsync(Sample());
        await observer.HealAsync();
        Assert.Single(_store.RequireHealthy().Items);
        observer.Refresh();
        Assert.True((await vault.RestoreAsync(result.Item!.Id)).Success);
        await observer.HealAsync();
        Assert.Empty(_store.RequireHealthy().Items);
    }

    [Fact]
    public async Task 还原不得删除无关同后缀文件()
    {
        var vault = new VaultService(_store);
        var item = (await vault.HideAsync(Sample())).Item!;
        var sentinel = Path.Combine(Path.GetDirectoryName(item.VaultPath!)!, "other.snvmanifest.json");
        File.WriteAllText(sentinel, "无关");
        Assert.True((await vault.RestoreAsync(item.Id)).Success);
        Assert.Equal("无关", File.ReadAllText(sentinel));
        Assert.Equal("原始数据", File.ReadAllText(item.OriginalPath));
    }

    [Fact]
    public async Task 目标冲突保留两份_替换对象不能被搬走()
    {
        var vault = new VaultService(_store);
        var item = (await vault.HideAsync(Sample())).Item!;
        File.WriteAllText(item.OriginalPath, "冲突");
        Assert.False((await vault.RestoreAsync(item.Id)).Success);
        Assert.Equal("冲突", File.ReadAllText(item.OriginalPath));
        Assert.Equal("原始数据", File.ReadAllText(item.VaultPath!));
        File.Move(item.OriginalPath, item.OriginalPath + ".other");
        File.Move(item.VaultPath!, item.VaultPath + ".real");
        File.WriteAllText(item.VaultPath!, "替换");
        Assert.False((await vault.RestoreAsync(item.Id)).Success);
        Assert.Single(_store.RequireHealthy().Items);
    }

    [Fact]
    public async Task 旧守护读到新会话_到期后按身份回锁并彻底恢复()
    {
        var watch = new PasswordModeService(_store);
        var service = new PasswordModeService(_store);
        var item = (await service.ProtectAsync(Sample(), PasswordSource.Independent, "sample")).Item!;
        Assert.True((await service.OpenAsync(item.Id, "sample", false)).Success);
        File.WriteAllText(item.OriginalPath, "本次编辑");
        Assert.Single(await watch.RelockExpiredAsync(DateTimeOffset.Now.AddMinutes(8)));
        Assert.Equal("本次编辑", File.ReadAllText(item.VaultPath!));
        Assert.True((await new RecoveryService(_store).RestoreAsync(item.Id)).Success);
        Assert.Equal("本次编辑", File.ReadAllText(item.OriginalPath));
        Assert.False(File.Exists(item.TriggerPath));
        Assert.False(File.Exists(VaultLayout.GetManifestPath(item.VaultPath!)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 触发器冲突或文件失联均不得报告成功(bool conflict)
    {
        var service = new PasswordModeService(_store);
        var item = (await service.ProtectAsync(Sample(), PasswordSource.Independent, "sample")).Item!;
        await service.OpenAsync(item.Id, "sample", false);
        if (conflict) File.WriteAllText(item.TriggerPath!, "其他内容");
        else File.Move(item.OriginalPath, item.OriginalPath + ".moved");
        Assert.False((await service.RelockAsync(item.Id)).Success);
        Assert.NotNull(_store.RequireHealthy().Find(item.Id)!.LastError);
        if (conflict) Assert.Equal("其他内容", File.ReadAllText(item.TriggerPath!));
        else Assert.False(File.Exists(item.TriggerPath));
    }

    [Fact]
    public async Task 拒绝嵌套保护与账本目录()
    {
        var vault = new VaultService(_store);
        Assert.False((await vault.HideAsync(_store.DataDirectory)).Success);
        var sub = Directory.CreateDirectory(Path.Combine(_root.FullName, "sub"));
        Assert.True((await vault.HideAsync(Sample(Path.Combine("sub", "child")))).Success);
        Assert.False((await vault.HideAsync(sub.FullName)).Success);
    }

    [Fact]
    public async Task 只导入可核验的清单()
    {
        var item = (await new VaultService(_store).HideAsync(Sample())).Item!;
        string manifest = VaultLayout.GetManifestPath(item.VaultPath!);
        Assert.Equal(LockState.Failed, RecoveryService.InspectManifest(manifest).State);
        var fake = Path.Combine(_root.FullName, "other.snvmanifest.json");
        File.Copy(manifest, fake);
        Assert.Throws<IOException>(() => RecoveryService.InspectManifest(fake));
        File.Move(item.VaultPath!, item.VaultPath + ".moved");
        Assert.Throws<IOException>(() => RecoveryService.InspectManifest(manifest));
    }

    [Fact]
    public async Task 不得把过期审批应用于新状态()
    {
        var item = (await new VaultService(_store).HideAsync(Sample())).Item!;
        var ledger = _store.RequireHealthy();
        ledger.Items.Single().Note = "外部操作";
        _store.Save(ledger);
        Assert.False((await new RecoveryService(_store).RestoreAsync(item.Id, item)).Success);
        Assert.True(File.Exists(item.VaultPath));
    }

    [Fact]
    public async Task 旧版先只读核对_保留原账本再迁移()
    {
        var item = (await new VaultService(_store).HideAsync(Sample())).Item!;
        var old = _store.RequireHealthy();
        old.Revision = 0;
        var legacy = old.Items.Single();
        legacy.ObjectId = null;
        File.SetAttributes(VaultLayout.GetManifestPath(legacy.VaultPath!), FileAttributes.Normal);
        File.WriteAllText(VaultLayout.GetManifestPath(legacy.VaultPath!), VaultManifest.FromItem(legacy).ToJson());
        var json = System.Text.Json.JsonSerializer.Serialize(old);
        File.WriteAllText(_store.LedgerPath, json);
        Assert.Throws<IOException>(() => _store.RequireHealthy());
        var preview = _store.Load().Ledger;
        RecoveryService.ReviewLegacy(_store, preview, preview.Items.Single());
        Assert.Equal(json, File.ReadAllText(_store.LedgerPath));
        _store.CommitReview(preview);
        var copy = Directory.GetDirectories(_store.DataDirectory, "review-*").Single();
        Assert.Equal(json, File.ReadAllText(Path.Combine(copy, "ledger.json")));
        Assert.True((await new RecoveryService(_store).RestoreAsync(item.Id)).Success);
    }

    [Fact]
    public void 独占冲突拒绝第二个写入者()
    {
        _store.InitializeIfNew();
        var raw = File.ReadAllBytes(_store.LedgerPath);
        using var writer = File.Open(_store.LedgerPath + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Throws<IOException>(() => _store.Enter());
        Assert.Equal(raw, File.ReadAllBytes(_store.LedgerPath));
    }

    [Fact]
    public async Task 还原提交中断后重试不重复搬运()
    {
        var item = (await new VaultService(_store).HideAsync(Sample())).Item!;
        var ledger = _store.RequireHealthy();
        ledger.Items.Single().Begin("restore");
        _store.Save(ledger);
        File.Move(item.VaultPath!, item.OriginalPath);
        var result = await new RecoveryService(_store).RestoreAsync(item.Id);
        Assert.True(result.Success, result.Message);
        Assert.Empty(_store.RequireHealthy().Items);
        Assert.Equal("原始数据", File.ReadAllText(item.OriginalPath));
    }

    [Fact]
    public async Task 取消搬运保留原件()
    {
        var path = Sample();
        var result = await new VaultService(_store).HideAsync(path, cancellationToken: new CancellationToken(true));
        Assert.False(result.Success);
        Assert.Equal("原始数据", File.ReadAllText(path));
        Assert.Empty(_store.RequireHealthy().Items);
    }
}
