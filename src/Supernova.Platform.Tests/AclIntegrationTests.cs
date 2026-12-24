using System.Security.AccessControl;
using System.Security.Principal;
using Supernova.Core.Models;
using Supernova.Core.Stores;
using Supernova.Platform.Windows.Services;
using Xunit;

namespace Supernova.Platform.Tests;

/// <summary>仅在测试进程创建的随机目录操作五种模拟文件。</summary>
public sealed class AclIntegrationTests
{
    [Fact]
    public async Task 五模式混合_自愈保留全部_逐项完全还原()
    {
        var root = Directory.CreateTempSubdirectory("snv-five-");
        var store = new LedgerStore(Path.Combine(root.FullName, "data"));
        var acl = new AclLockService(store);
        var vault = new VaultService(store);
        var passwords = new PasswordModeService(store);
        var recovery = new RecoveryService(store);
        try
        {
            foreach (var mode in Enum.GetValues<ProtectMode>())
            {
                var path = Path.Combine(root.FullName, mode + ".txt");
                File.WriteAllText(path, mode.ToString());
                var result = mode switch
                {
                    ProtectMode.Timer => await acl.LockAsync(path, mode, DateTimeOffset.Now.AddHours(1)),
                    ProtectMode.ReadOnly => await acl.LockAsync(path, mode),
                    ProtectMode.Password => await passwords.ProtectAsync(path, PasswordSource.Independent, "sample"),
                    _ => await vault.HideAsync(path, mode == ProtectMode.HiddenLocked)
                };
                Assert.True(result.Success, result.Message);
            }
            await vault.HealAsync();
            await passwords.HealAsync();
            var list = store.RequireHealthy().Items;
            Assert.Equal(5, list.Count);
            int left = list.Count;
            foreach (var item in list)
            {
                var result = await recovery.RestoreAsync(item.Id, item);
                Assert.True(result.Success, result.Message);
                Assert.Equal(--left, store.RequireHealthy().Items.Count);
                Assert.Equal(item.Mode.ToString(), File.ReadAllText(item.OriginalPath));
                File.AppendAllText(item.OriginalPath, "ok");
            }
        }
        finally
        {
            foreach (var item in store.RequireHealthy().Items) await recovery.RestoreAsync(item.Id);
            root.Delete(true);
        }
    }

    [Fact]
    public async Task 已有拒绝规则保留_外部修改时停止()
    {
        var root = Directory.CreateTempSubdirectory("snv-acl-");
        var file = new FileInfo(Path.Combine(root.FullName, "acl.txt"));
        File.WriteAllText(file.FullName, "sample");
        var store = new LedgerStore(Path.Combine(root.FullName, "state"));
        var service = new AclLockService(store);
        var initial = file.GetAccessControl();
        var user = WindowsIdentity.GetCurrent().User!;
        void AddDeny(FileSystemRights rights)
        {
            var acl = file.GetAccessControl();
            acl.AddAccessRule(new FileSystemAccessRule(user, rights, AccessControlType.Deny));
            file.SetAccessControl(acl);
        }
        string Dacl() => file.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        try
        {
            AddDeny(FileSystemRights.Delete);
            var before = Dacl();
            var first = await service.LockAsync(file.FullName, ProtectMode.Timer, DateTimeOffset.Now.AddHours(1));
            Assert.True(first.Success, first.Message);
            Assert.True((await service.UnlockAsync(first.Item!.Id)).Success);
            Assert.Equal(before, Dacl());
            var second = await service.LockAsync(file.FullName, ProtectMode.Timer, DateTimeOffset.Now.AddHours(1));
            Assert.True(second.Success, second.Message);
            AddDeny(FileSystemRights.WriteData);
            var modified = Dacl();
            Assert.False((await service.UnlockAsync(second.Item!.Id)).Success);
            Assert.Equal(modified, Dacl());
            Assert.Single(store.RequireHealthy().Items);
        }
        finally
        {
            var acl = file.GetAccessControl();
            acl.SetSecurityDescriptorBinaryForm(initial.GetSecurityDescriptorBinaryForm(), AccessControlSections.Access);
            file.SetAccessControl(acl);
            root.Delete(true);
        }
    }
}
