using System.Text.Json;

namespace Supernova.Platform.Windows.Installer;

/// <summary>
/// 安装 / 卸载意图记录（A3：任何磁盘写操作前先留痕）。安装与卸载共用同一份文件，
/// 记录执行前状态与已完成步骤，失败时据此逆序回滚。
/// </summary>
public sealed class InstallIntent
{
    /// <summary>约束备份和回滚目录的操作标识。</summary>
    public string OperationId { get; set; } = string.Empty;

    /// <summary>格式版本。</summary>
    public int Version { get; set; } = 1;

    /// <summary>install 或 uninstall。</summary>
    public string Kind { get; set; } = "install";

    /// <summary>running / completed / failed。</summary>
    public string Status { get; set; } = "running";

    /// <summary>创建时间（ISO 8601）。</summary>
    public string CreatedAt { get; set; } = DateTimeOffset.Now.ToString("O");

    /// <summary>发布目录（仅安装时有效）。</summary>
    public string SourceDirectory { get; set; } = string.Empty;

    /// <summary>安装目录。</summary>
    public string InstallDirectory { get; set; } = string.Empty;

    /// <summary>安装/卸载前的程序目录备份位置。</summary>
    public string BackupDirectory { get; set; } = string.Empty;

    /// <summary>操作前安装目录是否存在。</summary>
    public bool HadInstallDirectoryBefore { get; set; }

    /// <summary>本次是否请求开启开机自启。</summary>
    public bool AutoStart { get; set; }

    /// <summary>本次是否请求注册右键菜单。</summary>
    public bool ContextMenu { get; set; }

    /// <summary>本次是否请求注册触发器关联。</summary>
    public bool TriggerAssociation { get; set; }

    /// <summary>操作前开机自启是否已开启。</summary>
    public bool AutoStartWasEnabled { get; set; }

    /// <summary>操作前开机自启命令。</summary>
    public string? AutoStartCommand { get; set; }

    /// <summary>操作前右键菜单是否已注册。</summary>
    public bool ContextMenuWasEnabled { get; set; }

    /// <summary>操作前右键一键命令。</summary>
    public string? ContextMenuCommand { get; set; }

    /// <summary>操作前触发器关联是否已注册。</summary>
    public bool TriggerWasEnabled { get; set; }

    /// <summary>操作前触发器打开命令。</summary>
    public string? TriggerCommand { get; set; }

    /// <summary>操作前卸载入口是否存在。</summary>
    public bool UninstallEntryExisted { get; set; }

    /// <summary>版本 2 的注册计划及已尝试写入的前缀长度，原值为空引用表示不存在。</summary>
    [System.Text.Json.Serialization.JsonInclude]
    internal List<RegistryChange> RegistryChanges { get; set; } = [];

    /// <summary>是否包含注册表操作。</summary>
    public bool WriteRegistry { get; set; }

    /// <summary>即将或已经执行的注册项数量。</summary>
    public int Attempted { get; set; }

    /// <summary>用于识别意图意外损坏的内容摘要。</summary>
    public string? Digest { get; set; }

    /// <summary>完整步骤列表。</summary>
    public List<string> Steps { get; set; } = [];

    /// <summary>已成功完成的步骤。</summary>
    public List<string> CompletedSteps { get; set; } = [];

    /// <summary>失败原因。</summary>
    public string? Error { get; set; }
}

/// <summary>意图记录的 JSON 读写：临时文件 + 原子替换。</summary>
public static class InstallIntentStore
{
    private static readonly JsonSerializerOptions _options = new() { WriteIndented = true };

    private static string Digest(InstallIntent intent)
    {
        var saved = intent.Digest;
        intent.Digest = null;
        try { return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(intent, _options))); }
        finally { intent.Digest = saved; }
    }

    /// <summary>读取意图；内容损坏时阻止自动回滚。</summary>
    public static async Task<InstallIntent?> LoadAsync(string path)
    {
        try
        {
            Files.PathGuard.CheckChain(path);
            var json = await File.ReadAllTextAsync(path);
            var intent = JsonSerializer.Deserialize<InstallIntent>(json, _options) ?? throw new IOException("意图为空");
            if (intent.Version == 2 && (intent.Digest != Digest(intent) ||
                json != JsonSerializer.Serialize(intent, _options)))
                throw new IOException("安装意图摘要或字段不一致");
            if (intent.Version is not (1 or 2)) throw new IOException("未知安装意图版本");
            return intent;
        }
        catch (FileNotFoundException) { return null; }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new IOException("安装意图无法读取，保留现场，请人工核对", e);
        }
    }

    /// <summary>原子写入意图。</summary>
    public static async Task SaveAsync(string path, InstallIntent intent)
    {
        ArgumentNullException.ThrowIfNull(intent);

        Files.PathGuard.CheckChain(path);
        if (intent.Version == 2)
        {
            var previous = await LoadAsync(path);
            if (previous?.Digest != intent.Digest || previous != null && previous.OperationId != intent.OperationId)
                throw new IOException("安装意图已发生变化，停止覆盖");
            intent.Digest = Digest(intent);
        }
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            await JsonSerializer.SerializeAsync(stream, intent, _options);
            stream.Flush(true);
        }
        File.Move(temp, path, overwrite: true);
        if (intent.Version == 2 && (await LoadAsync(path))?.Digest != intent.Digest)
            throw new IOException("安装意图回读失败");
    }

    /// <summary>删除本软件自己的意图文件。</summary>
    public static void Delete(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }
}
