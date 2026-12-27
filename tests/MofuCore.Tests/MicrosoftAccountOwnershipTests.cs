using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using MofuCore.Account;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// Microsoft 刷新与 Minecraft 游戏所有权验证的离线回归：瞬时错误有限重试、mcstore 403 不误报未购买，
/// 以及 profile 404 时通过许可证区分“拥有但无档案”和“未购买”。
/// </summary>
public sealed class MicrosoftAccountOwnershipTests : IDisposable
{
    private const string TestClientId = "test-client";
    private const string TokenUrl = "https://login.microsoftonline.com/consumers/oauth2/v2.0/token";
    private const string XboxUrl = "https://user.auth.xboxlive.com/user/authenticate";
    private const string XstsUrl = "https://xsts.auth.xboxlive.com/xsts/authorize";
    private const string MinecraftLoginUrl = "https://api.minecraftservices.com/authentication/login_with_xbox";
    private const string EntitlementsUrl = "https://api.minecraftservices.com/entitlements/mcstore";
    private const string LicenseUrl = "https://api.minecraftservices.com/entitlements/license";
    private const string ProfileUrl = "https://api.minecraftservices.com/minecraft/profile";
    private const string NewMsAccess = "new-ms-access";
    private const string RotatedRefresh = "rotated-refresh-token";
    private const string MinecraftToken = "mc-access-token";
    private readonly string _dir = Path.Combine(
        AppContext.BaseDirectory, "test-data", "ms-ownership-" + Guid.NewGuid().ToString("N"));

    public MicrosoftAccountOwnershipTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task Refresh_retries_transient_status_and_timeout_then_rotates_and_completes_exchange()
    {
        var handler = ConfigureExchangeStages(new ScriptedHandler());
        handler.Respond(TokenUrl,
            _ => Status(HttpStatusCode.ServiceUnavailable, TimeSpan.FromMilliseconds(1)),
            _ => throw new TaskCanceledException("simulated HttpClient timeout", new TimeoutException()),
            _ => Json(new { access_token = NewMsAccess, refresh_token = RotatedRefresh, expires_in = 3600 }));
        using var http = new HttpClient(handler);
        var handle = new MinecraftTokenHandle(
            clientId: TestClientId, httpClient: http, crypto: new MinecraftTokenCrypto(_dir), storageDirectory: _dir);
        MicrosoftAccount stale = ExpiredAccount();

        MicrosoftAccount refreshed = await handle.RefreshAsync(stale);

        Assert.Equal(MinecraftToken, refreshed.AccessToken);
        Assert.Equal(RotatedRefresh, refreshed.RefreshToken);
        Assert.Equal("TestPlayer", refreshed.Username);
        CapturedRequest xbox = Assert.Single(handler.Requests, request => request.Url == XboxUrl);
        using (JsonDocument document = JsonDocument.Parse(xbox.Body))
        {
            Assert.Equal("d=" + NewMsAccess, document.RootElement.GetProperty("Properties").GetProperty("RpsTicket").GetString());
        }
        // 刷新成功后也必须经过游戏所有权检查，再读取档案。
        Assert.Equal(
            new[] { TokenUrl, TokenUrl, TokenUrl, XboxUrl, XstsUrl, MinecraftLoginUrl, EntitlementsUrl, ProfileUrl },
            handler.Requests.Select(request => request.Url).ToArray());
        CapturedRequest[] tokenRequests = handler.Requests.Where(request => request.Url == TokenUrl).ToArray();
        Assert.Equal(3, tokenRequests.Length);
        foreach (CapturedRequest request in tokenRequests)
        {
            Assert.Equal("POST", request.Method);
            Assert.Equal("application/x-www-form-urlencoded", request.ContentType);
            Dictionary<string, string> form = ParseForm(request.Body);
            Assert.Equal("refresh_token", form["grant_type"]);
            Assert.Equal("old-refresh-token", form["refresh_token"]);
            Assert.Equal(TestClientId, form["client_id"]);
        }
        // 刷新返回新账号，但不得就地改写调用方持有的旧对象。
        Assert.Equal("old-access-token", stale.AccessToken);
        Assert.Equal("old-refresh-token", stale.RefreshToken);
    }

