using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MofuCore.Account;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 浏览器登录（Microsoft 正版）全链路离线回归：真实 loopback 回调服务器只监听 127.0.0.1，
/// 所有 Microsoft / Xbox / Minecraft 请求都由假 HttpMessageHandler 应答，不发出任何外网请求。
/// 覆盖 PKCE(S256) + state 校验、auth-code 换令牌、Xbox Live → XSTS → Minecraft → profile 成功链路、
/// 账户加密落库，以及 state 不匹配 / 超时 / 调用方取消 / HTTP 超时 / 各家错误响应 / 401 刷新。
/// </summary>
public sealed class BrowserLoginFlowTests : IDisposable
{
    private const string TestClientId = "test-client";
    private const string AuthorizeBase = "https://login.microsoftonline.com/consumers/oauth2/v2.0/authorize";
    private const string TokenUrl = "https://login.microsoftonline.com/consumers/oauth2/v2.0/token";
    private const string XboxUrl = "https://user.auth.xboxlive.com/user/authenticate";
    private const string XstsUrl = "https://xsts.auth.xboxlive.com/xsts/authorize";
    private const string MinecraftLoginUrl = "https://api.minecraftservices.com/authentication/login_with_xbox";
    private const string EntitlementsUrl = "https://api.minecraftservices.com/entitlements/mcstore";
    private const string LicenseUrl = "https://api.minecraftservices.com/entitlements/license";
    private const string ProfileUrl = "https://api.minecraftservices.com/minecraft/profile";

    private const string MsAccessToken = "ms-access-secret";
    private const string RefreshToken = "refresh-secret";
    private const string XboxToken = "xbl-token-value";
    private const string XstsToken = "xsts-token-value";
    private const string UserHash = "user-hash-1";
    private const string Xuid = "xuid-123";
    private const string MinecraftToken = "mc-access-secret";
    private const string ProfileId = "069a79f4-44e9-c726-a5be-fca90e38aaf5";
    private const string ProfileName = "TestPlayer";
    private const string AuthCode = "auth-code-1";

    private readonly string _dir = Path.Combine(
        AppContext.BaseDirectory, "test-data", "browser-login-" + Guid.NewGuid().ToString("N"));

