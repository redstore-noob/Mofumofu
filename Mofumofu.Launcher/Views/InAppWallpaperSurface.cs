using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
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
/// 壁纸自身的模糊（设置里的「壁纸模糊」）不给全屏 Image 挂 <c>Effect</c>——
/// 那会在轮播交叉淡入的 700ms 里每帧重算一次全屏模糊；改成预模糊成一张 1/4 分辨率的贴图
/// 叠在清晰图上面，只在换图 / 改尺寸 / 改模糊强度时重算。
/// </remarks>
public sealed class InAppWallpaperSurface : Panel
{
    /// <summary>模糊前的降采样倍数。4 表示在 1/4 分辨率下模糊，像素量约为 1/16。</summary>
    private const int BlurDownsample = 4;

    private readonly Image _imageA;
    private readonly Image _imageB;
    private readonly Image _blurA;
    private readonly Image _blurB;
    private readonly Panel _groupA;
    private readonly Panel _groupB;
    private readonly DispatcherTimer _slideTimer = new();

    private List<string> _slides = [];
    private int _slideIndex;
    private bool _showingA = true;
    private bool _loading;
    private int _blurPercent;

    public InAppWallpaperSurface()
    {
        _imageA = CreateSharpImage();
        _imageB = CreateSharpImage();
        _blurA = CreateBlurOverlay();
        _blurB = CreateBlurOverlay();

        _groupA = CreateGroup(_imageA, _blurA);
        _groupB = CreateGroup(_imageB, _blurB);
        Children.Add(_groupA);
        Children.Add(_groupB);

        _slideTimer.Tick += (_, _) => AdvanceSlide();
    }

    private static Image CreateSharpImage() => new()
    {
        Stretch = Stretch.UniformToFill,
        IsVisible = true,
    };

    /// <summary>预模糊贴图已经按表面尺寸铺好了，这里只需要拉伸填满。</summary>
    private static Image CreateBlurOverlay()
    {
        var image = new Image
        {
            Stretch = Stretch.Fill,
            IsHitTestVisible = false,
            IsVisible = false,
        };
        RenderOptions.SetBitmapInterpolationMode(image, BitmapInterpolationMode.MediumQuality);
        return image;
    }

    /// <summary>清晰图和它的模糊层放在同一组里一起淡入淡出，交叉淡入时两层保持同步。</summary>
    private static Panel CreateGroup(Image sharp, Image blur)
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
        group.Children.Add(sharp);
        group.Children.Add(blur);
        return group;
    }

    public void ShowImage(string path, Bitmap? bitmap = null)
    {
        StopSlideshow();

        if (bitmap is not null) ShowBitmap(bitmap);
        else _ = LoadAndShowAsync(path);
    }

    public void ShowSlideshow(IReadOnlyList<string> images, int intervalSeconds, bool shuffle,
        Bitmap? firstBitmap = null)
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

        _slideIndex = 0;
        _slideTimer.Interval = TimeSpan.FromSeconds(Math.Clamp(intervalSeconds, 5, 3600));
        _slideTimer.Start();

        if (firstBitmap is not null) ShowBitmap(firstBitmap);
        else _ = LoadAndShowAsync(_slides[0]);
    }

    /// <summary>
    /// 壁纸自身的模糊强度（0-100）。改成预模糊贴图后，这里只影响那张低分辨率贴图，
    /// 不再让全屏 Image 每帧重算模糊。
    /// </summary>
    public void SetBlurPercent(int percent)
    {
        int clamped = Math.Clamp(percent, 0, 100);
        if (clamped == _blurPercent) return;
        _blurPercent = clamped;
        RebuildBlurOverlays();
    }

    public void StopSlideshow()
    {
        _slideTimer.Stop();
        _slides = [];
        _slideIndex = 0;
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        RebuildBlurOverlays();
    }

    private async Task LoadAndShowAsync(string path)
    {
        if (_loading) return;
        _loading = true;
        try
        {
            Bitmap? bitmap = await Task.Run(() =>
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
            });

            if (bitmap is not null) ShowBitmap(bitmap);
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
        Image activeSharp = _showingA ? _imageA : _imageB;

        activeSharp.Source = bitmap;
        active.Opacity = 1;
        hidden.Opacity = 0;
        _showingA = !_showingA;

        RebuildBlurOverlays();
    }

    private void RebuildBlurOverlays()
    {
        ApplyBlurOverlay(_blurA, _imageA.Source as Bitmap);
        ApplyBlurOverlay(_blurB, _imageB.Source as Bitmap);
    }

    private void ApplyBlurOverlay(Image target, Bitmap? source)
    {
        var previous = target.Source as RenderTargetBitmap;
        double radius = Math.Clamp(_blurPercent, 0, 100) * 0.3;

        target.Source = radius <= 0.1
            ? null
            : CreateBlurred(source, Bounds.Size, radius);
        target.IsVisible = target.Source is not null;

        previous?.Dispose();
    }

    /// <summary>
    /// 把壁纸按 UniformToFill 铺满 <paramref name="surfaceSize"/>，在 1/<see cref="BlurDownsample"/>
    /// 分辨率下做一次模糊，返回覆盖整个表面的低分辨率位图。
    /// 模糊在缩放空间里进行，所以视觉半径与全分辨率一致，但像素量只有 1/16。
    /// </summary>
    private static RenderTargetBitmap? CreateBlurred(Bitmap? source, Size surfaceSize, double radius)
    {
        if (source is null || radius <= 0) return null;
        if (surfaceSize.Width < 1 || surfaceSize.Height < 1) return null;

        var pixelSize = new PixelSize(
            Math.Max(1, (int)Math.Ceiling(surfaceSize.Width / BlurDownsample)),
            Math.Max(1, (int)Math.Ceiling(surfaceSize.Height / BlurDownsample)));

        var target = new RenderTargetBitmap(pixelSize, new Vector(96, 96));
        try
        {
            using var context = target.CreateDrawingContext();
            var dest = new Rect(default, surfaceSize);

            using (context.PushTransform(Matrix.CreateScale(1.0 / BlurDownsample, 1.0 / BlurDownsample)))
            using (context.PushEffect(new BlurEffect { Radius = radius }, dest))
            {
                context.DrawImage(source, CoverSourceRect(source.Size, surfaceSize), dest);
            }

            return target;
        }
        catch
        {
            target.Dispose();
            return null;
        }
    }

    /// <summary>UniformToFill 下从原图里取哪一块来铺满目标尺寸。</summary>
    private static Rect CoverSourceRect(Size sourceSize, Size destSize)
    {
        if (sourceSize.Width <= 0 || sourceSize.Height <= 0) return new Rect(default, sourceSize);
        if (destSize.Width <= 0 || destSize.Height <= 0) return new Rect(default, sourceSize);

        double sourceAspect = sourceSize.Width / sourceSize.Height;
        double destAspect = destSize.Width / destSize.Height;

        if (sourceAspect > destAspect)
        {
            double width = sourceSize.Height * destAspect;
            return new Rect((sourceSize.Width - width) / 2, 0, width, sourceSize.Height);
        }

        double height = sourceSize.Width / destAspect;
        return new Rect(0, (sourceSize.Height - height) / 2, sourceSize.Width, height);
    }

    private void AdvanceSlide()
    {
        if (_slides.Count == 0) return;

        _slideIndex = (_slideIndex + 1) % _slides.Count;
        _ = LoadAndShowAsync(_slides[_slideIndex]);
    }
}
