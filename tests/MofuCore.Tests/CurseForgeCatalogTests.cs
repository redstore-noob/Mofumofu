using System.Net;
using System.Net.Http;
using MofuCore.Download.CurseForge;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// D：CurseForge 目录客户端（搜索、项目详情/描述 HTML/截图、文件与更新日志、下载地址解析、403/401/网络错误）。
/// 全部使用注入的假 HTTP 与假 API 根地址，不访问真实网络、不使用真实 API Key。
/// </summary>
[Collection("ResourceApi")]
public sealed class CurseForgeCatalogTests : IDisposable
{
    private const string ApiRoot = "https://curseforge.test/v1";
    private const string TestKey = "test-api-key";

    private readonly StubHttpHandler _handler = new();
    private readonly HttpClient _client;
    private readonly CurseForgeCatalog _catalog;

    public CurseForgeCatalogTests()
    {
        _client = new HttpClient(_handler);
        _catalog = new CurseForgeCatalog(TestKey, _client, ApiRoot);
    }

    public void Dispose() => _client.Dispose();

    private FakeCurseForgeServer UseServer(FakeCurseForgeServer server)
    {
        _handler.Responder = server.Respond;
        return server;
    }

    // ---------- 测试数据 ----------

    private sealed class FakeCurseForgeServer
    {
        public Dictionary<string, Func<HttpRequestMessage, HttpResponseMessage>> Routes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Urls { get; } = [];
        public List<string?> ApiKeys { get; } = [];
        public List<string> Queries { get; } = [];
        public List<string?> Accepts { get; } = [];

        public FakeCurseForgeServer On(string absolutePath, Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            Routes[absolutePath] = responder;
            return this;
        }

        public FakeCurseForgeServer OnJson(string absolutePath, object? payload, HttpStatusCode status = HttpStatusCode.OK)
        {
            Routes[absolutePath] = _ => ResourceApiTestSupport.Json(payload, status);
            return this;
        }

        public FakeCurseForgeServer OnStatus(string absolutePath, HttpStatusCode status, string body = "")
        {
            Routes[absolutePath] = _ => string.IsNullOrEmpty(body) ? ResourceApiTestSupport.Empty(status) : ResourceApiTestSupport.Text(body, status);
            return this;
        }

        public HttpResponseMessage Respond(HttpRequestMessage request)
        {
            string url = request.RequestUri!.ToString();
            lock (Urls)
            {
                Urls.Add(url);
                ApiKeys.Add(request.Headers.TryGetValues("x-api-key", out IEnumerable<string>? keys) ? keys.FirstOrDefault() : null);
                Queries.Add(Uri.UnescapeDataString(request.RequestUri.Query));
                Accepts.Add(request.Headers.TryGetValues("Accept", out IEnumerable<string>? accepts) ? accepts.FirstOrDefault() : null);
            }
            string path = request.RequestUri.AbsolutePath;
            return Routes.TryGetValue(path, out Func<HttpRequestMessage, HttpResponseMessage>? responder)
                ? responder(request)
                : ResourceApiTestSupport.Empty(HttpStatusCode.NotFound);
        }

        public Dictionary<string, string> QueryAt(int index) => ParseQuery(Queries[index]);

        public void Clear()
        {
            Urls.Clear();
            ApiKeys.Clear();
            Queries.Clear();
            Accepts.Clear();
        }
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        Dictionary<string, string> result = new(StringComparer.OrdinalIgnoreCase);
        foreach (string pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int index = pair.IndexOf('=');
            if (index < 0)
            {
                result[pair] = string.Empty;
                continue;
            }
            result[pair[..index]] = pair[(index + 1)..];
        }
        return result;
    }

    private static object DataPayload(object? data) => new Dictionary<string, object?> { ["data"] = data };

    private static object ListPayload(object? data, int index, int pageSize, int resultCount, long totalCount) => new Dictionary<string, object?>
    {
        ["data"] = data,
        ["pagination"] = new Dictionary<string, object?>
        {
            ["index"] = index,
            ["pageSize"] = pageSize,
            ["resultCount"] = resultCount,
            ["totalCount"] = totalCount,
        },
    };

    private static object[] DefaultHashes() =>
    [
        new Dictionary<string, object?> { ["value"] = new string('a', 40), ["algo"] = 1 },
        new Dictionary<string, object?> { ["value"] = new string('b', 32), ["algo"] = 2 },
        new Dictionary<string, object?> { ["value"] = new string('c', 64), ["algo"] = 3 },
        new Dictionary<string, object?> { ["value"] = new string('d', 128), ["algo"] = 4 },
    ];

    private static Dictionary<string, object?> CfFile(
        int id,
        int modId,
        string fileName,
        string date,
        int releaseType = 1,
        string? downloadUrl = null,
        object[]? hashes = null,
        object[]? dependencies = null,
        string[]? gameVersions = null) => new()
    {
        ["id"] = id,
        ["gameId"] = 432,
        ["modId"] = modId,
        ["isAvailable"] = true,
        ["displayName"] = "Demo " + fileName,
        ["fileName"] = fileName,
        ["releaseType"] = releaseType,
        ["fileStatus"] = 10,
        ["hashes"] = hashes ?? DefaultHashes(),
        ["fileDate"] = date,
        ["fileLength"] = 1048576L,
        ["downloadCount"] = 5000L,
        ["downloadUrl"] = downloadUrl,
        ["gameVersions"] = gameVersions ?? new[] { "1.21.1", "Fabric" },
        ["dependencies"] = dependencies ?? Array.Empty<object>(),
        ["fileFingerprint"] = 123456789L,
    };

    private static Dictionary<string, object?> CfScreenshot(int id, int modId, string title, string url, int displayOrder) => new()
    {
        ["id"] = id,
        ["modId"] = modId,
        ["title"] = title,
        ["description"] = "desc " + title,
        ["thumbnailUrl"] = url + "?thumb",
        ["url"] = url,
        ["slug"] = "shot-" + id,
        ["created"] = "2025-01-01T00:00:00Z",
        ["displayOrder"] = displayOrder,
    };

