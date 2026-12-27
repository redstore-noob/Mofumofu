using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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
/// CurseForge 的描述与更新日志本来就是 HTML。这里仅判定是否含有可渲染内容并原样保留标记，
/// 由 <see cref="Controls.MofuHtmlDocument"/> 原生解析白名单标签；脚本、样式与未知标签在解析阶段忽略，
/// 不交给 WebView，也不执行事件属性。
/// </summary>
internal static class CurseForgeHtml
{
    public static string? ToDocumentHtml(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;
        string raw = html.Trim();
        return Controls.MofuHtmlDocument.HasVisibleContent(raw) ? raw : null;
    }
}

/// <summary>
/// CurseForge 详情数据来源：项目 + 描述 HTML + 画廊 + 文件列表 + 更新日志 HTML（由界面用原生 HTML 渲染器展示）。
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

    /// <summary>读取单个文件的更新日志 HTML；文件不存在（404）或无可见日志内容时返回 null。</summary>
    public async Task<string?> LoadChangelogTextAsync(int modId, int fileId, CancellationToken cancellationToken)
    {
        try
        {
            CurseForgeFileChangelog? changelog = await _catalogFactory().GetFileChangelogAsync(modId, fileId, cancellationToken);
            if (changelog is null) return null;
            return CurseForgeHtml.ToDocumentHtml(changelog.Html);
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

        string? body = CurseForgeHtml.ToDocumentHtml(details.DescriptionHtml);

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
            Body = body,
            BodyIsHtml = true,
            Changelog = changelog,
            ChangelogIsHtml = true,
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
