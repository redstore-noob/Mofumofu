using System.Net;
using System.Net.Http;
using MofuCore.Download.Modrinth;
using Xunit;

namespace MofuCore.Tests;

/// <summary>镜像缓存的业务错误/损坏响应不得当作官方结论，也不得让镜像偏好永久粘住。</summary>
[Collection("ResourceApi")]
public sealed class ModrinthFailoverTests : IDisposable
{
    private const string OfficialRoot = "https://official.test/v2";
    private const string MirrorRoot = "https://mirror.test/v2";
    private readonly StubHttpHandler _handler = new();
    private readonly HttpClient _client;

    public ModrinthFailoverTests()
    {
        _client = new HttpClient(_handler);
        ModrinthApiClient.SetHttpForTests(_client);
        ModrinthResourceDetails.ClearCache();
    }

    public void Dispose()
    {
        ModrinthApiClient.SetHttpForTests(null);
        ModrinthApiClient.ResetEndpoints();
        ModrinthResourceDetails.ClearCache();
        _client.Dispose();
    }

    private static string ProjectJson(string title)
        => "{\"id\":\"P1\",\"slug\":\"demo\",\"title\":\"" + title + "\",\"description\":\"d\",\"project_type\":\"mod\"}";

    private static bool IsOfficial(HttpRequestMessage request)
        => request.RequestUri!.ToString().StartsWith(OfficialRoot, StringComparison.Ordinal);

    /// <summary>官方先故障一次、镜像成功，使下一次请求从镜像开始。</summary>
    private async Task WarmMirrorPreferenceAsync()
    {
        ModrinthApiClient.SetEndpoints(OfficialRoot, MirrorRoot);
        ModrinthResourceDetails.ClearCache();
        _handler.Responder = request => IsOfficial(request)
            ? throw new HttpRequestException("official down")
            : ResourceApiTestSupport.RawJson(ProjectJson("Mirror Warm"));
        ModrinthProjectDetails? warm = await ModrinthResourceDetails.GetProjectAsync("demo");
        Assert.Equal("Mirror Warm", warm!.Title);
        Assert.True(ModrinthResourceDetails.UsedMirror);
        ModrinthResourceDetails.ClearCache();
        _handler.Requests.Clear();
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task Mirror_preferred_business_failure_rechecks_official_and_clears_preference(HttpStatusCode mirrorFailure)
    {
        await WarmMirrorPreferenceAsync();
        _handler.Responder = request => IsOfficial(request)
            ? ResourceApiTestSupport.RawJson(ProjectJson("Official Fresh"))
            : ResourceApiTestSupport.Empty(mirrorFailure);

        ModrinthProjectDetails? fresh = await ModrinthResourceDetails.GetProjectAsync("demo");

        Assert.NotNull(fresh);
        Assert.Equal("Official Fresh", fresh!.Title);
        Assert.False(ModrinthResourceDetails.UsedMirror);
        Assert.Equal([MirrorRoot + "/project/demo", OfficialRoot + "/project/demo"], _handler.Requests);

        // 偏好已清除：下一次成功读取从官方开始，不再先吃一次镜像业务错误。
        ModrinthResourceDetails.ClearCache();
        _handler.Requests.Clear();
        Assert.NotNull(await ModrinthResourceDetails.GetProjectAsync("demo"));
        Assert.Equal([OfficialRoot + "/project/demo"], _handler.Requests);
    }

    [Fact]
    public async Task Mirror_preferred_invalid_json_falls_back_to_official_and_does_not_stay_preferred()
    {
        await WarmMirrorPreferenceAsync();
        _handler.Responder = request => IsOfficial(request)
            ? ResourceApiTestSupport.RawJson(ProjectJson("Official Fresh"))
            : ResourceApiTestSupport.RawJson("not-json-at-all");

        ModrinthProjectDetails? fresh = await ModrinthResourceDetails.GetProjectAsync("demo");

        Assert.Equal("Official Fresh", fresh!.Title);
        Assert.False(ModrinthResourceDetails.UsedMirror);
        Assert.Equal([MirrorRoot + "/project/demo", OfficialRoot + "/project/demo"], _handler.Requests);
        ModrinthResourceDetails.ClearCache();
        _handler.Requests.Clear();
        Assert.Equal("Official Fresh", (await ModrinthResourceDetails.GetProjectAsync("demo"))!.Title);
        Assert.Equal([OfficialRoot + "/project/demo"], _handler.Requests);
    }

    [Fact]
    public async Task Official_invalid_json_is_retried_against_mirror()
    {
        ModrinthApiClient.SetEndpoints(OfficialRoot, MirrorRoot);
        _handler.Responder = request => IsOfficial(request)
            ? ResourceApiTestSupport.RawJson("{\"title\":truncated")
            : ResourceApiTestSupport.RawJson(ProjectJson("Mirror Rescue"));

        ModrinthProjectDetails? rescued = await ModrinthResourceDetails.GetProjectAsync("demo");

        Assert.Equal("Mirror Rescue", rescued!.Title);
        Assert.True(ModrinthResourceDetails.UsedMirror);
        Assert.Equal([OfficialRoot + "/project/demo", MirrorRoot + "/project/demo"], _handler.Requests);
    }

    [Fact]
    public async Task Both_invalid_json_fail_without_caching_and_restart_from_official()
    {
        ModrinthApiClient.SetEndpoints(OfficialRoot, MirrorRoot);
        _handler.Responder = _ => ResourceApiTestSupport.RawJson("not-json-at-all");

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() => ModrinthResourceDetails.GetProjectAsync("demo"));
        Assert.Contains("Modrinth 接口访问失败", error.Message);
        Assert.Contains("official.test", error.Message);
        Assert.Contains("mirror.test", error.Message);
        Assert.False(ModrinthApiClient.IsNotFound(error));
        Assert.Null(ModrinthApiClient.StatusOf(error));
        Assert.False(ModrinthResourceDetails.UsedMirror);
        Assert.Equal([OfficialRoot + "/project/demo", MirrorRoot + "/project/demo", OfficialRoot + "/project/demo"], _handler.Requests);

        await Assert.ThrowsAsync<InvalidOperationException>(() => ModrinthResourceDetails.GetProjectAsync("demo"));
        Assert.Equal(6, _handler.Requests.Count);
        Assert.StartsWith(OfficialRoot, _handler.Requests[3]);
    }

