using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Xunit;

namespace MofuCore.Tests;

/// <summary>资源详情/星图/CurseForge 目录测试共用：静态测试钩子会相互影响，统一放进禁止并行的 collection。</summary>
[CollectionDefinition("ResourceApi", DisableParallelization = true)]
public sealed class ResourceApiCollection
{
}

internal sealed class StubHttpHandler : HttpMessageHandler
{
    public Func<HttpRequestMessage, HttpResponseMessage> Responder { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.NotFound);

    public List<string> Requests { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        lock (Requests)
        {
            Requests.Add(request.RequestUri?.ToString() ?? string.Empty);
        }
        return Task.FromResult(Responder(request));
    }
}

internal sealed class FakeTimeProvider : TimeProvider
{
    private DateTimeOffset _now;

    public FakeTimeProvider(DateTimeOffset start) => _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan delta) => _now += delta;
}

internal static class ResourceApiTestSupport
{
    public static HttpResponseMessage Json(object? payload, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json") };

    public static HttpResponseMessage RawJson(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Empty(HttpStatusCode status) => new(status);

    public static HttpResponseMessage Text(string text, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(text, Encoding.UTF8, "text/plain") };

    public static string QueryValue(HttpRequestMessage request, string key)
    {
        string query = request.RequestUri?.Query ?? string.Empty;
        foreach (string pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int index = pair.IndexOf('=');
            if (index < 0) continue;
            if (string.Equals(Uri.UnescapeDataString(pair[..index]), key, StringComparison.OrdinalIgnoreCase))
            {
                return Uri.UnescapeDataString(pair[(index + 1)..]);
            }
        }
        return string.Empty;
    }
}

internal sealed record FakeProject(
    string Id,
    string Slug,
    string Title,
    string Description = "",
    string ProjectType = "mod",
    string IconUrl = "",
    long Downloads = 1000,
    long Followers = 100,
    string[]? Loaders = null,
    string[]? GameVersions = null,
    string[]? Categories = null);

internal sealed record FakeDependency(string? ProjectId = null, string? VersionId = null, string DependencyType = "required");

internal sealed record FakeVersion(
    string Id,
    string ProjectId,
    string VersionNumber,
    string DatePublished,
    string VersionType = "release",
    string? Name = null,
    string? Changelog = null,
    string[]? GameVersions = null,
    string[]? Loaders = null,
    IReadOnlyList<FakeDependency>? Dependencies = null);

/// <summary>
/// 假的 Modrinth v2 服务端：内存里的项目/版本，按真实 API 的路径与过滤语义响应，便于星图测试精确断言请求。
/// 支持 /project/{id|slug}、/project/{id}/version、/version/{id}、/projects?ids=[...]。
/// </summary>
internal sealed class FakeModrinthServer
{
    private readonly Dictionary<string, FakeProject> _projects = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FakeVersion> _versions = [];

    public List<string> Requests { get; } = [];

    /// <summary>返回非 null 时直接作为响应（用于模拟 500/网络异常等）；返回 null 走默认路由。</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? Override { get; set; }

    public FakeModrinthServer WithProject(FakeProject project)
    {
        _projects[project.Id] = project;
        return this;
    }

    public FakeModrinthServer WithVersion(FakeVersion version)
    {
        _versions.Add(version);
        return this;
    }

    public FakeProject? FindProject(string idOrSlug) =>
        _projects.Values.FirstOrDefault(project => project.Id.Equals(idOrSlug, StringComparison.OrdinalIgnoreCase) || project.Slug.Equals(idOrSlug, StringComparison.OrdinalIgnoreCase));

    public int CountRequests(string contains)
    {
        lock (Requests)
        {
            return Requests.Count(url => url.Contains(contains, StringComparison.Ordinal));
        }
    }

    public HttpResponseMessage Respond(HttpRequestMessage request)
    {
        string url = request.RequestUri?.ToString() ?? string.Empty;
        lock (Requests)
        {
            Requests.Add(url);
        }
        HttpResponseMessage? overridden = Override?.Invoke(request);
        if (overridden is not null) return overridden;

        string absolutePath = request.RequestUri!.AbsolutePath;
        string path = absolutePath.StartsWith("/v2", StringComparison.Ordinal) ? absolutePath[3..] : absolutePath;
        Dictionary<string, string> query = ParseQuery(request.RequestUri.Query);

        if (string.Equals(path, "/projects", StringComparison.Ordinal))
        {
            List<FakeProject> found = [];
            foreach (string id in ReadStringArray(query, "ids"))
            {
                FakeProject? project = FindProject(id);
                if (project is not null && !found.Contains(project)) found.Add(project);
            }
            return ResourceApiTestSupport.Json(found.Select(ProjectJson).ToList());
        }

        if (path.StartsWith("/project/", StringComparison.Ordinal))
        {
            string rest = Uri.UnescapeDataString(path["/project/".Length..]);
            if (rest.EndsWith("/version", StringComparison.Ordinal))
            {
                string key = rest[..^"/version".Length];
                FakeProject? project = FindProject(key);
                if (project is null) return ResourceApiTestSupport.Empty(HttpStatusCode.NotFound);
                IEnumerable<FakeVersion> versions = _versions.Where(version => version.ProjectId.Equals(project.Id, StringComparison.OrdinalIgnoreCase));
                if (query.TryGetValue("game_versions", out string? gvRaw))
                {
                    string[] wanted = DeserializeStringArray(gvRaw);
                    if (wanted.Length > 0)
                    {
                        versions = versions.Where(version => (version.GameVersions ?? ["1.21.1"]).Any(value => wanted.Contains(value, StringComparer.OrdinalIgnoreCase)));
                    }
                }
                if (query.TryGetValue("loaders", out string? ldRaw))
                {
                    string[] wanted = DeserializeStringArray(ldRaw);
                    if (wanted.Length > 0)
                    {
                        versions = versions.Where(version => (version.Loaders ?? ["fabric"]).Any(value => wanted.Contains(value, StringComparer.OrdinalIgnoreCase)));
                    }
                }
                List<FakeVersion> ordered = versions.OrderByDescending(version => version.DatePublished, StringComparer.Ordinal).ToList();
                return ResourceApiTestSupport.Json(ordered.Select(VersionJson).ToList());
            }

            FakeProject? single = FindProject(rest);
            return single is null ? ResourceApiTestSupport.Empty(HttpStatusCode.NotFound) : ResourceApiTestSupport.Json(ProjectJson(single));
        }

        if (path.StartsWith("/version/", StringComparison.Ordinal))
        {
            string id = Uri.UnescapeDataString(path["/version/".Length..]);
            FakeVersion? version = _versions.FirstOrDefault(item => item.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            return version is null ? ResourceApiTestSupport.Empty(HttpStatusCode.NotFound) : ResourceApiTestSupport.Json(VersionJson(version));
        }

        return ResourceApiTestSupport.Empty(HttpStatusCode.NotFound);
    }

    private static object ProjectJson(FakeProject project) => new
    {
        id = project.Id,
        slug = project.Slug,
        title = project.Title,
        description = project.Description,
        body = "# " + project.Title,
        project_type = project.ProjectType,
        icon_url = project.IconUrl,
        downloads = project.Downloads,
        followers = project.Followers,
        categories = project.Categories ?? new[] { "optimization" },
        additional_categories = Array.Empty<string>(),
        game_versions = project.GameVersions ?? new[] { "1.21.1" },
        loaders = project.Loaders ?? new[] { "fabric" },
        published = "2026-01-01T00:00:00Z",
        updated = "2026-01-02T00:00:00Z",
        license = new { id = "MIT", name = "MIT License", url = (string?)null },
        source_url = (string?)null,
        issues_url = (string?)null,
        wiki_url = (string?)null,
        discord_url = (string?)null,
        donation_urls = Array.Empty<object>(),
        client_side = "required",
        server_side = "optional",
        gallery = Array.Empty<object>(),
        status = "approved",
    };

    private static object VersionJson(FakeVersion version) => new
    {
        id = version.Id,
        project_id = version.ProjectId,
        name = version.Name ?? version.VersionNumber,
        version_number = version.VersionNumber,
        changelog = version.Changelog,
        game_versions = version.GameVersions ?? new[] { "1.21.1" },
        loaders = version.Loaders ?? new[] { "fabric" },
        date_published = version.DatePublished,
        version_type = version.VersionType,
        files = Array.Empty<object>(),
        dependencies = (version.Dependencies ?? []).Select(dependency => new
        {
            project_id = dependency.ProjectId,
            version_id = dependency.VersionId,
            file_name = (string?)null,
            dependency_type = dependency.DependencyType,
        }).ToArray(),
        environment = "client",
    };

    private static Dictionary<string, string> ParseQuery(string query)
    {
        Dictionary<string, string> result = new(StringComparer.OrdinalIgnoreCase);
        string trimmed = query.TrimStart('?');
        if (trimmed.Length == 0) return result;
        foreach (string pair in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int index = pair.IndexOf('=');
            if (index < 0)
            {
                result[Uri.UnescapeDataString(pair)] = string.Empty;
                continue;
            }
            result[Uri.UnescapeDataString(pair[..index])] = Uri.UnescapeDataString(pair[(index + 1)..]);
        }
        return result;
    }

    private static string[] ReadStringArray(Dictionary<string, string> query, string key) =>
        query.TryGetValue(key, out string? raw) ? DeserializeStringArray(raw) : [];

    private static string[] DeserializeStringArray(string raw)
    {
        try
        {
            return JsonSerializer.Deserialize<string[]>(raw) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