    private static Dictionary<string, object?> CfProject(int id, string name, string slug, int classId = 6, object[]? screenshots = null, int mainFileId = 5001, bool? allowModDistribution = true, object[]? latestFiles = null, object[]? latestFilesIndexes = null) => new()
    {
        ["id"] = id,
        ["gameId"] = 432,
        ["name"] = name,
        ["slug"] = slug,
        ["links"] = new Dictionary<string, object?>
        {
            ["websiteUrl"] = "https://www.curseforge.com/minecraft/" + (classId switch { 4471 => "modpacks", 12 => "texture-packs", 6552 => "shaders", 17 => "worlds", 4546 => "customization", _ => "mc-mods" }) + "/" + slug,
            ["wikiUrl"] = "https://wiki.example/" + slug,
            ["issuesUrl"] = "https://issues.example/" + slug,
            ["sourceUrl"] = "https://source.example/" + slug,
        },
        ["summary"] = "Summary of " + name,
        ["status"] = 4,
        ["downloadCount"] = 1234567L,
        ["isFeatured"] = true,
        ["primaryCategoryId"] = 1,
        ["categories"] = new object[]
        {
            new Dictionary<string, object?> { ["id"] = 1, ["name"] = "API and Library", ["slug"] = "api-and-library", ["url"] = "https://cat.example/1", ["iconUrl"] = "https://cat.example/1.png" },
            new Dictionary<string, object?> { ["id"] = 2, ["name"] = "Fabric", ["slug"] = "fabric", ["url"] = "https://cat.example/2", ["iconUrl"] = "https://cat.example/2.png" },
        },
        ["classId"] = classId,
        ["authors"] = new object[]
        {
            new Dictionary<string, object?> { ["id"] = 10, ["name"] = "Author One", ["url"] = "https://author.example/one" },
            new Dictionary<string, object?> { ["id"] = 11, ["name"] = "Author Two", ["url"] = "https://author.example/two" },
        },
        ["logo"] = new Dictionary<string, object?>
        {
            ["id"] = 1,
            ["modId"] = id,
            ["title"] = "Logo",
            ["description"] = "logo desc",
            ["thumbnailUrl"] = $"https://media.test/{id}-thumb.png",
            ["url"] = $"https://media.test/{id}-logo.png",
            ["slug"] = "logo",
        },
        ["screenshots"] = screenshots ?? new object[]
        {
            CfScreenshot(12, id, "Third", "https://media.test/12.png", 2),
            CfScreenshot(10, id, "First", "https://media.test/10.png", 0),
            CfScreenshot(11, id, "Second", "https://media.test/11.png", 1),
        },
        ["mainFileId"] = mainFileId,
        ["latestFiles"] = latestFiles ?? new object[] { CfFile(mainFileId, id, "demo-1.0.0.jar", "2026-02-01T00:00:00Z", downloadUrl: "https://media.test/demo-1.0.0.jar") },
        ["latestFilesIndexes"] = latestFilesIndexes ?? new object[]
        {
            new Dictionary<string, object?> { ["gameVersion"] = "1.21.1", ["fileId"] = mainFileId, ["filename"] = "demo-1.0.0.jar", ["releaseType"] = 1, ["modLoader"] = 4 },
        },
        ["dateCreated"] = "2024-01-01T00:00:00Z",
        ["dateModified"] = "2026-02-02T00:00:00Z",
        ["dateReleased"] = "2024-01-02T00:00:00Z",
        ["allowModDistribution"] = allowModDistribution,
        ["gamePopularityRank"] = 5,
        ["isAvailable"] = true,
        ["thumbsUpCount"] = 42,
        ["rating"] = 4.5,
    };

    // ---------- 构造 / 配置 ----------

    [Fact]
    public void Constructor_rejects_missing_or_blank_api_key()
    {
        Assert.Throws<ArgumentException>(() => new CurseForgeCatalog(string.Empty));
        Assert.Throws<ArgumentException>(() => new CurseForgeCatalog("   "));
        Assert.Throws<ArgumentException>(() => new CurseForgeCatalog(null!));

        Assert.False(CurseForgeCatalog.IsConfigured(""));
        Assert.False(CurseForgeCatalog.IsConfigured("  "));
        Assert.True(CurseForgeCatalog.IsConfigured("abc"));
        Assert.Equal("https://api.curseforge.com/v1", CurseForgeCatalog.OfficialApiRoot);
        Assert.Equal(432, CurseForgeCatalog.MinecraftGameId);
    }

    [Fact]
    public void Class_ids_cover_task_contract_and_map_to_modrinth_vocabulary()
    {
        Assert.Equal(6, CurseForgeClassIds.Mods);
        Assert.Equal(4471, CurseForgeClassIds.Modpacks);
        Assert.Equal(12, CurseForgeClassIds.ResourcePacks);
        Assert.Equal(6552, CurseForgeClassIds.Shaders);
        Assert.Equal(432, CurseForgeClassIds.MinecraftGameId);

        Assert.Equal(6, CurseForgeClassIds.FromProjectType("mod"));
        Assert.Equal(4471, CurseForgeClassIds.FromProjectType("modpack"));
        Assert.Equal(12, CurseForgeClassIds.FromProjectType("resourcepack"));
        Assert.Equal(12, CurseForgeClassIds.FromProjectType("resourcepacks"));
        Assert.Equal(6552, CurseForgeClassIds.FromProjectType("shader"));
        Assert.Equal(6552, CurseForgeClassIds.FromProjectType("shaders"));
        Assert.Equal("mod", CurseForgeClassIds.ToProjectType(6));
        Assert.Equal("modpack", CurseForgeClassIds.ToProjectType(4471));
        Assert.Equal("resourcepack", CurseForgeClassIds.ToProjectType(12));
        Assert.Equal("shader", CurseForgeClassIds.ToProjectType(6552));
        Assert.Equal("unknown", CurseForgeClassIds.ToProjectType(999));
        Assert.Equal("模组", CurseForgeClassIds.ToTypeDisplay(6));
        Assert.Equal("整合包", CurseForgeClassIds.ToTypeDisplay(4471));
        Assert.Equal("资源包", CurseForgeClassIds.ToTypeDisplay(12));
        Assert.Equal("光影", CurseForgeClassIds.ToTypeDisplay(6552));
        Assert.Throws<ArgumentException>(() => CurseForgeClassIds.FromProjectType("mystery"));
    }

