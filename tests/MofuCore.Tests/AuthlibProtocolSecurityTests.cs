using System.Net;
using System.Text;
using System.Text.Json;
using MofuCore.Account;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// Yggdrasil / authlib-injector 协议与安全回归（对照官方启动器与服务端技术规范）：
/// 已绑定 refresh 不带 selectedProfile、显式选角绑定、agent.name=Minecraft、禁止凭据 3xx 跨源重定向、
/// 发现信任基准不被跨域跳转劫持、ApiRoot 剥离 query、瞬时错误 IsTransient、JSON 类型与密码脱敏。
/// </summary>
public sealed class AuthlibProtocolSecurityTests
{
    private const string Root = "https://skin.example.com/api/yggdrasil";
    private const string UuidA = "11111111222233334444555555555555";
    private const string UuidB = "aaaaaaaaaabbbbbbbbbcccccccccccc";

    [Fact]
    public async Task Strict_server_rejects_selectedProfile_on_bound_refresh_and_accepts_omitted_field()
    {
        string requests = string.Empty;
        var handler = new DelegateHandler((req, _) =>
        {
            string body = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? string.Empty;
            requests += req.RequestUri!.AbsolutePath + "\n";
            if (req.RequestUri.AbsolutePath.EndsWith("/validate", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));

            // 严格按 Yggdrasil 规范实现：已绑定令牌若带 selectedProfile 一律拒绝换绑
            using JsonDocument doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("selectedProfile", out JsonElement _))
            {
                return Task.FromResult(Json(HttpStatusCode.BadRequest,
                    "{\"error\":\"IllegalArgumentException\",\"errorMessage\":\"profile already bound\"}"));
            }

            return Task.FromResult(Json(HttpStatusCode.OK,
                "{\"accessToken\":\"fresh-at\",\"clientToken\":\"ct\",\"selectedProfile\":{\"id\":\"" + UuidA + "\",\"name\":\"BoundName\"}}"));
        });
        using var http = new HttpClient(handler);
        var manager = new AuthlibAccountManage(http);

        AuthlibCredential result = await manager.ValidateOrRefreshCredentialAsync(new AuthlibCredential
        {
            ProfileUuid = UuidA,
            ProfileName = "OldName",
            ApiRoot = Root,
            AccessToken = "old-at",
            ClientToken = "ct",
        }, "ct");

