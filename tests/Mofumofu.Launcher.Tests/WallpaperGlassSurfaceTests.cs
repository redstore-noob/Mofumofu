using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Wallpaper;
using Mofumofu.Launcher.Views;
using NekoUI.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 壁纸与 NekoUI 毛玻璃的回归：两套界面风格下应用内壁纸必须都可见，
/// 并发切换壁纸不能被加载锁吞掉，OreUI 切回 NekoUI 时毛玻璃要恢复。
/// </summary>
[Trait("Category", "UI")]
public sealed class WallpaperGlassSurfaceTests
{
    private const string LandscapePngBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAAAIAAAABCAYAAAD0In+KAAAAAXNSR0IArs4c6QAAAARnQU1BAACxjwv8YQUAAAAJcEhZcwAADsMAAA7DAcdvqGQAAAAOSURBVBhXY/jPwPAfhAER9wP9lTZx2QAAAABJRU5ErkJggg==";
    private const string PortraitPngBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAACCAYAAACZgbYnAAAAAXNSR0IArs4c6QAAAARnQU1BAACxjwv8YQUAAAAJcEhZcwAADsMAAA7DAcdvqGQAAAAQSURBVBhXY2Bg+P+fAUQAAA/6A/3vFMorAAAAAElFTkSuQmCC";

    private sealed class Env : IDisposable
    {
        private readonly LocalSettings _settings = LocalSettings.Current;
        private readonly string _originalStyle;
        private readonly string _originalTheme;
        private readonly string _originalCloseAction;
        private readonly string _originalUiStyle;
        private readonly int _originalBackgroundOpacity;
        private readonly int _originalPanelOpacity;
        private readonly bool _originalPanelBlur;
        private readonly bool _originalGlow;
        private readonly bool _originalUiAnimationsSetting;
        private readonly bool _originalSuppress;
        private readonly bool _originalEnabled;
        private readonly bool _originalSuspended;
        private readonly bool _originalWindowActive;

        private readonly WallpaperSettings _wallpaper = WallpaperService.Instance.Settings;
        private readonly bool _wEnabled;
        private readonly string _wMode;
        private readonly string _wCurrent;
        private readonly int _wBlur;
        private readonly int _wDim;
        private readonly int _wInterval;
        private readonly int _wLast;
        private readonly bool _wShuffle;
        private readonly List<string> _wImages;

        public string RootDir { get; }
        private readonly string _oldRoot;

        public Env(string name)
        {
            _originalStyle = _settings.UiStyle;
            _originalTheme = _settings.Theme;
            _originalCloseAction = _settings.CloseAction;
            _originalUiStyle = _settings.UiStyle;
            _originalBackgroundOpacity = _settings.BackgroundOpacity;
            _originalPanelOpacity = _settings.PanelOpacity;
            _originalPanelBlur = _settings.PanelBlur;
            _originalGlow = _settings.ControlGlow;
            _originalUiAnimationsSetting = _settings.UiAnimations;
            _originalSuppress = LocalSettings.SuppressPersistence;
            _originalEnabled = UiAnimations.Enabled;
            _originalSuspended = UiAnimations.Suspended;
            _originalWindowActive = UiAnimations.WindowActive;

            _wEnabled = _wallpaper.Enabled;
            _wMode = _wallpaper.Mode;
            _wCurrent = _wallpaper.Current;
            _wBlur = _wallpaper.BlurPercent;
            _wDim = _wallpaper.DimPercent;
            _wInterval = _wallpaper.IntervalSeconds;
            _wLast = _wallpaper.LastIndex;
            _wShuffle = _wallpaper.Shuffle;
            _wImages = _wallpaper.Images.ToList();

            _oldRoot = YamlRead.DataRoot;
            RootDir = Directory.CreateDirectory(Path.Combine(
                AppContext.BaseDirectory, "test-data", "wallpaper-glass-" + name + "-" + Guid.NewGuid().ToString("N"))).FullName;
            YamlRead.DataRoot = RootDir;
            YamlRead.SetPrimaryGameDirectory(Directory.CreateDirectory(Path.Combine(RootDir, "game")).FullName);

            LocalSettings.SuppressPersistence = true;
            _settings.CloseAction = "exit";
            UiAnimations.Enabled = false;
            UiAnimations.Suspended = false;
        }

