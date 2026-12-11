using System.Collections.Generic;

namespace Mofumofu.Launcher.Services.Wallpaper;

/// <summary>壁纸的显示方式。</summary>
public static class WallpaperModes
{
    /// <summary>不显示壁纸。</summary>
    public const string None = "none";

    /// <summary>固定显示选中的那一张。</summary>
    public const string Image = "image";

    /// <summary>按间隔自动轮播。</summary>
    public const string Slideshow = "slideshow";

    /// <summary>每次启动启动器时切到下一张，运行期间不换图。</summary>
    public const string Rotate = "rotate";

    public static bool IsValid(string? mode) => mode is Image or Slideshow or Rotate or None;

    public static string Normalize(string? mode) => IsValid(mode) ? mode! : Rotate;
}

/// <summary>
/// 壁纸设置：只记「用哪些图、什么顺序、怎么显示」，图片文件本身由
/// <see cref="WallpaperLibrary"/> 统一放在壁纸目录里。
/// </summary>
public sealed class WallpaperSettings
{
    public bool Enabled { get; set; }

    public string Mode { get; set; } = WallpaperModes.Rotate;

    /// <summary>播放列表：数组顺序就是轮播 / 启动切换的顺序。</summary>
    public List<string> Images { get; set; } = new();

    /// <summary>单张模式下选中的那张；轮播 / 启动切换时作为起点。</summary>
    public string Current { get; set; } = string.Empty;

    public int IntervalSeconds { get; set; } = 30;

    public bool Shuffle { get; set; }

    public int BlurPercent { get; set; } = 20;

    public int DimPercent { get; set; } = 40;

    /// <summary>rotate 模式下上一次显示的是列表里的第几张；-1 表示还没显示过。</summary>
    public int LastIndex { get; set; } = -1;

    /// <summary>默认壁纸列表的版本号；只给「没动过的默认配置」补齐一次新壁纸。</summary>
    public int DefaultsVersion { get; set; }
}
