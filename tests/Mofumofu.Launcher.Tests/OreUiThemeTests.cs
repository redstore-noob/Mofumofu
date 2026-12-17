using System;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Services;
using NekoUI.Controls;
using OreUI.Services;
using Xunit;

namespace Mofumofu.Launcher.Tests;

public class OreUiThemeTests
{
    private const string OreGreen = "#3C8527";

    [Fact]
    public void OreUiStyleAppliesOfficialPaletteAndSquareButton()
    {
        HeadlessUi.Run(() =>
        {
            var settings = LocalSettings.Current;
            string originalStyle = settings.UiStyle;
            string originalTheme = settings.Theme;
            try
            {
                settings.Theme = "dark";
                settings.UiStyle = "oreui";
                ThemeManager.Apply("dark", "klein");

                Assert.True(OreTheme.IsAttached);
                Assert.False(ThemeManager.IsLight);
                Assert.Equal(ThemeVariant.Dark, Application.Current!.RequestedThemeVariant);

                var accent = Assert.IsType<SolidColorBrush>(Application.Current!.FindResource("NekoAccentBrush"));
                Assert.Equal(Color.Parse(OreGreen), accent.Color);
                var oreAccent = Assert.IsType<SolidColorBrush>(Application.Current!.FindResource("OreAccentBrush"));
                Assert.Equal(Color.Parse(OreGreen), oreAccent.Color);

                var button = new Button { Content = "Play" };
                var window = new Window { Width = 240, Height = 120, Content = button };
                window.Show();
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(new CornerRadius(0), button.CornerRadius);
                Assert.Equal(new Thickness(2), button.BorderThickness);
                Assert.IsType<SolidColorBrush>(button.Background);
                var chrome = button.GetVisualDescendants().OfType<Border>()
                    .FirstOrDefault(border => border.Name == "PART_Chrome");
                Assert.NotNull(chrome);
                Assert.Equal(new CornerRadius(0), chrome!.CornerRadius);

                window.Close();
            }
            finally
            {
                settings.Theme = originalTheme;
                settings.UiStyle = originalStyle;
                ThemeManager.Apply(originalTheme, LocalSettings.Current.AccentColor);
            }
        });
    }

    [Fact]
    public void OreUiStyleRendersFrame()
    {
        HeadlessUi.Run(() =>
        {
            var settings = LocalSettings.Current;
            string originalStyle = settings.UiStyle;
            string originalTheme = settings.Theme;
            try
            {
                settings.Theme = "dark";
                settings.UiStyle = "oreui";
                ThemeManager.Apply("dark", "klein");

                var root = new StackPanel { Margin = new Thickness(16), Spacing = 10 };
                root.Children.Add(new TextBlock { Text = "Mofumofu · OreUI", FontSize = 20 });
                root.Children.Add(new Button { Content = "Play", Classes = { "primary" } });
                root.Children.Add(new Button { Content = "Secondary" });
                root.Children.Add(new TextBox { PlaceholderText = "Player name" });
                root.Children.Add(new ComboBox
                {
                    ItemsSource = new[] { "English (US)", "简体中文", "日本語" },
                    SelectedIndex = 0,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                });
                root.Children.Add(new Slider
                {
                    Minimum = 0,
                    Maximum = 100,
                    Value = 60,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                });
                root.Children.Add(new CheckBox { Content = "Fullscreen" });
                root.Children.Add(new CheckBox { Content = "Auto login", IsChecked = true });
                root.Children.Add(new ToggleSwitch { IsChecked = true });
                root.Children.Add(new RadioButton { Content = "Survival", IsChecked = true });
                root.Children.Add(new RadioButton { Content = "Creative" });
                root.Children.Add(new ProgressBar { Minimum = 0, Maximum = 100, Value = 35 });
                var scrollContent = new StackPanel { Spacing = 6 };
                for (int i = 0; i < 12; i++)
                {
                    scrollContent.Children.Add(new TextBlock { Text = $"Row {i + 1}" });
                }
                root.Children.Add(new ScrollViewer
                {
                    Height = 70,
                    AllowAutoHide = false,
                    Content = scrollContent,
                });

                var window = new Window
                {
                    Width = 420,
                    Height = 640,
                    Background = new SolidColorBrush(Color.Parse("#1E1E1F")),
                    Content = root,
                };
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                string outPath = Path.Combine(AppContext.BaseDirectory, "oreui-sample.png");
                frame!.Save(outPath);
                Assert.True(File.Exists(outPath));

                window.Close();
            }
            finally
            {
                settings.Theme = originalTheme;
                settings.UiStyle = originalStyle;
                ThemeManager.Apply(originalTheme, LocalSettings.Current.AccentColor);
            }
        });
    }

    [Fact]
    public void SwitchingBackToNekoRestoresPalette()
    {
        HeadlessUi.Run(() =>
        {
            var settings = LocalSettings.Current;
            string originalStyle = settings.UiStyle;
            string originalTheme = settings.Theme;
            try
            {
                settings.UiStyle = "oreui";
                ThemeManager.Apply("dark", "klein");
                Assert.True(OreTheme.IsAttached);

                settings.UiStyle = "neko";
                ThemeManager.Apply("dark", "klein");
                Assert.False(OreTheme.IsAttached);

                var accent = Assert.IsType<SolidColorBrush>(Application.Current!.FindResource("NekoAccentBrush"));
                Assert.NotEqual(Color.Parse(OreGreen), accent.Color);
            }
            finally
            {
                settings.Theme = originalTheme;
                settings.UiStyle = originalStyle;
                ThemeManager.Apply(originalTheme, LocalSettings.Current.AccentColor);
            }
        });
    }

