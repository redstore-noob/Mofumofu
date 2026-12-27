using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;

using MofuCore.Download.Modrinth;

namespace MofuCore.Download.CurseForge;

/// <summary>CurseForge 资源分类常量（classId）与 Minecraft gameId。</summary>
public static class CurseForgeClassIds
{
    /// <summary>Minecraft 的 gameId。</summary>
    public const int MinecraftGameId = 432;

    public const int Mods = 6;
    public const int Modpacks = 4471;
    public const int ResourcePacks = 12;
    public const int Shaders = 6552;
    public const int Worlds = 17;
    public const int Customization = 4546;

    /// <summary>把资源类型名（与 Modrinth 的 project_type 同一套词汇）映射为 classId；未知类型抛 ArgumentException。</summary>
    public static int FromProjectType(string? projectType)
    {
        if (TryFromProjectType(projectType, out int classId)) return classId;
        throw new ArgumentException($"不支持的 CurseForge 资源类型：{projectType ?? "(null)"}。可用值：mod / modpack / resourcepack / shader / world / customization。", nameof(projectType));
    }

    public static bool TryFromProjectType(string? projectType, out int classId)
    {
        switch ((projectType ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "mod" or "mods": classId = Mods; return true;
            case "modpack" or "modpacks": classId = Modpacks; return true;
            case "resourcepack" or "resourcepacks" or "resource_pack" or "resource_packs" or "texturepack" or "texturepacks": classId = ResourcePacks; return true;
            case "shader" or "shaders" or "shaderpack" or "shaderpacks": classId = Shaders; return true;
            case "world" or "worlds": classId = Worlds; return true;
            case "customization": classId = Customization; return true;
            default: classId = 0; return false;
        }
    }

    /// <summary>classId → 与 Modrinth 一致的 project_type 词汇；未知 classId 返回 "unknown"。</summary>
    public static string ToProjectType(int classId) => classId switch
    {
        Mods => "mod",
        Modpacks => "modpack",
        ResourcePacks => "resourcepack",
        Shaders => "shader",
        Worlds => "world",
        Customization => "customization",
        _ => "unknown",
    };

    public static string ToTypeDisplay(int classId) => classId switch
    {
        Mods => "模组",
        Modpacks => "整合包",
        ResourcePacks => "资源包",
        Shaders => "光影",
        Worlds => "世界",
        Customization => "自定义",
        _ => "资源",
    };
}

/// <summary>CurseForge 搜索排序字段（数值与 API 的 ModsSearchSortField 枚举一致）。</summary>
public enum CurseForgeSortField
{
    Featured = 1,
    Popularity = 2,
    LastUpdated = 3,
    Name = 4,
    Author = 5,
    TotalDownloads = 6,
    Category = 7,
    GameVersion = 8,
    EarlyAccess = 9,
    FeaturedReleased = 10,
    ReleasedDate = 11,
    Rating = 12,
}

/// <summary>CurseForge 加载器枚举（数值与 API 的 ModLoaderType 一致）。</summary>
public enum CurseForgeModLoaderType
{
    Any = 0,
    Forge = 1,
    Cauldron = 2,
    LiteLoader = 3,
    Fabric = 4,
    Quilt = 5,
    NeoForge = 6,
}

/// <summary>CurseForge 文件发布类型（数值与 API 的 FileReleaseType 一致）。</summary>
public enum CurseForgeReleaseType
{
    Release = 1,
    Beta = 2,
    Alpha = 3,
}

/// <summary>CurseForge 文件依赖关系类型（数值与 API 的 FileRelationType 一致）。</summary>
public enum CurseForgeRelationType
{
    EmbeddedLibrary = 1,
    OptionalDependency = 2,
    RequiredDependency = 3,
    Tool = 4,
    Incompatible = 5,
    Include = 6,
}

/// <summary>加载器名称 ↔ CurseForge ModLoaderType 的映射。</summary>
public static class CurseForgeLoaders
{
    public static bool TryFromName(string? loader, out CurseForgeModLoaderType modLoader)
    {
        switch ((loader ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "any" or "": modLoader = CurseForgeModLoaderType.Any; return true;
            case "forge": modLoader = CurseForgeModLoaderType.Forge; return true;
            case "cauldron": modLoader = CurseForgeModLoaderType.Cauldron; return true;
            case "liteloader" or "lite": modLoader = CurseForgeModLoaderType.LiteLoader; return true;
            case "fabric": modLoader = CurseForgeModLoaderType.Fabric; return true;
            case "quilt": modLoader = CurseForgeModLoaderType.Quilt; return true;
            case "neoforge": modLoader = CurseForgeModLoaderType.NeoForge; return true;
            default: modLoader = CurseForgeModLoaderType.Any; return false;
        }
    }

    public static CurseForgeModLoaderType FromName(string? loader)
    {
        if (TryFromName(loader, out CurseForgeModLoaderType modLoader)) return modLoader;
        throw new ArgumentException($"不支持的 CurseForge 加载器：{loader ?? "(null)"}。可用值：forge / neoforge / fabric / quilt / liteloader / cauldron。", nameof(loader));
    }

    public static string ToName(int modLoaderType) => modLoaderType switch
    {
        0 => "any",
        1 => "forge",
        2 => "cauldron",
        3 => "liteloader",
        4 => "fabric",
        5 => "quilt",
        6 => "neoforge",
        _ => "unknown",
    };
}

/// <summary>CurseForge API 异常：HTTP 非 2xx 或网络/解析失败。403/401 在 Message 中给出明确的中文排查提示。</summary>
public sealed class CurseForgeApiException : InvalidOperationException
{
    public CurseForgeApiException(int? statusCode, string message, string? responseBody = null, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        ResponseBody = responseBody;
    }

    /// <summary>HTTP 状态码；网络失败/解析失败时为 null。</summary>
    public int? StatusCode { get; }

    /// <summary>响应体（截断前原始文本，可能为 null）。</summary>
    public string? ResponseBody { get; }

    /// <summary>服务端建议的重试等待时间（仅内部重试使用）。</summary>
    internal TimeSpan? RetryAfter { get; set; }

    public bool IsUnauthorized => StatusCode is 401 or 403;
}

/// <summary>CurseForge 分页信息。</summary>
public sealed class CurseForgePagination
{
    [JsonPropertyName("index")] public int Index { get; set; }
    [JsonPropertyName("pageSize")] public int PageSize { get; set; }
    [JsonPropertyName("resultCount")] public int ResultCount { get; set; }
    [JsonPropertyName("totalCount")] public long TotalCount { get; set; }
}

/// <summary>CurseForge 项目外链。</summary>
public sealed class CurseForgeLinks
{
    [JsonPropertyName("websiteUrl")] public string WebsiteUrl { get; set; } = string.Empty;
    [JsonPropertyName("wikiUrl")] public string WikiUrl { get; set; } = string.Empty;
    [JsonPropertyName("issuesUrl")] public string IssuesUrl { get; set; } = string.Empty;
    [JsonPropertyName("sourceUrl")] public string SourceUrl { get; set; } = string.Empty;
}

public sealed class CurseForgeAuthor
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("url")] public string Url { get; set; } = string.Empty;
}

