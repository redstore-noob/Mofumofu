using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

using MofuCore;

using MofuCore.Config;
using MofuCore.Download.Cache;
namespace MofuCore.Download.Minecraft;

public sealed class DownloadSource
{
    public string Name { get; init; } = string.Empty;
    public string LauncherMeta { get; init; } = string.Empty;

    public string Meta { get; init; } = string.Empty;

    public string Data { get; init; } = string.Empty;

    public string FabricMeta { get; init; } = string.Empty;

    public string Libraries { get; init; } = string.Empty;
    public string Resources { get; init; } = string.Empty;
    public string Maven { get; init; } = string.Empty;

    public string DataBase => string.IsNullOrWhiteSpace(Data) ? Meta : Data;

    public string FabricMetaBase => string.IsNullOrWhiteSpace(FabricMeta) ? Meta + "/fabric-meta" : FabricMeta;
}

public static class DownloadSources
{
    public static readonly DownloadSource Official = new()
    {
        Name = "Official",
        LauncherMeta = "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json",
        Meta = "https://piston-meta.mojang.com",
        // 官方把清单（piston-meta）与对象（piston-data）拆成两个域：
        // v1/packages/* 只在 piston-meta，v1/objects/* 只在 piston-data。
        Data = "https://piston-data.mojang.com",
        FabricMeta = "https://meta.fabricmc.net",
        Libraries = "https://libraries.minecraft.net",
        Resources = "https://resources.download.minecraft.net",
        Maven = "https://libraries.minecraft.net",
    };

    public static readonly DownloadSource Bmcl = new()
    {
        Name = "BMCL",
        LauncherMeta = "https://bmclapi2.bangbang93.com/mc/game/version_manifest_v2.json",
        Meta = "https://bmclapi2.bangbang93.com",
        Libraries = "https://bmclapi2.bangbang93.com/maven",
        Resources = "https://bmclapi2.bangbang93.com/assets",
        Maven = "https://bmclapi2.bangbang93.com/maven",
    };

    public static readonly IReadOnlyList<DownloadSource> All = [Bmcl, Official];
}

public static class DownloadSourceProvider
{
    private static readonly object Gate = new();
    private static readonly HttpClient Client = CreateClient();
    private static volatile HttpClient? _testHttp;
    private static DownloadSource _active = DownloadSources.Official;
    private static DownloadSource? _fallback = DownloadSources.Official;
    private static bool _fallbackDisabled;
    // 允许主机集合随主源 / 回退源切换重建，供文件下载前做主机白名单校验
    private static volatile HashSet<string> _allowedHosts = BuildAllowedHosts(DownloadSources.Official, DownloadSources.Official);

