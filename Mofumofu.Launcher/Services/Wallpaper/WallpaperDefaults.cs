using System;
using System.Collections.Generic;
using System.IO;
using Avalonia.Platform;

namespace Mofumofu.Launcher.Services.Wallpaper;

public static class WallpaperDefaults
{
    private const string AssetRoot = "avares://Mofumofu.Launcher/Assets/";

    /// <summary>随启动器发行的默认壁纸：资源内相对路径 -> 释放到壁纸目录的文件名（数组顺序即默认顺序）。</summary>
    private static readonly (string Asset, string FileName)[] Defaults =
    [
        ("default-wallpaper.png", "default-mofu.png"),
        ("Wallpapers/default-mofu-01.png", "default-mofu-01.png"),
        ("Wallpapers/default-mofu-02.png", "default-mofu-02.png"),
        ("Wallpapers/default-mofu-03.png", "default-mofu-03.png"),
        ("Wallpapers/default-mofu-04.png", "default-mofu-04.png"),
        ("Wallpapers/default-mofu-05.png", "default-mofu-05.png"),
        ("Wallpapers/default-mofu-06.png", "default-mofu-06.png"),
        ("Wallpapers/default-mofu-12.png", "default-mofu-12.png"),
        ("Wallpapers/default-mofu-13.png", "default-mofu-13.png"),
        ("Wallpapers/default-mofu-14.png", "default-mofu-14.png"),
        ("Wallpapers/default-mofu-15.png", "default-mofu-15.png"),
    ];

    /// <summary>已经下线的默认壁纸文件名：老版本释放到壁纸目录里的这几张，升级时从播放列表与磁盘一并清掉。</summary>
    private static readonly string[] RetiredFileNames =
    [
        "default-mofu-07.png",
        "default-mofu-08.png",
        "default-mofu-09.png",
        "default-mofu-10.png",
        "default-mofu-11.png",
    ];

    internal static IReadOnlyList<string> RetiredDefaults => RetiredFileNames;

    public static string WallpaperDirectory => Path.Combine(
        MofuCore.Config.YamlRead.DataRoot,
        MofuCore.Config.YamlRead.DataDirectoryName,
        "wallpapers");

    /// <summary>最初那张默认壁纸的落地路径，老配置里已经在引用它。</summary>
    public static string DefaultPath => Path.Combine(WallpaperDirectory, "default-mofu.png");

    /// <summary>把缺失的默认壁纸释放到壁纸目录，返回当前可用的全部默认壁纸（按默认顺序）。</summary>
    public static List<string> EnsureSeeded()
    {
        var seeded = new List<string>();
        try
        {
            Directory.CreateDirectory(WallpaperDirectory);
        }
        catch
        {
            return seeded;
        }

        foreach (var (asset, fileName) in Defaults)
        {
            string target = Path.Combine(WallpaperDirectory, fileName);
            try
            {
                if (!File.Exists(target))
                {
                    using Stream? source = AssetLoader.Open(new Uri(AssetRoot + asset));
                    if (source is null) continue;

                    string temporary = target + ".tmp";
                    using (FileStream destination = File.Create(temporary))
                    {
                        source.CopyTo(destination);
                    }
                    File.Move(temporary, target, true);
                }

                if (File.Exists(target)) seeded.Add(target);
            }
            catch
            {
            }
        }

        return seeded;
    }

    /// <summary>路径是否指向已下线的默认壁纸（壁纸目录里已不再随启动器发行的那些文件名）。</summary>
    public static bool IsRetiredDefaultPath(string path)
    {
        if (TryFileNameInWallpaperDirectory(path, out string name) == false) return false;
        foreach (string retired in RetiredFileNames)
        {
            if (string.Equals(name, retired, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    /// <summary>取出路径指向壁纸目录里的哪个文件名；路径不在壁纸目录里时返回 false。</summary>
    private static bool TryFileNameInWallpaperDirectory(string path, out string name)
    {
        name = string.Empty;
        if (string.IsNullOrWhiteSpace(path)) return false;

        string directory;
        try
        {
            directory = Path.GetDirectoryName(path) ?? string.Empty;
            name = Path.GetFileName(path);
        }
        catch
        {
            return false;
        }

        if (name.Length == 0) return false;
        return string.Equals(
            directory.TrimEnd(Path.DirectorySeparatorChar),
            WallpaperDirectory.TrimEnd(Path.DirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>路径是否指向壁纸目录里的某张默认壁纸（用来判断配置是否仍是「没动过的默认状态」）。</summary>
    public static bool IsDefaultPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;

        string directory;
        string name;
        try
        {
            directory = Path.GetDirectoryName(path) ?? string.Empty;
            name = Path.GetFileName(path);
        }
        catch
        {
            return false;
        }

        if (name.Length == 0) return false;
        if (!string.Equals(
                directory.TrimEnd(Path.DirectorySeparatorChar),
                WallpaperDirectory.TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        foreach (var (_, fileName) in Defaults)
        {
            if (string.Equals(name, fileName, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }
}
