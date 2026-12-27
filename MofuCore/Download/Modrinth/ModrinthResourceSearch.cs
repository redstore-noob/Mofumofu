using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

using MofuCore;

using MofuCore.Config;

namespace MofuCore.Download.Modrinth;

public sealed class ModrinthProject
{

    [JsonPropertyName("project_id")] public string ProjectId { get; set; } = string.Empty;
    [JsonPropertyName("title")] public string Title { get; set; } = string.Empty;
    [JsonPropertyName("description")] public string Description { get; set; } = string.Empty;
    [JsonPropertyName("icon_url")] public string IconUrl { get; set; } = string.Empty;
    [JsonPropertyName("project_type")] public string ProjectType { get; set; } = string.Empty;
    [JsonPropertyName("downloads")] public long Downloads { get; set; }
    [JsonPropertyName("follows")] public long Follows { get; set; }
    [JsonPropertyName("slug")] public string Slug { get; set; } = string.Empty;
    [JsonPropertyName("versions")] public List<string> Versions { get; set; } = [];
    [JsonPropertyName("categories")] public List<string> Categories { get; set; } = [];
    [JsonPropertyName("display_categories")] public List<string> DisplayCategories { get; set; } = [];
    [JsonPropertyName("date_created")] public string DateCreated { get; set; } = string.Empty;

    public string DownloadsDisplay => Downloads switch
    {
        >= 1_000_000 => $"{Downloads / 1_000_000.0:0.0}M 下载",
        >= 1_000 => $"{Downloads / 1_000.0:0.0}K 下载",
        _ => $"{Downloads} 下载",
    };

    public string FollowsDisplay => Follows >= 1_000 ? $"{Follows / 1_000.0:0.0}K ⭐" : $"{Follows} ⭐";

    public string TypeDisplay => ProjectType switch
    {
        "mod" => "模组",
        "modpack" => "整合包",
        "resourcepack" => "资源包",
        "shader" => "光影",
        "datapack" => "数据包",
        "plugin" => "插件",
        _ => ProjectType,
    };
}

public sealed class ModrinthSearchResult
{
    [JsonPropertyName("hits")] public List<ModrinthProject> Hits { get; set; } = [];
    [JsonPropertyName("offset")] public int Offset { get; set; }
    [JsonPropertyName("limit")] public int Limit { get; set; }
    [JsonPropertyName("total_hits")] public int TotalHits { get; set; }
}

public sealed class ModrinthVersionFile
{

    [JsonPropertyName("url")] public string Url { get; set; } = string.Empty;
    [JsonPropertyName("filename")] public string Filename { get; set; } = string.Empty;
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("primary")] public bool Primary { get; set; }
    [JsonPropertyName("hashes")] public Dictionary<string, string> Hashes { get; set; } = [];

    public string Sha1 => Hashes is not null && Hashes.TryGetValue("sha1", out string? value) && value is not null ? value.Trim().ToLowerInvariant() : string.Empty;
    public string Sha512 => Hashes is not null && Hashes.TryGetValue("sha512", out string? value) && value is not null ? value.Trim().ToLowerInvariant() : string.Empty;

    public string SizeDisplay => Size switch
    {
        >= 1048576 => $"{Size / 1048576.0:0.0} MB",
        >= 1024 => $"{Size / 1024.0:0} KB",
        _ => $"{Size} B",
    };
}

public sealed class ModrinthDependency
{
    [JsonPropertyName("project_id")] public string? ProjectId { get; set; }
    [JsonPropertyName("version_id")] public string? VersionId { get; set; }
    [JsonPropertyName("file_name")] public string? FileName { get; set; }
    [JsonPropertyName("dependency_type")] public string DependencyType { get; set; } = "required";

    public bool IsRequired => DependencyType is "" or "required";

    public string DependencyTypeDisplay => DependencyType switch
    {
        "required" => "必需",
        "optional" => "可选",
        "incompatible" => "不兼容",
        "embedded" => "内嵌",
        _ => DependencyType,
    };
}

