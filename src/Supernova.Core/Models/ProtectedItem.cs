namespace Supernova.Core.Models;

/// <summary>一条受保护记录。不变式：数据在 <see cref="VaultPath"/> 或 <see cref="OriginalPath"/> 二者之一可达。</summary>
public sealed class ProtectedItem
{
    /// <summary>唯一标识（GUID，短横线形式）。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>保护前的原始完整路径。</summary>
    public string OriginalPath { get; set; } = string.Empty;

    public ItemKind Kind { get; set; } = ItemKind.Directory;

    public ProtectMode Mode { get; set; } = ProtectMode.Hidden;

    public LockState State { get; set; } = LockState.Locked;

    /// <summary>保险库中的实际位置；未搬移时为 null。</summary>
    public string? VaultPath { get; set; }

    /// <summary>密码模式下留在原位的触发器文件路径；无触发器时为 null。</summary>
    public string? TriggerPath { get; set; }

    public PasswordSource PasswordSource { get; set; } = PasswordSource.None;

    /// <summary>独立密码密文（Base64 DPAPI 结果）；仅在独立密码模式下有值。</summary>
    public string? Secret { get; set; }

    /// <summary>计时锁到期时间（本地时间 ISO8601）；非计时锁为 null。</summary>
    public string? UnlockAt { get; set; }

    /// <summary>密码模式临时解锁会话的到期时间；非临时解锁态为 null。</summary>
    public string? SessionExpiresAt { get; set; }

    /// <summary>保护前 ACL 的备份（Base64 二进制安全描述符），用于精确还原。</summary>
    public string? AclBackup { get; set; }

    /// <summary>保护前的文件属性（位组合），用于精确还原（如只读模式加上的 ReadOnly）。</summary>
    public int? OriginalAttributes { get; set; }

    public string? Note { get; set; }

    public string CreatedAt { get; set; } = DateTimeOffset.Now.ToString("O");

    public string UpdatedAt { get; set; } = DateTimeOffset.Now.ToString("O");

    public string? LastError { get; set; }

    /// <summary>标记更新时间戳。</summary>
    public void Touch() => UpdatedAt = DateTimeOffset.Now.ToString("O");
}
