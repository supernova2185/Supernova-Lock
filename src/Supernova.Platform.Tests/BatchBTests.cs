using System.Text.Json;
using Supernova.Core.Models;
using Supernova.Core.Stores;
using Supernova.Platform.Windows.Installer;
using Supernova.Platform.Windows.Services;
using Supernova.Platform.Windows.Vault;
using Xunit;

namespace Supernova.Platform.Tests;

/// <summary>第二批历史痕迹、账本完整性和密码会话的隔离回归。</summary>
public sealed class BatchBTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("snv-06b-");
    private LedgerStore Store => new(Path.Combine(_root.FullName, "state"));
    private string Target => Path.Combine(_root.FullName, "data");
    public void Dispose() => _root.Delete(true);

    [Theory]
    [InlineData("review-old", true)]
    [InlineData("REVIEW-empty", false)]
    [InlineData("acl-recovery", false)]
    public void 仅有历史痕迹不初始化不卸载(string name, bool copy)
    {
        var store = Store;
        var dir = Directory.CreateDirectory(Path.Combine(store.DataDirectory, name));
        var saved = Path.Combine(dir.FullName, "ledger.json");
        if (copy) File.WriteAllText(saved, "old");
        Assert.False(InstallService.CheckUninstall(store.DataDirectory).CanUninstall);
        store.InitializeIfNew();
        Assert.Throws<IOException>(() => store.Save(new Ledger()));
        Assert.False(store.Exists());
        if (copy) Assert.Equal("old", File.ReadAllText(saved));
    }

    [Fact]
    public void 计时项缺少身份和权限不允许继续写()
    {
        var store = Store;
        var ledger = new Ledger { Revision = 2 };
        ledger.Items.Add(new ProtectedItem { OriginalPath = Target, Mode = ProtectMode.Timer,
            UnlockAt = DateTimeOffset.Now.AddHours(1).ToString("O") });
        var raw = JsonSerializer.Serialize(ledger);
        File.WriteAllText(store.LedgerPath, raw);
        Assert.NotNull(store.Load().Problem);
        Assert.Throws<IOException>(() => store.RequireHealthy());
        Assert.Equal(raw, File.ReadAllText(store.LedgerPath));
    }

    private async Task<ProtectedItem> Session()
    {
        File.WriteAllText(Target, "initial");
        var service = new PasswordModeService(Store);
        var result = await service.ProtectAsync(Target, PasswordSource.Independent, "test-only");
        Assert.True(result.Success, result.Message);
        var item = result.Item!;
        Assert.True((await service.OpenAsync(item.Id, "test-only", false)).Success);
        File.WriteAllText(Target, "latest");
        return item;
    }

    [Fact]
    public async Task 改名替换后扫描退出重启都要报告()
    {
        var i = await Session();
        File.Move(Target, Target + ".renamed");
        File.WriteAllText(Target, "other");
        var now = DateTimeOffset.Now.AddHours(1);
        for (var n = 0; n < 2; n++)
        {
            var watch = new PasswordModeService(Store);
            Assert.NotEmpty(await watch.RelockExpiredAsync(now));
            Assert.Contains(i.Id, Assert.Single(await watch.RelockAllAsync()));
            Assert.Contains(i.Id, Assert.Single(await new PasswordModeService(Store).HealAsync()));
            Assert.Equal("other", File.ReadAllText(Target));
            Assert.Equal("latest", File.ReadAllText(Target + ".renamed"));
        }
        File.Move(Target, Target + ".other");
        File.Move(Target + ".renamed", Target);
        Assert.True((await new RecoveryService(Store).RestoreAsync(i.Id)).Success);
        Assert.Equal("latest", File.ReadAllText(Target));
        Assert.Equal("other", File.ReadAllText(Target + ".other"));
    }

    [Theory]
    [InlineData("extra")]
    [InlineData("wrong")]
    [InlineData("broken")]
    public async Task 触发器冲突搬运前拦截(string kind)
    {
        var i = await Session();
        var text = kind switch
        {
            "extra" => JsonSerializer.Serialize(new { Version = 1, i.Id, extra = true }),
            "wrong" => JsonSerializer.Serialize(new { Version = 1, Id = Guid.NewGuid().ToString() }),
            _ => "{"
        };
        File.WriteAllText(i.TriggerPath!, text);
        Assert.Null(new PasswordModeService(Store).FindIdByTrigger(i.TriggerPath!));
        var result = await new PasswordModeService(Store).RelockAsync(i.Id);
        Assert.False(result.Success);
        Assert.Equal("latest", File.ReadAllText(Target));
        Assert.False(File.Exists(i.VaultPath));
        Assert.False((await new RecoveryService(Store).RestoreAsync(i.Id)).Success);
        Assert.Equal(text, File.ReadAllText(i.TriggerPath!));
        File.Move(i.TriggerPath!, i.TriggerPath + ".saved");
        Assert.True((await new RecoveryService(Store).RestoreAsync(i.Id)).Success);
        Assert.Equal("latest", File.ReadAllText(Target));
        Assert.Equal(text, File.ReadAllText(i.TriggerPath + ".saved"));
    }

    [Theory]
    [InlineData("ObjectId")]
    [InlineData("VaultPath")]
    [InlineData("TriggerPath")]
    [InlineData("PasswordSource")]
    [InlineData("Secret")]
    [InlineData("SessionExpiresAt")]
    [InlineData("pending-locked")]
    [InlineData("foreign-trigger")]
    [InlineData("foreign-vault")]
    [InlineData("master-disabled")]
    public async Task 会话字段残缺或冲突_旧备份只读且不轮转(string field)
    {
        var item = await Session();
        var store = Store;
        var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(store.LedgerPath))!;
        var row = root["Items"]![0]!.AsObject();
        switch (field)
        {
            case "pending-locked": row["State"] = 0; row["Pending"] = "open:" + Guid.NewGuid().ToString("N"); break;
            case "foreign-trigger": row["TriggerPath"] = Target + ".other.snvault"; break;
            case "foreign-vault": row["VaultPath"] = Target; break;
            case "master-disabled": row["PasswordSource"] = (int)PasswordSource.Master; row.Remove("Secret"); break;
            default: Assert.True(row.Remove(field)); break;
        }
        File.WriteAllText(store.LedgerPath, root.ToJsonString());
        string[] Copies() => Directory.GetFiles(store.DataDirectory, "ledger.json*")
            .Order().Select(p => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(p)))).ToArray();
        var before = Copies();
        var load = store.Load();
        Assert.Contains(item.Id, load.Problem);
        Assert.True(load.RecoveredFromBackup);
        Assert.Throws<IOException>(() => store.Save(load.Ledger));
        Assert.False(InstallService.CheckUninstall(store.DataDirectory).CanUninstall);
        Assert.Equal(before, Copies());
        Assert.Equal("latest", File.ReadAllText(Target));
    }

    [Fact]
    public async Task 数据占用重试成功_不改变未选条目()
    {
        var item = await Session();
        string sibling = Target + ".sibling";
        File.WriteAllText(sibling, "unchanged");
        var protectedOther = (await new VaultService(Store).HideAsync(sibling)).Item!;
        string Other() => JsonSerializer.Serialize(Store.RequireHealthy().Find(protectedOther.Id));
        var before = Other();
        using (File.Open(Target, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            for (int n = 0; n < 2; n++)
                Assert.Contains(item.Id, Assert.Single(await new PasswordModeService(Store).RelockAllAsync()));
            Assert.Equal("latest", File.ReadAllText(Target));
        }
        Assert.StartsWith("✅", Assert.Single(await new PasswordModeService(Store).RelockAllAsync()));
        Assert.True((await new RecoveryService(Store).RestoreAsync(item.Id)).Success);
        Assert.Equal("latest", File.ReadAllText(Target));
        Assert.Equal(before, Other());
        Assert.Equal("unchanged", File.ReadAllText(protectedOther.VaultPath!));
    }

    private sealed class AtMove(Action action) : IProgress<Windows.Files.MoveProgress>
    {
        public void Report(Windows.Files.MoveProgress value) => action();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 密码永久恢复搬运后冲突或写账失败_不重复搬运(bool conflict)
    {
        var i = await Session();
        Assert.True((await new PasswordModeService(Store).RelockAsync(i.Id)).Success);
        var manifest = VaultLayout.GetManifestPath(i.VaultPath!);
        FileStream? hold = null;
        try
        {
            var r = await new VaultService(Store).RestoreAsync(i.Id, new AtMove(() =>
            {
                if (conflict)
                {
                    File.Move(i.TriggerPath!, i.TriggerPath + ".first");
                    File.WriteAllText(i.TriggerPath!, "foreign");
                }
                else hold = File.Open(Store.LedgerPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            }));
            Assert.False(r.Success);
            Assert.Equal("latest", File.ReadAllText(Target));
            Assert.True(File.Exists(manifest));
            Assert.StartsWith("restore:", Store.RequireHealthy().Find(i.Id)!.Pending);
        }
        finally { hold?.Dispose(); }
        Assert.Contains(i.Id, Assert.Single(await new PasswordModeService(Store).RelockAllAsync()));
        if (conflict)
        {
            Assert.Equal("foreign", File.ReadAllText(i.TriggerPath!));
            File.Move(i.TriggerPath!, i.TriggerPath + ".other");
        }
        var retry = await new VaultService(Store).RestoreAsync(i.Id, new AtMove(() => throw new IOException("重复搬运")));
        Assert.True(retry.Success, retry.Message);
        Assert.Empty(Store.RequireHealthy().Items);
        Assert.Equal("latest", File.ReadAllText(Target));
        Assert.False(File.Exists(manifest));
    }

    [Fact]
    public async Task 触发器创建位置被目录占用_前后均不误收()
    {
        var trigger = VaultLayout.GetTriggerPath(Target);
        Directory.CreateDirectory(trigger);
        File.WriteAllText(Target, "latest");
        var service = new PasswordModeService(Store);
        var result = await service.ProtectAsync(Target, PasswordSource.Independent, "test-only");
        Assert.False(result.Success);
        Assert.True(Directory.Exists(trigger));
        Assert.Equal("latest", File.ReadAllText(Target));
        Assert.Empty(Store.RequireHealthy().Items);
    }

    [Fact]
    public async Task 密码清单只恢复内容_不能打开会话()
    {
        var i = await Session();
        Assert.True((await new PasswordModeService(Store).RelockAsync(i.Id)).Success);
        var recovered = new LedgerStore(Path.Combine(_root.FullName, "rebuilt"));
        var copy = RecoveryService.InspectManifest(VaultLayout.GetManifestPath(i.VaultPath!));
        recovered.Save(new Ledger { Items = [copy] });
        Assert.False((await new PasswordModeService(recovered).OpenAsync(i.Id, "test-only", false)).Success);
        Assert.True((await new RecoveryService(recovered).RestoreAsync(i.Id)).Success);
        Assert.Equal("latest", File.ReadAllText(Target));
    }

    [Fact]
    public void 正常账本允许保留历史副本_空目录可初始化()
    {
        var store = Store;
        store.InitializeIfNew();
        Assert.True(store.Exists());
        Directory.CreateDirectory(Path.Combine(store.DataDirectory, "review-ok"));
        Assert.Null(store.Load().Problem);
        Assert.True(InstallService.CheckUninstall(store.DataDirectory).CanUninstall);
        using var lease = File.Open(store.LedgerPath + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.False(InstallService.CheckUninstall(store.DataDirectory).CanUninstall);
    }

    [Theory]
    [InlineData("trigger")]
    [InlineData("ledger")]
    public async Task 回锁搬入库后发生故障_再次扫描只补未完成部分(string failure)
    {
        var i = await Session();
        FileStream? hold = null;
        try
        {
            var r = await new PasswordModeService(Store).RelockAsync(i.Id, new AtMove(() =>
            {
                if (failure == "trigger") File.WriteAllText(i.TriggerPath!, "other");
                else hold = File.Open(Store.LedgerPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            }));
            Assert.False(r.Success);
            Assert.Contains(i.Id, r.Message);
            Assert.StartsWith("relock:", Store.RequireHealthy().Find(i.Id)!.Pending);
            Assert.False(File.Exists(Target));
            Assert.Equal("latest", File.ReadAllText(i.VaultPath!));
        }
        finally { hold?.Dispose(); }
        if (failure == "trigger")
        {
            Assert.Contains(i.Id, Assert.Single(await new PasswordModeService(Store).RelockAllAsync()));
            Assert.Equal("other", File.ReadAllText(i.TriggerPath!));
            File.Move(i.TriggerPath!, i.TriggerPath + ".other");
        }
        var retry = await new PasswordModeService(Store).RelockAsync(i.Id,
            new AtMove(() => throw new IOException("重复搬运")));
        Assert.True(retry.Success, retry.Message);
        Assert.Empty(await new PasswordModeService(Store).RelockAllAsync());
        Assert.Equal(i.Id, TriggerFile.TryReadId(i.TriggerPath!));
        Assert.True((await new RecoveryService(Store).RestoreAsync(i.Id)).Success);
        Assert.Equal("latest", File.ReadAllText(Target));
    }

    [Theory]
    [InlineData("AclBackup")]
    [InlineData("AppliedAcl")]
    [InlineData("UnlockAt")]
    [InlineData("Pending")]
    public void 计时项逐字段缺失或状态错误_拒绝提交(string field)
    {
        File.WriteAllText(Target, "safe");
        var item = new ProtectedItem
        {
            Mode = ProtectMode.Timer, OriginalPath = Target, Kind = ItemKind.File,
            ObjectId = Windows.Files.PathGuard.Identity(Target),
            UnlockAt = DateTimeOffset.Now.AddHours(1).ToString("O"),
            AclBackup = Convert.ToBase64String(new FileInfo(Target).GetAccessControl().GetSecurityDescriptorBinaryForm()),
            AppliedAcl = "D:(D;;FR;;;BU)"
        };
        var store = Store;
        var ledger = new Ledger { Items = [item] };
        store.Save(ledger);
        var before = File.ReadAllBytes(store.LedgerPath);
        if (field == "Pending") item.Begin("open");
        else typeof(ProtectedItem).GetProperty(field)!.SetValue(item, null);
        Assert.Contains(item.Id, Assert.Throws<IOException>(() => store.Save(ledger)).Message);
        Assert.Equal(before, File.ReadAllBytes(store.LedgerPath));
        Assert.Equal("safe", File.ReadAllText(Target));
    }
}
