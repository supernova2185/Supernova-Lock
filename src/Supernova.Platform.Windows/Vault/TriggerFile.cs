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

    /// <summary>写入触发器；已有文件时不覆盖，避免误伤用户同名文件。</summary>
    public static void Write(string triggerPath, string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(triggerPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        Files.PathGuard.CheckChain(triggerPath);
        if (File.Exists(triggerPath))
        {
            var existing = TryReadId(triggerPath);
            if (!string.Equals(existing, id, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException($"触发器路径已存在非本软件文件，拒绝覆盖：{triggerPath}");
            }
            return;
        }

        var json = JsonSerializer.Serialize(new TriggerContent { Id = id });
        using (var file = new FileStream(triggerPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            file.Write(System.Text.Encoding.UTF8.GetBytes(json));
            file.Flush(true);
        }

        try
        {
            var attributes = File.GetAttributes(triggerPath);
            File.SetAttributes(triggerPath, attributes | FileAttributes.NotContentIndexed);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 属性设置失败不影响触发器功能
        }
    }

    /// <summary>读取触发器中的条目 id；格式不符返回 null。</summary>
    public static string? TryReadId(string triggerPath)
    {
        try
        {
            if (!File.Exists(triggerPath))
            {
                return null;
            }

            var content = JsonSerializer.Deserialize<TriggerContent>(File.ReadAllText(triggerPath));
            return content?.Version == 1 && !string.IsNullOrWhiteSpace(content.Id) ? content.Id : null;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>只删除确认属于本条目的触发器，绝不误删用户同名文件。</summary>
    public static void DeleteOwned(string triggerPath, string id)
    {
        if (string.IsNullOrEmpty(triggerPath) || !File.Exists(triggerPath))
        {
            return;
        }

        Files.PathGuard.CheckChain(triggerPath);
        if (!string.Equals(TryReadId(triggerPath), id, StringComparison.OrdinalIgnoreCase) ||
            File.ReadAllText(triggerPath) != JsonSerializer.Serialize(new TriggerContent { Id = id }))
            throw new IOException("触发器已改变，拒绝清理");
        File.Delete(triggerPath);
    }
}
