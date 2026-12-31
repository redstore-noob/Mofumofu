using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using MofuCore.Download;
using Xunit;

namespace MofuCore.Tests;

/// <summary>下载看门狗回归：持续传输的慢速大文件不能被固定的单次尝试总时长截断。</summary>
[Collection("MinecraftDownloadSharedState")]
public sealed class FastDownloaderWatchdogTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "test-data", "fast-downloader-watchdog-" + Guid.NewGuid().ToString("N"));

    public FastDownloaderWatchdogTests() => Directory.CreateDirectory(_root);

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
        for (int i = 0; i < data.Length; i++) data[i] = (byte)((i * 37 + 11) % 251);
        return data;
    }

    [Fact]
    public async Task Steady_slow_transfer_longer_than_attempt_timeout_completes_in_one_request()
    {
        byte[] data = CreatePayload(32 * 4096);
        string path = Path.Combine(_root, "steady-slow.bin");
        using var handler = new PacedHandler(data, chunkSize: 4096, delayMs: 90);
        using var client = new HttpClient(handler);
        FastDownloader.SetHttpForTests(client);
        // 每次尝试总预算只有 300ms，但持续有字节到达；整包约需 2.9 秒，远超三次短超时之和。
        FastDownloader.AttemptTimeoutForTests = TimeSpan.FromMilliseconds(300);
        FastDownloader.IdleTimeoutForTests = TimeSpan.FromSeconds(10);
        long reported = 0;

        await FastDownloader.DownloadFileAsync(
            new FastDownloadItem(
                "https://downloads.example/steady-slow.bin",
                path,
                data.Length,
                Sha256: Convert.ToHexStringLower(SHA256.HashData(data))),
            segments: 4,
            onBytes: bytes => Interlocked.Add(ref reported, bytes),
            CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(data, await File.ReadAllBytesAsync(path));
        Assert.Equal(data.Length, Interlocked.Read(ref reported));
        Assert.Equal(1, handler.RequestCount);
        Assert.False(File.Exists(path + ".mofu-resume"));
    }

    [Fact]
    public async Task Stalled_range_segment_falls_back_to_single_stream_download()
    {
        byte[] data = CreatePayload(8 * 1024 * 1024 + 128);
        string path = Path.Combine(_root, "segment-stall-fallback.bin");
        long segmentSize = data.Length / 4;
        long stalledStart = segmentSize * 3;
        int singleRequests = 0;
        using var handler = new DelegateRangeHandler(request =>
        {
            RangeItemHeaderValue? range = request.Headers.Range?.Ranges.FirstOrDefault();
            if (range is null || range.To is null)
            {
                Interlocked.Increment(ref singleRequests);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
            }
            int from = (int)range.From!.Value;
            int to = (int)range.To.Value;
            if (range.From.Value == stalledStart)
            {
                var stalled = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new StreamContent(new NeverStream()) };
                stalled.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, data.Length);
                return stalled;
            }
            var normal = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(data[from..(to + 1)]) };
            normal.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, data.Length);
            return normal;
        });
        using var client = new HttpClient(handler);
        FastDownloader.SetHttpForTests(client);
        FastDownloader.IdleTimeoutForTests = TimeSpan.FromMilliseconds(150);
        FastDownloader.AttemptTimeoutForTests = TimeSpan.FromSeconds(5);

        await FastDownloader.DownloadFileAsync(
            new FastDownloadItem("https://downloads.example/stall-segment.bin", path, data.Length,
                Convert.ToHexStringLower(SHA1.HashData(data))),
            segments: 4, onBytes: null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(data, await File.ReadAllBytesAsync(path));
        Assert.Equal(1, singleRequests);
    }

    [Fact]
    public async Task Stalled_range_segment_fallback_is_deterministic_over_repeated_rounds()
    {
        byte[] data = CreatePayload(8 * 1024 * 1024 + 256);
        long segmentSize = data.Length / 4;
        long stalledStart = segmentSize * 2;
        int singleRequests = 0;
        using var handler = new DelegateRangeHandler(request =>
        {
            RangeItemHeaderValue? range = request.Headers.Range?.Ranges.FirstOrDefault();
            if (range is null || range.To is null)
            {
                Interlocked.Increment(ref singleRequests);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
            }
            int from = (int)range.From!.Value;
            int to = (int)range.To.Value;
            if (range.From.Value == stalledStart)
            {
                var stalled = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new StreamContent(new NeverStream()) };
                stalled.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, data.Length);
                return stalled;
            }
            var normal = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(data[from..(to + 1)]) };
            normal.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, data.Length);
            return normal;
        });
        using var client = new HttpClient(handler);
        FastDownloader.SetHttpForTests(client);
        FastDownloader.IdleTimeoutForTests = TimeSpan.FromMilliseconds(120);
        FastDownloader.AttemptTimeoutForTests = TimeSpan.FromSeconds(4);

        const int rounds = 10;
        for (int round = 0; round < rounds; round++)
        {
            string path = Path.Combine(_root, $"segment-stall-fallback-{round}.bin");
            await FastDownloader.DownloadFileAsync(
                new FastDownloadItem("https://downloads.example/stall-segment-repeat.bin", path, data.Length,
                    Convert.ToHexStringLower(SHA1.HashData(data))),
                segments: 4, onBytes: null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(12));
            Assert.Equal(data, await File.ReadAllBytesAsync(path));
        }

        Assert.Equal(rounds, Volatile.Read(ref singleRequests));
    }

    private sealed class DelegateRangeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }

    private sealed class NeverStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    [Fact]
    public async Task Fast_downloader_identifies_itself_with_the_versioned_core_user_agent()
    {
        byte[] data = CreatePayload(8192);
        string path = Path.Combine(_root, "user-agent.bin");
        using var handler = new PacedHandler(data, chunkSize: 4096, delayMs: 0);
        using var client = new HttpClient(handler);
        FastDownloader.SetHttpForTests(client);

        await FastDownloader.DownloadFileAsync(
            new FastDownloadItem("https://downloads.example/user-agent.bin", path, data.Length,
                Sha256: Convert.ToHexStringLower(SHA256.HashData(data))),
            segments: 4,
            onBytes: null,
            CancellationToken.None);

        Assert.Equal(data, await File.ReadAllBytesAsync(path));
        string userAgent = Assert.Single(handler.UserAgents);
        Assert.Contains("MofuCore/" + MofuCoreInfo.Version, userAgent, StringComparison.Ordinal);
        Assert.Contains("(fast-downloader)", userAgent, StringComparison.Ordinal);
        Assert.DoesNotContain("MofumofuLauncher/1.0", userAgent, StringComparison.Ordinal);
    }

    private sealed class PacedHandler(byte[] data, int chunkSize, int delayMs) : HttpMessageHandler
    {
        public int RequestCount;
        public List<string> UserAgents { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref RequestCount);
            lock (UserAgents) UserAgents.Add(request.Headers.UserAgent.ToString());
            long from = request.Headers.Range?.Ranges.FirstOrDefault()?.From ?? 0;
            if (from < 0 || from > data.Length)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable));
            var response = new HttpResponseMessage(from == 0 ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                Content = new StreamContent(new PacedStream(data, (int)from, chunkSize, delayMs)),
            };
            response.Content.Headers.ContentLength = data.Length - from;
            if (from > 0)
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, data.Length - 1, data.Length);
            return Task.FromResult(response);
        }
    }

    private sealed class PacedStream(byte[] data, int start, int chunkSize, int delayMs) : Stream
    {
        private int _position = start;
        private int _reads;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length - start;
        public override long Position { get => _position - start; set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position >= data.Length) return 0;
            if (_reads++ > 0 && delayMs > 0)
                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
            int count = Math.Min(Math.Min(buffer.Length, chunkSize), data.Length - _position);
            data.AsSpan(_position, count).CopyTo(buffer.Span);
            _position += count;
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