public sealed class ModrinthVersion
{
    private const int GameVersionsPreviewCount = 3;

    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("project_id")] public string ProjectId { get; set; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("version_number")] public string VersionNumber { get; set; } = string.Empty;
    [JsonPropertyName("changelog")] public string? Changelog { get; set; }
    [JsonPropertyName("game_versions")] public List<string> GameVersions { get; set; } = [];
    [JsonPropertyName("loaders")] public List<string> Loaders { get; set; } = [];
    [JsonPropertyName("date_published")] public string DatePublished { get; set; } = string.Empty;
    [JsonPropertyName("version_type")] public string VersionType { get; set; } = string.Empty;
    [JsonPropertyName("files")] public List<ModrinthVersionFile> Files { get; set; } = [];
    [JsonPropertyName("dependencies")] public List<ModrinthDependency> Dependencies { get; set; } = [];

    public ModrinthVersionFile? PrimaryFile()
    {
        foreach (ModrinthVersionFile file in Files)
        {
            if (file.Primary) return file;
        }
        return Files.Count > 0 ? Files[0] : null;
    }

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? VersionNumber : Name;

    public string VersionTypeDisplay => VersionType switch
    {
        "release" => "正式版",
        "beta" => "测试版",
        "alpha" => "内测版",
        _ => string.Empty,
    };

    public string DateDisplay => DateTimeOffset.TryParse(DatePublished, out DateTimeOffset parsed) ? parsed.ToString("yyyy-MM-dd") : DatePublished;

    public string GameVersionsDisplay => GameVersions.Count <= GameVersionsPreviewCount ? string.Join(", ", GameVersions) : string.Join(", ", GameVersions.Take(GameVersionsPreviewCount));

    public string LoaderDisplay => string.Join(", ", Loaders.Select(loader => loader switch
    {
        "fabric" => "Fabric",
        "forge" => "Forge",
        "neoforge" => "NeoForge",
        "quilt" => "Quilt",
        _ => loader,
    }));

    public string Summary
    {
        get
        {
            List<string> parts = [];
            if (LoaderDisplay.Length > 0) parts.Add(LoaderDisplay);
            if (DateDisplay.Length > 0) parts.Add(DateDisplay);
            if (PrimaryFile() is { } primary) parts.Add(primary.SizeDisplay);
            return string.Join(" · ", parts);
        }
    }
}

internal static class ModrinthApiClient
{
    public const string OfficialApiRoot = "https://api.modrinth.com/v2";
    public const string MirrorApiRoot = "https://mod.mcimirror.top/modrinth/v2";
    public const string SiteUrl = "https://modrinth.com";

