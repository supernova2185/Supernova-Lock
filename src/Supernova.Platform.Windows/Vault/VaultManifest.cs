using System.Text.Json;
using Supernova.Core.Models;

namespace Supernova.Platform.Windows.Vault;

/// <summary>
/// 冗余清单：与保险库内的对象同级写入。
/// 即使主账本损坏，也能通过扫描 <c>.snvault</c> 目录重建索引（防呆兜底）。
/// </summary>
public sealed class VaultManifest
{
    public string Id { get; set; } = string.Empty;

    public string OriginalPath { get; set; } = string.Empty;

    /// <summary>对应保护对象的文件身份。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ObjectId { get; set; }

    public string Name { get; set; } = string.Empty;

    public ItemKind Kind { get; set; }

    public ProtectMode Mode { get; set; }

    public string CreatedAt { get; set; } = DateTimeOffset.Now.ToString("O");

    public static VaultManifest FromItem(ProtectedItem item) => new()
    {
        Id = item.Id,
        ObjectId = item.LegacyManifest ? null : item.ObjectId,
        OriginalPath = item.OriginalPath,
        Name = Path.GetFileName(Path.TrimEndingDirectorySeparator(item.OriginalPath)),
        Kind = item.Kind,
        Mode = item.Mode,
        CreatedAt = item.CreatedAt,
    };

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions.Indented);

    public static VaultManifest? TryRead(string manifestPath)
    {
        try
        {
            if (!File.Exists(manifestPath))
            {
                return null;
            }

            return JsonSerializer.Deserialize<VaultManifest>(File.ReadAllText(manifestPath), JsonOptions.Indented);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

internal static class JsonOptions
{
    public static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
}
