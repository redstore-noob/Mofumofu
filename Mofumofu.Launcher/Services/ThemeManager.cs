using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Interactivity;
using NekoUI.Assists;
using NekoUI.Controls;
using NekoUI.Services;
using OreUI.Services;

namespace Mofumofu.Launcher.Services;

/// <summary>
/// 主题编排：决定深 / 浅色与强调色，把 <see cref="ThemePalette"/> 算出来的令牌写进资源，
/// 并把强调色同步给主题自带控件。颜色取值全部在 ThemePalette / ThemeAccents 里。
/// </summary>
public static class ThemeManager
{
    public static event Action? ThemeChanged;

    /// <summary>面板底色画刷（毛玻璃与纯色共用同一套键），面板不透明度作用于这些画刷的 alpha。</summary>
    private static readonly string[] PanelOpacityBrushKeys =
        ["NekoCardBrush", "NekoCardSolidBrush", "NekoCardSoftBrush"];

    /// <summary>本次主题应用时各画刷的基础颜色（未乘面板不透明度），用于重算 alpha 时避免叠加。</summary>
    private static readonly Dictionary<string, Color> BaseBrushColors = new();

    /// <summary>OreUI 界面风格下挂到 Application.Styles 末尾的启动器侧覆盖（窗口外壳 + Neko 自定义控件换皮）；NekoUI 下为 null。</summary>
    private static StyleInclude? _oreWindowChrome;
    private static StyleInclude? _oreCustomControls;

    /// <summary>上一次应用时的界面风格：风格切换要强制已有控件重新解析隐式 ControlTheme。</summary>
    private static bool? _appliedOreUiStyle;

    /// <summary>
    /// 已经打开过的窗口（弱引用）：不依赖启动器的桌面生命周期也能枚举（测试用的无头应用没有 ApplicationLifetime），
    /// 通过 Window 的全局类处理器在 WindowOpened / WindowClosed 时维护。
    /// </summary>
    private static readonly List<WeakReference<Window>> TrackedWindows = [];
    private static bool _windowTrackingHooked;

    public static bool IsLight { get; private set; }

    /// <summary>当前是否使用 OreUI 界面风格（OreUI 使用官方配色，不受自定义强调色影响，但跟随深/浅色设置）。</summary>
    public static bool IsOreUI => string.Equals(LocalSettings.Current.UiStyle, "oreui", StringComparison.OrdinalIgnoreCase);

    public static string CurrentTheme { get; private set; } = "dark";

    public static string CurrentAccent { get; private set; } = ThemeAccents.FallbackKey;

    /// <summary>每次应用主题自增；缓存的页面重新挂到可视树时据此判断要不要补刷颜色。</summary>
    public static int Version { get; private set; }

    /// <summary>
    /// 可选强调色（供设置页 / 向导画色块、插件读取）。
    /// 色值随当前深 / 浅色取对应的一套：深色用浅调、浅色用深调，
    /// 这样色块里看到的就是真正会被应用的颜色。
    /// </summary>
    public static IReadOnlyList<(string Key, string Name, string Hex)> AccentOptions =>
        ThemeAccents.Presets.Select(preset => (preset.Key, preset.Name, preset.PrimaryFor(IsLight))).ToList();

    public static void Apply(string theme) => Apply(theme, null);

    /// <param name="notify">
    /// 为 false 时只刷新画刷与资源，不触发 ThemeChanged。
    /// 取色器拖动时高频调用，不能让各页面每次都重建（例如开始菜单）。
    /// </param>
    public static void Apply(string theme, string? accentKey, bool notify = true)
    {
        CurrentTheme = theme;
        bool oreUI = IsOreUI;
        bool isLight = ResolveIsLight(theme);

        if (Application.Current is { } app)
        {
            if (oreUI)
            {
                app.RequestedThemeVariant = isLight ? ThemeVariant.Light : ThemeVariant.Dark;
                OreTheme.Attach(app, isLight);
                SetOreLauncherOverrides(app, true);
            }
            else
            {
                SetOreLauncherOverrides(app, false);
                OreTheme.Detach(app);
                app.RequestedThemeVariant = theme switch
                {
                    "light" => ThemeVariant.Light,
                    "system" => ThemeVariant.Default,
                    _ => ThemeVariant.Dark,
                };
            }
        }

        IsLight = isLight;
        ShadowProvider.ApplyTheme(IsLight);

        string key = NormalizeAccentKey(accentKey);
        CurrentAccent = key;

        if (oreUI)
        {
            OreAccent oreAccent = OrePalette.AccentFor(isLight);
            ApplyFluentAccent(new AccentColors(oreAccent.Primary, oreAccent.Hover, oreAccent.Pressed));
            ApplyPalette(OrePalette.TokensFor(isLight));
        }
        else
        {
            ThemePalette palette = ThemePalette.Build(IsLight, ThemeAccents.Resolve(key, IsLight));
            ApplyFluentAccent(palette.Accent);
            ApplyPalette(palette.Tokens);
        }

        // OreUI 图标统一压成黑白（随深浅翻转），切回 Neko 恢复用户选择的多彩/主题/黑白。
        // ForcedPaletteMode 变化时 setter 自己会通知；只有强制模式没变（仅深浅翻转）才需要补一次通知。
        string? forcedPalette = oreUI ? "mono" : null;
        bool forcedChanged = !string.Equals(IconParkIcon.ForcedPaletteMode, forcedPalette, StringComparison.Ordinal);
        IconParkIcon.ForcedPaletteMode = forcedPalette;
        if (!forcedChanged) IconParkIcon.NotifyPaletteChanged();

        EnsureWindowTracking();
        bool styleChanged = _appliedOreUiStyle != oreUI;
        _appliedOreUiStyle = oreUI;
        if (styleChanged) RefreshImplicitControlThemes();

        Version++;
        if (notify) ThemeChanged?.Invoke();
    }

