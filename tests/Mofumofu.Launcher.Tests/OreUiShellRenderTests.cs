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
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Wallpaper;
using Mofumofu.Launcher.Views;
using Mofumofu.Skin3D;
using NekoUI.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// OreUI 真实主窗口的渲染证据：深 / 浅色、工具页、壁纸以及切回 NekoUI 后的外观。
/// 每张截图写到测试输出目录，供人工复核 OreUI 是否接近官方界面而不是只看合成控件样本。
/// </summary>
[Trait("Category", "UI")]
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

            // 切回深色后进入独立工具页，验证真实工具页在 OreUI 下的渲染。
            LocalSettings.Current.Theme = "dark";
            ThemeManager.Apply("dark", "klein");
            Dispatcher.UIThread.RunJobs();
            string toolPageId = ToolPages.PageId(CreatorToolCatalog.Tools[0].Id);
            window.Navigate(toolPageId);
            Dispatcher.UIThread.RunJobs();
            var pages = RawField<Dictionary<string, Control>>(window, "_pageCache");
            Assert.True(pages.ContainsKey(toolPageId));
            Assert.False(pages.ContainsKey("creator"));
            SaveFrame(window, "oreui-tools-page.png");

            // 回首页并开启壁纸：OreUI 壁纸分支在主窗口内生效，背景透明露出壁纸。
            window.Navigate("home");
            Dispatcher.UIThread.RunJobs();
            WallpaperDefaults.EnsureSeeded();
            string imagePath = Path.Combine(WallpaperDefaults.WallpaperDirectory, "2.png");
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

    [Fact]
    public void HomeSkinWidgetShowsSelectedAccountInOreUiDarkAndLight()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new RenderEnv("OrePreview");
            var originalSnapshot = SelectedSkinState.Current;
            try
            {
                byte[] png = File.ReadAllBytes(AssetPath("alex.png"));
                var texture = new SkinTexture(
                    "OrePreview",
                    "data:image/png;base64," + Convert.ToBase64String(png),
                    null,
                    Slim: true,
                    Source: "oreui-render-test");
                SelectedSkinState.Publish("OrePreview", texture, modelOverride: true);

                MainWindow window = env.Window;
                Assert.True(WaitForSkin(window), "主页皮肤小组件应加载并显示当前所选账号的 3D 皮肤");

                var viewer = window.GetVisualDescendants().OfType<SkinView3D>().Single(v => v.HasSkin);
                Assert.Equal(SkinModel.Slim, viewer.ResolvedModel);
                Assert.True(viewer.IsVisible);
                Assert.True(viewer.Bounds.Width > 80 && viewer.Bounds.Height > 80);
                Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "OrePreview");
                Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "纤细模型");
                SaveFrame(window, "oreui-home-skin-dark.png");

                LocalSettings.Current.Theme = "light";
                ThemeManager.Apply("light", "klein");
                Dispatcher.UIThread.RunJobs();
                Assert.True(WaitForSkin(window), "浅色主题重建小组件后应仍显示当前账号的 3D 皮肤");
                var lightViewer = window.GetVisualDescendants().OfType<SkinView3D>().Single(v => v.HasSkin);
                Assert.Equal(SkinModel.Slim, lightViewer.ResolvedModel);
                Assert.True(lightViewer.IsVisible);
                SaveFrame(window, "oreui-home-skin-light.png");
            }
            finally
            {
                if (originalSnapshot is null) SelectedSkinState.Clear();
                else SelectedSkinState.Publish(originalSnapshot.AccountName, originalSnapshot.Texture,
                    originalSnapshot.ModelOverride);
            }
        });
    }

    private static string AssetPath(string fileName)
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (!File.Exists(Path.Combine(dir.FullName, "Mofumofu.slnx"))) continue;
            return Path.Combine(dir.FullName, "Mofumofu.Launcher", "Assets", "Skins", fileName);
        }
        throw new FileNotFoundException("找不到仓库根目录或内置皮肤：" + fileName);
    }

    private static bool WaitForSkin(MainWindow window)
    {
        for (int attempt = 0; attempt < 120; attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            if (window.GetVisualDescendants().OfType<SkinView3D>().Any(viewer => viewer.HasSkin))
                return true;
            Thread.Sleep(50);
        }
        return false;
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
        frame!.Save(path, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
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
        private readonly int _originalLayoutVersion;
        private readonly int _originalActivePage;
        private readonly int _originalGridColumns;
        private readonly int _originalGridRows;
        private readonly bool _originalFreeScroll;
        private readonly string _originalSelectedAccount;
        private readonly List<DesktopWidgetPage> _originalPages;
        private readonly List<DesktopWidgetPlacement> _originalWidgets;
        public MainWindow Window { get; }

        public RenderEnv(string? previewAccount = null)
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
            _originalLayoutVersion = _settings.DesktopLayoutVersion;
            _originalActivePage = _settings.ActiveDesktopWidgetPage;
            _originalGridColumns = _settings.HomeGridColumns;
            _originalGridRows = _settings.HomeGridRows;
            _originalFreeScroll = _settings.HomeFreeScroll;
            _originalSelectedAccount = _settings.SelectedAccountName;
            _originalPages = ClonePages(_settings.DesktopWidgetPages);
            _originalWidgets = ClonePlacements(_settings.DesktopWidgets);
            _settings.DesktopWidgetPages = ClonePages(_originalPages);
            _settings.DesktopWidgets = ClonePlacements(_originalWidgets);

            _root = Directory.CreateDirectory(Path.Combine(
                AppContext.BaseDirectory, "test-data", "oreui-shell-" + Guid.NewGuid().ToString("N")));
            // 同时隔离凭据库目录：只改 DataRoot 会让快照回读真实 %APPDATA%\Mofumofu 账号，
            // 本机有残留账号时 MainWindow 会把测试设定的 SelectedAccountName 覆盖成真实库里的第一个账号。
            MofuCore.Account.MinecraftTokenCrypto.SetDefaultStorageDirectoryForTests(
                Path.Combine(_root.FullName, "vault"));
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

            if (previewAccount is not null)
            {
                var widgets = new List<DesktopWidgetPlacement>
                {
                    new() { Id = "clock", X = 16, Y = 0, W = 4, H = 2 },
                    new() { Id = "calendar", X = 11, Y = 0, W = 5, H = 4 },
                    new() { Id = "countdown", X = 1, Y = 4, W = 4, H = 3 },
                    new() { Id = "luck", X = 16, Y = 3, W = 4, H = 3 },
                    new() { Id = "skin", X = 5, Y = 4, W = 4, H = 4 },
                };
                _settings.DesktopWidgetPages = new List<DesktopWidgetPage>
                {
                    new() { Id = "page-1", Name = "1", Widgets = widgets },
                };
                _settings.DesktopWidgets = widgets;
                _settings.ActiveDesktopWidgetPage = 0;
                _settings.DesktopLayoutVersion = 5;
                _settings.SelectedAccountName = previewAccount;
                GameState.ClearAccount();
            }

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
            _settings.DesktopLayoutVersion = _originalLayoutVersion;
            _settings.ActiveDesktopWidgetPage = _originalActivePage;
            _settings.HomeGridColumns = _originalGridColumns;
            _settings.HomeGridRows = _originalGridRows;
            _settings.HomeFreeScroll = _originalFreeScroll;
            MofuCore.Account.MinecraftTokenCrypto.SetDefaultStorageDirectoryForTests(null);
            _settings.SelectedAccountName = _originalSelectedAccount;
            _settings.DesktopWidgetPages = ClonePages(_originalPages);
            _settings.DesktopWidgets = ClonePlacements(_originalWidgets);
            GameState.ClearAccount();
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

        private static List<DesktopWidgetPage> ClonePages(IEnumerable<DesktopWidgetPage> pages) =>
            pages.Select(page => new DesktopWidgetPage
            {
                Id = page.Id,
                Name = page.Name,
                Widgets = ClonePlacements(page.Widgets),
            }).ToList();

        private static List<DesktopWidgetPlacement> ClonePlacements(IEnumerable<DesktopWidgetPlacement> widgets) =>
            widgets.Select(widget => new DesktopWidgetPlacement
            {
                Id = widget.Id,
                X = widget.X,
                Y = widget.Y,
                W = widget.W,
                H = widget.H,
            }).ToList();
    }
}
