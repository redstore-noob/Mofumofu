using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Services;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 页面左上角返回按钮的可读性回归：按钮本身必须有明确的不透明底色与可见描边，
/// 不能再在 NekoUI / OreUI 任一套样式下把页面背景或壁纸直接透出来。
/// </summary>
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

            Assert.True(button.Classes.Contains("page-back"));
            Color background = ColorOf(button.Background);
            Assert.Equal(Color.Parse(expectedBackground), background);
            Assert.Equal((byte)255, background.A);
            Assert.Equal(Color.Parse(expectedBorder), ColorOf(button.BorderBrush));
            Assert.Equal(expectedThickness, button.BorderThickness);
            Assert.Equal(Color.Parse(expectedBackground), ColorOf(button.Background));
        }
        finally
        {
            window.Close();
        }
    }
}
