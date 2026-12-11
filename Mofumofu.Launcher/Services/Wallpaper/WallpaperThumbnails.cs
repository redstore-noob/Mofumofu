using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;

namespace Mofumofu.Launcher.Services.Wallpaper;

/// <summary>
/// 壁纸缩略图缓存：按「解码宽度 + 路径 + 修改时间」缓存结果，
/// 壁纸列表反复刷新时不用每次都重新解码整张原图。
/// </summary>
public static class WallpaperThumbnails
{
    public const int DefaultWidth = 384;

    private const int Capacity = 96;

    private static readonly Dictionary<string, Entry> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Gate = new();

    private sealed record Entry(long Stamp, Bitmap Bitmap);

    public static Task<Bitmap?> LoadAsync(string path, int width = DefaultWidth) =>
        Task.Run(() => Load(path, width));

    public static Bitmap? Load(string path, int width = DefaultWidth)
    {
        if (!WallpaperLibrary.IsImageFile(path)) return null;

        long stamp;
        try
        {
            stamp = File.GetLastWriteTimeUtc(path).Ticks;
        }
        catch
        {
            return null;
        }

        string key = $"{width}|{path}";
        lock (Gate)
        {
            if (Cache.TryGetValue(key, out var cached) && cached.Stamp == stamp) return cached.Bitmap;
        }

        Bitmap? bitmap;
        try
        {
            using FileStream stream = File.OpenRead(path);
            bitmap = Bitmap.DecodeToWidth(stream, width);
        }
        catch
        {
            return null;
        }

        lock (Gate)
        {
            if (Cache.Count >= Capacity) Cache.Clear();
            Cache[key] = new Entry(stamp, bitmap);
        }

        return bitmap;
    }

    public static void Clear()
    {
        lock (Gate) Cache.Clear();
    }
}
