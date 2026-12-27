using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using MofuCore.Account;
using Xunit;

namespace MofuCore.Tests;

/// <summary>皮肤站角色贴图读取与上传：公开档案解析、skinDomains 白名单、流式限长、Bearer multipart 与超时语义。</summary>
public sealed class AuthlibSkinTests
{
    private const string Root = "https://skin.example.com/api";
    private const string UuidDashed = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
    private const string UuidCompact = "aaaaaaaabbbbccccddddeeeeeeeeeeee";
    private const string SkinUrl = "https://textures.cdn.example.com/skin/alex.png";
    private const string CapeUrl = "https://cape.cdn.example.com/cape/star.png";

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Url, string? Authorization, byte[] Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            byte[] body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            Requests.Add((request.Method, request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(), body));
            return await responder(request, cancellationToken);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Bytes(HttpStatusCode status, byte[] bytes, string mediaType = "image/png") =>
        new(status) { Content = new ByteArrayContent(bytes) { Headers = { ContentType = new MediaTypeHeaderValue(mediaType) } } };

    private static AuthlibCredential Credential(string? metadata = null, string? root = null, string? uuid = null, string? token = "access-secret-token") => new()
    {
        Username = "alex@example.com",
        ProfileName = "Alex",
        ProfileUuid = uuid ?? UuidDashed,
        AccessToken = token!,
        ClientToken = "client-secret",
        ApiRoot = root ?? Root,
        YggdrasilMetadata = metadata ?? JsonSerializer.Serialize(new { serverName = "Example Skin", skinDomains = new[] { ".cdn.example.com" } }),
    };

    private static string EncodedProfile(string textures, bool wrapProperties = true)
    {
        string value = Convert.ToBase64String(Encoding.UTF8.GetBytes(textures));
        return wrapProperties
            ? JsonSerializer.Serialize(new { id = UuidCompact, name = "Alex", properties = new[] { new { name = "textures", value } } })
            : textures;
    }

    private static string Textures(string? skinUrl = SkinUrl, string? capeUrl = null, string? model = null)
    {
        var textures = new Dictionary<string, object>();
        if (skinUrl is not null)
        {
            textures["SKIN"] = model is null ? new { url = skinUrl } : new { url = skinUrl, metadata = new { model } };
        }

        if (capeUrl is not null) textures["CAPE"] = new { url = capeUrl };
        return JsonSerializer.Serialize(new { textures });
    }

    private static HttpResponseMessage Png(HttpStatusCode status, int length)
    {
        byte[] bytes = new byte[length];
        bytes[0] = 0x89;
        return Bytes(status, bytes);
    }

