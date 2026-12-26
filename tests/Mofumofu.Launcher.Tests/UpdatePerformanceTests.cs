using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MofuCore.Config;
using MofuCore.Download;
using Mofumofu.Launcher.Services;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 更新系统性能关键路径的确定性离线回归：代理接口挂起/限流时不阻塞检查、默认线路下资产下载优先走
/// 项目 /dl/ 代理并保留直连退路、取消与网络失败保留分片供续传、校验失败仍整包清理。
/// 全部通过注入 HttpMessageHandler 驱动，不访问公网，也不碰用户真实更新目录。
/// </summary>
[Collection("AgentSettings")]
public sealed class UpdatePerformanceTests : IDisposable
{
    private const string AssetName = "Mofumofu-win-x64.exe";
    private const string DirectAsset = "https://github.com/redstore-noob/Mofumofu/releases/download/v9.9.9/" + AssetName;
    private const string ProxyAsset = "https://update.project-mofumofu.online/dl/redstore-noob/Mofumofu/releases/download/v9.9.9/" + AssetName;

    private readonly string _root;
    private readonly string _oldDataRoot;
    private readonly bool _oldSuppress;
    private readonly string _oldUpdateSource;

    public UpdatePerformanceTests()
    {
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "update-performance-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _oldDataRoot = YamlRead.DataRoot;
        _oldSuppress = LocalSettings.SuppressPersistence;
        _oldUpdateSource = LocalSettings.Current.UpdateSource;
        YamlRead.DataRoot = _root;
        LocalSettings.SuppressPersistence = true;
        LocalSettings.Current.UpdateSource = "proxy";
        GitHubUpdater.ResetForTests();
        GitHubUpdater.DirectoryOverrideForTests = Path.Combine(_root, "update");
    }

    public void Dispose()
    {
        FastDownloader.SetHttpForTests(null);
        FastDownloader.AttemptTimeoutForTests = null;
        FastDownloader.IdleTimeoutForTests = null;
        GitHubUpdater.ResetForTests();
        LocalSettings.Current.UpdateSource = _oldUpdateSource;
        LocalSettings.SuppressPersistence = _oldSuppress;
        YamlRead.DataRoot = _oldDataRoot;
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static string Digest(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private static string DigestOf(string text) => Digest(Encoding.UTF8.GetBytes(text));

    private static byte[] CreatePayload(int length)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < data.Length; i++) data[i] = (byte)((i * 31 + 7) % 251);
        return data;
    }

