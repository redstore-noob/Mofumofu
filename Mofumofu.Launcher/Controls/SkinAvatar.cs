using System;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Mofumofu.Launcher.Services;
using NekoUI.Services;

namespace Mofumofu.Launcher.Controls;

/// <summary>
/// 皮肤头像的来源：皮肤贴图的字节、data URL、本地文件或远程地址。
/// 远程地址支持 http(s)（Yggdrasil / Mojang 档案）、file:// 与 avares://（启动器内嵌贴图）。
/// </summary>
public sealed record SkinAvatarSource
{
    /// <summary>皮肤 PNG 的原始字节。</summary>
    public byte[]? Bytes { get; init; }

    /// <summary>data:image/png;base64,… 形式的皮肤贴图。</summary>
    public string? DataUrl { get; init; }

    /// <summary>本机皮肤 PNG 路径。</summary>
    public string? FilePath { get; init; }

    /// <summary>皮肤贴图地址（http(s) / file / avares）。</summary>
    public string? Url { get; init; }

    public static SkinAvatarSource FromBytes(byte[] bytes) => new() { Bytes = bytes };

    public static SkinAvatarSource FromDataUrl(string dataUrl) => new() { DataUrl = dataUrl };

    public static SkinAvatarSource FromFile(string path) => new() { FilePath = path };

    public static SkinAvatarSource FromUrl(string url) => new() { Url = url };
}

/// <summary>
/// 皮肤头像控件：从一张 Minecraft 皮肤贴图里取出头部，<b>底层皮肤 + 外层（帽子）两层</b>叠在一起渲染。
///
/// 图集坐标（64×64 皮肤）：底层头部正面在 (8,8)-(16,16)，外层（帽子层）正面在 (40,8)-(48,16)，
/// 即外层在图集右侧 32..63 那一半；高分辨率皮肤按宽度等比换算坐标。
/// 外层贴图的透明像素由合成自动跳过，露出底层，不会把底层糊掉。
///
/// 渲染用 Nearest 插值（<see cref="BitmapInterpolationMode.None"/>），保持 Minecraft 的像素观感；
/// 没有皮肤 / 加载失败时退回首字母占位色块。
/// </summary>
public sealed class SkinAvatar : Control
{
    /// <summary>皮肤图集的标准宽度（64×64）。</summary>
    private const int SkinAtlasWidth = 64;

    /// <summary>底层头部正面的起点与边长。</summary>
    private const int HeadOriginX = 8;
    private const int HeadOriginY = 8;
    private const int HeadPixels = 8;

    /// <summary>外层（帽子层）正面的起点：图集右侧 32..63 那一半里的 x=40。</summary>
    private const int OuterHeadOriginX = 40;

    private const double DefaultSize = 32;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    /// <summary>皮肤来源；设置后控件自己取贴图、叠两层并渲染。</summary>
    public static readonly StyledProperty<SkinAvatarSource?> SourceProperty =
        AvaloniaProperty.Register<SkinAvatar, SkinAvatarSource?>(nameof(Source));

    /// <summary>已经合成好的头像（底层 + 外层）；没有原始贴图时直接画它。</summary>
    public static readonly StyledProperty<IImage?> HeadImageProperty =
        AvaloniaProperty.Register<SkinAvatar, IImage?>(nameof(HeadImage));

    /// <summary>没有皮肤时占位显示的首字母。</summary>
    public static readonly StyledProperty<string?> FallbackTextProperty =
        AvaloniaProperty.Register<SkinAvatar, string?>(nameof(FallbackText));

    /// <summary>头像边长（DIP）；控件始终按正方形绘制。</summary>
    public static readonly StyledProperty<double> AvatarSizeProperty =
        AvaloniaProperty.Register<SkinAvatar, double>(nameof(AvatarSize), DefaultSize);

    static SkinAvatar()
    {
        AffectsRender<SkinAvatar>(HeadImageProperty, FallbackTextProperty, AvatarSizeProperty);
        AffectsMeasure<SkinAvatar>(AvatarSizeProperty);
    }

    private Bitmap? _skin;
    private IImage? _baseLayer;
    private IImage? _outerLayer;
    private CancellationTokenSource? _loadCts;