        public void Dispose()
        {
            try { WallpaperService.Instance.Detach(); } catch { }
            _settings.UiStyle = _originalStyle;
            _settings.Theme = _originalTheme;
            _settings.CloseAction = _originalCloseAction;
            _settings.BackgroundOpacity = _originalBackgroundOpacity;
            _settings.PanelOpacity = _originalPanelOpacity;
            _settings.PanelBlur = _originalPanelBlur;
            _settings.ControlGlow = _originalGlow;
            _settings.UiAnimations = _originalUiAnimationsSetting;
            LocalSettings.SuppressPersistence = _originalSuppress;
            ThemeManager.Apply(_originalTheme, _settings.AccentColor);

            _wallpaper.Enabled = _wEnabled;
            _wallpaper.Mode = _wMode;
            _wallpaper.Current = _wCurrent;
            _wallpaper.BlurPercent = _wBlur;
            _wallpaper.DimPercent = _wDim;
            _wallpaper.IntervalSeconds = _wInterval;
            _wallpaper.LastIndex = _wLast;
            _wallpaper.Shuffle = _wShuffle;
            _wallpaper.Images.Clear();
            _wallpaper.Images.AddRange(_wImages);

            UiAnimations.Enabled = _originalEnabled;
            UiAnimations.Suspended = _originalSuspended;
            UiAnimations.WindowActive = _originalWindowActive;
            YamlRead.DataRoot = _oldRoot;
            try { Directory.Delete(RootDir, recursive: true); } catch { }
        }
    }

    private static bool WaitForWallpaperImage(InAppWallpaperSurface surface)
    {
        for (int attempt = 0; attempt < 160; attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            if (surface.GetVisualDescendants().OfType<Image>()
                .Any(image => image.Source is Bitmap))
            {
                return true;
            }
            Thread.Sleep(30);
        }
        return false;
    }

