using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using MofuCore.Download;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 更新下载链路性能关键路径的回归：摘要随合并/写入一次算完、空闲连接快速放弃并断点续传、换源不丢分片。
/// 全部注入内存 HttpClient，不访问公网。
/// </summary>
[Collection("MinecraftDownloadSharedState")]
public sealed class FastDownloaderThroughputTests : IDisposable
{
    private const int SegmentedMinimum = 8 * 1024 * 1024;
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "test-data", "fast-downloader-throughput-" + Guid.NewGuid().ToString("N"));

    public FastDownloaderThroughputTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        FastDownloader.SetHttpForTests(null);
        FastDownloader.AttemptTimeoutForTests = null;
        FastDownloader.IdleTimeoutForTests = null;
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

    private static byte[] CreatePayload(int length)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < data.Length; i++) data[i] = (byte)((i * 31 + 7) % 251);
        return data;
    }

    [Fact]
    public async Task Segmented_download_verifies_sha1_sha256_and_sha512_in_a_single_merge_pass()
    {
        byte[] data = CreatePayload(SegmentedMinimum + 4096);
        string path = Path.Combine(_root, "segmented-all-hashes.bin");
        using var handler = new RangeHandler(data);
        using var client = new HttpClient(handler);
        FastDownloader.SetHttpForTests(client);

        long reported = 0;
        await FastDownloader.DownloadFileAsync(
            new FastDownloadItem(
                "https://downloads.example/update.exe",
                path,
                data.Length,
                Convert.ToHexStringLower(SHA1.HashData(data)),
                Sha256: Convert.ToHexStringLower(SHA256.HashData(data)),
                Sha512: Convert.ToHexStringLower(SHA512.HashData(data)),
                MaxBytes: data.Length + 1),
            segments: 4,
            onBytes: bytes => Interlocked.Add(ref reported, bytes),
            CancellationToken.None);

        Assert.Equal(data, await File.ReadAllBytesAsync(path));
        Assert.Equal(data.Length, reported);
        Assert.Equal(4, handler.RequestCount);
        Assert.False(File.Exists(path + ".part0"));
    }

    [Fact]
    public async Task Segmented_download_rejects_wrong_sha256_even_though_hash_was_computed_during_merge()
    {
        byte[] data = CreatePayload(SegmentedMinimum + 1024);
        string path = Path.Combine(_root, "segmented-bad-hash.bin");
        using var handler = new RangeHandler(data);
        using var client = new HttpClient(handler);
        FastDownloader.SetHttpForTests(client);
        FastDownloader.IdleTimeoutForTests = TimeSpan.FromSeconds(10);

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            FastDownloader.DownloadFileAsync(
                new FastDownloadItem(
                    "https://downloads.example/update.exe",
                    path,
                    data.Length,
                    Sha256: new string('0', 64)),
                segments: 4,
                onBytes: null,
                CancellationToken.None));

        Assert.Contains("SHA-256", error.InnerException?.Message ?? string.Empty);
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(path + ".part0"));
        Assert.Equal(12, handler.RequestCount);
    }

    [Fact]
    public async Task Idle_watchdog_abandons_stalled_connection_and_resumes_from_received_bytes()
    {
        byte[] data = CreatePayload(1024 * 1024 + 123);
        string path = Path.Combine(_root, "stalled.bin");
        using var handler = new StallThenServeHandler(data);
        using var client = new HttpClient(handler);
        FastDownloader.SetHttpForTests(client);
        // 总尝试超时设得很宽，只有空闲看门狗能在短时间救回来；旧实现会一直等到总超时。
        FastDownloader.AttemptTimeoutForTests = TimeSpan.FromSeconds(30);
        FastDownloader.IdleTimeoutForTests = TimeSpan.FromMilliseconds(150);

        long reported = 0;
        await FastDownloader.DownloadFileAsync(
            new FastDownloadItem(
                "https://downloads.example/stalled.bin",
                path,
                data.Length,
                Sha256: Convert.ToHexStringLower(SHA256.HashData(data))),
            segments: 4,
            onBytes: bytes => Interlocked.Add(ref reported, bytes),
            CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(8));

        Assert.Equal(data, await File.ReadAllBytesAsync(path));
        Assert.Equal(2, handler.RequestCount);
        Assert.Equal(64 * 1024, handler.ResumeFrom);
        Assert.Equal(data.Length, reported);
    }

    /// <summary>
    /// 第一个源每次响应只给 256KB 就掉线（重试 3 次累计每片 768KB），之后切到备用源。
    /// 开启 ResumeAcrossSources 时备用源应从已有分片偏移继续请求，而不是从 0 重下整包。
    /// </summary>
    [Fact]
    public async Task Switching_to_fallback_source_resumes_parts_when_enabled()
    {
        byte[] data = CreatePayload(SegmentedMinimum + 2048);
        string path = Path.Combine(_root, "cross-source-resume.bin");
        using var handler = new TwoHostHandler(data);
        using var client = new HttpClient(handler);
        FastDownloader.SetHttpForTests(client);
        FastDownloader.IdleTimeoutForTests = TimeSpan.FromSeconds(10);

        await FastDownloader.DownloadFileAsync(
            new FastDownloadItem(
                "https://primary.example/update.exe",
                path,
                data.Length,
                FallbackUrls: ["https://fallback.example/update.exe"],
                Sha256: Convert.ToHexStringLower(SHA256.HashData(data)))
            {
                ResumeAcrossSources = true,
            },
            segments: 4,
            onBytes: null,
            CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(data, await File.ReadAllBytesAsync(path));
        Assert.Equal(12, handler.PrimaryRequests);
        Assert.Equal(4, handler.FallbackRequests);
        Assert.All(handler.FallbackRanges, range => Assert.True(range.From > 0, $"fallback range from {range.From}"));
        Assert.True(handler.FallbackBytesServed < data.Length - 2 * 1024 * 1024,
            $"fallback served {handler.FallbackBytesServed} of {data.Length} bytes");
    }

    private sealed class RangeHandler(byte[] data) : HttpMessageHandler
    {
        public int RequestCount;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref RequestCount);
            var range = request.Headers.Range?.Ranges.FirstOrDefault();
            long from = range?.From ?? 0;
            long to = range?.To ?? data.Length - 1;
            return Task.FromResult(RangeResponse(data, from, to));
        }
    }

    private sealed class StallThenServeHandler(byte[] data) : HttpMessageHandler
    {
        public int RequestCount;
        public long? ResumeFrom;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            int call = Interlocked.Increment(ref RequestCount);
            var range = request.Headers.Range?.Ranges.FirstOrDefault();
            long from = range?.From ?? 0;
            long to = range?.To ?? data.Length - 1;
            if (call == 1)
            {
                var slow = new StallStream(data, from, to, 64 * 1024, cancellationToken);
                return Task.FromResult(RangeResponse(data, from, to, slow));
            }

            ResumeFrom = from;
            return Task.FromResult(RangeResponse(data, from, to));
        }
    }

    private sealed class TwoHostHandler(byte[] data) : HttpMessageHandler
    {
        public int PrimaryRequests;
        public int FallbackRequests;
        public long FallbackBytesServed;
        public List<(long From, long To)> FallbackRanges { get; } = [];
        private readonly object _gate = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            bool primary = request.RequestUri!.Host.Equals("primary.example", StringComparison.OrdinalIgnoreCase);
            var range = request.Headers.Range?.Ranges.FirstOrDefault();
            long from = range?.From ?? 0;
            long to = range?.To ?? data.Length - 1;
            if (primary)
            {
                Interlocked.Increment(ref PrimaryRequests);
                return Task.FromResult(RangeResponse(data, from, to, new FailAfterStream(data, from, to, 256 * 1024, cancellationToken)));
            }

            Interlocked.Increment(ref FallbackRequests);
            lock (_gate)
            {
                FallbackRanges.Add((from, to));
            }
            return Task.FromResult(RangeResponse(data, from, to, new FailAfterStream(data, from, to, -1, cancellationToken, n => Interlocked.Add(ref FallbackBytesServed, n))));
        }
    }

    private static HttpResponseMessage RangeResponse(byte[] data, long from, long to, Stream? content = null)
    {
        Stream body = content ?? new FailAfterStream(data, from, to, -1, CancellationToken.None);
        var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new StreamContent(body) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, data.Length);
        response.Content.Headers.ContentLength = to - from + 1;
        response.Headers.ETag = new EntityTagHeaderValue("\"mofu-throughput-test\"");
        return response;
    }

    /// <summary>按区间流式返回；failAfter &gt;= 0 时只给这么多字节后抛网络错误或（stall 时）挂起等待取消。</summary>
    private sealed class FailAfterStream : Stream
    {
        private readonly byte[] _data;
        private readonly long _from;
        private readonly long _length;
        private readonly long _failAfter;
        private readonly bool _stall;
        private readonly CancellationToken _stallToken;
        private readonly Action<int>? _onSent;
        private long _sent;

        public FailAfterStream(byte[] data, long from, long to, long failAfter, CancellationToken stallToken, Action<int>? onSent = null, bool stall = false)
        {
            _data = data;
            _from = from;
            _length = to - from + 1;
            _failAfter = failAfter;
            _stall = stall;
            _stallToken = stallToken;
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
                if (_stall) await Task.Delay(Timeout.Infinite, _stallToken).ConfigureAwait(false);
                throw new IOException("simulated network drop");
            }

            long available = _length - _sent;
            if (_failAfter >= 0) available = Math.Min(available, _failAfter - _sent);
            int count = (int)Math.Min(buffer.Length, available);
            if (count <= 0) return 0;
            _data.AsSpan((int)(_from + _sent), count).CopyTo(buffer.Span);
            _sent += count;
            _onSent?.Invoke(count);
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

    private sealed class StallStream : Stream
    {
        private readonly byte[] _data;
        private readonly long _from;
        private readonly long _length;
        private readonly long _limit;
        private readonly CancellationToken _stallToken;
        private long _sent;

        public StallStream(byte[] data, long from, long to, long limit, CancellationToken stallToken)
        {
            _data = data;
            _from = from;
            _length = to - from + 1;
            _limit = limit;
            _stallToken = stallToken;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _length;
        public override long Position { get => _sent; set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_sent >= _limit) await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            int count = (int)Math.Min(buffer.Length, _limit - _sent);
            _data.AsSpan((int)(_from + _sent), count).CopyTo(buffer.Span);
            _sent += count;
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

        protected override void Dispose(bool disposing)
        {
            // 连接被取消后不会真的挂起；流对象随响应释放。
            base.Dispose(disposing);
        }
    }
}
