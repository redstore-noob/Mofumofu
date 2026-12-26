using System.Net;
using System.Net.Http;
using System.Text;
using MofuCore.Account;
using MofuCore.OnlineGame;
using Xunit;

namespace MofuCore.Tests;

/// <summary>第二轮深度审查：服务器地址解析、令牌刷新轮换、皮肤站 API 根重定向信任边界。</summary>
public sealed class Round2OnlineDeepTests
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
    [InlineData("::1", "::1")]
    [InlineData("2001:db8::1", "2001:db8::1")]
    [InlineData("[::1]", "::1")]
    [InlineData("[2001:db8::1]", "2001:db8::1")]
    public void Unbracketed_or_portless_ipv6_addresses_keep_the_host_intact(string address, string expectedHost)
    {
        var (host, port) = ServerListPing.ParseAddress(address);
        Assert.Equal(expectedHost, host);
        Assert.Equal(25565, port);
    }

    [Theory]
    [InlineData("[::1]:25566", "::1", 25566)]
    [InlineData("example.com:25566", "example.com", 25566)]
    [InlineData("play.example.com", "play.example.com", 25565)]
    public void Bracketed_ipv6_with_port_and_regular_hosts_parse(string address, string expectedHost, int expectedPort)
    {
        var (host, port) = ServerListPing.ParseAddress(address);
        Assert.Equal(expectedHost, host);
        Assert.Equal(expectedPort, port);
    }

    [Fact]
    public async Task Refresh_keeps_rotated_refresh_token_when_profile_exchange_times_out()
    {
        string dir = Path.Combine(Path.GetTempPath(), "mofu-account-round2-" + Guid.NewGuid().ToString("N"));
        using var http = new HttpClient(new StubHandler(request =>
        {
            string url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            if (url.EndsWith("/oauth2/v2.0/token", StringComparison.Ordinal))
            {
                return Json("{\"access_token\":\"ms-access-token\",\"refresh_token\":\"rotated-refresh-token\",\"expires_in\":3600}");
            }

            if (url.Contains("user.auth.xboxlive.com", StringComparison.Ordinal))
            {
                throw new TaskCanceledException("simulated HttpClient timeout");
            }

            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        }));

        try
        {
            var handle = new MinecraftTokenHandle(
                clientId: "test-client",
                httpClient: http,
                crypto: new MinecraftTokenCrypto(dir),
                storageDirectory: dir);
            var account = new MicrosoftAccount
            {
                Username = "Player",
                Uuid = "0123456789abcdef0123456789abcdef",
                RefreshToken = "old-refresh-token",
                AccessToken = "old-access-token",
                ClientId = "test-client",
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(-1),
            };

            RotatedCredentialsException error = await Assert.ThrowsAsync<RotatedCredentialsException>(
                () => handle.RefreshAsync(account));

            Assert.Equal("rotated-refresh-token", error.RefreshedAccount.RefreshToken);
            Assert.Equal("old-refresh-token", account.RefreshToken);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task Authlib_timeout_during_server_discovery_is_reported_as_authentication_error()
    {
        using var http = new HttpClient(new StubHandler(_ => throw new TaskCanceledException("timed out")));
        var manager = new AuthlibAccountManage(http);
        await Assert.ThrowsAsync<AuthlibAuthenticationException>(() => manager.ResolveServerAsync("skin.example.com"));
    }

    [Fact]
    public async Task Authlib_api_location_cannot_cross_into_unrelated_site_sharing_a_public_suffix()
    {
        var handler = new StubHandler(request =>
        {
            string url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            if (url == "https://skin.example.co.uk/")
            {
                HttpResponseMessage response = Json("{\"meta\":{\"serverName\":\"Safe\"},\"skinDomains\":[]}");
                response.Headers.TryAddWithoutValidation("X-Authlib-Injector-API-Location", "https://evil.co.uk/api");
                return response;
            }

            if (url == "https://skin.example.co.uk/api")
            {
                return Json("{\"meta\":{\"serverName\":\"Safe\"},\"skinDomains\":[]}");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        var manager = new AuthlibAccountManage(http);

        AuthlibServerInfo info = await manager.ResolveServerAsync("skin.example.co.uk");

        Assert.DoesNotContain(handler.Requests, url => url.Contains("evil.co.uk", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("https://skin.example.co.uk/api", info.ApiRoot);
    }

    [Fact]
    public async Task Authlib_api_location_on_sibling_subdomain_of_same_site_is_allowed()
    {
        var handler = new StubHandler(request =>
        {
            string url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            if (url == "https://skin.example.co.uk/")
            {
                HttpResponseMessage response = Json("{}");
                response.Headers.TryAddWithoutValidation("X-Authlib-Injector-API-Location", "https://api.example.co.uk/v1");
                return response;
            }

            if (url == "https://api.example.co.uk/v1")
            {
                return Json("{\"meta\":{\"serverName\":\"Sibling\"},\"skinDomains\":[]}");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        var manager = new AuthlibAccountManage(http);

        AuthlibServerInfo info = await manager.ResolveServerAsync("skin.example.co.uk");

        Assert.Equal("https://api.example.co.uk/v1", info.ApiRoot);
        Assert.Equal("Sibling", info.ServerName);
    }
}
