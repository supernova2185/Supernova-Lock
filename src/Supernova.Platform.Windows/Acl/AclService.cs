using Supernova.Core.Models;
using Supernova.Platform.Windows.Files;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Supernova.Platform.Windows.Acl;

/// <summary>
/// NTFS ACL 操作：计时锁（F2）与只读（F3）的锁基座。
/// 只做「给当前 Windows 用户加一条拒绝 ACE」这类最小改动，并保留还原所需的备份；
/// 非 NTFS（FAT32 / exFAT / 部分网络盘）不支持 ACL，调用方需给出友好提示。
/// </summary>
public static class AclService
{
    /// <summary>是否支持 ACL（非 NTFS 返回 false）。</summary>
    public static bool IsSupported(string path)
    {
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path)) ?? string.Empty);
            return string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>备份当前安全描述符（二进制形式），用于异常情况下精确还原。</summary>
    public static byte[] Backup(string path)
    {
        var security = GetSecurity(path, out _);
        return security.GetSecurityDescriptorBinaryForm();
    }

    private static string Dacl(FileSystemSecurity security) =>
        security.GetSecurityDescriptorSddlForm(AccessControlSections.Access);

    /// <summary>计算并记录操作前后的权限，在写入意图以后才允许应用。</summary>
    internal static void Prepare(ProtectedItem item, string path)
    {
        var security = GetSecurity(path, out var folder);
        PathGuard.Verify(item, path);
        if (folder != (item.Kind == ItemKind.Directory))
            throw new IOException("对象类型已变化");
        AclInheritance.VerifyParent(path, folder, security);
        item.AclBackup = Convert.ToBase64String(security.GetSecurityDescriptorBinaryForm());
        item.OriginalAttributes = (int)File.GetAttributes(path);
        item.AppliedAcl = ComputeApplied(item, security, folder);
    }

    internal static void VerifyLegacy(ProtectedItem item, string path)
    {
        if (item.AclBackup == null) throw new IOException("缺少旧版权限基线");
        var folder = item.Kind == ItemKind.Directory;
        FileSystemSecurity original = folder ? new DirectorySecurity() : new FileSecurity();
        original.SetSecurityDescriptorBinaryForm(Convert.FromBase64String(item.AclBackup), AccessControlSections.Access);
        item.AppliedAcl = ComputeApplied(item, original, folder);
        if (!Matches(item, path)) throw new IOException("旧权限与预期状态不一致，禁止自动迁移");
    }

    private static string ComputeApplied(ProtectedItem item, FileSystemSecurity security, bool folder)
    {
        var rights = item.Mode == ProtectMode.ReadOnly
            ? FileSystemRights.Write | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles
            : FileSystemRights.ReadAndExecute;
        using var user = WindowsIdentity.GetCurrent();
        security.AddAccessRule(new FileSystemAccessRule(
            user.User ?? throw new IOException("当前用户身份不可用"),
            rights, folder ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit : InheritanceFlags.None,
            PropagationFlags.None, AccessControlType.Deny));
        return Dacl(security);
    }

    private static (string Before, string Applied) Plan(ProtectedItem item, string path, bool folder)
    {
        if (item.AclBackup == null || item.AppliedAcl == null || folder != (item.Kind == ItemKind.Directory))
            throw new IOException("权限基线缺失或对象类型不匹配");
        FileSystemSecurity original = folder ? new DirectorySecurity() : new FileSecurity();
        original.SetSecurityDescriptorBinaryForm(Convert.FromBase64String(item.AclBackup), AccessControlSections.Access);
        if (item.Mode == ProtectMode.ReadOnly && !folder && item.OriginalAttributes == null)
            throw new IOException("缺少只读文件的属性基线");
        AclInheritance.VerifyParent(path, folder, original);
        if (item.Mode == ProtectMode.HiddenLocked && path != item.OriginalPath)
            AclInheritance.VerifyParent(item.OriginalPath, folder, original);
        var before = Dacl(original);
        var applied = ComputeApplied(item, original, folder);
        if (item.AppliedAcl != applied)
            throw new IOException("拒绝规则与原始权限、当前用户或保护模式不匹配");
        return (before, applied);
    }

    /// <summary>目标父目录已在意图落盘后创建。搬运前先确认它不会引入不同的继承规则。</summary>
    internal static void VerifyDestination(ProtectedItem item)
    {
        if (item.Mode != ProtectMode.HiddenLocked || item.VaultPath == null)
            throw new IOException("无法确认加锁目标");
        Plan(item, item.VaultPath, item.Kind == ItemKind.Directory);
    }

    internal static bool Matches(ProtectedItem item, string path)
    {
        var security = GetSecurity(path, out var folder);
        return AclInheritance.Equal(Plan(item, path, folder).Applied, Dacl(security));
    }

    internal static void VerifyRestored(ProtectedItem item, string path)
    {
        PathGuard.Verify(item, path);
        var security = GetSecurity(path, out var folder);
        if (!AclInheritance.Equal(Plan(item, path, folder).Before, Dacl(security)))
            throw new IOException("还原后的权限与基线不符");
        if (item.Mode == ProtectMode.ReadOnly && !folder && item.OriginalAttributes is int attrs &&
            ((File.GetAttributes(path) ^ (FileAttributes)attrs) & FileAttributes.ReadOnly) != 0)
            throw new IOException("还原后的只读属性与基线不符");
    }

    /// <summary>仅在实际权限等于原始或拟施加状态时切换，外部修改一律保留。</summary>
    internal static void Transition(ProtectedItem item, string path, bool restore)
    {
        PathGuard.Verify(item, path);
        var security = GetSecurity(path, out var folder);
        var (before, applied) = Plan(item, path, folder);
        var actual = Dacl(security);
        if (!AclInheritance.Equal(before, actual) && !AclInheritance.Equal(applied, actual))
            throw new IOException("权限已有外部修改，保留原状并等待核对");
        var desired = restore ? before : applied;
        if (!restore) SetReadOnly(item, path, true);
        if (!AclInheritance.Equal(desired, actual))
        {
            PathGuard.Verify(item, path);
            if (Dacl(GetSecurity(path, out _)) != actual)
                throw new IOException("写入前权限已改变");
            security.SetSecurityDescriptorSddlForm(desired, AccessControlSections.Access);
            Apply(security, path, folder);
        }
        PathGuard.Verify(item, path);
        if (!AclInheritance.Equal(desired, Dacl(GetSecurity(path, out _))))
            throw new IOException("权限回读不一致");
        if (restore)
        {
            SetReadOnly(item, path, false);
            VerifyRestored(item, path);
        }
        else if (!Matches(item, path)) throw new IOException("加锁后权限核验失败");
    }

    private static void SetReadOnly(ProtectedItem item, string path, bool adding)
    {
        if (item.Mode != ProtectMode.ReadOnly || item.Kind != ItemKind.File || item.OriginalAttributes is not int original) return;
        var attrs = File.GetAttributes(path);
        bool expected = adding || ((FileAttributes)original).HasFlag(FileAttributes.ReadOnly);
        if (attrs.HasFlag(FileAttributes.ReadOnly) != expected)
            File.SetAttributes(path, expected ? attrs | FileAttributes.ReadOnly : attrs & ~FileAttributes.ReadOnly);
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly) != expected)
            throw new IOException("只读属性回读不一致");
    }

    /// <summary>当前用户是否被拒绝访问（计时锁是否生效）。</summary>
    public static bool IsDenied(string path)
    {
        if (!Exists(path))
        {
            return false;
        }

        try
        {
            var security = GetSecurity(path, out _);
            var current = WindowsIdentity.GetCurrent().User;
            var rules = security.GetAccessRules(true, false, typeof(SecurityIdentifier));
            foreach (FileSystemAccessRule rule in rules)
            {
                if (rule.AccessControlType == AccessControlType.Deny
                    && rule.FileSystemRights.HasFlag(FileSystemRights.ReadAndExecute)
                    && (current is null || (rule.IdentityReference is SecurityIdentifier sid && sid.Equals(current))))
                {
                    return true;
                }
            }

            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    private static FileSystemSecurity GetSecurity(string path, out bool isDirectory)
    {
        isDirectory = Directory.Exists(path);
        if (isDirectory)
        {
            return new DirectoryInfo(path).GetAccessControl();
        }

        if (!File.Exists(path))
        {
            throw new FileNotFoundException("目标不存在，无法读取 ACL", path);
        }

        return new FileInfo(path).GetAccessControl();
    }

    private static void Apply(FileSystemSecurity security, string path, bool isDirectory)
    {
        if (isDirectory)
        {
            new DirectoryInfo(path).SetAccessControl((DirectorySecurity)security);
        }
        else
        {
            new FileInfo(path).SetAccessControl((FileSecurity)security);
        }
    }

    private static bool Exists(string? path)
        => !string.IsNullOrEmpty(path) && (File.Exists(path) || Directory.Exists(path));
}
