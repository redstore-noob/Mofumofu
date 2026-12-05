using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;

namespace Mofumofu.Launcher.Services;

public static class ThemeManager
{
    public static event Action? ThemeChanged;

    /// <summary>面板底色画刷（毛玻璃与纯色共用同一套键），面板不透明度作用于这些画刷的 alpha。</summary>
    private static readonly string[] PanelOpacityBrushKeys =
        ["NekoCardBrush", "NekoCardSolidBrush", "NekoCardSoftBrush"];

    /// <summary>本次主题应用时各画刷的基础颜色（未乘面板不透明度），用于重算 alpha 时避免叠加。</summary>
    private static readonly Dictionary<string, Color> BaseBrushColors = new();

    public static bool IsLight { get; private set; }

    public static string CurrentTheme { get; private set; } = "dark";

    public static string CurrentAccent { get; private set; } = "klein";

    /// <summary>每次应用主题自增；缓存的页面重新挂到可视树时据此判断要不要补刷颜色。</summary>
    public static int Version { get; private set; }

    private sealed record AccentSpec(
        string Name,
        string Primary,
        string Hover,
        string Pressed,
        string? DarkPrimary = null,
        string? DarkHover = null,
        string? DarkPressed = null);

    private static readonly Dictionary<string, AccentSpec> Accents = new()
    {
        ["klein"] = new("克莱因蓝", "#002FA7", "#1B4FCC", "#00247D", "#3B6EF6", "#5C8AFB", "#2A57D8"),
        ["teal"] = new("青绿", "#3FC6C1", "#57D8D3", "#33BDB8"),
        ["blue"] = new("蔚蓝", "#5AA9E6", "#7CBEED", "#4590CE"),
        ["green"] = new("新绿", "#4CC38A", "#6BD3A3", "#3AA876"),
        ["orange"] = new("暖橙", "#F2AE49", "#F7C470", "#D8962F"),
        ["pink"] = new("樱粉", "#E5698F", "#EE8AA9", "#CC5379"),
        ["purple"] = new("紫藤", "#A78BFA", "#BCA5FF", "#8F6EF0"),
    };

    public static IReadOnlyList<(string Key, string Name, string Hex)> AccentOptions { get; } =
    [
        ("klein", "克莱因蓝", "#002FA7"),
        ("teal", "青绿", "#3FC6C1"),
        ("blue", "蔚蓝", "#5AA9E6"),
        ("green", "新绿", "#4CC38A"),
        ("orange", "暖橙", "#F2AE49"),
        ("pink", "樱粉", "#E5698F"),
        ("purple", "紫藤", "#A78BFA"),
    ];

    public static void Apply(string theme) => Apply(theme, null);

    /// <param name="notify">
    /// 为 false 时只刷新画刷与资源，不触发 ThemeChanged。
    /// 取色器拖动时高频调用，不能让各页面每次都重建（例如开始菜单）。
    /// </param>
    public static void Apply(string theme, string? accentKey, bool notify = true)
    {
        CurrentTheme = theme;
        var variant = theme switch
        {
            "light" => ThemeVariant.Light,
            "system" => ThemeVariant.Default,
            _ => ThemeVariant.Dark,
        };

        if (Application.Current is { } app)
        {
            app.RequestedThemeVariant = variant;
        }

        IsLight = theme == "light";
        if (theme == "system" && Application.Current?.PlatformSettings is { } platform)
        {
            IsLight = platform.GetColorValues().ThemeVariant == PlatformThemeVariant.Light;
        }

        var key = NormalizeAccentKey(accentKey);
        CurrentAccent = key;
        var accent = ResolveAccent(key, IsLight);

        ApplyFluentAccent(accent.Primary, accent.Hover, accent.Pressed);
        ApplyPalette(BuildPalette(IsLight, accent.Primary, accent.Hover, accent.Pressed));
        Version++;
        if (notify) ThemeChanged?.Invoke();
    }

    public static bool IsCustomAccent(string? key) =>
        !string.IsNullOrWhiteSpace(key) && key.TrimStart().StartsWith('#');

