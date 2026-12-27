using System.Net;
using System.Net.Http;
using MofuCore.Download.CurseForge;
using MofuCore.Download.Modrinth;
using Xunit;

namespace MofuCore.Tests;

/// <summary>CurseForge 目录 API 的官方/镜像切换、有限重试与安全回退，全程使用注入的假 HTTP。</summary>
[Collection("ResourceApi")]
public sealed class CurseForgeApiMirrorTests : IDisposable
{
    private const string Official = "https://api.curseforge.com/v1";
    private const string OfficialProject = Official + "/mods/101";
    private const string Mirror = "https://mirror.test/curseforge/v1";
    private const string MirrorProject = Mirror + "/mods/101";
    private const string ApiKey = "test-secret-key";
    private readonly RecordingHandler _handler = new();
    private readonly HttpClient _client;

    public CurseForgeApiMirrorTests()
    {
        _client = new HttpClient(_handler);
        ModrinthApiClient.SetHttpForTests(_client);
        ModrinthApiClient.SetEndpoints("https://api.modrinth.test/v2", "https://mirror.test/modrinth/v2");
        ModrinthApiClient.SetMirrorPolicy(true, false);
    }

    public void Dispose()
    {
        ModrinthApiClient.SetHttpForTests(null);
        ModrinthApiClient.ResetEndpoints();
        _client.Dispose();
    }

    private static string ProjectJson(string title)
        => "{\"data\":{\"id\":101,\"name\":\"" + title + "\",\"slug\":\"demo\",\"classId\":6,\"summary\":\"s\"}}";

    private static HttpResponseMessage Project(string title) => ResourceApiTestSupport.RawJson(ProjectJson(title));

    [Fact]
    public async Task Official_success_uses_official_only_and_sends_the_api_key()
    {
        _handler.Responder = request => IsOfficial(request) ? Project("Official Demo") : throw new InvalidOperationException("mirror must not be contacted");
        CurseForgeCatalog catalog = new(ApiKey, _client);

        CurseForgeProject? project = await catalog.GetProjectAsync(101);

        Assert.Equal("Official Demo", project!.Title);
        Assert.Equal([OfficialProject], _handler.Urls);
        Assert.All(_handler.Calls, call =>
        {
            Assert.Equal(ApiKey, call.ApiKey);
            Assert.Equal("application/json", call.Accept);
        });
        Assert.False(ModrinthResourceSearch.MirrorPreferred);
    }

    [Fact]
    public async Task Official_transient_failures_fall_back_to_mirror_then_recovery_restores_official_priority()
    {
        _handler.Responder = request => IsOfficial(request) ? ResourceApiTestSupport.Empty(HttpStatusCode.ServiceUnavailable) : Project("Mirror Demo");
        CurseForgeCatalog catalog = new(ApiKey, _client);

        CurseForgeProject? mirrored = await catalog.GetProjectAsync(101);

        Assert.Equal("Mirror Demo", mirrored!.Title);
        Assert.Equal([OfficialProject, OfficialProject, OfficialProject, MirrorProject], _handler.Urls);
        Assert.All(_handler.Calls.Where(call => call.Url == MirrorProject), call =>
        {
            Assert.Equal(ApiKey, call.ApiKey);
            Assert.Equal("application/json", call.Accept);
        });
        Assert.True(ModrinthResourceSearch.MirrorPreferred);
        Assert.True(ModrinthResourceSearch.UsedMirror);

        // 镜像偏好由成功响应自适应保持：下一次直接使用镜像。
        _handler.Urls.Clear();
        Assert.Equal("Mirror Demo", (await catalog.GetProjectAsync(101))!.Title);
        Assert.Equal([MirrorProject], _handler.Urls);

        // 官方恢复后立即恢复官方优先，不再先请求镜像。
        _handler.Responder = request => IsOfficial(request) ? Project("Official Back") : ResourceApiTestSupport.Empty(HttpStatusCode.BadGateway);
        _handler.Urls.Clear();
        Assert.Equal("Official Back", (await catalog.GetProjectAsync(101))!.Title);
        Assert.Equal([MirrorProject, MirrorProject, MirrorProject, OfficialProject], _handler.Urls);
        Assert.False(ModrinthResourceSearch.MirrorPreferred);
        _handler.Urls.Clear();
        Assert.Equal("Official Back", (await catalog.GetProjectAsync(101))!.Title);
        Assert.Equal([OfficialProject], _handler.Urls);
    }

