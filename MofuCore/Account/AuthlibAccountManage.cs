using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using MofuCore.Config;
using MofuCore.Download;
namespace MofuCore.Account;

public sealed class AuthlibCredential
{
    [JsonPropertyName("Username")] public string Username { get; set; } = string.Empty;
    [JsonPropertyName("ProfileName")] public string ProfileName { get; set; } = string.Empty;
    [JsonPropertyName("ProfileUuid")] public string ProfileUuid { get; set; } = string.Empty;
    [JsonPropertyName("AccessToken")] public string AccessToken { get; set; } = string.Empty;

    /// <summary>该角色令牌绑定的客户端令牌；与 AccessToken 一起用于后续 validate / refresh。</summary>
    [JsonPropertyName("ClientToken")] public string ClientToken { get; set; } = string.Empty;
    [JsonPropertyName("ApiRoot")] public string ApiRoot { get; set; } = string.Empty;
    [JsonPropertyName("ServerName")] public string ServerName { get; set; } = string.Empty;

    /// <summary>登录/预获取取得的原始 Yggdrasil 元数据，启动时提供给 authlib-injector 预取。</summary>
    [JsonPropertyName("YggdrasilMetadata")] public string YggdrasilMetadata { get; set; } = string.Empty;

    /// <summary>上次成功联网获取元数据的时间（UTC）；default 表示旧版仅有静态缓存，下次启动时刷新一次。</summary>
    [JsonPropertyName("MetadataFetchedAtUtc")] public DateTimeOffset MetadataFetchedAtUtc { get; set; }

    public AuthlibCredential Clone()
    {
        return (AuthlibCredential)MemberwiseClone();
    }
}

public sealed class AuthlibAuthenticationException : Exception
{
    public AuthlibAuthenticationException(string message, bool captchaRequired = false, Exception? inner = null)
        : base(message, inner)
    {
        CaptchaRequired = captchaRequired;
    }

    /// <summary>皮肤站开启了验证码（Blessing Skin 私有扩展），需引导用户到网页完成验证。</summary>
    public bool CaptchaRequired { get; }

    /// <summary>网络超时、429/5xx 等瞬时故障；原令牌在服务端未必被吊销，不应提示用户删号重登。</summary>
    public bool IsTransient { get; init; }
}

public sealed class AuthlibServerInfo
{
    public string ApiRoot { get; set; } = string.Empty;
    public string ServerName { get; set; } = string.Empty;
    public IReadOnlyList<string> SkinDomains { get; set; } = [];
    /// <summary>皮肤站原始元数据响应；原样保存供 authlib-injector 离线预取。</summary>
    public string Metadata { get; set; } = string.Empty;
}

public sealed class AuthlibProfileInfo
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
}

public sealed class AuthlibLoginResult
{
    public string AccessToken { get; set; } = string.Empty;
    /// <summary>皮肤站确认的客户端令牌，后续 validate / refresh 必须继续使用同一个值。</summary>
    public string ClientToken { get; set; } = string.Empty;
    /// <summary>本次登录由皮肤站选中的角色；多角色账户不能用列表第一项猜身份。</summary>
    public AuthlibProfileInfo? SelectedProfile { get; set; }
    /// <summary>可选角色列表；若皮肤站返回了选中角色，它排在第一位。</summary>
    public IReadOnlyList<AuthlibProfileInfo> Profiles { get; set; } = [];
    public string ServerName { get; set; } = string.Empty;
}