    public BrowserLoginFlowTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // ── 成功链路 ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Browser_login_runs_pkce_state_full_exchange_and_persists_encrypted_account()
    {
        var handler = new RoutingHandler((_, _) => null);
        using var http = new HttpClient(handler);
        var progress = new RecordingProgress<LoginStep>();
        Dictionary<string, string>? authorize = null;
        HttpStatusCode callbackStatus = 0;
        string callbackBody = string.Empty;

        async Task OpenAsync(string authorizeUrl)
        {
            Uri parsed = new(authorizeUrl);
            Assert.Equal(AuthorizeBase, parsed.GetLeftPart(UriPartial.Path));
            authorize = ParseQuery(parsed.Query);
            (callbackStatus, callbackBody) = await SendCallbackAsync(
                authorize["redirect_uri"], AuthCode, authorize["state"]).ConfigureAwait(false);
        }

        DateTimeOffset before = DateTimeOffset.UtcNow;
        MicrosoftAccount account = await MinecraftTokenHandle.StartBrowserLoginAsync(
            openLoginPage: OpenAsync,
            onStep: progress,
            cancellationToken: CancellationToken.None,
            httpClient: http,
            storageDirectory: _dir,
            clientId: TestClientId,
            browserLoginTimeout: TimeSpan.FromSeconds(30));
        DateTimeOffset after = DateTimeOffset.UtcNow;

        // 1) 授权页 URL：PKCE S256 + 不可预测 state + loopback redirect_uri。
        Assert.NotNull(authorize);
        Assert.Equal(TestClientId, authorize!["client_id"]);
        Assert.Equal("code", authorize["response_type"]);
        Assert.Equal("XboxLive.signin offline_access", authorize["scope"]);
        Assert.Equal("S256", authorize["code_challenge_method"]);
        Assert.Equal("select_account", authorize["prompt"]);
        Assert.Equal("http://localhost:" + new Uri(authorize["redirect_uri"]).Port + "/callback", authorize["redirect_uri"]);
        Assert.False(string.IsNullOrWhiteSpace(authorize["state"]));
        Assert.False(string.IsNullOrWhiteSpace(authorize["code_challenge"]));
        Assert.NotEqual(authorize["state"], authorize["code_challenge"]);

        // 2) 浏览器侧真实 loopback 回调：200「登录已完成」。
        Assert.Equal(HttpStatusCode.OK, callbackStatus);
        Assert.Contains("登录已完成", callbackBody);

        // 3) 恰好六段请求且顺序固定：token → Xbox → XSTS → Minecraft login → mcstore → profile。
        Assert.Equal(
            new[]
            {
                ("POST", TokenUrl), ("POST", XboxUrl), ("POST", XstsUrl),
                ("POST", MinecraftLoginUrl), ("GET", EntitlementsUrl), ("GET", ProfileUrl),
            },
            handler.Requests.Select(request => (request.Method, request.Url)).ToArray());

        // 4) auth-code 换令牌：grant_type / code / redirect_uri 回传，PKCE verifier 的 SHA256 必须等于 authorize 的 challenge。
        CapturedRequest token = handler.Requests[0];
        Dictionary<string, string> tokenForm = ParseForm(token.Body);
        Assert.Equal("authorization_code", tokenForm["grant_type"]);
        Assert.Equal(TestClientId, tokenForm["client_id"]);
        Assert.Equal(AuthCode, tokenForm["code"]);
        Assert.Equal(authorize["redirect_uri"], tokenForm["redirect_uri"]);
        Assert.Equal("XboxLive.signin offline_access", tokenForm["scope"]);
        string verifier = tokenForm["code_verifier"];
        Assert.True(verifier.Length >= 43, "PKCE verifier 长度不足 RFC 7636 下限");
        string challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert.Equal(authorize["code_challenge"], challenge);

        // 5) Xbox Live：PascalCase 载荷、契约版本头、RpsTicket 带 d= 前缀。
        CapturedRequest xbox = handler.Requests[1];
        Assert.Equal("application/json", xbox.Headers["Accept"]);
        Assert.Equal("1", xbox.Headers["x-xbl-contract-version"]);
        Assert.StartsWith("application/json", xbox.Headers["Content-Type"]);
        using (JsonDocument document = JsonDocument.Parse(xbox.Body))
        {
            JsonElement root = document.RootElement;
            Assert.Equal("http://auth.xboxlive.com", root.GetProperty("RelyingParty").GetString());
            Assert.Equal("JWT", root.GetProperty("TokenType").GetString());
            JsonElement properties = root.GetProperty("Properties");
            Assert.Equal("RPS", properties.GetProperty("AuthMethod").GetString());
            Assert.Equal("user.auth.xboxlive.com", properties.GetProperty("SiteName").GetString());
            Assert.Equal("d=" + MsAccessToken, properties.GetProperty("RpsTicket").GetString());
        }

        // 6) XSTS：RETAIL 沙箱、用户令牌为上一段 Xbox 令牌、带契约版本头。
        CapturedRequest xsts = handler.Requests[2];
        Assert.Equal("1", xsts.Headers["x-xbl-contract-version"]);
        using (JsonDocument document = JsonDocument.Parse(xsts.Body))
        {
            JsonElement root = document.RootElement;
            Assert.Equal("rp://api.minecraftservices.com/", root.GetProperty("RelyingParty").GetString());
            Assert.Equal("JWT", root.GetProperty("TokenType").GetString());
            JsonElement properties = root.GetProperty("Properties");
            Assert.Equal("RETAIL", properties.GetProperty("SandboxId").GetString());
            Assert.Equal(XboxToken, properties.GetProperty("UserTokens")[0].GetString());
        }

        // 7) Minecraft 登录：XBL3.0 x=<uhs>;<xsts>，得到 MC 访问令牌。
        CapturedRequest minecraftLogin = handler.Requests[3];
        using (JsonDocument document = JsonDocument.Parse(minecraftLogin.Body))
        {
            Assert.Equal("XBL3.0 x=" + UserHash + ";" + XstsToken,
                document.RootElement.GetProperty("identityToken").GetString());
        }

        // 8) mcstore：登录后先验证游戏所有权；Bearer 使用 Minecraft 访问令牌（不是 Microsoft 令牌）。
        CapturedRequest entitlements = handler.Requests[4];
        Assert.Equal("Bearer " + MinecraftToken, entitlements.Authorization);
        Assert.Equal("application/json", entitlements.Headers["Accept"]);
        Assert.Equal(string.Empty, entitlements.Body);
        Assert.DoesNotContain(MsAccessToken, entitlements.Authorization);

        // 9) profile：同样使用 Minecraft 访问令牌。
        CapturedRequest profile = handler.Requests[5];
        Assert.Equal("Bearer " + MinecraftToken, profile.Authorization);
        Assert.DoesNotContain(MsAccessToken, profile.Authorization);

        // 10) 返回的账号字段：档案名/UUID、MC 令牌、refresh token、XSTS xuid、client id、过期时间。
        Assert.Equal(ProfileName, account.Username);
        Assert.Equal("069a79f444e9c726a5befca90e38aaf5", account.Uuid);
        Assert.Equal(MinecraftToken, account.AccessToken);
        Assert.Equal(RefreshToken, account.RefreshToken);
        Assert.Equal(Xuid, account.XboxUserId);
        Assert.Equal(TestClientId, account.ClientId);
        Assert.InRange(account.ExpiresAt, before.AddSeconds(86400).AddSeconds(-5), after.AddSeconds(86400).AddSeconds(5));

        // 11) 进度回调序列完整且只到一次 Done。
        Assert.Equal(
            new[]
            {
                LoginStep.Authorized, LoginStep.MicrosoftToken, LoginStep.XboxLive,
                LoginStep.Xsts, LoginStep.Minecraft, LoginStep.Done,
            },
            progress.Values.ToArray());

        // 12) 凭据真正落进隔离 vault，且磁盘文件是密文（不泄漏令牌 / 用户名明文）。
        IReadOnlyList<MicrosoftAccount> stored = new MinecraftTokenHandle(storageDirectory: _dir).LoadMicrosoftAccounts();
        MicrosoftAccount saved = Assert.Single(stored);
        Assert.Equal(ProfileName, saved.Username);
        Assert.Equal("069a79f444e9c726a5befca90e38aaf5", saved.Uuid);
        Assert.Equal(MinecraftToken, saved.AccessToken);
        Assert.Equal(RefreshToken, saved.RefreshToken);
        Assert.Equal(Xuid, saved.XboxUserId);
        Assert.Equal(TestClientId, saved.ClientId);
        string onDisk = File.ReadAllText(Path.Combine(_dir, "accounts.token"));
        Assert.StartsWith(MinecraftTokenCrypto.EncryptedPrefix, onDisk);
        Assert.DoesNotContain(MinecraftToken, onDisk);
        Assert.DoesNotContain(MsAccessToken, onDisk);
        Assert.DoesNotContain(RefreshToken, onDisk);
        Assert.DoesNotContain(ProfileName, onDisk);
        Assert.DoesNotContain(AuthCode, onDisk);
    }

