using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using MofuCore.Download.Minecraft;

namespace MofuCore.Download.Cache;

/// <summary>元数据（版本清单 / 版本 JSON / 资源索引）的获取来源。</summary>
public enum MetadataCacheStatus
{
    /// <summary>磁盘缓存仍在新鲜期内，直接命中，未发出网络请求。</summary>
    Fresh,

    /// <summary>缓存已过期，带 If-None-Match / If-Modified-Since 条件请求得到 304，已续期。</summary>
    Revalidated,

    /// <summary>网络返回 200 新内容（含首次下载）。</summary>
    Network,

    /// <summary>所有候选地址均失败，回退到磁盘上的旧缓存（离线兜底）。</summary>
    StaleOffline,
}

/// <summary>一次元数据获取的结果：内容、来源状态与缓存元信息。</summary>
public sealed record MetadataFetchResult(
    byte[] Content,
    MetadataCacheStatus Status,
    DateTimeOffset FetchedAt,
    string? ETag,
    string? LastModified,
    string SourceUrl)
{
    public bool FromCache => Status is MetadataCacheStatus.Fresh or MetadataCacheStatus.Revalidated or MetadataCacheStatus.StaleOffline;

    public bool OfflineFallback => Status == MetadataCacheStatus.StaleOffline;
}

/// <summary>元数据磁盘缓存的策略。</summary>
public sealed class MetadataCacheOptions
{
    /// <summary>磁盘缓存的新鲜期；期内不发任何网络请求。</summary>
    public TimeSpan FreshFor { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>单次候选地址尝试的超时；超时后换下一个候选地址。</summary>
    public TimeSpan AttemptTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>网络全部失败时允许回退的旧缓存最大年龄；超过则视为不可用。</summary>
    public TimeSpan MaxStale { get; init; } = TimeSpan.FromDays(30);

    /// <summary>网络不可用时是否允许回退到旧缓存（离线模式）。</summary>
    public bool OfflineFallback { get; init; } = true;

    /// <summary>响应内容校验器；不通过的内容不会被写入缓存，并会继续尝试下一个候选地址。</summary>
    public Func<byte[], bool>? Validator { get; init; }
}

/// <summary>
/// 元数据的磁盘缓存 + 条件请求（ETag / Last-Modified / 304）+ 离线回退。
/// 实现刻意保持无状态、可重入：每个 URL 对应一个原子写入的 JSON 条目（内容 Base64 + 校验元信息），
/// 失败或并发写冲突只会退化为普通网络请求，不会影响安装主流程。
/// </summary>
public static class DownloadMetadataCache
{
    public const string EnvironmentVariable = "MOFU_METADATA_CACHE_DIR";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    /// <summary>
    /// 默认缓存根目录：优先 <see cref="DownloadSettings.MetadataCacheDirectory"/>，其次是环境变量
    /// <see cref="EnvironmentVariable"/>；测试注入 HTTP 客户端时落到测试目录避免污染真实用户缓存；
    /// 其余情况为 LocalApplicationData/Mofumofu/cache/meta。
    /// </summary>
    public static string ResolveDefaultRoot()
    {
        string configured = DownloadSettings.MetadataCacheDirectory;
        if (!string.IsNullOrWhiteSpace(configured)) return configured.Trim();

        string? env = Environment.GetEnvironmentVariable(EnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();

        if (DownloadSourceProvider.IsTestHttp)
        {
            return Path.Combine(AppContext.BaseDirectory, "test-data", "metadata-cache");
        }

        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(local)) return Path.Combine(local, "Mofumofu", "cache", "meta");
        return Path.Combine(AppContext.BaseDirectory, ".mofumofu-cache", "meta");
    }

    /// <summary>URL 对应的缓存条目文件路径（URL 全串 SHA-256，含查询串，天然避免不同源串味）。</summary>
    public static string GetEntryPath(string? cacheDirectory, string url)
    {
        string root = string.IsNullOrWhiteSpace(cacheDirectory) ? ResolveDefaultRoot() : cacheDirectory.Trim();
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(url));
        return Path.Combine(root, Convert.ToHexString(hash).ToLowerInvariant() + ".json");
    }

    /// <summary>读取磁盘上某个 URL 的缓存内容（不做新鲜期判断）；不存在或损坏返回 false。</summary>
    public static bool TryReadCached(string? cacheDirectory, string url, out byte[] content, out DateTimeOffset fetchedAt)
    {
        content = [];
        fetchedAt = default;
        CacheEntry? entry = ReadEntry(GetEntryPath(cacheDirectory, url));
        if (entry is null) return false;
        try
        {
            content = Convert.FromBase64String(entry.ContentBase64);
        }
        catch (FormatException)
        {
            return false;
        }
        if (content.Length == 0) return false;
        fetchedAt = entry.FetchedAt;
        return true;
    }