public sealed class CurseForgeCategory
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("gameId")] public int GameId { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("slug")] public string Slug { get; set; } = string.Empty;
    [JsonPropertyName("url")] public string Url { get; set; } = string.Empty;
    [JsonPropertyName("iconUrl")] public string IconUrl { get; set; } = string.Empty;
    [JsonPropertyName("classId")] public int? ClassId { get; set; }
    [JsonPropertyName("parentCategoryId")] public int? ParentCategoryId { get; set; }
    [JsonPropertyName("displayIndex")] public int? DisplayIndex { get; set; }
}

/// <summary>项目图标/标志（API 的 logo 对象）。</summary>
public sealed class CurseForgeLogo
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("modId")] public int ModId { get; set; }
    [JsonPropertyName("title")] public string Title { get; set; } = string.Empty;
    [JsonPropertyName("description")] public string Description { get; set; } = string.Empty;
    [JsonPropertyName("thumbnailUrl")] public string ThumbnailUrl { get; set; } = string.Empty;
    [JsonPropertyName("url")] public string Url { get; set; } = string.Empty;
    [JsonPropertyName("slug")] public string Slug { get; set; } = string.Empty;
    [JsonIgnore] public string BestUrl => !string.IsNullOrWhiteSpace(Url) ? Url : ThumbnailUrl;
}

/// <summary>项目画廊截图（API 的 screenshots 项）。</summary>
public sealed class CurseForgeScreenshot
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("modId")] public int ModId { get; set; }
    [JsonPropertyName("title")] public string Title { get; set; } = string.Empty;
    [JsonPropertyName("description")] public string Description { get; set; } = string.Empty;
    [JsonPropertyName("thumbnailUrl")] public string ThumbnailUrl { get; set; } = string.Empty;
    [JsonPropertyName("url")] public string Url { get; set; } = string.Empty;
    [JsonPropertyName("slug")] public string Slug { get; set; } = string.Empty;
    [JsonPropertyName("created")] public string Created { get; set; } = string.Empty;
    [JsonPropertyName("displayOrder")] public int DisplayOrder { get; set; }

    /// <summary>优先原图，回退缩略图。</summary>
    [JsonIgnore] public string BestUrl => !string.IsNullOrWhiteSpace(Url) ? Url : ThumbnailUrl;
    [JsonIgnore] public string DisplayTitle => string.IsNullOrWhiteSpace(Title) ? "截图" : Title;
}

/// <summary>文件哈希（hashes 数组项）。algo：1=SHA-1、2=MD5、3=SHA-256、4=SHA-512。</summary>
public sealed class CurseForgeFileHash
{
    [JsonPropertyName("value")] public string Value { get; set; } = string.Empty;
    [JsonPropertyName("algo")] public int Algo { get; set; }
}

/// <summary>文件依赖（dependencies 数组项）。relationType 见 <see cref="CurseForgeRelationType"/>。</summary>
public sealed class CurseForgeFileRelation
{
    [JsonPropertyName("modId")] public int ModId { get; set; }
    [JsonPropertyName("relationType")] public int RelationType { get; set; }

    [JsonIgnore]
    public string RelationTypeName => RelationType switch
    {
        1 => "embedded",
        2 => "optional",
        3 => "required",
        4 => "tool",
        5 => "incompatible",
        6 => "include",
        _ => "unknown",
    };

    [JsonIgnore]
    public string RelationTypeDisplay => RelationType switch
    {
        1 => "内嵌库",
        2 => "可选依赖",
        3 => "必需依赖",
        4 => "工具",
        5 => "不兼容",
        6 => "包含",
        _ => "未知",
    };
}

/// <summary>latestFilesIndexes 项：按游戏版本/加载器索引最新文件。</summary>
public sealed class CurseForgeFileIndex
{
    [JsonPropertyName("gameVersion")] public string GameVersion { get; set; } = string.Empty;
    [JsonPropertyName("fileId")] public int FileId { get; set; }
    [JsonPropertyName("filename")] public string Filename { get; set; } = string.Empty;
    [JsonPropertyName("releaseType")] public int ReleaseType { get; set; }
    [JsonPropertyName("gameVersionTypeId")] public int? GameVersionTypeId { get; set; }
    [JsonPropertyName("modLoader")] public int ModLoader { get; set; }

    [JsonIgnore] public string LoaderName => CurseForgeLoaders.ToName(ModLoader);
}

/// <summary>CurseForge 文件（files 接口返回项）。</summary>
public sealed class CurseForgeFile
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("gameId")] public int GameId { get; set; }
    [JsonPropertyName("modId")] public int ModId { get; set; }
    [JsonPropertyName("isAvailable")] public bool IsAvailable { get; set; }
    [JsonPropertyName("displayName")] public string DisplayName { get; set; } = string.Empty;
    [JsonPropertyName("fileName")] public string FileName { get; set; } = string.Empty;
    [JsonPropertyName("releaseType")] public int ReleaseType { get; set; }
    [JsonPropertyName("fileStatus")] public int FileStatus { get; set; }
    [JsonPropertyName("hashes")] public List<CurseForgeFileHash> Hashes { get; set; } = [];
    [JsonPropertyName("fileDate")] public string FileDate { get; set; } = string.Empty;
    [JsonPropertyName("fileLength")] public long FileLength { get; set; }
    [JsonPropertyName("downloadCount")] public long DownloadCount { get; set; }
    [JsonPropertyName("fileSizeOnDisk")] public long? FileSizeOnDisk { get; set; }
    [JsonPropertyName("downloadUrl")] public string? DownloadUrl { get; set; }
    [JsonPropertyName("gameVersions")] public List<string> GameVersions { get; set; } = [];
    [JsonPropertyName("dependencies")] public List<CurseForgeFileRelation> Dependencies { get; set; } = [];
    [JsonPropertyName("isServerPack")] public bool? IsServerPack { get; set; }
    [JsonPropertyName("serverPackFileId")] public int? ServerPackFileId { get; set; }
    [JsonPropertyName("fileFingerprint")] public long FileFingerprint { get; set; }

    /// <summary>release / beta / alpha / unknown。</summary>
    [JsonIgnore] public string ReleaseTypeName => ReleaseType switch { 1 => "release", 2 => "beta", 3 => "alpha", _ => "unknown" };

    [JsonIgnore] public string ReleaseTypeDisplay => ReleaseType switch { 1 => "正式版", 2 => "测试版", 3 => "内测版", _ => "未知" };

    /// <summary>yyyy-MM-dd（解析失败原样返回）。</summary>
    [JsonIgnore]
    public string DateDisplay => DateTimeOffset.TryParse(FileDate, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset parsed)
        ? parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
        : FileDate;

    [JsonIgnore]
    public string SizeDisplay => FileLength switch
    {
        >= 1048576 => $"{FileLength / 1048576.0:0.0} MB",
        >= 1024 => $"{FileLength / 1024.0:0} KB",
        _ => $"{FileLength} B",
    };

    [JsonIgnore] public string Sha1 => HashOf(1);
    [JsonIgnore] public string Md5 => HashOf(2);
    [JsonIgnore] public string Sha256 => HashOf(3);
    [JsonIgnore] public string Sha512 => HashOf(4);

    [JsonIgnore] public string DisplayTitle => !string.IsNullOrWhiteSpace(DisplayName) ? DisplayName : FileName;

    private string HashOf(int algo)
    {
        if (Hashes is null) return string.Empty;
        foreach (CurseForgeFileHash hash in Hashes)
        {
            if (hash is not null && hash.Algo == algo && !string.IsNullOrWhiteSpace(hash.Value)) return hash.Value.Trim().ToLowerInvariant();
        }
        return string.Empty;
    }
}