    private static HttpClient CreateClient()
    {
        HttpClient client = new() { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MofuCore/" + MofuCoreInfo.Version);
        // 部分站点（files.minecraftforge.net）缺少 Accept 时会拖到 20 秒才响应
        client.DefaultRequestHeaders.Accept.ParseAdd("*/*");
        return client;
    }

    internal static HttpClient Http => _testHttp ?? Client;

    /// <summary>是否处于测试注入 HTTP 客户端的状态（用于让元数据缓存落到测试目录、避免污染真实用户缓存）。</summary>
    internal static bool IsTestHttp => _testHttp is not null;

    /// <summary>仅供测试替换 HTTP 客户端，避免依赖网络或真实下载源。</summary>
    internal static void SetHttpForTests(HttpClient? client)
    {
        _testHttp = client;
        FastDownloader.SetHttpForTests(client);
    }

    public static DownloadSource Active
    {
        get { lock (Gate) return _active; }
    }

    public static DownloadSource? Fallback
    {
        get { lock (Gate) return _fallback; }
    }

    /// <summary>用户是否显式禁用了回退源（设置为 none）。与「尚未配置回退源」不同，此时也不追加官方/BMCL 互备。</summary>
    public static bool FallbackDisabled
    {
        get { lock (Gate) return _fallbackDisabled; }
    }

    public static void SetActive(DownloadSource source)
    {
        lock (Gate)
        {
            _active = source;
            _allowedHosts = BuildAllowedHosts(_active, _fallback);
        }
    }

    public static void SetFallback(DownloadSource? source)
    {
        lock (Gate)
        {
            _fallback = source;
            _fallbackDisabled = false;
            _allowedHosts = BuildAllowedHosts(_active, _fallback);
        }
    }

    /// <summary>显式禁用回退源：只使用当前主源（Maven Central 官方仓库仍保留其公共镜像候选）。</summary>
    public static void DisableFallback()
    {
        lock (Gate)
        {
            _fallback = null;
            _fallbackDisabled = true;
            _allowedHosts = BuildAllowedHosts(_active, null);
        }
    }

    public static string Resolve(string officialUrl)
    {
        DownloadSource active = Active;
        if (string.IsNullOrWhiteSpace(officialUrl) || string.Equals(active.Name, DownloadSources.Official.Name, StringComparison.Ordinal))
        {
            return officialUrl;
        }
        return ReplaceBaseUrl(officialUrl, active);
    }

    public static string? ResolveFallback(string officialUrl)
    {
        if (string.IsNullOrWhiteSpace(officialUrl))
        {
            return null;
        }

        DownloadSource active = Active;
        DownloadSource? fallback = Fallback;

        // 显式 none 只走主源，不把官方源偷偷塞回候选链。
        if (FallbackDisabled)
        {
            return null;
        }

        // 没有单独配置回退源时，只要主源不是官方源，就默认回退到官方源。
        // 镜像不可能覆盖官方全部产物（例如 assets/log_configs 这类对象 BMCLAPI 就没有镜像），
        // 没有兜底会让一次 404 直接中断整个安装。
        if (fallback is null)
        {
            if (string.Equals(active.Name, DownloadSources.Official.Name, StringComparison.Ordinal))
            {
                return null;
            }
            fallback = DownloadSources.Official;
        }

        if (string.Equals(fallback.Name, active.Name, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return ReplaceBaseUrl(officialUrl, fallback);
    }

    /// <summary>
    /// 单个资源（库 / 资源对象 / 版本 JSON / 资源索引等）的完整候选地址链，按优先级排列并去重：
    /// 当前主源 → 用户配置的回退源 → 内置互备（官方 ←→ BMCLAPI）→ Maven Central 的国内公共镜像。
    /// 用户把回退源显式设为 none（<see cref="Fallback"/> 为 null）时不追加内置互备，尊重用户选择。
    /// 仅返回 https 地址；调用方仍应逐个做主机白名单校验（文件下载在 FastDownloader 内做）。
    /// </summary>
    public static IReadOnlyList<string> GetCandidateUrls(string officialUrl)
    {
        List<string> candidates = [];
        if (string.IsNullOrWhiteSpace(officialUrl)) return candidates;

        void Add(string? url)
        {
            string trimmed = (url ?? string.Empty).Trim();
            if (trimmed.Length == 0 || !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return;
            foreach (string existing in candidates)
            {
                if (string.Equals(existing, trimmed, StringComparison.OrdinalIgnoreCase)) return;
            }
            candidates.Add(trimmed);
        }

        // launcher.mojang.com 是旧对象域：客户端 jar / 日志对象统一映射到 piston-data.mojang.com/v1/objects/，
        // 同时保留原 launcher.mojang.com 地址作官方回退（战斗测试对象在 BMCL 上可能 404，但官方 piston-data 均有）。
        const string legacyObjectRoot = "https://launcher.mojang.com/v1/objects/";
        if (officialUrl.StartsWith(legacyObjectRoot, StringComparison.OrdinalIgnoreCase))
        {
            string pistonUrl = "https://piston-data.mojang.com/v1/objects/" + officialUrl[legacyObjectRoot.Length..];
            Add(Resolve(pistonUrl));
            if (!FallbackDisabled)
            {
                Add(ResolveFallback(pistonUrl));
                Add(pistonUrl);
                Add(ReplaceBaseUrl(pistonUrl, DownloadSources.Bmcl));
                Add(officialUrl);
            }
            return candidates;
        }

        Add(Resolve(officialUrl));
        if (TryGetMavenCentralEquivalent(officialUrl, null, out string centralUrl))
        {
            Add(centralUrl);
            string centralRelative = officialUrl["https://maven.minecraftforge.net/".Length..];
            Add(ApiEndpoints.TencentMavenMirror + "/" + centralRelative);
            Add(ApiEndpoints.AliyunMavenMirror + "/" + centralRelative);
        }
        Add(ResolveFallback(officialUrl));

        // 内置互备：即使主源与用户回退源都不可用（或用户把回退源设成了另一个自定义源），
        // 仍能落到官方 / BMCLAPI 这两个内置源之一。
        if (Fallback is not null && !FallbackDisabled)
        {
            Add(officialUrl);
            Add(ReplaceBaseUrl(officialUrl, DownloadSources.Bmcl));
            Add(ReplaceBaseUrl(officialUrl, DownloadSources.Official));
            const string neoForgePrefix = "https://maven.neoforged.net/";
            if (officialUrl.StartsWith(neoForgePrefix, StringComparison.OrdinalIgnoreCase))
            {
                Add("https://neoforged.forgecdn.net/" + officialUrl[neoForgePrefix.Length..]);
            }
            const string cleanroomRepoPrefix = "https://repo.cleanroommc.com/releases/";
            if (officialUrl.StartsWith(cleanroomRepoPrefix, StringComparison.OrdinalIgnoreCase))
            {
                Add("https://maven.cleanroommc.com/" + officialUrl[cleanroomRepoPrefix.Length..]);
            }
            // 地址本身已是 BMCLAPI 镜像时（例如从 BMCLAPI 清单里拿到的版本 JSON / 资源索引地址），补齐回官方地址。
            foreach (string counterpart in GetOfficialCounterparts(officialUrl)) Add(counterpart);
        }

        // Maven Central 上的第三方库：追加腾讯云 / 阿里云公共镜像（仅对 Maven Central 地址生效）。
        foreach (string mirror in GetMavenCentralMirrorCandidates(officialUrl)) Add(mirror);
        return candidates;
    }

    private const string BmclApiRoot = "https://bmclapi2.bangbang93.com/";

    /// <summary>把 BMCLAPI 镜像地址反向映射回官方 / 上游地址，用于「地址本身已指向镜像」时的回退。</summary>
    private static IEnumerable<string> GetOfficialCounterparts(string mirrorUrl)
    {
        if (!mirrorUrl.StartsWith(BmclApiRoot, StringComparison.OrdinalIgnoreCase)) yield break;
        string path = mirrorUrl[BmclApiRoot.Length..];
        if (path.StartsWith("mc/game/", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("v1/packages/", StringComparison.OrdinalIgnoreCase))
        {
            yield return "https://piston-meta.mojang.com/" + path;
            yield break;
        }
        if (path.StartsWith("v1/objects/", StringComparison.OrdinalIgnoreCase))
        {
            yield return "https://piston-data.mojang.com/" + path;
            yield break;
        }
        if (path.StartsWith("assets/", StringComparison.OrdinalIgnoreCase))
        {
            yield return "https://resources.download.minecraft.net/" + path["assets/".Length..];
            yield break;
        }
        if (path.StartsWith("fabric-meta/", StringComparison.OrdinalIgnoreCase))
        {
            yield return "https://meta.fabricmc.net/" + path["fabric-meta/".Length..];
            yield break;
        }
        if (path.StartsWith("quilt-meta/", StringComparison.OrdinalIgnoreCase))
        {
            yield return "https://meta.quiltmc.org/" + path["quilt-meta/".Length..];
            yield break;
        }
        if (path.StartsWith("maven/", StringComparison.OrdinalIgnoreCase))
        {
            string relative = path["maven/".Length..];
            if (relative.StartsWith("net/neoforged/", StringComparison.OrdinalIgnoreCase))
                yield return "https://maven.neoforged.net/releases/" + relative;
            else if (relative.StartsWith("net/minecraftforge/", StringComparison.OrdinalIgnoreCase))
                yield return "https://maven.minecraftforge.net/" + relative;
            else if (relative.StartsWith("net/fabricmc/", StringComparison.OrdinalIgnoreCase))
                yield return "https://maven.fabricmc.net/" + relative;
            else if (relative.StartsWith("org/quiltmc/", StringComparison.OrdinalIgnoreCase))
                yield return "https://maven.quiltmc.org/repository/release/" + relative;
            else if (relative.StartsWith("com/mumfrey/", StringComparison.OrdinalIgnoreCase))
                yield return "https://dl.liteloader.com/repo/" + relative;
            else
                yield return "https://libraries.minecraft.net/" + relative;
            yield break;
        }
    }

    private static readonly string[] MavenCentralOrigins =
    [
        ApiEndpoints.MavenCentral + "/",
        ApiEndpoints.MavenCentralApache + "/",
    ];

    private static readonly string[] MavenCentralMirrors =
    [
        ApiEndpoints.TencentMavenMirror,
        ApiEndpoints.AliyunMavenMirror,
    ];

    private static IEnumerable<string> GetMavenCentralMirrorCandidates(string rawUrl)
    {
        foreach (string origin in MavenCentralOrigins)
        {
            if (!rawUrl.StartsWith(origin, StringComparison.OrdinalIgnoreCase)) continue;
            string relative = rawUrl[origin.Length..];
            foreach (string mirror in MavenCentralMirrors)
            {
                yield return mirror.TrimEnd('/') + "/" + relative;
            }
            yield break;
        }
    }

    public static async Task<string> GetStringAsync(string officialUrl, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        byte[] payload = await GetBytesAsync(officialUrl, timeout, cancellationToken).ConfigureAwait(false);
        return System.Text.Encoding.UTF8.GetString(payload);
    }

    public static async Task<byte[]> GetBytesAsync(string officialUrl, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        _ = EnsureHttps(Resolve(officialUrl));
        IReadOnlyList<string> candidates = GetCandidateUrls(officialUrl);
        if (candidates.Count == 0)
        {
            // EnsureHttps 已校验主地址；这里仅用于兜底极端情况（候选全被过滤）。
            throw new InvalidOperationException($"获取下载内容失败（{officialUrl}）：没有可用的下载地址");
        }

        TimeSpan attemptTimeout = timeout ?? TimeSpan.FromSeconds(30);
        List<string> errors = [];
        foreach (string url in candidates)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    return await GetBytesOnceAsync(url, attemptTimeout, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception e)
                {
                    bool transient = e is OperationCanceledException ||
                        (e is HttpRequestException httpError && !httpError.StatusCode.HasValue);
                    if (!transient || attempt == 2)
                    {
                        errors.Add($"{url}: {e.Message}");
                        break;
                    }
                    await Task.Delay(TimeSpan.FromMilliseconds(200 * (attempt + 1)), cancellationToken).ConfigureAwait(false);
                }
            }
        }

        string detail = string.Join("；", errors);
        if (candidates.Count > 1)
        {
            throw new InvalidOperationException($"下载源均不可用（已尝试 {candidates.Count} 个地址）：{detail}");
        }
        throw new InvalidOperationException($"获取下载内容失败（{candidates[0]}）：{detail}");
    }

    public static Task<byte[]> GetBytesDirectAsync(
        string url,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        return GetBytesOnceAsync(EnsureHttps(url), timeout ?? TimeSpan.FromSeconds(30), cancellationToken);
    }

    private static async Task<byte[]> GetBytesOnceAsync(string url, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using CancellationTokenSource headerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        headerCts.CancelAfter(timeout);
        using HttpResponseMessage response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, headerCts.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        // 对齐 HMCL socket readTimeout：限制两次数据到达之间的空闲时间，而不是持续下载数据的总时长。
        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using MemoryStream buffer = new();
        byte[] chunk = new byte[64 * 1024];
        while (true)
        {
            using CancellationTokenSource readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            readCts.CancelAfter(timeout);
            int read = await stream.ReadAsync(chunk, readCts.Token).ConfigureAwait(false);
            if (read <= 0) break;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    public static async Task<int> MeasureLatencyAsync(DownloadSource source, CancellationToken cancellationToken = default)
    {
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
        long started = Environment.TickCount64;
        try
        {
            using HttpRequestMessage request = new(HttpMethod.Head, source.LauncherMeta);
            using HttpResponseMessage response = await Http.SendAsync(request, timeoutCts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return -1;
            long elapsed = Environment.TickCount64 - started;
            return elapsed < 1 ? 1 : (int)elapsed;
        }
        catch (Exception)
        {
            return -1;
        }
    }

    public static async Task<IReadOnlyList<SourceLatency>> MeasureLatenciesAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<DownloadSource> sources = DownloadSources.All;
        int[] latencies = await Task.WhenAll(sources.Select(source => MeasureLatencyAsync(source, cancellationToken))).ConfigureAwait(false);
        List<SourceLatency> results = new(sources.Count);
        for (int i = 0; i < sources.Count; i++)
        {
            results.Add(new SourceLatency(sources[i].Name, latencies[i]));
        }
        return results;
    }

    internal static string EnsureHttps(string url)
    {
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"下载地址不是有效的 HTTPS URL：{url}");
        }
        return url;
    }

    /// <summary>版本 JSON 里的 URL 可被篡改成任意 https 地址，仅靠 <see cref="EnsureHttps"/> 挡不住；允许列表含官方 / 内置源域与当前主源 / 回退源的主机。</summary>
    internal static void EnsureAllowedUrl(string url)
    {
        EnsureHttps(url);
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri is null ||
            string.IsNullOrWhiteSpace(uri.Host) || !_allowedHosts.Contains(uri.Host))
        {
            throw new InvalidOperationException($"下载地址主机不在允许列表：{url}");
        }
    }

    private static HashSet<string> BuildAllowedHosts(DownloadSource active, DownloadSource? fallback)
    {
        HashSet<string> hosts = new(StringComparer.OrdinalIgnoreCase);

        void AddEndpoint(string? endpoint)
        {
            if (string.IsNullOrWhiteSpace(endpoint)) return;
            if (Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? uri) && uri is not null &&
                !string.IsNullOrWhiteSpace(uri.Host))
            {
                hosts.Add(uri.Host);
            }
        }

        void AddSource(DownloadSource source)
        {
            AddEndpoint(source.LauncherMeta);
            AddEndpoint(source.Meta);
            AddEndpoint(source.Data);
            AddEndpoint(source.DataBase);
            AddEndpoint(source.FabricMeta);
            AddEndpoint(source.FabricMetaBase);
            AddEndpoint(source.Libraries);
            AddEndpoint(source.Resources);
            AddEndpoint(source.Maven);
        }

        foreach (DownloadSource source in DownloadSources.All) AddSource(source);
        AddSource(active);
        if (fallback is not null) AddSource(fallback);

        AddEndpoint(ApiEndpoints.MojangManifest);
        AddEndpoint(ApiEndpoints.MojangLauncherMeta);
        AddEndpoint("https://launcher.mojang.com");
        AddEndpoint(ApiEndpoints.MojangLibraries);
        AddEndpoint(ApiEndpoints.FabricMeta);
        AddEndpoint(ApiEndpoints.FabricMaven);
        AddEndpoint(ApiEndpoints.QuiltMeta);
        AddEndpoint(ApiEndpoints.QuiltMaven);
        AddEndpoint(ApiEndpoints.ForgeMaven);
        AddEndpoint(ApiEndpoints.ForgeFiles);
        AddEndpoint(ApiEndpoints.NeoForgeMaven);
        AddEndpoint(ApiEndpoints.LegacyFabricMeta);
        AddEndpoint(ApiEndpoints.LegacyFabricMaven);
        AddEndpoint("https://dl.liteloader.com");
        AddEndpoint("https://repo.mumfrey.com");
        AddEndpoint("https://repo.cleanroommc.com");
        AddEndpoint("https://maven.cleanroommc.com");
        AddEndpoint("https://maven.arcseekers.com");
        AddEndpoint(ApiEndpoints.BmclApi);
        AddEndpoint(ApiEndpoints.MavenCentral);
        AddEndpoint(ApiEndpoints.MavenCentralApache);
        AddEndpoint(ApiEndpoints.TencentMavenMirror);
        AddEndpoint(ApiEndpoints.AliyunMavenMirror);
        AddEndpoint(ApiEndpoints.GitHubApi);
        AddEndpoint(ApiEndpoints.ModrinthApi);
        AddEndpoint(ApiEndpoints.OptiFine);
        AddEndpoint(ApiEndpoints.GitHubReleasesApi);
        AddEndpoint(ApiEndpoints.GitHubReleasesPage);
        return hosts;
    }

    private static string ReplaceBaseUrl(string rawUrl, DownloadSource target)
    {
        string lower = rawUrl.ToLowerInvariant();
        if (lower.Contains("meta.quiltmc.org", StringComparison.Ordinal) || lower.Contains("maven.quiltmc.org", StringComparison.Ordinal))
        {
            return rawUrl;
        }
        if (lower.Contains("libraries.minecraft.net", StringComparison.Ordinal))
        {
            return rawUrl.Replace("https://libraries.minecraft.net", target.Libraries, StringComparison.Ordinal);
        }
        if (lower.Contains("resources.download.minecraft.net", StringComparison.Ordinal))
        {
            return rawUrl.Replace("https://resources.download.minecraft.net", target.Resources, StringComparison.Ordinal);
        }
        if (lower.Contains("dl.liteloader.com/versions/", StringComparison.Ordinal))
        {
            return ReplaceRepositoryRoot(rawUrl, "https://dl.liteloader.com/versions/", target.Maven);
        }
        if (lower.Contains("dl.liteloader.com/repo/", StringComparison.Ordinal))
        {
            return ReplaceRepositoryRoot(rawUrl, "https://dl.liteloader.com/repo/", target.Maven);
        }
        if (lower.Contains("repo.mumfrey.com/content/repositories/snapshots/", StringComparison.Ordinal))
        {
            return ReplaceRepositoryRoot(rawUrl, "https://repo.mumfrey.com/content/repositories/snapshots/", target.Maven);
        }
        // files.minecraftforge.net 是官网（promotions 等元数据），不是 Maven 镜像；
        // 只有 maven.minecraftforge.net 才走 BMCL 的 /maven 路径
        if (lower.Contains("maven.minecraftforge.net", StringComparison.Ordinal))
        {
            return rawUrl.Replace("https://maven.minecraftforge.net", target.Maven, StringComparison.Ordinal);
        }
        if (lower.Contains("maven.neoforged.net/releases/net/neoforged", StringComparison.Ordinal))
        {
            return rawUrl.Replace("https://maven.neoforged.net/releases/net/neoforged", target.Maven + "/net/neoforged", StringComparison.Ordinal);
        }
        if (lower.Contains("maven.neoforged.net", StringComparison.Ordinal))
        {
            return rawUrl.Replace("https://maven.neoforged.net", target.Maven, StringComparison.Ordinal);
        }
        if (lower.Contains("meta.fabricmc.net", StringComparison.Ordinal))
        {
            return rawUrl.Replace("https://meta.fabricmc.net", target.FabricMetaBase, StringComparison.Ordinal);
        }
        if (lower.Contains("maven.fabricmc.net", StringComparison.Ordinal))
        {
            return rawUrl.Replace("https://maven.fabricmc.net", target.Maven, StringComparison.Ordinal);
        }
        if (lower.Contains("piston-meta.mojang.com", StringComparison.Ordinal))
        {
            return rawUrl.Replace("https://piston-meta.mojang.com", target.Meta, StringComparison.Ordinal);
        }
        if (lower.StartsWith("https://launcher.mojang.com/v1/objects/", StringComparison.Ordinal))
        {
            const string legacyObjects = "https://launcher.mojang.com/v1/objects/";
            return target.DataBase.TrimEnd('/') + "/v1/objects/" + rawUrl[legacyObjects.Length..];
        }
        if (lower.Contains("launcher.mojang.com", StringComparison.Ordinal))
        {
            return rawUrl.Replace("https://launcher.mojang.com", target.Meta, StringComparison.Ordinal);
        }
        if (lower.Contains("piston-data.mojang.com", StringComparison.Ordinal))
        {
            return rawUrl.Replace("https://piston-data.mojang.com", target.DataBase, StringComparison.Ordinal);
        }
        if (lower.Contains("launchermeta.mojang.com", StringComparison.Ordinal))
        {
            return rawUrl.Replace("https://launchermeta.mojang.com", target.Meta, StringComparison.Ordinal);
        }
        return rawUrl;
    }

    internal static bool TryGetMavenCentralEquivalent(string url, string? relativePath, out string centralUrl)
    {
        const string forgeRoot = "https://maven.minecraftforge.net/";
        if (!url.StartsWith(forgeRoot, StringComparison.OrdinalIgnoreCase))
        {
            centralUrl = string.Empty;
            return false;
        }
        string relative = (relativePath ?? url[forgeRoot.Length..]).Replace('\\', '/').TrimStart('/');
        if (relative.StartsWith("net/minecraftforge/", StringComparison.OrdinalIgnoreCase) ||
            relative.StartsWith("cpw/mods/", StringComparison.OrdinalIgnoreCase) ||
            relative.StartsWith("org/spongepowered/", StringComparison.OrdinalIgnoreCase))
        {
            centralUrl = string.Empty;
            return false;
        }
        centralUrl = ApiEndpoints.MavenCentralApache + "/" + relative;
        return true;
    }

    private static string ReplaceRepositoryRoot(string rawUrl, string prefix, string targetMaven)
    {
        if (!rawUrl.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return rawUrl;
        return targetMaven.TrimEnd('/') + "/" + rawUrl[prefix.Length..];
    }
}

public sealed record SourceLatency(string Name, int LatencyMs)
{
    public bool Available => LatencyMs >= 0;
}

public static class DownloadPauseGate
{
    private static readonly PauseGate SharedGate = new();

    /// <summary>全局默认闸门：没显式传任务闸门的调用方仍然走它。</summary>
    internal static PauseGate Shared => SharedGate;

    public static event Action? StateChanged
    {
        add => SharedGate.StateChanged += value;
        remove => SharedGate.StateChanged -= value;
    }

    public static bool IsPaused => SharedGate.IsPaused;

    public static void Pause() => SharedGate.Pause();

    public static void Resume() => SharedGate.Resume();

    public static Task WaitAsync(CancellationToken cancellationToken = default)
        => SharedGate.WaitAsync(cancellationToken);
}

public static class DownloadSpeedLimiter
{
    private const int MinimumKbps = 1;
    private const int MaximumKbps = 1024 * 1024;

    private static readonly object Gate = new();
    private static long _rate;
    private static long _used;
    private static long _windowStart;

    public static int Kbps => (int)(Interlocked.Read(ref _rate) / 1024);

    public static void SetKbps(int kbps)
    {
        if (kbps < 0) kbps = 0;
        if (kbps > 0 && kbps < MinimumKbps) kbps = MinimumKbps;
        if (kbps > MaximumKbps) kbps = MaximumKbps;
        lock (Gate)
        {
            _rate = (long)kbps * 1024;
            _windowStart = 0;
            _used = 0;
        }
    }

    public static int PermitReadSize(int bufferSize)
    {
        long rate = Interlocked.Read(ref _rate);
        if (rate <= 0 || rate >= bufferSize) return bufferSize;
        if (rate < 8 * 1024) return 8 * 1024;
        return (int)rate;
    }

    public static async Task AcquireAsync(long bytes, CancellationToken cancellationToken = default)
    {
        long rate = Interlocked.Read(ref _rate);
        if (rate <= 0 || bytes <= 0) return;

        long delayMs;
        lock (Gate)
        {
            if (_rate <= 0) return;
            long now = Environment.TickCount64;
            if (_windowStart == 0 || now - _windowStart >= 1000)
            {
                _windowStart = now;
                _used = 0;
            }
            if (_used + bytes <= _rate)
            {
                _used += bytes;
                return;
            }
            _windowStart += 1000;
            if (_windowStart < now) _windowStart = now;
            _used = bytes;
            delayMs = _windowStart - now;
        }
        if (delayMs > 0)
        {
            await Task.Delay((int)Math.Min(delayMs, int.MaxValue), cancellationToken).ConfigureAwait(false);
        }
    }
}

public static class DownloadSettings
{
    public const int DefaultParallelDownloads = 32;
    public const int MinParallelDownloads = 1;
    public const int MaxParallelDownloads = 128;

    private static int _parallelDownloads = DefaultParallelDownloads;

    public static int ParallelDownloads
    {
        get => Volatile.Read(ref _parallelDownloads);
        set => Volatile.Write(ref _parallelDownloads, Math.Clamp(value, MinParallelDownloads, MaxParallelDownloads));
    }

    public static int SpeedLimitKbps
    {
        get => DownloadSpeedLimiter.Kbps;
        set => DownloadSpeedLimiter.SetKbps(value);
    }

    /// <summary>
    /// 元数据（版本清单 / 版本 JSON / 资源索引）磁盘缓存根目录；为空时由
    /// <see cref="Cache.DownloadMetadataCache.ResolveDefaultRoot"/> 选择默认位置（LocalApplicationData/Mofumofu/cache/meta）。
    /// </summary>
    public static string MetadataCacheDirectory { get; set; } = string.Empty;

    /// <summary>
    /// 是否启用内容寻址缓存（&lt;gameDir&gt;/cache/files）。默认开启；关闭后每次安装都从网络下载，
    /// 仅用于测试或排查缓存问题时。
    /// </summary>
    public static bool ContentAddressedCacheEnabled { get; set; } = true;
}

public sealed class MinecraftDownloadInfo
{
    [JsonPropertyName("url")] public string Url { get; set; } = string.Empty;
    [JsonPropertyName("sha1")] public string Sha1 { get; set; } = string.Empty;
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("path")] public string Path { get; set; } = string.Empty;
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
}

public sealed class MinecraftRuleOs
{
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("arch")] public string Arch { get; set; } = string.Empty;
    [JsonPropertyName("version")] public string Version { get; set; } = string.Empty;
}

