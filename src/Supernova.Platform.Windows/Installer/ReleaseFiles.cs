using System.Security.Cryptography;
using System.Text.Json;
using Supernova.Platform.Windows.Files;

namespace Supernova.Platform.Windows.Installer;

/// <summary>只认可发布时记录的相对路径和内容，未知内容阻止替换和卸载。</summary>
internal static class ReleaseFiles
{
    internal const string Name = "snv-release.json";

    internal static Dictionary<string,string> Check(string dir)
    {
        PathGuard.CheckChain(dir);
        var manifest = Path.Combine(dir, Name);
        PathGuard.CheckChain(manifest);
        if (!File.Exists(manifest)) throw new IOException("缺少发布清单，请先人工核对旧版目录。");
        Dictionary<string,string> entries;
        try
        {
            entries = JsonSerializer.Deserialize<Dictionary<string,string>>(File.ReadAllText(manifest))
                ?? throw new IOException("空的发布清单");
        }
        catch (JsonException e) { throw new IOException("发布清单损坏", e); }
        if (!entries.ContainsKey("Supernova.UI.exe") || !entries.ContainsKey("snv.exe"))
            throw new IOException("发布清单缺少主程序");
        var seen = 0;
        var stack = new Stack<string>();
        stack.Push(dir);
        while (stack.TryPop(out var current))
        {
            foreach (var f in Directory.EnumerateFileSystemEntries(current))
            {
                PathGuard.CheckChain(f);
                var rel = Path.GetRelativePath(dir, f);
                if (f == manifest) continue;
                if (Path.GetFileName(f).EndsWith(".snvault", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("发现保险库或触发器，已停止");
                if (Directory.Exists(f))
                {
                    if (!entries.Keys.Any(k => k.StartsWith(rel + "\\", StringComparison.Ordinal)))
                        throw new IOException("未知目录：" + rel);
                    stack.Push(f);
                    continue;
                }
                using var stream = File.OpenRead(f);
                if (!entries.TryGetValue(rel, out var expected) ||
                    !string.Equals(expected, Convert.ToHexString(SHA256.HashData(stream)), StringComparison.OrdinalIgnoreCase))
                    throw new IOException("未知或已修改文件：" + rel);
                seen++;
            }
        }
        if (seen != entries.Count) throw new IOException("发布内容与清单不一致");
        return entries;
    }

    internal static void Cleanup(string dir)
    {
        var entries = Check(dir);
        var folders = new HashSet<string>();
        foreach (var pair in entries)
        {
            var file = Path.Combine(dir, pair.Key);
            PathGuard.CheckChain(file);
            using (var stream = File.OpenRead(file))
                if (!string.Equals(pair.Value, Convert.ToHexString(SHA256.HashData(stream)), StringComparison.OrdinalIgnoreCase))
                    throw new IOException("备份已变化，保留待核对");
            File.Delete(file);
            for (var parent = Path.GetDirectoryName(file); parent != null && parent != dir; parent = Path.GetDirectoryName(parent))
                folders.Add(parent);
        }
        foreach (var folder in folders.OrderByDescending(x => x.Length)) Directory.Delete(folder);
        File.Delete(Path.Combine(dir, Name));
        Directory.Delete(dir);
    }
}