/// <summary>
/// CurseForge 项目（mod / modpack / resourcepack / shader …）。
/// 同时提供与 Modrinth 模型对齐的别名（ProjectId/Title/Description/IconUrl/Downloads/ProjectType/WebUrl/CoverImageUrl…），
/// 便于 UI 用同一套卡片/详情布局消费两个来源。
/// </summary>
public sealed class CurseForgeProject
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("gameId")] public int GameId { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("slug")] public string Slug { get; set; } = string.Empty;
    [JsonPropertyName("links")] public CurseForgeLinks Links { get; set; } = new();
    [JsonPropertyName("summary")] public string Summary { get; set; } = string.Empty;
    [JsonPropertyName("status")] public int Status { get; set; }
    [JsonPropertyName("downloadCount")] public long DownloadCount { get; set; }
    [JsonPropertyName("isFeatured")] public bool IsFeatured { get; set; }
    [JsonPropertyName("primaryCategoryId")] public int PrimaryCategoryId { get; set; }
    [JsonPropertyName("categories")] public List<CurseForgeCategory> Categories { get; set; } = [];
    [JsonPropertyName("classId")] public int ClassId { get; set; }
    [JsonPropertyName("authors")] public List<CurseForgeAuthor> Authors { get; set; } = [];
    [JsonPropertyName("logo")] public CurseForgeLogo? Logo { get; set; }
    [JsonPropertyName("screenshots")] public List<CurseForgeScreenshot> Screenshots { get; set; } = [];
    [JsonPropertyName("mainFileId")] public int MainFileId { get; set; }
    [JsonPropertyName("latestFiles")] public List<CurseForgeFile> LatestFiles { get; set; } = [];
    [JsonPropertyName("latestFilesIndexes")] public List<CurseForgeFileIndex> LatestFilesIndexes { get; set; } = [];
    [JsonPropertyName("dateCreated")] public string DateCreated { get; set; } = string.Empty;
    [JsonPropertyName("dateModified")] public string DateModified { get; set; } = string.Empty;
    [JsonPropertyName("dateReleased")] public string DateReleased { get; set; } = string.Empty;
    [JsonPropertyName("allowModDistribution")] public bool? AllowModDistribution { get; set; }
    [JsonPropertyName("gamePopularityRank")] public int GamePopularityRank { get; set; }
    [JsonPropertyName("isAvailable")] public bool IsAvailable { get; set; }
    [JsonPropertyName("thumbsUpCount")] public int ThumbsUpCount { get; set; }
    [JsonPropertyName("rating")] public double? Rating { get; set; }

    // ---- 与 Modrinth 模型对齐的公共形状（只读别名） ----

    [JsonIgnore] public string ProjectId => Id.ToString(CultureInfo.InvariantCulture);
    [JsonIgnore] public string Title => Name;
    [JsonIgnore] public string Description => Summary;
    [JsonIgnore] public string IconUrl => Logo?.BestUrl ?? string.Empty;
    [JsonIgnore] public long Downloads => DownloadCount;
    [JsonIgnore] public string ProjectType => CurseForgeClassIds.ToProjectType(ClassId);
    [JsonIgnore] public string TypeDisplay => CurseForgeClassIds.ToTypeDisplay(ClassId);

    /// <summary>站点地址：优先 API 的 links.websiteUrl，否则按 classId + slug 拼出。</summary>
    [JsonIgnore]
    public string WebUrl
    {
        get
        {
            string website = (Links?.WebsiteUrl ?? string.Empty).Trim();
            if (website.Length > 0) return website;
            string segment = ClassId switch
            {
                CurseForgeClassIds.Mods => "mc-mods",
                CurseForgeClassIds.Modpacks => "modpacks",
                CurseForgeClassIds.ResourcePacks => "texture-packs",
                CurseForgeClassIds.Shaders => "shaders",
                CurseForgeClassIds.Worlds => "worlds",
                CurseForgeClassIds.Customization => "customization",
                _ => "mc-mods",
            };
            return $"https://www.curseforge.com/minecraft/{segment}/{Slug}";
        }
    }

    [JsonIgnore] public string SourceUrl => Links?.SourceUrl ?? string.Empty;
    [JsonIgnore] public string IssuesUrl => Links?.IssuesUrl ?? string.Empty;
    [JsonIgnore] public string WikiUrl => Links?.WikiUrl ?? string.Empty;

    /// <summary>曲库：按 displayOrder 升序（稳定）。</summary>
    [JsonIgnore] public IReadOnlyList<CurseForgeScreenshot> Gallery => Screenshots;
    [JsonIgnore] public bool HasGallery => Screenshots.Count > 0;

    /// <summary>详情页头图：第一张画廊原图，回退图标。</summary>
    [JsonIgnore]
    public string CoverImageUrl
    {
        get
        {
            CurseForgeScreenshot? first = Screenshots.FirstOrDefault();
            if (first is not null && !string.IsNullOrWhiteSpace(first.BestUrl)) return first.BestUrl;
            return IconUrl;
        }
    }

    [JsonIgnore] public string AuthorsDisplay => string.Join(", ", Authors.Select(author => author.Name).Where(name => !string.IsNullOrWhiteSpace(name)));
    [JsonIgnore] public string CategoriesDisplay => string.Join(" · ", Categories.Select(category => category.Name).Where(name => !string.IsNullOrWhiteSpace(name)));

    [JsonIgnore] public string DownloadsDisplay => Downloads switch
    {
        >= 1_000_000 => $"{Downloads / 1_000_000.0:0.0}M 下载",
        >= 1_000 => $"{Downloads / 1_000.0:0.0}K 下载",
        _ => $"{Downloads} 下载",
    };

    [JsonIgnore] public string DatePublished => !string.IsNullOrWhiteSpace(DateReleased) ? DateReleased : DateCreated;
    [JsonIgnore] public string DateUpdated => DateModified;

    /// <summary>
    /// 由 latestFilesIndexes 汇总出的游戏版本列表（项目对象本身不带该字段）；
    /// 没有索引时回退 latestFiles[].gameVersions，并剔除其中的加载器标签（Fabric/Forge/NeoForge/Quilt…）。
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<string> GameVersions => LatestFilesIndexes.Count > 0
        ? LatestFilesIndexes.Select(index => index.GameVersion).Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
        : LatestFiles.SelectMany(file => file.GameVersions).Where(value => !string.IsNullOrWhiteSpace(value) && !IsLoaderTag(value)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static bool IsLoaderTag(string value) => value.Trim().ToLowerInvariant() is "forge" or "neoforge" or "fabric" or "quilt" or "liteloader" or "cauldron" or "any";

    /// <summary>由 latestFilesIndexes 汇总出的加载器名称列表（fabric/forge/neoforge/quilt…；0=Any 不计入）。</summary>
    [JsonIgnore]
    public IReadOnlyList<string> Loaders => LatestFilesIndexes
        .Where(index => index.ModLoader > 0)
        .Select(index => index.LoaderName)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    [JsonIgnore] public bool DistributionRestricted => AllowModDistribution == false;

    [JsonIgnore] public CurseForgeFile? PrimaryFile => LatestFiles.FirstOrDefault(file => file.Id == MainFileId) ?? LatestFiles.FirstOrDefault();
}

