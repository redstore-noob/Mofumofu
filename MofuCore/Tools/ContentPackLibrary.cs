using System;
using System.Collections.Generic;
using System.IO;

namespace MofuCore.Tools;

/// <summary>投影文件的种类：资源包或光影。</summary>
public enum ContentPackKind
{
    /// <summary>资源包（resourcepacks）。</summary>
    ResourcePack,

    /// <summary>光影（shaderpacks）。</summary>
    ShaderPack,
}

/// <summary>一个资源包或光影文件。</summary>
public sealed record ContentPackEntry(
    string RootId,
    string RootName,
    bool IsShared,
    ContentPackKind Kind,
    string RootDirectory,
    string RelativePath,
    string FullPath,
    long Size,
    DateTime ModifiedAt);

/// <summary>
/// 投影文件库的纯逻辑：扫描实例目录与共享游戏目录下的
/// <c>resourcepacks/</c>（实例 + 游戏根目录）与 <c>shaderpacks/</c>（实例目录），
/// 按种类 / 实例 / 关键字筛选，并提供复制 / 删除需要的路径解析。
/// </summary>
public static class ContentPackLibrary
{
    /// <summary>资源包文件夹名。</summary>
    public const string ResourcePackFolderName = "resourcepacks";

    /// <summary>光影文件夹名。</summary>
    public const string ShaderPackFolderName = "shaderpacks";

    /// <summary>资源包与光影的文件后缀。</summary>
    public const string PackExtension = ".zip";

    /// <summary>是不是一个可以管理的投影文件（只看后缀，其它一律忽略）。</summary>
    public static bool IsPackFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        return string.Equals(Path.GetExtension(path), PackExtension, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>某个种类对应的文件夹名。</summary>
    public static string FolderName(ContentPackKind kind) =>
        kind == ContentPackKind.ShaderPack ? ShaderPackFolderName : ResourcePackFolderName;

    /// <summary>
    /// 扫描所有根目录下的资源包与光影：
    /// 资源包在实例目录和共享游戏目录下都找，光影只在实例目录下找。
    /// 同一份文件只保留一条。
    /// </summary>
    public static IReadOnlyList<ContentPackEntry> Scan(IEnumerable<GameContentRoot>? roots)
    {
        var result = new List<ContentPackEntry>();
        if (roots is null) return result;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (GameContentRoot root in roots)
        {
            if (root is null) continue;

            foreach (GameContentFile file in GameContentCommon.ScanFolder(root, ResourcePackFolderName, IsPackFile))
            {
                if (!seen.Add(file.FullPath)) continue;
                result.Add(ToEntry(file, ContentPackKind.ResourcePack));
            }

            if (root.Kind == GameContentRootKind.Shared) continue;

            foreach (GameContentFile file in GameContentCommon.ScanFolder(root, ShaderPackFolderName, IsPackFile))
            {
                if (!seen.Add(file.FullPath)) continue;
                result.Add(ToEntry(file, ContentPackKind.ShaderPack));
            }
        }

        return result;
    }

    /// <summary>按种类 / 实例 / 关键字筛选：空值表示不过滤。</summary>
    public static IReadOnlyList<ContentPackEntry> Filter(
        IEnumerable<ContentPackEntry>? entries,
        string? rootId,
        string? keyword,
        ContentPackKind? kind)
    {
        var result = new List<ContentPackEntry>();
        if (entries is null) return result;

        foreach (ContentPackEntry entry in entries)
        {
            if (entry is null) continue;

            if (kind is not null && entry.Kind != kind.Value) continue;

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
    /// 把投影文件复制到目标根目录里对应的文件夹（资源包进 resourcepacks，光影进 shaderpacks）；
    /// 同名会自动改名，目标路径必须落在目标根目录之内。
    /// </summary>
    public static bool TryCopyTo(ContentPackEntry? entry, GameContentRoot? target, out string targetPath, out string error)
    {
        targetPath = string.Empty;
        error = string.Empty;

        if (entry is null)
        {
            error = "没有选中的文件。";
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

        if (!GameContentCommon.TryResolveInside(target.Directory, FolderName(entry.Kind), out string folder))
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

    /// <summary>删除投影文件；文件已经不在时也按成功处理。</summary>
    public static bool TryDelete(ContentPackEntry? entry, out string error)
    {
        error = string.Empty;
        if (entry is null)
        {
            error = "没有选中的文件。";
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

    private static ContentPackEntry ToEntry(GameContentFile file, ContentPackKind kind) => new(
        file.RootId,
        file.RootName,
        file.RootKind == GameContentRootKind.Shared,
        kind,
        file.RootDirectory,
        file.RelativePath,
        file.FullPath,
        file.Size,
        file.ModifiedAt);

    private static bool MatchesKeyword(string relativePath, string keyword)
    {
        string fileName = Path.GetFileName(relativePath);
        return fileName.Contains(keyword, StringComparison.OrdinalIgnoreCase);
    }
}