    [Fact]
    public async Task Refresh_retries_network_failure_and_keeps_working_refresh_token_when_response_omits_rotation()
    {
        var handler = ConfigureExchangeStages(new ScriptedHandler());
        handler.Respond(TokenUrl,
            _ => throw new HttpRequestException("connection reset"),
            _ => Json(new { access_token = NewMsAccess, expires_in = 3600 }));
        using var http = new HttpClient(handler);
        var handle = new MinecraftTokenHandle(
            clientId: TestClientId, httpClient: http, crypto: new MinecraftTokenCrypto(_dir), storageDirectory: _dir);

        MicrosoftAccount refreshed = await handle.RefreshAsync(ExpiredAccount());

        Assert.Equal(MinecraftToken, refreshed.AccessToken);
        Assert.Equal("old-refresh-token", refreshed.RefreshToken);
        Assert.Equal(2, handler.Requests.Count(request => request.Url == TokenUrl));
        Assert.Equal(1, handler.Requests.Count(request => request.Url == EntitlementsUrl));
    }

    [Fact]
    public async Task Ownership_recovers_from_transient_http_status_and_timeout_before_loading_profile()
    {
        var handler = ConfigureExchangeStages(new ScriptedHandler());
        handler.Respond(EntitlementsUrl,
            _ => Status(HttpStatusCode.TooManyRequests, TimeSpan.FromMilliseconds(1)),
            _ => throw new TaskCanceledException("simulated HttpClient timeout", new TimeoutException()),
            _ => Json(new { items = Array.Empty<object>() }));
        using var http = new HttpClient(handler);
        var handle = new MinecraftTokenHandle(httpClient: http, storageDirectory: _dir);

        MicrosoftAccount account = await handle.ExchangeForMinecraftAccountAsync("ms-access", "refresh");

        Assert.Equal("TestPlayer", account.Username);
        Assert.Equal("mc-access-token", account.AccessToken);
        Assert.Equal(
            new[]
            {
                XboxUrl, XstsUrl, MinecraftLoginUrl, EntitlementsUrl, EntitlementsUrl, EntitlementsUrl, ProfileUrl,
            },
            handler.Requests.Select(request => request.Url).ToArray());
        CapturedRequest[] entitlementRequests = handler.Requests.Where(request => request.Url == EntitlementsUrl).ToArray();
        Assert.Equal(3, entitlementRequests.Length);
        foreach (CapturedRequest request in entitlementRequests)
        {
            Assert.Equal("GET", request.Method);
            Assert.Equal("Bearer " + MinecraftToken, request.Authorization);
            Assert.Equal("application/json", request.Accept);
            Assert.Equal(string.Empty, request.Body);
        }
        // 每次重试都必须是独立发出的 GET 请求，而不是把同一个 HttpRequestMessage 再次发送。
        Assert.Equal(3, entitlementRequests.Select(request => request.Identity).Distinct().Count());
    }

