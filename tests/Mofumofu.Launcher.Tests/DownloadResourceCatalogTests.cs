using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Download.Modrinth;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using NekoUI.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>资源列表：按资源类型区分的筛选 / 排序控件、请求参数、加载 / 空态 / 离线态与重置逻辑。</summary>
[Collection("AgentSettings")]
[Trait("Category", "UI")]
public sealed class DownloadResourceCatalogTests
{
    private const string TwoHitsJson = "{\"hits\":[" +
        "{\"project_id\":\"P7dR8mSH\",\"title\":\"Fabric API\",\"description\":\"轻量级模组开发框架\",\"icon_url\":\"\",\"project_type\":\"mod\",\"downloads\":1234567,\"follows\":4567,\"slug\":\"fabric-api\",\"categories\":[\"fabric\",\"library\"],\"display_categories\":[\"library\",\"fabric\"],\"versions\":[\"v1\"],\"date_created\":\"2024-01-01\"}," +
        "{\"project_id\":\"AANobbMI\",\"title\":\"Sodium\",\"description\":\"现代渲染优化模组\",\"icon_url\":\"\",\"project_type\":\"mod\",\"downloads\":98765,\"follows\":321,\"slug\":\"sodium\",\"categories\":[\"fabric\",\"optimization\"],\"display_categories\":[\"optimization\",\"fabric\"],\"versions\":[\"v2\"],\"date_created\":\"2024-02-02\"}" +
        "],\"offset\":0,\"limit\":20,\"total_hits\":2}";
    private const string EmptyJson = "{\"hits\":[],\"offset\":0,\"limit\":20,\"total_hits\":0}";
    private const string OneHitJson = "{\"hits\":[{\"project_id\":\"MP1\",\"title\":\"敏捷整合包\",\"description\":\"轻量整合包\",\"icon_url\":\"\",\"project_type\":\"modpack\",\"downloads\":500,\"follows\":20,\"slug\":\"agile-pack\",\"categories\":[\"fabric\"],\"display_categories\":[\"fabric\"],\"versions\":[\"v1\"],\"date_created\":\"2024-03-03\"}],\"offset\":0,\"limit\":20,\"total_hits\":1}";

    private sealed class StubHandler : HttpMessageHandler
    {
        public Func<Uri, HttpResponseMessage> Responder { get; set; } = _ => Json(TwoHitsJson);
        public List<Uri> Requests { get; } = new();

