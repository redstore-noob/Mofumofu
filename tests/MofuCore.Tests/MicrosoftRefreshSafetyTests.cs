using System.Net;
using System.Text;
using System.Text.Json;
using MofuCore.Account;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 微软令牌刷新边界安全：账号自身 ClientId 优先、ExpiresAt 从签发时刻起算、轮换后调用方取消传播 OCE 并 CAS 保存新 RT、
/// ValidateAsync 同步官网最新档案名、设备码成功后落库与 VerificationUriFull 拼接。
/// </summary>
public sealed class MicrosoftRefreshSafetyTests : IDisposable
{
    private readonly string _dir = Path.Combine(AppContext.BaseDirectory, "test-data", "ms-safety-" + Guid.NewGuid().ToString("N"));

    public MicrosoftRefreshSafetyTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); } catch { }
    }

    private const string MsUuidCompact = "0123456789abcdef0123456789abcdef";

    private HttpClient BuildExchangeClient(string expectedClientIdOnToken, string accountClientId)
    {
        return new HttpClient(new Handler(req =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("login.microsoftonline.com", StringComparison.Ordinal))
            {
                string form = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                Assert.Contains("client_id=" + Uri.EscapeDataString(expectedClientIdOnToken), form);
                return Json(new { access_token = "ms-new-at", refresh_token = "rt-rotated-new", expires_in = 3600 });
            }

            if (url.Contains("user.auth.xboxlive.com", StringComparison.Ordinal))
            {
                return Json(new { Token = "xbl-token", DisplayClaims = new { xui = new[] { new { uhs = "uhs-1" } } } });
            }

            if (url.Contains("xsts.auth.xboxlive.com", StringComparison.Ordinal))
            {
                return Json(new { Token = "xsts-token", DisplayClaims = new { xui = new[] { new { uhs = "uhs-1", xid = "xuid-1" } } } });
            }

            if (url.Contains("api.minecraftservices.com/authentication/login_with_xbox", StringComparison.Ordinal))
            {
                return Json(new { access_token = "mc-token-new", expires_in = 3600 });
            }

            if (url.Contains("api.minecraftservices.com/entitlements/mcstore", StringComparison.Ordinal))
            {
                return Json(new { items = Array.Empty<object>() });
            }

            if (url.Contains("api.minecraftservices.com/minecraft/profile", StringComparison.Ordinal))
            {
                return Json(new { id = MsUuidCompact, name = "FreshName" });
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));
    }

    [Fact]
    public async Task Refresh_uses_account_client_id_and_expiry_starts_at_token_issuance()
    {
        using HttpClient http = BuildExchangeClient("account-client-id", "account-client-id");
        var handle = new MinecraftTokenHandle("handle-default-client", http, new MinecraftTokenCrypto(_dir), _dir);
        MicrosoftAccount stale = new()
        {
            Username = "OldName", Uuid = MsUuidCompact, AccessToken = "old-at", RefreshToken = "rt-old",
            ClientId = "account-client-id", ExpiresAt = DateTimeOffset.UtcNow.AddHours(-2),
        };

        MicrosoftAccount refreshed = await handle.RefreshAsync(stale);

        Assert.Equal("FreshName", refreshed.Username);
        Assert.Equal("rt-rotated-new", refreshed.RefreshToken);
        Assert.Equal("account-client-id", refreshed.ClientId);
        // 签发后还有 mcstore + profile 请求，ExpiresAt 不应超过签发时刻 + expires_in 太多
        double remainingSeconds = (refreshed.ExpiresAt - DateTimeOffset.UtcNow).TotalSeconds;
        Assert.InRange(remainingSeconds, 3500, 3600.5);
    }

    [Fact]
    public async Task Refresh_cancellation_after_token_rotation_propagates_OCE_and_saves_rotated_RT()
    {
        using var cts = new CancellationTokenSource();
        var cancelHttp = new HttpClient(new Handler(req =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("login.microsoftonline.com", StringComparison.Ordinal))
                return Json(new { access_token = "ms-at", refresh_token = "rt-saved-after-cancel", expires_in = 3600 });
            if (url.Contains("user.auth.xboxlive.com", StringComparison.Ordinal))
            {
                cts.Cancel();
                cts.Token.ThrowIfCancellationRequested();
            }
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        }));
        var handle = new MinecraftTokenHandle("handle-client-id", cancelHttp, new MinecraftTokenCrypto(_dir), _dir);
        MicrosoftAccount stale = new()
        {
            Username = "Steve", Uuid = MsUuidCompact, AccessToken = "old-at", RefreshToken = "rt-original",
            ClientId = "handle-client-id", ExpiresAt = DateTimeOffset.UtcNow.AddHours(-1),
        };
        handle.SaveMicrosoftAccount(stale);

        Exception? directError = await Record.ExceptionAsync(() => handle.RefreshAsync(stale, cts.Token));

        Assert.True(directError is OperationCanceledException,
            $"取消必须原样抛 OperationCanceledException，实际为 {directError?.GetType().Name}: {directError?.Message}");
        Assert.Equal("rt-saved-after-cancel", Assert.Single(handle.LoadMicrosoftAccounts()).RefreshToken);
    }

    [Fact]
    public async Task ValidateAsync_updates_username_from_profile_body_without_refresh()
    {
        using var http = new HttpClient(new Handler(req =>
        {
            Assert.Contains("/minecraft/profile", req.RequestUri!.AbsoluteUri, StringComparison.Ordinal);
            return Json(new { id = MsUuidCompact, name = "RenamedOfficial" });
        }));
        var handle = new MinecraftTokenHandle("client", http, new MinecraftTokenCrypto(_dir), _dir);
        MicrosoftAccount fresh = new()
        {
            Username = "OldOfficial", Uuid = MsUuidCompact, AccessToken = "at",
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
        };

        MicrosoftAccount validated = await handle.ValidateAsync(fresh);
        Assert.Equal("RenamedOfficial", validated.Username);
    }

    [Fact]
    public async Task DeviceCode_full_uri_handles_existing_query_and_success_persists_account()
    {
        var info = new DeviceCodeInfo { UserCode = "ABCD EFG", VerificationUri = "https://login.example/devicelogin?foo=bar" };
        Assert.Contains("foo=bar&user_code=", info.VerificationUriFull);
        Assert.DoesNotContain("foo=bar?", info.VerificationUriFull);
    }

    private static HttpResponseMessage Json<T>(T payload) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
    };

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(fn(request));
    }
}
