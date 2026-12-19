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
using MofuCore.Config;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Wallpaper;
using Mofumofu.Launcher.Views;
using NekoUI.Controls;
using NekoUI.Services;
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
                frame!.Save(outPath, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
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
                    AnimationsEnabled = false,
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
                    AnimationsEnabled = false,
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
                    AnimationsEnabled = false,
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
                frame!.Save(outPath, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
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
    public void OreUiLightThemeUsesLightPaletteAndUpdatesBrushesInPlace()
    {
        HeadlessUi.Run(() =>
        {
            var settings = LocalSettings.Current;
            string originalStyle = settings.UiStyle;
            string originalTheme = settings.Theme;
            try
            {
                settings.UiStyle = "oreui";
                settings.Theme = "light";
                ThemeManager.Apply("light", "klein");

                Assert.True(ThemeManager.IsLight);
                Assert.Equal(true, OreTheme.VariantLight);
                Assert.Equal(ThemeVariant.Light, Application.Current!.RequestedThemeVariant);

                var accent = Assert.IsType<SolidColorBrush>(Application.Current!.FindResource("NekoAccentBrush"));
                Assert.Equal(Color.Parse("#387E24"), accent.Color);
                var oreAccent = Assert.IsType<SolidColorBrush>(Application.Current!.FindResource("OreAccentBrush"));
                Assert.Equal(Color.Parse("#387E24"), oreAccent.Color);

                var panel = Assert.IsType<SolidColorBrush>(Application.Current!.FindResource("OrePanelBrush"));
                Assert.Equal(Color.Parse("#FFFFFF"), panel.Color);
                var backdrop = Assert.IsType<SolidColorBrush>(Application.Current!.FindResource("OreBackdropBrush"));
                Assert.Equal(Color.Parse("#E7E9EC"), backdrop.Color);
                Assert.Equal(new CornerRadius(0),
                    Assert.IsType<CornerRadius>(Application.Current!.FindResource("ShapeButton")));

                // 切回深色：同一个画刷实例原地改色，代码里缓存过的引用也能跟着翻转。
                settings.Theme = "dark";
                ThemeManager.Apply("dark", "klein");

                Assert.False(ThemeManager.IsLight);
                Assert.Equal(false, OreTheme.VariantLight);
                Assert.Equal(ThemeVariant.Dark, Application.Current.RequestedThemeVariant);
                Assert.Same(panel, Application.Current!.FindResource("OrePanelBrush"));
                Assert.Equal(Color.Parse("#313233"), panel.Color);
                Assert.Same(accent, Application.Current!.FindResource("NekoAccentBrush"));
                Assert.Equal(Color.Parse(OreGreen), accent.Color);
                Assert.Equal(Color.Parse("#1E1E1F"), backdrop.Color);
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
    public void OreUiStyleForcesMonochromeIconsAndRestoresUserPalette()
    {
        HeadlessUi.Run(() =>
        {
            var settings = LocalSettings.Current;
            string originalStyle = settings.UiStyle;
            string originalTheme = settings.Theme;
            string originalPalette = IconParkIcon.PaletteMode;
            try
            {
                IconParkIcon.PaletteMode = "colorful";
                settings.Theme = "dark";
                settings.UiStyle = "oreui";
                ThemeManager.Apply("dark", "klein");

                Assert.Equal("mono", IconParkIcon.ForcedPaletteMode);
                Assert.Equal("mono", IconParkIcon.ActivePaletteMode);

                // 用户在设置里改配色模式（此处直接改静态模式）也不能穿透 OreUI 的黑白限制
                IconParkIcon.PaletteMode = "theme";
                Assert.Equal("mono", IconParkIcon.ActivePaletteMode);

                settings.UiStyle = "neko";
                ThemeManager.Apply("dark", "klein");

                Assert.Null(IconParkIcon.ForcedPaletteMode);
                Assert.Equal("theme", IconParkIcon.ActivePaletteMode);
            }
            finally
            {
                IconParkIcon.PaletteMode = originalPalette;
                settings.Theme = originalTheme;
                settings.UiStyle = originalStyle;
                ThemeManager.Apply(originalTheme, LocalSettings.Current.AccentColor);
            }
        });
    }

    [Fact]
    public void StyleSwitchHotSwapsControlShapesAndOreSkinnedCard()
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

                var button = new Button { Content = "Play" };
                var card = new NekoCard { Content = new TextBlock { Text = "Card" } };
                var window = new Window
                {
                    Width = 280,
                    Height = 180,
                    Content = new StackPanel { Children = { button, card } },
                };
                window.Show();
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(new CornerRadius(0), button.CornerRadius);
                Assert.Equal(new CornerRadius(0), card.CornerRadius);
                Assert.Equal(new Thickness(2), card.BorderThickness);
                var orePanel = Assert.IsType<SolidColorBrush>(Application.Current!.FindResource("OrePanelBrush"));
                Assert.Equal(orePanel.Color, Assert.IsType<SolidColorBrush>(card.Background).Color);
                Assert.Equal(new CornerRadius(0),
                    Assert.IsType<CornerRadius>(Application.Current!.FindResource("ShapeButton")));

                // 切回 NekoUI：已创建在窗口里的控件也要实时换回统一圆角按钮与圆角卡片。
                settings.UiStyle = "neko";
                ThemeManager.Apply("dark", "klein");
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(new CornerRadius(8), button.CornerRadius);
                Assert.Equal(new CornerRadius(8), card.CornerRadius);
                var nekoCard = Assert.IsType<SolidColorBrush>(Application.Current!.FindResource("NekoCardBrush"));
                Assert.Equal(nekoCard.Color, Assert.IsType<SolidColorBrush>(card.Background).Color);
                Assert.Equal(new CornerRadius(8),
                    Assert.IsType<CornerRadius>(Application.Current!.FindResource("ShapeButton")));

                // 再切回 OreUI：同样即时生效，没有残留圆角。
                settings.UiStyle = "oreui";
                ThemeManager.Apply("dark", "klein");
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(new CornerRadius(0), button.CornerRadius);
                Assert.Equal(new CornerRadius(0), card.CornerRadius);
                Assert.Equal(new Thickness(2), card.BorderThickness);
                Assert.Equal(orePanel.Color, Assert.IsType<SolidColorBrush>(card.Background).Color);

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
    public void ExistingNekoWindowChromeHotSwapsBetweenStyles()
    {
        HeadlessUi.Run(() =>
        {
            var settings = LocalSettings.Current;
            string originalStyle = settings.UiStyle;
            string originalTheme = settings.Theme;
            try
            {
                settings.Theme = "dark";
                settings.UiStyle = "neko";
                ThemeManager.Apply("dark", "klein");

                var window = new NekoWindow
                {
                    AnimationsEnabled = false,
                    Width = 360,
                    Height = 220,
                    Content = new TextBlock { Text = "Hot switch" },
                };
                window.Show();
                Dispatcher.UIThread.RunJobs();

                Border? FindTitleBar() => window.GetVisualDescendants().OfType<Border>()
                    .FirstOrDefault(border => border.Name == "PART_TitleBar");

                var nekoBar = FindTitleBar();
                Assert.NotNull(nekoBar);
                Assert.Equal(new Thickness(0, 0, 0, 1), nekoBar!.BorderThickness);
                Assert.NotEqual(Color.Parse("#242425"), Assert.IsType<SolidColorBrush>(nekoBar.Background).Color);

                // 已打开的普通窗口不重建，也要在风格切换时换成 OreUI 外壳。
                settings.UiStyle = "oreui";
                ThemeManager.Apply("dark", "klein");
                Dispatcher.UIThread.RunJobs();

                var oreBar = FindTitleBar();
                Assert.NotNull(oreBar);
                Assert.NotSame(nekoBar, oreBar);
                Assert.Equal(new Thickness(0, 0, 0, 2), oreBar!.BorderThickness);
                Assert.Equal(Color.Parse("#242425"), Assert.IsType<SolidColorBrush>(oreBar.Background).Color);

                settings.UiStyle = "neko";
                ThemeManager.Apply("dark", "klein");
                Dispatcher.UIThread.RunJobs();

                var backBar = FindTitleBar();
                Assert.NotNull(backBar);
                Assert.Equal(new Thickness(0, 0, 0, 1), backBar!.BorderThickness);
                Assert.NotEqual(Color.Parse("#242425"), Assert.IsType<SolidColorBrush>(backBar.Background).Color);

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
    public void OreUiGlassRefreshKeepsOreCardSurface()
    {
        HeadlessUi.Run(() =>
        {
            var settings = LocalSettings.Current;
            string originalStyle = settings.UiStyle;
            string originalTheme = settings.Theme;
            try
            {
                settings.Theme = "dark";
                settings.UiStyle = "neko";
                ThemeManager.Apply("dark", "klein");

                var card = new NekoCard { Content = new TextBlock { Text = "Glass card" } };
                var window = new Window { Width = 280, Height = 160, Content = card };
                window.Show();
                Dispatcher.UIThread.RunJobs();

                GlassEffects.ApplyToCard(card);
                var nekoCard = Assert.IsType<SolidColorBrush>(Application.Current!.FindResource("NekoCardBrush"));
                Assert.Equal(nekoCard.Color, Assert.IsType<SolidColorBrush>(card.Background).Color);

                settings.UiStyle = "oreui";
                ThemeManager.Apply("dark", "klein");
                GlassEffects.Refresh();
                Dispatcher.UIThread.RunJobs();
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(new CornerRadius(0), card.CornerRadius);
                Assert.Equal(new Thickness(2), card.BorderThickness);
                var orePanel = Assert.IsType<SolidColorBrush>(Application.Current!.FindResource("OrePanelBrush"));
                Assert.Equal(orePanel.Color, Assert.IsType<SolidColorBrush>(card.Background).Color);
                var oreBorder = Assert.IsType<SolidColorBrush>(Application.Current!.FindResource("OreButtonBorderBrush"));
                Assert.Equal(oreBorder.Color, Assert.IsType<SolidColorBrush>(card.BorderBrush).Color);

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
    public void OreUiKeepsWallpaperVisibleAcrossStyleSwitch()
    {
        HeadlessUi.Run(() =>
        {
            var settings = LocalSettings.Current;
            string originalStyle = settings.UiStyle;
            string originalTheme = settings.Theme;
            string originalClose = settings.CloseAction;
            string oldRoot = YamlRead.DataRoot;
            bool suspended = UiAnimations.Suspended;
            bool windowActive = UiAnimations.WindowActive;
            UiAnimations.Suspended = false;
            bool animations = UiAnimations.Enabled;

            WallpaperSettings wallpaper = WallpaperService.Instance.Settings;
            bool wEnabled = wallpaper.Enabled;
            string wMode = wallpaper.Mode;
            string wCurrent = wallpaper.Current;
            int wBlur = wallpaper.BlurPercent;
            int wDim = wallpaper.DimPercent;
            int wInterval = wallpaper.IntervalSeconds;
            int wLast = wallpaper.LastIndex;
            bool wShuffle = wallpaper.Shuffle;
            var wImages = wallpaper.Images.ToList();

            DirectoryInfo? root = null;
            MainWindow? window = null;
            try
            {
                root = Directory.CreateDirectory(Path.Combine(
                    AppContext.BaseDirectory, "test-data", "oreui-wallpaper-" + Guid.NewGuid().ToString("N")));
                YamlRead.DataRoot = root.FullName;
                YamlRead.SetPrimaryGameDirectory(root.CreateSubdirectory("game").FullName);
                settings.CloseAction = "exit";

                // 1×1 透明 PNG，足够让壁纸有效性与后台预解码走通。
                string png = Path.Combine(root.FullName, "wall.png");
                File.WriteAllBytes(png, Convert.FromBase64String(
                    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));

                settings.Theme = "dark";
                settings.UiStyle = "oreui";
                ThemeManager.Apply("dark", "klein");

                wallpaper.Enabled = true;
                wallpaper.Mode = WallpaperModes.Image;
                wallpaper.Images.Clear();
                wallpaper.Images.Add(png);
                wallpaper.Current = png;
                wallpaper.BlurPercent = 30;
                wallpaper.DimPercent = 50;

                window = new MainWindow();
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var dim = window.FindControl<Border>("WallpaperDimLayer");
                var backdrop = window.FindControl<Border>("BackdropLayer");
                var heroGlow = window.FindControl<Border>("HeroGlowLayer");
                Assert.NotNull(dim);
                Assert.NotNull(backdrop);
                Assert.NotNull(heroGlow);

                Assert.True(window.WallpaperSurface.IsVisible);
                Assert.Equal(1, window.WallpaperSurface.Opacity);
                Assert.True(dim!.IsVisible);
                Assert.Equal(0.5, dim.Opacity, 3);
                Assert.False(backdrop!.IsVisible);
                Assert.False(heroGlow!.IsVisible);
                Assert.True(window.Background is ISolidColorBrush { Color.A: 0 });

                // 切回 NekoUI：壁纸继续显示，回到 Neko 的压暗 / 毛玻璃策略。
                settings.UiStyle = "neko";
                ThemeManager.Apply("dark", "klein");
                Dispatcher.UIThread.RunJobs();
                Assert.True(window.WallpaperSurface.IsVisible);
                Assert.True(dim.IsVisible);
                Assert.False(backdrop.IsVisible);

                // 再切回 OreUI：壁纸仍然在，背景层与泛光重新隐藏。
                settings.UiStyle = "oreui";
                ThemeManager.Apply("dark", "klein");
                Dispatcher.UIThread.RunJobs();
                Assert.True(window.WallpaperSurface.IsVisible);
                Assert.Equal(1, window.WallpaperSurface.Opacity);
                Assert.True(dim.IsVisible);
                Assert.False(backdrop.IsVisible);
                Assert.False(heroGlow.IsVisible);

                window.Close();
                window = null;
            }
            finally
            {
                window?.Close();
                wallpaper.Enabled = wEnabled;
                wallpaper.Mode = wMode;
                wallpaper.Current = wCurrent;
                wallpaper.Images.Clear();
                wallpaper.Images.AddRange(wImages);
                wallpaper.BlurPercent = wBlur;
                wallpaper.DimPercent = wDim;
                wallpaper.IntervalSeconds = wInterval;
                wallpaper.LastIndex = wLast;
                wallpaper.Shuffle = wShuffle;
                settings.CloseAction = originalClose;
                YamlRead.DataRoot = oldRoot;
                settings.Theme = originalTheme;
                settings.UiStyle = originalStyle;
                ThemeManager.Apply(originalTheme, LocalSettings.Current.AccentColor);
                // 关闭 MainWindow 会把动画挂起状态写成 true；测试结束必须还原，
                // 否则之后顺序执行的全局状态测试会读到被污染的 UiAnimations.Suspended。
                UiAnimations.WindowActive = windowActive;
                UiAnimations.Enabled = animations;
                UiAnimations.Suspended = suspended;
                try { root?.Delete(true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        });
    }

    [Fact]
    public void OreUiStyleSkinsImageSideViewAndInfoBarAndRestoresThem()
    {
        HeadlessUi.Run(() =>
        {
            var settings = LocalSettings.Current;
            string originalStyle = settings.UiStyle;
            string originalTheme = settings.Theme;
            try
            {
                settings.Theme = "dark";
                settings.UiStyle = "neko";
                ThemeManager.Apply("dark", "klein");

                // 下载页加载器的图片图标侧栏：OreUI 下必须换成直角 2px 外壳，不能回落到 Neko 圆角 + 辉光模板。
                var loaderSide = new NekoImageSideView { Width = 240, Height = 220, ShowContent = false };
                loaderSide.Items.Add(new NekoImageSideViewItem { Header = "Vanilla", IconSize = 20 });
                // 通知条：代码模板里的圆角 / 描边 / 内边距必须能被 Ore 主题覆盖。
                var infoBar = new NekoInfoBar { Content = new TextBlock { Text = "Info" } };
                var root = new StackPanel();
                root.Children.Add(loaderSide);
                root.Children.Add(infoBar);
                var window = new Window { Width = 420, Height = 360, Content = root };
                window.Show();
                Dispatcher.UIThread.RunJobs();

                Border? FindSideRing() => loaderSide.GetVisualDescendants().OfType<Border>()
                    .FirstOrDefault(border => border.Name == "PART_SelectionRing");
                Border? FindInfoBar() => infoBar.GetVisualDescendants().OfType<Border>()
                    .FirstOrDefault(border => border.Name == "PART_Bar");

                var nekoRing = FindSideRing();
                Assert.NotNull(nekoRing);
                Assert.Equal(new Thickness(1), nekoRing!.BorderThickness);
                Assert.True(NekoGlow.GetIsEnabled(nekoRing));
                var nekoBar = FindInfoBar();
                Assert.NotNull(nekoBar);
                Assert.Equal(NekoShape.Snackbar, nekoBar!.CornerRadius);
                Assert.Equal(new Thickness(1), nekoBar.BorderThickness);

                settings.UiStyle = "oreui";
                ThemeManager.Apply("dark", "klein");
                Dispatcher.UIThread.RunJobs();

                var oreRing = FindSideRing();
                Assert.NotNull(oreRing);
                Assert.Equal(default, oreRing!.CornerRadius);
                Assert.Equal(new Thickness(2), oreRing.BorderThickness);
                Assert.False(NekoGlow.GetIsEnabled(oreRing));
                var oreBar = FindInfoBar();
                Assert.NotNull(oreBar);
                Assert.Equal(default, oreBar!.CornerRadius);
                Assert.Equal(new Thickness(2), oreBar.BorderThickness);

                // 切回 NekoUI 后两处控件都恢复原外观，不能留下 Ore 直角残留。
                settings.UiStyle = "neko";
                ThemeManager.Apply("dark", "klein");
                Dispatcher.UIThread.RunJobs();

                var backRing = FindSideRing();
                Assert.NotNull(backRing);
                Assert.Equal(new Thickness(1), backRing!.BorderThickness);
                Assert.True(NekoGlow.GetIsEnabled(backRing));
                var backBar = FindInfoBar();
                Assert.NotNull(backBar);
                Assert.Equal(NekoShape.Snackbar, backBar!.CornerRadius);
                Assert.Equal(new Thickness(1), backBar.BorderThickness);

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
    public void RetainedAgentPageShapeTokensFollowStyleSwitch()
    {
        HeadlessUi.Run(() =>
        {
            var settings = LocalSettings.Current;
            string originalStyle = settings.UiStyle;
            string originalTheme = settings.Theme;
            string oldRoot = YamlRead.DataRoot;
            DirectoryInfo? root = null;
            try
            {
                root = Directory.CreateDirectory(Path.Combine(
                    AppContext.BaseDirectory, "test-data", "oreui-agent-" + Guid.NewGuid().ToString("N")));
                YamlRead.DataRoot = root.FullName;

                settings.Theme = "dark";
                settings.UiStyle = "neko";
                ThemeManager.Apply("dark", "klein");

                // Agent 页在风格切换时会被保留（持有会话与草稿），代码搭出来的圆角不能写死。
                var view = new AgentChatPage();
                var window = new Window { Width = 900, Height = 600, Content = view };
                window.Show();
                Dispatcher.UIThread.RunJobs();

                Border? badge = view.GetVisualDescendants().OfType<Border>()
                    .FirstOrDefault(border => border.Child is TextBlock { Text: "AGENT" });
                Assert.NotNull(badge);
                CornerRadius nekoChip = badge!.CornerRadius;
                Assert.NotEqual(default, nekoChip);

                settings.UiStyle = "oreui";
                ThemeManager.Apply("dark", "klein");
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(default, badge.CornerRadius);

                settings.UiStyle = "neko";
                ThemeManager.Apply("dark", "klein");
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(nekoChip, badge.CornerRadius);

                window.Close();
            }
            finally
            {
                YamlRead.DataRoot = oldRoot;
                settings.Theme = originalTheme;
                settings.UiStyle = originalStyle;
                ThemeManager.Apply(originalTheme, LocalSettings.Current.AccentColor);
                try { root?.Delete(true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        });
    }

    [Fact]
    public void OreUiGhostAndIconButtonsAreReadableWhileNekoKeepsTransparentDesign()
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

                var ghost = new Button { Content = "刷新", Classes = { "ghost" } };
                var icon = new Button { Content = "×", Classes = { "icon" } };
                var window = new Window
                {
                    Width = 280,
                    Height = 140,
                    Content = new StackPanel
                    {
                        Orientation = Avalonia.Layout.Orientation.Horizontal,
                        Children = { ghost, icon },
                    },
                };
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var oreButton = Assert.IsType<SolidColorBrush>(Application.Current!.FindResource("OreButtonBrush"));
                var oreBorder = Assert.IsType<SolidColorBrush>(Application.Current!.FindResource("OreButtonBorderBrush"));
                var oreInk = Assert.IsType<SolidColorBrush>(Application.Current!.FindResource("OreInkBrush"));

                // OreUI 模板在透明底上仍会画出底部阴影与顶部高光两条线，
                // ghost / icon 必须落成与普通按钮一致的可读底色和文字颜色。
                foreach (var button in new[] { ghost, icon })
                {
                    Assert.Equal(new Thickness(2), button.BorderThickness);
                    Assert.Equal(oreButton.Color, Assert.IsType<SolidColorBrush>(button.Background).Color);
                    Assert.Equal(oreBorder.Color, Assert.IsType<SolidColorBrush>(button.BorderBrush).Color);
                    Assert.Equal(oreInk.Color, Assert.IsType<SolidColorBrush>(button.Foreground).Color);
                }

                // 切回 NekoUI：ghost / icon 保持原本的透明设计，不被 Ore 覆盖样式污染。
                settings.UiStyle = "neko";
                ThemeManager.Apply("dark", "klein");
                Dispatcher.UIThread.RunJobs();

                Assert.True(ghost.Background is null or ISolidColorBrush { Color.A: 0 });
                Assert.Equal(new Thickness(1), ghost.BorderThickness);
                Assert.True(icon.Background is null or ISolidColorBrush { Color.A: 0 });
                Assert.Equal(new Thickness(0), icon.BorderThickness);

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