public sealed class MinecraftRule
{
    [JsonPropertyName("action")] public string Action { get; set; } = string.Empty;
    [JsonPropertyName("os")] public MinecraftRuleOs? Os { get; set; }
    [JsonPropertyName("features")] public Dictionary<string, bool>? Features { get; set; }
}

public sealed class MinecraftLibraryDownloads
{
    [JsonPropertyName("artifact")] public MinecraftDownloadInfo? Artifact { get; set; }
    [JsonPropertyName("classifiers")] public Dictionary<string, MinecraftDownloadInfo>? Classifiers { get; set; }
}

public sealed class MinecraftLibraryExtract
{
    [JsonPropertyName("exclude")] public List<string>? Exclude { get; set; }
}

public sealed class MinecraftLibrary
{
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("url")] public string Url { get; set; } = string.Empty;
    [JsonPropertyName("sha1")] public string? Sha1 { get; set; }
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("natives")] public Dictionary<string, string>? Natives { get; set; }
    [JsonPropertyName("rules")] public List<MinecraftRule>? Rules { get; set; }
    [JsonPropertyName("downloads")] public MinecraftLibraryDownloads? Downloads { get; set; }
    [JsonPropertyName("extract")] public MinecraftLibraryExtract? Extract { get; set; }
}

public sealed class MinecraftDownloads
{
    [JsonPropertyName("client")] public MinecraftDownloadInfo? Client { get; set; }
    [JsonPropertyName("server")] public MinecraftDownloadInfo? Server { get; set; }
}

public sealed class MinecraftLoggingClient
{
    [JsonPropertyName("argument")] public string Argument { get; set; } = string.Empty;
    [JsonPropertyName("file")] public MinecraftDownloadInfo? File { get; set; }
    [JsonPropertyName("type")] public string Type { get; set; } = string.Empty;
}

public sealed class MinecraftLogging
{
    [JsonPropertyName("client")] public MinecraftLoggingClient? Client { get; set; }
}

public sealed class MinecraftVersionJson
{
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("inheritsFrom")] public string? InheritsFrom { get; set; }
    [JsonPropertyName("mainClass")] public string? MainClass { get; set; }
    [JsonPropertyName("assets")] public string? Assets { get; set; }
    [JsonPropertyName("minecraftArguments")] public string? MinecraftArguments { get; set; }
    [JsonPropertyName("jar")] public string? Jar { get; set; }
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("time")] public string? Time { get; set; }
    [JsonPropertyName("releaseTime")] public string? ReleaseTime { get; set; }
    [JsonPropertyName("libraries")] public List<MinecraftLibrary> Libraries { get; set; } = [];
    [JsonPropertyName("arguments")] public JsonElement? Arguments { get; set; }
    [JsonPropertyName("downloads")] public MinecraftDownloads? Downloads { get; set; }
    [JsonPropertyName("assetIndex")] public MinecraftDownloadInfo? AssetIndex { get; set; }
    [JsonPropertyName("logging")] public MinecraftLogging? Logging { get; set; }
    [JsonPropertyName("clientVersion")] public string? ClientVersion { get; set; }
}

public static class MinecraftRuleEvaluator
{
    public static Dictionary<string, bool> DefaultFeatures() => new() { ["has_custom_resolution"] = true };

    public static string OsName =>
        OperatingSystem.IsWindows() ? "windows" :
        OperatingSystem.IsMacOS() ? "osx" : "linux";

    public static string OsVersionDescription()
    {
        if (OperatingSystem.IsWindows())
        {
            return $"Windows {Environment.OSVersion.Version}";
        }
        return Environment.OSVersion.VersionString;
    }

    public static bool IsAllowed(IReadOnlyList<MinecraftRule>? rules, IReadOnlyDictionary<string, bool> features)
    {
        if (rules is null || rules.Count == 0) return true;

        bool allowed = false;
        foreach (MinecraftRule rule in rules)
        {
            if (rule.Features is not null)
            {
                bool match = true;
                foreach ((string key, bool value) in rule.Features)
                {
                    if (!features.TryGetValue(key, out bool actual) || actual != value)
                    {
                        match = false;
                        break;
                    }
                }
                if (!match) continue;
            }

            if (rule.Os is not null)
            {
                if (!string.IsNullOrEmpty(rule.Os.Name) && !string.Equals(rule.Os.Name, OsName, StringComparison.Ordinal))
                {
                    continue;
                }
                if (!string.IsNullOrEmpty(rule.Os.Arch))
                {
                    string wanted = rule.Os.Arch.Trim().ToLowerInvariant();
                    string actual = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture switch
                    {
                        System.Runtime.InteropServices.Architecture.X86 => "x86",
                        System.Runtime.InteropServices.Architecture.X64 => "x86_64",
                        System.Runtime.InteropServices.Architecture.Arm => "arm",
                        System.Runtime.InteropServices.Architecture.Arm64 => "aarch64",
                        _ => System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
                    };
                    if (!string.Equals(wanted, actual, StringComparison.Ordinal) &&
                        !(wanted == "x64" && actual == "x86_64") &&
                        !(wanted == "arm64" && actual == "aarch64"))
                    {
                        continue;
                    }
                }
                if (!string.IsNullOrEmpty(rule.Os.Version))
                {
                    try
                    {
                        if (!System.Text.RegularExpressions.Regex.IsMatch(OsVersionDescription(), rule.Os.Version)) continue;
                    }
                    catch (ArgumentException)
                    {
                        continue;
                    }
                }
            }

            if (rule.Action == "allow")
            {
                allowed = true;
            }
            else if (rule.Action == "disallow")
            {
                allowed = false;
            }
        }
        return allowed;
    }
}

public sealed record MinecraftInstallProgress(
    int StageIndex,
    string StageName,
    string Detail,
    long CompletedBytes,
    long TotalBytes,
    int CompletedFiles,
    int TotalFiles,
    double BytesPerSecond)
{
    public double Percentage
    {
        get
        {
            if (TotalBytes <= 0) return 0;
            double value = CompletedBytes * 100.0 / TotalBytes;
            return Math.Clamp(value, 0, 100);
        }
    }
}

public sealed record MinecraftSmallFileJob(
    string Name,
    string Url,
    string TargetPath,
    string? ExpectedSha1 = null,
    string? ExpectedSha512 = null,
    long ExpectedSize = 0);

public static class MinecraftFileHash
{
    public static bool IsSha1(string? value) => IsHexDigest(value, 40);

    public static bool IsHexDigest(string? value, int hexLength)
    {
        if (value is null || value.Length != hexLength) return false;
        foreach (char c in value)
        {
            if (!Uri.IsHexDigit(c)) return false;
        }
        return true;
    }

    public static async Task<string> ComputeSha1Async(string path, CancellationToken cancellationToken = default)
        => await ComputeAsync(path, SHA1.Create, cancellationToken).ConfigureAwait(false);

    public static async Task<string> ComputeSha512Async(string path, CancellationToken cancellationToken = default)
        => await ComputeAsync(path, SHA512.Create, cancellationToken).ConfigureAwait(false);

    private static async Task<string> ComputeAsync(string path, Func<HashAlgorithm> factory, CancellationToken cancellationToken)
    {
        await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, true);
        using HashAlgorithm algorithm = factory();
        byte[] hash = await algorithm.ComputeHashAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    public static async Task<bool> MatchesSha1Async(string path, string? expectedSha1, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(expectedSha1)) return true;
        if (!System.IO.File.Exists(path)) return false;
        try
        {
            string actual = await ComputeSha1Async(path, cancellationToken).ConfigureAwait(false);
            return string.Equals(actual, expectedSha1.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException)
        {
            return false;
        }
    }

    public static async Task<bool> MatchesSha512Async(string path, string? expectedSha512, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(expectedSha512)) return true;
        if (!System.IO.File.Exists(path)) return false;
        try
        {
            string actual = await ComputeSha512Async(path, cancellationToken).ConfigureAwait(false);
            return string.Equals(actual, expectedSha512.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException)
        {
            return false;
        }
    }
}

public sealed class MinecraftDownload
{
    public const int StageCount = 7;
    public const string LoggingConfigDirectory = "log_configs";

    private const int MaximumInheritanceDepth = 8;
    private const int DownloadBufferSize = 128 * 1024;
    private const string TemporarySuffix = ".mofu-download";
    private static readonly TimeSpan StallTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ProgressReportInterval = TimeSpan.FromMilliseconds(120);