    // ── state / Host 校验 ─────────────────────────────────────────────────────

    [Fact]
    public async Task Browser_login_rejects_wrong_state_callback_then_accepts_valid_callback()
    {
        var handler = new RoutingHandler((_, _) => null);
        using var http = new HttpClient(handler);
        HttpStatusCode wrongStatus = 0;
        string wrongBody = string.Empty;
        int requestsAfterWrongCallback = -1;
        HttpStatusCode okStatus = 0;
        string okBody = string.Empty;

        async Task OpenAsync(string authorizeUrl)
        {
            Dictionary<string, string> authorize = ParseQuery(new Uri(authorizeUrl).Query);
            string redirectUri = authorize["redirect_uri"];
            // 伪造回调：state 不匹配，即使带了 code 也必须被回绝，且不得触发换令牌。
            (wrongStatus, wrongBody) = await SendCallbackAsync(redirectUri, "attacker-code", "wrong-state").ConfigureAwait(false);
            requestsAfterWrongCallback = handler.Requests.Count;
            (okStatus, okBody) = await SendCallbackAsync(redirectUri, AuthCode, authorize["state"]).ConfigureAwait(false);
        }

        MicrosoftAccount account = await MinecraftTokenHandle.StartBrowserLoginAsync(
            openLoginPage: OpenAsync, onStep: null, cancellationToken: CancellationToken.None,
            httpClient: http, storageDirectory: _dir, clientId: TestClientId,
            browserLoginTimeout: TimeSpan.FromSeconds(30));

        Assert.Equal(HttpStatusCode.BadRequest, wrongStatus);
        Assert.Contains("state 校验失败", wrongBody);
        Assert.Equal(0, requestsAfterWrongCallback);
        Assert.Equal(HttpStatusCode.OK, okStatus);
        Assert.Contains("登录已完成", okBody);
        Assert.Equal(ProfileName, account.Username);

        // 唯一一次换令牌必须用合法回调的 code，绝不能使用伪造回调里的 attacker-code。
        CapturedRequest token = Assert.Single(handler.Requests, request => request.Url == TokenUrl);
        Dictionary<string, string> form = ParseForm(token.Body);
        Assert.Equal(AuthCode, form["code"]);
        Assert.DoesNotContain("attacker-code", handler.Requests.Select(request => request.Body));
    }

