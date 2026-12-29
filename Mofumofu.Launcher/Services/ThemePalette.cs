using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Media;

namespace Mofumofu.Launcher.Services;

/// <summary>一个强调色预设：浅色 / 深色下各自的主色、悬停色、按下色。</summary>
public sealed record AccentPreset(
    string Key,
    string Name,
    string Primary,
    string Hover,
    string Pressed,
    string? DarkPrimary = null,
    string? DarkHover = null,
    string? DarkPressed = null)
{
    public string PrimaryFor(bool light) => light || DarkPrimary is null ? Primary : DarkPrimary;

    public string HoverFor(bool light) => light || DarkHover is null ? Hover : DarkHover;

    public string PressedFor(bool light) => light || DarkPressed is null ? Pressed : DarkPressed;
}

/// <summary>当前生效的强调色三件套（已按深 / 浅色选好）。</summary>
public readonly record struct AccentColors(string Primary, string Hover, string Pressed);

/// <summary>
/// 主题调色板：把「深 / 浅 + 强调色」算成一整套令牌颜色。
/// 这里是唯一的取值来源，<see cref="ThemeManager"/> 只负责把结果写进资源。
/// </summary>
public sealed class ThemePalette
{
    private ThemePalette(bool light, AccentColors accent, IReadOnlyDictionary<string, string[]> tokens)
    {
        IsLight = light;
        Accent = accent;
        Tokens = tokens;
    }

    public bool IsLight { get; }

    public AccentColors Accent { get; }

    /// <summary>令牌键 -> 颜色（一个键可能是单色，也可能是渐变的多个色标）。</summary>
    public IReadOnlyDictionary<string, string[]> Tokens { get; }

    public static ThemePalette Build(bool light, AccentColors accent)
    {
        var tokens = new Dictionary<string, string[]>
        {
            ["NekoAccentBrush"] = [accent.Primary],
            ["NekoAccentHoverBrush"] = [accent.Hover],
            ["NekoAccentHoverOnBrush"] = [OnAccent(accent.Hover)],
            ["NekoAccentPressedBrush"] = [accent.Pressed],
            ["NekoAccentSoftBrush"] = [Soft(accent.Primary, light, 0.82)],
            ["NekoAccentSoftHoverBrush"] = [Soft(accent.Primary, light, 0.72)],
            ["NekoAccentOnBrush"] = [OnAccent(accent.Primary)],
            ["NekoAccentLineBrush"] = [Soft(accent.Primary, light, 0.45)],
            ["NekoAccentTextBrush"] = [AccentText(accent.Primary, light)],
        };

        foreach (var (key, colors) in light ? LightSurfaces(accent.Primary) : DarkSurfaces(accent.Primary))
        {
            tokens[key] = colors;
        }

        // 语义色：与强调色无关，深浅各一套。
        tokens["NekoDangerBrush"] = [light ? "#C93B41" : "#E5484D"];
        tokens["NekoDangerOnBrush"] = ["#FFFFFF"];
        tokens["NekoSuccessBrush"] = [light ? "#1F9D63" : "#4CC38A"];
        tokens["NekoSuccessHoverBrush"] = [light ? "#24B26F" : "#5FD49C"];
        tokens["NekoSuccessPressedBrush"] = [light ? "#1A8755" : "#3FAE7A"];
        tokens["NekoSuccessOnBrush"] = ["#FFFFFF"];
        tokens["NekoWarningBrush"] = [light ? "#B9791A" : "#F2AE49"];
        tokens["NekoInfoBrush"] = [light ? "#2C7FC0" : "#5AA9E6"];

        // AvaloniaEdit 12 Simple 主题（补全窗 / 搜索面板 / ToolTip）引用的 Avalonia 11
        // FluentTheme 宿主键：复用 Neko 的同一套主题色，切换深浅色时随 ApplyPalette 一起更新。
        tokens["ThemeBackgroundBrush"] = tokens["NekoSurfaceBrush"];
        tokens["ThemeForegroundColor"] = tokens["NekoTextBrush"];
        tokens["ThemeBorderMidBrush"] = tokens["NekoBorderBrush"];
        tokens["ToolTipBackground"] = tokens["NekoDialogSolidBrush"];
        tokens["ToolTipForeground"] = tokens["NekoTextBrush"];
        tokens["ToolTipBorderBrush"] = tokens["NekoBorderBrush"];

        return new ThemePalette(light, accent, tokens);
    }

