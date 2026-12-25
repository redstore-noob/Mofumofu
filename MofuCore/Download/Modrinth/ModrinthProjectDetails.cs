using System.Text.Json.Serialization;

namespace MofuCore.Download.Modrinth;

/// <summary>Modrinth 项目画廊中的一张图片（GET /v2/project/{id|slug} 的 gallery 项）。</summary>
public sealed class ModrinthGalleryImage
{
    /// <summary>缩略图地址（约 350px 宽，通常为 webp）。</summary>
    [JsonPropertyName("url")] public string Url { get; set; } = string.Empty;

    /// <summary>原图地址。</summary>
    [JsonPropertyName("raw_url")] public string RawUrl { get; set; } = string.Empty;

    [JsonPropertyName("featured")] public bool Featured { get; set; }

    [JsonPropertyName("title")] public string Title { get; set; } = string.Empty;

    [JsonPropertyName("description")] public string Description { get; set; } = string.Empty;

    [JsonPropertyName("created")] public string Created { get; set; } = string.Empty;

    /// <summary>API 给出的排序序号；Gallery 列表已按此升序排好。</summary>
    [JsonPropertyName("ordering")] public int Ordering { get; set; }

    [JsonIgnore] public string DisplayTitle => string.IsNullOrWhiteSpace(Title) ? "预览图" : Title;

    [JsonIgnore] public string DisplayDescription => Description ?? string.Empty;

    /// <summary>优先原图，回退缩略图。</summary>
    [JsonIgnore] public string BestUrl => !string.IsNullOrWhiteSpace(RawUrl) ? RawUrl : Url;
}

/// <summary>Modrinth 项目详情中的捐赠链接。</summary>
public sealed class ModrinthDonationLink
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("platform")] public string Platform { get; set; } = string.Empty;
    [JsonPropertyName("url")] public string Url { get; set; } = string.Empty;
}

/// <summary>Modrinth 项目许可证信息（详情接口的 license 对象）。</summary>
public sealed class ModrinthLicenseInfo
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("url")] public string? Url { get; set; }
}

/// <summary>
/// Modrinth 项目详情（GET /v2/project/{id|slug} 或批量 GET /v2/projects?ids=[...] 的返回项）。
/// 字段与 API 一一对应；实例只会由 <see cref="ModrinthResourceDetails"/> 创建并规范化（画廊已排序、显示分类已合并）。
/// </summary>
public sealed class ModrinthProjectDetails
{
    private const string DefaultProjectType = "project";

    [JsonPropertyName("id")] public string ProjectId { get; set; } = string.Empty;
    [JsonPropertyName("slug")] public string Slug { get; set; } = string.Empty;
    [JsonPropertyName("title")] public string Title { get; set; } = string.Empty;
    [JsonPropertyName("description")] public string Description { get; set; } = string.Empty;

    /// <summary>项目正文（Markdown）。</summary>
    [JsonPropertyName("body")] public string Body { get; set; } = string.Empty;

    /// <summary>mod / modpack / resourcepack / shader / datapack / plugin。</summary>
    [JsonPropertyName("project_type")] public string ProjectType { get; set; } = string.Empty;

    [JsonPropertyName("icon_url")] public string IconUrl { get; set; } = string.Empty;

    [JsonPropertyName("downloads")] public long Downloads { get; set; }

    /// <summary>API 字段名为 followers；同时提供 <see cref="Follows"/> 别名。</summary>
    [JsonPropertyName("followers")] public long Followers { get; set; }

    /// <summary>全部非加载器分类标签（API 的 categories 与 additional_categories 合并去重）。</summary>
    [JsonPropertyName("categories")] public List<string> Categories { get; set; } = [];

    [JsonPropertyName("additional_categories")] public List<string> AdditionalCategories { get; set; } = [];

    /// <summary>
    /// 展示用分类：加载器 + 分类标签的并集并按字母序排列（与搜索接口的 display_categories 口径一致）；
    /// 若响应自带 display_categories 则优先使用。
    /// </summary>
    [JsonPropertyName("display_categories")] public List<string> DisplayCategories { get; set; } = [];

