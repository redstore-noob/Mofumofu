using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Mofumofu.Launcher.Services.Agent;
using Mofumofu.Launcher.Services.Agent.Mcp;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// MCP 端到端：起一个最小的假 MCP 服务器（HTTP + JSON-RPC），验证握手、工具发现、
/// 工具调用，以及「未授信端点不暴露 MCP 工具」这条安全约束。
/// </summary>
public class McpBridgeTests
{
    private sealed class FakeMcpServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();

        public string Url { get; }

        public FakeMcpServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Url = "http://127.0.0.1:" + port + "/mcp";
            _ = Task.Run(LoopAsync);
        }

        private async Task LoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token);
                }
                catch
                {
                    return;
                }

                _ = Task.Run(() => HandleAsync(client));
            }
        }

        private static async Task HandleAsync(TcpClient client)
        {
            try
            {
                using (client)
                await using (NetworkStream stream = client.GetStream())
                {
                    var header = new StringBuilder();
                    var one = new byte[1];
                    while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                    {
                        int read = await stream.ReadAsync(one);
                        if (read == 0) return;
                        header.Append((char)one[0]);
                    }

                    int length = 0;
                    foreach (string line in header.ToString().Split("\r\n"))
                    {
                        if (!line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) continue;
                        length = int.Parse(line["Content-Length:".Length..].Trim());
                    }

                    var body = new byte[length];
                    int offset = 0;
                    while (offset < length)
                    {
                        int read = await stream.ReadAsync(body.AsMemory(offset, length - offset));
                        if (read == 0) break;
                        offset += read;
                    }

                    string payload = Respond(Encoding.UTF8.GetString(body));
                    byte[] response = Encoding.UTF8.GetBytes(payload);

                    string status = payload.Length == 0 ? "202 Accepted" : "200 OK";
                    string headers = "HTTP/1.1 " + status + "\r\n" +
                                     (payload.Length == 0 ? string.Empty : "Content-Type: application/json\r\n") +
                                     "Content-Length: " + response.Length + "\r\nConnection: close\r\n\r\n";

                    await stream.WriteAsync(Encoding.UTF8.GetBytes(headers));
                    if (response.Length > 0) await stream.WriteAsync(response);
                    await stream.FlushAsync();
                }
            }
            catch
            {
                // 测试服务器：连接断了就算了。
            }
        }

        private static string Respond(string request)
        {
            JsonNode? message = JsonNode.Parse(request);
            if (message is not JsonObject obj) return string.Empty;

            string method = obj["method"]?.GetValue<string>() ?? string.Empty;
            JsonNode? id = obj["id"];
            if (id is null) return string.Empty; // 通知：202 空响应。

            JsonNode result = method switch
            {
                "initialize" => new JsonObject
                {
                    ["protocolVersion"] = "2024-11-05",
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = "fake", ["version"] = "1.0" },
                },
                "tools/list" => new JsonObject
                {
                    ["tools"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["name"] = "echo",
                            ["description"] = "把输入原样回显",
                            ["inputSchema"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["properties"] = new JsonObject
                                {
                                    ["text"] = new JsonObject { ["type"] = "string" },
                                },
                                ["required"] = new JsonArray { "text" },
                            },
                        },
                    },
                },
                "tools/call" => new JsonObject
                {
                    ["content"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "text",
                            ["text"] = "echo:" + (obj["params"]?["arguments"]?["text"]?.GetValue<string>() ?? string.Empty),
                        },
                    },
                    ["isError"] = false,
                },
                _ => new JsonObject(),
            };

            return new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id.DeepClone(),
                ["result"] = result,
            }.ToJsonString();
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            _cts.Dispose();
        }
    }

    private static AgentToolContext ToolContext(bool confirmWrites = false) => new()
    {
        AskAsync = (_, _, _, _) => Task.FromResult(string.Empty),
        ConfirmAsync = (_, _, _) => Task.FromResult(true),
        Settings = new AgentSettings
        {
            Tools = new AgentToolSettings { Enabled = true, ConfirmWrites = confirmWrites, TimeoutSeconds = 20 },
        },
        TrustEndpoint = true,
    };

    [Fact]
    public async Task HttpMcpServerToolsReachTheAgentRegistry()
    {
        using var server = new FakeMcpServer();
        var settings = new AgentSettings();
        settings.Mcp.Servers.Add(new McpServerConfig
        {
            Name = "测试服务器",
            Transport = McpTransport.Http,
            Url = server.Url,
            TimeoutSeconds = 15,
        });

        try
        {
            await AgentMcp.RefreshAsync(settings);

            McpServerStatus status = Assert.Single(AgentMcp.Status);
            Assert.True(status.Connected, status.Error);
            Assert.Equal(1, status.ToolCount);

            AgentToolRegistry registry = AgentToolRegistry.CreateDefault();
            registry.AddProvider(() => AgentMcp.Tools);

            AgentToolDefinition tool = Assert.Single(registry.All, item => item.Name.StartsWith("mcp_", StringComparison.Ordinal));
            Assert.StartsWith("mcp_", tool.Name);
            Assert.Contains("回显", tool.Description);
            Assert.True(tool.Risk == AgentToolRisk.Write);
            Assert.True(tool.RequiresConfirm, "未开免确认的 MCP 工具必须逐次确认");
            Assert.True(tool.ExposesLocalInfo, "默认按会读本机信息处理");

            (string content, bool isError) = await registry.InvokeAsync(
                new AgentToolCall { Id = "call-1", Name = tool.Name, ArgumentsJson = "{\"text\":\"hi\"}" },
                ToolContext(), CancellationToken.None);

            Assert.False(isError, content);
            Assert.Contains("echo:hi", content);
        }
        finally
        {
            await AgentMcp.RefreshAsync(new AgentSettings());
        }
    }

    [Fact]
    public async Task McpToolsStayHiddenFromUntrustedEndpoints()
    {
        using var server = new FakeMcpServer();
        var settings = new AgentSettings();
        settings.Mcp.Servers.Add(new McpServerConfig
        {
            Name = "测试服务器",
            Transport = McpTransport.Http,
            Url = server.Url,
        });

        try
        {
            await AgentMcp.RefreshAsync(settings);

            AgentToolRegistry registry = AgentToolRegistry.CreateDefault();
            registry.AddProvider(() => AgentMcp.Tools);

            IReadOnlyList<AgentToolDefinition> untrusted = registry.Resolve(
                new AgentToolSettings { Enabled = true }, trustEndpoint: false);
            Assert.DoesNotContain(untrusted, tool => tool.Name.StartsWith("mcp_", StringComparison.Ordinal));

            IReadOnlyList<AgentToolDefinition> trusted = registry.Resolve(
                new AgentToolSettings { Enabled = true }, trustEndpoint: true);
            Assert.Contains(trusted, tool => tool.Name.StartsWith("mcp_", StringComparison.Ordinal));

            // 玩家显式放开后，自定义端点也能用。
            settings.Mcp.AllowUntrustedEndpoints = true;
            await AgentMcp.RefreshAsync(settings);
            IReadOnlyList<AgentToolDefinition> opened = registry.Resolve(
                new AgentToolSettings { Enabled = true }, trustEndpoint: false);
            Assert.Contains(opened, tool => tool.Name.StartsWith("mcp_", StringComparison.Ordinal));
        }
        finally
        {
            await AgentMcp.RefreshAsync(new AgentSettings());
        }
    }

    [Fact]
    public async Task DisabledServerIsReportedWithoutConnecting()
    {
        var settings = new AgentSettings();
        settings.Mcp.Servers.Add(new McpServerConfig
        {
            Name = "停用的服务器",
            Enabled = false,
            Transport = McpTransport.Http,
            Url = "http://127.0.0.1:1/mcp",
        });

        try
        {
            await AgentMcp.RefreshAsync(settings);

            McpServerStatus status = Assert.Single(AgentMcp.Status);
            Assert.False(status.Enabled);
            Assert.False(status.Connected);
            Assert.Empty(AgentMcp.Tools);
        }
        finally
        {
            await AgentMcp.RefreshAsync(new AgentSettings());
        }
    }

    [Fact]
    public void CommandLineAndNameHelpersBehave()
    {
        Assert.Equal(new[] { "run", "my server.js", "--flag" },
            McpText.SplitArguments("run \"my server.js\" --flag"));
        Assert.Equal(new[] { "a", "b" }, McpText.SplitArguments("  a   b  "));
        Assert.Empty(McpText.SplitArguments("   "));

        Assert.Equal("my_server_1", McpText.Slug("my server/1"));
        Assert.Equal("tool", McpText.Slug("   "));

        Assert.Equal(new[] { ("KEY", "value") }, McpText.ParseEnvironment("KEY=value\nBROKEN\n=oops"));
        Assert.Equal(new[] { ("X-Token", "abc") }, McpText.ParseHeaders("X-Token: abc"));
    }

    [Fact]
    public void ConfigJsonImportReadsTheCommonShape()
    {
        const string json = """
        {
          "mcpServers": {
            "本地": { "command": "npx", "args": ["-y", "some server"], "env": { "TOKEN": "x" } },
            "远端": { "url": "https://example.com/mcp", "headers": { "Authorization": "Bearer y" }, "disabled": true }
          }
        }
        """;

        (IReadOnlyList<McpServerConfig> servers, string? error) = McpConfigJson.Parse(json);

        Assert.Null(error);
        Assert.Equal(2, servers.Count);

        McpServerConfig local = servers[0];
        Assert.Equal(McpTransport.Stdio, local.Transport);
        Assert.Equal("npx", local.Command);
        Assert.Equal("-y \"some server\"", local.Arguments);
        Assert.Equal("TOKEN=x", local.Environment);

        McpServerConfig remote = servers[1];
        Assert.Equal(McpTransport.Http, remote.Transport);
        Assert.Equal("https://example.com/mcp", remote.Url);
        Assert.Equal("Authorization: Bearer y", remote.Headers);
        Assert.False(remote.Enabled);

        (_, string? bad) = McpConfigJson.Parse("{ not json");
        Assert.NotNull(bad);
    }
}
