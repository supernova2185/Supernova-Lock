using System.Diagnostics;
using System.Security.Principal;
using Supernova.Platform.Windows.Shell;

namespace Supernova.Platform.Windows.Services;

/// <summary>当前用户、当前会话的到期扫描就绪信号。命令行或独立触发器使用前等待托盘接手。</summary>
public static class ResidentGuard
{
    private static string Name => @"Local\Supernova.Expiry." + WindowsIdentity.GetCurrent().User!.Value;

    /// <summary>主程序已安装到期计时器，句柄随进程关闭。</summary>
    public static EventWaitHandle Ready() => new(true, EventResetMode.ManualReset, Name);

    /// <summary>没有可用的守护程序时，拒绝创建依赖自动处理的新任务。</summary>
    public static void Ensure()
    {
        static bool Running()
        {
            if (!EventWaitHandle.TryOpenExisting(Name, out var ready)) return false;
            using (ready) return ready.WaitOne(0);
        }

        if (Running()) return;
        var ui = UiExecutableResolver.Resolve();
        if (!File.Exists(ui)) throw new IOException("请先运行配套的 Supernova.UI.exe，再创建定时任务。");
        using var child = Process.Start(new ProcessStartInfo(ui, "--startup") { UseShellExecute = false });
        if (!SpinWait.SpinUntil(Running, TimeSpan.FromSeconds(8)))
            throw new IOException("托盘未就绪，已停止本次操作。");
    }
}
