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

    private static readonly AsyncLocal<string?> Held = new();

    private sealed class Lease(FileStream? file) : IDisposable
    {
        public void Dispose()
        {
            if (file == null) return;
            Held.Value = null;
            file.Dispose();
        }
    }

    /// <summary>同一数据目录的所有进程串行变更。竞争时立即失败，禁止等待用户输入。</summary>
    public IDisposable Enter()
    {
        var path = Path.GetFullPath(LedgerPath) + ".lock";
        if (Held.Value == path) return new Lease(null);
        if (Held.Value != null) throw new IOException("不能同时操作两个数据目录");
        var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Held.Value = path;
        return new Lease(file);
    }

    /// <summary>允许只读检查回退版本，禁止用过期备份继续写入。</summary>
    public LedgerLoadResult Load()
    {
        var primary = TryRead(LedgerPath, out var problem);
        if (primary != null)
        {
            var legacy = primary.Revision == 0 && primary.Items.Count > 0;
            return new(primary, false, LedgerPath, legacy ? "旧版账本只读，请先运行 snv review 核对。" : null);
        }
        for (int i = 1; i <= MaxBackups; i++)
        {
            var path = Path.Combine(DataDirectory, BackupName(i));
            var backup = TryRead(path, out var error);
            if (backup != null) return new(backup, true, path, "正在查看旧备份，须先核对数据，已停止自动写入");
            problem ??= error;
        }
        if (problem == null && Directory.EnumerateFileSystemEntries(DataDirectory)
            .Select(Path.GetFileName).Any(name => name != "ledger.json.lock" &&
                (name!.StartsWith("ledger.json.", StringComparison.OrdinalIgnoreCase) ||
                 name is "settings.json" or "acl-recovery" ||
                 (name == "logs" && Directory.EnumerateFileSystemEntries(Path.Combine(DataDirectory, "logs")).Any()))))
            problem = "发现历史记录但主账本缺失，请先核对";
        return new(new Ledger(), false, null, problem);
    }

    /// <summary>在任何有副作用的操作之前检查主账本可用性。</summary>
    public Ledger RequireHealthy()
    {
        var result = Load();
        if (result.Problem != null) throw new IOException(result.Problem);
        return result.Ledger;
    }

    /// <summary>只迁移用户已核对的旧版记录，保留整组原始文件与备份。</summary>
    public void CommitReview(Ledger preview)
    {
        using var lease = Enter();
        var old = Load();
        if (old.SourcePath != LedgerPath || old.Ledger.Revision != 0 || preview.Snapshot != old.Ledger.Snapshot ||
            preview.Items.Any(i => i.ObjectId == null) || preview.Items.Count != old.Ledger.Items.Count)
            throw new IOException("旧版账本已变化，重新核对");
        var dir = Directory.CreateDirectory(Path.Combine(DataDirectory, "review-" + Guid.NewGuid().ToString("N")));
        foreach (var file in Directory.EnumerateFiles(DataDirectory, "ledger.json*"))
            if (file != LedgerPath + ".lock")
                File.Copy(file, Path.Combine(dir.FullName, Path.GetFileName(file)), false);
        Commit(preview, old.Ledger);
    }

    /// <summary>避免首次写偏好或日志后把新安装误判为账本丢失。</summary>
    public void InitializeIfNew()
    {
        using var lease = Enter();
        var current = Load();
        if (current.SourcePath == null && current.Problem == null) Save(current.Ledger);
    }

    /// <summary>提交时验证原始版本及快照，拒绝旧副本和无效数据。</summary>
    public void Save(Ledger ledger)
    {
        using var lease = Enter();
        Commit(ledger, RequireHealthy());
    }

    private void Commit(Ledger ledger, Ledger current)
    {
        if (ledger.Revision != current.Revision || ledger.Snapshot != current.Snapshot)
            throw new IOException("账本已被其他操作更新，请刷新后重试");
        Validate(ledger);
        var before = JsonSerializer.Serialize(ledger, _serializerOptions);
        if (ledger.Snapshot != null && before == JsonSerializer.Serialize(current, _serializerOptions)) return;
        long revision = ledger.Revision;
        string tmp = LedgerPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            ledger.Revision = checked(revision + 1);
            var json = JsonSerializer.SerializeToUtf8Bytes(ledger, _serializerOptions);
            using (var target = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                target.Write(json);
                target.Flush(true);
            }
            if (!File.ReadAllBytes(tmp).AsSpan().SequenceEqual(json)) throw new IOException("账本写入校验失败");
            if (current.Snapshot != null)
            {
                for (int i = MaxBackups; i >= 2; i--)
                {
                    var old = Path.Combine(DataDirectory, BackupName(i - 1));
                    if (File.Exists(old)) File.Move(old, Path.Combine(DataDirectory, BackupName(i)), true);
                }
                File.Replace(tmp, LedgerPath, Path.Combine(DataDirectory, BackupName(1)));
            }
            else
            {
                using (new FileStream(LedgerPath + ".initialized", FileMode.CreateNew, FileAccess.Write)) { }
                File.Move(tmp, LedgerPath);
            }
            ledger.Snapshot = Fingerprint(json);
        }
        catch
        {
            ledger.Revision = revision;
            throw;
        }
    }

    private static string Fingerprint(byte[] bytes) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));

    private static void Validate(Ledger ledger)
    {
        if (ledger.Version != Ledger.CurrentVersion || ledger.Revision < 0 || ledger.Master == null ||
            ledger.Items == null || ledger.Master.Enabled && new[] { ledger.Master.Salt, ledger.Master.Verifier,
                ledger.Master.RecoverySalt, ledger.Master.RecoveryVerifier }.Any(string.IsNullOrWhiteSpace))
            throw new IOException("账本版本或主密码信息无效");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var i in ledger.Items)
        {
            if (i == null || !Guid.TryParseExact(i.Id, "D", out _) || !ids.Add(i.Id) ||
                string.IsNullOrWhiteSpace(i.OriginalPath) || !Path.IsPathFullyQualified(i.OriginalPath) ||
                !paths.Add(Path.GetFullPath(i.OriginalPath)) || !Enum.IsDefined(i.Mode) ||
                !Enum.IsDefined(i.Kind) || !Enum.IsDefined(i.State) || !Enum.IsDefined(i.PasswordSource) ||
                !DateTimeOffset.TryParse(i.CreatedAt, out _) || !DateTimeOffset.TryParse(i.UpdatedAt, out _) ||
                i.Mode == ProtectMode.Timer && !DateTimeOffset.TryParse(i.UnlockAt, out _) ||
                i.Mode == ProtectMode.Password && i.State == LockState.Unlocked &&
                    !DateTimeOffset.TryParse(i.SessionExpiresAt, out _))
                throw new IOException("账本条目无效或重复，请先核对");
        }
    }

    private static Ledger? TryRead(string path, out string? problem)
    {
        problem = null;
        try
        {
            var bytes = File.ReadAllBytes(path);
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            if (!root.TryGetProperty("Version", out _) || !root.TryGetProperty("Master", out var master) ||
                !master.TryGetProperty("Enabled", out _) ||
                !root.TryGetProperty("Items", out var items)) throw new JsonException();
            foreach (var entry in items.EnumerateArray())
                foreach (var name in new[] { "Id", "Mode", "State", "Kind", "OriginalPath", "CreatedAt", "UpdatedAt" })
                    if (!entry.TryGetProperty(name, out _)) throw new JsonException();
            var ledger = JsonSerializer.Deserialize<Ledger>(bytes, _serializerOptions) ?? throw new JsonException();
            Validate(ledger);
            ledger.Snapshot = Fingerprint(bytes);
            return ledger;
        }
        catch (FileNotFoundException) { return null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or
            InvalidOperationException or ArgumentException or NotSupportedException)
        {
            problem = $"账本无法安全读取，已暂停写入：{e.Message}";
            return null;
        }
    }
}

/// <summary>Problem 非空时只能查看，不允许写入或卸载。</summary>
public sealed record LedgerLoadResult(Ledger Ledger, bool RecoveredFromBackup, string? SourcePath, string? Problem = null);
