namespace MofuCore.Download.Modrinth;

/// <summary>星图中的关系分组：前置(required) / 可选(optional) / 不兼容(incompatible) / 内嵌(embedded) / 被依赖(dependents)。</summary>
public enum ModrinthDependencyKind
{
    Required = 0,
    Optional = 1,
    Incompatible = 2,
    Embedded = 3,
    Dependent = 4,
}

/// <summary>依赖类型映射与中文展示名。</summary>
public static class ModrinthDependencyKinds
{
    /// <summary>星图分组的固定展示顺序：前置、可选、不兼容、内嵌、被依赖。</summary>
    public static readonly IReadOnlyList<ModrinthDependencyKind> GraphOrder =
    [
        ModrinthDependencyKind.Required,
        ModrinthDependencyKind.Optional,
        ModrinthDependencyKind.Incompatible,
        ModrinthDependencyKind.Embedded,
        ModrinthDependencyKind.Dependent,
    ];

    public static string ToDisplayName(ModrinthDependencyKind kind) => kind switch
    {
        ModrinthDependencyKind.Required => "前置",
        ModrinthDependencyKind.Optional => "可选",
        ModrinthDependencyKind.Incompatible => "不兼容",
        ModrinthDependencyKind.Embedded => "内嵌",
        ModrinthDependencyKind.Dependent => "被依赖",
        _ => kind.ToString(),
    };

    /// <summary>
    /// 把 Modrinth 的 dependency_type 映射为分组：required/空串 => 前置，optional => 可选，
    /// incompatible => 不兼容，embedded => 内嵌；未知值按前置处理（与 <see cref="ModrinthDependency.IsRequired"/> 的安全默认一致）。
    /// </summary>
    public static ModrinthDependencyKind MapDependencyType(string? dependencyType) => (dependencyType ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "" or "required" => ModrinthDependencyKind.Required,
        "optional" => ModrinthDependencyKind.Optional,
        "incompatible" => ModrinthDependencyKind.Incompatible,
        "embedded" => ModrinthDependencyKind.Embedded,
        _ => ModrinthDependencyKind.Required,
    };

    public static bool IsKnownDependencyType(string? dependencyType) => (dependencyType ?? string.Empty).Trim().ToLowerInvariant() is "" or "required" or "optional" or "incompatible" or "embedded";

    /// <summary>分组映射回 Modrinth 的 dependency_type 字符串（被依赖不是依赖类型，回退为 required）。</summary>
    public static string ToModrinthType(ModrinthDependencyKind kind) => kind switch
    {
        ModrinthDependencyKind.Optional => "optional",
        ModrinthDependencyKind.Incompatible => "incompatible",
        ModrinthDependencyKind.Embedded => "embedded",
        _ => "required",
    };
}

/// <summary>星图中的一个节点（项目 + 选用版本）。根节点、依赖节点、被依赖节点都使用此类型。</summary>
public sealed class ModrinthGraphNode
{
    /// <summary>节点唯一键：已解析项目为 ProjectId；仅有 version_id 且解析失败时为 "version:{versionId}"。</summary>
    public string Key { get; init; } = string.Empty;

    public string ProjectId { get; init; } = string.Empty;
    public string Slug { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string IconUrl { get; init; } = string.Empty;
    public string ProjectType { get; init; } = string.Empty;

    public string VersionId { get; init; } = string.Empty;

    /// <summary>版本展示名（优先 version.name，否则 version_number）。</summary>
    public string VersionName { get; init; } = string.Empty;

    public string VersionNumber { get; init; } = string.Empty;
    public string VersionType { get; init; } = string.Empty;
    public string VersionTypeDisplay { get; init; } = string.Empty;
    public string DatePublished { get; init; } = string.Empty;

    /// <summary>到根节点的最短前置跳数：根为 0，直接依赖为 1，传递前置依赖 2、3…；被依赖节点为 1。</summary>
    public int Depth { get; init; }

    public bool IsRoot { get; init; }

    /// <summary>是否命中调用方传入的已安装集合（按 project id / slug / version id 匹配）。</summary>
    public bool IsInstalled { get; init; }

    /// <summary>是否拿到了项目展示信息（标题/图标等）；false 表示占位节点，仅用于提示解析失败。</summary>
    public bool IsResolved { get; init; } = true;

    /// <summary>解析失败原因（部分失败时给出提示；正常为 null）。</summary>
    public string? Error { get; init; }

    /// <summary>所用版本支持的游戏版本。</summary>
    public IReadOnlyList<string> GameVersions { get; init; } = [];

    /// <summary>所用版本支持的加载器。</summary>
    public IReadOnlyList<string> Loaders { get; init; } = [];

    public string DisplayTitle
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Title)) return Title;
            if (!string.IsNullOrWhiteSpace(ProjectId)) return ProjectId;
            if (!string.IsNullOrWhiteSpace(VersionId)) return "版本 " + VersionId;
            return "未知项目";
        }
    }

    public string DisplaySubtitle => !string.IsNullOrWhiteSpace(VersionName) ? VersionName : VersionNumber;
}

