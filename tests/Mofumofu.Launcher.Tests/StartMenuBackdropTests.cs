using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using MofuCore.Config;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Wallpaper;
using NekoUI.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 全屏开始菜单（启动台）背景遮罩的求解规则：默认开启；有毛玻璃用玻璃底 + 模糊，
/// 没有毛玻璃时深色主题用黑色、浅色主题用白色半透明遮罩（只罩住一部分，不是全不透明）。
/// </summary>
public sealed class StartMenuBackdropTests
{
    private static StartMenuBackdropContext Context(
        bool mask = true,
        bool panelBlur = true,
        bool glassEffects = true,
        bool oreUi = false,
        bool light = false,
        bool wallpaper = false,
        bool inApp = true) =>
        new(mask, panelBlur, glassEffects, oreUi, light, wallpaper, inApp);

    [Fact]
    public void MaskSetting_DefaultsToEnabled_ForNewAndLegacySettings()
    {
        // 新配置：全屏开始菜单本身仍默认关闭，但它的遮罩默认开启，用户一开全屏就有遮罩。
        var fresh = new LocalSettings();
        Assert.False(fresh.StartMenuFullscreen);
        Assert.True(fresh.StartMenuFullscreenMask);

        // 老配置里没有这个键：反序列化后保持默认开启。
        LocalSettings legacy = LocalSettings.DeserializeFromYaml("Theme: dark\nStartMenuFullscreen: true\n");
        Assert.True(legacy.StartMenuFullscreen);
        Assert.True(legacy.StartMenuFullscreenMask);

        // 用户显式关掉：序列化 / 反序列化后必须保持关闭。
        LocalSettings disabled = LocalSettings.DeserializeFromYaml("StartMenuFullscreenMask: false\n");
        Assert.False(disabled.StartMenuFullscreenMask);
        string yaml = LocalSettings.SerializeToYaml(new LocalSettings { StartMenuFullscreenMask = false });
        Assert.False(LocalSettings.DeserializeFromYaml(yaml).StartMenuFullscreenMask);
        Assert.True(LocalSettings.DeserializeFromYaml(LocalSettings.SerializeToYaml(new LocalSettings())).StartMenuFullscreenMask);
    }

    [Theory]
    [InlineData(false, false, false)] // 默认没有壁纸：主窗口渐变底仍可采样，玻璃可用
    [InlineData(true, true, false)]   // 应用内图片 / 轮播壁纸：毛玻璃可采样
    [InlineData(false, false, true)]  // 浅色主题同样用玻璃底，颜色由 NekoGlassBrush 令牌决定
    public void Glass_IsUsed_WhenFrostedGlassIsActive(bool wallpaper, bool inApp, bool light)
    {
        StartMenuBackdropContext context = Context(wallpaper: wallpaper, inApp: inApp, light: light);

        Assert.True(StartMenuBackdrop.IsGlassAvailable(context));
        StartMenuBackdropDecision decision = StartMenuBackdrop.Resolve(context);

        Assert.Equal(StartMenuBackdropMode.Glass, decision.Mode);
        Assert.Equal(StartMenuBackdrop.GlassBrushKey, decision.BrushKey);
        Assert.Equal("NekoGlassBrush", decision.BrushKey);
        Assert.True(decision.ApplyBlur);
        Assert.True(decision.BlurRadius > 0);
        Assert.Equal(GlassEffects.BlurRadius, decision.BlurRadius);
        Assert.Equal(StartMenuBackdrop.BlurRadius, decision.BlurRadius);
        Assert.Equal(StartMenuBackdrop.GlassTintOpacity, decision.TintOpacity);
        Assert.Equal(light, decision.IsLight);
    }

