using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using MofuCore.Config;
using Mofumofu.Launcher.Services.Agent;
using Mofumofu.Launcher.Services.Agent.Mcp;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 启动器自己作为 MCP 服务器：真实起一个本机端点，走 HTTP + JSON-RPC 验证握手、
/// 工具列表、工具调用，以及「默认只开放只读工具」「令牌不对一律拒绝」这两条约束。
/// </summary>
[Collection("AgentSettings")]
public class LauncherMcpServerTests
{
    private static HttpClient Client(string token)
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer " + token);
        return http;
    }

    private static async Task<JsonNode?> CallAsync(HttpClient http, string url, string method,
        JsonObject? parameters = null, long id = 1)
    {
        var message = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
        if (parameters is not null) message["params"] = parameters;

        using var content = new StringContent(message.ToJsonString(), Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await http.PostAsync(url, content);
        if (!response.IsSuccessStatusCode) return null;

        string body = await response.Content.ReadAsStringAsync();
        return body.Length == 0 ? null : JsonNode.Parse(body);
    }

    [Fact]
    public async Task ServesReadOnlyToolsOverLoopback()
    {
        string root = Path.Combine(AppContext.BaseDirectory, "test-data", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        YamlRead.DataRoot = root;
        Directory.CreateDirectory(AgentSettingsStore.RootDirectory);

        var settings = new AgentSettings();
        settings.McpServer.Enabled = true;
        LauncherMcpServer.Apply(settings);

        try
        {
            Assert.True(LauncherMcpServer.IsRunning);

            JsonNode endpoint = JsonNode.Parse(File.ReadAllText(LauncherMcpServer.EndpointFilePath))!;
            string url = endpoint["url"]!.GetValue<string>();
            string token = endpoint["token"]!.GetValue<string>();
            Assert.StartsWith("http://127.0.0.1:", url);

            using HttpClient http = Client(token);

            JsonNode? initialized = await CallAsync(http, url, "initialize");
            Assert.Equal("Mofumofu Launcher", initialized?["result"]?["serverInfo"]?["name"]?.GetValue<string>());

            JsonNode? listed = await CallAsync(http, url, "tools/list", new JsonObject(), 2);
            string[] names = listed?["result"]?["tools"]?.AsArray()
                .Select(tool => tool?["name"]?.GetValue<string>() ?? string.Empty).ToArray() ?? Array.Empty<string>();

            Assert.Contains("launcher.list_instances", names);
            Assert.Contains("launcher.get_status", names);
            Assert.Contains("memory.recall", names);
            Assert.DoesNotContain("launcher.launch_selected", names);
            Assert.DoesNotContain("ask_user", names);

            JsonNode? called = await CallAsync(http, url, "tools/call", new JsonObject
            {
                ["name"] = "launcher.list_instances",
                ["arguments"] = new JsonObject(),
            }, 3);

            Assert.False(called?["result"]?["isError"]?.GetValue<bool>() ?? true);
            Assert.NotEmpty(called?["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? string.Empty);

            // 令牌不对一律 401，不泄露任何工具信息。
            using HttpClient denied = Client("wrong-token");
            Assert.Null(await CallAsync(denied, url, "tools/list", new JsonObject(), 4));
        }
        finally
        {
            LauncherMcpServer.Stop();
        }
    }

    [Fact]
    public void StdioBridgeForwardsToRunningLauncher()
    {
        string root = Path.Combine(AppContext.BaseDirectory, "test-data", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        YamlRead.DataRoot = root;
        Directory.CreateDirectory(AgentSettingsStore.RootDirectory);

        var settings = new AgentSettings();
        settings.McpServer.Enabled = true;
        LauncherMcpServer.Apply(settings);

        try
        {
            var input = new StringBuilder();
            input.AppendLine(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "initialize" }.ToJsonString());
            input.AppendLine(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 2, ["method"] = "tools/list", ["params"] = new JsonObject() }.ToJsonString());
            input.AppendLine(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" }.ToJsonString());

            var output = new StringWriter();
            int exitCode = McpBridge.Run(new StringReader(input.ToString()), output);

            string[] responses = output.ToString()
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim()).ToArray();

            Assert.Equal(0, exitCode);
            Assert.Equal(2, responses.Length); // 通知不回响应。
            Assert.Contains("Mofumofu Launcher", responses[0]);
            Assert.Contains("launcher.list_instances", responses[1]);
        }
        finally
        {
            LauncherMcpServer.Stop();
        }
    }

    [Fact]
    public void WritesAreExposedOnlyWhenAllowed()
    {
        var settings = new AgentSettings();
        Assert.DoesNotContain(LauncherMcpServer.ResolveTools(settings), tool => tool.Risk != AgentToolRisk.Read);

        settings.McpServer.AllowWrites = true;
        Assert.Contains(LauncherMcpServer.ResolveTools(settings), tool => tool.Name == "launcher.launch_selected");
        // 交互式提问要界面里有人回答，外部工具用不了。
        Assert.DoesNotContain(LauncherMcpServer.ResolveTools(settings), tool => tool.Risk == AgentToolRisk.Interactive);
    }
}
