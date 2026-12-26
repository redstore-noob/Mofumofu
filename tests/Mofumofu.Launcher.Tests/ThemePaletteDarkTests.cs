using System;
using System.Collections.Generic;
using Avalonia.Media;
using Mofumofu.Launcher.Services;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 深色主题回归：面板曾整体偏灰蓝（#1A2332 / #0A0E15 一类），用户要求换成不再发灰蓝的色系。
/// 现在深色面板统一为暖栗炭色（espresso / roasted chestnut）：R &gt; G &gt; B，
/// 各级表面保持既有透明度层级，并且正文、次要文字与全部强调色在面板上都达到 WCAG AA。
/// </summary>
public class ThemePaletteDarkTests
{
    private static IReadOnlyDictionary<string, string[]> DarkTokens() =>
        ThemePalette.Build(light: false, ThemeAccents.Resolve(ThemeAccents.FallbackKey, light: false)).Tokens;

    private static readonly string[] DarkPanelKeys =
    [
        "NekoSurfaceBrush", "NekoBackgroundBrush", "NekoTerminalBrush",
        "NekoSidebarBrush", "NekoCardBrush", "NekoCardSolidBrush", "NekoCardSoftBrush",
        "NekoCardHoverBrush", "NekoGlassBrush", "NekoFieldBrush", "NekoFieldSoftBrush",
        "NekoFieldHoverBrush", "NekoPressBrush", "NekoControlHoverBrush", "NekoControlPressedBrush",
        "NekoStartBarBrush", "NekoTitleBarBrush", "NekoDrawerBrush", "NekoDialogBrush",
        "NekoDialogSolidBrush", "NekoOverlayBrush",
    ];

    private static double Luminance(Color c)
    {
        static double Linear(byte channel)
        {
            double v = channel / 255.0;
            return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);
    }

