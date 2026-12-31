using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Mofumofu.Launcher.Views;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Services.Wallpaper;

/// <summary>
/// 壁纸服务：对外只暴露「当前显示哪张、怎么显示」和几个变更动作，
/// 文件读写交给 <see cref="WallpaperLibrary"/>，配置读写交给 <see cref="WallpaperStore"/>。
/// </summary>
public sealed class WallpaperService
{
    private static readonly System.Diagnostics.Stopwatch StartupClock = System.Diagnostics.Stopwatch.StartNew();

    internal static void WallpaperStartupLog(string message)
        => MofuCore.Log.LogWrite.Write("INFO", $"[WallpaperStartup] {StartupClock.ElapsedMilliseconds} ms {message}");

    // 有效壁纸列表缓存：IsEnabled / IsStaticWallpaper / GlassEffects.IsActive 会在一次主题或玻璃刷新里
    // 被每张卡片反复读取。原先每次读取都对整个播放列表做 File.Exists + LINQ ToList，几百张卡时就是上万次磁盘探测。
    private readonly object _validImagesGate = new();
    private List<string>? _validImagesCache;
    private long _validImagesCacheTicks;
    private const long ValidImagesCacheTtlMilliseconds = 1000;

    private Window? _main;
    private Bitmap? _preloadedImage;
    private string _preloadedPath = string.Empty;

    private WallpaperService()
    {
        Settings = WallpaperStore.Load();
        AdvanceStartupRotation();
        WallpaperStore.Save(Settings);
        EnsurePreload(CurrentImagePath);
    }

    public static WallpaperService Instance { get; } = new();

    public WallpaperSettings Settings { get; }

    public event Action? Changed;

    public string LastError { get; private set; } = string.Empty;

    public static string SettingsPath => WallpaperStore.SettingsPath;

    public static bool IsImageFile(string path) => WallpaperLibrary.IsImageFile(path);

    /// <summary>播放列表里当前存在的图片（按列表顺序）。</summary>
    public IReadOnlyList<string> Images => ValidImages();

    public bool HasValidContent =>
        Settings.Mode != WallpaperModes.None && ValidImages().Count > 0;

    public bool IsEnabled => Settings.Enabled && HasValidContent;

    /// <summary>图片 / 轮播 / 启动切换都画在主窗口内部，方便面板毛玻璃采样。</summary>
    public bool UsesInAppSurface =>
        Settings.Mode is WallpaperModes.Image or WallpaperModes.Slideshow or WallpaperModes.Rotate;

    public int BlurPercent => Settings.BlurPercent;

    public int DimPercent => Settings.DimPercent;

    /// <summary>
    /// 壁纸遮罩的最低强度：即使把「背景遮罩」滑块拉到 0，也保留一层淡淡的黑 / 白遮罩
    /// （浅色主题白、深色主题黑），让壁纸退到背景里，保证前景文字清晰。
    /// </summary>
    public const double MinDimOpacity = 0.22;

    /// <summary>把设置里的遮罩百分比换算成实际叠加透明度，带最低可见下限。</summary>
    public static double EffectiveDimOpacity(int percent) =>
        Math.Max(Math.Clamp(percent, 0, 100) / 100.0, MinDimOpacity);

    /// <summary>当前该显示的那张：单张 = 选中的；启动切换 = 本次轮到的那张；轮播 = 起点。</summary>
    public string CurrentImagePath
    {
        get
        {
            List<string> images = ValidImages();
            if (images.Count == 0) return string.Empty;

            if (Settings.Mode == WallpaperModes.Rotate)
            {
                int index = Settings.LastIndex;
                if (index < 0 || index >= images.Count) index = 0;
                return images[index];
            }

            string current = Settings.Current;
            return images.FirstOrDefault(path => string.Equals(path, current, StringComparison.OrdinalIgnoreCase))
                   ?? images[0];
        }
    }

    public static void AttachToMainWindow(Window main) => Instance.Attach(main);

