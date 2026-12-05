using Mofumofu.Launcher.Services;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// CI tag 的通道识别规则：纯数字版本号=正式版，带 preview.N 后缀=预览版。
/// 这里的判定必须与 .github/scripts/parse_version.py 保持一致。
/// </summary>
public sealed class UpdateVersionTests
{
    [Theory]
    [InlineData("1.2.3")]
    [InlineData("v1.2.3")]
    [InlineData("V1.2.3")]
    [InlineData("1.2")]
    [InlineData("1.2.3.4")]
    public void TryParse_PureNumericTag_IsStable(string tag)
    {
        Assert.True(UpdateVersion.TryParse(tag, out UpdateVersion version));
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
    public void TryParse_PreviewTag_IsPreview(string tag, int expectedPreview)
    {
        Assert.True(UpdateVersion.TryParse(tag, out UpdateVersion version));
        Assert.True(version.IsPreview);
        Assert.Equal(UpdateChannel.Preview, version.Channel);
        Assert.Equal(expectedPreview, version.Preview);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Mofu_Snapshot")]
    [InlineData("1.2.3-beta.1")]      // 只有 preview.N 算预览版
    [InlineData("1.2.3-preview")]     // 缺序号
    [InlineData("1.2.3-preview.x")]   // 序号不是数字
    [InlineData("1.2.3-preview.1.2")]
    [InlineData("1.2.3.4.5")]         // 数字段超过 4 段
    [InlineData("release-1.2.3")]
    public void TryParse_UnrecognizedTag_Fails(string? tag)
    {
        Assert.False(UpdateVersion.TryParse(tag, out _));
    }

    [Fact]
    public void TryParse_TrimsSurroundingWhitespace()
    {
        Assert.True(UpdateVersion.TryParse("  v1.2.3-preview.1  ", out UpdateVersion version));
        Assert.Equal(1, version.Preview);
    }

    [Fact]
    public void CompareTo_HigherNumberWinsRegardlessOfChannel()
    {
        Assert.True(Parse("1.3.0-preview.1") > Parse("1.2.9"));
        Assert.True(Parse("1.2.9") > Parse("1.2.3-preview.9"));
    }

    [Fact]
    public void CompareTo_SameNumber_StableBeatsPreview()
    {
        Assert.True(Parse("1.2.3") > Parse("1.2.3-preview.9"));
        Assert.True(Parse("1.2.3-preview.9") < Parse("1.2.3"));
    }

    [Fact]
    public void CompareTo_PreviewNumbersAreOrdered()
    {
        Assert.True(Parse("1.2.3-preview.2") > Parse("1.2.3-preview.1"));
        Assert.True(Parse("1.2.3-preview.10") > Parse("1.2.3-preview.9"));
        Assert.Equal(0, Parse("v1.2.3-preview.1").CompareTo(Parse("1.2.3preview.1")));
    }

    [Fact]
    public void CompareTo_MissingSegmentsAreTreatedAsZero()
    {
        Assert.Equal(0, Parse("1.2").CompareTo(Parse("1.2.0")));
        Assert.Equal(0, Parse("1.2").CompareTo(Parse("1.2.0.0")));
    }

    [Fact]
    public void ToString_NormalizesTagForms()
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
    public void UpdateChannels_Parse_DefaultsToStable(string? stored, UpdateChannel expected)
    {
        Assert.Equal(expected, UpdateChannels.Parse(stored));
    }

    [Fact]
    public void UpdateChannels_StorageRoundTrips()
    {
        Assert.Equal("stable", UpdateChannels.ToStorage(UpdateChannel.Stable));
        Assert.Equal("preview", UpdateChannels.ToStorage(UpdateChannel.Preview));
        Assert.Equal(UpdateChannel.Preview, UpdateChannels.Parse(UpdateChannels.ToStorage(UpdateChannel.Preview)));
        Assert.Equal(UpdateChannel.Stable, UpdateChannels.Parse(UpdateChannels.ToStorage(UpdateChannel.Stable)));
    }

    [Fact]
    public void UpdateChannels_Matches_SeparatesChannelsByTagShape()
    {
        UpdateVersion stable = Parse("1.2.3");
        UpdateVersion preview = Parse("1.2.3-preview.1");

        Assert.True(UpdateChannels.Matches(stable, UpdateChannel.Stable));
        Assert.False(UpdateChannels.Matches(stable, UpdateChannel.Preview));
        Assert.True(UpdateChannels.Matches(preview, UpdateChannel.Preview));
        Assert.False(UpdateChannels.Matches(preview, UpdateChannel.Stable));
    }

    /// <summary>预览通道的用户切回正式通道时，同数字的正式版要算「更新」。</summary>
    [Fact]
    public void IsNewerLogic_PreviewUserSeesSameNumberStableAsNewer()
    {
        Assert.True(Parse("1.2.3") > Parse("1.2.3-preview.5"));
    }

    private static UpdateVersion Parse(string tag)
    {
        Assert.True(UpdateVersion.TryParse(tag, out UpdateVersion version), $"无法解析：{tag}");
        return version;
    }
}
