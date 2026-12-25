using System.Globalization;
using System.Text.Json;

namespace MofuCore.Download.Modrinth;

/// <summary>某个 Modrinth 版本的更新日志与展示字段（由 <see cref="ModrinthVersion"/> 投影而来）。</summary>
public sealed class ModrinthVersionChangelog
{
    public string VersionId { get; init; } = string.Empty;
    public string ProjectId { get; init; } = string.Empty;

    /// <summary>版本展示名（Name 为空时回退 VersionNumber）。</summary>
    public string VersionName { get; init; } = string.Empty;

    public string VersionNumber { get; init; } = string.Empty;

    /// <summary>release / beta / alpha。</summary>
    public string VersionType { get; init; } = string.Empty;

    /// <summary>正式版 / 测试版 / 内测版 / 空串。</summary>
    public string VersionTypeDisplay { get; init; } = string.Empty;

    public string DatePublished { get; init; } = string.Empty;

    /// <summary>yyyy-MM-dd（解析失败时原样返回 DatePublished）。</summary>
    public string DateDisplay { get; init; } = string.Empty;

    /// <summary>Markdown 文本；版本没有写 changelog 时为空串。</summary>
    public string Changelog { get; init; } = string.Empty;

    public bool HasChangelog { get; init; }

    public IReadOnlyList<string> GameVersions { get; init; } = [];

    public IReadOnlyList<string> Loaders { get; init; } = [];

    public static ModrinthVersionChangelog FromVersion(ModrinthVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);
        string name = (version.Name ?? string.Empty).Trim();
        string number = (version.VersionNumber ?? string.Empty).Trim();
        string changelog = version.Changelog ?? string.Empty;
        string type = (version.VersionType ?? string.Empty).Trim().ToLowerInvariant();
        string date = version.DatePublished ?? string.Empty;
        return new ModrinthVersionChangelog
        {
            VersionId = version.Id ?? string.Empty,
            ProjectId = version.ProjectId ?? string.Empty,
            VersionName = name.Length > 0 ? name : number,
            VersionNumber = number,
            VersionType = type,
            VersionTypeDisplay = type switch
            {
                "release" => "正式版",
                "beta" => "测试版",
                "alpha" => "内测版",
                _ => string.Empty,
            },
            DatePublished = date,
            DateDisplay = DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset parsed)
                ? parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : date,
            Changelog = changelog,
            HasChangelog = !string.IsNullOrWhiteSpace(changelog),
            GameVersions = version.GameVersions?.ToArray() ?? [],
            Loaders = version.Loaders?.ToArray() ?? [],
        };
    }
}

/// <summary>资源详情页一次加载所需的数据集合：项目详情 + 版本列表 + 选中版本 + 其更新日志。</summary>
public sealed class ModrinthProjectPage
{
    /// <summary>项目详情；null 表示项目不存在（404）。网络错误不会落到这里，而是抛出异常。</summary>
    public ModrinthProjectDetails? Project { get; init; }

    /// <summary>与过滤条件匹配的版本（API 默认按发布时间倒序）。</summary>
    public IReadOnlyList<ModrinthVersion> Versions { get; init; } = [];

    /// <summary>调用方指定且存在的版本，或按发布时间选出的最新匹配版本；没有任何版本时为 null。</summary>
    public ModrinthVersion? SelectedVersion { get; init; }

    public ModrinthVersionChangelog? Changelog { get; init; }

    /// <summary>非致命问题（版本列表读取失败、指定版本不存在而回退等）。</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    public bool IsNotFound => Project is null;

    public bool HasVersions => Versions.Count > 0;

    public string ProjectTitle => Project?.Title ?? string.Empty;
}

/// <summary>
/// Modrinth 资源详情门面：项目详情 / 画廊、版本列表、最新匹配版本、版本更新日志。
/// 统一走 <see cref="ModrinthApiClient"/>（官方与国内镜像自动回退），并带进程内 TTL 缓存。
/// 约定：项目 404 返回 null；网络/解析错误抛出 <see cref="InvalidOperationException"/>（HTTP 状态异常在 InnerException 链中）。
/// </summary>
public static class ModrinthResourceDetails
{
    public const int ProjectBatchSize = 50;
    public const string SiteUrl = ModrinthApiClient.SiteUrl;
    public const string OfficialApiRoot = ModrinthApiClient.OfficialApiRoot;

    internal static ModrinthResourceCache Cache => ModrinthResourceCache.Shared;

    public static bool UsedMirror => ModrinthApiClient.UsedMirror;