    public void Attach(Window main)
    {
        ArgumentNullException.ThrowIfNull(main);
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => Attach(main));
            return;
        }

        Detach();
        _main = main;
        // 挂到主窗口是重新求值壁纸状态的自然时机：有效壁纸列表的短 TTL 缓存可能还是旧壁纸库的画面，
        // 直接沿用会让刚改过的设置 / 刚补进来的文件在最初这一秒内被判成「没有有效壁纸」。
        InvalidateValidImages();

        if (main.IsVisible)
        {
            Apply();
        }
        else
        {
            main.Opened += OnMainOpened;
        }
    }

    private void OnMainOpened(object? sender, EventArgs e)
    {
        if (_main is not null) _main.Opened -= OnMainOpened;
        Apply();
    }

    public void Detach()
    {
        if (_main is not null)
        {
            _main.Opened -= OnMainOpened;
        }

        _main = null;
    }

    // ---------- 变更 ----------

    public void SetEnabled(bool enabled) => Update(settings => settings.Enabled = enabled);

    public void SetMode(string mode) => Update(settings => settings.Mode = WallpaperModes.Normalize(mode));

    public void SetBlurPercent(int percent) =>
        Update(settings => settings.BlurPercent = Math.Clamp(percent, 0, 100));

    public void SetDimPercent(int percent) =>
        Update(settings => settings.DimPercent = Math.Clamp(percent, 0, 100));

    public void SetIntervalSeconds(int seconds) =>
        Update(settings => settings.IntervalSeconds = Math.Clamp(seconds, 5, 3600));

    public void SetShuffle(bool shuffle) => Update(settings => settings.Shuffle = shuffle);

    /// <summary>把某张设为当前壁纸；关闭状态下点选会自动打开。</summary>
    public void Select(string path) => Update(settings =>
    {
        List<string> images = settings.Images.Where(IsImageFile).ToList();
        string? target = images.FirstOrDefault(image =>
            string.Equals(image, path, StringComparison.OrdinalIgnoreCase));
        if (target is null) return;

        settings.Current = target;
        settings.LastIndex = Math.Max(0, images.IndexOf(target));
        if (settings.Mode == WallpaperModes.None) settings.Mode = WallpaperModes.Image;
        settings.Enabled = true;
    });

    /// <summary>把外部图片导入壁纸库并加入播放列表，返回库内的新路径。</summary>
    public IReadOnlyList<string> Import(IEnumerable<string> paths)
    {
        List<string> imported = WallpaperLibrary.Import(paths);
        if (imported.Count == 0)
        {
            LastError = L.T("Wallpaper.Error.ImportFailed", "没有可导入的图片");
            Changed?.Invoke();
            return imported;
        }

        Update(settings =>
        {
            foreach (string path in imported)
            {
                if (!settings.Images.Contains(path, StringComparer.OrdinalIgnoreCase))
                {
                    settings.Images.Add(path);
                }
            }

            if (settings.Current.Length == 0) settings.Current = imported[0];
            if (settings.Mode == WallpaperModes.None) settings.Mode = WallpaperModes.Image;
            settings.Enabled = true;
        });

        return imported;
    }

    /// <summary>兼容旧调用：等同于导入。</summary>
    public void AddImages(IEnumerable<string> images) => Import(images);

    /// <summary>从播放列表移除，并删除壁纸库里的文件。</summary>
    public void Remove(string path) => Update(settings =>
    {
        int removed = settings.Images.RemoveAll(image =>
            string.Equals(image, path, StringComparison.OrdinalIgnoreCase));
        if (removed == 0) return;

        WallpaperLibrary.Delete(path);

        if (string.Equals(settings.Current, path, StringComparison.OrdinalIgnoreCase))
        {
            settings.Current = settings.Images.FirstOrDefault() ?? string.Empty;
        }

        // 列表变了，轮换进度从头来，避免指向已经不存在的那张。
        settings.LastIndex = -1;
    });

    /// <summary>兼容旧调用。</summary>
    public void RemoveImage(string path) => Remove(path);

    /// <summary>把缺失的默认壁纸补回播放列表（不会删掉用户自己的图）。</summary>
    public void RestoreDefaults() => Update(settings =>
    {
        foreach (string path in WallpaperDefaults.EnsureSeeded())
        {
            if (!settings.Images.Contains(path, StringComparer.OrdinalIgnoreCase))
            {
                settings.Images.Add(path);
            }
        }

        if (settings.Current.Length == 0)
        {
            settings.Current = settings.Images.FirstOrDefault() ?? string.Empty;
        }
    });

    /// <summary>重新读一遍有效壁纸并应用；外部改了播放列表 / 文件时调用方指望立刻看到结果，不能吃缓存。</summary>
    public void Refresh()
    {
        InvalidateValidImages();
        Apply();
    }

    public void NotifyThemeChanged()
    {
    }

    // ---------- 内部 ----------

    private void Update(Action<WallpaperSettings> mutate)
    {
        mutate(Settings);
        InvalidateValidImages();
        WallpaperStore.Save(Settings);
        Apply();
    }

    private void Apply()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Apply);
            return;
        }

        try
        {
            var mainWindow = _main as MainWindow;

            if (!IsEnabled)
            {
                LastError = Settings.Enabled && Settings.Mode != WallpaperModes.None
                    ? L.T("Wallpaper.Error.NoContent", "壁纸文件不存在或已被删除")
                    : string.Empty;
                mainWindow?.WallpaperSurface.StopSlideshow();
                if (mainWindow is not null) mainWindow.WallpaperSurface.IsVisible = false;
                Changed?.Invoke();
                return;
            }

            List<string> images = ValidImages();
            if (mainWindow is not null)
            {
                var surface = mainWindow.WallpaperSurface;
                surface.IsVisible = true;

                if (Settings.Mode == WallpaperModes.Slideshow)
                {
                    string start = CurrentImagePath;
                    int startIndex = Math.Max(0, images.FindIndex(image =>
                        string.Equals(image, start, StringComparison.OrdinalIgnoreCase)));
                    EnsurePreload(images[startIndex]);
                    surface.ShowSlideshow(images, Settings.IntervalSeconds, Settings.Shuffle,
                        CachedBitmap(images[startIndex]), startIndex);
                }
                else
                {
                    string path = CurrentImagePath;
                    EnsurePreload(path);
                    surface.ShowImage(path, CachedBitmap(path));
                }
            }

            LastError = string.Empty;
        }
        catch (Exception exception)
        {
            LastError = exception.Message;
        }

        Changed?.Invoke();
    }

    private List<string> ValidImages()
    {
        long now = Environment.TickCount64;
        lock (_validImagesGate)
        {
            // 引用整体替换而不原地改列表，已拿到旧快照的调用方（ShowSlideshow 等）不受影响；
            // 短 TTL 兜底用户在外部直接删改壁纸库文件的情况，Update 内改设置则立即失效。
            if (_validImagesCache is not null &&
                now - _validImagesCacheTicks < ValidImagesCacheTtlMilliseconds)
            {
                return _validImagesCache;
            }

            List<string> valid = Settings.Images.Where(IsImageFile).ToList();
            _validImagesCache = valid;
            _validImagesCacheTicks = now;
            return valid;
        }
    }

    private void InvalidateValidImages()
    {
        lock (_validImagesGate)
        {
            _validImagesCache = null;
        }
    }

    /// <summary>rotate 模式：每次启动推进一张，按列表顺序循环。</summary>
    private void AdvanceStartupRotation()
    {
        if (Settings.Mode != WallpaperModes.Rotate) return;

        List<string> images = ValidImages();
        if (images.Count == 0) return;

        int next = Settings.LastIndex + 1;
        Settings.LastIndex = next < 0 || next >= images.Count ? 0 : next;
    }

    /// <summary>提前在后台解码当前这张，避免壁纸出现后才开始加载。</summary>
    private void EnsurePreload(string path)
    {
        if (path.Length == 0 || !IsImageFile(path) || _preloadedPath == path) return;

        _preloadedPath = path;
        _preloadedImage = null;

        _ = Task.Run(() => DecodeBitmap(path))
            .ContinueWith(task => Dispatcher.UIThread.Post(() =>
            {
                if (task.Result is not null && _preloadedPath == path)
                {
                    _preloadedImage = task.Result;
                }
            }));
    }

    private Bitmap? CachedBitmap(string path) =>
        _preloadedPath == path ? _preloadedImage : null;

    private static Bitmap? DecodeBitmap(string path)
    {
        try
        {
            using FileStream stream = File.OpenRead(path);
            return Bitmap.DecodeToWidth(stream, 2560);
        }
        catch
        {
            return null;
        }
    }
}
