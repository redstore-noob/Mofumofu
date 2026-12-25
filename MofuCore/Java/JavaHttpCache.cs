using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using MofuCore.Config;
using MofuCore.Download.Minecraft;

namespace MofuCore.Java;

/// <summary>Java / 供应商下载所需的摘要格式校验。</summary>
internal static class JavaHash
{
    internal static string? NormalizeHex(string? value, int expectedLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string trimmed = value.Trim();
        if (trimmed.Length != expectedLength)
        {
            return null;
        }

        foreach (char c in trimmed)
        {
            if (!Uri.IsHexDigit(c))
            {
                return null;
            }
        }

        return trimmed.ToLowerInvariant();
    }

    internal static bool IsValidSha1(string? value) => NormalizeHex(value, 40) is not null;

    internal static bool IsValidSha256(string? value) => NormalizeHex(value, 64) is not null;

    internal static string Sha1Hex(byte[] data) =>
        Convert.ToHexString(SHA1.HashData(data)).ToLowerInvariant();
}

/// <summary>Java 清单 / 元数据磁盘缓存配置。测试可替换根目录并调整 TTL。</summary>
internal static class JavaDownloadCache
{
    private static volatile string? _sharedRootOverride;

    internal static string? SharedRootOverrideForTests
    {
        get => _sharedRootOverride;
        set => _sharedRootOverride = value;
    }

    /// <summary>元数据新鲜期；为 <see cref="TimeSpan.Zero"/> 时每次请求都重新验证（测试用）。</summary>
    internal static TimeSpan MaxAge { get; set; } = NetworkDefaults.CacheTtl;

    internal static string SharedRoot
    {
        get
        {
            string? overrideRoot = _sharedRootOverride;
            if (!string.IsNullOrWhiteSpace(overrideRoot))
            {
                return overrideRoot;
            }

            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return string.IsNullOrWhiteSpace(localAppData)
                ? Path.Combine(Path.GetTempPath(), "mofumofu-java-cache")
                : Path.Combine(localAppData, "Mofumofu", "cache", "java");
        }
    }

    internal static void ClearSharedCache()
    {
        string root = SharedRoot;
        try
        {
            if (!Directory.Exists(root))
            {
                return;
            }

            foreach (string file in Directory.EnumerateFiles(root))
            {
                try
                {
                    File.Delete(file);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }

            if (Directory.Exists(root) && !Directory.EnumerateFileSystemEntries(root).Any())
            {
                Directory.Delete(root);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 清理失败不影响后续使用
        }
    }

    internal static void ResetForTests()
    {
        _sharedRootOverride = null;
        MaxAge = NetworkDefaults.CacheTtl;
    }
}

internal sealed class JavaCacheMetadata
{
    public string RequestUrl { get; set; } = string.Empty;
    public string? ETag { get; set; }
    public string? LastModified { get; set; }
    public DateTimeOffset FetchedAtUtc { get; set; }
    public string Sha1 { get; set; } = string.Empty;
    public long Size { get; set; }
}

/// <summary>
/// 带 ETag / Last-Modified 复核、磁盘缓存与离线回退的 Java 元数据获取器。
/// 支持按 <see cref="JavaMirrorResolver"/> 生成的候选顺序逐个尝试；
/// 缓存使用「临时文件 + 覆盖移动」原子写入，读取时校验自身 SHA-1 防止半写文件被采用。
/// </summary>
internal static class JavaHttpCache
{
    private static readonly JsonSerializerOptions MetaJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    private sealed class CachedEntry
    {
        public required byte[] Bytes { get; init; }
        public required JavaCacheMetadata Meta { get; init; }
    }

    internal static async Task<T> GetAsync<T>(
        string officialUrl,
        string cacheKey,
        Func<byte[], T> parse,
        bool allowStaleOnError,
        CancellationToken cancellationToken,
        bool offline = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(officialUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheKey);
        ArgumentNullException.ThrowIfNull(parse);

        string root = JavaDownloadCache.SharedRoot;
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(cacheKey))).ToLowerInvariant();
        string dataPath = Path.Combine(root, key + ".data");
        string metaPath = Path.Combine(root, key + ".meta.json");

        CachedEntry? cached = TryReadCache(dataPath, metaPath);

        // 1. 新鲜缓存直接命中（仍要 parse，使清单 SHA-1 等约束不因缓存而跳过）。
        if (cached is not null &&
            JavaDownloadCache.MaxAge > TimeSpan.Zero &&
            DateTimeOffset.UtcNow - cached.Meta.FetchedAtUtc < JavaDownloadCache.MaxAge)
        {
            try
            {
                return parse(cached.Bytes);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // 缓存内容无法通过校验：丢弃后走网络重新获取。
                TryDeleteCache(dataPath, metaPath);
                cached = null;
            }
        }

        // 2. 离线模式只允许使用完整且能通过 parse 校验的缓存。
        if (offline)
        {
            if (cached is not null)
            {
                try
                {
                    return parse(cached.Bytes);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    throw new InvalidOperationException("离线模式下可用的 Java 下载缓存已损坏：" + e.Message, e);
                }
            }

            throw new InvalidOperationException("离线模式下没有可用的 Java 下载缓存：" + officialUrl);
        }

        IReadOnlyList<string> candidates;
        try
        {
            candidates = JavaMirrorResolver.GetCandidates(officialUrl);
        }
        catch (InvalidOperationException e)
        {
            throw new InvalidOperationException("获取 Java 下载资源失败：" + e.Message, e);
        }

        List<string> failures = [];
        Exception? lastError = null;

        foreach (string candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, candidate);
                // 条件请求只对同一资源有效：缓存来自镜像 A 时也可以向镜像 B 发 ETag，
                // 服务器不识别会返回 200，不会造成错误命中。
                if (cached is not null)
                {
                    if (!string.IsNullOrWhiteSpace(cached.Meta.ETag))
                    {
                        request.Headers.TryAddWithoutValidation("If-None-Match", cached.Meta.ETag);
                    }

                    if (!string.IsNullOrWhiteSpace(cached.Meta.LastModified))
                    {
                        request.Headers.TryAddWithoutValidation("If-Modified-Since", cached.Meta.LastModified);
                    }
                }

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(NetworkDefaults.HttpRequestTimeout);
                using HttpResponseMessage response = await DownloadSourceProvider.Http.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.NotModified)
                {
                    if (cached is null)
                    {
                        failures.Add($"{candidate}: 服务器返回 304 但没有可用缓存");
                        continue;
                    }

                    T value;
                    try
                    {
                        value = parse(cached.Bytes);
                    }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        failures.Add($"{candidate}: 缓存内容已失效（{e.Message}）");
                        TryDeleteCache(dataPath, metaPath);
                        cached = null;
                        continue;
                    }