    /// <summary>缓存有效期，默认 5 分钟；修改后对新写入项生效。</summary>
    public static TimeSpan CacheDuration
    {
        get => Cache.Duration;
        set => Cache.Duration = value > TimeSpan.Zero ? value : TimeSpan.FromMinutes(5);
    }

    /// <summary>清空详情/版本缓存（切换 API 源或测试时使用）。</summary>
    public static void ClearCache() => Cache.Clear();

    /// <summary>测试钩子：注入假时钟以验证 TTL；传 null 恢复系统时钟。</summary>
    internal static void SetClockForTests(TimeProvider? clock) => Cache.Clock = clock ?? TimeProvider.System;

    /// <summary>
    /// GET /v2/project/{id|slug}。项目不存在（404）返回 null；网络/解析错误抛出 <see cref="InvalidOperationException"/>。
    /// 结果会缓存（含 404 负缓存）。
    /// </summary>
    public static async Task<ModrinthProjectDetails?> GetProjectAsync(string idOrSlug, CancellationToken cancellationToken = default)
    {
        string identifier = Normalize(idOrSlug);
        if (identifier.Length == 0) throw new ArgumentException("项目 ID 或 slug 不能为空。", nameof(idOrSlug));

        string key = ProjectKey(identifier);
        if (Cache.TryGet<ModrinthProjectDetails>(key, out ModrinthProjectDetails? cached)) return cached;

        ModrinthProjectDetails? details = await ModrinthApiClient
            .GetJsonOrNullAsync<ModrinthProjectDetails>("/project/" + Uri.EscapeDataString(identifier), cancellationToken)
            .ConfigureAwait(false);
        if (details is not null)
        {
            details.Normalize();
            if (details.ProjectId.Length == 0) details.ProjectId = identifier;
            Cache.Set(ProjectKey(details.ProjectId), details);
            if (details.Slug.Length > 0) Cache.Set(ProjectKey(details.Slug), details);
        }
        Cache.Set(key, details);
        return details;
    }