    [JsonPropertyName("game_versions")] public List<string> GameVersions { get; set; } = [];

    [JsonPropertyName("loaders")] public List<string> Loaders { get; set; } = [];

    /// <summary>API 的 published（首次发布）。</summary>
    [JsonPropertyName("published")] public string DatePublished { get; set; } = string.Empty;

    /// <summary>API 的 updated（最近更新）。</summary>
    [JsonPropertyName("updated")] public string DateUpdated { get; set; } = string.Empty;

    [JsonPropertyName("license")] public ModrinthLicenseInfo? License { get; set; }

    [JsonPropertyName("source_url")] public string SourceUrl { get; set; } = string.Empty;
    [JsonPropertyName("issues_url")] public string IssuesUrl { get; set; } = string.Empty;
    [JsonPropertyName("wiki_url")] public string WikiUrl { get; set; } = string.Empty;
    [JsonPropertyName("discord_url")] public string DiscordUrl { get; set; } = string.Empty;

    [JsonPropertyName("donation_urls")] public List<ModrinthDonationLink> DonationUrls { get; set; } = [];

    /// <summary>required / optional / unsupported / unknown。</summary>
    [JsonPropertyName("client_side")] public string ClientSide { get; set; } = "unknown";

    /// <summary>required / optional / unsupported / unknown。</summary>
    [JsonPropertyName("server_side")] public string ServerSide { get; set; } = "unknown";

    /// <summary>画廊，已按 API 的 ordering 升序（稳定）排序；只包含有地址的项。</summary>
    [JsonPropertyName("gallery")] public List<ModrinthGalleryImage> Gallery { get; set; } = [];

    /// <summary>approved / archived / draft / unlisted / withheld / rejected / processing 等。</summary>
    [JsonPropertyName("status")] public string Status { get; set; } = string.Empty;

    /// <summary>followers 的别名。</summary>
    [JsonIgnore] public long Follows => Followers;

    [JsonIgnore] public string LicenseName
    {
        get
        {
            string name = (License?.Name ?? string.Empty).Trim();
            if (name.Length > 0) return name;
            return (License?.Id ?? string.Empty).Trim();
        }
    }

    [JsonIgnore] public string LicenseUrl => License?.Url ?? string.Empty;

    /// <summary>Modrinth 站点网页地址，例如 https://modrinth.com/mod/fabric-api。</summary>
    [JsonIgnore]
    public string WebUrl
    {
        get
        {
            string identifier = !string.IsNullOrWhiteSpace(Slug) ? Slug : ProjectId;
            string type = string.IsNullOrWhiteSpace(ProjectType) ? DefaultProjectType : ProjectType;
            return $"{ModrinthApiClient.SiteUrl}/{type}/{identifier}";
        }
    }

    /// <summary>精选图（没有 featured 时取第一张）；没有画廊则为 null。</summary>
    [JsonIgnore] public ModrinthGalleryImage? FeaturedGalleryImage => Gallery.FirstOrDefault(image => image.Featured) ?? Gallery.FirstOrDefault();

    /// <summary>详情页头图：优先精选原图，其次任意画廊图，最后回退图标；都没有时为空串。</summary>
    [JsonIgnore] public string CoverImageUrl
    {
        get
        {
            ModrinthGalleryImage? image = FeaturedGalleryImage;
            if (image is not null)
            {
                string url = image.BestUrl;
                if (!string.IsNullOrWhiteSpace(url)) return url;
            }
            return IconUrl ?? string.Empty;
        }
    }

    [JsonIgnore] public bool HasGallery => Gallery.Count > 0;

    [JsonIgnore] public bool IsClientSupported => ClientSide is "required" or "optional";

    [JsonIgnore] public bool IsServerSupported => ServerSide is "required" or "optional";

    [JsonIgnore] public string ClientSideDisplay => ClientSide switch
    {
        "required" => "必需",
        "optional" => "可选",
        "unsupported" => "不支持",
        "unknown" => "未知",
        _ => ClientSide,
    };

