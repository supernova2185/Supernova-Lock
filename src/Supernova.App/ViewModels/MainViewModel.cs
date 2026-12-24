using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using Supernova.Core.Models;
using Supernova.Core.Security;
using Supernova.Core.Stores;
using Supernova.Platform.Windows;
using Supernova.Platform.Windows.Files;
using Supernova.Platform.Windows.Services;
using Supernova.Platform.Windows.Shell;

namespace Supernova.App.ViewModels;

/// <summary>主窗口视图模型：清单展示 + 四种已实现保护方式 + 启动自愈 + 开机自愈开关。</summary>
public sealed class MainViewModel : INotifyPropertyChanged
{
    private readonly LedgerStore _store;

    private readonly VaultService _vaultService;

    private readonly AclLockService _aclService;

    private readonly PasswordModeService _passwordService;

    private readonly SettingsStore _settingsStore;

    private readonly ShellSettings _settings;

    private string _status = "就绪";

    private bool _isBusy;

    private int _itemCount;

    private ProtectMode _mode = ProtectMode.Hidden;

    private int _minutes = 30;

    private bool _autoStartup;

    private bool _masterEnabled;

    public MainViewModel()
    {
        SupernovaPaths.EnsureCreated();
        _store = new LedgerStore(SupernovaPaths.DataDirectory);
        _vaultService = new VaultService(_store);
        _aclService = new AclLockService(_store);
        _passwordService = new PasswordModeService(_store);
        _settingsStore = new SettingsStore(SupernovaPaths.DataDirectory);
        _settings = _settingsStore.LoadAsync().GetAwaiter().GetResult();
        _mode = _settings.LastMode;
        _minutes = _settings.LastMinutes;
        _autoStartup = StartupService.IsEnabled();
        Refresh();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<ItemRow> Items { get; } = new();

    public string LedgerPath => _store.LedgerPath;

    public string DataDirectory => SupernovaPaths.DataDirectory;

    public int ItemCount
    {
        get => _itemCount;
        private set => SetField(ref _itemCount, value);
    }

    public string Status
    {
        get => _status;
        private set => SetField(ref _status, value);
    }

    /// <summary>是否正在执行保护 / 还原。</summary>
    public bool IsBusy
    {
        get => _isBusy;
        private set => SetField(ref _isBusy, value);
    }

    /// <summary>拖放区选择的保护模式；同时作为右键一键加锁的「上次模式」。</summary>
    public ProtectMode Mode
    {
        get => _mode;
        set
        {
            if (SetField(ref _mode, value))
            {
                PersistShellSettings();
            }
        }
    }

    /// <summary>计时锁时长（分钟）。</summary>
    public int Minutes
    {
        get => _minutes;
        set
        {
            if (SetField(ref _minutes, value))
            {
                PersistShellSettings();
            }
        }
    }

    public bool IsTimerMode => Mode == ProtectMode.Timer;

    public bool IsPasswordMode => Mode == ProtectMode.Password;

    /// <summary>是否已配置主密码（供密码来源选择界面判断）。</summary>
    public bool MasterEnabled
    {
        get => _masterEnabled;
        private set => SetField(ref _masterEnabled, value);
    }

    /// <summary>开机自启（HKCU Run，免管理员）。</summary>
    public bool AutoStartup
    {
        get => _autoStartup;
        set
        {
            if (SetField(ref _autoStartup, value))
            {
                ApplyAutoStartup(value);
            }
        }
    }

    /// <summary>资源管理器右键菜单（HKCU，免管理员）。</summary>
    public bool ContextMenuEnabled
    {
        get => ContextMenuRegistration.IsEnabled();
        set
        {
            var ok = value
                ? ContextMenuRegistration.Enable()
                : ContextMenuRegistration.Disable();
            if (ok && value)
            {
                ContextMenuRegistration.UpdateLastMode(Mode, Minutes);
            }

            if (!ok)
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ContextMenuEnabled)));
            }
        }
    }

    public void Refresh()
    {
        _vaultService.Refresh();
        Items.Clear();
        foreach (var item in _vaultService.Items.OrderBy(i => i.CreatedAt))
        {
            Items.Add(ItemRow.From(item));
        }

        ItemCount = Items.Count;
        MasterEnabled = MasterPasswordService.IsEnabled(_vaultService.Ledger);
        Status = "账本加载正常";
    }

    /// <summary>启动自愈：修复中间态 + 解锁已到点的计时锁。</summary>
    public async Task<IReadOnlyList<string>> HealAsync()
    {
        IsBusy = true;
        try
        {
            var messages = new List<string>(await _vaultService.HealAsync().ConfigureAwait(true));
            messages.AddRange(await _passwordService.HealAsync().ConfigureAwait(true));
            messages.AddRange(await _passwordService.RelockExpiredAsync().ConfigureAwait(true));
            messages.AddRange(await _aclService.UnlockExpiredAsync().ConfigureAwait(true));
            Refresh();
            var failed = messages.Count(m => m.StartsWith("❌"));
            Status = messages.Count == 0
                ? "自愈完成：无需修复"
                : failed == 0 ? "自愈完成：状态已修正" : $"自愈完成：{failed} 项需人工处理";
            return messages;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>按所选模式保护拖入的对象；密码模式由界面预先收集密码来源与密码。</summary>
    public async Task<OperationResult> ProtectAsync(
        string path,
        PasswordSource passwordSource = PasswordSource.None,
        string? password = null)
    {
        IsBusy = true;
        try
        {
            OperationResult result;
            switch (Mode)
            {
                case ProtectMode.Password:
                    result = await _passwordService
                        .ProtectAsync(path, passwordSource, password)
                        .ConfigureAwait(true);
                    break;

                case ProtectMode.Timer:
                    result = await _aclService
                        .LockAsync(path, ProtectMode.Timer, DateTimeOffset.Now.AddMinutes(Minutes))
                        .ConfigureAwait(true);
                    break;

                case ProtectMode.ReadOnly:
                    result = await _aclService.LockAsync(path, ProtectMode.ReadOnly).ConfigureAwait(true);
                    break;

                case ProtectMode.HiddenLocked:
                    result = await _vaultService.HideAsync(path, lockAlso: true).ConfigureAwait(true);
                    break;

                default:
                    var progress = new Progress<MoveProgress>(p =>
                    {
                        Status = p.TotalBytes > 0
                            ? $"搬运中：{p.BytesCopied / 1024 / 1024} / {p.TotalBytes / 1024 / 1024} MB"
                            : "搬运中…";
                    });
                    result = await _vaultService.HideAsync(path, lockAlso: false, progress: progress).ConfigureAwait(true);
                    break;
            }

            Refresh();
            Status = result.Message;
            return result;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>解除保护：计时锁 / 只读走 ACL，隐藏类搬回原位。</summary>
    public async Task<OperationResult> RestoreAsync(string id)
    {
        IsBusy = true;
        try
        {
            var mode = _vaultService.Items.FirstOrDefault(i => i.Id == id)?.Mode;
            OperationResult result;
            if (mode == ProtectMode.Password)
            {
                // 先把可能存在的临时会话收回保险库，再彻底还原（主界面「解锁」= 完整解除保护）
                result = await _passwordService.RelockAsync(id).ConfigureAwait(true);
                if (result.Success)
                {
                    _vaultService.Refresh();
                    result = await _vaultService.RestoreAsync(id).ConfigureAwait(true);
                }
            }
            else
            {
                result = mode is ProtectMode.Timer or ProtectMode.ReadOnly
                    ? await _aclService.UnlockAsync(id).ConfigureAwait(true)
                    : await _vaultService.RestoreAsync(id).ConfigureAwait(true);
            }

            Refresh();
            Status = result.Message;
            return result;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>修改计时锁到期时间。</summary>
    public async Task<OperationResult> ExtendAsync(string id, DateTimeOffset unlockAt)
    {
        IsBusy = true;
        try
        {
            var result = await _aclService.ExtendAsync(id, unlockAt).ConfigureAwait(true);
            Refresh();
            Status = result.Message;
            return result;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>定时心跳：解锁已到点的计时锁，并收回已到期的密码会话。</summary>
    public async Task<IReadOnlyList<string>> UnlockExpiredAsync()
    {
        var messages = new List<string>(await _aclService.UnlockExpiredAsync().ConfigureAwait(true));
        messages.AddRange(await _passwordService.RelockExpiredAsync().ConfigureAwait(true));
        if (messages.Count > 0)
        {
            Refresh();
        }

        return messages;
    }

    private async void PersistShellSettings()
    {
        try
        {
            _settings.LastMode = Mode;
            _settings.LastMinutes = Minutes;
            await _settingsStore.SaveAsync(_settings).ConfigureAwait(true);
            ContextMenuRegistration.UpdateLastMode(Mode, Minutes);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 偏好保存失败不影响保护功能，下次切换会重试
        }
    }

    private void ApplyAutoStartup(bool enabled)
    {
        var result = enabled ? StartupService.Enable() : StartupService.Disable();
        Status = result.Success ? result.Message : $"开机自启设置失败：{result.Message}";
        if (!result.Success)
        {
            _autoStartup = !enabled;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AutoStartup)));
        }
    }

    private bool SetField<T>(ref T field, T value)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        return true;
    }
}

/// <summary>列表展示用行模型（不直接绑定账本模型，便于做显示层换算）。</summary>
public sealed class ItemRow
{
    public string Id { get; init; } = string.Empty;

    public string ShortId { get; init; } = string.Empty;

    public string ModeText { get; init; } = string.Empty;

    public string State { get; init; } = string.Empty;

    public string OriginalPath { get; init; } = string.Empty;

    public string Kind { get; init; } = string.Empty;

    public string Note { get; init; } = string.Empty;

    public string UnlockAt { get; init; } = string.Empty;

    public bool CanRestore { get; init; }

    public static ItemRow From(ProtectedItem item) => new()
    {
        Id = item.Id,
        ShortId = item.Id.Length > 8 ? item.Id[..8] : item.Id,
        ModeText = EnumText.ToDisplay(item.Mode),
        State = EnumText.ToDisplay(item.State),
        OriginalPath = item.OriginalPath,
        Kind = item.Kind == ItemKind.Directory ? "文件夹" : "文件",
        Note = item.Note ?? item.LastError ?? string.Empty,
        UnlockAt = string.IsNullOrEmpty(item.UnlockAt) ? "-" : item.UnlockAt![..16].Replace("T", " "),
        CanRestore = item.Mode is ProtectMode.Hidden or ProtectMode.Timer
                     or ProtectMode.ReadOnly or ProtectMode.HiddenLocked or ProtectMode.Password,
    };
}
