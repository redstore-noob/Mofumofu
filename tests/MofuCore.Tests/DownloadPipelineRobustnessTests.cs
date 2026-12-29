using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using MofuCore.Download;
using MofuCore.Download.Cache;
using MofuCore.Download.ModpackFormats;
using MofuCore.Download.Minecraft;
using Xunit;

namespace MofuCore.Tests;

/// <summary>下载管线健壮性回归：元数据正文超时、暂停超时语义、暂停唤醒与 Windows 保留设备名。</summary>
[Collection("MinecraftDownloadSharedState")]
public sealed class DownloadPipelineRobustnessTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "test-data", "dl-robust-" + Guid.NewGuid().ToString("N"));

    public DownloadPipelineRobustnessTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        FastDownloader.SetHttpForTests(null);
        FastDownloader.AttemptTimeoutForTests = null;
        DownloadSourceProvider.SetHttpForTests(null);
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
    public async Task Metadata_attempt_timeout_also_applies_to_stalled_response_body()
    {
        byte[] okPayload = Encoding.UTF8.GetBytes("{\"ok\":true}");
        using var client = new HttpClient(new StallingMetadataHandler(okPayload));
        DownloadSourceProvider.SetHttpForTests(client);
        string cacheDir = Path.Combine(_root, "meta");
        MetadataCacheOptions options = new()
        {
            FreshFor = TimeSpan.FromMinutes(10),
            AttemptTimeout = TimeSpan.FromMilliseconds(150),
            MaxStale = TimeSpan.FromDays(1),
            Validator = bytes => bytes.Length > 0 && bytes[0] == (byte)'{',
        };

        // 第一个候选的响应头立即到达、正文永远卡住；AttemptTimeout 必须让正文读取超时并切换第二个候选。
        MetadataFetchResult result = await DownloadMetadataCache.FetchAsync(
                ["https://stall.example/a.json", "https://ok.example/b.json"], options, cacheDir)
            .WaitAsync(TimeSpan.FromSeconds(8));

        Assert.Equal(MetadataCacheStatus.Network, result.Status);
        Assert.Equal("https://ok.example/b.json", result.SourceUrl);
        Assert.Equal(okPayload, result.Content);
    }

    [Fact]
    public async Task Pause_gate_resume_never_loses_a_waiter_wakeup()
    {
        var gate = new PauseGate();
        const int waiterCount = 8;
        const int rounds = 80;
        var passed = new long[waiterCount];
        using var stop = new CancellationTokenSource();
        Task[] waiters = Enumerable.Range(0, waiterCount).Select(index => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                await gate.WaitAsync(stop.Token).ConfigureAwait(false);
                Interlocked.Increment(ref passed[index]);
                // 未暂停时 WaitAsync 同步返回；必须让出线程，否则 8 个自旋任务会占满 2 核 runner 的
                // 线程池，饿死测试自身的 Task.Delay 计时回调，把调度饥饿误报成“丢失唤醒”。
                await Task.Delay(1, stop.Token).ConfigureAwait(false);
            }
        })).ToArray();

        try
        {
            for (int round = 0; round < rounds; round++)
            {
                gate.Pause();
                // 必须等所有等待者真的挂到本次暂停信号上再取基线 / 恢复：固定 Task.Delay(2)
                // 在线程池繁忙时可能一个等待者都还没进入 WaitAsync，从而把“尚未挂起”误报成“丢失唤醒”。
                long parkDeadline = Environment.TickCount64 + 10_000;
                while (gate.ParkedWaiters < waiterCount)
                {
                    Assert.True(Environment.TickCount64 < parkDeadline,
                        $"第 {round} 轮暂停后仍有等待者没有挂起（{gate.ParkedWaiters}/{waiterCount}）。");
                    await Task.Delay(1);
                }

                long[] baseline = new long[waiterCount];
                for (int i = 0; i < waiterCount; i++) baseline[i] = Interlocked.Read(ref passed[i]);
                gate.Resume();
                // 恢复后每个等待者都必须能从 WaitAsync 返回并继续推进；丢失唤醒的等待者会卡在旧信号上。
                long deadline = Environment.TickCount64 + 10_000;
                while (true)
                {
                    bool allAdvanced = true;
                    for (int i = 0; i < waiterCount; i++)
                    {
                        if (Interlocked.Read(ref passed[i]) <= baseline[i])
                        {
                            allAdvanced = false;
                            break;
                        }
                    }

                    if (allAdvanced) break;
                    Assert.True(Environment.TickCount64 < deadline, $"第 {round} 轮恢复后仍有等待者未唤醒（丢失唤醒）。");
                    await Task.Delay(5);
                }
            }
        }
        finally
        {
            stop.Cancel();
            try
            {
                await Task.WhenAll(waiters);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    [Fact]
    public async Task Paused_download_is_not_aborted_when_pause_exceeds_attempt_timeout()
    {
        byte[] data = new byte[256 * 1024];
        for (int i = 0; i < data.Length; i++) data[i] = (byte)(i % 251);
        string path = Path.Combine(_root, "paused.bin");
        using var handler = new RangeHandler(data);
        using var client = new HttpClient(handler);
        FastDownloader.SetHttpForTests(client);
        FastDownloader.AttemptTimeoutForTests = TimeSpan.FromMilliseconds(600);

        var gate = new PauseGate();
        var pausedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int pausedOnce = 0;
        long reported = 0;
        Task download = FastDownloader.DownloadFileAsync(
            new FastDownloadItem(
                "https://downloads.example/paused.bin", path, data.Length,
                Sha256: Convert.ToHexStringLower(SHA256.HashData(data))),
            segments: 4,
            onBytes: bytes =>
            {
                Interlocked.Add(ref reported, bytes);
                if (bytes > 0 && Interlocked.Exchange(ref pausedOnce, 1) == 0)
                {
                    gate.Pause();
                    pausedSignal.TrySetResult();
                }
            },
            CancellationToken.None,
            pauseGate: gate);

        await pausedSignal.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            // 暂停 3 秒，远超单次尝试超时（600ms）：旧实现会在重试预算耗尽后于暂停期间直接失败。
            await Task.Delay(3000);
        }
        finally
        {
            gate.Resume();
        }

        await download.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(data, await File.ReadAllBytesAsync(path));
        Assert.Equal(data.Length, Interlocked.Read(ref reported));
    }

    [Theory]
    [InlineData("CON", "CON_")]
    [InlineData("con", "con_")]
    [InlineData("NUL.txt", "NUL_.txt")]
    [InlineData("COM1", "COM1_")]
    [InlineData("CONOUT$", "CONOUT$_")]
    public void Sanitized_instance_names_do_not_collide_with_windows_device_names(string raw, string expected)
    {
        Assert.Equal(expected, ArchivePathSafety.SanitizeInstanceName(raw, "fallback"));
    }

    [Fact]
    public void Reserved_device_name_fallback_is_also_sanitized_and_unique_name_is_usable()
    {
        Assert.Equal("NUL_", ArchivePathSafety.SanitizeInstanceName("...", "NUL"));
        string gameRoot = Path.Combine(_root, "game");
        Directory.CreateDirectory(Path.Combine(gameRoot, "versions"));
        string name = ArchivePathSafety.EnsureUniqueInstanceName(gameRoot, "CON.txt", reservedVersionId: "1.20.1");
        Assert.Equal("CON_.txt", name);
        string directory = Path.Combine(gameRoot, "versions", name);
        Directory.CreateDirectory(directory);
        Assert.True(Directory.Exists(directory));
        Assert.False(Directory.Exists(Path.Combine(gameRoot, "versions", "CON.txt")));
    }

    private sealed class StallingMetadataHandler(byte[] okPayload) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (string.Equals(request.RequestUri?.Host, "stall.example", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new StallingStream()),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(okPayload),
            });
        }
    }

    private sealed class StallingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class RangeHandler(byte[] data) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RangeItemHeaderValue? range = request.Headers.Range?.Ranges.FirstOrDefault();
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
