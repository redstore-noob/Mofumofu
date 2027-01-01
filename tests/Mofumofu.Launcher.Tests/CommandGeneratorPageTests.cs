using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using Xunit;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 指令生成器：工作室式三栏布局（命令库 / 参数工作区 / 实时输出与历史）、
/// 参数实时预览、收藏状态与各语言文案完整性。
/// </summary>
[Collection("AgentSettings")]
[Trait("Category", "UI")]
public sealed class CommandGeneratorPageTests
{
    private sealed class Env : IDisposable
    {
        public readonly string Root = Path.Combine(AppContext.BaseDirectory, "test-data", "cmdgen-" + Guid.NewGuid().ToString("N"));
        private readonly string _oldDataRoot = YamlRead.DataRoot;
        private readonly bool _oldSuppress = LocalSettings.SuppressPersistence;
        private readonly string _oldTheme = LocalSettings.Current.Theme;
        private readonly bool _oldAnimations = UiAnimations.Enabled;
        private readonly string _oldSpecId = LocalSettings.Current.CreatorCommandSpecId;
        private readonly string _oldCategory = LocalSettings.Current.CreatorCommandCategory;
        private readonly bool _oldFavoritesTab = LocalSettings.Current.CreatorCommandFavoritesTab;

        public Env(string specId = "summon")
        {
            Directory.CreateDirectory(Root);
            YamlRead.DataRoot = Root;
            LocalSettings.SuppressPersistence = true;
            UiAnimations.Enabled = false;
            ThemeManager.Apply("dark", LocalSettings.Current.AccentColor);
            L.Initialize();
            L.SetLanguage("zh-CN");

            LocalSettings.Current.CreatorCommandSpecId = specId;
            LocalSettings.Current.CreatorCommandCategory = "all";
            LocalSettings.Current.CreatorCommandFavoritesTab = false;
        }

