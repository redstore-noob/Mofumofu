using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using Mofumofu.Launcher.Views.ControlGallery;
using NekoUI.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 调试页拆出的两个控件展示窗口回归：NekoUI 与 OreUI 各自使用窗口级样式隔离，
/// 不受当前全局界面风格影响，两扇窗口可以同时打开并在全局切换风格时保持外观。
/// </summary>
[Trait("Category", "UI")]
public class ControlGalleryTests
{
    private const string NekoDarkAccent = "#3B6EF6";
    private const string OreGreen = "#3C8527";

    private static Color BrushColor(IBrush? brush) =>
        Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;

    private static void Pump(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.Measure(new Size(1080, 780));
        window.Arrange(new Rect(0, 0, 1080, 780));
        Dispatcher.UIThread.RunJobs();
    }

    private static Button FindButton(Window window, string name) =>
        window.GetVisualDescendants().OfType<Button>().FirstOrDefault(button => button.Name == name)
        ?? throw new Xunit.Sdk.XunitException($"未找到按钮 {name}");

    private static NekoCard FindCard(Window window, string name) =>
        window.GetVisualDescendants().OfType<NekoCard>().FirstOrDefault(card => card.Name == name)
        ?? throw new Xunit.Sdk.XunitException($"未找到卡片 {name}");

    private static void WithSettings(Action<string, string> run)
    {
        var settings = LocalSettings.Current;
        string originalStyle = settings.UiStyle;
        string originalTheme = settings.Theme;
        var windows = new List<Window>();
        try
        {
            run(originalStyle, originalTheme);
        }
        finally
        {
            foreach (Window window in windows)
            {
                try { window.Close(); } catch { }
            }
            settings.UiStyle = originalStyle;
            settings.Theme = originalTheme;
            ThemeManager.Apply(originalTheme, settings.AccentColor);
        }
    }

    [Fact]
    public void NekoGalleryKeepsNekoStylesWhenGlobalStyleIsOreUi()
    {
        HeadlessUi.Run(() => WithSettings((_, _) =>
        {
            var settings = LocalSettings.Current;
            settings.Theme = "dark";
            settings.UiStyle = "oreui";
            ThemeManager.Apply("dark", "klein");

            Assert.True(OreUI.Services.OreTheme.IsAttached);

            var window = ControlGalleryWindows.CreateNekoGalleryWindow(light: false);
            window.Show();
            Pump(window);
            try
            {
                Assert.Equal("NekoUI 控件展示", window.Title);

                Button primary = FindButton(window, "SamplePrimaryButton");
                CornerRadius nekoShape = Assert.IsType<CornerRadius>(window.FindResource("ShapeButton"));
                Assert.NotEqual(new CornerRadius(0), nekoShape);
                Assert.Equal(nekoShape, primary.CornerRadius);
                Assert.Equal(Color.Parse(NekoDarkAccent), BrushColor(primary.Background));

                NekoCard card = FindCard(window, "GalleryOverviewCard");
                Assert.Equal(new Thickness(1), card.BorderThickness);
                CornerRadius cardShape = Assert.IsType<CornerRadius>(window.FindResource("ShapeCard"));
                Assert.NotEqual(new CornerRadius(0), cardShape);
                Assert.Equal(cardShape, card.CornerRadius);
            }
            finally
            {
                window.Close();
            }
        }));
    }

    [Fact]
    public void OreGalleryKeepsOreStylesWhenGlobalStyleIsNeko()
    {
        HeadlessUi.Run(() => WithSettings((_, _) =>
        {
            var settings = LocalSettings.Current;
            settings.Theme = "dark";
            settings.UiStyle = "neko";
            ThemeManager.Apply("dark", "klein");

            Assert.False(OreUI.Services.OreTheme.IsAttached);

            var window = ControlGalleryWindows.CreateOreGalleryWindow(light: false);
            window.Show();
            Pump(window);
            try
            {
                Assert.Equal("OreUI 控件展示", window.Title);

                Button primary = FindButton(window, "SamplePrimaryButton");
                Assert.Equal(new CornerRadius(0), primary.CornerRadius);
                Assert.Equal(Color.Parse(OreGreen), BrushColor(primary.Background));

                NekoCard card = FindCard(window, "SampleCard");
                Assert.Equal(new CornerRadius(0), card.CornerRadius);
                Assert.Equal(new Thickness(2), card.BorderThickness);
                Assert.Equal(Color.Parse("#313233"), BrushColor(card.Background));
            }
            finally
            {
                window.Close();
            }
        }));
    }

    [Fact]
    public void BothGalleryWindowsStayIsolatedAcrossGlobalStyleSwitches()
    {
        HeadlessUi.Run(() => WithSettings((_, _) =>
        {
            var settings = LocalSettings.Current;
            settings.Theme = "dark";
            settings.UiStyle = "neko";
            ThemeManager.Apply("dark", "klein");

            var nekoWindow = ControlGalleryWindows.CreateNekoGalleryWindow(light: false);
            var oreWindow = ControlGalleryWindows.CreateOreGalleryWindow(light: false);
            nekoWindow.Show();
            oreWindow.Show();
            Pump(nekoWindow);
            Pump(oreWindow);
            try
            {
                Button nekoButton = FindButton(nekoWindow, "SamplePrimaryButton");
                Button oreButton = FindButton(oreWindow, "SamplePrimaryButton");
                CornerRadius nekoShape = Assert.IsType<CornerRadius>(nekoWindow.FindResource("ShapeButton"));

                foreach (string style in new[] { "oreui", "neko", "oreui", "neko" })
                {
                    settings.UiStyle = style;
                    ThemeManager.Apply("dark", "klein");
                    Pump(nekoWindow);
                    Pump(oreWindow);

                    Assert.True(nekoWindow.IsVisible);
                    Assert.True(oreWindow.IsVisible);
                    Assert.Equal(nekoShape, nekoButton.CornerRadius);
                    Assert.Equal(Color.Parse(NekoDarkAccent), BrushColor(nekoButton.Background));
                    Assert.Equal(new CornerRadius(0), oreButton.CornerRadius);
                    Assert.Equal(Color.Parse(OreGreen), BrushColor(oreButton.Background));
                }
            }
            finally
            {
                nekoWindow.Close();
                oreWindow.Close();
            }
        }));
    }

    [Fact]
    public void DebugViewExposesBothGalleryEntriesInsteadOfInlineNekoGallery()
    {
        HeadlessUi.Run(() => WithSettings((_, _) =>
        {
            ThemeManager.Apply("dark", "klein");

            var view = new DebugView();
            var window = new Window { Width = 1200, Height = 800, Content = view };
            window.Show();
            try
            {
                Pump(window);

                var buttons = window.GetVisualDescendants().OfType<Button>().ToList();
                Assert.Contains(buttons, button => button.Name == "OpenNekoGalleryButton");
                Assert.Contains(buttons, button => button.Name == "OpenOreGalleryButton");
                Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(),
                    text => text.Text == "NekoUI 控件调试台");
                Assert.Empty(window.GetVisualDescendants().OfType<NekoColorPicker>());
            }
            finally
            {
                window.Close();
            }
        }));
    }
}
