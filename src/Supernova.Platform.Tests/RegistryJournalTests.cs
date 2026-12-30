using Microsoft.Win32;
using Supernova.Platform.Windows.Installer;
using Xunit;

namespace Supernova.Platform.Tests;

/// <summary>显式注入内存注册表，永远不访问真实 HKCU。</summary>
public sealed class RegistryJournalTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("snv-journal-");
    private string Data => _root.CreateSubdirectory("data").FullName;
    public void Dispose() => _root.Delete(true);

    private sealed class MemoryValues : IRegistryValues
    {
        internal readonly Dictionary<(string Key, string Name), RawValue> Values = new();
        internal int Writes;
        internal Action<int>? After;

        public RawValue? Read(string key, string name) => Values.GetValueOrDefault((key, name));

        public void Write(string key, string name, RawValue? value)
        {
            if (value == null) Values.Remove((key, name));
            else Values[(key, name)] = value;
            Writes++;
            After?.Invoke(Writes);
        }

        internal string[] Snapshot() => Values.Select(p => $"{p.Key}:{p.Value.Kind}:{p.Value.Data}").Order().ToArray();
    }

    private InstallIntent Plan(MemoryValues values, bool remove = false)
    {
        var op = Guid.NewGuid().ToString("N");
        var intent = new InstallIntent
        {
            Version = 2, OperationId = op, Kind = remove ? "uninstall-v2" : "install-v2",
            InstallDirectory = InstallService.DirectoryFor(Data), BackupDirectory = Path.Combine(Data, "App.backup-" + op),
            AutoStart = true, ContextMenu = true, TriggerAssociation = true, WriteRegistry = true
        };
        RegistryJournal.Capture(intent, values);
        return intent;
    }

    private static void Populate(MemoryValues values, InstallIntent plan)
    {
        foreach (var c in plan.RegistryChanges)
            if (c.After != null) values.Values[(c.Key, c.Name)] = c.After;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 逐值写入后失败_按落盘意图逆序回滚两次(bool remove)
    {
        var values = new MemoryValues();
        var seed = Plan(values);
        if (remove) Populate(values, seed);
        var first = seed.RegistryChanges[1];
        values.Values[(first.Key + @"\unknown", "other")] = new(RegistryValueKind.String, "untouched");
        var before = values.Snapshot();
        int count = Plan(values, remove).RegistryChanges.Count(c => c.Before != c.After);
        Assert.Equal(40, count);
        for (var n = 1; n <= count; n++)
        {
            var plan = Plan(values, remove);
            var path = Path.Combine(Data, plan.OperationId + ".json");
            await InstallIntentStore.SaveAsync(path, plan);
            values.Writes = 0;
            values.After = step => { if (step == n) throw new IOException("注入写后中止"); };
            var failure = await Assert.ThrowsAsync<IOException>(() => RegistryJournal.ApplyAsync(plan, path, values));
            Assert.Equal("注入写后中止", failure.Message);
            var loaded = (await InstallIntentStore.LoadAsync(path))!;
            Assert.Equal(n, loaded.RegistryChanges.Take(loaded.Attempted).Count(c => c.Before != c.After));
            values.After = null;
            RegistryJournal.Rollback(loaded, values);
            Assert.Equal(before, values.Snapshot());
            int writes = values.Writes;
            RegistryJournal.Rollback(loaded, values);
            Assert.Equal(writes, values.Writes);
            Assert.Equal(before, values.Snapshot());
        }
    }

    [Fact]
    public async Task 带引号参数未展开变量空值和不同类型均原样恢复()
    {
        var values = new MemoryValues();
        var seed = Plan(values);
        Populate(values, seed);
        var startup = seed.RegistryChanges[0];
        values.Values[(startup.Key, startup.Name)] = new(RegistryValueKind.ExpandString,
            startup.After!.Data + " --extra \"%TEMP%\\a b\"");
        var icon = seed.RegistryChanges.First(c => c.Name == "Icon");
        values.Values[(icon.Key, icon.Name)] = new(RegistryValueKind.String, "");
        var modify = seed.RegistryChanges.Single(c => c.Name == "NoModify");
        values.Values[(modify.Key, modify.Name)] = new(RegistryValueKind.DWord, "0");
        var before = values.Snapshot();
        var plan = Plan(values);
        var path = InstallService.IntentFor(Data);
        await InstallIntentStore.SaveAsync(path, plan);
        await RegistryJournal.ApplyAsync(plan, path, values);
        Assert.Equal(3, values.Writes);
        RegistryJournal.Rollback((await InstallIntentStore.LoadAsync(path))!, values);
        Assert.Equal(before, values.Snapshot());
    }

    [Fact]
    public void 外部命令和意图中未列明的目标均拒绝()
    {
        var values = new MemoryValues();
        var plan = Plan(values);
        var first = plan.RegistryChanges[0];
        values.Values[(first.Key, first.Name)] = new(RegistryValueKind.String, "foreign.exe");
        Assert.Throws<IOException>(() => Plan(values));
        plan.RegistryChanges[0] = first with { Name = "other" };
        Assert.Throws<IOException>(() => RegistryJournal.Rollback(plan, values));
        Assert.Equal(0, values.Writes);
    }

    private string Source()
    {
        var source = _root.CreateSubdirectory("release").FullName;
        foreach (var file in new[] { "Supernova.UI.exe", "snv.exe" })
            File.WriteAllText(Path.Combine(source, file), "test-" + file);
        var map = Directory.GetFiles(source).ToDictionary(f => Path.GetFileName(f),
            f => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f))));
        File.WriteAllText(Path.Combine(source, "snv-release.json"), System.Text.Json.JsonSerializer.Serialize(map));
        return source;
    }

    [Fact]
    public async Task 卸载时外部修改保留外部值和程序备份()
    {
        var values = new MemoryValues();
        var installed = await InstallService.InstallCoreAsync(Source(), new(true, true, true), null, Data, values);
        Assert.True(installed.Success, installed.Message);
        var first = Plan(values).RegistryChanges[0];
        var external = new RawValue(RegistryValueKind.String, "other");
        values.Writes = 0;
        values.After = n =>
        {
            if (n != 3) return;
            values.Values[(first.Key, first.Name)] = external;
            throw new IOException("外部改值");
        };
        var result = await InstallService.UninstallCoreAsync(null, Data, true, values);
        Assert.False(result.Success);
        Assert.Contains("外部", result.Message);
        Assert.Equal(external, values.Read(first.Key, first.Name));
        var failed = (await InstallIntentStore.LoadAsync(InstallService.IntentFor(Data)))!;
        Assert.Equal("failed", failed.Status);
        Assert.Equal("test-snv.exe", File.ReadAllText(Path.Combine(failed.BackupDirectory, "snv.exe")));
        Assert.Equal(40, values.Values.Count);
    }

    [Fact]
    public async Task 卸载最终提交前检测到历史痕迹_程序和注册原样回滚()
    {
        var values = new MemoryValues();
        Assert.True((await InstallService.InstallCoreAsync(Source(), new(true, true, true), null, Data, values)).Success);
        var before = values.Snapshot();
        values.Writes = 0;
        values.After = n => { if (n == 1) Directory.CreateDirectory(Path.Combine(Data, "review-test")); };
        var result = await InstallService.UninstallCoreAsync(null, Data, true, values);
        Assert.False(result.Success);
        Assert.Contains("提交前", result.Message);
        Assert.Equal(before, values.Snapshot());
        Assert.True(InstallService.IsInstalled(Data));
        Assert.True(Directory.Exists(Path.Combine(Data, "review-test")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 无快照旧意图或损坏摘要禁止覆盖(bool legacy)
    {
        var values = new MemoryValues();
        var plan = Plan(values);
        if (legacy)
        {
            plan.Version = 1;
            plan.Kind = "install";
            plan.RegistryChanges.Clear();
        }
        var path = InstallService.IntentFor(Data);
        await InstallIntentStore.SaveAsync(path, plan);
        if (!legacy) File.AppendAllText(path, " ");
        var bytes = File.ReadAllBytes(path);
        var result = await InstallService.InstallCoreAsync(Source(), new(true, true, true), null, Data, values);
        Assert.False(result.Success);
        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.Equal(0, values.Writes);
        Assert.False(InstallService.IsInstalled(Data));
    }

    [Fact]
    public async Task 尚未写入的外部同值_回滚不能误删()
    {
        var values = new MemoryValues();
        var plan = Plan(values);
        var second = plan.RegistryChanges[1];
        var path = InstallService.IntentFor(Data);
        await InstallIntentStore.SaveAsync(path, plan);
        values.After = n =>
        {
            if (n == 1) values.Values[(second.Key, second.Name)] = second.After!;
        };
        await Assert.ThrowsAsync<IOException>(() => RegistryJournal.ApplyAsync(plan, path, values));
        var disk = (await InstallIntentStore.LoadAsync(path))!;
        Assert.Equal(1, disk.Attempted);
        RegistryJournal.Rollback(disk, values);
        Assert.Single(values.Values);
        Assert.Equal(second.After, values.Read(second.Key, second.Name));
    }

    [Fact]
    public async Task 仅有迁移目录时禁止覆盖安装和卸载()
    {
        var source = Source();
        var values = new MemoryValues();
        var options = new InstallOptions(true, true, true);
        Assert.True((await InstallService.InstallCoreAsync(source, options, null, Data, values)).Success);
        var before = values.Snapshot();
        var count = values.Writes;
        Directory.CreateDirectory(Path.Combine(Data, "review-old"));
        Assert.False((await InstallService.InstallCoreAsync(source, options, null, Data, values)).Success);
        Assert.False((await InstallService.UninstallCoreAsync(null, Data, true, values)).Success);
        Assert.Equal(count, values.Writes);
        Assert.Equal(before, values.Snapshot());
        Assert.False(File.Exists(InstallService.IntentFor(Data)));
        Assert.Equal("test-snv.exe", File.ReadAllText(Path.Combine(InstallService.DirectoryFor(Data), "snv.exe")));
    }
}
