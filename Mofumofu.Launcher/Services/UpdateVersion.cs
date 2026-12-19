using System;
using System.Text.RegularExpressions;

namespace Mofumofu.Launcher.Services;

/// <summary>
/// 更新通道：正式版通道只收纯数字版本号；预览版通道预览版与正式版都收，
/// 由版本号比较挑最新（同版本号正式版高于预览版，不会把用户降回旧预览）。
/// </summary>
public enum UpdateChannel
{
    Stable,
    Preview,
}

/// <summary>
/// CI tag 解析结果：<c>1.2.3</c> 归正式版，<c>1.2.3-preview.1</c> / <c>1.2.3preview.1</c> 归预览版。
/// 排序与语义化版本一致：先比数字段，数字相同则正式版高于预览版，预览版之间比 preview 序号。
/// </summary>
public readonly record struct UpdateVersion(Version Number, int? Preview) : IComparable<UpdateVersion>
{
    private static readonly Version Zero = new(0, 0, 0);

    private static readonly Regex Pattern = new(
        @"^v?(?<number>\d+(?:\.\d+)*)(?:[-+]?preview\.(?<preview>\d+))?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public bool IsPreview => Preview.HasValue;

    public UpdateChannel Channel => IsPreview ? UpdateChannel.Preview : UpdateChannel.Stable;

    public static bool TryParse(string? text, out UpdateVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(text)) return false;

        Match match = Pattern.Match(text.Trim());
        if (!match.Success) return false;

        string[] parts = match.Groups["number"].Value.Split('.');
        if (parts.Length > 4) return false;

        int[] numbers = new int[4];
        for (int index = 0; index < parts.Length; index++)
        {
            if (!int.TryParse(parts[index], out numbers[index])) return false;
        }

        int? preview = null;
        if (match.Groups["preview"].Success)
        {
            if (!int.TryParse(match.Groups["preview"].Value, out int parsed)) return false;
            preview = parsed;
        }

        version = new UpdateVersion(new Version(numbers[0], numbers[1], numbers[2], numbers[3]), preview);
        return true;
    }

    public int CompareTo(UpdateVersion other)
    {
        int byNumber = (Number ?? Zero).CompareTo(other.Number ?? Zero);
        if (byNumber != 0) return byNumber;

        if (Preview is null) return other.Preview is null ? 0 : 1;
        if (other.Preview is null) return -1;
        return Preview.Value.CompareTo(other.Preview.Value);
    }

    public static bool operator >(UpdateVersion left, UpdateVersion right) => left.CompareTo(right) > 0;

    public static bool operator <(UpdateVersion left, UpdateVersion right) => left.CompareTo(right) < 0;

    public static bool operator >=(UpdateVersion left, UpdateVersion right) => left.CompareTo(right) >= 0;

    public static bool operator <=(UpdateVersion left, UpdateVersion right) => left.CompareTo(right) <= 0;

    public override string ToString() =>
        (Number ?? Zero).ToString(3) + (Preview is null ? string.Empty : $"-preview.{Preview.Value}");
}

public static class UpdateChannels
{
    public static UpdateChannel Parse(string? value) =>
        string.Equals(value?.Trim(), "preview", StringComparison.OrdinalIgnoreCase)
            ? UpdateChannel.Preview
            : UpdateChannel.Stable;

    public static string ToStorage(UpdateChannel channel) =>
        channel == UpdateChannel.Preview ? "preview" : "stable";

    /// <summary>
    /// 通道过滤：Order（Stable）只收正式版；Rise（Preview）预览版与正式版都收，
    /// 预览用户也能收到更新的正式版。最终推哪个由版本号比较决定（见 GitHubUpdater），
    /// 同版本号正式版优先，已升正式版的用户不会被旧预览拉回去。
    /// </summary>
    public static bool Matches(UpdateVersion version, UpdateChannel channel) =>
        channel == UpdateChannel.Preview || !version.IsPreview;
}

/// <summary>
/// 更新来源：Proxy 走本项目的 Cloudflare Worker 代理（国内更快），GitHub 直连官方接口。
/// </summary>
public enum UpdateSource
{
    Proxy,
    GitHub,
}

public static class UpdateSources
{
    /// <summary>存储值解析：只有明确写成 github 才是直连，其余（含空、乱写）都按默认的代理处理。</summary>
    public static UpdateSource Parse(string? value) =>
        string.Equals(value?.Trim(), "github", StringComparison.OrdinalIgnoreCase)
            ? UpdateSource.GitHub
            : UpdateSource.Proxy;

    public static string ToStorage(UpdateSource source) =>
        source == UpdateSource.GitHub ? "github" : "proxy";
}
