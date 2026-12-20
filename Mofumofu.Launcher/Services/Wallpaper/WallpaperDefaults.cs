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
        ("Wallpapers/1.png", "1.png"),
        ("Wallpapers/2.png", "2.png"),
        ("Wallpapers/3.png", "3.png"),
        ("Wallpapers/4.png", "4.png"),
        ("Wallpapers/5.png", "5.png"),
        ("Wallpapers/6.png", "6.png"),
        ("Wallpapers/7.png", "7.png"),
        ("Wallpapers/8.png", "8.png"),
        ("Wallpapers/9.png", "9.png"),
        ("Wallpapers/10.png", "10.png"),
        ("Wallpapers/11.png", "11.png"),
        ("Wallpapers/12.png", "12.png"),
    ];

    /// <summary>已经下线的默认壁纸文件名：老版本释放到壁纸目录里的这几张，升级时从播放列表与磁盘一并清掉。</summary>
    private static readonly string[] RetiredFileNames =
    [
        "default-mofu.png",
        "default-mofu-01.png",
        "default-mofu-02.png",
        "default-mofu-03.png",
        "default-mofu-04.png",
        "default-mofu-05.png",
        "default-mofu-06.png",
        "default-mofu-07.png",
        "default-mofu-08.png",
        "default-mofu-09.png",
        "default-mofu-10.png",
        "default-mofu-11.png",
        "default-mofu-12.png",
        "default-mofu-13.png",
        "default-mofu-14.png",
        "default-mofu-15.png",
    ];

    internal static IReadOnlyList<string> RetiredDefaults => RetiredFileNames;

    public static string WallpaperDirectory => Path.Combine(
        MofuCore.Config.YamlRead.DataRoot,
        MofuCore.Config.YamlRead.DataDirectoryName,
        "wallpapers");

    /// <summary>默认壁纸组里第一张的落地路径。</summary>
    public static string DefaultPath => Path.Combine(WallpaperDirectory, "1.png");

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

    /// <summary>路径是否指向某张默认壁纸（含已经下线的旧默认壁纸），用来判断配置是否仍是「没动过的默认状态」。</summary>
    public static bool IsDefaultOrRetiredPath(string path) =>
        IsDefaultPath(path) || IsRetiredDefaultPath(path);

    /// <summary>路径是否指向壁纸目录里的某张默认壁纸（当前随启动器发行的那一组）。</summary>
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