    private static string ReleaseListJson(string tag, string assetUrl, long size, string digest)
    {
        var payload = new[]
        {
            new
            {
                tag_name = tag,
                name = "Release " + tag,
                body = "notes",
                html_url = "https://github.com/redstore-noob/Mofumofu/releases/tag/" + tag,
                draft = false,
                assets = new[]
                {
                    new
                    {
                        name = AssetName,
                        size,
                        digest = "sha256:" + digest,
                        browser_download_url = assetUrl,
                    },
                },
            },
        };
        return JsonSerializer.Serialize(payload);
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static GitHubUpdater.ReleaseInfo Release(string tag, byte[] payload, string? assetUrl = null)
    {
        Assert.True(UpdateVersion.TryParse(tag, out UpdateVersion version));
        return new GitHubUpdater.ReleaseInfo(tag, "Release " + tag, "notes", assetUrl ?? DirectAsset, AssetName, payload.Length)
        {
            AssetDigest = "sha256:" + Digest(payload),
            Version = version,
        };
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("等待条件超时。");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task Slow_or_hanging_proxy_check_hedges_to_direct_without_waiting_for_timeout()
    {
        GitHubUpdater.HedgeDelay = TimeSpan.FromMilliseconds(120);
        var proxyCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new FakeUpdateApi(async (route, cancellationToken) =>
        {
            if (route == "proxy")
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(2500), cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    proxyCanceled.TrySetResult();
                    throw;
                }
                return JsonResponse(HttpStatusCode.ServiceUnavailable, "proxy down");
            }

            await Task.Delay(20, cancellationToken);
            return JsonResponse(HttpStatusCode.OK, ReleaseListJson("v9.9.9", DirectAsset, 321, DigestOf("payload")));
        });
        using var client = new HttpClient(handler);
        GitHubUpdater.ApiClientForTests = client;

        var watch = Stopwatch.StartNew();
        GitHubUpdater.ReleaseInfo? release = await GitHubUpdater.GetLatestAsync(UpdateChannel.Stable).WaitAsync(TimeSpan.FromSeconds(10));
        watch.Stop();

        Assert.NotNull(release);
        Assert.Equal("v9.9.9", release!.Tag);
        Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(1200),
            $"hedged check took {watch.ElapsedMilliseconds}ms; it must not wait for the 2.5s proxy delay");
        await proxyCanceled.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Fast_proxy_check_returns_before_hedge_and_never_starts_direct()
    {
        GitHubUpdater.HedgeDelay = TimeSpan.FromMilliseconds(250);
        using var handler = new FakeUpdateApi(async (route, cancellationToken) =>
        {
            await Task.Delay(20, cancellationToken);
            return route == "proxy"
                ? JsonResponse(HttpStatusCode.OK, ReleaseListJson("v9.9.9", ProxyAsset, 10, DigestOf("proxy")))
                : JsonResponse(HttpStatusCode.OK, ReleaseListJson("v9.9.8", DirectAsset, 10, DigestOf("direct")));
        });
        using var client = new HttpClient(handler);
        GitHubUpdater.ApiClientForTests = client;

        GitHubUpdater.ReleaseInfo? release = await GitHubUpdater.GetLatestAsync(UpdateChannel.Stable).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("v9.9.9", release?.Tag);
        Assert.Equal(1, handler.ProxyRequests);
        await Task.Delay(400);
        Assert.Equal(0, handler.GitHubRequests);
    }

    [Fact]
    public async Task Explicit_github_source_never_touches_proxy()
    {
        LocalSettings.Current.UpdateSource = "github";
        GitHubUpdater.HedgeDelay = TimeSpan.FromMilliseconds(50);
        using var handler = new FakeUpdateApi(async (route, cancellationToken) =>
        {
            await Task.Delay(15, cancellationToken);
            return route == "proxy"
                ? JsonResponse(HttpStatusCode.OK, ReleaseListJson("v9.9.9", ProxyAsset, 10, DigestOf("proxy")))
                : JsonResponse(HttpStatusCode.OK, ReleaseListJson("v9.9.8", DirectAsset, 10, DigestOf("direct")));
        });
        using var client = new HttpClient(handler);
        GitHubUpdater.ApiClientForTests = client;

        GitHubUpdater.ReleaseInfo? release = await GitHubUpdater.GetLatestAsync(UpdateChannel.Stable).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("v9.9.8", release?.Tag);
        Assert.Equal(0, handler.ProxyRequests);
        Assert.Equal(1, handler.GitHubRequests);
    }

    [Fact]
    public async Task Proxy_fast_failure_falls_back_to_direct_without_waiting_for_hedge()
    {
        GitHubUpdater.HedgeDelay = TimeSpan.FromSeconds(5);
        using var handler = new FakeUpdateApi(async (route, cancellationToken) =>
        {
            await Task.Delay(15, cancellationToken);
            return route == "proxy"
                ? new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{\"message\":\"API rate limit exceeded\"}") }
                : JsonResponse(HttpStatusCode.OK, ReleaseListJson("v9.9.8", DirectAsset, 10, DigestOf("direct")));
        });
        using var client = new HttpClient(handler);
        GitHubUpdater.ApiClientForTests = client;

