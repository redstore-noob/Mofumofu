using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using MofuCore.Account;
using Xunit;

namespace MofuCore.Tests;

/// <summary>注入器产物候选：官方元数据与 BMCLAPI 元数据都要能在镜像失败时回到官方，且始终校验元数据哈希。</summary>
[Collection("MinecraftDownloadSharedState")]
public sealed class AuthlibInjectorRouteTests : IDisposable
{
    private const string OfficialMetadata = "https://authlib-injector.yushi.moe/artifact/latest.json";
    private const string MirrorMetadata = "https://bmclapi2.bangbang93.com/mirrors/authlib-injector/artifact/latest.json";
    private const string OfficialArtifact = "https://authlib-injector.yushi.moe/artifact/56/authlib-injector-1.2.8.jar";
    private const string MirrorArtifact = "https://bmclapi2.bangbang93.com/mirrors/authlib-injector/artifact/56/authlib-injector-1.2.8.jar";
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "test-data", "injector-route-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        AuthlibInjector.SetHttpForTests(null);
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    [Fact]
    public void Injectable_artifact_candidates_keep_official_fallback_and_require_https()
    {
        Assert.Equal([MirrorArtifact, OfficialArtifact], AuthlibInjector.ResolveDownloadUrls(OfficialMetadata, OfficialArtifact));
        Assert.Equal([MirrorArtifact, OfficialArtifact], AuthlibInjector.ResolveDownloadUrls(MirrorMetadata, MirrorArtifact));
        // 官方元数据里的明文地址只会生成 HTTPS 镜像候选，不回落到明文产物。
        Assert.Equal([MirrorArtifact], AuthlibInjector.ResolveDownloadUrls(OfficialMetadata, OfficialArtifact.Replace("https://", "http://", StringComparison.Ordinal)));
        Assert.Empty(AuthlibInjector.ResolveDownloadUrls(OfficialMetadata, "ftp://authlib-injector.yushi.moe/artifact/56/x.jar"));
        Assert.Empty(AuthlibInjector.ResolveDownloadUrls(OfficialMetadata, "../authlib-injector-1.2.8.jar"));
    }

    private static string Metadata(string artifactUrl, byte[] payload)
    {
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(payload));
        return $"{{\"version\":\"1.2.8\",\"download_url\":\"{artifactUrl}\",\"checksums\":{{\"sha256\":\"{sha256}\"}}}}";
    }

    private static HttpResponseMessage Respond(string? body = null) => body is null
        ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        : new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = body.Length == 0 ? new ByteArrayContent([]) : new StringContent(body, Encoding.UTF8)
        };

    [Fact]
    public async Task Official_metadata_falls_back_to_official_artifact_when_mirror_bytes_are_tampered()
    {
        Directory.CreateDirectory(_root);
        byte[] genuine = Encoding.UTF8.GetBytes("genuine authlib injector artifact");
        byte[] tampered = Encoding.UTF8.GetBytes("tampered authlib injector bytes");
        List<string> requests = [];
        using HttpClient client = new(new DelegateHandler(request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            requests.Add(url);
            if (url == OfficialMetadata) return Respond(Metadata(OfficialArtifact, genuine));
            if (url == MirrorArtifact) return Respond(Encoding.UTF8.GetString(tampered));
            if (url == OfficialArtifact) return Respond(Encoding.UTF8.GetString(genuine));
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));
        AuthlibInjector.SetHttpForTests(client);

        string path = await AuthlibInjector.EnsureAsync(_root);

        Assert.Equal(Path.Combine(_root, "authlib-injector", "authlib-injector-1.2.8.jar"), path);
        Assert.Equal(genuine, await File.ReadAllBytesAsync(path));
        Assert.Contains(MirrorArtifact, requests);
        Assert.Contains(OfficialArtifact, requests);
        Assert.DoesNotContain(MirrorMetadata, requests);
    }

    [Fact]
    public async Task Mirror_metadata_also_retries_official_artifact_when_mirror_is_unavailable()
    {
        Directory.CreateDirectory(_root);
        byte[] genuine = Encoding.UTF8.GetBytes("genuine injector from official CDN");
        List<string> requests = [];
        using HttpClient client = new(new DelegateHandler(request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            requests.Add(url);
            if (url == OfficialMetadata) return Respond();
            if (url == MirrorMetadata) return Respond(Metadata(MirrorArtifact, genuine));
            if (url == OfficialArtifact) return Respond(Encoding.UTF8.GetString(genuine));
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        }));
        AuthlibInjector.SetHttpForTests(client);

        string path = await AuthlibInjector.EnsureAsync(_root);

        Assert.Equal(genuine, await File.ReadAllBytesAsync(path));
        Assert.Equal(OfficialMetadata, requests[0]);
        Assert.Contains(MirrorMetadata, requests);
        Assert.Contains(MirrorArtifact, requests);
        Assert.Contains(OfficialArtifact, requests);
    }

    [Fact]
    public async Task Neither_source_accepts_tampered_bytes_or_leaves_a_jar_behind()
    {
        Directory.CreateDirectory(_root);
        byte[] genuine = Encoding.UTF8.GetBytes("expected upstream bytes");
        using HttpClient client = new(new DelegateHandler(request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            if (url == OfficialMetadata) return Respond(Metadata(OfficialArtifact, genuine));
            if (url == MirrorMetadata) return Respond(Metadata(MirrorArtifact, genuine));
            return Respond("tampered payload");
        }));
        AuthlibInjector.SetHttpForTests(client);

        await Assert.ThrowsAsync<InvalidOperationException>(() => AuthlibInjector.EnsureAsync(_root));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_root, "authlib-injector"), "authlib-injector-*.jar"));
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
