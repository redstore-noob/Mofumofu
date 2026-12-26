using System;
using System.Collections.Generic;
using System.IO;
using MofuCore.Worlds;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Services.Worlds;

/// <summary>删除存档的结果状态。</summary>
public enum WorldDeleteStatus
{
    /// <summary>已删除。</summary>
    Deleted,

    /// <summary>调用方没有明确确认（只打开确认弹窗不构成确认）。</summary>
    NotConfirmed,

    /// <summary>文件夹名不是单个安全的路径段（含分隔符、..、盘符、非法字符等）。</summary>
    InvalidFolderName,

    /// <summary>解析出的目录不在 saves 根目录的直接子级，或本身是符号链接 / 联接点。</summary>
    OutsideSavesDirectory,

    /// <summary>存档目录不存在（可能已被其它程序删除）。</summary>
    NotFound,

    /// <summary>存档正被游戏或其它进程通过 session.lock 占用。</summary>
    Locked,

    /// <summary>文件系统拒绝删除（权限不足、文件被占用等）。</summary>
    Failed,
}

/// <summary>删除存档的结果；<see cref="Error"/> 携带底层异常信息或出错目录，便于弹窗 / 日志展示。</summary>
public sealed record WorldDeleteResult(WorldDeleteStatus Status, string? Error = null)
{
    public bool Success => Status == WorldDeleteStatus.Deleted;
}

