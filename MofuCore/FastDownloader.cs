using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

using MofuCore.Config;
using MofuCore.Download.Minecraft;

namespace MofuCore.Download;

public sealed record FastDownloadItem(
    string Url,
    string TargetPath,
    long Size = 0,
    string? Sha1 = null,
    IReadOnlyList<string>? FallbackUrls = null);

public sealed record FastDownloadProgress(
    int CompletedFiles,
    int TotalFiles,
    long ReceivedBytes,
    long TotalBytes);

public static class FastDownloader
{
    private const int BufferSize = 128 * 1024;
    private const long MinSegmentedSize = SizeLimits.SegmentedDownloadMinimumBytes;
    private const int DefaultAttempts = 3;
    private const int MaxSegments = 8;

    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            MaxConnectionsPerServer = 1024,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            ConnectTimeout = NetworkDefaults.ConnectTimeout,
            AllowAutoRedirect = true,
        };

        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MofumofuLauncher/1.0 (fast-downloader)");
        return client;
    }

    public static async Task DownloadAllAsync(
        IEnumerable<FastDownloadItem> items,
        int fileParallelism = 32,
        int segments = 4,
        IProgress<FastDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default,
        PauseGate? pauseGate = null)
    {
        List<FastDownloadItem> list = items
            .Where(item => item is not null && !string.IsNullOrWhiteSpace(item.Url))
            .ToList();

        if (list.Count == 0) return;

        long totalBytes = list.Sum(item => Math.Max(0, item.Size));
        long receivedBytes = 0;
        var completedFiles = 0;

        void Report() => progress?.Report(new FastDownloadProgress(
            Volatile.Read(ref completedFiles),
            list.Count,
            Interlocked.Read(ref receivedBytes),
            totalBytes));

        Report();

        using var gate = new SemaphoreSlim(Math.Max(1, fileParallelism));
        var tasks = list.Select(async item =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await DownloadFileAsync(item, segments, delta =>
                {
                    Interlocked.Add(ref receivedBytes, delta);
                    Report();
                }, cancellationToken, pauseGate).ConfigureAwait(false);

                Interlocked.Increment(ref completedFiles);
                Report();
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    public static async Task DownloadFileAsync(
        FastDownloadItem item,
        int segments,
        Action<long>? onBytes,
        CancellationToken cancellationToken,
        PauseGate? pauseGate = null)
    {
        string? directory = Path.GetDirectoryName(item.TargetPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        List<string> urls = [item.Url];
        if (item.FallbackUrls is not null)
        {
            foreach (string url in item.FallbackUrls)
            {
                if (!string.IsNullOrWhiteSpace(url) &&
                    !urls.Contains(url, StringComparer.OrdinalIgnoreCase))
                {
                    urls.Add(url);
                }
            }
        }

        Exception? lastError = null;

        for (var urlIndex = 0; urlIndex < urls.Count; urlIndex++)
        {
            string url = urls[urlIndex];
            if (urlIndex > 0)
            {
                // 换源后旧镜像留下的半成品不再可信，整份清掉重来。
                DeleteFile(item.TargetPath);
                DeleteParts(item.TargetPath);
            }

            for (var attempt = 1; attempt <= DefaultAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // 每次尝试单独兜底超时，避免只依赖外部 CancellationToken 时连接永久挂起
                using CancellationTokenSource attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                attemptCts.CancelAfter(NetworkDefaults.DownloadHttpTimeout);

                // 本次尝试累计的字节；失败或分片回退时按同一数值扣回，保证增减同源
                long attemptBytes = 0;
                Action<long>? countedOnBytes = onBytes is null
                    ? null
                    : delta =>
                    {
                        Interlocked.Add(ref attemptBytes, delta);
                        onBytes(delta);
                    };

                try
                {
                    var segmented = item.Size >= MinSegmentedSize &&
                                    segments > 1 &&
                                    await TryDownloadSegmentedAsync(
                                        url, item.TargetPath, item.Size, segments, countedOnBytes, attemptCts.Token, pauseGate)
                                        .ConfigureAwait(false);

                    if (!segmented)
                    {
                        // 分段不可用回退单连接：先扣回分段阶段已计入的字节，避免重复累计
                        RollbackAttemptProgress(onBytes, ref attemptBytes);
                        await DownloadSingleAsync(url, item.TargetPath, countedOnBytes, attemptCts.Token, pauseGate)
                            .ConfigureAwait(false);
                    }

                    if (item.Size > 0)
                    {
                        long actual = new FileInfo(item.TargetPath).Length;
                        if (actual != item.Size)
                        {
                            throw new DownloadValidationException(
                                $"下载文件大小不匹配：{item.TargetPath}（{actual} != {item.Size}）");
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(item.Sha1) &&
                        !await MatchesSha1Async(item.TargetPath, item.Sha1!, attemptCts.Token).ConfigureAwait(false))
                    {
                        throw new DownloadValidationException($"下载文件校验失败：{item.TargetPath}");
                    }

                    return;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // 取消 / 暂停中断：保留分片与半成品，下次从断点续传
                    RollbackAttemptProgress(onBytes, ref attemptBytes);
                    throw;
                }
                catch (Exception error)
                {
                    lastError = error;
                    RollbackAttemptProgress(onBytes, ref attemptBytes);

                    // 只有校验失败才丢弃半成品；网络类错误保留，重试时从断点继续。
                    if (error is DownloadValidationException)
                    {
                        DeleteFile(item.TargetPath);
                        DeleteParts(item.TargetPath);
                    }

                    try
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                }
            }
        }

        throw new InvalidOperationException($"下载失败：{item.TargetPath}", lastError);
    }

    private static async Task DownloadSingleAsync(
        string url,
        string targetPath,
        Action<long>? onBytes,
        CancellationToken cancellationToken,
        PauseGate? pauseGate)
    {
        long existing = File.Exists(targetPath) ? new FileInfo(targetPath).Length : 0;

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (existing > 0) request.Headers.Range = new RangeHeaderValue(existing, null);

        using HttpResponseMessage response = await Http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            DeleteFile(targetPath);
            throw new DownloadValidationException($"断点与远端文件不一致，已重置下载：{targetPath}");
        }

        response.EnsureSuccessStatusCode();

        // 服务器忽略 Range 直接回整包时不能追加，否则会拼出坏文件。
        bool append = existing > 0 && response.StatusCode == HttpStatusCode.PartialContent;

        await using Stream source = await response.Content
            .ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);

        await using FileStream destination = new(
            targetPath, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read,
            BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);

        // 续传的字节也要计入进度，否则整体进度会一直偏低
        if (append) onBytes?.Invoke(existing);

        byte[] buffer = new byte[BufferSize];
        while (true)
        {
            await WaitIfPausedAsync(pauseGate, cancellationToken).ConfigureAwait(false);

            int read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read <= 0) break;

            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            onBytes?.Invoke(read);
        }

        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> TryDownloadSegmentedAsync(
        string url,
        string targetPath,
        long size,
        int segments,
        Action<long>? onBytes,
        CancellationToken cancellationToken,
        PauseGate? pauseGate)
    {
        if (size <= 0) return false;

        segments = Math.Clamp(segments, 2, MaxSegments);
        long segmentSize = Math.Max(1, size / segments);
        int actualSegments = (int)Math.Min(segments, (size + segmentSize - 1) / segmentSize);

        var partPaths = new string[actualSegments];
        var tasks = new Task[actualSegments];

        try
        {
            for (var i = 0; i < actualSegments; i++)
            {
                long start = i * segmentSize;
                long end = i == actualSegments - 1 ? size - 1 : (i + 1) * segmentSize - 1;
                string partPath = targetPath + $".part{i}";
                partPaths[i] = partPath;

                int index = i;
                tasks[i] = DownloadRangeAsync(url, partPath, start, end, onBytes, cancellationToken, pauseGate);
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (RangeNotSupportedException)
        {
            // 服务器不支持 Range：分片没有意义，整份丢掉改走单连接
            foreach (string path in partPaths) DeleteFile(path);
            return false;
        }

        try
        {
            await using (FileStream destination = new(
                             targetPath, FileMode.Create, FileAccess.Write, FileShare.None,
                             BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                byte[] buffer = new byte[BufferSize];
                foreach (string partPath in partPaths)
                {
                    await using FileStream part = new(
                        partPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                        BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    int read;
                    while ((read = await part.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
            }

            foreach (string path in partPaths) DeleteFile(path);
            return true;
        }
        catch
        {
            // 合并失败：分片保留，下次可以直接重新合并
            DeleteFile(targetPath);
            throw;
        }
    }

    private static async Task DownloadRangeAsync(
        string url,
        string partPath,
        long start,
        long end,
        Action<long>? onBytes,
        CancellationToken cancellationToken,
        PauseGate? pauseGate)
    {
        long expected = end - start + 1;
        long existing = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
        if (existing > expected)
        {
            // 分片比请求范围还大：不可信，整片重下
            DeleteFile(partPath);
            existing = 0;
        }

        if (existing == expected)
        {
            // 该分片上次已经下完，直接计入进度
            onBytes?.Invoke(existing);
            return;
        }

        long from = start + existing;
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(from, end);

        using HttpResponseMessage response = await Http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        if (response.StatusCode != HttpStatusCode.PartialContent)
        {
            throw new RangeNotSupportedException();
        }

        // 只判断 206 不够：服务器可能忽略 Range 返回整包或错位分片。
        // 核对 Content-Range 起止与请求一致，并在读取后核对实际分片长度。
        ContentRangeHeaderValue? contentRange = response.Content.Headers.ContentRange;
        if (contentRange is null || !contentRange.HasRange ||
            contentRange.From != from || contentRange.To != end)
        {
            throw new RangeNotSupportedException();
        }

        await using Stream source = await response.Content
            .ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);

        bool append = existing > 0;
        await using FileStream destination = new(
            partPath, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read,
            BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);

        if (append) onBytes?.Invoke(existing);

        byte[] buffer = new byte[BufferSize];
        long written = existing;
        while (true)
        {
            await WaitIfPausedAsync(pauseGate, cancellationToken).ConfigureAwait(false);

            int read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read <= 0) break;

            written += read;
            if (written > expected)
            {
                throw new DownloadValidationException($"分片 {start}-{end} 返回内容超过请求范围。");
            }

            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            onBytes?.Invoke(read);
        }

        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);

        if (written != expected)
        {
            throw new DownloadValidationException(
                $"分片 {start}-{end} 实际长度与 Content-Range 不符（{written} != {expected}）。");
        }
    }

    private static async Task<bool> MatchesSha1Async(
        string path,
        string expectedSha1,
        CancellationToken cancellationToken)
    {
        try
        {
            await using FileStream stream = new(
                path, FileMode.Open, FileAccess.Read, FileShare.Read,
                BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);

            byte[] hash = await SHA1.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
            string actual = Convert.ToHexString(hash);
            return string.Equals(actual, expectedSha1.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private static Task WaitIfPausedAsync(PauseGate? pauseGate, CancellationToken cancellationToken)
        => (pauseGate ?? DownloadPauseGate.Shared).WaitAsync(cancellationToken);

    /// <summary>把本次尝试已计入的进度按同一数值扣回，避免重试 / 回退后进度超过 100%。</summary>
    private static void RollbackAttemptProgress(Action<long>? onBytes, ref long attemptBytes)
    {
        long accrued = Interlocked.Exchange(ref attemptBytes, 0);
        if (accrued > 0) onBytes?.Invoke(-accrued);
    }

    private static void DeleteParts(string targetPath)
    {
        for (var i = 0; i < MaxSegments; i++) DeleteFile(targetPath + $".part{i}");
    }

    private static void DeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
        }
    }

    private sealed class RangeNotSupportedException : Exception { }

    /// <summary>内容与预期不符（大小 / 校验 / 分片长度）：半成品不可信，必须整份重下。</summary>
    private sealed class DownloadValidationException : Exception
    {
        public DownloadValidationException(string message) : base(message)
        {
        }
    }
}
