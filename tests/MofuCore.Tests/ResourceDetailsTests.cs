using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using MofuCore.Download.Modrinth;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// A/B：Modrinth 项目详情、画廊、版本列表、最新版本选择、更新日志、一站式详情页与缓存/错误语义。
/// 全部使用注入的假 HTTP，不访问真实网络。
/// </summary>
[Collection("ResourceApi")]
public sealed class ResourceDetailsTests : IDisposable
{
    private const string OfficialRoot = "https://official.test/v2";
    private const string MirrorRoot = "https://mirror.test/v2";

    private readonly StubHttpHandler _handler = new();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    private readonly HttpClient _client;

    public ResourceDetailsTests()
    {
        _client = new HttpClient(_handler);
        ModrinthApiClient.SetEndpoints(OfficialRoot, null);
        ModrinthApiClient.SetHttpForTests(_client);
        ModrinthResourceDetails.ClearCache();
        ModrinthResourceDetails.SetClockForTests(_clock);
        ModrinthResourceDetails.CacheDuration = TimeSpan.FromMinutes(5);
        ModrinthDependencyIndex.Shared.Clear();
    }

    public void Dispose()
    {
        ModrinthApiClient.SetHttpForTests(null);
        ModrinthApiClient.ResetEndpoints();
        ModrinthResourceDetails.ClearCache();
        ModrinthResourceDetails.SetClockForTests(null);
        ModrinthResourceDetails.CacheDuration = TimeSpan.FromMinutes(5);
        ModrinthDependencyIndex.Shared.Clear();
        _client.Dispose();
    }

    private FakeModrinthServer UseServer(FakeModrinthServer server)
    {
        _handler.Responder = server.Respond;
        return server;
    }

    // ---------- A. 项目详情 ----------

    private const string FullProjectJson = """
    {
      "id": "PROJ0001",
      "slug": "demo-project",
      "title": "Demo Project",
      "description": "A demo resource",
      "body": "# Demo\n\nSome **markdown** body.",
      "project_type": "mod",
      "icon_url": "https://cdn.example/icon.png",
      "downloads": 1234567,
      "followers": 4321,
      "categories": ["optimization", "library"],
      "additional_categories": ["utility", "library"],
      "game_versions": ["1.21.1", "1.21.4"],
      "loaders": ["fabric", "neoforge"],
      "published": "2024-01-02T03:04:05Z",
      "updated": "2026-02-03T04:05:06Z",
      "license": {"id": "MIT", "name": "MIT License", "url": "https://license.example/mit"},
      "source_url": "https://github.com/example/demo",
      "issues_url": "https://github.com/example/demo/issues",
      "wiki_url": "",
      "discord_url": null,
      "donation_urls": [{"id": "ko-fi", "platform": "Ko-fi", "url": "https://ko-fi.example/demo"}],
      "client_side": "required",
      "server_side": "unsupported",
      "gallery": [
        {"url": "https://cdn.example/g2_350.webp", "raw_url": "https://cdn.example/g2.webp", "featured": false, "title": "Second", "description": "Second image", "created": "2025-01-01T00:00:00Z", "ordering": 2},
        {"url": "https://cdn.example/g0_350.webp", "raw_url": "https://cdn.example/g0.webp", "featured": true, "title": "Featured", "description": "Featured image", "created": "2025-01-01T00:00:00Z", "ordering": 0},
        {"url": "", "raw_url": "", "featured": false, "title": "Broken", "ordering": 1},
        {"url": "https://cdn.example/g1_350.webp", "raw_url": "https://cdn.example/g1.webp", "featured": false, "title": "Middle", "description": null, "ordering": 1}
      ],
      "status": "approved"
    }
    """;

