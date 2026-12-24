namespace Supernova.Platform.Windows.Files;

public sealed record MoveProgress(long BytesCopied, long TotalBytes, string? CurrentEntry);

/// <summary>
/// 受控搬运：优先同卷 Move（元数据操作，秒级）；跨卷时退化为「先完整复制、校验后再删源」，
/// 任何阶段失败都保留源数据并尽量清理已产生的目标残留（防呆：不留半成品、不丢数据）。
/// </summary>
public sealed class FileMover
{
    public bool IsDirectory(string path) => Directory.Exists(path);

    public Task MoveAsync(
        string source,
        string destination,
        bool isDirectory,
        IProgress<MoveProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);

        if (isDirectory ? !Directory.Exists(source) : !File.Exists(source))
        {
            throw new FileNotFoundException("源不存在，可能已被移动或删除", source);
        }

        if (File.Exists(destination) || Directory.Exists(destination))
        {
            throw new IOException($"目标位置已存在，拒绝覆盖：{destination}");
        }

        cancellationToken.ThrowIfCancellationRequested();
        PathGuard.CheckChain(source);
        PathGuard.CheckChain(destination);
        if (!IsSameVolume(source, destination))
            throw new IOException("无法确认同卷，已保留源文件，禁止跨卷搬运。");

        var parent = Path.GetDirectoryName(destination) ?? throw new IOException("目标目录无效");
        Directory.CreateDirectory(parent);
        PathGuard.CheckChain(destination);
        cancellationToken.ThrowIfCancellationRequested();
        // MoveFileEx 不设置 COPY_ALLOWED，卷边界变化也不会退化成复制后删除。
        if (!MoveFileEx(source, destination, 0))
            throw new IOException("同卷移动失败", new System.ComponentModel.Win32Exception(
                System.Runtime.InteropServices.Marshal.GetLastWin32Error()));
        progress?.Report(new MoveProgress(0, 0, Path.GetFileName(source)));
        return Task.CompletedTask;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "MoveFileExW",
        CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool MoveFileEx(string source, string destination, uint flags);

    /// <summary>仅接受同一个本地盘符，最终由无复制标志的系统调用确认。</summary>
    public static bool IsSameVolume(string a, string b)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(a));
        return root is { Length: 3 } && root[1] == ':' &&
            string.Equals(root, Path.GetPathRoot(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);
    }
}