/// <summary>星图中的一条有向边。依赖类边方向为 依赖方 -> 被依赖方；被依赖(Dependent)边方向为 依赖方 -> 根项目。</summary>
public sealed class ModrinthGraphEdge
{
    public string SourceKey { get; init; } = string.Empty;
    public string TargetKey { get; init; } = string.Empty;
    public string SourceProjectId { get; init; } = string.Empty;
    public string TargetProjectId { get; init; } = string.Empty;

    /// <summary>声明这条依赖的源项目版本 ID（被依赖边为被依赖方所用版本）。</summary>
    public string SourceVersionId { get; init; } = string.Empty;

    public string SourceTitle { get; init; } = string.Empty;
    public string TargetTitle { get; init; } = string.Empty;

    public ModrinthDependencyKind Kind { get; init; }

    public string KindDisplay => ModrinthDependencyKinds.ToDisplayName(Kind);
}

/// <summary>按关系分组的节点与边（Nodes 不含根节点；空分组也会出现，顺序固定见 <see cref="ModrinthDependencyKinds.GraphOrder"/>）。</summary>
public sealed class ModrinthDependencyGroup
{
    public ModrinthDependencyKind Kind { get; init; }
    public string KindDisplay => ModrinthDependencyKinds.ToDisplayName(Kind);
    public IReadOnlyList<ModrinthGraphNode> Nodes { get; init; } = [];
    public IReadOnlyList<ModrinthGraphEdge> Edges { get; init; } = [];
    public int Count => Nodes.Count;
}

/// <summary>依赖星图结果：根节点 + 全部节点/边 + 五种关系分组 + 非致命警告。</summary>
public sealed class ModrinthDependencyGraph
{
    public string RootProjectId { get; init; } = string.Empty;
    public string RootSlug { get; init; } = string.Empty;
    public string RootTitle { get; init; } = string.Empty;
    public string RootVersionId { get; init; } = string.Empty;
    public string RootVersionName { get; init; } = string.Empty;

    /// <summary>根节点 Key（等于 RootProjectId）。</summary>
    public string RootKey { get; init; } = string.Empty;

    public ModrinthGraphNode Root { get; init; } = new();

    /// <summary>全部节点（根节点在首位，随后按发现顺序；被依赖节点在最后）。</summary>
    public IReadOnlyList<ModrinthGraphNode> Nodes { get; init; } = [];

    /// <summary>全部边（按发现顺序）。</summary>
    public IReadOnlyList<ModrinthGraphEdge> Edges { get; init; } = [];

    /// <summary>五种分组，固定顺序：前置 / 可选 / 不兼容 / 内嵌 / 被依赖。</summary>
    public IReadOnlyList<ModrinthDependencyGroup> Groups { get; init; } = [];

    public IReadOnlyDictionary<ModrinthDependencyKind, IReadOnlyList<ModrinthGraphNode>> NodesByKind { get; init; } = new Dictionary<ModrinthDependencyKind, IReadOnlyList<ModrinthGraphNode>>();
    public IReadOnlyDictionary<ModrinthDependencyKind, IReadOnlyList<ModrinthGraphEdge>> EdgesByKind { get; init; } = new Dictionary<ModrinthDependencyKind, IReadOnlyList<ModrinthGraphEdge>>();