    public static Color AccentColor(string? key)
    {
        var normalized = NormalizeAccentKey(key);
        if (Accents.TryGetValue(normalized, out var preset)) return Color.Parse(preset.Primary);
        return Color.TryParse(normalized, out var custom) ? custom : Color.Parse(Accents["klein"].Primary);
    }

    public static string NormalizeAccentKey(string? raw)
    {
        var text = raw?.Trim() ?? string.Empty;
        if (text.Length == 0) text = CurrentAccent;
        if (Accents.ContainsKey(text)) return text;

        if (Color.TryParse(text, out var color))
        {
            return HexRgb(Color.FromArgb(255, color.R, color.G, color.B));
        }

        return "klein";
    }

    private static (string Name, string Primary, string Hover, string Pressed) ResolveAccent(string key, bool light)
    {
        if (Accents.TryGetValue(key, out var preset))
        {
            return (preset.Name,
                light ? preset.Primary : preset.DarkPrimary ?? preset.Primary,
                light ? preset.Hover : preset.DarkHover ?? preset.Hover,
                light ? preset.Pressed : preset.DarkPressed ?? preset.Pressed);
        }

        var color = Color.TryParse(key, out var parsed) ? parsed : Color.Parse(Accents["klein"].Primary);
        var opaque = Color.FromArgb(255, color.R, color.G, color.B);
        return (HexRgb(opaque), HexRgb(opaque), HexRgb(Blend(opaque, Colors.White, 0.16)),
            HexRgb(Blend(opaque, Colors.Black, 0.16)));
    }

    /// <summary>
    /// 把强调色同步给主题自带控件（Material 的 Primary/Secondary 系列与旧 Fluent 键）。
    /// 应用级资源优先于主题资源，直接覆盖画刷即可。
    /// </summary>
    private static void ApplyFluentAccent(string primary, string hover, string pressed)
    {
        if (Application.Current is not { } app) return;

        var accent = Color.Parse(primary);
        app.Resources["SystemAccentColor"] = accent;
        app.Resources["SystemAccentColorLight1"] = Color.Parse(hover);
        app.Resources["SystemAccentColorLight2"] = Blend(accent, Colors.White, 0.3);
        app.Resources["SystemAccentColorLight3"] = Blend(accent, Colors.White, 0.5);
        app.Resources["SystemAccentColorDark1"] = Color.Parse(pressed);
        app.Resources["SystemAccentColorDark2"] = Blend(accent, Colors.Black, 0.3);
        app.Resources["SystemAccentColorDark3"] = Blend(accent, Colors.Black, 0.5);
        app.Resources["SystemControlHighlightAccentBrush"] = new SolidColorBrush(accent);
        app.Resources["SystemControlForegroundAccentBrush"] = new SolidColorBrush(accent);

        var onAccent = accent.R * 0.299 + accent.G * 0.587 + accent.B * 0.114 > 140
            ? Color.Parse("#06121A")
            : Colors.White;
        var mid = new SolidColorBrush(accent);
        var light = new SolidColorBrush(Color.Parse(hover));
        var dark = new SolidColorBrush(Color.Parse(pressed));
        var on = new SolidColorBrush(onAccent);
        app.Resources["MaterialPrimaryMidBrush"] = mid;
        app.Resources["MaterialPrimaryLightBrush"] = light;
        app.Resources["MaterialPrimaryDarkBrush"] = dark;
        app.Resources["MaterialPrimaryMidForegroundBrush"] = on;
        app.Resources["MaterialPrimaryLightForegroundBrush"] = on;
        app.Resources["MaterialPrimaryForegroundBrush"] = on;
        app.Resources["MaterialSecondaryMidBrush"] = mid;
        app.Resources["MaterialSecondaryLightBrush"] = light;
        app.Resources["MaterialSecondaryDarkBrush"] = dark;
        app.Resources["MaterialSecondaryMidForegroundBrush"] = on;
        app.Resources["MaterialSecondaryLightForegroundBrush"] = on;
        app.Resources["MaterialSecondaryDarkForegroundBrush"] = on;
        app.Resources["MaterialSelectionBrush"] = new SolidColorBrush(Blend(accent, Colors.Black, 0.55));
    }