/// <summary>项目详情页数据集合：项目 + 描述 HTML + 画廊（有序截图）+ 文件列表 + 非致命警告。</summary>
public sealed class CurseForgeProjectDetails
{
    public CurseForgeProject Project { get; init; } = new();

    /// <summary>GET /v1/mods/{modId}/description 返回的 HTML 正文；读取失败时为空串并写入 Warnings。</summary>
    public string DescriptionHtml { get; init; } = string.Empty;

    /// <summary>画廊截图，已按 displayOrder 升序。</summary>
    public IReadOnlyList<CurseForgeScreenshot> Gallery { get; init; } = [];

    /// <summary>文件列表（默认取第一页 50 个，按 API 返回顺序，通常最新在前）；读取失败时为空并写入 Warnings。</summary>
    public IReadOnlyList<CurseForgeFile> Files { get; init; } = [];

    public IReadOnlyList<string> Warnings { get; init; } = [];

    [JsonIgnore] public int ProjectId => Project.Id;
    [JsonIgnore] public string Title => Project.Title;
    [JsonIgnore] public bool HasDescription => !string.IsNullOrWhiteSpace(DescriptionHtml);
    [JsonIgnore] public bool HasGallery => Gallery.Count > 0;
    [JsonIgnore] public CurseForgeFile? PrimaryFile => Files.FirstOrDefault(file => file.Id == Project.MainFileId) ?? Files.FirstOrDefault();
}

/// <summary>文件更新日志（HTML）。</summary>
public sealed class CurseForgeFileChangelog
{
    public int ModId { get; init; }
    public int FileId { get; init; }
    public string Html { get; init; } = string.Empty;
    public bool HasChangelog => !string.IsNullOrWhiteSpace(Html);
}

/// <summary>下载地址解析结果：<see cref="CurseForgeCatalog.ResolveDownloadAsync"/> 的返回值，不因 403/404 抛异常。</summary>
public sealed class CurseForgeDownloadResult
{
    public bool IsAvailable { get; init; }
    public string? Url { get; init; }
    public CurseForgeFile? File { get; init; }

    /// <summary>导致不可用的 HTTP 状态码（如 403=作者禁止分发/无权限，404=文件不存在）；可用时为 null。</summary>
    public int? StatusCode { get; init; }

    /// <summary>不可用原因（可直接展示给用户）。</summary>
    public string? Reason { get; init; }
}

/// <summary>搜索条件。ResourceType 与 Modrinth 的 project_type 同一套词汇（mod / modpack / resourcepack / shader）。</summary>
public sealed class CurseForgeSearchQuery
{
    /// <summary>资源类型：mod（默认）/ modpack / resourcepack / shader / world / customization；也可用 <see cref="ClassId"/> 直接指定。</summary>
    public string ResourceType { get; set; } = "mod";

    /// <summary>直接指定 classId；非空时覆盖 ResourceType。</summary>
    public int? ClassId { get; set; }

    /// <summary>搜索关键字（名称/作者）。</summary>
    public string? SearchFilter { get; set; }

    /// <summary>游戏版本（如 "1.21.1"）。</summary>
    public string? GameVersion { get; set; }

    /// <summary>加载器名称（fabric / forge / neoforge / quilt …）；提供时必须同时提供 <see cref="GameVersion"/>。</summary>
    public string? Loader { get; set; }

    /// <summary>直接指定 ModLoaderType 枚举数值；非空时覆盖 Loader。</summary>
    public CurseForgeModLoaderType? ModLoaderType { get; set; }

    public int? CategoryId { get; set; }

    /// <summary>按 slug 精确查询（配合 classId 唯一确定项目，结果通常只有一条）。</summary>
    public string? Slug { get; set; }

    public CurseForgeSortField SortField { get; set; } = CurseForgeSortField.Popularity;

    public bool Descending { get; set; } = true;

    /// <summary>从 0 开始的偏移；index + pageSize 不得超过 10000。</summary>
    public int Index { get; set; }

    /// <summary>每页条数，1..50（API 默认/最大值 50）。</summary>
    public int PageSize { get; set; } = 20;
}

public sealed class CurseForgeSearchResult
{
    public IReadOnlyList<CurseForgeProject> Items { get; init; } = [];
    public int Index { get; init; }
    public int PageSize { get; init; }
    public int ResultCount { get; init; }
    public long TotalCount { get; init; }
    public bool HasMore => (long)Index + ResultCount < TotalCount;
}

