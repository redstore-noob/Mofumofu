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
using MofuCore.Account;

namespace Mofumofu.Launcher.Services;

/// <summary>账户内容管理所面向的账号类型。</summary>
internal enum ManagedAccountKind
{
    Microsoft,
    Authlib,
    Offline,
}

/// <summary>官方档案里的一件披风；<see cref="Id"/> 用于 PUT 激活，「不显示」由 <c>null</c> 表示。</summary>
internal sealed record AccountCape(string Id, string Name, string? Url, string? Alias, bool IsActive)
{
    public string DisplayName => !string.IsNullOrWhiteSpace(Name)
        ? Name
        : !string.IsNullOrWhiteSpace(Alias) ? Alias! : Id;
}

/// <summary>一次账户内容读取的结果；读取失败时 <see cref="OfficialAvailable"/> 为 false 且 <see cref="Notice"/> 给出可读原因。</summary>
internal sealed record AccountContentSnapshot(
    ManagedAccountKind Kind,
    string CurrentUsername,
    string? Uuid,
    string? SkinUrl,
    bool Slim,
    string? ActiveCapeId,
    IReadOnlyList<AccountCape> Capes,
    bool OfficialAvailable,
    string? Notice)
{
    public bool IsMicrosoft => Kind == ManagedAccountKind.Microsoft;

    public static AccountContentSnapshot LocalOnly(ManagedAccountKind kind, string username, string? notice = null) =>
        new(kind, username, null, null, false, null, Array.Empty<AccountCape>(), false, notice);
}

internal enum AccountErrorKind
{
    None,
    Validation,
    NotSupported,
    NotAvailable,
    Unauthorized,
    RateLimited,
    Network,
    Server,
    InvalidResponse,
    Unknown,
}

/// <summary>账户内容操作（设置披风 / 上传皮肤 / 修改用户名）的结果；<see cref="Message"/> 始终可直接展示给用户。</summary>
internal sealed record AccountManagementResult(
    bool Success,
    string Message,
    string? NewUsername = null,
    AccountContentSnapshot? Content = null,
    AccountErrorKind ErrorKind = AccountErrorKind.None,
    byte[]? CapeTexture = null)
{
    public static AccountManagementResult Ok(
        string message,
        string? newUsername = null,
        AccountContentSnapshot? content = null,
        byte[]? capeTexture = null) =>
        new(true, message, newUsername, content, AccountErrorKind.None, capeTexture);

    public static AccountManagementResult Fail(string message, AccountErrorKind kind) =>
        new(false, message, ErrorKind: kind);
}

/// <summary>
/// 账户内容管理服务抽象：账户页只依赖这个接口，无头测试注入假实现即可验证「选择披风 / 修改用户名」等交互，
/// 不会触达真实网络或真实凭据库。
/// </summary>
internal interface IAccountManagementService
{
    string OptiFineCapeUrl { get; }

    Task<AccountContentSnapshot> GetContentAsync(AccountRow account, CancellationToken cancellationToken = default);

    /// <summary>设置官方披风；<paramref name="cape"/> 为 <c>null</c> 表示「不显示」（PUT capeId=null）。</summary>
    Task<AccountManagementResult> SetActiveCapeAsync(AccountRow account, AccountCape? cape, CancellationToken cancellationToken = default);

    Task<AccountManagementResult> UploadSkinAsync(AccountRow account, byte[] pngBytes, bool slim, CancellationToken cancellationToken = default);

    Task<AccountManagementResult> ChangeUsernameAsync(AccountRow account, string newUsername, CancellationToken cancellationToken = default);

    /// <summary>下载披风贴图用于缩略图 / 3D 预览；失败返回 <c>null</c>，不抛异常（调用方取消除外）。</summary>
    Task<byte[]?> LoadCapeTextureAsync(string url, CancellationToken cancellationToken = default);
}

/// <summary>凭据读写入口：真实实现走 <see cref="MinecraftTokenHandle"/>，测试可替换。</summary>
internal interface IAccountCredentialGateway
{
    MicrosoftAccount? FindMicrosoft(string username);

    bool HasAuthlib(string username);

    /// <summary>访问令牌临近过期时刷新并落盘；未过期直接返回原凭据。</summary>
    Task<MicrosoftAccount> EnsureFreshAsync(MicrosoftAccount account, CancellationToken cancellationToken);

    /// <summary>强制刷新（用于服务端返回 401 后重试一次）并落盘。</summary>
    Task<MicrosoftAccount> RefreshAsync(MicrosoftAccount account, CancellationToken cancellationToken);

    bool UpdateMicrosoft(MicrosoftAccount account);

    /// <summary>查找可用于皮肤站皮肤上传的角色凭据；旧测试假实现可保持默认返回空。</summary>
    AuthlibCredential? FindAuthlib(AccountRow account) => null;

    /// <summary>校验或刷新皮肤站令牌并原位写回凭据库，再用刷新后的令牌上传皮肤。</summary>
    Task<AuthlibCredential> RefreshAuthlibForUploadAsync(AuthlibCredential credential, CancellationToken cancellationToken) =>
        Task.FromException<AuthlibCredential>(new NotSupportedException("当前凭据网关不支持皮肤站令牌刷新。"));

    Task UploadAuthlibSkinAsync(AuthlibCredential credential, byte[] pngBytes, bool slim, CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException("当前凭据网关不支持皮肤站皮肤上传。"));
}

