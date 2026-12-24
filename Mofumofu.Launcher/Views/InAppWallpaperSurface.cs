using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;

namespace Mofumofu.Launcher.Views;

/// <summary>
/// 主窗口内部的最底层壁纸画布（图片 / 轮播）。
/// 画在 Avalonia 内容里，玻璃面板才能采样到壁纸做毛玻璃。
/// </summary>
/// <remarks>
/// 壁纸自身的模糊直接挂在绘制层上，用 Avalonia 原生的 <see cref="BlurEffect"/>：
/// 半径是 DIP，渲染时按屏幕缩放换算成物理像素，高分屏上不会像「先降采样成贴图再拉伸」那样糊成一片。
/// 代价是轮播交叉淡入的 700ms 里每帧都要重算一次全屏模糊。
/// <para>
/// 高斯核会向画布外取样，画布外是透明底，采到就会让窗口边缘发暗。
/// 所以模糊时把绘制层往外多铺一圈（负边距），多出来的这一圈由中心图片的镜像副本补上：
/// 图片本身仍然只铺满「可见区域」，四周是它的翻转镜像 —— 补边不放大，
/// 模糊前后图片的缩放比例和构图完全一致。
/// </para>
/// </remarks>
public sealed class InAppWallpaperSurface : Panel
{
    /// <summary>滑块 0-100 → 模糊半径（DIP）的换算系数。</summary>
    private const double RadiusPerPercent = 0.3;

    /// <summary>模糊时画布往外多铺几倍半径：边缘采样到的是镜像出来的壁纸，而不是画布外的透明底。</summary>
    private const double OverscanFactor = 2.0;

    private readonly MirrorLayer _layerA;
    private readonly MirrorLayer _layerB;
    private readonly Panel _groupA;
    private readonly Panel _groupB;
    private readonly DispatcherTimer _slideTimer = new();

    private List<string> _slides = [];
    private int _slideIndex;
    private bool _showingA = true;
    private bool _loading;
    private string? _pendingPath;
    private int _showVersion;
    private int _blurPercent;

    public InAppWallpaperSurface()
    {
        _layerA = new MirrorLayer();
        _layerB = new MirrorLayer();

        _groupA = CreateGroup(_layerA);
        _groupB = CreateGroup(_layerB);
        Children.Add(_groupA);
        Children.Add(_groupB);

        _slideTimer.Tick += (_, _) => AdvanceSlide();
    }

    /// <summary>每张图放在自己的组里淡入淡出，交叉淡入时两张互不影响。</summary>
    private static Panel CreateGroup(MirrorLayer layer)
    {
        var group = new Panel
        {
            Opacity = 0,
            Transitions = new Transitions
            {
                new DoubleTransition
                {
                    Property = OpacityProperty,
                    Duration = TimeSpan.FromMilliseconds(700),
                },
            },
        };
        group.Children.Add(layer);
        return group;
    }

    public void ShowImage(string path, Bitmap? bitmap = null)
    {
        StopSlideshow();
        _showVersion++;

        if (bitmap is not null)
        {
            _pendingPath = null;
            ShowBitmap(bitmap);
        }
        else
        {
            _ = LoadAndShowAsync(path);
        }
    }

    public void ShowSlideshow(IReadOnlyList<string> images, int intervalSeconds, bool shuffle,
        Bitmap? firstBitmap = null, int startIndex = 0)
    {
        _slides = images.Where(File.Exists).ToList();
        if (_slides.Count == 0)
        {
            StopSlideshow();
            return;
        }

        if (shuffle && _slides.Count > 1)
        {
            _slides = _slides.OrderBy(_ => Random.Shared.Next()).ToList();
        }

        _slideIndex = Math.Clamp(startIndex, 0, _slides.Count - 1);
        _slideTimer.Interval = TimeSpan.FromSeconds(Math.Clamp(intervalSeconds, 5, 3600));
        _slideTimer.Start();

        _showVersion++;
        if (firstBitmap is not null)
        {
            _pendingPath = null;
            ShowBitmap(firstBitmap);
        }
        else
        {
            _ = LoadAndShowAsync(_slides[_slideIndex]);
        }
    }

    /// <summary>
    /// 壁纸自身的模糊强度（0-100）：直接换算成 BlurEffect 的半径，
    /// 不再预模糊成低分辨率贴图。
    /// </summary>
    public void SetBlurPercent(int percent)
    {
        int clamped = Math.Clamp(percent, 0, 100);
        if (clamped == _blurPercent) return;
        _blurPercent = clamped;
        ApplyBlur();
    }

    private void ApplyBlur()
    {
        double radius = Math.Clamp(_blurPercent, 0, 100) * RadiusPerPercent;
        bool blurred = radius > 0.1;
        double overscan = blurred ? radius * OverscanFactor : 0;

        BlurEffect? effect = blurred ? new BlurEffect { Radius = radius } : null;

        foreach (MirrorLayer layer in new[] { _layerA, _layerB })
        {
            layer.Effect = effect;
            layer.SetOverscan(overscan);
        }
    }

