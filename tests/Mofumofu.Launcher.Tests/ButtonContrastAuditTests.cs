using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Wallpaper;
using NekoUI.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 跨主题 / 强调色 / 按钮状态的文字与图标真实背景对比度审计：
/// 防止「按钮默认白字前景忘覆盖」「图标底托浅色背景配白图标」「浅黄强调色当悬停字色」等白底白字/白底白图标回归。
/// </summary>
[Trait("Category", "UI")]
public sealed class ButtonContrastAuditTests
{
    private static readonly string[] ButtonSpecs =
    [
        "neko-row", "neko-row featured", "neko-action", "neko-action danger",
        "ghost", "icon", "primary", "nav", "side-nav", "pill", "round", "tile", "page-back",
    ];

    [Fact]
    public void AccentTextTokenHasStrongContrastOnAllSurfacesForAllPresetsAndCustomAccents()
    {
        foreach (string accentKey in AllAccentKeys())
        {
            foreach (bool light in new[] { false, true })
            {
                var accent = ThemeAccents.Resolve(accentKey, light);
                var palette = ThemePalette.Build(light, accent);
                var ink = Color.Parse(palette.Tokens["NekoAccentTextBrush"][0]);
                foreach (string surfaceKey in new[] { "NekoCardSolidBrush", "NekoSurfaceBrush", "NekoButtonBrush", "NekoAccentSoftBrush", "NekoAccentSoftHoverBrush" })
                {
                    var bg = Color.Parse(palette.Tokens[surfaceKey][0]);
                    double ratio = Contrast(ink, bg);
                    Assert.True(ratio >= 4.5,
                        $"accent={accentKey} light={light} 的 NekoAccentTextBrush ({ink}) 在 {surfaceKey} ({bg}) 上对比度仅 {ratio:F2}");
                }
            }
        }
    }

    [Fact]
    public void ButtonIconsAndLabelsStayReadableAcrossThemesAccentsAndStates()
    {
        HeadlessUi.Run(() =>
        {
            string oldStyle = LocalSettings.Current.UiStyle;
            string oldTheme = LocalSettings.Current.Theme;
            string oldAccent = LocalSettings.Current.AccentColor;
            string oldPalette = IconParkIcon.PaletteMode;
            string oldForced = IconParkIcon.ForcedPaletteMode ?? string.Empty;

            var failures = new List<string>();
            try
            {
                IconParkIcon.PaletteMode = "colorful";
                IconParkIcon.ForcedPaletteMode = null;

                foreach ((string style, string theme, string accentKey) in Matrix())
                {
                    LocalSettings.Current.UiStyle = style;
                    ThemeManager.Apply(theme, accentKey);

                    foreach (string spec in ButtonSpecs)
                    {
                        foreach (string state in new[] { "idle", ":pointerover", ":pressed", ".active:pointerover" })
                        {
                            foreach (bool withChip in new[] { false, true })
                            {
                                ProbeButton(spec, state, withChip, failures,
                                $"{style}/{theme}/{accentKey}/{spec}/{state}/chip={withChip}");
                            }
                        }
                    }

                    // 额外测试 nav.active 等显式带 active class 组合
                    foreach (string activeClass in new[] { "nav active", "side-nav active", "pill active" })
                    {
                        ProbeButton(activeClass, ":pointerover", true, failures, $"{style}/{theme}/{accentKey}/{activeClass}");
                    }
                }
            }
            finally
            {
                IconParkIcon.PaletteMode = oldPalette;
                IconParkIcon.ForcedPaletteMode = string.IsNullOrWhiteSpace(oldForced) ? null : oldForced;
                LocalSettings.Current.UiStyle = oldStyle;
                LocalSettings.Current.Theme = oldTheme;
                LocalSettings.Current.AccentColor = oldAccent;
                ThemeManager.Apply(oldTheme, oldAccent);
            }

            Assert.True(failures.Count == 0,
                $"按钮文字/图标对比度不达标 ({failures.Count} 处，最多列前 40 处)：\n" + string.Join("\n", failures.Take(40)));
        });
    }

