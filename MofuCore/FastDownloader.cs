using System;
using System.Collections.Generic;
using System.Globalization;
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
using MofuCore.Server;

namespace MofuCore.Download;

public sealed record FastDownloadItem(
    string Url,
    string TargetPath,
    long Size = 0,
    string? Sha1 = null,
    IReadOnlyList<string>? FallbackUrls = null,
    string? Sha256 = null,
    string? Sha512 = null,
    long MaxBytes = 0,
    bool GuardRedirects = false)
{
    /// <summary>
    /// 换源（如代理下载失败退到 GitHub 直连）时保留已有分片，让下一个源从断点续传而不是整包重下。
    /// 默认 false 维持旧行为（换源即清空半成品）；调用方用 Size / 哈希 / If-Range 校验兜底，内容不一致时仍会整份重下。
    /// </summary>
    public bool ResumeAcrossSources { get; init; }
}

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
    // 与半成品同目录的断点校验信息（ETag / Last-Modified）：续传时作为 If-Range 发出，远端变更即整份重下。
    private const string ResumeStateSuffix = ".mofu-resume";

    // 逐请求设置，确保测试注入的 HttpClient 与生产客户端使用相同的版本化标识。
    private static readonly string UserAgent = "MofuCore/" + MofuCoreInfo.Version + " (fast-downloader)";
    private static readonly HttpClient Http = CreateHttpClient();

    // 逐跳校验使用单独客户端关闭自动重定向，避免 302 跳到回环 / 私网地址。
    private static readonly HttpClient GuardedHttp = CreateHttpClient(allowAutoRedirect: false);

    private static volatile HttpClient? _testHttp;
    private static HttpClient ActiveHttp => _testHttp ?? Http;
    private static HttpClient ActiveGuardedHttp => _testHttp ?? GuardedHttp;

    internal static void SetHttpForTests(HttpClient? client) => _testHttp = client;

    /// <summary>仅供测试缩短单次尝试的无进展超时；生产使用 <see cref="NetworkDefaults.DownloadHttpTimeout"/>。</summary>
    internal static TimeSpan? AttemptTimeoutForTests { get; set; }

    /// <summary>仅供测试缩短空闲看门狗；生产默认 20 秒没有任何新字节就中止本次尝试并断点重试。</summary>
    internal static TimeSpan? IdleTimeoutForTests { get; set; }

    private static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromSeconds(20);

    private static HttpClient CreateHttpClient(bool allowAutoRedirect = true)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            MaxConnectionsPerServer = 1024,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            ConnectTimeout = NetworkDefaults.ConnectTimeout,
            AllowAutoRedirect = allowAutoRedirect,
        };

        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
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
            if (urlIndex > 0 && !item.ResumeAcrossSources)
            {
                // 换源后旧镜像留下的半成品与校验信息不再可信，整份清掉重来。
                DeleteFile(item.TargetPath);
                DeleteParts(item.TargetPath);
                DeleteResumeState(item.TargetPath);
            }

            for (var attempt = 1; attempt <= DefaultAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // 每次尝试单独兜底超时：只要仍持续收到字节 / 校验进度就重新获得完整预算，
                // 因此慢速大文件不会被固定的 10 分钟总时长截断；真正卡住时由空闲看门狗和本超时兜底。
                // 暂停期间不计入超时：否则一次长暂停会把尝试取消，重试预算耗尽后下载在用户仍暂停时失败。
                bool preferSegmented = item.Size >= MinSegmentedSize && segments > 1;
                using CancellationTokenSource attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                // 分段阶段由每个分片自己的 readCts 空闲计时器检测停滞并触发单流回退；若外层空闲看门狗同时跑，
                // 两个同阈值计时器会抢跑——外层先取消 attemptCts 时，内层过滤 !cancellationToken.IsCancellationRequested
                // 不成立，既不转 SegmentStalledException，也让后续回退拿到已取消的 token 直接失败。
                // 因此分段阶段只保留外层总尝试预算计时，进入单流（含回退单流）前再开启外层空闲看门狗。
                using PauseAwareAttemptTimeout timeoutGuard = new(
                    attemptCts, pauseGate ?? DownloadPauseGate.Shared,
                    AttemptTimeoutForTests ?? NetworkDefaults.DownloadHttpTimeout,
                    IdleTimeoutForTests ?? DefaultIdleTimeout,
                    idleEnabled: !preferSegmented);

                // 本次尝试累计的字节；失败或分片回退时按同一数值扣回，保证增减同源。
                // 即使调用方不需要进度，也给读循环挂上回调：收到字节就喂空闲看门狗，
                // 避免连接静默卡死时一直等到 10 分钟的总尝试超时才重试 / 换源。
                long attemptBytes = 0;
                Action<long> countedOnBytes = delta =>
                {
                    if (delta > 0) timeoutGuard.NotifyProgress();
                    if (onBytes is null) return;
                    Interlocked.Add(ref attemptBytes, delta);
                    onBytes(delta);
                };

                HashAccumulator? computedHashes = null;
                try
                {
                    var segmented = false;
                    if (preferSegmented)
                    {
                        // 分段合并时顺带累计摘要：读分片拼装的同时算哈希，下完不再为校验重读整个更新包。
                        computedHashes = new HashAccumulator(item);
                        segmented = await TryDownloadSegmentedAsync(
                                url, item.TargetPath, item.Size, segments, countedOnBytes, attemptCts.Token, pauseGate,
                                item.MaxBytes, item.GuardRedirects, computedHashes, () => timeoutGuard.NotifyProgress())
                            .ConfigureAwait(false);
                        if (!segmented)
                        {
                            computedHashes.Dispose();
                            computedHashes = null;
                        }
                    }

                    if (!segmented)
                    {
                        // 进入单连接阶段开启（或重新开启）外层空闲看门狗并重置基准：分段耗时不会挤压单流首轮空闲预算。
                        timeoutGuard.SetIdleEnabled(true);
                        // 分段不可用回退单连接：先扣回分段阶段已计入的字节，避免重复累计。
                        // 全新写入（非续传追加）同样边写边算摘要；续传追加缺少前缀，落盘后再重读校验。
                        RollbackAttemptProgress(onBytes, ref attemptBytes);
                        computedHashes = new HashAccumulator(item);
                        bool complete = await DownloadSingleAsync(url, item.TargetPath, countedOnBytes, attemptCts.Token, pauseGate,
                            item.MaxBytes, item.GuardRedirects, computedHashes)
                            .ConfigureAwait(false);
                        if (!complete)
                        {
                            computedHashes.Dispose();
                            computedHashes = null;
                        }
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

                    if (item.MaxBytes > 0 && new FileInfo(item.TargetPath).Length > item.MaxBytes)
                    {
                        throw new DownloadValidationException($"下载文件超过单文件体积上限：{item.TargetPath}");
                    }

                    if (!string.IsNullOrWhiteSpace(item.Sha1) &&
                        !await MatchesHashAsync(item.TargetPath, item.Sha1!, HashAlgorithmName.SHA1, attemptCts.Token, computedHashes, () => timeoutGuard.NotifyProgress()).ConfigureAwait(false))
                    {
                        throw new DownloadValidationException($"下载文件校验失败：{item.TargetPath}");
                    }

                    if (!string.IsNullOrWhiteSpace(item.Sha256) &&
                        !await MatchesHashAsync(item.TargetPath, item.Sha256!, HashAlgorithmName.SHA256, attemptCts.Token, computedHashes, () => timeoutGuard.NotifyProgress()).ConfigureAwait(false))
                    {
                        throw new DownloadValidationException($"下载文件 SHA-256 校验失败：{item.TargetPath}");
                    }

                    if (!string.IsNullOrWhiteSpace(item.Sha512) &&
                        !await MatchesHashAsync(item.TargetPath, item.Sha512!, HashAlgorithmName.SHA512, attemptCts.Token, computedHashes, () => timeoutGuard.NotifyProgress()).ConfigureAwait(false))
                    {
                        throw new DownloadValidationException($"下载文件 SHA-512 校验失败：{item.TargetPath}");
                    }

                    DeleteResumeState(item.TargetPath);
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
                        DeleteResumeState(item.TargetPath);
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
                finally
                {
                    computedHashes?.Dispose();
                }
            }
        }

        throw new InvalidOperationException($"下载失败：{item.TargetPath}", lastError);
    }

    private static async Task<bool> DownloadSingleAsync(
        string url,
        string targetPath,
        Action<long>? onBytes,
        CancellationToken cancellationToken,
        PauseGate? pauseGate,
        long maxBytes,
        bool guardRedirects,
        HashAccumulator? hashAccumulator)
    {
        long existing = File.Exists(targetPath) ? new FileInfo(targetPath).Length : 0;

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        if (existing > 0)
        {
            request.Headers.Range = new RangeHeaderValue(existing, null);
            // 带上次响应的 ETag / Last-Modified：远端文件已变化时服务器应忽略 Range 返回 200 整包，
            // 避免把旧文件前缀和新文件后缀拼成等长的损坏文件。
            if (ReadResumeValidator(targetPath) is { } resumeValidator)
            {
                request.Headers.IfRange = resumeValidator;
            }
        }

        using HttpResponseMessage response = await SendAsync(request, guardRedirects, cancellationToken)
            .ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            DeleteFile(targetPath);
            DeleteResumeState(targetPath);
            throw new DownloadValidationException($"断点与远端文件不一致，已重置下载：{targetPath}");
        }

        response.EnsureSuccessStatusCode();

        // 服务器忽略 Range 直接回整包（含 If-Range 判定远端已变化返回 200）时不能追加，否则会拼出坏文件。
        bool append = existing > 0 && response.StatusCode == HttpStatusCode.PartialContent;

        // 206 也可能是服务端返回了错误区间（例如始终从 0 开始）；必须确认起点与本地文件长度一致，
        // 否则追加会把两段内容拼在一起，且无哈希/大小校验的调用方会接受损坏文件。
        ContentRangeHeaderValue? contentRange = response.Content.Headers.ContentRange;
        if (append)
        {
            if (contentRange is null || !contentRange.HasRange || contentRange.From != existing)
            {
                throw new DownloadValidationException(
                    $"断点续传的 Content-Range 起点与本地文件不一致：{targetPath}");
            }
        }

        // 续传必须来自同一份远端文件：校验值变化说明服务器未按 If-Range 处理或下载期间文件被替换。
        if (!ObserveResumeValidator(targetPath, response, allowReplace: !append))
        {
            throw new DownloadValidationException($"远端文件在下载期间发生变化，已放弃拼接并重下：{targetPath}");
        }

        await using Stream source = await response.Content
            .ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);

        await using FileStream destination = new(
            targetPath, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read,
            BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);

        // 仅全新写入（非续传追加）能边写边得到整包摘要；续传追加缺少已有前缀，落盘后再重读校验。
        bool collectHashes = hashAccumulator is not null && !append;

        // 续传的字节也要计入进度，否则整体进度会一直偏低
        if (append) onBytes?.Invoke(existing);

        byte[] buffer = new byte[BufferSize];
        long total = append ? existing : 0;
        while (true)
        {
            await WaitIfPausedAsync(pauseGate, cancellationToken).ConfigureAwait(false);
            int chunkSize = DownloadSpeedLimiter.PermitReadSize(buffer.Length);
            await DownloadSpeedLimiter.AcquireAsync(chunkSize, cancellationToken).ConfigureAwait(false);

            int read = await source.ReadAsync(buffer.AsMemory(0, chunkSize), cancellationToken).ConfigureAwait(false);
            if (read <= 0) break;
            total += read;
            if (maxBytes > 0 && total > maxBytes)
            {
                throw new DownloadValidationException($"下载文件超过单文件体积上限：{targetPath}");
            }

            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            if (collectHashes) hashAccumulator!.Append(buffer, read);
            onBytes?.Invoke(read);
        }

        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);

        // 206 声明的区间终点必须与实际写出的字节数一致：连接提前结束留下的截断文件不能当作下载成功。
        if (append && contentRange!.To is { } rangeEnd && total != rangeEnd + 1)
        {
            throw new DownloadValidationException(
                $"断点续传返回长度与 Content-Range 不符：{targetPath}（{total} != {rangeEnd + 1}）");
        }

        return collectHashes;
    }

    private static async Task<bool> TryDownloadSegmentedAsync(
        string url,
        string targetPath,
        long size,
        int segments,
        Action<long>? onBytes,
        CancellationToken cancellationToken,
        PauseGate? pauseGate,
        long maxBytes,
        bool guardRedirects,
        HashAccumulator? computedHashes,
        Action? heartbeat)
    {
        if (size <= 0) return false;

        segments = Math.Clamp(segments, 2, MaxSegments);
        long segmentSize = Math.Max(1, size / segments);
        int actualSegments = (int)Math.Min(segments, (size + segmentSize - 1) / segmentSize);

        var partPaths = new string[actualSegments];
        var tasks = new Task[actualSegments];
        ByteBudget? budget = maxBytes > 0 ? new ByteBudget(maxBytes) : null;

        using CancellationTokenSource segmentsCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            for (var i = 0; i < actualSegments; i++)
            {
                long start = i * segmentSize;
                long end = i == actualSegments - 1 ? size - 1 : (i + 1) * segmentSize - 1;
                string partPath = targetPath + $".part{i}";
                partPaths[i] = partPath;

                tasks[i] = DownloadRangeAsync(url, targetPath, partPath, start, end, onBytes, segmentsCts.Token, pauseGate, budget, guardRedirects);
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (RangeNotSupportedException)
        {
            segmentsCts.Cancel();
            try { await Task.WhenAll(tasks).ConfigureAwait(false); } catch { }
            foreach (string path in partPaths) DeleteFile(path);
            return false;
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested &&
                                  (e is SegmentStalledException or HttpRequestException or OperationCanceledException))
        {
            // 单个分片停滞/断连时取消其余分片并等它们退出，随后回退到单连接下载，不反复重试坏分段。
            segmentsCts.Cancel();
            try { await Task.WhenAll(tasks).ConfigureAwait(false); } catch { }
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
                        heartbeat?.Invoke();
                        if (computedHashes is not null) computedHashes.Append(buffer, read);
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

    private sealed class SegmentStalledException : Exception;

    private static async Task DownloadRangeAsync(
        string url,
        string targetPath,
        string partPath,
        long start,
        long end,
        Action<long>? onBytes,
        CancellationToken cancellationToken,
        PauseGate? pauseGate,
        ByteBudget? budget,
        bool guardRedirects)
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
            budget?.Add(existing);
            onBytes?.Invoke(existing);
            return;
        }

        long from = start + existing;
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        request.Headers.Range = new RangeHeaderValue(from, end);
        // 分片同样带 If-Range：远端文件变化时服务器返回 200，本分片走 RangeNotSupported 回退整份重下。
        if (ReadResumeValidator(targetPath) is { } rangeValidator)
        {
            request.Headers.IfRange = rangeValidator;
        }

        using HttpResponseMessage response = await SendAsync(request, guardRedirects, cancellationToken)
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

        // 服务器无视 If-Range 仍返回 206 时，只要校验值变了就必须丢弃本次分片、整份重下。
        if (!ObserveResumeValidator(targetPath, response, allowReplace: false))
        {
            throw new DownloadValidationException($"远端文件在下载期间发生变化：{targetPath}");
        }

        await using Stream source = await response.Content
            .ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);

        bool append = existing > 0;
        await using FileStream destination = new(
            partPath, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read,
            BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);

        if (append) onBytes?.Invoke(existing);
        budget?.Add(existing);

        byte[] buffer = new byte[BufferSize];
        long written = existing;
        using CancellationTokenSource readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        while (true)
        {
            await WaitIfPausedAsync(pauseGate, cancellationToken).ConfigureAwait(false);
            int chunkSize = DownloadSpeedLimiter.PermitReadSize(buffer.Length);
            await DownloadSpeedLimiter.AcquireAsync(chunkSize, cancellationToken).ConfigureAwait(false);

            int read;
            readCts.CancelAfter(IdleTimeoutForTests ?? DefaultIdleTimeout);
            try
            {
                read = await source.ReadAsync(buffer.AsMemory(0, chunkSize), readCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new SegmentStalledException();
            }
            if (read <= 0) break;

            written += read;
            if (written > expected)
            {
                throw new DownloadValidationException($"分片 {start}-{end} 返回内容超过请求范围。");
            }
            budget?.Add(read);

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

    private static async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        bool guardRedirects,
        CancellationToken cancellationToken)
    {
        if (!guardRedirects)
        {
            return await ActiveHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        return await SendGuardedAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>对每一次重定向先做 HTTPS / DNS 私网校验，再向新地址发起请求。</summary>
    private static async Task<HttpResponseMessage> SendGuardedAsync(
        HttpRequestMessage template,
        CancellationToken cancellationToken)
    {
        Uri current = await ServerNetworkGuard.ValidatePublicHttpUrlAsync(
            template.RequestUri?.ToString() ?? string.Empty, cancellationToken).ConfigureAwait(false);
        for (int hop = 0; ; hop++)
        {
            if (hop > 5) throw new InvalidOperationException("下载地址重定向次数过多");
            using HttpRequestMessage hopRequest = new(HttpMethod.Get, current);
            hopRequest.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            if (template.Headers.Range is { } range)
            {
                hopRequest.Headers.Range = new RangeHeaderValue();
                foreach (RangeItemHeaderValue item in range.Ranges)
                {
                    hopRequest.Headers.Range.Ranges.Add(new RangeItemHeaderValue(item.From, item.To));
                }
            }

            if (template.Headers.IfRange is { } ifRange)
            {
                if (ifRange.EntityTag is { } entityTag)
                {
                    hopRequest.Headers.IfRange = new RangeConditionHeaderValue(entityTag);
                }
                else if (ifRange.Date is { } date)
                {
                    hopRequest.Headers.IfRange = new RangeConditionHeaderValue(date);
                }
            }
            HttpResponseMessage response = await ActiveGuardedHttp
                .SendAsync(hopRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            int status = (int)response.StatusCode;
            if (status >= 300 && status < 400 && response.Headers.Location is { } location)
            {
                response.Dispose();
                current = await ServerNetworkGuard.ValidatePublicHttpUrlAsync(
                    new Uri(current, location).ToString(), cancellationToken).ConfigureAwait(false);
                continue;
            }
            return response;
        }
    }

    /// <summary>断点校验信息文件路径（与目标半成品同目录，完成后删除）。</summary>
    private static string ResumeStatePath(string targetPath) => targetPath + ResumeStateSuffix;

    /// <summary>供调用方清理半成品时一并删除断点校验信息（取消/失败保留半成品以续传时不要调用）。</summary>
    internal static void DeleteResumeArtifacts(string targetPath) => DeleteResumeState(targetPath);

    private static void DeleteResumeState(string targetPath) => DeleteFile(ResumeStatePath(targetPath));

    private static string? ReadResumeState(string targetPath)
    {
        try
        {
            string path = ResumeStatePath(targetPath);
            if (!File.Exists(path)) return null;
            string value = File.ReadAllText(path).Trim();
            return value.Length == 0 ? null : value;
        }
        catch
        {
            return null;
        }
    }

    private static RangeConditionHeaderValue? ReadResumeValidator(string targetPath)
    {
        string? value = ReadResumeState(targetPath);
        if (string.IsNullOrEmpty(value)) return null;
        try
        {
            if (value.StartsWith('"'))
            {
                return new RangeConditionHeaderValue(new EntityTagHeaderValue(value));
            }

            if (DateTimeOffset.TryParseExact(
                    value, "R", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset lastModified))
            {
                return new RangeConditionHeaderValue(lastModified);
            }
        }
        catch (FormatException)
        {
        }

        return null;
    }

    private static string? GetResponseValidator(HttpResponseMessage response)
    {
        // 弱 ETag 不能用于 If-Range（RFC 9110），退到 Last-Modified；两者都没有则无法做条件续传。
        if (response.Headers.ETag is { IsWeak: false } etag && !string.IsNullOrWhiteSpace(etag.Tag))
        {
            return etag.Tag;
        }

        if (response.Content.Headers.LastModified is { } lastModified)
        {
            return lastModified.ToUniversalTime().ToString("R", CultureInfo.InvariantCulture);
        }

        return null;
    }

    /// <summary>
    /// 记录/核对本次响应携带的远端校验值。续传或分片响应（<paramref name="allowReplace"/> 为 false）
    /// 发现校验值与已记录的不同，说明远端文件在下载期间被替换，返回 false 由调用方整份重下。
    /// </summary>
    private static bool ObserveResumeValidator(string targetPath, HttpResponseMessage response, bool allowReplace)
    {
        string? validator = GetResponseValidator(response);
        if (validator is null) return true;

        string? stored = ReadResumeState(targetPath);
        bool changed = stored is not null && !string.Equals(stored, validator, StringComparison.Ordinal);
        if (changed && !allowReplace) return false;

        if (!string.Equals(stored, validator, StringComparison.Ordinal))
        {
            TryWriteResumeState(targetPath, validator);
        }

        return true;
    }

    private static void TryWriteResumeState(string targetPath, string validator)
    {
        string path = ResumeStatePath(targetPath);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, validator);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            DeleteFile(temp);
        }
    }

    private static async Task<bool> MatchesHashAsync(
        string path,
        string expected,
        HashAlgorithmName algorithm,
        CancellationToken cancellationToken,
        HashAccumulator? computed = null,
        Action? heartbeat = null)
    {
        // 下载/合并过程中已经算过摘要就不再重读整包：152MB 的更新包少一次完整读盘。
        if (computed is not null && computed.TryGetDigest(algorithm, out string digest))
        {
            return string.Equals(digest, expected.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        try
        {
            await using FileStream stream = new(
                path, FileMode.Open, FileAccess.Read, FileShare.Read,
                BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using IncrementalHash hasher = IncrementalHash.CreateHash(algorithm);
            byte[] buffer = new byte[BufferSize];
            int read;
            while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                heartbeat?.Invoke();
                hasher.AppendData(buffer, 0, read);
            }
            string actual = Convert.ToHexString(hasher.GetHashAndReset());
            return string.Equals(actual, expected.Trim(), StringComparison.OrdinalIgnoreCase);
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

    /// <summary>
    /// 一次流式写入/合并过程中顺带累计所需摘要：只有调用方显式要求了对应哈希算法才创建，
    /// 分段合并完成或单连接写完后直接给出十六进制摘要，避免落盘后再整文件读一遍。
    /// </summary>
    private sealed class HashAccumulator : IDisposable
    {
        private readonly List<(HashAlgorithmName Algorithm, IncrementalHash Hash)> _pending = new(3);
        private readonly Dictionary<HashAlgorithmName, string> _digests = new(3);

        public HashAccumulator(FastDownloadItem item)
        {
            if (!string.IsNullOrWhiteSpace(item.Sha1))
            {
                _pending.Add((HashAlgorithmName.SHA1, IncrementalHash.CreateHash(HashAlgorithmName.SHA1)));
            }
            if (!string.IsNullOrWhiteSpace(item.Sha256))
            {
                _pending.Add((HashAlgorithmName.SHA256, IncrementalHash.CreateHash(HashAlgorithmName.SHA256)));
            }
            if (!string.IsNullOrWhiteSpace(item.Sha512))
            {
                _pending.Add((HashAlgorithmName.SHA512, IncrementalHash.CreateHash(HashAlgorithmName.SHA512)));
            }
        }

        public void Append(byte[] buffer, int count)
        {
            if (count <= 0) return;
            foreach (var (_, hash) in _pending) hash.AppendData(buffer, 0, count);
        }

        public bool TryGetDigest(HashAlgorithmName algorithm, out string digest)
        {
            if (!_digests.TryGetValue(algorithm, out string? value))
            {
                for (var i = 0; i < _pending.Count; i++)
                {
                    if (_pending[i].Algorithm != algorithm) continue;
                    value = Convert.ToHexString(_pending[i].Hash.GetHashAndReset());
                    _digests[algorithm] = value;
                    break;
                }
            }

            digest = value ?? string.Empty;
            return value is not null;
        }

        public void Dispose()
        {
            foreach (var (_, hash) in _pending) hash.Dispose();
            _pending.Clear();
        }
    }

    private sealed class ByteBudget(long limit)
    {
        private long _used;

        public void Add(long bytes)
        {
            if (bytes <= 0) return;
            if (Interlocked.Add(ref _used, bytes) > limit)
            {
                throw new DownloadValidationException("下载文件超过单文件体积上限。");
            }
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

    /// <summary>
    /// 单次尝试的无进展超时计时器：收到字节或校验进度时重置预算，持续传输的慢速大文件不会因总时长被截断；
    /// 暂停期间不消耗预算，恢复后继续使用剩余预算。另带空闲看门狗：超过 <c>idleTimeout</c> 没有任何新字节（未暂停）就取消本次尝试，让上层断点重试或换源。
    /// </summary>
    private sealed class PauseAwareAttemptTimeout : IDisposable
    {
        private readonly CancellationTokenSource _cts;
        private readonly PauseGate _pauseGate;
        private readonly Timer _timer;
        private readonly long _idleTimeoutMs;
        private readonly long _attemptTimeoutMs;
        private long _lastTicks;
        private long _lastProgressTicks;
        private long _remainingMs;
        private int _idleEnabled;
        private int _disposed;

        public PauseAwareAttemptTimeout(
            CancellationTokenSource cts, PauseGate pauseGate, TimeSpan timeout, TimeSpan? idleTimeout,
            bool idleEnabled = true)
        {
            _cts = cts;
            _pauseGate = pauseGate;
            _remainingMs = Math.Max(1L, (long)timeout.TotalMilliseconds);
            _attemptTimeoutMs = _remainingMs;
            _idleTimeoutMs = idleTimeout is { } idle && idle > TimeSpan.Zero ? (long)idle.TotalMilliseconds : 0;
            _idleEnabled = idleEnabled ? 1 : 0;
            _lastTicks = Environment.TickCount64;
            _lastProgressTicks = _lastTicks;
            long tickBase = _idleTimeoutMs > 0 ? Math.Min(_remainingMs, _idleTimeoutMs) : _remainingMs;
            int interval = (int)Math.Clamp(tickBase / 4, 25, 1000);
            _timer = new Timer(_ => Tick(), null, interval, interval);
        }

        public void NotifyProgress()
        {
            long now = Environment.TickCount64;
            Interlocked.Exchange(ref _lastProgressTicks, now);
            // 仍在持续传输：重新获得完整的无进展预算，而不是让总活动时长被单次尝试上限截断。
            Interlocked.Exchange(ref _remainingMs, _attemptTimeoutMs);
        }

        private void Tick()
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            long now = Environment.TickCount64;
            long last = Interlocked.Exchange(ref _lastTicks, now);
            // 暂停期间把计时基准不断顺延：本次暂停不消耗任何超时预算，也不计入空闲。
            if (_pauseGate.IsPaused)
            {
                // 暂停只冻结空闲计时与总预算，不能像真实进度那样补充预算。
                Interlocked.Exchange(ref _lastProgressTicks, now);
                return;
            }

            if (Volatile.Read(ref _idleEnabled) != 0 && _idleTimeoutMs > 0 &&
                now - Interlocked.Read(ref _lastProgressTicks) >= _idleTimeoutMs)
            {
                Cancel();
                return;
            }

            long remaining = Interlocked.Read(ref _remainingMs) - Math.Max(0, now - last);
            if (remaining <= 0)
            {
                Interlocked.Exchange(ref _remainingMs, 0);
                Cancel();
                return;
            }

            Interlocked.Exchange(ref _remainingMs, remaining);
        }

        public void SetIdleEnabled(bool enabled)
        {
            if (enabled)
            {
                long now = Environment.TickCount64;
                Interlocked.Exchange(ref _lastProgressTicks, now);
                Interlocked.Exchange(ref _lastTicks, now);
                Volatile.Write(ref _idleEnabled, 1);
            }
            else
            {
                Volatile.Write(ref _idleEnabled, 0);
            }
        }

        private void Cancel()
        {
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _timer.Dispose();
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
