using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using NekoUI.Internal;

namespace NekoUI.Assists;

/// <summary>
/// 阴影层级。全部是「无横向偏移 + 大模糊 + 低透明度」的垂直投影：
/// 层级靠模糊半径与垂直位移表达，不靠斜向偏移——斜向投影叠在胶囊 / 圆角上会像每项一圈脏边。
/// 分隔主要交给 1px 边框，阴影只负责把浮层从背景里托起来。
/// </summary>
public static class ShadowProvider
{
    /// <summary>阴影颜色。深色下要够浓才看得见，浅色下要够淡才不脏。</summary>
    public static Color NekoShadowColor { get; private set; } = Color.FromArgb(96, 0, 0, 0);

    private static readonly List<WeakReference<Border>> Tracked = new();

    /// <summary>按深 / 浅色换阴影浓度，并重刷所有已挂阴影的 Border。</summary>
    public static void ApplyTheme(bool light)
    {
        var color = light ? Color.FromArgb(40, 0, 0, 0) : Color.FromArgb(96, 0, 0, 0);
        if (color == NekoShadowColor) return;

        NekoShadowColor = color;
        Refresh();
    }

    /// <summary>
    /// 阴影颜色变化后重刷所有已挂阴影的 Border。BoxShadow 是值类型，不重刷就永远停在旧颜色上。
    /// </summary>
    public static void Refresh()
    {
        for (var i = Tracked.Count - 1; i >= 0; i--)
        {
            if (!Tracked[i].TryGetTarget(out var border))
            {
                Tracked.RemoveAt(i);
                continue;
            }

            border.BoxShadow = ShadowAssist.GetShadowDepth(border).ToBoxShadows(
                ShadowAssist.GetDarken(border) ? Avalonia.Media.Colors.Black : null);
        }
    }

    internal static void Track(Border border)
    {
        foreach (var reference in Tracked)
        {
            if (reference.TryGetTarget(out var existing) && ReferenceEquals(existing, border)) return;
        }

        Tracked.Add(new WeakReference<Border>(border));
    }

    public static BoxShadows ToBoxShadows(this ShadowDepth shadowDepth, Color? overrideColor = null)
    {
        var color = overrideColor ?? NekoShadowColor;
        return shadowDepth switch
        {
            ShadowDepth.Depth0 => new BoxShadows(new BoxShadow()),
            // 静置卡片：只有一圈贴地的环境遮蔽
            ShadowDepth.Depth1 => new BoxShadows(new BoxShadow { Blur = 3, OffsetY = 1, Color = color }),
            ShadowDepth.Depth2 => new BoxShadows(new BoxShadow { Blur = 8, OffsetY = 2, Color = color }),
            ShadowDepth.Depth3 => new BoxShadows(new BoxShadow { Blur = 16, OffsetY = 4, Color = color }),
            ShadowDepth.Depth4 => new BoxShadows(new BoxShadow { Blur = 32, OffsetY = 8, Color = color }),
            ShadowDepth.Depth5 => new BoxShadows(new BoxShadow { Blur = 48, OffsetY = 16, Color = color }),
            // CenterDepth：纯光晕，不带任何位移（选中态抬起用）
            ShadowDepth.CenterDepth1 => new BoxShadows(new BoxShadow { Blur = 3, Color = color }),
            ShadowDepth.CenterDepth2 => new BoxShadows(new BoxShadow { Blur = 8, Color = color }),
            ShadowDepth.CenterDepth3 => new BoxShadows(new BoxShadow { Blur = 16, Color = color }),
            ShadowDepth.CenterDepth4 => new BoxShadows(new BoxShadow { Blur = 32, Color = color }),
            ShadowDepth.CenterDepth5 => new BoxShadows(new BoxShadow { Blur = 48, Color = color }),
            _ => throw new ArgumentOutOfRangeException(nameof(shadowDepth))
        };
    }
}

public enum ShadowDepth
{
    Depth0,
    Depth1,
    Depth2,
    Depth3,
    Depth4,
    Depth5,
    CenterDepth1,
    CenterDepth2,
    CenterDepth3,
    CenterDepth4,
    CenterDepth5
}

public static class ShadowAssist
{
    public static readonly AvaloniaProperty<ShadowDepth> ShadowDepthProperty =
        AvaloniaProperty.RegisterAttached<AvaloniaObject, ShadowDepth>(
            "ShadowDepth", typeof(ShadowAssist));

    public static readonly AvaloniaProperty<bool> DarkenProperty =
        AvaloniaProperty.RegisterAttached<AvaloniaObject, bool>(
            "Darken", typeof(ShadowAssist));

    static ShadowAssist()
    {
        ShadowDepthProperty.Changed.Subscribe(ShadowDepthChangedCallback);
        DarkenProperty.Changed.Subscribe(DarkenPropertyChangedCallback);
    }

    public static void SetShadowDepth(AvaloniaObject element, ShadowDepth value)
        => element.SetValue(ShadowDepthProperty, value);

    public static ShadowDepth GetShadowDepth(AvaloniaObject element)
        => element.GetValue<ShadowDepth>(ShadowDepthProperty);

    public static void SetDarken(AvaloniaObject element, bool value)
        => element.SetValue(DarkenProperty, value);

    public static bool GetDarken(AvaloniaObject element)
        => element.GetValue<bool>(DarkenProperty);

    private static void ShadowDepthChangedCallback(AvaloniaPropertyChangedEventArgs args)
    {
        if (args.Sender is not Border border) return;

        ShadowProvider.Track(border);
        border.BoxShadow =
            (args.NewValue as ShadowDepth? ?? ShadowDepth.Depth0)
            .ToBoxShadows();
    }

    private static void DarkenPropertyChangedCallback(AvaloniaPropertyChangedEventArgs obj)
    {
        if (obj.Sender is not Border border)
            return;

        var targetBoxShadows = (bool?)obj.NewValue == true
            ? GetShadowDepth(border).ToBoxShadows(Avalonia.Media.Colors.Black)
            : GetShadowDepth(border).ToBoxShadows();

        border.SetValue(Border.BoxShadowProperty, targetBoxShadows);
    }
}
