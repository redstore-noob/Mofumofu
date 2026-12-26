using System;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mofumofu.PluginProtocol;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 第三轮审计回归：RpcConnection 的入站请求生命周期。
/// 旧实现里 (1) 对端复用同一个请求 id 会覆盖 _incoming 里的取消令牌，
/// (2) 每个入站请求都无上限地 Task.Run，恶意/失控对端可以刷爆线程池，
/// (3) 出站请求没有任何可选超时，对端不回应时调用方可能永久等待。
/// </summary>
public sealed class Round3PluginProtocolTests
{
    private sealed class ConnectedPair : IDisposable
    {
        public ConnectedPair(TcpClient client, TcpClient server, RpcConnection serverRpc, RpcConnection clientRpc)
        {
            Client = client;
            Server = server;
            ServerRpc = serverRpc;
            ClientRpc = clientRpc;
        }

        public TcpClient Client { get; }
        public TcpClient Server { get; }
        public RpcConnection ServerRpc { get; }
        public RpcConnection ClientRpc { get; }

        public void Dispose()
        {
            try { ClientRpc.Dispose(); } catch { }
            try { ServerRpc.Dispose(); } catch { }
            try { Client.Dispose(); } catch { }
            try { Server.Dispose(); } catch { }
        }
    }

    private static async Task<ConnectedPair> ConnectPairAsync(
        Func<string, JsonElement?, CancellationToken, Task<object?>>? onRequest = null)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var client = new TcpClient();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Task connect = client.ConnectAsync(IPAddress.Loopback, port);
            TcpClient server = await listener.AcceptTcpClientAsync();
            await connect;

            var clientRpc = new RpcConnection(client.GetStream());
            var serverRpc = new RpcConnection(server.GetStream());
            if (onRequest is not null) serverRpc.OnRequest = onRequest;
            return new ConnectedPair(client, server, serverRpc, clientRpc);
        }
        finally
        {
            listener.Stop();
        }
    }

    private static async Task SendRawRequestAsync(Stream stream, long id, string method)
    {
        var message = new RpcMessage { Type = RpcMessageTypes.Request, Id = id, Method = method };
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message, ProtocolJson.Options);
        byte[] frame = new byte[4 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, payload.Length);
        payload.CopyTo(frame, 4);
        await stream.WriteAsync(frame);
        await stream.FlushAsync();
    }

    [Fact]
    public async Task Duplicate_incoming_request_id_is_rejected_instead_of_overwriting_active_request()
    {
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int invocations = 0;

        using ConnectedPair pair = await ConnectPairAsync(async (_, _, ct) =>
        {
            Interlocked.Increment(ref invocations);
            firstStarted.TrySetResult();
            await release.Task.WaitAsync(ct).ConfigureAwait(false);
            return (object?)"ok";
        });
        try
        {
            pair.ServerRpc.Start();
            pair.ClientRpc.Start();

            await SendRawRequestAsync(pair.Client.GetStream(), 7, "first");
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // 同一个 id 的第二个请求：旧实现直接覆盖 _incoming[7]，两个处理器都会执行。
            await SendRawRequestAsync(pair.Client.GetStream(), 7, "second");

            DateTime deadline = DateTime.UtcNow.AddSeconds(3);
            while (pair.ServerRpc.IsClosed == false && DateTime.UtcNow < deadline) await Task.Delay(20);

            Assert.Equal(1, Volatile.Read(ref invocations));
            Assert.True(pair.ServerRpc.IsClosed, "重复的请求 id 应视为协议违规并断开连接，而不是覆盖在途请求");
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task Incoming_request_count_is_bounded_and_flood_tears_down_connection()
    {
        FieldInfo? limitField = typeof(RpcConnection).GetField("MaxConcurrentIncomingRequests", BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(limitField);
        int limit = Assert.IsType<int>(limitField!.GetRawConstantValue());
        Assert.InRange(limit, 1, 4096);

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int invocations = 0;
        using ConnectedPair pair = await ConnectPairAsync(async (_, _, ct) =>
        {
            Interlocked.Increment(ref invocations);
            await release.Task.WaitAsync(ct).ConfigureAwait(false);
            return (object?)"ok";
        });
        try
        {
            pair.ServerRpc.Start();
            for (long id = 1; id <= limit; id++) await SendRawRequestAsync(pair.Client.GetStream(), id, "hold");

            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (Volatile.Read(ref invocations) < limit && DateTime.UtcNow < deadline) await Task.Delay(10);
            Assert.Equal(limit, Volatile.Read(ref invocations));
            Assert.False(pair.ServerRpc.IsClosed);

            // 第 limit+1 个在途请求必须被拒绝（旧实现会无限 Task.Run 直到线程池/内存耗尽）。
            await SendRawRequestAsync(pair.Client.GetStream(), limit + 1, "overflow");

            deadline = DateTime.UtcNow.AddSeconds(3);
            while (pair.ServerRpc.IsClosed == false && DateTime.UtcNow < deadline) await Task.Delay(20);

            Assert.True(pair.ServerRpc.IsClosed, "在途入站请求超过上限后应断开连接");
            Assert.Equal(limit, Volatile.Read(ref invocations));
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task Request_timeout_faults_pending_request_with_timeout_and_notifies_peer()
    {
        PropertyInfo? timeoutProperty = typeof(RpcConnection).GetProperty("RequestTimeout", BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(timeoutProperty);
        Assert.Equal(typeof(TimeSpan?), timeoutProperty!.PropertyType);

        var slowCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using ConnectedPair pair = await ConnectPairAsync(async (method, _, ct) =>
        {
            if (method == "slow")
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    slowCancelled.TrySetResult();
                    throw;
                }
            }
            return (object?)("pong:" + method);
        });
        try
        {
            pair.ServerRpc.Start();
            pair.ClientRpc.Start();
            timeoutProperty.SetValue(pair.ClientRpc, TimeSpan.FromMilliseconds(250));

            Assert.Equal("pong:fast", await pair.ClientRpc.RequestAsync<string>("fast", null).WaitAsync(TimeSpan.FromSeconds(5)));

            Exception? error = await Record.ExceptionAsync(() =>
                pair.ClientRpc.RequestAsync<string>("slow", null).WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.IsType<TimeoutException>(error);

            // 超时应通过 rpc.cancel 通知对端取消在途处理器。
            await slowCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // 单次超时不应拆掉整条连接。
            Assert.False(pair.ClientRpc.IsClosed);
            Assert.Equal("pong:again", await pair.ClientRpc.RequestAsync<string>("again", null).WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            // 超时后对端处理器仍在等取消，连接由 using 释放即可。
        }
    }
}