        var watch = Stopwatch.StartNew();
        GitHubUpdater.ReleaseInfo? release = await GitHubUpdater.GetLatestAsync(UpdateChannel.Stable).WaitAsync(TimeSpan.FromSeconds(10));
        watch.Stop();
        Assert.Equal("v9.9.8", release?.Tag);
        Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(1200), $"fallback waited {watch.ElapsedMilliseconds}ms; should start immediately after proxy failure");
        Assert.Equal(1, handler.ProxyRequests);
        Assert.Equal(1, handler.GitHubRequests);
    }

    [Fact]
    public async Task Direct_failure_does_not_abort_a_slow_proxy_that_is_still_running()
    {
        GitHubUpdater.HedgeDelay = TimeSpan.FromMilliseconds(60);
        using var handler = new FakeUpdateApi(async (route, cancellationToken) =>
        {
            if (route == "proxy")
            {
                await Task.Delay(400, cancellationToken);
                return JsonResponse(HttpStatusCode.OK, ReleaseListJson("v9.9.9", ProxyAsset, 10, DigestOf("proxy")));
            }

            await Task.Delay(15, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("direct down") };
        });
        using var client = new HttpClient(handler);
        GitHubUpdater.ApiClientForTests = client;

        var watch = Stopwatch.StartNew();
        GitHubUpdater.ReleaseInfo? release = await GitHubUpdater.GetLatestAsync(UpdateChannel.Stable).WaitAsync(TimeSpan.FromSeconds(10));
        watch.Stop();
        Assert.Equal("v9.9.9", release?.Tag);
        Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(300), $"proxy result should win after {watch.ElapsedMilliseconds}ms");
        Assert.Equal(1, handler.ProxyRequests);
        Assert.Equal(1, handler.GitHubRequests);
    }

    [Fact]
    public async Task Both_routes_failing_reports_the_direct_route_error()
    {
        GitHubUpdater.HedgeDelay = TimeSpan.FromMilliseconds(50);
        using var handler = new FakeUpdateApi(async (route, cancellationToken) =>
        {
            await Task.Delay(15, cancellationToken);
            return route == "proxy"
                ? new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("proxy forbidden") }
                : new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("github down") };
        });
        using var client = new HttpClient(handler);
        GitHubUpdater.ApiClientForTests = client;

        UpdateException error = await Assert.ThrowsAsync<UpdateException>(() =>
            GitHubUpdater.GetLatestAsync(UpdateChannel.Stable).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(UpdateErrorKind.ServerError, error.Kind);
        Assert.Equal(1, handler.ProxyRequests);
        Assert.Equal(1, handler.GitHubRequests);
    }

    [Fact]
    public async Task Caller_cancellation_while_checking_propagates_cancellation()
    {
        using var handler = new FakeUpdateApi(async (_, cancellationToken) =>
        {
            await Task.Delay(5000, cancellationToken);
            return JsonResponse(HttpStatusCode.OK, "[]");
        });
        using var client = new HttpClient(handler);
        GitHubUpdater.ApiClientForTests = client;
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(80));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            GitHubUpdater.GetLatestAsync(UpdateChannel.Stable, cts.Token).WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void Asset_urls_prioritize_proxy_and_keep_validated_direct_fallback()
    {
        Assert.Equal(new[] { ProxyAsset, DirectAsset }, GitHubUpdater.ResolveAssetUrls(DirectAsset, UpdateSource.Proxy));
        Assert.Equal(new[] { ProxyAsset, DirectAsset }, GitHubUpdater.ResolveAssetUrls(ProxyAsset, UpdateSource.Proxy));
        Assert.Equal(new[] { DirectAsset }, GitHubUpdater.ResolveAssetUrls(DirectAsset, UpdateSource.GitHub));
        Assert.Empty(GitHubUpdater.ResolveAssetUrls("https://evil.example/update.exe", UpdateSource.Proxy));
        Assert.Empty(GitHubUpdater.ResolveAssetUrls("http://github.com/redstore-noob/Mofumofu/releases/download/v9.9.9/x.exe", UpdateSource.Proxy));
        Assert.Empty(GitHubUpdater.ResolveAssetUrls("https://github.com.evil.example/x.exe", UpdateSource.Proxy));
        Assert.Empty(GitHubUpdater.ResolveAssetUrls("https://github.com@evil.example/x.exe", UpdateSource.Proxy));
    }

    [Fact]
    public async Task Update_download_uses_proxy_route_even_when_release_asset_is_a_direct_github_url()
    {
        byte[] payload = CreatePayload(8 * 1024 * 1024 + 4096);
        GitHubUpdater.ReleaseInfo release = Release("v9.9.9", payload);
        using var server = new FakeAssetServer(payload);
        using var http = new HttpClient(server);
        FastDownloader.SetHttpForTests(http);
        FastDownloader.AttemptTimeoutForTests = TimeSpan.FromSeconds(15);
        FastDownloader.IdleTimeoutForTests = TimeSpan.FromSeconds(10);
        var progress = new RecordingProgress();

        string downloaded = await GitHubUpdater.DownloadAsync(release, progress).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(payload, await File.ReadAllBytesAsync(downloaded));
        Assert.True(server.ProxyRequests >= 4, $"proxy requests {server.ProxyRequests}");
        Assert.Equal(0, server.DirectRequests);
        Assert.Equal(payload.Length, server.ProxyBytesServed);
        Assert.Equal(0, server.DirectBytesServed);
        Assert.InRange(progress.Last, 99.99, 100.0);
        Assert.False(File.Exists(downloaded + ".mofu-update-resume"));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(downloaded)!, "*.part*"));
    }

    [Fact]
    public async Task Download_falls_back_to_direct_route_when_proxy_route_is_down()
    {
        byte[] payload = CreatePayload(8 * 1024 * 1024 + 4096);
        GitHubUpdater.ReleaseInfo release = Release("v9.9.9", payload);
        using var server = new FakeAssetServer(payload) { ProxyUnavailable = true };
        using var http = new HttpClient(server);
        FastDownloader.SetHttpForTests(http);
        FastDownloader.AttemptTimeoutForTests = TimeSpan.FromSeconds(15);
        FastDownloader.IdleTimeoutForTests = TimeSpan.FromSeconds(10);

        string downloaded = await GitHubUpdater.DownloadAsync(release, null).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(payload, await File.ReadAllBytesAsync(downloaded));
        Assert.True(server.DirectRequests >= 4, $"direct requests {server.DirectRequests}");
        Assert.Equal(payload.Length, server.DirectBytesServed);
        Assert.True(server.ProxyRequests >= 4, $"proxy attempts {server.ProxyRequests}");
    }

    [Fact]
    public async Task Network_failure_keeps_parts_and_retry_resumes_instead_of_restarting()
    {
        byte[] payload = CreatePayload(8 * 1024 * 1024 + 4096);
        GitHubUpdater.ReleaseInfo release = Release("v9.9.9", payload);
        using var server = new FakeAssetServer(payload)
        {
            ProxyFailAfterBytes = 256 * 1024,
            DirectFailAfterBytes = 0,
        };
        using var http = new HttpClient(server);
        FastDownloader.SetHttpForTests(http);
        FastDownloader.AttemptTimeoutForTests = TimeSpan.FromSeconds(15);
        FastDownloader.IdleTimeoutForTests = TimeSpan.FromSeconds(10);

        UpdateException error = await Assert.ThrowsAsync<UpdateException>(() =>
            GitHubUpdater.DownloadAsync(release, null).WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.NotEqual(UpdateErrorKind.ChecksumMismatch, error.Kind);

        string directory = GitHubUpdater.UpdateDirectory();
        string[] parts = Directory.GetFiles(directory, AssetName + ".part*").OrderBy(path => path, StringComparer.Ordinal).ToArray();
        Assert.Equal(4, parts.Length);
        long resumedBytes = parts.Sum(path => new FileInfo(path).Length);
        Assert.Equal(3 * 1024 * 1024, resumedBytes);
        Assert.Equal(3 * 1024 * 1024, server.ProxyBytesServed);
        Assert.True(File.Exists(Path.Combine(directory, AssetName + ".mofu-update-resume")));
        Assert.False(File.Exists(Path.Combine(directory, "update.json")));

        int directBeforeRetry = server.DirectRequests;
        server.FailEnabled = false;
        server.ResetByteCounters();

        string downloaded = await GitHubUpdater.DownloadAsync(release, null).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(payload, await File.ReadAllBytesAsync(downloaded));
        long secondPhaseBytes = server.ProxyBytesServed + server.DirectBytesServed;
        Assert.Equal(payload.Length - resumedBytes, secondPhaseBytes);
        Assert.Equal(directBeforeRetry, server.DirectRequests);
        Assert.True(secondPhaseBytes < payload.Length, "retry must resume from saved parts instead of re-serving the whole package");
        Assert.Empty(Directory.GetFiles(directory, "*.part*"));
        Assert.False(File.Exists(Path.Combine(directory, AssetName + ".mofu-update-resume")));
    }

    [Fact]
    public async Task Cancel_keeps_downloaded_parts_and_retry_resumes()
    {
        byte[] payload = CreatePayload(8 * 1024 * 1024 + 4096);
        GitHubUpdater.ReleaseInfo release = Release("v9.9.9", payload);
        using var server = new FakeAssetServer(payload)
        {
            ProxyFailAfterBytes = 64 * 1024,
            StallInsteadOfFail = true,
        };
        using var http = new HttpClient(server);
        FastDownloader.SetHttpForTests(http);
        FastDownloader.AttemptTimeoutForTests = TimeSpan.FromSeconds(15);
        FastDownloader.IdleTimeoutForTests = TimeSpan.FromSeconds(10);
        using var cts = new CancellationTokenSource();

        Task<string> download = GitHubUpdater.DownloadAsync(release, null, cts.Token);
        await WaitUntilAsync(() => server.ProxyBytesServed >= 4 * 64 * 1024 || download.IsCompleted, TimeSpan.FromSeconds(10));
        Assert.False(download.IsCompleted);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(TimeSpan.FromSeconds(5)));

        string directory = GitHubUpdater.UpdateDirectory();
        string[] parts = Directory.GetFiles(directory, AssetName + ".part*").OrderBy(path => path, StringComparer.Ordinal).ToArray();
        Assert.Equal(4, parts.Length);
        long resumedBytes = parts.Sum(path => new FileInfo(path).Length);
        Assert.True(resumedBytes >= 4 * 60 * 1024, $"resumed bytes after cancel: {resumedBytes}");
        Assert.True(File.Exists(Path.Combine(directory, AssetName + ".mofu-update-resume")));

        server.FailEnabled = false;
        server.ResetByteCounters();
        string downloaded = await GitHubUpdater.DownloadAsync(release, null).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(payload, await File.ReadAllBytesAsync(downloaded));
        long secondPhaseBytes = server.ProxyBytesServed + server.DirectBytesServed;
        Assert.True(secondPhaseBytes < payload.Length, "retry after cancel must resume from saved parts");
        Assert.Equal(payload.Length - resumedBytes, secondPhaseBytes);
    }

    private sealed class FakeUpdateApi(Func<string, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        private int _proxy;
        private int _github;

        public int ProxyRequests => Volatile.Read(ref _proxy);
        public int GitHubRequests => Volatile.Read(ref _github);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            bool proxy = request.RequestUri!.Host.Equals("update.project-mofumofu.online", StringComparison.OrdinalIgnoreCase);
            if (proxy) Interlocked.Increment(ref _proxy); else Interlocked.Increment(ref _github);
            return respond(proxy ? "proxy" : "github", cancellationToken);
        }
    }

    private sealed class RecordingProgress : IProgress<double>
    {
        private readonly object _gate = new();
        private double _last;

        public double Last
        {
            get { lock (_gate) return _last; }
        }

        public void Report(double value)
        {
            lock (_gate)
            {
                if (value > _last) _last = value;
            }
        }
    }

    /// <summary>
    /// 模拟更新包代理/直连的 Range 服务：可配置代理 503、指定字节数后掉线或挂起，以及按实际发出的字节计数。
    /// 每个响应都带同一个强 ETag，供 If-Range 断点校验通过。
    /// </summary>
    private sealed class FakeAssetServer(byte[] data) : HttpMessageHandler
    {
        private readonly byte[] _data = data;
        public long? ProxyFailAfterBytes { get; init; }
        public long? DirectFailAfterBytes { get; init; }
        public bool ProxyUnavailable { get; init; }
        public bool StallInsteadOfFail { get; init; }
        public volatile bool FailEnabled = true;
        public int ProxyRequests;
        public int DirectRequests;
        public long ProxyBytesServed;
        public long DirectBytesServed;

        public void ResetByteCounters()
        {
            Interlocked.Exchange(ref ProxyBytesServed, 0);
            Interlocked.Exchange(ref DirectBytesServed, 0);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            bool proxy = request.RequestUri!.Host.Equals("update.project-mofumofu.online", StringComparison.OrdinalIgnoreCase);
            if (proxy) Interlocked.Increment(ref ProxyRequests); else Interlocked.Increment(ref DirectRequests);

            if (proxy && ProxyUnavailable)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("proxy down") });
            }

            RangeItemHeaderValue? range = request.Headers.Range?.Ranges.FirstOrDefault();
            long from = range?.From ?? 0;
            long to = range?.To ?? (_data.Length - 1);
            long failAfter = -1;
            if (FailEnabled)
            {
                long? configured = proxy ? ProxyFailAfterBytes : DirectFailAfterBytes;
                if (configured is { } value) failAfter = value;
            }

            Action<int> onSent = proxy
                ? count => Interlocked.Add(ref ProxyBytesServed, count)
                : count => Interlocked.Add(ref DirectBytesServed, count);
            var stream = new RangedStream(_data, from, to, failAfter, failAfter >= 0 && StallInsteadOfFail, onSent);
            var response = new HttpResponseMessage(range is null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                Content = new StreamContent(stream),
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            if (range is not null)
            {
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, _data.Length);
            }
            response.Content.Headers.ContentLength = to - from + 1;
            response.Headers.ETag = new EntityTagHeaderValue("\"mofu-asset-v1\"");
            return Task.FromResult(response);
        }
    }

    private sealed class RangedStream : Stream
    {
        private readonly byte[] _data;
        private readonly long _from;
        private readonly long _length;
        private readonly long _failAfter;
        private readonly bool _stall;
        private readonly Action<int> _onSent;
        private long _sent;

        public RangedStream(byte[] data, long from, long to, long failAfter, bool stall, Action<int> onSent)
        {
            _data = data;
            _from = from;
            _length = to - from + 1;
            _failAfter = failAfter;
            _stall = stall;
            _onSent = onSent;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _length;
        public override long Position { get => _sent; set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_sent >= _length) return 0;
            if (_failAfter >= 0 && _sent >= _failAfter)
            {
                if (_stall) await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                throw new IOException("simulated network drop");
            }

            long available = _length - _sent;
            if (_failAfter >= 0) available = Math.Min(available, _failAfter - _sent);
            int count = (int)Math.Min(buffer.Length, available);
            if (count <= 0) return 0;
            _data.AsSpan((int)(_from + _sent), count).CopyTo(buffer.Span);
            _sent += count;
            _onSent(count);
            return count;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count)
            => ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
