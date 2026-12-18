using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Styling;
using Mofumofu.Launcher.Services;
using NekoUI.Styles;
using OreUI.Services;

namespace Mofumofu.Launcher.Views.ControlGallery;

/// <summary>
/// 控件展示窗口的窗口级主题隔离：把 NekoUI 或 OreUI 的样式与资源挂到单个 Window 上，
/// 不依赖当前全局界面风格，也不改动 Application 级资源，因此两扇展示窗口可以同时打开，
/// 全局切换 NekoUI / OreUI 也不会改掉它们的外观。
/// </summary>
public static class ControlGalleryThemeScope
{
    private const string NekoFont =
        "avares://NekoUI/Assets/Fonts#Quicksand, avares://NekoUI/Assets/Fonts#Neko Rounded SC, avares://NekoUI/Assets/Fonts#Neko Rounded Fallback, Microsoft YaHei UI, Microsoft YaHei, PingFang SC";
    private const string NekoMonoFont =
        "avares://NekoUI/Assets/Fonts#JetBrains Mono, avares://NekoUI/Assets/Fonts#Neko Rounded SC, avares://NekoUI/Assets/Fonts#Neko Rounded Fallback, Consolas, Cascadia Mono, monospace";
    private const string OreFont = "Segoe UI, Microsoft YaHei UI, Microsoft YaHei, PingFang SC, Noto Sans SC";
    private const string OreMonoFont = "Cascadia Mono, Consolas, Courier New, Microsoft YaHei UI, Microsoft YaHei";

    public static void ApplyNeko(Window window, bool light)
    {
        window.RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark;

        AddLocalStyles(window, "avares://NekoUI/", "avares://NekoUI/Themes/NekoControls.axaml", copyResources: true);
        // 直接实例化 NekoToolKit：它携带全部内置控件的隐式 ControlTheme 与形状令牌。
        window.Styles.Add(new NekoToolKit());
        AddLocalStyles(window, "avares://Mofumofu.Launcher/",
            "avares://Mofumofu.Launcher/Styles/NekoGalleryOverrides.axaml", copyResources: false);

        IResourceDictionary resources = window.Resources;
        resources["NekoFontFamily"] = new FontFamily(NekoFont);
        resources["NekoThemeFonts"] = new FontFamily(NekoFont);
        resources["NekoMonoFontFamily"] = new FontFamily(NekoMonoFont);

        // 全局为 OreUI 时应用资源里的 Shape* 全被压成 0，窗口级合并原始形状令牌把它压回来。
        resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://NekoUI/"))
        {
            Source = new Uri("avares://NekoUI/Styles/SharedResources.axaml"),
        });

        // 样式资源里合并了 NekoTokens（默认深色画板），窗口级调色板必须在复制之后再写入才能盖过它，
        // 否则浅色主题与面板不透明度都会被默认深色令牌覆盖。
        AccentColors accent = ThemeAccents.Resolve(ThemeManager.CurrentAccent, light);
        ThemePalette palette = ThemePalette.Build(light, accent);
        double panelFactor = Math.Clamp(LocalSettings.Current.PanelOpacity, 0, 100) / 100.0;
        foreach (var (key, colors) in palette.Tokens)
        {
            if (colors.Length == 0) continue;
            if (colors.Length > 1)
            {
                resources[key] = CreateGradient(colors);
                continue;
            }

            Color color = Color.Parse(colors[0]);
            if (key is "NekoCardBrush" or "NekoCardSolidBrush" or "NekoCardSoftBrush")
            {
                color = Color.FromArgb((byte)Math.Round(color.A * panelFactor), color.R, color.G, color.B);
            }
            resources[key] = new SolidColorBrush(color);
        }

        Color accentPrimary = Color.Parse(accent.Primary);
        double luminance = accentPrimary.R * 0.299 + accentPrimary.G * 0.587 + accentPrimary.B * 0.114;
        Color onAccentColor = luminance > 140 ? Color.Parse("#06121A") : Colors.White;
        resources["NekoPrimaryMidBrush"] = new SolidColorBrush(accentPrimary);
        resources["NekoPrimaryLightBrush"] = new SolidColorBrush(Color.Parse(accent.Hover));
        resources["NekoPrimaryDarkBrush"] = new SolidColorBrush(Color.Parse(accent.Pressed));
        resources["NekoPrimaryMidForegroundBrush"] = new SolidColorBrush(onAccentColor);
        resources["NekoPrimaryLightForegroundBrush"] = new SolidColorBrush(onAccentColor);
        resources["NekoPrimaryForegroundBrush"] = new SolidColorBrush(onAccentColor);
        resources["NekoSecondaryMidBrush"] = new SolidColorBrush(accentPrimary);
        resources["NekoSecondaryLightBrush"] = new SolidColorBrush(Color.Parse(accent.Hover));
        resources["NekoSecondaryDarkBrush"] = new SolidColorBrush(Color.Parse(accent.Pressed));
        resources["NekoSecondaryMidForegroundBrush"] = new SolidColorBrush(onAccentColor);
        resources["NekoSecondaryLightForegroundBrush"] = new SolidColorBrush(onAccentColor);
        resources["NekoSelectionBrush"] = new SolidColorBrush(
            ThemeAccents.Blend(accentPrimary, Colors.Black, 0.55));