    [Fact]
    public void Loader_enum_matches_curseforge_values()
    {
        Assert.Equal(0, (int)CurseForgeModLoaderType.Any);
        Assert.Equal(1, (int)CurseForgeModLoaderType.Forge);
        Assert.Equal(2, (int)CurseForgeModLoaderType.Cauldron);
        Assert.Equal(3, (int)CurseForgeModLoaderType.LiteLoader);
        Assert.Equal(4, (int)CurseForgeModLoaderType.Fabric);
        Assert.Equal(5, (int)CurseForgeModLoaderType.Quilt);
        Assert.Equal(6, (int)CurseForgeModLoaderType.NeoForge);
        Assert.Equal(CurseForgeModLoaderType.Fabric, CurseForgeLoaders.FromName("FABRIC"));
        Assert.Equal(CurseForgeModLoaderType.NeoForge, CurseForgeLoaders.FromName("neoforge"));
        Assert.Equal(CurseForgeModLoaderType.Forge, CurseForgeLoaders.FromName("forge"));
        Assert.Equal(CurseForgeModLoaderType.Quilt, CurseForgeLoaders.FromName("quilt"));
        Assert.Equal(CurseForgeModLoaderType.LiteLoader, CurseForgeLoaders.FromName("liteloader"));
        Assert.Equal(CurseForgeModLoaderType.Cauldron, CurseForgeLoaders.FromName("cauldron"));
        Assert.Equal("fabric", CurseForgeLoaders.ToName(4));
        Assert.Equal("neoforge", CurseForgeLoaders.ToName(6));
        Assert.Equal("unknown", CurseForgeLoaders.ToName(99));
        Assert.Throws<ArgumentException>(() => CurseForgeLoaders.FromName("mystery"));
        // 排序 / 发布 / 依赖枚举的数值与 CurseForge API 文档一致
        Assert.Equal(1, (int)CurseForgeSortField.Featured);
        Assert.Equal(6, (int)CurseForgeSortField.TotalDownloads);
        Assert.Equal(11, (int)CurseForgeSortField.ReleasedDate);
        Assert.Equal(12, (int)CurseForgeSortField.Rating);
        Assert.Equal(1, (int)CurseForgeRelationType.EmbeddedLibrary);
        Assert.Equal(3, (int)CurseForgeRelationType.RequiredDependency);
        Assert.Equal(5, (int)CurseForgeRelationType.Incompatible);
        Assert.Equal(6, (int)CurseForgeRelationType.Include);
    }

    // ---------- 搜索 ----------

    [Fact]
    public async Task SearchAsync_builds_query_sends_api_key_and_maps_results_to_common_shape()
    {
        FakeCurseForgeServer server = UseServer(new FakeCurseForgeServer()
            .OnJson("/v1/mods/search", ListPayload(new object[] { CfProject(101, "JEI", "jei"), CfProject(102, "Sodium", "sodium") }, index: 20, pageSize: 2, resultCount: 2, totalCount: 100)));

        CurseForgeSearchResult result = await _catalog.SearchAsync(new CurseForgeSearchQuery
        {
            ResourceType = "mod",
            SearchFilter = "jei and stuff",
            GameVersion = "1.21.1",
            Loader = "fabric",
            PageSize = 2,
            Index = 20,
            SortField = CurseForgeSortField.TotalDownloads,
            Descending = true,
        });

        // 请求行：路径、查询参数、x-api-key
        Assert.Single(server.Urls);
        Assert.StartsWith("https://curseforge.test/v1/mods/search?", server.Urls[0]);
        Dictionary<string, string> query = server.QueryAt(0);
        Assert.Equal("432", query["gameId"]);
        Assert.Equal("6", query["classId"]);
        Assert.Equal("jei and stuff", query["searchFilter"]);
        Assert.Equal("1.21.1", query["gameVersion"]);
        Assert.Equal("4", query["modLoaderType"]);
        Assert.Equal("2", query["pageSize"]);
        Assert.Equal("20", query["index"]);
        Assert.Equal("6", query["sortField"]);
        Assert.Equal("desc", query["sortOrder"]);
        Assert.Equal(TestKey, server.ApiKeys[0]);
        Assert.Equal("application/json", server.Accepts[0]);

        // 分页
        Assert.Equal(20, result.Index);
        Assert.Equal(2, result.PageSize);
        Assert.Equal(2, result.ResultCount);
        Assert.Equal(100, result.TotalCount);
        Assert.True(result.HasMore);
        Assert.Equal(2, result.Items.Count);

        // 项目 → 与 Modrinth 对齐的公共形状
        CurseForgeProject jei = result.Items[0];
        Assert.Equal(101, jei.Id);
        Assert.Equal("101", jei.ProjectId);
        Assert.Equal("JEI", jei.Name);
        Assert.Equal("JEI", jei.Title);
        Assert.Equal("jei", jei.Slug);
        Assert.Equal("Summary of JEI", jei.Summary);
        Assert.Equal("Summary of JEI", jei.Description);
        Assert.Equal(6, jei.ClassId);
        Assert.Equal("mod", jei.ProjectType);
        Assert.Equal("模组", jei.TypeDisplay);
        Assert.Equal(1234567, jei.DownloadCount);
        Assert.Equal(1234567, jei.Downloads);
        Assert.Equal("1.2M 下载", jei.DownloadsDisplay);
        Assert.Equal("https://media.test/101-logo.png", jei.IconUrl);
        Assert.Equal("https://www.curseforge.com/minecraft/mc-mods/jei", jei.WebUrl);
        Assert.Equal("https://source.example/jei", jei.SourceUrl);
        Assert.Equal("https://issues.example/jei", jei.IssuesUrl);
        Assert.Equal("https://wiki.example/jei", jei.WikiUrl);
        Assert.Equal("Author One, Author Two", jei.AuthorsDisplay);
        Assert.Equal("API and Library · Fabric", jei.CategoriesDisplay);
        Assert.Equal(2, jei.Authors.Count);
        Assert.Equal("Author One", jei.Authors[0].Name);
        Assert.Equal(2, jei.Categories.Count);
        Assert.Equal("Fabric", jei.Categories[1].Name);

        // 画廊：按 displayOrder 升序
        Assert.Equal(3, jei.Screenshots.Count);
        Assert.Equal(["First", "Second", "Third"], jei.Screenshots.Select(screenshot => screenshot.Title));
        Assert.Equal([0, 1, 2], jei.Screenshots.Select(screenshot => screenshot.DisplayOrder));
        Assert.Same(jei.Screenshots, jei.Gallery);
        Assert.True(jei.HasGallery);
        Assert.Equal("https://media.test/10.png", jei.CoverImageUrl);
        Assert.Equal("https://media.test/10.png", jei.Screenshots[0].BestUrl);
        Assert.Equal("https://media.test/10.png?thumb", jei.Screenshots[0].ThumbnailUrl);
        Assert.Equal("desc First", jei.Screenshots[0].Description);

        // 项目级派生字段
        Assert.Equal(["1.21.1"], jei.GameVersions);
        Assert.Equal(["fabric"], jei.Loaders);
        Assert.Equal("2024-01-02T00:00:00Z", jei.DatePublished);
        Assert.Equal("2026-02-02T00:00:00Z", jei.DateUpdated);
        Assert.False(jei.DistributionRestricted);
        Assert.NotNull(jei.PrimaryFile);
        Assert.Equal(5001, jei.PrimaryFile!.Id);
        Assert.Equal("Demo demo-1.0.0.jar", jei.PrimaryFile.DisplayName);
        Assert.Equal("demo-1.0.0.jar", jei.PrimaryFile.FileName);
        Assert.Equal("release", jei.PrimaryFile.ReleaseTypeName);
        Assert.Equal("正式版", jei.PrimaryFile.ReleaseTypeDisplay);
        Assert.Equal("https://media.test/demo-1.0.0.jar", jei.PrimaryFile.DownloadUrl);
    }

