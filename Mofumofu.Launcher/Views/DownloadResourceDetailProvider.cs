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

/// <summary>星图构建参数：跟随详情页当前选中的版本 / 游戏版本 / 加载器。</summary>
internal sealed record ResourceGraphRequest(
    string? SelectedVersionId,
    string? GameVersion,
    string? Loader,
    IReadOnlyList<string>? InstalledProjectIds = null);

/// <summary>
/// 详情页数据来源接缝。默认实现走 MofuCore 的 Modrinth 详情 / 星图 API；
/// 无头测试可注入假实现，不访问网络。
/// </summary>
internal interface IResourceDetailProvider
{
    Task<ResourceInfoSnapshot> LoadInfoAsync(ResourceDetailRequest request, CancellationToken cancellationToken);
    Task<StarMapGraph> LoadGraphAsync(ResourceDetailRequest request, ResourceGraphRequest graphRequest, CancellationToken cancellationToken);
}

/// <summary>Modrinth 资源详情默认实现（MofuCore.Download.Modrinth：ModrinthResourceDetails / ModrinthDependencyGraphBuilder）。</summary>
internal sealed class ModrinthResourceDetailProvider : IResourceDetailProvider
{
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

    public async Task<StarMapGraph> LoadGraphAsync(ResourceDetailRequest request, ResourceGraphRequest graphRequest, CancellationToken cancellationToken)
    {
        string identifier = (request.ProjectId ?? string.Empty).Trim();
        if (identifier.Length == 0)
            throw new InvalidOperationException(L.T("Download.Detail.MissingProjectId", "缺少项目标识，无法加载详情"));

        var options = new ModrinthDependencyGraphOptions
        {
            VersionId = string.IsNullOrWhiteSpace(graphRequest.SelectedVersionId) ? null : graphRequest.SelectedVersionId,
            GameVersion = string.IsNullOrWhiteSpace(graphRequest.GameVersion) ? null : graphRequest.GameVersion,
            Loader = string.IsNullOrWhiteSpace(graphRequest.Loader) ? null : graphRequest.Loader,
            InstalledProjectIds = graphRequest.InstalledProjectIds is { Count: > 0 } ? graphRequest.InstalledProjectIds : null,
            MaxDepth = 2,
            MaxNodes = 40,
            PreferReleaseVersions = true,
            IncludeIndexDependents = true,
            IncludeInstalledDependents = true,
            RecordReverseEdges = true,
            ReverseIndex = ReverseIndex.Value,
        };
        ModrinthDependencyGraph graph = await ModrinthDependencyGraphBuilder.BuildAsync(identifier, options, cancellationToken);
        return ToStarMapGraph(graph, request);
    }

    private static ResourceInfoSnapshot ToSnapshot(ResourceDetailRequest request, ModrinthProjectPage page)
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

