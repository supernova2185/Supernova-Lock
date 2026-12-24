namespace Supernova.Platform.Windows.Files;

/// <summary>文件系统属性操作：隐藏保险库容器用。</summary>
public static class SnvAttributes
{
    /// <summary>把保险库容器设为隐藏 + 系统 + 不索引：资源管理器默认不可见、Windows 搜索默认不索引。</summary>
    public static void Hide(string containerPath)
    {
        if (!Directory.Exists(containerPath))
        {
            return;
        }

        var attributes = File.GetAttributes(containerPath);
        File.SetAttributes(
            containerPath,
            attributes | FileAttributes.Hidden | FileAttributes.System | FileAttributes.NotContentIndexed);
    }

    /// <summary>容器变空后恢复普通属性，便于用户看到空目录（或让卸载流程删除自身容器）。</summary>
    public static void Unhide(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        var attributes = File.GetAttributes(path);
        File.SetAttributes(
            path,
            attributes & ~(FileAttributes.Hidden | FileAttributes.System | FileAttributes.NotContentIndexed));
    }
}
