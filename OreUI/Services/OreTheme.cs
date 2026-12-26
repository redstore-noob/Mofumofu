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
/// 支持深色 / 浅色两套资源覆盖：切换明暗时原地改写资源，不重复挂样式。
/// </summary>
public static class OreTheme
{
    private static readonly string[] ShapeTokenKeys =
    [
        "ShapeCornerExtraSmall", "ShapeCornerSmall", "ShapeCornerMedium", "ShapeCornerLarge",
        "ShapeCornerExtraLarge", "ShapeCornerFull", "ShapeButton", "ShapeIconButton", "ShapeCard",
        "ShapePanel", "ShapeDialog", "ShapeMenu", "ShapeMenuPanel", "ShapeMenuItem", "ShapeTextField",
        "ShapeChip", "ShapeBadge", "ShapeIconContainer", "ShapeThumbnail", "ShapeFab", "ShapeListItem",
        "ShapeTab", "ShapeTabList", "ShapeTabTrigger", "ShapeSwitch", "ShapeProgress", "ShapeSlider", "ShapeTooltip", "ShapeSnackbar",
        "ShapeScrollbar", "ShapeIndicator", "ShapeTopSmall", "ShapeBottomSmall", "ShapeBottomRightSmall",
        "ShapeTopMedium", "ShapeBottomMedium", "ShapeLeftMedium",
    ];

    /// <summary>
    /// 静态缓存只保存纯数据，画刷等 AvaloniaObject 必须等真正挂载时在 UI 线程创建：
    /// AvaloniaObject 构造时会绑定 <c>Dispatcher.CurrentDispatcher</c>，静态字段里建画刷会把归属线程钉死在首次访问的线程。
    /// </summary>
    private readonly record struct BrushSpec(string Hex);

    private static readonly Dictionary<bool, Dictionary<string, object>> AppResourceOverridesByVariant = new()
    {
        [false] = BuildAppResourceOverrides(light: false),
        [true] = BuildAppResourceOverrides(light: true),
    };

    private static Dictionary<string, object> BuildAppResourceOverrides(bool light)
    {
        var map = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["ControlCornerRadius"] = new CornerRadius(0),
            ["OverlayCornerRadius"] = new CornerRadius(0),
            ["ContentDialogCornerRadius"] = new CornerRadius(0),
            ["ControlContentThemeFontSize"] = 14d,
            ["SolidBackgroundFillColorBaseBrush"] = new BrushSpec(light ? "#F4F6F9" : "#242425"),
            ["SolidBackgroundFillColorSecondaryBrush"] = new BrushSpec(light ? "#E7E9EC" : "#313233"),
            ["SolidBackgroundFillColorTertiaryBrush"] = new BrushSpec(light ? "#FFFFFF" : "#1E1E1F"),
            ["SolidBackgroundFillColorQuarternaryBrush"] = new BrushSpec(light ? "#D0D1D4" : "#48494A"),
            ["ControlFillColorDefaultBrush"] = new BrushSpec(light ? "#D0D1D5" : "#48494A"),
            ["ControlFillColorSecondaryBrush"] = new BrushSpec(light ? "#E7E9EC" : "#393A3B"),
            ["ControlFillColorTertiaryBrush"] = new BrushSpec(light ? "#F4F6F9" : "#313233"),
            ["ControlFillColorDisabledBrush"] = new BrushSpec(light ? "#E7E9EC" : "#2A2B2C"),
            ["ControlStrokeColorDefaultBrush"] = new BrushSpec(light ? "#59595B" : "#1E1E1F"),
            ["ControlStrokeColorSecondaryBrush"] = new BrushSpec(light ? "#8C8D90" : "#141415"),
            ["TextFillColorPrimaryBrush"] = new BrushSpec(light ? "#1E1E1F" : "#F4F6F9"),
            ["TextFillColorSecondaryBrush"] = new BrushSpec(light ? "#48494A" : "#D0D1D4"),
            ["TextFillColorTertiaryBrush"] = new BrushSpec(light ? "#58585A" : "#B1B2B5"),
            ["TextFillColorDisabledBrush"] = new BrushSpec("#8C8D90"),
            ["DividerStrokeColorDefaultBrush"] = new BrushSpec(light ? "#B1B2B5" : "#48494A"),
            ["SystemControlBackgroundAltHighBrush"] = new BrushSpec(light ? "#FFFFFF" : "#242425"),
            ["SystemControlBackgroundChromeMediumLowBrush"] = new BrushSpec(light ? "#F4F6F9" : "#242425"),
            ["SystemControlForegroundBaseHighBrush"] = new BrushSpec(light ? "#1E1E1F" : "#F4F6F9"),
            ["SystemControlForegroundBaseMediumBrush"] = new BrushSpec(light ? "#48494A" : "#D0D1D4"),
            ["SystemControlBackgroundBaseLowBrush"] = new BrushSpec(light ? "#E7E9EC" : "#2A2B2C"),
        };

