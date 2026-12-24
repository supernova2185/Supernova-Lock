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
        item.AclBackup = Convert.ToBase64String(security.GetSecurityDescriptorBinaryForm());
        if (item.Mode == ProtectMode.ReadOnly && !folder)
            item.OriginalAttributes = (int)File.GetAttributes(path);
        ComputeApplied(item, security, folder);
    }

    internal static void VerifyLegacy(ProtectedItem item, string path)
    {
        if (item.AclBackup == null) throw new IOException("缺少旧版权限基线");
        var folder = item.Kind == ItemKind.Directory;
        FileSystemSecurity original = folder ? new DirectorySecurity() : new FileSecurity();
        original.SetSecurityDescriptorBinaryForm(Convert.FromBase64String(item.AclBackup), AccessControlSections.Access);
        ComputeApplied(item, original, folder);
        if (!Matches(item, path)) throw new IOException("旧权限与预期状态不一致，禁止自动迁移");
    }

    private static void ComputeApplied(ProtectedItem item, FileSystemSecurity security, bool folder)
    {
        var rights = item.Mode == ProtectMode.ReadOnly
            ? FileSystemRights.Write | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles
            : FileSystemRights.ReadAndExecute;
        security.AddAccessRule(new FileSystemAccessRule(
            WindowsIdentity.GetCurrent().User ?? throw new IOException("当前用户身份不可用"),
            rights, folder ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit : InheritanceFlags.None,
            PropagationFlags.None, AccessControlType.Deny));
        item.AppliedAcl = Dacl(security);
    }

    internal static bool Matches(ProtectedItem item, string path) =>
        item.AppliedAcl != null && Dacl(GetSecurity(path, out _)) == item.AppliedAcl;

    /// <summary>只在当前 DACL 精确匹配本次预期时转换。外部变更一律保留。</summary>
    internal static void Transition(ProtectedItem item, string path, bool restore)
    {
        PathGuard.Verify(item, path);
        if (item.AclBackup == null || item.AppliedAcl == null)
            throw new IOException("缺少权限基线，禁止猜测恢复");
        var security = GetSecurity(path, out var folder);
        FileSystemSecurity original = folder ? new DirectorySecurity() : new FileSecurity();
        original.SetSecurityDescriptorBinaryForm(Convert.FromBase64String(item.AclBackup), AccessControlSections.Access);
        var before = Dacl(original);
        var actual = Dacl(security);
        if (actual != before && actual != item.AppliedAcl)
            throw new IOException("权限已有外部修改，保留原状并等待核对");
        var desired = restore ? before : item.AppliedAcl;
        if (!restore) SetReadOnly(item, path, true);
        if (actual != desired)
        {
            security.SetSecurityDescriptorSddlForm(desired, AccessControlSections.Access);
            Apply(security, path, folder);
        }
        if (Dacl(GetSecurity(path, out _)) != desired) throw new IOException("权限回读不一致");
        if (restore) SetReadOnly(item, path, false);
        PathGuard.Verify(item, path);
    }

    private static void SetReadOnly(ProtectedItem item, string path, bool adding)
    {
        if (item.OriginalAttributes is not int original) return;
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