        // 毛玻璃表面色不在 ThemePalette.Tokens 里，按卡片底色推一份同色系的半透明玻璃。
        Color glass = resources.TryGetResource("NekoCardBrush", null, out object? cardValue) &&
                      cardValue is ISolidColorBrush cardBrush
            ? Color.FromArgb(0xB8, cardBrush.Color.R, cardBrush.Color.G, cardBrush.Color.B)
            : Color.FromArgb(0xB8, accentPrimary.R, accentPrimary.G, accentPrimary.B);
        resources["NekoGlassBrush"] = new SolidColorBrush(glass);
    }

    public static void ApplyOre(Window window, bool light)
    {
        window.RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark;

        AddLocalStyles(window, "avares://OreUI/", "avares://OreUI/Themes/OreTheme.axaml", copyResources: true);
        AddLocalStyles(window, "avares://Mofumofu.Launcher/",
            "avares://Mofumofu.Launcher/Styles/OreWindowChrome.axaml", copyResources: true);
        AddLocalStyles(window, "avares://Mofumofu.Launcher/",
            "avares://Mofumofu.Launcher/Styles/OreCustomControls.axaml", copyResources: true);
        AddLocalStyles(window, "avares://Mofumofu.Launcher/",
            "avares://Mofumofu.Launcher/Styles/OreGalleryOverrides.axaml", copyResources: false);

        IResourceDictionary resources = window.Resources;
        resources["OreFontFamily"] = new FontFamily(OreFont);
        resources["OreDisplayFontFamily"] = new FontFamily(OreFont);
        resources["OreMonoFontFamily"] = new FontFamily(OreMonoFont);

        foreach (var (key, value) in OreTheme.CreateScopeResources(light))
        {
            resources[key] = value;
        }

        // 窗口在全局 NekoUI 下打开时，残留的 Neko* 令牌也要解析到 Ore 色板，不能回落到 Neko 配色。
        AssignTokens(resources, OrePalette.BridgeTokensFor(light));
    }

    private static void AddLocalStyles(Window window, string baseUri, string sourceUri, bool copyResources)
    {
        var include = new StyleInclude(new Uri(baseUri)) { Source = new Uri(sourceUri) };
        window.Styles.Add(include);
        if (!copyResources) return;

        try
        {
            CopyStyleResources(include.Loaded, window.Resources);
        }
        catch
        {
            // 加载失败时保留 StyleInclude 本身，让 Avalonia 正常的异常路径暴露问题。
        }
    }

    /// <summary>
    /// StyleInclude 的 Styles.Resources 只在该样式作为应用级样式时参与隐式 ControlTheme 查找；
    /// 挂到 Window.Styles 时要把 ControlTheme 条目复制进 Window.Resources，窗口内的控件才会真正换皮。
    /// </summary>
    private static void CopyStyleResources(IStyle style, IResourceDictionary target)
    {
        if (style is Styles styles)
        {
            CopyDictionary(styles.Resources, target);
            foreach (IStyle child in styles)
            {
                CopyStyleResources(child, target);
            }
        }
        else if (style is StyleInclude include)
        {
            CopyStyleResources(include.Loaded, target);
        }
    }

    private static void CopyDictionary(IResourceDictionary source, IResourceDictionary target)
    {
        foreach (var pair in source)
        {
            target[pair.Key] = pair.Value;
        }

        foreach (IResourceProvider merged in source.MergedDictionaries)
        {
            if (merged is IResourceDictionary dictionary)
                CopyDictionary(dictionary, target);
        }
    }

    private static void AssignTokens(IResourceDictionary resources, IReadOnlyDictionary<string, string[]> tokens)
    {
        foreach (var (key, colors) in tokens)
        {
            if (colors.Length == 0) continue;
            resources[key] = colors.Length > 1
                ? CreateGradient(colors)
                : new SolidColorBrush(Color.Parse(colors[0]));
        }
    }

    private static LinearGradientBrush CreateGradient(string[] colors)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
        };
        int count = colors.Length;
        for (int i = 0; i < count; i++)
        {
            double offset = count <= 1 ? 0 : (double)i / (count - 1);
            brush.GradientStops.Add(new GradientStop(Color.Parse(colors[i]), offset));
        }
        return brush;
    }
}
