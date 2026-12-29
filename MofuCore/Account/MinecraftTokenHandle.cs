using System.Buffers.Text;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

using MofuCore.Config;
namespace MofuCore.Account;

public class MinecraftTokenHandle
{
    private const int StreamCopyBufferSize = 1024;

    public const string DefaultClientId = "427f0a7c-9edd-40ba-a0ec-f189f8328418";
    public const string ClientIdEnvironmentVariable = "MOFUCORE_MSA_CLIENT_ID";
    private const string MicrosoftScope = "XboxLive.signin offline_access";

    private const string DeviceCodeEndpoint = "https://login.microsoftonline.com/consumers/oauth2/v2.0/devicecode";
    private const string TokenEndpoint = "https://login.microsoftonline.com/consumers/oauth2/v2.0/token";
    private const string AuthorizeEndpoint = "https://login.microsoftonline.com/consumers/oauth2/v2.0/authorize";
    private const string XboxLiveAuthenticateUrl = "https://user.auth.xboxlive.com/user/authenticate";
    private const string XstsAuthorizeUrl = "https://xsts.auth.xboxlive.com/xsts/authorize";
    private const string MinecraftLoginUrl = "https://api.minecraftservices.com/authentication/login_with_xbox";
    private const string MinecraftProfileUrl = "https://api.minecraftservices.com/minecraft/profile";
    private const string MinecraftEntitlementsUrl = "https://api.minecraftservices.com/entitlements/mcstore";
    private const string MinecraftLicenseUrl = "https://api.minecraftservices.com/entitlements/license";

    private const int DeviceCodeTransientRetryLimit = 3;

    // Xbox Live / XSTS / Minecraft 登录的瞬时故障：仅对无副作用的认证交换重试，不重试 OAuth 授权码兑换。
    private const int XboxTransientAttemptLimit = 3;

    private static readonly TimeSpan XboxTransientRetryDelay = TimeSpan.FromMilliseconds(250);

    private static readonly TimeSpan XboxTransientRetryMaxDelay = TimeSpan.FromSeconds(3);

    private static readonly TimeSpan BrowserLoginTimeout = TimeSpan.FromMinutes(10);

    private const int LoopbackListenRetryLimit = 5;

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    /// <summary>
    /// 发往 Xbox Live 的请求必须保持 PascalCase（RelyingParty/Properties/RpsTicket）。
    /// .NET 的 <c>JsonContent.Create</c> 默认使用 Web 命名策略（camelCase），Xbox Live 会直接返回
    /// HTTP 400 且响应体为空；这里显式不套用命名策略，与 NekoLauncher 的 Go 实现保持一致。
    /// </summary>
    private static readonly JsonSerializerOptions RequestJsonOptions = new() { PropertyNamingPolicy = null };

    private static readonly HttpClient SharedDefaultHttpClient = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    {
        Timeout = NetworkDefaults.HttpRequestTimeout,
    };

    private readonly HttpClient _http;
    private readonly MinecraftTokenCrypto _crypto;
    private readonly AccountStore _store;

    public MinecraftTokenHandle(
        string? clientId = null,
        HttpClient? httpClient = null,
        MinecraftTokenCrypto? crypto = null,
        string? storageDirectory = null)
    {
        string overrideClientId = Environment.GetEnvironmentVariable(ClientIdEnvironmentVariable)?.Trim() ?? string.Empty;
        ClientId = string.IsNullOrWhiteSpace(clientId)
            ? (overrideClientId.Length > 0 ? overrideClientId : DefaultClientId)
            : clientId!.Trim();
        _http = httpClient ?? SharedDefaultHttpClient;
        _crypto = crypto ?? new MinecraftTokenCrypto(storageDirectory);
        _store = new AccountStore(_crypto);
        Authlib = new AuthlibAccountManage(_http, _crypto.StorageDirectory);
    }

    public string ClientId { get; }

    public MinecraftTokenCrypto Crypto => _crypto;

    public AuthlibAccountManage Authlib { get; }

    public async Task<DeviceCodeInfo> RequestDeviceCodeAsync(CancellationToken cancellationToken = default)
    {
        Dictionary<string, string> form = new()
        {
            ["client_id"] = ClientId,
            ["scope"] = MicrosoftScope,
        };
        (HttpStatusCode statusCode, string body) = await PostFormAsync(DeviceCodeEndpoint, form, cancellationToken)
            .ConfigureAwait(false);
        if ((int)statusCode is < 200 or >= 300)
        {
            throw new MicrosoftAuthenticationException($"请求设备码失败（HTTP {(int)statusCode}）。");
        }

        DeviceCodePayload? payload = Deserialize<DeviceCodePayload>(body);
        if (payload is null || string.IsNullOrWhiteSpace(payload.DeviceCode))
        {
            throw new MicrosoftAuthenticationException("设备码响应格式不正确。");
        }

        int expiresIn = payload.ExpiresIn < 1 ? 1 : payload.ExpiresIn;
        int interval = payload.Interval < 1 ? 1 : payload.Interval;
        return new DeviceCodeInfo
        {
            UserCode = payload.UserCode,
            VerificationUri = payload.VerificationUri,
            DeviceCode = payload.DeviceCode,
            ExpiresIn = TimeSpan.FromSeconds(expiresIn),
            PollIntervalSeconds = interval,
        };
    }

    public async Task<MicrosoftAccount> AuthenticateAsync(
        Func<DeviceCodeInfo, CancellationToken, Task>? deviceCodeHandler = null,
        Action<LoginStep>? onStep = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            DeviceCodeInfo deviceCode = await RequestDeviceCodeAsync(cancellationToken).ConfigureAwait(false);
            if (deviceCodeHandler is not null)
            {
                await deviceCodeHandler(deviceCode, cancellationToken).ConfigureAwait(false);
            }

            (string accessToken, string refreshToken) = await PollForTokenAsync(deviceCode, cancellationToken)
                .ConfigureAwait(false);
            onStep?.Invoke(LoginStep.MicrosoftToken);
            MicrosoftAccount account = await ExchangeForMinecraftAccountAsync(accessToken, refreshToken, onStep, cancellationToken)
                .ConfigureAwait(false);
            // 与浏览器登录一致：成功登录后自动加密落库，调用方无需再补一次保存。
            SaveMicrosoftAccount(account);
            return account;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (MicrosoftAuthenticationException)
        {
            throw;
        }
        catch (TaskCanceledException e)
        {
            // HttpClient.Timeout 抛 TaskCanceledException：包装成可读的认证错误，不把「任务已取消」抛给界面。
            throw new MicrosoftAuthenticationException(
                "登录超时：连接 Microsoft 认证服务超时，请检查网络后重试。", string.Empty, e);
        }
        catch (HttpRequestException e)
        {
            throw new MicrosoftAuthenticationException(
                "登录过程中网络请求失败：" + RedactSecrets(e.Message), string.Empty, e);
        }
        catch (JsonException e)
        {
            throw new MicrosoftAuthenticationException(
                "登录服务返回了无法解析的响应：" + RedactSecrets(e.Message), string.Empty, e);
        }
    }

    public Task<MicrosoftAccount> AuthenticateAsync(
        Func<DeviceCodeInfo, CancellationToken, Task>? deviceCodeHandler,
        CancellationToken cancellationToken)
        => AuthenticateAsync(deviceCodeHandler, null, cancellationToken);

    private async Task<(string AccessToken, string RefreshToken)> PollForTokenAsync(
        DeviceCodeInfo deviceCode,
        CancellationToken cancellationToken)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow.Add(deviceCode.ExpiresIn);
        int pollIntervalSeconds = deviceCode.PollIntervalSeconds;
        int transientFailures = 0;

        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(TimeSpan.FromSeconds(pollIntervalSeconds), cancellationToken).ConfigureAwait(false);

            Dictionary<string, string> form = new()
            {
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
                ["client_id"] = ClientId,
                ["device_code"] = deviceCode.DeviceCode,
            };

            string body;
            try
            {
                (_, body) = await PostFormAsync(TokenEndpoint, form, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException)
            {
                // 网络抖动（超时/连接重置）不终止登录：用户还在浏览器里输入验证码；连续失败达到上限才放弃。
                cancellationToken.ThrowIfCancellationRequested();
                if (++transientFailures > DeviceCodeTransientRetryLimit * 3)
                {
                    throw new MicrosoftAuthenticationException(
                        "设备码登录失败：网络持续不可用，请检查网络后重试。", "network_error") { IsTransient = true };
                }
                continue;
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (++transientFailures > DeviceCodeTransientRetryLimit * 3)
                {
                    throw new MicrosoftAuthenticationException(
                        "设备码登录失败：连接令牌服务持续超时，请稍后重试。", "timeout_error") { IsTransient = true };
                }
                continue;
            }

            TokenPayload? token = TryDeserialize<TokenPayload>(body);
            if (token is null)
            {
                if (++transientFailures <= DeviceCodeTransientRetryLimit)
                {
                    continue;
                }

                throw new MicrosoftAuthenticationException("令牌服务返回了无法解析的响应。");
            }

            if (!string.IsNullOrWhiteSpace(token.AccessToken))
            {
                return (token.AccessToken, token.RefreshToken);
            }

            switch (token.Error)
            {
                case "authorization_pending":
                    // 收到正常的服务端 JSON 响应说明链路恢复：清零连续瞬时失败计数。
                    transientFailures = 0;
                    continue;
                case "slow_down":
                    transientFailures = 0;
                    pollIntervalSeconds += 5;
                    continue;
                case "server_error":
                    if (++transientFailures <= DeviceCodeTransientRetryLimit)
                    {
                        continue;
                    }

                    throw new MicrosoftAuthenticationException(
                        "设备码登录失败：令牌服务持续返回 server_error，请稍后重试。", token.Error);
                case "authorization_declined":
                    throw new MicrosoftAuthenticationException(
                        "你在浏览器中拒绝了授权请求。", MicrosoftAuthErrorCodes.AuthorizationDeclined);
                case "expired_token":
                    throw new MicrosoftAuthenticationException(
                        "设备码已过期，请重新开始登录。", MicrosoftAuthErrorCodes.DeviceCodeExpired);
                case "bad_verification_code":
                    throw new MicrosoftAuthenticationException(
                        "设备码无效，请重新开始登录。", "bad_verification_code");
                default:
                    string description = string.IsNullOrWhiteSpace(token.ErrorDescription)
                        ? (string.IsNullOrWhiteSpace(token.Error) ? "未知错误" : token.Error)
                        : token.ErrorDescription;
                    throw new MicrosoftAuthenticationException(
                        $"设备码登录失败：{Truncate(RedactSecrets(description), 200)}", token.Error ?? string.Empty);
            }
        }