                    cached.Meta.FetchedAtUtc = DateTimeOffset.UtcNow;
                    cached.Meta.RequestUrl = candidate;
                    TryWriteMeta(metaPath, cached.Meta);
                    return value;
                }

                response.EnsureSuccessStatusCode();
                byte[] body = await response.Content.ReadAsByteArrayAsync(timeoutCts.Token).ConfigureAwait(false);

                T parsed;
                try
                {
                    parsed = parse(body);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // 镜像返回了损坏 / 校验不通过的正文：换下一个候选，绝不写入缓存。
                    lastError = e;
                    failures.Add($"{candidate}: {e.Message}");
                    continue;
                }

                JavaCacheMetadata meta = new()
                {
                    RequestUrl = candidate,
                    ETag = response.Headers.ETag?.ToString(),
                    LastModified = response.Content.Headers.LastModified?.ToString("R"),
                    FetchedAtUtc = DateTimeOffset.UtcNow,
                    Sha1 = JavaHash.Sha1Hex(body),
                    Size = body.Length,
                };
                TryWriteCache(dataPath, metaPath, body, meta);
                return parsed;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                lastError = e;
                failures.Add(e is OperationCanceledException
                    ? $"{candidate}: 请求超时"
                    : $"{candidate}: {e.Message}");
            }
        }

        // 3. 全部候选失败：允许时退回还能通过校验的旧缓存（离线 / 服务异常场景）。
        if (cached is not null && allowStaleOnError)
        {
            try
            {
                return parse(cached.Bytes);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                lastError = e;
                failures.Add("缓存: " + e.Message);
            }
        }

        string summary = failures.Count > 0 ? string.Join("；", failures) : "没有可用候选";
        throw new InvalidOperationException(
            $"获取 Java 下载资源失败（{candidates.Count} 个候选均不可用）：{summary}", lastError);
    }

    private static CachedEntry? TryReadCache(string dataPath, string metaPath)
    {
        try
        {
            if (!File.Exists(dataPath) || !File.Exists(metaPath))
            {
                return null;
            }

            JavaCacheMetadata? meta = JsonSerializer.Deserialize<JavaCacheMetadata>(
                File.ReadAllText(metaPath, Encoding.UTF8), MetaJsonOptions);
            if (meta is null || meta.Size < 0 || !JavaHash.IsValidSha1(meta.Sha1))
            {
                return null;
            }

            byte[] bytes = File.ReadAllBytes(dataPath);
            if (bytes.LongLength != meta.Size)
            {
                return null;
            }

            if (!string.Equals(JavaHash.Sha1Hex(bytes), meta.Sha1, StringComparison.Ordinal))
            {
                return null;
            }

            return new CachedEntry { Bytes = bytes, Meta = meta };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    private static void TryWriteCache(string dataPath, string metaPath, byte[] body, JavaCacheMetadata meta)
    {
        string? dataTemp = null;
        string? metaTemp = null;
        try
        {
            string? directory = Path.GetDirectoryName(dataPath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            // 先写数据（临时文件 + 覆盖移动），再写元数据；元数据存在即代表数据已完整落盘。
            dataTemp = dataPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(dataTemp, body);
            File.Move(dataTemp, dataPath, overwrite: true);
            dataTemp = null;

            metaTemp = metaPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(metaTemp, JsonSerializer.Serialize(meta, MetaJsonOptions), Encoding.UTF8);
            File.Move(metaTemp, metaPath, overwrite: true);
            metaTemp = null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // 缓存写失败不影响本次已获取的结果
        }
        finally
        {
            TryDeleteFile(dataTemp);
            TryDeleteFile(metaTemp);
        }
    }

    private static void TryWriteMeta(string metaPath, JavaCacheMetadata meta)
    {
        string? temp = null;
        try
        {
            temp = metaPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(meta, MetaJsonOptions), Encoding.UTF8);
            File.Move(temp, metaPath, overwrite: true);
            temp = null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
        }
        finally
        {
            TryDeleteFile(temp);
        }
    }

    private static void TryDeleteCache(string dataPath, string metaPath)
    {
        TryDeleteFile(dataPath);
        TryDeleteFile(metaPath);
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
