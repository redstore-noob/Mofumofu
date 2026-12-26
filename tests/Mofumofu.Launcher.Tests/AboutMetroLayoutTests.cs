using System;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using Xunit;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 关于页 Mofu Metro 色块看板的布局回归：
/// 1) 大色块磁贴必须共享边完全贴合（0 间距 / 0 圆角 / 0 描边），重排后的马赛克行带与列带在 NekoUI / OreUI、深 / 浅色下都成立；
/// 2) 磁贴里的文字必须完整落在自己的色块内，不出现纵向裁切、横向裁切或超出看板；
/// 3) 较长的英文 / 德文文案在窄窗口下只换行，不裁切。
/// </summary>
[Collection("AgentSettings")]
[Trait("Category", "UI")]
public sealed class AboutMetroLayoutTests
{
    private sealed class Env : IDisposable
    {
        private readonly string _root = Path.Combine(AppContext.BaseDirectory, "test-data", "about-metro-" + Guid.NewGuid().ToString("N"));
        private readonly string _oldRoot = YamlRead.DataRoot;
        private readonly string _oldStyle;
        private readonly string _oldTheme;
        private readonly string _oldLanguage;
        private readonly int _oldTab;
        private readonly bool _oldSuppress = LocalSettings.SuppressPersistence;
        private readonly bool _oldAnimations = UiAnimations.Enabled;

        public Env()
        {
            LocalSettings settings = LocalSettings.Current;
            _oldStyle = settings.UiStyle;
            _oldTheme = settings.Theme;
            _oldLanguage = settings.Language;
            _oldTab = settings.SettingsActiveTab;
            Directory.CreateDirectory(_root);
            YamlRead.DataRoot = _root;
            LocalSettings.SuppressPersistence = true;
            UiAnimations.Enabled = false;
            settings.SettingsActiveTab = 0;
            L.Initialize();
            L.SetLanguage("zh-CN");
        }