    [Fact]
    public void RealStartMenuRowsAreReadableOverLightAndDarkWallpapers()
    {
        HeadlessUi.Run(() =>
        {
            string oldRoot = YamlRead.DataRoot;
            string oldLang = Localization.Localization.CurrentLanguage;
            var s = LocalSettings.Current;
            string oldStyle = s.UiStyle, oldTheme = s.Theme, oldAccent = s.AccentColor;
            bool oldWp = WallpaperService.Instance.Settings.Enabled;
            string dir = System.IO.Path.Combine(AppContext.BaseDirectory, "test-data", "menu-contrast-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(dir);

            var failures = new List<string>();
            MainWindow? window = null;
            try
            {
                YamlRead.DataRoot = dir;
                Localization.Localization.Initialize();
                Localization.Localization.SetLanguage("zh-CN");
                WallpaperService.Instance.Settings.Enabled = false;
                s.UiAnimations = false; UiAnimations.Enabled = false;
                s.StartMenuFullscreen = false; s.StartBarMerged = false;

                foreach ((string theme, string accent) in new[] { ("light", "klein"), ("light", "#D9B84E"), ("dark", "klein"), ("dark", "#D9B84E") })
                {
                    s.UiStyle = "neko";
                    ThemeManager.Apply(theme, accent);
                    window = new MainWindow { AnimationsEnabled = false, Width = 1200, Height = 850 };
                    window.Show();
                    // 模拟明亮动漫壁纸底色放在窗口底层衬托
                    window.Background = new SolidColorBrush(theme == "light" ? Color.Parse("#F5F3EE") : Color.Parse("#1A1614"));
                    Pump(window);
                    window.FindControl<Button>("StartButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    Pump(window);

                    var panel = window.FindControl<StackPanel>("StartMenuPanel")!;
                    foreach (TextBlock text in panel.GetVisualDescendants().OfType<TextBlock>())
                    {
                        if (!text.IsVisible || string.IsNullOrWhiteSpace(text.Text)) continue;
                        // 只看自身与祖先都可见的文本
                        if (!IsEffectivelyVisible(text)) continue;
                        if (text.Foreground is ISolidColorBrush { Color.A: > 200 } fg)
                        {
                            Color bg = EffectiveBackgroundOf(text);
                            double r = Contrast(fg.Color, bg);
                            if (r < 4.2)
                                failures.Add($"开始菜单文字 '{text.Text}' ({theme}/{accent}) 对比度 {r:F2} fg={fg.Color} bg={bg}");
                        }
                    }

                    foreach (IconParkIcon icon in panel.GetVisualDescendants().OfType<IconParkIcon>())
                    {
                        if (!IsEffectivelyVisible(icon)) continue;
                        if (!IsInsideButton(icon)) continue;
                        double r = IconContrastOnLocalBackground(icon);
                        if (r < 4.5)
                            failures.Add($"开始菜单按钮图标 {icon.Kind} ({theme}/{accent}) 对比度 {r:F2}");
                    }

                    window.Close();
                    window = null;
                    PumpJobs();
                }
            }
            finally
            {
                if (window is not null) { try { window.Close(); } catch { } }
                WallpaperService.Instance.Settings.Enabled = oldWp;
                s.UiStyle = oldStyle; s.Theme = oldTheme; s.AccentColor = oldAccent;
                s.UiAnimations = true;
                Localization.Localization.SetLanguage(oldLang);
                YamlRead.DataRoot = oldRoot;
                try { System.IO.Directory.Delete(dir, true); } catch { }
            }

            Assert.True(failures.Count == 0, string.Join("\n", failures));
        });
    }

    private static string[] AllAccentKeys()
    {
        var list = ThemeAccents.Presets.Select(p => p.Key).ToList();
        list.AddRange(new[] { "#D9B84E", "#EEF2FF", "#222222", "#FF00AA" });
        return list.ToArray();
    }

    private static IEnumerable<(string Style, string Theme, string Accent)> Matrix()
    {
        foreach (string style in new[] { "neko", "oreui" })
        {
            foreach (string theme in new[] { "dark", "light" })
            {
                string[] accents = style == "oreui"
                    ? new[] { "klein", "#D9B84E", "#EEF2FF" }
                    : ThemeAccents.Presets.Select(p => p.Key).Concat(new[] { "#D9B84E", "#EEF2FF", "#222222" }).ToArray();
                foreach (string accent in accents) yield return (style, theme, accent);
            }
        }
    }

    private static void ProbeButton(string classes, string state, bool withChip, List<string> failures, string context)
    {
        var button = new Button { Content = "标签" };
        foreach (string c in classes.Split(' ', StringSplitOptions.RemoveEmptyEntries)) button.Classes.Add(c);
        if (state.Contains("active") && !button.Classes.Contains("active")) button.Classes.Add("active");

        var icon = new IconParkIcon { Kind = "IconFluentDownload", Width = 16, Height = 16 };
        Control iconContent = icon;
        if (withChip)
        {
            // 模拟菜单 / 侧栏图标底托：自定义几种常见底托色
            var border = new Border { Background = BrushRes("NekoFieldBrush"), Child = icon, Width = 26, Height = 26 };
            iconContent = border;
        }

        var text = new TextBlock { Text = "标签", FontSize = 13 };
        var stack = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8 };
        stack.Children.Add(iconContent);
        stack.Children.Add(text);
        button.Content = stack;

        var hostBg = new Border
        {
            Width = 220,
            Height = 90,
            Background = BrushRes("NekoCardSolidBrush"),
            Child = button,
            Padding = new Thickness(10),
        };
        var window = new Window { Width = 260, Height = 120, Content = hostBg, Background = BrushRes("NekoCardSolidBrush") };
        window.Show();
        PumpJobs();

        if (state.Contains(":pointerover")) ((IPseudoClasses)button.Classes).Set(":pointerover", true);
        if (state.Contains(":pressed")) ((IPseudoClasses)button.Classes).Set(":pressed", true);
        PumpJobs();

        if (IsEffectivelyVisible(icon))
        {
            double ir = IconContrastOnLocalBackground(icon);
            if (ir < 4.45)
                failures.Add($"[图标 {ir:F2}] {context} kind={icon.Kind} bg={EffectiveBackgroundOf(icon)}");
        }

        double tr = 99;
        if (text.Foreground is ISolidColorBrush fgSolid && IsEffectivelyVisible(text))
        {
            Color bg = EffectiveBackgroundOf(text);
            tr = Contrast(fgSolid.Color, bg);
            if (tr < 4.45)
            {
                var appBrush = Application.Current is { } app && app.TryFindResource("NekoAccentTextBrush", out object? rb) && rb is ISolidColorBrush sc ? sc.Color.ToString() : "?";
                failures.Add($"[文字 {tr:F2}] {context} fg={fgSolid.Color} bg={bg} btnFg={button.Foreground} appAccentText={appBrush}");
            }
        }

        window.Close();
        PumpJobs();
    }

    private static IBrush BrushRes(string key) =>
        Application.Current!.TryFindResource(key, out object? v) && v is IBrush b ? b : new SolidColorBrush(Colors.Magenta);

    private static bool IsInsideButton(Visual v) =>
        v.GetVisualAncestors().Any(a => a is Button or ToggleButton);

    private static bool IsEffectivelyVisible(Visual v)
    {
        if (!v.IsVisible) return false;
        for (Visual? anc = v.GetVisualParent(); anc is not null; anc = anc.GetVisualParent())
            if (!anc.IsVisible) return false;
        return true;
    }

    private static double IconContrastOnLocalBackground(IconParkIcon icon)
    {
        var m = typeof(IconParkIcon).GetMethod("BrushesFor", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var arr = (IEnumerable<IBrush?>)m.Invoke(icon, new object[] { icon.Kind ?? "IconDownload" })!;
        // 取不透明度最高的主色画刷（描边主色），保证轮廓可读
        var strongest = arr.Where(b => b is ISolidColorBrush).Cast<ISolidColorBrush>().OrderByDescending(b => b.Color.A).FirstOrDefault();
        if (strongest is null) return 99;
        Color iconColor = CompositeOver(strongest.Color, EffectiveBackgroundOf(icon));
        return Contrast(iconColor, EffectiveBackgroundOf(icon));
    }

    private static Color EffectiveBackgroundOf(Visual v)
    {
        var layers = new List<Color>();
        for (Visual? cur = v; cur is not null; cur = cur.GetVisualParent())
        {
            IBrush? b = cur switch
            {
                Border border => border.Background,
                Button btn => btn.Background,
                ContentPresenter cp => cp.Background,
                ContentControl cc => cc.Background,
                Panel p => p.Background,
                _ => null,
            };
            if (b is ISolidColorBrush s && s.Color.A > 0) layers.Add(s.Color);
        }

        Color bg = Colors.White;
        for (int i = layers.Count - 1; i >= 0; i--) bg = CompositeOver(layers[i], bg);
        return bg;
    }

    private static Color CompositeOver(Color layer, Color under)
    {
        if (layer.A == 255) return layer;
        double a = layer.A / 255.0;
        double inv = 1 - a;
        return Color.FromArgb(255,
            (byte)Math.Clamp(Math.Round(layer.R * a + under.R * inv), 0, 255),
            (byte)Math.Clamp(Math.Round(layer.G * a + under.G * inv), 0, 255),
            (byte)Math.Clamp(Math.Round(layer.B * a + under.B * inv), 0, 255));
    }

    private static double Luminance(Color c)
    {
        static double F(byte v)
        {
            double x = v / 255.0;
            return x <= 0.04045 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * F(c.R) + 0.7152 * F(c.G) + 0.0722 * F(c.B);
    }

    private static double Contrast(Color a, Color b)
    {
        double la = Luminance(a), lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static void PumpJobs() => Dispatcher.UIThread.RunJobs();

    private static void Pump(Window w)
    {
        Dispatcher.UIThread.RunJobs();
        w.Measure(new Size(w.Width, w.Height));
        w.Arrange(new Rect(0, 0, w.Width, w.Height));
        Dispatcher.UIThread.RunJobs();
    }
}
