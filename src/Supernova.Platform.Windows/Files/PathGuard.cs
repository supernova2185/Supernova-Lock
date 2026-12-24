using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Supernova.Core.Models;
using Supernova.Platform.Windows.Vault;

namespace Supernova.Platform.Windows.Files;

/// <summary>保护入口和恢复入口共用的路径与对象身份检查。</summary>
public static class PathGuard
{
    internal static bool Overlap(string a, string b)
    {
        static string Dir(string p) => Path.GetFullPath(p).TrimEnd('\\') + "\\";
        return Dir(a).StartsWith(Dir(b), StringComparison.OrdinalIgnoreCase) ||
               Dir(b).StartsWith(Dir(a), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>拒绝未验证卷、路径别名和重解析点。</summary>
    public static void CheckChain(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full)!;
        if (root.Length != 3 || root[1] != ':' || full[3..].Contains(':') ||
            new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new IOException("仅支持可确认身份的本地卷。");
        for (string? p = full; p != null; p = Path.GetDirectoryName(p))
        {
            try
            {
                if ((File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("路径含联接、挂载点或符号链接，已停止操作。");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    /// <summary>拒绝程序目录与嵌套的保护对象。</summary>
    public static void CheckTarget(string path, Ledger ledger, string data, string? except = null)
    {
        CheckChain(path);
        if (Path.GetPathRoot(path) == path || Overlap(path, SupernovaPaths.DataDirectory) ||
            Overlap(path, AppContext.BaseDirectory) || Overlap(path, Path.Combine(data, "ledger.json")) ||
            Overlap(path, Path.Combine(data, "App")) ||
            path.Split('\\').Contains(VaultLayout.ContainerName, StringComparer.OrdinalIgnoreCase) ||
            path.EndsWith(".snvault", StringComparison.OrdinalIgnoreCase) ||
            ledger.Items.Any(i => i.Id != except && Overlap(i.OriginalPath, path)))
            throw new IOException("目标与程序、账本、保险库或已有保护路径重叠。");
    }

    internal static void CheckLayout(ProtectedItem item)
    {
        var expected = VaultLayout.GetVaultPath(item.OriginalPath, item.Id);
        if (!string.Equals(expected, item.VaultPath, StringComparison.OrdinalIgnoreCase) ||
            (item.TriggerPath != null && !string.Equals(VaultLayout.GetTriggerPath(item.OriginalPath),
                item.TriggerPath, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("路径与保险库布局不符，请人工核对。");
        CheckChain(expected);
        if (item.TriggerPath != null) CheckChain(item.TriggerPath);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Info
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh,
            Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share,
        IntPtr security, uint mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out Info info);

    internal static string Identity(string path)
    {
        CheckChain(path);
        using var h = CreateFile(path, 0, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (h.IsInvalid || !GetFileInformationByHandle(h, out var info) ||
            (info.Attributes & (uint)FileAttributes.ReparsePoint) != 0 ||
            (info.IndexHigh | info.IndexLow) == 0)
            throw new IOException("无法确认原对象身份，请检查权限或磁盘。");
        return $"{info.Volume:X8}-{info.IndexHigh:X8}{info.IndexLow:X8}-{info.CreationHigh:X8}{info.CreationLow:X8}";
    }

    internal static void Verify(ProtectedItem item, string path)
    {
        if (string.IsNullOrEmpty(item.ObjectId) || Identity(path) != item.ObjectId)
            throw new IOException("对象身份缺失或已经改变，需人工核对，已保留记录。");
    }
}
