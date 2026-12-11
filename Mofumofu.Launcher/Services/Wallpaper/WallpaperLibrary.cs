using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Mofumofu.Launcher.Services.Wallpaper;

/// <summary>
/// 壁纸库：所有壁纸文件都放在同一个目录里。
/// 导入 = 把外部图片复制进目录；移除 = 从目录里删文件；播放列表只记路径与顺序。
/// </summary>
public static class WallpaperLibrary
{
    private static readonly string[] ImageExtensions =
        [".png", ".jpg", ".jpeg", ".bmp", ".webp", ".gif"];

    public static string Directory => WallpaperDefaults.WallpaperDirectory;

    public static bool IsImageFile(string path) =>
        !string.IsNullOrWhiteSpace(path)
        && File.Exists(path)
        && ImageExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    /// <summary>路径是否就在壁纸库目录里（避免误删库外的文件）。</summary>
    public static bool IsInsideLibrary(string path)
    {
        try
        {
            string directory = Path.GetDirectoryName(Path.GetFullPath(path)) ?? string.Empty;
            string library = Path.GetFullPath(Directory);
            return string.Equals(
                directory.TrimEnd(Path.DirectorySeparatorChar),
                library.TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>把外部图片复制进壁纸库，返回库内的新路径（重名自动加序号）。</summary>
    public static List<string> Import(IEnumerable<string> paths)
    {
        var imported = new List<string>();
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
        }
        catch
        {
            return imported;
        }

        foreach (string source in paths)
        {
            if (!IsImageFile(source)) continue;

            try
            {
                string target = UniquePath(Path.GetFileName(source));
                File.Copy(source, target, overwrite: false);
                imported.Add(target);
            }
            catch
            {
            }
        }

        return imported;
    }

    /// <summary>从壁纸库删除文件；库外的路径一律不动。</summary>
    public static bool Delete(string path)
    {
        if (!IsInsideLibrary(path)) return false;

        try
        {
            if (File.Exists(path)) File.Delete(path);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string UniquePath(string fileName)
    {
        string safe = Sanitize(fileName);
        string candidate = Path.Combine(Directory, safe);
        if (!File.Exists(candidate)) return candidate;

        string stem = Path.GetFileNameWithoutExtension(safe);
        string extension = Path.GetExtension(safe);
        for (int i = 2; i < 1000; i++)
        {
            candidate = Path.Combine(Directory, $"{stem}-{i}{extension}");
            if (!File.Exists(candidate)) return candidate;
        }

        return Path.Combine(Directory, $"{stem}-{Guid.NewGuid():N}{extension}");
    }

    private static string Sanitize(string fileName)
    {
        var invalid = Path.GetInvalidFileNameChars();
        string name = new string(fileName.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return name.Length == 0 ? "wallpaper.png" : name;
    }
}