    [Fact]
    public async Task Network_failure_on_official_falls_back_to_mirror()
    {
        _handler.Responder = request => IsOfficial(request) ? throw new HttpRequestException("official-unreachable") : Project("Mirror Rescue");
        CurseForgeCatalog catalog = new(ApiKey, _client);

        CurseForgeProject? project = await catalog.GetProjectAsync(101);

        Assert.Equal("Mirror Rescue", project!.Title);
        Assert.Equal([OfficialProject, OfficialProject, OfficialProject, MirrorProject], _handler.Urls);
        Assert.Equal(ApiKey, _handler.Calls[3].ApiKey);
        Assert.True(ModrinthResourceSearch.MirrorPreferred);
    }

    private static async Task WarmMirrorPreferenceAsync(HttpClient client, RecordingHandler handler)
    {
        handler.Responder = request => request.RequestUri!.Host == "mirror.test" ? Project("Mirror Warm") : throw new InvalidOperationException("warm request must use preferred mirror");
        ModrinthApiClient.SetMirrorPolicy(true, true);
        CurseForgeProject? warm = await new CurseForgeCatalog(ApiKey, client).GetProjectAsync(101);
        Assert.Equal("Mirror Warm", warm!.Title);
        Assert.True(ModrinthResourceSearch.MirrorPreferred);
        handler.Urls.Clear();
        handler.Calls.Clear();
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task Mirror_preferred_business_failure_rechecks_official_and_clears_preference(HttpStatusCode mirrorFailure)
    {
        await WarmMirrorPreferenceAsync(_client, _handler);
        _handler.Responder = request => IsOfficial(request) ? Project("Official Fresh") : ResourceApiTestSupport.Empty(mirrorFailure);
        CurseForgeCatalog catalog = new(ApiKey, _client);

        CurseForgeProject? project = await catalog.GetProjectAsync(101);

        Assert.Equal("Official Fresh", project!.Title);
        Assert.Equal([MirrorProject, OfficialProject], _handler.Urls);
        Assert.False(ModrinthResourceSearch.MirrorPreferred);
        _handler.Urls.Clear();
        Assert.Equal("Official Fresh", (await catalog.GetProjectAsync(101))!.Title);
        Assert.Equal([OfficialProject], _handler.Urls);
    }

    [Fact]
    public async Task Mirror_preferred_corrupt_response_falls_back_to_official_and_clears_preference()
    {
        await WarmMirrorPreferenceAsync(_client, _handler);
        _handler.Responder = request => IsOfficial(request) ? Project("Official Fresh") : ResourceApiTestSupport.RawJson("<html>broken</html>");
        CurseForgeCatalog catalog = new(ApiKey, _client);

        CurseForgeProject? project = await catalog.GetProjectAsync(101);

        Assert.Equal("Official Fresh", project!.Title);
        Assert.Equal([MirrorProject, MirrorProject, MirrorProject, OfficialProject], _handler.Urls);
        Assert.False(ModrinthResourceSearch.MirrorPreferred);
    }

    [Fact]
    public async Task Disabled_mirror_never_receives_requests_or_api_key_and_only_official_is_retried()
    {
        ModrinthApiClient.SetMirrorPolicy(false, false);
        _handler.Responder = request => IsOfficial(request) ? ResourceApiTestSupport.Empty(HttpStatusCode.ServiceUnavailable) : Project("Must Not Be Used");
        CurseForgeCatalog catalog = new(ApiKey, _client);

        CurseForgeApiException failure = await Assert.ThrowsAsync<CurseForgeApiException>(() => catalog.GetProjectAsync(101));

        Assert.Equal(503, failure.StatusCode);
        Assert.Contains("503", failure.Message);
        Assert.Equal([OfficialProject, OfficialProject, OfficialProject], _handler.Urls);
        Assert.All(_handler.Calls, call => Assert.Equal(OfficialProject, call.Url));
        Assert.False(ModrinthResourceSearch.MirrorPreferred);
    }

    [Fact]
    public async Task Sustained_official_and_mirror_failures_report_official_error_not_a_mirror_404()
    {
        _handler.Responder = request => IsOfficial(request)
            ? ResourceApiTestSupport.Empty(HttpStatusCode.ServiceUnavailable)
            : ResourceApiTestSupport.Empty(HttpStatusCode.NotFound);
        CurseForgeCatalog catalog = new(ApiKey, _client);

        CurseForgeApiException failure = await Assert.ThrowsAsync<CurseForgeApiException>(() => catalog.GetProjectAsync(101));

        Assert.Equal(503, failure.StatusCode);
        Assert.Contains("503", failure.Message);
        Assert.Equal([OfficialProject, OfficialProject, OfficialProject, MirrorProject], _handler.Urls);
        Assert.False(ModrinthResourceSearch.MirrorPreferred);
        Assert.False(ModrinthResourceSearch.UsedMirror);
    }

    [Fact]
    public async Task Official_404_is_authoritative_and_mirror_is_not_contacted()
    {
        _handler.Responder = request => IsOfficial(request) ? ResourceApiTestSupport.Empty(HttpStatusCode.NotFound) : Project("Must Not Be Used");
        CurseForgeCatalog catalog = new(ApiKey, _client);

        Assert.Null(await catalog.GetProjectAsync(101));
        Assert.Equal([OfficialProject], _handler.Urls);
        Assert.False(ModrinthResourceSearch.MirrorPreferred);
    }

    [Fact]
    public async Task Official_auth_failure_is_not_retried_or_forwarded_to_mirror()
    {
        _handler.Responder = request => IsOfficial(request) ? ResourceApiTestSupport.Empty(HttpStatusCode.Forbidden) : Project("Must Not Be Used");
        CurseForgeCatalog catalog = new(ApiKey, _client);

        CurseForgeApiException failure = await Assert.ThrowsAsync<CurseForgeApiException>(() => catalog.GetProjectAsync(101));

        Assert.Equal(403, failure.StatusCode);
        Assert.Contains("API Key", failure.Message);
        Assert.Equal([OfficialProject], _handler.Urls);
        Assert.False(ModrinthResourceSearch.MirrorPreferred);
    }

    [Fact]
    public async Task Custom_catalog_root_stays_direct_regardless_of_mirror_policy()
    {
        ModrinthApiClient.SetMirrorPolicy(true, true);
        const string custom = "https://custom-cf.test/v1";
        _handler.Responder = request => request.RequestUri!.ToString() == custom + "/mods/101" ? Project("Custom Root") : throw new InvalidOperationException("custom root must not be mirrored");
        CurseForgeCatalog catalog = new(ApiKey, _client, custom);

        Assert.Equal("Custom Root", (await catalog.GetProjectAsync(101))!.Title);
        Assert.Equal([custom + "/mods/101"], _handler.Urls);
        Assert.Equal(ApiKey, Assert.Single(_handler.Calls).ApiKey);
    }

    private static bool IsOfficial(HttpRequestMessage request) => request.RequestUri!.ToString() == OfficialProject;

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Responder { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.NotFound);
        public List<string> Urls { get; } = [];
        public List<(string Url, string? ApiKey, string? Accept)> Calls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri?.ToString() ?? string.Empty;
            string? apiKey = request.Headers.TryGetValues("x-api-key", out IEnumerable<string>? keys) ? string.Join(",", keys) : null;
            string? accept = request.Headers.TryGetValues("Accept", out IEnumerable<string>? accepts) ? string.Join(",", accepts) : null;
            Urls.Add(url);
            Calls.Add((url, apiKey, accept));
            return Task.FromResult(Responder(request));
        }
    }
}