        // NekoUI 的共享形状令牌（SharedResources.axaml）；OreUI 一律直角。
        foreach (var key in ShapeTokenKeys) map[key] = new CornerRadius(0);
        return map;
    }

    private static object Materialize(object value) =>
        value is BrushSpec spec ? new SolidColorBrush(Color.Parse(spec.Hex)) : value;

    private static readonly Dictionary<string, object?> PreviousAppResources = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, object?> PreviousOreResources = new(StringComparer.Ordinal);
    private static Styles? _fluent;
    private static StyleInclude? _overlay;
    private static bool? _variantLight;

    public static bool IsAttached => _overlay is not null;

    /// <summary>当前挂载的明暗变体（未挂载时为 null）。</summary>
    public static bool? VariantLight => _variantLight;

    public static void Attach(Application app, bool light = false)
    {
        if (_overlay is null)
        {
            var fluent = new FluentTheme();
            app.Styles.Add(fluent);

            var overlay = new StyleInclude(new Uri("avares://OreUI/"))
            {
                Source = new Uri("avares://OreUI/Themes/OreTheme.axaml"),
            };
            app.Styles.Add(overlay);

            foreach (var key in AppResourceOverridesByVariant[false].Keys)
            {
                if (!PreviousAppResources.ContainsKey(key))
                {
                    PreviousAppResources[key] = app.Resources.TryGetResource(key, null, out var previous)
                        ? previous
                        : null;
                }
            }

            foreach (var key in OrePalette.OreTokensFor(false).Keys)
            {
                if (!PreviousOreResources.ContainsKey(key))
                {
                    PreviousOreResources[key] = app.Resources.TryGetResource(key, null, out var previous)
                        ? previous
                        : null;
                }
            }

            _fluent = fluent;
            _overlay = overlay;
        }

        ApplyResources(app, light);
        _variantLight = light;
    }

    private static void ApplyResources(Application app, bool light)
    {
        foreach (var (key, value) in AppResourceOverridesByVariant[light])
        {
            AssignOrUpdate(app.Resources, key, Materialize(value));
        }

        foreach (var (key, stops) in OrePalette.OreTokensFor(light))
        {
            AssignOrUpdate(app.Resources, key, new SolidColorBrush(Color.Parse(stops[0])));
        }
    }

    /// <summary>
    /// 同一个资源键优先沿用已有画刷实例并原地改色：代码搭出来的控件可能在创建时取过该画刷引用，
    /// 只换新实例会让它们在深 / 浅色切换后停在旧颜色上。
    /// </summary>
    private static void AssignOrUpdate(IResourceDictionary resources, string key, object value)
    {
        bool found = resources.TryGetResource(key, null, out object? existing);
        if (value is SolidColorBrush incoming && found && existing is SolidColorBrush brush)
        {
            if (brush.Color != incoming.Color) brush.Color = incoming.Color;
            return;
        }

        // 浅/深切换时形状令牌与部分常量完全相同（都是 0 / 同一字号），值没变就别再写一遍资源、
        // 触发 DynamicResource 重新求值。
        if (found && Equals(existing, value)) return;
        resources[key] = value;
    }

    public static void Detach(Application app)
    {
        if (_overlay is null) return;

        app.Styles.Remove(_overlay);
        if (_fluent is not null) app.Styles.Remove(_fluent);
        _overlay = null;
        _fluent = null;
        _variantLight = null;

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

    /// <summary>
    /// 构建一份独立的 OreUI 资源覆盖（全新画刷实例，供窗口级样式隔离使用）。
    /// 不复用应用级静态画刷，避免切换深浅色时把局部窗口的配色一起改掉。
    /// </summary>
    public static Dictionary<string, object> CreateScopeResources(bool light)
    {
        var map = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var (key, value) in AppResourceOverridesByVariant[light])
        {
            map[key] = Materialize(value);
        }
        foreach (var (key, stops) in OrePalette.OreTokensFor(light))
        {
            map[key] = new SolidColorBrush(Color.Parse(stops[0]));
        }

        return map;
    }
}
