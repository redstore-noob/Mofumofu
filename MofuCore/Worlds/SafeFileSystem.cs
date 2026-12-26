namespace MofuCore.Worlds;

/// <summary>
/// 不跟随符号链接 / 联接点的目录删除与遍历助手：删除只删链接本身，绝不触碰链接目标。
/// </summary>
internal static class SafeFileSystem
{
    /// <summary>递归删除目录；遇到符号链接 / 联接点时只删除链接本身。</summary>
    public static void DeleteDirectoryTree(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        FileAttributes rootAttributes = File.GetAttributes(directory);
        if ((rootAttributes & FileAttributes.ReparsePoint) != 0)
        {
            DeleteLink(directory, rootAttributes);
            return;
        }

        foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
        {
            FileAttributes attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                DeleteLink(entry, attributes);
                continue;
            }

            if ((attributes & FileAttributes.Directory) != 0)
            {
                DeleteDirectoryTree(entry);
            }
            else
            {
                File.Delete(entry);
            }
        }

        Directory.Delete(directory, recursive: false);
    }

    private static void DeleteLink(string path, FileAttributes attributes)
    {
        if ((attributes & FileAttributes.Directory) != 0)
        {
            Directory.Delete(path, recursive: false);
        }
        else
        {
            File.Delete(path);
        }
    }
}