    [Fact]
    public async Task Browser_login_with_only_wrong_state_callback_keeps_waiting_until_caller_cancels()
    {
        var handler = new RoutingHandler((_, _) => null);
        using var http = new HttpClient(handler);
        using var cts = new CancellationTokenSource();
        HttpStatusCode wrongStatus = 0;

        async Task OpenAsync(string authorizeUrl)
        {
            Dictionary<string, string> authorize = ParseQuery(new Uri(authorizeUrl).Query);
            (wrongStatus, _) = await SendCallbackAsync(authorize["redirect_uri"], "attacker-code", "wrong-state").ConfigureAwait(false);
            // 伪造回调没有让登录完成：等待仍在继续，直到调用方取消。
            cts.Cancel();
        }

        Exception? error = await Record.ExceptionAsync(() => MinecraftTokenHandle.StartBrowserLoginAsync(
            openLoginPage: OpenAsync, onStep: null, cancellationToken: cts.Token,
            httpClient: http, storageDirectory: _dir, clientId: TestClientId,
            browserLoginTimeout: TimeSpan.FromSeconds(30)));

        Assert.Equal(HttpStatusCode.BadRequest, wrongStatus);
        Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.IsNotType<MicrosoftAuthenticationException>(error);
        Assert.Empty(handler.Requests);
        Assert.Empty(new MinecraftTokenHandle(storageDirectory: _dir).LoadMicrosoftAccounts());
    }

    [Fact]
    public async Task Browser_login_rejects_loopback_callback_with_non_loopback_host_header()
    {
        var handler = new RoutingHandler((_, _) => null);
        using var http = new HttpClient(handler);
        HttpStatusCode evilStatus = 0;
        string evilBody = string.Empty;
        HttpStatusCode okStatus = 0;

        async Task OpenAsync(string authorizeUrl)
        {
            Dictionary<string, string> authorize = ParseQuery(new Uri(authorizeUrl).Query);
            string callbackUrl = authorize["redirect_uri"] + "?code=" + Uri.EscapeDataString(AuthCode) +
                                 "&state=" + Uri.EscapeDataString(authorize["state"]);
            using var browser = new HttpClient();
            using (var request = new HttpRequestMessage(HttpMethod.Get, callbackUrl))
            {
                // 模拟 DNS rebinding / 跨站页面：TCP 连到回环端口，但 Host 头不是回环地址。
                request.Headers.Host = "evil.example:" + new Uri(callbackUrl).Port;
                using HttpResponseMessage evilResponse = await browser.SendAsync(request).ConfigureAwait(false);
                evilStatus = evilResponse.StatusCode;
                evilBody = await evilResponse.Content.ReadAsStringAsync().ConfigureAwait(false);
            }

            using HttpResponseMessage okResponse = await browser.GetAsync(callbackUrl).ConfigureAwait(false);
            okStatus = okResponse.StatusCode;
        }

        MicrosoftAccount account = await MinecraftTokenHandle.StartBrowserLoginAsync(
            openLoginPage: OpenAsync, onStep: null, cancellationToken: CancellationToken.None,
            httpClient: http, storageDirectory: _dir, clientId: TestClientId,
            browserLoginTimeout: TimeSpan.FromSeconds(30));

        Assert.Equal(HttpStatusCode.BadRequest, evilStatus);
        Assert.Contains("请求被拒绝", evilBody);
        Assert.Equal(HttpStatusCode.OK, okStatus);
        Assert.Equal(ProfileName, account.Username);
        Assert.Single(handler.Requests, request => request.Url == TokenUrl);
    }

    [Fact]
    public async Task Browser_login_rejects_authorization_denied_callback_without_exchanging_code()
    {
        var handler = new RoutingHandler((_, _) => null);
        using var http = new HttpClient(handler);
        HttpStatusCode callbackStatus = 0;
        string callbackBody = string.Empty;

        async Task OpenAsync(string authorizeUrl)
        {
            Dictionary<string, string> authorize = ParseQuery(new Uri(authorizeUrl).Query);
            string callbackUrl = authorize["redirect_uri"] + "?error=access_denied&error_description=" +
                                 Uri.EscapeDataString("user denied") + "&state=" + Uri.EscapeDataString(authorize["state"]);
            using var browser = new HttpClient();
            using HttpResponseMessage response = await browser.GetAsync(callbackUrl).ConfigureAwait(false);
            callbackStatus = response.StatusCode;
            callbackBody = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        }

        MicrosoftAuthenticationException error = await Assert.ThrowsAsync<MicrosoftAuthenticationException>(
            () => MinecraftTokenHandle.StartBrowserLoginAsync(
                openLoginPage: OpenAsync, onStep: null, cancellationToken: CancellationToken.None,
                httpClient: http, storageDirectory: _dir, clientId: TestClientId,
                browserLoginTimeout: TimeSpan.FromSeconds(30)));

        Assert.Equal(HttpStatusCode.OK, callbackStatus);
        Assert.Contains("登录未完成", callbackBody);
        // 浏览器回调的 OAuth error 码原样透传；文案按 access_denied 映射为可读提示。
        Assert.Equal("access_denied", error.ErrorCode);
        Assert.Contains("拒绝了授权", error.Message);
        Assert.Empty(handler.Requests);
        Assert.Empty(new MinecraftTokenHandle(storageDirectory: _dir).LoadMicrosoftAccounts());
    }