    [Fact]
    public async Task SearchAsync_maps_resource_types_to_class_ids_and_honours_override()
    {
        FakeCurseForgeServer server = UseServer(new FakeCurseForgeServer()
            .On("/v1/mods/search", _ => ResourceApiTestSupport.Json(ListPayload(Array.Empty<object>(), 0, 20, 0, 0))));

        (string Type, int ClassId)[] cases =
        [
            ("mod", 6),
            ("modpack", 4471),
            ("resourcepack", 12),
            ("resourcepacks", 12),
            ("shader", 6552),
            ("shaders", 6552),
            ("world", 17),
            ("customization", 4546),
        ];
        foreach ((string type, int expectedClassId) in cases)
        {
            server.Clear();
            await _catalog.SearchAsync(new CurseForgeSearchQuery { ResourceType = type, PageSize = 1 });
            Assert.Equal("432", server.QueryAt(0)["gameId"]);
            Assert.Equal(expectedClassId.ToString(), server.QueryAt(0)["classId"]);
            Assert.Equal("1", server.QueryAt(0)["pageSize"]);
            Assert.DoesNotContain("searchFilter", server.QueryAt(0).Keys);
            Assert.DoesNotContain("modLoaderType", server.QueryAt(0).Keys);
        }

        // 显式 ClassId 覆盖 ResourceType
        int before = server.Urls.Count;
        await _catalog.SearchAsync(new CurseForgeSearchQuery { ResourceType = "mod", ClassId = 4471 });
        Assert.Equal(before + 1, server.Urls.Count);
        Assert.Equal("4471", server.QueryAt(before)["classId"]);

        // 未知类型 → ArgumentException 且不发请求
        await Assert.ThrowsAsync<ArgumentException>(() => _catalog.SearchAsync(new CurseForgeSearchQuery { ResourceType = "mystery" }));
        Assert.Equal(before + 1, server.Urls.Count);
    }

    [Fact]
    public async Task SearchAsync_maps_loaders_and_requires_game_version_for_loader_filter()
    {
        FakeCurseForgeServer server = UseServer(new FakeCurseForgeServer()
            .On("/v1/mods/search", _ => ResourceApiTestSupport.Json(ListPayload(Array.Empty<object>(), 0, 20, 0, 0))));

        (string Loader, int Expected)[] cases = [("fabric", 4), ("forge", 1), ("neoforge", 6), ("quilt", 5), ("liteloader", 3), ("cauldron", 2)];
        foreach ((string loader, int expected) in cases)
        {
            server.Clear();
            await _catalog.SearchAsync(new CurseForgeSearchQuery { GameVersion = "1.21.1", Loader = loader, PageSize = 5 });
            Assert.Equal(expected.ToString(), server.QueryAt(0)["modLoaderType"]);
            Assert.Equal("1.21.1", server.QueryAt(0)["gameVersion"]);
            Assert.Equal("5", server.QueryAt(0)["pageSize"]);
        }

        // 显式 ModLoaderType 覆盖 Loader；Any(0) 不发送
        server.Clear();
        await _catalog.SearchAsync(new CurseForgeSearchQuery { GameVersion = "1.21.1", Loader = "forge", ModLoaderType = CurseForgeModLoaderType.NeoForge });
        Assert.Equal("6", server.QueryAt(0)["modLoaderType"]);
        server.Clear();
        await _catalog.SearchAsync(new CurseForgeSearchQuery { ModLoaderType = CurseForgeModLoaderType.Any });
        Assert.DoesNotContain("modLoaderType", server.QueryAt(0).Keys);

        // 加载器缺 GameVersion → ArgumentException 且不发请求
        server.Clear();
        await Assert.ThrowsAsync<ArgumentException>(() => _catalog.SearchAsync(new CurseForgeSearchQuery { Loader = "fabric" }));
        await Assert.ThrowsAsync<ArgumentException>(() => _catalog.SearchAsync(new CurseForgeSearchQuery { GameVersion = "1.21.1", Loader = "mystery" }));
        Assert.Empty(server.Urls);

        // slug / categoryId / 升序 / 默认排序
        await _catalog.SearchAsync(new CurseForgeSearchQuery { Slug = "jei", CategoryId = 42, Descending = false });
        Dictionary<string, string> query = server.QueryAt(0);
        Assert.Equal("jei", query["slug"]);
        Assert.Equal("42", query["categoryId"]);
        Assert.Equal("asc", query["sortOrder"]);
        Assert.Equal("2", query["sortField"]); // 默认 Popularity
        Assert.DoesNotContain("searchFilter", query.Keys);

        // 便捷重载
        server.Clear();
        CurseForgeSearchResult convenience = await _catalog.SearchAsync("sodium", "shader", gameVersion: "1.21.1", loader: "fabric", pageSize: 3, index: 6, sortField: CurseForgeSortField.ReleasedDate, descending: false);
        Assert.Equal(6552, int.Parse(server.QueryAt(0)["classId"]));
        Assert.Equal("sodium", server.QueryAt(0)["searchFilter"]);
        Assert.Equal("4", server.QueryAt(0)["modLoaderType"]);
        Assert.Equal("6", server.QueryAt(0)["index"]);
        Assert.Equal("3", server.QueryAt(0)["pageSize"]);
        Assert.Equal("11", server.QueryAt(0)["sortField"]);
        Assert.Equal("asc", server.QueryAt(0)["sortOrder"]);
        Assert.Equal(0, convenience.TotalCount);
        Assert.False(convenience.HasMore);
    }

    [Fact]
    public async Task SearchAsync_pagination_has_more_and_clamps_page_size()
    {
        FakeCurseForgeServer server = UseServer(new FakeCurseForgeServer()
            .OnJson("/v1/mods/search", ListPayload(new object[] { CfProject(1, "A", "a"), CfProject(2, "B", "b") }, index: 98, pageSize: 2, resultCount: 2, totalCount: 100)));

        CurseForgeSearchResult lastPage = await _catalog.SearchAsync(new CurseForgeSearchQuery { PageSize = 500, Index = -5 });
        Assert.Equal(50, int.Parse(server.QueryAt(0)["pageSize"])); // 上限 50
        Assert.Equal("0", server.QueryAt(0)["index"]);             // 负索引归零
        Assert.Equal(100, lastPage.TotalCount);
        Assert.False(lastPage.HasMore);
        Assert.Equal(98, lastPage.Index);
        Assert.Equal(2, lastPage.ResultCount);
    }

