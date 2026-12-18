using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;
using NekoUI.Services;
using ThemeTokens = NekoUI.Services.NekoTokens;

namespace NekoUI.Controls;

public sealed class IconParkIcon : Control
{
    public static readonly StyledProperty<string?> KindProperty =
        AvaloniaProperty.Register<IconParkIcon, string?>(nameof(Kind));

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

    static IconParkIcon()
    {
        AffectsRender<IconParkIcon>(KindProperty);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        lock (LiveIcons)
        {
            LiveIcons.Add(new WeakReference<IconParkIcon>(this));
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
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

    private static IBrush?[] BrushesFor(string key)
    {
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

    private static Color WithAlpha(Color color, byte alpha) =>
        Color.FromArgb(alpha, color.R, color.G, color.B);
}
