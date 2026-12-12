using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Mofumofu.Launcher.Services.Music;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 音乐播放器回归：播放模式轮换、收藏条目往返、本地曲库扫描。
/// </summary>
public sealed class MusicPlayerTests : IDisposable
{
    private readonly string _root;

    public MusicPlayerTests()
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
    public void PlayMode_accepts_only_known_modes()
    {
        Assert.True(MusicPlayMode.IsValid(MusicPlayMode.Sequential));
        Assert.True(MusicPlayMode.IsValid(MusicPlayMode.LoopAll));
        Assert.True(MusicPlayMode.IsValid(MusicPlayMode.LoopOne));
        Assert.True(MusicPlayMode.IsValid(MusicPlayMode.Shuffle));

        Assert.False(MusicPlayMode.IsValid(null));
        Assert.False(MusicPlayMode.IsValid(""));
        Assert.False(MusicPlayMode.IsValid("random"));
    }

    [Fact]
    public void PlayMode_cycles_through_all_modes_and_wraps()
    {
        string mode = MusicPlayMode.Sequential;
        var seen = new List<string>();
        for (int i = 0; i < 4; i++)
        {
            mode = MusicPlayMode.Next(mode);
            seen.Add(mode);
        }

        Assert.Equal(
            new[]
            {
                MusicPlayMode.LoopAll, MusicPlayMode.LoopOne,
                MusicPlayMode.Shuffle, MusicPlayMode.Sequential,
            },
            seen);
    }

    [Fact]
    public void PlayMode_next_from_unknown_or_null_falls_back_to_sequential()
    {
        Assert.Equal(MusicPlayMode.Sequential, MusicPlayMode.Next(null));
        Assert.Equal(MusicPlayMode.Sequential, MusicPlayMode.Next("garbage"));
    }

    [Fact]
    public void Favorite_entry_round_trips_through_music_item()
    {
        var entry = new MusicFavoriteEntry
        {
            Id = "song-1",
            Title = "小肥鱼之歌",
            Artist = "Mofu",
            Album = "方块海洋",
            Source = "netease",
            LocalPath = @"C:\music\a.mp3",
            DurationMs = 123456,
            CoverUrl = "https://example.invalid/cover.jpg",
        };

        MusicItem item = entry.ToItem();
        Assert.Equal(entry.Id, item.Id);
        Assert.Equal(entry.Title, item.Title);
        Assert.Equal(entry.Artist, item.Artist);
        Assert.Equal(entry.Album, item.Album);
        Assert.Equal(entry.Source, item.Source);
        Assert.Equal(entry.LocalPath, item.LocalPath);
        Assert.Equal(TimeSpan.FromMilliseconds(entry.DurationMs), item.Duration);

        MusicFavoriteEntry back = MusicFavoriteEntry.From(item);
        Assert.Equal(entry.Id, back.Id);
        Assert.Equal(entry.Title, back.Title);
        Assert.Equal(entry.DurationMs, back.DurationMs);
        Assert.Equal(entry.CoverUrl, back.CoverUrl);
    }

    [Fact]
    public async Task Local_library_scans_only_audio_files()
    {
        string folder = Path.Combine(_root, "library");
        string nested = Path.Combine(folder, "album");
        Directory.CreateDirectory(nested);

        File.WriteAllText(Path.Combine(folder, "track.mp3"), "x");
        File.WriteAllText(Path.Combine(folder, "flavor.flac"), "x");
        File.WriteAllText(Path.Combine(folder, "readme.txt"), "not audio");
        File.WriteAllText(Path.Combine(nested, "cover.ogg"), "x");

        List<MusicItem> items = await LocalMusicLibrary.ScanAsync([folder]);

        Assert.Equal(3, items.Count);
        Assert.DoesNotContain(items, item => item.Title == "readme");

        // Id 必须是 local: 前缀 + 小写绝对路径，且同一文件不会重复入列。
        Assert.All(items, item => Assert.StartsWith("local:", item.Id, StringComparison.Ordinal));
        Assert.Equal(items.Count, items.Select(item => item.Id).Distinct().Count());

        // 文件名去掉扩展名当标题，所在目录名当专辑；嵌套目录里的文件也要被扫到。
        MusicItem mp3 = items.Single(item => item.Title == "track");
        Assert.Equal("library", mp3.Album);
        Assert.Contains(items, item => item.Title == "cover");
    }

    [Fact]
    public async Task Local_library_skips_missing_folders()
    {
        List<MusicItem> items = await LocalMusicLibrary.ScanAsync(
            [Path.Combine(_root, "does-not-exist")]);

        Assert.Empty(items);
    }

    [Fact]
    public void Settings_defaults_are_sane()
    {
        var settings = new MusicSettings();

        Assert.Equal(MusicPlayMode.Sequential, settings.PlayMode);
        Assert.Equal(72, settings.Volume);
        Assert.False(settings.Muted);
        Assert.Empty(settings.Folders);
        Assert.Empty(settings.Favorites);
    }
}