    [Theory]
    [InlineData(true, true, true, false, true)]   // OreUI 官方硬边风格没有毛玻璃
    [InlineData(false, false, true, false, true)] // 面板毛玻璃开关关闭
    [InlineData(false, true, false, false, true)] // 全局玻璃效果未启用
    [InlineData(false, true, true, true, false)]  // 视频壁纸画在独立窗口，主窗口采样不到
    public void Scrim_IsUsed_WhenFrostedGlassIsUnavailable(
        bool oreUi, bool panelBlur, bool glassEffects, bool wallpaper, bool inApp)
    {
        StartMenuBackdropContext context = Context(
            oreUi: oreUi, panelBlur: panelBlur, glassEffects: glassEffects, wallpaper: wallpaper, inApp: inApp);

        Assert.False(StartMenuBackdrop.IsGlassAvailable(context));
        StartMenuBackdropDecision decision = StartMenuBackdrop.Resolve(context);

        Assert.Equal(StartMenuBackdropMode.Scrim, decision.Mode);
        Assert.Equal(string.Empty, decision.BrushKey);
        Assert.False(decision.ApplyBlur);
        Assert.Equal(0, decision.BlurRadius);
        // 半透明：既压住背景，也不把背景完全遮死。
        Assert.InRange(decision.TintOpacity, 0.25, 0.75);
        Assert.Equal(StartMenuBackdrop.ScrimOpacityFor(decision.IsLight), decision.TintOpacity);
    }

    [Fact]
    public void Scrim_IsBlackInDarkTheme_AndWhiteInLightTheme_WithPartialCoverage()
    {
        StartMenuBackdropDecision dark = StartMenuBackdrop.Resolve(Context(oreUi: true, light: false));
        StartMenuBackdropDecision light = StartMenuBackdrop.Resolve(Context(oreUi: true, light: true));

        Assert.Equal(StartMenuBackdropMode.Scrim, dark.Mode);
        Assert.Equal(StartMenuBackdropMode.Scrim, light.Mode);
        Assert.False(dark.IsLight);
        Assert.True(light.IsLight);

        Assert.Equal(StartMenuBackdrop.DarkScrimOpacity, dark.TintOpacity);
        Assert.Equal(StartMenuBackdrop.LightScrimOpacity, light.TintOpacity);
        Assert.InRange(StartMenuBackdrop.DarkScrimOpacity, 0.25, 0.75);
        Assert.InRange(StartMenuBackdrop.LightScrimOpacity, 0.25, 0.75);

        Assert.Equal(Colors.Black, StartMenuBackdrop.ResolveScrimBaseColor(false));
        Assert.Equal(Colors.White, StartMenuBackdrop.ResolveScrimBaseColor(true));

        Color darkColor = StartMenuBackdrop.ResolveScrimColor(false);
        Color lightColor = StartMenuBackdrop.ResolveScrimColor(true);
        // 0.46 * 255 = 117.3 → 117；0.55 * 255 = 140.25 → 140。
        Assert.Equal(Color.FromArgb(117, 0, 0, 0), darkColor);
        Assert.Equal(Color.FromArgb(140, 255, 255, 255), lightColor);
        Assert.InRange(darkColor.A, (byte)1, (byte)254);
        Assert.InRange(lightColor.A, (byte)1, (byte)254);
        Assert.NotEqual(darkColor, lightColor);
    }

    [Fact]
    public void MaskDisabled_ProducesNoBackdrop_EvenWhenGlassIsAvailable()
    {
        StartMenuBackdropDecision[] decisions =
        [
            StartMenuBackdrop.Resolve(Context(mask: false)),
            StartMenuBackdrop.Resolve(Context(mask: false, oreUi: true, light: true)),
            StartMenuBackdrop.Resolve(Context(mask: false, wallpaper: true, inApp: false)),
        ];

        foreach (StartMenuBackdropDecision decision in decisions)
        {
            Assert.Equal(StartMenuBackdropMode.Disabled, decision.Mode);
            Assert.Equal(string.Empty, decision.BrushKey);
            Assert.Equal(0, decision.TintOpacity);
            Assert.False(decision.ApplyBlur);
            Assert.Equal(0, decision.BlurRadius);
        }
    }

