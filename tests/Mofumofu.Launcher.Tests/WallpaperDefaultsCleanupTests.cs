using System;
using System.Collections.Generic;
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
        string keep = Path.Combine(library, "2.png");
        string retired = Path.Combine(library, "default-mofu-01.png");
        string retiredOther = Path.Combine(library, "default-mofu-13.png");
        string retiredNine = Path.Combine(library, "9.png");
        string retiredTen = Path.Combine(library, "10.png");
        string retiredOne = Path.Combine(library, "1.png");
        string retiredEight = Path.Combine(library, "8.png");
        File.WriteAllText(keep, "keep");
        File.WriteAllText(retired, "retired");
        File.WriteAllText(retiredOther, "retired");
        File.WriteAllText(retiredNine, "retired");
        File.WriteAllText(retiredTen, "retired");
        File.WriteAllText(retiredOne, "retired");
        File.WriteAllText(retiredEight, "retired");

        var settings = new WallpaperSettings
        {
            Enabled = true,
            Mode = WallpaperModes.Image,
            Images = { keep, retired, retiredOther, retiredNine, retiredTen, retiredOne, retiredEight },
            Current = retiredTen,
            LastIndex = 3,
            DefaultsVersion = WallpaperStore.CurrentDefaultsVersion,
        };
        WallpaperStore.Save(settings);

        WallpaperSettings loaded = WallpaperStore.Load();

        Assert.DoesNotContain(loaded.Images, path => FileNameIs(path, "default-mofu-01.png"));
        Assert.DoesNotContain(loaded.Images, path => FileNameIs(path, "default-mofu-13.png"));
        Assert.DoesNotContain(loaded.Images, path => FileNameIs(path, "9.png"));
        Assert.DoesNotContain(loaded.Images, path => FileNameIs(path, "10.png"));
        Assert.DoesNotContain(loaded.Images, path => FileNameIs(path, "1.png"));
        Assert.DoesNotContain(loaded.Images, path => FileNameIs(path, "8.png"));
        Assert.Contains(loaded.Images, path => FileNameIs(path, "2.png"));
        Assert.True(FileNameIs(loaded.Current, "2.png"));
        Assert.Equal(-1, loaded.LastIndex);
        Assert.False(File.Exists(retired));
        Assert.False(File.Exists(retiredOther));
        Assert.False(File.Exists(retiredNine));
        Assert.False(File.Exists(retiredTen));
        Assert.False(File.Exists(retiredOne));
        Assert.False(File.Exists(retiredEight));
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
            Assert.Equal(8, loaded.Images.Count);
            Assert.True(FileNameIs(loaded.Images[0], "2.png"));
            Assert.True(FileNameIs(loaded.Images[^1], "12.png"));
            Assert.DoesNotContain(loaded.Images, path => FileNameIs(path, "9.png"));
            Assert.DoesNotContain(loaded.Images, path => FileNameIs(path, "10.png"));
            Assert.DoesNotContain(loaded.Images, path => FileNameIs(path, "1.png"));
            Assert.DoesNotContain(loaded.Images, path => FileNameIs(path, "8.png"));
            Assert.True(FileNameIs(loaded.Current, "2.png"));
            Assert.Equal(WallpaperStore.CurrentDefaultsVersion, loaded.DefaultsVersion);
        });
    }

    [Fact]
    public void Load_on_current_version_removes_only_the_retired_defaults_and_keeps_custom_wallpapers()
    {
        HeadlessUi.Run(() =>
        {
            string library = WallpaperDefaults.WallpaperDirectory;
            Directory.CreateDirectory(library);

            // 新装 / 默认补齐出来的是 8 张（2~7、11、12），1、8、9、10 都不再内嵌。
            List<string> seeded = WallpaperDefaults.EnsureSeeded();
            Assert.Equal(8, seeded.Count);
            Assert.DoesNotContain(seeded, path => FileNameIs(path, "9.png"));
            Assert.DoesNotContain(seeded, path => FileNameIs(path, "10.png"));
            Assert.DoesNotContain(seeded, path => FileNameIs(path, "1.png"));
            Assert.DoesNotContain(seeded, path => FileNameIs(path, "8.png"));

            // 模拟已是最新版本、但磁盘上还留着已下线默认壁纸（1 / 8 / 9 / 10）的安装。
            string nine = Path.Combine(library, "9.png");
            string ten = Path.Combine(library, "10.png");
            string one = Path.Combine(library, "1.png");
            string eight = Path.Combine(library, "8.png");
            string custom = Path.Combine(library, "custom.png");
            File.WriteAllText(nine, "retired");
            File.WriteAllText(ten, "retired");
            File.WriteAllText(one, "retired");
            File.WriteAllText(eight, "retired");
            File.WriteAllText(custom, "custom");

            var settings = new WallpaperSettings
            {
                Enabled = true,
                Mode = WallpaperModes.Image,
                Current = ten,
                LastIndex = 10,
                DefaultsVersion = WallpaperStore.CurrentDefaultsVersion,
            };
            settings.Images.Add(custom);
            settings.Images.AddRange(seeded);
            settings.Images.Add(nine);
            settings.Images.Add(ten);
            settings.Images.Add(one);
            settings.Images.Add(eight);
            WallpaperStore.Save(settings);

            WallpaperSettings loaded = WallpaperStore.Load();

            // 只清掉已下线的默认壁纸，不触发默认补齐，也不动用户自己的壁纸和当前模式。
            Assert.Equal(9, loaded.Images.Count);
            Assert.DoesNotContain(loaded.Images, path => FileNameIs(path, "9.png"));
            Assert.DoesNotContain(loaded.Images, path => FileNameIs(path, "10.png"));
            Assert.DoesNotContain(loaded.Images, path => FileNameIs(path, "1.png"));
            Assert.DoesNotContain(loaded.Images, path => FileNameIs(path, "8.png"));
            Assert.Contains(loaded.Images, path => FileNameIs(path, "custom.png"));
            Assert.True(FileNameIs(loaded.Current, "custom.png"));
            Assert.Equal(-1, loaded.LastIndex);
            Assert.True(loaded.Enabled);
            Assert.Equal(WallpaperModes.Image, loaded.Mode);
            Assert.Equal(WallpaperStore.CurrentDefaultsVersion, loaded.DefaultsVersion);
            Assert.False(File.Exists(nine));
            Assert.False(File.Exists(ten));
            Assert.False(File.Exists(one));
            Assert.False(File.Exists(eight));
            Assert.True(File.Exists(custom));
            Assert.All(loaded.Images, path => Assert.True(File.Exists(path)));
        });
    }

    private static bool FileNameIs(string path, string name) =>
        string.Equals(Path.GetFileName(path), name, StringComparison.OrdinalIgnoreCase);
}