    private static void EnsureWindowTracking()
    {
        if (_windowTrackingHooked) return;
        _windowTrackingHooked = true;

        try
        {
            Window.WindowOpenedEvent.AddClassHandler<Window>(
                (Window window, RoutedEventArgs _) => TrackWindow(window),
                RoutingStrategies.Direct | RoutingStrategies.Bubble);
            Window.WindowClosedEvent.AddClassHandler<Window>(
                (Window window, RoutedEventArgs _) => UntrackWindow(window),
                RoutingStrategies.Direct | RoutingStrategies.Bubble);
        }
        catch
        {
            // 注册失败只影响「已打开控件的即时换皮」，页面重建仍能兜底。
        }
    }

    private static void TrackWindow(Window window)
    {
        for (int i = TrackedWindows.Count - 1; i >= 0; i--)
        {
            if (!TrackedWindows[i].TryGetTarget(out Window? known))
            {
                TrackedWindows.RemoveAt(i);
                continue;
            }

            if (ReferenceEquals(known, window)) return;
        }

        TrackedWindows.Add(new WeakReference<Window>(window));
    }

    private static void UntrackWindow(Window window)
    {
        for (int i = TrackedWindows.Count - 1; i >= 0; i--)
        {
            if (!TrackedWindows[i].TryGetTarget(out Window? known) || ReferenceEquals(known, window))
            {
                TrackedWindows.RemoveAt(i);
            }
        }
    }

    /// <summary>把当前所有窗口里的控件重新求值一次隐式主题，让界面风格热切换即时生效。</summary>
    private static void RefreshImplicitControlThemes()
    {
        if (!ImplicitThemeRefresh.IsAvailable) return;
        EnsureWindowTracking();

        var windows = new List<Window>();
        for (int i = TrackedWindows.Count - 1; i >= 0; i--)
        {
            if (!TrackedWindows[i].TryGetTarget(out Window? window))
            {
                TrackedWindows.RemoveAt(i);
                continue;
            }

            if (!windows.Contains(window)) windows.Add(window);
        }

        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            foreach (Window window in desktop.Windows)
            {
                if (!windows.Contains(window)) windows.Add(window);
            }
        }

