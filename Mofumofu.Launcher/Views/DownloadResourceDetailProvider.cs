using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MofuCore.Download.Modrinth;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

/// <summary>
/// 星图构建参数。星图描述的是「项目本身」：汇总全部版本声明的依赖，不再跟随详情页选中的版本、游戏版本或加载器，
/// 因此这里不携带任何版本选择信息。
/// </summary>
internal sealed record ResourceGraphRequest;

/// <summary>
/// 详情页数据来源接缝。默认实现走 MofuCore 的 Modrinth 详情 / 星图 API；
/// 无头测试可注入假实现，不访问网络。
/// </summary>
internal interface IResourceDetailProvider
{
    Task<ResourceInfoSnapshot> LoadInfoAsync(ResourceDetailRequest request, CancellationToken cancellationToken);
    Task<StarMapGraph> LoadGraphAsync(ResourceDetailRequest request, ResourceGraphRequest graphRequest, CancellationToken cancellationToken);
}

/// <summary>Modrinth 资源详情默认实现（MofuCore.Download.Modrinth：ModrinthResourceDetails / ModrinthDependencyIndex）。</summary>
internal sealed class ModrinthResourceDetailProvider : IResourceDetailProvider
{
    /// <summary>项目级星图最多画出的依赖节点数；超过时只展示优先级更高的一部分并在底部提示。</summary>
    private const int ProjectGraphMaxNodes = 80;

