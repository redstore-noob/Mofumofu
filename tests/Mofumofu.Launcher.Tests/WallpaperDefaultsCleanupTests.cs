using System;
using System.IO;
using MofuCore.Config;
using Mofumofu.Launcher.Services.Wallpaper;
using Xunit;

namespace Mofumofu.Launcher.Tests;

// 内嵌默认壁纸经 AssetLoader 读取，依赖完整初始化的 Avalonia 环境；放进 UI 冒烟套件
// （日常每次 push 也跑），避免在纯逻辑套件里受其他测试初始化 Avalonia 顺序影响而拿到 0 张壁纸。
[Collection("AgentSettings")]
[Trait("Category", "UI")]
[Trait("Gate", "Smoke")]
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
        string keep = Path.Combine(library, "1.png");
        string retired = Path.Combine(library, "default-mofu-01.png");
        string retiredOther = Path.Combine(library, "default-mofu-13.png");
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

        Assert.DoesNotContain(loaded.Images, path => FileNameIs(path, "default-mofu-01.png"));
        Assert.DoesNotContain(loaded.Images, path => FileNameIs(path, "default-mofu-13.png"));
        Assert.Contains(loaded.Images, path => FileNameIs(path, "1.png"));
        Assert.True(FileNameIs(loaded.Current, "1.png"));
        Assert.False(File.Exists(retired));
        Assert.False(File.Exists(retiredOther));
        Assert.True(File.Exists(keep));
    }

    [Fact]
    public void Load_replaces_retired_default_wallpapers_with_the_current_default_set()
    {
        string library = WallpaperDefaults.WallpaperDirectory;
        Directory.CreateDirectory(library);
        string retired = Path.Combine(library, "default-mofu-01.png");
        File.WriteAllText(retired, "retired");

        var settings = new WallpaperSettings
        {
            Enabled = true,
            Mode = WallpaperModes.Rotate,
            Images = { retired },
            Current = retired,
            DefaultsVersion = 3,
        };
        WallpaperStore.Save(settings);

        // 补齐默认壁纸需要经 Avalonia 的 AssetLoader 读取内嵌壁纸；逻辑测试不会自动启动
        // 无头应用，必须先切到无头 UI 线程，否则结果取决于别的测试有没有碰巧先初始化过 Avalonia。
        HeadlessUi.Run(() =>
        {
            WallpaperSettings loaded = WallpaperStore.Load();

            // 整组换过之后，旧默认壁纸从播放列表与磁盘一并清掉。
            Assert.DoesNotContain(loaded.Images, path => FileNameIs(path, "default-mofu-01.png"));
            Assert.False(File.Exists(retired));

            // 「没动过默认状态」的老配置换成新的一组默认壁纸，而不是被清成空列表。
            Assert.Equal(12, loaded.Images.Count);
            Assert.True(FileNameIs(loaded.Images[0], "1.png"));
            Assert.True(FileNameIs(loaded.Images[^1], "12.png"));
            Assert.True(FileNameIs(loaded.Current, "1.png"));
            Assert.Equal(WallpaperStore.CurrentDefaultsVersion, loaded.DefaultsVersion);
        });
    }

    private static bool FileNameIs(string path, string name) =>
        string.Equals(Path.GetFileName(path), name, StringComparison.OrdinalIgnoreCase);
}