        foreach (Window window in windows)
        {
            ImplicitThemeRefresh.RefreshTree(window);
        }
    }

    /// <summary>
    /// 挂上 / 摘掉 OreUI 模式下启动器侧的覆盖样式（NekoWindow 外壳 + Neko 自定义控件换皮）。
    /// 必须在 <see cref="OreTheme.Attach"/> 之后挂：模板里用的 Ore* 资源只有在 Ore 主题已在应用资源里时才解析得到，
    /// 而且后加的 StyleInclude 优先级更高，才能压过 NekoControls 里的同名 ControlTheme。
    /// 每个文件作为独立的 StyleInclude 直接挂到 Application.Styles 上，这样它们自己的 Styles.Resources 才能被查找。
    /// </summary>
    private static void SetOreLauncherOverrides(Application app, bool on)
    {
        if (on)
        {
            // 摘除时保留实例缓存（见下方 else 分支），因此这里不能只在「首次创建」时挂载：
            // Neko → Ore → Neko → Ore 第二次切回时实例已存在但不在 app.Styles 里，必须补挂。
            if (_oreWindowChrome is null)
            {
                _oreWindowChrome = new StyleInclude(new Uri("avares://Mofumofu.Launcher/"))
                {
                    Source = new Uri("avares://Mofumofu.Launcher/Styles/OreWindowChrome.axaml")
                };
            }
            if (!app.Styles.Contains(_oreWindowChrome)) app.Styles.Add(_oreWindowChrome);

            if (_oreCustomControls is null)
            {
                _oreCustomControls = new StyleInclude(new Uri("avares://Mofumofu.Launcher/"))
                {
                    Source = new Uri("avares://Mofumofu.Launcher/Styles/OreCustomControls.axaml")
                };
            }
            if (!app.Styles.Contains(_oreCustomControls)) app.Styles.Add(_oreCustomControls);
        }
        else
        {
            // 摘出但保留实例缓存：下次切回 Ore 直接复用，不重复解析两张 XAML 样式表。
            if (_oreWindowChrome is not null && app.Styles.Contains(_oreWindowChrome))
            {
                app.Styles.Remove(_oreWindowChrome);
            }
            if (_oreCustomControls is not null && app.Styles.Contains(_oreCustomControls))
            {
                app.Styles.Remove(_oreCustomControls);
            }
        }
    }

    public static bool IsCustomAccent(string? key) => ThemeAccents.IsCustom(key);

    public static Color AccentColor(string? key) => ThemeAccents.Parse(NormalizeAccentKey(key), IsLight);

    public static string NormalizeAccentKey(string? raw)
    {
        var text = raw?.Trim() ?? string.Empty;
        if (text.Length == 0) text = CurrentAccent;
        if (ThemeAccents.Find(text) is not null) return text;

        if (Color.TryParse(text, out var color))
        {
            return ThemeAccents.HexRgb(Color.FromArgb(255, color.R, color.G, color.B));
        }

        return ThemeAccents.FallbackKey;
    }

    /// <summary>离给定颜色最近的预设强调色（「跟随壁纸取色」用）。</summary>
    public static string NearestAccentKey(Color color)
    {
        string best = ThemeAccents.FallbackKey;
        double bestDistance = double.MaxValue;

        foreach (var preset in ThemeAccents.Presets)
        {
            double distance = Distance(Color.Parse(preset.PrimaryFor(IsLight)), color);
            if (distance >= bestDistance) continue;

            bestDistance = distance;
            best = preset.Key;
        }

        return best;
    }

    private static bool ResolveIsLight(string theme)
    {
        if (theme == "light") return true;
        if (theme != "system") return false;

        return Application.Current?.PlatformSettings is { } platform
               && platform.GetColorValues().ThemeVariant == PlatformThemeVariant.Light;
    }

    /// <summary>人眼对绿最敏感、红次之、蓝最弱，按这个权重比较两个颜色。</summary>
    private static double Distance(Color a, Color b)
    {
        double dr = a.R - b.R;
        double dg = a.G - b.G;
        double db = a.B - b.B;
        return dr * dr + dg * dg * 1.5 + db * db * 0.8;
    }

    /// <summary>
    /// 把强调色同步给主题自带控件（Primary/Secondary 系列与旧 Fluent 键）。
    /// 应用级资源优先于主题资源，直接覆盖画刷即可。
    /// </summary>
    private static void ApplyFluentAccent(AccentColors colors)
    {
        if (Application.Current is not { } app) return;

        var accent = Color.Parse(colors.Primary);
        app.Resources["SystemAccentColor"] = accent;
        app.Resources["SystemAccentColorLight1"] = Color.Parse(colors.Hover);
        app.Resources["SystemAccentColorLight2"] = ThemeAccents.Blend(accent, Colors.White, 0.3);
        app.Resources["SystemAccentColorLight3"] = ThemeAccents.Blend(accent, Colors.White, 0.5);
        app.Resources["SystemAccentColorDark1"] = Color.Parse(colors.Pressed);
        app.Resources["SystemAccentColorDark2"] = ThemeAccents.Blend(accent, Colors.Black, 0.3);
        app.Resources["SystemAccentColorDark3"] = ThemeAccents.Blend(accent, Colors.Black, 0.5);
        app.Resources["SystemControlHighlightAccentBrush"] = new SolidColorBrush(accent);
        app.Resources["SystemControlForegroundAccentBrush"] = new SolidColorBrush(accent);

        var onAccent = Color.Parse(ThemePalette.OnAccent(colors.Primary));
        var mid = new SolidColorBrush(accent);
        var light = new SolidColorBrush(Color.Parse(colors.Hover));
        var dark = new SolidColorBrush(Color.Parse(colors.Pressed));
        var on = new SolidColorBrush(onAccent);

        app.Resources["NekoPrimaryMidBrush"] = mid;
        app.Resources["NekoPrimaryLightBrush"] = light;
        app.Resources["NekoPrimaryDarkBrush"] = dark;
        app.Resources["NekoPrimaryMidForegroundBrush"] = on;
        app.Resources["NekoPrimaryLightForegroundBrush"] = on;
        app.Resources["NekoPrimaryForegroundBrush"] = on;
        app.Resources["NekoSecondaryMidBrush"] = mid;
        app.Resources["NekoSecondaryLightBrush"] = light;
        app.Resources["NekoSecondaryDarkBrush"] = dark;
        app.Resources["NekoSecondaryMidForegroundBrush"] = on;
        app.Resources["NekoSecondaryLightForegroundBrush"] = on;
        app.Resources["NekoSelectionBrush"] = new SolidColorBrush(ThemeAccents.Blend(accent, Colors.Black, 0.55));
    }

    private static void ApplyPalette(IReadOnlyDictionary<string, string[]> tokens)
    {
        if (Application.Current is null) return;

        foreach (var (key, colors) in tokens)
        {
            foreach (var resource in FindResources(key))
            {
                switch (resource)
                {
                    case SolidColorBrush brush when colors.Length > 0:
                        brush.Color = Color.Parse(colors[0]);
                        BaseBrushColors[key] = brush.Color;
                        break;
                    case LinearGradientBrush gradient:
                        for (var i = 0; i < gradient.GradientStops.Count && i < colors.Length; i++)
                        {
                            gradient.GradientStops[i].Color = Color.Parse(colors[i]);
                        }
                        break;
                }
            }
        }

        ApplyPanelOpacity();
        ApplyAvaloniaEditHostColors();
    }

    /// <summary>
    /// AvaloniaEdit 12 的 Simple 主题里，CompletionWindow / SearchPanel 的底色笔刷绑定了
    /// DynamicResource ThemeBackgroundColor / ThemeBorderLowColor / HighlightColor（原 Fluent 键）。
    /// 这几个是 Color 资源（不是画刷），不能走 ApplyPalette 的画刷路径，只能从刚应用完的
    /// Neko 画刷取色后写到 Application.Resources。
    /// </summary>
    private static void ApplyAvaloniaEditHostColors()
    {
        if (Application.Current is not { } app) return;

        if (ThemeTokens.Find("NekoSurfaceBrush") is ISolidColorBrush background)
            app.Resources["ThemeBackgroundColor"] = background.Color;
        if (ThemeTokens.Find("NekoBorderSubtleBrush") is ISolidColorBrush border)
            app.Resources["ThemeBorderLowColor"] = border.Color;
        if (ThemeTokens.Find("NekoAccentBrush") is ISolidColorBrush accent)
            app.Resources["HighlightColor"] = accent.Color;
    }

    /// <summary>
    /// 同一个资源键在整个应用里可能有好几份画刷实例：AppStyles 一份、NekoUI 的 NekoTokens 一份，
    /// 主题字典里还可能再有。原先只改 <c>TryFindResource</c> 返回的那一份，另一份会永远停在旧颜色上，
    /// 表现为"切过主题之后有些地方的字色不跟着变"。这里把所有实例都找出来一起改。
    /// </summary>
    private static IEnumerable<object> FindResources(string key)
    {
        if (Application.Current is not { } app) yield break;

        var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<object>();
        pending.Push(app.Resources);
        pending.Push(app.Styles);

        while (pending.Count > 0)
        {
            object node = pending.Pop();
            if (!visited.Add(node)) continue;

            if (node is IResourceProvider provider &&
                provider.TryGetResource(key, null, out var value) &&
                value is not null)
            {
                yield return value;
            }

            switch (node)
            {
                case Styles styles:
                    pending.Push(styles.Resources);
                    foreach (var child in styles) pending.Push(child);
                    break;
                case Style style:
                    pending.Push(style.Resources);
                    break;
                case IResourceDictionary dictionary:
                    foreach (var merged in dictionary.MergedDictionaries) pending.Push(merged);
                    foreach (var pair in dictionary)
                    {
                        if (pair.Value is IResourceProvider or IStyle) pending.Push(pair.Value);
                    }
                    break;
            }
        }
    }

    /// <summary>
    /// 把用户设置的面板不透明度（0-100）乘到面板底色画刷的 alpha 上。
    /// 基准颜色取自最近一次主题应用，重复调用不会叠加。
    /// </summary>
    public static void ApplyPanelOpacity()
    {
        if (Application.Current is null) return;

        // OreUI 固定使用不透明面板，不应用毛玻璃/透明度设置。
        var factor = IsOreUI ? 1.0 : Math.Clamp(LocalSettings.Current.PanelOpacity, 0, 100) / 100.0;
        foreach (var key in PanelOpacityBrushKeys)
        {
            if (!BaseBrushColors.TryGetValue(key, out var baseColor)) continue;

            var alpha = (byte)Math.Round(baseColor.A * factor);
            foreach (var resource in FindResources(key))
            {
                if (resource is not SolidColorBrush brush) continue;
                brush.Color = Color.FromArgb(alpha, baseColor.R, baseColor.G, baseColor.B);
            }
        }
    }
}
