using System;

namespace Mofumofu.Launcher.Services.Agent;

/// <summary>
/// 单次回复的最大输出 token。主流模型现在都给到 64K~384K，默认取四家的共同底线 64K；
/// 个别模型或中转站不收这么大的额度时，由会话层折半重试。
/// </summary>
public static class AgentOutputLimits
{
    public const int Default = 65536;

    /// <summary>旧版默认值：等于它的已保存设置会自动升级到 <see cref="Default"/>。</summary>
    public const int LegacyDefault = 2048;

    public const int Minimum = 1024;
    public const int Maximum = 393216;

    /// <summary>接口报错是不是「输出额度给大了」：只有这一类才值得折半重试。</summary>
    public static bool LooksLikeOutputLimit(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;

        string text = message.ToLowerInvariant();
        return text.Contains("max_tokens") ||
               text.Contains("max_completion_tokens") ||
               text.Contains("maxoutputtokens") ||
               text.Contains("max output tokens") ||
               text.Contains("output token limit") ||
               text.Contains("maximum output");
    }
}
