using System;
using System.Collections.Generic;
using System.IO;
using Mofumofu.Launcher.Services.Music;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>LRC 歌词解析与定位。</summary>
public sealed class MusicLyricsTests : IDisposable
{
    private readonly string _root;

    public MusicLyricsTests()
    {
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void Parse_reads_basic_time_tags()
    {
        IReadOnlyList<LyricLine> lines = MusicLyrics.Parse("[00:12.50]第一句\n[01:02]第二句");

        Assert.Equal(2, lines.Count);
        Assert.Equal(TimeSpan.FromSeconds(12.5), lines[0].Time);
        Assert.Equal("第一句", lines[0].Text);
        Assert.Equal(TimeSpan.FromSeconds(62), lines[1].Time);
    }

    [Fact]
    public void Parse_supports_three_digit_fractions()
    {
        IReadOnlyList<LyricLine> lines = MusicLyrics.Parse("[00:01.250]半秒");

        Assert.Equal(TimeSpan.FromMilliseconds(1250), lines[0].Time);
    }

    [Fact]
    public void Parse_expands_multiple_tags_on_one_line()
    {
        IReadOnlyList<LyricLine> lines = MusicLyrics.Parse("[00:10.00][00:20.00]副歌");

        Assert.Equal(2, lines.Count);
        Assert.All(lines, line => Assert.Equal("副歌", line.Text));
        Assert.Equal(TimeSpan.FromSeconds(10), lines[0].Time);
        Assert.Equal(TimeSpan.FromSeconds(20), lines[1].Time);
    }

    [Fact]
    public void Parse_ignores_metadata_tags_and_plain_lines()
    {
        IReadOnlyList<LyricLine> lines = MusicLyrics.Parse(
            "[ti:标题]\n[ar:歌手]\n没有标签的行\n[00:05.00]正文");

        Assert.Single(lines);
        Assert.Equal("正文", lines[0].Text);
    }

    [Fact]
    public void Parse_sorts_by_time()
    {
        IReadOnlyList<LyricLine> lines = MusicLyrics.Parse("[00:30.00]后\n[00:10.00]前");

        Assert.Equal("前", lines[0].Text);
        Assert.Equal("后", lines[1].Text);
    }

    [Fact]
    public void Parse_applies_positive_offset_by_moving_lyrics_earlier()
    {
        IReadOnlyList<LyricLine> lines = MusicLyrics.Parse("[offset:+500]\n[00:10.00]提前");

        Assert.Equal(TimeSpan.FromSeconds(9.5), lines[0].Time);
    }

    [Fact]
    public void Parse_never_produces_negative_times()
    {
        IReadOnlyList<LyricLine> lines = MusicLyrics.Parse("[offset:+5000]\n[00:01.00]太早");

        Assert.Equal(TimeSpan.Zero, lines[0].Time);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("没有时间标签")]
    public void Parse_returns_empty_for_unusable_input(string? lrc)
    {
        Assert.Empty(MusicLyrics.Parse(lrc));
    }

    [Fact]
    public void Parse_keeps_empty_text_lines_as_interludes()
    {
        IReadOnlyList<LyricLine> lines = MusicLyrics.Parse("[00:10.00]\n[00:12.00]唱");

        Assert.Equal(2, lines.Count);
        Assert.Equal(string.Empty, lines[0].Text);
    }

    [Fact]
    public void IndexAt_returns_the_line_currently_sung()
    {
        IReadOnlyList<LyricLine> lines = MusicLyrics.Parse("[00:00.00]一\n[00:10.00]二\n[00:20.00]三");

        Assert.Equal(-1, MusicLyrics.IndexAt(lines, TimeSpan.FromSeconds(-1)));
        Assert.Equal(0, MusicLyrics.IndexAt(lines, TimeSpan.Zero));
        Assert.Equal(0, MusicLyrics.IndexAt(lines, TimeSpan.FromSeconds(9.9)));
        Assert.Equal(1, MusicLyrics.IndexAt(lines, TimeSpan.FromSeconds(10)));
        Assert.Equal(2, MusicLyrics.IndexAt(lines, TimeSpan.FromMinutes(5)));
        Assert.Equal(-1, MusicLyrics.IndexAt([], TimeSpan.Zero));
    }

    [Fact]
    public void ReadSidecar_reads_the_matching_lrc_file()
    {
        string audio = Path.Combine(_root, "song.mp3");
        File.WriteAllText(audio, "audio");
        File.WriteAllText(Path.ChangeExtension(audio, ".lrc"), "[00:00.00]词");

        Assert.Equal("[00:00.00]词", MusicLyrics.ReadSidecar(audio));
    }

    [Fact]
    public void ReadSidecar_returns_null_when_missing_or_invalid()
    {
        string audio = Path.Combine(_root, "other.mp3");

        Assert.Null(MusicLyrics.ReadSidecar(audio));
        Assert.Null(MusicLyrics.ReadSidecar(null));
        Assert.Null(MusicLyrics.ReadSidecar("   "));
    }
}