    private static double Contrast(string foreground, string background)
    {
        double a = Luminance(Color.Parse(foreground));
        double b = Luminance(Color.Parse(background));
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    [Fact]
    public void Dark_panel_palette_is_warm_chestnut_instead_of_blue_gray()
    {
        var tokens = DarkTokens();

        foreach (string key in DarkPanelKeys)
        {
            Assert.True(tokens.ContainsKey(key), "缺少主题令牌 " + key);
            foreach (string hex in tokens[key])
            {
                Color color = Color.Parse(hex);
                Assert.True(
                    color.R > color.G && color.G > color.B,
                    $"{key} = {hex} 应当保持暖色底调（R > G > B），不能再偏蓝灰");
            }
        }

        // 明确锁住曾经的灰蓝面板值，防止有人把旧色板整段抄回来。
        Assert.DoesNotContain("#1A2332", tokens["NekoCardSolidBrush"]);
        Assert.NotEqual("#1A2332", tokens["NekoCardSolidBrush"][0]);
        Assert.NotEqual("#0A0E15", tokens["NekoSurfaceBrush"][0]);
    }

    [Fact]
    public void Dark_panel_tokens_match_the_warm_chestnut_palette()
    {
        var tokens = DarkTokens();
        var expected = new Dictionary<string, string[]>
        {
            ["NekoTextBrush"] = ["#F4EEE7"],
            ["NekoMutedBrush"] = ["#BCAE9F"],
            ["NekoDimBrush"] = ["#AD9E90"],
            ["NekoNavIdleBrush"] = ["#BFAE9E"],
            ["NekoSurfaceBrush"] = ["#14100D"],
            ["NekoCardSolidBrush"] = ["#261E19"],
            ["NekoCardBrush"] = ["#F2261E19"],
            ["NekoCardSoftBrush"] = ["#F21D1713"],
            ["NekoCardHoverBrush"] = ["#322821"],
            ["NekoGlassBrush"] = ["#B8261E19"],
            ["NekoSidebarBrush"] = ["#D4261E19"],
            ["NekoFieldBrush"] = ["#1E1713"],
            ["NekoFieldSoftBrush"] = ["#17120F"],
            ["NekoFieldHoverBrush"] = ["#271E19"],
            ["NekoPressBrush"] = ["#2D231D"],
            ["NekoControlHoverBrush"] = ["#33271F"],
            ["NekoControlPressedBrush"] = ["#3D2F26"],
            ["NekoStartBarBrush"] = ["#E618120F"],
            ["NekoTitleBarBrush"] = ["#B318120F"],
            ["NekoDrawerBrush"] = ["#F5191310"],
            ["NekoDialogBrush"] = ["#F51B1512"],
            ["NekoDialogSolidBrush"] = ["#241D18"],
            ["NekoOverlayBrush"] = ["#6617110E"],
            ["NekoTerminalBrush"] = ["#0C0907"],
            ["NekoBackgroundBrush"] = ["#14100D", "#1B1512", "#15100E"],
        };

        foreach (var (key, colors) in expected)
        {
            Assert.Equal(colors, tokens[key]);
        }

        // HeroGlow 的透明端点必须贴回新的暖底与中间色，否则会在卡片周围漏出旧蓝灰。
        Assert.EndsWith("1B1512", tokens["NekoHeroGlowBrush"][1]);
        Assert.EndsWith("14100D", tokens["NekoHeroGlowBrush"][2]);
        Assert.StartsWith("#00", tokens["NekoHeroGlowBrush"][1]);
        Assert.StartsWith("#00", tokens["NekoHeroGlowBrush"][2]);

        // 毛玻璃 / 侧栏 / 弹层仍按原来的透明度工作，只换色相。
        Assert.Equal(0xB8, Color.Parse(tokens["NekoGlassBrush"][0]).A);
        Assert.Equal(0xD4, Color.Parse(tokens["NekoSidebarBrush"][0]).A);
        Assert.Equal(0xF2, Color.Parse(tokens["NekoCardBrush"][0]).A);
        Assert.Equal(0x66, Color.Parse(tokens["NekoOverlayBrush"][0]).A);
    }

    [Fact]
    public void Light_theme_palette_is_not_affected()
    {
        var light = ThemePalette.Build(light: true, ThemeAccents.Resolve(ThemeAccents.FallbackKey, light: true)).Tokens;

        Assert.Equal(new[] { "#FFFFFF" }, light["NekoCardSolidBrush"]);
        Assert.Equal(new[] { "#F2F5F8" }, light["NekoSurfaceBrush"]);
        Assert.Equal(new[] { "#F7FFFFFF" }, light["NekoCardBrush"]);
        Assert.Equal(new[] { "#1B2430" }, light["NekoTextBrush"]);
    }

    [Fact]
    public void Dark_text_meets_wcag_aa_on_every_panel_surface()
    {
        var tokens = DarkTokens();
        string[] foregrounds = ["NekoTextBrush", "NekoMutedBrush", "NekoDimBrush", "NekoNavIdleBrush"];
        string[] backgrounds =
        [
            "NekoSurfaceBrush", "NekoBackgroundBrush", "NekoCardSolidBrush", "NekoCardBrush",
            "NekoCardSoftBrush", "NekoCardHoverBrush", "NekoFieldBrush", "NekoFieldSoftBrush",
            "NekoFieldHoverBrush", "NekoPressBrush", "NekoControlHoverBrush", "NekoControlPressedBrush",
            "NekoDialogSolidBrush", "NekoTerminalBrush",
        ];

        foreach (string foregroundKey in foregrounds)
        {
            string foreground = tokens[foregroundKey][0];
            foreach (string backgroundKey in backgrounds)
            {
                string background = tokens[backgroundKey][0];
                double ratio = Contrast(foreground, background);
                Assert.True(ratio >= 4.5, $"{foregroundKey} ({foreground}) 在 {backgroundKey} ({background}) 上对比度仅 {ratio:F2}:1，低于 WCAG AA 4.5:1");
            }
        }
    }

    [Fact]
    public void Every_dark_accent_primary_and_its_label_remain_readable_on_warm_panels()
    {
        var dark = ThemePalette.Build(light: false, ThemeAccents.Resolve(ThemeAccents.FallbackKey, light: false));
        string card = dark.Tokens["NekoCardSolidBrush"][0];
        string surface = dark.Tokens["NekoSurfaceBrush"][0];

        foreach (AccentPreset preset in ThemeAccents.Presets)
        {
            var accent = ThemeAccents.Resolve(preset.Key, light: false);
            Assert.True(Contrast(accent.Primary, card) >= 4.5, $"强调色 {preset.Key} ({accent.Primary}) 在暖色卡片 {card} 上对比度不足");
            Assert.True(Contrast(accent.Primary, surface) >= 4.5, $"强调色 {preset.Key} ({accent.Primary}) 在暖色底 {surface} 上对比度不足");

            var tokens = ThemePalette.Build(light: false, accent).Tokens;
            string label = tokens["NekoAccentOnBrush"][0];
            Assert.True(Contrast(label, accent.Primary) >= 4.5, $"强调色 {preset.Key} 上的标签色 {label} 对比度不足");
        }
    }
}