    private static Dictionary<string, string[]> BuildPalette(bool light, string accent, string accentHover,
        string accentPressed)
    {
        var accentColor = Color.Parse(accent);
        var surfaceBase = Color.Parse(light ? "#F2F5F8" : "#0A0E15");
        var onAccent = accentColor.R * 0.299 + accentColor.G * 0.587 + accentColor.B * 0.114 > 140
            ? "#06121A"
            : "#FFFFFF";

        string Soft(double ratio) => Hex(Blend(accentColor, surfaceBase, ratio));

        var palette = new Dictionary<string, string[]>
        {
            ["NekoAccentBrush"] = [accent],
            ["NekoAccentHoverBrush"] = [accentHover],
            ["NekoAccentPressedBrush"] = [accentPressed],
            ["NekoAccentSoftBrush"] = [Soft(0.82)],
            ["NekoAccentSoftHoverBrush"] = [Soft(0.72)],
            ["NekoAccentOnBrush"] = [onAccent],
            ["NekoAccentLineBrush"] = [Soft(0.45)],
        };

        var shape = light
            ? new Dictionary<string, string[]>
            {
                ["NekoTextBrush"] = ["#1B2430"],
                ["NekoMutedBrush"] = ["#5C6B7E"],
                ["NekoDimBrush"] = ["#7C8AA0"],
                ["NekoBorderBrush"] = ["#D5DEE8"],
                ["NekoCardBrush"] = ["#F7FFFFFF"],
                ["NekoCardSolidBrush"] = ["#FFFFFF"],
                ["NekoCardSoftBrush"] = ["#FFF1F5F9"],
                ["NekoCardHoverBrush"] = ["#E6EEF4"],
                // 毛玻璃弹层：卡片色降到 ~72% 不透明，让 backdrop blur 透得出来
                ["NekoGlassBrush"] = ["#B8FFFFFF"],
                ["NekoSurfaceBrush"] = ["#F2F5F8"],
                ["NekoFieldBrush"] = ["#E7EEF5"],
                ["NekoFieldSoftBrush"] = ["#EEF3F8"],
                ["NekoFieldHoverBrush"] = ["#DCE7F0"],
                ["NekoPressBrush"] = ["#D6E3EE"],
                ["NekoControlHoverBrush"] = ["#DCE7F0"],
                ["NekoControlPressedBrush"] = ["#CDDCE8"],
                ["NekoStartBarBrush"] = ["#EEF4F9"],
                ["NekoTitleBarBrush"] = ["#E8F2F6FA"],
                ["NekoDrawerBrush"] = ["#FAF8FBFF"],
                ["NekoDialogBrush"] = ["#FAF8FBFF"],
                ["NekoDialogSolidBrush"] = ["#FFFFFF"],
                ["NekoOverlayBrush"] = ["#330B1119"],
                ["NekoScrimBrush"] = ["#FFFFFFFF"],
                ["NekoBackdropDimBrush"] = ["#FFFFFFFF"],
                ["NekoNavIdleBrush"] = ["#6A7A8E"],
                ["NekoBackgroundBrush"] = ["#F4F7FA", "#EEF4F9", "#F7FAFD"],
                ["NekoHeroGlowBrush"] = [Hex(accentColor, 0x1F), "#00EAF2F7", "#00F4F7FA"],
                ["NekoTerminalBrush"] = ["#F4F8FB"],
                ["NekoTerminalTextBrush"] = ["#1D6B57"],
                ["NekoDangerSoftBrush"] = ["#FBE7E8"],
                ["NekoDangerHoverBrush"] = ["#B33238"],
                ["NekoDangerPressedBrush"] = ["#992B31"],
                ["NekoSuccessSoftBrush"] = ["#E2F5EC"],
                ["NekoWarningSoftBrush"] = ["#FDF1DF"],
                ["NekoInfoSoftBrush"] = ["#E4F0FA"],
            }
            : new Dictionary<string, string[]>
            {
                ["NekoTextBrush"] = ["#E9EEF6"],
                ["NekoMutedBrush"] = ["#93A0B4"],
                ["NekoDimBrush"] = ["#94A3B8"],
                ["NekoBorderBrush"] = ["#34435A"],
                ["NekoCardBrush"] = ["#F21A2332"],
                ["NekoCardSolidBrush"] = ["#1A2332"],
                ["NekoCardSoftBrush"] = ["#F2141C29"],
                ["NekoCardHoverBrush"] = ["#222D3F"],
                ["NekoGlassBrush"] = ["#B81A2332"],
                ["NekoSurfaceBrush"] = ["#0A0E15"],
                ["NekoFieldBrush"] = ["#16202B"],
                ["NekoFieldSoftBrush"] = ["#0F151E"],
                ["NekoFieldHoverBrush"] = ["#1A2430"],
                ["NekoPressBrush"] = ["#1C2836"],
                ["NekoControlHoverBrush"] = ["#243343"],
                ["NekoControlPressedBrush"] = ["#2A3B4C"],
                ["NekoStartBarBrush"] = ["#E60D131B"],
                ["NekoTitleBarBrush"] = ["#B30C121A"],
                ["NekoDrawerBrush"] = ["#F50C121A"],
                ["NekoDialogBrush"] = ["#F20C121A"],
                ["NekoDialogSolidBrush"] = ["#121A24"],
                ["NekoOverlayBrush"] = ["#66101822"],
                ["NekoScrimBrush"] = ["#FF000000"],
                ["NekoBackdropDimBrush"] = ["#FF000000"],
                ["NekoNavIdleBrush"] = ["#9AA9BC"],
                ["NekoBackgroundBrush"] = ["#0A0E15", "#0C1520", "#0A1018"],
                ["NekoHeroGlowBrush"] = [Hex(accentColor, 0x1F), "#00121822", "#000A0E15"],
                ["NekoTerminalBrush"] = ["#05090C"],
                ["NekoTerminalTextBrush"] = ["#9FE8D5"],
                ["NekoDangerSoftBrush"] = ["#3A1B1E"],
                ["NekoDangerHoverBrush"] = ["#F0565B"],
                ["NekoDangerPressedBrush"] = ["#D84348"],
                ["NekoSuccessSoftBrush"] = ["#17342A"],
                ["NekoWarningSoftBrush"] = ["#3A2E18"],
                ["NekoInfoSoftBrush"] = ["#16293A"],
            };

        foreach (var (k, v) in shape) palette[k] = v;

        palette["NekoDangerBrush"] = [light ? "#C93B41" : "#E5484D"];
        palette["NekoDangerOnBrush"] = ["#FFFFFF"];
        palette["NekoSuccessBrush"] = [light ? "#1F9D63" : "#4CC38A"];
        palette["NekoSuccessHoverBrush"] = [light ? "#24B26F" : "#5FD49C"];
        palette["NekoSuccessPressedBrush"] = [light ? "#1A8755" : "#3FAE7A"];
        palette["NekoSuccessOnBrush"] = ["#FFFFFF"];
        palette["NekoWarningBrush"] = [light ? "#B9791A" : "#F2AE49"];
        palette["NekoInfoBrush"] = [light ? "#2C7FC0" : "#5AA9E6"];

        return palette;
    }

    private static Color Blend(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return Color.FromArgb(
            (byte)Math.Round(a.A + (b.A - a.A) * t),
            (byte)Math.Round(a.R + (b.R - a.R) * t),
            (byte)Math.Round(a.G + (b.G - a.G) * t),
            (byte)Math.Round(a.B + (b.B - a.B) * t));
    }

    private static string Hex(Color color, byte? alpha = null)
    {
        var a = alpha ?? color.A;
        return $"#{a:X2}{color.R:X2}{color.G:X2}{color.B:X2}";
    }

    private static string HexRgb(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    private static void ApplyPalette(IReadOnlyDictionary<string, string[]> palette)
    {
        if (Application.Current is null) return;

        foreach (var (key, colors) in palette)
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

        var factor = Math.Clamp(LocalSettings.Current.PanelOpacity, 0, 100) / 100.0;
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