    [Fact]
    public async Task Authoritative_official_404_does_not_ask_mirror()
    {
        ModrinthApiClient.SetEndpoints(OfficialRoot, MirrorRoot);
        _handler.Responder = request => IsOfficial(request)
            ? ResourceApiTestSupport.Empty(HttpStatusCode.NotFound)
            : ResourceApiTestSupport.RawJson(ProjectJson("Stale Mirror Copy"));

        Assert.Null(await ModrinthResourceDetails.GetProjectAsync("missing"));
        Assert.Equal([OfficialRoot + "/project/missing"], _handler.Requests);
        Assert.False(ModrinthResourceDetails.UsedMirror);
    }

    [Fact]
    public async Task Official_server_error_is_not_masked_by_mirror_404()
    {
        ModrinthApiClient.SetEndpoints(OfficialRoot, MirrorRoot);
        _handler.Responder = request => IsOfficial(request)
            ? ResourceApiTestSupport.Empty(HttpStatusCode.InternalServerError)
            : ResourceApiTestSupport.Empty(HttpStatusCode.NotFound);

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() => ModrinthResourceDetails.GetProjectAsync("demo"));

        Assert.Equal(500, ModrinthApiClient.StatusOf(error));
        Assert.False(ModrinthApiClient.IsNotFound(error));
        Assert.Equal(3, _handler.Requests.Count);
        Assert.False(ModrinthResourceDetails.UsedMirror);
    }

    [Fact]
    public async Task Update_hash_lookup_fails_over_when_preferred_mirror_returns_invalid_json()
    {
        await WarmMirrorPreferenceAsync();
        bool officialLookupSucceeded = false;
        _handler.Responder = request => request.RequestUri!.ToString() switch
        {
            MirrorRoot + "/version_files/update" => ResourceApiTestSupport.RawJson("not-json-at-all"),
            OfficialRoot + "/version_files/update" => Success(),
            _ => throw new InvalidOperationException("unexpected request " + request.RequestUri),
        };
        HttpResponseMessage Success()
        {
            officialLookupSucceeded = true;
            return ResourceApiTestSupport.RawJson("{}");
        }

        IReadOnlyDictionary<string, ModrinthVersionFileUpdate> updates = await ModrinthResourceDownload.GetLatestVersionFilesByHashesAsync([new string('a', 40)]);

        Assert.Empty(updates);
        Assert.True(officialLookupSucceeded);
        Assert.False(ModrinthResourceDetails.UsedMirror);
        Assert.Equal([MirrorRoot + "/version_files/update", OfficialRoot + "/version_files/update"], _handler.Requests);
    }

    [Fact]
    public async Task Version_hash_lookup_fails_over_when_preferred_mirror_returns_invalid_json()
    {
        await WarmMirrorPreferenceAsync();
        string hash = new('b', 40);
        string officialPayload = "{\"" + hash + "\":{\"id\":\"ver1\",\"project_id\":\"P1\",\"version_number\":\"1.0\",\"game_versions\":[\"1.21.1\"],\"loaders\":[\"fabric\"],\"date_published\":\"2026-01-01T00:00:00Z\",\"files\":[{\"url\":\"https://cdn.modrinth.com/data/P1/ver1/mod.jar\",\"filename\":\"mod.jar\",\"size\":42,\"hashes\":{\"sha1\":\"" + hash + "\"},\"primary\":true}]}}";
        _handler.Responder = request => request.RequestUri!.ToString() switch
        {
            MirrorRoot + "/version_files" => ResourceApiTestSupport.RawJson("not-json-at-all"),
            OfficialRoot + "/version_files" => ResourceApiTestSupport.RawJson(officialPayload),
            _ => throw new InvalidOperationException("unexpected request " + request.RequestUri),
        };

        IReadOnlyDictionary<string, ModrinthVersionFileMatch> matches = await ModrinthResourceDownload.GetVersionFilesByHashesAsync([hash]);

        ModrinthVersionFileMatch match = Assert.Single(matches).Value;
        Assert.Equal("P1", match.ProjectId);
        Assert.Equal("ver1", match.VersionId);
        Assert.Equal("mod.jar", match.File.Filename);
        Assert.False(ModrinthResourceDetails.UsedMirror);
        Assert.Equal([MirrorRoot + "/version_files", OfficialRoot + "/version_files"], _handler.Requests);
    }

    [Fact]
    public async Task Disabled_mirror_policy_never_contacts_mirror_even_when_official_is_unreachable()
    {
        ModrinthApiClient.SetEndpoints(OfficialRoot, MirrorRoot);
        ModrinthApiClient.SetMirrorPolicy(false, preferMirror: true);
        _handler.Responder = request => IsOfficial(request)
            ? throw new HttpRequestException("official down")
            : ResourceApiTestSupport.RawJson(ProjectJson("Mirror should stay untouched"));
        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ModrinthResourceDetails.GetProjectAsync("demo"));

        Assert.Contains("official down", error.Message, StringComparison.Ordinal);
        Assert.False(ModrinthApiClient.MirrorAllowed);
        Assert.False(ModrinthResourceDetails.UsedMirror);
        Assert.Equal([OfficialRoot + "/project/demo", OfficialRoot + "/project/demo"], _handler.Requests);
        Assert.All(_handler.Requests, url => Assert.DoesNotContain("mirror.test", url, StringComparison.Ordinal));

        // 重新开启镜像优先后，官方不可达会立即选择镜像。
        _handler.Requests.Clear();
        ModrinthApiClient.SetMirrorPolicy(true, preferMirror: true);
        ModrinthProjectDetails? project = await ModrinthResourceDetails.GetProjectAsync("demo");
        Assert.Equal("Mirror should stay untouched", project!.Title);
        Assert.True(ModrinthResourceDetails.UsedMirror);
        Assert.Equal([MirrorRoot + "/project/demo"], _handler.Requests);
    }

    [Fact]
    public async Task Official_primary_with_mirror_fallback_restores_official_priority_after_earlier_mirror_success()
    {
        await WarmMirrorPreferenceAsync();
        Assert.True(ModrinthApiClient.UsedMirror);

        ModrinthApiClient.SetMirrorPolicy(true, preferMirror: false);
        _handler.Responder = request => IsOfficial(request)
            ? ResourceApiTestSupport.RawJson(ProjectJson("Official Priority"))
            : throw new InvalidOperationException("mirror must not be requested while official succeeds");

        ModrinthProjectDetails? project = await ModrinthResourceDetails.GetProjectAsync("demo");

        Assert.Equal("Official Priority", project!.Title);
        Assert.False(ModrinthResourceDetails.UsedMirror);
        Assert.Equal([OfficialRoot + "/project/demo"], _handler.Requests);
    }

    [Fact]
    public async Task Explicit_endpoint_configuration_clears_a_previous_disable_policy()
    {
        ModrinthApiClient.SetMirrorPolicy(false, preferMirror: true);
        Assert.False(ModrinthApiClient.MirrorAllowed);
        // SetEndpoints 是测试夹具及恢复默认端点的公共入口，必须重新允许默认镜像并清除旧偏好。
        ModrinthApiClient.SetEndpoints(OfficialRoot, MirrorRoot);
        Assert.True(ModrinthApiClient.MirrorAllowed);

        _handler.Responder = request => IsOfficial(request)
            ? throw new HttpRequestException("official down")
            : ResourceApiTestSupport.RawJson(ProjectJson("Mirror After Reset"));
        Assert.Equal("Mirror After Reset", (await ModrinthResourceDetails.GetProjectAsync("demo"))!.Title);
        Assert.Equal([OfficialRoot + "/project/demo", MirrorRoot + "/project/demo"], _handler.Requests);
    }
}