    [Fact]
    public void WithOpacity_BakesCoverageIntoAlpha_AndClampsOutOfRangeValues()
    {
        Assert.Equal(Color.FromArgb(117, 0, 0, 0), StartMenuBackdrop.WithOpacity(Colors.Black, 0.46));
        Assert.Equal(Color.FromArgb(140, 255, 255, 255), StartMenuBackdrop.WithOpacity(Colors.White, 0.55));
        Assert.Equal(Color.FromArgb(64, 10, 20, 30), StartMenuBackdrop.WithOpacity(Color.FromArgb(255, 10, 20, 30), 0.25));
        Assert.Equal(0, StartMenuBackdrop.WithOpacity(Colors.White, 0).A);
        Assert.Equal(0, StartMenuBackdrop.WithOpacity(Colors.Black, -1).A);
        Assert.Equal(255, StartMenuBackdrop.WithOpacity(Colors.Black, 2).A);
        // 只改 alpha，不动底色的 RGB。
        Assert.Equal(Color.FromArgb(128, 12, 34, 56), StartMenuBackdrop.WithOpacity(Color.FromArgb(255, 12, 34, 56), 0.5));
    }

    [Trait("Category", "UI")]
    [Fact]
    public void ResolveCurrent_FollowsLiveSettingsThemeAndGlassAvailability()
    {
        HeadlessUi.Run(() =>
        {
            var settings = LocalSettings.Current;
            string oldStyle = settings.UiStyle;
            string oldTheme = settings.Theme;
            bool oldMask = settings.StartMenuFullscreenMask;
            bool oldPanelBlur = settings.PanelBlur;
            bool oldGlass = GlassEffects.Enabled;
            bool oldSuppress = LocalSettings.SuppressPersistence;
            try
            {
                LocalSettings.SuppressPersistence = true;
                settings.UiStyle = "neko";
                settings.Theme = "dark";
                settings.StartMenuFullscreenMask = true;
                settings.PanelBlur = true;
                ThemeManager.Apply("dark", "klein");
                GlassEffects.SetEnabled(true);

                // 默认无壁纸 + NekoUI + 面板毛玻璃：玻璃可用，取深色 NekoGlassBrush（半透明，不是实色）。
                StartMenuBackdropDecision decision = StartMenuBackdrop.ResolveCurrent();
                Assert.Equal(StartMenuBackdropMode.Glass, decision.Mode);
                Assert.False(decision.IsLight);
                Color darkGlass = StartMenuBackdrop.ResolveGlassColor();
                Assert.Equal(Color.Parse("#B8261E19"), darkGlass);
                Assert.Equal(0xB8, darkGlass.A);
                Assert.InRange(darkGlass.A, (byte)1, (byte)254);

                // 用户关掉遮罩开关：即使玻璃可用也不铺。
                settings.StartMenuFullscreenMask = false;
                Assert.Equal(StartMenuBackdropMode.Disabled, StartMenuBackdrop.ResolveCurrent().Mode);
                settings.StartMenuFullscreenMask = true;

                // 面板毛玻璃关闭：玻璃不可用，退回深色主题的黑色半透明遮罩。
                settings.PanelBlur = false;
                GlassEffects.SetEnabled(false);
                decision = StartMenuBackdrop.ResolveCurrent();
                Assert.Equal(StartMenuBackdropMode.Scrim, decision.Mode);
                Assert.False(decision.IsLight);
                Assert.Equal(StartMenuBackdrop.DarkScrimOpacity, decision.TintOpacity);
                Assert.Equal(Color.FromArgb(117, 0, 0, 0), StartMenuBackdrop.ResolveScrimColor(decision.IsLight));

                // 浅色主题 + 关毛玻璃：白色半透明遮罩。
                ThemeManager.Apply("light", "klein");
                decision = StartMenuBackdrop.ResolveCurrent();
                Assert.Equal(StartMenuBackdropMode.Scrim, decision.Mode);
                Assert.True(decision.IsLight);
                Assert.Equal(StartMenuBackdrop.LightScrimOpacity, decision.TintOpacity);
                Assert.Equal(Color.FromArgb(140, 255, 255, 255), StartMenuBackdrop.ResolveScrimColor(decision.IsLight));

                // 浅色主题 + 毛玻璃开启：玻璃底取浅色 NekoGlassBrush（半透明白）。
                settings.PanelBlur = true;
                GlassEffects.SetEnabled(true);
                decision = StartMenuBackdrop.ResolveCurrent();
                Assert.Equal(StartMenuBackdropMode.Glass, decision.Mode);
                Color lightGlass = StartMenuBackdrop.ResolveGlassColor();
                Assert.Equal(Color.Parse("#B8FFFFFF"), lightGlass);
                Assert.Equal(0xB8, lightGlass.A);

                // OreUI 浅色主题没有毛玻璃：必须是白色遮罩，不能照搬 OrePalette 里浅色也定成实黑的 NekoBackdropDimBrush。
                settings.UiStyle = "oreui";
                ThemeManager.Apply("light", "klein");
                Assert.False(GlassEffects.BlurActive);
                decision = StartMenuBackdrop.ResolveCurrent();
                Assert.Equal(StartMenuBackdropMode.Scrim, decision.Mode);
                Assert.True(decision.IsLight);
                Assert.Equal(StartMenuBackdrop.LightScrimOpacity, decision.TintOpacity);
                Assert.Equal(Color.FromArgb(140, 255, 255, 255), StartMenuBackdrop.ResolveScrimColor(decision.IsLight));
            }
            finally
            {
                settings.UiStyle = oldStyle;
                settings.Theme = oldTheme;
                settings.StartMenuFullscreenMask = oldMask;
                settings.PanelBlur = oldPanelBlur;
                ThemeManager.Apply(oldTheme, settings.AccentColor);
                if (GlassEffects.Enabled != oldGlass) GlassEffects.SetEnabled(oldGlass);
                LocalSettings.SuppressPersistence = oldSuppress;
            }
        });
    }
}