    public SkinAvatar()
    {
        AttachedToVisualTree += OnAttached;
        DetachedFromVisualTree += OnDetached;
    }

    public SkinAvatarSource? Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public IImage? HeadImage
    {
        get => GetValue(HeadImageProperty);
        set => SetValue(HeadImageProperty, value);
    }

    public string? FallbackText
    {
        get => GetValue(FallbackTextProperty);
        set => SetValue(FallbackTextProperty, value);
    }

    public double AvatarSize
    {
        get => GetValue(AvatarSizeProperty);
        set => SetValue(AvatarSizeProperty, value);
    }

    /// <summary>直接喂一张皮肤贴图的字节（控件自己叠底层 + 外层）。</summary>
    public void SetSkinBytes(byte[]? bytes) =>
        Source = bytes is { Length: > 0 } ? SkinAvatarSource.FromBytes(bytes) : null;

    // ---------------- 生命周期 ----------------

    private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        ThemeManager.ThemeChanged -= OnThemeChanged;
        ThemeManager.ThemeChanged += OnThemeChanged;
        InvalidateVisual();
    }

    private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        ThemeManager.ThemeChanged -= OnThemeChanged;
        _loadCts?.Cancel();
    }

    /// <summary>主题换色后占位色块与首字母要跟着换。</summary>
    private void OnThemeChanged()
    {
        if (Dispatcher.UIThread.CheckAccess()) InvalidateVisual();
        else Dispatcher.UIThread.Post(InvalidateVisual);
    }

    // ---------------- 取贴图 ----------------

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == SourceProperty)
        {
            StartLoad(change.GetNewValue<SkinAvatarSource?>());
        }
        else if (change.Property == HeadImageProperty)
        {
            InvalidateVisual();
        }
    }

    /// <summary>换来源：先丢掉上一张贴图，再异步取新的；旧的加载任务会被取消。</summary>
    private void StartLoad(SkinAvatarSource? source)
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;

        ClearSkin();
        InvalidateVisual();

        if (source is not null) _ = LoadAsync(source);
    }

    private async Task LoadAsync(SkinAvatarSource source)
    {
        var cts = new CancellationTokenSource();
        _loadCts = cts;

        byte[]? bytes = null;
        try
        {
            bytes = await ResolveBytesAsync(source, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception)
        {
            // 贴图读不出来就保持首字母占位，不打扰页面。
            bytes = null;
        }

        // 期间又换过来源：这一份已经过时，直接丢掉。
        if (cts.IsCancellationRequested || !ReferenceEquals(_loadCts, cts)) return;

        if (bytes is { Length: > 0 }) ApplySkin(bytes);
        InvalidateVisual();
    }

    private static async Task<byte[]?> ResolveBytesAsync(
        SkinAvatarSource source, CancellationToken cancellationToken)
    {
        if (source.Bytes is { Length: > 0 } bytes) return bytes;
        if (source.DataUrl is { Length: > 0 } dataUrl) return DecodeDataUrl(dataUrl);
        if (source.FilePath is { Length: > 0 } path)
            return await File.ReadAllBytesAsync(path, cancellationToken);
        if (source.Url is { Length: > 0 } url) return await LoadUrlAsync(url, cancellationToken);

        return null;
    }

    private static byte[]? DecodeDataUrl(string dataUrl)
    {
        try
        {
            int comma = dataUrl.IndexOf(',');
            if (comma < 0 || comma + 1 >= dataUrl.Length) return null;

            return Convert.FromBase64String(dataUrl[(comma + 1)..]);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>远程贴图：avares 走内置资源，http(s) 走网络，其余按本机文件读。</summary>
    private static async Task<byte[]> LoadUrlAsync(string url, CancellationToken cancellationToken)
    {
        if (url.StartsWith("avares://", StringComparison.OrdinalIgnoreCase))
        {
            await using var stream = AssetLoader.Open(new Uri(url));
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, cancellationToken);

            return buffer.ToArray();
        }

        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return await Http.GetByteArrayAsync(url, cancellationToken);
        }

        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsFile)
        {
            return await File.ReadAllBytesAsync(uri.LocalPath, cancellationToken);
        }

        return await File.ReadAllBytesAsync(url, cancellationToken);
    }

    // ---------------- 拆层 ----------------

    /// <summary>把皮肤贴图拆成「底层头部」和「外层（帽子）头部」两片。</summary>
    private void ApplySkin(byte[] bytes)
    {
        Bitmap? bitmap = null;
        try
        {
            using var stream = new MemoryStream(bytes);
            bitmap = new Bitmap(stream);

            var size = bitmap.PixelSize;
            if (size.Width < 16 || size.Height < 16)
            {
                bitmap.Dispose();

                return;
            }

            // 高分辨率皮肤按宽度等比换算图集坐标。
            double scale = size.Width / (double)SkinAtlasWidth;
            int unit = (int)Math.Round(HeadPixels * scale);
            int originX = (int)Math.Round(HeadOriginX * scale);
            int originY = (int)Math.Round(HeadOriginY * scale);
            int outerX = (int)Math.Round(OuterHeadOriginX * scale);

            if (unit <= 0 || originX + unit > size.Width || originY + unit > size.Height)
            {
                bitmap.Dispose();

                return;
            }

            var baseLayer = new CroppedBitmap(bitmap, new PixelRect(originX, originY, unit, unit));

            // 外层（帽子层）在图集右侧；不够宽说明没有外层，只画底层。
            var outerLayer = outerX + unit <= size.Width
                ? new CroppedBitmap(bitmap, new PixelRect(outerX, originY, unit, unit))
                : null;

            _skin?.Dispose();
            _skin = bitmap;
            _baseLayer = baseLayer;
            _outerLayer = outerLayer;
        }
        catch (Exception)
        {
            bitmap?.Dispose();
        }
    }

    private void ClearSkin()
    {
        _skin?.Dispose();
        _skin = null;
        _baseLayer = null;
        _outerLayer = null;
    }

    // ---------------- 绘制 ----------------

    protected override Size MeasureOverride(Size availableSize)
    {
        double side = AvatarSize;
        if (side <= 0)
        {
            side = Math.Min(availableSize.Width, availableSize.Height);
            if (double.IsNaN(side) || double.IsInfinity(side)) side = DefaultSize;
        }

        return new Size(side, side);
    }

    public override void Render(DrawingContext context)
    {
        double side = Math.Min(Bounds.Width, Bounds.Height);
        if (side <= 0) return;

        var rect = new Rect((Bounds.Width - side) / 2, (Bounds.Height - side) / 2, side, side);
        // 头像取整圆角：形状令牌给的是胶囊值，按边长夹一下就是正圆。
        double radius = Math.Min(NekoShape.Full.TopLeft, side / 2);

        context.DrawRectangle(ThemeTokens.Brush("NekoAccentSoftBrush"), null, rect, radius, radius);

        var baseLayer = _baseLayer ?? HeadImage;
        if (baseLayer is not null)
        {
            using (context.PushGeometryClip(new RectangleGeometry(rect, radius, radius)))
            using (context.PushRenderOptions(new RenderOptions
                   {
                       BitmapInterpolationMode = BitmapInterpolationMode.None,
                   }))
            {
                context.DrawImage(baseLayer, rect);

                // 外层（帽子层）盖在底层上：透明像素自动跳过，露出底层的脸。
                if (_outerLayer is not null) context.DrawImage(_outerLayer, rect);
            }
        }
        else
        {
            DrawFallbackText(context, rect);
        }

        context.DrawRectangle(null, new Pen(ThemeTokens.Brush("NekoBorderBrush"), 1), rect, radius, radius);
    }

    /// <summary>没有皮肤时的占位：底色块上的首字母。</summary>
    private void DrawFallbackText(DrawingContext context, Rect rect)
    {
        var text = FallbackText;
        if (string.IsNullOrEmpty(text)) return;

        var formatted = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold),
            rect.Height * 0.42,
            ThemeTokens.Brush("NekoAccentBrush"));

        context.DrawText(formatted, new Point(
            rect.Center.X - formatted.Width / 2,
            rect.Center.Y - formatted.Height / 2));
    }
}
