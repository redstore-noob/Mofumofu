using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using MofuCore.Download.Cache;
using MofuCore.Download.Minecraft;
using Xunit;

namespace MofuCore.Tests;

/// <summary>元数据磁盘缓存（ETag/304/离线回退）、内容寻址缓存（CAS）与多候选镜像回退的回归测试。</summary>
[Collection("MinecraftDownloadSharedState")]
public sealed class DownloadCacheAndMirrorTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "test-data", "dl-cache-" + Guid.NewGuid().ToString("N"));
    private readonly DownloadSource _previousActive = DownloadSourceProvider.Active;
    private readonly DownloadSource? _previousFallback = DownloadSourceProvider.Fallback;
    private readonly string _previousMetadataDir = DownloadSettings.MetadataCacheDirectory;
    private readonly bool _previousCasEnabled = DownloadSettings.ContentAddressedCacheEnabled;
    private readonly HttpClient _client;
    private Func<HttpRequestMessage, HttpResponseMessage> _responder;

    public DownloadCacheAndMirrorTests()
    {
        Directory.CreateDirectory(_root);
        _responder = _ => new HttpResponseMessage(HttpStatusCode.NotFound);
        _client = new HttpClient(new DelegateHandler(request => _responder(request)));
        DownloadSettings.MetadataCacheDirectory = string.Empty;
        DownloadSettings.ContentAddressedCacheEnabled = true;
        DownloadSourceProvider.SetHttpForTests(_client);
        DownloadSourceProvider.SetActive(DownloadSources.Official);
        DownloadSourceProvider.SetFallback(null);
    }

    public void Dispose()
    {
        DownloadSourceProvider.SetHttpForTests(null);
        DownloadSourceProvider.SetActive(_previousActive);
        DownloadSourceProvider.SetFallback(_previousFallback);
        DownloadSettings.MetadataCacheDirectory = _previousMetadataDir;
        DownloadSettings.ContentAddressedCacheEnabled = _previousCasEnabled;
        _client.Dispose();
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private void Use(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

    private static string Sha1Hex(byte[] data) => Convert.ToHexStringLower(SHA1.HashData(data));

    private static HttpResponseMessage Bytes(byte[] content, string? etag = null)
    {
        HttpResponseMessage response = new(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
        if (etag is not null) response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue(etag);
        return response;
    }

    [Fact]
    public async Task Metadata_cache_serves_fresh_then_revalidates_with_etag_then_falls_back_offline()
    {
        string cacheDir = Path.Combine(_root, "meta");
        const string url = "https://piston-meta.mojang.com/v1/packages/cache-test/1.21.4.json";
        const string validUrl = "https://piston-meta.mojang.com/v1/packages/cache-test/1.21.4-parent.json";
        byte[] payload = Encoding.UTF8.GetBytes("{\"id\":\"1.21.4\",\"mainClass\":\"net.minecraft.client.main.Main\"}");
        int requests = 0;
        bool offline = false;
        Use(request =>
        {
            requests++;
            if (offline) throw new HttpRequestException("offline");
            string uri = request.RequestUri!.AbsoluteUri;
            if (uri != url && uri != validUrl) return new HttpResponseMessage(HttpStatusCode.NotFound);
            string? ifNoneMatch = request.Headers.IfNoneMatch.FirstOrDefault()?.ToString();
            if (ifNoneMatch is not null) return new HttpResponseMessage(HttpStatusCode.NotModified);
            return Bytes(payload, "\"v1\"");
        });

        MetadataCacheOptions options = new()
        {
            FreshFor = TimeSpan.FromMinutes(10),
            AttemptTimeout = TimeSpan.FromSeconds(5),
            MaxStale = TimeSpan.FromDays(30),
            Validator = content => content.Length > 0 && content[0] == (byte)'{',
        };

        MetadataFetchResult first = await DownloadMetadataCache.FetchAsync([url], options, cacheDir);
        Assert.Equal(MetadataCacheStatus.Network, first.Status);
        Assert.Equal(payload, first.Content);
        Assert.Contains("v1", first.ETag);
        Assert.Equal(1, requests);
        Assert.True(File.Exists(DownloadMetadataCache.GetEntryPath(cacheDir, url)));

        MetadataFetchResult second = await DownloadMetadataCache.FetchAsync([url], options, cacheDir);
        Assert.Equal(MetadataCacheStatus.Fresh, second.Status);
        Assert.Equal(payload, second.Content);
        Assert.True(second.FromCache);
        Assert.Equal(1, requests);

        MetadataCacheOptions expired = new() { FreshFor = TimeSpan.Zero, AttemptTimeout = options.AttemptTimeout, MaxStale = options.MaxStale, Validator = options.Validator };
        MetadataFetchResult third = await DownloadMetadataCache.FetchAsync([url], expired, cacheDir);
        Assert.Equal(MetadataCacheStatus.Revalidated, third.Status);
        Assert.Equal(payload, third.Content);
        Assert.Equal(2, requests);

        offline = true;
        MetadataFetchResult fourth = await DownloadMetadataCache.FetchAsync([url], expired, cacheDir);
        Assert.Equal(MetadataCacheStatus.StaleOffline, fourth.Status);
        Assert.True(fourth.OfflineFallback);
        Assert.Equal(payload, fourth.Content);
        Assert.Equal(3, requests);

        // 多个候选：首个候选离线，第二个候选在线时直接成功，不落到旧缓存。
        offline = false;
        byte[] freshPayload = Encoding.UTF8.GetBytes("{\"id\":\"1.21.5\",\"mainClass\":\"net.minecraft.client.main.Main\"}");
        Use(request =>
        {
            requests++;
            string uri = request.RequestUri!.AbsoluteUri;
            if (uri == url) throw new HttpRequestException("primary offline");
            if (uri == validUrl) return Bytes(freshPayload, "\"v2\"");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        MetadataFetchResult fifth = await DownloadMetadataCache.FetchAsync([url, validUrl], expired, cacheDir);
        Assert.Equal(MetadataCacheStatus.Network, fifth.Status);
        Assert.Equal(freshPayload, fifth.Content);
        Assert.Equal(validUrl, fifth.SourceUrl);
    }

    [Fact]
    public async Task Metadata_cache_rejects_invalid_payload_and_does_not_persist_it()
    {
        string cacheDir = Path.Combine(_root, "meta-invalid");
        const string url = "https://piston-meta.mojang.com/v1/packages/bad/1.21.4.json";
        int requests = 0;
        Use(_ =>
        {
            requests++;
            return Bytes(Encoding.UTF8.GetBytes("<html>blocked</html>"));
        });
        MetadataCacheOptions options = new()
        {
            FreshFor = TimeSpan.FromMinutes(10),
            AttemptTimeout = TimeSpan.FromSeconds(5),
            Validator = content => content.Length > 0 && content[0] == (byte)'{',
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => DownloadMetadataCache.FetchAsync([url], options, cacheDir));
        Assert.False(File.Exists(DownloadMetadataCache.GetEntryPath(cacheDir, url)));

        await Assert.ThrowsAsync<InvalidOperationException>(() => DownloadMetadataCache.FetchAsync([url], options, cacheDir));
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task Manifest_uses_primary_then_falls_back_to_bmcl_and_serves_disk_cache_without_network()
    {
        DownloadSettings.MetadataCacheDirectory = Path.Combine(_root, "manifest-meta");
        DownloadSourceProvider.SetActive(DownloadSources.Official);
        DownloadSourceProvider.SetFallback(DownloadSources.Bmcl);
        string unique = Guid.NewGuid().ToString("N");
        string manifestUrl = "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json?test=" + unique;
        byte[] manifest = Encoding.UTF8.GetBytes(
            "{\"latest\":{\"release\":\"1.21.4\",\"snapshot\":\"25w01a\"},\"versions\":[{" +
            "\"id\":\"1.21.4\",\"type\":\"release\",\"url\":\"https://piston-meta.mojang.com/v1/packages/aaaa/1.21.4.json\"," +
            "\"time\":\"2025-01-01T00:00:00Z\",\"releaseTime\":\"2025-01-01T00:00:00Z\"}]}");
        List<string> requested = [];
        Use(request =>
        {
            string uri = request.RequestUri!.AbsoluteUri;
            requested.Add(uri);
            if (uri.Contains("piston-meta.mojang.com", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
            if (uri.Contains("bmclapi2.bangbang93.com", StringComparison.OrdinalIgnoreCase))
            {
                return Bytes(manifest, "\"m1\"");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        MinecraftManifest first = new(manifestUrl);
        IReadOnlyList<MinecraftVersion> versions = await first.GetVersionsAsync();
        Assert.Single(versions);
        Assert.Equal("1.21.4", versions[0].Id);
        Assert.True(versions[0].IsLatestRelease);
        Assert.NotNull(first.LastMetadata);
        Assert.Equal(MetadataCacheStatus.Network, first.LastMetadata!.Status);
        Assert.Contains("bmclapi2.bangbang93.com/mc/game/version_manifest_v2.json?test=" + unique, first.LastMetadata.SourceUrl);
        Assert.Equal(2, requested.Count);
        Assert.Contains("piston-meta.mojang.com", requested[0]);
        Assert.Contains("bmclapi2.bangbang93.com", requested[1]);

        // 清掉内存缓存后，新实例应直接命中磁盘缓存，不再发请求。
        first.InvalidateCache();
        MinecraftManifest second = new(manifestUrl);
        IReadOnlyList<MinecraftVersion> cached = await second.GetVersionsAsync();
        Assert.Single(cached);
        Assert.Equal(2, requested.Count);
        Assert.NotNull(second.LastMetadata);
        Assert.Equal(MetadataCacheStatus.Fresh, second.LastMetadata!.Status);
        Assert.Contains("bmclapi2.bangbang93.com", second.LastMetadata.SourceUrl);
    }

    [Fact]
    public async Task Explicitly_disabled_fallback_keeps_resources_and_manifest_on_the_primary_source()
    {
        DownloadSettings.MetadataCacheDirectory = Path.Combine(_root, "manifest-no-fallback");
        DownloadSourceProvider.SetActive(DownloadSources.Bmcl);
        DownloadSourceProvider.DisableFallback();
        Assert.True(DownloadSourceProvider.FallbackDisabled);
        Assert.Null(DownloadSourceProvider.ResolveFallback("https://piston-meta.mojang.com/mc/game/version_manifest_v2.json"));
        const string library = "https://libraries.minecraft.net/org/ow2/asm/asm/9.7/asm-9.7.jar";
        Assert.Equal(["https://bmclapi2.bangbang93.com/maven/org/ow2/asm/asm/9.7/asm-9.7.jar"], DownloadSourceProvider.GetCandidateUrls(library));

        List<string> requested = [];
        Use(request =>
        {
            requested.Add(request.RequestUri!.AbsoluteUri);
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });
        string manifestUrl = "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json?no-fallback=" + Guid.NewGuid().ToString("N");
        await Assert.ThrowsAsync<InvalidOperationException>(() => new MinecraftManifest(manifestUrl).GetVersionsAsync());
        Assert.Single(requested);
        Assert.Contains("bmclapi2.bangbang93.com", requested[0]);
    }

    [Fact]
    public async Task Install_reuses_metadata_disk_cache_and_content_cache_when_offline()
    {
        DownloadSettings.MetadataCacheDirectory = Path.Combine(_root, "cache-meta");
        string gameDir = Path.Combine(_root, "game");
        byte[] asset = Encoding.UTF8.GetBytes("asset-content-for-cas-test");
        string assetHash = Sha1Hex(asset);
        byte[] assetIndex = Encoding.UTF8.GetBytes(
            "{\"objects\":{\"test/asset.txt\":{\"hash\":\"" + assetHash + "\",\"size\":" + asset.Length + "}}}");
        string indexHash = Sha1Hex(assetIndex);
        string metadataUrl = "https://piston-meta.mojang.com/v1/packages/cachetest/cache-test.json";
        string indexUrl = "https://piston-meta.mojang.com/v1/packages/cachetest/index/17.json";
        string assetUrl = "https://resources.download.minecraft.net/" + assetHash[..2] + "/" + assetHash;
        string metadataJson = "{\"id\":\"cache-test\",\"mainClass\":\"net.minecraft.client.main.Main\",\"libraries\":[]," +
            "\"assetIndex\":{\"id\":\"17\",\"sha1\":\"" + indexHash + "\",\"size\":" + assetIndex.Length + ",\"url\":\"" + indexUrl + "\"}," +
            "\"downloads\":{}}";
        byte[] metadata = Encoding.UTF8.GetBytes(metadataJson);
        int requests = 0;
        bool offline = false;
        Use(request =>
        {
            requests++;
            if (offline) throw new HttpRequestException("offline");
            string uri = request.RequestUri!.AbsoluteUri;
            if (uri == metadataUrl) return Bytes(metadata);
            if (uri == indexUrl) return Bytes(assetIndex);
            if (uri == assetUrl) return Bytes(asset);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        string versionDir = Path.Combine(gameDir, "versions", "cache-test");
        string versionJsonPath = Path.Combine(versionDir, "cache-test.json");
        string indexPath = Path.Combine(gameDir, "assets", "indexes", "17.json");
        string assetPath = Path.Combine(gameDir, "assets", "objects", assetHash[..2], assetHash);
        string casPath = Path.Combine(gameDir, "cache", "files", assetHash[..2], assetHash);

        MinecraftDownload first = new(gameDir);
        await first.InstallAsync("cache-test", metadataUrl);
        Assert.NotNull(first.LastVersionMetadata);
        Assert.Equal(MetadataCacheStatus.Network, first.LastVersionMetadata!.Status);
        Assert.True(File.Exists(versionJsonPath));
        Assert.True(File.Exists(indexPath));
        Assert.True(File.Exists(assetPath));
        Assert.True(File.Exists(casPath));
        Assert.Equal(3, requests);

        // 模拟离线重装：删掉已安装的版本 JSON / 资源索引 / 资源对象，只留下元数据磁盘缓存与 CAS。
        File.Delete(versionJsonPath);
        File.Delete(indexPath);
        File.Delete(assetPath);
        offline = true;

        MinecraftDownload second = new(gameDir);
        await second.InstallAsync("cache-test", metadataUrl);
        Assert.NotNull(second.LastVersionMetadata);
        Assert.Equal(MetadataCacheStatus.Fresh, second.LastVersionMetadata!.Status);
        Assert.True(File.Exists(versionJsonPath));
        Assert.True(File.Exists(indexPath));
        Assert.True(File.Exists(assetPath));
        Assert.Equal(asset, await File.ReadAllBytesAsync(assetPath));
        Assert.Equal(assetIndex, await File.ReadAllBytesAsync(indexPath));
        Assert.Equal(3, requests);
    }

    [Fact]
    public void Content_addressed_cache_verifies_before_use_and_rejects_mismatched_hash()
    {
        string casRoot = Path.Combine(_root, "cas");
        byte[] content = Encoding.UTF8.GetBytes("hello-cas");
        string sha1 = Sha1Hex(content);
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(content));
        ContentAddressedCache cache = new(casRoot);

        Assert.True(ContentAddressedCache.IsSupportedHash(sha1));
        Assert.True(ContentAddressedCache.IsSupportedHash(sha256));
        Assert.False(ContentAddressedCache.IsSupportedHash(null));
        Assert.False(ContentAddressedCache.IsSupportedHash("xyz"));
        Assert.Equal("SHA1", ContentAddressedCache.AlgorithmFor(sha1));
        Assert.Equal("SHA256", ContentAddressedCache.AlgorithmFor(sha256));

        Assert.True(cache.TryStoreBytes(content, sha1));
        Assert.True(cache.TryStoreBytes(content, sha256));
        Assert.Equal(cache.GetPath(sha1), cache.TryGetPath(sha1));
        Assert.Equal(content, File.ReadAllBytes(cache.GetPath(sha1)));
        Assert.False(cache.TryStoreBytes(Encoding.UTF8.GetBytes("tampered"), Sha1Hex(Encoding.UTF8.GetBytes("other"))));

        string destination = Path.Combine(casRoot, "out", "copy.bin");
        Assert.True(cache.TryCopyTo(sha1, destination));
        Assert.Equal(content, File.ReadAllBytes(destination));

        string source = Path.Combine(_root, "source.bin");
        File.WriteAllBytes(source, content);
        Assert.True(cache.TryStoreFile(source, sha1));
        Assert.False(cache.TryStoreFile(source, new string('0', 40)));
        Assert.True(ContentAddressedCache.VerifyFile(source, sha1));
        Assert.True(ContentAddressedCache.VerifyFile(source, sha256));
        Assert.False(ContentAddressedCache.VerifyFile(source, new string('a', 64)));

        // 缓存文件被破坏后，校验失败即视为未命中，调用方会回退到网络下载。
        File.WriteAllBytes(cache.GetPath(sha1), Encoding.UTF8.GetBytes("corrupted"));
        Assert.Null(cache.TryGetPath(sha1));
        Assert.False(ContentAddressedCache.VerifyFile(cache.GetPath(sha1), sha1));
    }

    [Fact]
    public void Apache_maven_alias_uses_central_mirrors_and_is_allowed_by_download_policy()
    {
        DownloadSourceProvider.SetActive(DownloadSources.Official);
        DownloadSourceProvider.SetFallback(null);
        const string original = "https://repo.maven.apache.org/maven2/org/ow2/asm/asm/9.7/asm-9.7.jar";
        IReadOnlyList<string> candidates = DownloadSourceProvider.GetCandidateUrls(original);
        Assert.Equal(3, candidates.Count);
        Assert.Equal(original, candidates[0]);
        Assert.Equal("https://mirrors.cloud.tencent.com/nexus/repository/maven-public/org/ow2/asm/asm/9.7/asm-9.7.jar", candidates[1]);
        Assert.Equal("https://maven.aliyun.com/repository/public/org/ow2/asm/asm/9.7/asm-9.7.jar", candidates[2]);
        foreach (string candidate in candidates) DownloadSourceProvider.EnsureAllowedUrl(candidate);
    }

    [Fact]
    public async Task Candidate_urls_cover_builtin_alternates_maven_mirrors_and_fail_over_on_http_error()
    {
        // 默认主源 official + 回退 bmcl：官方优先、BMCLAPI 次之。
        DownloadSourceProvider.SetActive(DownloadSources.Official);
        DownloadSourceProvider.SetFallback(DownloadSources.Bmcl);
        const string versionUrl = "https://piston-meta.mojang.com/v1/packages/aaaa/1.21.4.json";
        IReadOnlyList<string> officialFirst = DownloadSourceProvider.GetCandidateUrls(versionUrl);
        Assert.Equal(2, officialFirst.Count);
        Assert.Equal(versionUrl, officialFirst[0]);
        Assert.Equal("https://bmclapi2.bangbang93.com/v1/packages/aaaa/1.21.4.json", officialFirst[1]);

        // 主源 bmcl + 回退 official：BMCLAPI 优先。
        DownloadSourceProvider.SetActive(DownloadSources.Bmcl);
        DownloadSourceProvider.SetFallback(DownloadSources.Official);
        IReadOnlyList<string> bmclFirst = DownloadSourceProvider.GetCandidateUrls(versionUrl);
        Assert.Equal("https://bmclapi2.bangbang93.com/v1/packages/aaaa/1.21.4.json", bmclFirst[0]);
        Assert.Equal(versionUrl, bmclFirst[1]);

        // 回退源显式 none：只保留主源，不追加内置互备。
        DownloadSourceProvider.SetActive(DownloadSources.Official);
        DownloadSourceProvider.SetFallback(null);
        IReadOnlyList<string> single = DownloadSourceProvider.GetCandidateUrls(versionUrl);
        Assert.Single(single);
        Assert.Equal(versionUrl, single[0]);

        // 已是 BMCLAPI 的地址会反向补齐官方地址。
        DownloadSourceProvider.SetFallback(DownloadSources.Bmcl);
        IReadOnlyList<string> reverse = DownloadSourceProvider.GetCandidateUrls(
            "https://bmclapi2.bangbang93.com/maven/net/neoforged/neoforge/21.1.1/neoforge-21.1.1-universal.jar");
        Assert.Equal("https://bmclapi2.bangbang93.com/maven/net/neoforged/neoforge/21.1.1/neoforge-21.1.1-universal.jar", reverse[0]);
        Assert.Equal("https://maven.neoforged.net/releases/net/neoforged/neoforge/21.1.1/neoforge-21.1.1-universal.jar", reverse[1]);

        // Maven Central 库：即使回退源为 none 也追加腾讯云 / 阿里云公共镜像。
        DownloadSourceProvider.SetFallback(null);
        IReadOnlyList<string> maven = DownloadSourceProvider.GetCandidateUrls(
            "https://repo1.maven.org/maven2/org/ow2/asm/asm/9.7/asm-9.7.jar");
        Assert.Equal(3, maven.Count);
        Assert.Equal("https://repo1.maven.org/maven2/org/ow2/asm/asm/9.7/asm-9.7.jar", maven[0]);
        Assert.Equal("https://mirrors.cloud.tencent.com/nexus/repository/maven-public/org/ow2/asm/asm/9.7/asm-9.7.jar", maven[1]);
        Assert.Equal("https://maven.aliyun.com/repository/public/org/ow2/asm/asm/9.7/asm-9.7.jar", maven[2]);
        DownloadSourceProvider.EnsureAllowedUrl(maven[1]);
        DownloadSourceProvider.EnsureAllowedUrl(maven[2]);

        // GetBytesAsync：首个候选 503 时自动落到下一个候选。
        DownloadSourceProvider.SetActive(DownloadSources.Official);
        DownloadSourceProvider.SetFallback(DownloadSources.Bmcl);
        List<string> attempts = [];
        Use(request =>
        {
            string uri = request.RequestUri!.AbsoluteUri;
            attempts.Add(uri);
            if (uri.StartsWith("https://piston-meta.mojang.com/", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
            if (uri.StartsWith("https://bmclapi2.bangbang93.com/", StringComparison.OrdinalIgnoreCase))
            {
                return Bytes(Encoding.UTF8.GetBytes("ok-from-bmcl"));
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        byte[] bytes = await DownloadSourceProvider.GetBytesAsync(versionUrl);
        Assert.Equal("ok-from-bmcl", Encoding.UTF8.GetString(bytes));
        Assert.Equal(2, attempts.Count);
        Assert.Contains("bmclapi2.bangbang93.com", attempts[1]);
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