/// <summary>默认凭据网关：复用 MofuCore 的加密凭据库与令牌刷新链路，只在更新仍存在的账号时写回。</summary>
internal sealed class TokenHandleAccountGateway : IAccountCredentialGateway
{
    private readonly MinecraftTokenHandle _handle;

    public TokenHandleAccountGateway(MinecraftTokenHandle? handle = null)
    {
        _handle = handle ?? new MinecraftTokenHandle();
    }

    public MicrosoftAccount? FindMicrosoft(string username) =>
        _handle.LoadMicrosoftAccounts().FirstOrDefault(account =>
            string.Equals(account.Username, username, StringComparison.OrdinalIgnoreCase));

    public bool HasAuthlib(string username) =>
        _handle.LoadAuthlibCredentials().Any(credential =>
            string.Equals(
                string.IsNullOrWhiteSpace(credential.ProfileName) ? credential.Username : credential.ProfileName,
                username,
                StringComparison.OrdinalIgnoreCase));

    public Task<MicrosoftAccount> EnsureFreshAsync(MicrosoftAccount account, CancellationToken cancellationToken) =>
        account.IsExpired ? RefreshAsync(account, cancellationToken) : Task.FromResult(account);

    public async Task<MicrosoftAccount> RefreshAsync(MicrosoftAccount account, CancellationToken cancellationToken)
    {
        try
        {
            MicrosoftAccount refreshed = await _handle.RefreshAsync(account, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(refreshed.Uuid)) refreshed.Uuid = account.Uuid;
            if (!_handle.UpdateMicrosoftAccountIfRefreshTokenMatches(account.Uuid, account.RefreshToken, refreshed))
            {
                // 若库中已有别的并发刷新写入的新会话，采用库中最新令牌而不是把旧快照写回去；
                // 若是账号已删除，只返回给当前在途调用使用，不再写库复活它。
                MicrosoftAccount? stored = _handle.LoadMicrosoftAccounts().FirstOrDefault(item =>
                    string.Equals((item.Uuid ?? string.Empty).Replace("-", string.Empty),
                                  (account.Uuid ?? string.Empty).Replace("-", string.Empty),
                                  StringComparison.OrdinalIgnoreCase));
                if (stored is not null && !string.Equals(stored.RefreshToken, account.RefreshToken, StringComparison.Ordinal))
                {
                    return stored;
                }
            }

            return refreshed;
        }
        catch (RotatedCredentialsException rotated)
        {
            // 令牌已轮换但后续交换失败：CAS 只写新 RT（库中 RT 仍是本次旧值时），不覆盖并发会话。
            MicrosoftAccount saved = account.Clone();
            saved.RefreshToken = rotated.RefreshedAccount.RefreshToken;
            _handle.UpdateMicrosoftAccountIfRefreshTokenMatches(account.Uuid, account.RefreshToken, saved);
            throw;
        }
    }

    public bool UpdateMicrosoft(MicrosoftAccount account) => _handle.UpdateMicrosoftAccount(account);

    /// <summary>只更新用户名，不动令牌字段（改名 PUT 成功后的本地写回）。</summary>
    public bool UpdateUsernameOnly(string uuid, string username) => _handle.UpdateMicrosoftUsername(uuid, username);

    public AuthlibCredential? FindAuthlib(AccountRow account) =>
        SkinTextureService.FindAuthlibCredential(_handle.LoadAuthlibCredentials(), account)?.Clone();

    public async Task<AuthlibCredential> RefreshAuthlibForUploadAsync(AuthlibCredential credential, CancellationToken cancellationToken)
    {
        AuthlibCredential refreshed = await _handle.Authlib
            .ValidateOrRefreshCredentialAsync(credential, _handle.GetOrCreateClientToken(), cancellationToken)
            .ConfigureAwait(false);
        // 只更新仍存在的原账号，不把页面打开期间已删除的凭据写回来。
        _handle.UpdateAuthlibCredential(credential.ProfileUuid, credential.ApiRoot, refreshed);
        return refreshed;
    }

    public Task UploadAuthlibSkinAsync(AuthlibCredential credential, byte[] pngBytes, bool slim, CancellationToken cancellationToken) =>
        _handle.Authlib.UploadSkinAsync(credential, pngBytes, slim, cancellationToken);
}

/// <summary>
/// 账户内容管理：通过 Mojang / Minecraft Services API 读取官方档案（皮肤 / 披风 / 用户名），
/// 设置当前披风、上传官方皮肤、修改正版用户名，并把结果同步回凭据库与本地档案缓存。
/// <para>
/// 设计要点：
/// <list type="bullet">
/// <item>所有网络请求走注入的 <see cref="HttpClient"/>，测试用假 handler 断言请求路径 / 方法 / 请求体，绝不访问真实网络。</item>
/// <item>令牌只放在 Authorization 头里，从不写入日志、提示或异常消息。</item>
/// <item>401 时通过凭据网关强制刷新一次再重试；429 / 403 / 5xx / 离线都映射成用户可读的中文提示。</item>
/// <item>离线账户与皮肤站账户不访问 Mojang 官方接口，只返回本地状态与解释。</item>
/// </list>
/// </para>
/// </summary>
internal sealed class AccountManagementService : IAccountManagementService
{
    public const string DefaultOptiFineCapeUrl = "https://optifine.net/donate";
    internal const string ProfileEndpoint = "https://api.minecraftservices.com/minecraft/profile";
    internal const string CapesActiveEndpoint = "https://api.minecraftservices.com/minecraft/profile/capes/active";
    internal const string SkinsEndpoint = "https://api.minecraftservices.com/minecraft/profile/skins";
    internal const string NameEndpointPrefix = "https://api.minecraftservices.com/minecraft/profile/name/";

