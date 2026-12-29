using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Supernova.Platform.Windows.Acl;

/// <summary>对照当前父目录推导继承 ACE。无法解释继承来源时停止写入。</summary>
internal static class AclInheritance
{
    // 按文件系统的 GENERIC_MAPPING 展开父目录中的通用访问掩码。
    [StructLayout(LayoutKind.Sequential)]
    private struct Mapping
    {
        internal uint Read, Write, Execute, All;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CreatePrivateObjectSecurityEx(byte[] parent, IntPtr creator,
        out IntPtr result, IntPtr objectType, bool directory, uint flags, SafeAccessTokenHandle token,
        ref Mapping mapping);

    [DllImport("advapi32.dll")]
    private static extern uint GetSecurityDescriptorLength(IntPtr descriptor);

    [DllImport("advapi32.dll")]
    private static extern bool DestroyPrivateObjectSecurity(ref IntPtr descriptor);

    private static IEnumerable<GenericAce> Inherited(RawSecurityDescriptor descriptor) =>
        descriptor.DiscretionaryAcl?.Cast<GenericAce>().Where(ace => ace.IsInherited)
        ?? throw new IOException("无法确认访问控制列表");

    /// <summary>仅允许增加自动继承完成标志，保护位、其余标志与全部有序 ACE 必须不变。</summary>
    internal static bool Equal(string expected, string actual)
    {
        if (expected == actual) return true;
        var planned = new RawSecurityDescriptor(expected);
        var live = new RawSecurityDescriptor(actual);
        const ControlFlags auto = ControlFlags.DiscretionaryAclAutoInherited;
        const ControlFlags excluded = ControlFlags.DiscretionaryAclProtected |
            ControlFlags.DiscretionaryAclAutoInheritRequired | auto;
        return (planned.ControlFlags & excluded) == 0 &&
            live.ControlFlags == (planned.ControlFlags | auto) &&
            Inherited(planned).Any() && planned.DiscretionaryAcl!.Cast<GenericAce>()
                .SequenceEqual(live.DiscretionaryAcl!.Cast<GenericAce>());
    }

    /// <summary>由系统在内存中计算文件或目录应继承的规则，不在父目录创建探测文件。</summary>
    internal static void VerifyParent(string path, bool directory, FileSystemSecurity baseline)
    {
        if (baseline.AreAccessRulesProtected) return;
        var parent = Directory.GetParent(path) ?? throw new IOException("无法确认权限来源目录");
        var descriptor = parent.GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorBinaryForm();
        using var user = WindowsIdentity.GetCurrent();
        var map = new Mapping { Read = 0x120089, Write = 0x120116, Execute = 0x1200a0, All = 0x1f01ff };
        const uint daclAutoInherit = 1;
        if (!CreatePrivateObjectSecurityEx(descriptor, IntPtr.Zero, out var result, IntPtr.Zero,
                directory, daclAutoInherit, user.AccessToken, ref map))
            throw new IOException("无法核对父目录继承权限",
                new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
        try
        {
            var bytes = new byte[GetSecurityDescriptorLength(result)];
            Marshal.Copy(result, bytes, 0, bytes.Length);
            var projected = new RawSecurityDescriptor(bytes, 0);
            var original = new RawSecurityDescriptor(baseline.GetSecurityDescriptorBinaryForm(), 0);
            if (!Inherited(original).SequenceEqual(Inherited(projected)))
                throw new IOException("父目录继承权限与原始基线不一致，已停止操作");
        }
        finally
        {
            DestroyPrivateObjectSecurity(ref result);
        }
    }
}