    private static readonly string[] StageNames =
    [
        "获取版本元数据",
        "分析下载清单",
        "下载游戏客户端",
        "下载依赖库",
        "下载资源索引",
        "下载游戏资源",
        "完成校验与安装",
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly object ManifestGate = new();
    private static MinecraftManifest? _manifest;
    private static string _manifestUrl = string.Empty;

    private long _lastReportTicks;

    public MinecraftDownload(string minecraftDirectory = "")
    {
        MinecraftDirectory = NormalizeRoot(string.IsNullOrWhiteSpace(minecraftDirectory) ? DefaultMinecraftDirectory() : minecraftDirectory);
    }

    public string MinecraftDirectory { get; set; }

    private static string DefaultMinecraftDirectory() => Path.Combine(AppContext.BaseDirectory, ".minecraft");

    private static string NormalizeRoot(string directory)
    {
        string fullPath = Path.GetFullPath(directory.Trim());
        if (string.Equals(Path.GetFileName(fullPath), "versions", StringComparison.OrdinalIgnoreCase) &&
            Path.GetDirectoryName(fullPath) is { Length: > 0 } parent)
        {
            fullPath = parent;
        }
        return fullPath;
    }

    public static async Task<IReadOnlyList<MinecraftVersion>> GetVersionsAsync(CancellationToken cancellationToken = default)
    {
        var official = await GetManifest().GetVersionsAsync(cancellationToken).ConfigureAwait(false);
        return MergeSpecialVersions(official);
    }

    /// <summary>手动刷新版本目录：绕过内存与磁盘新鲜期发条件请求，失败仍由元数据缓存离线回退。</summary>
    public static async Task<IReadOnlyList<MinecraftVersion>> RefreshVersionsAsync(CancellationToken cancellationToken = default)
    {
        var official = await GetManifest().GetVersionsAsync(cancellationToken, forceRefresh: true).ConfigureAwait(false);
        return MergeSpecialVersions(official);
    }

    private static IReadOnlyList<MinecraftVersion> MergeSpecialVersions(IReadOnlyList<MinecraftVersion> official)
    {
        var seen = new HashSet<string>(
            official.Select(version => MinecraftSpecialVersions.NormalizeId(version.Id)),
            StringComparer.OrdinalIgnoreCase);
        var merged = new List<MinecraftVersion>(official.Count + MinecraftSpecialVersions.CombatVersions.Count);
        merged.AddRange(official);
        foreach (MinecraftVersion extra in MinecraftSpecialVersions.CombatVersions)
        {
            if (seen.Add(MinecraftSpecialVersions.NormalizeId(extra.Id))) merged.Add(extra);
        }
        return merged.OrderByDescending(version => version.ReleaseTime).ToList();
    }

    private static MinecraftManifest GetManifest()
    {
        string url = DownloadSourceProvider.Active.LauncherMeta;
        lock (ManifestGate)
        {
            if (_manifest is null || !string.Equals(_manifestUrl, url, StringComparison.OrdinalIgnoreCase))
            {
                _manifest = new MinecraftManifest(url);
                _manifestUrl = url;
            }
            return _manifest;
        }
    }

    /// <summary>测试用：清空进程内缓存的原版清单，避免不同测试的假 HTTP 响应互相污染。</summary>
    internal static void ResetManifestCacheForTests()
    {
        lock (ManifestGate)
        {
            _manifest = null;
            _manifestUrl = string.Empty;
        }
    }

    public static async Task<string?> FindVersionMetadataUrlAsync(string versionId, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<MinecraftVersion> versions = await GetVersionsAsync(cancellationToken).ConfigureAwait(false);
        string normalizedRequest = MinecraftSpecialVersions.NormalizeId(versionId);
        foreach (MinecraftVersion version in versions)
        {
            if (string.Equals(MinecraftSpecialVersions.NormalizeId(version.Id), normalizedRequest, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(version.Url))
            {
                return version.Url;
            }
        }
        return null;
    }

    public Task InstallAsync(MinecraftVersion version, IProgress<MinecraftInstallProgress>? progress = null, CancellationToken cancellationToken = default, PauseGate? pauseGate = null)
    {
        ArgumentNullException.ThrowIfNull(version);
        return InstallAsync(version.Id, version.Url, progress, cancellationToken, pauseGate);
    }

    public async Task InstallAsync(string versionId, string metadataUrl, IProgress<MinecraftInstallProgress>? progress = null, CancellationToken cancellationToken = default, PauseGate? pauseGate = null)
    {
        ValidateVersionId(versionId);
        if (string.IsNullOrWhiteSpace(metadataUrl)) throw new InvalidOperationException("metadataUrl 不能为空。");
        if (string.IsNullOrWhiteSpace(MinecraftDirectory)) throw new InvalidOperationException("minecraftDirectory 不能为空。");

        string versionsDirectory = Path.Combine(MinecraftDirectory, "versions");
        Directory.CreateDirectory(versionsDirectory);

        Report(progress, 1, StageNames[0], $"正在读取 Minecraft {versionId} 的版本描述", 0, 0, 0, 0, 0);
        byte[] metadataBytes = (await FetchVersionMetadataAsync(metadataUrl, cancellationToken).ConfigureAwait(false)).Content;
        await InstallFromMetadataBytesAsync(versionId, metadataBytes, progress, cancellationToken, pauseGate).ConfigureAwait(false);
    }

    public async Task InstallFromMetadataBytesAsync(string versionId, byte[] metadataBytes, IProgress<MinecraftInstallProgress>? progress = null, CancellationToken cancellationToken = default, PauseGate? pauseGate = null)
    {
        ValidateVersionId(versionId);
        Directory.CreateDirectory(Path.Combine(MinecraftDirectory, "versions"));

        MinecraftVersionJson metadata = ParseVersionJson(metadataBytes, versionId);
        string versionDirectory = Path.Combine(MinecraftDirectory, "versions", versionId);
        Directory.CreateDirectory(versionDirectory);

        bool merged = !string.IsNullOrWhiteSpace(metadata.InheritsFrom);
        byte[] versionJsonBytes = metadataBytes;
        if (merged)
        {
            Report(progress, 1, StageNames[0], "正在合并继承的版本配置", 0, 0, 0, 0, 0);
            List<(string Id, MinecraftVersionJson Json)> chain = await LoadVersionChainAsync(versionId, metadata, cancellationToken).ConfigureAwait(false);
            metadata = await MergeVersionChainAsync(versionId, chain, cancellationToken).ConfigureAwait(false);
            versionJsonBytes = JsonSerializer.SerializeToUtf8Bytes(metadata, JsonOptions);
        }

        Directory.CreateDirectory(Path.Combine(MinecraftDirectory, "versions"));
        Report(progress, 2, StageNames[1], "正在整理客户端、依赖库与资源索引", 0, 0, 0, 0, 0);

        List<MinecraftDownloadFile> clientFiles = CreateClientPlan(metadata, versionId, versionDirectory);
        List<MinecraftDownloadFile> libraryFiles = CreateLibraryPlan(metadata);
        MinecraftDownloadFile? assetIndexFile = CreateAssetIndexPlan(metadata);
        MinecraftDownloadFile? loggingFile = CreateLoggingPlan(metadata);

        long started = Environment.TickCount64;
        InstallCounters counters = new();
        foreach (MinecraftDownloadFile file in clientFiles) counters.AddTotalBytes(Math.Max(0, file.Size));
        foreach (MinecraftDownloadFile file in libraryFiles) counters.AddTotalBytes(Math.Max(0, file.Size));
        counters.AddTotalFiles(clientFiles.Count + libraryFiles.Count);
        if (assetIndexFile is not null)
        {
            counters.AddTotalBytes(Math.Max(0, assetIndexFile.Size));
            counters.AddTotalFiles(1);
        }
        if (loggingFile is not null)
        {
            counters.AddTotalBytes(Math.Max(0, loggingFile.Size));
            counters.AddTotalFiles(1);
        }

        await DownloadStageAsync(3, StageNames[2], clientFiles, progress, counters, started, cancellationToken, pauseGate).ConfigureAwait(false);
        await DownloadStageAsync(4, StageNames[3], libraryFiles, progress, counters, started, cancellationToken, pauseGate).ConfigureAwait(false);

        if (assetIndexFile is not null)
        {
            // 资源索引是元数据：优先走带磁盘缓存 / ETag 304 / 离线回退的元数据通道预取；失败再退回常规下载阶段。
            await TryPrefetchAssetIndexAsync(assetIndexFile, cancellationToken).ConfigureAwait(false);
            await DownloadStageAsync(5, StageNames[4], [assetIndexFile], progress, counters, started, cancellationToken, pauseGate).ConfigureAwait(false);
        }
        if (loggingFile is not null)
        {
            await DownloadStageAsync(5, "下载日志配置", [loggingFile], progress, counters, started, cancellationToken, pauseGate).ConfigureAwait(false);
        }

        List<MinecraftDownloadFile> assetFiles = assetIndexFile is null
            ? []
            : await CreateAssetPlanAsync(assetIndexFile.TargetPath, cancellationToken).ConfigureAwait(false);
        foreach (MinecraftDownloadFile file in assetFiles) counters.AddTotalBytes(Math.Max(0, file.Size));
        counters.AddTotalFiles(assetFiles.Count);
        await DownloadStageAsync(6, StageNames[5], assetFiles, progress, counters, started, cancellationToken, pauseGate).ConfigureAwait(false);

        int extracted = await ExtractNativesAsync(versionId, metadata, cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        Report(progress, 7, StageNames[6], extracted > 0 ? $"正在写入版本描述（natives × {extracted}）" : "正在写入版本描述并完成安装",
            counters.CompletedBytes, counters.TotalBytes, (int)counters.CompletedFiles, (int)counters.TotalFiles,
            counters.WindowBytesPerSecond());

        await WriteAllBytesAtomicallyAsync(Path.Combine(versionDirectory, versionId + ".json"), versionJsonBytes, cancellationToken).ConfigureAwait(false);

        // 写完版本描述后再按清单做一次最终自检：下载中被截断/被并发改写时，安装必须以失败收场，
        // 不能「看起来装完了」却在启动阶段才发现缺文件。
        List<MinecraftDownloadFile> installedFiles = [.. clientFiles, .. libraryFiles];
        if (assetIndexFile is not null) installedFiles.Add(assetIndexFile);
        if (loggingFile is not null) installedFiles.Add(loggingFile);
        installedFiles.AddRange(assetFiles);
        await VerifyInstalledFilesAsync(installedFiles, cancellationToken).ConfigureAwait(false);

        Report(progress, 7, StageNames[6], $"Minecraft {versionId} 已安装完成",
            counters.TotalBytes, counters.TotalBytes, (int)counters.TotalFiles, (int)counters.TotalFiles,
            counters.WindowBytesPerSecond());
    }

    public Task<int> VerifyAndRepairAsync(string versionId, bool hasCustomResolution = true, IProgress<string>? status = null, CancellationToken cancellationToken = default)
    {
        return new MinecraftGameFileVerifier(this).VerifyAndRepairAsync(versionId, hasCustomResolution, status, cancellationToken);
    }

    /// <summary>按清单逐一核对启动必需文件的大小与 SHA-1，返回缺失或校验失败的路径。</summary>
    public async Task<IReadOnlyList<string>> FindMissingOrInvalidInstallationFilesAsync(
        string versionId,
        bool hasCustomResolution = true,
        string? clientJarVersionId = null,
        CancellationToken cancellationToken = default)
    {
        ValidateVersionId(versionId);
        MinecraftVersionJson metadata = await LoadVersionJsonAsync(versionId, cancellationToken).ConfigureAwait(false);
        Dictionary<string, bool> features = MinecraftRuleEvaluator.DefaultFeatures();
        features["has_custom_resolution"] = hasCustomResolution;

        string jarId = clientJarVersionId?.Trim() ?? string.Empty;
        if (jarId.Length == 0)
        {
            try
            {
                jarId = (await new MofuCore.Launch.VersionLoader()
                    .LoadAsync(MinecraftDirectory, versionId, cancellationToken).ConfigureAwait(false)).ClientJarVersionId;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // 继承链不可解析时退回当前版本的 jar；后续的 EnsureVersionChainJsonAsync 会先修复配置。
            }
        }
        if (string.IsNullOrWhiteSpace(jarId)) jarId = metadata.Jar ?? versionId;

        List<string> invalid = [];
        foreach (LibraryDownloadPlan plan in new LibraryResolver().ResolveDownloads(metadata.Libraries, features))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string target = ResolveRelativePath(MinecraftDirectoryLibraries, plan.RelativePath);
            if (await IsExistingLaunchFileValidAsync(target, plan.Size, plan.Sha1, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            // 旧式本地 artifact 可能只有 path 与 sha1 而没有 url；本地文件有效时无需下载。
            // 缺下载地址且文件无效时由 RepairMissingLaunchFilesAsync 给出明确报错。
            invalid.Add(target);
        }

        MinecraftDownloadInfo? client = metadata.Downloads?.Client;
        if (client is not null && !string.IsNullOrWhiteSpace(client.Url))
        {
            string clientPath = ResolveRelativePath(Path.Combine(MinecraftDirectory, "versions", jarId), jarId + ".jar");
            if (!await IsExistingLaunchFileValidAsync(clientPath, client.Size, client.Sha1, cancellationToken).ConfigureAwait(false))
            {
                invalid.Add(clientPath);
            }
        }

        MinecraftDownloadFile? assetIndex = CreateAssetIndexPlan(metadata);
        bool indexValid = false;
        if (assetIndex is not null)
        {
            indexValid = await IsExistingLaunchFileValidAsync(
                assetIndex.TargetPath, assetIndex.Size, assetIndex.Sha1, cancellationToken).ConfigureAwait(false);
            if (!indexValid) invalid.Add(assetIndex.TargetPath);
        }

        MinecraftDownloadFile? logging = CreateLoggingPlan(metadata);
        if (logging is not null &&
            !await IsExistingLaunchFileValidAsync(logging.TargetPath, logging.Size, logging.Sha1, cancellationToken).ConfigureAwait(false))
        {
            invalid.Add(logging.TargetPath);
        }

        if (assetIndex is not null && indexValid)
        {
            List<MinecraftDownloadFile> assets = await CreateAssetPlanAsync(assetIndex.TargetPath, cancellationToken).ConfigureAwait(false);
            foreach (MinecraftDownloadFile asset in assets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!await IsExistingLaunchFileValidAsync(asset.TargetPath, asset.Size, asset.Sha1, cancellationToken).ConfigureAwait(false))
                {
                    invalid.Add(asset.TargetPath);
                }
            }
        }

        return invalid;
    }

    private static async Task VerifyInstalledFilesAsync(List<MinecraftDownloadFile> files, CancellationToken cancellationToken)
    {
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        List<string> invalid = [];
        foreach (MinecraftDownloadFile file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!seen.Add(file.TargetPath)) continue;
            if (!await IsExistingFileValidAsync(file, cancellationToken).ConfigureAwait(false))
            {
                invalid.Add(file.DisplayName);
            }
        }

        if (invalid.Count > 0)
        {
            throw new InvalidOperationException(
                $"安装完成后文件自检未通过（{invalid.Count}/{files.Count} 个文件）：{string.Join("、", invalid.Take(6))}");
        }
    }

    /// <summary>补全启动必需的文件：依赖库与客户端 JAR、资源索引、日志配置与资源对象；不改写已有版本配置。</summary>
    public async Task<int> RepairMissingLaunchFilesAsync(
        string versionId,
        string clientJarVersionId,
        IReadOnlyDictionary<string, bool> features,
        IProgress<string>? status = null,
        CancellationToken cancellationToken = default)
    {
        ValidateVersionId(versionId);
        ValidateVersionId(clientJarVersionId);
        cancellationToken.ThrowIfCancellationRequested();

        MinecraftVersionJson metadata = await LoadVersionJsonAsync(versionId, cancellationToken).ConfigureAwait(false);
        List<MinecraftSmallFileJob> jobs = [];
        HashSet<string> planned = new(StringComparer.OrdinalIgnoreCase);
        string librariesRoot = MinecraftDirectoryLibraries;

        foreach (LibraryDownloadPlan plan in new LibraryResolver().ResolveDownloads(metadata.Libraries, features))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(plan.RelativePath)) continue;
            string target = ResolveRelativePath(librariesRoot, plan.RelativePath);
            if (!planned.Add(target) ||
                await IsExistingLaunchFileValidAsync(target, plan.Size, plan.Sha1, cancellationToken).ConfigureAwait(false)) continue;
            if (string.IsNullOrWhiteSpace(plan.Url))
            {
                throw new InvalidOperationException($"缺失的依赖库没有下载地址，无法补全：{plan.RelativePath}");
            }

            jobs.Add(new MinecraftSmallFileJob(
                plan.Native ? "原生依赖库" : Path.GetFileName(target),
                plan.Url,
                target,
                string.IsNullOrWhiteSpace(plan.Sha1) ? null : plan.Sha1,
                null,
                plan.Size));
        }

        MinecraftDownloadInfo? client = metadata.Downloads?.Client;
        if (client is not null && !string.IsNullOrWhiteSpace(client.Url))
        {
            string clientPath = Path.Combine(
                MinecraftDirectory, "versions", clientJarVersionId, clientJarVersionId + ".jar");
            if (planned.Add(clientPath) &&
                !await IsExistingLaunchFileValidAsync(clientPath, client.Size, client.Sha1, cancellationToken).ConfigureAwait(false))
            {
                jobs.Add(new MinecraftSmallFileJob(
                    "Minecraft 客户端",
                    client.Url,
                    clientPath,
                    string.IsNullOrWhiteSpace(client.Sha1) ? null : client.Sha1,
                    null,
                    client.Size));
            }
        }

        // 资源索引与日志配置也是启动易缺失项：以前只补 libraries + client，缺 index 时安装阶段会直接失败。
        MinecraftDownloadFile? assetIndexFile = CreateAssetIndexPlan(metadata);
        MinecraftDownloadFile? loggingFile = CreateLoggingPlan(metadata);
        foreach (MinecraftDownloadFile? extra in new[] { assetIndexFile, loggingFile })
        {
            if (extra is null || string.IsNullOrWhiteSpace(extra.Url) || string.IsNullOrWhiteSpace(extra.TargetPath)) continue;
            if (!planned.Add(extra.TargetPath)) continue;
            if (await IsExistingLaunchFileValidAsync(extra.TargetPath, extra.Size, extra.Sha1, cancellationToken).ConfigureAwait(false)) continue;
            jobs.Add(CreateSmallFileJob(extra));
        }

        int repaired = await DownloadRepairJobsAsync(jobs, "依赖文件", status, cancellationToken).ConfigureAwait(false);
        if (assetIndexFile is not null && File.Exists(assetIndexFile.TargetPath))
        {
            List<MinecraftDownloadFile> assetFiles = await CreateAssetPlanAsync(assetIndexFile.TargetPath, cancellationToken).ConfigureAwait(false);
            List<MinecraftSmallFileJob> assetJobs = [];
            HashSet<string> assetTargets = new(StringComparer.OrdinalIgnoreCase);
            foreach (MinecraftDownloadFile file in assetFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!assetTargets.Add(file.TargetPath)) continue;
                if (await IsExistingLaunchFileValidAsync(file.TargetPath, file.Size, file.Sha1, cancellationToken).ConfigureAwait(false)) continue;
                assetJobs.Add(CreateSmallFileJob(file));
            }
            repaired += await DownloadRepairJobsAsync(assetJobs, "资源文件", status, cancellationToken).ConfigureAwait(false);
        }