/// <summary>
/// 安全删除一个存档目录（对齐 HMCL 的世界管理删除语义，但更保守）：
/// <list type="bullet">
/// <item>只接受 saves 根目录 + 单个文件夹名，文件夹名里出现任何路径分隔符、<c>..</c>、<c>.</c>、盘符、非法字符或首尾空白都会被拒绝，
/// 规范化后的目录必须恰好是 saves 根目录的直接子级，杜绝 <c>../</c> 或绝对路径逃逸；</item>
/// <item>拒绝删除符号链接 / 联接点本身，避免通过预置链接把删除带到 saves 之外；</item>
/// <item>必须先由调用方明确确认（<c>confirmed: true</c>），UI 只在用户点下确认弹窗里的删除按钮后才这样调用；</item>
/// <item>存档被任何进程（含本进程）通过 <c>session.lock</c> 占用时拒绝删除。</item>
/// </list>
/// </summary>
public static class WorldDeletion
{
    /// <summary>
    /// 删除 <paramref name="savesRoot"/> 下的 <paramref name="folderName"/> 存档目录。
    /// 不会抛异常：所有失败都映射为 <see cref="WorldDeleteResult.Status"/>，便于 UI 直接展示。
    /// </summary>
    public static WorldDeleteResult Delete(string? savesRoot, string? folderName, bool confirmed)
    {
        if (!confirmed)
        {
            return new WorldDeleteResult(WorldDeleteStatus.NotConfirmed,
                L.T("World.Delete.NotConfirmed", "尚未确认，未删除任何文件。"));
        }

        if (!TryResolveWorldDirectory(savesRoot, folderName, out string directory, out WorldDeleteStatus error))
        {
            return new WorldDeleteResult(error, folderName ?? string.Empty);
        }

        if (WorldLock.IsLocked(directory))
        {
            return new WorldDeleteResult(WorldDeleteStatus.Locked, directory);
        }

        try
        {
            // 复查一次重解析点：防止校验与删除之间目录被替换为链接。
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            {
                return new WorldDeleteResult(WorldDeleteStatus.OutsideSavesDirectory, directory);
            }

            // 先摘除存档内部的重解析点（联接点 / 符号链接）本身，不跟随到目标，再删其余内容。
            // 直接 Directory.Delete(recursive: true) 遇到内部联接点会先把其余文件删光再抛 UnauthorizedAccessException，
            // 结果是返回 Failed、却已经把存档删空。先摘除链接本身可让删除完整成功，同时目标目录保持不动。
            RemoveNestedReparsePoints(directory);
            Directory.Delete(directory, recursive: true);
            return new WorldDeleteResult(WorldDeleteStatus.Deleted, directory);
        }
        catch (DirectoryNotFoundException)
        {
            return new WorldDeleteResult(WorldDeleteStatus.NotFound, directory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new WorldDeleteResult(WorldDeleteStatus.Failed, e.Message);
        }
    }

    /// <summary>
    /// 把 saves 根目录 + 文件夹名解析成绝对路径，并校验它确实是根目录的直接子级。
    /// 供删除与测试共用；失败时返回 false 并给出具体状态。
    /// </summary>
    public static bool TryResolveWorldDirectory(
        string? savesRoot,
        string? folderName,
        out string directory,
        out WorldDeleteStatus error)
    {
        directory = string.Empty;
        error = WorldDeleteStatus.InvalidFolderName;

        if (string.IsNullOrWhiteSpace(savesRoot) || !IsSafeSingleSegment(folderName))
        {
            return false;
        }

        string root;
        try
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(savesRoot));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (root.Length == 0 || !Directory.Exists(root))
        {
            error = WorldDeleteStatus.NotFound;
            return false;
        }

        string candidate;
        try
        {
            candidate = Path.GetFullPath(Path.Combine(root, folderName!));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        candidate = Path.TrimEndingDirectorySeparator(candidate);
        string? parent = Path.GetDirectoryName(candidate);
        string? leaf = Path.GetFileName(candidate);
        StringComparison comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        // 双重校验：父目录必须就是 saves 根目录，叶子名必须与传入的文件夹名完全一致。
        if (string.IsNullOrEmpty(parent)
            || !string.Equals(Path.TrimEndingDirectorySeparator(parent), root, comparison)
            || !string.Equals(leaf, folderName, StringComparison.Ordinal))
        {
            error = WorldDeleteStatus.OutsideSavesDirectory;
            return false;
        }

        if (!Directory.Exists(candidate))
        {
            error = WorldDeleteStatus.NotFound;
            return false;
        }

        // 指向目录外部的符号链接 / 联接点：拒绝删除，避免删除动作被重定向。
        try
        {
            if ((File.GetAttributes(candidate) & FileAttributes.ReparsePoint) != 0)
            {
                error = WorldDeleteStatus.OutsideSavesDirectory;
                return false;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            error = WorldDeleteStatus.Failed;
            return false;
        }

        directory = candidate;
        error = WorldDeleteStatus.Deleted;
        return true;
    }

    /// <summary>
    /// 不跟随重解析点地遍历存档目录：遇到联接点 / 符号链接只删除链接本身（目录链接用非递归删除），
    /// 绝不进入链接目标，避免删除动作被重定向到存档之外。
    /// </summary>
    private static void RemoveNestedReparsePoints(string directory)
    {
        Stack<string> pending = new();
        pending.Push(directory);
        while (pending.Count > 0)
        {
            string current = pending.Pop();
            foreach (string entry in Directory.EnumerateFileSystemEntries(current, "*", SearchOption.TopDirectoryOnly))
            {
                FileAttributes attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    try
                    {
                        if ((attributes & FileAttributes.Directory) != 0)
                        {
                            Directory.Delete(entry, recursive: false);
                        }
                        else
                        {
                            File.Delete(entry);
                        }
                    }
                    catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
                    {
                        // 并发情形下链接已被其它程序移除：视为已摘除。
                    }

                    continue;
                }

                if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
            }
        }
    }

    /// <summary>文件夹名必须是单个普通路径段：非空、无首尾空白、不含分隔符 / 冒号 / 空字符 / 非法字符，且不是 . 或 ..。</summary>
    public static bool IsSafeSingleSegment(string? folderName)
    {
        if (string.IsNullOrWhiteSpace(folderName)) return false;
        if (!string.Equals(folderName, folderName.Trim(), StringComparison.Ordinal)) return false;
        if (folderName is "." or "..") return false;
        // Windows 会静默去掉结尾的点与空格："SafeWorld." 实际指向 SafeWorld，必须拒绝这种别名。
        if (folderName[^1] is '.' or ' ') return false;
        if (folderName.IndexOfAny(['/', '\\', ':', '\0']) >= 0) return false;
        if (folderName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        if (Path.IsPathRooted(folderName)) return false;
        // Windows 上 "C:foo" 这类带盘符的相对路径也算 rooted 的变体，冒号已拦截；这里再兜底一次路径段比较。
        return string.Equals(folderName, Path.GetFileName(folderName), StringComparison.Ordinal);
    }
}
