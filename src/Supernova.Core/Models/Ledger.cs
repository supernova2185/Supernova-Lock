namespace Supernova.Core.Models;

/// <summary>账本根节点：所有保护策略的唯一真相源。</summary>
public sealed class Ledger
{
    public const int CurrentVersion = 1;

    /// <summary>每次有效提交递增，旧版文件从零起步。</summary>
    public long Revision { get; set; }

    /// <summary>读取时的内容指纹，不写入账本。</summary>
    internal string? Snapshot { get; set; }

    public int Version { get; set; } = CurrentVersion;

    public MasterConfig Master { get; set; } = new();

    public List<ProtectedItem> Items { get; set; } = new();

    /// <summary>主密码配置（不含任何明文密码）。</summary>
    public sealed class MasterConfig
    {
        public bool Enabled { get; set; }

        /// <summary>主密码派生盐（Base64）。</summary>
        public string? Salt { get; set; }

        /// <summary>主密码派生结果（Base64），仅用于校验。</summary>
        public string? Verifier { get; set; }

        /// <summary>应急恢复码派生盐（Base64）。</summary>
        public string? RecoverySalt { get; set; }

        /// <summary>应急恢复码派生结果（Base64），仅用于校验。</summary>
        public string? RecoveryVerifier { get; set; }
    }

    public ProtectedItem? Find(string id) =>
        Items.FirstOrDefault(i => string.Equals(i.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>完整性检查：找出数据位置均不可达的异常条目。</summary>
    public IEnumerable<ProtectedItem> FindBroken()
    {
        foreach (var item in Items)
        {
            var inOriginal = !string.IsNullOrWhiteSpace(item.OriginalPath);
            var inVault = !string.IsNullOrWhiteSpace(item.VaultPath);
            // 两者都为空代表记录本身残缺
            if (!inOriginal && !inVault)
            {
                yield return item;
            }
        }
    }
}
