using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace OreUI.Services;

/// <summary>
/// OreUI 形式的挂载点：把 Fluent 基础主题 + OreUI 的控件样式叠到应用样式表末尾，
/// 卸载时原样移除，让 Neko 形式可以直接回来。颜色令牌本身由 ThemeManager 统一写进共享键。
/// </summary>
public static class OreTheme
{
    private static readonly Dictionary<string, object> AppResourceOverrides = new(StringComparer.Ordinal)
    {
        ["ControlCornerRadius"] = new CornerRadius(0),
        ["OverlayCornerRadius"] = new CornerRadius(0),
        ["ContentDialogCornerRadius"] = new CornerRadius(0),
        ["ControlContentThemeFontSize"] = 14d,
        ["SolidBackgroundFillColorBaseBrush"] = Brush("#242425"),
        ["SolidBackgroundFillColorSecondaryBrush"] = Brush("#313233"),
        ["SolidBackgroundFillColorTertiaryBrush"] = Brush("#1E1E1F"),
        ["SolidBackgroundFillColorQuarternaryBrush"] = Brush("#48494A"),
        ["ControlFillColorDefaultBrush"] = Brush("#48494A"),
        ["ControlFillColorSecondaryBrush"] = Brush("#393A3B"),
        ["ControlFillColorTertiaryBrush"] = Brush("#313233"),
        ["ControlFillColorDisabledBrush"] = Brush("#2A2B2C"),
        ["ControlStrokeColorDefaultBrush"] = Brush("#1E1E1F"),
        ["ControlStrokeColorSecondaryBrush"] = Brush("#141415"),
        ["TextFillColorPrimaryBrush"] = Brush("#F4F6F9"),
        ["TextFillColorSecondaryBrush"] = Brush("#D0D1D4"),
        ["TextFillColorTertiaryBrush"] = Brush("#B1B2B5"),
        ["TextFillColorDisabledBrush"] = Brush("#8C8D90"),
        ["DividerStrokeColorDefaultBrush"] = Brush("#48494A"),
        ["SystemControlBackgroundAltHighBrush"] = Brush("#242425"),
        ["SystemControlBackgroundChromeMediumLowBrush"] = Brush("#242425"),
        ["SystemControlForegroundBaseHighBrush"] = Brush("#F4F6F9"),
        ["SystemControlForegroundBaseMediumBrush"] = Brush("#D0D1D4"),
        ["SystemControlBackgroundBaseLowBrush"] = Brush("#2A2B2C"),
    };

    private static readonly Dictionary<string, object?> PreviousAppResources = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, object?> PreviousOreResources = new(StringComparer.Ordinal);
    private static Styles? _fluent;
    private static StyleInclude? _overlay;

    public static bool IsAttached => _overlay is not null;

    public static void Attach(Application app)
    {
        if (_overlay is not null) return;

        var fluent = new FluentTheme();
        app.Styles.Add(fluent);

        var overlay = new StyleInclude(new Uri("avares://OreUI/"))
        {
            Source = new Uri("avares://OreUI/Themes/OreTheme.axaml"),
        };
        app.Styles.Add(overlay);

        foreach (var (key, value) in AppResourceOverrides)
        {
            PreviousAppResources[key] = app.Resources.TryGetResource(key, null, out var previous) ? previous : null;
            app.Resources[key] = value;
        }

        foreach (var (key, stops) in OrePalette.OreTokens)
        {
            PreviousOreResources[key] = app.Resources.TryGetResource(key, null, out var previous) ? previous : null;
            app.Resources[key] = new SolidColorBrush(Color.Parse(stops[0]));
        }

        _fluent = fluent;
        _overlay = overlay;
    }

    public static void Detach(Application app)
    {
        if (_overlay is null) return;

        app.Styles.Remove(_overlay);
        if (_fluent is not null) app.Styles.Remove(_fluent);
        _overlay = null;
        _fluent = null;

        foreach (var (key, previous) in PreviousOreResources)
        {
            if (previous is null) app.Resources.Remove(key);
            else app.Resources[key] = previous;
        }
        PreviousOreResources.Clear();

        foreach (var (key, previous) in PreviousAppResources)
        {
            if (previous is null) app.Resources.Remove(key);
            else app.Resources[key] = previous;
        }
        PreviousAppResources.Clear();
    }

    private static SolidColorBrush Brush(string hex) => new(Color.Parse(hex));
}