    /// <summary>部分失败 / 截断 / 回退的说明；星图本身仍然返回。</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>节点数达到上限导致提前停止扩展。</summary>
    public bool Truncated { get; init; }

    public int MaxDepth { get; init; }
    public int MaxNodes { get; init; }
    public string? GameVersion { get; init; }
    public string? Loader { get; init; }

    public ModrinthDependencyGroup Required => Group(ModrinthDependencyKind.Required);
    public ModrinthDependencyGroup Optional => Group(ModrinthDependencyKind.Optional);
    public ModrinthDependencyGroup Incompatible => Group(ModrinthDependencyKind.Incompatible);
    public ModrinthDependencyGroup Embedded => Group(ModrinthDependencyKind.Embedded);
    public ModrinthDependencyGroup Dependents => Group(ModrinthDependencyKind.Dependent);

    /// <summary>按关系取分组；未知枚举值返回空分组。</summary>
    public ModrinthDependencyGroup Group(ModrinthDependencyKind kind)
    {
        foreach (ModrinthDependencyGroup group in Groups)
        {
            if (group.Kind == kind) return group;
        }
        return new ModrinthDependencyGroup { Kind = kind };
    }

    /// <summary>按 Key 查找节点（忽略大小写）。</summary>
    public ModrinthGraphNode? FindNode(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        foreach (ModrinthGraphNode node in Nodes)
        {
            if (string.Equals(node.Key, key, StringComparison.OrdinalIgnoreCase)) return node;
        }
        return null;
    }
}

/// <summary><see cref="ModrinthDependencyGraphBuilder.BuildAsync"/> 的选项。</summary>
public sealed class ModrinthDependencyGraphOptions
{
    /// <summary>指定根项目版本；为空或不存在时回退到最新匹配版本。</summary>
    public string? VersionId { get; set; }

    /// <summary>目标游戏版本（如 "1.21.1"）；用于筛选根版本与解析 project_id-only 依赖的最新兼容版本。</summary>
    public string? GameVersion { get; set; }

    /// <summary>目标加载器（fabric / forge / neoforge / quilt …）；不区分大小写。</summary>
    public string? Loader { get; set; }

    /// <summary>
    /// 目标实例已安装的 Modrinth 项目标识集合（项目 ID、slug 或版本 ID 均可）。
    /// 命中者会被标记 IsInstalled；构建器还会检查它们是否依赖根项目，是则加入「被依赖」分组。
    /// </summary>
    public IEnumerable<string>? InstalledProjectIds { get; set; }

    /// <summary>传递前置依赖展开的最大边深度（默认 3：根 -> 1 -> 2 -> 3，深度 3 的节点只展示不再展开）。</summary>
    public int MaxDepth { get; set; } = ModrinthDependencyGraphBuilder.DefaultMaxDepth;

    /// <summary>节点总数上限（含根节点，默认 80）。达到上限后停止扩展并标记 Truncated。</summary>
    public int MaxNodes { get; set; } = ModrinthDependencyGraphBuilder.DefaultMaxNodes;

    /// <summary>选择版本时优先稳定版 release（没有 release 时回退最新任意类型）。</summary>
    public bool PreferReleaseVersions { get; set; }

    /// <summary>是否把反向索引中记录的依赖方加入「被依赖」分组（默认开启）。</summary>
    public bool IncludeIndexDependents { get; set; } = true;

    /// <summary>是否分析调用方传入的已安装项并把依赖根项目者加入「被依赖」分组（默认开启）。</summary>
    public bool IncludeInstalledDependents { get; set; } = true;

    /// <summary>是否把本次构建发现的依赖边写入反向索引（默认开启）。</summary>
    public bool RecordReverseEdges { get; set; } = true;

    /// <summary>使用的反向索引；为 null 时使用 <see cref="ModrinthDependencyIndex.Shared"/>。带文件路径的实例自动加载/保存。</summary>
    public ModrinthDependencyIndex? ReverseIndex { get; set; }
}