    /// <summary>强调色按比例混进表面底色，得到「淡强调」系列。</summary>
    private static string Soft(string accent, bool light, double ratio)
    {
        var accentColor = Color.Parse(accent);
        var surface = Color.Parse(light ? "#F2F5F8" : "#14100D");
        return ThemeAccents.Hex(ThemeAccents.Blend(accentColor, surface, ratio));
    }

    /// <summary>铺在强调色上的文字色：按 WCAG 对比度选深字或白字中更清楚的一种。</summary>
    internal static string OnAccent(string accent)
    {
        var color = Color.Parse(accent);
        string dark = "#06121A";
        string light = "#FFFFFF";
        return ContrastRatio(color, Color.Parse(dark)) >= ContrastRatio(color, Color.Parse(light))
            ? dark
            : light;
    }

    /// <summary>
    /// 强调色用于「浅色/深色表面或淡强调底上的文字与图标」时的可读色：
    /// 浅强调色（如自定义黄色）直接当字色落在浅底上会看不清，这里向深/浅方向微调直到
    /// 对卡片底与淡强调悬停底同时达到 ≥4.6 对比度；本来就是高对比的预设色保持原色不变。
    /// </summary>
    private static string AccentText(string accent, bool light)
    {
        Color accentColor = Color.Parse(accent);
        // 取该模式下最「亮」的常规底（浅色白底 / 深色按钮浅棕底）与两档淡强调底一起校验，全部通过才采用。
        Color mainSurface = Color.Parse(light ? "#FFFFFF" : "#382C23");
        Color soft = Color.Parse(Soft(accent, light, 0.82));
        Color softHover = Color.Parse(Soft(accent, light, 0.72));
        Color target = light ? Colors.Black : Colors.White;

        for (int step = 0; step <= 50; step++)
        {
            Color candidate = ThemeAccents.Blend(accentColor, target, step * 0.02);
            if (ContrastRatio(candidate, mainSurface) >= 5.2 &&
                ContrastRatio(candidate, soft) >= 5.2 &&
                ContrastRatio(candidate, softHover) >= 5.2)
            {
                return ThemeAccents.HexRgb(candidate);
            }
        }

        return ThemeAccents.HexRgb(light ? Color.Parse("#1B2430") : Color.Parse("#F4EEE7"));
    }

