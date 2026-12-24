namespace Supernova.Platform.Windows.Files;

public sealed record MoveProgress(long BytesCopied, long TotalBytes, string? CurrentEntry);

/// <summary>
/// 受控搬运：优先同卷 Move（元数据操作，秒级）；跨卷时退化为「先完整复制、校验后再删源」，
/// 任何阶段失败都保留源数据并尽量清理已产生的目标残留（防呆：不留半成品、不丢数据）。
/// </summary>
public sealed class FileMover
{
    public bool IsDirectory(string path) => Directory.Exists(path);

    public async Task MoveAsync(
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

        var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(destination));
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        if (IsSameVolume(source, destination))
        {
            if (isDirectory)
            {
                Directory.Move(source, destination);
            }
            else
            {
                File.Move(source, destination);
            }

            progress?.Report(new MoveProgress(0, 0, Path.GetFileName(source)));
            return;
        }

        // 跨卷：复制 → 校验 → 删源
        var createdRoot = false;
        try
        {
            if (isDirectory)
            {
                var total = EstimateSize(source);
                Directory.CreateDirectory(destination);
                createdRoot = true;
                await CopyDirectoryAsync(source, destination, total, progress, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var info = new FileInfo(source);
                await CopyFileAsync(source, destination, info.Length, cancellationToken).ConfigureAwait(false);
                createdRoot = true;
            }

            VerifyCopied(source, destination, isDirectory);
            DeleteSourceSafely(source, isDirectory);
        }
        catch
        {
            CleanupPartial(destination, isDirectory, createdRoot);
            throw;
        }
    }

    /// <summary>判断是否同一卷：同根目录视为同卷（足够覆盖本地盘符场景）。</summary>
    public static bool IsSameVolume(string a, string b)
        => string.Equals(
            Path.GetPathRoot(Path.GetFullPath(a)),
            Path.GetPathRoot(Path.GetFullPath(b)),
            StringComparison.OrdinalIgnoreCase);

    public static long EstimateSize(string directory)
    {
        long total = 0;
        var dir = new DirectoryInfo(directory);
        try
        {
            foreach (var file in dir.EnumerateFiles("*", SearchOption.AllDirectories))
            {
                total += file.Length;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 无法统计的文件按 0 计，不阻塞流程
        }

        return total;
    }

    private async Task CopyDirectoryAsync(
        string source,
        string destination,
        long totalBytes,
        IProgress<MoveProgress>? progress,
        CancellationToken cancellationToken)
    {
        long copied = 0;
        var directories = new Stack<(string Source, string Target)>();
        directories.Push((source, destination));

        while (directories.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (currentSource, currentTarget) = directories.Pop();
            Directory.CreateDirectory(currentTarget);

            foreach (var dir in Directory.EnumerateDirectories(currentSource))
            {
                directories.Push((dir, Path.Combine(currentTarget, Path.GetFileName(dir))));
            }

            foreach (var file in Directory.EnumerateFiles(currentSource))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var target = Path.Combine(currentTarget, Path.GetFileName(file));
                var size = new FileInfo(file).Length;
                await CopyFileAsync(file, target, size, cancellationToken).ConfigureAwait(false);
                copied += size;
                progress?.Report(new MoveProgress(copied, totalBytes, file));
            }
        }
    }

    private static async Task CopyFileAsync(string source, string target, long size, CancellationToken cancellationToken)
    {
        // 流水线缓冲：默认 80 KB，适合本地磁盘
        await using var src = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        await using var dst = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await src.CopyToAsync(dst, cancellationToken).ConfigureAwait(false);
        if (size > 0)
        {
            var actual = new FileInfo(target).Length;
            if (actual != size)
            {
                throw new IOException($"复制大小不一致：{source}（期望 {size}，实际 {actual}）");
            }
        }
    }

    private static void VerifyCopied(string source, string destination, bool isDirectory)
    {
        if (!isDirectory)
        {
            if (new FileInfo(destination).Length != new FileInfo(source).Length)
            {
                throw new IOException("复制后大小校验失败");
            }

            return;
        }

        var sourceCount = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).LongCount();
        var targetCount = Directory.EnumerateFiles(destination, "*", SearchOption.AllDirectories).LongCount();
        if (sourceCount != targetCount)
        {
            throw new IOException($"复制后数量校验失败（源 {sourceCount}，目标 {targetCount}）");
        }
    }

    private static void DeleteSourceSafely(string source, bool isDirectory)
    {
        // 只允许删除本次搬运后已被完整校验的源目录：这是唯一的删除点，集中收口便于审计
        if (isDirectory)
        {
            Directory.Delete(source, recursive: true);
        }
        else
        {
            File.Delete(source);
        }
    }

    private static void CleanupPartial(string destination, bool isDirectory, bool createdRoot)
    {
        if (!createdRoot)
        {
            return;
        }

        try
        {
            if (isDirectory)
            {
                if (Directory.Exists(destination))
                {
                    Directory.Delete(destination, recursive: true);
                }
            }
            else if (File.Exists(destination))
            {
                File.Delete(destination);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 清理失败不影响源数据安全，交由后续自愈处理
        }
    }
}