    // ── 超时 / 取消 / 传输异常 ────────────────────────────────────────────────

    [Fact]
    public async Task Browser_login_timeout_without_callback_is_reported_as_authentication_error()
    {
        var handler = new RoutingHandler((_, _) => null);
        using var http = new HttpClient(handler);

        MicrosoftAuthenticationException error = await Assert.ThrowsAsync<MicrosoftAuthenticationException>(
            () => MinecraftTokenHandle.StartBrowserLoginAsync(
                openLoginPage: _ => Task.CompletedTask, onStep: null, cancellationToken: CancellationToken.None,
                httpClient: http, storageDirectory: _dir, clientId: TestClientId,
                browserLoginTimeout: TimeSpan.FromMilliseconds(250)));

        Assert.Equal("browser_login_timeout", error.ErrorCode);
        Assert.Contains("登录超时", error.Message);
        Assert.Empty(handler.Requests);
        Assert.Empty(new MinecraftTokenHandle(storageDirectory: _dir).LoadMicrosoftAccounts());
    }

    [Fact]
    public async Task Browser_login_caller_cancellation_propagates_as_operation_canceled_and_saves_nothing()
    {
        var handler = new RoutingHandler((_, _) => null);
        using var http = new HttpClient(handler);
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(150);

        Exception? error = await Record.ExceptionAsync(() => MinecraftTokenHandle.StartBrowserLoginAsync(
            openLoginPage: _ => Task.CompletedTask, onStep: null, cancellationToken: cts.Token,
            httpClient: http, storageDirectory: _dir, clientId: TestClientId,
            browserLoginTimeout: TimeSpan.FromSeconds(30)));

        Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.IsNotType<MicrosoftAuthenticationException>(error);
        Assert.Empty(handler.Requests);
        Assert.Empty(new MinecraftTokenHandle(storageDirectory: _dir).LoadMicrosoftAccounts());
    }

    [Fact]
    public async Task Browser_login_http_client_timeout_during_exchange_is_reported_as_timeout_not_user_cancel()
    {
        // 回归：HttpClient.Timeout 抛 TaskCanceledException（不是 HttpRequestException），旧实现不包装它，
        // AddAccountPanel 会先命中 catch(OperationCanceledException) 把网络超时误报成「已取消登录」。
        var handler = new RoutingHandler((_, _) => null)
        {
            Override = (url, _) => url == TokenUrl
                ? throw new TaskCanceledException("simulated HttpClient timeout", new TimeoutException())
                : null,
        };
        using var http = new HttpClient(handler);

        MicrosoftAuthenticationException error = await Assert.ThrowsAsync<MicrosoftAuthenticationException>(
            () => MinecraftTokenHandle.StartBrowserLoginAsync(
                openLoginPage: OpenAndAuthorizeAsync, onStep: null, cancellationToken: CancellationToken.None,
                httpClient: http, storageDirectory: _dir, clientId: TestClientId,
                browserLoginTimeout: TimeSpan.FromSeconds(30)));

        Assert.Contains("登录超时", error.Message);
        Assert.NotEqual("browser_login_timeout", error.ErrorCode);
        // HttpClient.Timeout 形态：TaskCanceledException 且内部是 TimeoutException（调用方 token 未取消）。
        TaskCanceledException inner = Assert.IsType<TaskCanceledException>(error.InnerException);
        Assert.IsType<TimeoutException>(inner.InnerException);
        Assert.Single(handler.Requests, request => request.Url == TokenUrl);
        Assert.DoesNotContain(handler.Requests, request => request.Url == XboxUrl);
        Assert.Empty(new MinecraftTokenHandle(storageDirectory: _dir).LoadMicrosoftAccounts());
    }

