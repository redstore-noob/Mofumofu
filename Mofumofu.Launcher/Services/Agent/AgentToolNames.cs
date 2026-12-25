using System;
using System.Collections.Generic;
using System.Text;

namespace Mofumofu.Launcher.Services.Agent;

/// <summary>程序里引用内置工具真实名的常量，避免各处硬编码拼错。</summary>
public static class AgentToolNames
{
    public const string UpdatePlan = "agent.update_plan";
}

/// <summary>
/// 工具名的「线上名」映射。OpenAI 兼容接口要求名字匹配 ^[a-zA-Z0-9_-]+$，Anthropic 限 64 字符，
/// Gemini 还要求以字母或下划线开头；内置工具名带 '.'（launcher.get_status），外部 MCP 工具名更不可控。
/// 所以在请求边界统一改名，模型回调工具时再映射回真实名字：界面、设置与本地调度始终用真实名。
/// </summary>
public sealed class AgentToolNameMap
{
    private const int MaxLength = 64;

    private readonly Dictionary<string, string> _wireToReal;
    private readonly Dictionary<string, string> _realToWire;

    private AgentToolNameMap(Dictionary<string, string> wireToReal, Dictionary<string, string> realToWire)
    {
        _wireToReal = wireToReal;
        _realToWire = realToWire;
    }

    public static AgentToolNameMap Empty { get; } =
        new(new Dictionary<string, string>(StringComparer.Ordinal),
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

    public static AgentToolNameMap Create(IEnumerable<string> toolNames)
    {
        var wireToReal = new Dictionary<string, string>(StringComparer.Ordinal);
        var realToWire = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (string name in toolNames)
        {
            if (string.IsNullOrWhiteSpace(name)) continue;

            // 两个真实名清洗后可能撞车（例如 a.b 与 a_b），必须各占一个线上名，否则模型分不清。
            string wire = Unique(Sanitize(name), wireToReal);
            wireToReal[wire] = name;
            realToWire.TryAdd(name, wire);
        }

        return new AgentToolNameMap(wireToReal, realToWire);
    }

    /// <summary>真实名 → 线上名；没登记的名字（历史记录里的旧调用）按同样规则清洗。</summary>
    public string ToWire(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "tool";
        return _realToWire.TryGetValue(name, out string? wire) ? wire : Sanitize(name);
    }

    /// <summary>线上名 → 真实名；模型自己编的名字原样返回，交给上层报「没有这个工具」。</summary>
    public string ToReal(string? wireName)
    {
        if (string.IsNullOrWhiteSpace(wireName)) return string.Empty;
        return _wireToReal.TryGetValue(wireName, out string? real) ? real : wireName;
    }

    /// <summary>把任意名字清洗成三家接口都接受的形式：只留 [a-zA-Z0-9_-]，首字符必须是字母或下划线，最长 64。</summary>
    public static string Sanitize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "tool";

        var builder = new StringBuilder(Math.Min(name.Length, MaxLength));
        foreach (char ch in name)
        {
            if (builder.Length >= MaxLength) break;
            bool allowed = (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') ||
                           (ch >= '0' && ch <= '9') || ch == '_' || ch == '-';
            builder.Append(allowed ? ch : '_');
        }

        string result = builder.ToString();
        if (result.Length == 0) return "tool";

        // 数字或 '-' 开头会被 Gemini 拒绝，统一补一个下划线前缀。
        if (!IsLeadingChar(result[0])) result = "_" + result;
        return result.Length > MaxLength ? result[..MaxLength] : result;
    }

    private static bool IsLeadingChar(char ch) =>
        (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || ch == '_';

    private static string Unique(string candidate, Dictionary<string, string> taken)
    {
        if (!taken.ContainsKey(candidate)) return candidate;

        for (int index = 2; index < 1000; index++)
        {
            string suffix = "_" + index;
            string trimmed = candidate.Length + suffix.Length > MaxLength
                ? candidate[..(MaxLength - suffix.Length)] + suffix
                : candidate + suffix;
            if (!taken.ContainsKey(trimmed)) return trimmed;
        }

        return "tool_" + Guid.NewGuid().ToString("n")[..16];
    }
}