    [Fact]
    public async Task Ownership_persistent_service_unavailable_stops_after_three_attempts_without_claiming_not_purchased()
    {
        var handler = ConfigureExchangeStages(new ScriptedHandler());
        handler.Respond(EntitlementsUrl, _ => Status(HttpStatusCode.ServiceUnavailable, TimeSpan.FromMilliseconds(1)));
        using var http = new HttpClient(handler);
        var handle = new MinecraftTokenHandle(httpClient: http, storageDirectory: _dir);

        MicrosoftAuthenticationException error = await Assert.ThrowsAsync<MicrosoftAuthenticationException>(
            () => handle.ExchangeForMinecraftAccountAsync("ms-access", "refresh"));

        Assert.Contains("Minecraft 所有权验证失败（HTTP 503）", error.Message);
        Assert.DoesNotContain("尚未购买", error.Message);
        Assert.DoesNotContain("已拥有", error.Message);
        Assert.Equal(3, handler.Requests.Count(request => request.Url == EntitlementsUrl));
        Assert.DoesNotContain(handler.Requests, request => request.Url is ProfileUrl or LicenseUrl);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Ownership_rejected_minecraft_token_is_not_retried_or_reported_as_not_purchased(HttpStatusCode status)
    {
        var handler = ConfigureExchangeStages(new ScriptedHandler());
        handler.Respond(EntitlementsUrl, _ => Json(new { error = "unauthorized" }, status));
        using var http = new HttpClient(handler);
        var handle = new MinecraftTokenHandle(httpClient: http, storageDirectory: _dir);

        MicrosoftAuthenticationException error = await Assert.ThrowsAsync<MicrosoftAuthenticationException>(
            () => handle.ExchangeForMinecraftAccountAsync("ms-access", "refresh"));

        Assert.Contains($"Minecraft 所有权验证失败（HTTP {(int)status}）", error.Message);
        Assert.Contains("Minecraft 访问令牌无效或已过期，请重新登录", error.Message);
        Assert.DoesNotContain("尚未购买", error.Message);
        Assert.Single(handler.Requests, request => request.Url == EntitlementsUrl);
        Assert.DoesNotContain(handler.Requests, request => request.Url is ProfileUrl or LicenseUrl);
    }

    [Fact]
    public async Task Ownership_repeated_transport_and_timeout_failures_are_wrapped_without_calling_profile_or_license()
    {
        (string Expected, Exception Failure)[] cases =
        [
            ("无法验证 Minecraft 所有权：连接 Microsoft 服务失败", new HttpRequestException("connection reset")),
            ("Minecraft 所有权验证超时：连接 Microsoft 服务超时", new TaskCanceledException("simulated timeout", new TimeoutException())),
        ];
        foreach ((string expected, Exception failure) in cases)
        {
            var handler = ConfigureExchangeStages(new ScriptedHandler());
            handler.Respond(EntitlementsUrl, _ => throw failure);
            using var http = new HttpClient(handler);
            var handle = new MinecraftTokenHandle(httpClient: http, storageDirectory: _dir);

            MicrosoftAuthenticationException error = await Assert.ThrowsAsync<MicrosoftAuthenticationException>(
                () => handle.ExchangeForMinecraftAccountAsync("ms-access", "refresh"));

            Assert.Contains(expected, error.Message);
            Assert.Contains("请检查网络后重试", error.Message);
            Assert.DoesNotContain("尚未购买", error.Message);
            Assert.Same(failure, error.InnerException);
            Assert.Equal(3, handler.Requests.Count(request => request.Url == EntitlementsUrl));
            Assert.DoesNotContain(handler.Requests, request => request.Url is ProfileUrl or LicenseUrl);
        }
    }

    [Fact]
    public async Task Missing_profile_with_java_license_reports_owned_account_without_character()
    {
        (MicrosoftAuthenticationException error, ScriptedHandler handler) = await RunMissingProfileAsync(
            _ => Json(new { items = new[] { new { name = "game_minecraft_bedrock" }, new { name = "game_minecraft" } } }));

        Assert.Contains("已拥有 Minecraft（Java 版）", error.Message);
        Assert.Contains("尚未创建游戏档案", error.Message);
        Assert.Contains("请先创建角色后再登录", error.Message);
        Assert.DoesNotContain("尚未购买", error.Message);
        CapturedRequest license = Assert.Single(handler.Requests, request => request.Url == LicenseUrl);
        Assert.Equal("GET", license.Method);
        Assert.Equal("Bearer " + MinecraftToken, license.Authorization);
        Assert.Equal("application/json", license.Accept);
        Assert.Equal(string.Empty, license.Body);
        Assert.Single(handler.Requests, request => request.Url == EntitlementsUrl);
        Assert.Single(handler.Requests, request => request.Url == ProfileUrl);
    }

    [Theory]
    [InlineData(@"{""items"":[{""name"":""game_minecraft_bedrock""}]}")]
    [InlineData("{}")]
    public async Task Missing_profile_without_java_license_remains_not_purchased(string licenseBody)
    {
        (MicrosoftAuthenticationException error, ScriptedHandler handler) = await RunMissingProfileAsync(
            _ => Json(licenseBody));

        Assert.Contains("尚未购买 Minecraft（Java 版）", error.Message);
        Assert.DoesNotContain("已拥有", error.Message);
        Assert.DoesNotContain("尚未创建游戏档案", error.Message);
        Assert.Single(handler.Requests, request => request.Url == LicenseUrl);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Missing_profile_license_http_failure_is_not_reported_as_not_purchased_or_owned(HttpStatusCode status)
    {
        (MicrosoftAuthenticationException error, ScriptedHandler handler) = await RunMissingProfileAsync(
            _ => Json(new { error = "license check failed" }, status));

        Assert.Contains($"无法确认 Minecraft 所有权（HTTP {(int)status}）", error.Message);
        Assert.DoesNotContain("尚未购买", error.Message);
        Assert.DoesNotContain("已拥有", error.Message);
        Assert.Null(error.InnerException);
        // 许可证诊断是只读的登录后查询，不额外重试或回退成“未购买”。
        Assert.Single(handler.Requests, request => request.Url == LicenseUrl);
    }

    [Fact]
    public async Task Missing_profile_with_malformed_license_response_is_not_reported_as_not_purchased()
    {
        (MicrosoftAuthenticationException error, ScriptedHandler handler) = await RunMissingProfileAsync(
            _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{not-json", Encoding.UTF8, "application/json"),
            });

        Assert.Contains("无法确认 Minecraft 所有权", error.Message);
        Assert.Contains("许可证响应格式不正确", error.Message);
        Assert.DoesNotContain("尚未购买", error.Message);
        Assert.DoesNotContain("尚未创建游戏档案", error.Message);
        Assert.Single(handler.Requests, request => request.Url == LicenseUrl);
    }

    [Fact]
    public async Task Missing_profile_license_network_and_timeout_failures_are_explained_without_guessing_ownership()
    {
        (Exception Failure, string Expected)[] cases =
        [
            (new HttpRequestException("connection reset"), "无法确认 Minecraft 所有权：连接 Microsoft 服务失败"),
            (new TaskCanceledException("simulated timeout", new TimeoutException()), "无法确认 Minecraft 所有权：查询许可证超时"),
        ];
        foreach ((Exception failure, string expected) in cases)
        {
            (MicrosoftAuthenticationException error, ScriptedHandler handler) = await RunMissingProfileAsync(_ => throw failure);

            Assert.Contains(expected, error.Message);
            Assert.Contains("请检查网络后重试", error.Message);
            Assert.DoesNotContain("尚未购买", error.Message);
            Assert.DoesNotContain("已拥有", error.Message);
            Assert.Same(failure, error.InnerException);
            Assert.Single(handler.Requests, request => request.Url == LicenseUrl);
        }
    }

    [Fact]
    public async Task Validation_of_unexpired_access_token_checks_profile_and_returns_an_independent_clone()
    {
        var handler = new ScriptedHandler().Respond(ProfileUrl,
            _ => Json(new { id = "069a79f444e9c726a5befca90e38aaf5", name = "TestPlayer" }));
        using var http = new HttpClient(handler);
        var handle = new MinecraftTokenHandle(httpClient: http, storageDirectory: _dir);
        MicrosoftAccount cached = FreshAccount();

        MicrosoftAccount validated = await handle.ValidateAsync(cached);

        Assert.NotSame(cached, validated);
        Assert.Equal(cached.Username, validated.Username);
        Assert.Equal(cached.Uuid, validated.Uuid);
        Assert.Equal(cached.AccessToken, validated.AccessToken);
        Assert.Equal(cached.RefreshToken, validated.RefreshToken);
        Assert.Equal(cached.XboxUserId, validated.XboxUserId);
        Assert.Equal(cached.ExpiresAt, validated.ExpiresAt);
        CapturedRequest request = Assert.Single(handler.Requests);
        Assert.Equal("GET", request.Method);
        Assert.Equal(ProfileUrl, request.Url);
        Assert.Equal("Bearer fresh-access-token", request.Authorization);
        Assert.Equal("application/json", request.Accept);
        Assert.Equal(string.Empty, request.Body);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task Validation_server_rejection_refreshes_and_verifies_ownership_before_returning(HttpStatusCode rejection)
    {
        var handler = ConfigureExchangeStages(new ScriptedHandler());
        handler.Respond(TokenUrl, _ => Json(new { access_token = NewMsAccess, refresh_token = RotatedRefresh, expires_in = 3600 }));
        handler.Respond(ProfileUrl,
            _ => Json(new { error = "invalid_token" }, rejection),
            _ => Json(new { id = "069a79f444e9c726a5befca90e38aaf5", name = "TestPlayer" }));
        using var http = new HttpClient(handler);
        var handle = new MinecraftTokenHandle(
            clientId: TestClientId, httpClient: http, crypto: new MinecraftTokenCrypto(_dir), storageDirectory: _dir);
        MicrosoftAccount cached = FreshAccount();

        MicrosoftAccount validated = await handle.ValidateAsync(cached);

        Assert.Equal(MinecraftToken, validated.AccessToken);
        Assert.Equal(RotatedRefresh, validated.RefreshToken);
        Assert.Equal("TestPlayer", validated.Username);
        Assert.NotEqual(cached.ExpiresAt, validated.ExpiresAt);
        Assert.Equal("fresh-access-token", cached.AccessToken);
        Assert.Equal(
            new[] { ProfileUrl, TokenUrl, XboxUrl, XstsUrl, MinecraftLoginUrl, EntitlementsUrl, ProfileUrl },
            handler.Requests.Select(request => request.Url).ToArray());
        Assert.Equal("Bearer fresh-access-token", handler.Requests[0].Authorization);
        Assert.Equal("Bearer " + MinecraftToken, handler.Requests[^1].Authorization);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task Validation_outage_is_bounded_to_three_attempts_and_marked_transient_for_cached_session(HttpStatusCode status)
    {
        var handler = new ScriptedHandler().Respond(ProfileUrl,
            _ => Json(new { error = "temporarily unavailable" }, status, TimeSpan.FromMilliseconds(1)));
        using var http = new HttpClient(handler);
        var handle = new MinecraftTokenHandle(httpClient: http, storageDirectory: _dir);
        MicrosoftAccount cached = FreshAccount();

        MicrosoftAuthenticationException error = await Assert.ThrowsAsync<MicrosoftAuthenticationException>(
            () => handle.ValidateAsync(cached));

        Assert.True(error.IsTransient);
        Assert.Contains($"验证 Minecraft 登录状态失败（HTTP {(int)status}）", error.Message);
        Assert.Equal(3, handler.Requests.Count);
        Assert.All(handler.Requests, request =>
        {
            Assert.Equal(ProfileUrl, request.Url);
            Assert.Equal("GET", request.Method);
            Assert.Equal("Bearer fresh-access-token", request.Authorization);
        });
        Assert.Equal(3, handler.Requests.Select(request => request.Identity).Distinct().Count());
        Assert.Equal("old-refresh-token", cached.RefreshToken);
        Assert.Equal("fresh-access-token", cached.AccessToken);
    }

    [Fact]
    public async Task Validation_network_and_timeout_failures_are_retried_then_marked_transient_without_refreshing()
    {
        (Exception Failure, string Expected)[] cases =
        [
            (new HttpRequestException("connection reset"), "无法验证 Minecraft 登录状态：连接 Microsoft 服务失败"),
            (new TaskCanceledException("simulated HttpClient timeout", new TimeoutException()), "验证 Minecraft 登录状态超时"),
        ];
        foreach ((Exception failure, string expected) in cases)
        {
            var handler = new ScriptedHandler().Respond(ProfileUrl, _ => throw failure);
            using var http = new HttpClient(handler);
            var handle = new MinecraftTokenHandle(httpClient: http, storageDirectory: _dir);
            MicrosoftAccount cached = FreshAccount();

            MicrosoftAuthenticationException error = await Assert.ThrowsAsync<MicrosoftAuthenticationException>(
                () => handle.ValidateAsync(cached));

            Assert.True(error.IsTransient);
            Assert.Contains(expected, error.Message);
            Assert.DoesNotContain("fresh-access-token", error.Message);
            Assert.Same(failure, error.InnerException);
            Assert.Equal(3, handler.Requests.Count);
            Assert.All(handler.Requests, request => Assert.Equal(ProfileUrl, request.Url));
            Assert.Equal(3, handler.Requests.Select(request => request.Identity).Distinct().Count());
        }
    }

    [Fact]
    public async Task Validation_caller_cancellation_is_not_wrapped_or_marked_transient()
    {
        var handler = new ScriptedHandler().Respond(ProfileUrl,
            _ => Json(new { id = "069a79f444e9c726a5befca90e38aaf5", name = "TestPlayer" }));
        using var http = new HttpClient(handler);
        var handle = new MinecraftTokenHandle(httpClient: http, storageDirectory: _dir);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        OperationCanceledException error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => handle.ValidateAsync(FreshAccount(), cts.Token));

        Assert.IsNotType<MicrosoftAuthenticationException>(error);
        Assert.Equal(cts.Token, error.CancellationToken);
        Assert.All(handler.Requests, request => Assert.Equal(ProfileUrl, request.Url));
    }

    [Fact]
    public async Task Validation_with_expired_clock_or_missing_access_token_refreshes_without_probing_profile_first()
    {
        MicrosoftAccount[] invalid =
        [
            new()
            {
                Username = "TestPlayer", Uuid = "069a79f444e9c726a5befca90e38aaf5",
                AccessToken = "fresh-access-token", RefreshToken = "old-refresh-token", ClientId = TestClientId, ExpiresAt = default,
            },
            FreshAccount(),
        ];
        invalid[1].AccessToken = " ";
        foreach (MicrosoftAccount cached in invalid)
        {
            var handler = ConfigureExchangeStages(new ScriptedHandler());
            handler.Respond(TokenUrl, _ => Json(new { access_token = NewMsAccess, refresh_token = RotatedRefresh, expires_in = 3600 }));
            using var http = new HttpClient(handler);
            var handle = new MinecraftTokenHandle(
                clientId: TestClientId, httpClient: http, crypto: new MinecraftTokenCrypto(_dir), storageDirectory: _dir);

            MicrosoftAccount validated = await handle.ValidateAsync(cached);

            Assert.Equal(MinecraftToken, validated.AccessToken);
            Assert.Equal(RotatedRefresh, validated.RefreshToken);
            Assert.Equal(
                new[] { TokenUrl, XboxUrl, XstsUrl, MinecraftLoginUrl, EntitlementsUrl, ProfileUrl },
                handler.Requests.Select(request => request.Url).ToArray());
        }
    }

    private async Task<(MicrosoftAuthenticationException Error, ScriptedHandler Handler)> RunMissingProfileAsync(
        Func<HttpRequestMessage, HttpResponseMessage> licenseResponse)
    {
        var handler = ConfigureExchangeStages(new ScriptedHandler());
        handler.Respond(ProfileUrl, _ => new HttpResponseMessage(HttpStatusCode.NotFound));
        handler.Respond(LicenseUrl, licenseResponse);
        using var http = new HttpClient(handler);
        var handle = new MinecraftTokenHandle(httpClient: http, storageDirectory: _dir);
        MicrosoftAuthenticationException error = await Assert.ThrowsAsync<MicrosoftAuthenticationException>(
            () => handle.ExchangeForMinecraftAccountAsync("ms-access", "refresh"));
        return (error, handler);
    }

    private static ScriptedHandler ConfigureExchangeStages(ScriptedHandler handler) => handler
        .Respond(XboxUrl, _ => Json(new { Token = "xbl-token", DisplayClaims = new { xui = new[] { new { uhs = "user-hash-1" } } } }))
        .Respond(XstsUrl, _ => Json(new { Token = "xsts-token", DisplayClaims = new { xui = new[] { new { xid = "xuid-123", uhs = "user-hash-1" } } } }))
        .Respond(MinecraftLoginUrl, _ => Json(new { access_token = MinecraftToken, expires_in = 86400 }))
        .Respond(EntitlementsUrl, _ => Json(new { items = new[] { new { name = "game_minecraft" } } }))
        .Respond(ProfileUrl, _ => Json(new { id = "069a79f444e9c726a5befca90e38aaf5", name = "TestPlayer" }));

    private static MicrosoftAccount FreshAccount() => new()
    {
        Username = "TestPlayer",
        Uuid = "069a79f444e9c726a5befca90e38aaf5",
        AccessToken = "fresh-access-token",
        RefreshToken = "old-refresh-token",
        ClientId = TestClientId,
        XboxUserId = "xuid-cached",
        ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
    };

    private static MicrosoftAccount ExpiredAccount() => new()
    {
        Username = "TestPlayer",
        Uuid = "069a79f444e9c726a5befca90e38aaf5",
        AccessToken = "old-access-token",
        RefreshToken = "old-refresh-token",
        ClientId = TestClientId,
        ExpiresAt = DateTimeOffset.UtcNow.AddHours(-1),
    };

    private static HttpResponseMessage Json(object payload, HttpStatusCode status = HttpStatusCode.OK, TimeSpan? retryAfter = null) =>
        Json(JsonSerializer.Serialize(payload), status, retryAfter);

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK, TimeSpan? retryAfter = null)
    {
        var response = new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        if (retryAfter is { } delay) response.Headers.RetryAfter = new RetryConditionHeaderValue(delay);
        return response;
    }

    private static HttpResponseMessage Status(HttpStatusCode status, TimeSpan retryAfter) =>
        Json(new { error = "transient" }, status, retryAfter);

    private static Dictionary<string, string> ParseForm(string body)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string pair in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int index = pair.IndexOf('=');
            string key = index < 0 ? pair : pair[..index];
            string value = index < 0 ? string.Empty : pair[(index + 1)..];
            result[Uri.UnescapeDataString(key)] = Uri.UnescapeDataString(value.Replace('+', ' '));
        }
        return result;
    }

