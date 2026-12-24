namespace Supernova.Core.Models;

/// <summary>保护模式（对应《01-开发目标文档》F1–F5）。</summary>
public enum ProtectMode
{
    /// <summary>隐藏：搬入保险库，原位消失。</summary>
    Hidden = 0,

    /// <summary>计时锁：可见但拒绝访问，到点自动解锁。</summary>
    Timer = 1,

    /// <summary>只读：可浏览，不可改删增。</summary>
    ReadOnly = 2,

    /// <summary>隐藏 + 锁定：看不见也进不去。</summary>
    HiddenLocked = 3,

    /// <summary>密码：可见，双击弹密码框。</summary>
    Password = 4,
}

/// <summary>保护目标的类型。</summary>
public enum ItemKind
{
    File = 0,
    Directory = 1,
}

/// <summary>条目的当前状态。</summary>
public enum LockState
{
    /// <summary>已受保护。</summary>
    Locked = 0,

    /// <summary>已解除保护，数据回到原位。</summary>
    Unlocked = 1,

    /// <summary>正在搬运中（中间态，用于崩溃自愈）。</summary>
    Migrating = 2,

    /// <summary>异常：数据位置不可达，需人工或工具介入。</summary>
    Failed = 3,
}

/// <summary>密码来源。</summary>
public enum PasswordSource
{
    /// <summary>不需要密码。</summary>
    None = 0,

    /// <summary>使用软件主密码。</summary>
    Master = 1,

    /// <summary>该条目使用独立密码。</summary>
    Independent = 2,
}

public static class EnumText
{
    public static string ToDisplay(ProtectMode mode) => mode switch
    {
        ProtectMode.Hidden => "隐藏",
        ProtectMode.Timer => "计时锁",
        ProtectMode.ReadOnly => "只读",
        ProtectMode.HiddenLocked => "隐藏+锁定",
        ProtectMode.Password => "密码",
        _ => "未知",
    };

    public static string ToDisplay(LockState state) => state switch
    {
        LockState.Locked => "已保护",
        LockState.Unlocked => "已解除",
        LockState.Migrating => "搬运中",
        LockState.Failed => "异常",
        _ => "未知",
    };
}
