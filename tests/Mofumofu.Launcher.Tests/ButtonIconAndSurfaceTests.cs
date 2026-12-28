using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Mofumofu.Launcher.Services;
using NekoUI.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 按钮内图标跟随按钮前景色与按钮 / 搜索框底色对比度回归。
/// </summary>
[Trait("Category", "UI")]
public sealed class ButtonIconAndSurfaceTests
{
    [Fact]
    public void IconsInsideButtonsFollowButtonForegroundAcrossPaletteModes()
    {
        HeadlessUi.Run(() =>
        {
            string oldPalette = IconParkIcon.PaletteMode;
            string oldTheme = LocalSettings.Current.Theme;
            string oldAccent = LocalSettings.Current.AccentColor;
            try
            {
                ThemeManager.Apply("light", "klein");
                var accentColor = ThemeTokens.Color("NekoAccentOnBrush");
                var normalColor = Color.Parse("#123456");

                var primaryIcon = new IconParkIcon { Kind = "IconFluentDownload", Width = 20, Height = 20 };
                var normalIcon = new IconParkIcon { Kind = "IconRefresh", Width = 20, Height = 20 };
                var primary = new Button { Classes = { "primary" }, Foreground = new SolidColorBrush(accentColor), Content = primaryIcon };
                var normal = new Button { Classes = { "ghost" }, Foreground = new SolidColorBrush(normalColor), Content = normalIcon };
                var standalone = new IconParkIcon { Kind = "IconRefresh", Width = 20, Height = 20 };

                var window = new Window
                {
                    Width = 300,
                    Height = 200,
                    Content = new StackPanel { Children = { primary, normal, standalone } },
                };
                window.Show();
                Dispatcher.UIThread.RunJobs();

                MethodInfo brushesMethod = typeof(IconParkIcon).GetMethod("BrushesFor",
                    BindingFlags.NonPublic | BindingFlags.Instance)!;

                foreach (string mode in new[] { "colorful", "theme", "mono" })
                {
                    IconParkIcon.PaletteMode = mode;
                    AssertSolidRgb(brushesMethod.Invoke(primaryIcon, new object?[] { "IconFluentDownload" }), accentColor);
                    AssertSolidRgb(brushesMethod.Invoke(normalIcon, new object?[] { "IconRefresh" }), normalColor);
                }

                // 悬停 / 状态切换换 Button.Foreground 后图标颜色同步更新。
                var hoverColor = Color.Parse("#0B6E4F");
                normal.Foreground = new SolidColorBrush(hoverColor);
                AssertSolidRgb(brushesMethod.Invoke(normalIcon, new object?[] { "IconRefresh" }), hoverColor);

                // 显式指定 Foreground 优先；按钮外的独立图标仍保留多彩调色板。
                normalIcon.Foreground = new SolidColorBrush(Color.Parse("#AA2233"));
                AssertSolidRgb(brushesMethod.Invoke(normalIcon, new object?[] { "IconRefresh" }), Color.Parse("#AA2233"));
                IconParkIcon.PaletteMode = "colorful";
                var standaloneBrushes = Assert.IsAssignableFrom<IEnumerable>(
                    brushesMethod.Invoke(standalone, new object?[] { "IconRefresh" }))
                    .Cast<IBrush?>().OfType<SolidColorBrush>().Select(b => b.Color).ToList();
                Assert.Contains(Color.Parse("#3FC6C1"), standaloneBrushes);

                window.Close();
            }
            finally
            {
                IconParkIcon.PaletteMode = oldPalette;
                LocalSettings.Current.Theme = oldTheme;
                LocalSettings.Current.AccentColor = oldAccent;
                ThemeManager.Apply(oldTheme, oldAccent);
            }
        });
    }

    [Fact]
    public void GhostAndIconButtonsAndSearchInputsHaveVisibleHighContrastSurfaces()
    {
        HeadlessUi.Run(() =>
        {
            string oldStyle = LocalSettings.Current.UiStyle;
            string oldTheme = LocalSettings.Current.Theme;
            string oldAccent = LocalSettings.Current.AccentColor;
            try
            {
            foreach ((string style, string theme, string accent) in new[]
                     {
                         ("neko", "dark", "klein"), ("neko", "light", "klein"), ("neko", "light", "#D9B84E"),
                         ("oreui", "dark", "klein"), ("oreui", "light", "klein"),
                     })
            {
                LocalSettings.Current.UiStyle = style;
                ThemeManager.Apply(theme, accent);

                var ghost = new Button { Classes = { "ghost" }, Content = "刷新" };
                var icon = new Button { Classes = { "icon" }, Content = new IconParkIcon { Kind = "IconRefresh" } };
                var search = new TextBox { Classes = { "search" }, Width = 200 };
                var window = new Window
                {
                    Width = 420,
                    Height = 160,
                    Content = new StackPanel { Spacing = 8, Children = { ghost, icon, search } },
                };
                window.Show();
                Dispatcher.UIThread.RunJobs();

                AssertReadableButton(ghost);
                AssertReadableButton(icon);
                Assert.True(ghost.Background is ISolidColorBrush { Color.A: > 200 });
                Assert.True(icon.Background is ISolidColorBrush { Color.A: > 200 });
                Assert.True(search.Background is ISolidColorBrush { Color.A: > 200 });
                Assert.True(search.BorderThickness.Top >= 1);

                ghost.Transitions = null;
                ((Avalonia.Controls.IPseudoClasses)ghost.Classes).Set(":pointerover", true);
                Dispatcher.UIThread.RunJobs();
                AssertReadableButton(ghost);

                window.Close();
            }
            }
            finally
            {
                LocalSettings.Current.UiStyle = oldStyle;
                LocalSettings.Current.Theme = oldTheme;
                LocalSettings.Current.AccentColor = oldAccent;
                ThemeManager.Apply(oldTheme, oldAccent);
            }
        });
    }

    private static void AssertSolidRgb(object? value, Color expected)
    {
        var brushes = Assert.IsAssignableFrom<IEnumerable>(value).Cast<IBrush?>().Where(b => b is not null).ToList();
        Assert.NotEmpty(brushes);
        foreach (var brush in brushes)
        {
            var solid = Assert.IsType<SolidColorBrush>(brush);
            Assert.Equal(expected.R, solid.Color.R);
            Assert.Equal(expected.G, solid.Color.G);
            Assert.Equal(expected.B, solid.Color.B);
        }
    }

    private static void AssertReadableButton(Button button)
    {
        Assert.True(button.Background is ISolidColorBrush { Color.A: > 200 },
            "按钮应有可读实色底，实际 Background=" + button.Background);
        var fg = Assert.IsAssignableFrom<ISolidColorBrush>(button.Foreground).Color;
        var bg = Assert.IsAssignableFrom<ISolidColorBrush>(button.Background).Color;
        double ratio = Contrast(fg, bg);
        Assert.True(ratio >= 4.5, $"按钮对比度 {ratio:F2} 不足（fg={fg}, bg={bg}）");
    }

    private static double Contrast(Color a, Color b)
    {
        static double L(Color c)
        {
            static double F(byte v)
            {
                double x = v / 255.0;
                return x <= 0.04045 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4);
            }
            return 0.2126 * F(c.R) + 0.7152 * F(c.G) + 0.0722 * F(c.B);
        }
        double la = L(a), lb = L(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }
}
