using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using MofuCore.Download;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 第三轮下载管线回归：FastDownloader 断点续传必须携带 If-Range 校验远端文件是否变更，
/// 远端变化时整份重下而不是把新旧内容拼在一起；服务端返回的 206 长度不符也必须判定为损坏并重下。
/// 全部通过本地 TcpListener 假 HTTP 服务器走真实网络路径，不访问外网、不注入 HttpMessageHandler。
/// </summary>
[Collection("MinecraftDownloadSharedState")]
public sealed class Round3DownloadResumeTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "test-data", "round3-download-resume-" + Guid.NewGuid().ToString("N"));

    public Round3DownloadResumeTests()
    {
        Directory.CreateDirectory(_root);
        FastDownloader.SetHttpForTests(null);
        FastDownloader.AttemptTimeoutForTests = null;
    }

    public void Dispose()
    {
        FastDownloader.SetHttpForTests(null);
        FastDownloader.AttemptTimeoutForTests = null;
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public async Task Resume_after_remote_file_changed_uses_if_range_and_restarts_instead_of_concatenating()
    {
        byte[] oldData = new byte[4096];
        byte[] newData = new byte[4096];
        for (int i = 0; i < oldData.Length; i++)
        {
            oldData[i] = (byte)('A' + i % 17);
            newData[i] = (byte)('a' + i % 19);
        }

        object gate = new();
        byte[] currentData = oldData;
        string currentEtag = "\"v1\"";
        var server = new LocalHttpServer(request =>
        {
            byte[] data;
            string etag;
            lock (gate)
            {
                data = currentData;
                etag = currentEtag;
            }

            bool hasRange = request.Headers.TryGetValue("Range", out string? rangeHeader);
            bool hasIfRange = request.Headers.TryGetValue("If-Range", out string? ifRange);
            if (hasRange && hasIfRange && !string.Equals(ifRange, etag, StringComparison.Ordinal))
            {
                // 远端文件已变化：按 RFC 忽略 Range 返回完整新内容。
                return FullResponse(data, etag);
            }

            ServerResponse response;
            if (hasRange)
            {
                long from = ParseRangeFrom(rangeHeader!);
                if (from >= data.Length)
                {
                    return new ServerResponse(416, [], null) { ContentLength = 0 };
                }

                byte[] slice = data[(int)from..];
                response = new ServerResponse(206, [("ETag", etag), ("Content-Range", $"bytes {from}-{data.Length - 1}/{data.Length}")], slice);
            }
            else
            {
                response = FullResponse(data, etag);
            }

            if (ReferenceEquals(data, oldData))
            {
                // 第一次下载只先吐 16 字节再停顿，让测试能在半途取消并留下断点。
                response = response with { FirstChunkSize = 16, ChunkDelay = TimeSpan.FromMilliseconds(400) };
            }

            return response;
        });
        await using (server)
        {
            string target = Path.Combine(_root, "changed-remote.bin");
            Uri url = new(server.BaseUri, "changed-remote.bin");

            using (var cancellation = new CancellationTokenSource())
            {
                long reported = 0;
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FastDownloader.DownloadFileAsync(
                    new FastDownloadItem(url.AbsoluteUri, target, oldData.Length),
                    segments: 4,
                    onBytes: bytes =>
                    {
                        if (Interlocked.Add(ref reported, bytes) > 0) cancellation.Cancel();
                    },
                    cancellationToken: cancellation.Token));
            }

            long partialLength = new FileInfo(target).Length;
            Assert.InRange(partialLength, 1, oldData.Length - 1);
            Assert.True(File.Exists(target + ".mofu-resume"), "中断下载应保留断点校验信息");

            lock (gate)
            {
                currentData = newData;
                currentEtag = "\"v2\"";
            }

            // 不传哈希（仅大小相同），旧实现会把旧文件前缀与新文件后缀拼成等长坏文件且视为成功。
            await FastDownloader.DownloadFileAsync(
                new FastDownloadItem(url.AbsoluteUri, target, newData.Length),
                segments: 4,
                onBytes: null,
                cancellationToken: CancellationToken.None);

            ServerRequest[] requests = [.. server.Requests];
            Assert.Equal(2, requests.Length);
            Assert.True(requests[1].Headers.ContainsKey("Range"), "续传请求应带 Range");
            Assert.Equal("\"v1\"", requests[1].Headers.GetValueOrDefault("If-Range"));
            Assert.Equal(newData, await File.ReadAllBytesAsync(target));
            Assert.False(File.Exists(target + ".mofu-resume"), "完成后应清理断点校验信息");
        }
    }

    [Fact]
    public async Task Truncated_206_resume_response_is_rejected_and_redownloaded_from_scratch()
    {
        byte[] data = Encoding.UTF8.GetBytes("0123456789abcdefghijklmnopqrst");
        int requests = 0;
        var server = new LocalHttpServer(request =>
        {
            int index = Interlocked.Increment(ref requests);
            if (index == 1)
            {
                // 请求从 10 开始，服务端声明 10-29/30 却只发 10 字节后正常关闭连接。
                return new ServerResponse(206, [("Content-Range", "bytes 10-29/30")], data[10..20])
                {
                    ContentLength = 10,
                };
            }

            return FullResponse(data, "\"fresh\"");
        });
        await using (server)
        {
            string target = Path.Combine(_root, "truncated-resume.bin");
            await File.WriteAllBytesAsync(target, data[..10]);
            Uri url = new(server.BaseUri, "truncated-resume.bin");

            await FastDownloader.DownloadFileAsync(
                new FastDownloadItem(url.AbsoluteUri, target),
                segments: 4,
                onBytes: null,
                cancellationToken: CancellationToken.None);

            Assert.Equal(data, await File.ReadAllBytesAsync(target));
            Assert.Equal(2, requests);
        }
    }

    private static ServerResponse FullResponse(byte[] data, string etag)
        => new(200, [("ETag", etag)], data);

    private static long ParseRangeFrom(string header)
    {
        string value = header.Trim();
        if (value.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) value = value[6..];
        int dash = value.IndexOf('-');
        if (dash <= 0) return 0;
        return long.TryParse(value[..dash], out long from) ? from : 0;
    }

    private sealed record ServerRequest(string Method, string Path, Dictionary<string, string> Headers);

    private sealed record ServerResponse(int Status, List<(string Name, string Value)> Headers, byte[]? Body)
    {
        public long? ContentLength { get; init; }
        public int FirstChunkSize { get; init; } = -1;
        public TimeSpan ChunkDelay { get; init; } = TimeSpan.Zero;
    }

    /// <summary>最小 HTTP/1.1 假服务器：每连接处理一个请求并 Connection: close，支持 Range / If-Range 语义。</summary>
    private sealed class LocalHttpServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Func<ServerRequest, ServerResponse> _responder;
        private readonly ConcurrentQueue<ServerRequest> _requests = new();
        private readonly Task _acceptLoop;

        public LocalHttpServer(Func<ServerRequest, ServerResponse> responder)
        {
            _responder = responder;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            BaseUri = new Uri($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/");
            _acceptLoop = AcceptLoopAsync();
        }

        public Uri BaseUri { get; }

        public IReadOnlyList<ServerRequest> Requests => _requests.ToArray();

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    break;
                }

                _ = Task.Run(() => HandleClientAsync(client));
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    NetworkStream stream = client.GetStream();
                    var raw = new List<byte>(1024);
                    byte[] single = new byte[1];
                    while (raw.Count < 32 * 1024)
                    {
                        int read = await stream.ReadAsync(single, _cts.Token).ConfigureAwait(false);
                        if (read <= 0) return;
                        raw.Add(single[0]);
                        int count = raw.Count;
                        if (count >= 4 && raw[count - 4] == 13 && raw[count - 3] == 10 &&
                            raw[count - 2] == 13 && raw[count - 1] == 10)
                        {
                            break;
                        }
                    }

                    string[] lines = Encoding.ASCII.GetString(raw.ToArray()).Split("\r\n");
                    string[] requestLine = lines[0].Split(' ');
                    if (requestLine.Length < 2) return;
                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    for (int index = 1; index < lines.Length; index++)
                    {
                        int colon = lines[index].IndexOf(':');
                        if (colon <= 0) continue;
                        headers[lines[index][..colon].Trim()] = lines[index][(colon + 1)..].Trim();
                    }

                    var request = new ServerRequest(requestLine[0], requestLine[1], headers);
                    _requests.Enqueue(request);
                    ServerResponse response = _responder(request);
                    byte[] body = response.Body ?? [];
                    var builder = new StringBuilder();
                    builder.Append("HTTP/1.1 ").Append(response.Status).Append(' ').Append(ReasonPhrase(response.Status)).Append("\r\n");
                    builder.Append("Connection: close\r\n");
                    foreach ((string name, string value) in response.Headers)
                    {
                        builder.Append(name).Append(": ").Append(value).Append("\r\n");
                    }

                    builder.Append("Content-Length: ").Append(response.ContentLength ?? body.Length).Append("\r\n\r\n");
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(builder.ToString()), _cts.Token).ConfigureAwait(false);
                    if (response.Body is not null)
                    {
                        int first = response.FirstChunkSize > 0 ? Math.Min(response.FirstChunkSize, body.Length) : body.Length;
                        if (first > 0)
                        {
                            await stream.WriteAsync(body.AsMemory(0, first), _cts.Token).ConfigureAwait(false);
                            await stream.FlushAsync(_cts.Token).ConfigureAwait(false);
                        }

                        if (first < body.Length)
                        {
                            await Task.Delay(response.ChunkDelay, _cts.Token).ConfigureAwait(false);
                            await stream.WriteAsync(body.AsMemory(first), _cts.Token).ConfigureAwait(false);
                        }

                        await stream.FlushAsync(_cts.Token).ConfigureAwait(false);
                    }
                }
                catch
                {
                    // 客户端取消 / 断开属于预期路径。
                }
            }
        }

        private static string ReasonPhrase(int status) => status switch
        {
            200 => "OK",
            206 => "Partial Content",
            416 => "Range Not Satisfiable",
            _ => "Status",
        };

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try
            {
                await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch
            {
            }

            _cts.Dispose();
        }
    }
}