    private static readonly Lazy<ModrinthDependencyIndex> ReverseIndex = new(() =>
    {
        try
        {
            string directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Mofumofu.Launcher",
                "cache");
            Directory.CreateDirectory(directory);
            return new ModrinthDependencyIndex(Path.Combine(directory, "modrinth-reverse-index.json"));
        }
        catch (Exception)
        {
            return ModrinthDependencyIndex.Shared;
        }
    });

    public async Task<ResourceInfoSnapshot> LoadInfoAsync(ResourceDetailRequest request, CancellationToken cancellationToken)
    {
        string identifier = (request.ProjectId ?? string.Empty).Trim();
        if (identifier.Length == 0)
            throw new InvalidOperationException(L.T("Download.Detail.MissingProjectId", "缺少项目标识，无法加载详情"));

        ModrinthProjectPage page = await ModrinthResourceDetails.GetProjectPageAsync(
            identifier, selectedVersionId: null, gameVersion: null, loader: null, preferRelease: false, cancellationToken);
        if (page.Project is null)
        {
            return ResourceDetailFallback.Build(request, L.T("Download.Detail.NotFound", "未找到该项目的详情数据"));
        }

        return ToSnapshot(request, page);
    }

    /// <summary>
    /// 项目级依赖星图：读取项目的全部版本，把每个版本直接声明的依赖按项目去重汇总，而不是只分析当前选中的那一个版本。
    /// 跨版本传递依赖没有确定含义，因此只汇总直接声明；同时并入本地反向依赖索引里记录的「被依赖」项目。
    /// </summary>
    public async Task<StarMapGraph> LoadGraphAsync(ResourceDetailRequest request, ResourceGraphRequest graphRequest, CancellationToken cancellationToken)
    {
        string identifier = (request.ProjectId ?? string.Empty).Trim();
        if (identifier.Length == 0)
            throw new InvalidOperationException(L.T("Download.Detail.MissingProjectId", "缺少项目标识，无法加载详情"));

        ModrinthProjectDetails? project = await ModrinthResourceDetails.GetProjectAsync(identifier, cancellationToken).ConfigureAwait(false);
        if (project is null)
            throw new InvalidOperationException(L.T("Download.Detail.NotFound", "未找到该项目的详情数据"));

        string rootId = string.IsNullOrWhiteSpace(project.ProjectId) ? identifier : project.ProjectId.Trim();
        IReadOnlyList<ModrinthVersion> versions = await ModrinthResourceDetails.GetVersionsAsync(rootId, null, null, cancellationToken).ConfigureAwait(false);
        IReadOnlyDictionary<string, string> versionProjects = await ResolveVersionProjectsAsync(versions, cancellationToken).ConfigureAwait(false);
        List<string> declaredIds = CollectDeclaredDependencyIds(rootId, versions, versionProjects);
        IReadOnlyDictionary<string, ModrinthProjectDetails> dependencyProjects = await LoadDependencyProjectsAsync(declaredIds, cancellationToken).ConfigureAwait(false);

        List<ModrinthReverseDependency> dependents = [];
        try
        {
            string slug = (project.Slug ?? string.Empty).Trim();
            IEnumerable<ModrinthReverseDependency> indexed = ReverseIndex.Value.GetDependents(rootId);
            if (slug.Length > 0 && !string.Equals(slug, rootId, StringComparison.OrdinalIgnoreCase))
                indexed = indexed.Concat(ReverseIndex.Value.GetDependents(slug));
            dependents = indexed.ToList();
        }
        catch (Exception)
        {
            // 本地反向依赖索引只是补充信息，读取失败不影响项目自身声明的依赖图。
        }

        // 保持反向依赖索引的生命力：查看某个项目的星图时，把它全部版本里 declared 的依赖关系记进索引，
        // 之后查看这些依赖项目的星图时，它们就能出现在「被依赖」泳道里（与旧版逐版本构建器的行为保持一致）。
        try
        {
            List<ModrinthReverseDependency> edges = BuildReverseEdges(rootId, project, versions, dependencyProjects, versionProjects);
            if (edges.Count > 0)
            {
                ReverseIndex.Value.RecordRange(edges);
                if (ReverseIndex.Value.FilePath is not null) ReverseIndex.Value.Save();
            }
        }
        catch (Exception)
        {
            // 反向依赖索引写入/持久化失败不影响本次星图结果。
        }

        return BuildProjectGraph(request, project, versions, dependencyProjects, versionProjects, dependents);
    }

    /// <summary>
    /// 由项目全部版本的直接依赖声明生成待写入反向依赖索引的边：只记录必需 / 可选 / 内嵌，不记录不兼容；
    /// 自依赖与无法解析到项目的依赖会被忽略，同一版本里同一目标同一种关系只记一次。
    /// </summary>
    internal static List<ModrinthReverseDependency> BuildReverseEdges(
        string rootId,
        ModrinthProjectDetails project,
        IReadOnlyList<ModrinthVersion> versions,
        IReadOnlyDictionary<string, ModrinthProjectDetails> dependencyProjects,
        IReadOnlyDictionary<string, string> versionProjects)
    {
        var edges = new List<ModrinthReverseDependency>();
        string sourceId = string.IsNullOrWhiteSpace(rootId) ? (project.ProjectId ?? string.Empty).Trim() : rootId.Trim();
        if (sourceId.Length == 0) return edges;

        string sourceTitle = string.IsNullOrWhiteSpace(project.Title) ? sourceId : project.Title.Trim();
        foreach (ModrinthVersion version in versions ?? [])
        {
            var seenInVersion = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ModrinthDependency dependency in version.Dependencies ?? [])
            {
                string targetId = ResolveDependencyProjectId(dependency, versionProjects);
                if (targetId.Length == 0 || string.Equals(targetId, sourceId, StringComparison.OrdinalIgnoreCase)) continue;
                ModrinthDependencyKind kind = ModrinthDependencyKinds.MapDependencyType(dependency.DependencyType);
                if (kind is not (ModrinthDependencyKind.Required or ModrinthDependencyKind.Optional or ModrinthDependencyKind.Embedded)) continue;
                string dependencyType = ModrinthDependencyKinds.ToModrinthType(kind);
                if (!seenInVersion.Add(targetId + "|" + dependencyType)) continue;
                ModrinthProjectDetails? target = LookupProject(dependencyProjects, targetId);
                edges.Add(new ModrinthReverseDependency
                {
                    TargetProjectId = targetId,
                    TargetTitle = string.IsNullOrWhiteSpace(target?.Title) ? targetId : target!.Title.Trim(),
                    SourceProjectId = sourceId,
                    SourceSlug = (project.Slug ?? string.Empty).Trim(),
                    SourceTitle = sourceTitle,
                    SourceDescription = project.Description ?? string.Empty,
                    SourceIconUrl = project.IconUrl ?? string.Empty,
                    SourceProjectType = project.ProjectType ?? string.Empty,
                    SourceVersionId = (version.Id ?? string.Empty).Trim(),
                    SourceVersionName = version.DisplayName,
                    SourceVersionNumber = (version.VersionNumber ?? string.Empty).Trim(),
                    DependencyType = dependencyType,
                    RecordedAtUtc = DateTimeOffset.UtcNow,
                });
            }
        }
        return edges;
    }

    /// <summary>极少数依赖只写了 version_id 没写 project_id：按固定版本反查它属于哪个项目（带缓存）。</summary>
    private static async Task<IReadOnlyDictionary<string, string>> ResolveVersionProjectsAsync(
        IReadOnlyList<ModrinthVersion> versions,
        CancellationToken cancellationToken)
    {
        var resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (ModrinthVersion version in versions)
        {
            foreach (ModrinthDependency dependency in version.Dependencies ?? [])
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!string.IsNullOrWhiteSpace(dependency.ProjectId)) continue;
                string versionId = (dependency.VersionId ?? string.Empty).Trim();
                if (versionId.Length == 0 || resolved.ContainsKey(versionId)) continue;
                ModrinthVersion? pinned = await ModrinthResourceDetails.GetVersionAsync(versionId, cancellationToken).ConfigureAwait(false);
                resolved[versionId] = (pinned?.ProjectId ?? string.Empty).Trim();
            }
        }
        return resolved;
    }

    private static string ResolveDependencyProjectId(ModrinthDependency dependency, IReadOnlyDictionary<string, string> versionProjects)
    {
        string projectId = (dependency.ProjectId ?? string.Empty).Trim();
        if (projectId.Length > 0) return projectId;
        string versionId = (dependency.VersionId ?? string.Empty).Trim();
        return versionId.Length > 0 && versionProjects.TryGetValue(versionId, out string? resolved) ? resolved : string.Empty;
    }

    private static List<string> CollectDeclaredDependencyIds(
        string rootId,
        IReadOnlyList<ModrinthVersion> versions,
        IReadOnlyDictionary<string, string> versionProjects)
    {
        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ModrinthVersion version in versions)
        {
            foreach (ModrinthDependency dependency in version.Dependencies ?? [])
            {
                string projectId = ResolveDependencyProjectId(dependency, versionProjects);
                if (projectId.Length == 0 || string.Equals(projectId, rootId, StringComparison.OrdinalIgnoreCase)) continue;
                if (seen.Add(projectId)) ids.Add(projectId);
            }
        }
        return ids;
    }

    private static async Task<IReadOnlyDictionary<string, ModrinthProjectDetails>> LoadDependencyProjectsAsync(
        IReadOnlyCollection<string> ids,
        CancellationToken cancellationToken)
    {
        if (ids.Count == 0) return new Dictionary<string, ModrinthProjectDetails>(StringComparer.OrdinalIgnoreCase);
        try
        {
            return await ModrinthResourceDetails.GetProjectsAsync(ids, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // 依赖项目展示信息拿不到时仍然可以按项目 id 画出节点，不因批量补全失败而让整张星图报错。
            return new Dictionary<string, ModrinthProjectDetails>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private sealed class DependencyStat
    {
        public DependencyStat(string projectId) => ProjectId = projectId;

        public string ProjectId { get; }
        public int VersionCount { get; set; }
        public ModrinthDependencyKind? BestKind { get; set; }
    }

    private sealed class DependentStat
    {
        private readonly HashSet<string> _versions = new(StringComparer.OrdinalIgnoreCase);
        private int _entries;

        public DependentStat(string projectId, ModrinthReverseDependency source)
        {
            ProjectId = projectId;
            Source = source;
        }

        public string ProjectId { get; }
        public ModrinthReverseDependency Source { get; set; }
        public int VersionCount => _versions.Count > 0 ? _versions.Count : _entries;

        public void Add(ModrinthReverseDependency entry)
        {
            _entries++;
            string versionId = (entry.SourceVersionId ?? string.Empty).Trim();
            if (versionId.Length > 0) _versions.Add(versionId);
        }
    }

    /// <summary>
    /// 把「全部版本里声明过的依赖」汇总成一张项目级星图。
    /// 同一个依赖项目在不同版本里可能分别被声明为必需 / 可选 / 不兼容 / 内嵌：节点只出现一次，
    /// 泳道取最强的那个关系（必需 &gt; 不兼容 &gt; 可选 &gt; 内嵌），「版本数」统计有多少个版本声明了它。
    /// </summary>
    internal static StarMapGraph BuildProjectGraph(
        ResourceDetailRequest request,
        ModrinthProjectDetails project,
        IReadOnlyList<ModrinthVersion> versions,
        IReadOnlyDictionary<string, ModrinthProjectDetails> dependencyProjects,
        IReadOnlyDictionary<string, string> versionProjects,
        IReadOnlyList<ModrinthReverseDependency> dependents)
    {
        string rootId = string.IsNullOrWhiteSpace(project.ProjectId) ? (request.ProjectId ?? string.Empty).Trim() : project.ProjectId.Trim();
        string rootKey = rootId.Length > 0 ? rootId : "root";

        var stats = new Dictionary<string, DependencyStat>(StringComparer.OrdinalIgnoreCase);
        foreach (ModrinthVersion version in versions)
        {
            var seenInVersion = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ModrinthDependency dependency in version.Dependencies ?? [])
            {
                string projectId = ResolveDependencyProjectId(dependency, versionProjects);
                if (projectId.Length == 0 || string.Equals(projectId, rootId, StringComparison.OrdinalIgnoreCase)) continue;
                ModrinthDependencyKind kind = ModrinthDependencyKinds.MapDependencyType(dependency.DependencyType);
                if (!stats.TryGetValue(projectId, out DependencyStat? stat))
                {
                    stat = new DependencyStat(projectId);
                    stats[projectId] = stat;
                }
                if (stat.BestKind is null || RelationRank(kind) < RelationRank(stat.BestKind.Value)) stat.BestKind = kind;
                if (seenInVersion.Add(projectId)) stat.VersionCount++;
            }
        }

        var dependentStats = new Dictionary<string, DependentStat>(StringComparer.OrdinalIgnoreCase);
        foreach (ModrinthReverseDependency entry in dependents ?? [])
        {
            string sourceId = (entry.SourceProjectId ?? string.Empty).Trim();
            if (sourceId.Length == 0 || string.Equals(sourceId, rootId, StringComparison.OrdinalIgnoreCase) || stats.ContainsKey(sourceId)) continue;
            if (!dependentStats.TryGetValue(sourceId, out DependentStat? stat))
            {
                stat = new DependentStat(sourceId, entry);
                dependentStats[sourceId] = stat;
            }
            else if (string.IsNullOrWhiteSpace(stat.Source.SourceTitle) && !string.IsNullOrWhiteSpace(entry.SourceTitle))
            {
                stat.Source = entry;
            }
            stat.Add(entry);
        }

        string TitleOf(ModrinthProjectDetails? details, string fallback) =>
            string.IsNullOrWhiteSpace(details?.Title) ? fallback : details!.Title.Trim();

        List<DependencyStat> declaredOrdered = stats.Values
            .OrderBy(stat => RelationRank(stat.BestKind ?? ModrinthDependencyKind.Required))
            .ThenByDescending(stat => stat.VersionCount)
            .ThenBy(stat => TitleOf(LookupProject(dependencyProjects, stat.ProjectId), stat.ProjectId), StringComparer.OrdinalIgnoreCase)
            .ToList();
        List<DependentStat> dependentOrdered = dependentStats.Values
            .OrderByDescending(stat => stat.VersionCount)
            .ThenBy(stat => (stat.Source.SourceTitle ?? string.Empty).Trim(), StringComparer.OrdinalIgnoreCase)
            .ToList();

        int totalAvailable = declaredOrdered.Count + dependentOrdered.Count;
        var nodes = new List<StarMapNode>(Math.Min(totalAvailable, ProjectGraphMaxNodes));
        foreach (DependencyStat stat in declaredOrdered.Take(ProjectGraphMaxNodes))
        {
            ModrinthProjectDetails? info = LookupProject(dependencyProjects, stat.ProjectId);
            nodes.Add(new StarMapNode
            {
                Key = stat.ProjectId,
                ProjectId = stat.ProjectId,
                Title = TitleOf(info, stat.ProjectId),
                Version = L.T("Download.Detail.StarMap.NodeCoverage", "{0} 个版本声明", stat.VersionCount),
                IconUrl = BlankToNull(info?.IconUrl),
                Subtitle = BlankToNull(info?.Slug),
                Lane = MapLane(stat.BestKind ?? ModrinthDependencyKind.Required),
                IsRoot = false,
                Type = string.IsNullOrWhiteSpace(info?.ProjectType) ? "mod" : info!.ProjectType,
                Source = ResourceDetailRequest.ModrinthSource,
                Description = BlankToNull(info?.Description),
                Slug = BlankToNull(info?.Slug),
            });
        }
        foreach (DependentStat stat in dependentOrdered.Take(ProjectGraphMaxNodes - nodes.Count))
        {
            ModrinthReverseDependency source = stat.Source;
            nodes.Add(new StarMapNode
            {
                Key = stat.ProjectId,
                ProjectId = stat.ProjectId,
                Title = string.IsNullOrWhiteSpace(source.SourceTitle) ? stat.ProjectId : source.SourceTitle.Trim(),
                Version = L.T("Download.Detail.StarMap.DependentCoverage", "{0} 个版本依赖", stat.VersionCount),
                IconUrl = BlankToNull(source.SourceIconUrl),
                Subtitle = BlankToNull(source.SourceSlug),
                Lane = StarMapLaneKind.Dependent,
                IsRoot = false,
                Type = string.IsNullOrWhiteSpace(source.SourceProjectType) ? "mod" : source.SourceProjectType,
                Source = ResourceDetailRequest.ModrinthSource,
                Description = BlankToNull(source.SourceDescription),
                Slug = BlankToNull(source.SourceSlug),
            });
        }

        var root = new StarMapNode
        {
            Key = rootKey,
            ProjectId = rootId,
            Title = string.IsNullOrWhiteSpace(project.Title)
                ? (string.IsNullOrWhiteSpace(request.DisplayTitle) ? rootId : request.DisplayTitle)
                : project.Title.Trim(),
            Version = versions.Count > 0 ? L.T("Download.Detail.StarMap.AllVersions", "全部 {0} 个版本", versions.Count) : string.Empty,
            IconUrl = BlankToNull(project.IconUrl) ?? BlankToNull(request.IconUrl),
            Subtitle = BlankToNull(project.Slug),
            Lane = StarMapLaneKind.Required,
            IsRoot = true,
            Type = string.IsNullOrWhiteSpace(project.ProjectType)
                ? (string.IsNullOrWhiteSpace(request.ProjectType) ? "mod" : request.ProjectType)
                : project.ProjectType,
            Source = ResourceDetailRequest.ModrinthSource,
            Description = BlankToNull(project.Description) ?? BlankToNull(request.Description),
            Slug = BlankToNull(project.Slug),
        };

        var edges = new List<StarMapEdge>(nodes.Count);
        foreach (StarMapNode node in nodes)
        {
            edges.Add(new StarMapEdge { FromKey = rootKey, ToKey = node.Key, Kind = node.Lane });
        }

        return new StarMapGraph { Root = root, Nodes = nodes, Edges = edges, Truncated = totalAvailable > ProjectGraphMaxNodes };
    }

    private static ModrinthProjectDetails? LookupProject(IReadOnlyDictionary<string, ModrinthProjectDetails> projects, string projectId)
    {
        if (projects.TryGetValue(projectId, out ModrinthProjectDetails? direct) && direct is not null) return direct;
        foreach (KeyValuePair<string, ModrinthProjectDetails> pair in projects)
        {
            if (string.Equals(pair.Key, projectId, StringComparison.OrdinalIgnoreCase) || string.Equals(pair.Value.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
                return pair.Value;
        }
        return null;
    }

    private static StarMapLaneKind MapLane(ModrinthDependencyKind kind) => kind switch
    {
        ModrinthDependencyKind.Required => StarMapLaneKind.Required,
        ModrinthDependencyKind.Optional => StarMapLaneKind.Optional,
        ModrinthDependencyKind.Incompatible => StarMapLaneKind.Incompatible,
        ModrinthDependencyKind.Embedded => StarMapLaneKind.Embedded,
        _ => StarMapLaneKind.Dependent,
    };

    /// <summary>同一依赖在多个版本里关系不一致时，越小越优先展示：必需 &gt; 不兼容 &gt; 可选 &gt; 内嵌。</summary>
    private static int RelationRank(ModrinthDependencyKind kind) => kind switch
    {
        ModrinthDependencyKind.Required => 0,
        ModrinthDependencyKind.Incompatible => 1,
        ModrinthDependencyKind.Optional => 2,
        ModrinthDependencyKind.Embedded => 3,
        _ => 4,
    };

    private static string? BlankToNull(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    internal static ResourceInfoSnapshot ToSnapshot(ResourceDetailRequest request, ModrinthProjectPage page)
    {
        ModrinthProjectDetails project = page.Project!;
        var links = new List<ResourceInfoLink>();
        void AddLink(string label, string url, string icon)
        {
            if (!string.IsNullOrWhiteSpace(url)) links.Add(new ResourceInfoLink { Label = label, Url = url.Trim(), IconKey = icon });
        }
        AddLink(L.T("Download.Detail.Link.Modrinth", "Modrinth 页面"), project.WebUrl, "IconFluentGlobe");
        AddLink(L.T("Download.Detail.Link.Source", "源代码"), project.SourceUrl, "IconFluentCode");
        AddLink(L.T("Download.Detail.Link.Issues", "问题反馈"), project.IssuesUrl, "IconFluentChat");
        AddLink(L.T("Download.Detail.Link.Wiki", "Wiki"), project.WikiUrl, "IconFluentDocument");
        AddLink(L.T("Download.Detail.Link.Discord", "Discord"), project.DiscordUrl, "IconFluentChat");
        foreach (ModrinthDonationLink donation in project.DonationUrls ?? [])
        {
            string platform = string.IsNullOrWhiteSpace(donation.Platform) ? "赞助" : donation.Platform;
            AddLink(L.T("Download.Detail.Link.Donate", "赞助 · {0}", platform), donation.Url, "IconFluentHeart");
        }

        var gallery = new List<ModGalleryItem>();
        foreach (ModrinthGalleryImage image in project.Gallery ?? [])
        {
            string thumbnail = !string.IsNullOrWhiteSpace(image.Url) ? image.Url : image.RawUrl;
            string full = image.BestUrl;
            if (string.IsNullOrWhiteSpace(thumbnail) && string.IsNullOrWhiteSpace(full)) continue;
            gallery.Add(new ModGalleryItem
            {
                ThumbnailUrl = string.IsNullOrWhiteSpace(thumbnail) ? full : thumbnail,
                FullUrl = string.IsNullOrWhiteSpace(full) ? thumbnail : full,
                Title = string.IsNullOrWhiteSpace(image.Title) ? null : image.Title,
                Caption = string.IsNullOrWhiteSpace(image.Description) ? null : image.Description,
                Featured = image.Featured,
            });
        }

        var environments = new List<string>();
        if (project.ProjectType is "mod" or "modpack")
        {
            string client = project.ClientSide switch
            {
                "required" => "必需",
                "optional" => "可选",
                "unsupported" => "不支持",
                _ => "未知",
            };
            string server = project.ServerSide switch
            {
                "required" => "必需",
                "optional" => "可选",
                "unsupported" => "不支持",
                _ => "未知",
            };
            environments.Add(L.T("Download.Detail.Env.Client", "客户端：{0}", client));
            environments.Add(L.T("Download.Detail.Env.Server", "服务端：{0}", server));
        }

        string changelog = page.Changelog?.Changelog ?? page.SelectedVersion?.Changelog ?? string.Empty;
        string changelogVersion = string.Empty;
        if (!string.IsNullOrWhiteSpace(changelog))
        {
            ModrinthVersionChangelog? info = page.Changelog;
            if (info is not null)
            {
                changelogVersion = string.IsNullOrWhiteSpace(info.DateDisplay)
                    ? info.VersionName
                    : info.VersionName + " · " + info.DateDisplay;
            }
        }

        // 项目级更新日志：收集所有写了更新说明的版本，按发布时间从新到旧排列，而不是只取当前选中版本那一条。
        var changelogEntries = new List<ResourceChangelogEntry>();
        foreach (ModrinthVersion version in page.Versions
                     .OrderByDescending(item => ParsePublished(item.DatePublished))
                     .ThenByDescending(item => item.DatePublished ?? string.Empty, StringComparer.Ordinal))
        {
            string text = version.Changelog ?? string.Empty;
            if (string.IsNullOrWhiteSpace(text)) continue;
            string date = version.DateDisplay ?? string.Empty;
            string title = string.IsNullOrWhiteSpace(date) ? version.DisplayName : version.DisplayName + " · " + date;
            changelogEntries.Add(new ResourceChangelogEntry
            {
                VersionId = version.Id ?? string.Empty,
                Title = title,
                Date = string.IsNullOrWhiteSpace(date) ? null : date,
                VersionType = string.IsNullOrWhiteSpace(version.VersionTypeDisplay) ? null : version.VersionTypeDisplay,
                Changelog = text,
            });
        }

        return new ResourceInfoSnapshot
        {
            Source = ResourceDetailRequest.ModrinthSource,
            ProjectId = project.ProjectId,
            Title = string.IsNullOrWhiteSpace(project.Title) ? request.DisplayTitle : project.Title,
            Subtitle = project.Slug,
            Summary = project.Description,
            Body = project.Body,
            ChangelogEntries = changelogEntries,
            Changelog = string.IsNullOrWhiteSpace(changelog) ? null : changelog,
            ChangelogVersion = string.IsNullOrWhiteSpace(changelogVersion) ? null : changelogVersion,
            License = string.IsNullOrWhiteSpace(project.LicenseName) ? null : project.LicenseName,
            Categories = project.Categories.ToList(),
            Loaders = project.Loaders.ToList(),
            GameVersions = project.GameVersions.ToList(),
            Environments = environments,
            Links = links,
            Published = FormatDate(project.DatePublished),
            Updated = FormatDate(project.DateUpdated),
            Downloads = project.DownloadsDisplay,
            Follows = project.FollowsDisplay,
            SourceUrl = project.WebUrl,
            Gallery = gallery,
        };
    }

    private static DateTimeOffset ParsePublished(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset parsed)
            ? parsed
            : DateTimeOffset.MinValue;

    private static string? FormatDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset parsed)
            ? parsed.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : value.Trim();
    }
}

/// <summary>详情加载失败时，用列表命中里已有的标题 / 简介 / 图标拼一份可展示的降级快照。</summary>
internal static class ResourceDetailFallback
{
    public static ResourceInfoSnapshot Build(ResourceDetailRequest request, string reason) => new()
    {
        Source = request.Source,
        ProjectId = request.ProjectId,
        Title = request.DisplayTitle,
        Subtitle = request.Slug,
        Summary = request.Description,
        IsPartial = true,
        Changelog = null,
        Links = string.IsNullOrWhiteSpace(request.ProjectId) && string.IsNullOrWhiteSpace(request.Slug) ? [] :
        string.Equals(request.Source, ResourceDetailRequest.CurseForgeSource, StringComparison.OrdinalIgnoreCase)
            ?
            [
                new ResourceInfoLink
                {
                    Label = L.T("Download.Detail.Link.CurseForge", "CurseForge 页面"),
                    Url = CurseForgeWebLinks.BuildWebUrl(request.ProjectType, string.IsNullOrWhiteSpace(request.Slug) ? request.ProjectId : request.Slug),
                    IconKey = "IconFluentGlobe",
                },
            ]
            :
            [
                new ResourceInfoLink
                {
                    Label = L.T("Download.Detail.Link.Modrinth", "Modrinth 页面"),
                    Url = $"https://modrinth.com/{Uri.EscapeDataString(request.ProjectType)}/{Uri.EscapeDataString(string.IsNullOrWhiteSpace(request.Slug) ? request.ProjectId : request.Slug)}",
                    IconKey = "IconFluentGlobe",
                },
            ],
    };
}