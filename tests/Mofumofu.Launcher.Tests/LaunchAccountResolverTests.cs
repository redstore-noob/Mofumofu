using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MofuCore.Account;
using MofuCore.Config;
using MofuCore.Launch;
using Mofumofu.Launcher.Services;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 启动前账号解析（LaunchAccountResolver.ResolveAsync）的离线回归：
/// 真实 AccountStore 读写隔离临时 vault，真实 MinecraftTokenHandle / AuthlibAccountManage 走假 HTTP 传输层，
/// 解析结果再交给真实 MinecraftArgumentBuilder 装配启动参数（现代 arguments 与旧版 minecraftArguments 两种档案）。
/// 覆盖 Microsoft（未过期 / 过期刷新 / 缺失 ExpiresAt / 刷新 401 / 轮换后交换失败 / 刷新中删除 / 超时 / 取消）、
/// Authlib（validate 通过 / 失效 refresh / 刷新失败 / 超时 / 刷新中删除 / 取消 / 档案名回退用户名）、
/// Offline（确定性 UUID、大小写、trim、未知 / 已删除、非法名、优先级）与「失败绝不悄悄回落离线身份」。
/// 不访问任何外网，也不读写真实 %APPDATA%\Mofumofu。
/// </summary>
[Collection("AgentSettings")]
public sealed class LaunchAccountResolverTests : IDisposable
{
    private const string TokenUrl = "https://login.microsoftonline.com/consumers/oauth2/v2.0/token";
    private const string XboxUrl = "https://user.auth.xboxlive.com/user/authenticate";
    private const string XstsUrl = "https://xsts.auth.xboxlive.com/xsts/authorize";
    private const string MinecraftLoginUrl = "https://api.minecraftservices.com/authentication/login_with_xbox";
    private const string EntitlementsUrl = "https://api.minecraftservices.com/entitlements/mcstore";
    private const string LicenseUrl = "https://api.minecraftservices.com/entitlements/license";
    private const string ProfileUrl = "https://api.minecraftservices.com/minecraft/profile";

    private const string ProfileId = "11111111-2222-3333-4444-555555555555";
    private const string ProfileIdCompact = "11111111222233334444555555555555";
    private const string AuthlibRoot = "https://skin.example.com/api";
    private const string AuthlibValidateUrl = AuthlibRoot + "/authserver/validate";
    private const string AuthlibRefreshUrl = AuthlibRoot + "/authserver/refresh";
    private const string AuthlibUuid = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
    private const string AuthlibUuidCompact = "aaaaaaaabbbbccccddddeeeeeeeeeeee";

    private readonly string _dir = Path.Combine(
        AppContext.BaseDirectory, "test-data", "launch-account-resolver-" + Guid.NewGuid().ToString("N"));

    public LaunchAccountResolverTests() => Directory.CreateDirectory(_dir);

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

    // ── Microsoft 正版 ────────────────────────────────────────────────────────

    [Fact]
    public async Task Microsoft_account_with_future_expiry_is_validated_online_and_maps_to_msa_launch_args()
    {
        DateTimeOffset expiry = DateTimeOffset.UtcNow.AddHours(1);
        SaveMicrosoftAccount(expiresAt: expiry, accessToken: "mc-token-fresh", refreshToken: "refresh-fresh",
            xboxUserId: "xuid-42");
        var handler = new StubHandler((url, _) => url == ProfileUrl
            ? Json(JsonSerializer.Serialize(new { id = ProfileId, name = "Steve" }))
            : throw new InvalidOperationException("有效令牌只应验证档案，不应刷新：" + url));
        using var http = new HttpClient(handler);

        (IMinecraftAccount? account, string reason) = await ResolveAsync("Steve", http);

        Assert.Equal(string.Empty, reason);
        MicrosoftLaunchAccount microsoft = Assert.IsType<MicrosoftLaunchAccount>(account);
        Assert.Equal("microsoft", microsoft.Kind);
        Assert.Equal("Steve", microsoft.Username);
        Assert.Equal(ProfileIdCompact, microsoft.Uuid);
        Assert.Equal("mc-token-fresh", microsoft.AccessToken);
        Assert.Equal("xuid-42", microsoft.XboxUserId);
        Assert.Equal(MinecraftTokenHandle.DefaultClientId, microsoft.ClientId);
        Assert.Equal(expiry, microsoft.ExpiresAt);
        // 与 HMCL 的 MicrosoftAccount.logIn 一致：未过期会话在启动前仍向服务端确认一次。
        CapturedRequest validation = Assert.Single(handler.Requests);
        Assert.Equal("GET", validation.Method);
        Assert.Equal(ProfileUrl, validation.Url);
        Assert.Equal("Bearer mc-token-fresh", validation.Authorization);
        Assert.Equal(string.Empty, validation.Body);
        // 验证成功不需要改写凭据库。
        MicrosoftAccount stored = Assert.Single(Vault.LoadMicrosoftAccounts());
        Assert.Equal("refresh-fresh", stored.RefreshToken);
        Assert.Equal(expiry, stored.ExpiresAt);

        IReadOnlyList<string> modern = BuildModernArgs(microsoft);
        AssertPair(modern, "--username", "Steve");
        AssertPair(modern, "--uuid", ProfileIdCompact);
        AssertPair(modern, "--accessToken", "mc-token-fresh");
        AssertPair(modern, "--userType", "msa");
        AssertPair(modern, "--clientId", MinecraftTokenHandle.DefaultClientId);
        AssertPair(modern, "--xuid", "xuid-42");
        AssertPair(modern, "--versionType", "release");
        Assert.DoesNotContain("${", string.Join(" ", modern));

        // 旧版档案消费 ${auth_session}：token:<accessToken>:<compact uuid>。
        IReadOnlyList<string> legacy = BuildLegacyArgs(microsoft);
        AssertPair(legacy, "--username", "Steve");
        AssertPair(legacy, "--session", "token:mc-token-fresh:" + ProfileIdCompact);
    }