    /// <summary>
    /// 批量获取项目展示信息：GET /v2/projects?ids=[...]（每批 50 个）。
    /// 返回字典的键同时包含请求时的标识符与结果里的规范 ProjectId / Slug；不存在的项目不会出现在结果里。
    /// 网络/解析错误抛出 <see cref="InvalidOperationException"/>；部分项目缺失视为正常。
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, ModrinthProjectDetails>> GetProjectsAsync(
        IEnumerable<string> idsOrSlugs,
        CancellationToken cancellationToken = default)
    {
        List<string> requested = Dedupe(idsOrSlugs, lower: false);
        Dictionary<string, ModrinthProjectDetails> result = new(StringComparer.OrdinalIgnoreCase);
        List<string> misses = [];
        foreach (string id in requested)
        {
            if (Cache.TryGet<ModrinthProjectDetails>(ProjectKey(id), out ModrinthProjectDetails? cached))
            {
                if (cached is not null)
                {
                    result[id] = cached;
                    result[cached.ProjectId] = cached;
                    if (cached.Slug.Length > 0) result[cached.Slug] = cached;
                }
                continue;
            }
            misses.Add(id);
        }

        for (int start = 0; start < misses.Count; start += ProjectBatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            List<string> chunk = misses.GetRange(start, Math.Min(ProjectBatchSize, misses.Count - start));
            string path = "/projects?ids=" + Uri.EscapeDataString(JsonSerializer.Serialize(chunk));
            List<ModrinthProjectDetails>? projects;
            try
            {
                projects = await ModrinthApiClient.GetJsonAsync<List<ModrinthProjectDetails>>(path, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (InvalidOperationException e) when (ModrinthApiClient.IsNotFound(e))
            {
                projects = [];
            }

            Dictionary<string, ModrinthProjectDetails> lookup = new(StringComparer.OrdinalIgnoreCase);
            foreach (ModrinthProjectDetails? project in projects ?? [])
            {
                if (project is null) continue;
                project.Normalize();
                if (project.ProjectId.Length == 0) continue;
                lookup[project.ProjectId] = project;
                if (project.Slug.Length > 0) lookup[project.Slug] = project;
                Cache.Set(ProjectKey(project.ProjectId), project);
                if (project.Slug.Length > 0) Cache.Set(ProjectKey(project.Slug), project);
            }

            foreach (string id in chunk)
            {
                if (lookup.TryGetValue(id, out ModrinthProjectDetails? project))
                {
                    Cache.Set(ProjectKey(id), project);
                    result[id] = project;
                    result[project.ProjectId] = project;
                    if (project.Slug.Length > 0) result[project.Slug] = project;
                }
                else
                {
                    // 批量端点对不存在的 ID 直接省略：按不存在处理并做负缓存
                    Cache.Set(ProjectKey(id), null);
                }
            }
        }
        return result;
    }

    /// <summary>
    /// 获取项目版本列表（GET /v2/project/{id|slug}/version），可按游戏版本与加载器过滤（过滤交给 API）。
    /// 项目不存在（404）返回空列表；网络/解析错误抛出。结果按 (项目, 过滤条件) 缓存。
    /// </summary>
    public static Task<IReadOnlyList<ModrinthVersion>> GetVersionsAsync(
        string projectIdOrSlug,
        string? gameVersion = null,
        string? loader = null,
        CancellationToken cancellationToken = default)
    {
        List<string> gameVersions = [];
        if (!string.IsNullOrWhiteSpace(gameVersion)) gameVersions.Add(gameVersion.Trim());
        List<string> loaders = [];
        if (!string.IsNullOrWhiteSpace(loader)) loaders.Add(loader.Trim().ToLowerInvariant());
        return GetVersionsCoreAsync(projectIdOrSlug, gameVersions.Count > 0 ? gameVersions : null, loaders.Count > 0 ? loaders : null, cancellationToken);
    }

    /// <summary>获取项目版本列表，支持多个游戏版本 / 多个加载器（API 同组内为 OR）。</summary>
    public static Task<IReadOnlyList<ModrinthVersion>> GetVersionsForLoadersAsync(
        string projectIdOrSlug,
        IEnumerable<string>? gameVersions,
        IEnumerable<string>? loaders,
        CancellationToken cancellationToken = default)
    {
        List<string> versionFilter = Dedupe(gameVersions, lower: false);
        List<string> loaderFilter = Dedupe(loaders, lower: true);
        return GetVersionsCoreAsync(projectIdOrSlug, versionFilter.Count > 0 ? versionFilter : null, loaderFilter.Count > 0 ? loaderFilter : null, cancellationToken);
    }

    private static async Task<IReadOnlyList<ModrinthVersion>> GetVersionsCoreAsync(
        string projectIdOrSlug,
        IReadOnlyList<string>? gameVersions,
        IReadOnlyList<string>? loaders,
        CancellationToken cancellationToken)
    {
        string project = Normalize(projectIdOrSlug);
        if (project.Length == 0) throw new ArgumentException("项目 ID 或 slug 不能为空。", nameof(projectIdOrSlug));

        string gvKey = gameVersions is null ? string.Empty : string.Join(",", gameVersions.Select(value => value.ToLowerInvariant()));
        string ldKey = loaders is null ? string.Empty : string.Join(",", loaders.Select(value => value.ToLowerInvariant()));
        string key = VersionsKey(project, gvKey, ldKey);
        if (Cache.TryGet<IReadOnlyList<ModrinthVersion>>(key, out IReadOnlyList<ModrinthVersion>? cached) && cached is not null) return cached;

        List<string> parameters = [];
        if (gameVersions is { Count: > 0 })
        {
            parameters.Add("game_versions=" + Uri.EscapeDataString("[" + string.Join(",", gameVersions.Select(value => JsonSerializer.Serialize(value))) + "]"));
        }
        if (loaders is { Count: > 0 })
        {
            parameters.Add("loaders=" + Uri.EscapeDataString("[" + string.Join(",", loaders.Select(value => JsonSerializer.Serialize(value))) + "]"));
        }
        string endpoint = "/project/" + Uri.EscapeDataString(project) + "/version" + (parameters.Count > 0 ? "?" + string.Join("&", parameters) : string.Empty);

        List<ModrinthVersion> versions;
        try
        {
            List<ModrinthVersion>? payload = await ModrinthApiClient.GetJsonAsync<List<ModrinthVersion>>(endpoint, cancellationToken).ConfigureAwait(false);
            versions = payload ?? [];
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (InvalidOperationException e) when (ModrinthApiClient.IsNotFound(e))
        {
            versions = [];
        }

        foreach (ModrinthVersion version in versions)
        {
            if (version is not null) NormalizeVersion(version);
        }
        versions.RemoveAll(version => version is null);
        IReadOnlyList<ModrinthVersion> snapshot = versions.AsReadOnly();
        Cache.Set(key, snapshot);

        string? canonical = versions.Select(version => version.ProjectId).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        if (!string.IsNullOrWhiteSpace(canonical) && !string.Equals(canonical, project, StringComparison.OrdinalIgnoreCase))
        {
            Cache.Set(VersionsKey(canonical!, gvKey, ldKey), snapshot);
        }
        return snapshot;
    }

    /// <summary>
    /// GET /v2/version/{versionId}。版本不存在或 ID 非法（404 / 400）返回 null；网络/解析错误抛出。
    /// </summary>
    public static async Task<ModrinthVersion?> GetVersionAsync(string versionId, CancellationToken cancellationToken = default)
    {
        string id = Normalize(versionId);
        if (id.Length == 0) throw new ArgumentException("versionId 不能为空。", nameof(versionId));

        string key = VersionKey(id);
        if (Cache.TryGet<ModrinthVersion>(key, out ModrinthVersion? cached)) return cached;

        ModrinthVersion? version;
        try
        {
            version = await ModrinthApiClient.GetJsonAsync<ModrinthVersion>("/version/" + Uri.EscapeDataString(id), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (InvalidOperationException e) when (ModrinthApiClient.StatusOf(e) is 404 or 400)
        {
            version = null;
        }
        if (version is not null) NormalizeVersion(version);
        Cache.Set(key, version);
        return version;
    }

    /// <summary>
    /// 从版本列表中选择最新版本：按 date_published 取最大者（解析失败视为最旧；同一时间保持列表中靠前者）。
    /// preferRelease=true 时若存在 release 版本则只在 release 中选，否则退回全部版本。
    /// </summary>
    public static ModrinthVersion? SelectLatestVersion(IEnumerable<ModrinthVersion>? versions, bool preferRelease = false)
    {
        List<ModrinthVersion> candidates = versions is null ? [] : versions.Where(version => version is not null).ToList();
        if (candidates.Count == 0) return null;
        if (preferRelease)
        {
            List<ModrinthVersion> releases = candidates
                .Where(version => string.Equals((version.VersionType ?? string.Empty).Trim(), "release", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (releases.Count > 0) candidates = releases;
        }

        ModrinthVersion best = candidates[0];
        DateTimeOffset bestDate = ParseDate(best.DatePublished);
        for (int index = 1; index < candidates.Count; index++)
        {
            DateTimeOffset date = ParseDate(candidates[index].DatePublished);
            if (date > bestDate)
            {
                best = candidates[index];
                bestDate = date;
            }
        }
        return best;
    }

    /// <summary>获取版本列表并选出最新匹配版本；没有匹配版本时返回 null。网络错误抛出。</summary>
    public static async Task<ModrinthVersion?> GetLatestVersionAsync(
        string projectIdOrSlug,
        string? gameVersion = null,
        string? loader = null,
        bool preferRelease = false,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<ModrinthVersion> versions = await GetVersionsAsync(projectIdOrSlug, gameVersion, loader, cancellationToken).ConfigureAwait(false);
        return SelectLatestVersion(versions, preferRelease);
    }

    /// <summary>已知版本 ID 时直接取其更新日志；版本不存在返回 null，网络错误抛出。</summary>
    public static async Task<ModrinthVersionChangelog?> GetChangelogForVersionAsync(string versionId, CancellationToken cancellationToken = default)
    {
        ModrinthVersion? version = await GetVersionAsync(versionId, cancellationToken).ConfigureAwait(false);
        return version is null ? null : ModrinthVersionChangelog.FromVersion(version);
    }

    /// <summary>
    /// 取选中版本（versionId 非空时）或最新匹配版本的更新日志。
    /// 版本或项目不存在返回 null；网络/解析错误抛出。
    /// </summary>
    public static async Task<ModrinthVersionChangelog?> GetChangelogAsync(
        string projectIdOrSlug,
        string? versionId = null,
        string? gameVersion = null,
        string? loader = null,
        bool preferRelease = false,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(versionId))
        {
            ModrinthVersion? explicitVersion = await GetVersionAsync(versionId!, cancellationToken).ConfigureAwait(false);
            if (explicitVersion is null) return null;
            return ModrinthVersionChangelog.FromVersion(explicitVersion);
        }
        string project = Normalize(projectIdOrSlug);
        if (project.Length == 0) throw new ArgumentException("projectIdOrSlug 与 versionId 不能同时为空。", nameof(projectIdOrSlug));
        ModrinthVersion? latest = await GetLatestVersionAsync(project, gameVersion, loader, preferRelease, cancellationToken).ConfigureAwait(false);
        return latest is null ? null : ModrinthVersionChangelog.FromVersion(latest);
    }

    /// <summary>
    /// 资源详情页一站式加载：项目详情（含画廊）+ 匹配版本列表 + 选中/最新版本 + 该版本更新日志。
    /// 项目不存在返回 Project=null 的页面；项目网络错误抛出；版本列表/指定版本失败记入 Warnings 并尽量回退。
    /// </summary>
    public static async Task<ModrinthProjectPage> GetProjectPageAsync(
        string projectIdOrSlug,
        string? selectedVersionId = null,
        string? gameVersion = null,
        string? loader = null,
        bool preferRelease = false,
        CancellationToken cancellationToken = default)
    {
        List<string> warnings = [];
        ModrinthProjectDetails? project = await GetProjectAsync(projectIdOrSlug, cancellationToken).ConfigureAwait(false);
        if (project is null)
        {
            return new ModrinthProjectPage { Project = null, Warnings = warnings };
        }

        IReadOnlyList<ModrinthVersion> versions;
        try
        {
            versions = await GetVersionsAsync(project.ProjectId, gameVersion, loader, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            warnings.Add("读取版本列表失败：" + e.Message);
            versions = [];
        }

        ModrinthVersion? selected = null;
        if (!string.IsNullOrWhiteSpace(selectedVersionId))
        {
            string requestedId = selectedVersionId!.Trim();
            try
            {
                selected = await GetVersionAsync(requestedId, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                warnings.Add($"读取版本 {requestedId} 失败：{e.Message}");
            }

            if (selected is null)
            {
                if (!warnings.Any(warning => warning.Contains(requestedId, StringComparison.Ordinal)))
                {
                    warnings.Add($"指定版本 {requestedId} 不存在或已删除，已回退到最新匹配版本。");
                }
            }
            else if (!string.IsNullOrWhiteSpace(selected.ProjectId) && !string.Equals(selected.ProjectId, project.ProjectId, StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add($"指定版本 {requestedId} 不属于项目 {project.Title}，已回退到最新匹配版本。");
                selected = null;
            }
        }

        selected ??= SelectLatestVersion(versions, preferRelease);
        return new ModrinthProjectPage
        {
            Project = project,
            Versions = versions,
            SelectedVersion = selected,
            Changelog = selected is null ? null : ModrinthVersionChangelog.FromVersion(selected),
            Warnings = warnings,
        };
    }

    private static string Normalize(string? value) => (value ?? string.Empty).Trim();

    private static string ProjectKey(string identifier) => "project:" + Normalize(identifier).ToLowerInvariant();

    private static string VersionKey(string versionId) => "version:" + Normalize(versionId).ToLowerInvariant();

    private static string VersionsKey(string project, string gameVersionKey, string loaderKey) =>
        "versions:" + Normalize(project).ToLowerInvariant() + "|gv=" + gameVersionKey.ToLowerInvariant() + "|ld=" + loaderKey.ToLowerInvariant();

    private static DateTimeOffset ParseDate(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset parsed)
            ? parsed
            : DateTimeOffset.MinValue;

    private static List<string> Dedupe(IEnumerable<string>? values, bool lower)
    {
        List<string> result = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (string? raw in values ?? [])
        {
            string value = Normalize(raw);
            if (value.Length == 0) continue;
            if (lower) value = value.ToLowerInvariant();
            if (!seen.Add(value)) continue;
            result.Add(value);
        }
        return result;
    }

    internal static void NormalizeVersion(ModrinthVersion version)
    {
        if (version.Id is null) version.Id = string.Empty;
        if (version.ProjectId is null) version.ProjectId = string.Empty;
        if (version.Name is null) version.Name = string.Empty;
        if (version.VersionNumber is null) version.VersionNumber = string.Empty;
        if (version.DatePublished is null) version.DatePublished = string.Empty;
        if (version.VersionType is null) version.VersionType = string.Empty;
        if (version.GameVersions is null) version.GameVersions = [];
        if (version.Loaders is null) version.Loaders = [];
        if (version.Files is null) version.Files = [];
        if (version.Dependencies is null) version.Dependencies = [];
        version.Dependencies.RemoveAll(dependency => dependency is null);
        foreach (ModrinthDependency dependency in version.Dependencies)
        {
            dependency.ProjectId = string.IsNullOrWhiteSpace(dependency.ProjectId) ? null : dependency.ProjectId.Trim();
            dependency.VersionId = string.IsNullOrWhiteSpace(dependency.VersionId) ? null : dependency.VersionId.Trim();
            dependency.FileName = string.IsNullOrWhiteSpace(dependency.FileName) ? null : dependency.FileName.Trim();
            string type = (dependency.DependencyType ?? string.Empty).Trim().ToLowerInvariant();
            dependency.DependencyType = type.Length == 0 ? "required" : type;
        }
    }
}