/// <summary>
/// CurseForge 目录客户端（api.curseforge.com/v1）：搜索、项目详情（描述 HTML / 截图画廊 / 外链）、
/// 文件列表与更新日志、下载地址解析。API Key 由调用方传入（Launcher 的 LocalSettings.Current.CurseForgeApiKey），本类不读写配置、不内置 Key。
/// <para>
/// 错误语义：构造时 Key 为空抛 <see cref="ArgumentException"/>；HTTP 非 2xx 抛 <see cref="CurseForgeApiException"/>
/// （401/403/429 有明确中文提示，StatusCode 可判定）；404 在单项目/单文件/下载地址查询返回 null（列表返回空），
/// <see cref="ResolveDownloadAsync"/> 把 403/404 转成 <see cref="CurseForgeDownloadResult"/>{IsAvailable=false, Reason}；
/// 网络失败抛 <see cref="CurseForgeApiException"/>（StatusCode=null）。
/// </para>
/// </summary>
public sealed class CurseForgeCatalog
{
    public const string OfficialApiRoot = "https://api.curseforge.com/v1";
    public const int MinecraftGameId = CurseForgeClassIds.MinecraftGameId;
    public const int MaxPageSize = 50;
    private const int MaxResponseSnippet = 240;

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly string _apiKey;
    private readonly string _apiRoot;
    private readonly HttpClient _http;

