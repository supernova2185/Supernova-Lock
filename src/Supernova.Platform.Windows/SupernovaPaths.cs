namespace Supernova.Platform.Windows;

/// <summary>软件自有目录：账本、日志、临时会话目录。</summary>
public static class SupernovaPaths
{
    private const string CompanyFolder = "Supernova";

    /// <summary>用户数据根目录，便携版与安装版共用同一约定。</summary>
    public static string DataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), CompanyFolder);

    /// <summary>日志目录。</summary>
    public static string LogDirectory => Path.Combine(DataDirectory, "logs");

    /// <summary>临时会话目录：密码模式临时还原后的临时位置。</summary>
    public static string SessionDirectory => Path.Combine(DataDirectory, "session");

    /// <summary>账本路径。</summary>
    public static string LedgerPath => Path.Combine(DataDirectory, "ledger.json");

    public static void EnsureCreated()
    {
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(LogDirectory);
        Directory.CreateDirectory(SessionDirectory);
    }
}
