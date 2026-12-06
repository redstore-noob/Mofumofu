using System;
using System.IO;
using MofuCore.Tools;
using Xunit;

namespace MofuCore.Tests;

/// <summary>实例活动统计：存档数量、上次游玩、累计游玩时长。</summary>
public sealed class InstanceActivityTests : IDisposable
{
    private readonly string _root;

    public InstanceActivityTests()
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
    public void ReadPlaytimeTicks_reads_play_time()
    {
        long ticks = InstanceActivity.ReadPlaytimeTicks(
            "{\"stats\":{\"minecraft:custom\":{\"minecraft:play_time\":2400}}}");

        Assert.Equal(2400, ticks);
    }

    [Fact]
    public void ReadPlaytimeTicks_falls_back_to_legacy_key()
    {
        long ticks = InstanceActivity.ReadPlaytimeTicks(
            "{\"stats\":{\"minecraft:custom\":{\"minecraft:play_one_minute\":120}}}");

        Assert.Equal(120, ticks);
    }

    [Fact]
    public void ReadPlaytimeTicks_accepts_string_values()
    {
        long ticks = InstanceActivity.ReadPlaytimeTicks(
            "{\"stats\":{\"minecraft:custom\":{\"minecraft:play_time\":\"3600\"}}}");

        Assert.Equal(3600, ticks);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{}")]
    [InlineData("{\"stats\":{}}")]
    [InlineData("{\"stats\":{\"minecraft:custom\":{}}}")]
    [InlineData("{\"stats\":{\"minecraft:custom\":{\"minecraft:play_time\":\"abc\"}}}")]
    public void ReadPlaytimeTicks_returns_zero_when_nothing_usable(string json)
    {
        Assert.Equal(0, InstanceActivity.ReadPlaytimeTicks(json));
    }

    [Fact]
    public void Read_counts_worlds_and_sums_playtime()
    {
        string saves = Path.Combine(_root, "saves");
        string first = CreateWorld(saves, "world-a", "{\"stats\":{\"minecraft:custom\":{\"minecraft:play_time\":2000}}}");
        string second = CreateWorld(saves, "world-b", "{\"stats\":{\"minecraft:custom\":{\"minecraft:play_time\":1000}}}");
        File.SetLastWriteTimeUtc(Path.Combine(first, "level.dat"), new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(Path.Combine(second, "level.dat"), new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc));

        InstanceActivityInfo info = InstanceActivity.Read(saves);

        Assert.Equal(2, info.WorldCount);
        Assert.Equal(new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc), info.LastPlayed!.Value.ToUniversalTime());
        Assert.Equal(TimeSpan.FromSeconds(150), info.Playtime);
    }

    [Fact]
    public void Read_ignores_directories_without_level_dat()
    {
        string saves = Path.Combine(_root, "saves");
        Directory.CreateDirectory(Path.Combine(saves, "not-a-world"));
        CreateWorld(saves, "real-world", null);

        InstanceActivityInfo info = InstanceActivity.Read(saves);

        Assert.Equal(1, info.WorldCount);
    }

    [Fact]
    public void Read_deduplicates_the_same_root_passed_twice()
    {
        string saves = Path.Combine(_root, "saves");
        CreateWorld(saves, "only", "{\"stats\":{\"minecraft:custom\":{\"minecraft:play_time\":40}}}");

        InstanceActivityInfo info = InstanceActivity.Read(saves, saves);

        Assert.Equal(1, info.WorldCount);
        Assert.Equal(TimeSpan.FromSeconds(2), info.Playtime);
    }

    [Fact]
    public void Read_returns_empty_result_for_missing_roots()
    {
        InstanceActivityInfo info = InstanceActivity.Read(
            Path.Combine(_root, "does-not-exist"), null, "   ");

        Assert.Equal(0, info.WorldCount);
        Assert.Null(info.LastPlayed);
        Assert.Equal(TimeSpan.Zero, info.Playtime);
    }

    [Fact]
    public void ReadWorldPlaytimeTicks_survives_broken_stats_files()
    {
        string world = CreateWorld(Path.Combine(_root, "saves"), "broken", null);
        string stats = Path.Combine(world, "stats");
        Directory.CreateDirectory(stats);
        File.WriteAllText(Path.Combine(stats, "good.json"),
            "{\"stats\":{\"minecraft:custom\":{\"minecraft:play_time\":60}}}");
        File.WriteAllText(Path.Combine(stats, "bad.json"), "{ not json");

        Assert.Equal(60, InstanceActivity.ReadWorldPlaytimeTicks(world));
    }

    [Fact]
    public void ReadWorldPlaytimeTicks_returns_zero_without_stats_directory()
    {
        string world = CreateWorld(Path.Combine(_root, "saves"), "no-stats", null);

        Assert.Equal(0, InstanceActivity.ReadWorldPlaytimeTicks(world));
    }

    private static string CreateWorld(string saves, string name, string? statsJson)
    {
        string world = Path.Combine(saves, name);
        Directory.CreateDirectory(world);
        File.WriteAllText(Path.Combine(world, "level.dat"), "level");
        if (statsJson is not null)
        {
            string stats = Path.Combine(world, "stats");
            Directory.CreateDirectory(stats);
            File.WriteAllText(Path.Combine(stats, "player.json"), statsJson);
        }

        return world;
    }
}