    [Fact]
    public void NekoUiShowsWallpaperEvenWhenBackgroundOpacityIsZero()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env("neko-zero-opacity");
            MainWindow? window = null;
            try
            {
                var settings = LocalSettings.Current;
                settings.UiAnimations = false;
                settings.Theme = "dark";
                settings.UiStyle = "neko";
                settings.BackgroundOpacity = 0;
                settings.PanelBlur = true;
                ThemeManager.Apply("dark", "klein");

                string png = Path.Combine(env.RootDir, "wall.png");
                File.WriteAllBytes(png, Convert.FromBase64String(LandscapePngBase64));
                var wp = WallpaperService.Instance.Settings;
                wp.Enabled = true;
                wp.Mode = WallpaperModes.Image;
                wp.Images.Clear();
                wp.Images.Add(png);
                wp.Current = png;
                wp.BlurPercent = 0;
                wp.DimPercent = 0;

                window = new MainWindow { AnimationsEnabled = false, Width = 1000, Height = 700 };
                window.Show();
                Dispatcher.UIThread.RunJobs();
                WallpaperService.AttachToMainWindow(window);
                WallpaperService.Instance.Refresh();
                Dispatcher.UIThread.RunJobs();

                Assert.True(window.WallpaperSurface.IsVisible);
                Assert.Equal(1, window.WallpaperSurface.Opacity);
                Assert.True(WaitForWallpaperImage(window.WallpaperSurface), "NekoUI 下壁纸应正常完成解码并挂到壁纸表面");
                Assert.False(window.FindControl<Border>("BackdropLayer")!.IsVisible);
                Assert.DoesNotContain(WindowTransparencyLevel.Transparent, window.TransparencyLevelHint);
            }
            finally
            {
                window?.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void OreUiRoundTripRestoresNekoGlass()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env("glass-roundtrip");
            MainWindow? window = null;
            Window? probeWindow = null;
            object? oldLifetime = null;
            try
            {
                var settings = LocalSettings.Current;
                settings.Theme = "dark";
                settings.UiStyle = "oreui";
                settings.PanelBlur = true;
                settings.PanelOpacity = 100;
                ThemeManager.Apply("dark", "klein");

                window = new MainWindow { AnimationsEnabled = false, Width = 1000, Height = 700 };
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var card = new NekoCard { Width = 200, Height = 100, Content = new TextBlock { Text = "glass" } };
                probeWindow = new Window { Width = 300, Height = 200, Content = card };
                probeWindow.Show();
                Dispatcher.UIThread.RunJobs();

                // 无头测试默认没有桌面生命周期；GlassEffects.Refresh 依赖它枚举窗口，
                // 这里装入一个仅包含当前测试窗口的桌面生命周期来还原真实运行路径。
                oldLifetime = InstallHeadlessLifetime(window, probeWindow);

                Assert.False(GlassEffects.BlurActive);
                Assert.Null(card.BackgroundEffect);

                settings.UiStyle = "neko";
                ThemeManager.Apply("dark", "klein");
                for (int attempt = 0; attempt < 20; attempt++)
                {
                    Dispatcher.UIThread.RunJobs();
                    if (GlassEffects.BlurActive && card.BackgroundEffect is not null) break;
                    Thread.Sleep(20);
                }

                Assert.True(GlassEffects.BlurActive);
                Assert.True(NekoGlass.Enabled);
                Assert.NotNull(card.BackgroundEffect);
            }
            finally
            {
                RestoreLifetime(oldLifetime);
                probeWindow?.Close();
                window?.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    private static object? InstallHeadlessLifetime(params Window[] windows)
    {
        var lifetime = new ClassicDesktopStyleApplicationLifetime
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown,
        };
        FieldInfo windowsField = typeof(ClassicDesktopStyleApplicationLifetime)
            .GetField("_windows", BindingFlags.NonPublic | BindingFlags.Instance)!;
        object list = windowsField.GetValue(lifetime)!;
        MethodInfo add = list.GetType().GetMethod("Add")!;
        foreach (Window window in windows) add.Invoke(list, new object[] { window });

        FieldInfo lifetimeField = typeof(Application)
            .GetField("_applicationLifetime", BindingFlags.NonPublic | BindingFlags.Instance)!;
        object? previous = lifetimeField.GetValue(Application.Current);
        lifetimeField.SetValue(Application.Current, lifetime);
        return previous;
    }

    private static void RestoreLifetime(object? previous)
    {
        FieldInfo lifetimeField = typeof(Application)
            .GetField("_applicationLifetime", BindingFlags.NonPublic | BindingFlags.Instance)!;
        lifetimeField.SetValue(Application.Current, previous);
    }

    [Fact]
    public void WallpaperDimLayerKeepsBlackWhiteScrimEvenWhenDimPercentIsZero()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env("dim-scrim");
            MainWindow? window = null;
            try
            {
                var settings = LocalSettings.Current;
                settings.UiStyle = "neko";
                settings.Theme = "dark";
                ThemeManager.Apply("dark", "klein");

                string png = Path.Combine(env.RootDir, "wall.png");
                File.WriteAllBytes(png, Convert.FromBase64String(LandscapePngBase64));
                var wp = WallpaperService.Instance.Settings;
                wp.Enabled = true;
                wp.Mode = WallpaperModes.Image;
                wp.Images.Clear();
                wp.Images.Add(png);
                wp.Current = png;
                wp.BlurPercent = 0;
                wp.DimPercent = 0;

                window = new MainWindow { AnimationsEnabled = false, Width = 800, Height = 500 };
                window.Show();
                Dispatcher.UIThread.RunJobs();
                WallpaperService.AttachToMainWindow(window);
                WallpaperService.Instance.Refresh();
                Dispatcher.UIThread.RunJobs();

                var dim = window.FindControl<Border>("WallpaperDimLayer")!;
                Assert.True(dim.IsVisible);
                Assert.Equal(WallpaperService.EffectiveDimOpacity(0), dim.Opacity, 3);
                Assert.True(dim.Opacity >= 0.2);

                var darkBrush = Assert.IsAssignableFrom<ISolidColorBrush>(dim.Background);
                Assert.Equal(0, darkBrush.Color.R);
                Assert.Equal(0, darkBrush.Color.G);
                Assert.Equal(0, darkBrush.Color.B);

                // 浅色主题改用白色遮罩把壁纸压淡，而不是把浅色界面压黑。
                settings.Theme = "light";
                ThemeManager.Apply("light", "klein");
                Dispatcher.UIThread.RunJobs();
                var lightBrush = Assert.IsAssignableFrom<ISolidColorBrush>(dim.Background);
                Assert.Equal(255, lightBrush.Color.R);
                Assert.Equal(255, lightBrush.Color.G);
                Assert.Equal(255, lightBrush.Color.B);
            }
            finally
            {
                window?.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void ConcurrentShowImageRequestsAlwaysShowTheLatestImage()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env("latest-wins");
            Window? window = null;
            try
            {
                string first = Path.Combine(env.RootDir, "landscape.png");
                string second = Path.Combine(env.RootDir, "portrait.png");
                File.WriteAllBytes(first, Convert.FromBase64String(LandscapePngBase64));
                File.WriteAllBytes(second, Convert.FromBase64String(PortraitPngBase64));

                var surface = new InAppWallpaperSurface();
                window = new Window { Width = 320, Height = 200, Content = surface };
                window.Show();
                Dispatcher.UIThread.RunJobs();

                // 连续两次请求：第一次还在解码时第二次必须排队覆盖，而不是被 _loading 吞掉。
                surface.ShowImage(first);
                surface.ShowImage(second);

                Assert.True(WaitForWallpaperImage(surface), "第二次壁纸请求应完成解码并显示");
                Bitmap? shown = null;
                for (int attempt = 0; attempt < 80 && shown is null; attempt++)
                {
                    Dispatcher.UIThread.RunJobs();
                    shown = surface.GetVisualDescendants().OfType<Image>()
                        .Select(image => image.Source as Bitmap)
                        .FirstOrDefault(bitmap => bitmap is not null);
                    if (shown is null) Thread.Sleep(20);
                }

                Assert.NotNull(shown);
                Assert.True(shown!.PixelSize.Height > shown.PixelSize.Width,
                    $"最后显示的应是纵向那张图，实际像素 {shown.PixelSize.Width}x{shown.PixelSize.Height}");
            }
            finally
            {
                window?.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }
    [Trait("Gate", "Smoke")]
    [Fact]
    public void NekoPanelBlurToggleDisablesAndRestoresGlass()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env("panel-blur-toggle");
            MainWindow? window = null;
            Window? probeWindow = null;
            object? oldLifetime = null;
            try
            {
                var settings = LocalSettings.Current;
                settings.UiAnimations = false;
                settings.Theme = "dark";
                settings.UiStyle = "neko";
                settings.PanelBlur = true;
                settings.PanelOpacity = 100;
                ThemeManager.Apply("dark", "klein");

                string png = Path.Combine(env.RootDir, "wall.png");
                File.WriteAllBytes(png, Convert.FromBase64String(LandscapePngBase64));
                var wp = WallpaperService.Instance.Settings;
                wp.Enabled = true;
                wp.Mode = WallpaperModes.Image;
                wp.Images.Clear();
                wp.Images.Add(png);
                wp.Current = png;
                wp.BlurPercent = 0;
                wp.DimPercent = 0;

                window = new MainWindow { AnimationsEnabled = false, Width = 1000, Height = 1600 };
                window.Show();
                Dispatcher.UIThread.RunJobs();
                WallpaperService.AttachToMainWindow(window);
                WallpaperService.Instance.Refresh();
                Dispatcher.UIThread.RunJobs();
                Assert.True(WaitForWallpaperImage(window.WallpaperSurface));
                var card = new NekoCard { Width = 200, Height = 100, Content = new TextBlock { Text = "glass" } };
                probeWindow = new Window { Width = 300, Height = 200, Content = card };
                probeWindow.Show();
                Dispatcher.UIThread.RunJobs();
                oldLifetime = InstallHeadlessLifetime(window, probeWindow);
                if (Application.Current?.ApplicationLifetime is not ClassicDesktopStyleApplicationLifetime desktop)
                    throw new Xunit.Sdk.XunitException("需要桌面生命周期");
                desktop.MainWindow = window;

                window.Navigate("settings");
                Dispatcher.UIThread.RunJobs();
                var pages = (Dictionary<string, Control>)typeof(MainWindow)
                    .GetField("_pageCache", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .GetValue(window)!;
                var view = Assert.IsType<SettingsView>(pages["settings"]);
                view.ShowAppearanceTab();
                Dispatcher.UIThread.RunJobs();

                var appearance = Assert.Single(
                    view.FindControl<StackPanel>("TabsHost")!.Children.OfType<StackPanel>(),
                    panel => panel.Name == "AppearancePanel");
                var toggle = appearance.FindControl<ToggleSwitch>("PanelBlurToggle");
                Assert.NotNull(toggle);
                Assert.True(toggle!.IsChecked);
                Assert.True(GlassEffects.BlurActive);
                Assert.NotNull(card.BackgroundEffect);
                var windowCard = window.GetVisualDescendants().OfType<NekoCard>().First(candidate => candidate.IsEffectivelyVisible);
                Assert.True(windowCard.BackgroundEffect is not null || windowCard.GlassBackdropLayer?.IsVisible == true);

                void ClickToggle()
                {
                    // 切到「界面」分栏后布局可能还没落定：等开关量出实际尺寸、中心点命中的确实是开关自己再点，
                    // 否则 click 会落在旧坐标上被页面其它控件吃掉。
                    for (int attempt = 0; attempt < 80; attempt++)
                    {
                        Dispatcher.UIThread.RunJobs();
                        if (toggle.Bounds.Width > 1 && toggle.Bounds.Height > 1 &&
                            toggle.TranslatePoint(new Point(toggle.Bounds.Width / 2, toggle.Bounds.Height / 2), window) is { } center)
                        {
                            bool inside = false;
                            for (Visual? node = window.InputHitTest(center) as Visual; node is not null; node = node.GetVisualParent())
                            {
                                if (ReferenceEquals(node, toggle))
                                {
                                    inside = true;
                                    break;
                                }
                                if (ReferenceEquals(node, window)) break;
                            }

                            if (inside)
                            {
                                window.MouseDown(center, MouseButton.Left);
                                window.MouseUp(center, MouseButton.Left);
                                Dispatcher.UIThread.RunJobs();
                                return;
                            }
                        }

                        Thread.Sleep(15);
                    }

                    Point? fallback = toggle.TranslatePoint(new Point(toggle.Bounds.Width / 2, toggle.Bounds.Height / 2), window);
                    Assert.Fail($"模糊开关找不到可点击的命中点：bounds={toggle.Bounds} center={fallback} " +
                        $"hit={window.InputHitTest(fallback ?? default)?.GetType().FullName} visible={toggle.IsEffectivelyVisible}");
                }

                ClickToggle();
                for (int attempt = 0; attempt < 40 && card.BackgroundEffect is not null; attempt++)
                {
                    Dispatcher.UIThread.RunJobs();
                    Thread.Sleep(20);
                }
                Assert.False(LocalSettings.Current.PanelBlur,
                    $"点击模糊开关后设置未关闭：checked={toggle.IsChecked} bounds={toggle.Bounds} hit={window.InputHitTest(toggle.TranslatePoint(new Point(toggle.Bounds.Width / 2, toggle.Bounds.Height / 2), window) ?? default)?.GetType().FullName}");
                Assert.False(GlassEffects.Enabled);
                Assert.False(GlassEffects.BlurActive);
                Assert.Null(card.BackgroundEffect);
                Assert.Null(windowCard.BackgroundEffect);
                Assert.False(windowCard.GlassBackdropLayer?.IsVisible == true);

                ClickToggle();
                for (int attempt = 0; attempt < 40 && card.BackgroundEffect is null; attempt++)
                {
                    Dispatcher.UIThread.RunJobs();
                    Thread.Sleep(20);
                }
                Assert.True(LocalSettings.Current.PanelBlur);
                Assert.True(GlassEffects.Enabled);
                Assert.True(GlassEffects.BlurActive);
                Assert.NotNull(card.BackgroundEffect);
                Assert.True(windowCard.BackgroundEffect is not null || windowCard.GlassBackdropLayer?.IsVisible == true);
            }
            finally
            {
                RestoreLifetime(oldLifetime);
                probeWindow?.Close();
                window?.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void NekoPanelBlurToggleWorksAfterOreUiRoundTrip()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env("panel-blur-roundtrip");
            MainWindow? window = null;
            object? oldLifetime = null;
            try
            {
                var settings = LocalSettings.Current;
                settings.UiAnimations = false;
                settings.Theme = "dark";
                settings.UiStyle = "neko";
                settings.PanelBlur = true;
                settings.PanelOpacity = 100;
                ThemeManager.Apply("dark", "klein");

                window = new MainWindow { AnimationsEnabled = false, Width = 1000, Height = 700 };
                window.Show();
                Dispatcher.UIThread.RunJobs();
                oldLifetime = InstallHeadlessLifetime(window);
                if (Application.Current?.ApplicationLifetime is not ClassicDesktopStyleApplicationLifetime lifetime)
                    throw new Xunit.Sdk.XunitException("需要桌面生命周期");
                lifetime.MainWindow = window;

                window.Navigate("settings");
                Dispatcher.UIThread.RunJobs();
                var pages = (Dictionary<string, Control>)typeof(MainWindow)
                    .GetField("_pageCache", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .GetValue(window)!;
                var nekoView = Assert.IsType<SettingsView>(pages["settings"]);
                nekoView.ShowAppearanceTab();
                Dispatcher.UIThread.RunJobs();

                var nekoAppearance = Assert.Single(
                    nekoView.FindControl<StackPanel>("TabsHost")!.Children.OfType<StackPanel>(),
                    panel => panel.Name == "AppearancePanel");
                var oreButton = nekoAppearance.FindControl<ToggleButton>("UiStyleOreUIButton");
                Assert.NotNull(oreButton);
                oreButton!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                for (int attempt = 0; attempt < 60 && !ThemeManager.IsOreUI; attempt++)
                {
                    Dispatcher.UIThread.RunJobs();
                    Thread.Sleep(20);
                }
                Assert.True(ThemeManager.IsOreUI);

                // Let the queued style rebuild swap the SettingsView to the Ore design.
                for (int attempt = 0; attempt < 60; attempt++)
                {
                    Dispatcher.UIThread.RunJobs();
                    pages = (Dictionary<string, Control>)typeof(MainWindow)
                        .GetField("_pageCache", BindingFlags.NonPublic | BindingFlags.Instance)!
                        .GetValue(window)!;
                    if (pages.TryGetValue("settings", out var candidate) && !ReferenceEquals(candidate, nekoView)) break;
                    Thread.Sleep(20);
                }
                var oreView = Assert.IsType<SettingsView>(pages["settings"]);
                Assert.True(oreView.FindControl<Grid>("OreDesignRoot")!.IsVisible);

                oreView.ShowAppearanceTab();
                Dispatcher.UIThread.RunJobs();
                var oreAppearance = Assert.Single(
                    oreView.FindControl<StackPanel>("OreTabsHost")!.Children.OfType<StackPanel>(),
                    panel => panel.Name == "AppearancePanel");
                var nekoButton = oreAppearance.FindControl<ToggleButton>("UiStyleNekoButton");
                Assert.NotNull(nekoButton);
                nekoButton!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                for (int attempt = 0; attempt < 60 && ThemeManager.IsOreUI; attempt++)
                {
                    Dispatcher.UIThread.RunJobs();
                    Thread.Sleep(20);
                }
                Assert.False(ThemeManager.IsOreUI);

                for (int attempt = 0; attempt < 60; attempt++)
                {
                    Dispatcher.UIThread.RunJobs();
                    pages = (Dictionary<string, Control>)typeof(MainWindow)
                        .GetField("_pageCache", BindingFlags.NonPublic | BindingFlags.Instance)!
                        .GetValue(window)!;
                    if (pages.TryGetValue("settings", out var candidate) && !ReferenceEquals(candidate, oreView)) break;
                    Thread.Sleep(20);
                }
                var nekoView2 = Assert.IsType<SettingsView>(pages["settings"]);
                nekoView2.ShowAppearanceTab();
                Dispatcher.UIThread.RunJobs();

                var appearance = Assert.Single(
                    nekoView2.FindControl<StackPanel>("TabsHost")!.Children.OfType<StackPanel>(),
                    panel => panel.Name == "AppearancePanel");
                var toggle = appearance.FindControl<ToggleSwitch>("PanelBlurToggle");
                Assert.NotNull(toggle);
                Assert.True(toggle!.IsChecked);
                Assert.True(GlassEffects.BlurActive);

                toggle.IsChecked = false;
                for (int attempt = 0; attempt < 40 && GlassEffects.BlurActive; attempt++)
                {
                    Dispatcher.UIThread.RunJobs();
                    Thread.Sleep(20);
                }
                Assert.False(LocalSettings.Current.PanelBlur);
                Assert.False(GlassEffects.Enabled);
                Assert.False(GlassEffects.BlurActive);

                toggle.IsChecked = true;
                for (int attempt = 0; attempt < 40 && !GlassEffects.BlurActive; attempt++)
                {
                    Dispatcher.UIThread.RunJobs();
                    Thread.Sleep(20);
                }
                Assert.True(LocalSettings.Current.PanelBlur);
                Assert.True(GlassEffects.Enabled);
                Assert.True(GlassEffects.BlurActive);
            }
            finally
            {
                RestoreLifetime(oldLifetime);
                window?.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void NekoPanelBlurToggleWorksAfterStartingFromOreUi()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env("panel-blur-from-oreui");
            MainWindow? window = null;
            object? oldLifetime = null;
            try
            {
                var settings = LocalSettings.Current;
                settings.UiAnimations = false;
                settings.Theme = "dark";
                settings.UiStyle = "oreui";
                settings.PanelBlur = true;
                settings.PanelOpacity = 100;
                ThemeManager.Apply("dark", "klein");

                window = new MainWindow { AnimationsEnabled = false, Width = 1000, Height = 700 };
                window.Show();
                Dispatcher.UIThread.RunJobs();
                oldLifetime = InstallHeadlessLifetime(window);
                if (Application.Current?.ApplicationLifetime is not ClassicDesktopStyleApplicationLifetime lifetime)
                    throw new Xunit.Sdk.XunitException("需要桌面生命周期");
                lifetime.MainWindow = window;

                window.Navigate("settings");
                Dispatcher.UIThread.RunJobs();
                var pages = (Dictionary<string, Control>)typeof(MainWindow)
                    .GetField("_pageCache", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .GetValue(window)!;
                var oreView = Assert.IsType<SettingsView>(pages["settings"]);
                oreView.ShowAppearanceTab();
                Dispatcher.UIThread.RunJobs();
                var oreAppearance = Assert.Single(
                    oreView.FindControl<StackPanel>("OreTabsHost")!.Children.OfType<StackPanel>(),
                    panel => panel.Name == "AppearancePanel");
                var nekoButton = oreAppearance.FindControl<ToggleButton>("UiStyleNekoButton");
                Assert.NotNull(nekoButton);
                nekoButton!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                for (int attempt = 0; attempt < 60 && ThemeManager.IsOreUI; attempt++)
                {
                    Dispatcher.UIThread.RunJobs();
                    Thread.Sleep(20);
                }
                Assert.False(ThemeManager.IsOreUI);

                for (int attempt = 0; attempt < 60; attempt++)
                {
                    Dispatcher.UIThread.RunJobs();
                    pages = (Dictionary<string, Control>)typeof(MainWindow)
                        .GetField("_pageCache", BindingFlags.NonPublic | BindingFlags.Instance)!
                        .GetValue(window)!;
                    if (pages.TryGetValue("settings", out var candidate) && !ReferenceEquals(candidate, oreView)) break;
                    Thread.Sleep(20);
                }
                var nekoView = Assert.IsType<SettingsView>(pages["settings"]);
                nekoView.ShowAppearanceTab();
                Dispatcher.UIThread.RunJobs();
                var appearance = Assert.Single(
                    nekoView.FindControl<StackPanel>("TabsHost")!.Children.OfType<StackPanel>(),
                    panel => panel.Name == "AppearancePanel");
                var toggle = appearance.FindControl<ToggleSwitch>("PanelBlurToggle");
                Assert.NotNull(toggle);
                Assert.True(toggle!.IsChecked);
                Assert.True(GlassEffects.BlurActive);

                toggle.IsChecked = false;
                for (int attempt = 0; attempt < 40 && GlassEffects.BlurActive; attempt++)
                {
                    Dispatcher.UIThread.RunJobs();
                    Thread.Sleep(20);
                }
                Assert.False(LocalSettings.Current.PanelBlur);
                Assert.False(GlassEffects.Enabled);
                Assert.False(GlassEffects.BlurActive);

                toggle.IsChecked = true;
                for (int attempt = 0; attempt < 40 && !GlassEffects.BlurActive; attempt++)
                {
                    Dispatcher.UIThread.RunJobs();
                    Thread.Sleep(20);
                }
                Assert.True(LocalSettings.Current.PanelBlur);
                Assert.True(GlassEffects.Enabled);
                Assert.True(GlassEffects.BlurActive);
            }
            finally
            {
                RestoreLifetime(oldLifetime);
                window?.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }
}
