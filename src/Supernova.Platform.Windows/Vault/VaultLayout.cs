namespace Supernova.Platform.Windows.Vault;

/// <summary>
/// 保险库布局：默认放在与目标同一父目录下的隐藏容器 <c>&lt;父目录&gt;/.snvault/&lt;id&gt;/&lt;原名&gt;</c>。
/// 同父目录 ⇒ 与源同卷 ⇒ Move 为元数据操作，对超大目录也是秒级（《02-技术路线文档》4.2）。
/// </summary>
public static class VaultLayout
{
    public const string ContainerName = ".snvault";

    public const string ManifestSuffix = ".snvmanifest.json";

    /// <summary>计算保险库中该条目的存放路径。</summary>
    public static string GetVaultPath(string originalPath, string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(originalPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(originalPath));
        if (string.IsNullOrEmpty(parent))
        {
            throw new ArgumentException($"无法解析父目录：{originalPath}", nameof(originalPath));
        }

        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(originalPath));
        return Path.Combine(parent, ContainerName, id, name);
    }

    /// <summary>保险库容器路径（<c>&lt;父目录&gt;/.snvault</c>）。</summary>
    public static string GetContainerPath(string originalPath)
    {
        var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(originalPath));
        if (string.IsNullOrEmpty(parent))
        {
            throw new ArgumentException($"无法解析父目录：{originalPath}", nameof(originalPath));
        }

        return Path.Combine(parent, ContainerName);
    }

    /// <summary>冗余清单文件路径（与存放对象同级）。</summary>
    public static string GetManifestPath(string vaultPath)
    {
        var dir = Path.GetDirectoryName(vaultPath) ?? throw new ArgumentException(nameof(vaultPath));
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(vaultPath));
        return Path.Combine(dir, name + ManifestSuffix);
    }

    /// <summary>密码模式下留在原位的触发器文件路径。</summary>
    public static string GetTriggerPath(string originalPath)
        => Path.TrimEndingDirectorySeparator(originalPath) + ".snvault";
}