    [Fact]
    public async Task GetProjectAsync_parses_detail_gallery_links_and_computed_fields()
    {
        _handler.Responder = _ => ResourceApiTestSupport.RawJson(FullProjectJson);

        ModrinthProjectDetails? project = await ModrinthResourceDetails.GetProjectAsync("demo-project");

        Assert.NotNull(project);
        Assert.Equal("https://official.test/v2/project/demo-project", Assert.Single(_handler.Requests));
        Assert.Equal("PROJ0001", project!.ProjectId);
        Assert.Equal("demo-project", project.Slug);
        Assert.Equal("Demo Project", project.Title);
        Assert.Equal("A demo resource", project.Description);
        Assert.Equal("# Demo\n\nSome **markdown** body.", project.Body);
        Assert.Equal("mod", project.ProjectType);
        Assert.Equal("https://cdn.example/icon.png", project.IconUrl);
        Assert.Equal(1234567, project.Downloads);
        Assert.Equal(4321, project.Followers);
        Assert.Equal(4321, project.Follows);
        Assert.Equal(["optimization", "library", "utility"], project.Categories);
        Assert.Equal(["utility", "library"], project.AdditionalCategories);
        // 加载器 + 分类并集，按字母序（与搜索接口 display_categories 口径一致）
        Assert.Equal(["fabric", "library", "neoforge", "optimization", "utility"], project.DisplayCategories);
        Assert.Equal(["1.21.1", "1.21.4"], project.GameVersions);
        Assert.Equal(["fabric", "neoforge"], project.Loaders);
        Assert.Equal("2024-01-02T03:04:05Z", project.DatePublished);
        Assert.Equal("2026-02-03T04:05:06Z", project.DateUpdated);
        Assert.Equal("MIT License", project.LicenseName);
        Assert.Equal("https://license.example/mit", project.LicenseUrl);
        Assert.Equal("https://github.com/example/demo", project.SourceUrl);
        Assert.Equal("https://github.com/example/demo/issues", project.IssuesUrl);
        Assert.Equal("", project.WikiUrl);
        Assert.Equal("", project.DiscordUrl);
        ModrinthDonationLink donation = Assert.Single(project.DonationUrls);
        Assert.Equal("ko-fi", donation.Id);
        Assert.Equal("Ko-fi", donation.Platform);
        Assert.Equal("https://ko-fi.example/demo", donation.Url);
        Assert.Equal("required", project.ClientSide);
        Assert.Equal("unsupported", project.ServerSide);
        Assert.Equal("必需", project.ClientSideDisplay);
        Assert.Equal("不支持", project.ServerSideDisplay);
        Assert.True(project.IsClientSupported);
        Assert.False(project.IsServerSupported);
        Assert.Equal("approved", project.Status);

        // 画廊：过滤无地址项、按 ordering 升序（稳定），保留原始字段
        Assert.Equal(3, project.Gallery.Count);
        Assert.Equal(["Featured", "Middle", "Second"], project.Gallery.Select(image => image.Title));
        Assert.Equal([0, 1, 2], project.Gallery.Select(image => image.Ordering));
        Assert.True(project.Gallery[0].Featured);
        Assert.Equal("https://cdn.example/g0.webp", project.Gallery[0].RawUrl);
        Assert.Equal("", project.Gallery[1].Description);
        Assert.Equal("Second image", project.Gallery[2].Description);
        Assert.Same(project.Gallery[0], project.FeaturedGalleryImage);
        Assert.Equal("https://cdn.example/g0.webp", project.FeaturedGalleryImage!.BestUrl);
        Assert.Equal("https://cdn.example/g0.webp", project.CoverImageUrl);
        Assert.True(project.HasGallery);

        Assert.Equal("https://modrinth.com/mod/demo-project", project.WebUrl);
        Assert.Equal("1.2M 下载", project.DownloadsDisplay);
        Assert.Equal("4.3K ⭐", project.FollowsDisplay);
        Assert.Equal("模组", project.TypeDisplay);
    }

    [Fact]
    public async Task GetProjectAsync_falls_back_to_license_id_and_icon_when_gallery_absent()
    {
        _handler.Responder = _ => ResourceApiTestSupport.RawJson("""
        {
          "id": "AANobbMI", "slug": "sodium", "title": "Sodium", "description": "d", "body": "", "project_type": "mod",
          "icon_url": "https://cdn.example/icon.png", "downloads": 10, "followers": 5,
          "categories": ["optimization"], "additional_categories": [], "game_versions": ["1.21.1"], "loaders": ["fabric"],
          "published": "2021-01-03T00:53:34Z", "updated": "2026-01-01T00:00:00Z",
          "license": {"id": "LicenseRef-Polyform-Shield-1.0.0", "name": "", "url": "https://example/license"},
          "client_side": "optional", "server_side": "optional", "gallery": [], "status": "approved"
        }
        """);

        ModrinthProjectDetails? project = await ModrinthResourceDetails.GetProjectAsync("sodium");

        Assert.NotNull(project);
        Assert.Equal("LicenseRef-Polyform-Shield-1.0.0", project!.LicenseName);
        Assert.Null(project.FeaturedGalleryImage);
        Assert.False(project.HasGallery);
        Assert.Equal("https://cdn.example/icon.png", project.CoverImageUrl);
        Assert.Equal("", project.SourceUrl);
        Assert.Equal("", project.IssuesUrl);
        Assert.Equal("", project.WikiUrl);
        Assert.Equal("", project.DiscordUrl);
        Assert.Empty(project.DonationUrls);
        Assert.Equal(["fabric", "optimization"], project.DisplayCategories);
        Assert.Equal("可选", project.ClientSideDisplay);
        Assert.Equal("https://modrinth.com/mod/sodium", project.WebUrl);
    }

