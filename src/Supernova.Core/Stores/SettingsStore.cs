using System.Text.Json;
using Supernova.Core.Models;

namespace Supernova.Core.Stores;

/// <summary>界面偏好（与保护策略账本分离，账本只记录保护策略）。</summary>
public sealed class ShellSettings
{
    /// <summary>最近一次使用的保护模式，供右键一键加锁读取。</summary>
    public ProtectMode LastMode { get; set; } = ProtectMode.Hidden;

    /// <summary>最近一次设置的计时锁时长（分钟）。</summary>
    public int LastMinutes { get; set; } = 30;
}

/// <summary>界面偏好读写：软件自有目录下的 JSON，损坏时回退默认值。</summary>
public sealed class SettingsStore
{
    public const string FileName = "settings.json";

    private static readonly JsonSerializerOptions _options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    public SettingsStore(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        DataDirectory = dataDirectory;
        Directory.CreateDirectory(DataDirectory);
    }

    public string DataDirectory { get; }

    public string SettingsPath => Path.Combine(DataDirectory, FileName);

    public async Task<ShellSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (!File.Exists(SettingsPath))
            {
                return new ShellSettings();
            }

            var json = await File.ReadAllTextAsync(SettingsPath, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize<ShellSettings>(json, _options) ?? new ShellSettings();
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return new ShellSettings();
        }
    }

    public async Task SaveAsync(ShellSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var temporary = SettingsPath + ".tmp";
        var json = JsonSerializer.Serialize(settings, _options);
        await File.WriteAllTextAsync(temporary, json, cancellationToken).ConfigureAwait(false);
        File.Move(temporary, SettingsPath, overwrite: true);
    }
}