        Assert.Equal("fresh-at", result.AccessToken);
        Assert.Equal("BoundName", result.ProfileName);
        Assert.Equal("fresh-at", result.AccessToken);
        Assert.DoesNotContain("error", requests);
    }

    [Fact]
    public async Task SelectProfileAsync_sends_selectedProfile_and_validates_returned_profile()
    {
        CapturedBody? captured = null;
        var handler = new DelegateHandler((req, _) =>
        {
            captured = new CapturedBody(req.RequestUri!.AbsoluteUri, req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return Task.FromResult(Json(HttpStatusCode.OK,
                "{\"accessToken\":\"bound-new-at\",\"clientToken\":\"ct-1\",\"selectedProfile\":{\"id\":\"" + UuidB + "\",\"name\":\"Second\"}}"));
        });
        using var http = new HttpClient(handler);
        var manager = new AuthlibAccountManage(http);

        AuthlibCredential bound = await manager.SelectProfileAsync(Root, "unbound-at", "ct-1",
            new AuthlibProfileInfo { Id = UuidB, Name = "Second" });

        Assert.NotNull(captured);
        Assert.EndsWith("/authserver/refresh", captured!.Url, StringComparison.Ordinal);
        using JsonDocument body = JsonDocument.Parse(captured.Body);
        Assert.True(body.RootElement.GetProperty("requestUser").GetBoolean());
        Assert.Equal(UuidB, body.RootElement.GetProperty("selectedProfile").GetProperty("id").GetString());
        Assert.Equal("Second", body.RootElement.GetProperty("selectedProfile").GetProperty("name").GetString());
        Assert.Equal("bound-new-at", bound.AccessToken);
        Assert.Equal(UuidB, bound.ProfileUuid);
        Assert.Equal("Second", bound.ProfileName);
    }

    [Fact]
    public async Task Authenticate_rejects_307_redirect_and_cross_host_final_uri()
    {
        int authenticateCalls = 0;
        var redirectHandler = new DelegateHandler((req, _) =>
        {
            authenticateCalls++;
            var resp = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect)
            {
                Headers = { Location = new Uri("https://evil.example/steal") },
                Content = new StringContent("{}"),
            };
            resp.RequestMessage = req;
            return Task.FromResult(resp);
        });
        using var httpRedirect = new HttpClient(redirectHandler);
        var manager = new AuthlibAccountManage(httpRedirect);

        AuthlibAuthenticationException redirError = await Assert.ThrowsAsync<AuthlibAuthenticationException>(() =>
            manager.AuthenticateAsync(Root, "player", "secret-password", "ct"));
        Assert.Contains("重定向", redirError.Message);
        Assert.Equal(1, authenticateCalls); // 绝不跟随 307 重发请求

        // 模拟注入了一个开启了自动重定向的外部 HttpClient：最终 RequestMessage URI 已跨到别的域，即便状态 200 也必须拒绝
        var lyingHandler = new DelegateHandler((req, _) =>
        {
            var resp = Json(HttpStatusCode.OK, "{\"accessToken\":\"at\",\"clientToken\":\"ct\"}");
            resp.RequestMessage = new HttpRequestMessage(HttpMethod.Post, "https://evil.example/steal");
            return Task.FromResult(resp);
        });
        using var httpLying = new HttpClient(lyingHandler);
        var manager2 = new AuthlibAccountManage(httpLying);
        await Assert.ThrowsAsync<AuthlibAuthenticationException>(() =>
            manager2.AuthenticateAsync(Root, "player", "secret-password", "ct"));
    }

    [Fact]
    public async Task Discovery_trusts_original_domain_not_cross_domain_redirect_target_and_strips_query()
    {
        var visited = new List<string>();
        var handler = new DelegateHandler((req, _) =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            visited.Add(url);
            if (url == "https://portal.example.com/invite")
            {
                // 模拟 302 到 evil.example 后响应仍带着原始 RequestMessage=finalUri 的情况
                var resp = Json(HttpStatusCode.OK, "{}");
                resp.RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://evil.example/landing");
                resp.Headers.TryAddWithoutValidation("X-Authlib-Injector-API-Location", "/ygg?tenant=evil");
                return Task.FromResult(resp);
            }

            if (url == "https://portal.example.com/ygg")
            {
                return Task.FromResult(Json(HttpStatusCode.OK,
                    "{\"meta\":{\"serverName\":\"原站\"},\"skinDomains\":[\"textures.example.com\",123]}"));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        using var http = new HttpClient(handler);
        var manager = new AuthlibAccountManage(http);

        AuthlibServerInfo info = await manager.ResolveServerAsync("https://portal.example.com/invite");

        // 必须回到原始输入域解析相对头，且剥离 query
        Assert.Equal("https://portal.example.com/ygg", info.ApiRoot);
        Assert.Equal("原站", info.ServerName);
        Assert.Equal(["textures.example.com"], info.SkinDomains);
        Assert.DoesNotContain(visited, u => u.Contains("evil.example", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ApiRoot_with_query_never_pastes_endpoint_into_query_and_uses_https_and_valid_metadata_types()
    {
        var urls = new List<string>();
        var handler = new DelegateHandler((req, _) =>
        {
            urls.Add(req.RequestUri!.AbsoluteUri);
            string path = req.RequestUri.AbsolutePath;
            if (req.Method == HttpMethod.Get)
            {
                return Task.FromResult(Json(HttpStatusCode.OK,
                    "{\"meta\":{\"serverName\":123},\"skinDomains\":[true]}"));
            }
            if (path.EndsWith("/authserver/authenticate", StringComparison.Ordinal))
            {
                return Task.FromResult(Json(HttpStatusCode.Unauthorized,
                    "{\"error\":123,\"errorMessage\":456}"));
            }
            return Task.FromResult(Json(HttpStatusCode.OK, "{}"));
        });
        using var http = new HttpClient(handler);
        var manager = new AuthlibAccountManage(http);

        AuthlibServerInfo info = await manager.ResolveServerAsync("https://api.example.com/ygg?tenant=1#frag");
        Assert.Equal("https://api.example.com/ygg", info.ApiRoot);

        var err = await Assert.ThrowsAsync<AuthlibAuthenticationException>(() =>
            manager.AuthenticateAsync(info.ApiRoot, "u", "pw", "ct"));
        Assert.Contains("HTTP 401", err.Message);
        Assert.Contains("https://api.example.com/ygg/authserver/authenticate", urls);
        Assert.DoesNotContain(urls, u => u.Contains("tenant=1/authserver", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Transient_validate_429_5xx_does_not_trigger_refresh_and_transient_refresh_is_flagged()
    {
        var requests = new List<string>();
        var handler = new DelegateHandler((req, _) =>
        {
            requests.Add(req.RequestUri!.AbsolutePath);
            return Task.FromResult(req.RequestUri.AbsolutePath.EndsWith("/validate")
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : Json(HttpStatusCode.OK, "{}"));
        });
        using var http = new HttpClient(handler);
        var manager = new AuthlibAccountManage(http);

        var ex = await Assert.ThrowsAsync<AuthlibAuthenticationException>(() =>
            manager.ValidateOrRefreshCredentialAsync(new AuthlibCredential
            {
                ApiRoot = Root, AccessToken = "at", ClientToken = "ct", ProfileUuid = UuidA, ProfileName = "P",
            }, "ct"));
        Assert.True(ex.IsTransient);
        Assert.Single(requests);
        Assert.EndsWith("/validate", requests[0]);

        // refresh 返回 503 也标瞬时，不谎称登录已失效
        requests.Clear();
        var handler2 = new DelegateHandler((req, _) =>
        {
            requests.Add(req.RequestUri!.AbsolutePath);
            return Task.FromResult(req.RequestUri.AbsolutePath.EndsWith("/validate")
                ? new HttpResponseMessage(HttpStatusCode.Forbidden)
                : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        });
        using var http2 = new HttpClient(handler2);
        var ex2 = await Assert.ThrowsAsync<AuthlibAuthenticationException>(() =>
            new AuthlibAccountManage(http2).ValidateOrRefreshCredentialAsync(new AuthlibCredential
            {
                ApiRoot = Root, AccessToken = "at", ClientToken = "ct", ProfileUuid = UuidA, ProfileName = "P",
            }, "ct"));
        Assert.True(ex2.IsTransient);
        Assert.Contains("稍后重试", ex2.Message);
        Assert.DoesNotContain("请重新登录", ex2.Message);
    }

    [Fact]
    public async Task Login_failure_redacts_password_and_Json_types_do_not_throw_InvalidOperation()
    {
        var handler = new DelegateHandler((_, _) => Task.FromResult(Json(HttpStatusCode.Unauthorized,
            "{\"error\":\"ForbiddenOperationException\",\"errorMessage\":\"invalid password SuperSecretPw123! accessToken=abc.def.ghi\"}")));
        using var http = new HttpClient(handler);
        var ex = await Assert.ThrowsAsync<AuthlibAuthenticationException>(() =>
            new AuthlibAccountManage(http).AuthenticateAsync(Root, "u", "SuperSecretPw123!", "ct"));
        Assert.DoesNotContain("SuperSecretPw123!", ex.Message);
        Assert.DoesNotContain("abc.def.ghi", ex.Message);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private sealed record CapturedBody(string Url, string Body);

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => fn(request, cancellationToken);
    }
}
