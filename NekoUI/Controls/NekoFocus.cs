using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace NekoUI.Controls;

/// <summary>
/// 键盘焦点环。与 <see cref="NekoGlow"/> 刻意分开：辉光是装饰（宿主可在设置里整体关掉），
/// 焦点环是可达性反馈，永远开启——键盘导航到任何可交互控件都必须看得见落点。
/// 颜色取主题强调色 <c>NekoAccentBrush</c>，画刷被就地改色时自动跟随。
/// </summary>
public static class NekoFocus
{
    /// <summary>焦点环颜色取自这个主题资源键。</summary>
    public const string AccentBrushKey = "NekoAccentBrush";

    public const double DefaultRadius = 6;

    public const double DefaultOpacity = 0.9;

    private sealed class Entry
    {
        public Entry(Visual target) => Target = new WeakReference<Visual>(target);

        public WeakReference<Visual> Target { get; }

        /// <summary>当前挂在目标上的焦点环；只清自己挂的那个。</summary>
        public DropShadowEffect? Applied { get; set; }

        /// <summary>挂焦点环之前目标上的效果，失焦时原样还回去（不吞掉辉光等既有效果）。</summary>
        public IEffect? Previous { get; set; }

        public bool Captured { get; set; }
    }

    private static readonly List<Entry> Entries = new();
    private static SolidColorBrush? _watchedAccent;

    public static readonly AvaloniaProperty<bool> IsEnabledProperty =
        AvaloniaProperty.RegisterAttached<Visual, bool>("IsEnabled", typeof(NekoFocus));

    public static readonly AvaloniaProperty<double> RadiusProperty =
        AvaloniaProperty.RegisterAttached<Visual, double>("Radius", typeof(NekoFocus), DefaultRadius);

    static NekoFocus()
    {
        IsEnabledProperty.Changed.AddClassHandler<Visual, bool>((_, args) => OnIsEnabledChanged(args));
        RadiusProperty.Changed.AddClassHandler<Visual, double>((_, _) => Refresh());
    }

    public static void SetIsEnabled(Visual element, bool value) => element.SetValue(IsEnabledProperty, value);

    public static bool GetIsEnabled(Visual element) => element.GetValue<bool>(IsEnabledProperty);

    public static void SetRadius(Visual element, double value) => element.SetValue(RadiusProperty, value);

    public static double GetRadius(Visual element) => element.GetValue<double>(RadiusProperty);

    /// <summary>主题色变化后重刷所有已点亮的焦点环。</summary>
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
        if (visual.GetValue<bool>(IsEnabledProperty) is not true)
        {
            Clear(entry, visual);
            return;
        }

        if (!entry.Captured)
        {
            entry.Previous = visual.Effect;
            entry.Captured = true;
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
        if (ReferenceEquals(visual.Effect, entry.Applied)) visual.Effect = entry.Previous;
        entry.Applied = null;
        entry.Previous = null;
        entry.Captured = false;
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
    /// 主题切换是就地改画刷的 Color，不会触发资源变更事件；订阅这份画刷才能让焦点环跟着换色。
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
