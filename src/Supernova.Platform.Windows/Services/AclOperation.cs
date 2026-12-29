using System.Text.Json;
using Supernova.Core.Models;
using Supernova.Core.Stores;
using Supernova.Platform.Windows.Files;

namespace Supernova.Platform.Windows.Services;

/// <summary>在调用方持账本锁期间，核对权限操作与落盘记录。</summary>
internal static class AclOperation
{
    internal static void Check(LedgerStore store, Ledger ledger, ProtectedItem expected)
    {
        var disk = store.RequireHealthy();
        if (disk.Revision != ledger.Revision ||
            JsonSerializer.Serialize(disk.Find(expected.Id)) != JsonSerializer.Serialize(expected))
            throw new IOException("权限操作记录已变化，请重新核对");
    }

    internal static void CheckRemoved(LedgerStore store, Ledger ledger, string id)
    {
        var disk = store.RequireHealthy();
        if (disk.Revision != ledger.Revision || disk.Find(id) != null)
            throw new IOException("无法确认恢复结果已提交，保留恢复副本");
    }

    internal static void BeginRestore(ProtectedItem item, string action)
    {
        // 同一次恢复的重试保留原操作编号，避免每次扫描重新轮转备份。
        if (item.State != LockState.Migrating || item.Pending?.StartsWith(action + ":") != true)
            item.Begin(action);
    }

    // 位置只表示路径可见性，不能作为对象身份或允许覆盖的依据。
    internal static string Visibility(ProtectedItem item)
    {
        static bool Visible(string? path) => File.Exists(path) || Directory.Exists(path);
        try
        {
            PathGuard.CheckChain(item.OriginalPath);
            if (item.Mode == ProtectMode.HiddenLocked) PathGuard.CheckLayout(item);
            var original = Visible(item.OriginalPath) ? "原位可见" : "原位不可见";
            if (item.Mode != ProtectMode.HiddenLocked) return original;
            return original + (Visible(item.VaultPath) ? "、库内可见" : "、库内不可见");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return "位置无法确认";
        }
    }

    internal static OperationResult Failure(LedgerStore store, ProtectedItem target, string? operation,
        string stage, Exception error)
    {
        var id = target.Id;
        var message = $"条目 {id} 在{stage}时恢复未完成，仍可能受限。{Visibility(target)}。" +
            $"请核对对象身份、位置和权限后按 ID 重试。{error.Message}";
        if (operation == null) return OperationResult.Fail(message);
        try
        {
            var ledger = store.RequireHealthy();
            var item = ledger.Find(id);
            if (item?.Pending == operation && item.LastError != message)
            {
                item.LastError = message;
                store.Save(ledger);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            message += $" 失败原因未能写入账本：{e.Message}";
        }
        return OperationResult.Fail(message);
    }
}