    /// <summary>创建目录客户端。<paramref name="apiKey"/> 为空抛 <see cref="ArgumentException"/>；测试可注入 <paramref name="httpClient"/> 与 <paramref name="apiRoot"/>。</summary>
    public CurseForgeCatalog(string apiKey, HttpClient? httpClient = null, string? apiRoot = null)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new ArgumentException("CurseForge API Key 未配置。请在「设置 → 下载」填写 CurseForge API Key 后重试。", nameof(apiKey));
        }
        _apiKey = apiKey.Trim();
        _apiRoot = (string.IsNullOrWhiteSpace(apiRoot) ? OfficialApiRoot : apiRoot.Trim()).TrimEnd('/');
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
    }

    public string ApiRoot => _apiRoot;

    public static bool IsConfigured(string? apiKey) => !string.IsNullOrWhiteSpace(apiKey);

    // ---------- 搜索 ----------

    /// <summary>搜索资源。示例：SearchAsync(new CurseForgeSearchQuery { ResourceType = "modpack", SearchFilter = "sky", SortField = CurseForgeSortField.TotalDownloads })。</summary>
    public async Task<CurseForgeSearchResult> SearchAsync(CurseForgeSearchQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        string path = BuildSearchPath(query);
        using JsonDocument? document = await SendAsync(HttpMethod.Get, path, cancellationToken, "搜索").ConfigureAwait(false);
        if (document is null) return new CurseForgeSearchResult { Index = query.Index, PageSize = Math.Clamp(query.PageSize, 1, MaxPageSize) };
        ListEnvelope<CurseForgeProject>? envelope = Deserialize<ListEnvelope<CurseForgeProject>>(document);
        List<CurseForgeProject> items = envelope?.Data ?? [];
        items.RemoveAll(project => project is null);
        foreach (CurseForgeProject project in items) NormalizeProject(project);
        CurseForgePagination? pagination = envelope?.Pagination;
        return new CurseForgeSearchResult
        {
            Items = items,
            Index = pagination?.Index ?? query.Index,
            PageSize = pagination?.PageSize ?? Math.Clamp(query.PageSize, 1, MaxPageSize),
            ResultCount = pagination?.ResultCount ?? items.Count,
            TotalCount = pagination?.TotalCount ?? items.Count,
        };
    }

    /// <summary>搜索便捷重载。resourceType：mod / modpack / resourcepack / shader；loader 需同时给 gameVersion。</summary>
    public Task<CurseForgeSearchResult> SearchAsync(
        string searchFilter,
        string resourceType = "mod",
        string? gameVersion = null,
        string? loader = null,
        int pageSize = 20,
        int index = 0,
        CurseForgeSortField sortField = CurseForgeSortField.Popularity,
        bool descending = true,
        CancellationToken cancellationToken = default)
        => SearchAsync(new CurseForgeSearchQuery
        {
            ResourceType = resourceType,
            SearchFilter = searchFilter,
            GameVersion = gameVersion,
            Loader = loader,
            PageSize = pageSize,
            Index = index,
            SortField = sortField,
            Descending = descending,
        }, cancellationToken);

    private static string BuildSearchPath(CurseForgeSearchQuery query)
    {
        int classId = query.ClassId ?? CurseForgeClassIds.FromProjectType(query.ResourceType);
        if (classId <= 0) throw new ArgumentException("ClassId 必须为正整数。", nameof(query));

        List<string> parts =
        [
            "gameId=" + MinecraftGameId.ToString(CultureInfo.InvariantCulture),
            "classId=" + classId.ToString(CultureInfo.InvariantCulture),
            "index=" + Math.Max(0, query.Index).ToString(CultureInfo.InvariantCulture),
            "pageSize=" + Math.Clamp(query.PageSize, 1, MaxPageSize).ToString(CultureInfo.InvariantCulture),
            "sortField=" + ((int)query.SortField).ToString(CultureInfo.InvariantCulture),
            "sortOrder=" + (query.Descending ? "desc" : "asc"),
        ];

        void Add(string key, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            parts.Add(key + "=" + Uri.EscapeDataString(value.Trim()));
        }

        Add("searchFilter", query.SearchFilter);
        Add("slug", query.Slug);
        Add("gameVersion", query.GameVersion);
        if (query.ModLoaderType is { } explicitLoader)
        {
            if (explicitLoader != CurseForgeModLoaderType.Any) parts.Add("modLoaderType=" + ((int)explicitLoader).ToString(CultureInfo.InvariantCulture));
        }
        else if (!string.IsNullOrWhiteSpace(query.Loader))
        {
            if (string.IsNullOrWhiteSpace(query.GameVersion))
            {
                throw new ArgumentException("按加载器过滤时必须同时指定 GameVersion（CurseForge API 要求 modLoaderType 与 gameVersion 搭配使用）。", nameof(query));
            }
            CurseForgeModLoaderType loader = CurseForgeLoaders.FromName(query.Loader);
            if (loader != CurseForgeModLoaderType.Any) parts.Add("modLoaderType=" + ((int)loader).ToString(CultureInfo.InvariantCulture));
        }
        if (query.CategoryId is { } categoryId && categoryId > 0) parts.Add("categoryId=" + categoryId.ToString(CultureInfo.InvariantCulture));

        return "/mods/search?" + string.Join("&", parts);
    }

    // ---------- 项目 ----------

    /// <summary>GET /v1/mods/{modId}。404 返回 null；403/401/网络错误抛 <see cref="CurseForgeApiException"/>。</summary>
    public async Task<CurseForgeProject?> GetProjectAsync(int modId, CancellationToken cancellationToken = default)
    {
        if (modId <= 0) throw new ArgumentOutOfRangeException(nameof(modId), "modId 必须为正整数。");
        using JsonDocument? document = await SendAsync(HttpMethod.Get, "/mods/" + modId.ToString(CultureInfo.InvariantCulture), cancellationToken, "项目详情").ConfigureAwait(false);
        if (document is null) return null;
        DataEnvelope<CurseForgeProject>? envelope = Deserialize<DataEnvelope<CurseForgeProject>>(document);
        CurseForgeProject? project = envelope?.Data;
        if (project is null) return null;
        NormalizeProject(project);
        return project;
    }

    /// <summary>
    /// 详情页一站式加载：项目 + 描述 HTML + 画廊 + 文件列表。项目 404 返回 null；描述/文件读取失败只写入 Warnings 并保留项目。
    /// </summary>
    public async Task<CurseForgeProjectDetails?> GetProjectDetailsAsync(int modId, CancellationToken cancellationToken = default)
    {
        CurseForgeProject? project = await GetProjectAsync(modId, cancellationToken).ConfigureAwait(false);
        if (project is null) return null;

        List<string> warnings = [];
        string descriptionHtml = string.Empty;
        try
        {
            descriptionHtml = await GetDescriptionHtmlAsync(modId, cancellationToken).ConfigureAwait(false) ?? string.Empty;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            warnings.Add("读取项目描述失败：" + e.Message);
        }

        List<CurseForgeFile> files = [];
        try
        {
            IReadOnlyList<CurseForgeFile> fetched = await GetFilesAsync(modId, pageSize: MaxPageSize, cancellationToken: cancellationToken).ConfigureAwait(false);
            files.AddRange(fetched);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            warnings.Add("读取文件列表失败：" + e.Message);
        }

        return new CurseForgeProjectDetails
        {
            Project = project,
            DescriptionHtml = descriptionHtml,
            Gallery = project.Gallery,
            Files = files.AsReadOnly(),
            Warnings = warnings.AsReadOnly(),
        };
    }

    private async Task<string?> GetDescriptionHtmlAsync(int modId, CancellationToken cancellationToken)
    {
        using JsonDocument? document = await SendAsync(HttpMethod.Get, "/mods/" + modId.ToString(CultureInfo.InvariantCulture) + "/description", cancellationToken, "项目描述").ConfigureAwait(false);
        if (document is null) return null;
        StringEnvelope? envelope = Deserialize<StringEnvelope>(document);
        return envelope?.Data;
    }

    // ---------- 文件 / 更新日志 ----------

    /// <summary>
    /// GET /v1/mods/{modId}/files。可按游戏版本 + 加载器过滤（loader 需同时给 gameVersion）；返回该页文件（API 默认按时间倒序）。404 返回空列表。
    /// </summary>
    public async Task<IReadOnlyList<CurseForgeFile>> GetFilesAsync(
        int modId,
        string? gameVersion = null,
        string? loader = null,
        int pageSize = MaxPageSize,
        int index = 0,
        CancellationToken cancellationToken = default)
    {
        if (modId <= 0) throw new ArgumentOutOfRangeException(nameof(modId), "modId 必须为正整数。");
        List<string> parts =
        [
            "index=" + Math.Max(0, index).ToString(CultureInfo.InvariantCulture),
            "pageSize=" + Math.Clamp(pageSize, 1, MaxPageSize).ToString(CultureInfo.InvariantCulture),
        ];
        if (!string.IsNullOrWhiteSpace(gameVersion)) parts.Add("gameVersion=" + Uri.EscapeDataString(gameVersion.Trim()));
        if (!string.IsNullOrWhiteSpace(loader))
        {
            if (string.IsNullOrWhiteSpace(gameVersion))
            {
                throw new ArgumentException("按加载器过滤文件时必须同时指定 gameVersion（CurseForge API 要求 modLoaderType 与 gameVersion 搭配使用）。", nameof(loader));
            }
            CurseForgeModLoaderType modLoader = CurseForgeLoaders.FromName(loader);
            if (modLoader != CurseForgeModLoaderType.Any) parts.Add("modLoaderType=" + ((int)modLoader).ToString(CultureInfo.InvariantCulture));
        }

        string path = "/mods/" + modId.ToString(CultureInfo.InvariantCulture) + "/files?" + string.Join("&", parts);
        using JsonDocument? document = await SendAsync(HttpMethod.Get, path, cancellationToken, "文件列表").ConfigureAwait(false);
        if (document is null) return [];
        ListEnvelope<CurseForgeFile>? envelope = Deserialize<ListEnvelope<CurseForgeFile>>(document);
        List<CurseForgeFile> files = envelope?.Data ?? [];
        files.RemoveAll(file => file is null);
        foreach (CurseForgeFile file in files) NormalizeFile(file);
        return files.AsReadOnly();
    }

    /// <summary>GET /v1/mods/{modId}/files/{fileId}。404 返回 null。</summary>
    public async Task<CurseForgeFile?> GetFileAsync(int modId, int fileId, CancellationToken cancellationToken = default)
    {
        ValidateIds(modId, fileId);
        using JsonDocument? document = await SendAsync(HttpMethod.Get, $"/mods/{modId}/files/{fileId}", cancellationToken, "文件详情").ConfigureAwait(false);
        if (document is null) return null;
        DataEnvelope<CurseForgeFile>? envelope = Deserialize<DataEnvelope<CurseForgeFile>>(document);
        CurseForgeFile? file = envelope?.Data;
        if (file is null) return null;
        NormalizeFile(file);
        return file;
    }

    /// <summary>GET /v1/mods/{modId}/files/{fileId}/changelog。返回 HTML；文件不存在（404）返回 null；文件存在但无日志时 Html 为空串。</summary>
    public async Task<CurseForgeFileChangelog?> GetFileChangelogAsync(int modId, int fileId, CancellationToken cancellationToken = default)
    {
        ValidateIds(modId, fileId);
        using JsonDocument? document = await SendAsync(HttpMethod.Get, $"/mods/{modId}/files/{fileId}/changelog", cancellationToken, "更新日志").ConfigureAwait(false);
        if (document is null) return null;
        StringEnvelope? envelope = Deserialize<StringEnvelope>(document);
        return new CurseForgeFileChangelog { ModId = modId, FileId = fileId, Html = envelope?.Data ?? string.Empty };
    }

    // ---------- 下载地址 ----------

    /// <summary>
    /// GET /v1/mods/{modId}/files/{fileId}/download-url。
    /// 返回经 HTTPS 校验的下载地址；404/无地址/地址不被允许时返回 null；403 抛 <see cref="CurseForgeApiException"/>（可能是 Key 无效或作者未允许分发）。
    /// 想在作者禁止分发时优雅降级，请用 <see cref="ResolveDownloadAsync"/>。
    /// </summary>
    public async Task<string?> GetDownloadUrlAsync(int modId, int fileId, CancellationToken cancellationToken = default)
    {
        ValidateIds(modId, fileId);
        using JsonDocument? document = await SendAsync(HttpMethod.Get, $"/mods/{modId}/files/{fileId}/download-url", cancellationToken, "下载地址").ConfigureAwait(false);
        if (document is null) return null;
        StringEnvelope? envelope = Deserialize<StringEnvelope>(document);
        return NormalizeDownloadUrl(envelope?.Data);
    }

    /// <summary>
    /// 尽力解析可下载地址：先取文件元数据，若其自带允许的 downloadUrl 直接用；否则调用 download-url 接口。
    /// 403（作者禁止第三方分发 / Key 无权限）与 404 不抛异常，返回 <see cref="CurseForgeDownloadResult"/>{IsAvailable=false, StatusCode, Reason}；网络/5xx 仍抛。
    /// </summary>
    public async Task<CurseForgeDownloadResult> ResolveDownloadAsync(int modId, int fileId, CancellationToken cancellationToken = default)
    {
        ValidateIds(modId, fileId);
        CurseForgeFile? file;
        try
        {
            file = await GetFileAsync(modId, fileId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (CurseForgeApiException e) when (e.StatusCode is 403 or 404)
        {
            return new CurseForgeDownloadResult
            {
                IsAvailable = false,
                StatusCode = e.StatusCode,
                Reason = e.StatusCode == 403 ? "无法读取文件信息：API Key 无效/无权限，或作者限制了该文件的访问。" : "文件不存在（可能已删除）。",
            };
        }

        if (file is null)
        {
            return new CurseForgeDownloadResult { IsAvailable = false, StatusCode = 404, Reason = "文件不存在（可能已删除）。" };
        }

        string? direct = NormalizeDownloadUrl(file.DownloadUrl);
        if (direct is not null)
        {
            return new CurseForgeDownloadResult { IsAvailable = true, Url = direct, File = file };
        }

        try
        {
            string? resolved = await GetDownloadUrlAsync(modId, fileId, cancellationToken).ConfigureAwait(false);
            if (resolved is not null)
            {
                return new CurseForgeDownloadResult { IsAvailable = true, Url = resolved, File = file };
            }
            return new CurseForgeDownloadResult
            {
                IsAvailable = false,
                File = file,
                Reason = "CurseForge 未返回可用下载地址：作者可能未允许第三方分发（allowModDistribution=false），或该文件已不可用。",
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (CurseForgeApiException e) when (e.StatusCode is 403 or 404)
        {
            return new CurseForgeDownloadResult
            {
                IsAvailable = false,
                File = file,
                StatusCode = e.StatusCode,
                Reason = e.StatusCode == 403
                    ? "作者未允许第三方分发该文件（allowModDistribution=false），或当前 API Key 无权解析下载地址。"
                    : "下载地址不存在。",
            };
        }
    }

    // ---------- HTTP / 解析 / 规范化 ----------

    private static void ValidateIds(int modId, int fileId)
    {
        if (modId <= 0) throw new ArgumentOutOfRangeException(nameof(modId), "modId 必须为正整数。");
        if (fileId <= 0) throw new ArgumentOutOfRangeException(nameof(fileId), "fileId 必须为正整数。");
    }

    private static string? NormalizeDownloadUrl(string? value)
    {
        string trimmed = (value ?? string.Empty).Trim();
        if (trimmed.Length == 0) return null;
        return ModrinthApiClient.IsAllowedDownloadUrl(trimmed) ? trimmed : null;
    }

    private const int MaxApiAttempts = 3;
    private static readonly TimeSpan BaseRetryDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(5);

    /// <summary>
    /// 官方端点遇到限流、服务端故障、网络/超时或损坏响应时有限重试，并遵循下载源的 CurseForge API 镜像策略切换候选。
    /// 只有官方 404 是权威“无数据”；镜像的 404/业务错误或损坏响应绝不当作官方结论，也不会清除缓存以外的业务状态。
    /// 自定义 API 根（测试或显式覆盖）只直连该根，保持原有错误语义。
    /// </summary>
    private async Task<JsonDocument?> SendAsync(HttpMethod method, string relativePath, CancellationToken cancellationToken, string purpose)
    {
        if (!string.Equals(_apiRoot, OfficialApiRoot, StringComparison.OrdinalIgnoreCase))
        {
            return await SendToRootAsync(_apiRoot, retryTransient: false, method, relativePath, cancellationToken, purpose).ConfigureAwait(false);
        }

        IReadOnlyList<string> roots = ModrinthApiClient.ResolveCurseForgeApiRoots(_apiRoot);
        CurseForgeApiException? officialFailure = null;
        foreach (string root in roots)
        {
            bool usingMirror = !string.Equals(root, _apiRoot, StringComparison.OrdinalIgnoreCase);
            try
            {
                JsonDocument? document = await SendToRootAsync(root, retryTransient: true, method, relativePath, cancellationToken, purpose).ConfigureAwait(false);
                if (usingMirror && document is null) continue;
                ModrinthApiClient.RecordCurseForgeSuccess(usingMirror);
                return document;
            }
            catch (CurseForgeApiException error) when (usingMirror || IsRetryableFailure(error))
            {
                if (usingMirror)
                {
                    // 镜像的业务拒绝、404、损坏响应与瞬时故障均不能代表官方；继续尝试官方候选。
                    if (officialFailure is not null) throw officialFailure;
                    continue;
                }
                // 官方瞬时失败：保留为最终错误；若启用了镜像则继续尝试镜像。
                officialFailure = error;
            }
        }
        if (officialFailure is not null) throw officialFailure;
        return null;
    }

    private async Task<JsonDocument?> SendToRootAsync(string apiRoot, bool retryTransient, HttpMethod method, string relativePath, CancellationToken cancellationToken, string purpose)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                using HttpRequestMessage request = new(method, apiRoot + relativePath);
                request.Headers.TryAddWithoutValidation("x-api-key", _apiKey);
                request.Headers.TryAddWithoutValidation("Accept", "application/json");

                HttpResponseMessage response;
                try
                {
                    response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or TimeoutException)
                {
                    throw new CurseForgeApiException(null, $"CurseForge API 请求失败（{purpose}）：{e.Message}。请检查网络连接或代理后重试。", null, e);
                }

                using (response)
                {
                    string body;
                    try
                    {
                        body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception e) when (e is HttpRequestException or IOException or TaskCanceledException or TimeoutException)
                    {
                        throw new CurseForgeApiException(null, $"CurseForge 响应读取失败（{purpose}）：{e.Message}", null, e);
                    }

                    int status = (int)response.StatusCode;
                    if (response.IsSuccessStatusCode)
                    {
                        if (string.IsNullOrWhiteSpace(body)) return null;
                        try
                        {
                            return JsonDocument.Parse(body);
                        }
                        catch (JsonException e)
                        {
                            throw new CurseForgeApiException(status, $"CurseForge 响应解析失败（{purpose}）：{e.Message}", body, e);
                        }
                    }
                    if (response.StatusCode == HttpStatusCode.NotFound) return null;
                    CurseForgeApiException failure = CreateStatusException(status, body, purpose);
                    if (IsRetryableStatus(status)) failure.RetryAfter = GetRetryAfter(response);
                    throw failure;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
            {
                CurseForgeApiException timeout = new(null, $"CurseForge API 请求超时（{purpose}）：{e.Message}。请检查网络连接或代理后重试。", null, e);
                if (!retryTransient || attempt >= MaxApiAttempts) throw timeout;
                await Task.Delay(GetBackoff(attempt), cancellationToken).ConfigureAwait(false);
            }
            catch (CurseForgeApiException e) when (retryTransient && IsRetryableFailure(e) && attempt < MaxApiAttempts)
            {
                await Task.Delay(e.RetryAfter ?? GetBackoff(attempt), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static bool IsRetryableStatus(int status) => status is 408 or 429 || status >= 500;

    private static bool IsRetryableFailure(CurseForgeApiException error)
        => error.InnerException is JsonException || (error.StatusCode is int status && IsRetryableStatus(status)) || error.StatusCode is null;

    private static TimeSpan GetBackoff(int attempt)
        => TimeSpan.FromMilliseconds(BaseRetryDelay.TotalMilliseconds * (1 << (attempt - 1)));

    private static TimeSpan? GetRetryAfter(HttpResponseMessage response)
    {
        TimeSpan? requested = response.Headers.RetryAfter?.Delta;
        if (requested is null && response.Headers.RetryAfter?.Date is { } date) requested = date - DateTimeOffset.UtcNow;
        if (requested is not { } wait || wait <= TimeSpan.Zero) return null;
        return wait < MaxRetryDelay ? wait : MaxRetryDelay;
    }

    private static CurseForgeApiException CreateStatusException(int status, string body, string purpose)
    {
        string snippet = Snippet(body);
        string message = status switch
        {
            401 => $"CurseForge API 返回 401（{purpose}）：API Key 无效或已过期，请到「设置 → 下载」重新填写 CurseForge API Key。",
            403 => purpose == "下载地址"
                ? "CurseForge 拒绝解析下载地址（HTTP 403）：可能是 API Key 无效/无权限，或作者未允许第三方分发（allowModDistribution=false）。"
                : $"CurseForge API 拒绝访问（HTTP 403，{purpose}）：API Key 无效、缺失或无权访问该资源。请到「设置 → 下载」检查 CurseForge API Key。",
            429 => $"CurseForge API 返回 429（{purpose}）：请求过于频繁，请稍后重试。",
            _ => $"CurseForge API 返回 HTTP {status}（{purpose}）：{snippet}",
        };
        return new CurseForgeApiException(status, message, body);
    }

    private static string Snippet(string? body)
    {
        string text = (body ?? string.Empty).Trim().Replace("\r", " ").Replace("\n", " ");
        if (text.Length == 0) return "(空响应)";
        return text.Length <= MaxResponseSnippet ? text : text[..MaxResponseSnippet] + "…";
    }

    private static T? Deserialize<T>(JsonDocument document) where T : class
    {
        try
        {
            return document.RootElement.Deserialize<T>(JsonOptions);
        }
        catch (JsonException e)
        {
            throw new CurseForgeApiException(null, "CurseForge 响应解析失败：" + e.Message, null, e);
        }
    }

    private static void NormalizeProject(CurseForgeProject project)
    {
        project.Name = (project.Name ?? string.Empty).Trim();
        project.Slug = (project.Slug ?? string.Empty).Trim();
        project.Summary ??= string.Empty;
        project.DateCreated ??= string.Empty;
        project.DateModified ??= string.Empty;
        project.DateReleased ??= string.Empty;
        project.Links ??= new CurseForgeLinks();
        project.Links.WebsiteUrl ??= string.Empty;
        project.Links.WikiUrl ??= string.Empty;
        project.Links.IssuesUrl ??= string.Empty;
        project.Links.SourceUrl ??= string.Empty;
        project.Logo ??= null;

        project.Categories ??= [];
        project.Categories.RemoveAll(category => category is null);
        foreach (CurseForgeCategory category in project.Categories)
        {
            category.Name ??= string.Empty;
            category.Slug ??= string.Empty;
            category.Url ??= string.Empty;
            category.IconUrl ??= string.Empty;
        }

        project.Authors ??= [];
        project.Authors.RemoveAll(author => author is null);
        foreach (CurseForgeAuthor author in project.Authors)
        {
            author.Name ??= string.Empty;
            author.Url ??= string.Empty;
        }

        project.Screenshots ??= [];
        project.Screenshots.RemoveAll(screenshot => screenshot is null);
        foreach (CurseForgeScreenshot screenshot in project.Screenshots)
        {
            screenshot.Title ??= string.Empty;
            screenshot.Description ??= string.Empty;
            screenshot.ThumbnailUrl ??= string.Empty;
            screenshot.Url ??= string.Empty;
            screenshot.Created ??= string.Empty;
        }
        // displayOrder 升序，稳定排序
        project.Screenshots = project.Screenshots.OrderBy(screenshot => screenshot.DisplayOrder).ToList();

        project.LatestFiles ??= [];
        project.LatestFiles.RemoveAll(file => file is null);
        foreach (CurseForgeFile file in project.LatestFiles) NormalizeFile(file);

        project.LatestFilesIndexes ??= [];
        project.LatestFilesIndexes.RemoveAll(index => index is null);
        foreach (CurseForgeFileIndex index in project.LatestFilesIndexes)
        {
            index.GameVersion ??= string.Empty;
            index.Filename ??= string.Empty;
        }
    }

    private static void NormalizeFile(CurseForgeFile file)
    {
        file.DisplayName = (file.DisplayName ?? string.Empty).Trim();
        file.FileName = (file.FileName ?? string.Empty).Trim();
        file.FileDate ??= string.Empty;
        file.DownloadUrl = string.IsNullOrWhiteSpace(file.DownloadUrl) ? null : file.DownloadUrl.Trim();
        file.Hashes ??= [];
        file.Hashes.RemoveAll(hash => hash is null);
        foreach (CurseForgeFileHash hash in file.Hashes)
        {
            hash.Value = (hash.Value ?? string.Empty).Trim();
        }
        file.GameVersions ??= [];
        file.GameVersions.RemoveAll(version => string.IsNullOrWhiteSpace(version));
        file.Dependencies ??= [];
        file.Dependencies.RemoveAll(dependency => dependency is null);
    }

    private sealed class DataEnvelope<T>
    {
        [JsonPropertyName("data")] public T? Data { get; set; }
    }

    private sealed class StringEnvelope
    {
        [JsonPropertyName("data")] public string? Data { get; set; }
    }

    private sealed class ListEnvelope<T>
    {
        [JsonPropertyName("data")] public List<T>? Data { get; set; }
        [JsonPropertyName("pagination")] public CurseForgePagination? Pagination { get; set; }
    }
}