    public void StopSlideshow()
    {
        _slideTimer.Stop();
        _slides = [];
        _slideIndex = 0;
    }

    /// <summary>
    /// 暂停 / 恢复轮播：关闭动效，或动态档在游戏运行中，停掉定时换图；
    /// 当前这张仍然留在屏幕上，不会变成空白。
    /// </summary>
    public void SetAmbientPaused(bool paused)
    {
        if (paused)
        {
            _slideTimer.Stop();
            return;
        }

        if (!_slideTimer.IsEnabled && _slides.Count > 0) _slideTimer.Start();
    }

    /// <summary>
    /// 加载并显示最新一次请求的图片。解码期间如果又来了新请求（切换壁纸、主题变化、连点画廊），
    /// 旧结果直接丢弃并继续解码最新那张，不能让后到的请求被 <c>_loading</c> 吞掉。
    /// </summary>
    private async Task LoadAndShowAsync(string path)
    {
        _pendingPath = path;
        if (_loading) return;
        _loading = true;
        try
        {
            while (_pendingPath is { } next)
            {
                _pendingPath = null;
                int version = _showVersion;
                Bitmap? bitmap = await Task.Run(() =>
                {
                    try
                    {
                        using FileStream stream = File.OpenRead(next);
                        return Bitmap.DecodeToWidth(stream, 2560);
                    }
                    catch
                    {
                        return null;
                    }
                });

                if (version != _showVersion) continue;
                if (bitmap is not null) ShowBitmap(bitmap);
            }
        }
        finally
        {
            _loading = false;
        }
    }

    private void ShowBitmap(Bitmap bitmap)
    {
        Panel active = _showingA ? _groupA : _groupB;
        Panel hidden = _showingA ? _groupB : _groupA;
        MirrorLayer activeLayer = _showingA ? _layerA : _layerB;

        activeLayer.SetSource(bitmap);
        active.Opacity = 1;
        hidden.Opacity = 0;
        _showingA = !_showingA;
    }

    private void AdvanceSlide()
    {
        if (_slides.Count == 0) return;

        _slideIndex = (_slideIndex + 1) % _slides.Count;
        _showVersion++;
        _ = LoadAndShowAsync(_slides[_slideIndex]);
    }

    /// <summary>
    /// 一张壁纸的绘制层：中心那块就是原图（只铺满可见区域），
    /// 四周 8 块是它按各自中心翻转的镜像副本，位置由本层排版给出、互不重叠。
    /// 模糊挂在整层上，镜像副本只为模糊提供「画布外」的取样内容。
    /// </summary>
    private sealed class MirrorLayer : Canvas
    {
        private const int Tiles = 9;

        private readonly Image[] _tiles = new Image[Tiles];
        private double _overscan;

        public MirrorLayer()
        {
            for (int i = 0; i < Tiles; i++)
            {
                int gx = i % 3;
                int gy = i / 3;

                // 拉伸对齐：排版给多大就画多大，不受「源为空时期望尺寸为 0」影响
                var image = new Image
                {
                    Stretch = Stretch.UniformToFill,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Stretch,
                };

                if (gx != 1 || gy != 1)
                {
                    // 绕自身中心翻转：左右镜像、上下镜像、四角两个方向都镜像
                    image.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);
                    image.RenderTransform = new ScaleTransform(gx == 1 ? 1 : -1, gy == 1 ? 1 : -1);
                }

                _tiles[i] = image;
                Children.Add(image);
            }
        }

        public void SetSource(Bitmap bitmap)
        {
            foreach (Image image in _tiles) image.Source = bitmap;
        }

        /// <summary>外扩量（DIP）：整层往四周多铺这么多，模糊才采得到画布外的内容。</summary>
        public void SetOverscan(double overscan)
        {
            if (Math.Abs(overscan - _overscan) < 0.01) return;
            _overscan = overscan;
            Margin = new Thickness(-overscan);
            // 负边距改了本层尺寸：显式失效一次，确保画布变化后重新排版
            InvalidateMeasure();
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            // 本层已经比可见区域每边多铺了 _overscan，中心那块只铺满可见区域
            double o = _overscan;
            double w = Math.Max(0, finalSize.Width - 2 * o);
            double h = Math.Max(0, finalSize.Height - 2 * o);
            bool mirrored = o > 0 && w > 0 && h > 0;

            for (int i = 0; i < Tiles; i++)
            {
                Image image = _tiles[i];
                int gx = i % 3;
                int gy = i / 3;
                bool isCenter = gx == 1 && gy == 1;

                bool visible = isCenter || mirrored;
                if (image.IsVisible != visible) image.IsVisible = visible;

                double left = gx == 0 ? o - w : gx == 1 ? o : o + w;
                double top = gy == 0 ? o - h : gy == 1 ? o : o + h;
                image.Measure(new Size(w, h));
                image.Arrange(new Rect(left, top, w, h));
            }

            return finalSize;
        }
    }
}