    /// <summary>删除某个 URL 的缓存条目（忽略不存在 / 删除失败）。</summary>
    public static void Remove(string? cacheDirectory, string url)
    {
        try
        {
            File.Delete(GetEntryPath(cacheDirectory, url));
        }
        catch
        {
        }
    }

    /// <summary>
    /// 按候选地址顺序获取元数据：新鲜缓存直接命中；否则带 ETag / Last-Modified 条件请求；
    /// 全部候选网络失败时按 <see cref="MetadataCacheOptions.OfflineFallback"/> 回退到最新的旧缓存。
    /// 用户主动取消（<paramref name="cancellationToken"/>）会原样抛出，不算网络失败。
    /// </summary>
    public static async Task<MetadataFetchResult> FetchAsync(
        IReadOnlyList<string> candidateUrls,
        MetadataCacheOptions options,
        string? cacheDirectory = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidateUrls);
        ArgumentNullException.ThrowIfNull(options);

        string root = string.IsNullOrWhiteSpace(cacheDirectory) ? ResolveDefaultRoot() : cacheDirectory.Trim();
        List<string> urls = NormalizeCandidates(candidateUrls);
        if (urls.Count == 0)
        {
            throw new InvalidOperationException("获取元数据失败：没有可用的下载地址。");
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        Dictionary<string, CacheEntry?> entries = new(StringComparer.OrdinalIgnoreCase);
        foreach (string url in urls)
        {
            entries[url] = ReadEntry(GetEntryPath(root, url));
        }

        // 1) 新鲜缓存命中：不触网。多个候选都有新鲜缓存时优先靠前的候选。
        foreach (string url in urls)
        {
            CacheEntry? entry = entries[url];
            if (entry is null) continue;
            if (now - entry.FetchedAt >= options.FreshFor) continue;
            byte[]? cached = Decode(entry);
            if (cached is null) continue;
            if (options.Validator is not null && !options.Validator(cached)) continue;
            return new MetadataFetchResult(cached, MetadataCacheStatus.Fresh, entry.FetchedAt, entry.ETag, entry.LastModified, url);
        }

        // 2) 逐个候选发条件请求。
        List<string> errors = [];
        foreach (string url in urls)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CacheEntry? existing = entries[url];
            try
            {
                ConditionalResponse response = await SendConditionalAsync(url, existing, options.AttemptTimeout, cancellationToken).ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.NotModified)
                {
                    byte[]? cached = existing is null ? null : Decode(existing);
                    if (cached is null)
                    {
                        errors.Add($"{url}: 服务器返回 304 但本地没有可用缓存");
                        continue;
                    }
                    if (options.Validator is not null && !options.Validator(cached))
                    {
                        errors.Add($"{url}: 304 缓存内容校验失败");
                        continue;
                    }
                    CacheEntry renewed = new()
                    {
                        Url = url,
                        ETag = response.ETag ?? existing!.ETag,
                        LastModified = response.LastModified ?? existing!.LastModified,
                        FetchedAt = DateTimeOffset.UtcNow,
                        ContentBase64 = existing!.ContentBase64,
                    };
                    WriteEntry(root, url, renewed);
                    return new MetadataFetchResult(cached, MetadataCacheStatus.Revalidated, renewed.FetchedAt, renewed.ETag, renewed.LastModified, url);
                }

                if (!response.IsSuccess)
                {
                    errors.Add($"{url}: HTTP {(int)response.StatusCode}");
                    continue;
                }

                // 正文已在 SendConditionalAsync 的超时预算内读完，响应头到达后卡住的连接不会无限挂起。
                byte[] payload = response.Body;
                if (payload.Length == 0)
                {
                    errors.Add($"{url}: 响应内容为空");
                    continue;
                }
                if (options.Validator is not null && !options.Validator(payload))
                {
                    errors.Add($"{url}: 响应内容格式校验失败");
                    continue;
                }

                CacheEntry fresh = new()
                {
                    Url = url,
                    ETag = response.ETag,
                    LastModified = response.LastModified,
                    FetchedAt = DateTimeOffset.UtcNow,
                    ContentBase64 = Convert.ToBase64String(payload),
                };
                WriteEntry(root, url, fresh);
                return new MetadataFetchResult(payload, MetadataCacheStatus.Network, fresh.FetchedAt, fresh.ETag, fresh.LastModified, url);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                errors.Add($"{url}: {e.Message}");
            }
        }

        // 3) 离线兜底：从候选缓存中挑最新且未超过 MaxStale 的条目。
        if (options.OfflineFallback && entries.Count > 0)
        {
            DateTimeOffset cutoff = DateTimeOffset.UtcNow - options.MaxStale;
            string? bestUrl = null;
            CacheEntry? best = null;
            byte[]? bestContent = null;
            foreach (string url in urls)
            {
                CacheEntry? entry = entries[url];
                if (entry is null || entry.FetchedAt < cutoff) continue;
                if (best is not null && entry.FetchedAt <= best.FetchedAt) continue;
                byte[]? cached = Decode(entry);
                if (cached is null) continue;
                if (options.Validator is not null && !options.Validator(cached)) continue;
                best = entry;
                bestContent = cached;
                bestUrl = url;
            }
            if (best is not null && bestContent is not null && bestUrl is not null)
            {
                return new MetadataFetchResult(bestContent, MetadataCacheStatus.StaleOffline, best.FetchedAt, best.ETag, best.LastModified, bestUrl);
            }
        }

        throw new InvalidOperationException(
            $"获取元数据失败（已尝试 {urls.Count} 个地址）：{string.Join("；", errors)}");
    }

    private static List<string> NormalizeCandidates(IReadOnlyList<string> candidateUrls)
    {
        List<string> urls = [];
        foreach (string raw in candidateUrls)
        {
            string url = (raw ?? string.Empty).Trim();
            if (url.Length == 0) continue;
            if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) continue;
            bool duplicate = false;
            foreach (string existing in urls)
            {
                if (string.Equals(existing, url, StringComparison.OrdinalIgnoreCase))
                {
                    duplicate = true;
                    break;
                }
            }
            if (!duplicate) urls.Add(url);
        }
        return urls;
    }

    private static async Task<ConditionalResponse> SendConditionalAsync(
        string url,
        CacheEntry? existing,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        attemptCts.CancelAfter(timeout <= TimeSpan.Zero ? TimeSpan.FromSeconds(15) : timeout);
        using HttpRequestMessage request = new(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(existing?.ETag) && existing.ETag != "*")
        {
            request.Headers.TryAddWithoutValidation("If-None-Match", existing.ETag);
        }
        if (!string.IsNullOrWhiteSpace(existing?.LastModified))
        {
            request.Headers.TryAddWithoutValidation("If-Modified-Since", existing.LastModified);
        }
        try
        {
            using HttpResponseMessage response = await DownloadSourceProvider.Http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, attemptCts.Token)
                .ConfigureAwait(false);

            // 正文读取必须留在本次尝试的超时预算内：响应头到达后若服务器卡住正文，
            // 之前只把 attemptCts 用在 SendAsync 上、正文用外部令牌读，导致超时形同虚设。
            byte[] body = [];
            if (response.StatusCode != HttpStatusCode.NotModified && response.IsSuccessStatusCode)
            {
                body = await response.Content.ReadAsByteArrayAsync(attemptCts.Token).ConfigureAwait(false);
            }

            return new ConditionalResponse(
                response.StatusCode,
                response.IsSuccessStatusCode,
                response.Headers.ETag?.ToString(),
                response.Content.Headers.LastModified?.ToString("R"),
                body);
        }
        catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"请求超时（{timeout.TotalSeconds:0.#} 秒）", e);
        }
    }

    private sealed record ConditionalResponse(
        HttpStatusCode StatusCode,
        bool IsSuccess,
        string? ETag,
        string? LastModified,
        byte[] Body);

    private static byte[]? Decode(CacheEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.ContentBase64)) return null;
        try
        {
            byte[] bytes = Convert.FromBase64String(entry.ContentBase64);
            return bytes.Length == 0 ? null : bytes;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static CacheEntry? ReadEntry(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            byte[] bytes = File.ReadAllBytes(path);
            CacheEntry? entry = JsonSerializer.Deserialize<CacheEntry>(bytes, JsonOptions);
            if (entry is null || string.IsNullOrWhiteSpace(entry.ContentBase64)) return null;
            return entry;
        }
        catch
        {
            return null;
        }
    }

    private static void WriteEntry(string root, string url, CacheEntry entry)
    {
        string path = GetEntryPath(root, url);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(root);
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(entry, JsonOptions);
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, true);
        }
        catch
        {
            // 缓存写入失败只是失去加速/离线能力，绝不能中断安装流程。
            try
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
            catch
            {
            }
        }
    }

    private sealed class CacheEntry
    {
        public string Url { get; set; } = string.Empty;
        public string? ETag { get; set; }
        public string? LastModified { get; set; }
        public DateTimeOffset FetchedAt { get; set; }
        public string ContentBase64 { get; set; } = string.Empty;
    }
}