    internal static double ContrastRatio(Color a, Color b)
    {
        double la = RelativeLuminance(a);
        double lb = RelativeLuminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static double RelativeLuminance(Color color)
    {
        static double Channel(byte value)
        {
            double v = value / 255.0;
            return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(color.R) + 0.7152 * Channel(color.G) + 0.0722 * Channel(color.B);
    }

    private static Dictionary<string, string[]> LightSurfaces(string accent)
    {
        var accentColor = Color.Parse(accent);
        return new Dictionary<string, string[]>
        {
            ["NekoTextBrush"] = ["#1B2430"],
            ["NekoMutedBrush"] = ["#5C6B7E"],
            ["NekoDimBrush"] = ["#7C8AA0"],
            ["NekoBorderSubtleBrush"] = ["#140B1119"],
            ["NekoBorderBrush"] = ["#240B1119"],
            ["NekoBorderStrongBrush"] = ["#3D0B1119"],
            ["NekoSidebarBrush"] = ["#E6FFFFFF"],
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
            ["NekoButtonBrush"] = ["#FFFFFF"],
            ["NekoButtonHoverBrush"] = ["#E4EDF5"],
            ["NekoButtonBorderBrush"] = ["#450B1119"],
            ["NekoSuccessTextBrush"] = ["#167248"],
            ["NekoDangerTextBrush"] = ["#B4232A"],
            ["NekoWarningTextBrush"] = ["#8A5200"],
            ["NekoInfoTextBrush"] = ["#1D5E96"],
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
            ["NekoNavIdleBrush"] = ["#526176"],
            ["NekoBackgroundBrush"] = ["#F4F7FA", "#EEF4F9", "#F7FAFD"],
            ["NekoHeroGlowBrush"] = [ThemeAccents.Hex(accentColor, 0x1F), "#00EAF2F7", "#00F4F7FA"],
            ["NekoTerminalBrush"] = ["#F4F8FB"],
            ["NekoTerminalTextBrush"] = ["#1D6B57"],
            ["NekoDangerSoftBrush"] = ["#FBE7E8"],
            ["NekoDangerHoverBrush"] = ["#B33238"],
            ["NekoDangerPressedBrush"] = ["#992B31"],
            ["NekoSuccessSoftBrush"] = ["#E2F5EC"],
            ["NekoWarningSoftBrush"] = ["#FDF1DF"],
            ["NekoInfoSoftBrush"] = ["#E4F0FA"],
        };
    }

    /// <summary>
    /// 深色面板：暖栗炭色系（espresso / roasted chestnut）。近黑暖底、咖啡棕卡片与深烘色控件逐级升高，
    /// 保持暖色底调（红通道高于绿、绿高于蓝），不再使用以往偏蓝灰的石板色；
    /// 文字用暖象牙白到燕麦灰，保证各级面板上的对比度。强调色仍由用户选择。
    /// </summary>
    private static Dictionary<string, string[]> DarkSurfaces(string accent)
    {
        var accentColor = Color.Parse(accent);
        return new Dictionary<string, string[]>
        {
            ["NekoTextBrush"] = ["#F4EEE7"],
            ["NekoMutedBrush"] = ["#BCAE9F"],
            ["NekoDimBrush"] = ["#AD9E90"],
            ["NekoBorderSubtleBrush"] = ["#14FFFFFF"],
            ["NekoBorderBrush"] = ["#24FFFFFF"],
            ["NekoBorderStrongBrush"] = ["#40FFFFFF"],
            ["NekoSidebarBrush"] = ["#D4261E19"],
            ["NekoCardBrush"] = ["#F2261E19"],
            ["NekoCardSolidBrush"] = ["#261E19"],
            ["NekoCardSoftBrush"] = ["#F21D1713"],
            ["NekoCardHoverBrush"] = ["#322821"],
            ["NekoGlassBrush"] = ["#B8261E19"],
            ["NekoSurfaceBrush"] = ["#14100D"],
            ["NekoFieldBrush"] = ["#1E1713"],
            ["NekoFieldSoftBrush"] = ["#17120F"],
            ["NekoFieldHoverBrush"] = ["#271E19"],
            ["NekoButtonBrush"] = ["#382C23"],
            ["NekoButtonHoverBrush"] = ["#47382D"],
            ["NekoButtonBorderBrush"] = ["#40FFFFFF"],
            ["NekoSuccessTextBrush"] = ["#6FD8A5"],
            ["NekoDangerTextBrush"] = ["#FF858A"],
            ["NekoWarningTextBrush"] = ["#F5C266"],
            ["NekoInfoTextBrush"] = ["#7CC4FA"],
            ["NekoPressBrush"] = ["#2D231D"],
            ["NekoControlHoverBrush"] = ["#33271F"],
            ["NekoControlPressedBrush"] = ["#3D2F26"],
            ["NekoStartBarBrush"] = ["#E618120F"],
            ["NekoTitleBarBrush"] = ["#B318120F"],
            ["NekoDrawerBrush"] = ["#F5191310"],
            ["NekoDialogBrush"] = ["#F51B1512"],
            ["NekoDialogSolidBrush"] = ["#241D18"],
            ["NekoOverlayBrush"] = ["#6617110E"],
            ["NekoScrimBrush"] = ["#FF000000"],
            ["NekoBackdropDimBrush"] = ["#FF000000"],
            ["NekoNavIdleBrush"] = ["#BFAE9E"],
            ["NekoBackgroundBrush"] = ["#14100D", "#1B1512", "#15100E"],
            ["NekoHeroGlowBrush"] = [ThemeAccents.Hex(accentColor, 0x1F), "#001B1512", "#0014100D"],
            ["NekoTerminalBrush"] = ["#0C0907"],
            ["NekoTerminalTextBrush"] = ["#9FE8D5"],
            ["NekoDangerSoftBrush"] = ["#3A1B1E"],
            ["NekoDangerHoverBrush"] = ["#F0565B"],
            ["NekoDangerPressedBrush"] = ["#D84348"],
            ["NekoSuccessSoftBrush"] = ["#17342A"],
            ["NekoWarningSoftBrush"] = ["#3A2E18"],
            ["NekoInfoSoftBrush"] = ["#16293A"],
        };
    }
}

/// <summary>强调色预设表与颜色小工具（预设只在这里定义一次）。</summary>
public static class ThemeAccents
{
    public const string FallbackKey = "klein";

    public static IReadOnlyList<AccentPreset> Presets { get; } =
    [
        new("klein", "靛青", "#2F4C96", "#335098", "#284181", "#8296E6", "#8FA1E9", "#7081C6"),
        new("teal", "松绿", "#377570", "#3B7873", "#306763", "#6EC5BC", "#7DCBC3", "#61ADA5"),
        new("blue", "黛蓝", "#42708F", "#467391", "#3A637E", "#7BB2DE", "#88BAE1", "#6C9DC3"),
        new("green", "苔绿", "#437759", "#477A5C", "#3B694E", "#7FC79E", "#8CCDA8", "#6EAC88"),
        new("orange", "赭橙", "#8F6036", "#916241", "#78522F", "#E0A46B", "#E3AD7A", "#C5905E"),
        new("pink", "藕荷", "#A25060", "#A45564", "#8C4553", "#DE94A8", "#E19FB1", "#C38294"),
        new("purple", "藤紫", "#6F5A96", "#725D98", "#624F84", "#AC95DE", "#B4A0E1", "#9783C3"),
    ];

    public static AccentPreset? Find(string? key) =>
        key is null ? null : Presets.FirstOrDefault(preset => string.Equals(preset.Key, key, StringComparison.Ordinal));

    /// <summary>键是预设就按深 / 浅取对应三件套；是自定义颜色就由主色推算悬停 / 按下色。</summary>
    public static AccentColors Resolve(string key, bool light)
    {
        if (Find(key) is { } preset)
        {
            return new AccentColors(preset.PrimaryFor(light), preset.HoverFor(light), preset.PressedFor(light));
        }

        var color = Color.TryParse(key, out var parsed) ? parsed : Color.Parse(Find(FallbackKey)!.PrimaryFor(light));
        var opaque = Color.FromArgb(255, color.R, color.G, color.B);
        return new AccentColors(
            HexRgb(opaque),
            HexRgb(Blend(opaque, Colors.White, 0.16)),
            HexRgb(Blend(opaque, Colors.Black, 0.16)));
    }

    /// <summary>键是否是用户自定义的 HEX 颜色。</summary>
    public static bool IsCustom(string? key) =>
        !string.IsNullOrWhiteSpace(key) && key.TrimStart().StartsWith('#');

    /// <summary>取某个键的代表色（预设按深 / 浅取对应主色，自定义直接解析）。</summary>
    public static Color Parse(string? key, bool light = true)
    {
        if (Find(key) is { } preset) return Color.Parse(preset.PrimaryFor(light));
        if (Color.TryParse(key, out var custom)) return custom;
        return Color.Parse(Find(FallbackKey)!.PrimaryFor(light));
    }

    public static Color Blend(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return Color.FromArgb(
            (byte)Math.Round(a.A + (b.A - a.A) * t),
            (byte)Math.Round(a.R + (b.R - a.R) * t),
            (byte)Math.Round(a.G + (b.G - a.G) * t),
            (byte)Math.Round(a.B + (b.B - a.B) * t));
    }

    public static string Hex(Color color, byte? alpha = null)
    {
        var a = alpha ?? color.A;
        return $"#{a:X2}{color.R:X2}{color.G:X2}{color.B:X2}";
    }

    public static string HexRgb(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";
}
