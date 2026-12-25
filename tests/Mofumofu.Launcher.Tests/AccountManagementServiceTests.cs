using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using MofuCore.Account;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 账户内容管理服务测试：用假 HttpClient handler 与假凭据网关验证 Mojang 协议细节（路径 / 方法 / 请求体 / 鉴权 / 重试 / 错误映射），
/// 不访问真实网络，也不读写真实凭据库。涉及本地皮肤 / 档案缓存的用例把皮肤根目录临时重定向到测试目录，
/// 使用随机账号名并在结束时清理，绝不触碰真实用户的 LocalAppData 数据。
/// </summary>
[Collection("AgentSettings")]
public sealed class AccountManagementServiceTests : IDisposable
{
    private const string AccessToken = "ms-access-token-secret";

    private readonly string _oldSkinRoot;
    private readonly string _tempSkinRoot;

    public AccountManagementServiceTests()
    {
        _oldSkinRoot = SkinTextureService.RootDirectory;
        _tempSkinRoot = Path.Combine(AppContext.BaseDirectory, "test-data", "account-service-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempSkinRoot);
        SkinTextureService.RootDirectory = _tempSkinRoot;
    }

    public void Dispose()
    {
        SkinTextureService.RootDirectory = _oldSkinRoot;
        try { Directory.Delete(_tempSkinRoot, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
    private const string RefreshToken = "ms-refresh-token-secret";
    private const string OldName = "redstore_noob";

    private const string ProfileJson = """
        {"id":"uuid-redstore","name":"redstore_noob","skins":[{"id":"skin-1","state":"ACTIVE","url":"https://textures.minecraft.net/texture/skinhash","variant":"slim"}],"capes":[{"id":"cape-cherry","state":"INACTIVE","url":"https://textures.minecraft.net/texture/cherry","alias":"Cherry Blossom"},{"id":"cape-pan","state":"ACTIVE","url":"https://textures.minecraft.net/texture/pan","alias":"Pan"}]}
        """;

    // ---------------- 测试替身 ----------------

    private sealed record RecordedRequest(HttpMethod Method, string Uri, string? Authorization, string Body, string? ContentType);

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<RecordedRequest, HttpResponseMessage> _responder;

        public StubHandler(Func<RecordedRequest, HttpResponseMessage> responder) => _responder = responder;

        public List<RecordedRequest> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            var recorded = new RecordedRequest(
                request.Method,
                request.RequestUri?.ToString() ?? string.Empty,
                request.Headers.Authorization?.ToString(),
                body,
                request.Content?.Headers.ContentType?.MediaType);
            Requests.Add(recorded);
            return _responder(recorded);
        }
    }

    private sealed class FakeGateway : IAccountCredentialGateway
    {
        public MicrosoftAccount? Microsoft { get; set; }
        public bool HasAuthlibAccount { get; set; }
        public List<MicrosoftAccount> Persisted { get; } = new();
        public int RefreshCalls { get; private set; }
        public string FreshToken { get; set; } = "fresh-access-token";
        public Exception? RefreshFailure { get; set; }

        public MicrosoftAccount? FindMicrosoft(string username) =>
            Microsoft is not null && string.Equals(Microsoft.Username, username, StringComparison.OrdinalIgnoreCase)
                ? Microsoft
                : null;

        public bool HasAuthlib(string username) => HasAuthlibAccount;

        public Task<MicrosoftAccount> EnsureFreshAsync(MicrosoftAccount account, CancellationToken cancellationToken) =>
            Task.FromResult(account.IsExpired ? RefreshCore(account) : account);

        public Task<MicrosoftAccount> RefreshAsync(MicrosoftAccount account, CancellationToken cancellationToken) =>
            Task.FromResult(RefreshCore(account));

        private MicrosoftAccount RefreshCore(MicrosoftAccount account)
        {
            RefreshCalls++;
            if (RefreshFailure is not null) throw RefreshFailure;
            MicrosoftAccount refreshed = account.Clone();
            refreshed.AccessToken = FreshToken;
            refreshed.ExpiresAt = DateTimeOffset.UtcNow.AddHours(1);
            Persisted.Add(refreshed.Clone());
            return refreshed;
        }

        public bool UpdateMicrosoft(MicrosoftAccount account)
        {
            Persisted.Add(account.Clone());
            Microsoft = account.Clone();
            return true;
        }
    }

    private static MicrosoftAccount Premium(
        string username, string accessToken = AccessToken, DateTimeOffset? expiresAt = null) => new()
        {
            Username = username,
            Uuid = "uuid-" + username,
            AccessToken = accessToken,
            RefreshToken = RefreshToken,
            ExpiresAt = expiresAt ?? DateTimeOffset.UtcNow.AddHours(1),
        };

    private static AccountManagementService CreateService(StubHandler handler, FakeGateway gateway) =>
        new(new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) }, gateway);

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Empty(HttpStatusCode status) =>
        new(status) { Content = new StringContent(string.Empty) };