    private const int MaxResponseBytes = 32 << 20;
    private const long MaximumDownloadBytes = MofuCore.Config.SizeLimits.BundleEntryMaximumBytes;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);
    private static readonly HttpClient Client = CreateClient();
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly object Gate = new();

    private static string _apiRoot = OfficialApiRoot;
    private static string _mirrorRoot = MirrorApiRoot;
    private static volatile bool _preferMirror;
    private static volatile bool _mirrorAllowed = true;
    private static volatile bool _lastUsedMirror;
    private static volatile HttpClient? _testHttp;

    private static HttpClient CreateClient()
    {
        HttpClient client = new() { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MofuCore/" + MofuCoreInfo.Version);
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return client;
    }

    public static bool UsedMirror => _lastUsedMirror;

    internal static bool MirrorAllowed => _mirrorAllowed;

    internal static bool MirrorPreferred => _preferMirror;

    public static string HostOf(string root)
    {
        string trimmed = root.Trim();
        if (trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) trimmed = trimmed[8..];
        else if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) trimmed = trimmed[7..];
        int index = trimmed.IndexOfAny(['/', '?', '#']);
        return index >= 0 ? trimmed[..index] : trimmed;
    }

    /// <summary>仅允许 HTTPS 且主机不是环回/私网/链路本地字面 IP；域名解析到内网的情形由统一网络出口层处理。</summary>
    internal static bool IsAllowedDownloadUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)
            || !Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)
            || uri is null
            || uri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        string host = uri.Host;
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)) return false;
        if (!IPAddress.TryParse(host.Trim('[', ']'), out IPAddress? address) || address is null) return true;
        if (IPAddress.IsLoopback(address)) return false;

        byte[] bytes = address.GetAddressBytes();
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            int first = bytes[0];
            int second = bytes[1];
            if (first == 0 || first == 10 || first == 127
                || (first == 100 && second >= 64 && second <= 127)
                || (first == 169 && second == 254)
                || (first == 172 && second >= 16 && second <= 31)
                || (first == 192 && second == 168)
                || (first == 198 && (second == 18 || second == 19))
                || first >= 224)
            {
                return false;
            }
        }
        else
        {
            if ((bytes[0] & 0xfe) == 0xfc || (bytes[0] == 0xfe && (bytes[1] & 0xc0) == 0x80) || bytes[0] == 0xff)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 返回文件下载的有序候选地址。仅对 Modrinth / CurseForge 的公开文件 CDN 做同路径镜像，
    /// 是否启用及优先级完全由下载源策略决定；第三方直链、自定义域名、带凭据或非默认端口的地址原样保留。
    /// 镜像与原地址携带相同的大小/哈希校验要求，内容不符时下载器会清除半成品并切换下一个来源。
    /// </summary>
    internal static IReadOnlyList<string> ResolveDownloadUrls(string url)
    {
        if (!IsAllowedDownloadUrl(url))
        {
            throw new InvalidOperationException($"下载地址不是允许的 HTTPS URL：{url}");
        }

        IReadOnlyList<string> officialOnly = [url];
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? source) || source is null
            || !source.IsDefaultPort || !string.IsNullOrEmpty(source.UserInfo))
        {
            return officialOnly;
        }
        bool isMirroredCdn = source.Host.Equals("cdn.modrinth.com", StringComparison.OrdinalIgnoreCase)
                             || source.Host.Equals("edge.forgecdn.net", StringComparison.OrdinalIgnoreCase);
        if (!isMirroredCdn) return officialOnly;

        string mirrorRoot;
        bool allowMirror;
        bool preferMirror;
        lock (Gate)
        {
            mirrorRoot = _mirrorRoot;
            allowMirror = _mirrorAllowed;
            preferMirror = _preferMirror;
        }
        if (!allowMirror || string.IsNullOrWhiteSpace(mirrorRoot)) return officialOnly;
        if (!Uri.TryCreate(mirrorRoot, UriKind.Absolute, out Uri? mirrorEndpoint) || mirrorEndpoint is null
            || mirrorEndpoint.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(mirrorEndpoint.UserInfo))
        {
            return officialOnly;
        }

        // 镜像沿用官方 CDN 的路径与查询串（例如 /data/...、/files/... 或 /v2/...）。
        // 配置的是 Modrinth API 镜像根时，文件位于同一主机的根路径下。
        string mirror = mirrorEndpoint.GetLeftPart(UriPartial.Authority).TrimEnd('/') + source.PathAndQuery;
        if (!IsAllowedDownloadUrl(mirror) || string.Equals(mirror, url, StringComparison.OrdinalIgnoreCase))
        {
            return officialOnly;
        }
        return preferMirror ? [mirror, url] : [url, mirror];
    }

    public static void SetEndpoints(string official, string? mirror)
    {
        lock (Gate)
        {
            _apiRoot = official.TrimEnd('/');
            _mirrorRoot = (mirror ?? string.Empty).TrimEnd('/');
            _mirrorAllowed = true;
            _preferMirror = false;
            _lastUsedMirror = false;
        }
    }

    /// <summary>
    /// 由启动器下载源设置控制国内镜像。关闭时任何请求都只访问官方端点，不会回退第三方镜像；
    /// 启用时可由调用方指定镜像优先（选择 BMCL 主源），瞬时故障后仍按既有规则回验官方并清除镜像优先。
    /// </summary>
    internal static void SetMirrorPolicy(bool allowMirror, bool preferMirror)
    {
        lock (Gate)
        {
            _mirrorAllowed = allowMirror;
            _preferMirror = allowMirror && preferMirror;
            _lastUsedMirror = false;
        }
    }

    public static void ResetEndpoints() => SetEndpoints(OfficialApiRoot, MirrorApiRoot);

    /// <summary>测试钩子：注入模拟 HTTP（传 null 恢复真实网络）。仅测试程序集可见。</summary>
    internal static void SetHttpForTests(HttpClient? client) => _testHttp = client;

    /// <summary>取当前异常链中携带的 HTTP 状态码（Modrinth 返回非 2xx 时）；没有则返回 null。</summary>
    internal static int? StatusOf(Exception? error)
    {
        for (Exception? current = error; current is not null; current = current.InnerException)
        {
            if (current is ModrinthStatusException status) return status.StatusCode;
        }
        return null;
    }

    /// <summary>异常链是否表示 HTTP 404（不存在）。</summary>
    internal static bool IsNotFound(Exception? error) => StatusOf(error) == 404;

    /// <summary>与 <see cref="GetJsonAsync{T}"/> 相同，但 HTTP 404 返回 null；网络错误/解析错误仍抛出 <see cref="InvalidOperationException"/>。</summary>
    public static async Task<T?> GetJsonOrNullAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        try
        {
            return await GetJsonAsync<T>(path, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException e) when (IsNotFound(e))
        {
            return null;
        }
    }

    public static Task<T> GetJsonAsync<T>(string path, CancellationToken cancellationToken)
        => RequestJsonAsync(HttpMethod.Get, path, null, Deserialize<T>, cancellationToken);

    public static Task<byte[]> RequestAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
        => SendWithFailoverAsync(method, path, body, static payload => payload, cancellationToken);

    /// <summary>发送 JSON 请求，并把响应解码也纳入故障切换：镜像返回损坏/非预期内容时不能直接当成功。</summary>
    internal static Task<T> RequestJsonAsync<T>(
        HttpMethod method, string path, object? body, Func<byte[], T> decode, CancellationToken cancellationToken)
        => SendWithFailoverAsync(method, path, body, decode, cancellationToken);

    private static async Task<T> SendWithFailoverAsync<T>(
        HttpMethod method, string path, object? body, Func<byte[], T> decode, CancellationToken cancellationToken)
    {
        string apiRoot;
        string mirrorRoot;
        lock (Gate)
        {
            apiRoot = _apiRoot;
            mirrorRoot = _mirrorAllowed ? _mirrorRoot : string.Empty;
        }

        string primary = apiRoot + path;
        string? mirror = null;
        if (!string.IsNullOrWhiteSpace(mirrorRoot))
        {
            string candidate = mirrorRoot + path;
            if (!string.Equals(candidate, primary, StringComparison.OrdinalIgnoreCase)) mirror = candidate;
        }

        bool firstIsMirror = mirror is not null && _preferMirror;
        string first = firstIsMirror ? mirror! : primary;
        string? second = mirror is null ? null : (firstIsMirror ? primary : mirror);
        byte[]? encodedBody = body is null ? null : JsonSerializer.SerializeToUtf8Bytes(body, JsonOptions);
        Exception? officialError = null;
        Exception? mirrorError = null;
        Exception firstError;
        try
        {
            return await RequestAndDecodeAsync(first, firstIsMirror).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            firstError = e;
            if (firstIsMirror) mirrorError = e;
            else officialError = e;
        }

        async Task<T> RequestAndDecodeAsync(string endpoint, bool usedMirror)
        {
            byte[] payload = await RequestOnceAsync(method, endpoint, encodedBody, cancellationToken).ConfigureAwait(false);
            // 解码也属于本次尝试：截断、非 JSON、字段类型不符都不能记为镜像/官方成功。
            T decoded = decode(payload);
            RecordSuccess(usedMirror);
            return decoded;
        }

        // 官方作为首选时，404/400 等是权威答复，不应拿镜像的缓存覆盖；镜像作为首选时，
        // 无论镜像返回 404、403、业务错误还是 200 损坏内容，都要回到官方核实。
        if (second is not null && (firstIsMirror || IsRetryable(firstError)))
        {
            bool secondIsMirror = !firstIsMirror;
            try
            {
                return await RequestAndDecodeAsync(second, secondIsMirror).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                if (secondIsMirror) mirrorError = e;
                else officialError = e;
            }
        }

        // 保留对首选瞬时故障的一次重试（仅有官方时共尝试两次）；镜像/解码失败走完互备后不再无限循环。
        if (IsRetryable(firstError))
        {
            try
            {
                return await RequestAndDecodeAsync(first, firstIsMirror).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
            }
        }

        // 任何一次失败都会清除镜像优先，下一次重新验证官方；尤其不能把镜像 404 当作不存在做负缓存。
        _preferMirror = false;
        Exception officialFailure = officialError ?? firstError;
        if (mirrorError is null && officialFailure is InvalidOperationException decodeFailure && IsDecodeFailure(decodeFailure))
        {
            throw decodeFailure;
        }
        throw DescribeFailure(officialFailure, mirrorError, apiRoot, mirrorRoot);
    }

    private static async Task<byte[]> RequestOnceAsync(HttpMethod method, string endpoint, byte[]? body, CancellationToken cancellationToken)
    {
        using CancellationTokenSource attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        attemptCts.CancelAfter(RequestTimeout);
        using HttpRequestMessage request = new(method, endpoint);
        if (body is not null)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        }
        HttpClient client = _testHttp ?? Client;
        using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, attemptCts.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new ModrinthStatusException((int)response.StatusCode);
        }
        await using Stream responseStream = await response.Content.ReadAsStreamAsync(attemptCts.Token).ConfigureAwait(false);
        using MemoryStream buffer = new();
        byte[] chunk = new byte[64 * 1024];
        long total = 0;
        while (true)
        {
            int read = await responseStream.ReadAsync(chunk, attemptCts.Token).ConfigureAwait(false);
            if (read <= 0) break;
            total += read;
            if (total > MaxResponseBytes)
            {
                throw new InvalidOperationException("Modrinth 响应超过体积上限。");
            }
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private static T Deserialize<T>(byte[] payload)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(payload, JsonOptions)
                   ?? throw new InvalidOperationException("Modrinth 响应为空。");
        }
        catch (JsonException e)
        {
            throw new InvalidOperationException("Modrinth 响应解析失败：" + e.Message, e);
        }
    }

    /// <summary>
    /// 返回 CurseForge API 根的有序候选。仅官方根可映射；是否启用镜像、是否优先镜像完全遵循当前下载源策略，
    /// 自定义或测试端点保持原样，不会把 API Key 发送给未启用的第三方主机。
    /// </summary>
    internal static IReadOnlyList<string> ResolveCurseForgeApiRoots(string officialRoot)
    {
        string official = officialRoot.TrimEnd('/');
        const string productionOfficial = "https://api.curseforge.com/v1";
        IReadOnlyList<string> officialOnly = [official];
        if (!string.Equals(official, productionOfficial, StringComparison.Ordinal)) return officialOnly;

        string mirrorRoot;
        bool allowMirror;
        bool preferMirror;
        lock (Gate)
        {
            mirrorRoot = _mirrorRoot;
            allowMirror = _mirrorAllowed;
            preferMirror = _preferMirror;
        }
        if (!allowMirror || string.IsNullOrWhiteSpace(mirrorRoot)
            || !Uri.TryCreate(mirrorRoot, UriKind.Absolute, out Uri? mirrorEndpoint) || mirrorEndpoint is null
            || mirrorEndpoint.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(mirrorEndpoint.UserInfo))
        {
            return officialOnly;
        }

        // HMCL 的映射规则：api.curseforge.com → mod.mcimirror.top/curseforge，保留 /v1 及其后的路径。
        string mirror = mirrorEndpoint.GetLeftPart(UriPartial.Authority).TrimEnd('/') + "/curseforge/v1";
        if (!IsAllowedDownloadUrl(mirror) || string.Equals(mirror, official, StringComparison.OrdinalIgnoreCase))
        {
            return officialOnly;
        }
        return preferMirror ? [mirror, official] : [official, mirror];
    }

    /// <summary>CurseForge API 成功响应也参与自适应镜像偏好：镜像成功则继续优先镜像，官方成功后恢复官方优先。</summary>
    internal static void RecordCurseForgeSuccess(bool usedMirror) => RecordSuccess(usedMirror);

    private static void RecordSuccess(bool usedMirror)
    {
        _preferMirror = usedMirror;
        _lastUsedMirror = usedMirror;
    }

    private static bool IsDecodeFailure(InvalidOperationException error)
        => error.InnerException is JsonException
           || error.Message.Equals("Modrinth 响应为空。", StringComparison.Ordinal)
           || error.Message.Equals("Modrinth 最新版本查询返回了非预期的内容。", StringComparison.Ordinal)
           || error.Message.StartsWith("解析 Modrinth", StringComparison.Ordinal);

    private static bool IsRetryable(Exception error) => error switch
    {
        ModrinthStatusException status => status.StatusCode is (int)HttpStatusCode.RequestTimeout or (int)HttpStatusCode.TooManyRequests or >= 500,
        InvalidOperationException invalid => IsDecodeFailure(invalid),
        _ => true,
    };

    private static InvalidOperationException DescribeFailure(Exception officialError, Exception? mirrorError, string officialRoot, string mirrorRoot)
    {
        // 只暴露官方错误作为异常链：镜像的 403/404 不能伪装成 official 的权威答复。官方不可达时抛出的是
        // 非 404 错误，上层因此不会负缓存；镜像损坏、限流等具体原因同时保留在可读消息里。
        if (mirrorError is not null)
        {
            return new InvalidOperationException(
                $"Modrinth 接口访问失败：官方（{HostOf(officialRoot)}）与国内镜像（{HostOf(mirrorRoot)}）均未返回数据。" +
                $"请检查网络或代理后重试（原始错误：{officialError.Message}；镜像错误：{mirrorError.Message}）", officialError);
        }
        return new InvalidOperationException(
            $"Modrinth 接口访问失败（{HostOf(officialRoot)}）：{officialError.Message}。请检查网络或代理后重试", officialError);
    }

    public static async Task DownloadToFileAsync(
        string url,
        string targetPath,
        IProgress<long>? progress,
        CancellationToken cancellationToken,
        long expectedSize = 0,
        string? expectedSha1 = null)
    {
        if (!IsAllowedDownloadUrl(url))
        {
            throw new InvalidOperationException($"下载地址不是允许的 HTTPS URL：{url}");
        }
        string? directory = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        // 唯一临时名，避免并发下载同名文件互相覆盖；无论成功失败都在 finally 清理残留
        string temporary = targetPath + ".mofu-download-" + Guid.NewGuid().ToString("N");
        try
        {
            // 统一走高速下载器：逐跳 HTTPS/DNS 私网校验、单文件体积上限、大小/SHA-1 校验、重试与分段。
            // 镜像只改变候选顺序；任一来源内容不合格都会校验失败并换源重下。
            IReadOnlyList<string> sources = ResolveDownloadUrls(url);
            long downloaded = 0;
            await FastDownloader.DownloadFileAsync(
                new FastDownloadItem(
                    sources[0],
                    temporary,
                    expectedSize > 0 ? expectedSize : 0,
                    string.IsNullOrWhiteSpace(expectedSha1) ? null : expectedSha1.Trim(),
                    FallbackUrls: sources.Count > 1 ? sources.Skip(1).ToArray() : null,
                    MaxBytes: MaximumDownloadBytes,
                    GuardRedirects: true),
                4,
                delta =>
                {
                    long value = Interlocked.Add(ref downloaded, delta);
                    long ceiling = expectedSize > 0 ? expectedSize : MaximumDownloadBytes;
                    progress?.Report(Math.Clamp(value, 0, ceiling));
                },
                cancellationToken).ConfigureAwait(false);

            File.Move(temporary, targetPath, true);
        }
        finally
        {
            // 下载器分段失败/取消时会保留 .partN 以便续传；这里每次都是新的唯一临时名，
            // 无法跨次续传，所以必须把临时文件和所有分段一起清掉。
            for (int partIndex = -1; partIndex < 8; partIndex++)
            {
                try
                {
                    string candidate = partIndex < 0 ? temporary : temporary + ".part" + partIndex;
                    if (File.Exists(candidate)) File.Delete(candidate);
                }
                catch (IOException)
                {
                }
            }

            FastDownloader.DeleteResumeArtifacts(temporary);
        }
    }
}