        return repaired;
    }

    private static MinecraftSmallFileJob CreateSmallFileJob(MinecraftDownloadFile file) => new(
        file.DisplayName,
        file.Url,
        file.TargetPath,
        string.IsNullOrWhiteSpace(file.Sha1) ? null : file.Sha1,
        null,
        file.Size);

    private async Task<int> DownloadRepairJobsAsync(
        List<MinecraftSmallFileJob> jobs,
        string kind,
        IProgress<string>? status,
        CancellationToken cancellationToken)
    {
        if (jobs.Count == 0) return 0;

        status?.Report($"正在补全 {jobs.Count} 个缺失的{kind}…");
        int workers = Math.Clamp(DownloadSettings.ParallelDownloads, 1, jobs.Count);
        Exception?[] errors = await DownloadSmallFilesAsync(
            jobs, workers, null, cancellationToken).ConfigureAwait(false);
        if (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        List<string> failureMessages = [];
        foreach (Exception? error in errors)
        {
            if (error is null) continue;
            failureMessages.Add(error.InnerException is { } inner
                ? $"{error.Message}（{inner.Message}）"
                : error.Message);
        }
        if (failureMessages.Count > 0)
        {
            throw new InvalidOperationException(
                $"{kind}补全失败（{failureMessages.Count}/{jobs.Count}）：{string.Join("；", failureMessages.Take(3))}");
        }

        status?.Report($"已补全 {jobs.Count} 个缺失的{kind}。");
        return jobs.Count;
    }

    private static async Task<bool> IsExistingLaunchFileValidAsync(
        string path,
        long expectedSize,
        string? expectedSha1,
        CancellationToken cancellationToken)
    {
        FileInfo info = new(path);
        if (!info.Exists || info.Length == 0) return false;
        if (expectedSize > 0 && info.Length != expectedSize) return false;
        if (!string.IsNullOrWhiteSpace(expectedSha1) &&
            !await MinecraftFileHash.MatchesSha1Async(path, expectedSha1, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }
        return true;
    }

    public async Task<MinecraftVersionJson> LoadVersionJsonAsync(string versionId, CancellationToken cancellationToken = default)
    {
        ValidateVersionId(versionId);
        List<(string Id, MinecraftVersionJson Json)> chain = await LoadVersionChainAsync(versionId, null, cancellationToken).ConfigureAwait(false);
        return chain.Count == 1 ? chain[0].Json : await MergeVersionChainAsync(versionId, chain, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 沿继承链逐级确认 versions/&lt;id&gt;/&lt;id&gt;.json 存在；缺失时从官方版本清单补回。
    /// 必须早于 VersionLoader.LoadAsync 调用，否则缺失的父版本 JSON 会让加载直接失败，补全阶段根本进不去。
    /// </summary>
    public async Task<int> EnsureVersionChainJsonAsync(
        string versionId,
        IProgress<string>? status = null,
        CancellationToken cancellationToken = default)
    {
        ValidateVersionId(versionId);
        cancellationToken.ThrowIfCancellationRequested();

        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);
        string? currentId = versionId;
        int restored = 0;
        while (!string.IsNullOrWhiteSpace(currentId))
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidateVersionId(currentId);
            if (!visited.Add(currentId)) throw new InvalidOperationException($"版本继承出现循环：{currentId}");
            if (visited.Count > MaximumInheritanceDepth) throw new InvalidOperationException("版本继承层级过深。");

            string localPath = Path.Combine(MinecraftDirectory, "versions", currentId, currentId + ".json");
            MinecraftVersionJson json;
            if (File.Exists(localPath))
            {
                byte[] localBytes = await File.ReadAllBytesAsync(localPath, cancellationToken).ConfigureAwait(false);
                json = ParseVersionJson(localBytes, currentId);
            }
            else
            {
                string? url = await FindVersionMetadataUrlAsync(currentId, cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(url))
                {
                    throw new InvalidOperationException($"找不到版本配置：{localPath}");
                }

                status?.Report($"正在补全缺失的版本配置：{currentId}.json…");
                byte[] payload = (await FetchVersionMetadataAsync(url, cancellationToken).ConfigureAwait(false)).Content;
                json = ParseVersionJson(payload, currentId);
                Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
                await WriteAllBytesAtomicallyAsync(localPath, payload, cancellationToken).ConfigureAwait(false);
                restored++;
                status?.Report($"已补全版本配置：{currentId}.json");
            }

            currentId = json.InheritsFrom;
        }

        return restored;
    }

    public async Task<int> ExtractNativesAsync(string versionId, MinecraftVersionJson? metadata = null, CancellationToken cancellationToken = default)
    {
        ValidateVersionId(versionId);
        metadata ??= await LoadVersionJsonAsync(versionId, cancellationToken).ConfigureAwait(false);

        string nativesDirectory = Path.Combine(MinecraftDirectory, "versions", versionId, "natives");
        if (Directory.Exists(nativesDirectory))
        {
            Directory.Delete(nativesDirectory, true);
        }
        Directory.CreateDirectory(nativesDirectory);

        IReadOnlyDictionary<string, bool> features = MinecraftRuleEvaluator.DefaultFeatures();
        int extracted = 0;
        foreach (MinecraftLibrary library in metadata.Libraries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!MinecraftRuleEvaluator.IsAllowed(library.Rules, features)) continue;
            if (library.Natives is null) continue;
            if (!library.Natives.TryGetValue(MinecraftRuleEvaluator.OsName, out string? rawClassifier)) continue;

            string classifier = ExpandArchPlaceholder(rawClassifier);
            string? relativePath = null;
            if (library.Downloads?.Classifiers is not null && library.Downloads.Classifiers.TryGetValue(classifier, out MinecraftDownloadInfo? native))
            {
                relativePath = native.Path;
            }
            relativePath ??= CreateNativeMavenPath(library.Name, classifier);
            if (string.IsNullOrWhiteSpace(relativePath)) continue;

            string jarPath = ResolveRelativePath(Path.Combine(MinecraftDirectory, "libraries"), relativePath);
            if (!File.Exists(jarPath))
            {
                throw new InvalidOperationException($"原生依赖库文件缺失，无法解压：{relativePath}");
            }

            string[] excludes = library.Extract?.Exclude?.Select(NormalizeArchivePath).ToArray() ?? [];
            extracted += await ExtractNativeArchiveAsync(jarPath, nativesDirectory, excludes, cancellationToken).ConfigureAwait(false);
        }
        return extracted;
    }

    public static async Task DownloadFileToPathAsync(
        string url,
        string targetPath,
        string? expectedSha1 = null,
        long expectedSize = 0,
        IProgress<long>? bytesProgress = null,
        CancellationToken cancellationToken = default,
        PauseGate? pauseGate = null)
    {
        if (string.IsNullOrWhiteSpace(url)) throw new InvalidOperationException("下载地址不能为空。");
        if (string.IsNullOrWhiteSpace(targetPath)) throw new InvalidOperationException("下载目标路径不能为空。");

        MinecraftDownloadFile file = new()
        {
            Url = url,
            TargetPath = Path.GetFullPath(targetPath),
            Sha1 = expectedSha1,
            Size = expectedSize,
            DisplayName = Path.GetFileName(targetPath),
        };
        long downloaded = 0;
        await DownloadOneFileAsync(file, bytes =>
        {
            long current = Interlocked.Add(ref downloaded, bytes);
            bytesProgress?.Report(current);
        }, null, cancellationToken, pauseGate).ConfigureAwait(false);
    }

    public static async Task<Exception?[]> DownloadSmallFilesAsync(
        IReadOnlyList<MinecraftSmallFileJob> jobs,
        int workers = 0,
        Action<int, long, long>? onFileProgress = null,
        CancellationToken cancellationToken = default,
        PauseGate? pauseGate = null)
    {
        Exception?[] errors = new Exception?[jobs.Count];
        if (jobs.Count == 0) return errors;
        if (workers < 1) workers = DownloadSettings.ParallelDownloads;

        using SemaphoreSlim semaphore = new(workers, workers);
        List<Task> tasks = new(jobs.Count);
        for (int index = 0; index < jobs.Count; index++)
        {
            int captured = index;
            if (cancellationToken.IsCancellationRequested)
            {
                errors[captured] = new OperationCanceledException(cancellationToken);
                continue;
            }
            tasks.Add(Task.Run(async () =>
            {
                try
                {
                    await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    errors[captured] = new OperationCanceledException(cancellationToken);
                    return;
                }
                try
                {
                    MinecraftSmallFileJob job = jobs[captured];
                    MinecraftDownloadFile file = new()
                    {
                        Url = job.Url,
                        TargetPath = Path.GetFullPath(job.TargetPath),
                        Sha1 = job.ExpectedSha1,
                        Size = job.ExpectedSize,
                        DisplayName = job.Name,
                    };
                    await DownloadOneFileAsync(file, _ => { }, null, cancellationToken, pauseGate).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(job.ExpectedSha512) &&
                        !await MinecraftFileHash.MatchesSha512Async(file.TargetPath, job.ExpectedSha512, cancellationToken).ConfigureAwait(false))
                    {
                        File.Delete(file.TargetPath);
                        throw new InvalidOperationException($"文件 SHA-512 校验失败：{job.Name}");
                    }
                }
                catch (Exception e)
                {
                    errors[captured] = e;
                }
                finally
                {
                    semaphore.Release();
                }
            }, cancellationToken));
        }
        await Task.WhenAll(tasks).ConfigureAwait(false);
        return errors;
    }

    private static List<MinecraftDownloadFile> CreateClientPlan(MinecraftVersionJson metadata, string versionId, string versionDirectory)
    {
        MinecraftDownloadInfo? client = metadata.Downloads?.Client;
        if (client is null || string.IsNullOrWhiteSpace(client.Url)) return [];
        return
        [
            new MinecraftDownloadFile
            {
                Url = client.Url,
                TargetPath = Path.Combine(versionDirectory, versionId + ".jar"),
                Sha1 = client.Sha1,
                Size = client.Size,
                DisplayName = "客户端文件",
            },
        ];
    }

    private List<MinecraftDownloadFile> CreateLibraryPlan(MinecraftVersionJson metadata)
    {
        Dictionary<string, MinecraftDownloadFile> result = new(StringComparer.OrdinalIgnoreCase);
        List<string> order = [];
        IReadOnlyDictionary<string, bool> features = MinecraftRuleEvaluator.DefaultFeatures();

        // 依赖库的下载地址与目标路径统一由 LibraryResolver 补全，启动侧共用同一套坐标解析。
        foreach (LibraryDownloadPlan plan in new LibraryResolver().ResolveDownloads(metadata.Libraries, features))
        {
            if (string.IsNullOrWhiteSpace(plan.Url))
            {
                throw new InvalidOperationException($"依赖库缺少下载地址：{plan.RelativePath}");
            }

            string target = ResolveRelativePath(MinecraftDirectoryLibraries, plan.RelativePath);
            SetPlan(result, order, target, new MinecraftDownloadFile
            {
                Url = plan.Url,
                TargetPath = target,
                Sha1 = plan.Sha1 ?? string.Empty,
                Size = plan.Size,
                DisplayName = plan.Native
                    ? "原生依赖库"
                    : Path.GetFileName(target) is { Length: > 0 } name ? name : plan.DisplayName,
            });
        }

        List<MinecraftDownloadFile> files = new(result.Count);
        foreach (string key in order) files.Add(result[key]);
        return files;
    }

    private string MinecraftDirectoryLibraries => Path.Combine(MinecraftDirectory, "libraries");

    private static void SetPlan(Dictionary<string, MinecraftDownloadFile> result, List<string> order, string key, MinecraftDownloadFile file)
    {
        string mapKey = key.Replace('\\', '/').ToLowerInvariant();
        if (!result.ContainsKey(mapKey)) order.Add(mapKey);
        result[mapKey] = file;
    }

    private MinecraftDownloadFile? CreateAssetIndexPlan(MinecraftVersionJson metadata)
    {
        MinecraftDownloadInfo? assetIndex = metadata.AssetIndex;
        if (assetIndex is null) return null;

        string id = string.IsNullOrWhiteSpace(assetIndex.Id) ? metadata.Assets ?? string.Empty : assetIndex.Id;
        if (string.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("资源索引缺少 ID。");
        if (string.IsNullOrWhiteSpace(assetIndex.Url)) throw new InvalidOperationException("资源索引缺少下载地址。");

        string target = ResolveRelativePath(Path.Combine(MinecraftDirectory, "assets", "indexes"), id + ".json");
        return new MinecraftDownloadFile
        {
            Url = assetIndex.Url,
            TargetPath = target,
            Sha1 = assetIndex.Sha1,
            Size = assetIndex.Size,
            DisplayName = "资源索引",
        };
    }

    private MinecraftDownloadFile? CreateLoggingPlan(MinecraftVersionJson metadata)
    {
        MinecraftDownloadInfo? file = metadata.Logging?.Client?.File;
        if (file is null) return null;
        if (string.IsNullOrWhiteSpace(file.Id)) throw new InvalidOperationException("日志配置缺少 ID。");
        if (string.IsNullOrWhiteSpace(file.Url)) throw new InvalidOperationException("日志配置缺少下载地址。");
        return new MinecraftDownloadFile
        {
            Url = file.Url,
            TargetPath = ResolveLoggingConfigPath(MinecraftDirectory, file.Id),
            Sha1 = file.Sha1?.Trim(),
            Size = file.Size,
            DisplayName = file.Id,
        };
    }

    private async Task<List<MinecraftDownloadFile>> CreateAssetPlanAsync(string assetIndexPath, CancellationToken cancellationToken)
    {
        List<MinecraftDownloadFile> files = [];
        await using FileStream stream = new(assetIndexPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, true);
        using JsonDocument document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!document.RootElement.TryGetProperty("objects", out JsonElement objects) || objects.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("资源索引缺少 objects。");
        }

        Dictionary<string, MinecraftDownloadFile> result = new(StringComparer.OrdinalIgnoreCase);
        List<string> order = [];
        foreach (JsonProperty property in objects.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!property.Value.TryGetProperty("hash", out JsonElement hashElement))
                throw new InvalidOperationException($"资源索引对象缺少 hash：{property.Name}");
            string hash = hashElement.GetString() ?? string.Empty;
            if (!MinecraftFileHash.IsSha1(hash))
                throw new InvalidOperationException($"资源索引对象的 hash 无效：{property.Name}");
            // 旧版资源索引允许对象只带 hash（HMCL AssetObject 同样按 SHA-1 校验）：
            // 此时 size 记为 0（未知），下载/复用/自检阶段只做 SHA-1 校验、不比对长度。
            // 若显式给了 size，则仍要求是非负整数并保持精确长度校验。
            long size = 0;
            if (property.Value.TryGetProperty("size", out JsonElement sizeElement) &&
                sizeElement.ValueKind != JsonValueKind.Null)
            {
                if (!sizeElement.TryGetInt64(out size) || size < 0)
                {
                    throw new InvalidOperationException($"资源索引对象的 size 无效：{property.Name}");
                }
            }
            string relativePath = Path.Combine(hash[..2], hash);
            string target = ResolveRelativePath(Path.Combine(MinecraftDirectory, "assets", "objects"), relativePath);
            SetPlan(result, order, target, new MinecraftDownloadFile
            {
                Url = $"https://resources.download.minecraft.net/{hash[..2]}/{hash}",
                TargetPath = target,
                Sha1 = hash,
                Size = size,
                DisplayName = property.Name,
            });
        }
        foreach (string key in order) files.Add(result[key]);
        return files;
    }

    private static readonly TimeSpan VersionMetadataFreshFor = TimeSpan.FromHours(6);
    private static readonly TimeSpan VersionMetadataMaxStale = TimeSpan.FromDays(90);
    private static readonly TimeSpan VersionMetadataAttemptTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan AssetIndexMetadataFreshFor = TimeSpan.FromHours(12);
    private static readonly TimeSpan AssetIndexMetadataMaxStale = TimeSpan.FromDays(90);
    private static readonly TimeSpan AssetIndexMetadataAttemptTimeout = TimeSpan.FromSeconds(20);

    /// <summary>最近一次版本 JSON 获取的来源（网络 / 磁盘缓存 / 304 续期 / 离线回退）。</summary>
    public MetadataFetchResult? LastVersionMetadata { get; private set; }

    private string MetadataCacheRoot => Path.Combine(MinecraftDirectory, "cache", "meta");

    private async Task<MetadataFetchResult> FetchVersionMetadataAsync(string metadataUrl, CancellationToken cancellationToken)
    {
        IReadOnlyList<string> candidates = DownloadSourceProvider.GetCandidateUrls(metadataUrl);
        if (candidates.Count == 0)
        {
            byte[] fallback = await DownloadSourceProvider.GetBytesAsync(metadataUrl, null, cancellationToken).ConfigureAwait(false);
            MetadataFetchResult direct = new(fallback, MetadataCacheStatus.Network, DateTimeOffset.UtcNow, null, null, metadataUrl);
            LastVersionMetadata = direct;
            return direct;
        }

        try
        {
            MetadataFetchResult result = await DownloadMetadataCache.FetchAsync(candidates, new MetadataCacheOptions
            {
                FreshFor = VersionMetadataFreshFor,
                AttemptTimeout = VersionMetadataAttemptTimeout,
                MaxStale = VersionMetadataMaxStale,
                Validator = LooksLikeVersionJson,
            }, MetadataCacheRoot, cancellationToken).ConfigureAwait(false);
            LastVersionMetadata = result;
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (InvalidOperationException e)
        {
            throw new InvalidOperationException($"获取版本描述失败（{metadataUrl}）：{e.Message}", e);
        }
    }

    private static bool LooksLikeVersionJson(byte[] payload)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(payload);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            JsonElement root = doc.RootElement;
            return root.TryGetProperty("mainClass", out _) ||
                   root.TryGetProperty("libraries", out _) ||
                   root.TryGetProperty("assetIndex", out _) ||
                   root.TryGetProperty("inheritsFrom", out _) ||
                   (root.TryGetProperty("id", out JsonElement id) && id.ValueKind == JsonValueKind.String);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool LooksLikeAssetIndex(byte[] payload)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(payload);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty("objects", out JsonElement objects) &&
                   objects.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task TryPrefetchAssetIndexAsync(MinecraftDownloadFile assetIndexFile, CancellationToken cancellationToken)
    {
        if (!MinecraftFileHash.IsSha1(assetIndexFile.Sha1)) return;
        IReadOnlyList<string> candidates = DownloadSourceProvider.GetCandidateUrls(assetIndexFile.Url);
        if (candidates.Count == 0) return;

        try
        {
            MetadataFetchResult result = await DownloadMetadataCache.FetchAsync(candidates, new MetadataCacheOptions
            {
                FreshFor = AssetIndexMetadataFreshFor,
                AttemptTimeout = AssetIndexMetadataAttemptTimeout,
                MaxStale = AssetIndexMetadataMaxStale,
                Validator = LooksLikeAssetIndex,
            }, MetadataCacheRoot, cancellationToken).ConfigureAwait(false);
            byte[] payload = result.Content;
            if (payload.Length == 0) return;
            if (assetIndexFile.Size > 0 && payload.Length != assetIndexFile.Size) return;
            string actual = Convert.ToHexStringLower(SHA1.HashData(payload));
            if (!string.Equals(actual, assetIndexFile.Sha1!.Trim(), StringComparison.OrdinalIgnoreCase)) return;
            string? directory = Path.GetDirectoryName(assetIndexFile.TargetPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            await WriteAllBytesAtomicallyAsync(assetIndexFile.TargetPath, payload, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // 预取失败（离线且无缓存 / 校验不符）时退回常规下载阶段，由它给出最终错误。
        }
    }

    private async Task DownloadStageAsync(
        int stageIndex,
        string stageName,
        List<MinecraftDownloadFile> files,
        IProgress<MinecraftInstallProgress>? progress,
        InstallCounters counters,
        long started,
        CancellationToken cancellationToken,
        PauseGate? pauseGate)
    {
        if (files.Count == 0)
        {
            Report(progress, stageIndex, stageName, "此阶段没有需要下载的文件",
                counters.CompletedBytes, counters.TotalBytes, (int)counters.CompletedFiles, (int)counters.TotalFiles,
                counters.WindowBytesPerSecond());
            return;
        }

        int workers = Math.Clamp(DownloadSettings.ParallelDownloads, 1, Math.Max(1, files.Count));
        using SemaphoreSlim semaphore = new(workers, workers);
        int activeFiles = 0;
        Exception? firstError = null;
        List<Task> tasks = new(files.Count);

        foreach (MinecraftDownloadFile file in files)
        {
            MinecraftDownloadFile captured = file;
            tasks.Add(Task.Run(async () =>
            {
                await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    int active = Interlocked.Increment(ref activeFiles);
                    long reused = await DownloadOneFileAsync(captured, counters.AddProgressBytes, () =>
                    {
                        ReportThrottled(progress, stageIndex, stageName, captured, active, counters, started);
                    }, cancellationToken, pauseGate, MinecraftDirectory).ConfigureAwait(false);
                    if (reused > 0) counters.AddCompleted(reused);
                    counters.IncrementCompletedFiles();
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception e)
                {
                    Interlocked.CompareExchange(ref firstError, e, null);
                }
                finally
                {
                    Interlocked.Decrement(ref activeFiles);
                    semaphore.Release();
                }
            }, cancellationToken));
        }

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }

        if (firstError is not null) throw new InvalidOperationException(firstError.Message, firstError);
        Report(progress, stageIndex, stageName, stageName + "完成",
            counters.CompletedBytes, counters.TotalBytes, (int)counters.CompletedFiles, (int)counters.TotalFiles,
            counters.WindowBytesPerSecond());
    }

    private void ReportThrottled(
        IProgress<MinecraftInstallProgress>? progress,
        int stageIndex,
        string stageName,
        MinecraftDownloadFile file,
        int activeFileCount,
        InstallCounters counters,
        long started)
    {
        long now = Environment.TickCount64;
        long previous = Interlocked.Read(ref _lastReportTicks);
        if (now - previous < (long)ProgressReportInterval.TotalMilliseconds ||
            Interlocked.CompareExchange(ref _lastReportTicks, now, previous) != previous)
        {
            return;
        }
        Report(progress, stageIndex, stageName, $"正在处理 {activeFileCount} 个文件 · {file.DisplayName}",
            counters.CompletedBytes, counters.TotalBytes, (int)counters.CompletedFiles, (int)counters.TotalFiles,
            counters.WindowBytesPerSecond());
    }

    private static async Task<long> DownloadOneFileAsync(
        MinecraftDownloadFile file,
        Action<long> addProgressBytes,
        Action? reportProgress,
        CancellationToken cancellationToken,
        PauseGate? pauseGate,
        string? cacheGameDirectory = null)
    {
        if (await IsExistingFileValidAsync(file, cancellationToken).ConfigureAwait(false))
        {
            if (file.Size > 0) return file.Size;
            FileInfo info = new(file.TargetPath);
            return info.Exists ? info.Length : 0;
        }

        // 内容寻址缓存命中：目标文件缺失/损坏但 <gameDir>/cache/files 里已有校验过的同哈希文件时直接本地复制，零网络。
        if (cacheGameDirectory is not null &&
            DownloadSettings.ContentAddressedCacheEnabled &&
            ContentAddressedCache.IsSupportedHash(file.Sha1))
        {
            try
            {
                ContentAddressedCache cache = ContentAddressedCache.ForGameDirectory(cacheGameDirectory);
                if (cache.TryCopyTo(file.Sha1, file.TargetPath) &&
                    await IsExistingFileValidAsync(file, cancellationToken).ConfigureAwait(false))
                {
                    if (file.Size > 0) return file.Size;
                    FileInfo cachedInfo = new(file.TargetPath);
                    return cachedInfo.Exists ? cachedInfo.Length : 0;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // 缓存只是加速层：命中失败继续走网络下载。
            }
        }

        string directory = Path.GetDirectoryName(file.TargetPath) ?? string.Empty;
        if (directory.Length > 0) Directory.CreateDirectory(directory);
        string temporaryPath = file.TargetPath + TemporarySuffix;

        List<string> urls = [.. DownloadSourceProvider.GetCandidateUrls(file.Url)];
        if (urls.Count == 0)
        {
            urls.Add(DownloadSourceProvider.Resolve(file.Url));
        }

        Exception? lastError = null;
        for (var urlIndex = 0; urlIndex < urls.Count; urlIndex++)
        {
            string url = urls[urlIndex];
            if (urlIndex > 0)
            {
                // 换源后旧镜像留下的半成品不再可信，整份清掉重来
                DeleteIfExists(temporaryPath);
                DeleteSegmentParts(temporaryPath);
            }

            for (int attempt = 0; attempt < 2; attempt++)
            {
                long attemptBytes = 0;
                bool stalled = false;
                using CancellationTokenSource attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                using StallWatchdog watchdog = new(() =>
                {
                    stalled = true;
                    attemptCts.Cancel();
                }, StallTimeout, () => (pauseGate ?? DownloadPauseGate.Shared).IsPaused);

                try
                {
                    // 下载字节既计入本次尝试的 attemptBytes，也计入全局 counters；
                    // 失败时按同一个 attemptBytes 从全局扣回，保证增减同源、不会停滞或变负。
                    await DownloadToTemporaryAsync(url, temporaryPath, file.Size, bytes =>
                    {
                        Interlocked.Add(ref attemptBytes, bytes);
                        addProgressBytes(bytes);
                    }, reportProgress, watchdog, attemptCts.Token, pauseGate, file.Sha1).ConfigureAwait(false);
                    watchdog.Touch();
                    await ValidateTemporaryFileAsync(file, temporaryPath, cancellationToken).ConfigureAwait(false);
                    if (cacheGameDirectory is not null &&
                        DownloadSettings.ContentAddressedCacheEnabled &&
                        ContentAddressedCache.IsSupportedHash(file.Sha1))
                    {
                        try
                        {
                            // 校验通过后写入内容寻址缓存，后续安装 / 修复可直接本地命中。
                            ContentAddressedCache.ForGameDirectory(cacheGameDirectory).TryStoreFile(temporaryPath, file.Sha1);
                        }
                        catch
                        {
                            // 缓存写入失败不影响本次安装。
                        }
                    }
                    File.Move(temporaryPath, file.TargetPath, true);
                    return 0;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // 用户主动取消：半成品不再需要，清掉。
                    // 暂停不会取消令牌、意外退出不会走到这里，这两种情况临时文件会保留以便断点续传。
                    DeleteIfExists(temporaryPath);
                    DeleteSegmentParts(temporaryPath);
                    throw;
                }
                catch (Exception e)
                {
                    if (Interlocked.Read(ref attemptBytes) > 0) addProgressBytes(-Interlocked.Read(ref attemptBytes));
                    lastError = stalled
                        ? new InvalidOperationException($"下载连接停滞（{StallTimeout.TotalSeconds:0} 秒无进度）：{file.DisplayName}", e)
                        : e;

                    // 校验失败 / 断点与远端不一致：半成品不可信，清掉重下；
                    // 网络类错误保留半成品，下一次尝试直接从断点继续。
                    if (e is RangeMismatchException or TemporaryFileInvalidException)
                    {
                        DeleteIfExists(temporaryPath);
                        DeleteSegmentParts(temporaryPath);
                    }

                    if (e is RangeMismatchException) continue;
                }
            }
        }

        throw new InvalidOperationException($"下载失败：{file.DisplayName}", lastError);
    }

    private static async Task DownloadToTemporaryAsync(
        string url,
        string temporaryPath,
        long expectedSize,
        Action<long> addProgressBytes,
        Action? reportProgress,
        StallWatchdog watchdog,
        CancellationToken cancellationToken,
        PauseGate? pauseGate,
        string? expectedSha1 = null)
    {
        // 版本 JSON 里的地址先做主机白名单校验，防止被篡改成任意 https 主机；
        // 镜像源替换后的主机已在允许列表内，官方 / BMCLAPI / 自定义镜像回退均保持可用。
        DownloadSourceProvider.EnsureAllowedUrl(url);

        // 所有大小统一走高速下载器：>=8MiB 自动多连接分段（4 路，64MiB 以上 8 路），
        // 小文件与已有单连接半成品回退单连接断点续传；限速、暂停与进度由下载器统一处理。
        int segments = expectedSize >= 64L * 1024 * 1024 ? 8 : 4;
        await FastDownloader.DownloadFileAsync(
            new FastDownloadItem(url, temporaryPath, expectedSize, expectedSha1),
            segments: segments,
            onBytes: bytes =>
            {
                watchdog.Touch();
                if (bytes > 0) watchdog.AddBytes(bytes);
                addProgressBytes(bytes);
                reportProgress?.Invoke();
            },
            cancellationToken,
            pauseGate).ConfigureAwait(false);
    }

    private static bool HasSegmentParts(string temporaryPath)
    {
        for (var i = 0; i < 8; i++)
        {
            if (File.Exists(temporaryPath + $".part{i}")) return true;
        }

        return false;
    }

    private static void DeleteSegmentParts(string temporaryPath)
    {
        for (var i = 0; i < 8; i++) DeleteIfExists(temporaryPath + $".part{i}");
        FastDownloader.DeleteResumeArtifacts(temporaryPath);
    }

    private static async Task<bool> IsExistingFileValidAsync(MinecraftDownloadFile file, CancellationToken cancellationToken)
    {
        FileInfo info = new(file.TargetPath);
        if (!info.Exists) return false;
        if (file.Size > 0 && info.Length != file.Size) return false;
        if (file.Size == 0 && string.IsNullOrWhiteSpace(file.Sha1) && info.Length == 0) return false;
        return await MinecraftFileHash.MatchesSha1Async(file.TargetPath, file.Sha1, cancellationToken).ConfigureAwait(false);
    }

    private static async Task ValidateTemporaryFileAsync(MinecraftDownloadFile file, string temporaryPath, CancellationToken cancellationToken)
    {
        if (!await MinecraftFileHash.MatchesSha1Async(temporaryPath, file.Sha1, cancellationToken).ConfigureAwait(false))
        {
            throw new TemporaryFileInvalidException($"下载文件校验失败：{file.DisplayName}");
        }
        FileInfo info = new(temporaryPath);
        if (file.Size > 0 && info.Length != file.Size)
        {
            throw new TemporaryFileInvalidException($"下载文件大小不匹配：{file.DisplayName}");
        }
        if (string.IsNullOrWhiteSpace(file.Sha1) && file.Size == 0 && info.Length == 0)
        {
            throw new TemporaryFileInvalidException($"下载文件为空：{file.DisplayName}");
        }
    }

    private async Task<List<(string Id, MinecraftVersionJson Json)>> LoadVersionChainAsync(string versionId, MinecraftVersionJson? leafJson, CancellationToken cancellationToken)
    {
        List<(string Id, MinecraftVersionJson Json)> chain = [];
        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);
        string? currentId = versionId;
        MinecraftVersionJson? pendingLeaf = leafJson;

        while (!string.IsNullOrWhiteSpace(currentId))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!visited.Add(currentId)) throw new InvalidOperationException($"版本继承出现循环：{currentId}");
            if (chain.Count >= MaximumInheritanceDepth) throw new InvalidOperationException("版本继承层级过深。");

            MinecraftVersionJson json = pendingLeaf ?? await LoadVersionJsonOneAsync(currentId, cancellationToken).ConfigureAwait(false);
            pendingLeaf = null;
            chain.Add((currentId, json));
            currentId = json.InheritsFrom;
        }
        return chain;
    }

    private async Task<MinecraftVersionJson> LoadVersionJsonOneAsync(string versionId, CancellationToken cancellationToken)
    {
        string localPath = Path.Combine(MinecraftDirectory, "versions", versionId, versionId + ".json");
        if (File.Exists(localPath))
        {
            byte[] bytes = await File.ReadAllBytesAsync(localPath, cancellationToken).ConfigureAwait(false);
            return ParseVersionJson(bytes, versionId);
        }

        string? url = await FindVersionMetadataUrlAsync(versionId, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new InvalidOperationException($"找不到版本配置：{localPath}");
        }
        byte[] payload = (await FetchVersionMetadataAsync(url, cancellationToken).ConfigureAwait(false)).Content;
        return ParseVersionJson(payload, versionId);
    }

    private async Task<MinecraftVersionJson> MergeVersionChainAsync(
        string versionId,
        List<(string Id, MinecraftVersionJson Json)> chain,
        CancellationToken cancellationToken)
    {
        MinecraftVersionJson merged = new() { Id = versionId, Libraries = [] };
        Dictionary<string, int> libraryIndexes = new(StringComparer.OrdinalIgnoreCase);
        string? declaredId = null;

        // chain 为「实例 → 父」，倒序合并使子级覆盖父级
        for (int i = chain.Count - 1; i >= 0; i--)
        {
            MinecraftVersionJson current = chain[i].Json;
            if (!string.IsNullOrWhiteSpace(current.Id)) declaredId = current.Id;
            merged.InheritsFrom = null;
            merged.MainClass = current.MainClass ?? merged.MainClass;
            merged.Assets = current.Assets ?? merged.Assets;
            merged.MinecraftArguments = current.MinecraftArguments ?? merged.MinecraftArguments;
            merged.Jar = current.Jar ?? merged.Jar;
            merged.Type = current.Type ?? merged.Type;
            merged.Time = current.Time ?? merged.Time;
            merged.ReleaseTime = current.ReleaseTime ?? merged.ReleaseTime;
            merged.ClientVersion = current.ClientVersion ?? merged.ClientVersion;
            // 继承链的参数必须按「父 → 子」拼接，而不是子级整体覆盖：
            // 加载器（Fabric/Forge 等）的版本 JSON 只声明自己追加的 game/jvm 参数，
            // 若覆盖父级会丢掉原版的 -cp ${classpath}、--username 等关键启动参数。
            merged.Arguments = MergeArguments(merged.Arguments, current.Arguments);
            if (current.AssetIndex is not null) merged.AssetIndex = current.AssetIndex;
            if (current.Logging is not null) merged.Logging = current.Logging;
            if (current.Downloads?.Client is not null)
            {
                merged.Downloads = new MinecraftDownloads { Client = current.Downloads.Client, Server = merged.Downloads?.Server };
            }
            else if (merged.Downloads is null && current.Downloads is not null)
            {
                merged.Downloads = current.Downloads;
            }

            foreach (MinecraftLibrary library in current.Libraries)
            {
                string key = LibraryCoordinateKey(library.Name);
                if (libraryIndexes.TryGetValue(key, out int existingIndex))
                {
                    merged.Libraries[existingIndex] = library;
                }
                else
                {
                    libraryIndexes[key] = merged.Libraries.Count;
                    merged.Libraries.Add(library);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(declaredId)) merged.Id = declaredId;
        if (merged.Downloads?.Client is null && !string.IsNullOrWhiteSpace(merged.Jar) &&
            !string.Equals(merged.Jar, versionId, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                MinecraftVersionJson jarProvider = await LoadVersionJsonOneAsync(merged.Jar, cancellationToken).ConfigureAwait(false);
                if (jarProvider.Downloads?.Client is not null)
                {
                    merged.Downloads = new MinecraftDownloads { Client = jarProvider.Downloads.Client, Server = merged.Downloads?.Server };
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                throw new InvalidOperationException($"无法解析客户端 JAR 来源版本 {merged.Jar}：{e.Message}", e);
            }
        }
        return merged;
    }

    private static JsonElement? MergeArguments(JsonElement? parent, JsonElement? child)
    {
        if (child is null || child.Value.ValueKind == JsonValueKind.Null) return parent;
        if (parent is null || parent.Value.ValueKind == JsonValueKind.Null) return child.Value.Clone();
        JsonElement parentValue = parent.Value;
        JsonElement childValue = child.Value;
        if (parentValue.ValueKind == JsonValueKind.Object && childValue.ValueKind == JsonValueKind.Object)
        {
            return MergeArgumentObjects(parentValue, childValue);
        }
        // 非标准形态（例如直接给数组）：无法按 jvm/game 合并，保持子级覆盖语义。
        return childValue.Clone();
    }

    private static JsonElement MergeArgumentObjects(JsonElement parent, JsonElement child)
    {
        Dictionary<string, JsonElement> properties = new(StringComparer.Ordinal);
        List<string> order = [];

        foreach (JsonProperty property in parent.EnumerateObject())
        {
            if (!properties.ContainsKey(property.Name)) order.Add(property.Name);
            properties[property.Name] = property.Value.Clone();
        }

        foreach (JsonProperty property in child.EnumerateObject())
        {
            if (properties.TryGetValue(property.Name, out JsonElement existing) &&
                existing.ValueKind == JsonValueKind.Array &&
                property.Value.ValueKind == JsonValueKind.Array)
            {
                // game / jvm 等数组属性：父级条目在前，子级条目追加在后。
                properties[property.Name] = ConcatJsonArrays(existing, property.Value);
            }
            else
            {
                if (!properties.ContainsKey(property.Name)) order.Add(property.Name);
                properties[property.Name] = property.Value.Clone();
            }
        }

        using MemoryStream stream = new();
        using (Utf8JsonWriter writer = new(stream))
        {
            writer.WriteStartObject();
            foreach (string name in order)
            {
                writer.WritePropertyName(name);
                properties[name].WriteTo(writer);
            }
            writer.WriteEndObject();
        }

        using JsonDocument document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.Clone();
    }

    private static JsonElement ConcatJsonArrays(JsonElement first, JsonElement second)
    {
        using MemoryStream stream = new();
        using (Utf8JsonWriter writer = new(stream))
        {
            writer.WriteStartArray();
            foreach (JsonElement element in first.EnumerateArray()) element.WriteTo(writer);
            foreach (JsonElement element in second.EnumerateArray()) element.WriteTo(writer);
            writer.WriteEndArray();
        }

        using JsonDocument document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.Clone();
    }

    private static string LibraryCoordinateKey(string? coordinate)
    {
        if (string.IsNullOrWhiteSpace(coordinate)) return string.Empty;
        string name = coordinate;
        string extension = string.Empty;
        int at = name.IndexOf('@');
        if (at >= 0)
        {
            extension = name[at..];
            name = name[..at];
        }
        string[] parts = name.Split(':');
        if (parts.Length < 3) return name.ToLowerInvariant();
        string classifier = parts.Length >= 4 ? parts[3] : string.Empty;
        return (parts[0] + ":" + parts[1] + ":" + classifier + extension).ToLowerInvariant();
    }

    private static async Task<int> ExtractNativeArchiveAsync(string jarPath, string destinationRoot, string[] excludes, CancellationToken cancellationToken)
    {
        int extracted = 0;
        await using FileStream stream = new(jarPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, true);
        using ZipArchive archive = new(stream, ZipArchiveMode.Read);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')) continue;
            string entryPath = NormalizeArchivePath(entry.FullName);
            if (entryPath.StartsWith("META-INF/", StringComparison.OrdinalIgnoreCase)) continue;
            bool excluded = false;
            foreach (string prefix in excludes)
            {
                if (entryPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || string.Equals(entryPath, prefix, StringComparison.OrdinalIgnoreCase))
                {
                    excluded = true;
                    break;
                }
            }
            if (excluded) continue;

            string target = ResolveRelativePath(destinationRoot, entryPath);
            string? directory = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            await using Stream source = entry.Open();
            await using FileStream destination = new(target, FileMode.Create, FileAccess.Write, FileShare.None);
            await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
            extracted++;
        }
        return extracted;
    }

    private static string NormalizeArchivePath(string path) => path.Replace('\\', '/').TrimStart('/');

    /// <summary>
    /// 校验版本 ID 只能作为 versions/ 下的单个文件夹名使用：拒绝空值、路径分隔符、交叉平台非法字符、
    /// 结尾点与 Windows 保留设备名（CON / NUL / COM1 / CON.txt 等，与 <c>VersionLoader.ValidateVersionId</c> 同口径）。
    /// </summary>
    public static void ValidateVersionId(string versionId)
    {
        if (string.IsNullOrWhiteSpace(versionId)) throw new InvalidOperationException("版本 ID 不能为空。");
        if (IsUnsafePathSegment(versionId))
        {
            throw new InvalidOperationException($"版本 ID 包含不安全字符：{versionId}");
        }
    }

    /// <summary>拒绝路径分隔符 / .. / 非法文件名字符 / Windows 保留设备名，杜绝越出 assets/log_configs 写文件（Zip Slip 式的远端清单注入）。</summary>
    public static string ResolveLoggingConfigPath(string minecraftDirectory, string id)
    {
        if (IsUnsafePathSegment(id))
        {
            throw new InvalidOperationException($"日志配置 ID 包含不安全字符：{id}");
        }
        return Path.Combine(minecraftDirectory, "assets", LoggingConfigDirectory, id);
    }

    private static bool IsUnsafePathSegment(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value is "." or "..") return true;
        if (value.IndexOfAny(['/', '\\', '<', '>', ':', '"', '|', '?', '*']) >= 0) return true;
        if (value.EndsWith('.')) return true;
        if (value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return true;
        return IsWindowsReservedDeviceName(value);
    }

    /// <summary>CON/PRN/AUX/NUL/COM1-9/LPT1-9 在 Windows 上任意扩展名都指向设备（如 CON.txt），不能当文件或目录名。</summary>
    private static bool IsWindowsReservedDeviceName(string name)
    {
        int dot = name.IndexOf('.');
        string stem = (dot >= 0 ? name[..dot] : name).TrimEnd(' ');
        if (stem.Length == 0) return false;
        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("NUL", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return stem.Length == 4 &&
               (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
               stem[3] is >= '1' and <= '9';
    }

    /// <summary>Maven 坐标 → 文件系统相对路径（支持 @extension 后缀）。</summary>
    public static string CreateMavenPath(string coordinate)
    {
        if (string.IsNullOrWhiteSpace(coordinate)) return string.Empty;

        string extension = "jar";
        string name = coordinate;
        int at = coordinate.IndexOf('@');
        if (at >= 0)
        {
            extension = coordinate[(at + 1)..];
            name = coordinate[..at];
        }

        string[] parts = name.Split(':');
        if (parts.Length is < 3 or > 4) return string.Empty;
        foreach (string part in parts)
        {
            if (string.IsNullOrWhiteSpace(part)) return string.Empty;
        }

        string groupPath = parts[0].Replace('.', Path.DirectorySeparatorChar);
        string classifier = parts.Length == 4 ? "-" + parts[3] : string.Empty;
        return Path.Combine(groupPath, parts[1], parts[2], $"{parts[1]}-{parts[2]}{classifier}.{extension}");
    }

    public static string CreateNativeMavenPath(string coordinate, string classifier)
    {
        if (string.IsNullOrWhiteSpace(coordinate) || string.IsNullOrWhiteSpace(classifier)) return string.Empty;
        string[] parts = coordinate.Split(':');
        if (parts.Length is < 3 or > 4) return string.Empty;
        foreach (string part in parts)
        {
            if (string.IsNullOrWhiteSpace(part)) return string.Empty;
        }
        return Path.Combine(parts[0].Replace('.', Path.DirectorySeparatorChar), parts[1], parts[2], $"{parts[1]}-{parts[2]}-{classifier}.jar");
    }

    private static string ExpandArchPlaceholder(string classifier)
    {
        string arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture is
            System.Runtime.InteropServices.Architecture.X64 or System.Runtime.InteropServices.Architecture.Arm64 ? "64" : "32";
        return classifier.Replace("${arch}", arch, StringComparison.Ordinal);
    }

    private static string InferMavenRepository(string coordinate)
    {
        if (string.IsNullOrWhiteSpace(coordinate)) return "https://libraries.minecraft.net/";
        string lower = coordinate.ToLowerInvariant();
        if (lower.StartsWith("net.neoforged", StringComparison.Ordinal)) return "https://maven.neoforged.net/releases/";
        if (lower.StartsWith("net.minecraft", StringComparison.Ordinal) && lower.EndsWith(":srg", StringComparison.Ordinal))
        {
            return "https://maven.neoforged.net/releases/";
        }
        if (lower.StartsWith("net.minecraftforge", StringComparison.Ordinal)) return "https://maven.minecraftforge.net/";
        if (lower.StartsWith("cpw.mods", StringComparison.Ordinal)) return "https://maven.minecraftforge.net/";
        if (lower.StartsWith("net.fabricmc", StringComparison.Ordinal)) return "https://maven.fabricmc.net/";
        if (lower.StartsWith("org.quiltmc", StringComparison.Ordinal)) return "https://maven.quiltmc.org/";
        if (lower.StartsWith("io.github.llamalad7", StringComparison.Ordinal)) return "https://maven.neoforged.net/releases/";
        return "https://libraries.minecraft.net/";
    }

    private static string ResolveRelativePath(string root, string relativePath)
    {
        string normalizedRoot = Path.GetFullPath(root);
        string target = Path.GetFullPath(Path.Combine(normalizedRoot, relativePath));
        if (!string.Equals(target, normalizedRoot, StringComparison.OrdinalIgnoreCase) &&
            !target.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"下载路径超出 Minecraft 目录：{relativePath}");
        }
        return target;
    }

    private static MinecraftVersionJson ParseVersionJson(byte[] bytes, string versionId)
    {
        try
        {
            return JsonSerializer.Deserialize<MinecraftVersionJson>(bytes, JsonOptions)
                   ?? throw new InvalidOperationException($"版本 {versionId} 的 JSON 为空。");
        }
        catch (JsonException e)
        {
            throw new InvalidOperationException($"版本 {versionId} 的 JSON 解析失败：{e.Message}", e);
        }
    }

    private static async Task WriteAllBytesAtomicallyAsync(string path, byte[] data, CancellationToken cancellationToken)
    {
        string temporaryPath = path + TemporarySuffix;
        try
        {
            await File.WriteAllBytesAsync(temporaryPath, data, cancellationToken).ConfigureAwait(false);
            File.Move(temporaryPath, path, true);
        }
        finally
        {
            DeleteIfExists(temporaryPath);
        }
    }

    private static void DeleteIfExists(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException)
        {
        }
    }

    private static void Report(
        IProgress<MinecraftInstallProgress>? progress,
        int stageIndex,
        string stageName,
        string detail,
        long completedBytes,
        long totalBytes,
        int completedFiles,
        int totalFiles,
        double bytesPerSecond)
    {
        progress?.Report(new MinecraftInstallProgress(stageIndex, stageName, detail, completedBytes, totalBytes, completedFiles, totalFiles, bytesPerSecond));
    }

    private sealed class MinecraftDownloadFile
    {
        public string Url { get; init; } = string.Empty;
        public string TargetPath { get; init; } = string.Empty;
        public string? Sha1 { get; init; }
        public long Size { get; init; }
        public string DisplayName { get; init; } = string.Empty;
    }

    private sealed class InstallCounters
    {
        private long _completedBytes;
        private long _networkBytes;
        private long _completedFiles;
        private long _totalBytes;
        private long _totalFiles;
        private long _windowBytes;
        private long _windowStartTicks;
        private double _smoothedBytesPerSecond;

        public long CompletedBytes => Interlocked.Read(ref _completedBytes);
        public long NetworkBytes => Interlocked.Read(ref _networkBytes);
        public long CompletedFiles => Interlocked.Read(ref _completedFiles);
        public long TotalBytes => Interlocked.Read(ref _totalBytes);
        public long TotalFiles => Interlocked.Read(ref _totalFiles);

        public void AddProgressBytes(long value)
        {
            Interlocked.Add(ref _networkBytes, value);
            Interlocked.Add(ref _completedBytes, value);
            Interlocked.Add(ref _windowBytes, value);
        }

        public void AddCompleted(long value) => Interlocked.Add(ref _completedBytes, value);
        public void IncrementCompletedFiles() => Interlocked.Increment(ref _completedFiles);
        public void AddTotalBytes(long value) => Interlocked.Add(ref _totalBytes, value);
        public void AddTotalFiles(int value) => Interlocked.Add(ref _totalFiles, value);

        /// <summary>瞬时值而非全程平均才能看出限流后的恢复；只允许进度报告路径调用（ReportThrottled 已用 CAS 串行化）。</summary>
        public double WindowBytesPerSecond()
        {
            long now = Environment.TickCount64;
            long windowBytes = Interlocked.Exchange(ref _windowBytes, 0);
            long windowStart = Interlocked.CompareExchange(ref _windowStartTicks, 0, 0);
            if (windowStart == 0)
            {
                Interlocked.CompareExchange(ref _windowStartTicks, now, 0);
                return _smoothedBytesPerSecond;
            }

            double seconds = (now - windowStart) / 1000.0;
            Interlocked.Exchange(ref _windowStartTicks, now);
            double instant = seconds > 0.05 ? windowBytes / seconds : 0;
            double alpha = Math.Clamp(seconds / 1.5, 0, 1);
            _smoothedBytesPerSecond += alpha * (instant - _smoothedBytesPerSecond);
            return _smoothedBytesPerSecond;
        }
    }
}

internal sealed class StallWatchdog : IDisposable
{
    // 涓流判定：镜像限速后连接不会完全断流，而是每 1-2 分钟吐一小口数据，
    // 每次 Touch 都会重置零字节超时，任务便无限爬行。低于该速率视为停滞。
    private const long TrickleWindowMs = 60_000;
    private const long TrickleMinimumBytes = 64 * 1024;

    private readonly Action _onStall;
    private readonly TimeSpan _timeout;
    private readonly Func<bool> _isPaused;
    private readonly Timer _timer;
    private long _lastActivityTicks;
    private long _windowBytes;
    private long _windowStartTicks;
    private int _disposed;

    public StallWatchdog(Action onStall, TimeSpan timeout, Func<bool>? isPaused = null)
    {
        _onStall = onStall;
        _timeout = timeout;
        _isPaused = isPaused ?? (() => DownloadPauseGate.IsPaused);
        _lastActivityTicks = Environment.TickCount64;
        _windowStartTicks = _lastActivityTicks;
        _timer = new Timer(_ => CheckStall(), null, 15_000, 15_000);
    }

    public void Touch() => Interlocked.Exchange(ref _lastActivityTicks, Environment.TickCount64);

    public void AddBytes(long delta) => Interlocked.Add(ref _windowBytes, delta);

    private void CheckStall()
    {
        if (Volatile.Read(ref _disposed) != 0 || _isPaused())
        {
            // 暂停期间没有字节是正常的：把停滞与涓流的计时基准顺延到恢复之后，避免恢复即误判
            long pausedAt = Environment.TickCount64;
            Interlocked.Exchange(ref _lastActivityTicks, pausedAt);
            Interlocked.Exchange(ref _windowStartTicks, pausedAt);
            return;
        }

        if (Environment.TickCount64 - Interlocked.Read(ref _lastActivityTicks) >= (long)_timeout.TotalMilliseconds)
        {
            _onStall();
            return;
        }

        // 窗口速率检查：一个窗口结束时分摊字节不足阈值，说明连接被限到涓流，重试比干等更快
        long now = Environment.TickCount64;
        long windowStart = Interlocked.Read(ref _windowStartTicks);
        if (now - windowStart < TrickleWindowMs)
        {
            return;
        }

        long windowBytes = Interlocked.Exchange(ref _windowBytes, 0);
        Interlocked.Exchange(ref _windowStartTicks, now);
        if (windowBytes < TrickleMinimumBytes)
        {
            _onStall();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _timer.Dispose();
    }
}

internal sealed class RangeMismatchException : Exception
{
    public RangeMismatchException() : base("断点信息与远端文件不一致，已重置下载。")
    {
    }
}

/// <summary>临时文件与预期不符（校验 / 大小 / 空文件）：半成品不可信，必须整份重下。</summary>
internal sealed class TemporaryFileInvalidException : Exception
{
    public TemporaryFileInvalidException(string message) : base(message)
    {
    }
}

public sealed class MinecraftGameFileVerifier
{
    private readonly MinecraftDownload _download;

    public MinecraftGameFileVerifier(MinecraftDownload download)
    {
        ArgumentNullException.ThrowIfNull(download);
        _download = download;
    }

    public async Task<int> VerifyAndRepairAsync(
        string versionId,
        bool hasCustomResolution = true,
        IProgress<string>? status = null,
        CancellationToken cancellationToken = default)
    {
        MinecraftDownload.ValidateVersionId(versionId);
        await _download.EnsureVersionChainJsonAsync(versionId, status, cancellationToken).ConfigureAwait(false);
        var profile = await new MofuCore.Launch.VersionLoader()
            .LoadAsync(_download.MinecraftDirectory, versionId, cancellationToken).ConfigureAwait(false);

        Dictionary<string, bool> features = MinecraftRuleEvaluator.DefaultFeatures();
        features["has_custom_resolution"] = hasCustomResolution;
        int repaired = 0;
        IReadOnlyList<string> remaining = [];

        for (int attempt = 0; attempt < 3; attempt++)
        {
            remaining = await _download.FindMissingOrInvalidInstallationFilesAsync(
                versionId, hasCustomResolution, profile.ClientJarVersionId, cancellationToken).ConfigureAwait(false);
            if (remaining.Count == 0) return repaired;

            Reporter.Report(status, $"发现 {remaining.Count} 个缺失或校验失败的文件，正在补全…");
            int restored = await _download.RepairMissingLaunchFilesAsync(
                versionId, profile.ClientJarVersionId, features, status, cancellationToken).ConfigureAwait(false);
            repaired += restored;
            if (restored == 0) break;
        }

        remaining = await _download.FindMissingOrInvalidInstallationFilesAsync(
            versionId, hasCustomResolution, profile.ClientJarVersionId, cancellationToken).ConfigureAwait(false);
        if (remaining.Count > 0)
        {
            throw new InvalidOperationException(
                $"启动文件校验未通过：{remaining.Count} 个文件仍缺失或不完整：{string.Join("、", remaining.Take(6))}");
        }
        return repaired;
    }

    private static class Reporter
    {
        public static void Report(IProgress<string>? status, string message) => status?.Report(message);
    }
}

public enum MinecraftDownloadPhase
{
    Idle,
    Preparing,
    Downloading,
    Completed,
    Failed,
    Cancelled,
}

public sealed record MinecraftDownloadSnapshot
{
    public long Revision { get; init; }
    public long TaskId { get; init; }
    public MinecraftDownloadPhase Phase { get; init; }
    public string VersionId { get; init; } = string.Empty;
    public int StageIndex { get; init; }
    public string StageName { get; init; } = string.Empty;
    public string Detail { get; init; } = string.Empty;
    public double Percentage { get; init; }
    public long CompletedBytes { get; init; }
    public long TotalBytes { get; init; }
    public int CompletedFiles { get; init; }
    public int TotalFiles { get; init; }
    public double BytesPerSecond { get; init; }

    public bool IsActive => Phase is MinecraftDownloadPhase.Preparing or MinecraftDownloadPhase.Downloading;

    public static MinecraftDownloadSnapshot Idle => new()
    {
        Phase = MinecraftDownloadPhase.Idle,
        StageName = "尚无下载任务",
        Detail = "请在资源下载页选择 Minecraft 版本。",
    };
}

public sealed class MinecraftDownloadTask
{
    private readonly object _gate = new();
    private readonly MinecraftDownload _download;
    private MinecraftDownloadSnapshot _current = MinecraftDownloadSnapshot.Idle;
    private CancellationTokenSource? _active;
    private long _revision;
    private long _taskId;
    private readonly List<string> _warnings = [];

    public MinecraftDownloadTask(MinecraftDownload download)
    {
        ArgumentNullException.ThrowIfNull(download);
        _download = download;
    }

    public event Action<MinecraftDownloadSnapshot>? Changed;

    public MinecraftDownloadSnapshot Current
    {
        get { lock (_gate) return _current; }
    }

    public async Task<bool> StartAsync(MinecraftVersion version, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(version);
        if (string.IsNullOrWhiteSpace(version.Id) || string.IsNullOrWhiteSpace(version.Url)) return false;

        lock (_gate)
        {
            if (_active is not null) return false;
        }

        CancellationTokenSource taskCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        long taskId;
        lock (_gate)
        {
            _active = taskCts;
            _warnings.Clear();
            taskId = ++_taskId;
        }

        Publish(new MinecraftDownloadSnapshot
        {
            Revision = NextRevision(),
            TaskId = taskId,
            Phase = MinecraftDownloadPhase.Preparing,
            VersionId = version.Id,
            StageIndex = 1,
            StageName = "获取版本元数据",
            Detail = $"正在准备下载 Minecraft {version.Id}",
        });

        try
        {
            IProgress<MinecraftInstallProgress> progress = new InlineProgress<MinecraftInstallProgress>(update =>
            {
                if (taskCts.IsCancellationRequested) return;
                Publish(new MinecraftDownloadSnapshot
                {
                    Revision = NextRevision(),
                    TaskId = taskId,
                    Phase = MinecraftDownloadPhase.Downloading,
                    VersionId = version.Id,
                    StageIndex = update.StageIndex,
                    StageName = update.StageName,
                    Detail = update.Detail,
                    Percentage = update.Percentage,
                    CompletedBytes = update.CompletedBytes,
                    TotalBytes = update.TotalBytes,
                    CompletedFiles = update.CompletedFiles,
                    TotalFiles = update.TotalFiles,
                    BytesPerSecond = update.BytesPerSecond,
                });
            });

            await _download.InstallAsync(version, progress, taskCts.Token).ConfigureAwait(false);

            MinecraftDownloadSnapshot completed = Current with
            {
                Revision = NextRevision(),
                Phase = MinecraftDownloadPhase.Completed,
                StageIndex = MinecraftDownload.StageCount,
                StageName = "完成校验与安装",
                Detail = $"Minecraft {version.Id} 下载并安装完成",
                Percentage = 100,
            };
            List<string> warnings = TakeWarnings();
            if (warnings.Count > 0)
            {
                completed = completed with { Detail = completed.Detail + "（警告：" + string.Join("；", warnings) + "）" };
            }
            Publish(completed);
            return true;
        }
        catch (OperationCanceledException) when (taskCts.IsCancellationRequested || cancellationToken.IsCancellationRequested)
        {
            PublishTerminal(taskId, MinecraftDownloadPhase.Cancelled, "下载已取消", $"Minecraft {version.Id} 下载已取消");
            return false;
        }
        catch (Exception e)
        {
            PublishTerminal(taskId, MinecraftDownloadPhase.Failed, "下载失败", e.Message);
            return false;
        }
        finally
        {
            lock (_gate) _active = null;
            taskCts.Dispose();
            DownloadPauseGate.Resume();
        }
    }

    public bool CancelActive()
    {
        CancellationTokenSource? active;
        lock (_gate) active = _active;
        if (active is null) return false;
        active.Cancel();
        return true;
    }

    public bool PauseActive()
    {
        MinecraftDownloadSnapshot previous = Current;
        if (!previous.IsActive || DownloadPauseGate.IsPaused) return false;
        DownloadPauseGate.Pause();
        Publish(previous with { Revision = NextRevision(), Detail = "已暂停（点击「继续下载」恢复）" });
        return true;
    }

    public bool ResumeActive()
    {
        if (!DownloadPauseGate.IsPaused) return false;
        MinecraftDownloadSnapshot previous = Current;
        DownloadPauseGate.Resume();
        if (previous.IsActive)
        {
            Publish(previous with { Revision = NextRevision(), Detail = "已恢复下载" });
        }
        return true;
    }

    public void AddWarning(string text)
    {
        lock (_gate) _warnings.Add(text);
    }

    private List<string> TakeWarnings()
    {
        lock (_gate)
        {
            List<string> warnings = [.. _warnings];
            _warnings.Clear();
            return warnings;
        }
    }

    private void PublishTerminal(long taskId, MinecraftDownloadPhase phase, string stageName, string detail)
    {
        MinecraftDownloadSnapshot previous = Current;
        if (previous.TaskId != taskId) return;
        Publish(previous with
        {
            Revision = NextRevision(),
            Phase = phase,
            StageName = stageName,
            Detail = detail,
        });
    }

    private long NextRevision() => Interlocked.Increment(ref _revision);

    private void Publish(MinecraftDownloadSnapshot snapshot)
    {
        MinecraftDownloadSnapshot effective = snapshot.Revision == 0 ? snapshot with { Revision = NextRevision() } : snapshot;
        Action<MinecraftDownloadSnapshot>? handler;
        lock (_gate)
        {
            if (effective.Revision < _current.Revision) return;
            _current = effective;
            handler = Changed;
        }
        if (handler is null) return;
        try
        {
            handler(effective);
        }
        catch (Exception)
        {
        }
    }
}

public sealed class InlineProgress<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value) => handler(value);
}
