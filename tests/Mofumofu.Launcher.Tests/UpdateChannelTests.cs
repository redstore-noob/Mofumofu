using Mofumofu.Launcher.Services;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 更新标签解析与通道判定。这里的规则必须和 .github/scripts/parse_version.py 保持一致：
/// 纯数字标签是正式版，带 preview.N 才是预览版。
/// </summary>
public sealed class UpdateChannelTests
{
    [Theory]
    [InlineData("1.2.3")]
    [InlineData("v1.2.3")]
    [InlineData("V1.2.3")]
    [InlineData("1.2")]
    [InlineData("1.2.3.4")]
    public void Numeric_tags_are_stable(string tag)
    {
        UpdateVersion version = Parse(tag);

        Assert.False(version.IsPreview);
        Assert.Equal(UpdateChannel.Stable, version.Channel);
        Assert.Null(version.Preview);
    }

    [Theory]
    [InlineData("1.2.3-preview.1", 1)]
    [InlineData("v1.2.3-preview.12", 12)]
    [InlineData("1.2.3preview.1", 1)]
    [InlineData("1.2.3+preview.3", 3)]
    [InlineData("v1.2.3-PREVIEW.2", 2)]
    public void Preview_tags_carry_their_sequence_number(string tag, int expected)
    {
        UpdateVersion version = Parse(tag);

        Assert.True(version.IsPreview);
        Assert.Equal(UpdateChannel.Preview, version.Channel);
        Assert.Equal(expected, version.Preview);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Mofu_Snapshot")]
    [InlineData("1.2.3-beta.1")]
    [InlineData("1.2.3-preview")]
    [InlineData("1.2.3-preview.x")]
    [InlineData("1.2.3-preview.1.2")]
    [InlineData("1.2.3.4.5")]
    [InlineData("release-1.2.3")]
    public void Unrecognized_tags_are_rejected(string? tag)
    {
        Assert.False(UpdateVersion.TryParse(tag, out _));
    }

    [Fact]
    public void Surrounding_whitespace_is_trimmed()
    {
        Assert.True(UpdateVersion.TryParse("  v1.2.3-preview.1  ", out UpdateVersion version));
        Assert.Equal(1, version.Preview);
    }

    [Fact]
    public void Numbers_win_over_channel()
    {
        Assert.True(Parse("1.3.0-preview.1") > Parse("1.2.9"));
        Assert.True(Parse("1.2.9") > Parse("1.2.3-preview.9"));
    }

    [Fact]
    public void Stable_beats_preview_with_the_same_numbers()
    {
        Assert.True(Parse("1.2.3") > Parse("1.2.3-preview.9"));
        Assert.True(Parse("1.2.3-preview.9") < Parse("1.2.3"));
    }

    [Fact]
    public void Preview_sequence_is_numeric_not_lexicographic()
    {
        Assert.True(Parse("1.2.3-preview.2") > Parse("1.2.3-preview.1"));
        Assert.True(Parse("1.2.3-preview.10") > Parse("1.2.3-preview.9"));
        Assert.Equal(0, Parse("v1.2.3-preview.1").CompareTo(Parse("1.2.3preview.1")));
    }

    [Fact]
    public void Missing_segments_count_as_zero()
    {
        Assert.Equal(0, Parse("1.2").CompareTo(Parse("1.2.0")));
        Assert.Equal(0, Parse("1.2").CompareTo(Parse("1.2.0.0")));
    }

    [Fact]
    public void ToString_normalizes_the_tag_forms()
    {
        Assert.Equal("1.2.3", Parse("v1.2.3").ToString());
        Assert.Equal("1.2.0", Parse("1.2").ToString());
        Assert.Equal("1.2.3-preview.1", Parse("1.2.3preview.1").ToString());
    }

    [Theory]
    [InlineData("stable", UpdateChannel.Stable)]
    [InlineData("Stable", UpdateChannel.Stable)]
    [InlineData("preview", UpdateChannel.Preview)]
    [InlineData("PREVIEW", UpdateChannel.Preview)]
    [InlineData(" preview ", UpdateChannel.Preview)]
    [InlineData("unknown", UpdateChannel.Stable)]
    [InlineData(null, UpdateChannel.Stable)]
    public void Stored_channel_defaults_to_stable(string? stored, UpdateChannel expected)
    {
        Assert.Equal(expected, UpdateChannels.Parse(stored));
    }

    [Fact]
    public void Channel_storage_round_trips()
    {
        Assert.Equal("stable", UpdateChannels.ToStorage(UpdateChannel.Stable));
        Assert.Equal("preview", UpdateChannels.ToStorage(UpdateChannel.Preview));
        Assert.Equal(UpdateChannel.Preview, UpdateChannels.Parse(UpdateChannels.ToStorage(UpdateChannel.Preview)));
        Assert.Equal(UpdateChannel.Stable, UpdateChannels.Parse(UpdateChannels.ToStorage(UpdateChannel.Stable)));
    }

    [Fact]
    public void Stable_channel_takes_only_stable_but_preview_channel_takes_both()
    {
        UpdateVersion stable = Parse("1.2.3");
        UpdateVersion preview = Parse("1.2.3-preview.1");

        Assert.True(UpdateChannels.Matches(stable, UpdateChannel.Stable));
        Assert.True(UpdateChannels.Matches(stable, UpdateChannel.Preview)); // Rise 也收正式版
        Assert.True(UpdateChannels.Matches(preview, UpdateChannel.Preview));
        Assert.False(UpdateChannels.Matches(preview, UpdateChannel.Stable));
    }

    [Fact]
    public void Rise_channel_picks_stable_when_it_beats_every_preview()
    {
        // 0.5.1 正式版高于一切 0.5.1-preview.x：Rise 用户应直接收到正式版
        UpdateVersion? best = PickBest(UpdateChannel.Preview,
            Parse("0.5.1-preview.3"),
            Parse("0.5.1"),
            Parse("0.5.0"),
            Parse("0.5.1-preview.1"));

        Assert.NotNull(best);
        Assert.Equal(Parse("0.5.1"), best.Value);
    }

    [Fact]
    public void Rise_channel_prefers_newer_preview_over_older_stable()
    {
        UpdateVersion? best = PickBest(UpdateChannel.Preview,
            Parse("0.5.1"),
            Parse("0.5.2-preview.1"));

        Assert.NotNull(best);
        Assert.Equal(Parse("0.5.2-preview.1"), best.Value);
    }

    [Fact]
    public void Stable_channel_still_ignores_previews()
    {
        UpdateVersion? best = PickBest(UpdateChannel.Stable,
            Parse("0.5.2-preview.1"),
            Parse("0.5.1"));

        Assert.NotNull(best);
        Assert.Equal(Parse("0.5.1"), best.Value);
    }

    [Fact]
    public void Rise_channel_never_downgrades_stable_user_to_older_preview()
    {
        // 已升到 0.5.1 正式版的 Rise 用户，不会被 0.5.1-preview.3 拉回去（IsNewer 语义）
        UpdateVersion current = Parse("0.5.1");
        UpdateVersion candidate = Parse("0.5.1-preview.3");

        Assert.True(UpdateChannels.Matches(candidate, UpdateChannel.Preview));
        Assert.False(candidate > current);
    }

    /// <summary>
    /// 复刻 GitHubUpdater.GetLatestFromAsync 的挑选逻辑：先按通道过滤，再取版本号最高。
    /// </summary>
    private static UpdateVersion? PickBest(UpdateChannel channel, params UpdateVersion[] candidates)
    {
        UpdateVersion? best = null;
        foreach (UpdateVersion candidate in candidates)
        {
            if (!UpdateChannels.Matches(candidate, channel)) continue;
            if (best is not null && candidate <= best.Value) continue;
            best = candidate;
        }
        return best;
    }

    private static UpdateVersion Parse(string tag)
    {
        Assert.True(UpdateVersion.TryParse(tag, out UpdateVersion version), $"无法解析：{tag}");
        return version;
    }
}
