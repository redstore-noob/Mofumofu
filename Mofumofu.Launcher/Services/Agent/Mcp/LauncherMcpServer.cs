using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Mofumofu.Launcher.Controls;

namespace Mofumofu.Launcher.Services.Agent.Mcp;

/// <summary>
/// 启动器自己作为 MCP 服务器：只监听本机回环地址，把内置工具（实例列表、运行状态、模组清单、
/// 本地记忆等）开放给外部工具（Claude Code / Cursor / Cherry Studio 等）调用。
///
/// 工具 Handler 依赖 UI 线程，所以端点由正在运行的启动器提供；外部工具通过
/// <c>Mofumofu.Launcher.exe --mcp</c> 这个 stdio 桥接进程连进来（见 <see cref="McpBridge"/>）。
/// 默认只开放只读工具，写操作要玩家在设置里显式放开，并且每次调用都会在启动器里弹窗确认。
/// </summary>
public static class LauncherMcpServer
{
    private static readonly object Gate = new();

    private static TcpListener? _listener;
    private static CancellationTokenSource? _cts;
    private static string? _token;
    private static int _port;

    /// <summary>落盘的端点信息（端口 + 令牌），桥接进程据此连回启动器。</summary>
    public static string EndpointFilePath =>
        Path.Combine(AgentSettingsStore.RootDirectory, "mcp-server.json");

    public static bool IsRunning
    {
        get { lock (Gate) return _listener is not null; }
    }

    public static int Port
    {
        get { lock (Gate) return _port; }
    }

    public static string Endpoint => $"http://127.0.0.1:{Port}/mcp";

    public static string? Error { get; private set; }

    static LauncherMcpServer()
    {
        // 设置保存后按新配置重启端点（开关 / 端口 / 写权限都即时生效）。
        AgentSettingsStore.SettingsSaved += () => Apply(AgentSettingsStore.Load());
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Stop();
    }

    /// <summary>按设置启动 / 停止端点；已经是目标状态时什么都不做。</summary>
    public static void Apply(AgentSettings settings)
    {
        lock (Gate)
        {
            bool wanted = settings.McpServer.Enabled;
            if (!wanted)
            {
                StopCore();
                return;
            }

            if (_listener is not null && _port == settings.McpServer.Port && Error is null) return;
            StopCore();
            StartCore(Math.Clamp(settings.McpServer.Port, 0, 65535));
        }
    }

    public static void Stop()
    {
        lock (Gate) StopCore();
    }

    private static void StartCore(int wantedPort)
    {
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, wantedPort);
            listener.Start();
            _port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            _cts = new CancellationTokenSource();
            _listener = listener;
            WriteEndpointFile();
            Error = null;

