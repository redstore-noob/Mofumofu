using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Reactive;
using Avalonia.VisualTree;
using NekoUI.Services;
using ThemeTokens = NekoUI.Services.NekoTokens;

namespace NekoUI.Controls;

public sealed class IconParkIcon : Control
{
    public static readonly StyledProperty<string?> KindProperty =
        AvaloniaProperty.Register<IconParkIcon, string?>(nameof(Kind));

    /// <summary>
    /// 显式图标颜色；未显式指定但位于按钮内时自动跟随按钮的 Foreground，
    /// 保证按钮里的图标和文字同色（尤其是强调色底 + 强调色字或多彩图标配色下不会隐形）。
    /// </summary>
    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        TemplatedControl.ForegroundProperty.AddOwner<IconParkIcon>();

    private static readonly Dictionary<Color, IBrush?[]> ForegroundBrushCache = new();
    private readonly List<IDisposable> _buttonForegroundSubscriptions = new();

    private static readonly Color[] Palette =
    [
        Color.Parse("#2F88FF"),
        Color.Parse("#3FC6C1"),
        Color.Parse("#8B7CF6"),
        Color.Parse("#F26D8C"),
        Color.Parse("#F2AE49"),
        Color.Parse("#4CC38A"),
        Color.Parse("#5A9CF8"),
        Color.Parse("#C084FC"),
    ];

    private static readonly Dictionary<string, IBrush?[]> ColorfulBrushes = new(StringComparer.Ordinal);
    private static readonly List<WeakReference<IconParkIcon>> LiveIcons = new();
    private static string _paletteMode = "colorful";
    private static string? _forcedPaletteMode;

    public IconParkIcon()
    {
        Width = 16;
        Height = 16;
    }

    /// <summary>
    /// 图标配色模式："theme"（跟随主题强调色）、"colorful"（多彩）或 "mono"（黑白）。
    /// </summary>
    public static string PaletteMode
    {
        get => _paletteMode;
        set
        {
            _paletteMode = NormalizeMode(value);
            NotifyPaletteChanged();
        }
    }

    /// <summary>
    /// 强制配色模式（null 表示跟随用户设置）。OreUI 界面风格把它设为 "mono"，让全部图标只显示黑白，
    /// 切回 NekoUI 时恢复用户自己选择的 colorful / theme / mono。
    /// </summary>
    public static string? ForcedPaletteMode
    {
        get => _forcedPaletteMode;
        set
        {
            string? normalized = value is null ? null : NormalizeMode(value);
            if (string.Equals(_forcedPaletteMode, normalized, StringComparison.Ordinal)) return;
            _forcedPaletteMode = normalized;
            NotifyPaletteChanged();
        }
    }

    private static string EffectivePaletteMode => _forcedPaletteMode ?? _paletteMode;

    /// <summary>当前实际生效的配色模式（含 OreUI 强制黑白覆盖），供设置页提示与测试读取。</summary>
    public static string ActivePaletteMode => EffectivePaletteMode;

    private static string NormalizeMode(string value) =>
        string.Equals(value, "colorful", StringComparison.OrdinalIgnoreCase)
            ? "colorful"
            : string.Equals(value, "mono", StringComparison.OrdinalIgnoreCase)
                ? "mono"
                : "theme";