    [Fact]
    public async Task Errors_403_401_429_500_network_and_bad_json_are_reported_clearly()
    {
        FakeCurseForgeServer server = UseServer(new FakeCurseForgeServer());

        // 403：Key 无效/缺失
        server.OnStatus("/v1/mods/search", HttpStatusCode.Forbidden, "Forbidden: API Key missing or invalid");
        CurseForgeApiException forbidden = await Assert.ThrowsAsync<CurseForgeApiException>(() => _catalog.SearchAsync("x"));
        Assert.Equal(403, forbidden.StatusCode);
        Assert.True(forbidden.IsUnauthorized);
        Assert.Contains("403", forbidden.Message);
        Assert.Contains("API Key", forbidden.Message);
        Assert.Contains("设置 → 下载", forbidden.Message);
        Assert.Contains("Forbidden", forbidden.ResponseBody);

        // 401：Key 无效或过期
        server.OnStatus("/v1/mods/search", HttpStatusCode.Unauthorized, "Unauthorized");
        CurseForgeApiException unauthorized = await Assert.ThrowsAsync<CurseForgeApiException>(() => _catalog.SearchAsync("x"));
        Assert.Equal(401, unauthorized.StatusCode);
        Assert.Contains("401", unauthorized.Message);
        Assert.Contains("API Key", unauthorized.Message);

        // 429：限流
        server.OnStatus("/v1/mods/search", (HttpStatusCode)429, "Too Many Requests");
        CurseForgeApiException throttled = await Assert.ThrowsAsync<CurseForgeApiException>(() => _catalog.SearchAsync("x"));
        Assert.Equal(429, throttled.StatusCode);
        Assert.Contains("429", throttled.Message);
        Assert.Contains("稍后重试", throttled.Message);

        // 500：带响应片段
        server.OnStatus("/v1/mods/search", HttpStatusCode.InternalServerError, "boom: upstream exploded");
        CurseForgeApiException serverError = await Assert.ThrowsAsync<CurseForgeApiException>(() => _catalog.SearchAsync("x"));
        Assert.Equal(500, serverError.StatusCode);
        Assert.Contains("500", serverError.Message);
        Assert.Contains("boom: upstream exploded", serverError.Message);

        // 网络失败：StatusCode null
        server.On("/v1/mods/search", _ => throw new HttpRequestException("offline-dns"));
        CurseForgeApiException network = await Assert.ThrowsAsync<CurseForgeApiException>(() => _catalog.SearchAsync("x"));
        Assert.Null(network.StatusCode);
        Assert.Contains("CurseForge API 请求失败", network.Message);
        Assert.Contains("offline-dns", network.Message);
        Assert.IsType<HttpRequestException>(network.InnerException);

        // 非 JSON 响应
        server.On("/v1/mods/search", _ => ResourceApiTestSupport.Text("<html>not json</html>"));
        CurseForgeApiException badJson = await Assert.ThrowsAsync<CurseForgeApiException>(() => _catalog.SearchAsync("x"));
        Assert.Contains("解析失败", badJson.Message);
        Assert.IsAssignableFrom<System.Text.Json.JsonException>(badJson.InnerException);
    }

    // ---------- 项目 / 详情 ----------

