using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using Avalonia.Media.Imaging;
using MofuCore.Download.CurseForge;
using MofuCore.Download.Modrinth;

namespace Mofumofu.Launcher.Views;

/// <summary>资源详情页的三个标签页：下载 / Mod信息 / 星图。</summary>
internal enum ResourceDetailTab
{
    Download = 0,
    Info = 1,
    StarMap = 2,
}

/// <summary>
/// 详情页正在查看的项目快照。星图节点跳转时也用它表示「当前项目」，
/// 不要求目标项目一定来自搜索列表（节点可能只有项目 id / 标题 / 图标）。
/// </summary>
internal sealed record ResourceDetailRequest(
    string Source,
    string ProjectId,
    string Slug,
    string Title,
    string ProjectType,
    string Description,
    string IconUrl)
{
    public const string ModrinthSource = "modrinth";
    public const string CurseForgeSource = "curseforge";

    public static ResourceDetailRequest From(ModrinthProject project, string type) => new(
        ModrinthSource,
        project.ProjectId ?? string.Empty,
        project.Slug ?? string.Empty,
        project.Title ?? string.Empty,
        string.IsNullOrWhiteSpace(project.ProjectType) ? type : project.ProjectType,
        project.Description ?? string.Empty,
        project.IconUrl ?? string.Empty);

    public static ResourceDetailRequest From(CurseForgeProject project, string type) => new(
        CurseForgeSource,
        project.ProjectId ?? string.Empty,
        project.Slug ?? string.Empty,
        project.Title ?? string.Empty,
        string.IsNullOrWhiteSpace(project.ProjectType) || project.ProjectType == "unknown" ? type : project.ProjectType,
        project.Description ?? string.Empty,
        project.IconUrl ?? string.Empty);

    public string DisplayTitle => string.IsNullOrWhiteSpace(Title) ? Slug : Title;

    public string DisplayType => ProjectType switch
    {
        "modpack" => "整合包",
        "shader" => "光影",
        "resourcepack" => "资源包",
        "datapack" => "数据包",
        "plugin" => "插件",
        "mod" => "模组",
        _ => ProjectType,
    };
}

internal sealed class ResourceInfoLink
{
    public string Label { get; init; } = string.Empty;
    public string Url { get; init; } = string.Empty;
    public string IconKey { get; init; } = "IconFluentGlobe";
}

/// <summary>Mod信息页的图片项。加载失败时模板会退回项目图标 <see cref="FallbackIcon"/>。</summary>
internal sealed class ModGalleryItem : INotifyPropertyChanged
{
    private Bitmap? _fallbackIcon;
    private bool _failed;

    public string ThumbnailUrl { get; init; } = string.Empty;
    public string FullUrl { get; init; } = string.Empty;
    public string? Title { get; init; }
    public string? Caption { get; init; }
    public bool Featured { get; init; }

    public string DisplayCaption => !string.IsNullOrWhiteSpace(Title)
        ? Title!
        : Caption ?? string.Empty;

    public bool HasCaption => !string.IsNullOrWhiteSpace(Title) || !string.IsNullOrWhiteSpace(Caption);

    /// <summary>图片加载失败时垫在下面的项目图标。</summary>
    public Bitmap? FallbackIcon
    {
        get => _fallbackIcon;
        set
        {
            if (ReferenceEquals(_fallbackIcon, value)) return;
            _fallbackIcon = value;
            Raise();
        }
    }

