using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using MofuCore.Account;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 并发刷新单飞回归：启动 + 保活 + 皮肤上传同时触发时，微软与皮肤站都不能同时拿同一旧令牌发两次刷新
/// （第二次 refresh 在严格服务端上会因旧 token 已吊销而假 invalid_grant / invalid token）。
/// </summary>
public sealed class RefreshSingleFlightTests : IDisposable
{
    private readonly string _dir = Path.Combine(AppContext.BaseDirectory, "test-data", "sf-" + Guid.NewGuid().ToString("N"));

    public RefreshSingleFlightTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public async Task Microsoft_two_concurrent_RefreshAsync_share_single_token_exchange()
    {
        int tokenCalls = 0;
        var tokenStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseToken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var http = new HttpClient(new AsyncHandler(async req =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("login.microsoftonline.com", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref tokenCalls);
                tokenStarted.TrySetResult();
                await releaseToken.Task.WaitAsync(TimeSpan.FromSeconds(10));
                return Json(new { access_token = "ms-shared", refresh_token = "rt-shared-new", expires_in = 3600 });
            }
            if (url.Contains("user.auth.xboxlive.com", StringComparison.Ordinal))
                return Json(new { Token = "xbl", DisplayClaims = new { xui = new[] { new { uhs = "u1" } } } });
            if (url.Contains("xsts.auth.xboxlive.com", StringComparison.Ordinal))
                return Json(new { Token = "xsts", DisplayClaims = new { xui = new[] { new { uhs = "u1", xid = "x1" } } } });
            if (url.Contains("login_with_xbox", StringComparison.Ordinal))
                return Json(new { access_token = "mc-shared-token", expires_in = 3600 });
            if (url.Contains("entitlements/mcstore", StringComparison.Ordinal))
                return Json(new { items = Array.Empty<object>() });
            return Json(new { id = "abcdef0123456789abcdef0123456789", name = "Steve" });
        }));

        var handle1 = new MinecraftTokenHandle("client", http, new MinecraftTokenCrypto(_dir), _dir);
        var handle2 = new MinecraftTokenHandle("client", http, new MinecraftTokenCrypto(_dir), _dir);
        MicrosoftAccount stale = new()
        {
            Username = "Steve", Uuid = "abcdef0123456789abcdef0123456789",
            AccessToken = "old-at", RefreshToken = "rt-shared-old", ExpiresAt = DateTimeOffset.UtcNow.AddHours(-1),
        };

        Task<MicrosoftAccount> first = Task.Run(() => handle1.RefreshAsync(stale));
        await tokenStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task<MicrosoftAccount> second = Task.Run(() => handle2.RefreshAsync(stale));

        await Task.Delay(200);
        Assert.Equal(1, Volatile.Read(ref tokenCalls));

        releaseToken.TrySetResult();
        MicrosoftAccount[] both = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(1, Volatile.Read(ref tokenCalls));
        Assert.All(both, a => Assert.Equal("rt-shared-new", a.RefreshToken));
        Assert.All(both, a => Assert.Equal("mc-shared-token", a.AccessToken));
    }

    [Fact]
    public async Task Authlib_concurrent_validate_refresh_coalesces_into_single_refresh_post()
    {
        int validateCalls = 0;
        int refreshCalls = 0;
        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string uuid = "11111111222233334444555555555555";

        using var http = new HttpClient(new AsyncHandler(async req =>
        {
            string path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/authserver/validate", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref validateCalls);
                await Task.Delay(80);
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }

            if (path.EndsWith("/authserver/refresh", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref refreshCalls);
                refreshStarted.TrySetResult();
                await releaseRefresh.Task.WaitAsync(TimeSpan.FromSeconds(10));
                string payload = $"{{\"accessToken\":\"auth-shared-new\",\"clientToken\":\"ct\",\"selectedProfile\":{{\"id\":\"{uuid}\",\"name\":\"P\"}}}}";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var mgr1 = new AuthlibAccountManage(http);
        var mgr2 = new AuthlibAccountManage(http);
        AuthlibCredential credential = new()
        {
            ApiRoot = "https://skin.example.com/api", AccessToken = "auth-old", ClientToken = "ct",
            ProfileUuid = uuid, ProfileName = "P",
        };

        Task<AuthlibCredential> t1 = Task.Run(() => mgr1.ValidateOrRefreshCredentialAsync(credential, "ct"));
        await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task<AuthlibCredential> t2 = Task.Run(() => mgr2.ValidateOrRefreshCredentialAsync(credential, "ct"));

        await Task.Delay(250);
        Assert.Equal(1, Volatile.Read(ref refreshCalls));

        releaseRefresh.TrySetResult();
        AuthlibCredential[] both = await Task.WhenAll(t1, t2).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, Volatile.Read(ref refreshCalls));
        Assert.Equal(1, Volatile.Read(ref validateCalls));
        Assert.All(both, c => Assert.Equal("auth-shared-new", c.AccessToken));
    }

    private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json"),
    };

    private sealed class AsyncHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => fn(request);
    }
}
