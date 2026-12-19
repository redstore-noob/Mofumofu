using System;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 页面左上角返回按钮的可读性回归：按钮本身必须有明确的不透明底色与可见描边，
/// 不能再在 NekoUI / OreUI 任一套样式下把页面背景或壁纸直接透出来。
/// </summary>
[Trait("Category", "UI")]
public class PageHeaderBackButtonTests
{
    private static Color ColorOf(IBrush? brush) =>
        Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;

    private static void Pump(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.Measure(new Size(320, 120));
        window.Arrange(new Rect(0, 0, 320, 120));
        Dispatcher.UIThread.RunJobs();
    }

    [Fact]
    public void BackButtonHasVisibleBackgroundAndBorderInBothUiStyles()
    {
        HeadlessUi.Run(() =>
        {
            var settings = LocalSettings.Current;
            string originalStyle = settings.UiStyle;
            string originalTheme = settings.Theme;
            try
            {
                AssertBackButton("neko", "light", "#FFFFFF", "#3D0B1119", new Thickness(1));
                AssertBackButton("neko", "dark", "#1A2332", "#40FFFFFF", new Thickness(1));
                AssertBackButton("oreui", "light", "#D0D1D5", "#59595B", new Thickness(2));
                AssertBackButton("oreui", "dark", "#48494A", "#1E1E1F", new Thickness(2));
            }
            finally
            {
                settings.UiStyle = originalStyle;
                settings.Theme = originalTheme;
                ThemeManager.Apply(originalTheme, settings.AccentColor);
            }
        });
    }

    [Fact]
    public void AccountAndAgentTopBarBackButtonsUsePageBackStyleInBothUiStyles()
    {
        HeadlessUi.Run(() =>
        {
            var settings = LocalSettings.Current;
            string originalStyle = settings.UiStyle;
            string originalTheme = settings.Theme;
            string originalRoot = YamlRead.DataRoot;
            DirectoryInfo? root = null;
            try
            {
                root = Directory.CreateDirectory(Path.Combine(
                    AppContext.BaseDirectory, "test-data", "back-button-" + Guid.NewGuid().ToString("N")));
                YamlRead.DataRoot = root.FullName;

                var cases = new[]
                {
                    ("neko", "light", "#FFFFFF", "#3D0B1119", new Thickness(1), new CornerRadius(8)),
                    ("neko", "dark", "#1A2332", "#40FFFFFF", new Thickness(1), new CornerRadius(8)),
                    ("oreui", "light", "#D0D1D5", "#59595B", new Thickness(2), new CornerRadius(0)),
                    ("oreui", "dark", "#48494A", "#1E1E1F", new Thickness(2), new CornerRadius(0)),
                };

                foreach ((string uiStyle, string theme, string background, string border, Thickness thickness, CornerRadius corner) in cases)
                {
                    settings.UiStyle = uiStyle;
                    settings.Theme = theme;
                    ThemeManager.Apply(theme, "klein");

                    // 账户页与 MofuAgent 都是自绘顶栏，没有复用 PageHeader，必须同样挂上 page-back。
                    AssertNamedBackButton(new AccountView(), "AccountBackButton",
                        uiStyle, theme, background, border, thickness, corner);
                    AssertNamedBackButton(new AgentChatPage(), "AgentBackButton",
                        uiStyle, theme, background, border, thickness, corner);
                }
            }
            finally
            {
                settings.UiStyle = originalStyle;
                settings.Theme = originalTheme;
                ThemeManager.Apply(originalTheme, settings.AccentColor);
                YamlRead.DataRoot = originalRoot;
                try { root?.Delete(recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        });
    }

    private static void AssertNamedBackButton(
        Control view, string name, string uiStyle, string theme,
        string expectedBackground, string expectedBorder, Thickness expectedThickness, CornerRadius expectedCorner)
    {
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.Measure(new Size(1000, 700));
            window.Arrange(new Rect(0, 0, 1000, 700));
            Dispatcher.UIThread.RunJobs();

            Button button = window.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(candidate => candidate.Name == name)
                ?? throw new Xunit.Sdk.XunitException($"未找到返回按钮 {name}（{uiStyle}/{theme}）");

            Assert.Contains("page-back", button.Classes);
            AssertButtonSurface(button, expectedBackground, expectedBorder, expectedThickness);
            Assert.Equal(expectedCorner, button.CornerRadius);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static void AssertBackButton(
        string uiStyle, string theme, string expectedBackground, string expectedBorder, Thickness expectedThickness)
    {
        var settings = LocalSettings.Current;
        settings.UiStyle = uiStyle;
        settings.Theme = theme;
        ThemeManager.Apply(theme, "klein");

        var header = new PageHeader();
        var window = new Window { Width = 320, Height = 120, Content = header };
        window.Show();
        try
        {
            Pump(window);
            Button button = window.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(candidate => candidate.Name == "BackButton")
                ?? throw new Xunit.Sdk.XunitException($"未找到返回按钮（{uiStyle}/{theme}）");

            Assert.Contains("page-back", button.Classes);
            AssertButtonSurface(button, expectedBackground, expectedBorder, expectedThickness);
        }
        finally
        {
            window.Close();
        }
    }

    private static void AssertButtonSurface(
        Button button, string expectedBackground, string expectedBorder, Thickness expectedThickness)
    {
        Color background = ColorOf(button.Background);
        Assert.Equal(Color.Parse(expectedBackground), background);
        Assert.Equal((byte)255, background.A);
        Assert.Equal(Color.Parse(expectedBorder), ColorOf(button.BorderBrush));
        Assert.Equal(expectedThickness, button.BorderThickness);
        Assert.Equal(Color.Parse(expectedBackground), ColorOf(button.Background));
    }
}
