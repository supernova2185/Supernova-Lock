using Supernova.Core.Stores;
using Supernova.Platform.Windows.Services;

namespace Supernova.Platform.Tests;

/// <summary>仅清理专属测试树。恢复不完整时保留现场，不用清理异常替代原断言。</summary>
internal static class AclTestCleanup
{
    internal static void RestoreAndRemove(string root, LedgerStore store)
    {
        try
        {
            var items = store.RequireHealthy().Items;
            var recovery = new RecoveryService(store);
            foreach (var item in items)
            {
                if (item.Pending != null ||
                    !item.OriginalPath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return;
                var result = recovery.RestoreAsync(item.Id, item).GetAwaiter().GetResult();
                if (!result.Success)
                {
                    Console.Error.WriteLine($"测试清理暂停，保留样本 {item.Id}");
                    return;
                }
            }
            if (store.RequireHealthy().Items.Count == 0) Directory.Delete(root, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"保留测试目录，清理未完成：{e.GetType().Name}");
        }
    }
}
