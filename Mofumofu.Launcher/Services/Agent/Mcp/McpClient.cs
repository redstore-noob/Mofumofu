using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Mofumofu.Launcher.Services.Agent.Mcp;

internal sealed class McpException(string message) : Exception(message);

internal sealed record McpToolInfo(string Name, string Description, string InputSchema);

internal interface IMcpTransport : IAsyncDisposable
{
    Task<JsonNode?> RequestAsync(long id, string method, JsonNode? parameters, CancellationToken cancellationToken);

    Task NotifyAsync(string method, JsonNode? parameters, CancellationToken cancellationToken);
}

internal static class McpProtocol
{
    public const string Version = "2024-11-05";

    public static JsonObject BuildMessage(long? id, string method, JsonNode? parameters)
    {
        var message = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
        };

        if (id is not null) message["id"] = id.Value;
        if (parameters is not null) message["params"] = parameters;
        return message;
    }

    public static JsonNode? ReadResult(JsonNode? message, long id)
    {
        JsonObject? match = FindById(message, id);
        if (match is null) throw new McpException("MCP 服务器没有返回这条请求的结果。");

        if (match["error"] is JsonObject error)
            throw new McpException("MCP 错误：" + (Text(error["message"]) ?? error.ToJsonString()));

        return match["result"];
    }

    private static JsonObject? FindById(JsonNode? message, long id)
    {
        if (message is JsonObject single) return IdOf(single) == id ? single : null;

        if (message is JsonArray batch)
            foreach (JsonNode? item in batch)
                if (item is JsonObject candidate && IdOf(candidate) == id)
                    return candidate;

        return null;
    }

    private static long? IdOf(JsonObject message)
    {
        if (message["id"] is not JsonValue value) return null;
        if (value.TryGetValue<long>(out long number)) return number;
        if (value.TryGetValue<string>(out string? text) && long.TryParse(text, out long parsed)) return parsed;
        return null;
    }

    public static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out string? text) ? text : null;
}

/// <summary>行分隔 JSON-RPC over stdio：一条消息一行，响应按 id 配对。</summary>
internal sealed class McpStdioTransport : IMcpTransport
{
    private readonly Process _process;
    private readonly StreamWriter _writer;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly Dictionary<long, TaskCompletionSource<JsonNode?>> _pending = new();
    private readonly object _gate = new();
    private readonly StringBuilder _stderr = new();
    private int _disposed;

    public McpStdioTransport(McpServerConfig config)
    {
        string command = config.Command.Trim();
        if (command.Length == 0) throw new McpException("没有填写启动命令。");

        var info = new ProcessStartInfo
        {
            FileName = command,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };

        foreach (string argument in McpText.SplitArguments(config.Arguments))
            info.ArgumentList.Add(argument);

        if (!string.IsNullOrWhiteSpace(config.WorkingDirectory))
            info.WorkingDirectory = config.WorkingDirectory.Trim();

        foreach ((string key, string value) in McpText.ParseEnvironment(config.Environment))
            info.Environment[key] = value;

        _process = new Process { StartInfo = info };
        try
        {
            if (!_process.Start()) throw new McpException("无法启动进程：" + command);
        }
        catch (Exception error) when (error is not McpException)
        {
            _process.Dispose();
            throw new McpException($"无法启动进程「{command}」：{error.Message}");
        }

        _writer = _process.StandardInput;
        _ = Task.Run(ReadLoopAsync);
        _ = Task.Run(ReadErrorsAsync);
    }

    public async Task<JsonNode?> RequestAsync(long id, string method, JsonNode? parameters,
        CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate) _pending[id] = completion;