    private sealed record CapturedRequest(
        string Method,
        string Url,
        string Authorization,
        string Accept,
        string ContentType,
        string Body,
        HttpRequestMessage Identity);

    /// <summary>每个地址按顺序取应答；最后一次应答会持续复用，方便断言耗尽重试后的最终结果。</summary>
    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, Queue<Func<HttpRequestMessage, HttpResponseMessage>>> _scripts = new(StringComparer.Ordinal);
        private readonly object _gate = new();
        private readonly List<CapturedRequest> _requests = [];

        public IReadOnlyList<CapturedRequest> Requests
        {
            get
            {
                lock (_gate) return _requests.ToArray();
            }
        }

        public ScriptedHandler Respond(string url, params Func<HttpRequestMessage, HttpResponseMessage>[] responses)
        {
            if (responses.Length == 0) throw new ArgumentException("At least one response is required.", nameof(responses));
            _scripts[url] = new Queue<Func<HttpRequestMessage, HttpResponseMessage>>(responses);
            return this;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string url = request.RequestUri!.AbsoluteUri;
            string body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            string contentType = request.Content?.Headers.ContentType?.MediaType ?? string.Empty;
            lock (_gate)
            {
                _requests.Add(new CapturedRequest(
                    request.Method.Method, url,
                    request.Headers.Authorization?.ToString() ?? string.Empty,
                    string.Join(",", request.Headers.Accept.Select(value => value.MediaType)),
                    contentType, body, request));
            }
            if (!_scripts.TryGetValue(url, out Queue<Func<HttpRequestMessage, HttpResponseMessage>>? responses) || responses.Count == 0)
            {
                throw new InvalidOperationException("unexpected request " + url);
            }
            Func<HttpRequestMessage, HttpResponseMessage> responder = responses.Count == 1 ? responses.Peek() : responses.Dequeue();
            return responder(request);
        }
    }
}
