using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using Mofumofu.Launcher.Localization;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Wallpaper;
using Mofumofu.Launcher.Views;
using NekoUI.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// OreUI 真实主窗口的渲染证据：深 / 浅色、工具页、壁纸以及切回 NekoUI 后的外观。
/// 每张截图写到测试输出目录，供人工复核 OreUI 是否接近官方界面而不是只看合成控件样本。
/// </summary>
public sealed class OreUiShellRenderTests
{
    [Fact]
    public void OreUiShellRendersDarkLightToolsPageWallpaperAndSwitchesToNeko()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new RenderEnv();
            MainWindow window = env.Window;

            // 深色 OreUI：真实主窗口（Home 页面 + 外壳 + 标题栏）落在官方深色底板。
            Assert.False(GlassEffects.BlurActive);
            Assert.Equal("mono", IconParkIcon.ForcedPaletteMode);
            Assert.Equal(Color.Parse("#1E1E1F"), SolidColorOf(window.Background));
            SaveFrame(window, "oreui-shell-dark.png");

            // 同窗口热切浅色：画刷原地更新，主窗口底色换成官方浅色底板。
            LocalSettings.Current.Theme = "light";
            ThemeManager.Apply("light", "klein");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Color.Parse("#E7E9EC"), SolidColorOf(window.Background));
            Assert.True(ThemeManager.IsOreUI);
            SaveFrame(window, "oreui-shell-light.png");

            // 切回深色后进入工具页，验证真实工具页在 OreUI 下的渲染。
            LocalSettings.Current.Theme = "dark";
            ThemeManager.Apply("dark", "klein");
            Dispatcher.UIThread.RunJobs();
            window.Navigate("creator");
            Dispatcher.UIThread.RunJobs();
            var pages = RawField<Dictionary<string, Control>>(window, "_pageCache");
            var creator = Assert.IsType<CreatorView>(pages["creator"]);
            Assert.True(creator.FindControl<Grid>("ListView")!.IsVisible);
            SaveFrame(window, "oreui-tools-list.png");

            creator.OpenToolById(CreatorToolCatalog.Tools[0].Id);
            Dispatcher.UIThread.RunJobs();
            Assert.True(creator.FindControl<Grid>("ToolView")!.IsVisible);
            SaveFrame(window, "oreui-tools-page.png");

            // 回首页并开启壁纸：OreUI 壁纸分支在主窗口内生效，背景透明露出壁纸。
            window.Navigate("home");
            Dispatcher.UIThread.RunJobs();
            WallpaperDefaults.EnsureSeeded();
            string imagePath = Path.Combine(WallpaperDefaults.WallpaperDirectory, "default-mofu-01.png");
            Assert.True(File.Exists(imagePath), "内置默认壁纸应释放到数据目录：" + imagePath);
            var wallpaper = WallpaperService.Instance;
            var ws = wallpaper.Settings;
            ws.Images.Clear();
            ws.Images.Add(imagePath);
            ws.Current = imagePath;
            ws.Mode = WallpaperModes.Image;
            ws.Enabled = true;
            ws.BlurPercent = 0;
            ws.DimPercent = 0;
            WallpaperService.AttachToMainWindow(window);
            wallpaper.Refresh();
            Dispatcher.UIThread.RunJobs();

            Assert.True(window.WallpaperSurface.IsVisible);
            Assert.True(WaitForWallpaperImage(window), "壁纸图片应在超时前完成解码并挂到壁纸表面");
            Assert.False(window.FindControl<Border>("BackdropLayer")!.IsVisible);
            Assert.False(window.FindControl<Border>("HeroGlowLayer")!.IsVisible);
            Assert.Equal(0, SolidColorOf(window.Background).A);
            SaveFrame(window, "oreui-shell-wallpaper.png");

            // 切回 NekoUI：壁纸继续显示，OreUI 外壳与控件皮肤撤下。
            LocalSettings.Current.UiStyle = "neko";
            LocalSettings.Current.Theme = "dark";
            ThemeManager.Apply("dark", "klein");
            Dispatcher.UIThread.RunJobs();
            Assert.False(ThemeManager.IsOreUI);
            Assert.True(window.WallpaperSurface.IsVisible);
            SaveFrame(window, "neko-shell-wallpaper.png");
        });
    }

    private static Color SolidColorOf(IBrush? brush) =>
        Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;

    private static bool WaitForWallpaperImage(MainWindow window)
    {
        for (int attempt = 0; attempt < 120; attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            if (window.WallpaperSurface.GetVisualDescendants().OfType<Image>()
                .Any(image => image.Source is not null))
            {
                return true;
            }
            Thread.Sleep(50);
        }
        return false;
    }

    private static void SaveFrame(Window window, string fileName)
    {
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        string path = Path.Combine(AppContext.BaseDirectory, fileName);
        frame!.Save(path);
        Assert.True(File.Exists(path));
    }

    private static T RawField<T>(object target, string name) =>
        (T)target.GetType().GetField(name, System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Instance)!.GetValue(target)!;

    /// <summary>独立的主窗口环境：固定壁纸关闭、隔离数据目录并在结束时完整还原。</summary>
    private sealed class RenderEnv : IDisposable
    {
        private readonly LocalSettings _settings;
        private readonly string _originalStyle;
        private readonly string _originalTheme;
        private readonly string _originalCloseAction;
        private readonly bool _originalUiAnimations;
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

        public RenderEnv()
        {
            _settings = LocalSettings.Current;
            _originalStyle = _settings.UiStyle;
            _originalTheme = _settings.Theme;
            _originalCloseAction = _settings.CloseAction;
            _originalUiAnimations = _settings.UiAnimations;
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
                AppContext.BaseDirectory, "test-data", "oreui-shell-" + Guid.NewGuid().ToString("N")));
            YamlRead.DataRoot = _root.FullName;
            YamlRead.SetPrimaryGameDirectory(_root.CreateSubdirectory("game").FullName);

            Localization.Localization.Initialize();
            Localization.Localization.SetLanguage("zh-CN");

            UiAnimations.Suspended = false;
            _wallpaper.Enabled = false;
            _wallpaper.Mode = WallpaperModes.None;
            _settings.CloseAction = "exit";
            _settings.UiStyle = "oreui";
            _settings.Theme = "dark";
            ThemeManager.Apply("dark", "klein");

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
            _settings.UiStyle = _originalStyle;
            _settings.Theme = _originalTheme;
            _settings.UiAnimations = _originalUiAnimations;
            ThemeManager.Apply(_originalTheme, _settings.AccentColor);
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