    public string? Kind
    {
        get => GetValue(KindProperty);
        set => SetValue(KindProperty, value);
    }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    static IconParkIcon()
    {
        AffectsRender<IconParkIcon>(KindProperty, ForegroundProperty);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        lock (LiveIcons)
        {
            LiveIcons.Add(new WeakReference<IconParkIcon>(this));
        }

        foreach (Visual? ancestor in this.GetVisualAncestors())
        {
            if (ancestor is Button or ToggleButton)
            {
                _buttonForegroundSubscriptions.Add(ancestor.GetObservable(TemplatedControl.ForegroundProperty)
                    .Subscribe(new AnonymousObserver<IBrush?>(_ => InvalidateVisual())));
                _buttonForegroundSubscriptions.Add(ancestor.GetObservable(TemplatedControl.BackgroundProperty)
                    .Subscribe(new AnonymousObserver<IBrush?>(_ => InvalidateVisual())));
            }
            else if (ancestor is Border)
            {
                // 图标底托 / 卡片边框背景变化（悬停、切换深浅色）也会影响图标可读底色，需要同步重绘。
                _buttonForegroundSubscriptions.Add(ancestor.GetObservable(Border.BackgroundProperty)
                    .Subscribe(new AnonymousObserver<IBrush?>(_ => InvalidateVisual())));
            }
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        foreach (IDisposable subscription in _buttonForegroundSubscriptions) subscription.Dispose();
        _buttonForegroundSubscriptions.Clear();
        lock (LiveIcons)
        {
            LiveIcons.RemoveAll(reference => !reference.TryGetTarget(out var icon) || icon == this);
        }
    }

    public static void NotifyPaletteChanged()
    {
        lock (ColorfulBrushes)
        {
            ColorfulBrushes.Clear();
        }

        List<IconParkIcon> icons = [];
        lock (LiveIcons)
        {
            for (var i = LiveIcons.Count - 1; i >= 0; i--)
            {
                if (!LiveIcons[i].TryGetTarget(out var icon))
                {
                    LiveIcons.RemoveAt(i);
                    continue;
                }

                icons.Add(icon);
            }
        }

        foreach (var icon in icons)
        {
            icon.InvalidateVisual();
        }
    }

    public override void Render(DrawingContext context)
    {
        if (Kind is not { Length: > 0 } key) return;
        if (!IconParkGlyphs.ByKey.TryGetValue(key, out var shapes)) return;

        var size = Math.Min(Bounds.Width, Bounds.Height);
        if (size <= 0) return;

        var scale = size / 48.0;
        var offsetX = (Bounds.Width - size) / 2;
        var offsetY = (Bounds.Height - size) / 2;
        var brushes = BrushesFor(key);

        using (context.PushTransform(
                   Matrix.CreateScale(scale, scale) *
                   Matrix.CreateTranslation(offsetX / scale, offsetY / scale)))
        {
            foreach (var shape in shapes)
            {
                IBrush? fill = shape.FillPaint == IconParkPaint.None ? null : brushes[(int)shape.FillPaint];
                Pen? pen = shape.HasStroke && shape.StrokePaint != IconParkPaint.None
                    ? new Pen(brushes[(int)shape.StrokePaint], 4,
                        lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round)
                    : null;

                context.DrawGeometry(fill, pen, shape.Geometry);
            }
        }
    }

    private IBrush?[] BrushesFor(string key)
    {
        if (IsSet(ForegroundProperty) && Foreground is { } explicitForeground)
        {
            return ForegroundBrushes(explicitForeground);
        }

        if (TryGetEnclosingButtonForeground(out IBrush? buttonForeground) && IsInsideButton())
        {
            return ResolveReadableButtonIconBrushes(buttonForeground);
        }

        string mode = EffectivePaletteMode;
        if (string.Equals(mode, "mono", StringComparison.OrdinalIgnoreCase))
        {
            // 黑白：正文色（浅色主题下是黑，深色主题下是白）+ 弱化灰，随主题自动翻转
            var text = ThemeTokens.Brush("NekoTextBrush") as SolidColorBrush
                ?? new SolidColorBrush(Color.Parse("#E9EEF6"));
            var muted = ThemeTokens.Brush("NekoMutedBrush") as SolidColorBrush
                ?? new SolidColorBrush(Color.Parse("#93A0B4"));

            return
            [
                null,
                text,
                new SolidColorBrush(WithAlpha(text.Color, 0x33)),
                muted,
                new SolidColorBrush(WithAlpha(muted.Color, 0x22)),
            ];
        }

        if (!string.Equals(mode, "colorful", StringComparison.OrdinalIgnoreCase))
        {
            return
            [
                null,
                ThemeTokens.Brush("NekoAccentBrush"),
                ThemeTokens.Brush("NekoAccentSoftBrush"),
                ThemeTokens.Brush("NekoTextBrush"),
                ThemeTokens.Brush("NekoFieldSoftBrush"),
            ];
        }

        lock (ColorfulBrushes)
        {
            if (ColorfulBrushes.TryGetValue(key, out var cached)) return cached;
        }

        var hash = 17;
        foreach (var ch in key)
        {
            hash = unchecked(hash * 31 + ch);
        }

        var primary = Palette[Math.Abs(hash) % Palette.Length];
        var secondary = Palette[(Math.Abs(hash) + 3) % Palette.Length];

        var brushes = new IBrush?[]
        {
            null,
            new SolidColorBrush(primary),
            new SolidColorBrush(WithAlpha(primary, 0x40)),
            new SolidColorBrush(secondary),
            new SolidColorBrush(WithAlpha(secondary, 0x33)),
        };

        lock (ColorfulBrushes)
        {
            ColorfulBrushes[key] = brushes;
        }

        return brushes;
    }

    private bool IsInsideButton()
    {
        foreach (Visual? ancestor in this.GetVisualAncestors())
            if (ancestor is Button or ToggleButton) return true;
        return false;
    }

    private bool TryGetEnclosingButtonForeground(out IBrush? brush)
    {
        foreach (Visual? ancestor in this.GetVisualAncestors())
        {
            if (ancestor is Button button && button.Foreground is { } buttonBrush)
            {
                brush = buttonBrush;
                return true;
            }
            if (ancestor is ToggleButton toggle && toggle.Foreground is { } toggleBrush)
            {
                brush = toggleBrush;
                return true;
            }
        }
        brush = null;
        return false;
    }

    /// <summary>
    /// 按钮内默认图标颜色：以图标正下方「实际合成底色」（包含图标底托 Border 与按钮自身半透明底）为准。
    /// 1) 若按钮 Foreground 在该底色上对比度 ≥4.5，沿用按钮前景，保持图标与按钮文字同色；
    /// 2) 若按钮 Foreground 在该底色上看不清（如样式忘了覆盖默认白字前景、或图标另套了浅色底托），
    ///    浅色底取「底色加深」、深色底取「底色提亮」，直到与底色对比度 ≥5.2（保底 ≥4.5）。
    /// </summary>
    private IBrush?[] ResolveReadableButtonIconBrushes(IBrush? buttonForeground)
    {
        Color bg = ResolveEffectiveBackgroundColor();
        if (buttonForeground is ISolidColorBrush fgSolid)
        {
            Color fg = CompositeOver(fgSolid.Color, bg);
            if (ContrastRatio(fg, bg) >= 4.5)
            {
                return ForegroundBrushes(new SolidColorBrush(fg));
            }
        }

        bool lightBackground = RelativeLuminance(bg) >= 0.18;
        Color target = lightBackground ? Avalonia.Media.Colors.Black : Avalonia.Media.Colors.White;
        Color best = target;
        double bestRatio = -1;

        for (double t = 0.08; t <= 1.0001; t += 0.06)
        {
            Color candidate = BlendColors(bg, target, Math.Min(1.0, t));
            double ratio = ContrastRatio(candidate, bg);
            if (ratio > bestRatio)
            {
                bestRatio = ratio;
                best = candidate;
            }
            if (ratio >= 5.2) break;
        }

        return ForegroundBrushes(new SolidColorBrush(best));
    }

    private Color ResolveEffectiveBackgroundColor()
    {
        // 先取最外层不透明底兜底，再从外向内按 alpha 合成所有半透明背景层，得到图标正下方的真实像素颜色。
        var layers = new List<Color>();
        foreach (Visual? ancestor in this.GetVisualAncestors())
        {
            if (TryGetBackgroundSolidColor(ancestor, out Color layerColor)) layers.Add(layerColor);
        }

        bool darkTextTheme = ThemeTokens.Brush("NekoTextBrush") is ISolidColorBrush textBrush && RelativeLuminance(textBrush.Color) > 0.5;
        Color baseColor = ThemeTokens.Brush("NekoCardSolidBrush") is ISolidColorBrush cardBrush
            ? cardBrush.Color
            : (darkTextTheme ? Color.Parse("#1E1713") : Avalonia.Media.Colors.White);
        Color result = Color.FromArgb(255, baseColor.R, baseColor.G, baseColor.B);
        for (int i = layers.Count - 1; i >= 0; i--)
        {
            result = CompositeOver(layers[i], result);
        }
        return result;
    }

    private static bool TryGetBackgroundSolidColor(Visual visual, out Color color)
    {
        IBrush? brush = visual switch
        {
            Border border => border.Background,
            Button button => button.Background,
            Avalonia.Controls.Presenters.ContentPresenter presenter => presenter.Background,
            ContentControl contentControl => contentControl.Background,
            Panel panel => panel.Background,
            _ => null,
        };
        if (brush is ISolidColorBrush solid && solid.Color.A > 0)
        {
            color = solid.Color;
            return true;
        }
        color = default;
        return false;
    }

    private static Color CompositeOver(Color layer, Color under)
    {
        if (layer.A == 255) return Color.FromArgb(255, layer.R, layer.G, layer.B);
        double a = layer.A / 255.0;
        double inv = 1.0 - a;
        return Color.FromArgb(
            255,
            (byte)Math.Clamp(Math.Round(layer.R * a + under.R * inv), 0, 255),
            (byte)Math.Clamp(Math.Round(layer.G * a + under.G * inv), 0, 255),
            (byte)Math.Clamp(Math.Round(layer.B * a + under.B * inv), 0, 255));
    }

    private static Color BlendColors(Color a, Color b, double t) =>
        Color.FromArgb(
            255,
            (byte)Math.Clamp(Math.Round(a.R + (b.R - a.R) * t), 0, 255),
            (byte)Math.Clamp(Math.Round(a.G + (b.G - a.G) * t), 0, 255),
            (byte)Math.Clamp(Math.Round(a.B + (b.B - a.B) * t), 0, 255));

    private static double ContrastRatio(Color a, Color b)
    {
        double la = RelativeLuminance(a);
        double lb = RelativeLuminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static double RelativeLuminance(Color color)
    {
        static double Channel(byte value)
        {
            double v = value / 255.0;
            return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(color.R) + 0.7152 * Channel(color.G) + 0.0722 * Channel(color.B);
    }

    private static IBrush?[] ForegroundBrushes(IBrush foreground)
    {
        if (foreground is not SolidColorBrush solid)
        {
            return [null, foreground, foreground, foreground, foreground];
        }

        lock (ForegroundBrushCache)
        {
            if (ForegroundBrushCache.TryGetValue(solid.Color, out var cached)) return cached;
            if (ForegroundBrushCache.Count > 128) ForegroundBrushCache.Clear();

            IBrush main = new SolidColorBrush(solid.Color);
            var brushes = new IBrush?[]
            {
                null,
                main,
                new SolidColorBrush(WithAlpha(solid.Color, 0x24)),
                main,
                new SolidColorBrush(WithAlpha(solid.Color, 0x14)),
            };
            ForegroundBrushCache[solid.Color] = brushes;
            return brushes;
        }
    }

    private static Color WithAlpha(Color color, byte alpha) =>
        Color.FromArgb(alpha, color.R, color.G, color.B);
}