    [Fact]
    public async Task Expired_microsoft_account_is_refreshed_persisted_and_maps_to_new_msa_launch_args()
    {
        SaveMicrosoftAccount(expiresAt: DateTimeOffset.UtcNow.AddHours(-1),
            accessToken: "old-mc-access", refreshToken: "old-refresh", xboxUserId: "old-xuid");
        var handler = new StubHandler((url, _) => MsSuccess(url));
        using var http = new HttpClient(handler);
        string expectedClientId = new MinecraftTokenHandle(storageDirectory: _dir).ClientId;
        DateTimeOffset before = DateTimeOffset.UtcNow;

        (IMinecraftAccount? account, string reason) = await ResolveAsync("Steve", http);
        DateTimeOffset after = DateTimeOffset.UtcNow;

        Assert.Equal(string.Empty, reason);
        MicrosoftLaunchAccount microsoft = Assert.IsType<MicrosoftLaunchAccount>(account);
        Assert.Equal("Steve", microsoft.Username);
        Assert.Equal(ProfileIdCompact, microsoft.Uuid);
        Assert.Equal("new-mc-token", microsoft.AccessToken);
        Assert.Equal("xuid-new", microsoft.XboxUserId);
        Assert.Equal(expectedClientId, microsoft.ClientId);
        Assert.InRange(microsoft.ExpiresAt, before.AddSeconds(7200).AddSeconds(-5), after.AddSeconds(7200).AddSeconds(5));

        // 刷新走完整链路：refresh_token → Xbox → XSTS → Minecraft login → 所有权验证 → profile，且顺序固定。
        Assert.Equal(
            new[] { ("POST", TokenUrl), ("POST", XboxUrl), ("POST", XstsUrl), ("POST", MinecraftLoginUrl), ("GET", EntitlementsUrl), ("GET", ProfileUrl) },
            handler.Requests.Select(request => (request.Method, request.Url)).ToArray());

        Dictionary<string, string> refreshForm = FormBody(handler.Requests[0].Body);
        Assert.Equal("refresh_token", refreshForm["grant_type"]);
        Assert.Equal("old-refresh", refreshForm["refresh_token"]);
        Assert.Equal(expectedClientId, refreshForm["client_id"]);
        Assert.Equal("XboxLive.signin offline_access", refreshForm["scope"]);

        // 刷新后的 Microsoft 访问令牌（不是旧 access token）用于 Xbox Live。
        using (JsonDocument document = JsonDocument.Parse(handler.Requests[1].Body))
        {
            Assert.Equal("d=new-ms-access",
                document.RootElement.GetProperty("Properties").GetProperty("RpsTicket").GetString());
        }

        using (JsonDocument document = JsonDocument.Parse(handler.Requests[2].Body))
        {
            Assert.Equal("xbl-new", document.RootElement.GetProperty("Properties").GetProperty("UserTokens")[0].GetString());
        }

        using (JsonDocument document = JsonDocument.Parse(handler.Requests[3].Body))
        {
            Assert.Equal("XBL3.0 x=uhs-new;xsts-new", document.RootElement.GetProperty("identityToken").GetString());
        }

        // 刷新结果必须立刻落盘：新 access / rotated refresh / 新 xuid / 新过期时间，旧 refresh 被替换。
        MicrosoftAccount stored = Assert.Single(Vault.LoadMicrosoftAccounts());
        Assert.Equal("Steve", stored.Username);
        Assert.Equal(ProfileIdCompact, stored.Uuid);
        Assert.Equal("new-mc-token", stored.AccessToken);
        Assert.Equal("rotated-refresh", stored.RefreshToken);
        Assert.Equal("xuid-new", stored.XboxUserId);
        Assert.Equal(expectedClientId, stored.ClientId);
        Assert.Equal(microsoft.ExpiresAt, stored.ExpiresAt);
        Assert.DoesNotContain("old-refresh", File.ReadAllText(Path.Combine(_dir, "accounts.token")));

        IReadOnlyList<string> modern = BuildModernArgs(microsoft);
        AssertPair(modern, "--username", "Steve");
        AssertPair(modern, "--uuid", ProfileIdCompact);
        AssertPair(modern, "--accessToken", "new-mc-token");
        AssertPair(modern, "--userType", "msa");
        AssertPair(modern, "--clientId", expectedClientId);
        AssertPair(modern, "--xuid", "xuid-new");
        IReadOnlyList<string> legacy = BuildLegacyArgs(microsoft);
        AssertPair(legacy, "--session", "token:new-mc-token:" + ProfileIdCompact);
    }

    [Fact]
    public async Task Microsoft_account_with_missing_expiry_is_treated_as_expired_and_refreshed()
    {
        // ExpiresAt == default(DateTimeOffset)：MofuCore.MicrosoftAccount.IsExpired 会因 MinValue.AddMinutes(-5) 溢出，
        // 解析器必须先判默认值走刷新，而不是把启动卡成「读取账号凭据失败」。
        SaveMicrosoftAccount(expiresAt: default, accessToken: "old-mc-access", refreshToken: "old-refresh");
        var handler = new StubHandler((url, _) => MsSuccess(url));
        using var http = new HttpClient(handler);

        (IMinecraftAccount? account, string reason) = await ResolveAsync("Steve", http);

        Assert.Equal(string.Empty, reason);
        MicrosoftLaunchAccount microsoft = Assert.IsType<MicrosoftLaunchAccount>(account);
        Assert.Equal("new-mc-token", microsoft.AccessToken);
        Assert.Equal("rotated-refresh", Assert.Single(Vault.LoadMicrosoftAccounts()).RefreshToken);
        Assert.Single(handler.Requests, request => request.Url == TokenUrl);
    }

    [Fact]
    public async Task Microsoft_refresh_rejected_with_401_invalid_grant_returns_relogin_reason_and_never_falls_back_to_same_name_accounts()
    {
        SaveMicrosoftAccount(expiresAt: DateTimeOffset.UtcNow.AddHours(-1), refreshToken: "old-refresh");
        // 同名离线 / 皮肤站账号同时存在：正版刷新失败必须直接失败，绝不悄悄改用它们启动。
        Vault.SaveOfflineAccount("Steve");
        SaveAuthlib(profileName: "Steve", username: "steve@example.com");
        var handler = new StubHandler((url, _) => url == TokenUrl
            ? Json(JsonSerializer.Serialize(new { error = "invalid_grant", error_description = "refresh token expired" }),
                HttpStatusCode.Unauthorized)
            : new HttpResponseMessage(HttpStatusCode.NotFound));
        using var http = new HttpClient(handler);

        (IMinecraftAccount? account, string reason) = await ResolveAsync("Steve", http);

        Assert.Null(account);
        Assert.Contains("正版账号「Steve」的登录状态已失效", reason);
        Assert.Contains("重新登录", reason);
        Assert.Contains("登录凭据已失效", reason);
        Assert.Contains("HTTP 401", reason);
        Assert.DoesNotContain("找不到账号", reason);

        // 只有 refresh_token 请求，没有落到离线 / 皮肤站分支。
        CapturedRequest request = Assert.Single(handler.Requests);
        Assert.Equal(TokenUrl, request.Url);
        Assert.Equal("refresh_token", FormBody(request.Body)["grant_type"]);
        Assert.Equal("old-refresh", FormBody(request.Body)["refresh_token"]);

        // 旧凭据原样保留（用户需要据此判断重新登录，而不是被清空或改写）。
        MicrosoftAccount stored = Assert.Single(Vault.LoadMicrosoftAccounts());
        Assert.Equal("old-refresh", stored.RefreshToken);
        Assert.Equal("old-mc-access", stored.AccessToken);
        Assert.Equal(new[] { "Steve" }, Vault.LoadOfflineAccounts().ToArray());
        Assert.Equal("authlib-access-old", Assert.Single(Vault.LoadAuthlibCredentials()).AccessToken);
    }

