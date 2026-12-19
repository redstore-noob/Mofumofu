using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 文字可读性回归：白字落在浅色底上等于看不见。
///
/// 按钮主题的默认前景色是"强调色上的白字"。任何把按钮底色改成浅色
/// （字段底 / 卡片底）却没同时换前景色的样式，在浅色主题下就会
/// 变成浅色底上的白字 —— 账号浮层里的账号名就是这样消失的。
///
/// 这里直接量"文字自身前景色"和"它所在的不透明背景"的对比度，
/// 按 WCAG 的 4.5:1（普通字号）/ 3:1（大字号）判定。
/// </summary>
[Trait("Category", "UI")]
public class ContrastTests
{
    private static double Luminance(Color c)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        r = r <= 0.03928 ? r / 12.92 : Math.Pow((r + 0.055) / 1.055, 2.4);
        g = g <= 0.03928 ? g / 12.92 : Math.Pow((g + 0.055) / 1.055, 2.4);
        b = b <= 0.03928 ? b / 12.92 : Math.Pow((b + 0.055) / 1.055, 2.4);
        return 0.2126 * r + 0.7152 * g + 0.0722 * b;
    }

    private static double Contrast(Color a, Color b)
    {
        double la = Luminance(a), lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    /// <summary>往上找第一个不透明背景。</summary>
    private static Color? FindBackground(Visual v)
    {
        Visual? current = v;
        while (current != null)
        {
            Color? color = current switch
            {
                Panel { Background: SolidColorBrush brush } => brush.Color,
                Border { Background: SolidColorBrush brush } => brush.Color,
                ContentControl { Background: SolidColorBrush brush } => brush.Color,
                _ => null
            };
            if (color != null && color.Value.A > 200) return color.Value;
            current = current.GetVisualParent();
        }
        return null;
    }

    /// <summary>
    /// 找出"自身前景色接近纯白"的文字 —— 只有这类文字会真的消失在浅色底上。
    /// 图标（IconParkIcon）走自己的调色板，空内容和禁用态不参与判定。
    /// </summary>
    private static System.Collections.Generic.List<string> FindWhiteOnLight(Control root)
    {
        var problems = new System.Collections.Generic.List<string>();

        foreach (TextBlock text in root.GetVisualDescendants().OfType<TextBlock>())
        {
            string content = text.Text ?? string.Empty;
            if (string.IsNullOrWhiteSpace(content)) continue;
            if (!text.IsVisible) continue;

            Color? foreground = (text.Foreground as SolidColorBrush)?.Color;
            if (foreground == null) continue;
            if (foreground.Value.R < 240 || foreground.Value.G < 240 || foreground.Value.B < 240) continue;

            Color? background = FindBackground(text);
            if (background == null) continue;

            double ratio = Contrast(foreground.Value, background.Value);
            if (ratio < 3.0)
            {
                problems.Add($"ratio {ratio:F2} fg={foreground.Value} bg={background.Value} text='{content}'");
            }
        }

        return problems;
    }

    [Fact]
    public void AccountListPopoverRowNameIsReadable()
    {
        HeadlessUi.Run(() =>
        {
            ThemeManager.Apply("light", "klein");

            var row = new AccountRow("test", isMicrosoft: false, isDefault: true);
            var popover = new AccountListPopover(new[] { row });
            var window = new Window { Width = 340, Height = 160, Content = popover };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.Measure(new Size(340, 160));
            window.Arrange(new Rect(0, 0, 340, 160));
            Dispatcher.UIThread.RunJobs();

            var problems = FindWhiteOnLight(popover);
            Assert.True(
                problems.Count == 0,
                "账号浮层里有白字落在浅色底上（浅色主题下看不见）：" + string.Join("; ", problems));

            window.Close();
        });
    }

    [Fact]
    public void GameDirectoryPopoverTextIsReadable()
    {
        HeadlessUi.Run(() =>
        {
            ThemeManager.Apply("light", "klein");

            var primary = new GameDirectoryRow
            {
                Path = @"C:\games\a\.minecraft",
                Display = "…\\a\\.minecraft",
                CountText = "4 个实例",
                IsPrimary = true,
            };
            var extra = new GameDirectoryRow
            {
                Path = @"C:\games\b\.minecraft",
                Display = "…\\b\\.minecraft",
                CountText = "2 个实例",
            };
            var popover = new GameDirectoryPopover(new[] { primary, extra });
            var window = new Window { Width = 360, Height = 280, Content = popover };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.Measure(new Size(360, 280));
            window.Arrange(new Rect(0, 0, 360, 280));
            Dispatcher.UIThread.RunJobs();

            var problems = FindWhiteOnLight(popover);
            Assert.True(
                problems.Count == 0,
                "目录弹层里有白字落在浅色底上（浅色主题下看不见）：" + string.Join("; ", problems));

            window.Close();
        });
    }

    [Fact]
    public void MainPagesHaveNoWhiteOnLightText()
    {
        HeadlessUi.Run(() =>
        {
            foreach (string theme in new[] { "light", "dark" })
            {
                ThemeManager.Apply(theme, "klein");

                foreach (string page in new[]
                         {
                             "AccountView", "HomeView", "InstancesView", "ServersView", "SettingsView",
                             "PluginsView", "DownloadView", "MusicView", "OnlineView", "DebugView",
                         })
                {
                    Type? type = typeof(Views.AccountView).Assembly
                        .GetType("Mofumofu.Launcher.Views." + page);
                    if (type == null) continue;

                    var view = (Control)Activator.CreateInstance(type)!;
                    var window = new Window { Width = 1400, Height = 900, Content = view };
                    window.Show();
                    Dispatcher.UIThread.RunJobs();
                    window.Measure(new Size(1400, 900));
                    window.Arrange(new Rect(0, 0, 1400, 900));
                    Dispatcher.UIThread.RunJobs();

                    var problems = FindWhiteOnLight(view);
                    Assert.True(
                        problems.Count == 0,
                        $"{page}（{theme}）有白字落在浅色底上：" + string.Join("; ", problems));

                    window.Close();
                }
            }
        });
    }
}
