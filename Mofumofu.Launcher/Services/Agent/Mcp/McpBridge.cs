using System;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mofumofu.Launcher.Services.Agent.Mcp;

/// <summary>
/// stdio 桥接：外部工具把 <c>Mofumofu.Launcher.exe --mcp</c> 当成 MCP 服务器拉起来，
/// 这里把 stdin 里的 JSON-RPC 逐条转发给正在运行的启动器（<see cref="LauncherMcpServer"/>），
/// 再把响应写回 stdout。stdout 只写协议消息，诊断信息一律走 stderr。
/// </summary>
public static class McpBridge
{
    /// <summary>读 stdin 的 JSON-RPC、转发、写 stdout。测试可以传入自定义的读写器。</summary>
    public static int Run(TextReader? input = null, TextWriter? output = null)
    {
        if (!TryReadEndpoint(out string? url, out string? token, out string error))
        {
            Console.Error.WriteLine(error);
            return 1;
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };

        if (input is null || output is null)
        {
            try
            {
                Console.InputEncoding = new UTF8Encoding(false);
                Console.OutputEncoding = new UTF8Encoding(false);
            }
            catch
            {
            }
        }

        TextReader reader = input ?? Console.In;
        TextWriter writer = output ?? Console.Out;

        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Length == 0) continue;

            JsonNode? message;
            try
            {
                message = JsonNode.Parse(line);
            }
            catch (JsonException)
            {
                continue; // 客户端往 stdout 打的杂音。
            }

            bool notification = message is not JsonObject obj || obj["id"] is null;

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, url);
                request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
                request.Content = new StringContent(line, Encoding.UTF8, "application/json");

                using HttpResponseMessage response = http.Send(request);
                if (notification) continue;

                string body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                if (body.Length > 0) writer.WriteLine(body);
            }
            catch (Exception failure)
            {
                if (notification) continue;
                writer.WriteLine(ErrorMessage(message, "无法连接 MofuAgent：" + failure.Message));
            }
        }

        return 0;
    }

    private static bool TryReadEndpoint(out string? url, out string? token, out string error)
    {
        url = null;
        token = null;

        string path = LauncherMcpServer.EndpointFilePath;
        if (!File.Exists(path))
        {
            error = "MofuAgent 的 MCP 服务端没有启动。请在启动器「设置 → AI → MCP 服务端」里打开「允许外部工具连接」，并保持启动器在运行。";
            return false;
        }

        try
        {
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject payload)
            {
                error = "MCP 端点信息损坏：" + path;
                return false;
            }

            url = payload["url"]?.GetValue<string>();
            token = payload["token"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(token))
            {
                error = "MCP 端点信息不完整：" + path;
                return false;
            }

            error = string.Empty;
            return true;
        }
        catch (Exception failure)
        {
            error = "读取 MCP 端点信息失败：" + failure.Message;
            return false;
        }
    }

    private static string ErrorMessage(JsonNode? message, string text)
    {
        var payload = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = message?["id"]?.DeepClone() ?? 0,
            ["error"] = new JsonObject { ["code"] = -32000, ["message"] = text },
        };

        return payload.ToJsonString();
    }
}