        throw new MicrosoftAuthenticationException(
            "设备码登录超时，请重试。", MicrosoftAuthErrorCodes.DeviceCodeExpired);
    }

    public static Task<MicrosoftAccount> StartBrowserLoginAsync(
        Func<string, Task> openLoginPage,
        IProgress<LoginStep>? onStep = null,
        CancellationToken cancellationToken = default)
        => StartBrowserLoginAsync(openLoginPage, onStep, cancellationToken,
            httpClient: null, storageDirectory: null, clientId: null, browserLoginTimeout: null);

    /// <summary>
    /// 可注入传输层 / 凭据目录 / 超时的浏览器登录入口，供确定性离线测试走完整条 loopback 链路；
    /// 生产入口仍是上面的三参重载，默认使用系统 HttpClient、默认凭据库与 10 分钟超时。
    /// </summary>
    internal static Task<MicrosoftAccount> StartBrowserLoginAsync(
        Func<string, Task> openLoginPage,
        IProgress<LoginStep>? onStep,
        CancellationToken cancellationToken,
        HttpClient? httpClient,
        string? storageDirectory,
        string? clientId,
        TimeSpan? browserLoginTimeout)
    {
        if (openLoginPage is null)
        {
            throw new MicrosoftAuthenticationException("缺少打开登录页的回调，无法开始浏览器登录。");
        }

        MinecraftTokenHandle handle = new(clientId, httpClient, null, storageDirectory);
        return handle.StartBrowserLoginCoreAsync(openLoginPage, onStep, cancellationToken,
            browserLoginTimeout ?? BrowserLoginTimeout);
    }

    private async Task<MicrosoftAccount> StartBrowserLoginCoreAsync(
        Func<string, Task> openLoginPage,
        IProgress<LoginStep>? onStep,
        CancellationToken cancellationToken,
        TimeSpan timeout)
    {
        using CancellationTokenSource timeoutCts =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        CancellationToken token = timeoutCts.Token;

        string verifier = CreateRandomUrlSafeString(48);
        string state = CreateRandomUrlSafeString(32);
        LoopbackCallbackServer? server = null;
        try
        {
            server = LoopbackCallbackServer.Start(state);
            string redirectUri = $"http://localhost:{server.Port}/callback";
            string authorizeUrl = BuildAuthorizeUrl(redirectUri, CreatePkceChallenge(verifier), state);

            await openLoginPage(authorizeUrl).ConfigureAwait(false);

            OAuthCallbackResult result = await server.WaitForCallbackAsync(token).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(result.ErrorCode))
            {
                throw CreateOAuthCallbackError(result.ErrorCode, result.ErrorDescription);
            }
            if (!string.Equals(result.State, state, StringComparison.Ordinal))
            {
                throw new MicrosoftAuthenticationException("登录回调校验失败（state 不匹配），请重试。", "state_mismatch");
            }
            if (string.IsNullOrWhiteSpace(result.Code))
            {
                throw new MicrosoftAuthenticationException("登录回调缺少授权码，请重试。", "missing_code");
            }
            onStep?.Report(LoginStep.Authorized);

            (string accessToken, string refreshToken) = await RequestTokenByAuthorizationCodeAsync(
                result.Code, verifier, redirectUri, token).ConfigureAwait(false);
            onStep?.Report(LoginStep.MicrosoftToken);

            MicrosoftAccount account = await ExchangeForMinecraftAccountAsync(
                accessToken, refreshToken, step => onStep?.Report(step), token).ConfigureAwait(false);
            SaveMicrosoftAccount(account);
            return account;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            throw new MicrosoftAuthenticationException("登录超时（10 分钟），请重试。", "browser_login_timeout");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 调用方取消（用户点取消 / 关闭登录窗）：原样传播，界面据此显示「已取消登录」。
            throw;
        }
        catch (TaskCanceledException e)
        {
            // HttpClient.Timeout 抛的是 TaskCanceledException（不是 HttpRequestException）：
            // 不包装会冒到界面被当成「已取消登录」，把网络超时误报成用户取消。
            throw new MicrosoftAuthenticationException(
                "登录超时：连接 Microsoft 认证服务超时，请检查网络后重试。", string.Empty, e);
        }
        catch (HttpRequestException e)
        {
            throw new MicrosoftAuthenticationException(
                "登录过程中网络请求失败：" + RedactSecrets(e.Message), string.Empty, e);
        }
        catch (JsonException e)
        {
            throw new MicrosoftAuthenticationException(
                "登录服务返回了无法解析的响应：" + RedactSecrets(e.Message), string.Empty, e);
        }
        finally
        {
            server?.Dispose();
        }
    }

    private async Task<(string AccessToken, string RefreshToken)> RequestTokenByAuthorizationCodeAsync(
        string code,
        string verifier,
        string redirectUri,
        CancellationToken cancellationToken)
    {
        Dictionary<string, string> form = new()
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = ClientId,
            ["code"] = code,
            ["code_verifier"] = verifier,
            ["redirect_uri"] = redirectUri,
            ["scope"] = MicrosoftScope,
        };
        (HttpStatusCode statusCode, string body) = await PostFormAsync(TokenEndpoint, form, cancellationToken)
            .ConfigureAwait(false);
        TokenPayload token = Deserialize<TokenPayload>(body);
        if ((int)statusCode is < 200 or >= 300 || string.IsNullOrWhiteSpace(token.AccessToken))
        {
            string detail = string.IsNullOrWhiteSpace(token.ErrorDescription)
                ? (string.IsNullOrWhiteSpace(token.Error) ? "未知错误" : token.Error)
                : token.ErrorDescription;
            throw new MicrosoftAuthenticationException(
                $"换取 Microsoft 令牌失败（HTTP {(int)statusCode}）：{Truncate(RedactSecrets(detail), 200)}",
                token.Error ?? string.Empty);
        }
        if (string.IsNullOrWhiteSpace(token.RefreshToken))
        {
            throw new MicrosoftAuthenticationException("授权服务未返回刷新令牌，请重试登录。");
        }

        return (token.AccessToken, token.RefreshToken);
    }

    private string BuildAuthorizeUrl(string redirectUri, string codeChallenge, string state)
    {
        Dictionary<string, string> query = new()
        {
            ["client_id"] = ClientId,
            ["response_type"] = "code",
            ["redirect_uri"] = redirectUri,
            ["scope"] = MicrosoftScope,
            ["state"] = state,
            ["code_challenge"] = codeChallenge,
            ["code_challenge_method"] = "S256",
            ["prompt"] = "select_account",
        };
        string queryString = string.Join("&", query.Select(pair =>
            Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value)));
        return AuthorizeEndpoint + "?" + queryString;
    }

    private static string CreateRandomUrlSafeString(int byteCount)
        => Base64UrlEncode(RandomNumberGenerator.GetBytes(byteCount));

    private static string CreatePkceChallenge(string verifier)
        => Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    private static string Base64UrlEncode(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static MicrosoftAuthenticationException CreateOAuthCallbackError(string code, string description)
    {
        string message;
        if (string.Equals(code, "access_denied", StringComparison.OrdinalIgnoreCase))
        {
            message = "你在登录页拒绝了授权请求。";
        }
        else if (!string.IsNullOrWhiteSpace(description))
        {
            message = $"微软登录页返回错误：{description}（{code}）";
        }
        else
        {
            message = $"微软登录页返回错误：{code}";
        }

        return new MicrosoftAuthenticationException(RedactSecrets(message), code);
    }

    private sealed class OAuthCallbackResult
    {
        public string Code { get; init; } = string.Empty;
        public string State { get; init; } = string.Empty;
        public string ErrorCode { get; init; } = string.Empty;
        public string ErrorDescription { get; init; } = string.Empty;
    }

    private sealed class LoopbackCallbackServer : IDisposable
    {
        private const int MaxRequestBytes = 16 * 1024;
        private const int RequestReadTimeoutMs = 15_000;
        private const int DisposeWaitMs = 2_000;

        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _acceptCts = new();
        private readonly TaskCompletionSource<OAuthCallbackResult> _result =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly string? _expectedState;
        private readonly object _clientTasksLock = new();
        private readonly List<Task> _clientTasks = [];
        private readonly Task _acceptLoopTask;

        private LoopbackCallbackServer(TcpListener listener, string? expectedState)
        {
            _listener = listener;
            _expectedState = expectedState;
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _acceptLoopTask = Task.Run(AcceptLoopAsync);
        }

        public int Port { get; }

        public static LoopbackCallbackServer Start() => Start(null);

        public static LoopbackCallbackServer Start(string? expectedState)
        {
            SocketException? lastError = null;
            for (var attempt = 0; attempt < LoopbackListenRetryLimit; attempt++)
            {
                TcpListener listener = new(IPAddress.Loopback, 0);
                try
                {
                    listener.Start();
                    return new LoopbackCallbackServer(listener, expectedState);
                }
                catch (SocketException e)
                {
                    lastError = e;
                    try
                    {
                        listener.Stop();
                    }
                    catch (Exception)
                    {
                    }
                }
            }

            throw new MicrosoftAuthenticationException(
                "本地回调端口监听失败，请重试登录。" + (lastError is null ? string.Empty : "（" + lastError.Message + "）"));
        }

        public Task<OAuthCallbackResult> WaitForCallbackAsync(CancellationToken cancellationToken)
            => _result.Task.WaitAsync(cancellationToken);

        private async Task AcceptLoopAsync()
        {
            while (!_acceptCts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_acceptCts.Token).ConfigureAwait(false);
                }
                catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException)
                {
                    return;
                }

                Task clientTask = Task.Run(() => HandleClientAsync(client));
                lock (_clientTasksLock)
                {
                    _clientTasks.Add(clientTask);
                }
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    await using NetworkStream stream = client.GetStream();
                    using CancellationTokenSource readCts =
                        CancellationTokenSource.CreateLinkedTokenSource(_acceptCts.Token);
                    readCts.CancelAfter(RequestReadTimeoutMs);
                    string request = await ReadRequestHeadAsync(stream, readCts.Token).ConfigureAwait(false);
                    if (!IsLoopbackHostAllowed(request))
                    {
                        await WriteResponseAsync(stream, 400, "Bad Request", BuildPage(
                            "请求被拒绝", "非法的 Host 头。"), readCts.Token).ConfigureAwait(false);
                        return;
                    }
                    string target = ExtractRequestTarget(request);
                    bool isCallback = Uri.TryCreate("http://localhost" + target, UriKind.Absolute, out Uri? uri)
                                      && string.Equals(uri.AbsolutePath, "/callback", StringComparison.Ordinal);
                    if (!isCallback)
                    {
                        await WriteResponseAsync(stream, 404, "Not Found", BuildPage("未找到页面", "Not Found"), readCts.Token)
                            .ConfigureAwait(false);
                        return;
                    }

                    Dictionary<string, string> query = ParseQuery(uri!.Query);
                    OAuthCallbackResult result = new()
                    {
                        Code = GetValue(query, "code"),
                        State = GetValue(query, "state"),
                        ErrorCode = GetValue(query, "error"),
                        ErrorDescription = GetValue(query, "error_description"),
                    };
                    // state 校验前移到服务层：拒绝不符合预期的本地连接，避免其抢先写入回调结果
                    if (_expectedState is not null &&
                        !string.Equals(result.State, _expectedState, StringComparison.Ordinal))
                    {
                        await WriteResponseAsync(stream, 400, "Bad Request", BuildPage(
                            "登录校验失败", "回调 state 校验失败，请重试登录。"), readCts.Token).ConfigureAwait(false);
                        return;
                    }
                    _result.TrySetResult(result);

                    if (string.IsNullOrWhiteSpace(result.ErrorCode))
                    {
                        await WriteResponseAsync(stream, 200, "OK", BuildPage(
                            "登录已完成", "登录已完成，可以关闭此窗口返回启动器。"), readCts.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        string detail = string.IsNullOrWhiteSpace(result.ErrorDescription)
                            ? result.ErrorCode
                            : result.ErrorCode + "：" + result.ErrorDescription;
                        await WriteResponseAsync(stream, 200, "OK", BuildPage(
                            "登录未完成", "登录未完成：" + detail), readCts.Token).ConfigureAwait(false);
                    }
                }
                catch (Exception)
                {
                }
            }
        }

        private static async Task<string> ReadRequestHeadAsync(NetworkStream stream, CancellationToken cancellationToken)
        {
            List<byte> buffer = [];
            byte[] chunk = new byte[StreamCopyBufferSize];
            while (buffer.Count < MaxRequestBytes)
            {
                int read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
                if (read <= 0) break;
                for (var index = 0; index < read; index++)
                {
                    buffer.Add(chunk[index]);
                }
                int end = IndexOfHeadEnd(buffer);
                if (end >= 0)
                {
                    return Encoding.ASCII.GetString(buffer.ToArray(), 0, end);
                }
            }

            return Encoding.ASCII.GetString(buffer.ToArray());
        }

        private static int IndexOfHeadEnd(List<byte> buffer)
        {
            for (var index = 0; index <= buffer.Count - 4; index++)
            {
                if (buffer[index] == '\r' && buffer[index + 1] == '\n' &&
                    buffer[index + 2] == '\r' && buffer[index + 3] == '\n')
                {
                    return index;
                }
            }

            return -1;
        }

        private static string ExtractRequestTarget(string request)
        {
            string firstLine = request.Split("\r\n", 2, StringSplitOptions.None)[0];
            string[] parts = firstLine.Split(' ');
            return parts.Length >= 2 && parts[1].StartsWith('/') ? parts[1] : "/";
        }

        private static bool IsLoopbackHostAllowed(string request)
        {
            foreach (string line in request.Split("\r\n", StringSplitOptions.None))
            {
                int colon = line.IndexOf(':');
                if (colon <= 0 ||
                    !string.Equals(line[..colon].Trim(), "Host", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string host = line[(colon + 1)..].Trim();
                int portColon = host.LastIndexOf(':');
                string name = portColon > 0 ? host[..portColon] : host;
                // 仅放行指向回环地址的 Host，拒绝 DNS rebinding / 跨站把外部 Host 指到本端口
                return name.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                       || name.Equals("127.0.0.1", StringComparison.Ordinal)
                       || name.Equals("[::1]", StringComparison.OrdinalIgnoreCase);
            }

            // 无 Host 头：保留兼容，交由 state 校验兜底
            return true;
        }

        private static Dictionary<string, string> ParseQuery(string query)
        {
            Dictionary<string, string> result = new(StringComparer.OrdinalIgnoreCase);
            string trimmed = query.StartsWith('?') ? query[1..] : query;
            if (trimmed.Length == 0) return result;
            foreach (string pair in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int index = pair.IndexOf('=');
                string key = index < 0 ? pair : pair[..index];
                string value = index < 0 ? string.Empty : pair[(index + 1)..];
                result[Uri.UnescapeDataString(key.Replace('+', ' '))] = Uri.UnescapeDataString(value.Replace('+', ' '));
            }

            return result;
        }

        private static string GetValue(Dictionary<string, string> query, string key)
            => query.TryGetValue(key, out string? value) ? value : string.Empty;

        private static async Task WriteResponseAsync(
            NetworkStream stream,
            int statusCode,
            string reason,
            string body,
            CancellationToken cancellationToken)
        {
            byte[] payload = Encoding.UTF8.GetBytes(body);
            string head =
                $"HTTP/1.1 {statusCode} {reason}\r\n" +
                "Content-Type: text/html; charset=utf-8\r\n" +
                "Cache-Control: no-store\r\n" +
                "Connection: close\r\n" +
                $"Content-Length: {payload.Length}\r\n\r\n";
            byte[] headBytes = Encoding.ASCII.GetBytes(head);
            await stream.WriteAsync(headBytes, cancellationToken).ConfigureAwait(false);
            await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        private static string BuildPage(string title, string message)
        {
            string safeTitle = WebUtility.HtmlEncode(title);
            string safeMessage = WebUtility.HtmlEncode(message);
            return "<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\">" +
                   $"<title>{safeTitle}</title></head>" +
                   "<body style=\"margin:0;min-height:100vh;display:flex;align-items:center;justify-content:center;" +
                   "background:#0d1117;color:#e6edf3;font-family:'Segoe UI',system-ui,sans-serif;\">" +
                   "<div style=\"text-align:center;padding:32px 40px;\">" +
                   $"<h1 style=\"margin:0 0 12px;font-size:22px;color:#3fc6c1;\">{safeTitle}</h1>" +
                   $"<p style=\"margin:0;font-size:14px;line-height:1.6;color:#9aa7b8;\">{safeMessage}</p>" +
                   "</div></body></html>";
        }

        public void Dispose()
        {
            try
            {
                _acceptCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            try
            {
                _listener.Stop();
            }
            catch (SocketException)
            {
            }

            // 先等待接收循环与在途请求收尾，再释放 CTS，避免后台任务访问已释放对象
            try
            {
                _acceptLoopTask.Wait(DisposeWaitMs);
                Task[] pending = [];
                lock (_clientTasksLock)
                {
                    pending = _clientTasks.ToArray();
                }

                Task.WaitAll(pending, DisposeWaitMs);
            }
            catch (Exception)
            {
            }

            _acceptCts.Dispose();
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<
        string, Lazy<Task<MicrosoftAccount>>> ActiveMicrosoftRefreshes = new(StringComparer.Ordinal);

    /// <summary>
    /// 跨实例单飞刷新：同一存储目录 + 同一 HTTP 传输 + 同一账号同时只跑一条刷新链。
    /// 并发调用共享同一个在途任务（共享任务用 CancellationToken.None 跑完，单个调用方取消只取消自己的等待，
    /// 不打断其他调用方共用的刷新）；完成后立即移除键，不做跨周期旧缓存。
    /// </summary>
    public Task<MicrosoftAccount> RefreshAsync(MicrosoftAccount account, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (string.IsNullOrWhiteSpace(account.RefreshToken))
        {
            throw new MicrosoftAuthenticationException("账号没有可用的刷新令牌，请重新登录。");
        }

        string dirKey = OperatingSystem.IsWindows() ? _crypto.StorageDirectory.ToUpperInvariant() : _crypto.StorageDirectory;
        string accountKey = string.IsNullOrWhiteSpace(account.Uuid) ? account.Username : account.Uuid;
        string key = dirKey + "|" + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(_http) + "|" +
                     accountKey.ToLowerInvariant();

        // 发起者把自己的取消令牌交给任务本体：取消时 RefreshCoreAsync 完成 CAS 落盘新 RT 后再抛 OCE，
        // 因此发起者直接 await 返回的任务即可拿到「落盘完成后」的 OCE；跟随者只取消自己的等待。
        Lazy<Task<MicrosoftAccount>> created = new(
            () => RefreshCoreAsync(account, cancellationToken),
            LazyThreadSafetyMode.ExecutionAndPublication);
        Lazy<Task<MicrosoftAccount>> selected = ActiveMicrosoftRefreshes.GetOrAdd(key, created);
        if (ReferenceEquals(selected, created))
        {
            Task<MicrosoftAccount> shared = created.Value;
            _ = shared.ContinueWith(
                completed =>
                {
                    _ = completed.Exception;
                    ((System.Collections.Generic.ICollection<KeyValuePair<string, Lazy<Task<MicrosoftAccount>>>>)
                        ActiveMicrosoftRefreshes).Remove(
                        new KeyValuePair<string, Lazy<Task<MicrosoftAccount>>>(key, selected));
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return shared;
        }

        return JoinSharedMicrosoftRefreshAsync(selected.Value, account, cancellationToken);
    }

    private async Task<MicrosoftAccount> JoinSharedMicrosoftRefreshAsync(
        Task<MicrosoftAccount> shared, MicrosoftAccount account, CancellationToken cancellationToken)
    {
        try
        {
            return await shared.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // 发起者取消连带结束了共享任务，而跟随者并未取消：跟随者重新发起一轮独立刷新。
            return await RefreshAsync(account, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<MicrosoftAccount> RefreshCoreAsync(MicrosoftAccount account, CancellationToken cancellationToken)
    {

        string accessToken;
        string refreshToken;
        string? refreshClientId = string.IsNullOrWhiteSpace(account.ClientId) ? ClientId : account.ClientId.Trim();
        try
        {
            (accessToken, refreshToken) = await RequestTokenByRefreshTokenAsync(
                account.RefreshToken, account.RefreshToken, cancellationToken, refreshClientId).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (MicrosoftAuthenticationException)
        {
            throw;
        }
        catch (TaskCanceledException e)
        {
            // HttpClient.Timeout 抛 TaskCanceledException（不是 HttpRequestException），
            // 不包装会以「任务已取消」直接冒到界面。
            throw new MicrosoftAuthenticationException(
                "刷新令牌超时：连接 Microsoft 认证服务超时，请检查网络后重试。", string.Empty, e)
            { IsTransient = true };
        }
        catch (HttpRequestException e)
        {
            throw new MicrosoftAuthenticationException(
                "刷新令牌失败：无法连接 Microsoft 认证服务（" + RedactSecrets(e.Message) + "），请检查网络后重试。",
                string.Empty, e) { IsTransient = true };
        }

        try
        {
            return await ExchangeForMinecraftAccountAsync(
                accessToken, refreshToken, null, cancellationToken, refreshClientId).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 调用方主动取消：必须传播 OCE 契约（不能包成普通 Exception 让界面误报「登录失效请重新登录」），
            // 同时尽力 CAS 保存已轮换的新 RT（只有库中 RT 仍是本次读到的旧值才写，绝不覆盖并发的新会话）。
            try
            {
                MicrosoftAccount saved = account.Clone();
                saved.RefreshToken = refreshToken;
                saved.ClientId = refreshClientId;
                _store.UpdateMicrosoftAccountIfRefreshTokenMatches(account.Uuid, account.RefreshToken, saved);
            }
            catch
            {
            }
            throw;
        }
        catch (Exception e)
        {
            // 令牌已成功轮换：非取消故障保持 RotatedCredentialsException 契约，把新凭据快照交给调用方落盘。
            MicrosoftAccount refreshed = account.Clone();
            refreshed.RefreshToken = refreshToken;
            refreshed.ClientId = refreshClientId;
            throw new RotatedCredentialsException(
                $"凭据已刷新，但获取 Minecraft 档案失败：{RedactSecrets(e.Message)}", refreshed, e);
        }
    }

    /// <summary>
    /// 像 HMCL 的 MicrosoftAccount.logIn 一样在启动前确认会话仍然有效：
    /// 过期、缺少访问令牌或服务端拒绝时刷新；明确验证成功则返回凭据副本。
    /// 验证通道本身超时或不可达时抛出 <see cref="MicrosoftAuthenticationException.IsTransient"/> 错误，
    /// 不把网络故障误判为登录失效，从而避免无谓轮换刷新令牌。
    /// </summary>
    public async Task<MicrosoftAccount> ValidateAsync(MicrosoftAccount account, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (account.ExpiresAt == default || account.IsExpired || string.IsNullOrWhiteSpace(account.AccessToken))
        {
            return await RefreshAsync(account, cancellationToken).ConfigureAwait(false);
        }

        HttpStatusCode statusCode;
        string profileBody;
        try
        {
            (statusCode, profileBody) = await GetWithBearerAsync(
                MinecraftProfileUrl, account.AccessToken, cancellationToken, retryTransient: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException error)
        {
            throw new MicrosoftAuthenticationException(
                "验证 Minecraft 登录状态超时：连接 Microsoft 服务超时，请检查网络后重试。", string.Empty, error)
            {
                IsTransient = true,
            };
        }
        catch (Exception error) when (error is HttpRequestException or IOException)
        {
            throw new MicrosoftAuthenticationException(
                "无法验证 Minecraft 登录状态：连接 Microsoft 服务失败，请检查网络后重试。", string.Empty, error)
            {
                IsTransient = true,
            };
        }

        int status = (int)statusCode;
        if (status is >= 200 and < 300)
        {
            // 已在拉 /minecraft/profile：顺手采用服务端最新档案名（用户在官网改名后本地 Username 同步更新）。
            MinecraftProfilePayload? profile = TryDeserialize<MinecraftProfilePayload>(profileBody);
            MicrosoftAccount copy = account.Clone();
            if (profile is not null && !string.IsNullOrWhiteSpace(profile.Name))
            {
                copy.Username = profile.Name;
                if (!string.IsNullOrWhiteSpace(profile.Id)) copy.Uuid = CompactUuid(profile.Id);
            }
            return copy;
        }
        if (status is 408 or 429 || status >= 500)
        {
            throw new MicrosoftAuthenticationException($"验证 Minecraft 登录状态失败（HTTP {status}）。", string.Empty)
            {
                IsTransient = true,
            };
        }

        // 401/403 表示访问令牌被吊销或失效；其他明确的非成功状态同样先尝试用刷新令牌重新交换。
        return await RefreshAsync(account, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(string AccessToken, string RefreshToken)> RequestTokenByRefreshTokenAsync(
        string refreshToken,
        string fallbackRefreshToken,
        CancellationToken cancellationToken,
        string? clientId = null)
    {
        Dictionary<string, string> form = new()
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = string.IsNullOrWhiteSpace(clientId) ? ClientId : clientId.Trim(),
            ["refresh_token"] = refreshToken,
            ["scope"] = MicrosoftScope,
        };
        // 刷新令牌可能已被服务端轮换：仅对瞬时故障重试，invalid_grant 等永久错误必须立即返回。
        (HttpStatusCode statusCode, string body) = await PostFormAsync(
            TokenEndpoint, form, cancellationToken, retryTransient: true).ConfigureAwait(false);
        TokenPayload? token = Deserialize<TokenPayload>(body);

        if ((int)statusCode is < 200 or >= 300 || string.IsNullOrWhiteSpace(token.AccessToken))
        {
            string detail = string.IsNullOrWhiteSpace(token.ErrorDescription)
                ? (string.IsNullOrWhiteSpace(token.Error) ? "未知错误" : token.Error)
                : token.ErrorDescription;
            string message = $"刷新令牌失败（HTTP {(int)statusCode}）：{Truncate(RedactSecrets(detail), 200)}";
            bool transient = IsTransientXboxStatus(statusCode);
            if (string.Equals(token.Error?.Trim(), "invalid_grant", StringComparison.OrdinalIgnoreCase))
            {
                message += "——该账号的登录凭据已失效，请删除该账号后重新登录。";
            }
            else if (transient)
            {
                message += "——认证服务暂时繁忙或网络异常，请稍后重试。";
            }

            throw new MicrosoftAuthenticationException(message, token.Error ?? string.Empty)
            {
                IsTransient = transient && !string.Equals(token.Error?.Trim(), "invalid_grant", StringComparison.OrdinalIgnoreCase),
            };
        }

        string newRefreshToken = string.IsNullOrWhiteSpace(token.RefreshToken) ? fallbackRefreshToken : token.RefreshToken;
        return (token.AccessToken, newRefreshToken);
    }

    public async Task<MicrosoftAccount> ExchangeForMinecraftAccountAsync(
        string microsoftAccessToken,
        string refreshToken,
        Action<LoginStep>? onStep = null,
        CancellationToken cancellationToken = default,
        string? clientId = null)
    {
        (string xblToken, string uhs) = await AuthenticateWithXboxLiveAsync(microsoftAccessToken, cancellationToken)
            .ConfigureAwait(false);
        onStep?.Invoke(LoginStep.XboxLive);

        (string xstsToken, string xstsXuid, string? xstsUhs) = await AuthenticateWithXstsAsync(xblToken, cancellationToken)
            .ConfigureAwait(false);
        // XSTS 有时同时返回 uhs；若返回则必须与 Xbox Live 为同一用户签发的 uhs 一致，不能拼接错配的票据。
        if (!string.IsNullOrWhiteSpace(xstsUhs) && !string.Equals(xstsUhs.Trim(), uhs.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new MicrosoftAuthenticationException("Xbox 身份验证返回的用户标识不一致，请重新登录。");
        }
        onStep?.Invoke(LoginStep.Xsts);

        (string minecraftToken, int expiresInSeconds) = await LoginWithMinecraftAsync(uhs, xstsToken, cancellationToken)
            .ConfigureAwait(false);
        DateTimeOffset minecraftTokenIssuedAt = DateTimeOffset.UtcNow;
        onStep?.Invoke(LoginStep.Minecraft);

        // 与 HMCL 一致：Minecraft 登录成功不代表账号拥有游戏，先确认 mcstore 所有权再读取档案。
        await VerifyMinecraftOwnershipAsync(minecraftToken, cancellationToken).ConfigureAwait(false);

        string xuid = string.IsNullOrWhiteSpace(xstsXuid) ? ExtractXuidFromMinecraftToken(minecraftToken) : xstsXuid;
        MinecraftProfilePayload profile = await FetchMinecraftProfileAsync(minecraftToken, cancellationToken)
            .ConfigureAwait(false);

        if (expiresInSeconds < 1)
        {
            expiresInSeconds = 1;
        }

        MicrosoftAccount account = new()
        {
            Username = profile.Name,
            Uuid = CompactUuid(profile.Id),
            AccessToken = minecraftToken,
            RefreshToken = refreshToken,
            XboxUserId = xuid,
            ClientId = string.IsNullOrWhiteSpace(clientId) ? ClientId : clientId.Trim(),
            // 从 MC 令牌签发时刻起算寿命，不把后续 mcstore / profile 网络往返顺延进去
            ExpiresAt = minecraftTokenIssuedAt.AddSeconds(Math.Max(1, expiresInSeconds)),
        };
        onStep?.Invoke(LoginStep.Done);
        return account;
    }

    private async Task<(string Token, string Uhs)> AuthenticateWithXboxLiveAsync(
        string microsoftAccessToken,
        CancellationToken cancellationToken)
    {
        object payload = new
        {
            RelyingParty = "http://auth.xboxlive.com",
            TokenType = "JWT",
            Properties = new
            {
                AuthMethod = "RPS",
                SiteName = "user.auth.xboxlive.com",
                RpsTicket = "d=" + microsoftAccessToken,
            },
        };
        (HttpStatusCode statusCode, string body) = await PostJsonAsync(
            XboxLiveAuthenticateUrl, payload, new Dictionary<string, string> { ["x-xbl-contract-version"] = "1" },
            cancellationToken, retryTransient: true).ConfigureAwait(false);
        if ((int)statusCode is < 200 or >= 300)
        {
            throw new MicrosoftAuthenticationException($"Xbox Live 认证失败（HTTP {(int)statusCode}）。");
        }

        XboxPayload? parsed = TryDeserialize<XboxPayload>(body);
        if (parsed is null || string.IsNullOrWhiteSpace(parsed.Token))
        {
            throw new MicrosoftAuthenticationException("Xbox Live 认证响应格式不正确。");
        }

        string uhs = parsed.DisplayClaims?.Xui?.FirstOrDefault()?.Uhs ?? string.Empty;
        if (string.IsNullOrWhiteSpace(uhs))
        {
            throw new MicrosoftAuthenticationException("Xbox Live 认证响应格式不正确。");
        }

        return (parsed.Token, uhs);
    }

    private async Task<(string Token, string Xuid, string? Uhs)> AuthenticateWithXstsAsync(
        string xblToken,
        CancellationToken cancellationToken)
    {
        object payload = new
        {
            RelyingParty = "rp://api.minecraftservices.com/",
            TokenType = "JWT",
            Properties = new
            {
                SandboxId = "RETAIL",
                UserTokens = new[] { xblToken },
            },
        };
        (HttpStatusCode statusCode, string body) = await PostJsonAsync(
            XstsAuthorizeUrl, payload, new Dictionary<string, string> { ["x-xbl-contract-version"] = "1" },
            cancellationToken, retryTransient: true).ConfigureAwait(false);
        if ((int)statusCode is < 200 or >= 300)
        {
            throw CreateXstsError((int)statusCode, body);
        }

        XboxPayload? parsed = TryDeserialize<XboxPayload>(body);
        if (parsed is null || string.IsNullOrWhiteSpace(parsed.Token))
        {
            throw new MicrosoftAuthenticationException("XSTS 授权响应格式不正确。");
        }

        XboxUserClaim? claims = parsed.DisplayClaims?.Xui?.FirstOrDefault();
        string xuid = claims?.Xid ?? string.Empty;
        string? returnedUhs = string.IsNullOrWhiteSpace(claims?.Uhs) ? null : claims.Uhs.Trim();
        return (parsed.Token, xuid, returnedUhs);
    }

    private static MicrosoftAuthenticationException CreateXstsError(int statusCode, string body)
    {
        string errorCode = string.Empty;
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("XErr", out JsonElement xerr) && xerr.TryGetInt64(out long value))
            {
                errorCode = value.ToString();
            }
        }
        catch (JsonException)
        {
        }

        string message = errorCode switch
        {
            MicrosoftAuthErrorCodes.XboxBanned => "该 Microsoft 账号已被 Xbox 服务封禁，无法完成 Minecraft 登录。",
            MicrosoftAuthErrorCodes.XboxNoAccount => "该 Microsoft 账号没有 Xbox Live 档案，请先在 Xbox 官网创建档案后再登录。",
            MicrosoftAuthErrorCodes.XboxRegionBlocked => "当前账号所在的国家或地区不支持 Xbox / Minecraft 服务。",
            MicrosoftAuthErrorCodes.XboxFamilyRequired => "该账号是儿童账号，需要家长将其加入 Microsoft 家庭组后才能游玩。",
            _ when errorCode.Length > 0 => $"XSTS 授权失败（HTTP {statusCode}，XErr {errorCode}）。",
            _ => $"XSTS 授权失败（HTTP {statusCode}）。",
        };
        return new MicrosoftAuthenticationException(message, errorCode);
    }

    private async Task<(string AccessToken, int ExpiresIn)> LoginWithMinecraftAsync(
        string uhs,
        string xstsToken,
        CancellationToken cancellationToken)
    {
        object payload = new { identityToken = $"XBL3.0 x={uhs};{xstsToken}" };
        (HttpStatusCode statusCode, string body) = await PostJsonAsync(MinecraftLoginUrl, payload, null, cancellationToken,
            retryTransient: true).ConfigureAwait(false);
        if ((int)statusCode is < 200 or >= 300)
        {
            if (statusCode == HttpStatusCode.Forbidden &&
                body.Contains("account_suspended", StringComparison.OrdinalIgnoreCase))
            {
                throw new MicrosoftAuthenticationException(
                    "该账号已被 Minecraft 服务封禁（ACCOUNT_SUSPENDED），无法登录，需联系官方客服申诉。");
            }

            throw new MicrosoftAuthenticationException($"Minecraft 登录失败（HTTP {(int)statusCode}）。");
        }

        MinecraftLoginPayload? parsed = TryDeserialize<MinecraftLoginPayload>(body);
        if (parsed is null || string.IsNullOrWhiteSpace(parsed.AccessToken))
        {
            throw new MicrosoftAuthenticationException("Minecraft 登录响应格式不正确。");
        }

        return (parsed.AccessToken, parsed.ExpiresIn);
    }

    private async Task<MinecraftProfilePayload> FetchMinecraftProfileAsync(
        string minecraftToken,
        CancellationToken cancellationToken)
    {
        // 前序 Xbox/MC 登录与 mcstore 已有瞬时重试，最后一步 profile GET 也走同一套 408/429/5xx 重试，
        // 避免一次偶发 503 让已经拿到的会话报废（404 非瞬时状态不会被重试）。
        (HttpStatusCode statusCode, string body) = await GetWithBearerAsync(
            MinecraftProfileUrl, minecraftToken, cancellationToken, retryTransient: true).ConfigureAwait(false);

        if (statusCode == HttpStatusCode.NotFound)
        {
            // 登录成功且已验证过所有权，但尚无档案（例如从未创建角色）；用许可证端点区分未购买与未创建档案。
            throw await DiagnoseMissingMinecraftProfileAsync(minecraftToken, cancellationToken).ConfigureAwait(false);
        }

        if ((int)statusCode is < 200 or >= 300)
        {
            throw new MicrosoftAuthenticationException(
                $"获取 Minecraft 档案失败（HTTP {(int)statusCode}）。", string.Empty)
            {
                IsTransient = IsTransientXboxStatus(statusCode),
            };
        }

        MinecraftProfilePayload? profile = TryDeserialize<MinecraftProfilePayload>(body);
        if (profile is null || string.IsNullOrWhiteSpace(profile.Id) || string.IsNullOrWhiteSpace(profile.Name))
        {
            throw new MicrosoftAuthenticationException("Minecraft 档案响应格式不正确。");
        }

        return profile;
    }

    private async Task VerifyMinecraftOwnershipAsync(string minecraftToken, CancellationToken cancellationToken)
    {
        HttpStatusCode statusCode;
        try
        {
            (statusCode, _) = await GetWithBearerAsync(
                MinecraftEntitlementsUrl, minecraftToken, cancellationToken, retryTransient: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MicrosoftAuthenticationException(
                "Minecraft 所有权验证超时：连接 Microsoft 服务超时，请检查网络后重试。", string.Empty, error);
        }
        catch (HttpRequestException error)
        {
            throw new MicrosoftAuthenticationException(
                "无法验证 Minecraft 所有权：连接 Microsoft 服务失败，请检查网络后重试。", string.Empty, error);
        }

        // 权限失败不是“未购买”，必须保留独立提示，避免用户误以为账号没有游戏。
        if (statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new MicrosoftAuthenticationException(
                $"Minecraft 所有权验证失败（HTTP {(int)statusCode}）：Minecraft 访问令牌无效或已过期，请重新登录。", string.Empty);
        }

        if (statusCode != HttpStatusCode.OK)
        {
            throw new MicrosoftAuthenticationException($"Minecraft 所有权验证失败（HTTP {(int)statusCode}）。", string.Empty);
        }
    }

    private async Task<MicrosoftAuthenticationException> DiagnoseMissingMinecraftProfileAsync(
        string minecraftToken,
        CancellationToken cancellationToken)
    {
        HttpStatusCode statusCode;
        string body;
        try
        {
            (statusCode, body) = await GetWithBearerAsync(
                MinecraftLicenseUrl, minecraftToken, cancellationToken, retryTransient: false).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            return new MicrosoftAuthenticationException(
                "无法确认 Minecraft 所有权：查询许可证超时，请检查网络后重试。", string.Empty, error);
        }
        catch (Exception error) when (error is HttpRequestException or IOException)
        {
            return new MicrosoftAuthenticationException(
                "无法确认 Minecraft 所有权：连接 Microsoft 服务失败，请检查网络后重试。", string.Empty, error);
        }

        if ((int)statusCode is < 200 or >= 300)
        {
            return new MicrosoftAuthenticationException($"无法确认 Minecraft 所有权（HTTP {(int)statusCode}）。", string.Empty);
        }

        MinecraftLicensePayload? license = TryDeserialize<MinecraftLicensePayload>(body);
        if (license is null)
        {
            return new MicrosoftAuthenticationException(
                "无法确认 Minecraft 所有权：Minecraft 许可证响应格式不正确。", string.Empty);
        }

        bool ownsJavaEdition = license.Items?.Any(item =>
            string.Equals(item.Name, "game_minecraft", StringComparison.Ordinal)) == true;
        if (ownsJavaEdition)
        {
            return new MicrosoftAuthenticationException(
                "该 Microsoft 账号已拥有 Minecraft（Java 版），但尚未创建游戏档案；请先创建角色后再登录。", string.Empty);
        }

        return new MicrosoftAuthenticationException("该 Microsoft 账号尚未购买 Minecraft（Java 版），无法启动游戏。", string.Empty);
    }

    public async Task UploadSkinAsync(
        MicrosoftAccount account,
        byte[] pngBytes,
        bool slim,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (pngBytes is null || pngBytes.Length == 0)
        {
            throw new MicrosoftAuthenticationException("皮肤文件为空。");
        }

        if (string.IsNullOrWhiteSpace(account.AccessToken))
        {
            throw new MicrosoftAuthenticationException("账号没有 Minecraft 访问令牌，请重新登录。");
        }

        using MultipartFormDataContent form = new();
        form.Add(new StringContent(slim ? "slim" : "classic"), "variant");
        ByteArrayContent file = new(pngBytes);
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
        form.Add(file, "file", "skin.png");

        using HttpRequestMessage request = new(HttpMethod.Post,
            "https://api.minecraftservices.com/minecraft/profile/skins")
        {
            Content = form,
        };
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + account.AccessToken);

        using HttpResponseMessage response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new MicrosoftAuthenticationException(
                $"上传皮肤失败（HTTP {(int)response.StatusCode}）。");
        }
    }

    public static string ExtractXuidFromMinecraftToken(string accessToken)
    {
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return string.Empty;
        }

        string[] parts = accessToken.Split('.');
        if (parts.Length < 2)
        {
            return string.Empty;
        }

        try
        {
            string payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - (payload.Length % 4)) % 4, '=');
            using JsonDocument document = JsonDocument.Parse(Convert.FromBase64String(payload));
            return document.RootElement.TryGetProperty("xuid", out JsonElement xuid) ? xuid.GetString() ?? string.Empty : string.Empty;
        }
        catch (Exception e) when (e is FormatException or JsonException)
        {
            return string.Empty;
        }
    }

    public static string CompactUuid(string uuid)
    {
        if (string.IsNullOrWhiteSpace(uuid) || uuid.Length == 32)
        {
            return uuid ?? string.Empty;
        }

        return uuid.Replace("-", string.Empty, StringComparison.Ordinal);
    }

    public void SaveMicrosoftAccount(MicrosoftAccount account) => _store.SaveMicrosoftAccount(account);

    public IReadOnlyList<MicrosoftAccount> LoadMicrosoftAccounts() => _store.LoadMicrosoftAccounts();

    public bool RemoveMicrosoftAccount(string uuid) => _store.RemoveMicrosoftAccount(uuid);

    /// <summary>只把刷新后的凭据写回仍存在的账号；账号已删除时返回 false，不会复活账号。</summary>
    public bool UpdateMicrosoftAccount(MicrosoftAccount account) => _store.UpdateMicrosoftAccount(account);

    public bool UpdateMicrosoftAccountIfRefreshTokenMatches(string uuid, string? expectedRefreshToken, MicrosoftAccount account)
        => _store.UpdateMicrosoftAccountIfRefreshTokenMatches(uuid, expectedRefreshToken, account);

    public bool UpdateMicrosoftUsername(string uuid, string newUsername) => _store.UpdateMicrosoftUsername(uuid, newUsername);

    public void SaveAuthlibCredential(AuthlibCredential credential) => _store.SaveAuthlibCredential(credential);

    public IReadOnlyList<AuthlibCredential> LoadAuthlibCredentials() => _store.LoadAuthlibCredentials();

    /// <summary>按档案 UUID + 认证服务器地址移除一条外置登录凭据；没匹配到返回 false。</summary>
    public bool RemoveAuthlibCredential(string profileUuid, string apiRoot) =>
        _store.RemoveAuthlibCredential(profileUuid, apiRoot);

    /// <summary>只更新仍存在凭据的 AccessToken；凭据已删除时返回 false，不会复活账号。</summary>
    public bool UpdateAuthlibAccessToken(string profileUuid, string apiRoot, string accessToken) =>
        _store.UpdateAuthlibAccessToken(profileUuid, apiRoot, accessToken);

    /// <summary>把刷新后的令牌、ClientToken 与角色名写回仍存在的凭据；账号已删除时返回 false。</summary>
    public bool UpdateAuthlibCredential(string profileUuid, string apiRoot, AuthlibCredential refreshed) =>
        _store.UpdateAuthlibCredential(profileUuid, apiRoot, refreshed);

    public void SaveOfflineAccount(string username) => _store.SaveOfflineAccount(username);

    public IReadOnlyList<string> LoadOfflineAccounts() => _store.LoadOfflineAccounts();

    public bool RemoveOfflineAccount(string username) => _store.RemoveOfflineAccount(username);

    public string GetOrCreateClientToken() => _store.GetOrCreateClientToken();

    private async Task<(HttpStatusCode StatusCode, string Body)> PostFormAsync(
        string endpoint,
        Dictionary<string, string> form,
        CancellationToken cancellationToken,
        bool retryTransient = false)
    {
        int maxAttempts = retryTransient ? XboxTransientAttemptLimit : 1;
        for (int attempt = 1; ; attempt++)
        {
            // 每次重试使用新的请求与表单内容，避免复用已发送的 HttpContent。
            using HttpRequestMessage request = new(HttpMethod.Post, endpoint)
            {
                Content = new FormUrlEncodedContent(form),
            };
            try
            {
                using HttpResponseMessage response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (attempt < maxAttempts && IsTransientXboxStatus(response.StatusCode))
                {
                    await Task.Delay(GetXboxRetryDelay(response, attempt), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                return (response.StatusCode, body);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && attempt < maxAttempts)
            {
                await Task.Delay(GetXboxRetryDelay(null, attempt), cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException) when (attempt < maxAttempts)
            {
                await Task.Delay(GetXboxRetryDelay(null, attempt), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<(HttpStatusCode StatusCode, string Body)> GetWithBearerAsync(
        string endpoint,
        string bearerToken,
        CancellationToken cancellationToken,
        bool retryTransient)
    {
        int maxAttempts = retryTransient ? XboxTransientAttemptLimit : 1;
        for (int attempt = 1; ; attempt++)
        {
            using HttpRequestMessage request = new(HttpMethod.Get, endpoint);
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + bearerToken);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            try
            {
                using HttpResponseMessage response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (attempt < maxAttempts && IsTransientXboxStatus(response.StatusCode))
                {
                    await Task.Delay(GetXboxRetryDelay(response, attempt), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                return (response.StatusCode, body);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && attempt < maxAttempts)
            {
                await Task.Delay(GetXboxRetryDelay(null, attempt), cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException) when (attempt < maxAttempts)
            {
                await Task.Delay(GetXboxRetryDelay(null, attempt), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<(HttpStatusCode StatusCode, string Body)> PostJsonAsync(
        string endpoint,
        object payload,
        Dictionary<string, string>? headers,
        CancellationToken cancellationToken,
        bool retryTransient = false)
    {
        byte[] encoded = JsonSerializer.SerializeToUtf8Bytes(payload, RequestJsonOptions);
        int maxAttempts = retryTransient ? XboxTransientAttemptLimit : 1;
        for (int attempt = 1; ; attempt++)
        {
            // 每次重试都构造新请求，避免复用已发送的 HttpRequestMessage/Content。
            using HttpRequestMessage request = new(HttpMethod.Post, endpoint)
            {
                Content = new ByteArrayContent(encoded),
            };
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            // Xbox Live 文档要求同时声明可接收 JSON；部分代理/边缘节点缺少 Accept 时会直接 400
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            if (headers is not null)
            {
                foreach ((string name, string value) in headers)
                {
                    request.Headers.TryAddWithoutValidation(name, value);
                }
            }

            try
            {
                using HttpResponseMessage response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (attempt < maxAttempts && IsTransientXboxStatus(response.StatusCode))
                {
                    await Task.Delay(GetXboxRetryDelay(response, attempt), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                return (response.StatusCode, body);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && attempt < maxAttempts)
            {
                // HttpClient.Timeout 表现为未由调用方取消的 TaskCanceledException，按瞬时超时退避重试。
                await Task.Delay(GetXboxRetryDelay(null, attempt), cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException) when (attempt < maxAttempts)
            {
                await Task.Delay(GetXboxRetryDelay(null, attempt), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static bool IsTransientXboxStatus(HttpStatusCode status) => status is
        HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or HttpStatusCode.InternalServerError
        or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

    private static TimeSpan GetXboxRetryDelay(HttpResponseMessage? response, int attempt)
    {
        TimeSpan fallback = TimeSpan.FromMilliseconds(XboxTransientRetryDelay.TotalMilliseconds * (1 << (attempt - 1)));
        TimeSpan? retryAfter = response?.Headers.RetryAfter?.Delta;
        if (retryAfter is null && response?.Headers.RetryAfter?.Date is { } retryDate)
        {
            retryAfter = retryDate - DateTimeOffset.UtcNow;
        }

        // 服务端显式给出 Retry-After 时尊重它（上限放宽到 30s，避免 429 要求 30s 却只等 3s 连续撞限流）；
        // 普通指数退避仍沿用短上限。
        if (retryAfter is { } requested && requested > TimeSpan.Zero)
        {
            TimeSpan serverDelayCap = TimeSpan.FromSeconds(30);
            return requested > serverDelayCap ? serverDelayCap : requested;
        }

        return fallback > XboxTransientRetryMaxDelay ? XboxTransientRetryMaxDelay : fallback;
    }

    private static T Deserialize<T>(string body) where T : class, new()
    {
        return TryDeserialize<T>(body) ?? new T();
    }

    private static T? TryDeserialize<T>(string body) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(body, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Truncate(string value, int maxLength)
    {
        return value.Length <= maxLength ? value : value[..maxLength] + "…";
    }

    // 统一脱敏：把可能混入响应/异常文本里的令牌字段与 Bearer 凭据替换为占位符，
    // 避免随 Exception.ToString() 写入 %TEMP% 明文日志。
    private static readonly Regex SensitiveValueRegex = new(
        @"(?<prefix>(?<![A-Za-z0-9_])""?(?:access[_-]?token|refresh[_-]?token|id[_-]?token|client[_-]?token|client[_-]?secret|device[_-]?code|code[_-]?verifier|password|authorization|token)""?\s*[""']?\s*[:=]\s*[""']?|Bearer\s+)(?<value>""[^""]*""|[^\s,;&]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string RedactSecrets(string? value)
        => string.IsNullOrEmpty(value)
            ? string.Empty
            : SensitiveValueRegex.Replace(value, "${prefix}[REDACTED]");

    private sealed class DeviceCodePayload
    {
        [JsonPropertyName("device_code")] public string DeviceCode { get; set; } = string.Empty;
        [JsonPropertyName("user_code")] public string UserCode { get; set; } = string.Empty;
        [JsonPropertyName("verification_uri")] public string VerificationUri { get; set; } = string.Empty;
        [JsonPropertyName("expires_in")] public int ExpiresIn { get; set; }
        [JsonPropertyName("interval")] public int Interval { get; set; }
    }

    private sealed class TokenPayload
    {
        [JsonPropertyName("access_token")] public string AccessToken { get; set; } = string.Empty;
        [JsonPropertyName("refresh_token")] public string RefreshToken { get; set; } = string.Empty;
        [JsonPropertyName("expires_in")] public int ExpiresIn { get; set; }
        [JsonPropertyName("error")] public string? Error { get; set; }
        [JsonPropertyName("error_description")] public string? ErrorDescription { get; set; }
    }

    private sealed class XboxPayload
    {
        [JsonPropertyName("Token")] public string Token { get; set; } = string.Empty;
        [JsonPropertyName("DisplayClaims")] public XboxDisplayClaims? DisplayClaims { get; set; }
    }

    private sealed class XboxDisplayClaims
    {
        [JsonPropertyName("xui")] public List<XboxUserClaim>? Xui { get; set; }
    }

    private sealed class XboxUserClaim
    {
        [JsonPropertyName("uhs")] public string Uhs { get; set; } = string.Empty;
        [JsonPropertyName("xid")] public string Xid { get; set; } = string.Empty;
    }

    private sealed class MinecraftLoginPayload
    {
        [JsonPropertyName("access_token")] public string AccessToken { get; set; } = string.Empty;
        [JsonPropertyName("expires_in")] public int ExpiresIn { get; set; }
    }

    private sealed class MinecraftProfilePayload
    {
        [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
        [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    }

    private sealed class MinecraftLicensePayload
    {
        [JsonPropertyName("items")] public List<MinecraftLicenseItem>? Items { get; set; }
    }

    private sealed class MinecraftLicenseItem
    {
        [JsonPropertyName("name")] public string? Name { get; set; }
    }

}

public sealed class DeviceCodeInfo
{
    public string UserCode { get; init; } = string.Empty;
    public string VerificationUri { get; init; } = string.Empty;
    public string DeviceCode { get; init; } = string.Empty;
    public TimeSpan ExpiresIn { get; init; }
    public int PollIntervalSeconds { get; init; }

    public string VerificationUriFull
    {
        get
        {
            if (!Uri.TryCreate(VerificationUri, UriKind.Absolute, out Uri? uri))
            {
                string separator = VerificationUri.Contains('?') ? "&" : "?";
                return VerificationUri + separator + "user_code=" + Uri.EscapeDataString(UserCode);
            }

            var builder = new UriBuilder(uri);
            string existingQuery = string.IsNullOrEmpty(uri.Query) ? string.Empty : uri.Query.TrimStart('?') + "&";
            builder.Query = existingQuery + "user_code=" + Uri.EscapeDataString(UserCode);
            return builder.Uri.AbsoluteUri;
        }
    }
}

public sealed class MicrosoftAccount
{
    [JsonPropertyName("Username")] public string Username { get; set; } = string.Empty;
    [JsonPropertyName("Uuid")] public string Uuid { get; set; } = string.Empty;
    [JsonPropertyName("AccessToken")] public string AccessToken { get; set; } = string.Empty;
    [JsonPropertyName("RefreshToken")] public string RefreshToken { get; set; } = string.Empty;
    [JsonPropertyName("XboxUserId")] public string XboxUserId { get; set; } = string.Empty;
    [JsonPropertyName("ClientId")] public string ClientId { get; set; } = string.Empty;
    [JsonPropertyName("ExpiresAt")] public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>访问令牌是否已过期（含 5 分钟提前量）。</summary>
    [JsonIgnore]
    public bool IsExpired => ExpiresAt == default || DateTimeOffset.UtcNow > ExpiresAt.AddMinutes(-5);

    public MicrosoftAccount Clone()
    {
        return (MicrosoftAccount)MemberwiseClone();
    }
}

public enum LoginStep
{
    Authorized = 1,

    MicrosoftToken = 2,

    XboxLive = 3,

    Xsts = 4,

    Minecraft = 5,

    Done = 6,
}

public static class MicrosoftAuthErrorCodes
{
    public const string AuthorizationDeclined = "authorization_declined";
    public const string DeviceCodeExpired = "expired_token";
    public const string XboxBanned = "2148916227";
    public const string XboxNoAccount = "2148916233";
    public const string XboxRegionBlocked = "2148916235";
    public const string XboxFamilyRequired = "2148916238";
}

public sealed class MicrosoftAuthenticationException : Exception
{
    public MicrosoftAuthenticationException(string message, string errorCode = "", Exception? inner = null)
        : base(message, inner)
    {
        ErrorCode = errorCode;
    }

    public string ErrorCode { get; }

    /// <summary>网络、超时或服务端瞬时故障；调用方可保留现有未过期会话，不应据此清空凭据。</summary>
    public bool IsTransient { get; init; }
}

public sealed class RotatedCredentialsException : Exception
{
    public RotatedCredentialsException(string message, MicrosoftAccount refreshedAccount, Exception? inner = null)
        : base(message, inner)
    {
        RefreshedAccount = refreshedAccount;
    }

    /// <summary>轮换后的新凭据：调用方必须立即持久化，否则下次刷新将失败。</summary>
    public MicrosoftAccount RefreshedAccount { get; }
}

// Windows 走 DPAPI（当前用户范围），macOS 把主密钥存进钥匙串，Linux 优先 libsecret（secret-tool），都不可用时退回 0600 权限的密钥文件。
public class MinecraftTokenCrypto
{
    public const string EncryptedPrefix = "mofuenc1:";

    private const string KeychainService = "MofuCore.Token";
    private const string KeychainAccount = "token-master-key";
    private const string KeyFileName = "account.secret.key";
    private const int KeyLength = 32;
    private const int NonceLength = 12;
    private const int TagLength = 16;

    // 应用专属附加熵：阻止裸密文被搬到其它程序/环境下直接解开。
    private static readonly byte[] AdditionalEntropy =
    [
        0x4D, 0x6F, 0x66, 0x75, 0x43, 0x6F, 0x72, 0x65, 0x2E,
        0x54, 0x6F, 0x6B, 0x65, 0x6E, 0x2E, 0x76, 0x31,
    ];

    private static readonly object KeyGate = new();

    // 主密钥缓存必须按存储目录隔离：全局只存一把 _masterKey 会让第二个目录的实例错用第一个目录的钥匙。
    private static readonly Dictionary<string, byte[]> _masterKeys = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private static string? _testDefaultStorageDirectory;

    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private readonly string _storageDirectory;

    public MinecraftTokenCrypto(string? storageDirectory = null)
    {
        _storageDirectory = string.IsNullOrWhiteSpace(storageDirectory)
            ? ResolveDefaultStorageDirectory()
            : Path.GetFullPath(storageDirectory);
    }

    public static string DefaultStorageDirectory =>
        _testDefaultStorageDirectory
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Mofumofu");

    private const string VaultFileName = "accounts.token";

    private static string? _resolvedDefaultDirectory;
    private static string? _resolvedDefaultDataRoot;

    /// <summary>
    /// 默认凭据库目录。主目录写不进去时退回启动器数据目录（<see cref="MofuCore.Config.YamlRead.DataRoot"/> 下）。
    /// 选择策略：主目录已有凭据库则坚持主目录；主目录没有而退回目录已有凭据库则读退回目录的已有库；
    /// 两边都没有库才选可写目录新建，避免来回切换形成两套分叉库。
    /// </summary>
    public static string ResolveDefaultStorageDirectory()
    {
        lock (KeyGate)
        {
            if (_testDefaultStorageDirectory is not null)
            {
                return _testDefaultStorageDirectory;
            }

            string dataRoot = MofuCore.Config.YamlRead.DataRoot;
            if (_resolvedDefaultDirectory is not null
                && _resolvedDefaultDataRoot is not null
                && PathComparer.Equals(_resolvedDefaultDataRoot, dataRoot))
            {
                return _resolvedDefaultDirectory;
            }

            string primary = Path.GetFullPath(DefaultStorageDirectory);
            string fallback = Path.GetFullPath(Path.Combine(dataRoot, MofuCore.Config.YamlRead.DataDirectoryName));
            string resolved = primary;

            if (!PathComparer.Equals(primary, fallback))
            {
                bool primaryHasVault = File.Exists(Path.Combine(primary, VaultFileName));
                bool fallbackHasVault = File.Exists(Path.Combine(fallback, VaultFileName));
                if (!primaryHasVault && fallbackHasVault)
                {
                    resolved = fallback;
                }
                else if (!primaryHasVault && !CanWriteTo(primary))
                {
                    resolved = fallback;
                }
            }

            _resolvedDefaultDirectory = resolved;
            _resolvedDefaultDataRoot = dataRoot;
            return resolved;
        }
    }

    /// <summary>清空进程内主密钥缓存（供测试模拟真实重启后从 key 文件/钥匙串重新加载）。</summary>
    internal static void ResetKeyCacheForTests()
    {
        lock (KeyGate)
        {
            foreach (byte[] key in _masterKeys.Values)
            {
                CryptographicOperations.ZeroMemory(key);
            }
            _masterKeys.Clear();
        }
    }

    internal static bool HasKeyringKeyForTests() => ReadKeyringKey().Key is not null;

    internal static void SetDefaultStorageDirectoryForTests(string? directory)
    {
        lock (KeyGate)
        {
            _testDefaultStorageDirectory = string.IsNullOrWhiteSpace(directory) ? null : Path.GetFullPath(directory);
            _resolvedDefaultDirectory = null;
            _resolvedDefaultDataRoot = null;
        }
    }

    private static bool CanWriteTo(string directory)
    {
        string? probe = null;
        try
        {
            Directory.CreateDirectory(directory);
            probe = Path.Combine(directory, "." + Guid.NewGuid().ToString("N") + ".tmp");
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
            probe = null;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            if (probe is not null)
            {
                try
                {
                    File.Delete(probe);
                }
                catch
                {
                }
            }
        }
    }

    public string StorageDirectory => _storageDirectory;

    public static bool IsAvailable
    {
        get
        {
            if (OperatingSystem.IsWindows())
            {
                return true;
            }

            try
            {
                _ = LoadOrCreateMasterKey(ResolveDefaultStorageDirectory());
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>失败返回空串。</summary>
    public string Encrypt(string plaintext)
    {
        if (string.IsNullOrEmpty(plaintext))
        {
            return string.Empty;
        }

        try
        {
            return EncryptCore(Encoding.UTF8.GetBytes(plaintext));
        }
        catch
        {
            return string.Empty;
        }
    }

    public string Decrypt(string stored)
    {
        return TryDecrypt(stored, out string plaintext) ? plaintext : string.Empty;
    }

    public bool TryDecrypt(string stored, out string plaintext)
    {
        plaintext = string.Empty;
        if (string.IsNullOrWhiteSpace(stored) ||
            !stored.StartsWith(EncryptedPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            byte[]? raw = DecryptCore(stored[EncryptedPrefix.Length..]);
            if (raw is null)
            {
                return false;
            }

            plaintext = Encoding.UTF8.GetString(raw);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public byte[] Encrypt(byte[] plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        return Encoding.UTF8.GetBytes(EncryptCore(plaintext));
    }

    public byte[]? Decrypt(byte[] stored)
    {
        ArgumentNullException.ThrowIfNull(stored);
        try
        {
            string text = Encoding.UTF8.GetString(stored);
            if (!text.StartsWith(EncryptedPrefix, StringComparison.Ordinal))
            {
                return null;
            }

            return DecryptCore(text[EncryptedPrefix.Length..]);
        }
        catch
        {
            return null;
        }
    }

    private string EncryptCore(byte[] plaintext)
    {
        byte[] body = OperatingSystem.IsWindows()
            ? ProtectWithDPAPI(plaintext)
            : ProtectWithAes(plaintext);
        return EncryptedPrefix + Convert.ToBase64String(body);
    }

    private byte[]? DecryptCore(string encodedBase64)
    {
        if (string.IsNullOrWhiteSpace(encodedBase64))
        {
            return null;
        }

        byte[] raw;
        try
        {
            raw = Convert.FromBase64String(encodedBase64);
        }
        catch (FormatException)
        {
            return null;
        }

        return OperatingSystem.IsWindows()
            ? UnprotectWithDPAPI(raw)
            : UnprotectWithAes(raw);
    }

    private const int CryptProtectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DataBlob dataIn, string? description, ref DataBlob optionalEntropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DataBlob dataIn, IntPtr description, ref DataBlob optionalEntropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    private static byte[] ProtectWithDPAPI(byte[] plaintext)
    {
        DataBlob input = CreateBlob(plaintext);
        DataBlob entropy = CreateBlob(AdditionalEntropy);
        GCHandle inputHandle = GCHandle.Alloc(plaintext, GCHandleType.Pinned);
        GCHandle entropyHandle = GCHandle.Alloc(AdditionalEntropy, GCHandleType.Pinned);
        try
        {
            input.Data = inputHandle.AddrOfPinnedObject();
            entropy.Data = entropyHandle.AddrOfPinnedObject();
            if (!CryptProtectData(ref input, null, ref entropy, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, out DataBlob output))
            {
                throw new CryptographicException("返回 Win32 错误 " + Marshal.GetLastWin32Error());
            }

            return CopyAndFree(output);
        }
        finally
        {
            entropyHandle.Free();
            inputHandle.Free();
        }
    }

    private static byte[] UnprotectWithDPAPI(byte[] ciphertext)
    {
        DataBlob input = CreateBlob(ciphertext);
        DataBlob entropy = CreateBlob(AdditionalEntropy);
        GCHandle inputHandle = GCHandle.Alloc(ciphertext, GCHandleType.Pinned);
        GCHandle entropyHandle = GCHandle.Alloc(AdditionalEntropy, GCHandleType.Pinned);
        try
        {
            input.Data = inputHandle.AddrOfPinnedObject();
            entropy.Data = entropyHandle.AddrOfPinnedObject();
            if (!CryptUnprotectData(ref input, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, out DataBlob output))
            {
                throw new CryptographicException("返回 Win32 错误 " + Marshal.GetLastWin32Error());
            }

            return CopyAndFree(output);
        }
        finally
        {
            entropyHandle.Free();
            inputHandle.Free();
        }
    }

    private static DataBlob CreateBlob(byte[] data)
    {
        return new DataBlob { Size = data.Length, Data = IntPtr.Zero };
    }

    private static byte[] CopyAndFree(DataBlob blob)
    {
        try
        {
            byte[] result = new byte[blob.Size];
            Marshal.Copy(blob.Data, result, 0, blob.Size);
            return result;
        }
        finally
        {
            _ = LocalFree(blob.Data);
        }
    }

    private byte[] ProtectWithAes(byte[] plaintext)
    {
        byte[] key = LoadOrCreateMasterKey(_storageDirectory);
        byte[] nonce = RandomNumberGenerator.GetBytes(NonceLength);
        byte[] ciphertext = new byte[plaintext.Length];
        byte[] tag = new byte[TagLength];
        using (AesGcm aes = new(key, TagLength))
        {
            aes.Encrypt(nonce, plaintext, ciphertext, tag, AdditionalEntropy);
        }

        byte[] output = new byte[NonceLength + TagLength + ciphertext.Length];
        Buffer.BlockCopy(nonce, 0, output, 0, NonceLength);
        Buffer.BlockCopy(tag, 0, output, NonceLength, TagLength);
        Buffer.BlockCopy(ciphertext, 0, output, NonceLength + TagLength, ciphertext.Length);
        return output;
    }

    private byte[]? UnprotectWithAes(byte[] raw) =>
        UnprotectWithAes(raw, LoadOrCreateMasterKey(_storageDirectory));

    private static byte[]? UnprotectWithAes(byte[] raw, byte[] key)
    {
        if (raw.Length < NonceLength + TagLength)
        {
            return null;
        }

        ReadOnlySpan<byte> nonce = raw.AsSpan(0, NonceLength);
        ReadOnlySpan<byte> tag = raw.AsSpan(NonceLength, TagLength);
        ReadOnlySpan<byte> ciphertext = raw.AsSpan(NonceLength + TagLength);
        byte[] plaintext = new byte[ciphertext.Length];
        try
        {
            using AesGcm aes = new(key, TagLength);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, AdditionalEntropy);
            return plaintext;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static byte[] LoadOrCreateMasterKey(string storageDirectory)
    {
        string fullDirectory = Path.GetFullPath(storageDirectory);
        lock (KeyGate)
        {
            if (_masterKeys.TryGetValue(fullDirectory, out byte[]? cached))
            {
                return cached;
            }

            EnsurePrivateDirectoryPermissions(fullDirectory);

            // 1) 只读收集所有现存候选密钥，绝不覆盖任何来源
            (byte[]? keyringKey, bool keyringFailed) = ReadKeyringKey();
            string keyFilePath = Path.Combine(fullDirectory, KeyFileName);
            byte[]? fileKey = ReadKeyFileStrict(keyFilePath, out bool keyFileExists, out string keyFileError);

            if (keyFileExists && fileKey is null)
            {
                // 密钥文件存在但损坏或读不出来：绝不能另起新密钥覆盖它，否则旧 accounts.token 永久打不开。
                throw new CryptographicException(
                    $"主密钥文件存在但无法读取或格式损坏，已中止以防覆盖凭据密钥（{keyFileError}）：{keyFilePath}");
            }

            List<byte[]> candidates = [];
            if (keyringKey is not null) candidates.Add(keyringKey);
            if (fileKey is not null && (keyringKey is null || !keyringKey.AsSpan().SequenceEqual(fileKey)))
            {
                candidates.Add(fileKey);
            }

            if (candidates.Count > 0)
            {
                byte[] selected = SelectMatchingKey(fullDirectory, candidates);
                _masterKeys[fullDirectory] = selected;
                return selected;
            }

            // 2) 一个可用候选都没有：若磁盘上还有加密凭据库，说明只是钥匙串暂时未解锁/服务不可用或密钥文件丢失，
            //    绝不能生成新密钥把旧库变成永远解不开的死数据（与 AgentSecretProtector fail-closed 原则一致）。
            string vaultPath = Path.Combine(fullDirectory, VaultFileName);
            if (HasExistingEncryptedVault(vaultPath))
            {
                string reason = keyringFailed
                    ? "系统钥匙串暂时不可用或未解锁（secret-tool 读取失败/超时），且本地密钥文件不存在"
                    : "本地密钥文件与钥匙串中均未找到主密钥";
                throw new CryptographicException(
                    $"检测到已有的加密账号库，但{reason}；已拒绝生成新密钥覆盖，请解锁钥匙串或恢复 {KeyFileName} 后重试。");
            }

            // 3) 确认是全新首次建库：生成一把密钥，同时写入 0600 密钥文件与钥匙串（同一把 K，后续钥匙串锁定也能回退到文件而不分叉）。
            byte[] generated = RandomNumberGenerator.GetBytes(KeyLength);
            bool fileStored = WriteKeyToFile(generated, fullDirectory);
            bool keyringStored = OperatingSystem.IsMacOS()
                ? WriteKeyToKeychain(generated)
                : WriteKeyToSecretService(generated);
            if (!fileStored && !keyringStored)
            {
                CryptographicOperations.ZeroMemory(generated);
                throw new CryptographicException("无法持久化主密钥：系统凭据库与密钥文件均不可用。");
            }

            _masterKeys[fullDirectory] = generated;
            return generated;
        }
    }

    private static byte[] SelectMatchingKey(string storageDirectory, List<byte[]> candidates)
    {
        if (candidates.Count == 1) return candidates[0];

        // 钥匙串与 key 文件里出现了两把不同的有效密钥（历史遗留/外部修改）：用现有密文试解，选真正能解开库的那把。
        string vaultPath = Path.Combine(storageDirectory, VaultFileName);
        string? stored = null;
        try
        {
            if (File.Exists(vaultPath)) stored = File.ReadAllText(vaultPath, Encoding.UTF8);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        if (!string.IsNullOrWhiteSpace(stored) && stored.TrimStart().StartsWith(EncryptedPrefix, StringComparison.Ordinal))
        {
            string encoded = stored.Trim()[EncryptedPrefix.Length..];
            try
            {
                byte[] raw = Convert.FromBase64String(encoded);
                foreach (byte[] candidate in candidates)
                {
                    byte[]? plain = UnprotectWithAes(raw, candidate);
                    if (plain is null) continue;
                    CryptographicOperations.ZeroMemory(plain);
                    return candidate;
                }
            }
            catch (FormatException)
            {
            }
        }

        // 没有可参考的密文库时优先钥匙串候选（候选 0 即钥匙串密钥）。
        return candidates[0];
    }

    private static bool HasExistingEncryptedVault(string vaultPath)
    {
        try
        {
            if (!File.Exists(vaultPath)) return false;
            string content = File.ReadAllText(vaultPath, Encoding.UTF8).Trim();
            if (content.Length == 0) return false;
            // 明文 JSON 库（迁移前）可以由新密钥安全加密接管；密文 mofuenc1: 或任何非 JSON 内容一律视为需要原钥匙。
            return content[0] != '{';
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return true; // 读不出来也不能冒然重置密钥
        }
    }

    private static (byte[]? Key, bool Failed) ReadKeyringKey()
    {
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                (int code, string output, string error) = RunProcess("security",
                    ["find-generic-password", "-a", KeychainAccount, "-s", KeychainService, "-w"]);
                if (code == 0 && TryDecodeKey(output, out byte[] key)) return (key, false);
                // macOS errSecItemNotFound = 44；二进制不存在（-2）走文件回退；超时(-3)或其余非零视为钥匙串不可用
                bool unavailable = code == -3 || (code != 44 && code != -2 && error.Length > 0) || (code != 0 && code != 44 && code != -2);
                return (null, unavailable);
            }

            (int exitCode, string lookupOutput, string lookupError) = RunProcess(
                "secret-tool", ["lookup", "service", KeychainService, "key", KeychainAccount]);
            if (exitCode == 0 && TryDecodeKey(lookupOutput, out byte[] secret))
            {
                return (secret, false);
            }

            // secret-tool 不存在（exitCode=-2 启动失败）：按无系统钥匙串处理，走本地 key 文件；
            // 工具在但超时(-3)或返回 D-Bus 解锁/连接错误：标记钥匙串故障，禁止新建覆盖已有凭据库。
            bool toolMissing = exitCode == -2;
            bool looksLikeServiceError = lookupError.Contains("dbus", StringComparison.OrdinalIgnoreCase) ||
                lookupError.Contains("unlock", StringComparison.OrdinalIgnoreCase) ||
                lookupError.Contains("lock", StringComparison.OrdinalIgnoreCase) ||
                lookupError.Contains("cannot", StringComparison.OrdinalIgnoreCase) ||
                lookupError.Contains("unable", StringComparison.OrdinalIgnoreCase) ||
                lookupError.Contains("denied", StringComparison.OrdinalIgnoreCase);
            return (null, !toolMissing && looksLikeServiceError);
        }
        catch
        {
            return (null, false);
        }
    }

    private static byte[]? ReadKeyFileStrict(string path, out bool exists, out string error)
    {
        exists = false;
        error = string.Empty;
        try
        {
            if (!File.Exists(path)) return null;
            exists = true;
            EnsurePrivateFilePermissions(path);
            string text = File.ReadAllText(path, Encoding.UTF8);
            if (TryDecodeKey(text, out byte[] key)) return key;

            error = "Base64 内容不是有效的 32 字节密钥";
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or CryptographicException)
        {
            error = e.GetType().Name + ": " + e.Message;
            return null;
        }
    }

    private static bool WriteKeyToSecretService(byte[] key)
    {
        string encoded = Convert.ToBase64String(key);
        (int exitCode, _, _) = RunProcess("secret-tool",
            ["store", "--label=MofuCore 账号令牌", "service", KeychainService, "key", KeychainAccount],
            encoded);
        return exitCode == 0;
    }

    private static bool WriteKeyToFile(byte[] key, string storageDirectory)
    {
        string temporaryPath = string.Empty;
        try
        {
            Directory.CreateDirectory(storageDirectory);
            EnsurePrivateDirectoryPermissions(storageDirectory);
            string path = Path.Combine(storageDirectory, KeyFileName);
            temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            // 创建时即限定 0600，避免密钥短暂以默认权限暴露
            FileStreamOptions options = new()
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
            };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }
            using (FileStream stream = new(temporaryPath, options))
            using (StreamWriter writer = new(stream, new UTF8Encoding(false)))
            {
                writer.Write(Convert.ToBase64String(key));
            }
            File.Move(temporaryPath, path, true);
            temporaryPath = string.Empty;
            EnsurePrivateFilePermissions(path);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (temporaryPath.Length > 0)
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch
                {
                }
            }
        }
    }

    internal static void EnsurePrivateDirectoryPermissions(string directory)
    {
        Directory.CreateDirectory(directory);
        if (OperatingSystem.IsWindows()) return;
        try
        {
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // 非 Unix 权限文件系统由 OS ACL 兜底
        }
    }

    internal static void EnsurePrivateFilePermissions(string path)
    {
        if (OperatingSystem.IsWindows() || !File.Exists(path)) return;
        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
        }
    }

    private static bool WriteKeyToKeychain(byte[] key)
    {
        // 主密钥经标准输入传给 security，避免 -w 明文出现在进程命令行（同机 ps 可读）
        (int exitCode, _, _) = RunProcess("security",
            ["add-generic-password", "-U", "-a", KeychainAccount, "-s", KeychainService,
                "-l", "MofuCore 账号令牌"],
            Convert.ToBase64String(key));
        return exitCode == 0;
    }

    private static bool TryDecodeKey(string value, out byte[] key)
    {
        key = [];
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        try
        {
            byte[] decoded = Convert.FromBase64String(value.Trim());
            if (decoded.Length != KeyLength)
            {
                return false;
            }

            key = decoded;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private const int KeychainProcessTimeoutMs = 5000;

    private static (int ExitCode, string Output, string Error) RunProcess(string fileName, string[] arguments, string? stdin = null)
    {
        Process? process = null;
        try
        {
            ProcessStartInfo startInfo = new(fileName)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = stdin is not null,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (string argument in arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }

            process = Process.Start(startInfo) ?? throw new InvalidOperationException("无法启动 " + fileName);
            if (stdin is not null)
            {
                try
                {
                    process.StandardInput.Write(stdin);
                    process.StandardInput.Close();
                }
                catch (IOException)
                {
                    // 子进程提前退出导致 broken pipe，由后续退出码判定失败
                }
            }

            // 并发排空 stdout/stderr，并设置总超时：secret-tool 在钥匙串锁定或 D-Bus 异常挂起时
            // 不能无限期卡死 KeyGate 与 UI 线程。
            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
            Task<string> stderrTask = process.StandardError.ReadToEndAsync();
            Task all = Task.WhenAll(process.WaitForExitAsync(), stdoutTask, stderrTask);
            if (!all.Wait(KeychainProcessTimeoutMs))
            {
                try
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                }
                catch
                {
                }
                return (-3, string.Empty, "keyring command timed out");
            }

            return (process.ExitCode, stdoutTask.Result, stderrTask.Result);
        }
        catch (AggregateException aggregate)
        {
            string message = aggregate.InnerExceptions.Count > 0 ? aggregate.InnerExceptions[0].Message : aggregate.Message;
            return (-2, string.Empty, message);
        }
        catch (Exception error)
        {
            // Process.Start 失败（如 secret-tool 未安装）也走这里；此时 process 尚未成功运行
            return (process is null ? -2 : -1, string.Empty, error.Message);
        }
        finally
        {
            process?.Dispose();
        }
    }
}
