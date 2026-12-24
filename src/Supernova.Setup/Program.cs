using System.Diagnostics;
using System.Windows.Forms;
using Supernova.Platform.Windows.Installer;

namespace Supernova.Setup;

/// <summary>安装引导入口：默认显示安装向导，带 --uninstall 时进入卸载流程。</summary>
internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        Application.SetHighDpiMode(HighDpiMode.SystemAware);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        var uninstall = args.Any(a => a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase));
        var quiet = args.Any(a => a.Equals("--yes", StringComparison.OrdinalIgnoreCase));
        var relocated = args.Any(a => a.Equals("--relocated", StringComparison.OrdinalIgnoreCase));

        if (uninstall && quiet)
        {
            // 卸载必须经过可见的后果说明与独立确认。
            Environment.ExitCode = 2;
            return;
        }

        // 从安装目录自卸载时，exe 会锁住自己的目录；先复制到临时目录再执行，结束后由 cmd 清理临时副本
        if (uninstall && !relocated && TryRelocate(args))
        {
            Environment.Exit(0);
            return;
        }

        if (relocated)
        {
            // 给原进程留出退出时间，避免文件仍被占用
            Thread.Sleep(1500);
        }

        if (uninstall)
        {
            Application.Run(new UninstallForm(quiet));
            return;
        }

        var silentInstall = args.Any(a => a.Equals("--install", StringComparison.OrdinalIgnoreCase)) && quiet;
        if (silentInstall)
        {
            var options = new InstallOptions(
                !args.Any(a => a.Equals("--no-startup", StringComparison.OrdinalIgnoreCase)),
                !args.Any(a => a.Equals("--no-shell", StringComparison.OrdinalIgnoreCase)),
                !args.Any(a => a.Equals("--no-trigger", StringComparison.OrdinalIgnoreCase)));
            Application.Run(new InstallForm(options));
            return;
        }

        Application.Run(new SetupForm());
    }

    /// <summary>若当前 exe 位于安装目录，复制到临时目录并重新启动卸载流程。</summary>
    private static bool TryRelocate(string[] args)
    {
        var current = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(current)
            || !InstallService.IsPathInsideInstallDirectory(current, InstallService.InstallDirectory))
        {
            return false;
        }

        try
        {
            var tempDir = Path.Combine(
                Path.GetTempPath(), "SupernovaSetupRelocate", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var copy = Path.Combine(tempDir, "Supernova.Setup.exe");
            File.Copy(current, copy, overwrite: false);

            var argText = string.Join(" ", args.Select(a => $"\"{a}\""));
            var command = $"/c \"\"{copy}\" {argText} --relocated & del /f /q \"{copy}\" & rmdir /q \"{tempDir}\"\"";
            Process.Start(new ProcessStartInfo("cmd.exe", command)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