    // ── 各段错误响应 ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Browser_login_token_endpoint_http_error_is_reported_and_redacts_secrets()
    {
        var handler = new RoutingHandler((_, _) => null)
        {
            Override = (url, _) => url == TokenUrl
                ? Json(
                    JsonSerializer.Serialize(new
                    {
                        error = "invalid_grant",
                        error_description = "AADSTS70000: bad access_token=leaked-secret-value here",
                    }),
                    HttpStatusCode.BadRequest)
                : null,
        };
        using var http = new HttpClient(handler);

        MicrosoftAuthenticationException error = await Assert.ThrowsAsync<MicrosoftAuthenticationException>(
            () => MinecraftTokenHandle.StartBrowserLoginAsync(
                openLoginPage: OpenAndAuthorizeAsync, onStep: null, cancellationToken: CancellationToken.None,
                httpClient: http, storageDirectory: _dir, clientId: TestClientId,
                browserLoginTimeout: TimeSpan.FromSeconds(30)));

        Assert.Contains("换取 Microsoft 令牌失败（HTTP 400）", error.Message);
        Assert.Equal("invalid_grant", error.ErrorCode);
        Assert.Contains("AADSTS70000", error.Message);
        Assert.Contains("[REDACTED]", error.Message);
        Assert.DoesNotContain("leaked-secret-value", error.Message);
        Assert.DoesNotContain(handler.Requests, request => request.Url != TokenUrl);
        Assert.Empty(new MinecraftTokenHandle(storageDirectory: _dir).LoadMicrosoftAccounts());
    }

    [Fact]
    public async Task Xbox_live_authentication_failure_stops_chain_without_saving_account()
    {
        (MicrosoftAuthenticationException error, RoutingHandler handler) = await RunFailingLoginAsync(
            url => url == XboxUrl ? new HttpResponseMessage(HttpStatusCode.Unauthorized) : null);

        Assert.Equal("Xbox Live 认证失败（HTTP 401）。", error.Message);
        Assert.DoesNotContain(handler.Requests, request => request.Url == XstsUrl);
        Assert.DoesNotContain(handler.Requests, request => request.Url == ProfileUrl);
    }

    [Fact]
    public async Task Xsts_no_xbox_account_error_maps_to_readable_message_and_error_code()
    {
        (MicrosoftAuthenticationException error, RoutingHandler handler) = await RunFailingLoginAsync(
            url => url == XstsUrl
                ? Json(JsonSerializer.Serialize(new { XErr = 2148916233L }), HttpStatusCode.Forbidden)
                : null);

        Assert.Equal(MicrosoftAuthErrorCodes.XboxNoAccount, error.ErrorCode);
        Assert.Contains("没有 Xbox Live 档案", error.Message);
        Assert.DoesNotContain(handler.Requests, request => request.Url == MinecraftLoginUrl);
    }

    [Theory]
    [InlineData(2148916238L, MicrosoftAuthErrorCodes.XboxFamilyRequired, "家庭组")]
    [InlineData(2148916235L, MicrosoftAuthErrorCodes.XboxRegionBlocked, "国家或地区")]
    [InlineData(2148916227L, MicrosoftAuthErrorCodes.XboxBanned, "封禁")]
    [InlineData(2148916236L, "2148916236", "XErr 2148916236")]
    public async Task Xsts_error_codes_keep_their_real_meanings_and_unknown_codes_remain_diagnosable(
        long xerr, string expectedCode, string expectedText)
    {
        (MicrosoftAuthenticationException error, RoutingHandler handler) = await RunFailingLoginAsync(
            url => url == XstsUrl
                ? Json(JsonSerializer.Serialize(new { XErr = xerr }), HttpStatusCode.Forbidden)
                : null);

        Assert.Equal(expectedCode, error.ErrorCode);
        Assert.Contains(expectedText, error.Message);
        Assert.DoesNotContain(handler.Requests, request => request.Url == MinecraftLoginUrl);
    }

    [Fact]
    public async Task Minecraft_suspended_account_is_reported_and_profile_is_not_requested()
    {
        (MicrosoftAuthenticationException error, RoutingHandler handler) = await RunFailingLoginAsync(
            url => url == MinecraftLoginUrl
                ? Json("{\"error\":\"ACCOUNT_SUSPENDED\"}", HttpStatusCode.Forbidden)
                : null);

        Assert.Contains("封禁", error.Message);
        Assert.Contains("ACCOUNT_SUSPENDED", error.Message);
        Assert.DoesNotContain(handler.Requests, request => request.Url == EntitlementsUrl);
        Assert.DoesNotContain(handler.Requests, request => request.Url == ProfileUrl);
    }

    [Fact]
    public async Task Minecraft_profile_not_found_is_reported_as_not_purchased()
    {
        (MicrosoftAuthenticationException error, RoutingHandler handler) = await RunFailingLoginAsync(
            url => url == ProfileUrl ? new HttpResponseMessage(HttpStatusCode.NotFound) : null);

        Assert.Contains("尚未购买 Minecraft", error.Message);
        // profile 404 后必须以同一个 Minecraft 令牌查许可证，不能把档案缺失直接当成未购买。
        CapturedRequest license = Assert.Single(handler.Requests, request => request.Url == LicenseUrl);
        Assert.Equal("GET", license.Method);
        Assert.Equal("Bearer " + MinecraftToken, license.Authorization);
        Assert.Equal("application/json", license.Headers["Accept"]);
        Assert.Equal(1, handler.Requests.Count(request => request.Url == ProfileUrl));
        Assert.Equal(1, handler.Requests.Count(request => request.Url == EntitlementsUrl));
    }

