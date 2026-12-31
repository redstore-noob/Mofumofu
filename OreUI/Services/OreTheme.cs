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

    private static FluentTheme? _cachedFluent;
    private static StyleInclude? _cachedOverlay;
    private static Styles? _fluent;
    private static StyleInclude? _overlay;
    private static bool? _variantLight;

    // 覆盖令牌统一放进一个独立 ResourceDictionary，整体挂进 app.Resources.MergedDictionaries。
    // 先在未挂载状态下填好字典再一次性 Add，整次挂载只产生 1 次 ResourcesChanged 通知（摘除同理），
    // 替代原先逐个写 app.Resources[key] 触发上百次全窗口 NotifyChildResourcesChanged 递归扫描。
    private static ResourceDictionary? _overrideResources;
    private static readonly Dictionary<string, KeyValuePair<bool, object?>> LocalKeyBackups = new(StringComparer.Ordinal);

    public static bool IsAttached => _overlay is not null;

    /// <summary>当前挂载的明暗变体（未挂载时为 null）。</summary>
    public static bool? VariantLight => _variantLight;

    public static void Attach(Application app, bool light = false)
    {
        if (_overlay is null)
        {
            // 复用主题实例，避免每次 Neko/Ore 切换都重新解析整张 FluentTheme / OreTheme XAML。
            var fluent = _cachedFluent ??= new FluentTheme();
            if (!app.Styles.Contains(fluent)) app.Styles.Add(fluent);

            var overlay = _cachedOverlay ??= new StyleInclude(new Uri("avares://OreUI/"))
            {
                Source = new Uri("avares://OreUI/Themes/OreTheme.axaml"),
            };
            if (!app.Styles.Contains(overlay)) app.Styles.Add(overlay);

            _fluent = fluent;
            _overlay = overlay;
        }

        ApplyResources(app, light);
        _variantLight = light;
    }

    private static void ApplyResources(Application app, bool light)
    {
        bool attached = _overrideResources is not null &&
                        app.Resources.MergedDictionaries.Contains(_overrideResources);
        var map = attached ? _overrideResources! : new ResourceDictionary();

        foreach (var (key, value) in AppResourceOverridesByVariant[light])
        {
            ApplyOverrideToken(app, map, attached, key, Materialize(value));
        }

        foreach (var (key, stops) in OrePalette.OreTokensFor(light))
        {
            ApplyOverrideToken(app, map, attached, key, new SolidColorBrush(Color.Parse(stops[0])));
        }

        if (!attached)
        {
            // 一次整体挂入：只触发一次 ResourcesChanged；Application.TryGetResource 先查 Resources
            // 再查 Styles，因此与直接写 app.Resources[key] 对 Styles 令牌的覆盖优先级一致。
            app.Resources.MergedDictionaries.Add(map);
            _overrideResources = map;
        }
    }

    private static void ApplyOverrideToken(Application app, ResourceDictionary map, bool alreadyAttached, string key, object value)
    {
        // 极少数情况下 app.Resources 本地已有同名键（本地键优先于 MergedDictionaries）：
        // 必须直接写本地键才能覆盖，备份原值供 Detach 精确恢复。
        if (LocalKeyBackups.ContainsKey(key))
        {
            AssignOrUpdate(app.Resources, key, value);
            return;
        }

        if (app.Resources.ContainsKey(key))
        {
            LocalKeyBackups[key] = new KeyValuePair<bool, object?>(true, app.Resources[key]);
            app.Resources[key] = value;
            return;
        }

        if (alreadyAttached) AssignOrUpdate(map, key, value);
        else map[key] = value; // 离屏字典尚未挂载，写入不会触发任何通知
    }

    /// <summary>
    /// 同一个资源键优先沿用已有画刷实例并原地改色：代码搭出来的控件可能在创建时取过该画刷引用，
    /// 只换新实例会让它们在深 / 浅色切换后停在旧颜色上；原地改色也不会触发 ResourcesChanged 全树扫描。
    /// </summary>
    private static void AssignOrUpdate(IResourceDictionary resources, string key, object value)
    {
        bool found = resources.TryGetValue(key, out object? localExisting);
        if (!found)
        {
            found = resources.TryGetResource(key, null, out localExisting);
        }

        if (value is SolidColorBrush incoming && found && localExisting is SolidColorBrush brush)
        {
            if (brush.Color != incoming.Color) brush.Color = incoming.Color;
            return;
        }

        // 浅/深切换时形状令牌与部分常量完全相同（都是 0 / 同一字号），值没变就别再写一遍资源、
        // 触发 DynamicResource 重新求值。
        if (found && Equals(localExisting, value)) return;
        resources[key] = value;
    }

    public static void Detach(Application app)
    {
        if (_overlay is null) return;

        if (_overrideResources is not null)
        {
            if (app.Resources.MergedDictionaries.Contains(_overrideResources))
            {
                // 一次性整体移除全部覆盖令牌：只产生一次 ResourcesChanged。
                app.Resources.MergedDictionaries.Remove(_overrideResources);
            }

            _overrideResources = null;
        }

        foreach (var (key, hadLocal) in LocalKeyBackups)
        {
            if (!hadLocal.Key) continue;
            AssignOrUpdate(app.Resources, key, hadLocal.Value);
        }
        LocalKeyBackups.Clear();

        if (app.Styles.Contains(_overlay)) app.Styles.Remove(_overlay);
        if (_fluent is not null && app.Styles.Contains(_fluent)) app.Styles.Remove(_fluent);
        _overlay = null;
        _fluent = null;
        _variantLight = null;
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