    [Fact]
    public void OreUiStyleReplacesWindowChromeAndSwitchesBack()
    {
        HeadlessUi.Run(() =>
        {
            var settings = LocalSettings.Current;
            string originalStyle = settings.UiStyle;
            string originalTheme = settings.Theme;
            try
            {
                settings.Theme = "dark";
                settings.UiStyle = "oreui";
                ThemeManager.Apply("dark", "klein");

                var oreWindow = new NekoWindow
                {
                    Width = 400,
                    Height = 260,
                    Content = new TextBlock { Text = "Ore window" },
                };
                oreWindow.Show();
                Dispatcher.UIThread.RunJobs();

                var oreBar = oreWindow.GetVisualDescendants().OfType<Border>()
                    .FirstOrDefault(border => border.Name == "PART_TitleBar");
                Assert.NotNull(oreBar);
                Assert.Equal(new Thickness(0, 0, 0, 2), oreBar!.BorderThickness);
                Assert.Equal(Color.Parse("#242425"), Assert.IsType<SolidColorBrush>(oreBar.Background).Color);
                oreWindow.Close();

                settings.UiStyle = "neko";
                ThemeManager.Apply("dark", "klein");

                var nekoWindow = new NekoWindow
                {
                    Width = 400,
                    Height = 260,
                    Content = new TextBlock { Text = "Neko window" },
                };
                nekoWindow.Show();
                Dispatcher.UIThread.RunJobs();

                var nekoBar = nekoWindow.GetVisualDescendants().OfType<Border>()
                    .FirstOrDefault(border => border.Name == "PART_TitleBar");
                Assert.NotNull(nekoBar);
                Assert.Equal(new Thickness(0, 0, 0, 1), nekoBar!.BorderThickness);
                Assert.NotEqual(Color.Parse("#242425"), Assert.IsType<SolidColorBrush>(nekoBar.Background).Color);
                nekoWindow.Close();
            }
            finally
            {
                settings.Theme = originalTheme;
                settings.UiStyle = originalStyle;
                ThemeManager.Apply(originalTheme, LocalSettings.Current.AccentColor);
            }
        });
    }

    [Fact]
    public void OreUiStyleSkinsNekoCustomCard()
    {
        HeadlessUi.Run(() =>
        {
            var settings = LocalSettings.Current;
            string originalStyle = settings.UiStyle;
            string originalTheme = settings.Theme;
            try
            {
                settings.Theme = "dark";
                settings.UiStyle = "oreui";
                ThemeManager.Apply("dark", "klein");

                var card = new NekoCard { Content = new TextBlock { Text = "Card" } };
                var window = new Window { Width = 260, Height = 140, Content = card };
                window.Show();
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(new CornerRadius(0), card.CornerRadius);
                Assert.Equal(new Thickness(2), card.BorderThickness);
                var expectedPanel = Assert.IsType<SolidColorBrush>(Application.Current!.FindResource("OrePanelBrush"));
                Assert.Equal(expectedPanel.Color, Assert.IsType<SolidColorBrush>(card.Background).Color);
                window.Close();
            }
            finally
            {
                settings.Theme = originalTheme;
                settings.UiStyle = originalStyle;
                ThemeManager.Apply(originalTheme, LocalSettings.Current.AccentColor);
            }
        });
    }

    [Fact]
    public void OreUiStyleRendersSkinnedNekoControls()
    {
        HeadlessUi.Run(() =>
        {
            var settings = LocalSettings.Current;
            string originalStyle = settings.UiStyle;
            string originalTheme = settings.Theme;
            try
            {
                settings.Theme = "dark";
                settings.UiStyle = "oreui";
                ThemeManager.Apply("dark", "klein");

                var root = new StackPanel { Margin = new Thickness(16), Spacing = 10 };
                root.Children.Add(new NekoSideViewItem
                {
                    Header = "下载",
                    IconKind = "IconFluentDownload",
                    IsSelected = true,
                });
                root.Children.Add(new NekoCard { Padding = new Thickness(12, 10), Content = new TextBlock { Text = "卡片内容" } });
                root.Children.Add(new NekoCapsule { Text = "Avalonia", IconKind = "IconFluentCode" });
                root.Children.Add(new NekoExpander
                {
                    Header = "展开查看隐藏内容",
                    IsExpanded = true,
                    Content = new TextBlock { Text = "OreUI 直角方边展开内容" },
                });

                var window = new NekoWindow
                {
                    Width = 420,
                    Height = 460,
                    Background = new SolidColorBrush(Color.Parse("#1E1E1F")),
                    Content = root,
                };
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                string outPath = Path.Combine(AppContext.BaseDirectory, "oreui-custom-sample.png");
                frame!.Save(outPath);
                Assert.True(File.Exists(outPath));

                window.Close();
            }
            finally
            {
                settings.Theme = originalTheme;
                settings.UiStyle = originalStyle;
                ThemeManager.Apply(originalTheme, LocalSettings.Current.AccentColor);
            }
        });
    }
}
