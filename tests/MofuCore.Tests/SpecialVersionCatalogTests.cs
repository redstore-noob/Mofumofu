using System.Net;
using System.Net.Http;
using System.Text;
using MofuCore.Download.Minecraft;
using MofuCore.Launch;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 愚人节与战斗更新测试收录回归：合并目录不额外依赖外网清单、手动刷新真实发条件请求、
/// 战斗测试文件地址通过主机白名单与官方候选映射、本地配置不会被启动前自愈误判为篡改。
/// </summary>
[Collection("MinecraftDownloadSharedState")]
public sealed class SpecialVersionCatalogTests : IDisposable
{
    private const string CombatSha = "98cb56935c762c412b64ddda8e3851544243fb2d";
    private const string LibSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string AssetSha = "cccccccccccccccccccccccccccccccccccccccc";
    private const string LogSha = "dddddddddddddddddddddddddddddddddddddddd";

    private const string FakeManifest = """
        {
          "latest": { "release": "1.21.4", "snapshot": "20w14infinite" },
          "versions": [
            { "id": "1.21.4", "type": "release", "url": "https://piston-meta.mojang.com/v1/packages/a/1.21.4.json", "time": "2026-12-01T00:00:00+00:00", "releaseTime": "2026-12-01T00:00:00+00:00" },
            { "id": "20w14infinite", "type": "snapshot", "url": "https://piston-meta.mojang.com/v1/packages/b/20w14infinite.json", "time": "2020-04-01T12:47:08+00:00", "releaseTime": "2020-04-01T12:47:08+00:00" },
            { "id": "22w13oneblockatatime", "type": "snapshot", "url": "https://piston-meta.mojang.com/v1/packages/c/22w13oneblockatatime.json", "time": "2022-04-01T11:56:58+00:00", "releaseTime": "2022-04-01T11:56:58+00:00" }
          ]
        }
        """;

    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "test-data", "special-catalog-" + Guid.NewGuid().ToString("N"));
    private readonly DownloadSource _previousActive = DownloadSourceProvider.Active;
    private readonly DownloadSource? _previousFallback = DownloadSourceProvider.Fallback;
    private readonly bool _previousFallbackDisabled = DownloadSourceProvider.FallbackDisabled;
    private readonly string _previousCacheDir = DownloadSettings.MetadataCacheDirectory;
    private readonly HttpClient _client;
    private Func<HttpRequestMessage, HttpResponseMessage> _responder = _ => new HttpResponseMessage(HttpStatusCode.NotFound);

    public SpecialVersionCatalogTests()
    {
        Directory.CreateDirectory(_root);
        _client = new HttpClient(new SyncHandler(request => _responder(request)));
        DownloadSettings.MetadataCacheDirectory = Path.Combine(_root, "meta-cache");
        DownloadSourceProvider.SetHttpForTests(_client);
        DownloadSourceProvider.SetActive(DownloadSources.Official);
        DownloadSourceProvider.SetFallback(DownloadSources.Bmcl);
        MinecraftDownload.ResetManifestCacheForTests();
    }

    public void Dispose()
    {
        DownloadSourceProvider.SetHttpForTests(null);
        DownloadSourceProvider.SetActive(_previousActive);
        if (_previousFallbackDisabled) DownloadSourceProvider.DisableFallback();
        else DownloadSourceProvider.SetFallback(_previousFallback);
        DownloadSettings.MetadataCacheDirectory = _previousCacheDir;
        MinecraftDownload.ResetManifestCacheForTests();
        _client.Dispose();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static HttpResponseMessage Json(string body, string? etag = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        if (etag is not null) response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue(etag);
        return response;
    }

    [Fact]
    public async Task CatalogMergesTwelveCombatTestsWithoutExtraManifestNetworkDependency()
    {
        var urls = new List<string>();
        _responder = request =>
        {
            urls.Add(request.RequestUri!.AbsoluteUri);
            return request.RequestUri.AbsolutePath.EndsWith("/mc/game/version_manifest_v2.json", StringComparison.Ordinal)
                ? Json(FakeManifest, "\"v1\"")
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        var versions = await MinecraftDownload.GetVersionsAsync();

        Assert.Equal(12, versions.Count(v => MinecraftSpecialVersions.IsCombatTest(v.Id)));
        Assert.Contains(versions, v => v.Id == "1_14_combat-212796");
        Assert.Contains(versions, v => v.Id == "1_16_combat-6");
        Assert.Equal("Combat Test 2", MinecraftSpecialVersions.CombatDisplayName("1_14_combat-0"));
        Assert.Equal("1.14.3 - Combat Test", MinecraftSpecialVersions.CombatDisplayName("1.14_combat-212796"));
        Assert.Contains(versions, v => v.Id == "20w14infinite" && MinecraftSpecialVersions.IsAprilFools(v.Id));
        Assert.Contains(versions, v => v.Id == "22w13oneblockatatime" && MinecraftSpecialVersions.IsAprilFools(v.Id));

        // 8 个官方启动器愚人节版本全部属于愚人节集合（含大小写混合的 22w13oneblockatatime）。
        string[] aprilIds = ["15w14a", "1.RV-Pre1", "3D Shareware v1.34", "20w14infinite",
            "22w13oneblockatatime", "23w13a_or_b", "24w14potato", "25w14craftmine"];
        Assert.All(aprilIds, id => Assert.True(MinecraftSpecialVersions.IsAprilFools(id), id));
        Assert.False(MinecraftSpecialVersions.IsAprilFools("1.21.4"));
        Assert.False(MinecraftSpecialVersions.IsAprilFools("1_14_combat-0"));

        string? dotFormUrl = await MinecraftDownload.FindVersionMetadataUrlAsync("1.16_combat-6");
        string? underFormUrl = await MinecraftDownload.FindVersionMetadataUrlAsync("1_16_combat-6");
        Assert.NotNull(dotFormUrl);
        Assert.Equal(underFormUrl, dotFormUrl);

        // 合并的是静态目录，不因第三方清单站点不可达而影响列表，也不多发补充清单请求。
        Assert.DoesNotContain(urls, u => u.Contains("zkitefly", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ManualRefreshBypassesFreshMemoryCacheWithConditionalRequest()
    {
        int manifestHits = 0;
        bool sawConditional = false;
        _responder = request =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/mc/game/version_manifest_v2.json", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            manifestHits++;
            if (request.Headers.IfNoneMatch.Count > 0)
            {
                sawConditional = true;
                return new HttpResponseMessage(HttpStatusCode.NotModified);
            }
            return Json(FakeManifest, "\"etag-1\"");
        };

        await MinecraftDownload.GetVersionsAsync();
        await MinecraftDownload.GetVersionsAsync();
        Assert.Equal(1, manifestHits);

        var refreshed = await MinecraftDownload.RefreshVersionsAsync();
        Assert.Equal(2, manifestHits);
        Assert.True(sawConditional, "手动刷新应向源发送带 ETag 的条件请求，而不是命中 10 分钟内存缓存");
        Assert.Contains(refreshed, v => v.Id == "1_16_combat-6");
    }

    [Fact]
    public void LauncherObjectDomainIsAllowlistedAndMappedToPistonDataCandidates()
    {
        string legacy = $"https://launcher.mojang.com/v1/objects/{CombatSha}/client.jar";
        string piston = $"https://piston-data.mojang.com/v1/objects/{CombatSha}/client.jar";

        DownloadSourceProvider.EnsureAllowedUrl(legacy);
        Assert.Throws<InvalidOperationException>(() =>
            DownloadSourceProvider.EnsureAllowedUrl("https://launcher.mojang.com.evil.example/v1/objects/a"));
        Assert.Throws<InvalidOperationException>(() =>
            DownloadSourceProvider.EnsureAllowedUrl("http://launcher.mojang.com/v1/objects/a"));

        var officialCandidates = DownloadSourceProvider.GetCandidateUrls(legacy);
        Assert.Equal(piston, officialCandidates[0]);
        Assert.Contains(legacy, officialCandidates);

        DownloadSourceProvider.SetActive(DownloadSources.Bmcl);
        var bmclCandidates = DownloadSourceProvider.GetCandidateUrls(legacy);
        Assert.Contains(piston, bmclCandidates);
        Assert.Contains(legacy, bmclCandidates);
    }

    [Fact]
    public async Task CombatTestLocalMetadataPassesPrelaunchRepairWithoutNetworkAndUsesJava8()
    {
        const string id = "1_14_combat-212796";
        string json = """
            {"id":"1.14_combat-212796","type":"pending","mainClass":"net.minecraft.client.main.Main",
             "libraries":[{"name":"org.example:lib:1.0","downloads":{"artifact":{"path":"org/example/lib/1.0/lib-1.0.jar","url":"https://libraries.minecraft.net/org/example/lib/1.0/lib-1.0.jar","sha1":"__LIB__","size":100}}}],
             "downloads":{"client":{"url":"https://launcher.mojang.com/v1/objects/__CLIENT__/client.jar","sha1":"__CLIENT__","size":1000}},
             "assetIndex":{"id":"15","url":"https://launchermeta.mojang.com/v1/packages/aa/index.json","sha1":"__ASSET__","size":50},
             "logging":{"client":{"file":{"id":"client","url":"https://launcher.mojang.com/v1/objects/__LOG__/client.xml","sha1":"__LOG__","size":20}}}}
            """.Replace("__LIB__", LibSha).Replace("__CLIENT__", CombatSha)
              .Replace("__ASSET__", AssetSha).Replace("__LOG__", LogSha);
        string dir = Path.Combine(_root, "versions", id);
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, id + ".json");
        File.WriteAllText(path, json);

        int requests = 0;
        _responder = _ =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        };

        var result = await VersionMetadataRepair.RepairAsync(_root, id);

        Assert.False(result.Repaired);
        Assert.Equal(0, requests);
        Assert.Equal(json, File.ReadAllText(path));
        Assert.False(File.Exists(path + ".corrupt.bak"));

        Assert.Equal(8, JavaCompatibility.GetMinimumJavaMajor("1.14_combat-212796"));
        Assert.Equal(8, JavaCompatibility.GetMinimumJavaMajor("1_14_combat-212796"));
        Assert.Equal(8, JavaCompatibility.GetMinimumJavaMajor("1_16_combat-6"));

        VersionLoader.ValidateVersionId("3D Shareware v1.34");
        VersionLoader.ValidateVersionId("1_14_combat-212796");
    }

    private sealed class SyncHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
