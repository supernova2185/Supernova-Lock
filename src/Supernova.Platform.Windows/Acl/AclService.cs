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

    /// <summary>从备份还原安全描述符。</summary>
    public static void Restore(string path, byte[] backup)
    {
        ArgumentNullException.ThrowIfNull(backup);
        if (Directory.Exists(path))
        {
            var directorySecurity = new DirectorySecurity();
            directorySecurity.SetSecurityDescriptorBinaryForm(backup);
            new DirectoryInfo(path).SetAccessControl(directorySecurity);
            return;
        }

        var fileSecurity = new FileSecurity();
        fileSecurity.SetSecurityDescriptorBinaryForm(backup);
        new FileInfo(path).SetAccessControl(fileSecurity);
    }

    /// <summary>给当前用户加「拒绝读取与执行」ACE：对象仍在原位可见，但双击会被拒绝访问。</summary>
    public static void DenyRead(string path)
    {
        var security = GetSecurity(path, out var isDirectory);
        var sid = WindowsIdentity.GetCurrent().User
                  ?? throw new InvalidOperationException("无法获取当前 Windows 用户 SID");

        var inheritance = isDirectory
            ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit
            : InheritanceFlags.None;

        var rule = new FileSystemAccessRule(
            sid,
            FileSystemRights.ReadAndExecute,
            inheritance,
            PropagationFlags.None,
            AccessControlType.Deny);

        security.AddAccessRule(rule);
        Apply(security, path, isDirectory);
    }

    /// <summary>给当前用户加「拒绝写入 / 删除 / 新建」ACE：可浏览内容，但不能改、删、增（只读 F3）。</summary>
    public static void DenyWrite(string path)
    {
        var security = GetSecurity(path, out var isDirectory);
        var sid = WindowsIdentity.GetCurrent().User
                  ?? throw new InvalidOperationException("无法获取当前 Windows 用户 SID");

        var inheritance = isDirectory
            ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit
            : InheritanceFlags.None;

        var rights = FileSystemRights.Write
                     | FileSystemRights.Delete
                     | FileSystemRights.DeleteSubdirectoriesAndFiles
                     | FileSystemRights.CreateFiles
                     | FileSystemRights.CreateDirectories
                     | FileSystemRights.WriteAttributes
                     | FileSystemRights.WriteExtendedAttributes;

        var rule = new FileSystemAccessRule(sid, rights, inheritance, PropagationFlags.None, AccessControlType.Deny);
        security.AddAccessRule(rule);
        Apply(security, path, isDirectory);
    }

    /// <summary>撤销本软件添加的拒绝 ACE（只删当前用户的 Deny 规则，不动其它 ACE）。</summary>
    public static void RevokeDeny(string path)
    {
        var security = GetSecurity(path, out var isDirectory);
        var current = WindowsIdentity.GetCurrent().User;

        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier));
        foreach (FileSystemAccessRule rule in rules)
        {
            if (rule.AccessControlType != AccessControlType.Deny)
            {
                continue;
            }

            if (current is not null && rule.IdentityReference is SecurityIdentifier sid && sid.Equals(current))
            {
                security.RemoveAccessRuleSpecific(rule);
            }
        }

        Apply(security, path, isDirectory);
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