        return new ResourceInfoSnapshot
        {
            Source = ResourceDetailRequest.ModrinthSource,
            ProjectId = project.ProjectId,
            Title = string.IsNullOrWhiteSpace(project.Title) ? request.DisplayTitle : project.Title,
            Subtitle = project.Slug,
            Summary = project.Description,
            Body = project.Body,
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

    private static string? FormatDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset parsed)
            ? parsed.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : value.Trim();
    }

    private static StarMapGraph ToStarMapGraph(ModrinthDependencyGraph graph, ResourceDetailRequest request)
    {
        string rootKey = !string.IsNullOrWhiteSpace(graph.RootKey)
            ? graph.RootKey
            : !string.IsNullOrWhiteSpace(graph.Root?.Key) ? graph.Root!.Key : (graph.RootProjectId ?? "root");
        if (string.IsNullOrWhiteSpace(rootKey)) rootKey = "root";
        string rootProjectId = !string.IsNullOrWhiteSpace(graph.RootProjectId) ? graph.RootProjectId : graph.Root?.ProjectId ?? request.ProjectId;

        var laneByKey = new Dictionary<string, StarMapLaneKind>(StringComparer.OrdinalIgnoreCase);
        var nodes = new List<StarMapNode>();
        foreach (ModrinthDependencyGroup group in graph.Groups)
        {
            StarMapLaneKind lane = MapLane(group.Kind);
            foreach (ModrinthGraphNode node in group.Nodes)
            {
                string key = !string.IsNullOrWhiteSpace(node.Key) ? node.Key : (!string.IsNullOrWhiteSpace(node.ProjectId) ? node.ProjectId : "node:" + nodes.Count);
                if (string.Equals(key, rootKey, StringComparison.OrdinalIgnoreCase) || laneByKey.ContainsKey(key)) continue;
                laneByKey[key] = lane;
                nodes.Add(new StarMapNode
                {
                    Key = key,
                    ProjectId = node.ProjectId ?? string.Empty,
                    Title = node.DisplayTitle,
                    Version = VersionText(node),
                    IconUrl = string.IsNullOrWhiteSpace(node.IconUrl) ? null : node.IconUrl,
                    Subtitle = node.Slug,
                    Lane = lane,
                    IsRoot = false,
                    Type = string.IsNullOrWhiteSpace(node.ProjectType) ? request.ProjectType : node.ProjectType,
                    Source = ResourceDetailRequest.ModrinthSource,
                    Description = node.Description,
                    Slug = node.Slug,
                });
            }
        }

        ModrinthGraphNode? rootNode = graph.Root;
        var root = new StarMapNode
        {
            Key = rootKey,
            ProjectId = rootProjectId ?? string.Empty,
            Title = string.IsNullOrWhiteSpace(graph.RootTitle) ? (string.IsNullOrWhiteSpace(rootNode?.DisplayTitle) ? request.DisplayTitle : rootNode!.DisplayTitle) : graph.RootTitle,
            Version = rootNode is null ? string.Empty : VersionText(rootNode),
            IconUrl = string.IsNullOrWhiteSpace(rootNode?.IconUrl) ? (string.IsNullOrWhiteSpace(request.IconUrl) ? null : request.IconUrl) : rootNode!.IconUrl,
            Subtitle = rootNode?.Slug,
            Lane = StarMapLaneKind.Required,
            IsRoot = true,
            Type = string.IsNullOrWhiteSpace(rootNode?.ProjectType) ? request.ProjectType : rootNode!.ProjectType,
            Source = ResourceDetailRequest.ModrinthSource,
            Description = rootNode?.Description,
            Slug = rootNode?.Slug,
        };

        var edges = new List<StarMapEdge>();
        var seenEdges = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddEdge(string fromKey, string toKey, StarMapLaneKind lane)
        {
            if (string.IsNullOrWhiteSpace(fromKey) || string.IsNullOrWhiteSpace(toKey)) return;
            if (string.Equals(fromKey, toKey, StringComparison.OrdinalIgnoreCase)) return;
            bool fromRoot = string.Equals(fromKey, rootKey, StringComparison.OrdinalIgnoreCase);
            if (!fromRoot && !laneByKey.ContainsKey(fromKey)) return;
            if (!laneByKey.ContainsKey(toKey)) return;
            string signature = fromKey + "\u0001" + toKey + "\u0001" + (int)lane;
            if (!seenEdges.Add(signature)) return;
            edges.Add(new StarMapEdge { FromKey = fromRoot ? rootKey : fromKey, ToKey = toKey, Kind = lane });
        }

        foreach (ModrinthDependencyGroup group in graph.Groups)
        {
            StarMapLaneKind lane = MapLane(group.Kind);
            foreach (ModrinthGraphEdge edge in group.Edges)
            {
                // 「被依赖」边方向是 依赖方 → 根项目；画布统一画成 根项目 → 依赖方，视觉上仍是一束从根节点发出的星线。
                if (group.Kind == ModrinthDependencyKind.Dependent)
                {
                    AddEdge(rootKey, edge.SourceKey, lane);
                }
                else
                {
                    AddEdge(edge.SourceKey, edge.TargetKey, lane);
                }
            }
        }

        // 兜底：分组里有节点却没有任何可解析的边时，至少让每个节点都连到根节点，星图不会变成孤岛。
        foreach (StarMapNode node in nodes)
        {
            if (!edges.Any(edge => string.Equals(edge.ToKey, node.Key, StringComparison.OrdinalIgnoreCase)))
                edges.Add(new StarMapEdge { FromKey = rootKey, ToKey = node.Key, Kind = node.Lane });
        }

        return new StarMapGraph { Root = root, Nodes = nodes, Edges = edges };
    }

    private static string VersionText(ModrinthGraphNode node)
    {
        if (!string.IsNullOrWhiteSpace(node.VersionName)) return node.VersionName;
        if (!string.IsNullOrWhiteSpace(node.VersionNumber)) return node.VersionNumber;
        if (!string.IsNullOrWhiteSpace(node.DisplaySubtitle)) return node.DisplaySubtitle;
        return string.Empty;
    }

    private static StarMapLaneKind MapLane(ModrinthDependencyKind kind) => kind switch
    {
        ModrinthDependencyKind.Required => StarMapLaneKind.Required,
        ModrinthDependencyKind.Optional => StarMapLaneKind.Optional,
        ModrinthDependencyKind.Incompatible => StarMapLaneKind.Incompatible,
        ModrinthDependencyKind.Embedded => StarMapLaneKind.Embedded,
        _ => StarMapLaneKind.Dependent,
    };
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