/// <summary>
/// 真实 MainWindow 上的全屏开始菜单背景遮罩回归：打开时默认铺遮罩、毛玻璃 / 黑白遮罩按环境选择、
/// 随浮层一起收起并清理，同时不破坏页面隐去 / WebView 挂起与恢复。
/// </summary>
[Trait("Category", "UI")]
public sealed class StartMenuBackdropWindowTests
{
    [Trait("Gate", "Smoke")]
    [Fact]
    public void DefaultFullscreenLaunchpad_WithGlass_UsesBlurredGlassBackdrop_AndReleasesOnClose()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new BackdropWindowEnv("neko", "dark");
            MainWindow window = env.Window;
            var overlay = window.FindControl<Grid>("LaunchpadOverlay")!;
            var backdrop = window.FindControl<Border>("LaunchpadBackdrop")!;
            var content = window.FindControl<Grid>("LaunchpadContent")!;
            var pageHost = window.FindControl<Panel>("PageHost")!;

            Assert.True(GlassEffects.BlurActive);
            Assert.Equal(StartMenuBackdropMode.Glass, StartMenuBackdrop.ResolveCurrent().Mode);

            ClickStart(window);

            // 遮罩在背景之上、内容之下，且不拦截指针（点击空白处仍由 LaunchpadOverlay 接住来收起）。
            Assert.True(overlay.IsVisible);
            Assert.True(backdrop.IsVisible);
            Assert.True(content.IsVisible);
            Assert.False(backdrop.IsHitTestVisible);
            Assert.True(overlay.Children.IndexOf(backdrop) < overlay.Children.IndexOf(content));
            Assert.Equal(1, backdrop.Opacity);
            Assert.Same(NekoGlass.RetainedCache, backdrop.BackdropEffectCache);

            var blur = Assert.IsType<BlurEffect>(backdrop.BackdropEffect);
            Assert.Equal(GlassEffects.BlurRadius, blur.Radius);
            Assert.True(blur.Radius > 0);

            var brush = Assert.IsType<SolidColorBrush>(backdrop.Background);
            Color expectedGlass = ThemeTokens.Color("NekoGlassBrush");
            Assert.Equal(expectedGlass, brush.Color);
            Assert.Equal(0xB8, brush.Color.A);
            Assert.InRange(brush.Color.A, (byte)1, (byte)254);

            // 页面仍整体隐去并挂起 WebView，遮罩没有改变原有的背景处理。
            Assert.Equal(0, pageHost.Opacity);
            Assert.True(RawField<bool>(window, "_launchpadWebSuspended"));

            // 再点开始按钮收起：遮罩随浮层淡出后隐藏并清空，页面与 WebView 恢复。
            ClickStart(window);
            PumpUntil(() => !overlay.IsVisible);