    private static HttpResponseMessage Png(byte[] bytes) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    private static byte[] TinyPng() => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    /// <summary>Mojang 用户名规则下合法的随机账号名（字母 + 数字，长度 13）。</summary>
    private static string UniqueName(string prefix = "MofuT") =>
        prefix + Guid.NewGuid().ToString("N")[..8];

    private static void CleanupLocal(string name)
    {
        SkinTextureService.DeleteCustomSkin(name);
        SkinTextureService.DeleteCape(name);
        MojangProfileService.DeleteCache(name);
        SkinHeadService.Invalidate(name);
    }

    // ---------------- GetContentAsync ----------------

    [Fact]
    public async Task GetContent_offline_account_returns_local_only_and_never_hits_network()
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("离线账户不应访问网络"));
        var gateway = new FakeGateway();
        var service = CreateService(handler, gateway);

        AccountContentSnapshot snapshot = await service.GetContentAsync(new AccountRow("LocalPlayer", isMicrosoft: false, isDefault: false));

        Assert.Equal(ManagedAccountKind.Offline, snapshot.Kind);
        Assert.False(snapshot.OfficialAvailable);
        Assert.Empty(snapshot.Capes);
        Assert.Null(snapshot.ActiveCapeId);
        Assert.Equal("LocalPlayer", snapshot.CurrentUsername);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task GetContent_authlib_account_is_classified_as_authlib_without_network()
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("皮肤站账户不应访问 Mojang"));
        var gateway = new FakeGateway { HasAuthlibAccount = true };
        var service = CreateService(handler, gateway);

        AccountContentSnapshot snapshot = await service.GetContentAsync(new AccountRow("SkinSiteUser", isMicrosoft: false, isDefault: false));

        Assert.Equal(ManagedAccountKind.Authlib, snapshot.Kind);
        Assert.False(snapshot.OfficialAvailable);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task GetContent_parses_profile_skin_and_capes_with_bearer_token()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, ProfileJson));
        var gateway = new FakeGateway { Microsoft = Premium(OldName) };
        var service = CreateService(handler, gateway);

        AccountContentSnapshot snapshot = await service.GetContentAsync(new AccountRow(OldName, isMicrosoft: true, isDefault: false));

        Assert.True(snapshot.IsMicrosoft);
        Assert.True(snapshot.OfficialAvailable);
        Assert.Equal("redstore_noob", snapshot.CurrentUsername);
        Assert.Equal("uuid-redstore", snapshot.Uuid);
        Assert.True(snapshot.Slim);
        Assert.Equal("https://textures.minecraft.net/texture/skinhash", snapshot.SkinUrl);
        Assert.Equal("cape-pan", snapshot.ActiveCapeId);
        Assert.Equal(2, snapshot.Capes.Count);
        Assert.Equal("Cherry Blossom", snapshot.Capes[0].DisplayName);
        Assert.False(snapshot.Capes[0].IsActive);
        Assert.Equal("https://textures.minecraft.net/texture/cherry", snapshot.Capes[0].Url);
        Assert.Equal("Pan", snapshot.Capes[1].DisplayName);
        Assert.True(snapshot.Capes[1].IsActive);

        RecordedRequest request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(AccountManagementService.ProfileEndpoint, request.Uri);
        Assert.Equal("Bearer " + AccessToken, request.Authorization);
        Assert.DoesNotContain(AccessToken, snapshot.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetContent_without_active_cape_reports_no_selection()
    {
        const string json = """{"id":"uuid-1","name":"NoCapePlayer","skins":[],"capes":[{"id":"cape-cherry","state":"INACTIVE","url":"https://textures.minecraft.net/texture/cherry","alias":"Cherry Blossom"}]}""";
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, json));
        var gateway = new FakeGateway { Microsoft = Premium("NoCapePlayer") };
        var service = CreateService(handler, gateway);

        AccountContentSnapshot snapshot = await service.GetContentAsync(new AccountRow("NoCapePlayer", isMicrosoft: true, isDefault: false));

        Assert.True(snapshot.OfficialAvailable);
        Assert.Null(snapshot.ActiveCapeId);
        Assert.Single(snapshot.Capes);
        Assert.False(snapshot.Capes[0].IsActive);
    }

    [Fact]
    public async Task GetContent_expired_token_is_refreshed_before_request()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, ProfileJson));
        var gateway = new FakeGateway
        {
            Microsoft = Premium(OldName, "stale-token", DateTimeOffset.UtcNow.AddMinutes(-10)),
            FreshToken = "fresh-access-token",
        };
        var service = CreateService(handler, gateway);

        AccountContentSnapshot snapshot = await service.GetContentAsync(new AccountRow(OldName, isMicrosoft: true, isDefault: false));

        Assert.True(snapshot.OfficialAvailable);
        Assert.Equal(1, gateway.RefreshCalls);
        Assert.Equal("Bearer fresh-access-token", Assert.Single(handler.Requests).Authorization);
        Assert.NotEmpty(gateway.Persisted);
    }

    [Fact]
    public async Task GetContent_401_refreshes_token_and_retries_once()
    {
        var handler = new StubHandler(request => request.Authorization == "Bearer stale-token"
            ? Empty(HttpStatusCode.Unauthorized)
            : Json(HttpStatusCode.OK, ProfileJson));
        var gateway = new FakeGateway
        {
            Microsoft = Premium(OldName, "stale-token"),
            FreshToken = "fresh-access-token",
        };
        var service = CreateService(handler, gateway);

        AccountContentSnapshot snapshot = await service.GetContentAsync(new AccountRow(OldName, isMicrosoft: true, isDefault: false));

        Assert.True(snapshot.OfficialAvailable);
        Assert.Equal(1, gateway.RefreshCalls);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("Bearer stale-token", handler.Requests[0].Authorization);
        Assert.Equal("Bearer fresh-access-token", handler.Requests[1].Authorization);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, "限流")]
    [InlineData(HttpStatusCode.InternalServerError, "暂时不可用")]
    [InlineData(HttpStatusCode.NotFound, "尚未创建")]
    [InlineData(HttpStatusCode.Forbidden, "无权")]
    public async Task GetContent_maps_profile_errors_to_readable_notice(HttpStatusCode status, string expected)
    {
        var handler = new StubHandler(_ => Json(status, "{\"errorMessage\":\"boom\"}"));
        var gateway = new FakeGateway { Microsoft = Premium(OldName) };
        var service = CreateService(handler, gateway);

        AccountContentSnapshot snapshot = await service.GetContentAsync(new AccountRow(OldName, isMicrosoft: true, isDefault: false));

        Assert.False(snapshot.OfficialAvailable);
        Assert.Contains(expected, snapshot.Notice);
        Assert.Empty(snapshot.Capes);
    }

    [Fact]
    public async Task GetContent_network_failure_returns_offline_safe_snapshot()
    {
        var handler = new StubHandler(_ => throw new HttpRequestException("offline"));
        var gateway = new FakeGateway { Microsoft = Premium(OldName) };
        var service = CreateService(handler, gateway);

        AccountContentSnapshot snapshot = await service.GetContentAsync(new AccountRow(OldName, isMicrosoft: true, isDefault: false));

        Assert.False(snapshot.OfficialAvailable);
        Assert.Contains("无法连接", snapshot.Notice);
    }

    [Fact]
    public async Task GetContent_missing_credential_returns_readable_notice_without_network()
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("没有凭据不应发请求"));
        var service = CreateService(handler, new FakeGateway());

        AccountContentSnapshot snapshot = await service.GetContentAsync(new AccountRow(OldName, isMicrosoft: true, isDefault: false));

        Assert.False(snapshot.OfficialAvailable);
        Assert.Contains("找不到该账号的登录令牌", snapshot.Notice);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task GetContent_refresh_failure_is_reported_as_expired_credentials()
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("刷新失败不应继续请求档案"));
        var gateway = new FakeGateway
        {
            Microsoft = Premium(OldName, "stale-token", DateTimeOffset.UtcNow.AddMinutes(-10)),
            RefreshFailure = new MicrosoftAuthenticationException("invalid_grant"),
        };
        var service = CreateService(handler, gateway);

        AccountContentSnapshot snapshot = await service.GetContentAsync(new AccountRow(OldName, isMicrosoft: true, isDefault: false));

        Assert.False(snapshot.OfficialAvailable);
        Assert.Contains("重新登录", snapshot.Notice);
        Assert.Empty(handler.Requests);
    }

    // ---------------- SetActiveCapeAsync ----------------

    [Fact]
    public async Task SetActiveCape_sends_put_with_cape_id_and_updates_cached_cape()
    {
        string name = UniqueName();
        byte[] capePng = TinyPng();
        try
        {
            MojangProfileService.WriteCache(name, new SkinTexture(name, "data:image/png;base64,oldskin", null, false, "cache"));
            var handler = new StubHandler(request =>
            {
                if (request.Method == HttpMethod.Put && request.Uri == AccountManagementService.CapesActiveEndpoint) return Empty(HttpStatusCode.OK);
                if (request.Method == HttpMethod.Get && request.Uri == "https://textures.minecraft.net/texture/cherry") return Png(capePng);
                return Empty(HttpStatusCode.NotFound);
            });
            var gateway = new FakeGateway { Microsoft = Premium(name) };
            var service = CreateService(handler, gateway);
            var cape = new AccountCape("cape-cherry", "Cherry Blossom", "https://textures.minecraft.net/texture/cherry", "Cherry Blossom", false);

            AccountManagementResult result = await service.SetActiveCapeAsync(
                new AccountRow(name, isMicrosoft: true, isDefault: false), cape);

            Assert.True(result.Success);
            Assert.Contains("Cherry Blossom", result.Message);
            Assert.Equal(capePng, result.CapeTexture);
            RecordedRequest put = handler.Requests[0];
            Assert.Equal(HttpMethod.Put, put.Method);
            Assert.Equal(AccountManagementService.CapesActiveEndpoint, put.Uri);
            Assert.Equal("Bearer " + AccessToken, put.Authorization);
            Assert.Equal("application/json", put.ContentType);
            using (JsonDocument body = JsonDocument.Parse(put.Body))
            {
                Assert.Equal("cape-cherry", body.RootElement.GetProperty("capeId").GetString());
            }

            Assert.Equal(2, handler.Requests.Count);
            Assert.Equal(HttpMethod.Get, handler.Requests[1].Method);
            Assert.Equal("https://textures.minecraft.net/texture/cherry", handler.Requests[1].Uri);
            Assert.Null(handler.Requests[1].Authorization);

            MojangProfileService.ProfileCacheEntry? cached = MojangProfileService.ReadCache(name);
            Assert.NotNull(cached);
            Assert.Equal(SkinTextureService.ToDataUrl(capePng), cached!.Cape);
            Assert.Equal("data:image/png;base64,oldskin", cached.Skin);
            Assert.Contains(AccessToken, put.Authorization);
        }
        finally
        {
            CleanupLocal(name);
        }
    }

    [Fact]
    public async Task SetActiveCape_null_sends_null_cape_id_and_clears_cached_cape()
    {
        string name = UniqueName();
        try
        {
            MojangProfileService.WriteCache(name, new SkinTexture(name, "data:image/png;base64,oldskin", "data:image/png;base64,oldcape", false, "cache"));
            var handler = new StubHandler(_ => Empty(HttpStatusCode.NoContent));
            var gateway = new FakeGateway { Microsoft = Premium(name) };
            var service = CreateService(handler, gateway);

            AccountManagementResult result = await service.SetActiveCapeAsync(
                new AccountRow(name, isMicrosoft: true, isDefault: false), cape: null);

            Assert.True(result.Success);
            Assert.Contains("关闭", result.Message);
            RecordedRequest put = Assert.Single(handler.Requests);
            Assert.Equal(HttpMethod.Put, put.Method);
            Assert.Equal(AccountManagementService.CapesActiveEndpoint, put.Uri);
            Assert.Equal("application/json", put.ContentType);
            using (JsonDocument body = JsonDocument.Parse(put.Body))
            {
                Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("capeId").ValueKind);
            }

            MojangProfileService.ProfileCacheEntry? cached = MojangProfileService.ReadCache(name);
            Assert.NotNull(cached);
            Assert.Null(cached!.Cape);
            Assert.Equal("data:image/png;base64,oldskin", cached.Skin);
        }
        finally
        {
            CleanupLocal(name);
        }
    }

    [Theory]
    [InlineData(false, "离线账户")]
    [InlineData(true, "皮肤站账户")]
    public async Task SetActiveCape_non_microsoft_is_not_supported_without_network(bool authlib, string expected)
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("非正版账号不应访问 Mojang"));
        var gateway = new FakeGateway { HasAuthlibAccount = authlib };
        var service = CreateService(handler, gateway);

        AccountManagementResult result = await service.SetActiveCapeAsync(
            new AccountRow("LocalPlayer", isMicrosoft: false, isDefault: false),
            new AccountCape("cape-cherry", "Cherry Blossom", null, null, false));

        Assert.False(result.Success);
        Assert.Equal(AccountErrorKind.NotSupported, result.ErrorKind);
        Assert.Contains(expected, result.Message);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task SetActiveCape_rejects_blank_cape_id_without_network()
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("无效披风不应访问网络"));
        var service = CreateService(handler, new FakeGateway { Microsoft = Premium(OldName) });

        AccountManagementResult result = await service.SetActiveCapeAsync(
            new AccountRow(OldName, isMicrosoft: true, isDefault: false),
            new AccountCape("  ", "Broken", null, null, false));

        Assert.False(result.Success);
        Assert.Equal(AccountErrorKind.Validation, result.ErrorKind);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task SetActiveCape_rate_limit_returns_rate_limited_result()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.TooManyRequests, "{\"errorMessage\":\"rate limited\"}"));
        var service = CreateService(handler, new FakeGateway { Microsoft = Premium(OldName) });

        AccountManagementResult result = await service.SetActiveCapeAsync(
            new AccountRow(OldName, isMicrosoft: true, isDefault: false),
            new AccountCape("cape-cherry", "Cherry Blossom", null, null, false));

        Assert.False(result.Success);
        Assert.Equal(AccountErrorKind.RateLimited, result.ErrorKind);
        Assert.Contains("限流", result.Message);
    }

    [Fact]
    public async Task SetActiveCape_400_reports_rejection_message()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.BadRequest, "{\"errorMessage\":\"Cape not found\"}"));
        var service = CreateService(handler, new FakeGateway { Microsoft = Premium(OldName) });

        AccountManagementResult result = await service.SetActiveCapeAsync(
            new AccountRow(OldName, isMicrosoft: true, isDefault: false),
            new AccountCape("cape-missing", "Missing", null, null, false));

        Assert.False(result.Success);
        Assert.Equal(AccountErrorKind.NotAvailable, result.ErrorKind);
        Assert.Contains("设置披风失败", result.Message);
        Assert.Contains("Cape not found", result.Message);
    }

    [Fact]
    public async Task SetActiveCape_401_refreshes_token_and_retries()
    {
        string name = UniqueName();
        try
        {
            var handler = new StubHandler(request =>
            {
                if (request.Method == HttpMethod.Put)
                {
                    return request.Authorization == "Bearer stale-token" ? Empty(HttpStatusCode.Unauthorized) : Empty(HttpStatusCode.OK);
                }

                return Png(TinyPng());
            });
            var gateway = new FakeGateway { Microsoft = Premium(name, "stale-token"), FreshToken = "fresh-access-token" };
            var service = CreateService(handler, gateway);
            var cape = new AccountCape("cape-cherry", "Cherry Blossom", "https://textures.minecraft.net/texture/cherry", null, false);

            AccountManagementResult result = await service.SetActiveCapeAsync(
                new AccountRow(name, isMicrosoft: true, isDefault: false), cape);

            Assert.True(result.Success);
            Assert.Equal(1, gateway.RefreshCalls);
            List<RecordedRequest> puts = handler.Requests.Where(r => r.Method == HttpMethod.Put).ToList();
            Assert.Equal(2, puts.Count);
            Assert.Equal("Bearer stale-token", puts[0].Authorization);
            Assert.Equal("Bearer fresh-access-token", puts[1].Authorization);
        }
        finally
        {
            CleanupLocal(name);
        }
    }

    [Fact]
    public async Task SetActiveCape_network_failure_returns_readable_error()
    {
        var handler = new StubHandler(_ => throw new HttpRequestException("offline"));
        var service = CreateService(handler, new FakeGateway { Microsoft = Premium(OldName) });

        AccountManagementResult result = await service.SetActiveCapeAsync(
            new AccountRow(OldName, isMicrosoft: true, isDefault: false), null);

        Assert.False(result.Success);
        Assert.Equal(AccountErrorKind.Network, result.ErrorKind);
        Assert.Contains("无法连接", result.Message);
    }

    // ---------------- UploadSkinAsync ----------------

    [Fact]
    public async Task UploadSkin_posts_multipart_with_variant_and_updates_cache()
    {
        string name = UniqueName();
        byte[] png = TinyPng();
        try
        {
            MojangProfileService.WriteCache(name, new SkinTexture(name, "data:image/png;base64,oldskin", "data:image/png;base64,oldcape", false, "cache"));
            var handler = new StubHandler(_ => Empty(HttpStatusCode.NoContent));
            var gateway = new FakeGateway { Microsoft = Premium(name) };
            var service = CreateService(handler, gateway);

            AccountManagementResult result = await service.UploadSkinAsync(
                new AccountRow(name, isMicrosoft: true, isDefault: false), png, slim: true);

            Assert.True(result.Success);
            Assert.Contains("已上传", result.Message);
            RecordedRequest request = Assert.Single(handler.Requests);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(AccountManagementService.SkinsEndpoint, request.Uri);
            Assert.Equal("Bearer " + AccessToken, request.Authorization);
            Assert.StartsWith("multipart/form-data", request.ContentType, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("name=variant", request.Body, StringComparison.Ordinal);
            Assert.Contains("slim", request.Body, StringComparison.Ordinal);
            Assert.Contains("name=file", request.Body, StringComparison.Ordinal);
            Assert.Contains("filename=skin.png", request.Body, StringComparison.Ordinal);

            MojangProfileService.ProfileCacheEntry? cached = MojangProfileService.ReadCache(name);
            Assert.NotNull(cached);
            Assert.True(cached!.Slim);
            Assert.Equal(SkinTextureService.ToDataUrl(png), cached.Skin);
            Assert.Equal("data:image/png;base64,oldcape", cached.Cape);
        }
        finally
        {
            CleanupLocal(name);
        }
    }

    [Fact]
    public async Task UploadSkin_classic_variant_is_sent_as_classic()
    {
        string name = UniqueName();
        try
        {
            var handler = new StubHandler(_ => Empty(HttpStatusCode.OK));
            var service = CreateService(handler, new FakeGateway { Microsoft = Premium(name) });

            AccountManagementResult result = await service.UploadSkinAsync(
                new AccountRow(name, isMicrosoft: true, isDefault: false), TinyPng(), slim: false);

            Assert.True(result.Success);
            string body = Assert.Single(handler.Requests).Body;
            Assert.Contains("classic", body, StringComparison.Ordinal);
            Assert.DoesNotContain("slim", body, StringComparison.Ordinal);
        }
        finally
        {
            CleanupLocal(name);
        }
    }

    [Fact]
    public async Task UploadSkin_rejects_non_png_bytes_before_network()
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("非法皮肤不应访问网络"));
        var service = CreateService(handler, new FakeGateway { Microsoft = Premium(OldName) });

        AccountManagementResult result = await service.UploadSkinAsync(
            new AccountRow(OldName, isMicrosoft: true, isDefault: false), Encoding.UTF8.GetBytes("not a png"), slim: false);

        Assert.False(result.Success);
        Assert.Equal(AccountErrorKind.Validation, result.ErrorKind);
        Assert.Contains("PNG", result.Message);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task UploadSkin_rejection_includes_mojang_detail()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.BadRequest, "{\"errorMessage\":\"Skin file is invalid\"}"));
        var service = CreateService(handler, new FakeGateway { Microsoft = Premium(OldName) });

        AccountManagementResult result = await service.UploadSkinAsync(
            new AccountRow(OldName, isMicrosoft: true, isDefault: false), TinyPng(), slim: false);

        Assert.False(result.Success);
        Assert.Equal(AccountErrorKind.NotAvailable, result.ErrorKind);
        Assert.Contains("Mojang 拒绝了这张皮肤", result.Message);
        Assert.Contains("Skin file is invalid", result.Message);
    }

    [Fact]
    public async Task UploadSkin_rate_limit_returns_rate_limited_result()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.TooManyRequests, "{\"errorMessage\":\"rate limited\"}"));
        var service = CreateService(handler, new FakeGateway { Microsoft = Premium(OldName) });

        AccountManagementResult result = await service.UploadSkinAsync(
            new AccountRow(OldName, isMicrosoft: true, isDefault: false), TinyPng(), slim: false);

        Assert.False(result.Success);
        Assert.Equal(AccountErrorKind.RateLimited, result.ErrorKind);
        Assert.Contains("限流", result.Message);
    }

    [Fact]
    public async Task UploadSkin_offline_account_is_not_supported_without_network()
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("离线账户不应访问 Mojang"));
        var service = CreateService(handler, new FakeGateway());

        AccountManagementResult result = await service.UploadSkinAsync(
            new AccountRow("LocalPlayer", isMicrosoft: false, isDefault: false), TinyPng(), slim: false);

        Assert.False(result.Success);
        Assert.Equal(AccountErrorKind.NotSupported, result.ErrorKind);
        Assert.Contains("离线账户不支持上传官方皮肤", result.Message);
        Assert.Empty(handler.Requests);
    }

    // ---------------- 用户名校验 ----------------

    [Theory]
    [InlineData("abc", true)]
    [InlineData("Good_Name1", true)]
    [InlineData("___", true)]
    [InlineData("a234567890123456", true)]
    [InlineData("ab", false)]
    [InlineData("a2345678901234567", false)]
    [InlineData("bad name", false)]
    [InlineData("bad-name", false)]
    [InlineData("bad.name", false)]
    [InlineData("中文名", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    public void ValidateUsername_enforces_mojang_rules(string candidate, bool valid)
    {
        string? error = AccountManagementService.ValidateUsername(candidate);
        Assert.Equal(valid, error is null);
    }

    [Fact]
    public void ValidateUsername_returns_specific_readable_messages()
    {
        Assert.Equal("请输入新用户名", AccountManagementService.ValidateUsername("  "));
        Assert.Equal("用户名长度需为 3-16 个字符", AccountManagementService.ValidateUsername("ab"));
        Assert.Equal("用户名长度需为 3-16 个字符", AccountManagementService.ValidateUsername("a2345678901234567"));
        Assert.Equal("用户名只能包含字母、数字和下划线", AccountManagementService.ValidateUsername("bad name"));
    }

    // ---------------- ChangeUsernameAsync ----------------

    [Fact]
    public async Task ChangeUsername_checks_availability_then_puts_name_and_migrates_local_data()
    {
        string oldName = UniqueName("MofuOld");
        string newName = UniqueName("MofuNew");
        string temp = Path.Combine(AppContext.BaseDirectory, "test-data", "account-change-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(temp);
            byte[] png = TinyPng();
            string skinSource = Path.Combine(temp, "skin.png");
            await File.WriteAllBytesAsync(skinSource, png);
            SkinTextureService.SaveCustomSkin(skinSource, oldName);
            SkinTextureService.SaveCape(skinSource, oldName);
            MojangProfileService.WriteCache(oldName, new SkinTexture(oldName, SkinTextureService.ToDataUrl(png), "data:image/png;base64,cape", false, "cache"));

            var handler = new StubHandler(request =>
            {
                if (request.Method == HttpMethod.Get && request.Uri == AccountManagementService.NameEndpointPrefix + newName + "/available")
                    return Json(HttpStatusCode.OK, "{\"status\":\"AVAILABLE\"}");
                if (request.Method == HttpMethod.Put && request.Uri == AccountManagementService.NameEndpointPrefix + newName)
                    return Json(HttpStatusCode.OK, "{}");
                return Empty(HttpStatusCode.NotFound);
            });
            var gateway = new FakeGateway { Microsoft = Premium(oldName) };
            var service = CreateService(handler, gateway);

            AccountManagementResult result = await service.ChangeUsernameAsync(
                new AccountRow(oldName, isMicrosoft: true, isDefault: false), "  " + newName + "  ");

            Assert.True(result.Success);
            Assert.Equal(newName, result.NewUsername);
            Assert.Contains(newName, result.Message);
            Assert.Equal(2, handler.Requests.Count);
            Assert.Equal(HttpMethod.Get, handler.Requests[0].Method);
            Assert.Equal(AccountManagementService.NameEndpointPrefix + newName + "/available", handler.Requests[0].Uri);
            Assert.Equal(HttpMethod.Put, handler.Requests[1].Method);
            Assert.Equal(AccountManagementService.NameEndpointPrefix + newName, handler.Requests[1].Uri);
            Assert.All(handler.Requests, request => Assert.Equal("Bearer " + AccessToken, request.Authorization));

            Assert.Equal(newName, gateway.Microsoft?.Username);
            Assert.Equal(newName, gateway.Persisted[^1].Username);

            Assert.Null(MojangProfileService.ReadCache(oldName));
            MojangProfileService.ProfileCacheEntry? migrated = MojangProfileService.ReadCache(newName);
            Assert.NotNull(migrated);
            Assert.Equal(SkinTextureService.ToDataUrl(png), migrated!.Skin);
            Assert.Equal("data:image/png;base64,cape", migrated.Cape);
            Assert.NotNull(SkinTextureService.ExistingCustomSkin(newName));
            Assert.Null(SkinTextureService.ExistingCustomSkin(oldName));
            Assert.NotNull(SkinTextureService.ExistingCape(newName));
            Assert.Null(SkinTextureService.ExistingCape(oldName));
        }
        finally
        {
            CleanupLocal(oldName);
            CleanupLocal(newName);
            try { Directory.Delete(temp, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Theory]
    [InlineData("DUPLICATE", "已被占用")]
    [InlineData("NOT_ALLOWED", "不被 Mojang 允许")]
    public async Task ChangeUsername_unavailable_status_fails_without_put(string status, string expected)
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, "{\"status\":\"" + status + "\"}"));
        var gateway = new FakeGateway { Microsoft = Premium(OldName) };
        var service = CreateService(handler, gateway);

        AccountManagementResult result = await service.ChangeUsernameAsync(
            new AccountRow(OldName, isMicrosoft: true, isDefault: false), "TakenName");

        Assert.False(result.Success);
        Assert.Equal(AccountErrorKind.NotAvailable, result.ErrorKind);
        Assert.Contains(expected, result.Message);
        RecordedRequest request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(OldName, gateway.Microsoft!.Username);
        Assert.DoesNotContain(gateway.Persisted, account => account.Username != OldName);
    }

    [Fact]
    public async Task ChangeUsername_availability_rate_limit_is_readable_and_skips_put()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.TooManyRequests, "{\"errorMessage\":\"rate limited\"}"));
        var service = CreateService(handler, new FakeGateway { Microsoft = Premium(OldName) });

        AccountManagementResult result = await service.ChangeUsernameAsync(
            new AccountRow(OldName, isMicrosoft: true, isDefault: false), "NewName");

        Assert.False(result.Success);
        Assert.Equal(AccountErrorKind.RateLimited, result.ErrorKind);
        Assert.Contains("限流", result.Message);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "{\"errorMessage\":\"Name is not available\"}", "已被占用")]
    [InlineData(HttpStatusCode.Forbidden, "{\"errorMessage\":\"Name is not allowed\"}", "不被 Mojang 允许")]
    [InlineData(HttpStatusCode.TooManyRequests, "{}", "限流")]
    [InlineData(HttpStatusCode.InternalServerError, "{}", "暂时不可用")]
    public async Task ChangeUsername_put_failures_are_mapped_to_readable_messages(
        HttpStatusCode putStatus, string putBody, string expected)
    {
        var handler = new StubHandler(request =>
        {
            if (request.Method == HttpMethod.Get) return Json(HttpStatusCode.OK, "{\"status\":\"AVAILABLE\"}");
            return Json(putStatus, putBody);
        });
        var gateway = new FakeGateway { Microsoft = Premium(OldName) };
        var service = CreateService(handler, gateway);

        AccountManagementResult result = await service.ChangeUsernameAsync(
            new AccountRow(OldName, isMicrosoft: true, isDefault: false), "WantedName");

        Assert.False(result.Success);
        Assert.Contains(expected, result.Message);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(OldName, gateway.Microsoft!.Username);
        Assert.DoesNotContain(gateway.Persisted, account => account.Username == "WantedName");
    }

    [Fact]
    public async Task ChangeUsername_401_on_put_refreshes_token_and_retries_once()
    {
        string oldName = UniqueName("MofuOld");
        string newName = UniqueName("MofuNew");
        try
        {
            var handler = new StubHandler(request =>
            {
                if (request.Method == HttpMethod.Get) return Json(HttpStatusCode.OK, "{\"status\":\"AVAILABLE\"}");
                if (request.Authorization == "Bearer stale-token") return Empty(HttpStatusCode.Unauthorized);
                return Json(HttpStatusCode.OK, "{}");
            });
            var gateway = new FakeGateway { Microsoft = Premium(oldName, "stale-token"), FreshToken = "fresh-access-token" };
            var service = CreateService(handler, gateway);

            AccountManagementResult result = await service.ChangeUsernameAsync(
                new AccountRow(oldName, isMicrosoft: true, isDefault: false), newName);

            Assert.True(result.Success);
            Assert.Equal(newName, result.NewUsername);
            Assert.Equal(1, gateway.RefreshCalls);
            Assert.Equal(3, handler.Requests.Count);
            Assert.Equal("Bearer stale-token", handler.Requests[1].Authorization);
            Assert.Equal("Bearer fresh-access-token", handler.Requests[2].Authorization);
            Assert.Equal(newName, gateway.Microsoft!.Username);
        }
        finally
        {
            CleanupLocal(oldName);
            CleanupLocal(newName);
        }
    }

    [Fact]
    public async Task ChangeUsername_same_name_is_rejected_without_network()
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("同名不应访问网络"));
        var service = CreateService(handler, new FakeGateway { Microsoft = Premium(OldName) });

        AccountManagementResult result = await service.ChangeUsernameAsync(
            new AccountRow(OldName, isMicrosoft: true, isDefault: false), "REDSTORE_NOOB");

        Assert.False(result.Success);
        Assert.Equal(AccountErrorKind.Validation, result.ErrorKind);
        Assert.Contains("相同", result.Message);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(false, "离线账户不支持通过 Mojang 修改用户名")]
    [InlineData(true, "皮肤站账户的用户名由认证服务器管理")]
    public async Task ChangeUsername_non_microsoft_is_not_supported_without_network(bool authlib, string expected)
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("非正版账号不应访问 Mojang"));
        var service = CreateService(handler, new FakeGateway { HasAuthlibAccount = authlib });

        AccountManagementResult result = await service.ChangeUsernameAsync(
            new AccountRow("LocalPlayer", isMicrosoft: false, isDefault: false), "NewName");

        Assert.False(result.Success);
        Assert.Equal(AccountErrorKind.NotSupported, result.ErrorKind);
        Assert.Contains(expected, result.Message);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ChangeUsername_invalid_name_is_rejected_before_network()
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("非法用户名不应访问网络"));
        var gateway = new FakeGateway { Microsoft = Premium(OldName) };
        var service = CreateService(handler, gateway);

        AccountManagementResult result = await service.ChangeUsernameAsync(
            new AccountRow(OldName, isMicrosoft: true, isDefault: false), "bad name!");

        Assert.False(result.Success);
        Assert.Equal(AccountErrorKind.Validation, result.ErrorKind);
        Assert.Contains("只能包含字母、数字和下划线", result.Message);
        Assert.Empty(handler.Requests);
        Assert.Equal(OldName, gateway.Microsoft!.Username);
    }

    [Fact]
    public async Task ChangeUsername_refresh_failure_is_reported_without_leaking_or_network()
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("令牌刷新失败后不应继续请求"));
        var gateway = new FakeGateway
        {
            Microsoft = Premium(OldName, "stale-token", DateTimeOffset.UtcNow.AddMinutes(-10)),
            RefreshFailure = new MicrosoftAuthenticationException("invalid_grant"),
        };
        var service = CreateService(handler, gateway);

        AccountManagementResult result = await service.ChangeUsernameAsync(
            new AccountRow(OldName, isMicrosoft: true, isDefault: false), "NewName");

        Assert.False(result.Success);
        Assert.Equal(AccountErrorKind.Unauthorized, result.ErrorKind);
        Assert.Contains("登录凭据已失效或无法刷新", result.Message);
        Assert.DoesNotContain(AccessToken, result.Message, StringComparison.Ordinal);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ChangeUsername_missing_credential_returns_unauthorized_without_network()
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("没有凭据不应访问网络"));
        var service = CreateService(handler, new FakeGateway());

        AccountManagementResult result = await service.ChangeUsernameAsync(
            new AccountRow(OldName, isMicrosoft: true, isDefault: false), "NewName");

        Assert.False(result.Success);
        Assert.Equal(AccountErrorKind.Unauthorized, result.ErrorKind);
        Assert.Contains("找不到该账号的登录令牌", result.Message);
        Assert.Empty(handler.Requests);
    }

    // ---------------- 披风贴图下载 ----------------

    [Fact]
    public async Task LoadCapeTexture_rejects_non_mojang_hosts_without_network()
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("非 Mojang 贴图地址不应访问"));
        var service = CreateService(handler, new FakeGateway());

        Assert.Null(await service.LoadCapeTextureAsync("https://evil.example/cape.png"));
        Assert.Null(await service.LoadCapeTextureAsync("http://textures.minecraft.net/texture/cherry"));
        Assert.Null(await service.LoadCapeTextureAsync("not a url"));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task LoadCapeTexture_returns_bytes_on_success_and_null_on_failure()
    {
        byte[] png = TinyPng();
        var ok = CreateService(new StubHandler(_ => Png(png)), new FakeGateway());
        Assert.Equal(png, await ok.LoadCapeTextureAsync("https://textures.minecraft.net/texture/cherry"));

        var missing = CreateService(new StubHandler(_ => Empty(HttpStatusCode.NotFound)), new FakeGateway());
        Assert.Null(await missing.LoadCapeTextureAsync("https://textures.minecraft.net/texture/missing"));

        var offline = CreateService(new StubHandler(_ => throw new HttpRequestException("offline")), new FakeGateway());
        Assert.Null(await offline.LoadCapeTextureAsync("https://textures.minecraft.net/texture/cherry"));
    }

    [Fact]
    public void OptiFine_url_points_to_official_site()
    {
        var service = new AccountManagementService(new HttpClient(new StubHandler(_ => Empty(HttpStatusCode.OK))), new FakeGateway());
        Assert.Equal("https://optifine.net/donate", service.OptiFineCapeUrl);
    }
}
