using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace NekoUI.Controls;

/// <summary>
/// 全局辉光效果。宿主（启动器设置）写 <see cref="Enabled"/>，NekoUI 控件主题在状态样式里用
/// <c>neko:NekoGlow.IsEnabled</c> 点亮某个模板部件；颜色取主题强调色 <c>NekoAccentBrush</c>，
/// 强调色画刷被就地改色时自动跟着刷新。
/// </summary>
public static class NekoGlow
{
    /// <summary>辉光颜色取自这个主题资源键。</summary>
    public const string AccentBrushKey = "NekoAccentBrush";

    public const double DefaultRadius = 16;

    public const double DefaultOpacity = 0.6;

    private sealed class Entry
    {
        public Entry(Visual target) => Target = new WeakReference<Visual>(target);

        public WeakReference<Visual> Target { get; }

        /// <summary>当前挂在目标上的辉光效果；只清自己挂的那个，不动控件原本的 Effect。</summary>
        public DropShadowEffect? Applied { get; set; }
    }

    private static readonly List<Entry> Entries = new();
    private static SolidColorBrush? _watchedAccent;

    /// <summary>全局开关。关闭后所有已点亮的部件都不再挂辉光。</summary>
    public static bool Enabled { get; private set; } = true;

    public static readonly AvaloniaProperty<bool> IsEnabledProperty =
        AvaloniaProperty.RegisterAttached<Visual, bool>("IsEnabled", typeof(NekoGlow));

    public static readonly AvaloniaProperty<double> RadiusProperty =
        AvaloniaProperty.RegisterAttached<Visual, double>("Radius", typeof(NekoGlow), DefaultRadius);

    static NekoGlow()
    {
        IsEnabledProperty.Changed.AddClassHandler<Visual, bool>((_, args) => OnIsEnabledChanged(args));
        RadiusProperty.Changed.AddClassHandler<Visual, double>((_, _) => Refresh());
    }

    public static void SetIsEnabled(Visual element, bool value) => element.SetValue(IsEnabledProperty, value);

    public static bool GetIsEnabled(Visual element) => element.GetValue<bool>(IsEnabledProperty);

    public static void SetRadius(Visual element, double value) => element.SetValue(RadiusProperty, value);

    public static double GetRadius(Visual element) => element.GetValue<double>(RadiusProperty);

    public static void SetEnabled(bool enabled)
    {
        if (Enabled == enabled) return;

        Enabled = enabled;
        Refresh();
    }

    /// <summary>按当前全局开关与主题色重刷所有已点亮的部件。</summary>
    public static void Refresh()
    {
        for (var i = Entries.Count - 1; i >= 0; i--)
        {
            var entry = Entries[i];
            if (!entry.Target.TryGetTarget(out var visual))
            {
                Entries.RemoveAt(i);
                continue;
            }

            Apply(entry, visual);
        }
    }

    private static void OnIsEnabledChanged(AvaloniaPropertyChangedEventArgs args)
    {
        if (args.Sender is not Visual visual) return;

        var entry = Find(visual);
        if (args.NewValue is not true)
        {
            if (entry is null) return;

            Clear(entry, visual);
            Entries.Remove(entry);
            return;
        }

        entry ??= Register(visual);
        Apply(entry, visual);
    }

    private static Entry? Find(Visual visual)
    {
        foreach (var entry in Entries)
        {
            if (entry.Target.TryGetTarget(out var target) && ReferenceEquals(target, visual)) return entry;
        }

        return null;
    }

    private static Entry Register(Visual visual)
    {
        var entry = new Entry(visual);
        Entries.Add(entry);
        return entry;
    }

    private static void Apply(Entry entry, Visual visual)
    {
        if (!Enabled || visual.GetValue<bool>(IsEnabledProperty) is not true)
        {
            Clear(entry, visual);
            return;
        }

        var effect = new DropShadowEffect
        {
            Color = AccentColor(),
            BlurRadius = Math.Max(0, visual.GetValue<double>(RadiusProperty)),
            OffsetX = 0,
            OffsetY = 0,
            Opacity = DefaultOpacity,
        };

        entry.Applied = effect;
        visual.Effect = effect;
    }

    private static void Clear(Entry entry, Visual visual)
    {
        if (ReferenceEquals(visual.Effect, entry.Applied)) visual.Effect = null;
        entry.Applied = null;
    }

    private static Color AccentColor()
    {
        if (Application.Current?.TryFindResource(AccentBrushKey, out var value) == true &&
            value is SolidColorBrush brush)
        {
            Watch(brush);
            return brush.Color;
        }

        return Avalonia.Media.Colors.Transparent;
    }

    /// <summary>
    /// 主题切换是就地改画刷的 Color，不会触发资源变更事件；订阅这份画刷才能让辉光跟着换色。
    /// </summary>
    private static void Watch(SolidColorBrush brush)
    {
        if (ReferenceEquals(brush, _watchedAccent)) return;

        if (_watchedAccent is not null) _watchedAccent.PropertyChanged -= OnAccentBrushChanged;
        _watchedAccent = brush;
        brush.PropertyChanged += OnAccentBrushChanged;
    }

    private static void OnAccentBrushChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == SolidColorBrush.ColorProperty) Refresh();
    }
}