    /// <summary>是否已经判定加载失败（模板据此显示占位提示）。</summary>
    public bool Failed
    {
        get => _failed;
        set
        {
            if (_failed == value) return;
            _failed = value;
            Raise();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Raise([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

/// <summary>项目级更新日志里的一条：某个版本的更新说明，不再绑定「当前选中的下载版本」。</summary>
internal sealed record ResourceChangelogEntry
{
    public string VersionId { get; init; } = string.Empty;
    /// <summary>条目标题，例如「Fabric API 0.100.0 · 2026-01-02」。</summary>
    public string Title { get; init; } = string.Empty;
    public string? Date { get; init; }
    public string? VersionType { get; init; }
    public string Changelog { get; init; } = string.Empty;
    /// <summary>日志是站点返回的 HTML 富文本（CurseForge），而不是 Markdown。</summary>
    public bool IsHtml { get; init; }
}

/// <summary>「Mod信息」标签页的数据：简介、图库、更新日志、分类、加载器、版本、许可证、链接、日期与统计。</summary>
internal sealed class ResourceInfoSnapshot
{
    public string Source { get; init; } = ResourceDetailRequest.ModrinthSource;
    public string ProjectId { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string? Subtitle { get; init; }
    public string Summary { get; init; } = string.Empty;
    public string? Body { get; init; }
    /// <summary>正文是原始 HTML（CurseForge）；false 表示按 Markdown 文档渲染。</summary>
    public bool BodyIsHtml { get; init; }
    /// <summary>项目级更新日志（按发布时间从新到旧）。Modrinth 在详情快照里一次性给出所有声明了日志的版本；CurseForge 由界面按需补充。</summary>
    public IReadOnlyList<ResourceChangelogEntry> ChangelogEntries { get; init; } = [];
    /// <summary>旧快照的单个日志字段，仅在 <see cref="ChangelogEntries"/> 为空时作为兜底展示。</summary>
    public string? Changelog { get; init; }
    /// <summary>旧快照的单个日志是原始 HTML，需要走原生 HTML 渲染器。</summary>
    public bool ChangelogIsHtml { get; init; }
    public string? ChangelogVersion { get; init; }
    /// <summary>旧快照里的更新日志属于哪个版本（CurseForge 文件 id 字符串）；Modrinth 快照为 null，表示日志不绑定具体版本。</summary>
    public string? ChangelogFileKey { get; init; }
    public string? License { get; init; }
    public IReadOnlyList<string> Categories { get; init; } = [];
    public IReadOnlyList<string> Loaders { get; init; } = [];
    public IReadOnlyList<string> GameVersions { get; init; } = [];
    public IReadOnlyList<string> Environments { get; init; } = [];
    public IReadOnlyList<ResourceInfoLink> Links { get; init; } = [];
    public string? Published { get; init; }
    public string? Updated { get; init; }
    public string? Downloads { get; init; }
    public string? Follows { get; init; }
    public string? SourceUrl { get; init; }
    public IReadOnlyList<ModGalleryItem> Gallery { get; init; } = [];
    /// <summary>详情接口不可用时只由搜索命中拼出的降级快照（仍有标题/简介/图标/统计，但没有图库/更新日志）。</summary>
    public bool IsPartial { get; init; }
    public bool HasGallery => Gallery.Count > 0;
    public bool HasChangelog => ChangelogEntries.Any(entry => !string.IsNullOrWhiteSpace(entry.Changelog)) || !string.IsNullOrWhiteSpace(Changelog);
    public bool HasBody => !string.IsNullOrWhiteSpace(Body);
}

/// <summary>星图里依赖关系的分组（顺序即画布上的泳道顺序）。</summary>
internal enum StarMapLaneKind
{
    Required = 0,
    Optional = 1,
    Incompatible = 2,
    Embedded = 3,
    Dependent = 4,
}

internal sealed class StarMapNode
{
    public string Key { get; init; } = string.Empty;
    public string ProjectId { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public string? IconUrl { get; init; }
    public string? Subtitle { get; init; }
    public StarMapLaneKind Lane { get; init; }
    public bool IsRoot { get; init; }
    public string Type { get; init; } = "mod";
    public string Source { get; init; } = ResourceDetailRequest.ModrinthSource;
    public string? Description { get; init; }
    public string? Slug { get; init; }

    /// <summary>有项目 id 且不是根节点时才能点击跳转。</summary>
    public bool CanOpen => !IsRoot && !string.IsNullOrWhiteSpace(ProjectId);

    public string DisplayTitle => string.IsNullOrWhiteSpace(Title) ? ProjectId : Title;

    public string DisplayVersion => string.IsNullOrWhiteSpace(Version) ? "—" : Version;

    public string KeyOrDefault => string.IsNullOrWhiteSpace(Key) ? (string.IsNullOrWhiteSpace(ProjectId) ? DisplayTitle : ProjectId) : Key;
}

internal sealed class StarMapEdge
{
    public string FromKey { get; init; } = string.Empty;
    public string ToKey { get; init; } = string.Empty;
    public StarMapLaneKind Kind { get; init; }
}

/// <summary>一次依赖星图快照：根节点 + 按关系分组的节点 + 连接线。</summary>
internal sealed class StarMapGraph
{
    public StarMapNode? Root { get; init; }
    public IReadOnlyList<StarMapNode> Nodes { get; init; } = [];
    public IReadOnlyList<StarMapEdge> Edges { get; init; } = [];
    /// <summary>项目级星图汇总的依赖或反向依赖数量超过画布上限时为 true，此时只展示了一部分。</summary>
    public bool Truncated { get; init; }

    public bool IsEmpty => Root is null;

    public IReadOnlyList<StarMapNode> NodesInLane(StarMapLaneKind lane) =>
        Nodes.Where(node => node.Lane == lane).ToList();

    public IEnumerable<StarMapLaneKind> UsedLanes =>
        Nodes.Select(node => node.Lane).Distinct().OrderBy(lane => (int)lane);

    /// <summary>把 <paramref name="node"/> 还原成详情页可用的项目请求，用于点击节点打开项目。</summary>
    public ResourceDetailRequest ToRequest(StarMapNode node) => new(
        string.IsNullOrWhiteSpace(node.Source) ? ResourceDetailRequest.ModrinthSource : node.Source,
        node.ProjectId,
        node.Slug ?? string.Empty,
        node.Title,
        string.IsNullOrWhiteSpace(node.Type) ? "mod" : node.Type,
        node.Description ?? string.Empty,
        node.IconUrl ?? string.Empty);
}

/// <summary>安装前冲突检查的严重级别。</summary>
internal enum InstallConflictSeverity
{
    Info = 0,
    Warning = 1,
    Error = 2,
}

internal sealed class InstallConflictItem
{
    public InstallConflictSeverity Severity { get; init; }
    public string Kind { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string? Detail { get; init; }
    public string? OtherProjectId { get; init; }
    public string? OtherProjectTitle { get; init; }
    public string? OtherVersion { get; init; }
    public string? SuggestedAction { get; init; }
    public string? IconUrl { get; init; }
}

internal sealed class MissingDependencyItem
{
    public string ProjectId { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string? VersionId { get; init; }
    public string? VersionNumber { get; init; }
    public string? VersionRange { get; init; }
    public string? IconUrl { get; init; }
    public IReadOnlyList<string> RequiredBy { get; init; } = [];
    public bool AutoInstallable { get; init; }
    public string DisplayTitle => string.IsNullOrWhiteSpace(Title) ? (string.IsNullOrWhiteSpace(ProjectId) ? VersionId ?? "未知前置" : ProjectId) : Title;
}

/// <summary>安装前冲突报告（界面层视图模型）。</summary>
internal sealed class InstallConflictReport
{
    public IReadOnlyList<InstallConflictItem> Items { get; init; } = [];
    public IReadOnlyList<MissingDependencyItem> MissingDependencies { get; init; } = [];
    /// <summary>检查本身失败（不是发现冲突），界面给出非阻塞提示后仍允许继续安装。</summary>
    public bool CheckUnavailable { get; init; }
    public string? UnavailableReason { get; init; }

    public IReadOnlyList<InstallConflictItem> Errors => Items.Where(item => item.Severity == InstallConflictSeverity.Error).ToList();
    public IReadOnlyList<InstallConflictItem> Warnings => Items.Where(item => item.Severity == InstallConflictSeverity.Warning).ToList();
    public IReadOnlyList<InstallConflictItem> Infos => Items.Where(item => item.Severity == InstallConflictSeverity.Info).ToList();
    public bool HasErrors => Items.Any(item => item.Severity == InstallConflictSeverity.Error);
    public bool HasWarnings => Items.Any(item => item.Severity == InstallConflictSeverity.Warning);
    public bool HasMissingDependencies => MissingDependencies.Count > 0;
    /// <summary>是否存在任何需要用户确认的情况。</summary>
    public bool NeedsAttention => HasErrors || HasWarnings || HasMissingDependencies;

    public static InstallConflictReport Clean { get; } = new();

    public static InstallConflictReport Unavailable(string reason) => new()
    {
        CheckUnavailable = true,
        UnavailableReason = reason,
    };
}

internal sealed record ResourceDependencyInfo(string ProjectId, string VersionId, string Kind, string FileName, string Slug = "", string Title = "", string ModId = "")
{
    public bool IsRequired => string.IsNullOrWhiteSpace(Kind) || Kind is "required";
}

internal sealed class InstallConflictRequest
{
    public string GameDirectory { get; init; } = string.Empty;
    public string TargetDirectory { get; init; } = string.Empty;
    public string? TargetInstanceId { get; init; }
    public string Source { get; init; } = ResourceDetailRequest.ModrinthSource;
    public string ProjectId { get; init; } = string.Empty;
    public string ProjectTitle { get; init; } = string.Empty;
    public string? ProjectIconUrl { get; init; }
    public string Slug { get; init; } = string.Empty;
    public string VersionId { get; init; } = string.Empty;
    public string VersionName { get; init; } = string.Empty;
    public string FileName { get; init; } = string.Empty;
    public IReadOnlyList<string> GameVersions { get; init; } = [];
    public IReadOnlyList<string> Loaders { get; init; } = [];
    public IReadOnlyList<ResourceDependencyInfo> Dependencies { get; init; } = [];
    public string? GameVersion { get; init; }
    public string? Loader { get; init; }
    public string ProjectType { get; init; } = "mod";
}

/// <summary>真正开始安装前的一次计划快照；确认/取消都围绕它进行。</summary>
internal sealed record ResourceInstallPlan
{
    public required ModrinthVersion Version { get; init; }
    public string Type { get; init; } = "mod";
    public string? GameVersion { get; init; }
    public string? Loader { get; init; }
    public string DisplayName { get; init; } = string.Empty;
    public string? TargetInstanceId { get; init; }
    public string ProjectId { get; init; } = string.Empty;
    public string ProjectTitle { get; init; } = string.Empty;
    public string? ProjectIconUrl { get; init; }
    public bool IncludeDependencies { get; init; } = true;
    /// <summary>冲突检查发现、但主版本元数据未覆盖（或来自本地元数据）的缺失必需前置；安装时先补齐它们。</summary>
    public IReadOnlyList<MissingDependencyItem> ExtraDependencies { get; init; } = [];
}

/// <summary>统一描述「这个项目对应哪种资源」——列表行、详情页、星图跳转都走它。</summary>
internal static class ResourceKind
{
    public static string DisplayName(string type) => type switch
    {
        "modpack" => "整合包",
        "shader" => "光影",
        "resourcepack" => "资源包",
        "datapack" => "数据包",
        "plugin" => "插件",
        "mod" => "模组",
        _ => type,
    };

    public static string Glyph(string type) => type switch
    {
        "modpack" => "IconFluentCube",
        "shader" => "IconFluentSparkle",
        "resourcepack" => "IconFluentImage",
        _ => "IconFluentBox",
    };

    public static bool SupportsLoaderFilter(string type) => type is "mod" or "modpack";

    public static string SearchPlaceholderKey(string type) => "Download.Resource.Search" + type switch
    {
        "modpack" => "Modpack",
        "shader" => "Shader",
        "resourcepack" => "ResourcePack",
        _ => "Mod",
    };
}