    // ── 401 refresh ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Refresh_with_401_invalid_grant_reports_revoked_credentials_and_leaves_account_untouched()
    {
        MicrosoftAccount stale = ExpiredAccount();
        new MinecraftTokenHandle(storageDirectory: _dir).SaveMicrosoftAccount(stale);
        var handler = new RoutingHandler((_, _) => Json(
            JsonSerializer.Serialize(new { error = "invalid_grant", error_description = "refresh token expired" }),
            HttpStatusCode.Unauthorized));
        using var http = new HttpClient(handler);
        var handle = new MinecraftTokenHandle(
            clientId: TestClientId, httpClient: http, crypto: new MinecraftTokenCrypto(_dir), storageDirectory: _dir);

        MicrosoftAuthenticationException error = await Assert.ThrowsAsync<MicrosoftAuthenticationException>(
            () => handle.RefreshAsync(stale));

        Assert.Equal("invalid_grant", error.ErrorCode);
        Assert.Contains("刷新令牌失败（HTTP 401）", error.Message);
        Assert.Contains("该账号的登录凭据已失效，请删除该账号后重新登录", error.Message);
        CapturedRequest request = Assert.Single(handler.Requests);
        Assert.Equal(TokenUrl, request.Url);
        Dictionary<string, string> form = ParseForm(request.Body);
        Assert.Equal("refresh_token", form["grant_type"]);
        Assert.Equal(stale.RefreshToken, form["refresh_token"]);
        Assert.Equal(TestClientId, form["client_id"]);
        // 刷新失败不得改写旧凭据，由调用方提示重新登录。
        MicrosoftAccount stored = Assert.Single(handle.LoadMicrosoftAccounts());
        Assert.Equal("old-refresh-token", stored.RefreshToken);
        Assert.Equal("old-access-token", stored.AccessToken);
    }

