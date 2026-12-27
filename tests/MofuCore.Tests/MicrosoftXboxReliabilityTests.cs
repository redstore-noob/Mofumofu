using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using MofuCore.Account;
using Xunit;

namespace MofuCore.Tests;

/// <summary>Xbox Live → XSTS → Minecraft 登录交换的瞬时故障重试与用户哈希一致性（纯离线）。</summary>
public sealed class MicrosoftXboxReliabilityTests : IDisposable
{
    private const string XboxUrl = "https://user.auth.xboxlive.com/user/authenticate";
    private const string XstsUrl = "https://xsts.auth.xboxlive.com/xsts/authorize";
    private const string MinecraftLoginUrl = "https://api.minecraftservices.com/authentication/login_with_xbox";
    private const string EntitlementsUrl = "https://api.minecraftservices.com/entitlements/mcstore";
    private const string ProfileUrl = "https://api.minecraftservices.com/minecraft/profile";
    private readonly string _dir = Path.Combine(AppContext.BaseDirectory, "test-data", "xbox-retry-" + Guid.NewGuid().ToString("N"));

    public MicrosoftXboxReliabilityTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task Transient_service_unavailable_rate_limit_and_network_failure_are_retried_during_exchange()
    {
        Dictionary<string, int> calls = new();
        StubHandler handler = new((request, attempt) => request.RequestUri!.ToString() switch
        {
            XboxUrl when attempt == 1 => Status(HttpStatusCode.ServiceUnavailable),
            XboxUrl => Json(new { Token = "xbl-token", DisplayClaims = new { xui = new[] { new { uhs = "user-hash-1" } } } }),
            XstsUrl when attempt == 1 => Status(HttpStatusCode.TooManyRequests),
            XstsUrl => Json(new { Token = "xsts-token", DisplayClaims = new { xui = new[] { new { xid = "xuid-123", uhs = "USER-HASH-1" } } } }),
            MinecraftLoginUrl when attempt == 1 => throw new HttpRequestException("connection reset"),
            MinecraftLoginUrl => Json(new { access_token = "mc-token", expires_in = 86400 }),
            EntitlementsUrl => Json(new { items = new[] { new { name = "game_minecraft" } } }),
            ProfileUrl => Json(new { id = "069a79f444e9c726a5befca90e38aaf5", name = "TestPlayer" }),
            _ => throw new InvalidOperationException("unexpected " + request.RequestUri),
        }, calls);
        using HttpClient http = new(handler);
        MinecraftTokenHandle handle = new(httpClient: http, storageDirectory: _dir);

        MicrosoftAccount account = await handle.ExchangeForMinecraftAccountAsync("ms-access", "refresh", cancellationToken: CancellationToken.None);

        Assert.Equal("TestPlayer", account.Username);
        Assert.Equal("mc-token", account.AccessToken);
        Assert.Equal("xuid-123", account.XboxUserId);
        Assert.Equal(2, calls[XboxUrl]);
        Assert.Equal(2, calls[XstsUrl]);
        Assert.Equal(2, calls[MinecraftLoginUrl]);
        Assert.Equal(1, calls[EntitlementsUrl]);
        Assert.Equal(1, calls[ProfileUrl]);
    }

    [Fact]
    public async Task Persistent_transient_failure_reports_real_status_after_three_attempts_without_touching_later_stages()
    {
        Dictionary<string, int> calls = new();
        using HttpClient http = new(new StubHandler((request, attempt) => request.RequestUri!.ToString() switch
        {
            XboxUrl => Status(HttpStatusCode.ServiceUnavailable),
            _ => throw new InvalidOperationException("later stage must not run"),
        }, calls));
        MinecraftTokenHandle handle = new(httpClient: http, storageDirectory: _dir);

        MicrosoftAuthenticationException error = await Assert.ThrowsAsync<MicrosoftAuthenticationException>(
            () => handle.ExchangeForMinecraftAccountAsync("ms-access", "refresh"));

        Assert.Contains("Xbox Live 认证失败（HTTP 503）", error.Message);
        Assert.Equal(3, calls[XboxUrl]);
        Assert.Single(calls);
    }

    [Fact]
    public async Task Permanent_bad_request_is_not_retried()
    {
        Dictionary<string, int> calls = new();
        using HttpClient http = new(new StubHandler((request, attempt) => request.RequestUri!.ToString() switch
        {
            XboxUrl => Status(HttpStatusCode.BadRequest),
            _ => throw new InvalidOperationException("later stage must not run"),
        }, calls));
        MinecraftTokenHandle handle = new(httpClient: http, storageDirectory: _dir);

        MicrosoftAuthenticationException error = await Assert.ThrowsAsync<MicrosoftAuthenticationException>(
            () => handle.ExchangeForMinecraftAccountAsync("ms-access", "refresh"));

        Assert.Contains("HTTP 400", error.Message);
        Assert.Equal(1, calls[XboxUrl]);
    }

    [Fact]
    public async Task Xsts_user_hash_mismatch_aborts_before_minecraft_login()
    {
        Dictionary<string, int> calls = new();
        using HttpClient http = new(new StubHandler((request, attempt) => request.RequestUri!.ToString() switch
        {
            XboxUrl => Json(new { Token = "xbl-token", DisplayClaims = new { xui = new[] { new { uhs = "user-hash-1" } } } }),
            XstsUrl => Json(new { Token = "xsts-token", DisplayClaims = new { xui = new[] { new { xid = "xuid-other", uhs = "user-hash-2" } } } }),
            _ => throw new InvalidOperationException("Minecraft login must not run with mismatched user hash"),
        }, calls));
        MinecraftTokenHandle handle = new(httpClient: http, storageDirectory: _dir);

        MicrosoftAuthenticationException error = await Assert.ThrowsAsync<MicrosoftAuthenticationException>(
            () => handle.ExchangeForMinecraftAccountAsync("ms-access", "refresh"));

        Assert.Contains("用户标识不一致", error.Message);
        Assert.Equal(1, calls[XboxUrl]);
        Assert.Equal(1, calls[XstsUrl]);
        Assert.False(calls.ContainsKey(MinecraftLoginUrl));
    }

    private static HttpResponseMessage Json(object payload, HttpStatusCode status = HttpStatusCode.OK) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage Status(HttpStatusCode status) => Json(new { error = "transient" }, status);

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, int, HttpResponseMessage> _responder;
        private readonly Dictionary<string, int> _calls;

        public StubHandler(Func<HttpRequestMessage, int, HttpResponseMessage> responder, Dictionary<string, int> calls)
        {
            _responder = responder;
            _calls = calls;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string url = request.RequestUri!.ToString();
            _calls.TryGetValue(url, out int previous);
            _calls[url] = ++previous;
            return Task.FromResult(_responder(request, previous));
        }
    }
}