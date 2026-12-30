using System.Text.Json;

namespace Supernova.Platform.Windows.Vault;

/// <summary>
/// 密码模式留在原位的 <c>原名.snvault</c> 触发器（仅含条目 id 的软件元数据，不是用户数据）。
/// 双击后由 App 读取 id 并弹出密码框。
/// </summary>
public static class TriggerFile
{
    private sealed class TriggerContent
    {
        public int Version { get; set; } = 1;

        public string Id { get; set; } = string.Empty;
    }

    private static byte[] Content(string id) =>
        JsonSerializer.SerializeToUtf8Bytes(new TriggerContent { Id = id });

    private static void CheckPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !path.EndsWith(".snvault", StringComparison.OrdinalIgnoreCase))
            throw new IOException("触发器路径不正确");
        Files.PathGuard.CheckChain(path);
    }

    // 只有明确不存在才视为可创建。占用、拒绝访问、目录和内容不符均须停止。
    private static string? Read(string path)
    {
        CheckPath(path);
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length != Content(Guid.Empty.ToString()).Length)
                throw new IOException("触发器长度或内容不符");
            var bytes = new byte[(int)file.Length];
            file.ReadExactly(bytes);
            var value = JsonSerializer.Deserialize<TriggerContent>(bytes);
            if (value?.Version != 1 || !Guid.TryParseExact(value.Id, "D", out _) ||
                !bytes.AsSpan().SequenceEqual(Content(value.Id)))
                throw new IOException("触发器版本、标识或内容不符");
            return value.Id;
        }
        catch (FileNotFoundException) { return null; }
        catch (JsonException e) { throw new IOException("触发器内容损坏", e); }
        catch (UnauthorizedAccessException e) { throw new IOException("触发器不可访问或同名位置为目录", e); }
    }

    /// <summary>确认目标为空或完整匹配当前记录。新建条目时不接管已有触发器。</summary>
    internal static bool Check(string path, string? id)
    {
        var current = Read(path);
        if (current == null) return false;
        if (current != id) throw new IOException("触发器归属不符，已保留原文件");
        return true;
    }

    /// <summary>仅在缺失时新建，写入后校验完整内容。</summary>
    public static void Write(string triggerPath, string id)
    {
        if (!Guid.TryParseExact(id, "D", out _)) throw new IOException("触发器 ID 无效");
        if (Check(triggerPath, id)) return;
        using (var file = new FileStream(triggerPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            file.Write(Content(id));
            file.Flush(true);
        }
        if (!Check(triggerPath, id)) throw new IOException("触发器写入后丢失");
        File.SetAttributes(triggerPath, File.GetAttributes(triggerPath) | FileAttributes.NotContentIndexed);
    }

    /// <summary>只识别内容完整的触发器。调用方还须核对账本路径。</summary>
    public static string? TryReadId(string triggerPath)
    {
        try { return Read(triggerPath); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>只删除完整匹配的触发器。</summary>
    public static void DeleteOwned(string triggerPath, string id)
    {
        if (Check(triggerPath, id)) File.Delete(triggerPath);
    }
}