    [Fact]
    public async Task Microsoft_refresh_with_rotated_refresh_token_persists_it_when_profile_exchange_is_rejected_with_401()
    {
        SaveMicrosoftAccount(expiresAt: DateTimeOffset.UtcNow.AddHours(-1), refreshToken: "old-refresh");
        Vault.SaveOfflineAccount("Steve");
        var handler = new StubHandler((url, _) => url switch
        {
            TokenUrl => Json(JsonSerializer.Serialize(new
            {
                access_token = "new-ms-access",
                refresh_token = "rotated-refresh",
                expires_in = 3600,
            })),
            XboxUrl => new HttpResponseMessage(HttpStatusCode.Unauthorized),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        using var http = new HttpClient(handler);

        (IMinecraftAccount? account, string reason) = await ResolveAsync("Steve", http);

        Assert.Null(account);
        Assert.Contains("正版账号「Steve」的登录状态已失效", reason);
        Assert.Contains("凭据已刷新", reason);
        Assert.Contains("Xbox Live 认证失败（HTTP 401）", reason);
        Assert.Equal(new[] { TokenUrl, XboxUrl }, handler.Requests.Select(request => request.Url).ToArray());

        // 关键：旧 refresh token 已被服务端作废，新 refresh token 必须落盘，否则下次刷新必然失败。
        MicrosoftAccount stored = Assert.Single(Vault.LoadMicrosoftAccounts());
        Assert.Equal("rotated-refresh", stored.RefreshToken);
        Assert.Equal("old-mc-access", stored.AccessToken);
        Assert.Equal("Steve", stored.Username);
        // 没有回落同名离线账号。
        Assert.Equal(new[] { "Steve" }, Vault.LoadOfflineAccounts().ToArray());
    }

    [Fact]
    public async Task Microsoft_refresh_succeeds_but_account_deleted_mid_refresh_returns_missing_and_does_not_resurrect()
    {
        SaveMicrosoftAccount(expiresAt: DateTimeOffset.UtcNow.AddHours(-1), refreshToken: "old-refresh");
        Vault.SaveOfflineAccount("Steve");
        var handler = new StubHandler((url, _) =>
        {
            if (url == TokenUrl)
            {
                // 刷新请求进行期间，用户删除了这个正版账号。
                Vault.RemoveMicrosoftAccount(ProfileIdCompact);
            }

            return MsSuccess(url);
        });
        using var http = new HttpClient(handler);

        (IMinecraftAccount? account, string reason) = await ResolveAsync("Steve", http);

        Assert.Null(account);
        Assert.Contains("找不到账号「Steve」", reason);
        Assert.Contains("可能已被删除", reason);
        // 刷新本身走完了整条交换链（含所有权验证），但写回时发现账号已不存在，不能把它复活。
        Assert.Equal(6, handler.Requests.Count);
        Assert.Empty(Vault.LoadMicrosoftAccounts());
        // 离线同名账号仍在，但没有被用来兜底启动。
        Assert.Equal(new[] { "Steve" }, Vault.LoadOfflineAccounts().ToArray());
    }

    [Fact]
    public async Task Microsoft_refresh_timeout_returns_relogin_reason_and_keeps_credentials_without_offline_fallback()
    {
        SaveMicrosoftAccount(expiresAt: DateTimeOffset.UtcNow.AddHours(-1), refreshToken: "old-refresh");
        Vault.SaveOfflineAccount("Steve");
        var handler = new StubHandler((_, _) =>
            throw new TaskCanceledException("simulated HttpClient timeout", new TimeoutException()));
        using var http = new HttpClient(handler);

        (IMinecraftAccount? account, string reason) = await ResolveAsync("Steve", http);

        Assert.Null(account);
        Assert.Contains("正版账号「Steve」的登录状态已失效", reason);
        Assert.Contains("超时", reason);
        // 刷新请求遇到客户端超时属于可恢复瞬时故障，有限重试三次后才报告失败。
        Assert.Equal(3, handler.Requests.Count);
        Assert.All(handler.Requests, request => Assert.Equal(TokenUrl, request.Url));
        Assert.Equal("old-refresh", Assert.Single(Vault.LoadMicrosoftAccounts()).RefreshToken);
        Assert.Equal(new[] { "Steve" }, Vault.LoadOfflineAccounts().ToArray());
    }

    [Fact]
    public async Task Microsoft_refresh_caller_cancellation_propagates_as_operation_canceled_and_keeps_credentials()
    {
        SaveMicrosoftAccount(expiresAt: DateTimeOffset.UtcNow.AddHours(-1), refreshToken: "old-refresh");
        var handler = new StubHandler((_, _) => throw new InvalidOperationException("取消后不应继续请求"));
        using var http = new HttpClient(handler);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Exception? error = await Record.ExceptionAsync(async () =>
        {
            _ = await ResolveAsync("Steve", http, cts.Token);
        });

        Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.Equal("old-refresh", Assert.Single(Vault.LoadMicrosoftAccounts()).RefreshToken);
    }


    [Fact]
    public async Task Server_rejected_fresh_microsoft_token_is_refreshed_before_launch_and_persisted()
    {
        DateTimeOffset oldExpiry = DateTimeOffset.UtcNow.AddHours(1);
        SaveMicrosoftAccount(expiresAt: oldExpiry, accessToken: "mc-token-revoked", refreshToken: "old-refresh", xboxUserId: "old-xuid");
        Vault.SaveOfflineAccount("Steve");
        bool rejected = false;
        var handler = new StubHandler((url, _) =>
        {
            if (url == ProfileUrl && !rejected)
            {
                rejected = true;
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            return MsSuccess(url);
        });
        using var http = new HttpClient(handler);

        (IMinecraftAccount? account, string reason) = await ResolveAsync("Steve", http);

        Assert.Equal(string.Empty, reason);
        MicrosoftLaunchAccount microsoft = Assert.IsType<MicrosoftLaunchAccount>(account);
        Assert.Equal("new-mc-token", microsoft.AccessToken);
        Assert.Equal("xuid-new", microsoft.XboxUserId);
        Assert.True(microsoft.ExpiresAt > oldExpiry);
        Assert.Equal(
            new[] { ("GET", ProfileUrl), ("POST", TokenUrl), ("POST", XboxUrl), ("POST", XstsUrl),
                ("POST", MinecraftLoginUrl), ("GET", EntitlementsUrl), ("GET", ProfileUrl) },
            handler.Requests.Select(request => (request.Method, request.Url)).ToArray());
        Assert.Equal("Bearer mc-token-revoked", handler.Requests[0].Authorization);
        Assert.Equal("Bearer new-mc-token", handler.Requests[5].Authorization);
        Assert.Equal("Bearer new-mc-token", handler.Requests[6].Authorization);
        Assert.Equal("refresh_token", FormBody(handler.Requests[1].Body)["grant_type"]);
        Assert.Equal("old-refresh", FormBody(handler.Requests[1].Body)["refresh_token"]);
        MicrosoftAccount stored = Assert.Single(Vault.LoadMicrosoftAccounts());
        Assert.Equal("new-mc-token", stored.AccessToken);
        Assert.Equal("rotated-refresh", stored.RefreshToken);
        Assert.Equal("xuid-new", stored.XboxUserId);
        Assert.Equal(microsoft.ExpiresAt, stored.ExpiresAt);
    }

    [Fact]
    public async Task Temporary_validation_outage_keeps_unexpired_microsoft_session_for_offline_launch()
    {
        DateTimeOffset expiry = DateTimeOffset.UtcNow.AddHours(1);
        SaveMicrosoftAccount(expiresAt: expiry, accessToken: "mc-token-fresh", refreshToken: "refresh-fresh", xboxUserId: "xuid-42");
        var handler = new StubHandler((url, _) => url == ProfileUrl
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : throw new InvalidOperationException("验证服务暂时不可用不应触发令牌刷新：" + url));
        using var http = new HttpClient(handler);

        (IMinecraftAccount? account, string reason) = await ResolveAsync("Steve", http);

        Assert.Equal(string.Empty, reason);
        MicrosoftLaunchAccount microsoft = Assert.IsType<MicrosoftLaunchAccount>(account);
        Assert.Equal("mc-token-fresh", microsoft.AccessToken);
        Assert.Equal("xuid-42", microsoft.XboxUserId);
        Assert.Equal(3, handler.Requests.Count);
        Assert.All(handler.Requests, request =>
        {
            Assert.Equal("GET", request.Method);
            Assert.Equal(ProfileUrl, request.Url);
            Assert.Equal("Bearer mc-token-fresh", request.Authorization);
        });
        MicrosoftAccount stored = Assert.Single(Vault.LoadMicrosoftAccounts());
        Assert.Equal("refresh-fresh", stored.RefreshToken);
        Assert.Equal(expiry, stored.ExpiresAt);
    }

    [Fact]
    public async Task Network_failure_during_microsoft_validation_keeps_unexpired_session_without_rotation()
    {
        DateTimeOffset expiry = DateTimeOffset.UtcNow.AddHours(1);
        SaveMicrosoftAccount(expiresAt: expiry, accessToken: "mc-token-fresh", refreshToken: "refresh-fresh", xboxUserId: "xuid-42");
        var handler = new StubHandler((url, _) => throw new HttpRequestException("simulated validation network outage"));
        using var http = new HttpClient(handler);

        (IMinecraftAccount? account, string reason) = await ResolveAsync("Steve", http);

        Assert.Equal(string.Empty, reason);
        MicrosoftLaunchAccount microsoft = Assert.IsType<MicrosoftLaunchAccount>(account);
        Assert.Equal("mc-token-fresh", microsoft.AccessToken);
        Assert.Equal("xuid-42", microsoft.XboxUserId);
        Assert.Equal(3, handler.Requests.Count);
        Assert.All(handler.Requests, request => Assert.Equal(ProfileUrl, request.Url));
        MicrosoftAccount stored = Assert.Single(Vault.LoadMicrosoftAccounts());
        Assert.Equal("refresh-fresh", stored.RefreshToken);
        Assert.Equal(expiry, stored.ExpiresAt);
    }

    [Fact]
    public async Task Microsoft_account_deleted_while_validation_is_in_flight_is_not_resurrected_or_launched()
    {
        DateTimeOffset expiry = DateTimeOffset.UtcNow.AddHours(1);
        SaveMicrosoftAccount(expiresAt: expiry, accessToken: "mc-token-fresh", refreshToken: "refresh-fresh", xboxUserId: "xuid-42");
        Vault.SaveOfflineAccount("Steve");
        var handler = new StubHandler((url, _) =>
        {
            if (url != ProfileUrl) throw new InvalidOperationException("有效令牌验证期间不应刷新：" + url);
            Vault.RemoveMicrosoftAccount(ProfileIdCompact);
            return Json(JsonSerializer.Serialize(new { id = ProfileId, name = "Steve" }));
        });
        using var http = new HttpClient(handler);

        (IMinecraftAccount? account, string reason) = await ResolveAsync("Steve", http);

        Assert.Null(account);
        Assert.Contains("找不到账号「Steve」", reason);
        Assert.Contains("可能已被删除", reason);
        Assert.Single(handler.Requests);
        Assert.Empty(Vault.LoadMicrosoftAccounts());
        Assert.Equal(new[] { "Steve" }, Vault.LoadOfflineAccounts().ToArray());
    }

    [Fact]
    public async Task Microsoft_credentials_updated_during_readonly_validation_are_not_overwritten_and_newer_session_is_used()
    {
        DateTimeOffset oldExpiry = DateTimeOffset.UtcNow.AddHours(1);
        DateTimeOffset newExpiry = oldExpiry.AddHours(1);
        SaveMicrosoftAccount(expiresAt: oldExpiry, accessToken: "mc-token-fresh", refreshToken: "refresh-fresh", xboxUserId: "xuid-42");
        var handler = new StubHandler((url, _) =>
        {
            if (url != ProfileUrl) throw new InvalidOperationException("有效令牌验证期间不应刷新：" + url);
            // 模拟另一个流程（例如账号管理页的刷新）在这次只读验证完成之前写入了更新的凭据。
            SaveMicrosoftAccount(expiresAt: newExpiry, accessToken: "mc-token-concurrent", refreshToken: "refresh-concurrent", xboxUserId: "xuid-newer");
            return Json(JsonSerializer.Serialize(new { id = ProfileId, name = "Steve" }));
        });
        using var http = new HttpClient(handler);

        (IMinecraftAccount? account, string reason) = await ResolveAsync("Steve", http);

        Assert.Equal(string.Empty, reason);
        MicrosoftLaunchAccount microsoft = Assert.IsType<MicrosoftLaunchAccount>(account);
        Assert.Equal("mc-token-concurrent", microsoft.AccessToken);
        Assert.Equal("xuid-newer", microsoft.XboxUserId);
        Assert.Equal(newExpiry, microsoft.ExpiresAt);
        Assert.Single(handler.Requests);
        MicrosoftAccount stored = Assert.Single(Vault.LoadMicrosoftAccounts());
        Assert.Equal("mc-token-concurrent", stored.AccessToken);
        Assert.Equal("refresh-concurrent", stored.RefreshToken);
        Assert.Equal(newExpiry, stored.ExpiresAt);
    }

    [Fact]
    public async Task Caller_cancellation_during_microsoft_validation_propagates_without_refresh_or_credential_changes()
    {
        DateTimeOffset expiry = DateTimeOffset.UtcNow.AddHours(1);
        SaveMicrosoftAccount(expiresAt: expiry, accessToken: "mc-token-fresh", refreshToken: "refresh-fresh", xboxUserId: "xuid-42");
        using var cts = new CancellationTokenSource();
        var handler = new StubHandler((url, _) =>
        {
            if (url != ProfileUrl) throw new InvalidOperationException("取消后不应刷新令牌：" + url);
            cts.Cancel();
            throw new OperationCanceledException("caller cancelled", cts.Token);
        });
        using var http = new HttpClient(handler);

        Exception? error = await Record.ExceptionAsync(async () =>
        {
            _ = await ResolveAsync("Steve", http, cts.Token);
        });

        Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.Single(handler.Requests);
        MicrosoftAccount stored = Assert.Single(Vault.LoadMicrosoftAccounts());
        Assert.Equal("refresh-fresh", stored.RefreshToken);
        Assert.Equal(expiry, stored.ExpiresAt);
    }

    // ── Authlib 外置登录（皮肤站） ────────────────────────────────────────────

    [Fact]
    public async Task Authlib_account_with_valid_token_resolves_and_maps_to_authlib_launch_args()
    {
        SaveAuthlib(profileName: "Alex", username: "alex@example.com", accessToken: "authlib-access-old");
        var handler = new StubHandler((url, _) => url == AuthlibValidateUrl
            ? new HttpResponseMessage(HttpStatusCode.NoContent)
            : throw new InvalidOperationException("validate 通过后不应再请求：" + url));
        using var http = new HttpClient(handler);

        (IMinecraftAccount? account, string reason) = await ResolveAsync("Alex", http);

        Assert.Equal(string.Empty, reason);
        AuthlibLaunchAccount authlib = Assert.IsType<AuthlibLaunchAccount>(account);
        Assert.Equal("authlib", authlib.Kind);
        Assert.Equal("Alex", authlib.Username);
        Assert.Equal(AuthlibUuid, authlib.ProfileUuid);
        Assert.Equal("authlib-access-old", authlib.AccessToken);
        Assert.Equal(AuthlibRoot, authlib.ApiRoot);

        // 只做一次 validate；clientToken 使用凭据库持久化的那个（与 AddAccountPanel 登录时一致）。
        CapturedRequest validate = Assert.Single(handler.Requests);
        Assert.Equal("POST", validate.Method);
        Assert.Equal(AuthlibValidateUrl, validate.Url);
        Dictionary<string, string> body = JsonBody(validate.Body);
        Assert.Equal("authlib-access-old", body["accessToken"]);
        string clientToken = Vault.GetOrCreateClientToken();
        Assert.False(string.IsNullOrWhiteSpace(clientToken));
        Assert.Equal(clientToken, body["clientToken"]);
        Assert.DoesNotContain(handler.Requests, request => request.Url == AuthlibRefreshUrl);

        IReadOnlyList<string> modern = BuildModernArgs(authlib);
        AssertPair(modern, "--username", "Alex");
        AssertPair(modern, "--uuid", AuthlibUuidCompact);
        AssertPair(modern, "--accessToken", "authlib-access-old");
        // 外置登录沿用 authlib-injector 新版账户类型：注入器自己也会把 --userType mojang 改写成 msa。
        AssertPair(modern, "--userType", "msa");
        Assert.DoesNotContain("--clientId", modern);
        Assert.DoesNotContain("--xuid", modern);
        IReadOnlyList<string> legacy = BuildLegacyArgs(authlib);
        AssertPair(legacy, "--username", "Alex");
        AssertPair(legacy, "--session", "token:authlib-access-old:" + AuthlibUuidCompact);
    }

    [Fact]
    public async Task Authlib_account_with_rejected_validate_is_refreshed_and_new_token_persisted_for_launch_args()
    {
        SaveAuthlib(profileName: "Alex", username: "alex@example.com", accessToken: "authlib-access-old");
        string clientToken = Vault.GetOrCreateClientToken();
        var handler = new StubHandler((url, _) => url switch
        {
            AuthlibValidateUrl => new HttpResponseMessage(HttpStatusCode.Forbidden),
            AuthlibRefreshUrl => Json(JsonSerializer.Serialize(new
            {
                accessToken = "authlib-access-new",
                clientToken,
                selectedProfile = new { id = AuthlibUuidCompact, name = "Alex" },
            })),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        using var http = new HttpClient(handler);

        (IMinecraftAccount? account, string reason) = await ResolveAsync("Alex", http);

        Assert.Equal(string.Empty, reason);
        AuthlibLaunchAccount authlib = Assert.IsType<AuthlibLaunchAccount>(account);
        Assert.Equal("Alex", authlib.Username);
        Assert.Equal(AuthlibUuid, authlib.ProfileUuid);
        Assert.Equal("authlib-access-new", authlib.AccessToken);
        Assert.Equal(AuthlibRoot, authlib.ApiRoot);

        // validate → refresh 两段；refresh 载荷带旧 accessToken、同一 clientToken 与 requestUser=true。
        Assert.Equal(new[] { AuthlibValidateUrl, AuthlibRefreshUrl }, handler.Requests.Select(request => request.Url).ToArray());
        Dictionary<string, string> validate = JsonBody(handler.Requests[0].Body);
        Assert.Equal("authlib-access-old", validate["accessToken"]);
        Assert.Equal(clientToken, validate["clientToken"]);
        Dictionary<string, string> refresh = JsonBody(handler.Requests[1].Body);
        Assert.Equal("authlib-access-old", refresh["accessToken"]);
        Assert.Equal(clientToken, refresh["clientToken"]);
        Assert.Equal("true", refresh["requestUser"]);

        // 新令牌必须写回凭据库（保活 / 下次启动才能继续用），其它字段不动。
        AuthlibCredential stored = Assert.Single(Vault.LoadAuthlibCredentials());
        Assert.Equal("authlib-access-new", stored.AccessToken);
        Assert.Equal(AuthlibUuid, stored.ProfileUuid);
        Assert.Equal(AuthlibRoot, stored.ApiRoot);
        Assert.Equal("alex@example.com", stored.Username);
        Assert.Equal("Alex", stored.ProfileName);
        Assert.Equal(clientToken, stored.ClientToken);
        Dictionary<string, string> selectedPayload = JsonBody(handler.Requests[1].Body);
        using JsonDocument selectedDocument = JsonDocument.Parse(selectedPayload["selectedProfile"]);
        Assert.Equal(AuthlibUuidCompact, selectedDocument.RootElement.GetProperty("id").GetString());
        Assert.Equal("Alex", selectedDocument.RootElement.GetProperty("name").GetString());

        IReadOnlyList<string> modern = BuildModernArgs(authlib);
        AssertPair(modern, "--accessToken", "authlib-access-new");
        AssertPair(modern, "--uuid", AuthlibUuidCompact);
        IReadOnlyList<string> legacy = BuildLegacyArgs(authlib);
        AssertPair(legacy, "--session", "token:authlib-access-new:" + AuthlibUuidCompact);
    }

    [Fact]
    public async Task Authlib_validate_and_refresh_failure_returns_authlib_expired_reason_without_offline_fallback()
    {
        SaveAuthlib(profileName: "Alex", accessToken: "authlib-access-old");
        Vault.SaveOfflineAccount("Alex");
        var handler = new StubHandler((url, _) => url switch
        {
            AuthlibValidateUrl => new HttpResponseMessage(HttpStatusCode.Forbidden),
            AuthlibRefreshUrl => Json(
                JsonSerializer.Serialize(new { error = "ForbiddenOperationException", errorMessage = "Invalid token." }),
                HttpStatusCode.Forbidden),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        using var http = new HttpClient(handler);

        (IMinecraftAccount? account, string reason) = await ResolveAsync("Alex", http);

        Assert.Null(account);
        Assert.Contains("皮肤站账号「Alex」的登录状态已失效", reason);
        Assert.Contains("重新登录", reason);
        Assert.DoesNotContain("正版账号", reason);
        Assert.Equal(new[] { AuthlibValidateUrl, AuthlibRefreshUrl }, handler.Requests.Select(request => request.Url).ToArray());
        Assert.Equal("authlib-access-old", Assert.Single(Vault.LoadAuthlibCredentials()).AccessToken);
        Assert.Equal(new[] { "Alex" }, Vault.LoadOfflineAccounts().ToArray());
    }

    [Fact]
    public async Task Authlib_validate_timeout_returns_authlib_expired_reason_and_never_falls_back_to_offline()
    {
        SaveAuthlib(profileName: "Alex", accessToken: "authlib-access-old");
        Vault.SaveOfflineAccount("Alex");
        var handler = new StubHandler((_, _) =>
            throw new TaskCanceledException("simulated HttpClient timeout", new TimeoutException()));
        using var http = new HttpClient(handler);

        (IMinecraftAccount? account, string reason) = await ResolveAsync("Alex", http);

        Assert.Null(account);
        Assert.Contains("皮肤站账号「Alex」的登录状态已失效", reason);
        Assert.Contains("超时", reason);
        CapturedRequest request = Assert.Single(handler.Requests);
        Assert.Equal(AuthlibValidateUrl, request.Url);
        Assert.Equal("authlib-access-old", Assert.Single(Vault.LoadAuthlibCredentials()).AccessToken);
        Assert.Equal(new[] { "Alex" }, Vault.LoadOfflineAccounts().ToArray());
    }

    [Fact]
    public async Task Authlib_refresh_succeeds_but_credential_deleted_mid_refresh_returns_missing_and_does_not_resurrect()
    {
        SaveAuthlib(profileName: "Alex", accessToken: "authlib-access-old");
        Vault.SaveOfflineAccount("Alex");
        string clientToken = Vault.GetOrCreateClientToken();
        var handler = new StubHandler((url, _) =>
        {
            if (url == AuthlibRefreshUrl)
            {
                // 刷新请求进行期间，用户删除了这个皮肤站账号。
                Vault.RemoveAuthlibCredential(AuthlibUuid, AuthlibRoot);
                return Json(JsonSerializer.Serialize(new
                {
                    accessToken = "authlib-access-new",
                    clientToken,
                    selectedProfile = new { id = AuthlibUuidCompact, name = "Alex" },
                }));
            }

            return url == AuthlibValidateUrl
                ? new HttpResponseMessage(HttpStatusCode.Forbidden)
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);

        (IMinecraftAccount? account, string reason) = await ResolveAsync("Alex", http);

        Assert.Null(account);
        Assert.Contains("找不到账号「Alex」", reason);
        Assert.Contains("可能已被删除", reason);
        Assert.Equal(new[] { AuthlibValidateUrl, AuthlibRefreshUrl }, handler.Requests.Select(request => request.Url).ToArray());
        Assert.Empty(Vault.LoadAuthlibCredentials());
        Assert.Equal(new[] { "Alex" }, Vault.LoadOfflineAccounts().ToArray());
    }

    [Fact]
    public async Task Authlib_caller_cancellation_propagates_as_operation_canceled_and_keeps_credentials()
    {
        SaveAuthlib(profileName: "Alex", accessToken: "authlib-access-old");
        Vault.SaveOfflineAccount("Alex");
        var handler = new StubHandler((_, _) => throw new InvalidOperationException("取消后不应继续请求"));
        using var http = new HttpClient(handler);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Exception? error = await Record.ExceptionAsync(async () =>
        {
            _ = await ResolveAsync("Alex", http, cts.Token);
        });

        Assert.IsAssignableFrom<OperationCanceledException>(error);
        AuthlibCredential stored = Assert.Single(Vault.LoadAuthlibCredentials());
        Assert.Equal("authlib-access-old", stored.AccessToken);
    }

    [Fact]
    public async Task Authlib_account_matches_by_username_when_profile_name_is_missing()
    {
        SaveAuthlib(profileName: "", username: "alex@example.com", accessToken: "authlib-access-old");
        var handler = new StubHandler((url, _) => url == AuthlibValidateUrl
            ? new HttpResponseMessage(HttpStatusCode.NoContent)
            : new HttpResponseMessage(HttpStatusCode.NotFound));
        using var http = new HttpClient(handler);

        (IMinecraftAccount? account, string reason) = await ResolveAsync("  ALEX@EXAMPLE.COM  ", http);

        Assert.Equal(string.Empty, reason);
        AuthlibLaunchAccount authlib = Assert.IsType<AuthlibLaunchAccount>(account);
        Assert.Equal("alex@example.com", authlib.Username);
        Assert.Equal(AuthlibUuid, authlib.ProfileUuid);
        Assert.Single(handler.Requests);
    }

    // ── 离线账号 ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Offline_account_resolves_without_network_and_maps_to_legacy_launch_args()
    {
        Vault.SaveOfflineAccount("qa_offline");
        var handler = new StubHandler((url, _) => throw new InvalidOperationException("离线账号解析不应触网：" + url));
        using var http = new HttpClient(handler);
        string expectedUuid = OfflineUuid("qa_offline");

        (IMinecraftAccount? account, string reason) = await ResolveAsync("qa_offline", http);

        Assert.Equal(string.Empty, reason);
        OfflineAccount offline = Assert.IsType<OfflineAccount>(account);
        Assert.Equal("offline", offline.Kind);
        Assert.Equal("qa_offline", offline.Username);
        Assert.Equal(expectedUuid, offline.Uuid);
        Assert.Equal("0", offline.AccessToken);
        Assert.Equal("legacy", offline.UserType);
        Assert.Empty(handler.Requests);

        IReadOnlyList<string> modern = BuildModernArgs(offline);
        AssertPair(modern, "--username", "qa_offline");
        AssertPair(modern, "--uuid", expectedUuid);
        AssertPair(modern, "--accessToken", "0");
        AssertPair(modern, "--userType", "legacy");
        AssertPair(modern, "--versionType", "release");
        // 离线账号没有 clientId / xuid：占位符连同前面的标志一起省略，而不是留空值参数。
        Assert.DoesNotContain("--clientId", modern);
        Assert.DoesNotContain("--xuid", modern);
        Assert.DoesNotContain("${", string.Join(" ", modern));

        IReadOnlyList<string> legacy = BuildLegacyArgs(offline);
        AssertPair(legacy, "--username", "qa_offline");
        AssertPair(legacy, "--session", "token:0:" + expectedUuid);
    }

    [Fact]
    public async Task Offline_account_lookup_is_case_insensitive_and_trims_selection_and_resolves_to_stored_name()
    {
        Vault.SaveOfflineAccount("qa_offline");
        var handler = new StubHandler((url, _) => throw new InvalidOperationException("离线账号解析不应触网：" + url));
        using var http = new HttpClient(handler);

        (IMinecraftAccount? account, string reason) = await ResolveAsync("  QA_OFFLINE  ", http);

        Assert.Equal(string.Empty, reason);
        OfflineAccount offline = Assert.IsType<OfflineAccount>(account);
        // 启动身份取凭据库里存的原始大小写，而不是用户选择时传进来的大小写。
        Assert.Equal("qa_offline", offline.Username);
        Assert.Equal(OfflineUuid("qa_offline"), offline.Uuid);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Deleted_or_unknown_offline_account_returns_missing_reason_without_any_fallback()
    {
        Vault.SaveOfflineAccount("qa_offline");
        Vault.SaveOfflineAccount("other_account");
        Assert.True(Vault.RemoveOfflineAccount("qa_offline"));
        var handler = new StubHandler((url, _) => throw new InvalidOperationException("不应触网：" + url));
        using var http = new HttpClient(handler);

        (IMinecraftAccount? account, string reason) = await ResolveAsync("qa_offline", http);

        Assert.Null(account);
        Assert.Contains("找不到账号「qa_offline」", reason);
        Assert.Contains("可能已被删除", reason);
        Assert.Empty(handler.Requests);
        // 没有回落到其它离线账号。
        Assert.Equal(new[] { "other_account" }, Vault.LoadOfflineAccounts().ToArray());

        (IMinecraftAccount? unknown, string unknownReason) = await ResolveAsync("never_added", http);
        Assert.Null(unknown);
        Assert.Contains("找不到账号「never_added」", unknownReason);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Empty_or_whitespace_selection_returns_no_account_reason_without_reading_vault_or_network()
    {
        Vault.SaveOfflineAccount("qa_offline");
        var handler = new StubHandler((url, _) => throw new InvalidOperationException("不应触网：" + url));
        using var http = new HttpClient(handler);

        foreach (string? selection in new[] { null, "", "   " })
        {
            (IMinecraftAccount? account, string reason) = await ResolveAsync(selection, http);
            Assert.Null(account);
            Assert.Contains("没有选择账号", reason);
        }

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Invalid_offline_name_in_vault_is_rejected_without_creating_account_or_falling_back()
    {
        // 凭据库只校验非空：手工改库塞进非法名时，解析必须失败给出可读原因，绝不能拿非法身份启动。
        Vault.SaveOfflineAccount("bad name!");
        Vault.SaveOfflineAccount("valid_name");
        var handler = new StubHandler((url, _) => throw new InvalidOperationException("不应触网：" + url));
        using var http = new HttpClient(handler);

        (IMinecraftAccount? account, string reason) = await ResolveAsync("bad name!", http);

        Assert.Null(account);
        Assert.Contains("离线用户名必须为", reason);
        Assert.DoesNotContain("valid_name", reason);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Account_precedence_prefers_microsoft_then_authlib_then_offline_for_same_display_name()
    {
        SaveMicrosoftAccount(username: "Shared", expiresAt: DateTimeOffset.UtcNow.AddHours(1),
            accessToken: "ms-access-priority", refreshToken: "refresh-priority", xboxUserId: "xuid-priority");
        SaveAuthlib(profileName: "Shared", username: "shared@example.com", accessToken: "authlib-token");
        Vault.SaveOfflineAccount("Shared");
        var handler = new StubHandler((url, _) => url switch
        {
            ProfileUrl => Json(JsonSerializer.Serialize(new { id = ProfileId, name = "Shared" })),
            AuthlibValidateUrl => new HttpResponseMessage(HttpStatusCode.NoContent),
            _ => throw new InvalidOperationException("不应请求：" + url)
        });
        using var http = new HttpClient(handler);

        // 1) 正版优先：未过期仍在线确认档案，不刷新，不 validate 皮肤站。
        (IMinecraftAccount? first, _) = await ResolveAsync("Shared", http);
        MicrosoftLaunchAccount microsoft = Assert.IsType<MicrosoftLaunchAccount>(first);
        Assert.Equal("ms-access-priority", microsoft.AccessToken);
        CapturedRequest profile = Assert.Single(handler.Requests);
        Assert.Equal(ProfileUrl, profile.Url);
        Assert.Equal("Bearer ms-access-priority", profile.Authorization);

        // 2) 去掉正版后，皮肤站账号优先于同名离线账号。
        Assert.True(Vault.RemoveMicrosoftAccount(ProfileIdCompact));
        (IMinecraftAccount? second, _) = await ResolveAsync("Shared", http);
        AuthlibLaunchAccount authlib = Assert.IsType<AuthlibLaunchAccount>(second);
        Assert.Equal("authlib-token", authlib.AccessToken);
        CapturedRequest validate = Assert.Single(handler.Requests, request => request.Url == AuthlibValidateUrl);
        Assert.Equal("POST", validate.Method);
        Assert.Equal(2, handler.Requests.Count);

        // 3) 再去掉皮肤站账号，才落到离线账号。
        Assert.True(Vault.RemoveAuthlibCredential(AuthlibUuid, AuthlibRoot));
        (IMinecraftAccount? third, string reason) = await ResolveAsync("Shared", http);
        OfflineAccount offline = Assert.IsType<OfflineAccount>(third);
        Assert.Equal("Shared", offline.Username);
        Assert.Equal(string.Empty, reason);
        // 离线身份不发请求：仍只有先前的一次档案验证和一次皮肤站 validate。
        Assert.Equal(2, handler.Requests.Count);
    }

    // ── 离线链路端到端（真实默认 vault 路径 + 真实 AccountStore + 真实参数装配） ──

    [Fact]
    public async Task Offline_account_saved_through_default_vault_path_resolves_via_public_resolver_and_builds_launch_args()
    {
        // 复刻 AddAccountPanel.AddOfflineAccount 的真实落库调用：new MinecraftTokenHandle().SaveOfflineAccount(name)。
        // 通过反射把「默认凭据库目录」临时切到隔离目录（与 PageFeatureAuditCoreTests.AccountVaultScope 同一手法），
        // 全程不读写真实 %APPDATA%\Mofumofu。
        using var vault = new DefaultVaultScope(Path.Combine(_dir, "default-vault"));
        new MinecraftTokenHandle().SaveOfflineAccount("qa_e2e");
        string expectedUuid = OfflineUuid("qa_e2e");
        Assert.True(File.Exists(Path.Combine(vault.VaultDirectory, "accounts.token")));
        Assert.Equal(new[] { "qa_e2e" }, new MinecraftTokenHandle().LoadOfflineAccounts().ToArray());

        // 生产公开入口（不注入传输层 / 目录）：离线账号解析不应产生任何网络请求，也不应因无网络而失败。
        (IMinecraftAccount? account, string reason) = await LaunchAccountResolver.ResolveAsync("qa_e2e");

        Assert.Equal(string.Empty, reason);
        OfflineAccount offline = Assert.IsType<OfflineAccount>(account);
        Assert.Equal("offline", offline.Kind);
        Assert.Equal("qa_e2e", offline.Username);
        Assert.Equal(expectedUuid, offline.Uuid);
        Assert.Equal("0", offline.AccessToken);
        Assert.Equal("legacy", offline.UserType);

        // 真实启动参数：现代档案（1.20.1 风格）与旧版档案两条路径都带上离线身份。
        IReadOnlyList<string> modern = BuildModernArgs(offline);
        AssertPair(modern, "--username", "qa_e2e");
        AssertPair(modern, "--uuid", expectedUuid);
        AssertPair(modern, "--accessToken", "0");
        AssertPair(modern, "--userType", "legacy");
        Assert.DoesNotContain("--clientId", modern);
        Assert.DoesNotContain("--xuid", modern);
        IReadOnlyList<string> legacy = BuildLegacyArgs(offline);
        AssertPair(legacy, "--username", "qa_e2e");
        AssertPair(legacy, "--session", "token:0:" + expectedUuid);

        // 再次通过默认路径新建 handle 仍能读出同一账号（落盘生效，不是内存态）。
        Assert.Equal(new[] { "qa_e2e" }, new MinecraftTokenHandle().LoadOfflineAccounts().ToArray());
    }

    // ── 启动参数装配（真实 MinecraftArgumentBuilder） ─────────────────────────

    private IReadOnlyList<string> BuildModernArgs(IMinecraftAccount account)
    {
        var profile = new LaunchProfile
        {
            Id = "fabric-1.20.1",
            MinecraftDirectory = _dir,
            SourceId = "fabric-loader-0.15.11-1.20.1",
            InheritsFrom = "1.20.1",
            ClientVersion = "",
            ClientJarVersionId = "1.20.1",
            AssetsId = "17",
            MainClass = "net.fabricmc.loader.impl.launch.knot.KnotClient",
            VersionType = "release",
            JvmArguments = JsonElements("""
                ["-Djava.library.path=${natives_directory}", "-Dminecraft.launcher.brand=${launcher_name}", "-Dminecraft.launcher.version=${launcher_version}", "-cp", "${classpath}"]
                """),
            GameArguments = JsonElements("""
                ["--username", "${auth_player_name}", "--version", "${version_name}", "--gameDir", "${game_directory}", "--assetsDir", "${assets_root}", "--assetIndex", "${assets_index_name}", "--uuid", "${auth_uuid}", "--accessToken", "${auth_access_token}", "--clientId", "${clientid}", "--xuid", "${auth_xuid}", "--userType", "${user_type}", "--versionType", "${version_type}"]
                """),
        };
        return new MinecraftArgumentBuilder().Build(
            profile,
            NewOptions(),
            account,
            Path.Combine(_dir, "natives"),
            ["C:/libs/a.jar"],
            profile.MainClass);
    }

    private IReadOnlyList<string> BuildLegacyArgs(IMinecraftAccount account)
    {
        var profile = new LaunchProfile
        {
            Id = "1.5.2",
            MinecraftDirectory = _dir,
            ClientVersion = "1.5.2",
            ClientJarVersionId = "1.5.2",
            AssetsId = "legacy",
            MainClass = "net.minecraft.client.Minecraft",
            LegacyGameArguments = "--username ${auth_player_name} --session ${auth_session} --gameDir ${game_directory} --assetsDir ${game_assets} --width ${resolution_width} --height ${resolution_height}",
        };
        return new MinecraftArgumentBuilder().Build(
            profile,
            NewOptions(),
            account,
            Path.Combine(_dir, "natives"),
            ["C:/libs/a.jar"],
            profile.MainClass);
    }

    private MinecraftLaunchOptions NewOptions() => new()
    {
        MinecraftDirectory = _dir,
        VersionId = "instance",
        WindowWidth = 854,
        WindowHeight = 480,
        MinimumMemoryMb = 512,
        MaximumMemoryMb = 2048,
        LauncherName = "Mofumofu",
        LauncherVersion = "Mofumofu/0.1.0",
        JvmTuning = MinecraftArgumentBuilder.TuningOff,
    };

    // ── 隔离 vault / 假传输层 ─────────────────────────────────────────────────

    private AccountStore Vault => new(new MinecraftTokenCrypto(_dir));

    private Task<(IMinecraftAccount? Account, string Reason)> ResolveAsync(
        string? name, HttpClient http, CancellationToken cancellationToken = default)
        => LaunchAccountResolver.ResolveAsync(
            name, cancellationToken: cancellationToken, storageDirectory: _dir, httpClient: http);

    private MicrosoftAccount SaveMicrosoftAccount(
        string username = "Steve",
        DateTimeOffset? expiresAt = null,
        string accessToken = "old-mc-access",
        string refreshToken = "old-refresh",
        string xboxUserId = "old-xuid")
    {
        var account = new MicrosoftAccount
        {
            Username = username,
            Uuid = ProfileIdCompact,
            AccessToken = accessToken,
            RefreshToken = refreshToken,
            XboxUserId = xboxUserId,
            ClientId = MinecraftTokenHandle.DefaultClientId,
            ExpiresAt = expiresAt ?? DateTimeOffset.UtcNow.AddHours(-1),
        };
        Vault.SaveMicrosoftAccount(account);
        return account;
    }

    private AuthlibCredential SaveAuthlib(
        string profileName = "Alex",
        string username = "alex@example.com",
        string accessToken = "authlib-access-old",
        string uuid = AuthlibUuid)
    {
        var credential = new AuthlibCredential
        {
            Username = username,
            ProfileName = profileName,
            ProfileUuid = uuid,
            AccessToken = accessToken,
            ApiRoot = AuthlibRoot,
            ServerName = "SkinSite",
        };
        Vault.SaveAuthlibCredential(credential);
        return credential;
    }

    private static string OfflineUuid(string username)
    {
        // 独立实现离线 UUID 规则（OfflinePlayer:<name> 的 MD5，版本位置 3 / variant 10），不复用产品代码。
        byte[] hash = MD5.HashData(Encoding.UTF8.GetBytes("OfflinePlayer:" + username));
        hash[6] = (byte)((hash[6] & 0x0F) | 0x30);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return Convert.ToHexStringLower(hash);
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage MsSuccess(
        string url,
        string newRefresh = "rotated-refresh",
        string newMcToken = "new-mc-token",
        string newXuid = "xuid-new") => url switch
    {
        TokenUrl => Json(JsonSerializer.Serialize(new
        {
            access_token = "new-ms-access",
            refresh_token = newRefresh,
            expires_in = 3600,
        })),
        XboxUrl => Json(JsonSerializer.Serialize(new
        {
            Token = "xbl-new",
            DisplayClaims = new { xui = new[] { new { uhs = "uhs-new" } } },
        })),
        XstsUrl => Json(JsonSerializer.Serialize(new
        {
            Token = "xsts-new",
            DisplayClaims = new { xui = new[] { new { xid = newXuid, uhs = "uhs-new" } } },
        })),
        MinecraftLoginUrl => Json(JsonSerializer.Serialize(new
        {
            access_token = newMcToken,
            expires_in = 7200,
        })),
        EntitlementsUrl => Json("{\"items\":[{\"name\":\"game_minecraft\"}]}"),
        LicenseUrl => Json("{\"items\":[]}"),
        ProfileUrl => Json(JsonSerializer.Serialize(new { id = ProfileId, name = "Steve" })),
        _ => new HttpResponseMessage(HttpStatusCode.NotFound),
    };

    private static Dictionary<string, string> FormBody(string body)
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

    private static Dictionary<string, string> JsonBody(string body)
    {
        using JsonDocument document = JsonDocument.Parse(body);
        return document.RootElement.EnumerateObject().ToDictionary(
            property => property.Name,
            property => property.Value.ValueKind == JsonValueKind.String
                ? property.Value.GetString() ?? string.Empty
                : property.Value.GetRawText());
    }

    private static List<JsonElement> JsonElements(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.EnumerateArray().Select(element => element.Clone()).ToList();
    }

    private static void AssertPair(IReadOnlyList<string> arguments, string flag, string value)
    {
        for (int index = 0; index + 1 < arguments.Count; index++)
        {
            if (arguments[index] == flag && arguments[index + 1] == value)
            {
                return;
            }
        }

        Assert.Fail("启动参数里找不到 " + flag + " " + value + "：\n" + string.Join("\n", arguments));
    }

    /// <summary>把默认凭据库目录与主密钥缓存临时切到隔离目录；Dispose 后还原，绝不碰真实 %APPDATA%\Mofumofu。</summary>
    private sealed class DefaultVaultScope : IDisposable
    {
        private static readonly Type Crypto = typeof(MinecraftTokenCrypto);
        private static readonly FieldInfo DirField = Crypto.GetField("_resolvedDefaultDirectory", BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly FieldInfo RootField = Crypto.GetField("_resolvedDefaultDataRoot", BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly FieldInfo KeyField = Crypto.GetField("_masterKey", BindingFlags.NonPublic | BindingFlags.Static)!;

        private readonly object? _oldDirectory = DirField.GetValue(null);
        private readonly object? _oldDataRoot = RootField.GetValue(null);
        private readonly object? _oldKey = KeyField.GetValue(null);

        public DefaultVaultScope(string directory)
        {
            System.IO.Directory.CreateDirectory(directory);
            VaultDirectory = directory;
            DirField.SetValue(null, directory);
            RootField.SetValue(null, YamlRead.DataRoot);
            KeyField.SetValue(null, null);
        }

        public string VaultDirectory { get; }

        public void Dispose()
        {
            DirField.SetValue(null, _oldDirectory);
            RootField.SetValue(null, _oldDataRoot);
            KeyField.SetValue(null, _oldKey);
        }
    }

    private sealed record CapturedRequest(string Method, string Url, string Body, string? Authorization = null);

    /// <summary>离线假传输层：记录每次请求的方法 / URL / 请求体后交给 responder；不发出任何真实网络请求。</summary>
    private sealed class StubHandler(Func<string, string, HttpResponseMessage> responder) : HttpMessageHandler
    {
        private readonly object _gate = new();
        private readonly List<CapturedRequest> _requests = [];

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
            string url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            lock (_gate)
            {
                string? authorization = request.Headers.Authorization?.ToString();
                _requests.Add(new CapturedRequest(request.Method.Method, url, body, authorization));
            }

            cancellationToken.ThrowIfCancellationRequested();
            return responder(url, body);
        }
    }
}