            Assert.False(backdrop.IsVisible);
            Assert.Null(backdrop.BackdropEffect);
            Assert.Null(backdrop.BackdropEffectCache);
            Assert.Null(backdrop.Background);
            Assert.Equal(0, backdrop.Opacity);
            Assert.Equal(1, pageHost.Opacity);
            Assert.True(pageHost.IsHitTestVisible);
            Assert.False(RawField<bool>(window, "_launchpadWebSuspended"));
        });
    }

    [Fact]
    public void ClickingOutsideLaunchpadContent_ClosesOverlay_AndLeavesBackdropClean()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new BackdropWindowEnv("neko", "dark");
            MainWindow window = env.Window;
            var overlay = window.FindControl<Grid>("LaunchpadOverlay")!;
            var backdrop = window.FindControl<Border>("LaunchpadBackdrop")!;

            ClickStart(window);
            Assert.True(overlay.IsVisible);
            Assert.True(backdrop.IsVisible);

            // 点左上角空白（内容网格 Margin 之外）：应该命中 LaunchpadOverlay 并收起，而不是被遮罩吃掉。
            window.MouseDown(new Point(8, 40), MouseButton.Left);
            window.MouseUp(new Point(8, 40), MouseButton.Left);
            PumpUntil(() => !overlay.IsVisible);

            Assert.False(overlay.IsVisible);
            Assert.False(backdrop.IsVisible);
            Assert.Null(backdrop.Background);
            Assert.Null(backdrop.BackdropEffect);
        });
    }

    [Fact]
    public void OreUiWithoutGlass_FallsBackToBlackThenWhiteScrim_FollowingThemeWhileOpen()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new BackdropWindowEnv("oreui", "dark");
            MainWindow window = env.Window;
            var overlay = window.FindControl<Grid>("LaunchpadOverlay")!;
            var backdrop = window.FindControl<Border>("LaunchpadBackdrop")!;
            var content = window.FindControl<Grid>("LaunchpadContent")!;

            Assert.False(GlassEffects.BlurActive);
            Assert.Equal(StartMenuBackdropMode.Scrim, StartMenuBackdrop.ResolveCurrent().Mode);

            ClickStart(window);

            Assert.True(overlay.IsVisible);
            Assert.True(backdrop.IsVisible);
            Assert.True(content.IsVisible);
            Assert.Null(backdrop.BackdropEffect);
            Assert.Null(backdrop.BackdropEffectCache);

            // 深色主题：黑色 46% 半透明遮罩，只罩住一部分背景。
            var darkBrush = Assert.IsType<SolidColorBrush>(backdrop.Background);
            Assert.Equal(Color.FromArgb(117, 0, 0, 0), darkBrush.Color);
            Assert.InRange(darkBrush.Color.A, (byte)1, (byte)254);

            // 打开期间切到浅色主题：无需重开，遮罩立即从黑换成白（0.55 * 255 = 140）。
            ThemeManager.Apply("light", "klein");
            Dispatcher.UIThread.RunJobs();
            Assert.True(overlay.IsVisible, "仅切换深浅主题不应关掉启动台");
            Assert.True(backdrop.IsVisible);
            var lightBrush = Assert.IsType<SolidColorBrush>(backdrop.Background);
            Assert.Equal(Color.FromArgb(140, 255, 255, 255), lightBrush.Color);
            Assert.InRange(lightBrush.Color.A, (byte)1, (byte)254);
            Assert.Null(backdrop.BackdropEffect);

            ClickStart(window);
            PumpUntil(() => !overlay.IsVisible);
            Assert.False(backdrop.IsVisible);
            Assert.Null(backdrop.Background);
            Assert.Null(backdrop.BackdropEffect);
        });
    }

    [Fact]
    public void MaskTurnedOff_LeavesBackgroundUnmasked_WhilePageSuspensionStillWorks()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new BackdropWindowEnv("neko", "dark", mask: false);
            MainWindow window = env.Window;
            var overlay = window.FindControl<Grid>("LaunchpadOverlay")!;
            var backdrop = window.FindControl<Border>("LaunchpadBackdrop")!;
            var content = window.FindControl<Grid>("LaunchpadContent")!;
            var pageHost = window.FindControl<Panel>("PageHost")!;

            Assert.False(LocalSettings.Current.StartMenuFullscreenMask);
            // 毛玻璃本身仍可用，只是用户关掉了遮罩开关。
            Assert.True(GlassEffects.BlurActive);
            Assert.Equal(StartMenuBackdropMode.Disabled, StartMenuBackdrop.ResolveCurrent().Mode);

            ClickStart(window);

            Assert.True(overlay.IsVisible);
            Assert.True(content.IsVisible);
            Assert.False(backdrop.IsVisible);
            Assert.Null(backdrop.Background);
            Assert.Null(backdrop.BackdropEffect);
            Assert.Null(backdrop.BackdropEffectCache);
            Assert.Equal(0, backdrop.Opacity);

            // 页面隐去 / 挂起照旧，不因关闭遮罩而失效。
            Assert.Equal(0, pageHost.Opacity);
            Assert.True(RawField<bool>(window, "_launchpadWebSuspended"));

            ClickStart(window);
            PumpUntil(() => !overlay.IsVisible);
            Assert.False(backdrop.IsVisible);
            Assert.Null(backdrop.Background);
            Assert.Equal(1, pageHost.Opacity);
            Assert.True(pageHost.IsHitTestVisible);
            Assert.False(RawField<bool>(window, "_launchpadWebSuspended"));
        });
    }

    [Fact]
    public void NekoWithPanelBlurOff_AlsoFallsBackToBlackScrim()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new BackdropWindowEnv("neko", "dark", panelBlur: false);
            MainWindow window = env.Window;
            var overlay = window.FindControl<Grid>("LaunchpadOverlay")!;
            var backdrop = window.FindControl<Border>("LaunchpadBackdrop")!;

            Assert.False(GlassEffects.BlurActive);
            ClickStart(window);

            Assert.True(overlay.IsVisible);
            Assert.True(backdrop.IsVisible);
            Assert.Null(backdrop.BackdropEffect);
            Assert.Null(backdrop.BackdropEffectCache);
            var brush = Assert.IsType<SolidColorBrush>(backdrop.Background);
            Assert.Equal(Color.FromArgb(117, 0, 0, 0), brush.Color);

            ClickStart(window);
            PumpUntil(() => !overlay.IsVisible);
            Assert.False(backdrop.IsVisible);
            Assert.Null(backdrop.Background);
        });
    }

    private static void ClickStart(MainWindow window)
    {
        window.FindControl<Button>("StartButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static void PumpUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        Stopwatch watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeoutMs)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return;
            Thread.Sleep(20);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(condition(), "等待界面状态超时");
    }

    private static T RawField<T>(object target, string name) =>
        (T)target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(target)!;

    /// <summary>隔离的真实 MainWindow 环境：固定无壁纸，结束时恢复全部全局设置 / 主题 / 壁纸 / 动画状态。</summary>
    private sealed class BackdropWindowEnv : IDisposable
    {
        private readonly LocalSettings _settings;
        private readonly string _originalStyle;
        private readonly string _originalTheme;
        private readonly bool _originalFullscreen;
        private readonly bool _originalMask;
        private readonly bool _originalPanelBlur;
        private readonly string _originalCloseAction;
        private readonly bool _originalUiAnimations;
        private readonly bool _originalSuppress;
        private readonly bool _originalGlassEnabled;
        private readonly bool _suspended;
        private readonly bool _windowActive;
        private readonly bool _animations;
        private readonly string _oldRoot;
        private readonly DirectoryInfo _root;
        private readonly WallpaperSettings _wallpaper;
        private readonly bool _wEnabled;
        private readonly string _wMode;
        private readonly string _wCurrent;
        private readonly int _wBlur;
        private readonly int _wDim;
        private readonly int _wInterval;
        private readonly int _wLast;
        private readonly bool _wShuffle;
        private readonly List<string> _wImages;
        public MainWindow Window { get; }

        public BackdropWindowEnv(string style, string theme, bool mask = true, bool panelBlur = true)
        {
            _settings = LocalSettings.Current;
            _originalStyle = _settings.UiStyle;
            _originalTheme = _settings.Theme;
            _originalFullscreen = _settings.StartMenuFullscreen;
            _originalMask = _settings.StartMenuFullscreenMask;
            _originalPanelBlur = _settings.PanelBlur;
            _originalCloseAction = _settings.CloseAction;
            _originalUiAnimations = _settings.UiAnimations;
            _originalSuppress = LocalSettings.SuppressPersistence;
            _originalGlassEnabled = GlassEffects.Enabled;
            _suspended = UiAnimations.Suspended;
            _windowActive = UiAnimations.WindowActive;
            _animations = UiAnimations.Enabled;
            _oldRoot = YamlRead.DataRoot;

            _wallpaper = WallpaperService.Instance.Settings;
            _wEnabled = _wallpaper.Enabled;
            _wMode = _wallpaper.Mode;
            _wCurrent = _wallpaper.Current;
            _wBlur = _wallpaper.BlurPercent;
            _wDim = _wallpaper.DimPercent;
            _wInterval = _wallpaper.IntervalSeconds;
            _wLast = _wallpaper.LastIndex;
            _wShuffle = _wallpaper.Shuffle;
            _wImages = _wallpaper.Images.ToList();

            _root = Directory.CreateDirectory(Path.Combine(
                AppContext.BaseDirectory, "test-data", "start-backdrop-" + Guid.NewGuid().ToString("N")));
            YamlRead.DataRoot = _root.FullName;
            YamlRead.SetPrimaryGameDirectory(_root.CreateSubdirectory("game").FullName);

            Localization.Localization.Initialize();
            Localization.Localization.SetLanguage("zh-CN");

            UiAnimations.Suspended = false;
            LocalSettings.SuppressPersistence = true;
            // 固定成无壁纸环境：默认没有壁纸时全屏开始菜单也必须铺遮罩。
            _wallpaper.Enabled = false;
            _wallpaper.Mode = WallpaperModes.None;
            _settings.CloseAction = "exit";
            _settings.StartMenuFullscreen = true;
            _settings.StartMenuFullscreenMask = mask;
            _settings.PanelBlur = panelBlur;
            _settings.UiStyle = style;
            _settings.Theme = theme;
            ThemeManager.Apply(theme, "klein");
            GlassEffects.SetEnabled(panelBlur);

            Window = new MainWindow { AnimationsEnabled = false, Width = 1400, Height = 900 };
            Window.Show();
            Dispatcher.UIThread.RunJobs();
            Window.Measure(new Size(1400, 900));
            Window.Arrange(new Rect(0, 0, 1400, 900));
            Dispatcher.UIThread.RunJobs();
            UiAnimations.Enabled = false;
        }

        public void Dispose()
        {
            try { WallpaperService.Instance.Detach(); }
            catch { }
            try { Window.Close(); }
            catch { }
            Dispatcher.UIThread.RunJobs();

            UiAnimations.WindowActive = _windowActive;
            UiAnimations.Enabled = _animations;
            UiAnimations.Suspended = _suspended;

            _settings.CloseAction = _originalCloseAction;
            _settings.StartMenuFullscreen = _originalFullscreen;
            _settings.StartMenuFullscreenMask = _originalMask;
            _settings.PanelBlur = _originalPanelBlur;
            _settings.UiStyle = _originalStyle;
            _settings.Theme = _originalTheme;
            _settings.UiAnimations = _originalUiAnimations;
            ThemeManager.Apply(_originalTheme, _settings.AccentColor);
            if (GlassEffects.Enabled != _originalGlassEnabled) GlassEffects.SetEnabled(_originalGlassEnabled);
            LocalSettings.SuppressPersistence = _originalSuppress;

            _wallpaper.Enabled = _wEnabled;
            _wallpaper.Mode = _wMode;
            _wallpaper.Current = _wCurrent;
            _wallpaper.Images.Clear();
            _wallpaper.Images.AddRange(_wImages);
            _wallpaper.BlurPercent = _wBlur;
            _wallpaper.DimPercent = _wDim;
            _wallpaper.IntervalSeconds = _wInterval;
            _wallpaper.LastIndex = _wLast;
            _wallpaper.Shuffle = _wShuffle;
            YamlRead.DataRoot = _oldRoot;
            try { _root.Delete(recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
