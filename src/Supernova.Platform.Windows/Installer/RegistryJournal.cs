using Microsoft.Win32;
using Menu = Supernova.Platform.Windows.Shell.ContextMenuRegistration;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Supernova.Platform.Tests")]

namespace Supernova.Platform.Windows.Installer;

/// <summary>空引用表示不存在，空字符串是有效的原值。可展开字符串保留未展开的内容。</summary>
internal sealed record RawValue(RegistryValueKind Kind, string Data);
internal sealed record RegistryChange(string Key, string Name, RawValue? Before, RawValue? After);

internal interface IRegistryValues
{
    RawValue? Read(string key, string name);
    void Write(string key, string name, RawValue? value);
}

internal sealed class CurrentUserValues : IRegistryValues
{
    public RawValue? Read(string key, string name)
    {
        using var handle = Registry.CurrentUser.OpenSubKey(key);
        if (handle == null || !handle.GetValueNames().Contains(name, StringComparer.OrdinalIgnoreCase)) return null;
        var kind = handle.GetValueKind(name);
        var value = handle.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        return (kind, value) switch
        {
            (RegistryValueKind.String or RegistryValueKind.ExpandString, string text) => new(kind, text),
            (RegistryValueKind.DWord, int number) => new(kind, number.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            _ => throw new IOException("注册值类型不支持，已停止")
        };
    }

    public void Write(string key, string name, RawValue? value)
    {
        if (value == null)
        {
            using var existing = Registry.CurrentUser.OpenSubKey(key, writable: true);
            existing?.DeleteValue(name, false);
            return;
        }
        using var handle = Registry.CurrentUser.CreateSubKey(key);
        object data = value.Kind == RegistryValueKind.DWord
            ? int.Parse(value.Data, System.Globalization.CultureInfo.InvariantCulture) : value.Data;
        handle.SetValue(name, data, value.Kind);
    }
}

/// <summary>只准操作固定的产品值。意图中读出的路径不能直接成为注册表写入目标。</summary>
internal static class RegistryJournal
{
    private const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Trigger = @"Software\Classes\.snvault";
    private const string Remove = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\SupernovaLock";
    private static RawValue Text(string value) => new(RegistryValueKind.String, value);

    private static List<RegistryChange> Plan(InstallIntent intent, Func<string, string, RawValue?> read)
    {
        var result = new List<RegistryChange>();
        if (!intent.WriteRegistry) return result;
        var uninstall = intent.Kind == "uninstall-v2";
        var ui = Path.Combine(intent.InstallDirectory, "Supernova.UI.exe");
        var setup = Path.Combine(intent.InstallDirectory, "Supernova.Setup.exe");
        void Add(string key, string name, RawValue? expected, bool owned = false)
        {
            var before = read(key, name);
            if (before != null)
            {
                if (before.Data == null || before.Kind is not (RegistryValueKind.String or
                    RegistryValueKind.ExpandString or RegistryValueKind.DWord) ||
                    before.Kind == RegistryValueKind.DWord && !int.TryParse(before.Data, out _))
                    throw new IOException("注册值格式异常");
                if (!owned && before != expected)
                    throw new IOException($"注册值归属不明，停止操作：{key} [{name}]");
            }
            result.Add(new(key, name, before, uninstall ? null : expected));
        }

        // 只比较程序路径和本软件的命令前缀，原命令始终按完整原值保留。
        static bool Matches(RawValue? raw, string exe, string verb)
        {
            if (raw == null || raw.Kind is not (RegistryValueKind.String or RegistryValueKind.ExpandString)
                || raw.Data == null) return false;
            var command = raw.Data.TrimStart();
            return new[] { $"\"{exe}\" {verb}", $"{exe} {verb}" }.Any(prefix =>
                command.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
                command.StartsWith(prefix + " ", StringComparison.OrdinalIgnoreCase));
        }
        void Command(string key, string name, string exe, string verb, string command, bool allowEmpty = false)
        {
            var value = read(key, name);
            Add(key, name, Text(command), Matches(value, exe, verb) ||
                allowEmpty && value?.Data == string.Empty);
        }

        if (uninstall || intent.AutoStart)
            Command(Run, "SupernovaLock", ui, "--startup", $"\"{ui}\" --startup");
        if (uninstall || intent.ContextMenu)
        {
            foreach (var root in Menu._roots)
            {
                bool marked = read(root, Menu.MarkerName) == Text(Menu.MarkerValue);
                var caption = read(root, "");
                Add(root, "", Text("Supernova 加锁（上次模式）"), marked &&
                    (caption?.Data == "" || caption?.Data?.StartsWith("Supernova 加锁（上次", StringComparison.Ordinal) == true));
                Add(root, Menu.MarkerName, Text(Menu.MarkerValue));
                Add(root, "Icon", Text($"{ui},0"), marked && read(root, "Icon")?.Data == "");
                Command(root + @"\command", "", ui, "shell-protect last", Menu.CommandFor(ui, "last"), marked);
                foreach (var (token, _, text) in Menu._modes)
                {
                    var mode = root + @"\shell\" + token;
                    Add(mode, "", Text(text));
                    Command(mode + @"\command", "", ui, "shell-protect " + token, Menu.CommandFor(ui, token), marked);
                }
            }
        }
        if (uninstall || intent.TriggerAssociation)
        {
            Add(Trigger, "", Text("Supernova Lock 密码触发器"));
            Add(Trigger + @"\DefaultIcon", "", Text(@"%SystemRoot%\System32\shell32.dll,3"));
            Command(Trigger + @"\shell\open\command", "", ui, "prompt", $"\"{ui}\" prompt \"%1\"");
        }
        var known = read(Remove, "InstallLocation") == Text(intent.InstallDirectory) &&
            read(Remove, "Publisher") == Text(UninstallRegistration.ProductName);
        Add(Remove, "DisplayName", Text($"{UninstallRegistration.ProductName} {UninstallRegistration.Version}（超新星文件锁）"),
            known && read(Remove, "DisplayName")?.Data?.StartsWith("Supernova Lock ", StringComparison.Ordinal) == true);
        Add(Remove, "DisplayVersion", Text(UninstallRegistration.Version), known);
        Add(Remove, "Publisher", Text(UninstallRegistration.ProductName));
        Add(Remove, "DisplayIcon", Text($"{ui},0"));
        Add(Remove, "InstallLocation", Text(intent.InstallDirectory));
        Command(Remove, "UninstallString", setup, "--uninstall", $"\"{setup}\" --uninstall");
        Add(Remove, "QuietUninstallString", null, Matches(read(Remove, "QuietUninstallString"), setup, "--uninstall"));
        Add(Remove, "NoModify", new(RegistryValueKind.DWord, "1"), known);
        Add(Remove, "NoRepair", new(RegistryValueKind.DWord, "1"), known);
        return result;
    }