        public static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri uri = request.RequestUri!;
            Requests.Add(uri);
            return Task.FromResult(Responder(uri));
        }
    }

    private static void Pump() => Dispatcher.UIThread.RunJobs();

    private static bool WaitFor(Func<bool> condition, int timeoutMs = 5000)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeoutMs)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return true;
            Thread.Sleep(25);
        }
        Dispatcher.UIThread.RunJobs();
        return condition();
    }

    private static void Click(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static string Decode(Uri uri) => Uri.UnescapeDataString(uri.Query);

    private sealed class CatalogEnv : IDisposable
    {
        private readonly string _originalTab;
        private readonly string _originalStyle;
        private readonly string _originalTheme;
        private readonly bool _animations;
        public StubHandler Handler { get; } = new();
        public DownloadView View { get; }
        public Window Window { get; }

        public CatalogEnv()
        {
            var settings = LocalSettings.Current;
            _originalTab = settings.DownloadActiveTab;
            _originalStyle = settings.UiStyle;
            _originalTheme = settings.Theme;
            _animations = UiAnimations.Enabled;
            settings.DownloadActiveTab = "tasks";
            settings.UiStyle = "oreui";
            settings.Theme = "dark";
            ThemeManager.Apply("dark", "klein");
            UiAnimations.Enabled = false;
            ModrinthApiClient.SetHttpForTests(new HttpClient(Handler));
            ModrinthResourceSearch.SetEndpoints("https://official.test/v2", null);

            View = new DownloadView();
            Window = new Window { Width = 1400, Height = 900, Content = View };
            Window.Background = ThemeTokens.Brush("NekoBackgroundBrush");
            Window.Show();
            Relayout();
        }

        public void Relayout()
        {
            Dispatcher.UIThread.RunJobs();
            Window.Measure(new Size(Window.Width, Window.Height));
            Window.Arrange(new Rect(0, 0, Window.Width, Window.Height));
            Dispatcher.UIThread.RunJobs();
        }

        public void SelectTab(string name)
        {
            View.FindControl<NekoSideView>("SideTabs")!.SelectedItem = View.FindControl<NekoSideViewItem>("Tab" + name);
            Relayout();
        }

        public Control PanelRoot(string name) => Assert.Single(View.FindControl<Grid>(name + "Panel")!.Children);

        public void Dispose()
        {
            try
            {
                Window.Close();
                Dispatcher.UIThread.RunJobs();
            }
            catch (Exception) { }
            View.DeactivatePage();
            UiAnimations.Enabled = _animations;
            ModrinthApiClient.SetHttpForTests(null);
            ModrinthResourceSearch.ResetEndpoints();
            var settings = LocalSettings.Current;
            settings.DownloadActiveTab = _originalTab;
            settings.UiStyle = _originalStyle;
            settings.Theme = _originalTheme;
            ThemeManager.Apply(_originalTheme, settings.AccentColor);
        }
    }

    [Fact]
    public void Resource_tabs_expose_type_specific_game_version_loader_and_sort_options()
    {
        HeadlessUi.Run(() =>
        {
            Localization.Localization.Initialize();
            Localization.Localization.SetLanguage("zh-CN");
            string saved = LocalSettings.Current.DownloadActiveTab;
            try
            {
                LocalSettings.Current.DownloadActiveTab = "minecraft";
                var view = new DownloadView();
                var side = view.FindControl<NekoSideView>("SideTabs")!;
                var expectedLoaders = new Dictionary<string, string[]>
                {
                    ["Mod"] = ["全部加载器", "Fabric", "Forge", "NeoForge", "Quilt"],
                    ["Modpack"] = ["全部加载器", "Fabric", "Forge", "NeoForge", "Quilt"],
                    ["Shader"] = ["全部加载器", "Iris", "OptiFine", "Vanilla"],
                    ["ResourcePack"] = ["全部加载器", "Minecraft"],
                };
                foreach (var (name, loaders) in expectedLoaders)
                {
                    side.SelectedItem = view.FindControl<NekoSideViewItem>("Tab" + name);
                    var root = Assert.Single(view.FindControl<Grid>(name + "Panel")!.Children);
                    ComboBox gameVersion = root.FindControl<ComboBox>("GameVersionFilter")!;
                    ComboBox loader = root.FindControl<ComboBox>("LoaderFilter")!;
                    ComboBox sort = root.FindControl<ComboBox>("SortFilter")!;
                    ComboBox source = root.FindControl<ComboBox>("SourceFilter")!;
                    Assert.True(gameVersion.ItemCount > 1, name + " 应有游戏版本筛选");
                    Assert.Equal("全部版本", gameVersion.Items[0]!.ToString());
                    Assert.Equal(loaders, loader.Items.Select(item => item!.ToString()).ToArray());
                    Assert.Equal(new[] { "最相关", "下载最多", "关注最多", "最新发布", "最近更新" }, sort.Items.Select(item => item!.ToString()).ToArray());
                    Assert.Equal("下载最多", sort.SelectedItem!.ToString());
                    Assert.Equal("全部加载器", loader.SelectedItem!.ToString());
                    Assert.Equal("Modrinth", source.Items[0]!.ToString());
                    Assert.False(root.FindControl<StackPanel>("SourceFilterGroup")!.IsVisible, "只有 Modrinth 时来源选择组隐藏");
                    Assert.True(root.FindControl<StackPanel>("LoaderFilterGroup")!.IsVisible);
                    Assert.False(root.FindControl<Button>("ResetFiltersButton")!.IsVisible, "未设置筛选时重置按钮隐藏");
                    Assert.False(root.FindControl<Border>("LoadingState")!.IsVisible);
                    Assert.False(root.FindControl<StackPanel>("EmptyState")!.IsVisible);
                    Assert.False(root.FindControl<StackPanel>("OfflineState")!.IsVisible);
                    Assert.True(root.FindControl<TextBlock>("OfflineHint")!.IsVisible, "首次进入时显示加载提示");
                }
            }
            finally { LocalSettings.Current.DownloadActiveTab = saved; }
        });
    }

    [Fact]
    public void Resource_search_passes_filters_and_sort_to_modrinth_and_handles_empty_offline_and_reset()
    {
        HeadlessUi.Run(() =>
        {
            Localization.Localization.Initialize();
            Localization.Localization.SetLanguage("zh-CN");
            using var env = new CatalogEnv();
            DownloadView view = env.View;
            env.SelectTab("Mod");
            Control root = env.PanelRoot("Mod");
            ItemsControl list = root.FindControl<ItemsControl>("ResourceList")!;
            TextBlock count = root.FindControl<TextBlock>("Count")!;
            TextBlock hint = root.FindControl<TextBlock>("OfflineHint")!;
            ComboBox gameVersion = root.FindControl<ComboBox>("GameVersionFilter")!;
            ComboBox loader = root.FindControl<ComboBox>("LoaderFilter")!;
            ComboBox sort = root.FindControl<ComboBox>("SortFilter")!;
            TextBox search = root.FindControl<TextBox>("Search")!;
            Border loading = root.FindControl<Border>("LoadingState")!;
            StackPanel empty = root.FindControl<StackPanel>("EmptyState")!;
            StackPanel offline = root.FindControl<StackPanel>("OfflineState")!;
            Button reset = root.FindControl<Button>("ResetFiltersButton")!;

            Assert.True(WaitFor(() => env.Handler.Requests.Count >= 1 && list.ItemCount == 2), "首次进入 Mod 标签应自动加载列表");
            string first = Decode(env.Handler.Requests[^1]);
            Assert.Contains("query=", first);
            Assert.Contains("project_type:mod", first);
            Assert.Contains("index=downloads", first);
            Assert.Contains("limit=20", first);
            Assert.DoesNotContain("versions:", first);
            Assert.DoesNotContain("categories:", first);
            Assert.Equal("共 2 项", count.Text);
            Assert.False(hint.IsVisible);
            Assert.False(loading.IsVisible);
            Assert.False(reset.IsVisible);

            // 行卡片信息：标题 / 中文分类 / 加载器徽章 / 下载量 / 关注量。
            var rowTexts = list.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? string.Empty).ToList();
            Assert.Contains("Fabric API", rowTexts);
            Assert.Contains("前置库", rowTexts);
            Assert.Contains("Fabric", rowTexts);
            Assert.Contains("1.2M 下载", rowTexts);
            Assert.Contains("4.6K ⭐", rowTexts);
            // 整行都是可点击 Button（不再只有行尾 ghost 按钮可点）。
            Assert.Contains(list.GetVisualDescendants().OfType<Button>(),
                b => b.Classes.Contains("download-row") && b.Tag is not null);

            // 游戏版本筛选：facets 带上 versions:<选中的版本>，并回到第 1 页。
            gameVersion.SelectedIndex = 1;
            env.Relayout();
            string gvKey = gameVersion.SelectedItem!.ToString()!;
            Assert.True(WaitFor(() => env.Handler.Requests.Count >= 2 && Decode(env.Handler.Requests[^1]).Contains("versions:" + gvKey)),
                "选择游戏版本后请求应带 versions facet，实际：" + Decode(env.Handler.Requests[^1]));
            Assert.True(reset.IsVisible);

            // 加载器筛选：facets 带上 categories:<loader>。
            loader.SelectedItem = loader.Items.Cast<object>().First(item => item!.ToString() == "Fabric");
            env.Relayout();
            Assert.True(WaitFor(() => env.Handler.Requests.Count >= 3 && Decode(env.Handler.Requests[^1]).Contains("categories:fabric")),
                "选择加载器后请求应带 categories facet，实际：" + Decode(env.Handler.Requests[^1]));
            string afterLoader = Decode(env.Handler.Requests[^1]);
            Assert.Contains("versions:" + gvKey, afterLoader);

            // 输入关键词：防抖后带 query，并自动切到「最相关」。
            search.Text = "Fabric";
            Assert.True(WaitFor(() => env.Handler.Requests.Any(uri => Decode(uri).Contains("query=Fabric")), 5000), "输入关键词后应发出搜索请求");
            string afterQuery = Decode(env.Handler.Requests.Last(uri => Decode(uri).Contains("query=Fabric")));
            Assert.Contains("index=relevance", afterQuery);
            Assert.Contains("categories:fabric", afterQuery);
            Assert.Equal("最相关", sort.SelectedItem!.ToString());

            // 手动选排序：不再自动切回，请求带 index=newest 且仍保留关键词。
            sort.SelectedItem = sort.Items.Cast<object>().First(item => item!.ToString() == "最新发布");
            env.Relayout();
            Assert.True(WaitFor(() => env.Handler.Requests.Count(uri => Decode(uri).Contains("index=newest")) >= 1), "选择排序后应带 index=newest");
            string afterSort = Decode(env.Handler.Requests.Last(uri => Decode(uri).Contains("index=newest")));
            Assert.Contains("query=Fabric", afterSort);

            // 空结果：显示空态与「清除筛选」；不会显示离线态。
            env.Handler.Responder = _ => StubHandler.Json(EmptyJson);
            search.Text = "zzzz-no-result";
            Assert.True(WaitFor(() => empty.IsVisible), "空结果应显示空态");
            env.Relayout();
            Assert.False(offline.IsVisible);
            Assert.Equal(0, list.ItemCount);
            Assert.Contains("没有找到匹配的资源", root.FindControl<TextBlock>("EmptyStateText")!.Text);
            Button emptyReset = root.FindControl<Button>("EmptyResetButton")!;
            Assert.True(emptyReset.IsVisible);

            // 一键清除筛选：清空关键词 / 版本 / 加载器 / 排序，重新加载默认列表。
            env.Handler.Responder = _ => StubHandler.Json(TwoHitsJson);
            Click(emptyReset);
            env.Relayout();
            Assert.True(WaitFor(() => !empty.IsVisible && list.ItemCount == 2), "重置筛选后应恢复默认列表");
            Assert.Equal(string.Empty, search.Text);
            Assert.Equal("全部版本", gameVersion.SelectedItem!.ToString());
            Assert.Equal("全部加载器", loader.SelectedItem!.ToString());
            Assert.Equal("下载最多", sort.SelectedItem!.ToString());
            string afterReset = Decode(env.Handler.Requests[^1]);
            Assert.Contains("index=downloads", afterReset);
            Assert.DoesNotContain("versions:", afterReset);
            Assert.DoesNotContain("categories:", afterReset);
            Assert.False(reset.IsVisible);

            // 离线 / 网络错误：首次加载失败显示离线态 + 重试；重试成功后恢复列表。
            env.Handler.Responder = _ => throw new HttpRequestException("模拟断网");
            env.SelectTab("Modpack");
            Control packRoot = env.PanelRoot("Modpack");
            StackPanel packOffline = packRoot.FindControl<StackPanel>("OfflineState")!;
            Assert.True(WaitFor(() => packOffline.IsVisible, 6000), "Modpack 标签加载失败应显示离线态");
            env.Relayout();
            Assert.Contains("整合包", packRoot.FindControl<TextBlock>("OfflineStateText")!.Text);
            Assert.True(packRoot.FindControl<Button>("RetryButton")!.IsVisible);
            Assert.False(packRoot.FindControl<Border>("LoadingState")!.IsVisible);

            env.Handler.Responder = _ => StubHandler.Json(OneHitJson);
            Click(packRoot.FindControl<Button>("RetryButton")!);
            env.Relayout();
            ItemsControl packList = packRoot.FindControl<ItemsControl>("ResourceList")!;
            Assert.True(WaitFor(() => packList.ItemCount == 1 && !packOffline.IsVisible), "点击重试后应加载出整合包列表");
            Assert.Equal("共 1 项", packRoot.FindControl<TextBlock>("Count")!.Text);
            Assert.Contains("敏捷整合包", packList.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? string.Empty));
            Assert.Contains("整合包", packList.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? string.Empty));
        });
    }
}