    [JsonIgnore] public string ServerSideDisplay => ServerSide switch
    {
        "required" => "必需",
        "optional" => "可选",
        "unsupported" => "不支持",
        "unknown" => "未知",
        _ => ServerSide,
    };

    [JsonIgnore] public string DownloadsDisplay => Downloads switch
    {
        >= 1_000_000 => $"{Downloads / 1_000_000.0:0.0}M 下载",
        >= 1_000 => $"{Downloads / 1_000.0:0.0}K 下载",
        _ => $"{Downloads} 下载",
    };

    [JsonIgnore] public string FollowsDisplay => Follows >= 1_000 ? $"{Follows / 1_000.0:0.0}K ⭐" : $"{Follows} ⭐";

    [JsonIgnore] public string TypeDisplay => ProjectType switch
    {
        "mod" => "模组",
        "modpack" => "整合包",
        "resourcepack" => "资源包",
        "shader" => "光影",
        "datapack" => "数据包",
        "plugin" => "插件",
        _ => ProjectType,
    };

    /// <summary>规范化字段：补空值、合并分类、排序画廊。由获取方法自动调用；重复调用安全。</summary>
    public void Normalize()
    {
        ProjectId = (ProjectId ?? string.Empty).Trim();
        Slug = (Slug ?? string.Empty).Trim();
        Title = (Title ?? string.Empty).Trim();
        Description ??= string.Empty;
        Body ??= string.Empty;
        ProjectType = (ProjectType ?? string.Empty).Trim();
        IconUrl ??= string.Empty;
        DatePublished ??= string.Empty;
        DateUpdated ??= string.Empty;
        Status ??= string.Empty;
        SourceUrl ??= string.Empty;
        IssuesUrl ??= string.Empty;
        WikiUrl ??= string.Empty;
        DiscordUrl ??= string.Empty;

        string clientSide = (ClientSide ?? string.Empty).Trim().ToLowerInvariant();
        ClientSide = clientSide.Length == 0 ? "unknown" : clientSide;
        string serverSide = (ServerSide ?? string.Empty).Trim().ToLowerInvariant();
        ServerSide = serverSide.Length == 0 ? "unknown" : serverSide;

        DonationUrls ??= [];
        DonationUrls.RemoveAll(link => link is null || string.IsNullOrWhiteSpace(link.Url));
        foreach (ModrinthDonationLink link in DonationUrls)
        {
            link.Id ??= string.Empty;
            link.Platform ??= string.Empty;
            link.Url = link.Url.Trim();
        }

        List<string> rawCategories = Unique(Categories);
        List<string> additional = Unique(AdditionalCategories);
        List<string> loaders = Unique(Loaders);
        List<string> gameVersions = Unique(GameVersions);
        Loaders = loaders;
        GameVersions = gameVersions;
        AdditionalCategories = additional;
        Categories = Unique(rawCategories.Concat(additional));

        List<string> display = Unique(DisplayCategories);
        if (display.Count == 0)
        {
            display = loaders.Concat(Categories)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        DisplayCategories = display;

        List<ModrinthGalleryImage> gallery = [];
        foreach (ModrinthGalleryImage? image in Gallery ?? [])
        {
            if (image is null) continue;
            image.Url ??= string.Empty;
            image.RawUrl ??= string.Empty;
            image.Title ??= string.Empty;
            image.Description ??= string.Empty;
            image.Created ??= string.Empty;
            if (string.IsNullOrWhiteSpace(image.Url) && string.IsNullOrWhiteSpace(image.RawUrl)) continue;
            gallery.Add(image);
        }
        // OrderBy 是稳定排序：ordering 相同则保持 API 返回顺序
        Gallery = gallery.OrderBy(image => image.Ordering).ToList();
    }

    private static List<string> Unique(IEnumerable<string?>? values)
    {
        List<string> result = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (string? value in values ?? [])
        {
            string trimmed = (value ?? string.Empty).Trim();
            if (trimmed.Length == 0 || !seen.Add(trimmed)) continue;
            result.Add(trimmed);
        }
        return result;
    }
}
