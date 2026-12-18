using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Wallpaper;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

/// <summary>
/// 壁纸管理面板：模式分段按钮 + 壁纸库画廊。
/// 点缩略图即设为当前，× 移除，导入 / 恢复默认都在同一块里完成。
/// </summary>
public partial class WallpaperPicker : UserControl
{
    private static readonly FilePickerFileType ImageType = new("图片")
    {
        Patterns = ["*.png", "*.jpg", "*.jpeg", "*.bmp", "*.webp", "*.gif"],
    };

    private readonly List<WallpaperTile> _tiles = [];
    // 从构造起就处于加载态：模板初次应用时滑块的 ValueChanged 不能把 0 写回壁纸设置。
    private bool _loading = true;
    private bool _panelActive;
    private int _galleryVersion;

    public WallpaperPicker()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => ActivatePanel();
        DetachedFromVisualTree += (_, _) => DeactivatePanel();
    }

    internal void ActivatePanel()
    {
        if (_panelActive) return;
        _panelActive = true;
        WallpaperService.Instance.Changed += OnServiceChanged;
        _ = RefreshAsync();
    }

    internal void DeactivatePanel()
    {
        if (!_panelActive) return;
        _panelActive = false;
        _galleryVersion++;
        WallpaperService.Instance.Changed -= OnServiceChanged;
    }

    private void OnServiceChanged()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => _ = RefreshAsync());
            return;
        }

        _ = RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        if (!_panelActive) return;
        WallpaperService service = WallpaperService.Instance;
        WallpaperSettings settings = service.Settings;

        _loading = true;
        try
        {
            EnabledSwitch.IsChecked = settings.Enabled;
            ModeRotateButton.IsChecked = settings.Mode == WallpaperModes.Rotate;
            ModeSlideshowButton.IsChecked = settings.Mode == WallpaperModes.Slideshow;
            ModeImageButton.IsChecked = settings.Mode == WallpaperModes.Image;
            ModeNoneButton.IsChecked = settings.Mode == WallpaperModes.None;

            IntervalSlider.Value = settings.IntervalSeconds;
            IntervalValue.Text = L.T("Wallpaper.Interval.Value", "{0} 秒", settings.IntervalSeconds);
            ShuffleSwitch.IsChecked = settings.Shuffle;

            BlurSlider.Value = Math.Clamp(settings.BlurPercent, 0, 100);
            DimSlider.Value = Math.Clamp(settings.DimPercent, 0, 100);
            BlurValue.Text = $"{settings.BlurPercent}%";
            DimValue.Text = $"{settings.DimPercent}%";

            SlideshowRow.IsVisible = settings.Mode == WallpaperModes.Slideshow;
            ModeHintText.Text = settings.Mode switch
            {
                WallpaperModes.Rotate => L.T("Wallpaper.RotateHint", "每次启动启动器时切换到下一张图片。"),
                WallpaperModes.Slideshow => L.T("Wallpaper.SlideshowHint", "按设定的间隔自动轮播。"),
                WallpaperModes.Image => L.T("Wallpaper.ImageHint", "固定显示选中的那一张。"),
                _ => L.T("Wallpaper.NoneHint", "不显示壁纸。"),
            };

            StatusText.Text = service.LastError.Length > 0
                ? L.T("Wallpaper.Status.Error", "壁纸未生效：{0}", service.LastError)
                : settings.Enabled
                    ? L.T("Wallpaper.Status.On", "壁纸已启用")
                    : L.T("Wallpaper.Status.Off", "壁纸已关闭");
        }
        finally
        {
            _loading = false;
        }

        await RefreshGalleryAsync();
    }

    /// <summary>设置页搜索会重设所有行的可见性，这里把轮播专属行拉回当前模式。</summary>
    public void SyncModeVisibility()
    {
        SlideshowRow.IsVisible = WallpaperService.Instance.Settings.Mode == WallpaperModes.Slideshow;
    }

    private async Task RefreshGalleryAsync()
    {
        WallpaperService service = WallpaperService.Instance;
        IReadOnlyList<string> images = service.Images;
        string current = service.CurrentImagePath;

        int version = ++_galleryVersion;
        var tiles = new List<WallpaperTile>(images.Count);
        foreach (string path in images)
        {
            tiles.Add(new WallpaperTile
            {
                Path = path,
                Thumbnail = await WallpaperThumbnails.LoadAsync(path),
                IsCurrent = string.Equals(path, current, StringComparison.OrdinalIgnoreCase),
            });
            if (version != _galleryVersion) return;
        }

        _tiles.Clear();
        _tiles.AddRange(tiles);
        GalleryList.ItemsSource = null;
        GalleryList.ItemsSource = _tiles;

        EmptyText.IsVisible = tiles.Count == 0;
        CountText.Text = L.T("Wallpaper.Count", "{0} 张壁纸", tiles.Count);
    }

    private void OnEnabledChanged(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;

        WallpaperService.Instance.SetEnabled(EnabledSwitch.IsChecked == true);
    }

    private void OnModeClick(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        if (sender is not ToggleButton { Tag: string mode }) return;

        WallpaperService.Instance.SetMode(mode);
    }

    private async void OnAddClick(object? sender, RoutedEventArgs e)
    {
        IReadOnlyList<string> paths = await PickFilesAsync();
        if (paths.Count == 0) return;

        WallpaperService.Instance.Import(paths);
    }

    private void OnRestoreClick(object? sender, RoutedEventArgs e)
    {
        WallpaperService.Instance.RestoreDefaults();
    }

    private void OnTilePressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border { Tag: string path }) return;

        WallpaperService.Instance.Select(path);
    }

    private void OnRemoveClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string path })
        {
            WallpaperService.Instance.Remove(path);
        }
    }

    private void OnIntervalChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        IntervalValue.Text = L.T("Wallpaper.Interval.Value", "{0} 秒", (int)IntervalSlider.Value);
        if (_loading) return;

        WallpaperService.Instance.SetIntervalSeconds((int)IntervalSlider.Value);
    }

    private void OnShuffleChanged(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;

        WallpaperService.Instance.SetShuffle(ShuffleSwitch.IsChecked == true);
    }

    private void OnBlurChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        int value = (int)Math.Round(e.NewValue);
        BlurValue.Text = value + "%";
        if (_loading) return;

        WallpaperService.Instance.SetBlurPercent(value);
    }

    private void OnDimChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        int value = (int)Math.Round(e.NewValue);
        DimValue.Text = value + "%";
        if (_loading) return;

        WallpaperService.Instance.SetDimPercent(value);
    }

    private async Task<IReadOnlyList<string>> PickFilesAsync()
    {
        if (TopLevel.GetTopLevel(this) is not { } topLevel) return [];

        try
        {
            var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = L.T("Wallpaper.PickerTitle", "选择壁纸文件"),
                AllowMultiple = true,
                FileTypeFilter = [ImageType],
            });

            return files
                .Select(file => file.Path.LocalPath)
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    /// <summary>画廊里的一张壁纸（缩略图已缓存，列表重建时直接复用）。</summary>
    public sealed class WallpaperTile
    {
        public string Path { get; init; } = string.Empty;

        public Bitmap? Thumbnail { get; init; }

        public bool IsCurrent { get; init; }
    }
}