            CancellationToken token = _cts.Token;
            _ = Task.Run(() => AcceptLoopAsync(listener, token), token);
        }
        catch (Exception error)
        {
            Error = "无法启动 MCP 服务端：" + error.Message;
            StopCore();
        }
    }

    private static void StopCore()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }

        _cts?.Dispose();
        _cts = null;
        _listener = null;
        _token = null;
        _port = 0;

        try
        {
            if (File.Exists(EndpointFilePath)) File.Delete(EndpointFilePath);
        }
        catch
        {
        }
    }

    private static void WriteEndpointFile()
    {
        var payload = new JsonObject
        {
            ["url"] = $"http://127.0.0.1:{_port}/mcp",
            ["token"] = _token,
        };

        AgentSettingsStore.AtomicWrite(EndpointFilePath, payload.ToJsonString());
    }

    private static async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                return; // 停止监听 / 进程退出。
            }

            _ = Task.Run(() => HandleAsync(client, cancellationToken), CancellationToken.None);
        }
    }

    private static async Task HandleAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 30000;
                client.SendTimeout = 30000;
                using NetworkStream stream = client.GetStream();

                (string method, string path, Dictionary<string, string> headers, byte[] body) =
                    await ReadRequestAsync(stream, cancellationToken).ConfigureAwait(false);

                if (!string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase) ||
                    !path.StartsWith("/mcp", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteAsync(stream, 404, "{\"error\":\"not found\"}", cancellationToken).ConfigureAwait(false);
                    return;
                }

                if (!Authorized(headers))
                {
                    await WriteAsync(stream, 401, "{\"error\":\"unauthorized\"}", cancellationToken).ConfigureAwait(false);
                    return;
                }

                JsonNode? message = JsonNode.Parse(Encoding.UTF8.GetString(body));
                JsonNode? response = await DispatchAsync(message, cancellationToken).ConfigureAwait(false);
                await (response is null
                        ? WriteAsync(stream, 202, string.Empty, cancellationToken)
                        : WriteAsync(stream, 200, response.ToJsonString(), cancellationToken))
                    .ConfigureAwait(false);
            }
            catch
            {
                // 连接中断 / 畸形请求：直接断开，客户端会重试或报错。
            }
        }
    }

    private static bool Authorized(Dictionary<string, string> headers)
    {
        string? token = _token;
        if (token is null) return false;
        if (!headers.TryGetValue("Authorization", out string? value)) return false;

        const string prefix = "Bearer ";
        if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;

        byte[] expected = Encoding.UTF8.GetBytes(token);
        byte[] actual = Encoding.UTF8.GetBytes(value[prefix.Length..].Trim());
        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    private static async Task<(string Method, string Path, Dictionary<string, string> Headers, byte[] Body)>
        ReadRequestAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var header = new MemoryStream();
        var one = new byte[1];
        int matched = 0;

        // 请求头很小，逐字节读到 \r\n\r\n 为止，避免多读进 body。
        while (matched < 4)
        {
            int read = await stream.ReadAsync(one.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
            if (read == 0) throw new IOException("连接已关闭。");
            header.WriteByte(one[0]);

            matched = one[0] switch
            {
                (byte)'\r' when matched is 0 or 2 => matched + 1,
                (byte)'\n' when matched is 1 or 3 => matched + 1,
                _ => 0,
            };
        }

        string[] lines = Encoding.UTF8.GetString(header.ToArray())
            .Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
        string[] first = lines.Length > 0 ? lines[0].Split(' ') : Array.Empty<string>();
        string method = first.Length > 0 ? first[0] : string.Empty;
        string path = first.Length > 1 ? first[1] : "/";

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;
            headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }

        int length = 0;
        if (headers.TryGetValue("Content-Length", out string? lengthText))
            int.TryParse(lengthText, out length);
        length = Math.Clamp(length, 0, 4 * 1024 * 1024);

        var body = new byte[length];
        int offset = 0;
        while (offset < length)
        {
            int read = await stream.ReadAsync(body.AsMemory(offset, length - offset), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0) break;
            offset += read;
        }

        return (method, path, headers, body);
    }

    private static async Task WriteAsync(NetworkStream stream, int status, string body,
        CancellationToken cancellationToken)
    {
        string reason = status switch
        {
            200 => "OK",
            202 => "Accepted",
            401 => "Unauthorized",
            404 => "Not Found",
            _ => "Bad Request",
        };

        byte[] payload = Encoding.UTF8.GetBytes(body);
        var head = new StringBuilder();
        head.Append("HTTP/1.1 ").Append(status).Append(' ').Append(reason).Append("\r\n");
        head.Append("Content-Type: application/json; charset=utf-8\r\n");
        head.Append("Content-Length: ").Append(payload.Length).Append("\r\n");
        head.Append("Connection: close\r\n\r\n");

        await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), cancellationToken).ConfigureAwait(false);
        if (payload.Length > 0)
            await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<JsonNode?> DispatchAsync(JsonNode? message, CancellationToken cancellationToken)
    {
        if (message is JsonArray batch)
        {
            var responses = new JsonArray();
            foreach (JsonNode? item in batch)
            {
                JsonNode? response = await HandleMessageAsync(item as JsonObject, cancellationToken).ConfigureAwait(false);
                if (response is not null) responses.Add(response);
            }

            return responses.Count == 0 ? null : responses;
        }

        return await HandleMessageAsync(message as JsonObject, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<JsonNode?> HandleMessageAsync(JsonObject? message, CancellationToken cancellationToken)
    {
        if (message is null) return null;

        string method = McpProtocol.Text(message["method"]) ?? string.Empty;
        JsonNode? id = message["id"]?.DeepClone();
        if (id is null) return null; // 通知：不需要响应。

        try
        {
            JsonNode result = method switch
            {
                "initialize" => InitializeResult(),
                "ping" => new JsonObject(),
                "tools/list" => new JsonObject { ["tools"] = ToolsArray() },
                "tools/call" => await CallToolAsync(message["params"] as JsonObject, cancellationToken).ConfigureAwait(false),
                _ => throw new InvalidOperationException("不支持的方法：" + method),
            };

            return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };
        }
        catch (Exception error)
        {
            return new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["error"] = new JsonObject { ["code"] = -32602, ["message"] = error.Message },
            };
        }
    }

    private static JsonObject InitializeResult() => new()
    {
        ["protocolVersion"] = McpProtocol.Version,
        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
        ["serverInfo"] = new JsonObject
        {
            ["name"] = "Mofumofu Launcher",
            ["version"] = typeof(LauncherMcpServer).Assembly.GetName().Version?.ToString() ?? "1.0.0",
        },
    };

    /// <summary>对外开放的工具：默认只读；写操作要玩家显式放开；交互式提问外部工具用不了。</summary>
    public static IReadOnlyList<AgentToolDefinition> ResolveTools(AgentSettings settings)
    {
        AgentToolRegistry registry = AgentToolRegistry.CreateDefault();
        return registry.Resolve(settings.Tools, trustEndpoint: true)
            .Where(tool => tool.Risk != AgentToolRisk.Interactive)
            // 任务计划是启动器内会话的界面状态，外部客户端没有对应面板，不对外开放。
            .Where(tool => tool.Name != AgentToolNames.UpdatePlan)
            .Where(tool => settings.McpServer.AllowWrites || tool.Risk == AgentToolRisk.Read)
            .ToList();
    }

    private static JsonArray ToolsArray()
    {
        var array = new JsonArray();
        foreach (AgentToolDefinition tool in ResolveTools(AgentSettingsStore.Load()))
        {
            array.Add(new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["inputSchema"] = tool.ParametersNode(),
            });
        }

        return array;
    }

    private static async Task<JsonNode> CallToolAsync(JsonObject? parameters, CancellationToken cancellationToken)
    {
        string name = McpProtocol.Text(parameters?["name"]) ?? string.Empty;
        AgentSettings settings = AgentSettingsStore.Load();
        AgentToolDefinition? tool = ResolveTools(settings)
            .FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));

        if (tool is null)
            throw new InvalidOperationException("没有这个工具，或它没有对外开放：" + name);

        var context = new AgentToolContext
        {
            AskAsync = (_, _, _, _) => throw new InvalidOperationException("外部工具不能向玩家提问。"),
            ConfirmAsync = ConfirmAsync,
            Model = "mcp",
            // 外部工具的写操作一律弹窗确认，不受「写入前先确认」开关影响。
            Settings = new AgentSettings
            {
                Tools = new AgentToolSettings
                {
                    Enabled = true,
                    LauncherControl = settings.Tools.LauncherControl,
                    ConfirmWrites = true,
                    TimeoutSeconds = settings.Tools.TimeoutSeconds,
                    DisabledTools = settings.Tools.DisabledTools,
                },
            },
            TrustEndpoint = true,
        };

        var call = new AgentToolCall
        {
            Id = "mcp",
            Name = tool.Name,
            ArgumentsJson = parameters?["arguments"]?.ToJsonString() ?? "{}",
        };

        (string content, bool isError) = await AgentToolRegistry.CreateDefault()
            .InvokeAsync(call, context, cancellationToken).ConfigureAwait(false);

        return new JsonObject
        {
            ["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = content } },
            ["isError"] = isError,
        };
    }

    /// <summary>写操作在启动器里弹窗确认；弹不出来或玩家拒绝都按拒绝处理（fail-closed）。</summary>
    private static Task<bool> ConfirmAsync(AgentToolDefinition tool, string arguments,
        CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                var panel = MofuDialog.Stack(420);
                panel.Children.Add(MofuDialog.Message("外部 MCP 工具想要执行这个操作："));
                panel.Children.Add(new TextBlock
                {
                    Text = tool.Name + (string.IsNullOrWhiteSpace(arguments) || arguments == "{}"
                        ? string.Empty
                        : " · " + arguments),
                    TextWrapping = TextWrapping.Wrap,
                });

                var allow = MofuDialog.Confirm("允许执行", () =>
                {
                    completion.TrySetResult(true);
                    MofuDialog.Close(panel);
                });
                var deny = MofuDialog.Cancel("拒绝", () =>
                {
                    completion.TrySetResult(false);
                    MofuDialog.Close(panel);
                });

                panel.Children.Add(MofuDialog.Footer(deny, allow));
                Shell.Dialog(panel, "确认外部工具调用");
            }
            catch
            {
                completion.TrySetResult(false);
            }
        });

        CancellationTokenRegistration registration = cancellationToken.Register(() => completion.TrySetResult(false));
        return completion.Task.ContinueWith(task =>
        {
            registration.Dispose();
            return task.Result;
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