        public void Dispose()
        {
            LocalSettings.Current.CreatorCommandSpecId = _oldSpecId;
            LocalSettings.Current.CreatorCommandCategory = _oldCategory;
            LocalSettings.Current.CreatorCommandFavoritesTab = _oldFavoritesTab;
            LocalSettings.SuppressPersistence = _oldSuppress;
            UiAnimations.Enabled = _oldAnimations;
            ThemeManager.Apply(_oldTheme, LocalSettings.Current.AccentColor);
            YamlRead.DataRoot = _oldDataRoot;
            try
            {
                if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private const double HostWidth = 1400;
    private const double HostHeight = 900;

    private static void Relayout(Window window, double width = HostWidth, double height = HostHeight)
    {
        window.Width = width;
        window.Height = height;
        window.Measure(new Size(width, height));
        window.Arrange(new Rect(0, 0, width, height));
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>模拟主窗口的页容器：四周留白 + 渐变背景，让截图和真实外观一致。</summary>
    private static Window Host(Control page, double width = HostWidth, double height = HostHeight)
    {
        var frame = new Border
        {
            Background = ThemeTokens.Brush("NekoBackgroundBrush"),
            Padding = new Thickness(20, 16, 20, 12),
            Child = page,
        };
        var window = new Window
        {
            Width = width,
            Height = height,
            Background = ThemeTokens.Brush("NekoBackgroundBrush"),
            Content = frame,
        };
        window.Show();
        Relayout(window, width, height);
        return window;
    }

    private static T Named<T>(Visual root, string name) where T : Control
    {
        T? control = root.GetVisualDescendants().OfType<T>().FirstOrDefault(item => item.Name == name);
        Assert.NotNull(control);
        return control!;
    }

    private static string OutputText(Visual page) =>
        UiText.Of(Named<SelectableTextBlock>(page, "CommandOutputText"));

    private static void Click(Control control)
    {
        control.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Mofumofu.slnx"))) return dir.FullName;
            dir = dir.Parent;
        }

        throw new InvalidOperationException("找不到仓库根目录（Mofumofu.slnx）");
    }

    private static void Shot(Window window, string name)
    {
        string? dir = Environment.GetEnvironmentVariable("MOFU_CMD_SHOTS");
        if (string.IsNullOrWhiteSpace(dir)) return;
        Directory.CreateDirectory(dir);
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        frame!.Save(Path.Combine(dir, name + ".png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
    }

    [Fact]
    public void CapturesStudioLayoutAtWideAndNarrowWidths()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env("summon");
            var page = new CommandGeneratorPage();
            Window window = Host(page);
            Shot(window, "summon-1400x900");

            var root = Named<Grid>(page, "CommandGeneratorRoot");
            var main = Named<Grid>(page, "CommandMainGrid");
            var catalog = Named<Border>(page, "CommandCatalogCard");
            var workspace = Named<Border>(page, "CommandWorkspaceCard");
            var output = Named<Border>(page, "CommandOutputCard");
            var history = Named<Border>(page, "CommandHistoryCard");

            Assert.True(root.IsVisible && main.IsVisible);
            Assert.True(catalog.IsVisible && workspace.IsVisible && output.IsVisible && history.IsVisible);
            Assert.True(catalog.Bounds.Width > 180);
            Assert.True(workspace.Bounds.Width > 500);
            Assert.True(output.Bounds.Width > 250);

            Relayout(window, 980, 680);
            Shot(window, "summon-980x680");
            Assert.True(catalog.IsVisible && workspace.IsVisible && output.IsVisible && history.IsVisible);
            Assert.True(catalog.Bounds.Width >= 180);
            Assert.True(workspace.Bounds.Width >= 300);
            Assert.True(output.Bounds.Width >= 250);
            Assert.Equal(catalog.Bounds.Left + catalog.Bounds.Width + 12, workspace.Bounds.Left, 1);
            Point? outputOrigin = output.TranslatePoint(new Point(0, 0), main);
            Assert.NotNull(outputOrigin);
            Assert.Equal(workspace.Bounds.Left + workspace.Bounds.Width + 12, outputOrigin!.Value.X, 1);

            window.Close();
        });
    }

    [Fact]
    public void EditingParametersUpdatesOutputNamespaceFavoriteAndReset()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env("summon");
            var page = new CommandGeneratorPage();
            Window window = Host(page);
            try
            {
                Assert.Equal("/summon minecraft:pig ~ ~ ~", OutputText(page));

                // 坐标输入框改动后，右侧预览必须立刻跟着变。
                var coords = page.GetVisualDescendants().OfType<TextBox>().First(box => box.Text == "~ ~ ~");
                coords.Text = "1 64 2";
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("/summon minecraft:pig 1 64 2", OutputText(page));
                Shot(window, "summon-edited-1400x900");

                // 收藏按钮要能真正切换成「已收藏」，并把手上的命令写进收藏存储。
                var favorite = Named<Button>(page, "CommandFavoriteButton");
                Assert.DoesNotContain("已收藏", UiText.Of(favorite));
                Click(favorite);
                Assert.Contains("已收藏", UiText.Of(favorite));
                string store = Path.Combine(env.Root, YamlRead.DataDirectoryName, "creator", "commands.json");
                Assert.True(File.Exists(store));
                Assert.Contains("/summon minecraft:pig 1 64 2", File.ReadAllText(store));
                Shot(window, "summon-favorited-1400x900");

                // 命名空间开关：关闭后实体 ID 不带 minecraft: 前缀，重新打开后恢复。
                var ns = Named<CheckBox>(page, "CommandNamespaceCheck");
                Assert.True(ns.IsChecked == true);
                ns.IsChecked = false;
                Click(ns);
                Assert.Equal("/summon pig 1 64 2", OutputText(page));
                ns.IsChecked = true;
                Click(ns);
                Assert.Equal("/summon minecraft:pig 1 64 2", OutputText(page));

                // 重置回到默认参数，收藏状态按当前命令重新计算。
                Click(Named<Button>(page, "CommandResetButton"));
                Assert.Equal("/summon minecraft:pig ~ ~ ~", OutputText(page));
                Assert.DoesNotContain("已收藏", UiText.Of(favorite));
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void SearchingFiltersCatalogAndUpdatesCountChip()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env("summon");
            var page = new CommandGeneratorPage();
            Window window = Host(page);
            try
            {
                var catalog = Named<Border>(page, "CommandCatalogCard");
                var count = Named<TextBlock>(page, "CommandCatalogCount");
                int total = CommandSpecs.All.Count;
                Assert.Equal(L.T("Creator.Command.CatalogCount", "{0} 条命令", total), count.Text);

                var search = catalog.GetVisualDescendants().OfType<TextBox>().First();
                search.Text = "gamerule";
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(L.T("Creator.Command.CatalogCount", "{0} 条命令", 1), count.Text);
                string filtered = UiText.Of(catalog);
                Assert.Contains("/gamerule", filtered);
                Assert.DoesNotContain("/give", filtered);
                Shot(window, "search-gamerule-1400x900");

                search.Text = "zzzz-not-a-command";
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(L.T("Creator.Command.CatalogCount", "{0} 条命令", 0), count.Text);
                Assert.Contains(L.T("Creator.Command.List.Empty", "没有匹配的命令"), UiText.Of(catalog));

                search.Text = string.Empty;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(L.T("Creator.Command.CatalogCount", "{0} 条命令", total), count.Text);
                Assert.Contains("/give", UiText.Of(catalog));
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void CommandWithoutFieldsStillShowsHintAndStaysUsable()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env("kill");
            var page = new CommandGeneratorPage();
            Window window = Host(page);
            try
            {
                Assert.Contains(L.T("Creator.Command.NoParams", "无额外参数"), UiText.Of(page));
                Assert.StartsWith("/kill", OutputText(page));
                Assert.Contains("/kill", UiText.Of(Named<Border>(page, "CommandWorkspaceCard")));
                Shot(window, "kill-1400x900");

                Relayout(window, 980, 680);
                Shot(window, "kill-980x680");
                Assert.True(Named<Border>(page, "CommandCatalogCard").Bounds.Width >= 180);
                Assert.True(Named<Border>(page, "CommandOutputCard").Bounds.Width >= 250);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void GivePageKeepsStudioLayoutWithIndependentlyScrollableForm()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env("give");
            var page = new CommandGeneratorPage();
            Window window = Host(page);
            try
            {
                var workspace = Named<Border>(page, "CommandWorkspaceCard");
                var output = Named<Border>(page, "CommandOutputCard");
                Assert.Contains("/give", UiText.Of(workspace));
                Assert.Contains("物品组件", UiText.Of(page));
                Assert.Equal("/give @p minecraft:diamond_sword", OutputText(page));
                Shot(window, "give-1400x900");

                Relayout(window, 980, 680);
                Shot(window, "give-980x680");

                // 中间参数区独立滚动：内容比视口高时，滚动不会带动两侧栏或整体页面。
                var formScroll = Named<ScrollViewer>(page, "CommandFormScroll");
                Assert.True(formScroll.Extent.Height > formScroll.Viewport.Height);
                double catalogTop = Named<Border>(page, "CommandCatalogCard").Bounds.Top;
                formScroll.Offset = new Vector(0, formScroll.Extent.Height);
                Dispatcher.UIThread.RunJobs();
                Assert.True(formScroll.Offset.Y > 0);
                Assert.Equal(catalogTop, Named<Border>(page, "CommandCatalogCard").Bounds.Top);
                Shot(window, "give-980x680-scrolled");

                var main = Named<Grid>(page, "CommandMainGrid");
                Point? origin = output.TranslatePoint(new Point(0, 0), main);
                Assert.NotNull(origin);
                Assert.True(origin!.Value.X + output.Bounds.Width <= main.Bounds.Width + 1);
                Assert.True(workspace.Bounds.Width >= 300);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void NewLayoutStringsExistInEveryLocale()
    {
        string root = RepoRoot();
        // 工具栏副标题与状态栏教程式提示已移除，只保留页面实际用到的文案键。
        string[] keys = { "CatalogCount", "NoParams", "Shortcut", "Starred", "Title" };
        string localization = Path.Combine(root, "Mofumofu.Launcher", "Localization");
        string[] locales = { "zh-CN", "zh-TW", "en-US", "ja-JP", "de-DE", "ru-RU", "eo" };
        foreach (var locale in locales)
        {
            string path = Path.Combine(localization, locale, "Creator.json");
            Assert.True(File.Exists(path), "缺少语言文件：" + locale);
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            foreach (var key in keys)
            {
                string full = "Creator.Command." + key;
                Assert.True(doc.RootElement.TryGetProperty(full, out var value) && value.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(value.GetString()), $"{locale} 缺少 {full}");
            }
        }
    }

    [Fact]
    public void AutocompleteOpensWhileTypingButNotOnFirstRender()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env("summon");
            var page = new CommandGeneratorPage();
            Window window = Host(page);
            try
            {
                // 页面首次显示时不能有建议弹层抢走视线。
                Assert.DoesNotContain(page.GetLogicalDescendants().OfType<Popup>(), popup => popup.IsOpen);

                // 但用户真的在实体 ID 里输入时，自动补全仍然要弹出。
                var entity = page.GetVisualDescendants().OfType<TextBox>().First(box => box.Text == "pig");
                entity.Focus();
                Dispatcher.UIThread.RunJobs();
                Assert.True(entity.IsFocused);
                entity.Text = "dia";
                Dispatcher.UIThread.RunJobs();
                Assert.Contains(page.GetLogicalDescendants().OfType<Popup>(), popup => popup.IsOpen);
                Dispatcher.UIThread.RunJobs();
                using var warmup = window.CaptureRenderedFrame();

                // 只有标题是不够的：建议项必须真的有高度，用户才能点中。
                var suggestions = page.GetLogicalDescendants().OfType<ListBox>().First(list => list.ItemCount > 0);
                Assert.Equal(2, suggestions.ItemCount);
                Assert.True(suggestions.Bounds.Height > 40, $"建议列表高度只有 {suggestions.Bounds.Height}");
                Shot(window, "summon-autocomplete-1400x900");

                IRetainedPage retained = page;
                retained.DeactivatePage();
                Assert.DoesNotContain(page.GetLogicalDescendants().OfType<Popup>(), popup => popup.IsOpen);
                retained.ActivatePage();
                Assert.Equal("dia", entity.Text);
            }
            finally
            {
                window.Close();
            }
        });
    }
}
