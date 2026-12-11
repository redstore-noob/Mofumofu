using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json.Serialization;

namespace Mofumofu.Launcher.Services.Agent.Mcp;

public enum McpTransport
{
    /// <summary>本机子进程，走标准输入输出的行分隔 JSON-RPC。</summary>
    Stdio,

    /// <summary>远端 / 本机 HTTP 端点（Streamable HTTP：JSON 或 SSE 响应都吃）。</summary>
    Http
}

/// <summary>
/// 一个 MCP 服务器的连接配置。环境变量与请求头属于敏感信息，落盘时走
/// <see cref="AgentSecretJsonConverter"/> 加密，和供应商 API Key 同一套保护。
/// </summary>
public sealed class McpServerConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("n")[..8];

    public string Name { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    public McpTransport Transport { get; set; } = McpTransport.Stdio;

    /// <summary>stdio：可执行文件路径或 PATH 里的命令名。</summary>
    public string Command { get; set; } = string.Empty;

    /// <summary>stdio：命令行参数，支持双引号包裹带空格的参数。</summary>
    public string Arguments { get; set; } = string.Empty;

    public string WorkingDirectory { get; set; } = string.Empty;

    /// <summary>stdio：每行一条 KEY=VALUE。</summary>
    [JsonConverter(typeof(AgentSecretJsonConverter))]
    public string Environment { get; set; } = string.Empty;

    /// <summary>http：端点地址。</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>http：每行一条 Name: Value。</summary>
    [JsonConverter(typeof(AgentSecretJsonConverter))]
    public string Headers { get; set; } = string.Empty;

    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>勾上后这个服务器的工具不再逐次弹窗确认（仍然受工具总开关约束）。</summary>
    public bool AutoApprove { get; set; }

    public McpServerConfig Clone() => new()
    {
        Id = Id,
        Name = Name,
        Enabled = Enabled,
        Transport = Transport,
        Command = Command,
        Arguments = Arguments,
        WorkingDirectory = WorkingDirectory,
        Environment = Environment,
        Url = Url,
        Headers = Headers,
        TimeoutSeconds = TimeoutSeconds,
        AutoApprove = AutoApprove,
    };

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Id : Name;

    /// <summary>配置指纹：变了就说明需要重连。</summary>
    public string Fingerprint() =>
        string.Join('\u001f', Transport.ToString(), Command.Trim(), Arguments, WorkingDirectory,
            Environment, Url.Trim(), Headers, TimeoutSeconds.ToString());

    public override string ToString() => DisplayName;
}

public sealed class AgentMcpSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// 默认 false：MCP 工具按「会读本机信息」处理，不暴露给自定义 / 本机模型端点，
    /// 避免把外部工具带来的本机数据带出到不可信端点。玩家显式打开才会放开。
    /// </summary>
    public bool AllowUntrustedEndpoints { get; set; }

    public List<McpServerConfig> Servers { get; set; } = new();
}

/// <summary>
/// 启动器自己作为 MCP 服务器、把内置工具开放给外部工具（Claude Code / Cursor 等）的配置。
/// </summary>
public sealed class AgentMcpServerSettings
{
    /// <summary>默认关闭：要把启动器的工具暴露给外部工具时由玩家自己打开。</summary>
    public bool Enabled { get; set; }

    /// <summary>默认关闭：只开放只读工具；打开后外部工具还能启动游戏、切换页面、弹提示（仍逐次弹窗确认）。</summary>
    public bool AllowWrites { get; set; }

    /// <summary>0 = 每次启动自动挑一个空闲端口。</summary>
    public int Port { get; set; }
}

/// <summary>某个服务器的连接状态，供设置页与聊天页检查器展示。</summary>
public sealed record McpServerStatus(
    string Id,
    string Name,
    bool Enabled,
    bool Connected,
    int ToolCount,
    string? Error);

public static class McpText
{
    /// <summary>把命令行字符串切成参数表：支持双引号与反斜杠转义。</summary>
    public static List<string> SplitArguments(string? text)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return result;

        var current = new StringBuilder();
        bool inQuotes = false;
        bool has = false;

        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == '\\' && i + 1 < text.Length && (text[i + 1] == '"' || text[i + 1] == '\\'))
            {
                current.Append(text[++i]);
                has = true;
                continue;
            }

            if (ch == '"')
            {
                inQuotes = !inQuotes;
                has = true;
                continue;
            }

            if (!inQuotes && char.IsWhiteSpace(ch))
            {
                if (has)
                {
                    result.Add(current.ToString());
                    current.Clear();
                    has = false;
                }

                continue;
            }

            current.Append(ch);
            has = true;
        }

        if (has) result.Add(current.ToString());
        return result;
    }

    /// <summary>解析 KEY=VALUE 行（环境变量）。非法行直接跳过。</summary>
    public static List<(string Key, string Value)> ParseEnvironment(string? text)
    {
        var result = new List<(string, string)>();
        foreach (string raw in SplitLines(text))
        {
            int equals = raw.IndexOf('=');
            if (equals <= 0) continue;

            string key = raw[..equals].Trim();
            string value = raw[(equals + 1)..].Trim();
            if (key.Length == 0 || ContainsControl(key) || ContainsControl(value)) continue;
            result.Add((key, value));
        }

        return result;
    }

    /// <summary>解析 Name: Value 行（HTTP 请求头）。</summary>
    public static List<(string Key, string Value)> ParseHeaders(string? text)
    {
        var result = new List<(string, string)>();
        foreach (string raw in SplitLines(text))
        {
            int colon = raw.IndexOf(':');
            if (colon <= 0) continue;

            string name = raw[..colon].Trim();
            string value = raw[(colon + 1)..].Trim();
            if (name.Length == 0 || ContainsControl(name) || ContainsControl(value)) continue;
            result.Add((name, value));
        }

        return result;
    }

    private static IEnumerable<string> SplitLines(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? Array.Empty<string>()
            : text.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.RemoveEmptyEntries);

    private static bool ContainsControl(string value)
    {
        foreach (char ch in value)
            if (char.IsControl(ch)) return true;
        return false;
    }

    /// <summary>工具名清洗：模型侧只接受字母数字下划线连字符，且不超过 64 字符。</summary>
    public static string Slug(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "tool";

        var builder = new StringBuilder(value.Length);
        foreach (char ch in value)
            builder.Append(char.IsLetterOrDigit(ch) || ch is '_' or '-' ? ch : '_');

        string slug = builder.ToString().Trim('_');
        return slug.Length == 0 ? "tool" : slug;
    }
}