    [Fact]
    public async Task GetProjectAsync_returns_null_on_404_and_negative_caches()
    {
        _handler.Responder = _ => ResourceApiTestSupport.Empty(HttpStatusCode.NotFound);

        Assert.Null(await ModrinthResourceDetails.GetProjectAsync("missing-project"));
        Assert.Null(await ModrinthResourceDetails.GetProjectAsync("missing-project"));
        Assert.Single(_handler.Requests);
    }

    [Fact]
    public async Task GetProjectAsync_throws_on_network_error_and_does_not_cache_failure()
    {
        int attempts = 0;
        _handler.Responder = _ =>
        {
            attempts++;
            throw new HttpRequestException("dns failure");
        };

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() => ModrinthResourceDetails.GetProjectAsync("demo"));
        Assert.Contains("Modrinth 接口访问失败", error.Message);
        // 现有 ModrinthApiClient 对网络错误会重试一次（同一官方地址），故单次调用 2 次尝试
        Assert.Equal(2, attempts);

        // 失败不应被缓存：下次仍会重试
        await Assert.ThrowsAsync<InvalidOperationException>(() => ModrinthResourceDetails.GetProjectAsync("demo"));
        Assert.Equal(4, attempts);
    }

    [Fact]
    public async Task GetProjectAsync_throws_on_5xx_and_exposes_status_code()
    {
        _handler.Responder = _ => ResourceApiTestSupport.Empty(HttpStatusCode.InternalServerError);

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() => ModrinthResourceDetails.GetProjectAsync("demo"));
        Assert.Equal(500, ModrinthApiClient.StatusOf(error));
        Assert.False(ModrinthApiClient.IsNotFound(error));
        // 500 属于可重试错误：无镜像时同一官方地址重试一次
        Assert.Equal(2, _handler.Requests.Count);
    }

    [Fact]
    public async Task GetProjectAsync_throws_on_invalid_json()
    {
        _handler.Responder = _ => ResourceApiTestSupport.RawJson("not-json-at-all");

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() => ModrinthResourceDetails.GetProjectAsync("demo"));
        Assert.Contains("解析失败", error.Message);
        Assert.IsType<JsonException>(error.InnerException);
        Assert.Null(ModrinthApiClient.StatusOf(error));
    }

    [Fact]
    public async Task GetProjectAsync_rejects_blank_identifier()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => ModrinthResourceDetails.GetProjectAsync("  "));
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task GetProjectAsync_falls_back_to_mirror_when_official_unreachable()
    {
        ModrinthApiClient.SetEndpoints(OfficialRoot, MirrorRoot);
        ModrinthResourceDetails.ClearCache();
        _handler.Responder = request =>
        {
            if (request.RequestUri!.ToString().StartsWith(OfficialRoot, StringComparison.Ordinal)) throw new HttpRequestException("official down");
            return ResourceApiTestSupport.RawJson(FullProjectJson);
        };

        ModrinthProjectDetails? project = await ModrinthResourceDetails.GetProjectAsync("demo-project");

        Assert.NotNull(project);
        Assert.Equal("Demo Project", project!.Title);
        Assert.True(ModrinthResourceDetails.UsedMirror);
        Assert.Equal(2, _handler.Requests.Count);
        Assert.StartsWith(OfficialRoot + "/project/demo-project", _handler.Requests[0]);
        Assert.Equal(MirrorRoot + "/project/demo-project", _handler.Requests[1]);
    }

    [Fact]
    public async Task GetProjectAsync_does_not_trust_mirror_404_when_official_is_unreachable_or_negative_cache_it()
    {
        ModrinthApiClient.SetEndpoints(OfficialRoot, MirrorRoot);
        ModrinthResourceDetails.ClearCache();
        _handler.Responder = request =>
        {
            if (request.RequestUri!.ToString().StartsWith(OfficialRoot, StringComparison.Ordinal)) throw new HttpRequestException("official down");
            return ResourceApiTestSupport.Empty(HttpStatusCode.NotFound);
        };

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() => ModrinthResourceDetails.GetProjectAsync("missing"));
        Assert.False(ModrinthApiClient.IsNotFound(error));
        Assert.Null(ModrinthApiClient.StatusOf(error));
        Assert.Contains("official down", error.Message);
        Assert.Equal(3, _handler.Requests.Count); // 官方瞬时故障重试一次，其间只向镜像核实一次
        Assert.StartsWith(OfficialRoot, _handler.Requests[0]);
        Assert.StartsWith(MirrorRoot, _handler.Requests[1]);
        Assert.StartsWith(OfficialRoot, _handler.Requests[2]);
        Assert.False(ModrinthResourceDetails.UsedMirror);

        // 镜像的 404 不是官方结论：不能写负缓存，下一次仍从官方重新验证。
        InvalidOperationException again = await Assert.ThrowsAsync<InvalidOperationException>(() => ModrinthResourceDetails.GetProjectAsync("missing"));
        Assert.False(ModrinthApiClient.IsNotFound(again));
        Assert.Equal(6, _handler.Requests.Count);
        Assert.StartsWith(OfficialRoot, _handler.Requests[3]);
    }

    [Fact]
    public async Task GetProjectAsync_cache_returns_same_instance_and_expires_after_ttl()
    {
        int calls = 0;
        _handler.Responder = _ =>
        {
            calls++;
            return ResourceApiTestSupport.RawJson(FullProjectJson);
        };

        ModrinthProjectDetails? first = await ModrinthResourceDetails.GetProjectAsync("demo-project");
        ModrinthProjectDetails? second = await ModrinthResourceDetails.GetProjectAsync("demo-project");
        ModrinthProjectDetails? byId = await ModrinthResourceDetails.GetProjectAsync("PROJ0001");
        Assert.Same(first, second);
        Assert.Same(first, byId);
        Assert.Equal(1, calls);

        _clock.Advance(TimeSpan.FromMinutes(4));
        Assert.Same(first, await ModrinthResourceDetails.GetProjectAsync("demo-project"));
        Assert.Equal(1, calls);

        _clock.Advance(TimeSpan.FromMinutes(2)); // 超过 5 分钟 TTL
        ModrinthProjectDetails? refreshed = await ModrinthResourceDetails.GetProjectAsync("demo-project");
        Assert.NotNull(refreshed);
        Assert.NotSame(first, refreshed);
        Assert.Equal(2, calls);

        ModrinthResourceDetails.ClearCache();
        await ModrinthResourceDetails.GetProjectAsync("demo-project");
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task GetProjectsAsync_batches_ids_and_reports_missing_projects()
    {
        FakeModrinthServer server = UseServer(new FakeModrinthServer()
            .WithProject(new FakeProject("AAAA0001", "alpha", "Alpha"))
            .WithProject(new FakeProject("BBBB0002", "beta", "Beta")));

        IReadOnlyDictionary<string, ModrinthProjectDetails> result = await ModrinthResourceDetails.GetProjectsAsync(["AAAA0001", "BBBB0002", "GHOST999"]);

        Assert.Equal(1, server.CountRequests("/projects?"));
        Assert.Equal("Alpha", result["AAAA0001"].Title);
        Assert.Equal("Beta", result["BBBB0002"].Title);
        Assert.Equal("Alpha", result["alpha"].Title);
        Assert.False(result.ContainsKey("GHOST999"));
        // 缺失项目不抛异常；后续请求命中正/负缓存，不再发网络请求
        IReadOnlyDictionary<string, ModrinthProjectDetails> again = await ModrinthResourceDetails.GetProjectsAsync(["AAAA0001", "BBBB0002", "GHOST999"]);
        Assert.False(again.ContainsKey("GHOST999"));
        Assert.Equal(1, server.CountRequests("/projects?"));
        // 批量结果也写入单项目缓存
        Assert.NotNull(await ModrinthResourceDetails.GetProjectAsync("AAAA0001"));
        Assert.Equal(1, server.CountRequests("/projects?"));
        Assert.Equal(0, server.CountRequests("/project/AAAA0001"));
    }

    [Fact]
    public async Task GetProjectsAsync_chunks_requests_at_fifty_ids()
    {
        FakeModrinthServer server = new();
        List<string> ids = [];
        for (int index = 0; index < 60; index++)
        {
            string id = $"P{index:0000000}";
            ids.Add(id);
            server.WithProject(new FakeProject(id, "slug-" + index, "Title " + index));
        }
        UseServer(server);

        IReadOnlyDictionary<string, ModrinthProjectDetails> result = await ModrinthResourceDetails.GetProjectsAsync(ids);

        Assert.Equal(2, server.CountRequests("/projects?"));
        List<int> sizes = [];
        foreach (string url in server.Requests.Where(url => url.Contains("/projects?", StringComparison.Ordinal)))
        {
            string query = Uri.UnescapeDataString(new Uri(url).Query);
            string raw = query["?ids=".Length..];
            sizes.Add(JsonSerializer.Deserialize<string[]>(raw)!.Length);
        }
        Assert.Equal([50, 10], sizes);
        Assert.Equal(60, ids.Count(id => result.ContainsKey(id)));
        Assert.All(ids, id => Assert.Equal("Title " + int.Parse(id[1..]), result[id].Title));
    }

    // ---------- B. 版本 / 最新匹配 / 更新日志 ----------

    private static FakeModrinthServer VersionServer() => new FakeModrinthServer()
        .WithProject(new FakeProject("PROJ0001", "demo", "Demo Project", IconUrl: "https://cdn.example/demo.png"))
        .WithVersion(new FakeVersion("VER_OLD", "PROJ0001", "1.0.0", "2025-01-01T00:00:00Z", "release", Name: "[1.21.1] Demo 1.0.0", Changelog: "- old release notes"))
        .WithVersion(new FakeVersion("VER_MID", "PROJ0001", "1.1.0", "2026-01-15T00:00:00Z", "release", Name: "[1.21.1] Demo 1.1.0", Changelog: "- mid release notes"))
        .WithVersion(new FakeVersion("VER_BETA", "PROJ0001", "2.0.0-beta.1", "2026-02-01T12:30:00Z", "beta", Name: "[1.21.1] Demo 2.0.0-beta.1", Changelog: "# Beta\n- new stuff"))
        .WithVersion(new FakeVersion("VER_FORGE", "PROJ0001", "1.1.0-forge", "2026-03-01T00:00:00Z", "release", Name: "Forge build", Changelog: "- forge", GameVersions: ["1.21.1"], Loaders: ["forge"]))
        .WithVersion(new FakeVersion("VER_OTHER_MC", "PROJ0001", "3.0.0", "2026-04-01T00:00:00Z", "release", Name: "1.21.4 build", Changelog: "- other mc", GameVersions: ["1.21.4"], Loaders: ["fabric"]));

    [Fact]
    public async Task GetVersionsAsync_passes_filters_to_api_and_maps_versions()
    {
        FakeModrinthServer server = UseServer(VersionServer());

        IReadOnlyList<ModrinthVersion> versions = await ModrinthResourceDetails.GetVersionsAsync("demo", "1.21.1", "FABRIC");

        Assert.Equal(["VER_BETA", "VER_MID", "VER_OLD"], versions.Select(version => version.Id));
        string request = Assert.Single(server.Requests);
        Assert.Contains("/project/demo/version?", request);
        Assert.Contains("game_versions=", request);
        Assert.Contains("loaders=", request);
        string decodedQuery = Uri.UnescapeDataString(new Uri(request).Query);
        Assert.Contains("game_versions=[\"1.21.1\"]", decodedQuery);
        Assert.Contains("loaders=[\"fabric\"]", decodedQuery);
        ModrinthVersion beta = versions.Single(version => version.Id == "VER_BETA");
        Assert.Equal("PROJ0001", beta.ProjectId);
        Assert.Equal("[1.21.1] Demo 2.0.0-beta.1", beta.DisplayName);
        Assert.Equal("2.0.0-beta.1", beta.VersionNumber);
        Assert.Equal("beta", beta.VersionType);
        Assert.Equal("测试版", beta.VersionTypeDisplay);
        Assert.Equal("2026-02-01", beta.DateDisplay);
        Assert.Equal("# Beta\n- new stuff", beta.Changelog);
        Assert.Empty(beta.Dependencies);

        // 同一过滤条件命中缓存（按 slug 与规范 ID 都缓存）
        IReadOnlyList<ModrinthVersion> cached = await ModrinthResourceDetails.GetVersionsAsync("PROJ0001", "1.21.1", "fabric");
        Assert.Same(versions, cached);
        Assert.Single(server.Requests);

        // 不加过滤时拿到全部版本（含其它加载器/游戏版本）
        IReadOnlyList<ModrinthVersion> all = await ModrinthResourceDetails.GetVersionsAsync("PROJ0001");
        Assert.Equal(5, all.Count);
        Assert.Equal(["VER_OTHER_MC", "VER_FORGE", "VER_BETA", "VER_MID", "VER_OLD"], all.Select(version => version.Id));
        Assert.DoesNotContain("game_versions=", server.Requests[^1]);
        Assert.DoesNotContain("loaders=", server.Requests[^1]);
    }

    [Fact]
    public async Task GetVersionsForLoadersAsync_supports_multiple_filters()
    {
        FakeModrinthServer server = UseServer(VersionServer()
            .WithVersion(new FakeVersion("VER_FABRIC_1214", "PROJ0001", "3.1.0-fabric", "2026-04-02T00:00:00Z", "release", GameVersions: ["1.21.4"], Loaders: ["fabric"])));

        IReadOnlyList<ModrinthVersion> versions = await ModrinthResourceDetails.GetVersionsForLoadersAsync("PROJ0001", ["1.21.1", "1.21.4"], ["fabric", "quilt"]);

        Assert.Equal(["VER_FABRIC_1214", "VER_OTHER_MC", "VER_BETA", "VER_MID", "VER_OLD"], versions.Select(version => version.Id));
        Assert.Contains("game_versions=", server.Requests[0]);
        Assert.Contains("loaders=", server.Requests[0]);
    }

    [Fact]
    public async Task GetVersionsAsync_returns_empty_on_404_and_throws_on_network_error()
    {
        _handler.Responder = _ => ResourceApiTestSupport.Empty(HttpStatusCode.NotFound);
        Assert.Empty(await ModrinthResourceDetails.GetVersionsAsync("ghost-project"));

        ModrinthResourceDetails.ClearCache();
        _handler.Responder = _ => throw new HttpRequestException("offline");
        await Assert.ThrowsAsync<InvalidOperationException>(() => ModrinthResourceDetails.GetVersionsAsync("ghost-project"));
    }

    [Fact]
    public async Task GetVersionAsync_returns_null_for_404_and_400()
    {
        _handler.Responder = request =>
            request.RequestUri!.AbsolutePath.EndsWith("/version/bad-format", StringComparison.Ordinal)
                ? ResourceApiTestSupport.Empty(HttpStatusCode.BadRequest)
                : ResourceApiTestSupport.Empty(HttpStatusCode.NotFound);

        Assert.Null(await ModrinthResourceDetails.GetVersionAsync("zzzzzzzz"));
        Assert.Null(await ModrinthResourceDetails.GetVersionAsync("bad-format"));
        Assert.Equal(2, _handler.Requests.Count);

        // 版本不存在也缓存
        Assert.Null(await ModrinthResourceDetails.GetVersionAsync("zzzzzzzz"));
        Assert.Equal(2, _handler.Requests.Count);
    }

    [Fact]
    public async Task GetVersionAsync_throws_on_network_error()
    {
        _handler.Responder = _ => throw new HttpRequestException("offline");
        await Assert.ThrowsAsync<InvalidOperationException>(() => ModrinthResourceDetails.GetVersionAsync("VER_OLD"));
    }

    [Fact]
    public void SelectLatestVersion_uses_publish_date_and_prefers_release_when_asked()
    {
        ModrinthVersion old = new() { Id = "old", VersionType = "release", DatePublished = "2025-01-01T00:00:00Z" };
        ModrinthVersion mid = new() { Id = "mid", VersionType = "release", DatePublished = "2026-01-15T00:00:00Z" };
        ModrinthVersion beta = new() { Id = "beta", VersionType = "beta", DatePublished = "2026-02-01T12:30:00Z" };
        ModrinthVersion unparsable = new() { Id = "weird", VersionType = "alpha", DatePublished = "not-a-date" };

        // 列表顺序故意打乱：按时间取最新
        Assert.Equal("beta", ModrinthResourceDetails.SelectLatestVersion([old, beta, mid])!.Id);
        // preferRelease：只在 release 里选
        Assert.Equal("mid", ModrinthResourceDetails.SelectLatestVersion([old, beta, mid], preferRelease: true)!.Id);
        // 没有 release 时回退到任意类型最新
        Assert.Equal("beta", ModrinthResourceDetails.SelectLatestVersion([beta, unparsable], preferRelease: true)!.Id);
        // 无法解析的时间视为最旧，不抢走有效日期
        Assert.Equal("old", ModrinthResourceDetails.SelectLatestVersion([unparsable, old])!.Id);
        // 同时间保持列表中靠前者
        ModrinthVersion tieA = new() { Id = "tieA", VersionType = "release", DatePublished = "2026-01-01T00:00:00Z" };
        ModrinthVersion tieB = new() { Id = "tieB", VersionType = "release", DatePublished = "2026-01-01T00:00:00Z" };
        Assert.Equal("tieA", ModrinthResourceDetails.SelectLatestVersion([tieA, tieB])!.Id);
        // 空 / null
        Assert.Null(ModrinthResourceDetails.SelectLatestVersion([]));
        Assert.Null(ModrinthResourceDetails.SelectLatestVersion(null));
    }

    [Fact]
    public async Task GetLatestVersionAsync_applies_filters_and_selection()
    {
        UseServer(VersionServer());

        ModrinthVersion? latest = await ModrinthResourceDetails.GetLatestVersionAsync("demo", "1.21.1", "fabric");
        Assert.NotNull(latest);
        Assert.Equal("VER_BETA", latest!.Id); // 1.21.1 + fabric 中发布日期最新（2026-02-01 的 beta）

        // preferRelease：只在 release 中选 → VER_MID（2026-01-15）
        ModrinthVersion? stable = await ModrinthResourceDetails.GetLatestVersionAsync("demo", "1.21.1", "fabric", preferRelease: true);
        Assert.Equal("VER_MID", stable!.Id);

        // 1.21.4 没有任何 quilt 版本；fabric 命中 VER_OTHER_MC
        ModrinthVersion? quilt = await ModrinthResourceDetails.GetLatestVersionAsync("demo", "1.21.4", "quilt");
        Assert.Null(quilt);
        ModrinthVersion? mc1214 = await ModrinthResourceDetails.GetLatestVersionAsync("demo", "1.21.4", "fabric");
        Assert.Equal("VER_OTHER_MC", mc1214!.Id);
    }

    [Fact]
    public async Task GetChangelogAsync_for_selected_version_returns_name_date_type_and_markdown()
    {
        UseServer(VersionServer());

        ModrinthVersionChangelog? changelog = await ModrinthResourceDetails.GetChangelogAsync("demo", versionId: "VER_BETA");

        Assert.NotNull(changelog);
        Assert.Equal("VER_BETA", changelog!.VersionId);
        Assert.Equal("PROJ0001", changelog.ProjectId);
        Assert.Equal("[1.21.1] Demo 2.0.0-beta.1", changelog.VersionName);
        Assert.Equal("2.0.0-beta.1", changelog.VersionNumber);
        Assert.Equal("beta", changelog.VersionType);
        Assert.Equal("测试版", changelog.VersionTypeDisplay);
        Assert.Equal("2026-02-01T12:30:00Z", changelog.DatePublished);
        Assert.Equal("2026-02-01", changelog.DateDisplay);
        Assert.Equal("# Beta\n- new stuff", changelog.Changelog);
        Assert.True(changelog.HasChangelog);
        Assert.Equal(["1.21.1"], changelog.GameVersions);
        Assert.Equal(["fabric"], changelog.Loaders);
    }

    [Fact]
    public async Task GetChangelogAsync_without_selected_version_uses_latest_matching()
    {
        UseServer(VersionServer());

        // 1.21.4 + fabric → VER_OTHER_MC
        ModrinthVersionChangelog? changelog = await ModrinthResourceDetails.GetChangelogAsync("demo", gameVersion: "1.21.4", loader: "fabric");
        Assert.NotNull(changelog);
        Assert.Equal("VER_OTHER_MC", changelog!.VersionId);
        Assert.Equal("1.21.4 build", changelog.VersionName);
        Assert.Equal("正式版", changelog.VersionTypeDisplay);
        Assert.Equal("2026-04-01", changelog.DateDisplay);
        Assert.Equal("- other mc", changelog.Changelog);
        Assert.True(changelog.HasChangelog);

        // 不存在的项目 → null
        Assert.Null(await ModrinthResourceDetails.GetChangelogAsync("ghost-project"));
        // 版本不存在 → null
        Assert.Null(await ModrinthResourceDetails.GetChangelogForVersionAsync("NOPE"));
        // 空项目 + 空版本 → ArgumentException
        await Assert.ThrowsAsync<ArgumentException>(() => ModrinthResourceDetails.GetChangelogAsync(" "));
    }

    [Fact]
    public async Task GetChangelogForVersionAsync_handles_missing_changelog()
    {
        UseServer(VersionServer().WithVersion(new FakeVersion("VER_SILENT", "PROJ0001", "1.2.0", "2026-01-20T00:00:00Z", "alpha", Changelog: null)));

        ModrinthVersionChangelog? changelog = await ModrinthResourceDetails.GetChangelogForVersionAsync("VER_SILENT");

        Assert.NotNull(changelog);
        Assert.Equal("", changelog!.Changelog);
        Assert.False(changelog.HasChangelog);
        Assert.Equal("内测版", changelog.VersionTypeDisplay);
        Assert.Equal("1.2.0", changelog.VersionName); // Name 缺省回退 VersionNumber
    }

    // ---------- B+. 一站式详情页 ----------

    [Fact]
    public async Task GetProjectPageAsync_bundles_project_versions_selected_version_and_changelog()
    {
        FakeModrinthServer server = UseServer(VersionServer());

        ModrinthProjectPage page = await ModrinthResourceDetails.GetProjectPageAsync("demo", gameVersion: "1.21.1", loader: "fabric");

        Assert.False(page.IsNotFound);
        Assert.NotNull(page.Project);
        Assert.Equal("Demo Project", page.Project!.Title);
        Assert.Equal("https://cdn.example/demo.png", page.Project.IconUrl);
        Assert.Equal(["VER_BETA", "VER_MID", "VER_OLD"], page.Versions.Select(version => version.Id));
        Assert.NotNull(page.SelectedVersion);
        Assert.Equal("VER_BETA", page.SelectedVersion!.Id);
        Assert.NotNull(page.Changelog);
        Assert.Equal("VER_BETA", page.Changelog!.VersionId);
        Assert.Equal("# Beta\n- new stuff", page.Changelog.Changelog);
        Assert.Equal("测试版", page.Changelog.VersionTypeDisplay);
        Assert.Empty(page.Warnings);
        Assert.True(page.HasVersions);
        Assert.Equal("Demo Project", page.ProjectTitle);
        // 未指定 selectedVersionId 时不应单独请求 /version/{id}
        Assert.Equal(0, server.CountRequests("/version/"));
    }

    [Fact]
    public async Task GetProjectPageAsync_uses_explicit_selected_version_and_its_changelog()
    {
        FakeModrinthServer server = UseServer(VersionServer());

        ModrinthProjectPage page = await ModrinthResourceDetails.GetProjectPageAsync("demo", selectedVersionId: "VER_BETA", gameVersion: "1.21.1", loader: "fabric");

        Assert.NotNull(page.SelectedVersion);
        Assert.Equal("VER_BETA", page.SelectedVersion!.Id);
        Assert.Equal("VER_BETA", page.Changelog!.VersionId);
        Assert.Equal("# Beta\n- new stuff", page.Changelog.Changelog);
        Assert.Equal(3, page.Versions.Count);
        Assert.Empty(page.Warnings);
        Assert.Equal(1, server.CountRequests("/version/VER_BETA"));
    }

    [Fact]
    public async Task GetProjectPageAsync_falls_back_to_latest_with_warning_when_selected_version_missing_or_foreign()
    {
        UseServer(VersionServer());

        ModrinthProjectPage missing = await ModrinthResourceDetails.GetProjectPageAsync("demo", selectedVersionId: "NOPE", gameVersion: "1.21.1", loader: "fabric");
        Assert.Equal("VER_BETA", missing.SelectedVersion!.Id);
        Assert.Equal("VER_BETA", missing.Changelog!.VersionId);
        Assert.Contains(missing.Warnings, warning => warning.Contains("NOPE") && warning.Contains("已回退"));

        ModrinthResourceDetails.ClearCache();
        // 属于别的项目的版本：不能展示成当前项目的版本
        _handler.Responder = request =>
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/version/FOREIGN01", StringComparison.Ordinal))
            {
                return ResourceApiTestSupport.Json(new
                {
                    id = "FOREIGN01", project_id = "OTHERPRJ", name = "Foreign", version_number = "9.9.9", changelog = "- foreign",
                    game_versions = new[] { "1.21.1" }, loaders = new[] { "fabric" }, date_published = "2026-05-01T00:00:00Z", version_type = "release",
                    files = Array.Empty<object>(), dependencies = Array.Empty<object>(),
                });
            }
            return VersionServer().Respond(request);
        };
        ModrinthProjectPage foreign = await ModrinthResourceDetails.GetProjectPageAsync("demo", selectedVersionId: "FOREIGN01", gameVersion: "1.21.1", loader: "fabric");
        Assert.Equal("VER_BETA", foreign.SelectedVersion!.Id);
        Assert.DoesNotContain("foreign", foreign.Changelog!.Changelog);
        Assert.Contains(foreign.Warnings, warning => warning.Contains("FOREIGN01") && warning.Contains("不属于"));
    }

    [Fact]
    public async Task GetProjectPageAsync_returns_not_found_page_without_version_requests()
    {
        FakeModrinthServer server = UseServer(new FakeModrinthServer());

        ModrinthProjectPage page = await ModrinthResourceDetails.GetProjectPageAsync("ghost", selectedVersionId: "ANY", gameVersion: "1.21.1", loader: "fabric");

        Assert.True(page.IsNotFound);
        Assert.Null(page.Project);
        Assert.Null(page.SelectedVersion);
        Assert.Null(page.Changelog);
        Assert.Empty(page.Versions);
        Assert.Equal(0, server.CountRequests("/version"));
        Assert.Equal(0, server.CountRequests("/project/ghost/version"));
        Assert.Equal("", page.ProjectTitle);
    }

    [Fact]
    public async Task GetProjectPageAsync_keeps_project_when_versions_fail_and_reports_warning()
    {
        _handler.Responder = request =>
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/v2/project/demo-project") return ResourceApiTestSupport.RawJson(FullProjectJson);
            if (path.EndsWith("/version", StringComparison.Ordinal)) return ResourceApiTestSupport.Empty(HttpStatusCode.InternalServerError);
            return ResourceApiTestSupport.Empty(HttpStatusCode.NotFound);
        };

        ModrinthProjectPage page = await ModrinthResourceDetails.GetProjectPageAsync("demo-project", gameVersion: "1.21.1", loader: "fabric");

        Assert.NotNull(page.Project);
        Assert.Equal("Demo Project", page.Project!.Title);
        Assert.Empty(page.Versions);
        Assert.Null(page.SelectedVersion);
        Assert.Null(page.Changelog);
        Assert.Contains(page.Warnings, warning => warning.Contains("读取版本列表失败"));
    }

    [Fact]
    public async Task GetProjectPageAsync_throws_when_project_network_fails()
    {
        _handler.Responder = _ => throw new HttpRequestException("offline");

        await Assert.ThrowsAsync<InvalidOperationException>(() => ModrinthResourceDetails.GetProjectPageAsync("demo"));
    }
}
