using Supernova.Core.Models;

namespace Supernova.Core.Stores;

/// <summary>只做账本结构校验。磁盘身份、ACL 和清单归属由平台层在操作前再次核对。</summary>
internal static class ItemValidation
{
    internal static void Check(ProtectedItem item, bool masterEnabled)
    {
        void Require(bool ok, string reason)
        {
            if (!ok) throw new IOException($"条目 {item.Id}（{item.Mode}）{reason}，账本只读");
        }

        var parts = item.ObjectId?.Split('-');
        Require(parts is [ { Length: 8 }, { Length: 16 }, { Length: 16 } ] &&
            parts.All(p => p.All(Uri.IsHexDigit)) && parts[1] != "0000000000000000", "缺少有效对象身份 ObjectId");
        string? action = null;
        if (item.Pending != null)
        {
            var fields = item.Pending.Split(':');
            Require(fields.Length == 2 && Guid.TryParseExact(fields[1], "N", out _), "操作编号 Pending 无效");
            action = fields[0];
        }
        var inPlace = item.Mode is ProtectMode.Timer or ProtectMode.ReadOnly;
        var password = item.Mode == ProtectMode.Password;
        Require(item.State switch
        {
            LockState.Locked => action == null,
            LockState.Unlocked => password && action == null,
            LockState.Migrating => inPlace ? action is "lock" or "unlock"
                : action is "hide" or "restore" || password && action is "open" or "relock",
            LockState.Failed => !inPlace && (action == null || password && action is "open" or "relock"),
            _ => false
        }, "状态与操作方向冲突");
        Require(item.Mode == ProtectMode.Timer ? DateTimeOffset.TryParse(item.UnlockAt, out _) :
            item.UnlockAt == null, "计时字段 UnlockAt 无效");

        var original = Path.TrimEndingDirectorySeparator(Path.GetFullPath(item.OriginalPath));
        var parent = Path.GetDirectoryName(original);
        Require(parent != null && string.Equals(original, item.OriginalPath, StringComparison.OrdinalIgnoreCase),
            "原位路径未规范化");
        var vault = Path.Combine(parent!, ".snvault", item.Id, Path.GetFileName(original));
        Require(inPlace ? item.VaultPath == null && !item.LegacyManifest :
            string.Equals(item.VaultPath, vault, StringComparison.OrdinalIgnoreCase), "库路径 VaultPath 不匹配");

        if (inPlace || item.Mode == ProtectMode.HiddenLocked)
        {
            // 早期隐藏加锁在搬运后才记录 ACL。该中间态保留给人工核对，不允许猜测基线。
            if (action != "hide" || item.AclBackup != null || item.AppliedAcl != null)
            {
                Require(IsBase64(item.AclBackup, 20), "原权限 AclBackup 缺失或损坏");
                Require(item.AppliedAcl?.StartsWith("D:", StringComparison.Ordinal) == true &&
                    item.AppliedAcl.Contains("(D;", StringComparison.Ordinal), "拟写权限 AppliedAcl 缺失或损坏");
                if (OperatingSystem.IsWindows())
                {
                    try
                    {
                        var before = new System.Security.AccessControl.RawSecurityDescriptor(
                            Convert.FromBase64String(item.AclBackup!), 0);
                        var applied = new System.Security.AccessControl.RawSecurityDescriptor(item.AppliedAcl!);
                        Require(before.DiscretionaryAcl != null && applied.DiscretionaryAcl != null,
                            "权限描述中缺少访问控制列表");
                    }
                    catch (Exception e) when (e is ArgumentException or FormatException or OverflowException)
                    {
                        throw new IOException($"条目 {item.Id} 权限描述无法解析", e);
                    }
                }
            }
            if (item.Mode == ProtectMode.ReadOnly && item.Kind == ItemKind.File)
                Require(item.OriginalAttributes != null, "缺少只读文件原属性");
        }
        else Require(item.AclBackup == null && item.AppliedAcl == null, "包含不适用的权限字段");

        if (!password)
        {
            Require(item.PasswordSource == PasswordSource.None && item.TriggerPath == null &&
                item.Secret == null && item.SessionExpiresAt == null, "包含不适用的密码或会话字段");
            return;
        }
        Require(string.Equals(item.TriggerPath, original + ".snvault", StringComparison.OrdinalIgnoreCase),
            "触发器 TriggerPath 与原位不符");
        Require(item.PasswordSource switch
        {
            PasswordSource.Master => masterEnabled && item.Secret == null,
            PasswordSource.Independent => IsBase64(item.Secret, 1),
            PasswordSource.None => item.Secret == null && item.SessionExpiresAt == null &&
                (item.State == LockState.Failed || action == "restore") && item.Note == ProtectedItem.RecoveryNote,
            _ => false
        }, "凭据来源与已有资料不符");
        Require(item.SessionExpiresAt == null ? item.State != LockState.Unlocked :
            DateTimeOffset.TryParse(item.SessionExpiresAt, out _) &&
            (item.State is LockState.Unlocked or LockState.Failed || action is "relock" or "restore"),
            "会话期限 SessionExpiresAt 与状态不符");
    }

    private static bool IsBase64(string? text, int minimum)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        try { return Convert.FromBase64String(text).Length >= minimum; }
        catch (FormatException) { return false; }
    }
}
