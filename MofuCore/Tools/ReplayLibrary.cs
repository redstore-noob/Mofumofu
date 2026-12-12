using System;
using System.Collections.Generic;
using System.IO;

namespace MofuCore.Tools;

/// <summary>一条回放录像（replay）。</summary>
public sealed record ReplayEntry(
    string RootId,
    string RootName,
    bool IsShared,
    string RootDirectory,
    string RelativePath,
    string FullPath,
    long Size,
    DateTime ModifiedAt);

/// <summary>
/// 回放库的纯逻辑：扫描实例目录与共享游戏目录下的 <c>replays/</c> 文件夹，
/// 按实例与关键字筛选，并提供复制 / 删除需要的路径解析。
/// </summary>
public static class ReplayLibrary
{
    /// <summary>Minecraft 录像所在文件夹名。</summary>
    public const string ReplayFolderName = "replays";

    /// <summary>Minecraft 录像文件后缀。</summary>
    public const string ReplayExtension = ".mp4";

    /// <summary>是不是一个可以管理的回放文件（只看后缀，其它一律忽略）。</summary>
    public static bool IsReplayFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        return string.Equals(Path.GetExtension(path), ReplayExtension, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>扫描所有根目录下的回放文件（同一份文件只保留一条）。</summary>
    public static IReadOnlyList<ReplayEntry> Scan(IEnumerable<GameContentRoot>? roots)
    {
        var result = new List<ReplayEntry>();
        if (roots is null) return result;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (GameContentRoot root in roots)
        {
            if (root is null) continue;

            foreach (GameContentFile file in GameContentCommon.ScanFolder(root, ReplayFolderName, IsReplayFile))
            {
                if (!seen.Add(file.FullPath)) continue;

                result.Add(new ReplayEntry(
                    file.RootId,
                    file.RootName,
                    file.RootKind == GameContentRootKind.Shared,
                    file.RootDirectory,
                    file.RelativePath,
                    file.FullPath,
                    file.Size,
                    file.ModifiedAt));
            }
        }

        return result;
    }

    /// <summary>按实例与关键字筛选：实例为空表示全部，关键字为空表示不过滤。</summary>
    public static IReadOnlyList<ReplayEntry> Filter(
        IEnumerable<ReplayEntry>? entries,
        string? rootId,
        string? keyword)
    {
        var result = new List<ReplayEntry>();
        if (entries is null) return result;

        foreach (ReplayEntry entry in entries)
        {
            if (entry is null) continue;

            if (!string.IsNullOrWhiteSpace(rootId) &&
                !string.Equals(entry.RootId, rootId, StringComparison.Ordinal))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(keyword) &&
                !MatchesKeyword(entry.RelativePath, keyword))
            {
                continue;
            }

            result.Add(entry);
        }

        return result;
    }

    /// <summary>
    /// 把回放复制到目标根目录的 <c>replays/</c> 文件夹；同名会自动改名。
    /// 目标路径必须落在目标根目录之内。
    /// </summary>
    public static bool TryCopyTo(ReplayEntry? entry, GameContentRoot? target, out string targetPath, out string error)
    {
        targetPath = string.Empty;
        error = string.Empty;

        if (entry is null)
        {
            error = "没有选中的回放文件。";
            return false;
        }

        if (target is null || string.IsNullOrWhiteSpace(target.Directory))
        {
            error = "没有可用的目标实例。";
            return false;
        }

        if (!File.Exists(entry.FullPath))
        {
            error = "源文件已经不存在。";
            return false;
        }

        if (!GameContentCommon.TryResolveInside(target.Directory, ReplayFolderName, out string folder))
        {
            error = "目标目录无效。";
            return false;
        }

        try
        {
            Directory.CreateDirectory(folder);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }

        string fileName = Path.GetFileName(entry.FullPath);
        if (!GameContentCommon.TryResolveUniqueFile(folder, fileName, out string destination))
        {
            error = "目标目录里没有可用的文件名。";
            return false;
        }

        try
        {
            File.Copy(entry.FullPath, destination, overwrite: false);
            targetPath = destination;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>删除回放文件；文件已经不在时也按成功处理。</summary>
    public static bool TryDelete(ReplayEntry? entry, out string error)
    {
        error = string.Empty;
        if (entry is null)
        {
            error = "没有选中的回放文件。";
            return false;
        }

        try
        {
            if (File.Exists(entry.FullPath)) File.Delete(entry.FullPath);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool MatchesKeyword(string relativePath, string keyword)
    {
        string fileName = Path.GetFileName(relativePath);
        return fileName.Contains(keyword, StringComparison.OrdinalIgnoreCase);
    }
}
