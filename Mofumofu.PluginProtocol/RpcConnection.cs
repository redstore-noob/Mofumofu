using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text.Json;

namespace Mofumofu.PluginProtocol;

/// <summary>
/// 基于流（命名管道）的双向 JSON-RPC 连接。
/// 帧格式：4 字节小端长度 + UTF-8 JSON 信封。
/// 读取循环只做分发不阻塞：收到请求时在线程池上执行处理器，因此双方都可以在处理一个请求的过程中再向对方发起请求（嵌套调用不会死锁）。
/// </summary>
public sealed class RpcConnection : IDisposable
{
    /// <summary>单条消息上限（32 MiB）。超过视为协议违规，直接断开连接。</summary>
    public const int MaxMessageBytes = 32 * 1024 * 1024;

    private readonly Stream _stream;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement?>> _pending = new();
    private readonly ConcurrentDictionary<long, CancellationTokenSource> _incoming = new();
    private readonly CancellationTokenSource _lifetime = new();
    private long _nextId;
    private int _closed;
    private Task? _readLoop;

    public RpcConnection(Stream stream)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
    }

    /// <summary>处理对端发来的请求；返回结果对象（序列化为 Result），抛出的异常会打包成 Error 回传。</summary>
    public Func<string, JsonElement?, CancellationToken, Task<object?>>? OnRequest { get; set; }

    /// <summary>处理对端发来的通知（无需响应）。</summary>
    public Action<string, JsonElement?>? OnNotify { get; set; }

    /// <summary>连接断开时触发一次；参数为异常，正常关闭时为 null。</summary>
    public event Action<Exception?>? Closed;

    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    public void Start()
    {
        _readLoop = Task.Run(ReadLoopAsync);
    }

    public async Task<JsonElement?> RequestAsync(string method, object? parameters, CancellationToken cancellationToken = default)
    {
        if (IsClosed) throw new RpcRemoteException(RpcErrorCodes.Failed, "连接已关闭。");

        long id = Interlocked.Increment(ref _nextId);
        var completion = new TaskCompletionSource<JsonElement?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = completion;
        // 关闭与登记可能并发：Shutdown 先置 _closed 再遍历 _pending。若本请求在遍历之后才登记，
        // 就再也不会有人来完成它；这里登记后复查一次，关掉这道窗口，避免调用方永久等待。
        if (IsClosed)
        {
            _pending.TryRemove(id, out _);
            throw new RpcRemoteException(RpcErrorCodes.Failed, "连接已关闭。");
        }

        using CancellationTokenRegistration registration = cancellationToken.Register(() =>
        {
            if (_pending.TryRemove(id, out TaskCompletionSource<JsonElement?>? source))
            {
                source.TrySetCanceled(cancellationToken);
                _ = NotifyAsync("rpc.cancel", new { id });
            }
        });

        try
        {
            await SendAsync(new RpcMessage
            {
                Type = RpcMessageTypes.Request,
                Id = id,
                Method = method,
                Params = ProtocolJson.ToElement(parameters),
            }, cancellationToken).ConfigureAwait(false);

            return await completion.Task.ConfigureAwait(false);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    public async Task<T?> RequestAsync<T>(string method, object? parameters, CancellationToken cancellationToken = default)
    {
        JsonElement? result = await RequestAsync(method, parameters, cancellationToken).ConfigureAwait(false);
        if (result is null) return default;
        return result.Value.Deserialize<T>(ProtocolJson.Options);
    }

    public Task NotifyAsync(string method, object? parameters = null)
    {
        if (IsClosed) return Task.CompletedTask;
        return SendAsync(new RpcMessage
        {
            Type = RpcMessageTypes.Notify,
            Method = method,
            Params = ProtocolJson.ToElement(parameters),
        }, CancellationToken.None);
    }

    private async Task SendAsync(RpcMessage message, CancellationToken cancellationToken)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message, ProtocolJson.Options);
        if (payload.Length > MaxMessageBytes)
        {
            throw new RpcRemoteException(RpcErrorCodes.Failed, "消息超过大小上限。");
        }

        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
            await _stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task ReadLoopAsync()
    {
        Exception? failure = null;
        try
        {
            byte[] header = new byte[4];
            while (!_lifetime.IsCancellationRequested)
            {
                await _stream.ReadExactlyAsync(header, _lifetime.Token).ConfigureAwait(false);
                int length = BinaryPrimitives.ReadInt32LittleEndian(header);
                if (length <= 0 || length > MaxMessageBytes)
                {
                    failure = new RpcRemoteException(RpcErrorCodes.Violation, "收到的消息长度非法：" + length);
                    break;
                }

                byte[] payload = new byte[length];
                await _stream.ReadExactlyAsync(payload, _lifetime.Token).ConfigureAwait(false);

                RpcMessage? message;
                try
                {
                    message = JsonSerializer.Deserialize<RpcMessage>(payload, ProtocolJson.Options);
                }
                catch (JsonException error)
                {
                    failure = error;
                    break;
                }

                if (message is null) continue;
                HandleMessage(message);
            }
        }
        catch (OperationCanceledException)
        {
            // 主动关闭。
        }
        catch (Exception error) when (error is EndOfStreamException or IOException or ObjectDisposedException)
        {
            // 对端退出 / 管道断开。
        }
        catch (Exception error)
        {
            failure = error;
        }

        Shutdown(failure);
    }

    private void HandleMessage(RpcMessage message)
    {
        switch (message.Type)
        {
            case RpcMessageTypes.Response:
                if (_pending.TryRemove(message.Id, out TaskCompletionSource<JsonElement?>? completion))
                {
                    if (message.Error is { } error)
                    {
                        completion.TrySetException(new RpcRemoteException(error.Code, error.Message, error.Detail));
                    }
                    else
                    {
                        completion.TrySetResult(message.Result);
                    }
                }
                break;

            case RpcMessageTypes.Notify:
                if (message.Method == "rpc.cancel")
                {
                    // 取消通知只是尽力而为的提示：参数损坏时忽略即可，不能让一条畸形通知
                    // 把整个读取循环（进而整条连接）带崩。
                    long cancelledId;
                    try { cancelledId = ProtocolJson.FromElement<CancelPayload>(message.Params)?.Id ?? 0; }
                    catch (JsonException) { break; }
                    if (_incoming.TryGetValue(cancelledId, out CancellationTokenSource? source))
                    {
                        try { source.Cancel(); } catch (ObjectDisposedException) { }
                    }
                }
                else
                {
                    try { OnNotify?.Invoke(message.Method ?? string.Empty, message.Params); }
                    catch { /* 通知处理器自己负责兜底 */ }
                }
                break;

            case RpcMessageTypes.Request:
                _ = Task.Run(() => HandleRequestAsync(message));
                break;
        }
    }

    private async Task HandleRequestAsync(RpcMessage message)
    {
        long id = message.Id;
        string method = message.Method ?? string.Empty;
        using var cancellation = new CancellationTokenSource();
        _incoming[id] = cancellation;
        RpcMessage response;
        try
        {
            object? result = OnRequest is null
                ? throw new RpcRemoteException(RpcErrorCodes.NotSupported, "对端未提供请求处理器。")
                : await OnRequest(method, message.Params, cancellation.Token).ConfigureAwait(false);

            response = new RpcMessage
            {
                Type = RpcMessageTypes.Response,
                Id = id,
                Result = ProtocolJson.ToElement(result),
            };
        }
        catch (OperationCanceledException)
        {
            response = new RpcMessage
            {
                Type = RpcMessageTypes.Response,
                Id = id,
                Error = new RpcError { Code = RpcErrorCodes.Cancelled, Message = "操作已取消。" },
            };
        }
        catch (RpcRemoteException error)
        {
            response = new RpcMessage
            {
                Type = RpcMessageTypes.Response,
                Id = id,
                Error = new RpcError { Code = error.Code, Message = error.Message, Detail = error.Detail },
            };
        }
        catch (Exception error)
        {
            response = new RpcMessage
            {
                Type = RpcMessageTypes.Response,
                Id = id,
                Error = new RpcError { Code = RpcErrorCodes.Failed, Message = error.Message, Detail = error.ToString() },
            };
        }
        finally
        {
            _incoming.TryRemove(id, out _);
        }

        try
        {
            await SendAsync(response, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // 回传失败说明连接已断，读取循环会收尾。
        }
    }

    private void Shutdown(Exception? failure)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;

        try { _lifetime.Cancel(); } catch (ObjectDisposedException) { }
        foreach (var pair in _pending)
        {
            pair.Value.TrySetException(new RpcRemoteException(RpcErrorCodes.Failed, "连接已断开：" + (failure?.Message ?? "对端关闭")));
        }
        _pending.Clear();
        foreach (var pair in _incoming)
        {
            try { pair.Value.Cancel(); } catch (ObjectDisposedException) { }
        }
        _incoming.Clear();

        try { _stream.Dispose(); } catch { }
        // 关闭回调属于观察者代码：它抛异常不能反过来让 Dispose / 读取循环收尾失败。
        try { Closed?.Invoke(failure); } catch (Exception error) { System.Diagnostics.Trace.TraceError("[RpcConnection] Closed 处理器异常：" + error); }
    }

    public void Dispose()
    {
        Shutdown(null);
        _lifetime.Dispose();
        _writeGate.Dispose();
    }

    private sealed class CancelPayload
    {
        public long Id { get; set; }
    }
}