internal sealed class ModrinthStatusException : Exception
{
    public ModrinthStatusException(int statusCode) : base($"接口返回 HTTP {statusCode}")
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}

public sealed class ModrinthResourceSearch
{
    public const string SiteUrl = ModrinthApiClient.SiteUrl;
    public const string OfficialApiRoot = ModrinthApiClient.OfficialApiRoot;

    public static bool UsedMirror => ModrinthApiClient.UsedMirror;

    public static void SetEndpoints(string official, string? mirror = null) => ModrinthApiClient.SetEndpoints(official, mirror);

    public static void ResetEndpoints() => ModrinthApiClient.ResetEndpoints();

    /// <summary>按启动器的下载源选择启用/禁用 Modrinth 国内镜像；禁用时只访问官方接口。</summary>
    public static void SetMirrorPolicy(bool allowMirror, bool preferMirror = false) => ModrinthApiClient.SetMirrorPolicy(allowMirror, preferMirror);

    /// <summary>当前下载源策略是否允许访问国内镜像（测试与诊断用）。</summary>
    internal static bool MirrorAllowed => ModrinthApiClient.MirrorAllowed;

    internal static bool MirrorPreferred => ModrinthApiClient.MirrorPreferred;

    /// <summary>projectType: mod / modpack / resourcepack / shader / plugin。</summary>
    public static async Task<IReadOnlyList<ModrinthProject>> SearchAsync(
        string query,
        string projectType = "mod",
        string? gameVersion = null,
        IEnumerable<string>? loaders = null,
        int limit = 20,
        int offset = 0,
        string index = "relevance",
        CancellationToken cancellationToken = default)
    {
        ModrinthSearchResult page = await SearchPageAsync(query, projectType, gameVersion, loaders, limit, offset, index, cancellationToken).ConfigureAwait(false);
        return page.Hits;
    }

