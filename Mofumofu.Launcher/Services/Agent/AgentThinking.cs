using System;
using System.Collections.Generic;

namespace Mofumofu.Launcher.Services.Agent;

/// <summary>
/// 思考强度：让推理模型多想一点或少想一点。各家参数名与取值不同，这里统一成一档再按供应商翻译。
/// </summary>
public enum AgentThinkingEffort
{
    /// <summary>不干预：不发任何参数，用模型自己的默认值。</summary>
    Default,

    Low,
    Medium,
    High,
    Max
}

public static class AgentThinking
{
    public static IReadOnlyList<AgentThinkingEffort> All { get; } = Enum.GetValues<AgentThinkingEffort>();

    public static string Describe(AgentThinkingEffort effort) => effort switch
    {
        AgentThinkingEffort.Default => "默认（不干预）",
        AgentThinkingEffort.Low => "低",
        AgentThinkingEffort.Medium => "中",
        AgentThinkingEffort.High => "高",
        _ => "极高",
    };

    public static string Hint(AgentThinkingEffort effort) => effort switch
    {
        AgentThinkingEffort.Default => "不发送思考强度参数，用模型自己的默认值。",
        AgentThinkingEffort.Low => "想得少：更快更省，适合闲聊和简单问题。",
        AgentThinkingEffort.Medium => "平衡：日常任务的推荐档。",
        AgentThinkingEffort.High => "想得多：写代码、排查问题这类复杂任务。",
        _ => "想得最多：最慢最贵，留给硬骨头。",
    };

    public static int IndexOf(AgentThinkingEffort effort)
    {
        for (int i = 0; i < All.Count; i++)
            if (All[i] == effort) return i;
        return 0;
    }

    public static AgentThinkingEffort At(int index) => All[Math.Clamp(index, 0, All.Count - 1)];

    /// <summary>OpenAI 兼容接口的 reasoning_effort。DeepSeek 只收 low / high / max，单独映射。</summary>
    public static string? OpenAi(AgentThinkingEffort effort, string? baseUrl)
    {
        if (effort == AgentThinkingEffort.Default) return null;

        if (IsDeepSeek(baseUrl))
            return effort switch
            {
                AgentThinkingEffort.Low => "low",
                AgentThinkingEffort.Max => "max",
                _ => "high",
            };

        return effort switch
        {
            AgentThinkingEffort.Low => "low",
            AgentThinkingEffort.Medium => "medium",
            AgentThinkingEffort.High => "high",
            _ => "xhigh",
        };
    }

    /// <summary>Anthropic 的 output_config.effort。</summary>
    public static string? Anthropic(AgentThinkingEffort effort) => effort switch
    {
        AgentThinkingEffort.Default => null,
        AgentThinkingEffort.Low => "low",
        AgentThinkingEffort.Medium => "medium",
        AgentThinkingEffort.High => "high",
        _ => "max",
    };

    /// <summary>Gemini 的 thinking_level；四档只到 high，「极高」按高发送。</summary>
    public static string? Gemini(AgentThinkingEffort effort) => effort switch
    {
        AgentThinkingEffort.Default => null,
        AgentThinkingEffort.Low => "low",
        AgentThinkingEffort.Medium => "medium",
        _ => "high",
    };

    public static bool IsDeepSeek(string? baseUrl) =>
        (baseUrl ?? string.Empty).Contains("deepseek", StringComparison.OrdinalIgnoreCase);

    /// <summary>接口报错是不是「不认这个思考强度参数」：是的话去掉参数重发，而不是让整轮失败。</summary>
    public static bool LooksLikeEffortError(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;

        string text = message.ToLowerInvariant();
        return text.Contains("reasoning_effort") ||
               text.Contains("output_config") ||
               text.Contains("thinking_level") ||
               text.Contains("thinkinglevel") ||
               text.Contains("effort");
    }
}