        try
        {
            await WriteAsync(McpProtocol.BuildMessage(id, method, parameters), cancellationToken).ConfigureAwait(false);
            using CancellationTokenRegistration registration = cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));
            return await completion.Task.ConfigureAwait(false);
        }
        finally
        {
            lock (_gate) _pending.Remove(id);
        }
    }

    public Task NotifyAsync(string method, JsonNode? parameters, CancellationToken cancellationToken) =>
        WriteAsync(McpProtocol.BuildMessage(null, method, parameters), cancellationToken);

    private async Task WriteAsync(JsonObject message, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0) throw new McpException("MCP 进程已经关闭。");

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _writer.WriteLineAsync(message.ToJsonString()).ConfigureAwait(false);
            await _writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw new McpException("写入 MCP 进程失败：" + error.Message + Tail());
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (true)
            {
                string? line = await _process.StandardOutput.ReadLineAsync().ConfigureAwait(false);
                if (line is null) break;
                if (line.Length == 0) continue;

                JsonNode? message;
                try
                {
                    message = JsonNode.Parse(line);
                }
                catch (JsonException)
                {
                    continue; // 服务器往 stdout 打的杂音，直接跳过。
                }

                if (message is not JsonObject obj || obj["id"] is null) continue; // 通知 / 服务器主动请求：不接。

                long id;
                TaskCompletionSource<JsonNode?>? completion;
                lock (_gate)
                {
                    if (obj["id"] is not JsonValue value || !value.TryGetValue<long>(out id)) continue;
                    if (!_pending.TryGetValue(id, out completion)) continue;
                }

                try
                {
                    completion.TrySetResult(McpProtocol.ReadResult(obj, id));
                }
                catch (Exception error)
                {
                    completion.TrySetException(error);
                }
            }
        }
        catch
        {
            // 进程被杀 / 管道断开：统一在下面把挂起请求全部失败掉。
        }
        finally
        {
            FailAll("MCP 进程已退出。" + Tail());
        }
    }

    private async Task ReadErrorsAsync()
    {
        try
        {
            while (true)
            {
                string? line = await _process.StandardError.ReadLineAsync().ConfigureAwait(false);
                if (line is null) break;

                lock (_gate)
                {
                    if (_stderr.Length > 4000) _stderr.Remove(0, _stderr.Length - 2000);
                    _stderr.AppendLine(line);
                }
            }
        }
        catch
        {
        }
    }

    private string Tail()
    {
        lock (_gate)
        {
            string text = _stderr.ToString().Trim();
            return text.Length == 0 ? string.Empty : "（stderr：" + (text.Length > 300 ? text[^300..] : text) + "）";
        }
    }

    private void FailAll(string message)
    {
        List<TaskCompletionSource<JsonNode?>> pending;
        lock (_gate)
        {
            pending = _pending.Values.ToList();
            _pending.Clear();
        }

        foreach (TaskCompletionSource<JsonNode?> completion in pending)
            completion.TrySetException(new McpException(message));
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return ValueTask.CompletedTask;

        FailAll("MCP 进程已关闭。");
        try
        {
            if (!_process.HasExited) _process.Kill(entireProcessTree: true);
        }
        catch
        {
        }

        try
        {
            _process.Dispose();
        }
        catch
        {
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>Streamable HTTP：请求走 POST，响应可能是 JSON，也可能是 SSE 流。</summary>
internal sealed class McpHttpTransport : IMcpTransport
{
    private readonly McpServerConfig _config;
    private readonly List<(string Name, string Value)> _headers;
    private string? _sessionId;

    public McpHttpTransport(McpServerConfig config)
    {
        _config = config;

        string url = config.Url.Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? parsed) ||
            (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
        {
            throw new McpException("MCP 地址无效，只支持 http / https。");
        }

        _headers = McpText.ParseHeaders(config.Headers);
    }

    public async Task<JsonNode?> RequestAsync(long id, string method, JsonNode? parameters,
        CancellationToken cancellationToken)
    {
        (string body, bool sse) = await PostAsync(McpProtocol.BuildMessage(id, method, parameters), cancellationToken)
            .ConfigureAwait(false);

        JsonNode? message;
        try
        {
            message = sse ? ParseSse(body, id) : JsonNode.Parse(body);
        }
        catch (JsonException error)
        {
            throw new McpException("MCP 响应不是合法 JSON：" + error.Message);
        }

        return McpProtocol.ReadResult(message, id);
    }

    public async Task NotifyAsync(string method, JsonNode? parameters, CancellationToken cancellationToken) =>
        await PostAsync(McpProtocol.BuildMessage(null, method, parameters), cancellationToken).ConfigureAwait(false);

    private async Task<(string Body, bool Sse)> PostAsync(JsonObject message, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _config.Url.Trim());
        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
        if (!string.IsNullOrEmpty(_sessionId)) request.Headers.TryAddWithoutValidation("Mcp-Session-Id", _sessionId);
        foreach ((string name, string value) in _headers) request.Headers.TryAddWithoutValidation(name, value);
        request.Content = new StringContent(message.ToJsonString(), Encoding.UTF8, "application/json");

        using HttpResponseMessage response = await AgentClient.Http
            .SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);

        if (response.Headers.TryGetValues("Mcp-Session-Id", out IEnumerable<string>? session))
            _sessionId = session.FirstOrDefault();

        if (!response.IsSuccessStatusCode)
            throw new McpException("HTTP " + (int)response.StatusCode + " · " + await AgentClient.ReadErrorAsync(response, cancellationToken).ConfigureAwait(false));

        string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        string? mediaType = response.Content.Headers.ContentType?.MediaType;
        bool sse = mediaType is not null && mediaType.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase);
        return (body, sse);
    }

    /// <summary>从 SSE 文本里找出带目标 id 的那条 JSON-RPC 消息。</summary>
    private static JsonNode? ParseSse(string body, long id)
    {
        var data = new StringBuilder();
        foreach (string raw in body.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None))
        {
            if (raw.Length == 0)
            {
                JsonNode? message = TryParse(data.ToString(), id);
                data.Clear();
                if (message is not null) return message;
                continue;
            }

            if (!raw.StartsWith("data:", StringComparison.Ordinal)) continue;
            if (data.Length > 0) data.Append('\n');
            data.Append(raw[5..].TrimStart());
        }

        return TryParse(data.ToString(), id);
    }

    private static JsonNode? TryParse(string payload, long id)
    {
        if (payload.Length == 0) return null;

        JsonNode? message;
        try
        {
            message = JsonNode.Parse(payload);
        }
        catch (JsonException)
        {
            return null;
        }

        if (message is JsonObject single)
            return single["id"] is JsonValue value && value.TryGetValue<long>(out long parsed) && parsed == id
                ? single
                : null;

        return message;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>一次 MCP 会话：握手、列工具、调用工具。</summary>
internal sealed class McpClient : IAsyncDisposable
{
    private const int MaxResultChars = 20000;

    private readonly McpServerConfig _config;
    private readonly IMcpTransport _transport;
    private long _nextId;

    private McpClient(McpServerConfig config, IMcpTransport transport)
    {
        _config = config;
        _transport = transport;
    }

    public static async Task<McpClient> ConnectAsync(McpServerConfig config, CancellationToken cancellationToken)
    {
        IMcpTransport transport = config.Transport == McpTransport.Http
            ? new McpHttpTransport(config)
            : new McpStdioTransport(config);

        var client = new McpClient(config, transport);
        try
        {
            await client.RequestAsync("initialize", new JsonObject
            {
                ["protocolVersion"] = McpProtocol.Version,
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject
                {
                    ["name"] = "Mofumofu Launcher",
                    ["version"] = "1.0.0",
                },
            }, cancellationToken).ConfigureAwait(false);

            await transport.NotifyAsync("notifications/initialized", new JsonObject(), cancellationToken)
                .ConfigureAwait(false);

            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<IReadOnlyList<McpToolInfo>> ListToolsAsync(CancellationToken cancellationToken)
    {
        JsonNode? result = await RequestAsync("tools/list", new JsonObject(), cancellationToken).ConfigureAwait(false);
        var tools = new List<McpToolInfo>();
        if (result?["tools"] is not JsonArray array) return tools;

        foreach (JsonNode? item in array)
        {
            if (item is not JsonObject tool) continue;

            string name = McpProtocol.Text(tool["name"]) ?? string.Empty;
            if (name.Length == 0) continue;

            tools.Add(new McpToolInfo(
                name,
                McpProtocol.Text(tool["description"]) ?? string.Empty,
                tool["inputSchema"]?.ToJsonString() ?? "{}"));
        }

        return tools;
    }

    public async Task<(string Text, bool IsError)> CallToolAsync(string name, JsonElement arguments,
        CancellationToken cancellationToken)
    {
        JsonNode? parsed = arguments.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            ? new JsonObject()
            : JsonNode.Parse(arguments.GetRawText());

        JsonNode? result = await RequestAsync("tools/call", new JsonObject
        {
            ["name"] = name,
            ["arguments"] = parsed ?? new JsonObject(),
        }, cancellationToken).ConfigureAwait(false);

        bool isError = result?["isError"] is JsonValue flag && flag.TryGetValue<bool>(out bool value) && value;
        string text = Flatten(result?["content"]);
        if (text.Length == 0 && result?["structuredContent"] is { } structured) text = structured.ToJsonString();
        if (text.Length == 0) text = "（工具没有返回内容）";
        if (text.Length > MaxResultChars) text = text[..MaxResultChars] + "\n…（内容过长，已截断）";
        return (text, isError);
    }

    private async Task<JsonNode?> RequestAsync(string method, JsonNode? parameters, CancellationToken cancellationToken)
    {
        long id = Interlocked.Increment(ref _nextId);
        int seconds = Math.Clamp(_config.TimeoutSeconds, 5, 300);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));

        try
        {
            return await _transport.RequestAsync(id, method, parameters, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new McpException($"MCP 服务器「{_config.DisplayName}」超过 {seconds} 秒没有响应。");
        }
    }

    private static string Flatten(JsonNode? content)
    {
        if (content is not JsonArray array) return McpProtocol.Text(content) ?? string.Empty;

        var parts = new List<string>();
        foreach (JsonNode? item in array)
        {
            if (item is not JsonObject block) continue;

            switch (McpProtocol.Text(block["type"]))
            {
                case "text":
                    parts.Add(McpProtocol.Text(block["text"]) ?? string.Empty);
                    break;
                case "resource":
                    parts.Add(McpProtocol.Text(block["resource"]?["text"]) ?? block["resource"]?.ToJsonString() ?? string.Empty);
                    break;
                case "image":
                    parts.Add("[图片内容]");
                    break;
                default:
                    parts.Add(block.ToJsonString());
                    break;
            }
        }

        return string.Join('\n', parts.Where(part => part.Length > 0));
    }

    public ValueTask DisposeAsync() => _transport.DisposeAsync();
}