    internal static void Capture(InstallIntent intent, IRegistryValues values)
    {
        var snapshot = new Dictionary<(string, string), RawValue?>();
        intent.RegistryChanges = Plan(intent, (key, name) =>
        {
            if (!snapshot.TryGetValue((key, name), out var value))
                snapshot[(key, name)] = value = values.Read(key, name);
            return value;
        });
    }

    internal static void Validate(InstallIntent intent)
    {
        if (intent.Version != 2 || intent.Kind is not ("install-v2" or "uninstall-v2") ||
            intent.Status is not ("running" or "failed" or "completed") ||
            intent.RegistryChanges == null || intent.CompletedSteps == null || intent.Steps == null ||
            intent.Attempted < 0 || intent.Attempted > intent.RegistryChanges.Count ||
            intent.Status == "completed" && intent.Attempted != intent.RegistryChanges.Count)
            throw new IOException("旧意图缺少快照或注册进度不完整，请保留现场");
        var saved = new Dictionary<(string, string), RawValue?>();
        foreach (var change in intent.RegistryChanges)
            if (change == null || !saved.TryAdd((change.Key, change.Name), change.Before))
                throw new IOException("注册快照重复或损坏");
        var expected = Plan(intent, (key, name) => saved.GetValueOrDefault((key, name)));
        if (!expected.SequenceEqual(intent.RegistryChanges)) throw new IOException("注册计划与允许的目标不一致");
    }

    internal static async Task ApplyAsync(InstallIntent intent, string path, IRegistryValues values)
    {
        Validate(intent);
        for (int i = 0; i < intent.RegistryChanges.Count; i++)
        {
            var change = intent.RegistryChanges[i];
            if (values.Read(change.Key, change.Name) != change.Before)
                throw new IOException("注册值在记录写入意图前已改变，保留外部变化");
            intent.Attempted = i + 1;
            await InstallIntentStore.SaveAsync(path, intent);
            if (values.Read(change.Key, change.Name) != change.Before)
            {
                // 尚未调用 Write，不能把此时出现的外部值算为本次写入。
                intent.Attempted = i;
                await InstallIntentStore.SaveAsync(path, intent);
                throw new IOException("注册值在写入前发生变化");
            }
            if (change.Before == change.After) continue;
            values.Write(change.Key, change.Name, change.After);
            if (values.Read(change.Key, change.Name) != change.After)
                throw new IOException("注册值回读不一致");
        }
    }

    internal static void CheckFinal(InstallIntent intent, IRegistryValues values)
    {
        foreach (var change in intent.RegistryChanges)
            if (values.Read(change.Key, change.Name) != change.After)
                throw new IOException("提交前注册值已改变");
    }

    internal static void Rollback(InstallIntent intent, IRegistryValues values)
    {
        Validate(intent);
        var conflicts = new List<string>();
        foreach (var c in intent.RegistryChanges.Take(intent.Attempted).Reverse())
        {
            if (c.Before == c.After) continue;
            try
            {
                var current = values.Read(c.Key, c.Name);
                if (current == c.Before) continue;
                if (current != c.After) throw new IOException("存在外部更改");
                values.Write(c.Key, c.Name, c.Before);
                if (values.Read(c.Key, c.Name) != c.Before) throw new IOException("恢复回读失败");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                conflicts.Add($"{c.Key} [{c.Name}] {e.Message}");
            }
        }
        if (conflicts.Count != 0)
            throw new IOException("部分注册值未恢复，保留备份和外部变化：" + string.Join("；", conflicts));
    }
}
