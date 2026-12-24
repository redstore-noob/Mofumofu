using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using MofuCore.Download;
using Xunit;

namespace MofuCore.Tests;

/// <summary>高速下载器的校验、分段与进度契约；通过测试 HTTP 接缝避免依赖外网。</summary>
[Collection("MinecraftDownloadSharedState")]
public sealed class FastDownloaderTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "test-data", "fast-downloader-" + Guid.NewGuid().ToString("N"));

    public FastDownloaderTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        FastDownloader.SetHttpForTests(null);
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

    [Fact]
    public async Task Single_download_verifies_all_hashes_and_reports_bytes()
    {
        byte[] data = Encoding.UTF8.GetBytes("fast downloader single connection payload");
        string path = Path.Combine(_root, "single.bin");
        using var handler = new RangeHandler(data);
        using var client = new HttpClient(handler);
        FastDownloader.SetHttpForTests(client);

        long reported = 0;
        await FastDownloader.DownloadFileAsync(
            new FastDownloadItem(
                "https://downloads.example/single.bin", path, data.Length,
                Convert.ToHexStringLower(SHA1.HashData(data)),
                Sha256: Convert.ToHexStringLower(SHA256.HashData(data)),
                Sha512: Convert.ToHexStringLower(SHA512.HashData(data)),
                MaxBytes: data.Length + 1),
            segments: 4,
            onBytes: bytes => Interlocked.Add(ref reported, bytes),
            CancellationToken.None);

        Assert.Equal(data, await File.ReadAllBytesAsync(path));
        Assert.Equal(data.Length, reported);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task Segmented_download_uses_bounded_range_requests_and_reports_progress()
    {
        const int length = 8 * 1024 * 1024 + 17;
        byte[] data = new byte[length];
        for (int i = 0; i < data.Length; i++) data[i] = (byte)(i % 251);
        string path = Path.Combine(_root, "segmented.bin");
        using var handler = new RangeHandler(data);
        using var client = new HttpClient(handler);
        FastDownloader.SetHttpForTests(client);

        long reported = 0;
        await FastDownloader.DownloadFileAsync(
            new FastDownloadItem(
                "https://downloads.example/segmented.bin", path, data.Length,
                Sha256: Convert.ToHexStringLower(SHA256.HashData(data))),
            segments: 4,
            onBytes: bytes => Interlocked.Add(ref reported, bytes),
            CancellationToken.None);

        Assert.Equal(length, new FileInfo(path).Length);
        Assert.Equal(data, await File.ReadAllBytesAsync(path));
        Assert.Equal(length, reported);
        Assert.Equal(4, handler.RequestCount);
        Assert.All(handler.Ranges, range => Assert.NotNull(range));
        Assert.False(File.Exists(path + ".part0"));
    }

    [Fact]
    public async Task Resumed_single_download_appends_to_existing_partial_file()
    {
        byte[] data = Encoding.UTF8.GetBytes("hello fast downloader");
        string path = Path.Combine(_root, "resume.bin");
        Directory.CreateDirectory(_root);
        await File.WriteAllBytesAsync(path, data[..5]);
        using var handler = new RangeHandler(data);
        using var client = new HttpClient(handler);
        FastDownloader.SetHttpForTests(client);

        await FastDownloader.DownloadFileAsync(
            new FastDownloadItem(
                "https://downloads.example/resume.bin", path, data.Length,
                Convert.ToHexStringLower(SHA1.HashData(data))),
            segments: 4,
            onBytes: null,
            CancellationToken.None);

        Assert.Equal(data, await File.ReadAllBytesAsync(path));
        Assert.Equal(1, handler.RequestCount);
        Assert.NotNull(handler.Ranges.Single());
        Assert.Equal(5, handler.Ranges.Single()!.From);
    }

    [Fact]
    public async Task Oversized_response_is_rejected_and_incomplete_file_cleaned_up()
    {
        byte[] data = new byte[4096];
        string path = Path.Combine(_root, "too-large.bin");
        using var handler = new RangeHandler(data);
        using var client = new HttpClient(handler);
        FastDownloader.SetHttpForTests(client);

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            FastDownloader.DownloadFileAsync(
                new FastDownloadItem("https://downloads.example/too-large.bin", path, data.Length, MaxBytes: 1024),
                segments: 4,
                onBytes: null,
                CancellationToken.None));

        Assert.Contains("超过单文件体积上限", error.InnerException?.Message ?? string.Empty);
        Assert.False(File.Exists(path));
        Assert.Equal(3, handler.RequestCount);
    }

    [Fact]
    public async Task Wrong_sha256_is_rejected_after_retries_without_leaving_file()
    {
        byte[] data = Encoding.UTF8.GetBytes("tampered payload");
        string path = Path.Combine(_root, "bad-hash.bin");
        using var handler = new RangeHandler(data);
        using var client = new HttpClient(handler);
        FastDownloader.SetHttpForTests(client);

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            FastDownloader.DownloadFileAsync(
                new FastDownloadItem("https://downloads.example/bad-hash.bin", path, data.Length,
                    Sha256: new string('0', 64)),
                segments: 4,
                onBytes: null,
                CancellationToken.None));

        Assert.Contains("SHA-256", error.InnerException?.Message ?? string.Empty);
        Assert.False(File.Exists(path));
        Assert.Equal(3, handler.RequestCount);
    }

    [Fact]
    public async Task Resumed_single_download_rejects_mismatched_content_range_and_restarts()
    {
        byte[] data = Encoding.UTF8.GetBytes("wrong content range should be discarded");
        string path = Path.Combine(_root, "wrong-range.bin");
        await File.WriteAllBytesAsync(path, data[..5]);
        int requests = 0;
        List<long?> ranges = [];
        using var handler = new DelegateHandler(request =>
        {
            requests++;
            ranges.Add(request.Headers.Range?.Ranges.FirstOrDefault()?.From);
            if (requests == 1)
            {
                // 请求从 5 开始，但服务端错误地从 0 返回整份内容。
                var wrong = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(data),
                };
                wrong.Content.Headers.ContentRange =
                    new ContentRangeHeaderValue(0, data.Length - 1, data.Length);
                return wrong;
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(data),
            };
        });
        using var client = new HttpClient(handler);
        FastDownloader.SetHttpForTests(client);

        await FastDownloader.DownloadFileAsync(
            new FastDownloadItem(
                "https://downloads.example/wrong-range.bin", path, data.Length,
                Convert.ToHexStringLower(SHA1.HashData(data))),
            segments: 4, onBytes: null, CancellationToken.None);

        Assert.Equal(data, await File.ReadAllBytesAsync(path));
        Assert.Equal(2, requests);
        Assert.Equal([5L, null], ranges);
    }

    [Fact]
    public async Task Missing_task_pause_gate_still_honors_global_download_pause()
    {
        MofuCore.Download.Minecraft.DownloadPauseGate.Pause();
        Task wait;
        try
        {
            wait = MofuCore.Download.Minecraft.ModLoaderInstaller.WaitForPauseAsync(
                null, CancellationToken.None);
            Assert.False(wait.IsCompleted);
        }
        finally
        {
            MofuCore.Download.Minecraft.DownloadPauseGate.Resume();
        }

        await wait.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(wait.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Guarded_redirect_copies_range_header_and_checks_every_hop()
    {
        byte[] data = Encoding.UTF8.GetBytes("guard redirect range payload");
        string path = Path.Combine(_root, "guarded.bin");
        Directory.CreateDirectory(_root);
        await File.WriteAllBytesAsync(path, data[..5]);
        List<string> hosts = [];
        List<long?> ranges = [];
        using var handler = new DelegateHandler(request =>
        {
            hosts.Add(request.RequestUri?.Host ?? string.Empty);
            long? from = request.Headers.Range?.Ranges.FirstOrDefault()?.From;
            ranges.Add(from);
            if (hosts.Count == 1)
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://8.8.8.8/guarded.bin");
                return redirect;
            }
            int start = (int)(from ?? 0);
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(data[start..]),
            };
            response.Content.Headers.ContentRange =
                new ContentRangeHeaderValue(start, data.Length - 1, data.Length);
            return response;
        });
        using var client = new HttpClient(handler);
        FastDownloader.SetHttpForTests(client);

        await FastDownloader.DownloadFileAsync(
            new FastDownloadItem("https://1.1.1.1/guarded.bin", path, data.Length,
                Convert.ToHexStringLower(SHA1.HashData(data)), GuardRedirects: true),
            segments: 4, onBytes: null, CancellationToken.None);

        Assert.Equal(data, await File.ReadAllBytesAsync(path));
        Assert.Equal(["1.1.1.1", "8.8.8.8"], hosts);
        Assert.Equal([5L, 5L], ranges);
    }

    [Fact]
    public async Task Guarded_download_rejects_private_redirect_target()
    {
        string path = Path.Combine(_root, "blocked-redirect.bin");
        using var handler = new DelegateHandler(_ =>
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("https://127.0.0.1/private.bin");
            return redirect;
        });
        using var client = new HttpClient(handler);
        FastDownloader.SetHttpForTests(client);

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            FastDownloader.DownloadFileAsync(
                new FastDownloadItem("https://1.1.1.1/public.bin", path, 0, GuardRedirects: true),
                segments: 4, onBytes: null, CancellationToken.None));

        Assert.Contains("不允许指向回环", error.InnerException?.Message ?? string.Empty);
        Assert.False(File.Exists(path));
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    private sealed class RangeHandler(byte[] data) : HttpMessageHandler
    {
        public int RequestCount;
        public List<RangeItemHeaderValue?> Ranges { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref RequestCount);
            RangeItemHeaderValue? range = request.Headers.Range?.Ranges.FirstOrDefault();
            Ranges.Add(range);
            if (range is not null)
            {
                int from = (int)(range.From ?? 0);
                int to = (int)(range.To ?? data.Length - 1);
                byte[] slice = data[from..(to + 1)];
                var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(slice),
                };
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, data.Length);
                return Task.FromResult(response);
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(data),
            });
        }
    }
}