    [Theory]
    [InlineData("slim", true)]
    [InlineData("classic", false)]
    [InlineData(null, false)]
    public async Task FetchTextures_decodes_profile_properties_and_downloads_allowed_skin_and_cape(string? model, bool expectedSlim)
    {
        var handler = new StubHandler((request, _) =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            if (url == Root + "/sessionserver/session/minecraft/profile/" + UuidCompact)
            {
                string textures = Textures(capeUrl: CapeUrl, model: model);
                return Task.FromResult(Json(HttpStatusCode.OK, EncodedProfile(textures)));
            }

            if (url == SkinUrl) return Task.FromResult(Bytes(HttpStatusCode.OK, [1, 2, 3]));
            if (url == CapeUrl) return Task.FromResult(Bytes(HttpStatusCode.OK, [4, 5]));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        using var http = new HttpClient(handler);
        var manager = new AuthlibAccountManage(http);

        AuthlibTextures? result = await manager.FetchTexturesAsync(Credential());

        Assert.NotNull(result);
        Assert.Equal(new byte[] { 1, 2, 3 }, result!.Skin);
        Assert.Equal(new byte[] { 4, 5 }, result.Cape);
        Assert.Equal(expectedSlim, result.Slim);
        Assert.Equal([Root + "/sessionserver/session/minecraft/profile/" + UuidCompact, SkinUrl, CapeUrl], handler.Requests.Select(request => request.Url).ToArray());
        Assert.All(handler.Requests, request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Authorization);
        });
    }

    [Fact]
    public async Task FetchTextures_accepts_direct_textures_object_and_missing_cape()
    {
        var handler = new StubHandler((request, _) =>
        {
            if (request.RequestUri!.Host == "skin.example.com")
                return Task.FromResult(Json(HttpStatusCode.OK, EncodedProfile(Textures(), wrapProperties: false)));
            return Task.FromResult(Bytes(HttpStatusCode.OK, [9, 8, 7]));
        });
        using var http = new HttpClient(handler);
        var manager = new AuthlibAccountManage(http);

        AuthlibTextures? result = await manager.FetchTexturesAsync(Credential());

        Assert.NotNull(result);
        Assert.Equal(new byte[] { 9, 8, 7 }, result!.Skin);
        Assert.Null(result.Cape);
        Assert.False(result.Slim);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.NoContent, null)]
    [InlineData(HttpStatusCode.NotFound, null)]
    [InlineData(HttpStatusCode.NoContent, "{}")]
    [InlineData(HttpStatusCode.OK, "{\"id\":\"x\",\"properties\":[]}")]
    public async Task FetchTextures_returns_null_for_missing_profile_or_no_textures_property(HttpStatusCode status, string? body)
    {
        var handler = new StubHandler((_, _) => Task.FromResult(body is null ? new HttpResponseMessage(status) : Json(status, body)));
        using var http = new HttpClient(handler);
        var manager = new AuthlibAccountManage(http);

        Assert.Null(await manager.FetchTexturesAsync(Credential()));
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("not-base64!")]
    [InlineData("eyJ0ZXh0dXJlcyI6W119")]
    public async Task FetchTextures_rejects_malformed_texture_property(string value)
    {
        string profile = JsonSerializer.Serialize(new { properties = new[] { new { name = "textures", value } } });
        var handler = new StubHandler((_, _) => Task.FromResult(Json(HttpStatusCode.OK, profile)));
        using var http = new HttpClient(handler);
        var manager = new AuthlibAccountManage(http);

        await Assert.ThrowsAsync<AuthlibAuthenticationException>(() => manager.FetchTexturesAsync(Credential()));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task FetchTextures_rejects_malformed_profile_json_and_metadata()
    {
        var handler = new StubHandler((_, _) => Task.FromResult(Json(HttpStatusCode.OK, "{broken")));
        using var http = new HttpClient(handler);
        var manager = new AuthlibAccountManage(http);

        AuthlibAuthenticationException error = await Assert.ThrowsAsync<AuthlibAuthenticationException>(() => manager.FetchTexturesAsync(Credential()));
        Assert.Contains("档案响应格式无效", error.Message);
        handler.Requests.Clear();
        await Assert.ThrowsAsync<AuthlibAuthenticationException>(() => manager.FetchTexturesAsync(
            new AuthlibCredential { ProfileUuid = UuidDashed, ApiRoot = Root, YggdrasilMetadata = "{broken" }));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("https://evil.example.com/skin.png", new[] { "textures.cdn.example.com" }, "不在该皮肤站的 skinDomains 白名单")]
    [InlineData("https://evilcdn.example.com/skin.png", new[] { ".cdn.example.com" }, "不在该皮肤站的 skinDomains 白名单")]
    [InlineData("https://cdn.example.com.evil.test/skin.png", new[] { ".cdn.example.com" }, "不在该皮肤站的 skinDomains 白名单")]
    [InlineData("https://sub.textures.example.com/skin.png", new[] { "textures.example.com" }, "不在该皮肤站的 skinDomains 白名单")]
    [InlineData("https://textures.cdn.example.com/skin.png", new string[0], "不在该皮肤站的 skinDomains 白名单")]
    [InlineData("http://textures.cdn.example.com/skin.png", new[] { ".cdn.example.com" }, "仅允许经过白名单验证的 HTTPS")]
    [InlineData("https://name:pass@textures.cdn.example.com/skin.png", new[] { ".cdn.example.com" }, "仅允许经过白名单验证的 HTTPS")]
    [InlineData("/relative/skin.png", new[] { ".cdn.example.com" }, "仅允许经过白名单验证的 HTTPS")]
    public async Task FetchTextures_never_downloads_from_untrusted_texture_url(string skinUrl, string[] domains, string expected)
    {
        string metadata = JsonSerializer.Serialize(new { skinDomains = domains });
        var handler = new StubHandler((request, _) =>
        {
            if (request.RequestUri!.Host == "skin.example.com") return Task.FromResult(Json(HttpStatusCode.OK, EncodedProfile(Textures(skinUrl: skinUrl))));
            return Task.FromResult(Bytes(HttpStatusCode.OK, [1]));
        });
        using var http = new HttpClient(handler);
        var manager = new AuthlibAccountManage(http);

        AuthlibAuthenticationException error = await Assert.ThrowsAsync<AuthlibAuthenticationException>(() => manager.FetchTexturesAsync(Credential(metadata)));

        Assert.Contains(expected, error.Message);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task FetchTextures_rejects_redirect_to_a_different_host_even_when_whitelisted()
    {
        var handler = new StubHandler((request, _) =>
        {
            if (request.RequestUri!.Host == "skin.example.com") return Task.FromResult(Json(HttpStatusCode.OK, EncodedProfile(Textures())));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://other.cdn.example.com/moved.png"),
                Content = new ByteArrayContent([1, 2]),
            });
        });
        using var http = new HttpClient(handler);
        var manager = new AuthlibAccountManage(http);

        AuthlibAuthenticationException error = await Assert.ThrowsAsync<AuthlibAuthenticationException>(() => manager.FetchTexturesAsync(Credential()));
        Assert.Contains("不受信任", error.Message);
    }

    [Fact]
    public async Task FetchTextures_enforces_profile_and_texture_size_limits()
    {
        const int profileMaximum = 512 * 1024;
        var handler = new StubHandler((request, _) =>
        {
            if (request.RequestUri!.Host == "skin.example.com")
            {
                var oversized = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[profileMaximum + 1]) };
                return Task.FromResult(oversized);
            }

            return Task.FromResult(Png(HttpStatusCode.OK, 4 * 1024 * 1024 + 1));
        });
        using var http = new HttpClient(handler);
        var manager = new AuthlibAccountManage(http);

        AuthlibAuthenticationException profileError = await Assert.ThrowsAsync<AuthlibAuthenticationException>(() => manager.FetchTexturesAsync(Credential()));
        Assert.Contains("超过体积上限", profileError.Message);
        handler.Requests.Clear();
        var textureOnly = new StubHandler((request, _) => request.RequestUri!.Host == "skin.example.com"
            ? Task.FromResult(Json(HttpStatusCode.OK, EncodedProfile(Textures())))
            : Task.FromResult(Png(HttpStatusCode.OK, 4 * 1024 * 1024 + 1)));
        using var textureHttp = new HttpClient(textureOnly);
        var textureManager = new AuthlibAccountManage(textureHttp);

        AuthlibAuthenticationException textureError = await Assert.ThrowsAsync<AuthlibAuthenticationException>(() => textureManager.FetchTexturesAsync(Credential()));
        Assert.Contains("超过 4 MiB 上限", textureError.Message);
    }

    [Fact]
    public async Task FetchTextures_maps_http_failure_without_exposing_access_token()
    {
        var handler = new StubHandler((request, _) => request.RequestUri!.Host == "skin.example.com"
            ? Task.FromResult(Json(HttpStatusCode.Forbidden, "{}"))
            : Task.FromResult(Bytes(HttpStatusCode.OK, [1])));
        using var http = new HttpClient(handler);
        var manager = new AuthlibAccountManage(http);

        AuthlibAuthenticationException error = await Assert.ThrowsAsync<AuthlibAuthenticationException>(() => manager.FetchTexturesAsync(Credential()));
        Assert.Contains("HTTP 403", error.Message);
        Assert.DoesNotContain("access-secret-token", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, "slim")]
    [InlineData(false, "")]
    public async Task UploadSkin_puts_bearer_authenticated_multipart_with_model_and_png_file(bool slim, string expectedModel)
    {
        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent)));
        using var http = new HttpClient(handler);
        var manager = new AuthlibAccountManage(http);
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 42];

        await manager.UploadSkinAsync(Credential(), png, slim);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Put, request.Method);
        Assert.Equal(Root + "/api/user/profile/" + UuidCompact + "/skin", request.Url);
        Assert.Equal("Bearer access-secret-token", request.Authorization);
        string body = Encoding.UTF8.GetString(request.Body);
        Assert.Contains("name=model", body);
        Assert.Contains(expectedModel.Length == 0 ? "\r\n\r\n\r\n" : "\r\n\r\n" + expectedModel + "\r\n", body);
        Assert.Contains("name=file", body);
        Assert.Contains("filename=skin.png", body);
        Assert.Contains("Content-Type: image/png", body);
        Assert.Contains("\x89PNG\r\n\x1a\n*", Encoding.Latin1.GetString(request.Body));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "{\"errorMessage\":\"Invalid credentials\"}", "HTTP 401", "重新登录", "Invalid credentials")]
    [InlineData(HttpStatusCode.Forbidden, "{\"error\":\"Forbidden detail\",\"message\":\"fallback\"}", "HTTP 403", "重新登录", "Forbidden detail")]
    [InlineData(HttpStatusCode.BadRequest, "{\"error\":\"illegal texture\"}", "HTTP 400", "illegal texture", "illegal texture")]
    [InlineData(HttpStatusCode.InternalServerError, "not-json", "HTTP 500", "上传皮肤到皮肤站失败", "HTTP 500")]
    public async Task UploadSkin_reports_status_and_safe_url_error_detail(HttpStatusCode status, string body, string expectedStatus, string expectedText, string expectedDetail)
    {
        var handler = new StubHandler((_, _) => Task.FromResult(Json(status, body)));
        using var http = new HttpClient(handler);
        var manager = new AuthlibAccountManage(http);

        AuthlibAuthenticationException error = await Assert.ThrowsAsync<AuthlibAuthenticationException>(() => manager.UploadSkinAsync(Credential(), [1, 2, 3], false));

        Assert.Contains(expectedStatus, error.Message);
        Assert.Contains(expectedText, error.Message);
        Assert.Contains(expectedDetail, error.Message);
        Assert.DoesNotContain("access-secret-token", error.Message, StringComparison.Ordinal);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task UploadSkin_handles_oversized_error_body_without_losing_status()
    {
        var handler = new StubHandler((_, _) => Task.FromResult(Json(HttpStatusCode.BadGateway, new string('x', 40 * 1024))));
        using var http = new HttpClient(handler);
        var manager = new AuthlibAccountManage(http);

        AuthlibAuthenticationException error = await Assert.ThrowsAsync<AuthlibAuthenticationException>(() => manager.UploadSkinAsync(Credential(), [1], false));
        Assert.Contains("HTTP 502", error.Message);
    }

    [Fact]
    public async Task UploadSkin_maps_network_and_timeout_failures()
    {
        var network = new StubHandler((_, _) => throw new HttpRequestException("connection refused"));
        using var networkHttp = new HttpClient(network);
        var networkManager = new AuthlibAccountManage(networkHttp);
        AuthlibAuthenticationException networkError = await Assert.ThrowsAsync<AuthlibAuthenticationException>(() => networkManager.UploadSkinAsync(Credential(), [1], false));
        Assert.Contains("无法连接皮肤站", networkError.Message);
        Assert.Contains("skin.example.com", networkError.Message);
        Assert.IsType<HttpRequestException>(networkError.InnerException);

        var timeout = new StubHandler((_, _) => throw new TaskCanceledException("simulated timeout"));
        using var timeoutHttp = new HttpClient(timeout);
        var timeoutManager = new AuthlibAccountManage(timeoutHttp);
        AuthlibAuthenticationException timeoutError = await Assert.ThrowsAsync<AuthlibAuthenticationException>(() => timeoutManager.UploadSkinAsync(Credential(), [1], false));
        Assert.Contains("上传皮肤超时", timeoutError.Message);
    }

    [Fact]
    public async Task UploadSkin_validates_inputs_before_network()
    {
        var handler = new StubHandler((_, _) => throw new InvalidOperationException("输入无效时不应访问网络"));
        using var http = new HttpClient(handler);
        var manager = new AuthlibAccountManage(http);

        await Assert.ThrowsAsync<AuthlibAuthenticationException>(() => manager.UploadSkinAsync(Credential(), [], false));
        await Assert.ThrowsAsync<AuthlibAuthenticationException>(() => manager.UploadSkinAsync(Credential(token: "  "), [1], false));
        await Assert.ThrowsAsync<AuthlibAuthenticationException>(() => manager.UploadSkinAsync(Credential(root: "http://skin.example.com/api"), [1], false));
        await Assert.ThrowsAsync<AuthlibAuthenticationException>(() => manager.UploadSkinAsync(Credential(uuid: "not-a-uuid"), [1], false));
        await Assert.ThrowsAsync<AuthlibAuthenticationException>(() => manager.FetchTexturesAsync(Credential(root: "http://skin.example.com/api")));
        Assert.Empty(handler.Requests);
    }
}
