using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MofuCore.Download.CurseForge;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

/// <summary>CurseForge 站内页面地址拼装（详情快照降级 / 打开项目页时复用）。</summary>
internal static class CurseForgeWebLinks
{
    public static string BuildWebUrl(string? projectType, string? slugOrId)
    {
        string segment = (projectType ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "modpack" or "modpacks" => "modpacks",
            "resourcepack" or "resourcepacks" or "resource_pack" => "texture-packs",
            "shader" or "shaders" or "shaderpack" => "shaders",
            "world" or "worlds" => "worlds",
            _ => "mc-mods",
        };
        string slug = (slugOrId ?? string.Empty).Trim();
        return "https://www.curseforge.com/minecraft/" + segment + "/" + Uri.EscapeDataString(slug);
    }
}

/// <summary>
/// 把 CurseForge 返回的描述 / 更新日志 HTML 转成可读纯文本：
/// 去掉 script/style 与全部标签、块级标签换成换行、列表项换成「- 」，再解码 HTML 实体。
/// 渲染层只拿到纯文本（Markdown 渲染器会自行转义），绝不把未净化的 HTML 直接交给界面。
/// </summary>
internal static class CurseForgeHtml
{
    private static readonly Regex ScriptStyle = new("<(script|style)\\b[^>]*>.*?</\\1\\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex BlockClose = new("<\\s*(br|/p|/div|/li|/h[1-6]|/tr|/blockquote|/pre)\\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ListItemOpen = new("<\\s*li\\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CellClose = new("<\\s*/t[dh]\\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AnyTag = new("<[^>]*>", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex ManyNewlines = new("\\n{3,}", RegexOptions.Compiled);

    public static string ToReadableText(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return string.Empty;
        string text = html.Replace("\r\n", "\n").Replace('\r', '\n');
        text = ScriptStyle.Replace(text, " ");
        text = BlockClose.Replace(text, "\n");
        text = ListItemOpen.Replace(text, "\n- ");
        text = CellClose.Replace(text, "  ");
        text = AnyTag.Replace(text, string.Empty);
        text = WebUtility.HtmlDecode(text);
        text = text.Replace('\u00A0', ' ');

        var lines = new List<string>();
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0)
            {
                if (lines.Count > 0 && lines[^1].Length > 0) lines.Add(string.Empty);
                continue;
            }
            lines.Add(line);
        }
        text = ManyNewlines.Replace(string.Join("\n", lines), "\n\n");
        return text.Trim();
    }
}

/// <summary>
/// CurseForge 详情数据来源：项目 + 描述 HTML（转纯文本）+ 画廊 + 文件列表 + 更新日志（转纯文本）。
/// 星图接口 CurseForge 不提供，<see cref="LoadGraphAsync"/> 返回空图，界面层给出诚实的不支持提示。
/// </summary>
internal sealed class CurseForgeResourceDetailProvider : IResourceDetailProvider
{
    private readonly Func<CurseForgeCatalog> _catalogFactory;

    public CurseForgeResourceDetailProvider(Func<CurseForgeCatalog> catalogFactory)
    {
        _catalogFactory = catalogFactory ?? throw new ArgumentNullException(nameof(catalogFactory));
    }

