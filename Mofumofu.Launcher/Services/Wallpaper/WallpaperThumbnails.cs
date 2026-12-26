using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;

namespace Mofumofu.Launcher.Services.Wallpaper;

/// <summary>
/// 壁纸缩略图缓存：按「解码宽度 + 路径 + 修改时间」缓存结果，
/// 壁纸列表反复刷新时不用每次都重新解码整张原图。
///
/// 有界 LRU：容量预算固定（系统内存吃紧时减半），超过预算时只淘汰最久没用的条目，
/// 不再像以前那样整表清空（清空会让下一次滚动重新解码所有可见缩略图）。
/// </summary>
public static class WallpaperThumbnails
{
    public const int DefaultWidth = 384;

    private static readonly Dictionary<string, Entry> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, long> LastUsed = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Gate = new();
    private static long _useCounter;

    private sealed record Entry(long Stamp, Bitmap Bitmap);

    /// <summary>当前缓存条目数（诊断页显示用）。</summary>
    public static int CachedCount
    {
        get
        {
            lock (Gate) return Cache.Count;
        }
    }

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
            if (Cache.TryGetValue(key, out var cached) && cached.Stamp == stamp)
            {
                LastUsed[key] = ++_useCounter;
                return cached.Bitmap;
            }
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
            // 只有缓存里已经是「同一文件版本」的条目才是并发解码重复，保留先到的；
            // 旧版本的条目（文件被改过）必须被新解码结果替换，不能继续把旧图当结果返回。
            if (Cache.TryGetValue(key, out var existing) && existing.Stamp == stamp && existing.Bitmap != bitmap)
            {
                // 并发解码出同一张：保留先到的，丢掉这一份引用让 GC 回收。
                LastUsed[key] = ++_useCounter;
                return existing.Bitmap;
            }

            Cache[key] = new Entry(stamp, bitmap);
            LastUsed[key] = ++_useCounter;
            TrimToBudgetCore();
        }

        return bitmap;
    }

    /// <summary>把缓存压回当前预算（进入游戏会话 / 最小化 / 内存吃紧时调用）。</summary>
    public static void TrimToBudget()
    {
        lock (Gate) TrimToBudgetCore();
    }

    /// <summary>超出当前预算时淘汰最久未使用的缩略图引用（不 Dispose，可能仍被界面引用）。</summary>
    private static void TrimToBudgetCore()
    {
        int budget = Math.Max(8, PerformancePolicy.WallpaperThumbnailBudget);
        if (Cache.Count <= budget) return;

        var order = new List<KeyValuePair<string, long>>(Cache.Count);
        foreach (string key in Cache.Keys)
        {
            order.Add(new KeyValuePair<string, long>(key, LastUsed.TryGetValue(key, out long used) ? used : 0));
        }

        order.Sort(static (left, right) => left.Value.CompareTo(right.Value));

        int removeCount = Cache.Count - budget;
        for (int i = 0; i < removeCount; i++)
        {
            string key = order[i].Key;
            Cache.Remove(key);
            LastUsed.Remove(key);
        }
    }

    public static void Clear()
    {
        lock (Gate)
        {
            Cache.Clear();
            LastUsed.Clear();
        }
    }
}
