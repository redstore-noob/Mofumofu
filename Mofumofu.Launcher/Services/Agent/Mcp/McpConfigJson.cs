using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Mofumofu.Launcher.Services.Agent.Mcp;

/// <summary>
/// 导入常见的 MCP 配置 JSON（Claude Desktop / Cursor / VS Code 那种
/// <c>{ "mcpServers": { "名字": { "command": "...", "args": [...], "env": {...} } } }</c> 形状）。
/// 顶层直接是「名字 → 配置」的映射也认。
/// </summary>
public static class McpConfigJson
{
    public static (IReadOnlyList<McpServerConfig> Servers, string? Error) Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return (Array.Empty<McpServerConfig>(), "内容是空的。");

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException error)
        {
            return (Array.Empty<McpServerConfig>(), "JSON 解析失败：" + error.Message);
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            JsonElement map = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("mcpServers", out JsonElement wrapped)
                ? wrapped
                : root;

            if (map.ValueKind != JsonValueKind.Object)
                return (Array.Empty<McpServerConfig>(), "JSON 里没有找到 mcpServers 对象。");

            var result = new List<McpServerConfig>();
            foreach (JsonProperty entry in map.EnumerateObject())
            {
                if (entry.Value.ValueKind != JsonValueKind.Object) continue;

                JsonElement value = entry.Value;
                var config = new McpServerConfig { Name = entry.Name };

                if (Text(value, "command") is { Length: > 0 } command)
                {
                    config.Transport = McpTransport.Stdio;
                    config.Command = command;
                }

                if (value.TryGetProperty("args", out JsonElement args) && args.ValueKind == JsonValueKind.Array)
                    config.Arguments = string.Join(' ', args.EnumerateArray().Select(item => Quote(TextOf(item) ?? string.Empty)));

                if (value.TryGetProperty("env", out JsonElement env) && env.ValueKind == JsonValueKind.Object)
                    config.Environment = string.Join("\n", env.EnumerateObject()
                        .Select(pair => pair.Name + "=" + (TextOf(pair.Value) ?? string.Empty)));

                if (Text(value, "url") is { Length: > 0 } url)
                {
                    config.Transport = McpTransport.Http;
                    config.Url = url;
                }

                if (value.TryGetProperty("headers", out JsonElement headers) && headers.ValueKind == JsonValueKind.Object)
                    config.Headers = string.Join("\n", headers.EnumerateObject()
                        .Select(pair => pair.Name + ": " + (TextOf(pair.Value) ?? string.Empty)));

                if (value.TryGetProperty("disabled", out JsonElement disabled) &&
                    disabled.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    config.Enabled = !disabled.GetBoolean();
                }

                bool usable = config.Transport == McpTransport.Http
                    ? config.Url.Length > 0
                    : config.Command.Length > 0;
                if (usable) result.Add(config);
            }

            return result.Count == 0
                ? (result, "没有解析出可用的服务器配置（既没有 command 也没有 url）。")
                : (result, null);
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) ? TextOf(value) : null;

    private static string? TextOf(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
        _ => null,
    };

    private static string Quote(string value) =>
        value.Length == 0 || value.Any(char.IsWhiteSpace) ? "\"" + value.Replace("\"", "\\\"") + "\"" : value;
}