        public void Dispose()
        {
            LocalSettings settings = LocalSettings.Current;
            settings.UiStyle = _oldStyle;
            settings.Theme = _oldTheme;
            settings.SettingsActiveTab = _oldTab;
            LocalSettings.SuppressPersistence = _oldSuppress;
            UiAnimations.Enabled = _oldAnimations;
            L.SetLanguage(_oldLanguage);
            ThemeManager.Apply(_oldTheme, settings.AccentColor);
            YamlRead.DataRoot = _oldRoot;
            try
            {
                if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact]
    public void AboutMetro_TilesMeetWithoutGaps_AndTextStaysInsideBlocks_InBothDesignsAndThemes()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            foreach (string style in new[] { "neko", "oreui" })
            {
                foreach (string theme in new[] { "dark", "light" })
                {
                    foreach ((double width, double height) in new[] { (1400d, 900d), (1100d, 720d) })
                    {
                        string ctx = style + "/" + theme + "/" + width + "x" + height;
                        Window window = Open(style, theme, "zh-CN", width, height, out SettingsView view);
                        try
                        {
                            var panel = view.GetVisualDescendants().OfType<StackPanel>().First(p => p.Name == "AboutPanel");
                            Assert.True(panel.IsVisible, ctx + " AboutPanel 应可见");

                            Border Tile(string cls) => panel.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains(cls));
                            Border[] stats = panel.GetVisualDescendants().OfType<Border>()
                                .Where(b => b.Classes.Contains("metro-stat"))
                                .OrderBy(b => RectOf(b, window).X).ToArray();
                            Assert.Equal(4, stats.Length);
                            Button[] links = panel.GetVisualDescendants().OfType<Button>()
                                .Where(b => b.Classes.Contains("metro-link"))
                                .OrderBy(b => RectOf(b, window).Y).ThenBy(b => RectOf(b, window).X).ToArray();
                            Assert.Equal(4, links.Length);
                            Button[] actions = panel.GetVisualDescendants().OfType<Button>()
                                .Where(b => b.Classes.Contains("metro-action"))
                                .OrderBy(b => RectOf(b, window).X).ToArray();
                            Assert.Equal(2, actions.Length);

                            Border brand = Tile("metro-brand");
                            Border update = Tile("metro-update");
                            Border prefs = Tile("metro-prefs");
                            Border footer = Tile("metro-footer");

                            Rect root = RectOf(panel, window);
                            Rect R(Control c) => RectOf(c, window);

                            // Metro 基本约束：全部磁贴 0 圆角、0 描边；NekoUI 旧的玻璃英雄区类必须消失。
                            foreach (Control tile in stats.Cast<Control>()
                                         .Concat(new Control[] { brand, update, prefs, footer })
                                         .Concat(links).Concat(actions))
                            {
                                (CornerRadius radius, Thickness border) = tile switch
                                {
                                    Border borderTile => (borderTile.CornerRadius, borderTile.BorderThickness),
                                    Button buttonTile => (buttonTile.CornerRadius, buttonTile.BorderThickness),
                                    _ => (new CornerRadius(-1), new Thickness(-1)),
                                };
                                Assert.Equal(new CornerRadius(0), radius);
                                Assert.Equal(new Thickness(0), border);
                                Rect r = R(tile);
                                Assert.True(r.X >= root.X - 0.75 && r.Y >= root.Y - 0.75
                                            && r.Right <= root.Right + 0.75 && r.Bottom <= root.Bottom + 0.75,
                                    ctx + " 磁贴超出看板边界");
                            }
                            Assert.DoesNotContain(panel.GetVisualDescendants().OfType<Border>(), b => b.Classes.Contains("about-hero"));

                            // 相邻磁贴共享边完全贴合：间隙或错位都按失败处理。
                            void Below(string what, Control top, Control bottom)
                            {
                                Rect a = R(top);
                                Rect b = R(bottom);
                                Assert.True(Math.Abs(a.Bottom - b.Top) <= 0.75,
                                    ctx + " " + what + "：上下未贴合（上底 " + a.Bottom.ToString("0.##") + "，下顶 " + b.Top.ToString("0.##") + "）");
                            }
                            void RightOf(string what, Control left, Control right)
                            {
                                Rect a = R(left);
                                Rect b = R(right);
                                Assert.True(Math.Abs(a.Right - b.Left) <= 0.75,
                                    ctx + " " + what + "：左右未贴合（左缘 " + a.Right.ToString("0.##") + "，右缘 " + b.Left.ToString("0.##") + "）");
                                Assert.True(Math.Abs(a.Top - b.Top) <= 0.75 && Math.Abs(a.Bottom - b.Bottom) <= 0.75,
                                    ctx + " " + what + "：同一行磁贴上下边未对齐");
                            }
                            void SameRow(string what, params Control[] row)
                            {
                                for (int i = 0; i + 1 < row.Length; i++) RightOf(what + " " + (i + 1) + "→" + (i + 2), row[i], row[i + 1]);
                            }

                            // 第一带：品牌主色块 | 更新色块
                            RightOf("品牌→更新", brand, update);
                            // 第二带：四张运行环境色块
                            SameRow("运行环境", stats.Cast<Control>().ToArray());
                            Below("品牌→运行环境", brand, stats[0]);
                            // 第三带：2×2 社区链接（按视觉顺序：主页、宣传页、群、许可）+ 跨两行的设置磁贴
                            RightOf("主页→宣传页", links[0], links[1]);
                            RightOf("群→许可", links[2], links[3]);
                            Below("主页→群", links[0], links[2]);
                            Below("宣传页→许可", links[1], links[3]);
                            Below("运行环境→链接", stats[0], links[0]);
                            Rect p = R(prefs);
                            Assert.True(Math.Abs(p.Left - R(links[1]).Right) <= 0.75, ctx + " 设置磁贴应紧贴链接区右侧");
                            Assert.True(Math.Abs(p.Right - R(stats[3]).Right) <= 0.75, ctx + " 设置磁贴应与看板右缘齐平");
                            Assert.True(Math.Abs(p.Top - R(links[0]).Top) <= 0.75 && Math.Abs(p.Bottom - R(links[2]).Bottom) <= 0.75,
                                ctx + " 设置磁贴应跨满两行链接");
                            Below("运行环境→设置磁贴", stats[3], prefs);
                            // 第四带：清除日志 | 重置设置
                            SameRow("维护操作", actions.Cast<Control>().ToArray());
                            Below("链接→清除日志", links[2], actions[0]);
                            Below("设置磁贴→重置设置", prefs, actions[1]);
                            // 底部版权条铺满整行，紧贴第四带下缘
                            Below("维护操作→版权条", actions[0], footer);
                            Rect f = R(footer);
                            Assert.True(Math.Abs(f.Left - root.Left) <= 0.75 && Math.Abs(f.Right - root.Right) <= 0.75,
                                ctx + " 版权条应铺满整行");

                            // 色块内文字：纵向行高不超过 TextBlock 实际高度，单行文本不横向裁切。
                            foreach (TextBlock tb in panel.GetVisualDescendants().OfType<TextBlock>())
                            {
                                if (string.IsNullOrEmpty(tb.Text) || !tb.IsVisible || tb.TextLayout is not { } layout) continue;
                                if (!IsOwnAboutText(tb)) continue;
                                Assert.True(tb.Bounds.Height + 0.75 >= layout.Height,
                                    ctx + " 文字纵向裁切：" + tb.Text + "（高 " + tb.Bounds.Height.ToString("0.##") + " < 行高 " + layout.Height.ToString("0.##") + "）");
                                if (tb.TextWrapping == TextWrapping.NoWrap)
                                {
                                    Assert.True(tb.Bounds.Width + 0.75 >= layout.Width,
                                        ctx + " 文字横向裁切：" + tb.Text + "（宽 " + tb.Bounds.Width.ToString("0.##") + " < 文本 " + layout.Width.ToString("0.##") + "）");
                                }
                            }
                        }
                        finally
                        {
                            window.Close();
                            Dispatcher.UIThread.RunJobs();
                        }
                    }
                }
            }
        });
    }

    [Fact]
    public void AboutMetro_LongEnglishAndGermanCopy_WrapsInsteadOfClipping_AtNarrowWidth()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            foreach (string style in new[] { "neko", "oreui" })
            {
                foreach (string locale in new[] { "en-US", "de-DE" })
                {
                    string ctx = style + "/" + locale;
                    Window window = Open(style, "dark", locale, 1100, 720, out SettingsView view);
                    try
                    {
                        var panel = view.GetVisualDescendants().OfType<StackPanel>().First(p => p.Name == "AboutPanel");
                        Rect root = RectOf(panel, window);
                        foreach (TextBlock tb in panel.GetVisualDescendants().OfType<TextBlock>())
                        {
                            if (string.IsNullOrEmpty(tb.Text) || !tb.IsVisible || tb.TextLayout is not { } layout) continue;
                            if (!IsOwnAboutText(tb)) continue;
                            Rect r = RectOf(tb, window);
                            Assert.True(tb.Bounds.Height + 0.75 >= layout.Height,
                                ctx + " 文字纵向裁切：" + tb.Text + "（高 " + tb.Bounds.Height.ToString("0.##") + " < 行高 " + layout.Height.ToString("0.##") + "）");
                            if (tb.TextWrapping == TextWrapping.NoWrap)
                            {
                                Assert.True(tb.Bounds.Width + 0.75 >= layout.Width,
                                    ctx + " 文字横向裁切：" + tb.Text + "（宽 " + tb.Bounds.Width.ToString("0.##") + " < 文本 " + layout.Width.ToString("0.##") + "）");
                            }
                            Assert.True(r.X >= root.X - 0.75 && r.Right <= root.Right + 0.75,
                                ctx + " 文字横向溢出看板：" + tb.Text);
                        }
                    }
                    finally
                    {
                        window.Close();
                        Dispatcher.UIThread.RunJobs();
                    }
                }
            }
        });
    }

    private static bool IsOwnAboutText(TextBlock tb)
        => !string.IsNullOrEmpty(tb.Name)
           || tb.Classes.Any(c => c.StartsWith("metro-", StringComparison.Ordinal));

    private static Window Open(string style, string theme, string language, double width, double height, out SettingsView view)
    {
        LocalSettings settings = LocalSettings.Current;
        settings.UiStyle = style;
        settings.Theme = theme;
        L.SetLanguage(language);
        ThemeManager.Apply(theme, settings.AccentColor);
        Dispatcher.UIThread.RunJobs();

        var window = new Window { Width = width, Height = height };
        view = new SettingsView();
        window.Content = view;
        window.Show();
        Pump(window, width, height);
        view.ShowAboutTab();
        Dispatcher.UIThread.RunJobs();
        Pump(window, width, height);
        return window;
    }

    private static void Pump(Window window, double width, double height)
    {
        for (int i = 0; i < 3; i++)
        {
            window.Width = width;
            window.Height = height;
            window.Measure(new Size(width, height));
            window.Arrange(new Rect(0, 0, width, height));
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static Rect RectOf(Control control, Window window)
    {
        Point? origin = control.TranslatePoint(new Point(0, 0), window);
        Assert.True(origin.HasValue, "控件尚未挂接到窗口视觉树");
        return new Rect(origin!.Value, control.Bounds.Size);
    }
}
