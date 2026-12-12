using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace MofuCore.Tools;

/// <summary>内容根的类型：某个实例自己的目录，或者所有实例共用的游戏目录。</summary>
public enum GameContentRootKind
{
    /// <summary>实例目录（.minecraft/versions/&lt;id&gt; 之类）。</summary>
    Instance,

    /// <summary>共享游戏目录（.minecraft 根目录）。</summary>
    Shared,
}

/// <summary>
/// 一个可扫描的内容根：目录 + 它归属的实例信息。
/// 扫描器只在这个目录内部找文件，不会越界。
/// </summary>
public sealed record GameContentRoot(string Id, string Name, string Directory, GameContentRootKind Kind);

/// <summary>内容库里的一条文件记录（回放 / 资源包 / 光影共用）。</summary>
public sealed record GameContentFile(
    string RootId,
    string RootName,
    GameContentRootKind RootKind,
    string RootDirectory,
    string RelativePath,
    string FullPath,
    long Size,
    DateTime ModifiedAt);

/// <summary>
/// 内容库（回放、资源包、光影）共用的纯逻辑：路径安全、扫描、格式化。
/// 这里不碰界面，也不碰启动器配置，方便直接写单元测试。
/// </summary>
public static class GameContentCommon
{
    /// <summary>文件大小的人类可读写法。</summary>
    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.0} KB",
        _ => $"{bytes / 1024.0 / 1024.0:0.0} MB",
    };

    /// <summary>修改时间的统一写法。</summary>
    public static string FormatTimestamp(DateTime value) =>
        value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    /// <summary>
    /// 把相对路径拼到根目录上，并确认结果没有跑出根目录之外。
    /// 绝对路径、含 <c>..</c> 的越界路径一律拒绝。
    /// </summary>
    public static bool TryResolveInside(string? root, string? relative, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(relative)) return false;

        try
        {
            string rootFull = Path.GetFullPath(root);
            if (Path.IsPathRooted(relative)) return false;

            string combined = Path.GetFullPath(Path.Combine(rootFull, relative));
            string prefix = rootFull.EndsWith(Path.DirectorySeparatorChar)
                ? rootFull
                : rootFull + Path.DirectorySeparatorChar;

            if (!combined.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;

            fullPath = combined;
            return true;
        }
        catch (Exception)
        {
            // 路径非法（非法字符、超长等）：当作越界处理
            return false;
        }
    }

    /// <summary>
    /// 在目标目录里找一个不冲突的文件名：同名时追加 <c>(1)</c>、<c>(2)</c> 之类的序号。
    /// 文件名里带目录分隔符的一律拒绝，避免复制时写到目录外面去。
    /// </summary>
    public static bool TryResolveUniqueFile(string? directory, string? fileName, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(fileName)) return false;
        if (fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        if (fileName.Contains(Path.DirectorySeparatorChar) || fileName.Contains(Path.AltDirectorySeparatorChar)) return false;

        try
        {
            string directoryFull = Path.GetFullPath(directory);
            string candidate = Path.Combine(directoryFull, fileName);
            if (!File.Exists(candidate))
            {
                fullPath = candidate;
                return true;
            }

            string stem = Path.GetFileNameWithoutExtension(fileName);
            string extension = Path.GetExtension(fileName);
            for (int index = 1; index < 1000; index++)
            {
                string next = Path.Combine(directoryFull, $"{stem} ({index}){extension}");
                if (File.Exists(next)) continue;

                fullPath = next;
                return true;
            }

            return false;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// 扫描根目录下某个子文件夹里的普通文件：只接受后缀判定通过的，
    /// 相对路径统一用 <c>/</c> 分隔，方便直接显示。
    /// </summary>
    public static IReadOnlyList<GameContentFile> ScanFolder(
        GameContentRoot? root,
        string folderName,
        Func<string, bool> accept)
    {
        var result = new List<GameContentFile>();
        if (root is null) return result;
        if (string.IsNullOrWhiteSpace(root.Directory)) return result;
        if (accept is null) return result;

        if (!TryResolveInside(root.Directory, folderName, out string folder)) return result;
        if (!Directory.Exists(folder)) return result;

        string[] files;
        try
        {
            files = Directory.GetFiles(folder, "*", SearchOption.TopDirectoryOnly);
        }
        catch (Exception)
        {
            // 目录读不了（权限 / 正在被占用）：跳过这一个根
            return result;
        }

        foreach (string file in files)
        {
            try
            {
                if (!accept(file)) continue;

                var info = new FileInfo(file);
                if (!info.Exists) continue;

                string relative = Path.GetRelativePath(Path.GetFullPath(root.Directory), info.FullName)
                    .Replace('\\', '/');
                result.Add(new GameContentFile(
                    root.Id,
                    root.Name,
                    root.Kind,
                    root.Directory,
                    relative,
                    info.FullName,
                    info.Length,
                    info.LastWriteTime));
            }
            catch (Exception)
            {
                // 单个文件读不到就跳过，不影响其它文件
            }
        }

        result.Sort((left, right) =>
            string.Compare(left.RelativePath, right.RelativePath, StringComparison.OrdinalIgnoreCase));
        return result;
    }
}