    private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(15);
    private const long MaxCapeTextureBytes = 2 * 1024 * 1024;
    private static readonly HttpClient SharedHttp = CreateSharedHttpClient();

    private readonly HttpClient _http;
    private readonly IAccountCredentialGateway _gateway;

    public AccountManagementService(HttpClient? httpClient = null, IAccountCredentialGateway? gateway = null)
    {
        _http = httpClient ?? SharedHttp;
        _gateway = gateway ?? new TokenHandleAccountGateway();
    }

    public string OptiFineCapeUrl => DefaultOptiFineCapeUrl;

    private static HttpClient CreateSharedHttpClient()
    {
        var client = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All })
        {
            Timeout = TimeSpan.FromSeconds(20),
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mofumofu.Launcher/1.0 (account-content)");
        return client;
    }

    // ---------------- 校验 ----------------

    /// <summary>Mojang 用户名规则：3-16 位 ASCII 字母、数字或下划线。合法返回 <c>null</c>，否则返回可读错误。</summary>
    internal static string? ValidateUsername(string? username)
    {
        string name = (username ?? string.Empty).Trim();
        if (name.Length == 0) return "请输入新用户名";
        if (name.Length < 3 || name.Length > 16) return "用户名长度需为 3-16 个字符";
        foreach (char ch in name)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch == '_')) return "用户名只能包含字母、数字和下划线";
        }

        return null;
    }

    // ---------------- 读取内容 ----------------

    public async Task<AccountContentSnapshot> GetContentAsync(AccountRow account, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        ManagedAccountKind kind = ResolveKind(account);
        if (kind != ManagedAccountKind.Microsoft)
        {
            return AccountContentSnapshot.LocalOnly(kind, account.Name);
        }

        MicrosoftAccount? stored;
        try
        {
            stored = _gateway.FindMicrosoft(account.Name);
        }
        catch (Exception)
        {
            return AccountContentSnapshot.LocalOnly(kind, account.Name, "读取本地账号凭据失败，请稍后重试");
        }

        if (stored is null)
        {
            return AccountContentSnapshot.LocalOnly(kind, account.Name,
                "找不到该账号的登录令牌，请重新登录该 Microsoft 账户");
        }

        using var timeout = CreateTimeout(cancellationToken);
        try
        {
            var (_, response) = await SendAuthorizedAsync(
                stored, () => new HttpRequestMessage(HttpMethod.Get, ProfileEndpoint), timeout.Token).ConfigureAwait(false);
            using (response)
            {
                string body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    return ParseProfile(account.Name, body, stored);
                }

                return AccountContentSnapshot.LocalOnly(kind, stored.Username,
                    DescribeProfileFailure(response.StatusCode, body));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return AccountContentSnapshot.LocalOnly(kind, stored.Username, "连接 Mojang 超时，请检查网络后重试");
        }
        catch (MicrosoftAuthenticationException)
        {
            return AccountContentSnapshot.LocalOnly(kind, stored.Username,
                "登录凭据已失效或无法刷新，请重新登录该 Microsoft 账户");
        }
        catch (RotatedCredentialsException)
        {
            return AccountContentSnapshot.LocalOnly(kind, stored.Username,
                "登录凭据已刷新，但暂时无法获取 Minecraft 档案，请稍后重试或重新登录该 Microsoft 账户");
        }
        catch (HttpRequestException)
        {
            return AccountContentSnapshot.LocalOnly(kind, stored.Username, "无法连接 Mojang 服务，请检查网络后重试");
        }
        catch (JsonException)
        {
            return AccountContentSnapshot.LocalOnly(kind, stored.Username, "Mojang 返回了无法解析的档案数据，请稍后重试");
        }
        catch (Exception)
        {
            return AccountContentSnapshot.LocalOnly(kind, stored.Username, "读取账户内容失败，请稍后重试");
        }
    }

    private static string DescribeProfileFailure(HttpStatusCode status, string body)
    {
        int code = (int)status;
        if (status == HttpStatusCode.Unauthorized) return "登录凭据已失效，请重新登录该 Microsoft 账户后再试";
        if (status == HttpStatusCode.Forbidden) return "该 Microsoft 账户无权读取 Minecraft 档案（可能尚未购买 Java 版）";
        if (status == HttpStatusCode.NotFound) return "该 Microsoft 账户尚未创建 Minecraft 档案（可能未购买 Java 版）";
        if (status == HttpStatusCode.TooManyRequests) return "请求过于频繁，已被 Mojang 限流，请稍后再试";
        if (code >= 500) return $"Mojang 服务暂时不可用（HTTP {code}），请稍后重试";
        string detail = ExtractError(body);
        return detail.Length > 0 ? $"读取 Minecraft 档案失败（HTTP {code}）：{detail}" : $"读取 Minecraft 档案失败（HTTP {code}）";
    }

    private static AccountContentSnapshot ParseProfile(string fallbackUsername, string body, MicrosoftAccount account)
    {
        using JsonDocument document = JsonDocument.Parse(body);
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new JsonException("profile payload is not an object");

        string name = ReadString(root, "name");
        if (string.IsNullOrWhiteSpace(name))
            name = !string.IsNullOrWhiteSpace(account.Username) ? account.Username : fallbackUsername;
        string id = ReadString(root, "id");
        if (string.IsNullOrWhiteSpace(id)) id = account.Uuid;

        string? skinUrl = null;
        bool slim = false;
        if (root.TryGetProperty("skins", out JsonElement skins) && skins.ValueKind == JsonValueKind.Array)
        {
            bool picked = false;
            foreach (JsonElement skin in skins.EnumerateArray())
            {
                if (skin.ValueKind != JsonValueKind.Object) continue;
                string state = ReadString(skin, "state");
                string variant = ReadString(skin, "variant");
                string url = ReadString(skin, "url");
                bool active = string.Equals(state, "ACTIVE", StringComparison.OrdinalIgnoreCase);
                if (picked && !active) continue;
                if (!picked || active)
                {
                    picked = true;
                    skinUrl = NormalizeMojangUrl(url);
                    slim = string.Equals(variant, "slim", StringComparison.OrdinalIgnoreCase);
                }

                if (active) break;
            }
        }

        var capes = new List<AccountCape>();
        string? activeCapeId = null;
        if (root.TryGetProperty("capes", out JsonElement capeArray) && capeArray.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement cape in capeArray.EnumerateArray())
            {
                if (cape.ValueKind != JsonValueKind.Object) continue;
                string capeId = ReadString(cape, "id");
                if (string.IsNullOrWhiteSpace(capeId)) continue;
                string alias = ReadString(cape, "alias");
                string state = ReadString(cape, "state");
                bool active = string.Equals(state, "ACTIVE", StringComparison.OrdinalIgnoreCase);
                string display = !string.IsNullOrWhiteSpace(alias) ? alias : capeId;
                if (active) activeCapeId ??= capeId;
                capes.Add(new AccountCape(
                    capeId,
                    display,
                    NormalizeMojangUrl(ReadString(cape, "url")),
                    string.IsNullOrWhiteSpace(alias) ? null : alias,
                    active));
            }
        }

        return new AccountContentSnapshot(
            ManagedAccountKind.Microsoft,
            name,
            id,
            NormalizeMojangUrl(skinUrl),
            slim,
            activeCapeId,
            capes,
            true,
            null);
    }

    // ---------------- 设置官方披风 ----------------

    public Task<AccountManagementResult> SetActiveCapeAsync(
        AccountRow account, AccountCape? cape, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (!account.IsMicrosoft)
        {
            string unsupported = ResolveKind(account) == ManagedAccountKind.Authlib
                ? "皮肤站账户不支持设置官方披风，仅支持本机披风预览"
                : "离线账户不支持设置官方披风，仅支持本机披风预览";
            return Task.FromResult(AccountManagementResult.Fail(unsupported, AccountErrorKind.NotSupported));
        }

        if (cape is not null && string.IsNullOrWhiteSpace(cape.Id))
        {
            return Task.FromResult(AccountManagementResult.Fail(
                "披风标识无效，请刷新披风列表后重试", AccountErrorKind.Validation));
        }

        return RunAsync(async () =>
        {
            MicrosoftAccount? stored = _gateway.FindMicrosoft(account.Name);
            if (stored is null)
            {
                return AccountManagementResult.Fail(
                    "找不到该账号的登录令牌，请重新登录该 Microsoft 账户", AccountErrorKind.Unauthorized);
            }

            using var timeout = CreateTimeout(cancellationToken);
            string payload = JsonSerializer.Serialize(new ActiveCapeRequest { CapeId = cape?.Id });
            var (_, response) = await SendAuthorizedAsync(
                stored,
                () => new HttpRequestMessage(HttpMethod.Put, CapesActiveEndpoint)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json"),
                },
                timeout.Token).ConfigureAwait(false);

            using (response)
            {
                string body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound)
                    {
                        string info = ExtractError(body);
                        string suffix = info.Length > 0 ? $"：{info}" : string.Empty;
                        return AccountManagementResult.Fail(
                            $"设置披风失败，Mojang 未接受该披风{suffix}", AccountErrorKind.NotAvailable);
                    }

                    return FailFromStatus(response.StatusCode, body, "设置披风");
                }

                byte[]? texture = null;
                if (cape is not null && !string.IsNullOrWhiteSpace(cape.Url))
                {
                    texture = await TryDownloadTextureAsync(cape.Url, timeout.Token).ConfigureAwait(false);
                }

                UpdateCachedCape(account.Name, texture is null ? null : SkinTextureService.ToDataUrl(texture));
                string message = cape is null
                    ? "已关闭官方披风显示"
                    : $"已切换为披风「{cape.DisplayName}」";
                return AccountManagementResult.Ok(message, capeTexture: texture);
            }
        }, cancellationToken);
    }

    private sealed class ActiveCapeRequest
    {
        [System.Text.Json.Serialization.JsonPropertyName("capeId")]
        public string? CapeId { get; set; }
    }

    // ---------------- 上传官方皮肤 ----------------

    public Task<AccountManagementResult> UploadSkinAsync(
        AccountRow account, byte[] pngBytes, bool slim, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (pngBytes is null || pngBytes.Length == 0)
        {
            return Task.FromResult(AccountManagementResult.Fail("皮肤文件为空，请重新选择", AccountErrorKind.Validation));
        }

        if (!LooksLikePng(pngBytes))
        {
            return Task.FromResult(AccountManagementResult.Fail("皮肤文件不是有效的 PNG 图片", AccountErrorKind.Validation));
        }

        if (!account.IsMicrosoft)
        {
            if (account.IsAuthlib || ResolveKind(account) == ManagedAccountKind.Authlib)
                return UploadAuthlibSkinCoreAsync(account, pngBytes, slim, cancellationToken);
            const string unsupported = "离线账户不支持上传官方皮肤，可使用「本地皮肤」更换本机预览";
            return Task.FromResult(AccountManagementResult.Fail(unsupported, AccountErrorKind.NotSupported));
        }

        return RunAsync(async () =>
        {
            MicrosoftAccount? stored = _gateway.FindMicrosoft(account.Name);
            if (stored is null)
            {
                return AccountManagementResult.Fail(
                    "找不到该账号的登录令牌，请重新登录该 Microsoft 账户", AccountErrorKind.Unauthorized);
            }

            using var timeout = CreateTimeout(cancellationToken, TimeSpan.FromSeconds(60));
            var (_, response) = await SendAuthorizedAsync(
                stored, () => CreateSkinUploadRequest(pngBytes, slim), timeout.Token).ConfigureAwait(false);
            using (response)
            {
                string body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    if (response.StatusCode == HttpStatusCode.BadRequest || (int)response.StatusCode == 413)
                    {
                        string info = ExtractError(body);
                        string suffix = info.Length > 0 ? $"：{info}" : string.Empty;
                        return AccountManagementResult.Fail(
                            $"Mojang 拒绝了这张皮肤{suffix}", AccountErrorKind.NotAvailable);
                    }

                    if (response.StatusCode == HttpStatusCode.Forbidden)
                    {
                        return AccountManagementResult.Fail(
                            "该 Microsoft 账户无权上传官方皮肤，请确认已购买 Minecraft Java 版并重新登录",
                            AccountErrorKind.Unauthorized);
                    }

                    return FailFromStatus(response.StatusCode, body, "上传皮肤");
                }

                UpdateCachedSkin(account.Name, pngBytes, slim);
                return AccountManagementResult.Ok("皮肤已上传到 Mojang，稍等片刻即可在游戏中生效");
            }
        }, cancellationToken);
    }

    private Task<AccountManagementResult> UploadAuthlibSkinCoreAsync(
        AccountRow account, byte[] pngBytes, bool slim, CancellationToken cancellationToken)
    {
        return RunAsync(async () =>
        {
            AuthlibCredential? stored;
            try { stored = _gateway.FindAuthlib(account); }
            catch (Exception) { stored = null; }
            if (stored is null)
            {
                return AccountManagementResult.Fail(
                    "找不到该皮肤站账号的登录令牌，请重新登录该皮肤站账户", AccountErrorKind.Unauthorized);
            }

            using var timeout = CreateTimeout(cancellationToken, TimeSpan.FromSeconds(60));
            try
            {
                AuthlibCredential refreshed = await _gateway
                    .RefreshAuthlibForUploadAsync(stored, timeout.Token).ConfigureAwait(false);
                await _gateway.UploadAuthlibSkinAsync(refreshed, pngBytes, slim, timeout.Token).ConfigureAwait(false);
                return AccountManagementResult.Ok("皮肤已上传到皮肤站，稍等片刻即可在游戏中生效");
            }
            catch (AuthlibAuthenticationException error)
            {
                AccountErrorKind kind = error.IsTransient
                    ? AccountErrorKind.Network
                    : error.Message.Contains("重新登录", StringComparison.Ordinal) ||
                    error.Message.Contains("访问令牌", StringComparison.Ordinal) ||
                    error.Message.Contains("HTTP 401", StringComparison.Ordinal) ||
                    error.Message.Contains("HTTP 403", StringComparison.Ordinal)
                    ? AccountErrorKind.Unauthorized
                    : error.Message.Contains("无法连接", StringComparison.Ordinal) ||
                      error.Message.Contains("超时", StringComparison.Ordinal) ||
                      error.Message.Contains("网络", StringComparison.Ordinal)
                        ? AccountErrorKind.Network
                        : AccountErrorKind.NotAvailable;
                return AccountManagementResult.Fail(error.Message, kind);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return AccountManagementResult.Fail("连接皮肤站超时，请检查网络后重试", AccountErrorKind.Network);
            }
        }, cancellationToken);
    }

    private static HttpRequestMessage CreateSkinUploadRequest(byte[] pngBytes, bool slim)
    {
        var form = new MultipartFormDataContent();
        form.Add(new StringContent(slim ? "slim" : "classic"), "variant");
        var file = new ByteArrayContent(pngBytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(file, "file", "skin.png");
        return new HttpRequestMessage(HttpMethod.Post, SkinsEndpoint) { Content = form };
    }

    // ---------------- 修改用户名 ----------------

    public Task<AccountManagementResult> ChangeUsernameAsync(
        AccountRow account, string newUsername, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        string name = (newUsername ?? string.Empty).Trim();
        string? validation = ValidateUsername(name);
        if (validation is not null)
        {
            return Task.FromResult(AccountManagementResult.Fail(validation, AccountErrorKind.Validation));
        }

        if (!account.IsMicrosoft)
        {
            string unsupported = ResolveKind(account) == ManagedAccountKind.Authlib
                ? "皮肤站账户的用户名由认证服务器管理，不支持在启动器内修改"
                : "离线账户不支持通过 Mojang 修改用户名；如需更换，请重新添加一个离线账户";
            return Task.FromResult(AccountManagementResult.Fail(unsupported, AccountErrorKind.NotSupported));
        }

        return RunAsync(async () =>
        {
            MicrosoftAccount? stored = _gateway.FindMicrosoft(account.Name);
            if (stored is null)
            {
                return AccountManagementResult.Fail(
                    "找不到该账号的登录令牌，请重新登录该 Microsoft 账户", AccountErrorKind.Unauthorized);
            }

            if (string.Equals(name, stored.Username, StringComparison.OrdinalIgnoreCase))
            {
                return AccountManagementResult.Fail("新用户名与当前用户名相同，无需修改", AccountErrorKind.Validation);
            }

            using var timeout = CreateTimeout(cancellationToken);
            string escaped = Uri.EscapeDataString(name);

            // 1) 可用性检查：GET /minecraft/profile/name/{name}/available
            var (fresh, availableResponse) = await SendAuthorizedAsync(
                stored,
                () => new HttpRequestMessage(HttpMethod.Get, NameEndpointPrefix + escaped + "/available"),
                timeout.Token).ConfigureAwait(false);
            using (availableResponse)
            {
                string availableBody = await availableResponse.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                if (!availableResponse.IsSuccessStatusCode)
                {
                    if (availableResponse.StatusCode == HttpStatusCode.BadRequest)
                    {
                        return AccountManagementResult.Fail(
                            $"用户名「{name}」格式不被 Mojang 接受（需为 3-16 位字母、数字、下划线）",
                            AccountErrorKind.Validation);
                    }

                    if (availableResponse.StatusCode == HttpStatusCode.NotFound)
                    {
                        // 旧版接口对无效名字可能返回 404；按不可用处理，不继续提交改名。
                        return AccountManagementResult.Fail(
                            $"用户名「{name}」不可用，请换一个", AccountErrorKind.NotAvailable);
                    }

                    return FailFromStatus(availableResponse.StatusCode, availableBody, "检查用户名可用性");
                }

                string status = ParseAvailabilityStatus(availableBody);
                if (string.Equals(status, "AVAILABLE", StringComparison.OrdinalIgnoreCase))
                {
                    // 可用，继续改名。
                }
                else if (string.Equals(status, "DUPLICATE", StringComparison.OrdinalIgnoreCase))
                {
                    return AccountManagementResult.Fail(
                        $"用户名「{name}」已被占用，请换一个", AccountErrorKind.NotAvailable);
                }
                else if (string.Equals(status, "NOT_ALLOWED", StringComparison.OrdinalIgnoreCase))
                {
                    return AccountManagementResult.Fail(
                        $"用户名「{name}」不被 Mojang 允许使用，请换一个", AccountErrorKind.NotAvailable);
                }
                else
                {
                    return AccountManagementResult.Fail(
                        $"检查用户名可用性失败：Mojang 返回了未知状态「{status}」", AccountErrorKind.InvalidResponse);
                }
            }

            // 2) 改名：PUT /minecraft/profile/name/{name}
            var (_, changeResponse) = await SendAuthorizedAsync(
                fresh,
                () => new HttpRequestMessage(HttpMethod.Put, NameEndpointPrefix + escaped),
                timeout.Token).ConfigureAwait(false);
            using (changeResponse)
            {
                string changeBody = await changeResponse.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                if (!changeResponse.IsSuccessStatusCode)
                {
                    return MapNameChangeFailure(changeResponse.StatusCode, changeBody, name);
                }
            }

            MicrosoftAccount updated = fresh.Clone();
            updated.Username = name;
            bool usernameWritten = _gateway is TokenHandleAccountGateway realGateway
                ? realGateway.UpdateUsernameOnly(fresh.Uuid, name)
                : _gateway.UpdateMicrosoft(updated);
            if (!usernameWritten)
            {
                return AccountManagementResult.Fail(
                    $"用户名已在 Mojang 修改为「{name}」，但本地凭据已不存在，请删除该账号后重新添加",
                    AccountErrorKind.Unknown);
            }

            MigrateLocalData(account.Name, name);
            return AccountManagementResult.Ok($"用户名已修改为「{name}」", newUsername: name);
        }, cancellationToken);
    }

    private static string ParseAvailabilityStatus(string body)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
                return ReadString(document.RootElement, "status");
        }
        catch (JsonException)
        {
        }

        return string.Empty;
    }

    private static AccountManagementResult MapNameChangeFailure(HttpStatusCode status, string body, string newName)
    {
        string info = ExtractError(body);
        if (info.Length > 0)
        {
            if (info.Contains("not available", StringComparison.OrdinalIgnoreCase) ||
                info.Contains("already", StringComparison.OrdinalIgnoreCase) ||
                info.Contains("duplicate", StringComparison.OrdinalIgnoreCase))
            {
                return AccountManagementResult.Fail(
                    $"用户名「{newName}」已被占用，请换一个", AccountErrorKind.NotAvailable);
            }

            if (info.Contains("not allowed", StringComparison.OrdinalIgnoreCase))
            {
                return AccountManagementResult.Fail(
                    $"用户名「{newName}」不被 Mojang 允许使用，请换一个", AccountErrorKind.NotAvailable);
            }

            if (info.Contains("invalid", StringComparison.OrdinalIgnoreCase) ||
                info.Contains("malformed", StringComparison.OrdinalIgnoreCase))
            {
                return AccountManagementResult.Fail(
                    $"用户名「{newName}」格式不被 Mojang 接受（需为 3-16 位字母、数字、下划线）",
                    AccountErrorKind.Validation);
            }
        }

        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return AccountManagementResult.Fail(
                "登录凭据已失效或无权修改用户名，请重新登录该 Microsoft 账户后再试", AccountErrorKind.Unauthorized);
        }

        if (status == HttpStatusCode.TooManyRequests)
        {
            return AccountManagementResult.Fail(
                "修改用户名过于频繁，已被 Mojang 限流，请稍后再试", AccountErrorKind.RateLimited);
        }

        if ((int)status >= 500)
        {
            return AccountManagementResult.Fail(
                $"Mojang 服务暂时不可用（HTTP {(int)status}），请稍后重试", AccountErrorKind.Server);
        }

        string suffix = info.Length > 0 ? $"：{info}" : string.Empty;
        return AccountManagementResult.Fail(
            $"修改用户名失败（HTTP {(int)status}）{suffix}", AccountErrorKind.Server);
    }

    /// <summary>改名成功后把本机皮肤 / 披风 / 档案缓存迁到新用户名，避免皮肤头像与预览「跟丢」。</summary>
    private static void MigrateLocalData(string oldName, string newName)
    {
        try
        {
            string? oldSkin = SkinTextureService.ExistingCustomSkin(oldName);
            if (oldSkin is not null)
            {
                SkinTextureService.SaveCustomSkin(oldSkin, newName);
                SkinTextureService.DeleteCustomSkin(oldName);
            }

            string? oldCape = SkinTextureService.ExistingCape(oldName);
            if (oldCape is not null)
            {
                SkinTextureService.SaveCape(oldCape, newName);
                SkinTextureService.DeleteCape(oldName);
            }

            MojangProfileService.ProfileCacheEntry? cache = MojangProfileService.ReadCache(oldName);
            if (cache is not null && !string.IsNullOrEmpty(cache.Skin))
            {
                MojangProfileService.WriteCache(newName,
                    new SkinTexture(newName, cache.Skin, cache.Cape, cache.Slim, "cache"));
                MojangProfileService.DeleteCache(oldName);
            }

            SkinHeadService.Invalidate(oldName);
            SkinHeadService.Invalidate(newName);
        }
        catch (Exception)
        {
            // 本地缓存迁移是尽力而为：失败不影响已经成功的改名与凭据更新。
        }
    }

    // ---------------- 披风贴图 ----------------

    public async Task<byte[]?> LoadCapeTextureAsync(string url, CancellationToken cancellationToken = default)
    {
        if (!IsAllowedTextureUrl(url)) return null;

        try
        {
            using var timeout = CreateTimeout(cancellationToken);
            using HttpResponseMessage response = await _http
                .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            if (response.Content.Headers.ContentLength is > MaxCapeTextureBytes) return null;

            await using Stream stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, timeout.Token).ConfigureAwait(false);
            return buffer.Length is > 0 and <= MaxCapeTextureBytes ? buffer.ToArray() : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task<byte[]?> TryDownloadTextureAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            return await LoadCapeTextureAsync(url, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool IsAllowedTextureUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) &&
        uri.Scheme == Uri.UriSchemeHttps &&
        (string.Equals(uri.Host, "textures.minecraft.net", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.EndsWith(".minecraft.net", StringComparison.OrdinalIgnoreCase));

    // ---------------- 本地缓存同步 ----------------

    private static void UpdateCachedCape(string username, string? capeDataUrl)
    {
        try
        {
            MojangProfileService.ProfileCacheEntry? entry = MojangProfileService.ReadCache(username);
            if (entry is null || string.IsNullOrEmpty(entry.Skin)) return;
            MojangProfileService.WriteCache(username,
                new SkinTexture(entry.Name, entry.Skin, capeDataUrl, entry.Slim, "cache"));
        }
        catch (Exception)
        {
        }
    }

    private static void UpdateCachedSkin(string username, byte[] pngBytes, bool slim)
    {
        try
        {
            MojangProfileService.ProfileCacheEntry? entry = MojangProfileService.ReadCache(username);
            string dataUrl = SkinTextureService.ToDataUrl(pngBytes);
            if (entry is null || string.IsNullOrEmpty(entry.Skin))
            {
                entry = new MojangProfileService.ProfileCacheEntry { Name = username };
            }

            entry.Skin = dataUrl;
            entry.Slim = slim;
            entry.FetchedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            MojangProfileService.WriteCache(username, entry.ToTexture());
        }
        catch (Exception)
        {
        }
    }

    // ---------------- 请求与错误映射 ----------------

    private async Task<(MicrosoftAccount Account, HttpResponseMessage Response)> SendAuthorizedAsync(
        MicrosoftAccount account, Func<HttpRequestMessage> requestFactory, CancellationToken cancellationToken)
    {
        MicrosoftAccount current = await _gateway.EnsureFreshAsync(account, cancellationToken).ConfigureAwait(false);
        HttpResponseMessage response = await SendOnceAsync(current, requestFactory(), cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Unauthorized) return (current, response);

        // 访问令牌可能已被服务端提前吊销：强制刷新一次后重试同一请求。
        response.Dispose();
        current = await _gateway.RefreshAsync(current, cancellationToken).ConfigureAwait(false);
        response = await SendOnceAsync(current, requestFactory(), cancellationToken).ConfigureAwait(false);
        return (current, response);
    }

    private async Task<HttpResponseMessage> SendOnceAsync(
        MicrosoftAccount account, HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using (request)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessToken);
            return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
    }

    private static CancellationTokenSource CreateTimeout(CancellationToken cancellationToken, TimeSpan? budget = null)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(budget ?? OperationTimeout);
        return timeout;
    }

    private static async Task<AccountManagementResult> RunAsync(
        Func<Task<AccountManagementResult>> action, CancellationToken cancellationToken)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return AccountManagementResult.Fail("操作已取消", AccountErrorKind.Unknown);
        }
        catch (OperationCanceledException)
        {
            return AccountManagementResult.Fail("连接 Mojang 超时，请检查网络后重试", AccountErrorKind.Network);
        }
        catch (MicrosoftAuthenticationException transient) when (transient.IsTransient)
        {
            return AccountManagementResult.Fail(
                "认证服务暂时不可用或网络超时，请稍后重试（无需重新登录）", AccountErrorKind.Network);
        }
        catch (MicrosoftAuthenticationException)
        {
            return AccountManagementResult.Fail(
                "登录凭据已失效或无法刷新，请重新登录该 Microsoft 账户后再试", AccountErrorKind.Unauthorized);
        }
        catch (RotatedCredentialsException)
        {
            return AccountManagementResult.Fail(
                "登录凭据已刷新，但暂时无法获取 Minecraft 档案，请稍后重试或重新登录该 Microsoft 账户",
                AccountErrorKind.Unauthorized);
        }
        catch (HttpRequestException)
        {
            return AccountManagementResult.Fail("无法连接 Mojang 服务，请检查网络后重试", AccountErrorKind.Network);
        }
        catch (JsonException)
        {
            return AccountManagementResult.Fail("Mojang 返回了无法解析的数据，请稍后重试", AccountErrorKind.InvalidResponse);
        }
        catch (IOException)
        {
            return AccountManagementResult.Fail("网络连接中断，请稍后重试", AccountErrorKind.Network);
        }
        catch (Exception)
        {
            return AccountManagementResult.Fail("操作失败，请稍后重试", AccountErrorKind.Unknown);
        }
    }

    private static AccountManagementResult FailFromStatus(HttpStatusCode status, string body, string action)
    {
        int code = (int)status;
        if (status == HttpStatusCode.Unauthorized)
        {
            return AccountManagementResult.Fail(
                $"登录凭据已失效，请重新登录该 Microsoft 账户后再试（{action}）", AccountErrorKind.Unauthorized);
        }

        if (status == HttpStatusCode.Forbidden)
        {
            string info = ExtractError(body);
            string suffix = info.Length > 0 ? $"：{info}" : string.Empty;
            return AccountManagementResult.Fail(
                $"该 Microsoft 账户无权{action}（HTTP 403）{suffix}", AccountErrorKind.Unauthorized);
        }

        if (status == HttpStatusCode.TooManyRequests)
        {
            return AccountManagementResult.Fail(
                $"操作过于频繁，已被 Mojang 限流，请稍后再试（{action}）", AccountErrorKind.RateLimited);
        }

        if (code >= 500)
        {
            return AccountManagementResult.Fail(
                $"Mojang 服务暂时不可用（HTTP {code}），请稍后重试（{action}）", AccountErrorKind.Server);
        }

        string detail = ExtractError(body);
        string extra = detail.Length > 0 ? $"：{detail}" : string.Empty;
        return AccountManagementResult.Fail(
            $"{action}失败（HTTP {code}）{extra}", AccountErrorKind.Server);
    }

    private static string ExtractError(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return string.Empty;
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return string.Empty;
            foreach (string key in new[] { "errorMessage", "error_description", "message", "error", "path" })
            {
                string value = ReadString(document.RootElement, key);
                if (!string.IsNullOrWhiteSpace(value)) return Truncate(value.Trim(), 160);
            }
        }
        catch (JsonException)
        {
        }

        return string.Empty;
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max] + "…";

    private static string ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static string? NormalizeMojangUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)) return null;
        if (uri.Scheme == Uri.UriSchemeHttps) return uri.ToString();
        if (uri.Scheme == Uri.UriSchemeHttp &&
            string.Equals(uri.Host, "textures.minecraft.net", StringComparison.OrdinalIgnoreCase))
        {
            return "https://textures.minecraft.net" + uri.AbsolutePath;
        }

        return null;
    }

    private static bool LooksLikePng(byte[] bytes) =>
        bytes.Length >= 8 &&
        bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 &&
        bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A;

    private ManagedAccountKind ResolveKind(AccountRow account)
    {
        if (account.IsMicrosoft) return ManagedAccountKind.Microsoft;
        try
        {
            return _gateway.HasAuthlib(account.Name) ? ManagedAccountKind.Authlib : ManagedAccountKind.Offline;
        }
        catch (Exception)
        {
            return ManagedAccountKind.Offline;
        }
    }
}
