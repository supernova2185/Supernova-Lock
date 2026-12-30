using System.Security.AccessControl;
using System.Security.Principal;
using Supernova.Core.Models;
using Supernova.Core.Stores;
using Supernova.Platform.Windows.Files;
using Supernova.Platform.Windows.Services;
using Supernova.Platform.Windows.Vault;
using Xunit;

namespace Supernova.Platform.Tests;

/// <summary>06 第一批。只操作当前用例新建的 NTFS 样本，失败时保留待核对记录。</summary>
public sealed class AclBatchTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("snv-06-acl-");
    private readonly LedgerStore _store;
    private readonly string _path;
    private readonly string _sentinel;

    public AclBatchTests()
    {
        _store = new LedgerStore(Path.Combine(_root.FullName, "state"));
        _path = Path.Combine(_root.CreateSubdirectory("samples").FullName, "data");
        _sentinel = Path.Combine(_root.FullName, "other");
        File.WriteAllText(_path, "latest");
        File.WriteAllText(_sentinel, "untouched");
    }

    public void Dispose() => AclTestCleanup.RestoreAndRemove(_root.FullName, _store);

    private LedgerStore Restart() => new(_store.DataDirectory);

    private static string Dacl(string path) => new FileInfo(path).GetAccessControl()
        .GetSecurityDescriptorSddlForm(AccessControlSections.Access);

    private async Task<ProtectedItem> Protect(ProtectMode mode)
    {
        var result = mode switch
        {
            ProtectMode.HiddenLocked => await new VaultService(_store).HideAsync(_path, true),
            ProtectMode.Timer => await new AclLockService(_store).LockAsync(_path, mode, DateTimeOffset.Now.AddHours(1)),
            _ => await new AclLockService(_store).LockAsync(_path, mode)
        };
        Assert.True(result.Success, result.Message);
        return Assert.Single(Restart().RequireHealthy().Items);
    }

    private async Task CheckFinished(string id)
    {
        Assert.Empty(Restart().RequireHealthy().Items);
        var bytes = File.ReadAllBytes(_store.LedgerPath);
        for (int n = 0; n < 2; n++)
        {
            Assert.False((await new RecoveryService(Restart()).RestoreAsync(id)).Success);
            Assert.Empty(await new AclLockService(Restart()).UnlockExpiredAsync());
            Assert.Equal(bytes, File.ReadAllBytes(_store.LedgerPath));
            Assert.Equal("latest", File.ReadAllText(_path));
            Assert.Equal("untouched", File.ReadAllText(_sentinel));
        }
        using var writable = File.Open(_path, FileMode.Open, FileAccess.Write);
    }

    [Fact]
    public async Task 意图写入失败_权限和内容不变()
    {
        _store.InitializeIfNew();
        var before = Dacl(_path);
        var attributes = File.GetAttributes(_path);
        var ledger = File.ReadAllBytes(_store.LedgerPath);
        using (File.Open(_store.LedgerPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var r = await new AclLockService(_store).LockAsync(_path, ProtectMode.ReadOnly);
            Assert.False(r.Success);
            Assert.Equal(before, Dacl(_path));
            Assert.Equal(attributes, File.GetAttributes(_path));
            Assert.Equal(ledger, File.ReadAllBytes(_store.LedgerPath));
        }
        var item = await Protect(ProtectMode.ReadOnly);
        Assert.True((await new RecoveryService(Restart()).RestoreAsync(item.Id)).Success);
        await CheckFinished(item.Id);
    }

    [Theory]
    [InlineData("attribute")]
    [InlineData("deny")]
    [InlineData("undo")]
    public async Task 中断阶段重放_保留基线且只撤销一次(string stage)
    {
        var before = new FileInfo(_path).GetAccessControl().GetSecurityDescriptorBinaryForm();
        var item = await Protect(ProtectMode.ReadOnly);
        var state = _store.RequireHealthy();
        state.Items.Single().Begin(stage == "undo" ? "unlock" : "lock");
        _store.Save(state);
        if (stage != "deny")
        {
            // 构造只读位已设置、拒绝规则尚未写入或刚撤销的现场。
            var file = new FileInfo(_path);
            var acl = file.GetAccessControl();
            acl.SetSecurityDescriptorBinaryForm(before, AccessControlSections.Access);
            file.SetAccessControl(acl);
        }
        Assert.True(File.GetAttributes(_path).HasFlag(FileAttributes.ReadOnly));
        var messages = await new AclLockService(Restart()).UnlockExpiredAsync();
        Assert.StartsWith("✅", Assert.Single(messages));
        Assert.False(File.GetAttributes(_path).HasFlag(FileAttributes.ReadOnly));
        Assert.False(File.Exists(Path.Combine(_store.DataDirectory, "acl-recovery", item.Id + ".json")));
        await CheckFinished(item.Id);
    }

    [Fact]
    public async Task 原本只读_解除后仍为只读()
    {
        var original = File.GetAttributes(_path);
        File.SetAttributes(_path, original | FileAttributes.ReadOnly);
        var item = await Protect(ProtectMode.ReadOnly);
        var recovered = await new RecoveryService(Restart()).RestoreAsync(item.Id);
        Assert.True(recovered.Success, recovered.Message);
        Assert.Equal(original | FileAttributes.ReadOnly, File.GetAttributes(_path));
        Assert.Equal("latest", File.ReadAllText(_path));
        Assert.Throws<UnauthorizedAccessException>(() => File.Open(_path, FileMode.Open, FileAccess.Write).Dispose());
        File.SetAttributes(_path, original);
    }

    [Fact]
    public async Task 父目录继承被更改_两次恢复均保留现场()
    {
        var item = await Protect(ProtectMode.Timer);
        var parent = Directory.GetParent(_path)!;
        var original = parent.GetAccessControl().GetSecurityDescriptorBinaryForm();
        var acl = parent.GetAccessControl();
        using var user = WindowsIdentity.GetCurrent();
        acl.AddAccessRule(new FileSystemAccessRule(user.User!, FileSystemRights.WriteData,
            InheritanceFlags.ObjectInherit, PropagationFlags.InheritOnly, AccessControlType.Deny));
        try
        {
            parent.SetAccessControl(acl);
            var changed = Dacl(_path);
            for (int n = 0; n < 2; n++)
            {
                var r = await new RecoveryService(Restart()).RestoreAsync(item.Id);
                Assert.False(r.Success);
                Assert.Contains(item.Id, r.Message);
                Assert.Contains("仍可能受限", r.Message);
                Assert.Equal(changed, Dacl(_path));
                Assert.NotNull(Restart().RequireHealthy().Find(item.Id));
            }
        }
        finally
        {
            var current = parent.GetAccessControl();
            current.SetSecurityDescriptorBinaryForm(original, AccessControlSections.Access);
            parent.SetAccessControl(current);
        }
        var restored = await new RecoveryService(Restart()).RestoreAsync(item.Id);
        Assert.True(restored.Success, restored.Message);
        await CheckFinished(item.Id);
    }

    [Theory]
    [InlineData(ProtectMode.HiddenLocked)]
    [InlineData(ProtectMode.Timer)]
    public async Task 原位出现同名对象_不覆盖也不改其权限(ProtectMode mode)
    {
        var item = await Protect(mode);
        if (mode == ProtectMode.Timer) File.Move(_path, _path + ".old");
        File.WriteAllText(_path, "other");
        var acl = Dacl(_path);
        for (int n = 0; n < 2; n++)
        {
            var r = await new RecoveryService(Restart()).RestoreAsync(item.Id);
            Assert.False(r.Success);
            Assert.Contains(item.Id, r.Message);
            Assert.Contains("原位可见", r.Message);
            if (mode == ProtectMode.HiddenLocked) Assert.Contains("库内可见", r.Message);
            Assert.Equal("other", File.ReadAllText(_path));
            Assert.Equal(acl, Dacl(_path));
            Assert.NotNull(Restart().RequireHealthy().Find(item.Id));
        }
        File.Move(_path, _path + ".other");
        if (mode == ProtectMode.Timer) File.Move(_path + ".old", _path);
        var recovered = await new RecoveryService(Restart()).RestoreAsync(item.Id);
        Assert.True(recovered.Success, recovered.Message);
        await CheckFinished(item.Id);
    }

    [Fact]
    public async Task 库内继承与原位不同_搬运前拒绝()
    {
        var container = Directory.CreateDirectory(VaultLayout.GetContainerPath(_path));
        var other = Path.Combine(container.FullName, "other");
        File.WriteAllText(other, "keep");
        var acl = container.GetAccessControl();
        using var user = WindowsIdentity.GetCurrent();
        acl.AddAccessRule(new FileSystemAccessRule(user.User!, FileSystemRights.ReadData,
            InheritanceFlags.ObjectInherit | InheritanceFlags.ContainerInherit,
            PropagationFlags.InheritOnly, AccessControlType.Allow));
        container.SetAccessControl(acl);
        var before = Dacl(_path);
        bool moved = false;
        var result = await new VaultService(_store).HideAsync(_path, true, progress: new DuringMove(() => moved = true));
        Assert.False(result.Success);
        Assert.Contains("继承", result.Message);
        Assert.False(moved);
        Assert.Equal("latest", File.ReadAllText(_path));
        Assert.Equal(before, Dacl(_path));
        Assert.Equal("keep", File.ReadAllText(other));
        Assert.Empty(Restart().RequireHealthy().Items);
    }

    [Fact]
    public async Task 隐藏加锁旧记录缺基线_保持位置和记录不动()
    {
        var item = await Protect(ProtectMode.HiddenLocked);
        var state = _store.RequireHealthy();
        state.Items.Single().Begin("hide");
        state.Items.Single().AclBackup = null;
        state.Items.Single().AppliedAcl = null;
        _store.Save(state);
        var saved = File.ReadAllBytes(_store.LedgerPath);
        for (int i = 0; i < 2; i++)
        {
            var failed = await new RecoveryService(Restart()).RestoreAsync(item.Id);
            Assert.False(failed.Success);
            Assert.Contains("缺少权限基线", failed.Message);
            Assert.Equal(saved, File.ReadAllBytes(_store.LedgerPath));
            Assert.False(File.Exists(_path));
            Assert.True(File.Exists(item.VaultPath));
        }
        // 仅在本用例还原刚才人为移除的字段。
        var repaired = Restart().RequireHealthy();
        repaired.Items.Single().AclBackup = item.AclBackup;
        repaired.Items.Single().AppliedAcl = item.AppliedAcl;
        _store.Save(repaired);
        Assert.True((await new RecoveryService(Restart()).RestoreAsync(item.Id)).Success);
        await CheckFinished(item.Id);
    }

    private sealed class DuringMove(Action run) : IProgress<MoveProgress>
    {
        public void Report(MoveProgress value) => run();
    }

    [Fact]
    public async Task 隐藏加锁_搬运即中止时已记原位基线且可以回滚()
    {
        var original = Dacl(_path);
        ProtectedItem? pending = null;
        var stop = new DuringMove(() =>
        {
            pending = Restart().RequireHealthy().Items.Single();
            throw new IOException("模拟搬运后中止");
        });
        var r = await new VaultService(_store).HideAsync(_path, true, progress: stop);
        Assert.False(r.Success);
        Assert.NotNull(pending);
        Assert.StartsWith("hide:", pending.Pending);
        Assert.NotNull(pending.AclBackup);
        Assert.NotNull(pending.AppliedAcl);
        Assert.Equal(original, Dacl(_path));
        await CheckFinished(pending.Id);
    }

    [Fact]
    public async Task 隐藏加锁_搬回后提交失败保留清单_重试不重复搬运()
    {
        var item = await Protect(ProtectMode.HiddenLocked);
        var manifest = VaultLayout.GetManifestPath(item.VaultPath!);
        FileStream? held = null;
        var block = new DuringMove(() => held = File.Open(_store.LedgerPath, FileMode.Open, FileAccess.Read, FileShare.Read));
        try
        {
            var r = await new VaultService(_store).RestoreAsync(item.Id, block);
            Assert.False(r.Success);
            Assert.Contains(item.Id, r.Message);
            Assert.Equal("latest", File.ReadAllText(_path));
            Assert.True(File.Exists(manifest));
            Assert.StartsWith("restore:", Restart().RequireHealthy().Find(item.Id)!.Pending);
        }
        finally { held?.Dispose(); }
        var retry = await new VaultService(Restart()).RestoreAsync(item.Id,
            new DuringMove(() => throw new IOException("不应再次搬运")));
        Assert.True(retry.Success, retry.Message);
        Assert.False(File.Exists(manifest));
        await CheckFinished(item.Id);
    }

    [Fact]
    public async Task 权限副本不匹配_禁止误删()
    {
        var item = await Protect(ProtectMode.Timer);
        var path = Path.Combine(_store.DataDirectory, "acl-recovery", item.Id + ".json");
        File.Move(path, path + ".saved");
        var modified = File.ReadAllText(path + ".saved").Insert(1, "\"extra\":true,");
        File.WriteAllText(path, modified);
        var result = await new RecoveryService(Restart()).RestoreAsync(item.Id);
        Assert.False(result.Success);
        Assert.Equal(modified, File.ReadAllText(path));
        Assert.Single(Restart().RequireHealthy().Items);
        File.Move(path, path + ".foreign");
        File.Move(path + ".saved", path);
        Assert.True((await new RecoveryService(Restart()).RestoreAsync(item.Id)).Success);
        await CheckFinished(item.Id);
    }
}
