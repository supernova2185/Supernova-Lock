using System.Text.Json;
using System.Text.Json.Serialization;
using Supernova.Core.Models;

namespace Supernova.Core.Stores;

/// <summary>
/// 账本读写：临时文件 + 原子替换 + *.bak 轮转备份，损坏时自动回退到最近的可用备份（防呆要求 N4）。
/// </summary>
public sealed class LedgerStore
{
    public const string FileName = "ledger.json";

    public const string BackupPrefix = "ledger.json.bak";

    public const int MaxBackups = 3;

    private static readonly JsonSerializerOptions _serializerOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    public LedgerStore(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        DataDirectory = dataDirectory;
        Directory.CreateDirectory(DataDirectory);
    }

    public string DataDirectory { get; }

    public string LedgerPath => Path.Combine(DataDirectory, FileName);

    public bool Exists() => File.Exists(LedgerPath);

    /// <summary>备份文件路径，index 从 1 开始（1 表示最新备份）。</summary>
    public static string BackupName(int index) => $"{BackupPrefix}{index}";

    /// <summary>读取账本。主文件损坏时依次尝试备份，返回是否发生了回退。</summary>
    public LedgerLoadResult Load()
    {
        var primary = TryRead(LedgerPath);
        if (primary is not null)
        {
            return new LedgerLoadResult(primary, false, LedgerPath);
        }

        for (var i = 1; i <= MaxBackups; i++)
        {
            var backupPath = Path.Combine(DataDirectory, BackupName(i));
            var backup = TryRead(backupPath);
            if (backup is not null)
            {
                return new LedgerLoadResult(backup, true, backupPath);
            }
        }

        // 没有任何可用账本：返回空账本，调用方按首次启动处理
        return new LedgerLoadResult(new Ledger(), false, null);
    }

    /// <summary>保存账本：先轮转备份，再原子写入。</summary>
    public void Save(Ledger ledger)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        RotateBackups();
        var tmp = LedgerPath + ".tmp";
        var json = JsonSerializer.Serialize(ledger, _serializerOptions);
        File.WriteAllText(tmp, json);
        File.Move(tmp, LedgerPath, overwrite: true);
    }

    private void RotateBackups()
    {
        if (!File.Exists(LedgerPath))
        {
            return;
        }

        // 旧备份依次后移：bak2 -> bak3, bak1 -> bak2
        for (var i = MaxBackups; i >= 2; i--)
        {
            var from = Path.Combine(DataDirectory, BackupName(i - 1));
            var to = Path.Combine(DataDirectory, BackupName(i));
            if (File.Exists(from))
            {
                File.Move(from, to, overwrite: true);
            }
        }

        try
        {
            File.Copy(LedgerPath, Path.Combine(DataDirectory, BackupName(1)), overwrite: true);
        }
        catch (IOException)
        {
            // 复制失败不影响主流程，保留旧备份即可
        }
    }

    private static Ledger? TryRead(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var json = File.ReadAllText(path);
            var ledger = JsonSerializer.Deserialize<Ledger>(json, _serializerOptions);
            if (ledger is null || ledger.Items is null)
            {
                return null;
            }

            ledger.Items.RemoveAll(i => string.IsNullOrWhiteSpace(i.Id));
            return ledger;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

public sealed record LedgerLoadResult(Ledger Ledger, bool RecoveredFromBackup, string? SourcePath);