    public static int ParseModId(string? projectId)
    {
        if (int.TryParse((projectId ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int modId) && modId > 0)
        {
            return modId;
        }
        throw new InvalidOperationException(L.T("Download.Detail.CurseForge.InvalidId", "无效的 CurseForge 项目编号：{0}", string.IsNullOrWhiteSpace(projectId) ? "(空)" : projectId));
    }

    public async Task<CurseForgeProjectDetails?> LoadDetailsAsync(ResourceDetailRequest request, CancellationToken cancellationToken)
    {
        int modId = ParseModId(request.ProjectId);
        return await _catalogFactory().GetProjectDetailsAsync(modId, cancellationToken);
    }

    public async Task<IReadOnlyList<CurseForgeFile>> LoadFilesAsync(ResourceDetailRequest request, CancellationToken cancellationToken)
    {
        int modId = ParseModId(request.ProjectId);
        IReadOnlyList<CurseForgeFile> files = await _catalogFactory().GetFilesAsync(modId, pageSize: CurseForgeCatalog.MaxPageSize, cancellationToken: cancellationToken);
        return files ?? [];
    }

    /// <summary>读取单个文件的更新日志并转成纯文本；文件不存在（404）或无日志时返回 null。</summary>
    public async Task<string?> LoadChangelogTextAsync(int modId, int fileId, CancellationToken cancellationToken)
    {
        try
        {
            CurseForgeFileChangelog? changelog = await _catalogFactory().GetFileChangelogAsync(modId, fileId, cancellationToken);
            if (changelog is null) return null;
            string text = CurseForgeHtml.ToReadableText(changelog.Html);
            return text.Length == 0 ? null : text;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (CurseForgeApiException e) when (e.StatusCode is 404)
        {
            return null;
        }
    }

    public async Task<ResourceInfoSnapshot> LoadInfoAsync(ResourceDetailRequest request, CancellationToken cancellationToken)
    {
        CurseForgeProjectDetails? details = await LoadDetailsAsync(request, cancellationToken);
        if (details is null || details.Project is null)
        {
            return ResourceDetailFallback.Build(request, L.T("Download.Detail.NotFound", "未找到该项目的详情数据"));
        }

        CurseForgeProject project = details.Project;
        var links = new List<ResourceInfoLink>();
        void AddLink(string label, string? url, string icon)
        {
            if (!string.IsNullOrWhiteSpace(url)) links.Add(new ResourceInfoLink { Label = label, Url = url!.Trim(), IconKey = icon });
        }
        AddLink(L.T("Download.Detail.Link.CurseForge", "CurseForge 页面"), project.WebUrl, "IconFluentGlobe");
        AddLink(L.T("Download.Detail.Link.Source", "源代码"), project.Links?.SourceUrl, "IconFluentCode");
        AddLink(L.T("Download.Detail.Link.Issues", "问题反馈"), project.Links?.IssuesUrl, "IconFluentChat");
        AddLink(L.T("Download.Detail.Link.Wiki", "Wiki"), project.Links?.WikiUrl, "IconFluentDocument");

        IReadOnlyList<CurseForgeScreenshot> screenshots = details.Gallery is { Count: > 0 } ? details.Gallery : project.Gallery;
        var gallery = new List<ModGalleryItem>();
        foreach (CurseForgeScreenshot shot in screenshots ?? [])
        {
            if (shot is null) continue;
            string thumbnail = !string.IsNullOrWhiteSpace(shot.ThumbnailUrl) ? shot.ThumbnailUrl : shot.BestUrl;
            string full = !string.IsNullOrWhiteSpace(shot.BestUrl) ? shot.BestUrl : shot.ThumbnailUrl;
            if (string.IsNullOrWhiteSpace(thumbnail) && string.IsNullOrWhiteSpace(full)) continue;
            gallery.Add(new ModGalleryItem
            {
                ThumbnailUrl = string.IsNullOrWhiteSpace(thumbnail) ? full : thumbnail,
                FullUrl = string.IsNullOrWhiteSpace(full) ? thumbnail : full,
                Title = string.IsNullOrWhiteSpace(shot.Title) ? null : shot.Title,
                Caption = string.IsNullOrWhiteSpace(shot.Description) ? null : shot.Description,
                Featured = false,
            });
        }

        List<string> loaders = project.Loaders.Where(loader => !string.IsNullOrWhiteSpace(loader)).ToList();
        List<string> gameVersions = project.GameVersions.Where(version => !string.IsNullOrWhiteSpace(version)).ToList();
        if (loaders.Count == 0 || gameVersions.Count == 0)
        {
            foreach (CurseForgeFile file in details.Files ?? [])
            {
                foreach (string raw in file.GameVersions ?? [])
                {
                    string value = (raw ?? string.Empty).Trim();
                    if (value.Length == 0) continue;
                    if (CurseForgeVersionTags.TryLoader(value, out string loaderKey))
                    {
                        if (!loaders.Contains(loaderKey, StringComparer.OrdinalIgnoreCase)) loaders.Add(loaderKey);
                    }
                    else if (!string.Equals(value, "any", StringComparison.OrdinalIgnoreCase) && !gameVersions.Contains(value, StringComparer.OrdinalIgnoreCase))
                    {
                        gameVersions.Add(value);
                    }
                }
            }
        }

        string body = CurseForgeHtml.ToReadableText(details.DescriptionHtml);

        // 更新日志默认跟随主文件（通常是最近更新）；用户切换版本后由界面层按所选文件懒加载。
        string? changelog = null;
        string? changelogVersion = null;
        string? changelogFileKey = null;
        CurseForgeFile? primary = details.PrimaryFile ?? details.Files?.FirstOrDefault();
        if (primary is not null)
        {
            try
            {
                string? text = await LoadChangelogTextAsync(project.Id, primary.Id, cancellationToken);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    changelog = text;
                    changelogFileKey = primary.Id.ToString(CultureInfo.InvariantCulture);
                    string title = string.IsNullOrWhiteSpace(primary.DisplayTitle) ? primary.FileName : primary.DisplayTitle;
                    changelogVersion = string.IsNullOrWhiteSpace(primary.DateDisplay) ? title : title + " · " + primary.DateDisplay;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // 更新日志读取失败不影响详情其余内容；界面显示空态，重试详情时再拉取。
            }
        }

        // 详情页侧栏的 LocalizedModCategory 按 slug 做中文映射（如 optimization → 优化）；没有 slug 时退回分类名。
        List<string> categories = project.Categories
            .Select(category => string.IsNullOrWhiteSpace(category?.Slug) ? category?.Name ?? string.Empty : category!.Slug.Trim())
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new ResourceInfoSnapshot
        {
            Source = ResourceDetailRequest.CurseForgeSource,
            ProjectId = project.ProjectId,
            Title = string.IsNullOrWhiteSpace(project.Title) ? request.DisplayTitle : project.Title,
            Subtitle = string.IsNullOrWhiteSpace(project.Slug) ? request.Slug : project.Slug,
            Summary = project.Summary ?? string.Empty,
            Body = body.Length == 0 ? null : body,
            Changelog = changelog,
            ChangelogVersion = changelogVersion,
            ChangelogFileKey = changelogFileKey,
            License = null,
            Categories = categories,
            Loaders = loaders,
            GameVersions = gameVersions,
            Environments = [],
            Links = links,
            Published = FormatDate(project.DatePublished),
            Updated = FormatDate(project.DateUpdated),
            Downloads = project.DownloadsDisplay,
            Follows = null,
            SourceUrl = project.WebUrl,
            Gallery = gallery,
        };
    }

    /// <summary>CurseForge 没有依赖图接口：返回空图（界面层在 CF 详情里直接展示「暂不支持依赖星图」提示，不会调用到这里）。</summary>
    public Task<StarMapGraph> LoadGraphAsync(ResourceDetailRequest request, ResourceGraphRequest graphRequest, CancellationToken cancellationToken) =>
        Task.FromResult(new StarMapGraph());

    internal static string? FormatDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset parsed)
            ? parsed.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : value.Trim();
    }
}

/// <summary>CurseForge 文件 gameVersions 里的加载器标签识别（Fabric / Forge / NeoForge / Quilt / LiteLoader / Cauldron / Rift）。</summary>
internal static class CurseForgeVersionTags
{
    public static bool TryLoader(string value, out string loaderKey)
    {
        switch ((value ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "fabric": loaderKey = "fabric"; return true;
            case "forge": loaderKey = "forge"; return true;
            case "neoforge": loaderKey = "neoforge"; return true;
            case "quilt": loaderKey = "quilt"; return true;
            case "liteloader": loaderKey = "liteloader"; return true;
            case "cauldron": loaderKey = "cauldron"; return true;
            case "rift": loaderKey = "rift"; return true;
            default: loaderKey = string.Empty; return false;
        }
    }
}