public partial class AuthlibAccountManage
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly HttpClient _http;
    private readonly string? _storageDirectory;

    // 认证 POST 的密码、accessToken 都在请求体里：关闭自动重定向，绝不跟随 307/308 把凭据体带到别的源。
    // 共享默认 HttpClient 也避免每次 new MinecraftTokenHandle 泄漏未释放的连接池。
    private static readonly HttpClient DefaultNoRedirectHttp = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    {
        Timeout = NetworkDefaults.HttpRequestTimeout,
    };

    public AuthlibAccountManage(HttpClient? httpClient = null, string? storageDirectory = null)
    {
        _http = httpClient ?? DefaultNoRedirectHttp;
        _storageDirectory = storageDirectory;
    }

    public async Task<AuthlibServerInfo> ResolveServerAsync(string serverUrl, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(serverUrl))
        {
            throw new AuthlibAuthenticationException("请输入皮肤站地址。");
        }

        string input = serverUrl.Trim();
        if (input.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            // 明文通道会把含密码的登录请求直接暴露在链路上，统一强制升级为 HTTPS
            input = "https://" + input["http://".Length..];
        }
        else if (!input.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            input = "https://" + input;
        }

        input = input.TrimEnd('/');
        string apiRoot = await DiscoverApiRootAsync(input, cancellationToken).ConfigureAwait(false);
        return await RequestMetadataAsync(apiRoot, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> DiscoverApiRootAsync(string input, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await _http.GetAsync(input, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            throw new AuthlibAuthenticationException(
                $"无法连接皮肤站：{HostOf(input)}（请检查地址与网络）", false, e) { IsTransient = true };
        }
        catch (TaskCanceledException e) when (!cancellationToken.IsCancellationRequested)
        {
            // HttpClient.Timeout 抛的是 TaskCanceledException（不是 HttpRequestException），
            // 不包装会以原始异常冒出，界面只能看到「任务已取消」而不知道是连接皮肤站超时。
            throw new AuthlibAuthenticationException(
                $"连接皮肤站超时：{HostOf(input)}（请检查地址与网络）", false, e) { IsTransient = true };
        }

        using (response)
        {
            _ = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new AuthlibAuthenticationException(
                    $"皮肤站 {HostOf(input)} 响应异常（HTTP {(int)response.StatusCode}）。",
                    false) { IsTransient = (int)response.StatusCode is 408 or 429 or >= 500 };
            }

            // 规范：任意页面可通过该头声明真正的 Yggdrasil API 根（相对或绝对地址）
            if (response.Headers.TryGetValues("X-Authlib-Injector-API-Location", out IEnumerable<string>? values))
            {
                string? location = values.FirstOrDefault()?.Trim();
                if (!string.IsNullOrEmpty(location))
                {
                    string resolved = ResolveLocation(input, response.RequestMessage?.RequestUri, location);
                    return resolved.TrimEnd('/');
                }
            }
        }

        return TrimToPath(input);
    }

    private static string ResolveLocation(string baseUrl, Uri? finalUri, string location)
    {
        Uri originalUri = new(baseUrl);
        Uri responseUri = finalUri ?? originalUri;
        // 跨注册域跳转（如门户被 302 到无关域）不能把跳转目标当成信任基准：回到用户最初输入的域判断。
        bool sameRegistrableDomain = string.Equals(
            RegistrableDomain(responseUri.Host), RegistrableDomain(originalUri.Host), StringComparison.OrdinalIgnoreCase);
        Uri baseUri = sameRegistrableDomain ? responseUri : originalUri;

        // 协议相对地址（//api.example.com/v1）按当前 HTTPS 协议解析为绝对地址，再走同一套主机校验。
        // 不能把它当成本站的根相对路径，否则会拼成 https://原站//api.example.com/v1。
        if (location.StartsWith("//", StringComparison.Ordinal))
        {
            location = "https:" + location;
        }

        if (location.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            location.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            // authlib-injector 规范允许门户把 API 根指向同站的其他子域（如 api.example.com），
            // 因此放行「HTTPS + 同一注册域」的跨源地址；明文、无关域名、本机/私网/带用户信息
            // 一律回退到原 host，避免把含 password 的认证 POST 导向不可信目标。
            if (Uri.TryCreate(location, UriKind.Absolute, out Uri? absolute))
            {
                if (string.Equals(absolute.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
                    string.IsNullOrEmpty(absolute.UserInfo) &&
                    !IsLocalOrPrivateHost(absolute.Host) &&
                    string.Equals(RegistrableDomain(absolute.Host), RegistrableDomain(originalUri.Host),
                        StringComparison.OrdinalIgnoreCase))
                {
                    return CleanApiRoot(absolute);
                }

                // 回退到原 host：忽略不可信的主机/协议/用户信息，仅保留其路径重建到请求来源
                UriBuilder fallback = new(absolute)
                {
                    Scheme = Uri.UriSchemeHttps,
                    Host = baseUri.Host,
                    Port = baseUri.IsDefaultPort ? -1 : baseUri.Port,
                    UserName = string.Empty,
                    Password = string.Empty,
                };
                return CleanApiRoot(fallback.Uri);
            }

            return CleanApiRoot(new Uri(HttpsAuthority(originalUri)));
        }

        // 相对地址同样固定到请求来源的 HTTPS authority，杜绝被降级到明文
        if (location.StartsWith('/'))
        {
            return CleanApiRoot(new Uri(HttpsAuthority(baseUri) + location));
        }

        string current = baseUri.GetLeftPart(UriPartial.Path);
        if (current.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            current = "https://" + current["http://".Length..];
        }

        int index = current.LastIndexOf('/');
        if (index > current.IndexOf("://", StringComparison.Ordinal) + 2)
        {
            current = current[..index];
        }

        return CleanApiRoot(new Uri(current + "/" + location));
    }

    /// <summary>ApiRoot 只保留规范化后的绝对路径，剥离 query / fragment / userinfo，避免端点拼进 query 里。</summary>
    private static string CleanApiRoot(Uri uri)
    {
        string cleanAuthority = uri.GetLeftPart(UriPartial.Authority);
        if (cleanAuthority.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            cleanAuthority = "https://" + cleanAuthority["http://".Length..];
        }

        string path = uri.AbsolutePath.TrimEnd('/');
        return cleanAuthority + path;
    }

    private static string JoinEndpoint(string apiRoot, string endpoint)
        => CleanApiRoot(new Uri(apiRoot.TrimEnd('/') + "/")) + "/" + endpoint.TrimStart('/');

    private static string HttpsAuthority(Uri baseUri)
    {
        string authority = baseUri.GetLeftPart(UriPartial.Authority);
        return authority.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            ? "https://" + authority["http://".Length..]
            : authority;
    }

    // 常见两级公共后缀（co.uk / com.cn 等）。只取最后两段会把 co.uk 当成可注册域，
    // 使 skin.example.co.uk 与 evil.co.uk 被误判为「同一注册域」，把带密码的认证 POST 导向无关站点。
    private static readonly HashSet<string> MultiLabelPublicSuffixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "co.uk", "org.uk", "ac.uk", "gov.uk", "me.uk", "net.uk", "ltd.uk", "plc.uk", "sch.uk",
        "com.cn", "net.cn", "org.cn", "gov.cn", "edu.cn", "ac.cn",
        "com.hk", "net.hk", "org.hk", "edu.hk", "gov.hk",
        "com.tw", "net.tw", "org.tw", "edu.tw", "gov.tw", "idv.tw",
        "com.au", "net.au", "org.au", "edu.au", "gov.au", "asn.au",
        "co.jp", "ne.jp", "or.jp", "ac.jp", "go.jp", "ed.jp", "gr.jp", "lg.jp",
        "co.kr", "ne.kr", "or.kr", "re.kr", "go.kr", "ac.kr",
        "com.br", "net.br", "org.br", "gov.br", "edu.br",
        "co.nz", "net.nz", "org.nz", "govt.nz", "ac.nz",
        "co.za", "org.za", "net.za", "gov.za", "ac.za",
        "com.mx", "org.mx", "gob.mx", "edu.mx",
        "com.sg", "net.sg", "org.sg", "gov.sg", "edu.sg",
        "com.my", "net.my", "org.my", "gov.my", "edu.my",
        "co.id", "or.id", "ac.id", "go.id", "web.id",
        "co.in", "net.in", "org.in", "gov.in", "ac.in", "res.in",
        "co.th", "or.th", "ac.th", "go.th", "in.th",
        "com.vn", "net.vn", "org.vn", "gov.vn", "edu.vn",
        "com.ph", "net.ph", "org.ph", "gov.ph", "edu.ph",
        "com.pk", "net.pk", "org.pk", "gov.pk", "edu.pk",
        "com.tr", "net.tr", "org.tr", "gov.tr", "edu.tr",
        "com.ar", "net.ar", "org.ar", "gov.ar", "edu.ar",
        "com.co", "net.co", "org.co", "gov.co", "edu.co",
        "com.pe", "net.pe", "org.pe", "gob.pe", "edu.pe",
        "com.ua", "net.ua", "org.ua", "gov.ua", "edu.ua", "kiev.ua",
        "co.il", "org.il", "net.il", "ac.il", "gov.il", "muni.il",
        "com.eg", "net.eg", "org.eg", "gov.eg", "edu.eg",
        "com.sa", "net.sa", "org.sa", "gov.sa", "edu.sa",
        "com.ng", "net.ng", "org.ng", "gov.ng", "edu.ng",
        "co.ke", "or.ke", "ne.ke", "go.ke", "ac.ke",
        "com.ru", "net.ru", "org.ru", "pp.ru",
        "com.pl", "net.pl", "org.pl", "edu.pl", "gov.pl",
        "com.es", "nom.es", "org.es", "gob.es", "edu.es",
        "com.gr", "net.gr", "org.gr", "gov.gr", "edu.gr",
        "com.pt", "org.pt", "gov.pt", "edu.pt",
        "com.ro", "org.ro", "tm.ro", "nt.ro",
        "com.nl", "co.at", "or.at", "gv.at", "ac.at",
        "com.de", "com.fr", "asso.fr", "nom.fr", "gouv.fr",
        "co.it", "gov.it", "edu.it",
        "com.se", "com.no", "com.dk", "com.fi", "com.be", "com.ch", "com.cz", "com.hu",
        "co.ae", "net.ae", "org.ae", "gov.ae", "ac.ae",
        "com.qa", "com.kw", "com.bh", "com.om", "com.jo", "com.lb",
        "com.bd", "com.np", "com.lk", "com.mm", "com.kh", "com.la", "com.mo",
        "co.zw", "co.zm", "co.bw", "co.ug", "co.tz", "co.ma", "co.dz", "co.ao",
        // 常见私有公共后缀（PSL private section）：每个子域由不同用户/组织独立注册，
        // 不属于同一注册域，不能因为共享后缀就允许跨源重定向认证请求。
        "github.io", "gitlab.io", "pages.dev", "workers.dev", "vercel.app", "netlify.app",
        "herokuapp.com", "appspot.com", "blogspot.com", "wordpress.com", "azurewebsites.net",
        "cloudfront.net", "firebaseapp.com", "web.app", "fly.dev", "onrender.com", "surge.sh",
        "readthedocs.io", "now.sh", "glitch.me", "repl.co",
    };

    private static string RegistrableDomain(string host)
    {
        string normalized = host.Trim('[', ']').TrimEnd('.').ToLowerInvariant();
        if (System.Net.IPAddress.TryParse(normalized, out _))
        {
            return normalized;
        }

        string[] parts = normalized.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return normalized;
        }

        int suffixLength = parts.Length >= 2 && MultiLabelPublicSuffixes.Contains(parts[^2] + "." + parts[^1])
            ? 2
            : 1;
        // 主机本身就是一个公共后缀（如直接请求 co.uk）：不可作为跨源信任基准。
        if (parts.Length <= suffixLength)
        {
            return normalized;
        }

        return string.Join('.', parts[^Math.Min(parts.Length, suffixLength + 1)..]);
    }

    /// <summary>拒绝本机 / 私网 / 链路本地 / 云元数据地址，避免响应头把认证请求引向内网。</summary>
    private static bool IsLocalOrPrivateHost(string host)
    {
        string normalized = host.Trim('[', ']').ToLowerInvariant();
        if (normalized is "localhost" || normalized.EndsWith(".localhost", StringComparison.Ordinal) ||
            normalized is "metadata.google.internal" or "169.254.169.254")
        {
            return true;
        }

        if (!System.Net.IPAddress.TryParse(normalized, out System.Net.IPAddress? address))
        {
            return false;
        }

        if (System.Net.IPAddress.IsLoopback(address))
        {
            return true;
        }

        byte[] bytes = address.GetAddressBytes();
        if (bytes.Length == 4)
        {
            return bytes[0] is 0 or 10 or 127 ||
                   (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) ||
                   (bytes[0] == 192 && bytes[1] == 168) ||
                   (bytes[0] == 169 && bytes[1] == 254);
        }

        // IPv6：回环 / 链路本地 / 站点本地 / 唯一本地（fc00::/7、fe80::/10、fec0::/10）
        return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal ||
               (bytes.Length == 16 && (bytes[0] & 0xfe) == 0xfc);
    }

    private static string TrimToPath(string rawUrl)
    {
        return Uri.TryCreate(rawUrl, UriKind.Absolute, out Uri? uri) ? CleanApiRoot(uri) : rawUrl.TrimEnd('/');
    }

    private static string HostOf(string rawUrl)
    {
        string rest = rawUrl;
        foreach (string prefix in new[] { "https://", "http://" })
        {
            if (rest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                rest = rest[prefix.Length..];
                break;
            }
        }

        int index = rest.IndexOfAny(['/', '?', '#']);
        return index >= 0 ? rest[..index] : rest;
    }

    private async Task<AuthlibServerInfo> RequestMetadataAsync(string apiRoot, CancellationToken cancellationToken)
    {
        HttpStatusCode statusCode;
        string body;
        try
        {
            (statusCode, body) = await GetAsync(apiRoot, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            throw new AuthlibAuthenticationException(
                $"读取皮肤站元数据失败：无法连接 {HostOf(apiRoot)}", false, e) { IsTransient = true };
        }
        catch (TaskCanceledException e) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AuthlibAuthenticationException(
                $"读取皮肤站元数据超时：{HostOf(apiRoot)}", false, e) { IsTransient = true };
        }

        if ((int)statusCode is < 200 or >= 300)
        {
            throw new AuthlibAuthenticationException(
                $"读取皮肤站元数据失败（HTTP {(int)statusCode}）。", false)
            {
                IsTransient = (int)statusCode is 408 or 429 or >= 500,
            };
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new JsonException("Metadata root is not an object");

            string serverName = root.TryGetProperty("meta", out JsonElement meta) &&
                                meta.ValueKind == JsonValueKind.Object &&
                                meta.TryGetProperty("serverName", out JsonElement name) &&
                                name.ValueKind == JsonValueKind.String
                ? name.GetString() ?? string.Empty
                : string.Empty;
            List<string> skinDomains = [];
            if (root.TryGetProperty("skinDomains", out JsonElement domains) && domains.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement domain in domains.EnumerateArray())
                {
                    if (domain.ValueKind == JsonValueKind.String && domain.GetString() is { Length: > 0 } value)
                    {
                        skinDomains.Add(value);
                    }
                }
            }

            return new AuthlibServerInfo { ApiRoot = apiRoot, ServerName = serverName, SkinDomains = skinDomains, Metadata = body };
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            throw new AuthlibAuthenticationException(
                "该地址不是有效的 authlib-injector 皮肤站（元数据解析失败）。", false, e);
        }
    }

    /// <summary>直接按已知 ApiRoot 拉取最新元数据（供启动前配置预获取刷新，不做门户头发现）。</summary>
    public async Task<AuthlibServerInfo> FetchServerMetadataAsync(string apiRoot, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(apiRoot)) throw new ArgumentException("apiRoot 不能为空。", nameof(apiRoot));
        return await RequestMetadataAsync(TrimToPath(apiRoot.Trim()), cancellationToken).ConfigureAwait(false);
    }

    public async Task<AuthlibLoginResult> AuthenticateAsync(
        string apiRoot,
        string username,
        string password,
        string clientToken,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(apiRoot) || string.IsNullOrWhiteSpace(username) ||
            string.IsNullOrWhiteSpace(password))
        {
            throw new AuthlibAuthenticationException("皮肤站地址、用户名与密码均不能为空。");
        }

        if (string.IsNullOrWhiteSpace(clientToken))
        {
            clientToken = Guid.NewGuid().ToString("D");
        }

        object payload = new
        {
            // Yggdrasil 规范要求 agent.name 为游戏标识 "Minecraft"（区分启动器用 User-Agent，不是 agent.name）
            agent = new { name = "Minecraft", version = 1 },
            username = username.Trim(),
            password,
            clientToken,
            requestUser = true,
        };
        string endpoint = JoinEndpoint(apiRoot, "authserver/authenticate");
        (HttpStatusCode statusCode, string body) = await PostJsonVerifiedAsync(endpoint, payload, "登录", cancellationToken)
            .ConfigureAwait(false);
        if ((int)statusCode is < 200 or >= 300)
        {
            throw CreateLoginFailure((int)statusCode, body, password);
        }

        AuthlibAuthenticatePayload? parsed = TryDeserialize<AuthlibAuthenticatePayload>(body);
        if (parsed is null || string.IsNullOrWhiteSpace(parsed.AccessToken))
        {
            throw new AuthlibAuthenticationException("皮肤站未返回有效的访问令牌。");
        }

        // Yggdrasil 要求服务器原样回显 clientToken；否则令牌可能绑定到了别的客户端会话。
        if (!string.Equals(parsed.ClientToken, clientToken, StringComparison.Ordinal))
        {
            throw new AuthlibAuthenticationException("皮肤站返回的客户端令牌与本次登录不一致，请重试。");
        }

        AuthlibProfileInfo? selected = null;
        if (parsed.SelectedProfile is not null)
        {
            if (string.IsNullOrWhiteSpace(parsed.SelectedProfile.Id) || string.IsNullOrWhiteSpace(parsed.SelectedProfile.Name))
            {
                throw new AuthlibAuthenticationException("皮肤站返回的选中角色信息不完整，请重新登录。");
            }

            selected = new AuthlibProfileInfo { Id = parsed.SelectedProfile.Id.Trim(), Name = parsed.SelectedProfile.Name.Trim() };
        }

        List<AuthlibProfileInfo> profiles = [];
        if (selected is not null)
        {
            profiles.Add(selected);
        }

        foreach (AuthlibProfileEntry profile in parsed.AvailableProfiles ?? [])
        {
            if (string.IsNullOrWhiteSpace(profile.Id) || string.IsNullOrWhiteSpace(profile.Name))
            {
                continue;
            }

            string id = profile.Id.Trim();
            if (profiles.Any(existing => ProfileIdsEqual(existing.Id, id)))
            {
                continue;
            }

            profiles.Add(new AuthlibProfileInfo { Id = id, Name = profile.Name.Trim() });
        }

        return new AuthlibLoginResult
        {
            AccessToken = parsed.AccessToken,
            ClientToken = parsed.ClientToken,
            SelectedProfile = selected,
            Profiles = profiles,
        };
    }

    private static AuthlibAuthenticationException CreateLoginFailure(int statusCode, string body, string? secretToRedact = null)
    {
        string errorCode = string.Empty;
        string errorMessage = string.Empty;
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (document.RootElement.TryGetProperty("error", out JsonElement error) &&
                    error.ValueKind == JsonValueKind.String)
                {
                    errorCode = error.GetString() ?? string.Empty;
                }

                if (document.RootElement.TryGetProperty("errorMessage", out JsonElement message) &&
                    message.ValueKind == JsonValueKind.String)
                {
                    errorMessage = message.GetString() ?? string.Empty;
                }
            }
        }
        catch (JsonException)
        {
        }

        errorMessage = SanitizeErrorText(errorMessage, secretToRedact);
        if (statusCode is 408 or 429 or >= 500)
        {
            string detail = errorMessage.Length > 0 ? "：" + errorMessage : string.Empty;
            return new AuthlibAuthenticationException($"皮肤站服务暂时不可用（HTTP {statusCode}），请稍后重试{detail}", false)
            {
                IsTransient = true,
            };
        }

        // 皮肤站开了验证码（Blessing Skin 私有行为）：引导用户到网页完成验证
        if (errorMessage.Contains("验证码", StringComparison.Ordinal) ||
            errorMessage.Contains("captcha", StringComparison.OrdinalIgnoreCase))
        {
            return new AuthlibAuthenticationException(
                "该皮肤站开启了验证码，请在浏览器中打开皮肤站完成一次登录验证，然后回来重试。", true);
        }

        if (errorCode.Contains("ForbiddenOperationException", StringComparison.Ordinal) &&
            (errorMessage.Contains("credentials", StringComparison.OrdinalIgnoreCase) ||
             errorMessage.Contains("password", StringComparison.OrdinalIgnoreCase) ||
             errorMessage.Contains("用户", StringComparison.Ordinal)))
        {
            return new AuthlibAuthenticationException("用户名或密码错误。");
        }

        return string.IsNullOrWhiteSpace(errorMessage)
            ? new AuthlibAuthenticationException($"登录失败（HTTP {statusCode}）。")
            : new AuthlibAuthenticationException($"登录失败（HTTP {statusCode}）：{errorMessage}");
    }

    private static string SanitizeErrorText(string? text, string? secretToRedact = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        string safe = MofuCore.Log.LogWrite.SanitizeLogText(text).Trim();
        if (!string.IsNullOrEmpty(secretToRedact) && secretToRedact.Length >= 2)
        {
            safe = safe.Replace(secretToRedact, "***", StringComparison.Ordinal);
        }

        return safe.Length <= 200 ? safe : safe[..200] + "…";
    }

    private static AuthlibAuthenticationException CreateRefreshFailure(HttpStatusCode statusCode, string body)
    {
        string detail = string.Empty;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("errorMessage", out JsonElement msg) &&
                msg.ValueKind == JsonValueKind.String)
            {
                detail = SanitizeErrorText(msg.GetString());
            }
        }
        catch (JsonException)
        {
        }

        string suffix = detail.Length > 0 ? $"：{detail}" : string.Empty;
        if ((int)statusCode is 408 or 429 or >= 500)
        {
            return new AuthlibAuthenticationException(
                $"皮肤站刷新服务暂时不可用（HTTP {(int)statusCode}），请稍后重试{suffix}", false)
            {
                IsTransient = true,
            };
        }

        return new AuthlibAuthenticationException(
            $"皮肤站登录状态已失效，请重新登录该账号（HTTP {(int)statusCode}）{suffix}");
    }

    /// <summary>兼容旧调用：只取 validate / refresh 后的 AccessToken。需要写回 ClientToken 或角色改名时使用 <see cref="ValidateOrRefreshCredentialAsync"/>。</summary>
    public async Task<string> ValidateOrRefreshAsync(
        AuthlibCredential credential,
        string clientToken,
        CancellationToken cancellationToken = default)
    {
        AuthlibCredential refreshed = await ValidateOrRefreshCredentialAsync(credential, clientToken, cancellationToken)
            .ConfigureAwait(false);
        return refreshed.AccessToken;
    }

    /// <summary>
    /// validate 通过则返回补齐 ClientToken 的凭据副本；失效则用同一 clientToken 与已绑定角色 refresh。
    /// refresh 必须确认令牌仍绑定到原角色，不能把响应里的其他角色令牌写进当前账号。
    /// 调用方应把返回值写回原凭据，且仅在账号仍存在时更新。
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<
        string, Lazy<Task<AuthlibCredential>>> ActiveAuthlibValidations = new(StringComparer.Ordinal);

    /// <summary>
    /// 单飞校验/刷新：启动前、后台保活与皮肤上传同时触发同一角色时共享同一轮 validate/refresh，
    /// 避免服务端原子吊销旧 token 导致后到请求假失败或互相覆盖。完成即移除，不缓存跨请求结果。
    /// </summary>
    public Task<AuthlibCredential> ValidateOrRefreshCredentialAsync(
        AuthlibCredential credential,
        string clientToken,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(credential);
        if (string.IsNullOrWhiteSpace(credential.ApiRoot) || string.IsNullOrWhiteSpace(credential.AccessToken))
            throw new AuthlibAuthenticationException("皮肤站凭据缺少 ApiRoot 或 AccessToken。");

        string identity = string.IsNullOrWhiteSpace(credential.ProfileUuid) ? credential.Username : credential.ProfileUuid;
        string key = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(_http) + "|" +
                     credential.ApiRoot.Trim().TrimEnd('/').ToLowerInvariant() + "|" +
                     identity.ToLowerInvariant();

        var created = new Lazy<Task<AuthlibCredential>>(
            () => ValidateOrRefreshCoreAsync(credential, clientToken, cancellationToken),
            LazyThreadSafetyMode.ExecutionAndPublication);
        Lazy<Task<AuthlibCredential>> selected = ActiveAuthlibValidations.GetOrAdd(key, created);
        if (ReferenceEquals(selected, created))
        {
            Task<AuthlibCredential> shared = created.Value;
            _ = shared.ContinueWith(
                completed =>
                {
                    _ = completed.Exception;
                    ((System.Collections.Generic.ICollection<KeyValuePair<string, Lazy<Task<AuthlibCredential>>>>)
                        ActiveAuthlibValidations).Remove(
                        new KeyValuePair<string, Lazy<Task<AuthlibCredential>>>(key, selected));
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return shared;
        }

        return JoinSharedAuthlibAsync(selected.Value, credential, clientToken, cancellationToken);
    }

    private async Task<AuthlibCredential> JoinSharedAuthlibAsync(
        Task<AuthlibCredential> shared, AuthlibCredential credential, string clientToken, CancellationToken cancellationToken)
    {
        try
        {
            return await shared.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return await ValidateOrRefreshCredentialAsync(credential, clientToken, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<AuthlibCredential> ValidateOrRefreshCoreAsync(
        AuthlibCredential credential,
        string clientToken,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(credential.ApiRoot) || string.IsNullOrWhiteSpace(credential.AccessToken))
        {
            throw new AuthlibAuthenticationException("皮肤站凭据缺少 ApiRoot 或 AccessToken。");
        }

        // 已保存的 clientToken 优先；旧版本凭据未保存时才沿用调用方（启动器持久化的）令牌。
        string effectiveClientToken = !string.IsNullOrWhiteSpace(credential.ClientToken)
            ? credential.ClientToken.Trim()
            : clientToken?.Trim() ?? string.Empty;
        if (effectiveClientToken.Length == 0)
        {
            effectiveClientToken = Guid.NewGuid().ToString("D");
        }

        AuthlibCredential current = credential.Clone();
        current.ClientToken = effectiveClientToken;
        string root = TrimToPath(credential.ApiRoot.Trim());
        (HttpStatusCode statusCode, _) = await PostJsonVerifiedAsync(
            JoinEndpoint(root, "authserver/validate"),
            new { accessToken = current.AccessToken, clientToken = effectiveClientToken },
            "校验皮肤站登录状态",
            cancellationToken).ConfigureAwait(false);
        if ((int)statusCode is >= 200 and < 300)
        {
            return current;
        }

        // 限流 / 服务端故障不是凭据失效：直接报瞬时错误，不拿旧 token 盲刷（避免服务端抖动时把会话刷废）。
        if ((int)statusCode is 408 or 429 or >= 500)
        {
            throw new AuthlibAuthenticationException(
                $"校验皮肤站登录状态暂时失败（HTTP {(int)statusCode}），请稍后重试（未触发令牌轮换）。", false)
            {
                IsTransient = true,
            };
        }

        bool bindProfile = !string.IsNullOrWhiteSpace(current.ProfileUuid) && !string.IsNullOrWhiteSpace(current.ProfileName);
        // Yggdrasil 规范：请求包含 selectedProfile 会被视为「选择角色」，要求原令牌尚未绑定角色。
        // 已绑定角色的普通 refresh 必须省略 selectedProfile，由服务端沿用原绑定角色（换绑会被严格服务端拒绝）。
        Dictionary<string, object?> payload = new()
        {
            ["accessToken"] = current.AccessToken,
            ["clientToken"] = effectiveClientToken,
            ["requestUser"] = true,
        };

        (HttpStatusCode refreshStatusCode, string body) = await PostJsonVerifiedAsync(
            JoinEndpoint(root, "authserver/refresh"),
            payload,
            "刷新皮肤站登录状态",
            cancellationToken).ConfigureAwait(false);
        if ((int)refreshStatusCode is < 200 or >= 300)
        {
            throw CreateRefreshFailure(refreshStatusCode, body);
        }

        AuthlibRefreshPayload? parsed = TryDeserialize<AuthlibRefreshPayload>(body);
        if (parsed is null || string.IsNullOrWhiteSpace(parsed.AccessToken))
        {
            throw new AuthlibAuthenticationException(
                "皮肤站刷新响应格式异常，请稍后重试。", false) { IsTransient = true };
        }

        if (!string.Equals(parsed.ClientToken, effectiveClientToken, StringComparison.Ordinal))
        {
            // 服务端已原子签发新令牌并吊销旧令牌：抢救性把新令牌写回库中仍存在的账号再报错。
            PersistRotatedAccessTokenSafely(root, current.ProfileUuid, current.AccessToken, parsed.AccessToken, effectiveClientToken);
            throw new AuthlibAuthenticationException("皮肤站刷新返回的客户端令牌不一致，请重新登录该账号。");
        }

        AuthlibProfileEntry? returned = parsed.SelectedProfile;
        if (bindProfile && returned is null)
        {
            throw new AuthlibAuthenticationException("皮肤站刷新未确认当前选中角色，请重新登录该账号。");
        }

        if (returned is not null)
        {
            if (string.IsNullOrWhiteSpace(returned.Id) || string.IsNullOrWhiteSpace(returned.Name))
            {
                PersistRotatedAccessTokenSafely(root, current.ProfileUuid, current.AccessToken, parsed.AccessToken, effectiveClientToken);
                throw new AuthlibAuthenticationException("皮肤站刷新返回的角色信息不完整，请重新登录该账号。");
            }

            if (bindProfile && !ProfileIdsEqual(returned.Id, current.ProfileUuid))
            {
                PersistRotatedAccessTokenSafely(root, current.ProfileUuid, current.AccessToken, parsed.AccessToken, effectiveClientToken);
                throw new AuthlibAuthenticationException("皮肤站刷新返回的角色与当前账号不一致，请重新登录该账号。");
            }

            // 保留本地 UUID 的原始写法作为存储键；同名大小写/连字符差异不算换角色。
            if (string.IsNullOrWhiteSpace(current.ProfileUuid))
            {
                current.ProfileUuid = returned.Id.Trim();
            }

            current.ProfileName = returned.Name.Trim();
        }

        current.AccessToken = parsed.AccessToken;
        return current;
    }

    private void PersistRotatedAccessTokenSafely(string apiRoot, string profileUuid, string oldAccessToken, string newAccessToken, string clientToken)
    {
        try
        {
            var store = new AccountStore(new MinecraftTokenCrypto(_storageDirectory));
            foreach (AuthlibCredential existing in store.LoadAuthlibCredentials())
            {
                if (ProfileIdsEqual(existing.ProfileUuid, profileUuid) &&
                    string.Equals(existing.AccessToken, oldAccessToken, StringComparison.Ordinal))
                {
                    store.UpdateAuthlibCredential(existing.ProfileUuid, existing.ApiRoot, new AuthlibCredential
                    {
                        AccessToken = newAccessToken,
                        ClientToken = clientToken,
                    });
                    return;
                }
            }
        }
        catch
        {
            // 抢救落盘失败时仍向调用方报告原始校验异常
        }
    }

    /// <summary>
    /// 显式选择角色（用于登录后服务端返回 selectedProfile=null 的未绑定令牌）：
    /// 调用 /authserver/refresh 并携带 selectedProfile，换取真正绑定到所选角色的新 accessToken。
    /// </summary>
    public async Task<AuthlibCredential> SelectProfileAsync(
        string apiRoot,
        string accessToken,
        string clientToken,
        AuthlibProfileInfo profile,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(apiRoot) || string.IsNullOrWhiteSpace(accessToken))
            throw new AuthlibAuthenticationException("皮肤站地址或访问令牌为空，无法选择角色。");
        if (profile is null || string.IsNullOrWhiteSpace(profile.Id) || string.IsNullOrWhiteSpace(profile.Name))
            throw new AuthlibAuthenticationException("所选角色信息不完整。");

        string root = TrimToPath(apiRoot.Trim());
        string effectiveClientToken = string.IsNullOrWhiteSpace(clientToken)
            ? Guid.NewGuid().ToString("D")
            : clientToken.Trim();
        object payload = new
        {
            accessToken,
            clientToken = effectiveClientToken,
            requestUser = true,
            selectedProfile = new { id = NormalizeProfileId(profile.Id), name = profile.Name.Trim() },
        };

        (HttpStatusCode statusCode, string body) = await PostJsonVerifiedAsync(
            JoinEndpoint(root, "authserver/refresh"), payload, "绑定皮肤站角色", cancellationToken).ConfigureAwait(false);
        if ((int)statusCode is < 200 or >= 300)
        {
            throw CreateRefreshFailure(statusCode, body);
        }

        AuthlibRefreshPayload? parsed = TryDeserialize<AuthlibRefreshPayload>(body);
        if (parsed is null || string.IsNullOrWhiteSpace(parsed.AccessToken))
            throw new AuthlibAuthenticationException("皮肤站角色绑定未返回新的访问令牌。", false) { IsTransient = true };
        if (!string.Equals(parsed.ClientToken, effectiveClientToken, StringComparison.Ordinal))
            throw new AuthlibAuthenticationException("皮肤站角色绑定返回的客户端令牌不一致，请重试。");
        if (parsed.SelectedProfile is null || string.IsNullOrWhiteSpace(parsed.SelectedProfile.Id) ||
            string.IsNullOrWhiteSpace(parsed.SelectedProfile.Name))
            throw new AuthlibAuthenticationException("皮肤站角色绑定未确认所选角色。");
        if (!ProfileIdsEqual(parsed.SelectedProfile.Id, profile.Id))
            throw new AuthlibAuthenticationException("皮肤站角色绑定返回的角色与所选角色不一致。");

        return new AuthlibCredential
        {
            AccessToken = parsed.AccessToken,
            ClientToken = effectiveClientToken,
            ProfileUuid = parsed.SelectedProfile.Id.Trim(),
            ProfileName = parsed.SelectedProfile.Name.Trim(),
            ApiRoot = root,
        };
    }

    private static string NormalizeProfileId(string? id) =>
        (id ?? string.Empty).Trim().Replace("-", string.Empty).ToLowerInvariant();

    private static bool ProfileIdsEqual(string? left, string? right)
    {
        string normalized = NormalizeProfileId(left);
        return normalized.Length > 0 && string.Equals(normalized, NormalizeProfileId(right), StringComparison.Ordinal);
    }

    /// <summary>
    /// 发送认证 POST 并把传输层异常包装成可读的 <see cref="AuthlibAuthenticationException"/>：
    /// HttpClient 超时抛的是 TaskCanceledException（不是 HttpRequestException），
    /// 不包装会以原始异常冒到界面（只显示「任务已取消」）。调用方主动取消仍然原样抛出。
    /// </summary>
    private async Task<(HttpStatusCode StatusCode, string Body)> PostJsonVerifiedAsync(
        string url,
        object payload,
        string purpose,
        CancellationToken cancellationToken)
    {
        try
        {
            return await PostJsonAsync(url, payload, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            throw new AuthlibAuthenticationException(
                $"{purpose}失败：无法连接皮肤站 {HostOf(url)}（请检查地址与网络）", false, e) { IsTransient = true };
        }
        catch (TaskCanceledException e) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AuthlibAuthenticationException(
                $"{purpose}超时：皮肤站 {HostOf(url)} 没有响应（请检查网络后重试）", false, e) { IsTransient = true };
        }
    }

    private async Task<(HttpStatusCode StatusCode, string Body)> GetAsync(string url, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await _http.GetAsync(url, cancellationToken).ConfigureAwait(false);
        string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return (response.StatusCode, body);
    }

    private async Task<(HttpStatusCode StatusCode, string Body)> PostJsonAsync(
        string url,
        object payload,
        CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = new(HttpMethod.Post, url)
        {
            // 皮肤站载荷本身就是 camelCase 属性名，直接按原样序列化
            Content = new StringContent(
                JsonSerializer.Serialize(payload),
                Encoding.UTF8,
                "application/json"),
        };
        using HttpResponseMessage response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        // 防御性检查：即使注入的 HttpClient handler 开启了自动重定向，只要最终请求 URI 发生变化或收到 3xx，
        // 也绝不把响应当作正常认证结果（重定向可能把密码 / token POST 体带到别的域）。
        Uri requestedUri = new(url);
        if (response.RequestMessage?.RequestUri is { } finalUri &&
            (!string.Equals(finalUri.Scheme, requestedUri.Scheme, StringComparison.OrdinalIgnoreCase) ||
             !string.Equals(finalUri.Authority, requestedUri.Authority, StringComparison.OrdinalIgnoreCase)))
        {
            throw new AuthlibAuthenticationException("皮肤站认证请求被重定向到其它主机，已拒绝转发凭据。");
        }
        if ((int)response.StatusCode is >= 300 and < 400)
        {
            throw new AuthlibAuthenticationException(
                $"皮肤站认证接口返回了重定向（HTTP {(int)response.StatusCode}），已拒绝自动跟随携带凭据的请求。");
        }

        string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return (response.StatusCode, body);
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

    private sealed class AuthlibAuthenticatePayload
    {
        [JsonPropertyName("accessToken")] public string AccessToken { get; set; } = string.Empty;
        [JsonPropertyName("clientToken")] public string ClientToken { get; set; } = string.Empty;
        [JsonPropertyName("selectedProfile")] public AuthlibProfileEntry? SelectedProfile { get; set; }
        [JsonPropertyName("availableProfiles")] public List<AuthlibProfileEntry>? AvailableProfiles { get; set; }
    }

    private sealed class AuthlibProfileEntry
    {
        [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
        [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    }

    private sealed class AuthlibRefreshPayload
    {
        [JsonPropertyName("accessToken")] public string AccessToken { get; set; } = string.Empty;
        [JsonPropertyName("clientToken")] public string ClientToken { get; set; } = string.Empty;
        [JsonPropertyName("selectedProfile")] public AuthlibProfileEntry? SelectedProfile { get; set; }
    }
}

public sealed class AuthlibArtifact
{
    [JsonPropertyName("version")] public string Version { get; set; } = string.Empty;
    [JsonPropertyName("download_url")] public string DownloadUrl { get; set; } = string.Empty;
    [JsonPropertyName("checksums")] public AuthlibChecksums? Checksums { get; set; }
    [JsonPropertyName("url")] public string Url { get; set; } = string.Empty;
    [JsonPropertyName("sha256")] public string Sha256 { get; set; } = string.Empty;
    [JsonPropertyName("sha1")] public string Sha1 { get; set; } = string.Empty;

    public string ArtifactUrl => !string.IsNullOrWhiteSpace(DownloadUrl) ? DownloadUrl.Trim() : Url.Trim();
    public string ArtifactSha256 => !string.IsNullOrWhiteSpace(Checksums?.Sha256) ? Checksums!.Sha256.Trim() : Sha256.Trim();
    public string ArtifactSha1 => !string.IsNullOrWhiteSpace(Checksums?.Sha1) ? Checksums!.Sha1.Trim() : Sha1.Trim();

    public sealed class AuthlibChecksums
    {
        [JsonPropertyName("sha256")] public string Sha256 { get; set; } = string.Empty;
        [JsonPropertyName("sha1")] public string Sha1 { get; set; } = string.Empty;
    }
}

public static class AuthlibInjector
{
    private const string OfficialLatestJsonUrl = "https://authlib-injector.yushi.moe/artifact/latest.json";
    private const string MirrorLatestJsonUrl = "https://bmclapi2.bangbang93.com/mirrors/authlib-injector/artifact/latest.json";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(2) };
    private static volatile HttpClient? _httpForTests;

    /// <summary>仅供离线测试注入 HTTP 客户端；同时覆盖元数据请求与 FastDownloader 的分片下载。</summary>
    internal static void SetHttpForTests(HttpClient? client)
    {
        _httpForTests = client;
        FastDownloader.SetHttpForTests(client);
    }

    public static async Task<string> EnsureAsync(
        string minecraftDirectory,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(minecraftDirectory))
        {
            throw new ArgumentException("minecraftDirectory 不能为空。", nameof(minecraftDirectory));
        }

        string installDirectory = Path.Combine(minecraftDirectory, "authlib-injector");
        Directory.CreateDirectory(installDirectory);

        Exception? lastError = null;
        foreach (string latestJsonUrl in new[] { OfficialLatestJsonUrl, MirrorLatestJsonUrl })
        {
            try
            {
                return await EnsureFromSourceAsync(latestJsonUrl, installDirectory, log, cancellationToken)
                    .ConfigureAwait(false);
            }
            // OperationCanceledException（含 HttpClient.Timeout 抛出的 TaskCanceledException）也必须落到回退源：
            // 只按 HttpRequestException 过滤会让官方源超时直接中止，永远不会尝试镜像。
            catch (Exception e) when (e is HttpRequestException or JsonException or IOException or InvalidOperationException or OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lastError = e;
                log?.Invoke($"注入器下载源 {HostOf(latestJsonUrl)} 不可用：{e.Message}");
            }
        }

        // 全部下载源失败：回退到本地任意旧版注入器（外置登录多数场景下仍可用）
        foreach (string candidate in Directory.EnumerateFiles(installDirectory, "authlib-injector-*.jar"))
        {
            string name = Path.GetFileName(candidate);
            log?.Invoke($"警告：无法获取最新注入器，使用本地已有的 {name}。");
            return candidate;
        }

        throw new InvalidOperationException($"获取 authlib-injector 注入器失败：{lastError?.Message}");
    }

    private static async Task<string> EnsureFromSourceAsync(
        string latestJsonUrl,
        string installDirectory,
        Action<string>? log,
        CancellationToken cancellationToken)
    {
        AuthlibArtifact artifact = await FetchLatestArtifactAsync(latestJsonUrl, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(artifact.ArtifactUrl) || string.IsNullOrWhiteSpace(artifact.Version))
        {
            throw new InvalidOperationException("latest.json 缺少下载地址或 version 字段。");
        }

        // 远端 version 先过文件名白名单再拼路径，杜绝 .. / 路径分隔符 / 绝对路径越界写 jar
        if (!IsSafeVersion(artifact.Version))
        {
            throw new InvalidOperationException("latest.json 的 version 字段含非法字符，已中止下载。");
        }

        string targetPath = Path.Combine(installDirectory, $"authlib-injector-{artifact.Version}.jar");
        if (File.Exists(targetPath))
        {
            if (!HasKnownHash(artifact) || await MatchesHashAsync(targetPath, artifact, cancellationToken).ConfigureAwait(false))
            {
                log?.Invoke($"authlib-injector {artifact.Version} 已就绪。");
                return targetPath;
            }

            log?.Invoke("本地注入器缓存校验失败，正在重新下载。");
            File.Delete(targetPath);
        }

        // 同一份元数据同时给出官方产物与镜像产物；镜像失败/内容不匹配时必须还能回到官方地址，
        // 而不是在两个元数据源里反复只下载镜像。元数据里的哈希仍由 FastDownloader 在换源时强制校验。
        IReadOnlyList<string> downloadUrls = ResolveDownloadUrls(latestJsonUrl, artifact.ArtifactUrl);
        if (downloadUrls.Count == 0)
        {
            throw new InvalidOperationException("latest.json 未提供有效的 HTTPS 注入器下载地址。");
        }

        Exception? downloadError = null;
        foreach (string downloadUrl in downloadUrls)
        {
            try
            {
                log?.Invoke($"正在下载 authlib-injector {artifact.Version}（{HostOf(downloadUrl)}）…");
                await DownloadFileAsync(downloadUrl, targetPath, artifact, cancellationToken).ConfigureAwait(false);
                downloadError = null;
                break;
            }
            catch (Exception e) when (e is HttpRequestException or IOException or InvalidOperationException or OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                downloadError = e;
                log?.Invoke($"注入器产物地址 {HostOf(downloadUrl)} 不可用，尝试下一个候选：{e.Message}");
            }
        }
        if (downloadError is not null) throw downloadError;

        if (HasKnownHash(artifact) && !await MatchesHashAsync(targetPath, artifact, cancellationToken).ConfigureAwait(false))
        {
            File.Delete(targetPath);
            throw new InvalidOperationException("注入器哈希校验失败。");
        }

        log?.Invoke("authlib-injector 下载完成。");
        return targetPath;
    }

    private static async Task<AuthlibArtifact> FetchLatestArtifactAsync(
        string latestJsonUrl,
        CancellationToken cancellationToken)
    {
        HttpClient http = _httpForTests ?? Http;
        using HttpResponseMessage response = await http.GetAsync(latestJsonUrl, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"latest.json 请求失败（HTTP {(int)response.StatusCode}）");
        }

        AuthlibArtifact? artifact = await response.Content.ReadFromJsonAsync<AuthlibArtifact>(cancellationToken)
            .ConfigureAwait(false);
        return artifact ?? throw new JsonException("latest.json 解析结果为空。");
    }

    internal static IReadOnlyList<string> ResolveDownloadUrls(string latestJsonUrl, string artifactUrl)
    {
        List<string> candidates = [];
        void Add(string? url)
        {
            string value = (url ?? string.Empty).Trim();
            if (!value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                !Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) || uri is null ||
                string.IsNullOrWhiteSpace(uri.Host)) return;
            if (!candidates.Contains(value, StringComparer.OrdinalIgnoreCase)) candidates.Add(value);
        }

        if (string.Equals(latestJsonUrl, OfficialLatestJsonUrl, StringComparison.Ordinal))
        {
            Add(ResolveMirrorDownloadUrl(artifactUrl));
            Add(artifactUrl);
        }
        else
        {
            Add(artifactUrl);
            // BMCL 的 latest.json 已把 download_url 改写到镜像；同一 build 在官方站点有固定路径。
            const string mirrorArtifactPrefix = "https://bmclapi2.bangbang93.com/mirrors/authlib-injector/";
            if (artifactUrl.StartsWith(mirrorArtifactPrefix, StringComparison.OrdinalIgnoreCase))
            {
                Add("https://authlib-injector.yushi.moe/" + artifactUrl[mirrorArtifactPrefix.Length..]);
            }
        }
        return candidates;
    }

    private static string? ResolveMirrorDownloadUrl(string artifactUrl)
    {
        if (!(artifactUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
              artifactUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))) return null;
        string mirrorRoot = MirrorLatestJsonUrl[..(MirrorLatestJsonUrl.LastIndexOf('/') + 1)];
        mirrorRoot = mirrorRoot[..(mirrorRoot.TrimEnd('/').LastIndexOf('/') + 1)];
        int index = artifactUrl[8..].IndexOf('/');
        return index < 0 ? null : mirrorRoot + artifactUrl[(8 + index + 1)..];
    }

    private static bool HasKnownHash(AuthlibArtifact artifact)
    {
        return !string.IsNullOrWhiteSpace(artifact.ArtifactSha256) || !string.IsNullOrWhiteSpace(artifact.ArtifactSha1);
    }

    /// <summary>version 拼进 jar 文件名前的白名单：仅 [A-Za-z0-9._-]，拒绝目录语义值与分隔符。</summary>
    private static bool IsSafeVersion(string version)
    {
        if (string.IsNullOrEmpty(version) || version.Length > 100 || version is "." or "..") return false;
        foreach (char c in version)
        {
            bool allowed = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')
                           || (c >= '0' && c <= '9') || c == '.' || c == '_' || c == '-';
            if (!allowed) return false;
        }
        return true;
    }

    private static async Task<bool> MatchesHashAsync(
        string filePath,
        AuthlibArtifact artifact,
        CancellationToken cancellationToken)
    {
        byte[] data = await File.ReadAllBytesAsync(filePath, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(artifact.ArtifactSha256))
        {
            return string.Equals(Convert.ToHexString(SHA256.HashData(data)), artifact.ArtifactSha256.Trim(),
                StringComparison.OrdinalIgnoreCase);
        }

        if (!string.IsNullOrWhiteSpace(artifact.ArtifactSha1))
        {
            return string.Equals(Convert.ToHexString(SHA1.HashData(data)), artifact.ArtifactSha1.Trim(),
                StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static async Task DownloadFileAsync(string url, string targetPath, AuthlibArtifact artifact, CancellationToken cancellationToken)
    {
        // 唯一临时名：两个进程为不同实例并发拉注入器时互不删除/续写对方的半成品
        string temporaryPath = targetPath + "." + Guid.NewGuid().ToString("N") + ".download";
        try
        {
            await FastDownloader.DownloadFileAsync(
                new FastDownloadItem(
                    url,
                    temporaryPath,
                    Sha1: string.IsNullOrWhiteSpace(artifact.ArtifactSha1) ? null : artifact.ArtifactSha1.Trim(),
                    Sha256: string.IsNullOrWhiteSpace(artifact.ArtifactSha256) ? null : artifact.ArtifactSha256.Trim()),
                4,
                null,
                cancellationToken).ConfigureAwait(false);
            File.Move(temporaryPath, targetPath, true);
        }
        finally
        {
            try { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); } catch { }
            for (int part = 0; part < 8; part++)
            {
                try { string p = temporaryPath + ".part" + part; if (File.Exists(p)) File.Delete(p); } catch { }
            }
        }
    }

    private static string HostOf(string rawUrl)
    {
        string rest = rawUrl;
        foreach (string prefix in new[] { "https://", "http://" })
        {
            if (rest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                rest = rest[prefix.Length..];
                break;
            }
        }

        int index = rest.IndexOfAny(['/', '?', '#']);
        return index >= 0 ? rest[..index] : rest;
    }
}