    [Fact]
    public async Task Refresh_rotated_credentials_are_surfaced_when_xbox_exchange_is_rejected_with_401()
    {
        var handler = new RoutingHandler((url, _) => url switch
        {
            TokenUrl => Json(JsonSerializer.Serialize(new
            {
                access_token = "new-ms-access",
                refresh_token = "rotated-refresh-token",
                expires_in = 3600,
            })),
            XboxUrl => new HttpResponseMessage(HttpStatusCode.Unauthorized),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        using var http = new HttpClient(handler);
        var handle = new MinecraftTokenHandle(
            clientId: TestClientId, httpClient: http, crypto: new MinecraftTokenCrypto(_dir), storageDirectory: _dir);
        MicrosoftAccount stale = ExpiredAccount();
        handle.SaveMicrosoftAccount(stale);

        RotatedCredentialsException error = await Assert.ThrowsAsync<RotatedCredentialsException>(
            () => handle.RefreshAsync(stale));

        Assert.Equal("rotated-refresh-token", error.RefreshedAccount.RefreshToken);
        Assert.Equal("old-access-token", error.RefreshedAccount.AccessToken);
        Assert.Equal("old-refresh-token", stale.RefreshToken);
        Assert.Contains("凭据已刷新", error.Message);
        Assert.Contains("Xbox Live 认证失败（HTTP 401）", error.Message);
        Assert.DoesNotContain(handler.Requests, request => request.Url == XstsUrl);
        // token 轮换成功、Xbox 401 失败：旧账号对象未被就地修改，调用方负责落盘 RefreshedAccount。
        Assert.Equal("old-refresh-token", Assert.Single(handle.LoadMicrosoftAccounts()).RefreshToken);
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    private static MicrosoftAccount ExpiredAccount() => new()
    {
        Username = ProfileName,
        Uuid = "0123456789abcdef0123456789abcdef",
        AccessToken = "old-access-token",
        RefreshToken = "old-refresh-token",
        ClientId = TestClientId,
        ExpiresAt = DateTimeOffset.UtcNow.AddHours(-1),
    };

    private async Task<(MicrosoftAuthenticationException Error, RoutingHandler Handler)> RunFailingLoginAsync(
        Func<string, HttpResponseMessage?> overrideResponse)
    {
        var handler = new RoutingHandler((_, _) => null) { Override = (url, _) => overrideResponse(url) };
        using var http = new HttpClient(handler);

        MicrosoftAuthenticationException error = await Assert.ThrowsAsync<MicrosoftAuthenticationException>(
            () => MinecraftTokenHandle.StartBrowserLoginAsync(
                openLoginPage: OpenAndAuthorizeAsync, onStep: null, cancellationToken: CancellationToken.None,
                httpClient: http, storageDirectory: _dir, clientId: TestClientId,
                browserLoginTimeout: TimeSpan.FromSeconds(30)));

        Assert.Empty(new MinecraftTokenHandle(storageDirectory: _dir).LoadMicrosoftAccounts());
        Assert.NotEmpty(handler.Requests);
        return (error, handler);
    }

    private static async Task OpenAndAuthorizeAsync(string authorizeUrl)
    {
        Dictionary<string, string> authorize = ParseQuery(new Uri(authorizeUrl).Query);
        (_, _) = await SendCallbackAsync(authorize["redirect_uri"], AuthCode, authorize["state"]).ConfigureAwait(false);
    }

    private static async Task<(HttpStatusCode Status, string Body)> SendCallbackAsync(
        string redirectUri, string code, string state)
    {
        string callbackUrl = redirectUri + "?code=" + Uri.EscapeDataString(code) +
                             "&state=" + Uri.EscapeDataString(state);
        using var browser = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        using HttpResponseMessage response = await browser.GetAsync(callbackUrl).ConfigureAwait(false);
        return (response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage SuccessResponse(string url) => url switch
    {
        TokenUrl => Json(JsonSerializer.Serialize(new
        {
            access_token = MsAccessToken,
            refresh_token = RefreshToken,
            expires_in = 3600,
        })),
        XboxUrl => Json(JsonSerializer.Serialize(new
        {
            Token = XboxToken,
            DisplayClaims = new { xui = new[] { new { uhs = UserHash } } },
        })),
        XstsUrl => Json(JsonSerializer.Serialize(new
        {
            Token = XstsToken,
            // Xbox XSTS 的 DisplayClaims.xui 用 xid 字段承载 xuid。
            DisplayClaims = new { xui = new[] { new { xid = Xuid, uhs = UserHash } } },
        })),
        MinecraftLoginUrl => Json(JsonSerializer.Serialize(new
        {
            access_token = MinecraftToken,
            expires_in = 86400,
        })),
        EntitlementsUrl => Json(JsonSerializer.Serialize(new { items = new[] { new { name = "game_minecraft" } } })),
        LicenseUrl => Json(JsonSerializer.Serialize(new { items = Array.Empty<object>() })),
        ProfileUrl => Json(JsonSerializer.Serialize(new { id = ProfileId, name = ProfileName })),
        _ => new HttpResponseMessage(HttpStatusCode.NotFound),
    };

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int index = pair.IndexOf('=');
            string key = index < 0 ? pair : pair[..index];
            string value = index < 0 ? string.Empty : pair[(index + 1)..];
            result[Uri.UnescapeDataString(key)] = Uri.UnescapeDataString(value.Replace('+', ' '));
        }

        return result;
    }

    private static Dictionary<string, string> ParseForm(string body) => ParseQuery(body);

    private sealed record CapturedRequest(
        string Method,
        string Url,
        string Body,
        string Authorization,
        IReadOnlyDictionary<string, string> Headers);

    /// <summary>离线假传输层：记录每段请求；Override 返回 null 时走 SuccessResponse 成功应答。</summary>
    private sealed class RoutingHandler(Func<string, string, HttpResponseMessage?> defaultResponder) : HttpMessageHandler
    {
        private readonly object _gate = new();
        private readonly List<CapturedRequest> _requests = [];

        public Func<string, string, HttpResponseMessage?>? Override { get; init; }

        public IReadOnlyList<CapturedRequest> Requests
        {
            get
            {
                lock (_gate) return _requests.ToArray();
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, IEnumerable<string>> header in request.Headers)
            {
                headers[header.Key] = string.Join(",", header.Value);
            }

            if (request.Content is not null)
            {
                foreach (KeyValuePair<string, IEnumerable<string>> header in request.Content.Headers)
                {
                    headers[header.Key] = string.Join(",", header.Value);
                }
            }

            string url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            lock (_gate)
            {
                _requests.Add(new CapturedRequest(
                    request.Method.Method, url, body, request.Headers.Authorization?.ToString() ?? string.Empty, headers));
            }

            cancellationToken.ThrowIfCancellationRequested();
            return Override?.Invoke(url, body)
                   ?? defaultResponder(url, body)
                   ?? SuccessResponse(url);
        }
    }

    private sealed class RecordingProgress<T> : IProgress<T>
    {
        private readonly object _gate = new();
        private readonly List<T> _values = [];

        public IReadOnlyList<T> Values
        {
            get
            {
                lock (_gate) return _values.ToArray();
            }
        }

        public void Report(T value)
        {
            lock (_gate) _values.Add(value);
        }
    }
}
