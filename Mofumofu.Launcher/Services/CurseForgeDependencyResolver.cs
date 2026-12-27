using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MofuCore.Download.CurseForge;

namespace Mofumofu.Launcher.Services;

/// <summary>CurseForge 必需前置的解析结果：Prerequisites 已按「更深的前置在前」排好序，可直接顺序下载。</summary>
internal sealed class CurseForgeDependencyPlan
{
    public IReadOnlyList<CurseForgeFile> Prerequisites { get; init; } = [];
    public IReadOnlyList<int> UnresolvedModIds { get; init; } = [];
}

/// <summary>
/// 从 CurseForge 文件的 dependencies 数组递归解析必需前置（relationType=3）。
/// 关系里只带 modId，因此按目标游戏版本与加载器查询该项目的文件列表，优先选择最新的正式版；
/// 同项目只处理一次，环依赖或重复声明不会重复下载。失败的项目编号原样返回给界面给出可读错误。
/// </summary>
internal static class CurseForgeDependencyResolver
{
    private const int MaximumDepth = 8;

    public static async Task<CurseForgeDependencyPlan> ResolveRequiredAsync(
        CurseForgeCatalog catalog,
        CurseForgeFile root,
        string? gameVersion,
        string? loader,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(root);

        string? targetVersion = NormalizeVersion(gameVersion);
        string? targetLoader = NormalizeLoader(loader);
        var prerequisites = new List<CurseForgeFile>();
        var unresolved = new List<int>();
        var visited = new HashSet<int> { root.ModId };

        async Task VisitAsync(CurseForgeFile file, int depth)
        {
            if (depth >= MaximumDepth) return;
            foreach (CurseForgeFileRelation? relation in file.Dependencies ?? [])
            {
                if (relation is null || relation.ModId <= 0) continue;
                if (relation.RelationType != (int)CurseForgeRelationType.RequiredDependency) continue;
                if (!visited.Add(relation.ModId)) continue;

                cancellationToken.ThrowIfCancellationRequested();
                IReadOnlyList<CurseForgeFile> fetched;
                try
                {
                    // CurseForge API 规定 modLoaderType 必须和 gameVersion 一起使用；显式指定时列表服务端已过滤，这里再校验一次。
                    fetched = await catalog.GetFilesAsync(
                        relation.ModId,
                        targetVersion,
                        targetVersion is not null ? targetLoader : null,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (CurseForgeApiException e) when (e.StatusCode == 404)
                {
                    unresolved.Add(relation.ModId);
                    continue;
                }

                CurseForgeFile? best = PickBest(fetched, targetVersion, targetLoader);
                if (best is null)
                {
                    unresolved.Add(relation.ModId);
                    continue;
                }

                await VisitAsync(best, depth + 1).ConfigureAwait(false);
                prerequisites.Add(best);
            }
        }

        await VisitAsync(root, 0).ConfigureAwait(false);
        return new CurseForgeDependencyPlan { Prerequisites = prerequisites, UnresolvedModIds = unresolved };
    }

    internal static CurseForgeFile? PickBest(IEnumerable<CurseForgeFile>? files, string? gameVersion, string? loader)
    {
        if (files is null) return null;
        return files
            .Where(file => file is not null && file.Id > 0 && file.ModId > 0 && IsCompatible(file, gameVersion, loader))
            .OrderBy(file => ReleaseRank(file.ReleaseType))
            .ThenByDescending(file => ParseFileDate(file.FileDate))
            .ThenByDescending(file => file.Id)
            .FirstOrDefault();
    }

    internal static bool IsCompatible(CurseForgeFile file, string? gameVersion, string? loader)
    {
        if (!file.IsAvailable) return false;
        List<string> tags = (file.GameVersions ?? []).Where(tag => !string.IsNullOrWhiteSpace(tag)).Select(tag => tag.Trim()).ToList();
        if (gameVersion is not null && !tags.Contains(gameVersion, StringComparer.OrdinalIgnoreCase)) return false;
        if (loader is null) return true;
        return loader switch
        {
            // Quilt 运行时可以加载 Fabric 模组，作为前置时两种标签都算兼容。
            "quilt" => tags.Any(tag => string.Equals(tag, "quilt", StringComparison.OrdinalIgnoreCase) || string.Equals(tag, "fabric", StringComparison.OrdinalIgnoreCase)),
            _ => tags.Any(tag => string.Equals(tag, loader, StringComparison.OrdinalIgnoreCase)),
        };
    }

    private static string? NormalizeVersion(string? gameVersion) =>
        string.IsNullOrWhiteSpace(gameVersion) ? null : gameVersion.Trim();

    private static string? NormalizeLoader(string? loader)
    {
        string value = (loader ?? string.Empty).Trim().ToLowerInvariant();
        if (value.Length == 0 || value is "any" or "vanilla") return null;
        return CurseForgeLoaders.TryFromName(value, out CurseForgeModLoaderType mapped) && mapped != CurseForgeModLoaderType.Any ? value : null;
    }

    private static int ReleaseRank(int releaseType) => releaseType switch
    {
        1 => 0, // release
        2 => 1, // beta
        3 => 2, // alpha
        _ => 3,
    };

    private static DateTimeOffset ParseFileDate(string? raw) =>
        DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset parsed)
            ? parsed
            : DateTimeOffset.MinValue;
}