    public static async Task<ModrinthSearchResult> SearchPageAsync(
        string query,
        string projectType = "mod",
        string? gameVersion = null,
        IEnumerable<string>? loaders = null,
        int limit = 20,
        int offset = 0,
        string index = "relevance",
        CancellationToken cancellationToken = default)
    {
        // Modrinth facets：内层数组 = OR，外层数组 = AND。
        // 因此 project_type / versions / loaders 各占一组；加载器之间是 OR（同组）。
        List<string> groups = ["[" + Quote("project_type:" + projectType) + "]"];
        if (!string.IsNullOrWhiteSpace(gameVersion))
        {
            groups.Add("[" + Quote("versions:" + gameVersion.Trim()) + "]");
        }
        List<string> loaderList = UniqueNonEmpty(loaders);
        if (loaderList.Count > 0)
        {
            groups.Add("[" + string.Join(",", loaderList.Select(loader => Quote("categories:" + loader))) + "]");
        }

        StringBuilder endpoint = new("/search?");
        endpoint.Append("query=").Append(Uri.EscapeDataString(query ?? string.Empty));
        endpoint.Append("&facets=").Append(Uri.EscapeDataString("[" + string.Join(",", groups) + "]"));
        endpoint.Append("&limit=").Append(Math.Clamp(limit, 1, 100));
        endpoint.Append("&offset=").Append(Math.Max(0, offset));
        if (!string.IsNullOrWhiteSpace(index))
        {
            endpoint.Append("&index=").Append(Uri.EscapeDataString(index.Trim()));
        }
        return await ModrinthApiClient.GetJsonAsync<ModrinthSearchResult>(endpoint.ToString(), cancellationToken).ConfigureAwait(false);
    }

    public static Task<ModrinthSearchResult> BrowseAsync(
        string projectType = "mod",
        string? gameVersion = null,
        IEnumerable<string>? loaders = null,
        int limit = 20,
        int offset = 0,
        string index = "downloads",
        CancellationToken cancellationToken = default)
    {
        return SearchPageAsync(string.Empty, projectType, gameVersion, loaders, limit, offset, index, cancellationToken);
    }

    private static string Quote(string value) => JsonSerializer.Serialize(value, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    private static List<string> UniqueNonEmpty(IEnumerable<string>? values)
    {
        List<string> result = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (string? value in values ?? [])
        {
            string trimmed = value?.Trim() ?? string.Empty;
            if (trimmed.Length == 0 || !seen.Add(trimmed)) continue;
            result.Add(trimmed);
        }
        return result;
    }
}
