using System;
using System.IO;
using MofuCore.Config;
using Mofumofu.Launcher.Services.Wallpaper;
using Xunit;

namespace Mofumofu.Launcher.Tests;

[Collection("AgentSettings")]
public sealed class WallpaperDefaultsCleanupTests : IDisposable
{
    private readonly string _previousRoot;
    private readonly string _root;

    public WallpaperDefaultsCleanupTests()
    {
        _previousRoot = YamlRead.DataRoot;
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "wallpaper-cleanup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        YamlRead.DataRoot = _root;
    }

    public void Dispose()
    {
        YamlRead.DataRoot = _previousRoot;
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void Load_drops_retired_default_wallpapers_from_playlist_and_disk()
    {
        string library = WallpaperDefaults.WallpaperDirectory;
        Directory.CreateDirectory(library);
        string keep = Path.Combine(library, "default-mofu-01.png");
        string retired = Path.Combine(library, "default-mofu-07.png");
        string retiredOther = Path.Combine(library, "default-mofu-11.png");
        File.WriteAllText(keep, "keep");
        File.WriteAllText(retired, "retired");
        File.WriteAllText(retiredOther, "retired");

        var settings = new WallpaperSettings
        {
            Enabled = true,
            Mode = WallpaperModes.Image,
            Images = { keep, retired, retiredOther },
            Current = retired,
            DefaultsVersion = WallpaperStore.CurrentDefaultsVersion,
        };
        WallpaperStore.Save(settings);

        WallpaperSettings loaded = WallpaperStore.Load();

        Assert.DoesNotContain(loaded.Images, path => path.EndsWith("default-mofu-07.png", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(loaded.Images, path => path.EndsWith("default-mofu-11.png", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(loaded.Images, path => path.EndsWith("default-mofu-01.png", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("default-mofu-01.png", loaded.Current, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(retired));
        Assert.False(File.Exists(retiredOther));
        Assert.True(File.Exists(keep));
    }
}
