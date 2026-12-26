using System.Net;
using System.Net.Http;
using System.Text;
using MofuCore.Account;
using MofuCore.OnlineGame;
using Xunit;

namespace MofuCore.Tests;

/// <summary>第三轮审查：外置登录超时包装、皮肤站跨源信任的私有公共后缀、服务器端口归一。</summary>
public sealed class Round3OnlineTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri?.AbsoluteUri ?? string.Empty);
            try
            {
                return Task.FromResult(responder(request));
            }
            catch (Exception exception)
            {
                return Task.FromException<HttpResponseMessage>(exception);
            }
        }
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    [Theory]
    [InlineData("example.com:99999")]
    [InlineData("example.com:65536")]
    [InlineData("example.com:0")]
    [InlineData("example.com:-1")]
    [InlineData("[::1]:70000")]
    [InlineData("[::1]:0")]
    public void Out_of_range_ports_are_normalized_to_the_default_port(string address)
    {
        var (host, port) = ServerListPing.ParseAddress(address);

        Assert.Equal(host == "::1" ? "::1" : "example.com", host);
        Assert.Equal(25565, port);
    }

    [Theory]
    [InlineData("example.com:", "example.com", 25565)]
    [InlineData("[::1]:", "::1", 25565)]
    [InlineData("example.com:25565", "example.com", 25565)]
    [InlineData("example.com:1", "example.com", 1)]
    public void Empty_port_keeps_host_and_valid_ports_are_preserved(string address, string expectedHost, int expectedPort)
    {
        var (host, port) = ServerListPing.ParseAddress(address);

        Assert.Equal(expectedHost, host);
        Assert.Equal(expectedPort, port);
    }

    [Fact]
    public async Task Authlib_authenticate_timeout_is_reported_as_authentication_error()
    {
        using var http = new HttpClient(new StubHandler(_ => throw new TaskCanceledException("timed out")));
        var manager = new AuthlibAccountManage(http);

        AuthlibAuthenticationException error = await Assert.ThrowsAsync<AuthlibAuthenticationException>(
            () => manager.AuthenticateAsync("https://skin.example.com/api", "user", "pass", "client-token"));
        Assert.Contains("超时", error.Message);
    }

    [Fact]
    public async Task Authlib_authenticate_connection_failure_is_reported_as_authentication_error()
    {
        using var http = new HttpClient(new StubHandler(_ => throw new HttpRequestException("connection refused")));
        var manager = new AuthlibAccountManage(http);

        AuthlibAuthenticationException error = await Assert.ThrowsAsync<AuthlibAuthenticationException>(
            () => manager.AuthenticateAsync("https://skin.example.com/api", "user", "pass", "client-token"));
        Assert.Contains("皮肤站", error.Message);
    }

    [Fact]
    public async Task Authlib_validate_timeout_is_reported_as_authentication_error()
    {
        using var http = new HttpClient(new StubHandler(_ => throw new TaskCanceledException("timed out")));
        var manager = new AuthlibAccountManage(http);
        var credential = new AuthlibCredential
        {
            ApiRoot = "https://skin.example.com/api",
            AccessToken = "access-token",
        };

        AuthlibAuthenticationException error = await Assert.ThrowsAsync<AuthlibAuthenticationException>(
            () => manager.ValidateOrRefreshAsync(credential, "client-token"));
        Assert.Contains("超时", error.Message);
    }

    [Fact]
    public async Task Authlib_refresh_timeout_after_validate_failure_is_reported_as_authentication_error()
    {
        var handler = new StubHandler(request =>
        {
            string url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            if (url.EndsWith("/authserver/validate", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }

            throw new TaskCanceledException("timed out");
        });
        using var http = new HttpClient(handler);
        var manager = new AuthlibAccountManage(http);
        var credential = new AuthlibCredential
        {
            ApiRoot = "https://skin.example.com/api",
            AccessToken = "expired-token",
        };

        AuthlibAuthenticationException error = await Assert.ThrowsAsync<AuthlibAuthenticationException>(
            () => manager.ValidateOrRefreshAsync(credential, "client-token"));
        Assert.Contains("超时", error.Message);
    }

    [Fact]
    public async Task Authlib_caller_cancellation_is_still_propagated()
    {
        using var http = new HttpClient(new StubHandler(_ => throw new TaskCanceledException("canceled")));
        var manager = new AuthlibAccountManage(http);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => manager.AuthenticateAsync("https://skin.example.com/api", "user", "pass", "client-token", cts.Token));
    }

    [Theory]
    [InlineData("skin.example.github.io", "evil.github.io")]
    [InlineData("skin.example.pages.dev", "evil.pages.dev")]
    public async Task Authlib_api_location_cannot_cross_into_unrelated_site_sharing_a_private_suffix(
        string skinHost, string evilHost)
    {
        string skinRoot = "https://" + skinHost + "/";
        string skinApi = "https://" + skinHost + "/api";
        var handler = new StubHandler(request =>
        {
            string url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            if (url == skinRoot)
            {
                HttpResponseMessage response = Json("{\"meta\":{\"serverName\":\"Safe\"},\"skinDomains\":[]}");
                response.Headers.TryAddWithoutValidation("X-Authlib-Injector-API-Location", "https://" + evilHost + "/api");
                return response;
            }

            if (url == skinApi)
            {
                return Json("{\"meta\":{\"serverName\":\"Safe\"},\"skinDomains\":[]}");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        var manager = new AuthlibAccountManage(http);

        AuthlibServerInfo info = await manager.ResolveServerAsync(skinHost);

        Assert.DoesNotContain(handler.Requests, url => url.Contains(evilHost, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(skinApi, info.ApiRoot);
    }

    [Fact]
    public async Task Authlib_api_location_on_sibling_subdomain_of_same_private_suffix_site_is_allowed()
    {
        var handler = new StubHandler(request =>
        {
            string url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            if (url == "https://skin.example.github.io/")
            {
                HttpResponseMessage response = Json("{}");
                response.Headers.TryAddWithoutValidation("X-Authlib-Injector-API-Location", "https://api.example.github.io/v1");
                return response;
            }

            if (url == "https://api.example.github.io/v1")
            {
                return Json("{\"meta\":{\"serverName\":\"Sibling\"},\"skinDomains\":[]}");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        var manager = new AuthlibAccountManage(http);

        AuthlibServerInfo info = await manager.ResolveServerAsync("skin.example.github.io");

        Assert.Equal("https://api.example.github.io/v1", info.ApiRoot);
        Assert.Equal("Sibling", info.ServerName);
    }
}