    [Fact]
    public async Task GetProjectAsync_parses_project_and_handles_404_and_invalid_ids()
    {
        FakeCurseForgeServer server = UseServer(new FakeCurseForgeServer()
            .OnJson("/v1/mods/101", DataPayload(CfProject(101, "JEI", "jei"))));

        CurseForgeProject? project = await _catalog.GetProjectAsync(101);

        Assert.NotNull(project);
        Assert.Equal("https://curseforge.test/v1/mods/101", Assert.Single(server.Urls));
        Assert.Equal(TestKey, server.ApiKeys[0]);
        Assert.Equal(101, project!.Id);
        Assert.Equal("JEI", project.Title);
        Assert.Equal("Summary of JEI", project.Description);
        Assert.Equal("https://media.test/101-logo.png", project.IconUrl);
        Assert.Equal("https://media.test/10.png", project.CoverImageUrl);
        Assert.Equal("https://www.curseforge.com/minecraft/mc-mods/jei", project.WebUrl);
        Assert.Equal("mod", project.ProjectType);
        Assert.Equal("模组", project.TypeDisplay);
        Assert.Equal(["First", "Second", "Third"], project.Gallery.Select(screenshot => screenshot.Title));
        Assert.Equal(["1.21.1"], project.GameVersions);
        Assert.Equal(["fabric"], project.Loaders);
        Assert.Equal(5001, project.PrimaryFile!.Id);
        Assert.False(project.DistributionRestricted);

        // 404 → null
        Assert.Null(await _catalog.GetProjectAsync(404));
        // 403 → 明确异常
        server.OnStatus("/v1/mods/403", HttpStatusCode.Forbidden, "Forbidden: API Key missing or invalid");
        CurseForgeApiException forbidden = await Assert.ThrowsAsync<CurseForgeApiException>(() => _catalog.GetProjectAsync(403));
        Assert.Equal(403, forbidden.StatusCode);
        // 非法 ID
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _catalog.GetProjectAsync(0));
    }

    [Fact]
    public async Task GetProjectAsync_derives_web_url_and_project_type_for_non_mod_classes()
    {
        FakeCurseForgeServer server = new FakeCurseForgeServer();
        Dictionary<string, object?> rawModpack = CfProject(201, "Sky Pack", "sky-pack", classId: 4471);
        ((Dictionary<string, object?>)rawModpack["links"]!)["websiteUrl"] = ""; // 强制回退拼接
        server.OnJson("/v1/mods/201", DataPayload(rawModpack));
        Dictionary<string, object?> rawShader = CfProject(202, "Shader Pack", "shader-pack", classId: 6552);
        ((Dictionary<string, object?>)rawShader["links"]!)["websiteUrl"] = "";
        server.OnJson("/v1/mods/202", DataPayload(rawShader));
        Dictionary<string, object?> rawPack = CfProject(203, "Pack", "pack", classId: 12);
        ((Dictionary<string, object?>)rawPack["links"]!)["websiteUrl"] = "";
        server.OnJson("/v1/mods/203", DataPayload(rawPack));
        UseServer(server);

        CurseForgeProject modpack = (await _catalog.GetProjectAsync(201))!;
        Assert.Equal("modpack", modpack.ProjectType);
        Assert.Equal("整合包", modpack.TypeDisplay);
        Assert.Equal("https://www.curseforge.com/minecraft/modpacks/sky-pack", modpack.WebUrl);

        CurseForgeProject shader = (await _catalog.GetProjectAsync(202))!;
        Assert.Equal("shader", shader.ProjectType);
        Assert.Equal("光影", shader.TypeDisplay);
        Assert.Equal("https://www.curseforge.com/minecraft/shaders/shader-pack", shader.WebUrl);

        CurseForgeProject resourcePack = (await _catalog.GetProjectAsync(203))!;
        Assert.Equal("resourcepack", resourcePack.ProjectType);
        Assert.Equal("资源包", resourcePack.TypeDisplay);
        Assert.Equal("https://www.curseforge.com/minecraft/texture-packs/pack", resourcePack.WebUrl);
    }

    [Fact]
    public async Task GetProjectDetailsAsync_combines_project_description_html_gallery_and_files()
    {
        FakeCurseForgeServer server = UseServer(new FakeCurseForgeServer()
            .OnJson("/v1/mods/101", DataPayload(CfProject(101, "JEI", "jei")))
            .OnJson("/v1/mods/101/description", DataPayload("<h1>JEI</h1><p>Just Enough Items</p>"))
            .OnJson("/v1/mods/101/files", ListPayload(new object[]
            {
                CfFile(5002, 101, "demo-1.1.0.jar", "2026-03-01T00:00:00Z", releaseType: 2, downloadUrl: null, dependencies: new object[] { new Dictionary<string, object?> { ["modId"] = 101, ["relationType"] = 3 } }),
                CfFile(5001, 101, "demo-1.0.0.jar", "2026-02-01T00:00:00Z", releaseType: 1, downloadUrl: "https://media.test/demo-1.0.0.jar"),
            }, index: 0, pageSize: 50, resultCount: 2, totalCount: 2)));

        CurseForgeProjectDetails? details = await _catalog.GetProjectDetailsAsync(101);

        Assert.NotNull(details);
        Assert.Equal(101, details!.ProjectId);
        Assert.Equal("JEI", details.Title);
        Assert.Equal("JEI", details.Project.Name);
        Assert.Equal("<h1>JEI</h1><p>Just Enough Items</p>", details.DescriptionHtml);
        Assert.True(details.HasDescription);
        Assert.Equal(["First", "Second", "Third"], details.Gallery.Select(screenshot => screenshot.Title));
        Assert.True(details.HasGallery);
        Assert.Equal(2, details.Files.Count);
        Assert.Equal([5002, 5001], details.Files.Select(file => file.Id));
        // PrimaryFile 优先 mainFileId（5001），不是列表第一个（5002）
        Assert.Equal(5001, details.PrimaryFile!.Id);
        Assert.Empty(details.Warnings);
        // 三个请求都带 Key；文件列表默认 pageSize=50
        Assert.Equal(3, server.Urls.Count);
        Assert.All(server.ApiKeys, key => Assert.Equal(TestKey, key));
        Assert.Contains(server.Urls, url => url.Contains("/mods/101/description", StringComparison.Ordinal));
        Assert.Equal("50", server.QueryAt(server.Urls.FindIndex(url => url.Contains("/mods/101/files", StringComparison.Ordinal)))["pageSize"]);
    }

    [Fact]
    public async Task GetProjectDetailsAsync_returns_null_on_404_without_extra_requests()
    {
        FakeCurseForgeServer server = UseServer(new FakeCurseForgeServer());

        CurseForgeProjectDetails? details = await _catalog.GetProjectDetailsAsync(999);

        Assert.Null(details);
        Assert.Single(server.Urls);
        Assert.EndsWith("/mods/999", server.Urls[0]);
    }

    [Fact]
    public async Task GetProjectDetailsAsync_keeps_project_and_warns_when_description_or_files_fail()
    {
        FakeCurseForgeServer server = UseServer(new FakeCurseForgeServer()
            .OnJson("/v1/mods/101", DataPayload(CfProject(101, "JEI", "jei")))
            .OnStatus("/v1/mods/101/description", HttpStatusCode.InternalServerError, "description exploded")
            .OnStatus("/v1/mods/101/files", HttpStatusCode.Forbidden, "Forbidden"));

        CurseForgeProjectDetails? details = await _catalog.GetProjectDetailsAsync(101);

        Assert.NotNull(details);
        Assert.Equal("JEI", details!.Title);
        Assert.Equal("", details.DescriptionHtml);
        Assert.False(details.HasDescription);
        Assert.Empty(details.Files);
        Assert.Null(details.PrimaryFile);
        Assert.Equal(["First", "Second", "Third"], details.Gallery.Select(screenshot => screenshot.Title));
        Assert.Equal(2, details.Warnings.Count);
        Assert.Contains(details.Warnings, warning => warning.Contains("读取项目描述失败"));
        Assert.Contains(details.Warnings, warning => warning.Contains("读取文件列表失败"));
    }

    // ---------- 文件 / 更新日志 ----------

    [Fact]
    public async Task GetFilesAsync_passes_filters_and_maps_release_types_hashes_and_dependencies()
    {
        object[] hashes =
        [
            new Dictionary<string, object?> { ["value"] = new string('A', 40), ["algo"] = 1 },
            new Dictionary<string, object?> { ["value"] = new string('B', 32), ["algo"] = 2 },
            new Dictionary<string, object?> { ["value"] = new string('C', 64), ["algo"] = 3 },
            new Dictionary<string, object?> { ["value"] = new string('D', 128), ["algo"] = 4 },
        ];
        object[] dependencies =
        [
            new Dictionary<string, object?> { ["modId"] = 1, ["relationType"] = 1 },
            new Dictionary<string, object?> { ["modId"] = 2, ["relationType"] = 2 },
            new Dictionary<string, object?> { ["modId"] = 3, ["relationType"] = 3 },
            new Dictionary<string, object?> { ["modId"] = 4, ["relationType"] = 4 },
            new Dictionary<string, object?> { ["modId"] = 5, ["relationType"] = 5 },
            new Dictionary<string, object?> { ["modId"] = 6, ["relationType"] = 6 },
        ];
        FakeCurseForgeServer server = UseServer(new FakeCurseForgeServer()
            .OnJson("/v1/mods/101/files", ListPayload(new object[]
            {
                CfFile(5001, 101, "demo-1.0.0.jar", "2026-02-01T00:00:00Z", releaseType: 1, downloadUrl: "https://media.test/demo-1.0.0.jar", hashes: hashes, dependencies: dependencies, gameVersions: new[] { "1.21.1", "Fabric" }),
                CfFile(5002, 101, "demo-1.1.0-beta.jar", "2026-03-01T00:00:00Z", releaseType: 2),
                CfFile(5003, 101, "demo-1.2.0-alpha.jar", "2026-04-01T00:00:00Z", releaseType: 3),
            }, index: 0, pageSize: 10, resultCount: 3, totalCount: 3)));

        IReadOnlyList<CurseForgeFile> files = await _catalog.GetFilesAsync(101, gameVersion: "1.21.1", loader: "fabric", pageSize: 10);

        Assert.Single(server.Urls);
        string decoded = server.Queries[0];
        Assert.Contains("/v1/mods/101/files?", server.Urls[0]);
        Dictionary<string, string> query = server.QueryAt(0);
        Assert.Equal("10", query["pageSize"]);
        Assert.Equal("0", query["index"]);
        Assert.Equal("1.21.1", query["gameVersion"]);
        Assert.Equal("4", query["modLoaderType"]);

        Assert.Equal(3, files.Count);
        CurseForgeFile release = files[0];
        Assert.Equal(5001, release.Id);
        Assert.Equal(101, release.ModId);
        Assert.Equal("Demo demo-1.0.0.jar", release.DisplayTitle);
        Assert.Equal("demo-1.0.0.jar", release.FileName);
        Assert.Equal("release", release.ReleaseTypeName);
        Assert.Equal("正式版", release.ReleaseTypeDisplay);
        Assert.Equal("2026-02-01", release.DateDisplay);
        Assert.Equal("1.0 MB", release.SizeDisplay);
        Assert.Equal(new string('a', 40), release.Sha1);
        Assert.Equal(new string('b', 32), release.Md5);
        Assert.Equal(new string('c', 64), release.Sha256);
        Assert.Equal(new string('d', 128), release.Sha512);
        Assert.Equal("https://media.test/demo-1.0.0.jar", release.DownloadUrl);
        Assert.Equal(["1.21.1", "Fabric"], release.GameVersions);

        CurseForgeFile beta = files[1];
        Assert.Equal("beta", beta.ReleaseTypeName);
        Assert.Equal("测试版", beta.ReleaseTypeDisplay);
        Assert.Null(beta.DownloadUrl);
        CurseForgeFile alpha = files[2];
        Assert.Equal("alpha", alpha.ReleaseTypeName);
        Assert.Equal("内测版", alpha.ReleaseTypeDisplay);

        // 依赖关系映射
        Assert.Equal(6, release.Dependencies.Count);
        Assert.Equal(["embedded", "optional", "required", "tool", "incompatible", "include"], release.Dependencies.Select(dependency => dependency.RelationTypeName));
        Assert.Equal(["内嵌库", "可选依赖", "必需依赖", "工具", "不兼容", "包含"], release.Dependencies.Select(dependency => dependency.RelationTypeDisplay));
        Assert.Equal([1, 2, 3, 4, 5, 6], release.Dependencies.Select(dependency => dependency.ModId));
        Assert.Equal(CurseForgeRelationType.RequiredDependency, (CurseForgeRelationType)release.Dependencies[2].RelationType);
        Assert.Equal("unknown", new CurseForgeFileRelation { RelationType = 99 }.RelationTypeName);
        Assert.Equal("未知", new CurseForgeFileRelation { RelationType = 99 }.RelationTypeDisplay);
    }

    [Fact]
    public async Task GetFilesAsync_handles_404_loader_without_game_version_and_loader_mapping()
    {
        FakeCurseForgeServer server = UseServer(new FakeCurseForgeServer()
            .OnJson("/v1/mods/101/files", ListPayload(Array.Empty<object>(), 0, 50, 0, 0)));

        // 404 → 空列表
        Assert.Empty(await _catalog.GetFilesAsync(404));

        // neoforge → 6；不传 loader 则无 modLoaderType
        await _catalog.GetFilesAsync(101, gameVersion: "1.21.1", loader: "neoforge", pageSize: 5);
        Dictionary<string, string> withLoader = server.QueryAt(1);
        Assert.Equal("6", withLoader["modLoaderType"]);
        Assert.Equal("5", withLoader["pageSize"]);
        await _catalog.GetFilesAsync(101, gameVersion: "1.21.1");
        Assert.DoesNotContain("modLoaderType", server.QueryAt(2).Keys);
        Assert.Equal("50", server.QueryAt(2)["pageSize"]); // 默认 50

        // loader 缺 gameVersion / 未知 loader → ArgumentException 且不发请求
        int before = server.Urls.Count;
        await Assert.ThrowsAsync<ArgumentException>(() => _catalog.GetFilesAsync(101, loader: "fabric"));
        await Assert.ThrowsAsync<ArgumentException>(() => _catalog.GetFilesAsync(101, gameVersion: "1.21.1", loader: "mystery"));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _catalog.GetFilesAsync(0));
        Assert.Equal(before, server.Urls.Count);
    }

    [Fact]
    public async Task GetFileAsync_and_changelog_handle_found_missing_and_empty()
    {
        FakeCurseForgeServer server = UseServer(new FakeCurseForgeServer()
            .OnJson("/v1/mods/101/files/5001", DataPayload(CfFile(5001, 101, "demo-1.0.0.jar", "2026-02-01T00:00:00Z", downloadUrl: "https://media.test/demo-1.0.0.jar", dependencies: new object[] { new Dictionary<string, object?> { ["modId"] = 77, ["relationType"] = 3 } })))
            .OnJson("/v1/mods/101/files/5001/changelog", DataPayload("<p>Fixed a bug</p>"))
            .OnJson("/v1/mods/101/files/5002/changelog", DataPayload(null)));

        CurseForgeFile? file = await _catalog.GetFileAsync(101, 5001);
        Assert.NotNull(file);
        Assert.Equal(5001, file!.Id);
        Assert.Equal("Demo demo-1.0.0.jar", file.DisplayTitle);
        Assert.Equal("https://media.test/demo-1.0.0.jar", file.DownloadUrl);
        Assert.Equal("required", Assert.Single(file.Dependencies).RelationTypeName);
        Assert.Equal(77, file.Dependencies[0].ModId);

        Assert.Null(await _catalog.GetFileAsync(101, 404));

        CurseForgeFileChangelog? changelog = await _catalog.GetFileChangelogAsync(101, 5001);
        Assert.NotNull(changelog);
        Assert.Equal(101, changelog!.ModId);
        Assert.Equal(5001, changelog.FileId);
        Assert.Equal("<p>Fixed a bug</p>", changelog.Html);
        Assert.True(changelog.HasChangelog);

        // data 为 null：文件存在但没有日志
        CurseForgeFileChangelog? empty = await _catalog.GetFileChangelogAsync(101, 5002);
        Assert.NotNull(empty);
        Assert.Equal("", empty!.Html);
        Assert.False(empty.HasChangelog);

        // 404 → null
        Assert.Null(await _catalog.GetFileChangelogAsync(101, 404));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _catalog.GetFileAsync(0, 1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _catalog.GetFileChangelogAsync(1, 0));
    }

    // ---------- 下载地址 ----------

    [Fact]
    public async Task GetDownloadUrlAsync_resolves_valid_url_and_handles_403_404_and_unsafe_urls()
    {
        FakeCurseForgeServer server = UseServer(new FakeCurseForgeServer()
            .OnJson("/v1/mods/101/files/5001/download-url", DataPayload("https://edge.forgecdn.net/files/5001/demo.jar"))
            .OnStatus("/v1/mods/101/files/5002/download-url", HttpStatusCode.Forbidden, "Forbidden")
            .OnJson("/v1/mods/101/files/5003/download-url", DataPayload("http://insecure.example/demo.jar"))
            .OnJson("/v1/mods/101/files/5004/download-url", DataPayload("https://127.0.0.1/demo.jar"))
            .OnJson("/v1/mods/101/files/5005/download-url", DataPayload(null)));

        Assert.Equal("https://edge.forgecdn.net/files/5001/demo.jar", await _catalog.GetDownloadUrlAsync(101, 5001));
        Assert.Equal("https://curseforge.test/v1/mods/101/files/5001/download-url", server.Urls[0]);
        Assert.Equal(TestKey, server.ApiKeys[0]);

        // 403：明确说明可能原因（Key 无权限 / 作者禁止分发）
        CurseForgeApiException forbidden = await Assert.ThrowsAsync<CurseForgeApiException>(() => _catalog.GetDownloadUrlAsync(101, 5002));
        Assert.Equal(403, forbidden.StatusCode);
        Assert.Contains("403", forbidden.Message);
        Assert.Contains("下载地址", forbidden.Message);
        Assert.Contains("分发", forbidden.Message);
        Assert.Contains("API Key", forbidden.Message);

        // 非 HTTPS / 回环地址 / 空数据 → null（不允许下载）
        Assert.Null(await _catalog.GetDownloadUrlAsync(101, 5003));
        Assert.Null(await _catalog.GetDownloadUrlAsync(101, 5004));
        Assert.Null(await _catalog.GetDownloadUrlAsync(101, 5005));
        // 404 → null
        Assert.Null(await _catalog.GetDownloadUrlAsync(101, 404));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _catalog.GetDownloadUrlAsync(0, 1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _catalog.GetDownloadUrlAsync(1, 0));
    }

    [Fact]
    public async Task ResolveDownloadAsync_prefers_file_download_url_then_download_endpoint_and_degrades_gracefully()
    {
        FakeCurseForgeServer server = UseServer(new FakeCurseForgeServer()
            // 5001：文件对象自带允许的 downloadUrl → 不再调用 download-url
            .OnJson("/v1/mods/101/files/5001", DataPayload(CfFile(5001, 101, "direct.jar", "2026-02-01T00:00:00Z", downloadUrl: "https://media.test/direct.jar")))
            // 5002：文件对象没有 downloadUrl → 回退 download-url 端点
            .OnJson("/v1/mods/101/files/5002", DataPayload(CfFile(5002, 101, "resolved.jar", "2026-02-01T00:00:00Z", downloadUrl: null)))
            .OnJson("/v1/mods/101/files/5002/download-url", DataPayload("https://edge.forgecdn.net/files/5002/resolved.jar"))
            // 5003：作者禁止分发 → download-url 403 → 优雅降级
            .OnJson("/v1/mods/101/files/5003", DataPayload(CfFile(5003, 101, "blocked.jar", "2026-02-01T00:00:00Z", downloadUrl: null)))
            .OnStatus("/v1/mods/101/files/5003/download-url", HttpStatusCode.Forbidden, "Forbidden")
            // 5004：文件自带非 https 地址且 download-url 404 → 不可用
            .OnJson("/v1/mods/101/files/5004", DataPayload(CfFile(5004, 101, "unsafe.jar", "2026-02-01T00:00:00Z", downloadUrl: "http://insecure.example/unsafe.jar")))
            // 5005：文件存在但 download-url 返回 null
            .OnJson("/v1/mods/101/files/5005", DataPayload(CfFile(5005, 101, "none.jar", "2026-02-01T00:00:00Z", downloadUrl: null)))
            .OnJson("/v1/mods/101/files/5005/download-url", DataPayload(null)));

        // 直接可下载
        CurseForgeDownloadResult direct = await _catalog.ResolveDownloadAsync(101, 5001);
        Assert.True(direct.IsAvailable);
        Assert.Equal("https://media.test/direct.jar", direct.Url);
        Assert.Equal(5001, direct.File!.Id);
        Assert.Null(direct.StatusCode);
        Assert.Null(direct.Reason);
        Assert.DoesNotContain(server.Urls, url => url.Contains("/5001/download-url", StringComparison.Ordinal));

        // 回退 download-url
        CurseForgeDownloadResult resolved = await _catalog.ResolveDownloadAsync(101, 5002);
        Assert.True(resolved.IsAvailable);
        Assert.Equal("https://edge.forgecdn.net/files/5002/resolved.jar", resolved.Url);
        Assert.Equal(5002, resolved.File!.Id);
        Assert.Contains(server.Urls, url => url.EndsWith("/files/5002/download-url", StringComparison.Ordinal));

        // 403：不抛异常，给出原因与状态码
        CurseForgeDownloadResult blocked = await _catalog.ResolveDownloadAsync(101, 5003);
        Assert.False(blocked.IsAvailable);
        Assert.Null(blocked.Url);
        Assert.Equal(403, blocked.StatusCode);
        Assert.NotNull(blocked.File);
        Assert.Equal(5003, blocked.File!.Id);
        Assert.NotNull(blocked.Reason);
        Assert.Contains("分发", blocked.Reason);

        // 非 HTTPS 直链被拒绝 + download-url 404 → 不可用（提示未返回可用地址）
        CurseForgeDownloadResult unsafeResult = await _catalog.ResolveDownloadAsync(101, 5004);
        Assert.False(unsafeResult.IsAvailable);
        Assert.Null(unsafeResult.Url);
        Assert.NotNull(unsafeResult.File);
        Assert.NotNull(unsafeResult.Reason);
        Assert.Contains("未返回可用下载地址", unsafeResult.Reason);

        // download-url 返回 null → 不可用
        CurseForgeDownloadResult none = await _catalog.ResolveDownloadAsync(101, 5005);
        Assert.False(none.IsAvailable);
        Assert.Null(none.Url);
        Assert.NotNull(none.Reason);
        Assert.Contains("未返回可用下载地址", none.Reason);

        // 文件不存在：IsAvailable=false, StatusCode=404, 不抛
        CurseForgeDownloadResult missing = await _catalog.ResolveDownloadAsync(101, 404);
        Assert.False(missing.IsAvailable);
        Assert.Null(missing.File);
        Assert.Equal(404, missing.StatusCode);
        Assert.Contains("不存在", missing.Reason);

        // 文件元数据 403：不抛，给出原因
        server.OnStatus("/v1/mods/101/files/5006", HttpStatusCode.Forbidden, "Forbidden: API Key missing or invalid");
        CurseForgeDownloadResult forbiddenFile = await _catalog.ResolveDownloadAsync(101, 5006);
        Assert.False(forbiddenFile.IsAvailable);
        Assert.Equal(403, forbiddenFile.StatusCode);
        Assert.Null(forbiddenFile.File);
        Assert.NotNull(forbiddenFile.Reason);
        Assert.Contains("API Key", forbiddenFile.Reason);
    }
}
