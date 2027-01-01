using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using MofuCore.Download.Modrinth;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using NekoUI.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>下载详情页三标签（下载 / Mod信息 / 星图）、图库灯箱、冲突确认浮层的无头回归测试。
/// 全部走注入的假数据源 / 假冲突检查器 / 假安装执行器，不访问网络。</summary>
[Collection("AgentSettings")]
[Trait("Category", "UI")]
public sealed class DownloadResourceDetailTests
{
    private static readonly byte[] OnePixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    // 8x8 纯色图标：用于验证星图像素确实画进了节点图标区域，而不只是加载进了字典。
    private const string SolidRedPng =
        "iVBORw0KGgoAAAANSUhEUgAAAAgAAAAICAIAAABLbSncAAAAEklEQVR4nGP4z8CAFWEXHbQSACj/P8Fu7N9hAAAAAElFTkSuQmCC";
    private const string SolidGreenPng =
        "iVBORw0KGgoAAAANSUhEUgAAAAgAAAAICAIAAABLbSncAAAAEElEQVR4nGNg+M+AHQ0tCQDpMD/B9YBzjgAAAABJRU5ErkJggg==";

    // ── 夹具 ───────────────────────────────────────────────────────────────

    private sealed class TempGalleryAssets : IDisposable
    {
        private readonly List<string> _files = new();
        private readonly string _directory;

        public TempGalleryAssets()
        {
            _directory = Path.Combine(AppContext.BaseDirectory, "download-ui-test-assets", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
            for (int i = 0; i < 4; i++)
            {
                string path = Path.Combine(_directory, "img" + i + ".png");
                File.WriteAllBytes(path, OnePixelPng);
                _files.Add(path);
            }
        }

        public string Image(int index) => _files[Math.Abs(index) % _files.Count];

        public string Solid(string name, string base64)
        {
            string path = Path.Combine(_directory, name + ".png");
            File.WriteAllBytes(path, Convert.FromBase64String(base64));
            _files.Add(path);
            return path;
        }
        public string Missing(long unique) => Path.Combine(_directory, "missing-" + unique + ".png");

        public void Dispose()
        {
            try { Directory.Delete(_directory, true); } catch (Exception) { }
        }
    }

    private sealed class FakeDetailProvider : IResourceDetailProvider
    {
        public Func<ResourceDetailRequest, CancellationToken, Task<ResourceInfoSnapshot>>? InfoHandler { get; set; }
        public Func<ResourceDetailRequest, ResourceGraphRequest, CancellationToken, Task<StarMapGraph>>? GraphHandler { get; set; }
        public int InfoCalls;
        public int GraphCalls;
        public ResourceGraphRequest? LastGraphRequest;

        public Task<ResourceInfoSnapshot> LoadInfoAsync(ResourceDetailRequest request, CancellationToken cancellationToken)
        {
            InfoCalls++;
            return InfoHandler is null ? Task.FromResult(MinimalInfo(request)) : InfoHandler(request, cancellationToken);
        }

        public Task<StarMapGraph> LoadGraphAsync(ResourceDetailRequest request, ResourceGraphRequest graphRequest, CancellationToken cancellationToken)
        {
            GraphCalls++;
            LastGraphRequest = graphRequest;
            return GraphHandler is null ? Task.FromResult(new StarMapGraph()) : GraphHandler(request, graphRequest, cancellationToken);
        }
    }

    private sealed class FakeConflictChecker : IInstallConflictChecker
    {
        public Func<InstallConflictRequest, InstallConflictReport> Handler { get; set; } = _ => InstallConflictReport.Clean;
        public int Calls;
        public List<InstallConflictRequest> Requests { get; } = new();

        public Task<InstallConflictReport> CheckAsync(InstallConflictRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            Requests.Add(request);
            return Task.FromResult(Handler(request));
        }
    }

    private sealed class DetailHarness : IDisposable
    {
        private readonly string _originalTab;
        private readonly string _originalStyle;
        private readonly string _originalTheme;
        private readonly bool _originalAnimations;
        private readonly bool _originalMotion;
        private readonly string? _originalGameDir;
        private readonly bool _originalIsolation;
        private readonly bool _changedGameDir;
        private readonly string? _tempGameDir;

        public DownloadView View { get; }
        public Window Window { get; }
        public FakeDetailProvider Provider { get; } = new();
        public FakeConflictChecker Checker { get; } = new();
        public List<ResourceInstallPlan> Installs { get; } = new();

        public DetailHarness(int width = 1400, int height = 900, string activeTab = "tasks", string? tempInstanceId = null)
        {
            var settings = LocalSettings.Current;
            _originalTab = settings.DownloadActiveTab;
            _originalStyle = settings.UiStyle;
            _originalTheme = settings.Theme;
            _originalAnimations = UiAnimations.Enabled;
            _originalMotion = NekoUI.Services.NekoSwing.Enabled;
            settings.DownloadActiveTab = activeTab;
            settings.UiStyle = "oreui";
            settings.Theme = "dark";
            ThemeManager.Apply("dark", "klein");
            UiAnimations.Enabled = false;
            NekoUI.Services.NekoSwing.Enabled = false;

            if (!string.IsNullOrWhiteSpace(tempInstanceId))
            {
                _changedGameDir = true;
                _originalGameDir = YamlRead.GameDirectory;
                _originalIsolation = YamlRead.DefaultVersionIsolation;
                _tempGameDir = Path.Combine(AppContext.BaseDirectory, "detail-ui-test-gamedir", Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(Path.Combine(_tempGameDir, "versions", tempInstanceId));
                File.WriteAllText(
                    Path.Combine(_tempGameDir, "versions", tempInstanceId, tempInstanceId + ".json"),
                    "{\"id\":\"" + tempInstanceId + "\",\"type\":\"release\"}");
                YamlRead.SaveDefaultVersionIsolation(true);
                YamlRead.SaveGameDirectory(_tempGameDir);
            }

            View = new DownloadView();
            View.ResourceDetailProvider = Provider;
            View.ConflictChecker = Checker;
            View.InstallExecutor = plan =>
            {
                Installs.Add(plan);
                return Task.CompletedTask;
            };
            Window = new Window { Width = width, Height = height, Content = View };
            Window.Background = ThemeTokens.Brush("NekoBackgroundBrush");
            Window.Show();
            Relayout();
        }

        public int Width => (int)Window.Width;
        public int Height => (int)Window.Height;

        public void Relayout()
        {
            Dispatcher.UIThread.RunJobs();
            Window.Measure(new Size(Window.Width, Window.Height));
            Window.Arrange(new Rect(0, 0, Window.Width, Window.Height));
            Dispatcher.UIThread.RunJobs();
        }

        public void Dispose()
        {
            try
            {
                Window.Close();
                Dispatcher.UIThread.RunJobs();
            }
            catch (Exception) { }
            View.DeactivatePage();
            if (_changedGameDir)
            {
                YamlRead.SaveDefaultVersionIsolation(_originalIsolation);
                YamlRead.SaveGameDirectory(_originalGameDir!);
                try { if (_tempGameDir is not null) Directory.Delete(_tempGameDir, true); } catch (Exception) { }
            }
            UiAnimations.Enabled = _originalAnimations;
            NekoUI.Services.NekoSwing.Enabled = _originalMotion;
            var settings = LocalSettings.Current;
            settings.DownloadActiveTab = _originalTab;
            settings.UiStyle = _originalStyle;
            settings.Theme = _originalTheme;
            ThemeManager.Apply(_originalTheme, settings.AccentColor);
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
            Thread.Sleep(20);
        }
        Dispatcher.UIThread.RunJobs();
        return condition();
    }

    private static void Click(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static void CollectInlines(Inline inline, List<string> parts)
    {
        switch (inline)
        {
            case Run run:
                if (!string.IsNullOrEmpty(run.Text)) parts.Add(run.Text);
                break;
            case Span span:
                foreach (Inline child in span.Inlines) CollectInlines(child, parts);
                break;
            case LineBreak:
                parts.Add("\n");
                break;
        }
    }

    private static string TextOf(Visual root)
    {
        List<string> parts = [];
        foreach (Visual visual in root.GetVisualDescendants())
        {
            if (visual is not TextBlock text) continue;
            if (text.Inlines is { Count: > 0 } inlines)
            {
                foreach (Inline inline in inlines) CollectInlines(inline, parts);
            }
            else if (!string.IsNullOrEmpty(text.Text))
            {
                parts.Add(text.Text);
            }
        }
        return string.Join("\n", parts);
    }

    private static IEnumerable<string> ItemsOf(ItemsControl control) =>
        (control.ItemsSource as System.Collections.IEnumerable)?.Cast<object>().Select(item => item?.ToString() ?? string.Empty) ?? [];

    // ── 样本数据 ────────────────────────────────────────────────────────────

    private static ResourceDetailRequest Request(string id, string slug, string title, string type = "mod", string icon = "", string description = "测试用资源简介") =>
        new(ResourceDetailRequest.ModrinthSource, id, slug, title, type, description, icon);

    private static ModrinthVersion Version(string id, string name, string number, string date, string? changelog, string[] gameVersions, string[] loaders, string type = "release") => new()
    {
        Id = id,
        ProjectId = "P7dR8mSH",
        Name = name,
        VersionNumber = number,
        DatePublished = date,
        VersionType = type,
        Changelog = changelog,
        GameVersions = gameVersions.ToList(),
        Loaders = loaders.ToList(),
        Files =
        [
            new ModrinthVersionFile
            {
                Url = "https://cdn.modrinth.com/data/P7dR8mSH/versions/" + id + "/fabric-api-" + number + ".jar",
                Filename = "fabric-api-" + number + ".jar",
                Size = 4096,
                Primary = true,
            },
        ],
    };

    private static IReadOnlyList<ModrinthVersion> SampleVersions() =>
    [
        Version("v-new", "Fabric API 0.100.0", "0.100.0", "2026-01-02T10:00:00Z", "## 0.100.0\n- 新增了星图功能", ["1.21.4", "1.21.1"], ["fabric", "quilt"]),
        Version("v-old", "Fabric API 0.99.0", "0.99.0", "2025-12-01T10:00:00Z", "## 0.99.0\n- 修复了旧版本问题", ["1.21.1"], ["fabric"]),
    ];

    private static ResourceInfoSnapshot MinimalInfo(ResourceDetailRequest request) => new()
    {
        Source = request.Source,
        ProjectId = request.ProjectId,
        Title = request.Title,
        Subtitle = request.Slug,
        Summary = request.Description,
        Downloads = "12.3K 下载",
        Follows = "456 ⭐",
    };

    private static ResourceInfoSnapshot SampleInfo(TempGalleryAssets assets, ResourceDetailRequest request) => new()
    {
        Source = ResourceDetailRequest.ModrinthSource,
        ProjectId = request.ProjectId,
        Title = request.Title,
        Subtitle = request.Slug,
        Summary = "轻量级模组开发框架，提供大量通用 API。",
        Body = "## 关于 Fabric API\n\n这是 **正文** 内容，用于验证 Markdown 渲染。\n\n- 条目一\n- 条目二",
        ChangelogEntries =
        [
            new ResourceChangelogEntry { VersionId = "v-new", Title = "Fabric API 0.100.0 · 2026-01-02", Date = "2026-01-02", VersionType = "正式版", Changelog = "## 0.100.0\n- 新增了星图功能" },
            new ResourceChangelogEntry { VersionId = "v-old", Title = "Fabric API 0.99.0 · 2025-12-01", Date = "2025-12-01", VersionType = "正式版", Changelog = "## 0.99.0\n- 修复了旧版本问题" },
        ],
        // 旧字段仍保留：真实 Provider 会同时填充它们，新版 UI 优先使用上面的项目级条目。
        Changelog = "## 快照更新日志\n- 来自详情快照",
        ChangelogVersion = "0.100.0 · 2026-01-02",
        License = "Apache License 2.0",
        Categories = ["utility", "optimization", "library"],
        Loaders = ["fabric", "quilt"],
        GameVersions = ["1.21.1", "1.21.4", "1.20.1"],
        Environments = ["客户端：必需", "服务端：可选"],
        Links =
        [
            new ResourceInfoLink { Label = "Modrinth 页面", Url = "https://modrinth.com/mod/fabric-api", IconKey = "IconFluentGlobe" },
            new ResourceInfoLink { Label = "源代码", Url = "https://github.com/FabricMC/fabric", IconKey = "IconFluentCode" },
        ],
        Published = "2024-01-01",
        Updated = "2026-01-01",
        Downloads = "1.2M 下载",
        Follows = "12.3K ⭐",
        SourceUrl = "https://modrinth.com/mod/fabric-api",
        Gallery =
        [
            new ModGalleryItem { ThumbnailUrl = assets.Image(0), FullUrl = assets.Image(0), Title = "游戏内截图", Caption = "第一张截图说明" },
            new ModGalleryItem { ThumbnailUrl = assets.Image(1), FullUrl = assets.Image(1), Title = "配置界面", Caption = "第二张截图说明" },
            new ModGalleryItem { ThumbnailUrl = assets.Image(2), FullUrl = assets.Image(2), Title = "星图预览" },
        ],
    };

    private static StarMapNode MapNode(string projectId, string title, string version, string? iconUrl, StarMapLaneKind lane) => new()
    {
        Key = projectId,
        ProjectId = projectId,
        Title = title,
        Version = version,
        IconUrl = iconUrl,
        Lane = lane,
        Type = "mod",
        Source = ResourceDetailRequest.ModrinthSource,
        Slug = title.ToLowerInvariant().Replace(' ', '-'),
    };

    private static StarMapGraph SampleGraph(ResourceDetailRequest request, TempGalleryAssets assets)
    {
        const string rootKey = "P7dR8mSH";
        var root = new StarMapNode
        {
            Key = rootKey,
            ProjectId = request.ProjectId,
            Title = request.Title,
            Version = "0.100.0+1.21.4",
            IconUrl = request.IconUrl,
            Lane = StarMapLaneKind.Required,
            IsRoot = true,
            Type = request.ProjectType,
            Source = ResourceDetailRequest.ModrinthSource,
            Slug = request.Slug,
        };
        // 节点标题用不会被中文资源名映射替换的合成名称，便于断言点击跳转后的标题。
        StarMapNode sodium = MapNode("AANobbMI", "Alpha Mod", "mc1.21.4-0.6.5", assets.Image(1), StarMapLaneKind.Required);
        StarMapNode lithium = MapNode("gvQqBUqZ", "Beta Mod", "mc1.21.4-0.14.3", null, StarMapLaneKind.Required);
        StarMapNode modMenu = MapNode("mOgUt4GM", "Gamma Optional", "11.0.3", null, StarMapLaneKind.Optional);
        StarMapNode optifine = MapNode("optifine-xyz", "Delta Incompatible", "HD U I7", null, StarMapLaneKind.Incompatible);
        StarMapNode embedded = MapNode("embedded-lib", "Epsilon Embedded", "1.0.0", null, StarMapLaneKind.Embedded);
        StarMapNode iris = MapNode("YL57xq9U", "Zeta Dependent", "1.8.1+1.21.4", assets.Image(2), StarMapLaneKind.Dependent);
        StarMapNode[] nodes = [sodium, lithium, modMenu, optifine, embedded, iris];
        StarMapEdge[] edges =
        [
            new() { FromKey = rootKey, ToKey = sodium.Key, Kind = StarMapLaneKind.Required },
            new() { FromKey = rootKey, ToKey = lithium.Key, Kind = StarMapLaneKind.Required },
            new() { FromKey = rootKey, ToKey = modMenu.Key, Kind = StarMapLaneKind.Optional },
            new() { FromKey = rootKey, ToKey = optifine.Key, Kind = StarMapLaneKind.Incompatible },
            new() { FromKey = rootKey, ToKey = embedded.Key, Kind = StarMapLaneKind.Embedded },
            new() { FromKey = rootKey, ToKey = iris.Key, Kind = StarMapLaneKind.Dependent },
        ];
        return new StarMapGraph { Root = root, Nodes = nodes, Edges = edges };
    }

    private static void OpenDetail(DetailHarness env, ResourceDetailRequest request, IReadOnlyList<ModrinthVersion>? versions = null)
    {
        var list = versions ?? SampleVersions();
        env.View.DetailVersionsLoader = (_, _) => Task.FromResult(list);
        env.View.OpenResourceDetailForTests(request);
        env.Relayout();
    }

    private static InstallConflictReport ReportWithWarning() => new()
    {
        Items =
        [
            new InstallConflictItem
            {
                Severity = InstallConflictSeverity.Warning,
                Kind = "DuplicateMod",
                Title = "重复安装",
                Detail = "已安装相同模组的旧版本：sodium-fabric-0.5.8.jar，继续安装会导致两个版本并存。",
            },
        ],
    };

    private static InstallConflictReport ReportWithHardError() => new()
    {
        Items =
        [
            new InstallConflictItem
            {
                Severity = InstallConflictSeverity.Error,
                Kind = "IncompatibleMod",
                Title = "不兼容冲突",
                Detail = "候选模组声明与已安装的 OptiFine 不兼容。",
            },
            new InstallConflictItem
            {
                Severity = InstallConflictSeverity.Warning,
                Kind = "MalformedModFile",
                Title = "已安装模组损坏",
                Detail = "已安装的 old-mod.jar 元数据损坏，已忽略。",
            },
        ],
    };

    private static InstallConflictReport ReportWithMissingDeps(bool autoInstallable = true) => new()
    {
        Items =
        [
            new InstallConflictItem
            {
                Severity = InstallConflictSeverity.Error,
                Kind = "MissingRequiredDependency",
                Title = "缺少必需前置",
                Detail = "缺少必需的前置模组「Fabric API」。",
            },
        ],
        MissingDependencies =
        [
            new MissingDependencyItem
            {
                ProjectId = autoInstallable ? "P7dR8mSH" : string.Empty,
                Title = "Fabric API",
                VersionRange = ">=0.90.0",
                RequiredBy = ["Sodium Extra"],
                AutoInstallable = autoInstallable,
            },
        ],
    };

    // ── ① 三标签结构 / 切换 / 返回 ────────────────────────────────────────────

    [Fact]
    public void Detail_page_exposes_download_info_and_starmap_tabs_and_switches_without_losing_state()
    {
        HeadlessUi.Run(() =>
        {
            Localization.Localization.Initialize();
            Localization.Localization.SetLanguage("zh-CN");
            using var assets = new TempGalleryAssets();
            using var env = new DetailHarness();
            DownloadView view = env.View;
            ResourceDetailRequest request = Request("P7dR8mSH", "fabric-api", "Fabric API", icon: assets.Image(0));
            env.Provider.InfoHandler = (req, _) => Task.FromResult(SampleInfo(assets, req));
            env.Provider.GraphHandler = (req, _, _) => Task.FromResult(SampleGraph(req, assets));
            OpenDetail(env, request);

            Grid home = view.FindControl<Grid>("DownloadHome")!;
            Grid detailPage = view.FindControl<Grid>("DownloadDetailPage")!;
            NekoCard panel = view.FindControl<NekoCard>("ResourceDetailPanel")!;
            NekoTabControl tabs = view.FindControl<NekoTabControl>("DetailTabs")!;
            Grid downloadTab = view.FindControl<Grid>("DetailDownloadTab")!;
            ScrollViewer infoTab = view.FindControl<ScrollViewer>("DetailInfoTab")!;
            Grid starTab = view.FindControl<Grid>("DetailStarMapTab")!;
            Button back = view.FindControl<Button>("DetailPageBackButton")!;
            TextBlock pageTitle = view.FindControl<TextBlock>("DetailPageTitle")!;

            Assert.False(home.IsVisible);
            Assert.True(detailPage.IsVisible);
            Assert.True(panel.IsVisible);
            Assert.Equal(3, tabs.ItemCount);
            Assert.Equal("下载", (tabs.Items[0] as TabItem)?.Header);
            Assert.Equal("Mod信息", (tabs.Items[1] as TabItem)?.Header);
            Assert.Equal("星图", (tabs.Items[2] as TabItem)?.Header);
            Assert.Equal("Fabric API", pageTitle.Text);
            Assert.Equal("Fabric API", view.FindControl<TextBlock>("DetailTitleText")!.Text);

            // 默认停在「下载」标签：原有版本选择 / 目标实例 / 安装按钮都在。
            Assert.True(downloadTab.IsVisible);
            Assert.False(infoTab.IsVisible);
            Assert.False(starTab.IsVisible);
            // 默认选中最新游戏版本 1.21.4：版本列表只显示支持 1.21.4 的版本（v-new），游戏版本下拉有 2 项。
            Assert.Equal(1, view.FindControl<ItemsControl>("DetailVersionList")!.ItemCount);
            Assert.Equal(2, view.FindControl<ListBox>("DetailGameVersionList")!.ItemCount);
            Assert.NotNull(view.FindControl<ComboBox>("DetailTargetCombo")!.SelectedItem);
            Assert.True(view.FindControl<Button>("DetailInstallButton")!.IsEnabled);
            Assert.Contains("1", view.FindControl<TextBlock>("DetailVersionCountText")!.Text);

            // 切到 Mod信息：图库、正文、侧栏都已填充，更新日志在 Expander 里且默认折叠。
            tabs.SelectedIndex = 1;
            env.Relayout();
            Assert.True(infoTab.IsVisible);
            Assert.False(downloadTab.IsVisible);
            Assert.False(starTab.IsVisible);
            StackPanel infoContent = view.FindControl<StackPanel>("DetailInfoContent")!;
            Assert.True(infoContent.IsVisible);
            Assert.False(view.FindControl<Border>("DetailInfoError")!.IsVisible);
            Assert.Equal(3, view.FindControl<ItemsControl>("DetailGalleryList")!.ItemCount);
            Assert.False(view.FindControl<TextBlock>("DetailGalleryEmptyText")!.IsVisible);
            NekoExpander expander = view.FindControl<NekoExpander>("DetailChangelogExpander")!;
            Assert.True(expander.IsVisible);
            Assert.False(expander.IsExpanded);
            ContentControl changelogHost = view.FindControl<ContentControl>("DetailChangelogHost")!;
            Assert.NotNull(changelogHost.Content);
            expander.IsExpanded = true;
            env.Relayout();
            Assert.True(expander.IsExpanded);
            expander.IsExpanded = false;
            env.Relayout();
            Assert.False(expander.IsExpanded);

            // 切到星图：画布图数据已注入，泳道 / 节点 / 连线布局完成。
            tabs.SelectedIndex = 2;
            env.Relayout();
            Assert.True(starTab.IsVisible);
            Assert.False(infoTab.IsVisible);
            Assert.False(downloadTab.IsVisible);
            StarMapView map = view.FindControl<StarMapView>("DetailStarMap")!;
            Assert.NotNull(map.Graph);
            Assert.Equal(7, map.NodeLayouts.Count);
            Assert.Equal(6, map.EdgeLayouts.Count);
            Assert.Equal(5, map.LaneBands.Count);

            // 切回下载：版本列表与选中状态保持不变。
            tabs.SelectedIndex = 0;
            env.Relayout();
            Assert.True(downloadTab.IsVisible);
            Assert.False(infoTab.IsVisible);
            Assert.False(starTab.IsVisible);
            Assert.Equal(1, view.FindControl<ItemsControl>("DetailVersionList")!.ItemCount);
            Assert.Contains("已选择", view.FindControl<TextBlock>("DetailStatusText")!.Text);

            // 顶栏返回键回到下载首页。
            back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            env.Relayout();
            Assert.True(home.IsVisible);
            Assert.False(detailPage.IsVisible);
            Assert.False(panel.IsVisible);
        });
    }

    [Fact]
    public void Detail_page_defaults_to_all_loaders_unchecked_and_shows_every_loader_versions()
    {
        HeadlessUi.Run(() =>
        {
            Localization.Localization.Initialize();
            Localization.Localization.SetLanguage("zh-CN");
            using var env = new DetailHarness();
            DownloadView view = env.View;
            ResourceDetailRequest request = Request("P7dR8mSH", "fabric-api", "Fabric API");
            ModrinthVersion[] versions =
            [
                Version("v-fabric", "Fabric 版 1.0", "1.0", "2026-01-02T10:00:00Z", null, ["1.21.4"], ["fabric"]),
                Version("v-forge", "Forge 版 1.0", "1.0", "2026-01-01T10:00:00Z", null, ["1.21.4"], ["forge"]),
                Version("v-neoforge", "NeoForge 版 1.0", "1.0", "2026-01-01T09:00:00Z", null, ["1.21.4"], ["neoforge"]),
                Version("v-quilt", "Quilt 版 1.0", "1.0", "2026-01-01T08:00:00Z", null, ["1.21.4"], ["quilt"]),
                Version("v-legacy", "旧加载器版 1.0", "1.0", "2026-01-01T07:00:00Z", null, ["1.21.4"], ["liteloader"]),
            ];
            OpenDetail(env, request, versions);

            // 默认一个加载器都不勾选（尤其不能默认勾选 Forge）：不按加载器过滤，展示所有加载器的版本。
            Assert.False(view.FindControl<CheckBox>("DetailFabricCheck")!.IsChecked ?? true);
            Assert.False(view.FindControl<CheckBox>("DetailForgeCheck")!.IsChecked ?? true);
            Assert.False(view.FindControl<CheckBox>("DetailNeoForgeCheck")!.IsChecked ?? true);
            Assert.False(view.FindControl<CheckBox>("DetailQuiltCheck")!.IsChecked ?? true);
            Assert.Equal(5, view.FindControl<ItemsControl>("DetailVersionList")!.ItemCount);

            // 主动勾选 Forge 后才收窄到 Forge 版本；取消勾选恢复全部加载器。
            CheckBox forge = view.FindControl<CheckBox>("DetailForgeCheck")!;
            forge.IsChecked = true;
            env.Relayout();
            Assert.Equal(1, view.FindControl<ItemsControl>("DetailVersionList")!.ItemCount);
            forge.IsChecked = false;
            env.Relayout();
            Assert.Equal(5, view.FindControl<ItemsControl>("DetailVersionList")!.ItemCount);
        });
    }

    // ── ② Mod信息：图库 / 正文 / 元数据 / 灯箱 / 空态 ────────────────────────────

    [Fact]
    public void Mod_info_tab_renders_gallery_metadata_changelog_and_gallery_lightbox()
    {
        HeadlessUi.Run(() =>
        {
            Localization.Localization.Initialize();
            Localization.Localization.SetLanguage("zh-CN");
            using var assets = new TempGalleryAssets();
            using var env = new DetailHarness();
            DownloadView view = env.View;
            ResourceDetailRequest request = Request("P7dR8mSH", "fabric-api", "Fabric API", icon: assets.Image(0));
            env.Provider.InfoHandler = (req, _) => Task.FromResult(SampleInfo(assets, req));
            OpenDetail(env, request);
            view.SelectDetailTabForTests("info");
            env.Relayout();

            // 图库缩略图从本地文件异步加载成功（不访问网络）。
            ItemsControl galleryList = view.FindControl<ItemsControl>("DetailGalleryList")!;
            Assert.Equal(3, galleryList.ItemCount);
            Assert.True(WaitFor(() => galleryList.GetVisualDescendants().OfType<Image>().Count(img => img.Tag is ModGalleryItem && img.Source is not null) == 3),
                "三张图库缩略图应在本地加载完成");
            TextBlock galleryCount = view.FindControl<TextBlock>("DetailGalleryCountText")!;
            Assert.Contains("3", galleryCount.Text);

            // 正文 Markdown 已渲染、简介存在。
            ContentControl bodyHost = view.FindControl<ContentControl>("DetailBodyHost")!;
            Assert.True(bodyHost.IsVisible);
            Assert.NotNull(bodyHost.Content);
            Assert.Contains("轻量级模组开发框架", view.FindControl<TextBlock>("DetailSummaryText")!.Text);

            // 侧栏：分类中文化、加载器、游戏版本、许可证、日期、统计、链接、环境。
            ItemsControl categories = view.FindControl<ItemsControl>("DetailCategoryList")!;
            Assert.Contains("实用", ItemsOf(categories));
            Assert.Contains("优化", ItemsOf(categories));
            Assert.Contains("前置库", ItemsOf(categories));
            ItemsControl loaders = view.FindControl<ItemsControl>("DetailLoaderList")!;
            Assert.Contains("Fabric", ItemsOf(loaders));
            Assert.Contains("Quilt", ItemsOf(loaders));
            ItemsControl gameVersions = view.FindControl<ItemsControl>("DetailInfoVersionList")!;
            Assert.Equal(new[] { "1.21.4", "1.21.1", "1.20.1" }, ItemsOf(gameVersions).ToArray());
            Assert.Equal("Apache License 2.0", view.FindControl<TextBlock>("DetailLicenseValue")!.Text);
            Assert.Equal("2024-01-01", view.FindControl<TextBlock>("DetailPublishedValue")!.Text);
            Assert.Equal("2026-01-01", view.FindControl<TextBlock>("DetailUpdatedValue")!.Text);
            Assert.Equal("1.2M", view.FindControl<TextBlock>("DetailDownloadsValue")!.Text);
            Assert.Equal("12.3K", view.FindControl<TextBlock>("DetailFollowsValue")!.Text);
            Assert.Equal(2, view.FindControl<ItemsControl>("DetailLinkList")!.ItemCount);
            Assert.Contains("客户端：必需", view.FindControl<TextBlock>("DetailEnvironmentsValue")!.Text);
            Assert.Contains("1.2M", view.FindControl<TextBlock>("DetailMetaText")!.Text);
            Assert.False(view.FindControl<Border>("DetailInfoError")!.IsVisible);
            // 降级提示只保留信息页顶部的错误条，信息卡里不再重复一条「降级信息」说明。
            Assert.Null(view.FindControl<TextBlock>("DetailInfoNotice"));

            // 更新日志按整个项目汇总：默认折叠；展开后同时列出所有写了日志的版本（从新到旧），而不是只显示当前选中的下载版本。
            NekoExpander expander = view.FindControl<NekoExpander>("DetailChangelogExpander")!;
            Assert.True(expander.IsVisible);
            Assert.False(expander.IsExpanded);
            Assert.Equal("共 2 个版本", view.FindControl<TextBlock>("DetailChangelogVersionText")!.Text);
            expander.IsExpanded = true;
            env.Relayout();
            Assert.True(expander.IsExpanded);
            string projectChangelog = TextOf(view.FindControl<ContentControl>("DetailChangelogHost")!);
            Assert.Contains("新增了星图功能", projectChangelog);
            Assert.Contains("修复了旧版本问题", projectChangelog);
            Assert.True(projectChangelog.IndexOf("0.100.0", StringComparison.Ordinal) < projectChangelog.IndexOf("0.99.0", StringComparison.Ordinal), "项目级更新日志应按版本从新到旧排列");
            Assert.False(view.FindControl<Button>("DetailChangelogMoreButton")!.IsVisible, "只有两条日志时不需要「显示更多」");

            // 在下载标签切到 1.21.1 并点旧版本：下载选择切到旧版本，但项目级更新日志保持不变。
            view.SelectDetailTabForTests("download");
            env.Relayout();
            view.FindControl<ListBox>("DetailGameVersionList")!.SelectedItem = "1.21.1";
            env.Relayout();
            ItemsControl versionList = view.FindControl<ItemsControl>("DetailVersionList")!;
            Assert.Equal(2, versionList.ItemCount);
            Button? oldVersionButton = versionList.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(button => button.Tag is object tag && tag.GetType().Name == "DetailVersionRow" && button.GetVisualDescendants().OfType<TextBlock>().Any(t => (t.Text ?? string.Empty).Contains("0.99.0")));
            Assert.NotNull(oldVersionButton);
            Click(oldVersionButton!);
            env.Relayout();
            // 选中旧版本后，更新日志仍是整个项目的两条日志，不会缩成只显示 0.99.0。
            Assert.Contains("已选择 Fabric API 0.99.0", view.FindControl<TextBlock>("DetailStatusText")!.Text);
            Assert.Equal("共 2 个版本", view.FindControl<TextBlock>("DetailChangelogVersionText")!.Text);
            string afterSelection = TextOf(view.FindControl<ContentControl>("DetailChangelogHost")!);
            Assert.Contains("新增了星图功能", afterSelection);
            Assert.Contains("修复了旧版本问题", afterSelection);
            view.SelectDetailTabForTests("info");
            env.Relayout();
            Assert.True(expander.IsExpanded);
            Assert.Equal("共 2 个版本", view.FindControl<TextBlock>("DetailChangelogVersionText")!.Text);

            // 图库灯箱：点击第 2 张缩略图 -> 显示 2 / 3 与标题/说明；下一张 -> 3 / 3；Esc 关闭。
            List<Button> shots = galleryList.GetVisualDescendants().OfType<Button>().Where(button => button.Classes.Contains("gallery-shot")).ToList();
            Assert.Equal(3, shots.Count);
            Click(shots[1]);
            Grid overlay = view.FindControl<Grid>("GalleryPreviewOverlay")!;
            Assert.True(overlay.IsVisible);
            Assert.Equal("2 / 3", view.FindControl<TextBlock>("GalleryPreviewCounter")!.Text);
            Assert.Equal("配置界面", view.FindControl<TextBlock>("GalleryPreviewTitle")!.Text);
            Assert.Equal("第二张截图说明", view.FindControl<TextBlock>("GalleryPreviewCaption")!.Text);
            Image previewImage = view.FindControl<Image>("GalleryPreviewImage")!;
            Assert.True(WaitFor(() => previewImage.Source is not null), "灯箱大图应加载完成");
            Click(view.FindControl<Button>("GalleryPreviewNextButton")!);
            Assert.Equal("3 / 3", view.FindControl<TextBlock>("GalleryPreviewCounter")!.Text);
            Assert.Equal("星图预览", view.FindControl<TextBlock>("GalleryPreviewTitle")!.Text);
            Click(view.FindControl<Button>("GalleryPreviewPrevButton")!);
            Assert.Equal("2 / 3", view.FindControl<TextBlock>("GalleryPreviewCounter")!.Text);
            view.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            env.Relayout();
            Assert.False(overlay.IsVisible);
        });
    }

    [Fact]
    public void Mod_info_tab_shows_empty_text_when_gallery_is_empty()
    {
        HeadlessUi.Run(() =>
        {
            Localization.Localization.Initialize();
            Localization.Localization.SetLanguage("zh-CN");
            using var assets = new TempGalleryAssets();
            using var env = new DetailHarness();
            DownloadView view = env.View;
            ResourceDetailRequest request = Request("EMPTYPROJ", "empty-gallery", "无图项目", icon: assets.Image(0));
            env.Provider.InfoHandler = (req, _) => Task.FromResult(new ResourceInfoSnapshot
            {
                Source = ResourceDetailRequest.ModrinthSource,
                ProjectId = req.ProjectId,
                Title = req.Title,
                Summary = "一个没有截图的项目",
                Body = string.Empty,
                License = null,
                Gallery = [],
            });
            OpenDetail(env, request, [Version("v1", "v1.0.0", "1.0.0", "2026-01-01T00:00:00Z", null, ["1.21.4"], ["fabric"])]);
            view.SelectDetailTabForTests("info");
            env.Relayout();
            Assert.Equal(0, view.FindControl<ItemsControl>("DetailGalleryList")!.ItemCount);
            Assert.False(view.FindControl<ScrollViewer>("DetailGalleryScroll")!.IsVisible);
            // 无预览图时不显示旧的图标 +「暂无预览图」占位卡，直接在「预览图」下显示文字「空」。
            TextBlock emptyGallery = view.FindControl<TextBlock>("DetailGalleryEmptyText")!;
            Assert.True(emptyGallery.IsVisible);
            Assert.Equal("空", emptyGallery.Text);
            StackPanel gallerySection = view.FindControl<StackPanel>("DetailGallerySection")!;
            Assert.DoesNotContain("暂无预览图", TextOf(gallerySection));
            Assert.Empty(gallerySection.GetVisualDescendants().OfType<Image>());
            Assert.False(view.FindControl<NekoExpander>("DetailChangelogExpander")!.IsVisible);
            Assert.True(view.FindControl<Border>("DetailChangelogEmpty")!.IsVisible);
            Assert.Equal("该项目暂未提供更新日志", view.FindControl<TextBlock>("DetailChangelogEmptyText")!.Text);
            Assert.Equal("—", view.FindControl<TextBlock>("DetailDownloadsValue")!.Text);
            Assert.False(view.FindControl<Grid>("DetailLicenseRow")!.IsVisible);

            // 切到有图项目：图库滚动区与列表恢复，文字「空」隐藏；再切回无图项目时重新显示「空」。
            env.Provider.InfoHandler = (req, _) => Task.FromResult(SampleInfo(assets, req));
            OpenDetail(env, Request("WITHPICS", "with-pics", "有图项目", icon: assets.Image(1)));
            view.SelectDetailTabForTests("info");
            env.Relayout();
            Assert.False(emptyGallery.IsVisible);
            Assert.True(view.FindControl<ScrollViewer>("DetailGalleryScroll")!.IsVisible);
            Assert.Equal(3, view.FindControl<ItemsControl>("DetailGalleryList")!.ItemCount);
            Assert.DoesNotContain("暂无预览图", TextOf(gallerySection));

            env.Provider.InfoHandler = (req, _) => Task.FromResult(new ResourceInfoSnapshot
            {
                Source = ResourceDetailRequest.ModrinthSource,
                ProjectId = req.ProjectId,
                Title = req.Title,
                Body = "## 再次无图",
                Gallery = [],
            });
            OpenDetail(env, Request("EMPTYAGAIN", "empty-again", "再次无图项目", icon: assets.Image(2)));
            view.SelectDetailTabForTests("info");
            env.Relayout();
            Assert.True(emptyGallery.IsVisible);
            Assert.Equal("空", emptyGallery.Text);
            Assert.False(view.FindControl<ScrollViewer>("DetailGalleryScroll")!.IsVisible);
            // 从有图项目切回无图项目：图库数据源必须清空（隐藏的 ScrollViewer 不再承载任何图库项），只显示「空」。
            Assert.Null(view.FindControl<ItemsControl>("DetailGalleryList")!.ItemsSource);
            Assert.DoesNotContain("暂无预览图", TextOf(gallerySection));
        });
    }

    [Fact]
    public void Mod_info_tab_falls_back_to_project_icon_when_gallery_image_fails()
    {
        HeadlessUi.Run(() =>
        {
            Localization.Localization.Initialize();
            Localization.Localization.SetLanguage("zh-CN");
            using var assets = new TempGalleryAssets();
            using var env = new DetailHarness();
            DownloadView view = env.View;
            ResourceDetailRequest request = Request("BADIMGPROJ", "bad-image", "坏图项目", icon: assets.Image(0));
            string missing = assets.Missing(DateTime.UtcNow.Ticks);
            env.Provider.InfoHandler = (req, _) => Task.FromResult(new ResourceInfoSnapshot
            {
                Source = ResourceDetailRequest.ModrinthSource,
                ProjectId = req.ProjectId,
                Title = req.Title,
                Summary = "截图地址已失效的项目",
                Gallery = [new ModGalleryItem { ThumbnailUrl = missing, FullUrl = missing, Title = "失效截图" }],
            });
            OpenDetail(env, request, [Version("v1", "v1.0.0", "1.0.0", "2026-01-01T00:00:00Z", null, ["1.21.4"], ["fabric"])]);
            view.SelectDetailTabForTests("info");
            env.Relayout();
            ItemsControl gallery = view.FindControl<ItemsControl>("DetailGalleryList")!;
            Assert.Equal(1, gallery.ItemCount);
            ModGalleryItem item = Assert.IsType<ModGalleryItem>(gallery.ItemsSource!.Cast<object>().Single());
            Assert.True(WaitFor(() => item.Failed && item.FallbackIcon is not null), "缩略图加载失败后应回退到项目图标");
            Assert.True(WaitFor(() => gallery.GetVisualDescendants().OfType<Image>().Any(img => img.Tag is ModGalleryItem && img.Source is null)),
                "失败缩略图不显示破图，露出底层项目图标");
            // 灯箱同样回退显示项目图标 + 失败提示。
            List<Button> shots = gallery.GetVisualDescendants().OfType<Button>().Where(button => button.Classes.Contains("gallery-shot")).ToList();
            Assert.Single(shots);
            Click(shots[0]);
            Assert.True(view.FindControl<Grid>("GalleryPreviewOverlay")!.IsVisible);
            Assert.True(WaitFor(() => view.FindControl<Image>("GalleryPreviewFallbackIcon")!.Source is not null && view.FindControl<StackPanel>("GalleryPreviewFailed")!.IsVisible),
                "灯箱加载失败后显示项目图标与失败提示");
            Assert.False(view.FindControl<Image>("GalleryPreviewImage")!.IsVisible);
            Assert.False(view.FindControl<Button>("GalleryPreviewNextButton")!.IsEnabled);
        });
    }

    [Fact]
    public void Mod_info_tab_error_banner_keeps_basic_info_and_retry_recovers()
    {
        HeadlessUi.Run(() =>
        {
            Localization.Localization.Initialize();
            Localization.Localization.SetLanguage("zh-CN");
            using var assets = new TempGalleryAssets();
            using var env = new DetailHarness();
            DownloadView view = env.View;
            ResourceDetailRequest request = Request("RETRYPROJ", "retry-mod", "重试项目", description: "列表页带来的简介", icon: assets.Image(0));
            int attempts = 0;
            env.Provider.InfoHandler = (req, _) =>
            {
                attempts++;
                if (attempts == 1) throw new InvalidOperationException("模拟网络离线");
                return Task.FromResult(SampleInfo(assets, req));
            };
            OpenDetail(env, request, [Version("v1", "v1.0.0", "1.0.0", "2026-01-01T00:00:00Z", "## 日志\n- 内容", ["1.21.4"], ["fabric"])]);
            view.SelectDetailTabForTests("info");
            env.Relayout();

            Border error = view.FindControl<Border>("DetailInfoError")!;
            Assert.True(error.IsVisible);
            Assert.Contains("模拟网络离线", view.FindControl<TextBlock>("DetailInfoErrorText")!.Text);
            Assert.True(view.FindControl<StackPanel>("DetailInfoContent")!.IsVisible);
            Assert.Equal("重试项目", view.FindControl<TextBlock>("DetailTitleText")!.Text);
            Assert.Contains("列表页带来的简介", view.FindControl<TextBlock>("DetailSummaryText")!.Text);
            // 顶部错误条已说明降级与重试方式，不再在信息卡里重复第二条提示
            Assert.Null(view.FindControl<TextBlock>("DetailInfoNotice"));
            Assert.True(view.FindControl<TextBlock>("DetailGalleryEmptyText")!.IsVisible);
            Assert.Equal(1, attempts);

            Click(view.FindControl<Button>("DetailInfoRetryButton")!);
            env.Relayout();
            Assert.False(error.IsVisible);
            Assert.Equal(2, attempts);
            Assert.Equal(3, view.FindControl<ItemsControl>("DetailGalleryList")!.ItemCount);
            Assert.Null(view.FindControl<TextBlock>("DetailInfoNotice"));
            Assert.Equal("Apache License 2.0", view.FindControl<TextBlock>("DetailLicenseValue")!.Text);
        });
    }

    // ── ③ 星图：布局 / 泳道 / 连线 / 缩放 / 点击节点 / 错误重试 ────────────────────

    [Fact]
    public void StarMap_lays_out_grouped_lanes_curved_edges_zoom_controls_and_click_opens_project()
    {
        HeadlessUi.Run(() =>
        {
            Localization.Localization.Initialize();
            Localization.Localization.SetLanguage("zh-CN");
            using var assets = new TempGalleryAssets();
            using var env = new DetailHarness();
            DownloadView view = env.View;
            ResourceDetailRequest request = Request("P7dR8mSH", "fabric-api", "Fabric API", icon: assets.Image(0));
            env.Provider.InfoHandler = (req, _) => Task.FromResult(MinimalInfo(req));
            env.Provider.GraphHandler = (req, _, _) => Task.FromResult(SampleGraph(req, assets));
            OpenDetail(env, request);

            NekoTabControl tabs = view.FindControl<NekoTabControl>("DetailTabs")!;
            tabs.SelectedIndex = 2;
            env.Relayout();
            StarMapView map = view.FindControl<StarMapView>("DetailStarMap")!;
            Assert.NotNull(map.Graph);
            Assert.Equal(1, env.Provider.GraphCalls);
            Assert.NotNull(env.Provider.LastGraphRequest);
            Assert.Contains("全部版本", view.FindControl<TextBlock>("DetailStarMapHintText")!.Text);

            // 泳道顺序：前置 / 可选 / 不兼容 / 内嵌 / 被依赖。
            Assert.Equal(
                new[] { StarMapLaneKind.Required, StarMapLaneKind.Optional, StarMapLaneKind.Incompatible, StarMapLaneKind.Embedded, StarMapLaneKind.Dependent },
                map.LaneBands.Select(band => band.Kind).ToArray());
            Assert.Equal(new[] { 2, 1, 1, 1, 1 }, map.LaneBands.Select(band => band.Count).ToArray());
            Assert.Equal(new[] { "前置", "可选", "不兼容", "内嵌", "被依赖" }, map.LaneBands.Select(band => band.Label).ToArray());

            // 节点：根 + 6 个依赖，全部位于各自泳道 / 根节点在左侧。
            Assert.Equal(7, map.NodeLayouts.Count);
            StarMapNodeLayout root = map.NodeLayouts.Single(layout => layout.IsRoot);
            Assert.Equal("Fabric API", root.Node.Title);
            Assert.False(root.Node.CanOpen);
            Assert.All(map.LaneBands, band => Assert.True(root.Bounds.Right < band.Bounds.X));
            foreach (StarMapNodeLayout layout in map.NodeLayouts.Where(layout => !layout.IsRoot))
            {
                StarMapLaneBand band = map.LaneBands.Single(b => b.Kind == layout.Node.Lane);
                Assert.True(layout.Bounds.Left >= band.Bounds.Left && layout.Bounds.Right <= band.Bounds.Right, layout.Node.Title + " 应位于所属泳道内");
                Assert.True(layout.Bounds.Top >= band.Bounds.Top && layout.Bounds.Bottom <= band.Bounds.Bottom);
                Assert.True(layout.Node.CanOpen);
                Assert.False(string.IsNullOrWhiteSpace(layout.Node.Version));
            }
            StarMapNodeLayout sodium = map.NodeLayouts.Single(layout => layout.Node.Title == "Alpha Mod");
            Assert.Equal("mc1.21.4-0.6.5", sodium.Node.Version);
            Assert.Equal("AANobbMI", sodium.Node.ProjectId);

            // 连线：6 条贝塞尔曲线，全部从根节点右缘出发、终点落在节点左缘。
            Assert.Equal(6, map.EdgeLayouts.Count);
            Assert.All(map.EdgeLayouts, edge =>
            {
                Assert.NotNull(edge.Geometry);
                Assert.Equal(root.Bounds.Right, edge.Start.X, 3);
                Assert.True(edge.End.X > edge.Start.X);
            });
            Assert.Contains(map.EdgeLayouts, edge => edge.ToKey == sodium.Key && edge.Kind == StarMapLaneKind.Required);
            Assert.Contains(map.EdgeLayouts, edge => edge.Kind == StarMapLaneKind.Incompatible);

            // 图标：根节点与 Sodium / Iris 的图标异步加载完成，无图标节点退回首字母色块（不崩）。
            Assert.True(WaitFor(() => map.IconCount >= 3), "星图节点图标应加载完成");
            Assert.True(map.HasIcon(root.Key));
            Assert.True(map.HasIcon(sodium.Key));
            Assert.False(map.HasIcon(map.NodeLayouts.Single(layout => layout.Node.Title == "Beta Mod").Key));

            // 缩放控件：放大 / 缩小 / 重置，百分比同步，范围夹取。
            double initialZoom = map.Zoom;
            Assert.True(initialZoom > 0.5 && initialZoom <= 1.0);
            Assert.True(map.IsAutoFit);
            Button zoomIn = view.FindControl<Button>("DetailStarMapZoomInButton")!;
            Button zoomOut = view.FindControl<Button>("DetailStarMapZoomOutButton")!;
            Button zoomReset = view.FindControl<Button>("DetailStarMapResetButton")!;
            TextBlock zoomText = view.FindControl<TextBlock>("DetailStarMapZoomText")!;
            Click(zoomIn);
            Assert.True(map.Zoom > initialZoom);
            Assert.False(map.IsAutoFit);
            Assert.Equal((int)Math.Round(map.Zoom * 100) + "%", zoomText.Text);
            Click(zoomOut);
            Assert.True(Math.Abs(map.Zoom - initialZoom) < 0.02);
            for (int i = 0; i < 20; i++) Click(zoomIn);
            Assert.Equal(StarMapView.MaxZoom, map.Zoom, 3);
            Assert.Equal("200%", zoomText.Text);
            for (int i = 0; i < 40; i++) Click(zoomOut);
            Assert.Equal(StarMapView.MinZoom, map.Zoom, 3);
            Assert.Equal("50%", zoomText.Text);
            Click(zoomReset);
            Assert.True(map.IsAutoFit);
            Assert.Equal(initialZoom, map.Zoom, 3);
            Assert.Equal((int)Math.Round(initialZoom * 100) + "%", zoomText.Text);
            env.Relayout();

            // 点击根节点不跳转；点击 Alpha Mod 节点打开对应项目详情（入栈），返回键回到 Fabric API。
            Assert.False(map.ActivateAt(map.ToScreen(new Point(root.Bounds.Center.X, root.Bounds.Center.Y))));
            Assert.True(root.Node.IsRoot);
            Point sodiumCenter = map.ToScreen(new Point(sodium.Bounds.Center.X, sodium.Bounds.Center.Y));
            Assert.True(map.ActivateAt(sodiumCenter));
            env.Relayout();
            Assert.Equal("Alpha Mod", view.FindControl<TextBlock>("DetailTitleText")!.Text);
            Assert.Equal(1, view.DetailBackStackDepth);
            Assert.True(view.FindControl<Grid>("DetailDownloadTab")!.IsVisible);
            Assert.False(view.FindControl<Grid>("DetailStarMapTab")!.IsVisible);

            Button back = view.FindControl<Button>("DetailPageBackButton")!;
            Click(back);
            env.Relayout();
            Assert.Equal("Fabric API", view.FindControl<TextBlock>("DetailTitleText")!.Text);
            Assert.Equal(0, view.DetailBackStackDepth);
            Assert.True(view.FindControl<Grid>("DownloadDetailPage")!.IsVisible);
            Click(back);
            env.Relayout();
            Assert.True(view.FindControl<Grid>("DownloadHome")!.IsVisible);
            Assert.False(view.FindControl<NekoCard>("ResourceDetailPanel")!.IsVisible);
        });
    }

    [Fact]
    public void StarMap_paints_each_node_icon_inside_its_own_icon_rect()
    {
        HeadlessUi.Run(() =>
        {
            Localization.Localization.Initialize();
            Localization.Localization.SetLanguage("zh-CN");
            using var assets = new TempGalleryAssets();
            using var env = new DetailHarness();
            DownloadView view = env.View;
            ResourceDetailRequest request = Request("ROOTICON", "starmap-icon-root", "星图图标测试", icon: assets.Solid("root-red", SolidRedPng));
            var root = new StarMapNode
            {
                Key = "ROOTICON",
                ProjectId = request.ProjectId,
                Title = request.Title,
                Version = "1.0.0",
                IconUrl = request.IconUrl,
                Lane = StarMapLaneKind.Required,
                IsRoot = true,
                Type = "mod",
                Source = ResourceDetailRequest.ModrinthSource,
            };
            // 使用独立项目 id，避免命中真实 Sodium 的用户图标缓存导致断言依赖本机状态。
            StarMapNode dependency = MapNode("TESTGREEN1", "Alpha Mod", "1.0.0", assets.Solid("dep-green", SolidGreenPng), StarMapLaneKind.Required);
            var graph = new StarMapGraph
            {
                Root = root,
                Nodes = [dependency],
                Edges = [new StarMapEdge { FromKey = root.Key, ToKey = dependency.Key, Kind = StarMapLaneKind.Required }],
            };
            env.Provider.InfoHandler = (req, _) => Task.FromResult(MinimalInfo(req));
            env.Provider.GraphHandler = (req, _, _) => Task.FromResult(graph);
            OpenDetail(env, request);
            view.FindControl<NekoTabControl>("DetailTabs")!.SelectedIndex = 2;
            env.Relayout();
            StarMapView map = view.FindControl<StarMapView>("DetailStarMap")!;
            Assert.True(WaitFor(() => map.IconCount >= 2, 3000), "根节点与依赖节点图标应加载完成");
            env.Relayout();
            using var frame = env.Window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            using var fb = frame.Lock();
            Point mapOrigin = map.TranslatePoint(new Point(0, 0), env.Window)!.Value;
            int stride = fb.RowBytes;
            var row = new byte[stride];
            // 无头 Skia 帧按 RGBA 排列（R、G、B、A）。
            byte[] PixelAt(Point mapPoint)
            {
                int x = (int)Math.Round(mapOrigin.X + mapPoint.X);
                int y = (int)Math.Round(mapOrigin.Y + mapPoint.Y);
                Assert.InRange(x, 0, frame.PixelSize.Width - 1);
                Assert.InRange(y, 0, frame.PixelSize.Height - 1);
                Marshal.Copy(fb.Address + y * stride + x * 4, row, 0, 4);
                return [row[0], row[1], row[2], row[3]];
            }
            StarMapNodeLayout rootLayout = map.NodeLayouts.Single(layout => layout.IsRoot);
            StarMapNodeLayout depLayout = map.NodeLayouts.Single(layout => !layout.IsRoot);
            // 普通节点图标 30x30、根节点 42x42；取各自图标正中心，以前参数顺序颠倒时这里画不到图标。
            byte[] rootPixel = PixelAt(map.ToScreen(new Point(rootLayout.Bounds.X + 13 + 21, rootLayout.Bounds.Y + rootLayout.Bounds.Height / 2)));
            byte[] depPixel = PixelAt(map.ToScreen(new Point(depLayout.Bounds.X + 11 + 15, depLayout.Bounds.Y + depLayout.Bounds.Height / 2)));
            Assert.True(rootPixel[0] > 220 && rootPixel[1] < 60 && rootPixel[2] < 60, $"根节点图标中心应为实心红色，实际 RGBA=({rootPixel[0]},{rootPixel[1]},{rootPixel[2]},{rootPixel[3]})");
            Assert.True(depPixel[1] > 220 && depPixel[0] < 60 && depPixel[2] < 60, $"Sodium 节点图标中心应为实心绿色，实际 RGBA=({depPixel[0]},{depPixel[1]},{depPixel[2]},{depPixel[3]})");
            // 节点图标之外的卡片底色不应被错误地涂成图标颜色。
            byte[] depBody = PixelAt(map.ToScreen(new Point(depLayout.Bounds.Right - 30, depLayout.Bounds.Y + depLayout.Bounds.Height - 5)));
            Assert.True(depBody[1] < 100 && depBody[0] < 100, $"Sodium 卡片正文区域不应出现图标绿色，实际 RGBA=({depBody[0]},{depBody[1]},{depBody[2]},{depBody[3]})");
        });
    }

    [Fact]
    public void StarMap_detours_later_dependencies_around_cards_and_keeps_every_connection_visible()
    {
        HeadlessUi.Run(() =>
        {
            Localization.Localization.Initialize();
            Localization.Localization.SetLanguage("zh-CN");
            using var env = new DetailHarness();
            DownloadView view = env.View;
            ResourceDetailRequest request = Request("STARMAPROOT", "starmap-routing", "星图连线回归");
            var root = new StarMapNode
            {
                Key = "STARMAPROOT",
                ProjectId = request.ProjectId,
                Title = request.Title,
                Version = "1.0.0",
                Lane = StarMapLaneKind.Required,
                IsRoot = true,
                Type = "mod",
                Source = ResourceDetailRequest.ModrinthSource,
            };
            var nodes = new List<StarMapNode>();
            var edges = new List<StarMapEdge>();
            // 每种关系的第一行都排满四列，只有必需依赖多一行：既覆盖五种颜色的第 2~4 列，也覆盖第二行卡片下方的末行留白。
            (StarMapLaneKind Lane, int Count)[] lanes =
            [
                (StarMapLaneKind.Required, 6),
                (StarMapLaneKind.Optional, 4),
                (StarMapLaneKind.Incompatible, 4),
                (StarMapLaneKind.Embedded, 4),
                (StarMapLaneKind.Dependent, 4),
            ];
            foreach ((StarMapLaneKind lane, int count) in lanes)
            {
                for (int i = 0; i < count; i++)
                {
                    StarMapNode dependency = MapNode("ROUTE-" + lane + "-" + i, lane + " " + i, "1.0.0", null, lane);
                    nodes.Add(dependency);
                    edges.Add(new StarMapEdge { FromKey = root.Key, ToKey = dependency.Key, Kind = lane });
                }
            }
            var graph = new StarMapGraph { Root = root, Nodes = nodes, Edges = edges };
            env.Provider.InfoHandler = (req, _) => Task.FromResult(MinimalInfo(req));
            env.Provider.GraphHandler = (req, _, _) => Task.FromResult(graph);
            OpenDetail(env, request);
            view.FindControl<NekoTabControl>("DetailTabs")!.SelectedIndex = 2;
            env.Relayout();
            StarMapView map = view.FindControl<StarMapView>("DetailStarMap")!;
            Assert.True(WaitFor(() => map.NodeLayouts.Count == 23 && map.EdgeLayouts.Count == 22, 3000), "22 个依赖节点及其连线应全部完成布局");
            env.Relayout();
            Assert.Equal(1.0, map.Zoom, 3);

            StarMapNodeLayout rootLayout = map.NodeLayouts.Single(layout => layout.IsRoot);
            StarMapNodeLayout[] targets = map.NodeLayouts.Where(layout => !layout.IsRoot).ToArray();
            double firstColumnX = targets.Min(layout => layout.Bounds.Left);
            int ColumnOf(StarMapNodeLayout target) => (int)Math.Round((target.Bounds.Left - firstColumnX) / 180.0);
            var detours = new List<StarMapEdgeLayout>();
            foreach (StarMapEdgeLayout edge in map.EdgeLayouts)
            {
                StarMapNodeLayout target = targets.Single(layout => layout.Key == edge.ToKey);
                Assert.Equal(rootLayout.Bounds.Right, edge.Start.X, 3);
                int column = ColumnOf(target);
                if (column == 0)
                {
                    // 第一列也必须走独立轨道，不能因纵向距离远而与其他关系的曲线粘连。
                    Assert.Equal(target.Bounds.Left, edge.End.X, 3);
                    Assert.Equal(target.Bounds.Center.Y, edge.End.Y, 3);
                    detours.Add(edge);
                }
                else
                {
                    // 后排的线不能再从左侧穿过前面的卡片，而是从目标下方留白上行，接到卡片底边中点。
                    Assert.Equal(target.Bounds.Center.X, edge.End.X, 3);
                    Assert.Equal(target.Bounds.Bottom, edge.End.Y, 3);
                    detours.Add(edge);
                }
            }
            Assert.Equal(22, detours.Count);
            foreach (StarMapLaneKind lane in Enum.GetValues<StarMapLaneKind>())
            {
                Assert.Contains(detours, edge => edge.Kind == lane);
            }
            // 每种关系的干线在根节点右侧各占一条独立轨道，颜色不同的线不会先叠在一起再分叉。
            double[] lanePorts = map.EdgeLayouts.GroupBy(edge => edge.Kind).OrderBy(group => group.Key).Select(group => group.First().Start.Y).ToArray();
            Assert.Equal(5, lanePorts.Distinct().Count());
            Assert.All(lanePorts.Zip(lanePorts.Skip(1)), pair => Assert.Equal(8.0, pair.Second - pair.First, 3));

            using var frame = env.Window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            using var fb = frame.Lock();
            Point origin = map.TranslatePoint(new Point(0, 0), env.Window)!.Value;
            byte[] row = new byte[fb.RowBytes];
            byte[] ReadPixel(int x, int y)
            {
                Assert.InRange(x, 0, frame.PixelSize.Width - 1);
                Assert.InRange(y, 0, frame.PixelSize.Height - 1);
                // 无头 Skia 帧按 RGBA 排列（R、G、B、A）。
                Marshal.Copy(fb.Address + y * fb.RowBytes + x * 4, row, 0, 4);
                return [row[0], row[1], row[2], row[3]];
            }
            (int X, int Y) ScreenOf(Point world)
            {
                Point point = map.ToScreen(world);
                return ((int)Math.Round(origin.X + point.X), (int)Math.Round(origin.Y + point.Y));
            }
            // 连线只有约 1.5px 宽，比较 3×3 邻域：候选点取与背景色差最大的像素，背景取同一条卡片边沿旁的空白。
            // 对左侧入口，空白在连线同一 x 的下方 6px；对底部入口，空白在连线同一 y 的右侧 8px。
            // 这样节点边框的抗锯齿在两侧一致，检测到的色差来自真正的连线笔画。
            int SampleStrokeDelta(StarMapNodeLayout target, int column)
            {
                bool leftPort = column == 0;
                Point probe = leftPort
                    ? new Point(target.Bounds.Left - 0.8, target.Bounds.Center.Y)
                    : new Point(target.Bounds.Center.X, target.Bounds.Bottom + 0.8);
                Point control = leftPort ? new Point(probe.X, probe.Y + 6) : new Point(probe.X + 8, probe.Y);
                (int X, int Y) a = ScreenOf(probe);
                (int X, int Y) b = ScreenOf(control);
                double[] background = new double[3];
                for (int dx = -1; dx <= 1; dx++)
                {
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        byte[] pixel = ReadPixel(b.X + dx, b.Y + dy);
                        for (int channel = 0; channel < 3; channel++) background[channel] += pixel[channel] / 9.0;
                    }
                }
                double best = 0;
                for (int dx = -1; dx <= 1; dx++)
                {
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        byte[] pixel = ReadPixel(a.X + dx, a.Y + dy);
                        double delta = 0;
                        for (int channel = 0; channel < 3; channel++) delta += Math.Abs(pixel[channel] - background[channel]);
                        best = Math.Max(best, delta);
                    }
                }
                return (int)Math.Round(best);
            }

            var hidden = new List<string>();
            foreach (StarMapEdgeLayout edge in map.EdgeLayouts)
            {
                StarMapNodeLayout target = targets.Single(layout => layout.Key == edge.ToKey);
                int column = ColumnOf(target);
                int delta = SampleStrokeDelta(target, column);
                if (delta < 60) hidden.Add($"{edge.Kind}→{target.Key}(第{column + 1}列) RGB色差={delta}");
            }
            Assert.True(hidden.Count == 0, "每个依赖节点都应有实际绘制到卡片入口的连线，疑似被卡片遮挡：" + string.Join("；", hidden));
        });
    }

    [Fact]
    public void StarMap_light_theme_repaints_palette_overlays_and_toolbar_then_restores_dark()
    {
        HeadlessUi.Run(() =>
        {
            Localization.Localization.Initialize();
            Localization.Localization.SetLanguage("zh-CN");
            using var assets = new TempGalleryAssets();
            using var env = new DetailHarness();
            DownloadView view = env.View;
            ResourceDetailRequest request = Request("P7dR8mSH", "fabric-api", "Fabric API", icon: assets.Image(0));
            env.Provider.InfoHandler = (req, _) => Task.FromResult(MinimalInfo(req));
            env.Provider.GraphHandler = (req, _, _) => Task.FromResult(SampleGraph(req, assets));
            OpenDetail(env, request);
            view.FindControl<NekoTabControl>("DetailTabs")!.SelectedIndex = 2;
            env.Relayout();
            StarMapView map = view.FindControl<StarMapView>("DetailStarMap")!;
            Assert.True(WaitFor(() => map.IconCount >= 3, 3000), "星图节点图标应加载完成");
            env.Relayout();
            Assert.False(map.UsesLightPalette);

            string? shots = Environment.GetEnvironmentVariable("MOFU_DOWNLOAD_SHOTS");
            StarMapNodeLayout depLayout = map.NodeLayouts.First(layout => !layout.IsRoot && layout.Node.Title == "Alpha Mod");
            Point nodeBodyPoint = map.ToScreen(new Point(depLayout.Bounds.X + depLayout.Bounds.Width * 0.62, depLayout.Bounds.Y + depLayout.Bounds.Height - 6));
            Point[] backgroundPoints =
            [
                new Point(28, 28),
                new Point(28, map.Bounds.Height - 28),
            ];

            byte[][] Sample(Point[] points)
            {
                using var frame = env.Window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                using var fb = frame.Lock();
                Point origin = map.TranslatePoint(new Point(0, 0), env.Window)!.Value;
                byte[] row = new byte[fb.RowBytes];
                var samples = new List<byte[]>();
                foreach (Point point in points)
                {
                    int x = (int)Math.Round(origin.X + point.X);
                    int y = (int)Math.Round(origin.Y + point.Y);
                    Assert.InRange(x, 0, frame.PixelSize.Width - 1);
                    Assert.InRange(y, 0, frame.PixelSize.Height - 1);
                    // 无头 Skia 帧按 RGBA 排列（R、G、B、A）。
                    Marshal.Copy(fb.Address + y * fb.RowBytes + x * 4, row, 0, 4);
                    samples.Add([row[0], row[1], row[2], row[3]]);
                }
                return samples.ToArray();
            }
            static double Brightness(byte[] pixel) => (pixel[0] + pixel[1] + pixel[2]) / 3.0;
            static double Channel(byte value)
            {
                double s = value / 255.0;
                return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
            }
            static double ContrastOnWhite(Color color) =>
                1.05 / (0.2126 * Channel(color.R) + 0.7152 * Channel(color.G) + 0.0722 * Channel(color.B) + 0.05);
            static bool HasColor(IBrush? brush, string hex) => brush is ISolidColorBrush solid && solid.Color == Color.Parse(hex);

            // 深色基线：夜空画布很暗，普通节点是深蓝卡片。
            byte[][] dark = Sample([nodeBodyPoint, .. backgroundPoints]);
            Assert.True(Brightness(dark[0]) < 110, $"深色节点正文应保持深色，实际 RGBA=({string.Join(",", dark[0])})");
            Assert.All(dark.Skip(1), pixel => Assert.True(Brightness(pixel) < 110, $"深色星图背景应保持深色，实际 RGBA=({string.Join(",", pixel)})"));
            Shot(env.Window, shots, "starmap-dark");

            // 运行中切到浅色：自绘画布、工具栏、缩放文字、按钮与加载 / 空态一起刷新，不需要重建详情页。
            ThemeManager.Apply("light", "klein");
            env.Relayout();
            Assert.True(WaitFor(() => map.UsesLightPalette), "星图应跟随应用切换到浅色画布");
            Assert.Equal(Color.Parse("#E8FFFFFF"), Assert.IsAssignableFrom<ISolidColorBrush>(view.FindControl<Border>("DetailStarMapToolbar")!.Background).Color);
            Assert.Equal(Color.Parse("#33436CA8"), Assert.IsAssignableFrom<ISolidColorBrush>(view.FindControl<Border>("DetailStarMapToolbar")!.BorderBrush).Color);
            TextBlock zoomText = view.FindControl<TextBlock>("DetailStarMapZoomText")!;
            Button zoomIn = view.FindControl<Button>("DetailStarMapZoomInButton")!;
            Assert.True(zoomIn.Classes.Contains("light"));
            // 前景色有主题过渡动画：等动画落到浅色目标色再断言并取像素。
            Assert.True(WaitFor(() => { env.Relayout(); return HasColor(zoomText.Foreground, "#2A426B"); }, 10000), "浅色下缩放读数前景未切换，实际：" + (zoomText.Foreground as ISolidColorBrush)?.Color);
            Assert.True(WaitFor(() => { env.Relayout(); return HasColor(zoomIn.Foreground, "#2A426B"); }, 10000), "浅色下缩放按钮前景未切换，实际：" + (zoomIn.Foreground as ISolidColorBrush)?.Color);
            Assert.Equal(Color.Parse("#E6F4F8FF"), Assert.IsAssignableFrom<ISolidColorBrush>(view.FindControl<Border>("DetailStarMapLoading")!.Background).Color);
            Assert.Equal(Color.Parse("#455E85"), Assert.IsAssignableFrom<ISolidColorBrush>(view.FindControl<TextBlock>("DetailStarMapLoadingText")!.Foreground).Color);
            Assert.Equal(Color.Parse("#E6F4F8FF"), Assert.IsAssignableFrom<ISolidColorBrush>(view.FindControl<Border>("DetailStarMapEmpty")!.Background).Color);
            Assert.Equal(Color.Parse("#162C64B4"), Assert.IsAssignableFrom<ISolidColorBrush>(view.FindControl<Border>("DetailStarMapEmptyIconHost")!.Background).Color);
            Assert.Equal(Color.Parse("#1B2E4F"), Assert.IsAssignableFrom<ISolidColorBrush>(view.FindControl<TextBlock>("DetailStarMapEmptyText")!.Foreground).Color);
            Assert.Equal(Color.Parse("#586E91"), Assert.IsAssignableFrom<ISolidColorBrush>(view.FindControl<TextBlock>("DetailStarMapEmptyHint")!.Foreground).Color);
            Assert.Equal(Color.Parse("#285AAB"), Assert.IsAssignableFrom<ISolidColorBrush>(view.FindControl<Button>("DetailStarMapRetryButton")!.Foreground).Color);

            // 浅色强调色在白底上保持 4.5:1 以上的文字对比度，并与深色强调色区分开。
            foreach (StarMapLaneKind lane in Enum.GetValues<StarMapLaneKind>())
            {
                Color lightAccent = StarMapView.LaneAccent(lane, light: true);
                Assert.NotEqual(StarMapView.LaneAccent(lane), lightAccent);
                Assert.True(ContrastOnWhite(lightAccent) >= 4.5, lane + " 浅色强调色对比度不足：" + ContrastOnWhite(lightAccent).ToString("0.00"));
            }

            byte[][] light = Sample([nodeBodyPoint, .. backgroundPoints]);
            Assert.True(Brightness(light[0]) > 235, $"浅色普通节点应为明亮的白卡片，实际 RGBA=({string.Join(",", light[0])})");
            Assert.All(light.Skip(1), pixel => Assert.True(Brightness(pixel) > 190, $"浅色星图背景应为明亮渐变，实际 RGBA=({string.Join(",", pixel)})"));
            Shot(env.Window, shots, "starmap-light");

            // 切回深色：恢复原始夜空配色，工具条 / 按钮的主题类与深色画布同步撤销。
            ThemeManager.Apply("dark", "klein");
            env.Relayout();
            Assert.True(WaitFor(() => !map.UsesLightPalette), "星图应能实时切回深色画布");
            Assert.False(zoomIn.Classes.Contains("light"));
            Assert.Equal(Color.Parse("#D90F1A2E"), Assert.IsAssignableFrom<ISolidColorBrush>(view.FindControl<Border>("DetailStarMapToolbar")!.Background).Color);
            Assert.True(WaitFor(() => { env.Relayout(); return HasColor(zoomIn.Foreground, "#DCE8FF"); }, 10000), "切回深色后缩放按钮前景应恢复，实际：" + (zoomIn.Foreground as ISolidColorBrush)?.Color);
            Assert.Equal(Color.Parse("#CC0A1120"), Assert.IsAssignableFrom<ISolidColorBrush>(view.FindControl<Border>("DetailStarMapEmpty")!.Background).Color);
            byte[][] restored = Sample([nodeBodyPoint, .. backgroundPoints]);
            Assert.Equal(dark[0], restored[0]);
            Assert.All(restored.Skip(1), pixel => Assert.True(Brightness(pixel) < 110));
            Shot(env.Window, shots, "starmap-dark-restored");
        });
    }

    [Fact]
    public void StarMap_represents_the_whole_project_even_when_target_instance_uses_another_loader()
    {
        HeadlessUi.Run(() =>
        {
            Localization.Localization.Initialize();
            Localization.Localization.SetLanguage("zh-CN");
            using var assets = new TempGalleryAssets();
            using var env = new DetailHarness(tempInstanceId: "1.20.1-forge");
            DownloadView view = env.View;
            ResourceDetailRequest request = Request("YL57xq9U", "cross-loader-sample", "Cross Loader Mod", icon: assets.Image(0));
            env.Provider.InfoHandler = (req, _) => Task.FromResult(SampleInfo(assets, req));
            env.Provider.GraphHandler = (req, _, _) => Task.FromResult(SampleGraph(req, assets));
            // 目标实例是 Forge，列表里只有 Fabric 版本；星图与更新日志仍代表整个项目，不跟随目标实例或所选版本的加载器。
            OpenDetail(env, request,
            [
                Version("v-iris-fabric", "Iris 1.7.5", "1.7.5+1.20.1", "2026-01-02T10:00:00Z", null, ["1.20.1", "1.20.2"], ["fabric"]),
            ]);

            ComboBox target = view.FindControl<ComboBox>("DetailTargetCombo")!;
            Assert.Equal("1.20.1-forge", target.SelectedItem?.ToString());
            Assert.Equal("Cross Loader Mod", view.FindControl<TextBlock>("DetailTitleText")!.Text);

            NekoTabControl tabs = view.FindControl<NekoTabControl>("DetailTabs")!;
            tabs.SelectedIndex = 2;
            env.Relayout();
            Assert.True(WaitFor(() => env.Provider.LastGraphRequest is not null && env.Provider.GraphCalls >= 1), "星图请求应已发出");
            Assert.Equal(1, env.Provider.GraphCalls);
            Assert.NotNull(env.Provider.LastGraphRequest);

            StarMapView map = view.FindControl<StarMapView>("DetailStarMap")!;
            Assert.True(WaitFor(() => map.Graph is { Nodes.Count: > 0 }), "星图应渲染出依赖节点");
            Assert.Equal("Cross Loader Mod", map.Graph!.Root?.Title);
            Assert.Contains("全部版本", view.FindControl<TextBlock>("DetailStarMapHintText")!.Text);
            Assert.True(view.FindControl<Grid>("DetailStarMapTab")!.IsVisible);

            // 更新日志同样不跟随所选版本/目标实例：Fake 快照里的两条项目日志都应出现。
            tabs.SelectedIndex = 1;
            env.Relayout();
            Assert.Equal("共 2 个版本", view.FindControl<TextBlock>("DetailChangelogVersionText")!.Text);
            NekoExpander expander = view.FindControl<NekoExpander>("DetailChangelogExpander")!;
            expander.IsExpanded = true;
            env.Relayout();
            string logs = TextOf(view.FindControl<ContentControl>("DetailChangelogHost")!);
            Assert.Contains("新增了星图功能", logs);
            Assert.Contains("修复了旧版本问题", logs);
        });
    }

    [Fact]
    public void StarMap_shows_loading_error_state_with_retry_and_handles_root_only_graph()
    {
        HeadlessUi.Run(() =>
        {
            Localization.Localization.Initialize();
            Localization.Localization.SetLanguage("zh-CN");
            using var assets = new TempGalleryAssets();
            using var env = new DetailHarness();
            DownloadView view = env.View;
            ResourceDetailRequest request = Request("STARMAPERR", "star-error", "星图错误项目");
            env.Provider.InfoHandler = (req, _) => Task.FromResult(MinimalInfo(req));
            int attempts = 0;
            env.Provider.GraphHandler = (req, _, _) =>
            {
                attempts++;
                if (attempts == 1) throw new InvalidOperationException("依赖接口超时");
                return Task.FromResult(new StarMapGraph
                {
                    Root = new StarMapNode { Key = "STARMAPERR", ProjectId = "STARMAPERR", Title = "星图错误项目", Version = "1.0.0", IsRoot = true, Lane = StarMapLaneKind.Required },
                });
            };
            OpenDetail(env, request, [Version("v1", "v1.0.0", "1.0.0", "2026-01-01T00:00:00Z", null, ["1.21.4"], ["fabric"])]);
            view.SelectDetailTabForTests("starmap");
            env.Relayout();

            Border empty = view.FindControl<Border>("DetailStarMapEmpty")!;
            Border loading = view.FindControl<Border>("DetailStarMapLoading")!;
            Assert.True(empty.IsVisible);
            Assert.False(loading.IsVisible);
            Assert.Contains("依赖星图加载失败", view.FindControl<TextBlock>("DetailStarMapEmptyText")!.Text);
            Assert.Contains("依赖接口超时", view.FindControl<TextBlock>("DetailStarMapEmptyText")!.Text);
            Assert.True(view.FindControl<Button>("DetailStarMapRetryButton")!.IsVisible);
            StarMapView map = view.FindControl<StarMapView>("DetailStarMap")!;
            Assert.Null(map.Graph);

            Click(view.FindControl<Button>("DetailStarMapRetryButton")!);
            env.Relayout();
            Assert.Equal(2, attempts);
            // 重试成功但汇总全部版本后仍然没有任何依赖：星图只保留根节点，同时显示醒目的项目级说明空态，而不是让大片空画布看起来像坏了。
            Assert.True(empty.IsVisible);
            Assert.False(loading.IsVisible);
            Assert.NotNull(map.Graph);
            Assert.Single(map.NodeLayouts);
            Assert.True(map.NodeLayouts[0].IsRoot);
            Assert.Empty(map.EdgeLayouts);
            Assert.Equal("该项目未声明任何依赖关系", view.FindControl<TextBlock>("DetailStarMapEmptyText")!.Text);
            Assert.Contains("所有版本", view.FindControl<TextBlock>("DetailStarMapEmptyHint")!.Text);
            Assert.Contains("只包含当前项目", view.FindControl<TextBlock>("DetailStarMapEmptyHint")!.Text);
            Assert.False(view.FindControl<Button>("DetailStarMapRetryButton")!.IsVisible, "没有依赖不是加载失败，不显示重试按钮");
            Assert.Contains("汇总全部版本", view.FindControl<TextBlock>("DetailStarMapHintText")!.Text);
            Assert.Contains("未发现任何依赖", view.FindControl<TextBlock>("DetailStarMapHintText")!.Text);
            Assert.Contains("0 个依赖", view.FindControl<TextBlock>("DetailStarMapCountText")!.Text);
        });
    }

    [Fact]
    public void StarMap_zoom_label_follows_auto_fit_when_async_graph_arrives_after_first_layout()
    {
        HeadlessUi.Run(() =>
        {
            Localization.Localization.Initialize();
            Localization.Localization.SetLanguage("zh-CN");
            using var assets = new TempGalleryAssets();
            // 1000x700 下示例图（world 1032x570）会触发自动适配缩小；1400x900 的 fit 被 min(1, …) 夹成 1.0，观察不到标签不同步。
            using var env = new DetailHarness(width: 1000, height: 700);
            DownloadView view = env.View;
            ResourceDetailRequest request = Request("ASYNCGRAPH", "async-graph", "异步星图项目", icon: assets.Image(0));
            env.Provider.InfoHandler = (req, _) => Task.FromResult(MinimalInfo(req));
            var gate = new TaskCompletionSource<StarMapGraph>();
            env.Provider.GraphHandler = async (req, _, _) =>
            {
                StarMapGraph graph = await gate.Task;
                return graph;
            };
            OpenDetail(env, request, [Version("v1", "1.0.0", "1.0.0", "2026-01-01T00:00:00Z", null, ["1.21.4"], ["fabric"])]);

            view.SelectDetailTabForTests("starmap");
            env.Relayout();

            StarMapView map = view.FindControl<StarMapView>("DetailStarMap")!;
            TextBlock zoomText = view.FindControl<TextBlock>("DetailStarMapZoomText")!;
            Border loading = view.FindControl<Border>("DetailStarMapLoading")!;
            Assert.Null(map.Graph);
            Assert.True(loading.IsVisible);
            Assert.Equal("100%", zoomText.Text);

            // 图在首次布局之后异步到达：Graph setter 内 BuildLayout/ApplyFit 把实际缩放改成自动适配值，读数必须同步刷新。
            gate.SetResult(SampleGraph(request, assets));
            Assert.True(WaitFor(() => map.Graph is not null), "异步依赖图完成后应写入星图");
            env.Relayout();

            Assert.True(map.IsAutoFit);
            Assert.True(map.Zoom < 0.999, "1000x700 下示例图应触发自动适配缩小");
            int expected = (int)Math.Round(map.Zoom * 100);
            Assert.NotEqual(100, expected);
            Assert.Equal(expected + "%", zoomText.Text);
            Assert.False(loading.IsVisible);
            Assert.False(view.FindControl<Border>("DetailStarMapEmpty")!.IsVisible);

            // 图到达后第一次点放大也应从实际自动适配值起算，读数与真实缩放一致；重置回到自动适配读数。
            Click(view.FindControl<Button>("DetailStarMapZoomInButton")!);
            Assert.False(map.IsAutoFit);
            Assert.Equal((int)Math.Round(map.Zoom * 100) + "%", zoomText.Text);
            Click(view.FindControl<Button>("DetailStarMapResetButton")!);
            Assert.True(map.IsAutoFit);
            Assert.Equal(expected + "%", zoomText.Text);
        });
    }

    [Fact]
    public void Project_changelog_lists_all_versions_paginates_and_stays_stable_when_download_selection_changes()
    {
        HeadlessUi.Run(() =>
        {
            Localization.Localization.Initialize();
            Localization.Localization.SetLanguage("zh-CN");
            using var env = new DetailHarness();
            DownloadView view = env.View;
            ResourceDetailRequest request = Request("P7dR8mSH", "demo-project", "Demo Project");
            List<ModrinthVersion> versions = Enumerable.Range(1, 7).Reverse()
                .Select(i => Version($"v{i}", $"Demo {i}.0.0", $"{i}.0.0", $"2026-01-{i:00}T10:00:00Z", $"## {i}.0.0\n- 第{i}条更新说明", ["1.21.4"], ["fabric"], i == 7 ? "release" : "beta"))
                .ToList();
            ResourceInfoSnapshot snapshot = new()
            {
                Source = "modrinth",
                ProjectId = request.ProjectId,
                Title = request.Title,
                Summary = "项目级更新日志",
                ChangelogEntries = versions.Select(version => new ResourceChangelogEntry
                {
                    VersionId = version.Id,
                    Title = $"{version.DisplayName} · {version.DateDisplay}",
                    Date = version.DateDisplay,
                    VersionType = version.VersionTypeDisplay,
                    Changelog = version.Changelog!,
                }).ToList(),
            };
            env.Provider.InfoHandler = (_, _) => Task.FromResult(snapshot);
            OpenDetail(env, request, versions);
            view.SelectDetailTabForTests("info");
            env.Relayout();

            NekoExpander expander = view.FindControl<NekoExpander>("DetailChangelogExpander")!;
            TextBlock chip = view.FindControl<TextBlock>("DetailChangelogVersionText")!;
            Button more = view.FindControl<Button>("DetailChangelogMoreButton")!;
            ContentControl host = view.FindControl<ContentControl>("DetailChangelogHost")!;
            Assert.True(expander.IsVisible);
            Assert.False(expander.IsExpanded);
            Assert.Equal("共 7 个版本", chip.Text);
            Assert.True(more.IsVisible);
            Assert.True(more.IsEnabled);
            Assert.Equal("显示更多更新日志", view.FindControl<TextBlock>("DetailChangelogMoreText")!.Text);

            expander.IsExpanded = true;
            env.Relayout();
            string firstPage = TextOf(host);
            Assert.Contains("第7条更新说明", firstPage);
            Assert.Contains("第6条更新说明", firstPage);
            Assert.Contains("第5条更新说明", firstPage);
            Assert.Contains("第4条更新说明", firstPage);
            Assert.Contains("第3条更新说明", firstPage);
            Assert.Contains("Demo 7.0.0 · 2026-01-07", firstPage);
            Assert.DoesNotContain("第2条更新说明", firstPage);
            Assert.DoesNotContain("第1条更新说明", firstPage);
            Assert.True(firstPage.IndexOf("第7条更新说明", StringComparison.Ordinal) < firstPage.IndexOf("第3条更新说明", StringComparison.Ordinal), "更新日志应按版本从新到旧排列");

            Click(more);
            env.Relayout();
            string allPages = TextOf(host);
            foreach (int i in Enumerable.Range(1, 7))
            {
                Assert.Contains($"第{i}条更新说明", allPages);
            }
            Assert.False(more.IsVisible, "7 条日志全部显示后不再需要「显示更多」");
            Assert.Equal("共 7 个版本", chip.Text);

            // 在下载标签选中旧版本：安装/状态仍针对所选版本，但更新日志仍是整个项目的 7 条，分页状态不丢失。
            view.SelectDetailTabForTests("download");
            env.Relayout();
            ItemsControl versionList = view.FindControl<ItemsControl>("DetailVersionList")!;
            Assert.Equal(7, versionList.ItemCount);
            Button? oldVersionButton = versionList.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(button => button.Tag is object tag && tag.GetType().Name == "DetailVersionRow" && button.GetVisualDescendants().OfType<TextBlock>().Any(t => (t.Text ?? string.Empty).Contains("Demo 1.0.0")));
            Assert.NotNull(oldVersionButton);
            Click(oldVersionButton!);
            env.Relayout();
            Assert.Contains("已选择 Demo 1.0.0", view.FindControl<TextBlock>("DetailStatusText")!.Text);
            Assert.Equal(7, versionList.ItemCount);

            view.SelectDetailTabForTests("info");
            env.Relayout();
            Assert.True(expander.IsExpanded);
            Assert.False(more.IsVisible);
            Assert.Equal("共 7 个版本", chip.Text);
            Assert.Equal(allPages, TextOf(host));
            foreach (int i in Enumerable.Range(1, 7))
            {
                Assert.Contains($"第{i}条更新说明", TextOf(host));
            }
        });
    }

    [Fact]
    public void StarMap_is_loaded_once_per_project_and_not_reloaded_when_download_version_changes()
    {
        HeadlessUi.Run(() =>
        {
            Localization.Localization.Initialize();
            Localization.Localization.SetLanguage("zh-CN");
            using var assets = new TempGalleryAssets();
            using var env = new DetailHarness();
            DownloadView view = env.View;
            ResourceDetailRequest request = Request("P7dR8mSH", "fabric-api", "Fabric API", icon: assets.Image(0));
            env.Provider.InfoHandler = (req, _) => Task.FromResult(SampleInfo(assets, req));
            env.Provider.GraphHandler = (req, _, _) => Task.FromResult(SampleGraph(req, assets));
            OpenDetail(env, request);

            view.SelectDetailTabForTests("starmap");
            env.Relayout();
            StarMapView map = view.FindControl<StarMapView>("DetailStarMap")!;
            Assert.True(WaitFor(() => env.Provider.GraphCalls >= 1 && map.Graph is not null), "星图请求应已完成");
            Assert.Equal(1, env.Provider.GraphCalls);
            StarMapGraph firstGraph = map.Graph!;
            Assert.Contains("全部版本", view.FindControl<TextBlock>("DetailStarMapHintText")!.Text);

            // 回下载标签选中旧版本，再回星图：星图是项目级的，不重新请求也不变。
            view.SelectDetailTabForTests("download");
            env.Relayout();
            // 默认筛选可能只显示目标实例对应的版本；切到两个版本共有的 1.21.1，让新旧版本都出现在列表里。
            view.FindControl<ListBox>("DetailGameVersionList")!.SelectedItem = "1.21.1";
            env.Relayout();
            ItemsControl versionList = view.FindControl<ItemsControl>("DetailVersionList")!;
            Assert.Equal(2, versionList.ItemCount);
            Button? oldVersionButton = versionList.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(button => button.Tag is object tag && tag.GetType().Name == "DetailVersionRow" && button.GetVisualDescendants().OfType<TextBlock>().Any(t => (t.Text ?? string.Empty).Contains("0.99.0")));
            Assert.NotNull(oldVersionButton);
            Click(oldVersionButton!);
            env.Relayout();
            Assert.Contains("已选择 Fabric API 0.99.0", view.FindControl<TextBlock>("DetailStatusText")!.Text);
            Assert.Equal(1, env.Provider.GraphCalls);

            view.SelectDetailTabForTests("starmap");
            env.Relayout();
            Assert.Equal(1, env.Provider.GraphCalls);
            Assert.Same(firstGraph, map.Graph);
            Assert.Contains("全部版本", view.FindControl<TextBlock>("DetailStarMapHintText")!.Text);
        });
    }

    // ── ④ 安装前冲突检查 ──────────────────────────────────────────────────────

    private static void OpenModForInstall(DetailHarness env, FakeConflictChecker checker, ResourceDetailRequest? request = null, string type = "mod")
    {
        ResourceDetailRequest detail = request ?? Request("P7dR8mSH", "fabric-api", "Fabric API");
        env.Provider.InfoHandler = (req, _) => Task.FromResult(MinimalInfo(req));
        env.View.ConflictChecker = checker;
        string[] loaders = type == "mod" ? new[] { "fabric", "quilt" } : type == "shader" ? new[] { "iris" } : type == "modpack" ? new[] { "fabric" } : new[] { "minecraft" };
        OpenDetail(env, detail, new[] { Version("v-new", "Fabric API 0.100.0", "0.100.0", "2026-01-02T10:00:00Z", "## 日志", new[] { "1.21.4" }, loaders) });
    }

    [Fact]
    public void Clean_install_skips_conflict_overlay_and_runs_plan()
    {
        HeadlessUi.Run(() =>
        {
            Localization.Localization.Initialize();
            Localization.Localization.SetLanguage("zh-CN");
            using var env = new DetailHarness();
            FakeConflictChecker checker = env.Checker;
            OpenModForInstall(env, checker);
            Click(env.View.FindControl<Button>("DetailInstallButton")!);
            env.Relayout();

            Assert.False(env.View.FindControl<Border>("InstallConflictOverlay")!.IsVisible);
            Assert.Equal(1, checker.Calls);
            Assert.Single(env.Installs);
            ResourceInstallPlan plan = env.Installs[0];
            Assert.Equal("mod", plan.Type);
            Assert.Equal("v-new", plan.Version.Id);
            Assert.Equal("P7dR8mSH", plan.ProjectId);
            Assert.True(plan.IncludeDependencies);
            Assert.Empty(plan.ExtraDependencies);
            Assert.True(env.View.FindControl<Button>("DetailInstallButton")!.IsEnabled);
            InstallConflictRequest request = checker.Requests[0];
            Assert.Equal("P7dR8mSH", request.ProjectId);
            Assert.Equal("v-new", request.VersionId);
            Assert.Equal("fabric-api-0.100.0.jar", request.FileName);
            Assert.Equal("fabric", request.Loader);
            Assert.Equal("1.21.4", request.GameVersion);
            Assert.Equal("mod", request.ProjectType);
            Assert.True(request.TargetDirectory.EndsWith("mods", StringComparison.OrdinalIgnoreCase));
        });
    }

    [Fact]
    public void Clicking_version_row_checks_and_installs_that_version()
    {
        HeadlessUi.Run(() =>
        {
            Localization.Localization.Initialize();
            Localization.Localization.SetLanguage("zh-CN");
            using var env = new DetailHarness();
            OpenModForInstall(env, env.Checker);
            env.Relayout();
            Button row = env.View.FindControl<ItemsControl>("DetailVersionList")!
                .GetVisualDescendants().OfType<Button>()
                .First(button => button.Tag?.GetType().Name == "DetailVersionRow");
            Click(row);
            env.Relayout();
            Assert.Equal(1, env.Checker.Calls);
            Assert.Equal("v-new", Assert.Single(env.Installs).Version.Id);
        });
    }

    [Fact]
    public void Install_uses_instance_json_game_version_instead_of_loader_version()
    {
        HeadlessUi.Run(() =>
        {
            Localization.Localization.Initialize();
            Localization.Localization.SetLanguage("zh-CN");
            const string id = "fabric-loader-0.20.1-26.2";
            using var env = new DetailHarness(tempInstanceId: id);
            string json = Path.Combine(YamlRead.GameDirectory, "versions", id, id + ".json");
            File.WriteAllText(json, "{\"id\":\"" + id + "\",\"inheritsFrom\":\"26.2\"}");
            ResourceDetailRequest request = Request("example", "example", "Example");
            env.Provider.InfoHandler = (req, _) => Task.FromResult(MinimalInfo(req));
            OpenDetail(env, request, [Version("v26", "Example 26.2", "1.0", "2026-01-02T10:00:00Z", null, ["26.2"], ["fabric"])]);
            Click(env.View.FindControl<Button>("DetailInstallButton")!);
            env.Relayout();
            Assert.Equal("26.2", Assert.Single(env.Checker.Requests).GameVersion);
            Assert.Equal("26.2", Assert.Single(env.Installs).GameVersion);
        });
    }

    [Fact]
    public void Warning_only_conflict_requires_explicit_confirmation_and_supports_cancel_or_install_anyway()
    {
        HeadlessUi.Run(() =>
        {
            Localization.Localization.Initialize();
            Localization.Localization.SetLanguage("zh-CN");
            using var env = new DetailHarness();
            FakeConflictChecker checker = env.Checker;
            checker.Handler = _ => ReportWithWarning();
            OpenModForInstall(env, checker);
            Button install = env.View.FindControl<Button>("DetailInstallButton")!;
            Click(install);
            env.Relayout();

            Border overlay = env.View.FindControl<Border>("InstallConflictOverlay")!;
            Assert.True(overlay.IsVisible);
            Assert.Empty(env.Installs);
            Assert.Equal("安装前确认", env.View.FindControl<TextBlock>("ConflictTitleText")!.Text);
            Button confirm = env.View.FindControl<Button>("ConflictConfirmButton")!;
            Button cancel = env.View.FindControl<Button>("ConflictCancelButton")!;
            Assert.True(confirm.IsEnabled);
            Assert.Equal("仍然安装", confirm.Content);
            Assert.Equal("取消", cancel.Content);
            Assert.False(env.View.FindControl<CheckBox>("ConflictInstallDepsCheck")!.IsVisible);
            string overlayText = TextOf(env.View.FindControl<StackPanel>("ConflictListHost")!);
            Assert.Contains("重复安装", overlayText);
            Assert.Contains("sodium-fabric-0.5.8.jar", overlayText);
            Assert.Contains("Fabric API 0.100.0", env.View.FindControl<TextBlock>("ConflictSummaryText")!.Text);
            Assert.True(env.View.FindControl<NekoCard>("ResourceDetailPanel")!.IsVisible);

            // 取消：不安装、关闭浮层、提示已取消。
            Click(cancel);
            env.Relayout();
            Assert.False(overlay.IsVisible);
            Assert.Empty(env.Installs);
            Assert.Contains("已取消", env.View.FindControl<TextBlock>("DetailStatusText")!.Text);

            // 再次安装并明确点「仍然安装」：才真正执行。
            Click(install);
            env.Relayout();
            Assert.True(overlay.IsVisible);
            Click(confirm);
            env.Relayout();
            Assert.False(overlay.IsVisible);
            Assert.Single(env.Installs);
            Assert.Equal(2, checker.Calls);
            Assert.True(env.Installs[0].IncludeDependencies);
            Assert.Empty(env.Installs[0].ExtraDependencies);
        });
    }

    [Fact]
    public void Hard_conflict_blocks_install_and_confirm_button_is_disabled()
    {
        HeadlessUi.Run(() =>
        {
            Localization.Localization.Initialize();
            Localization.Localization.SetLanguage("zh-CN");
            using var env = new DetailHarness();
            FakeConflictChecker checker = env.Checker;
            checker.Handler = _ => ReportWithHardError();
            OpenModForInstall(env, checker);
            Click(env.View.FindControl<Button>("DetailInstallButton")!);
            env.Relayout();

            Border overlay = env.View.FindControl<Border>("InstallConflictOverlay")!;
            Assert.True(overlay.IsVisible);
            Assert.Equal("检测到安装冲突", env.View.FindControl<TextBlock>("ConflictTitleText")!.Text);
            Button confirm = env.View.FindControl<Button>("ConflictConfirmButton")!;
            Assert.False(confirm.IsEnabled);
            Assert.Equal("存在冲突，无法安装", confirm.Content);
            string overlayText = TextOf(env.View.FindControl<StackPanel>("ConflictListHost")!);
            Assert.Contains("不兼容冲突", overlayText);
            Assert.Contains("OptiFine", overlayText);
            Assert.Contains("已安装模组损坏", overlayText);
            Assert.Contains("阻断", overlayText);
            Assert.Contains("需确认", overlayText);
            Assert.False(env.View.FindControl<CheckBox>("ConflictInstallDepsCheck")!.IsVisible);

            // 即使强行触发确认事件，也不得开始安装。
            Click(confirm);
            env.Relayout();
            Assert.True(overlay.IsVisible);
            Assert.Empty(env.Installs);

            // 取消后回到详情页，仍可重新选择版本。
            Click(env.View.FindControl<Button>("ConflictCancelButton")!);
            env.Relayout();
            Assert.False(overlay.IsVisible);
            Assert.True(env.View.FindControl<NekoCard>("ResourceDetailPanel")!.IsVisible);
        });
    }

    [Fact]
    public void Missing_required_dependencies_install_automatically_without_extra_confirmation()
    {
        HeadlessUi.Run(() =>
        {
            Localization.Localization.Initialize();
            Localization.Localization.SetLanguage("zh-CN");
            using var env = new DetailHarness();
            FakeConflictChecker checker = env.Checker;
            checker.Handler = _ => ReportWithMissingDeps();
            OpenModForInstall(env, checker);
            Click(env.View.FindControl<Button>("DetailInstallButton")!);
            env.Relayout();

            Border overlay = env.View.FindControl<Border>("InstallConflictOverlay")!;
            Assert.False(overlay.IsVisible, "仅缺必需前置时应由安装按钮直接触发自动补齐，不再弹确认浮层");
            Assert.Equal(1, checker.Calls);
            Assert.Single(env.Installs);
            ResourceInstallPlan plan = env.Installs[0];
            Assert.True(plan.IncludeDependencies);
            MissingDependencyItem extra = Assert.Single(plan.ExtraDependencies);
            Assert.Equal("P7dR8mSH", extra.ProjectId);
            Assert.Equal("Fabric API", extra.Title);
            Assert.Equal(">=0.90.0", extra.VersionRange);
            Assert.Contains("正在自动安装", env.View.FindControl<TextBlock>("DetailStatusText")!.Text);
        });
    }

    [Fact]
    public void Warnings_with_missing_dependencies_still_require_confirmation_and_keep_auto_install_checked()
    {
        HeadlessUi.Run(() =>
        {
            Localization.Localization.Initialize();
            Localization.Localization.SetLanguage("zh-CN");
            using var env = new DetailHarness();
            FakeConflictChecker checker = env.Checker;
            checker.Handler = _ =>
            {
                InstallConflictReport missing = ReportWithMissingDeps();
                InstallConflictReport warning = ReportWithWarning();
                return new InstallConflictReport
                {
                    Items = missing.Items.Concat(warning.Items).ToList(),
                    MissingDependencies = missing.MissingDependencies,
                };
            };
            OpenModForInstall(env, checker);
            Click(env.View.FindControl<Button>("DetailInstallButton")!);
            env.Relayout();

            Border overlay = env.View.FindControl<Border>("InstallConflictOverlay")!;
            Assert.True(overlay.IsVisible, "同时存在警告时仍需用户明确确认");
            Assert.Empty(env.Installs);
            Assert.Equal("安装前确认", env.View.FindControl<TextBlock>("ConflictTitleText")!.Text);
            Button confirm = env.View.FindControl<Button>("ConflictConfirmButton")!;
            CheckBox autoDeps = env.View.FindControl<CheckBox>("ConflictInstallDepsCheck")!;
            Assert.True(autoDeps.IsVisible);
            Assert.True(autoDeps.IsChecked);
            Assert.True(confirm.IsEnabled);
            Assert.Equal("仍然安装并补齐前置", confirm.Content);
            string overlayText = TextOf(env.View.FindControl<StackPanel>("ConflictListHost")!);
            Assert.Contains("重复安装", overlayText);
            Assert.Contains("Fabric API", overlayText);
            Assert.Contains("自动安装", overlayText);
            Assert.Contains("被 Sodium Extra 需要", overlayText);
            Assert.DoesNotContain("缺少必需前置", overlayText);

            // 取消勾选自动安装前置 -> 确认按钮禁用并说明原因；重新勾选恢复。
            autoDeps.IsChecked = false;
            env.Relayout();
            Assert.False(confirm.IsEnabled);
            Assert.Equal("请先勾选自动安装前置", confirm.Content);
            autoDeps.IsChecked = true;
            env.Relayout();
            Assert.True(confirm.IsEnabled);
            Assert.Equal("仍然安装并补齐前置", confirm.Content);

            Click(confirm);
            env.Relayout();
            Assert.False(overlay.IsVisible);
            Assert.Single(env.Installs);
            ResourceInstallPlan plan = env.Installs[0];
            Assert.True(plan.IncludeDependencies);
            MissingDependencyItem extra = Assert.Single(plan.ExtraDependencies);
            Assert.Equal("P7dR8mSH", extra.ProjectId);
            Assert.Equal("Fabric API", extra.Title);
        });
    }

    [Fact]
    public void Non_auto_installable_missing_dependency_blocks_install_with_manual_hint()
    {
        HeadlessUi.Run(() =>
        {
            Localization.Localization.Initialize();
            Localization.Localization.SetLanguage("zh-CN");
            using var env = new DetailHarness();
            FakeConflictChecker checker = env.Checker;
            checker.Handler = _ => ReportWithMissingDeps(autoInstallable: false);
            OpenModForInstall(env, checker);
            Click(env.View.FindControl<Button>("DetailInstallButton")!);
            env.Relayout();

            Border overlay = env.View.FindControl<Border>("InstallConflictOverlay")!;
            Assert.True(overlay.IsVisible);
            Assert.Equal("检测到安装冲突", env.View.FindControl<TextBlock>("ConflictTitleText")!.Text);
            Button confirm = env.View.FindControl<Button>("ConflictConfirmButton")!;
            Assert.False(confirm.IsEnabled);
            Assert.Equal("存在冲突，无法安装", confirm.Content);
            Assert.False(env.View.FindControl<CheckBox>("ConflictInstallDepsCheck")!.IsVisible);
            string overlayText = TextOf(env.View.FindControl<StackPanel>("ConflictListHost")!);
            Assert.Contains("Fabric API", overlayText);
            Assert.Contains("需手动安装", overlayText);
            Assert.Contains("无法自动安装", overlayText);
            Click(confirm);
            env.Relayout();
            Assert.Empty(env.Installs);
        });
    }

    [Fact]
    public void Modpack_shader_and_resourcepack_installs_skip_the_mod_conflict_checker()
    {
        HeadlessUi.Run(() =>
        {
            Localization.Localization.Initialize();
            Localization.Localization.SetLanguage("zh-CN");
            using var env = new DetailHarness();
            FakeConflictChecker checker = env.Checker;
            checker.Handler = _ => ReportWithHardError();
            foreach ((string type, string id, string title) in new[] { ("shader", "YL57xq9U", "Test Shader Pack"), ("resourcepack", "RP123", "Test Resource Pack"), ("modpack", "MP123", "Test Modpack") })
            {
                env.Installs.Clear();
                ResourceDetailRequest request = Request(id, id.ToLowerInvariant(), title, type);
                OpenModForInstall(env, checker, request, type);
                env.Provider.GraphHandler = null;
                Click(env.View.FindControl<Button>("DetailInstallButton")!);
                env.Relayout();
                Assert.False(env.View.FindControl<Border>("InstallConflictOverlay")!.IsVisible, type + " 不应弹模组冲突浮层");
                ResourceInstallPlan plan = Assert.Single(env.Installs);
                Assert.Equal(type, plan.Type);
                Assert.Equal(title, plan.DisplayName);
                Assert.Empty(plan.ExtraDependencies);
            }
            Assert.Equal(0, checker.Calls);
        });
    }

    [Fact]
    public void Conflict_check_unavailable_still_allows_install_with_status_note()
    {
        HeadlessUi.Run(() =>
        {
            Localization.Localization.Initialize();
            Localization.Localization.SetLanguage("zh-CN");
            using var env = new DetailHarness();
            FakeConflictChecker checker = env.Checker;
            checker.Handler = _ => InstallConflictReport.Unavailable("扫描目录失败");
            OpenModForInstall(env, checker);
            Click(env.View.FindControl<Button>("DetailInstallButton")!);
            env.Relayout();
            Assert.False(env.View.FindControl<Border>("InstallConflictOverlay")!.IsVisible);
            Assert.Single(env.Installs);
            Assert.Contains("冲突检查暂不可用", env.View.FindControl<TextBlock>("DetailStatusText")!.Text);
            Assert.Contains("扫描目录失败", env.View.FindControl<TextBlock>("DetailStatusText")!.Text);
        });
    }

    // ── 截图（默认不写文件；设置 MOFU_DOWNLOAD_SHOTS=<目录> 时输出 PNG 供人工检查） ──────────

    private static void Shot(Window window, string? directory, string name)
    {
        if (string.IsNullOrWhiteSpace(directory)) return;
        Directory.CreateDirectory(directory);
        using var frame = window.CaptureRenderedFrame();
        if (frame is null) return;
        frame.Save(Path.Combine(directory, name + ".png"), PngBitmapEncoderOptions.Default);
    }

    private static Rect InWindow(Visual visual, Window window)
    {
        Point? origin = visual.TranslatePoint(new Point(0, 0), window);
        return origin is null ? default : new Rect(origin.Value, visual.Bounds.Size);
    }

    private static void CaptureDetailAt(int width, int height, TempGalleryAssets assets, string? directory)
    {
        using var env = new DetailHarness(width, height);
        DownloadView view = env.View;
        List<string> metrics = new();
        void Track(string name, Visual visual)
        {
            Rect rect = InWindow(visual, env.Window);
            metrics.Add(name + ": " + rect.X.ToString("0.0") + "," + rect.Y.ToString("0.0") + " " + rect.Width.ToString("0.0") + "x" + rect.Height.ToString("0.0"));
            Assert.True(rect.Width > 2 && rect.Height > 2, name + " 尺寸异常：" + rect);
            Assert.True(rect.X >= -1 && rect.Y >= -1 && rect.Right <= width + 1 && rect.Bottom <= height + 1, name + " 超出窗口：" + rect);
        }

        // 可滚动内容只检查横向不溢出（纵向由 Mod信息 的 ScrollViewer 滚动承接）。
        void TrackHorizontal(string name, Visual visual)
        {
            Rect rect = InWindow(visual, env.Window);
            metrics.Add(name + ": " + rect.X.ToString("0.0") + "," + rect.Y.ToString("0.0") + " " + rect.Width.ToString("0.0") + "x" + rect.Height.ToString("0.0"));
            Assert.True(rect.Width > 2 && rect.Height > 2, name + " 尺寸异常：" + rect);
            Assert.True(rect.X >= -1 && rect.Right <= width + 1, name + " 横向溢出：" + rect);
        }

        ResourceDetailRequest request = Request("P7dR8mSH", "fabric-api", "Fabric API", icon: assets.Image(0), description: "轻量级模组开发框架，提供大量通用 API。");
        env.Provider.InfoHandler = (req, _) => Task.FromResult(SampleInfo(assets, req));
        env.Provider.GraphHandler = (req, _, _) => Task.FromResult(SampleGraph(req, assets));
        OpenDetail(env, request);
        env.Relayout();
        Track("panel", view.FindControl<NekoCard>("ResourceDetailPanel")!);
        Track("tabs", view.FindControl<NekoTabControl>("DetailTabs")!);
        Track("downloadTab", view.FindControl<Grid>("DetailDownloadTab")!);
        Track("targetCombo", view.FindControl<ComboBox>("DetailTargetCombo")!);
        Track("installButton", view.FindControl<Button>("DetailInstallButton")!);
        Track("loaderFabric", view.FindControl<CheckBox>("DetailFabricCheck")!);
        Track("loaderQuilt", view.FindControl<CheckBox>("DetailQuiltCheck")!);
        Track("gameVersionList", view.FindControl<ListBox>("DetailGameVersionList")!);
        Track("versionList", view.FindControl<ItemsControl>("DetailVersionList")!);
        Track("statusText", view.FindControl<TextBlock>("DetailStatusText")!);
        Shot(env.Window, directory, "download-" + width + "x" + height + "-download");

        view.SelectDetailTabForTests("info");
        env.Relayout();
        ItemsControl gallery = view.FindControl<ItemsControl>("DetailGalleryList")!;
        WaitFor(() => gallery.GetVisualDescendants().OfType<Image>().Count(img => img.Tag is ModGalleryItem && img.Source is not null) == 3, 3000);
        env.Relayout();
        if (width == 1400)
        {
            view.FindControl<NekoExpander>("DetailChangelogExpander")!.IsExpanded = true;
            env.Relayout();
        }
        ScrollViewer infoScroll = view.FindControl<ScrollViewer>("DetailInfoTab")!;
        Track("infoScroll", infoScroll);
        metrics.Add("infoExtent: " + infoScroll.Extent.Width.ToString("0.0") + "x" + infoScroll.Extent.Height.ToString("0.0") + " viewport " + infoScroll.Viewport.Width.ToString("0.0") + "x" + infoScroll.Viewport.Height.ToString("0.0"));
        Assert.True(infoScroll.Extent.Width <= infoScroll.Viewport.Width + 2.5, "Mod信息页出现横向溢出：extent " + infoScroll.Extent.Width.ToString("0.0") + " > viewport " + infoScroll.Viewport.Width.ToString("0.0"));
        Track("gallery", gallery);
        TrackHorizontal("infoContent", view.FindControl<StackPanel>("DetailInfoContent")!);
        TrackHorizontal("changelogExpander", view.FindControl<NekoExpander>("DetailChangelogExpander")!);
        TrackHorizontal("taxonomyCard", view.FindControl<Border>("DetailTaxonomyCard")!);
        TrackHorizontal("linksCard", view.FindControl<Border>("DetailLinksCard")!);
        Shot(env.Window, directory, "download-" + width + "x" + height + "-info");

        view.SelectDetailTabForTests("starmap");
        env.Relayout();
        StarMapView map = view.FindControl<StarMapView>("DetailStarMap")!;
        WaitFor(() => map.IconCount >= 3, 3000);
        env.Relayout();
        Track("starMap", map);
        Track("zoomIn", view.FindControl<Button>("DetailStarMapZoomInButton")!);
        Track("zoomText", view.FindControl<TextBlock>("DetailStarMapZoomText")!);
        Track("starHint", view.FindControl<TextBlock>("DetailStarMapHintText")!);
        Track("starCount", view.FindControl<TextBlock>("DetailStarMapCountText")!);
        metrics.Add("starZoom: " + map.Zoom.ToString("0.000") + " world " + map.WorldBounds.Width.ToString("0") + "x" + map.WorldBounds.Height.ToString("0"));
        Assert.True(map.Bounds.Width >= width - 140, "星图画布过窄：" + map.Bounds.Width);
        Assert.True(map.Bounds.Height >= 250, "星图画布过矮：" + map.Bounds.Height);
        Shot(env.Window, directory, "download-" + width + "x" + height + "-starmap");

        // 冲突浮层在窄窗口里也必须完整落在窗口内。
        view.ShowConflictForTests(new ResourceInstallPlan
        {
            Version = SampleVersions()[0],
            Type = "mod",
            GameVersion = "1.21.4",
            Loader = "fabric",
            DisplayName = "Fabric API",
            ProjectId = "P7dR8mSH",
            ProjectTitle = "Fabric API",
            IncludeDependencies = true,
        }, ReportWithHardError(), "Fabric API 1.21.4");
        env.Relayout();
        Track("conflictCard", view.FindControl<Border>("InstallConflictCard")!);
        Track("conflictConfirm", view.FindControl<Button>("ConflictConfirmButton")!);
        Track("conflictCancel", view.FindControl<Button>("ConflictCancelButton")!);
        Shot(env.Window, directory, "download-" + width + "x" + height + "-conflict");
        Click(view.FindControl<Button>("ConflictCancelButton")!);

        if (!string.IsNullOrWhiteSpace(directory))
        {
            File.WriteAllLines(Path.Combine(directory, "layout-" + width + "x" + height + ".txt"), metrics);
        }
    }

    [Fact]
    public void Captures_detail_tabs_at_wide_and_narrow_sizes()
    {
        HeadlessUi.Run(() =>
        {
            string? directory = Environment.GetEnvironmentVariable("MOFU_DOWNLOAD_SHOTS");
            Localization.Localization.Initialize();
            Localization.Localization.SetLanguage("zh-CN");
            using var assets = new TempGalleryAssets();
            CaptureDetailAt(1400, 900, assets, directory);
            CaptureDetailAt(1000, 700, assets, directory);
        });
    }

    [Fact]
    public void Mod_info_tab_applies_document_typography_in_view()
    {
        HeadlessUi.Run(() =>
        {
            Localization.Localization.Initialize();
            Localization.Localization.SetLanguage("zh-CN");
            using var assets = new TempGalleryAssets();
            using var env = new DetailHarness(width: 1000, height: 700);
            DownloadView view = env.View;
            const string body = "# Fabric API\n\nEssential hooks for modding with Fabric.\n\n## Using Fabric API to play with mods\n\nThe downloaded jar file should be placed in your `mods` folder.\n\n- Exposing functionality\n  - 嵌套子项\n- Adding events\n\nAlso check out [Fabric Loader](https://github.com/FabricMC/fabric-loader) for more.";
            const string changelog = "## 快照更新日志\n\n- 修复 **星图** 问题\n- 优化 `Markdown` 排版";
            env.Provider.InfoHandler = (req, _) => Task.FromResult(new ResourceInfoSnapshot
            {
                Source = ResourceDetailRequest.ModrinthSource,
                ProjectId = req.ProjectId,
                Title = req.Title,
                Summary = "轻量级模组开发框架",
                Body = body,
                Changelog = changelog,
                ChangelogVersion = "0.100.0",
                Gallery = [],
            });
            OpenDetail(env, Request("P7dR8mSH", "fabric-api", "Fabric API", icon: assets.Image(0)),
                [Version("v1", "0.100.0", "0.100.0", "2026-01-02T10:00:00Z", changelog, ["1.21.4"], ["fabric"])]);
            view.SelectDetailTabForTests("info");
            env.Relayout();

            // 介绍正文走文档排版：标题层级、行高/字号、嵌套列表缩进与链接色在真实 DownloadView 中生效。
            ContentControl bodyHost = view.FindControl<ContentControl>("DetailBodyHost")!;
            Assert.True(bodyHost.IsVisible);
            StackPanel doc = Assert.IsType<StackPanel>(bodyHost.Content);
            Assert.Contains("md-doc", doc.Classes);
            List<TextBlock> texts = doc.GetVisualDescendants().OfType<TextBlock>().ToList();
            TextBlock h1 = Assert.Single(texts, t => t.Classes.Contains("md-doc-h1"));
            Assert.Equal(21, h1.FontSize);
            Assert.Equal(FontWeight.SemiBold, h1.FontWeight);
            Assert.Equal("Fabric API", InlineText(h1));
            TextBlock h2 = Assert.Single(texts, t => t.Classes.Contains("md-doc-h2"));
            Assert.Equal(16, h2.FontSize);
            Assert.Contains(h2.GetVisualAncestors(), a => a is Border b && b.Classes.Contains("md-doc-h2-wrap"));
            List<TextBlock> bodies = texts.Where(t => t.Classes.Contains("md-doc-body") && !t.Classes.Contains("md-marker")).ToList();
            Assert.NotEmpty(bodies);
            Assert.All(bodies, t => { Assert.Equal(13.5, t.FontSize); Assert.Equal(23, t.LineHeight); });
            TextBlock linkParagraph = Assert.Single(bodies, t => InlineText(t).Contains("Also check out"));
            List<Run> runs = linkParagraph.Inlines!.OfType<Run>().ToList();
            Run link = Assert.Single(runs, r => (r.Text ?? string.Empty) == "Fabric Loader");
            Assert.NotNull(link.Foreground);
            Assert.NotNull(link.TextDecorations);
            Assert.Equal(FontWeight.SemiBold, link.FontWeight);
            Assert.DoesNotContain(runs, r => (r.Text ?? string.Empty).Contains("github.com", StringComparison.OrdinalIgnoreCase));
            TextBlock modsParagraph = Assert.Single(bodies, t => InlineText(t).Contains("downloaded jar"));
            Run inlineCode = Assert.Single(modsParagraph.Inlines!.OfType<Run>(), r => (r.Text ?? string.Empty) == "mods");
            Assert.NotNull(inlineCode.Foreground);
            Assert.NotNull(inlineCode.FontFamily);

            // 无序 + 嵌套列表：marker 仍为项目符号，子项相对父项缩进 18px。
            List<TextBlock> markers = texts.Where(t => t.Classes.Contains("md-doc-marker")).ToList();
            Assert.Equal(["•", "◦", "•"], markers.Select(m => m.Text ?? string.Empty).ToArray());
            Grid row0 = Assert.IsType<Grid>(markers[0].Parent);
            Grid row1 = Assert.IsType<Grid>(markers[1].Parent);
            Grid row2 = Assert.IsType<Grid>(markers[2].Parent);
            Assert.Equal(0, row0.Margin.Left);
            Assert.Equal(18, row1.Margin.Left);
            Assert.Equal(0, row2.Margin.Left);

            // 更新日志同样使用文档排版。
            NekoExpander expander = view.FindControl<NekoExpander>("DetailChangelogExpander")!;
            Assert.True(expander.IsVisible);
            expander.IsExpanded = true;
            env.Relayout();
            // 旧快照只带单条 Changelog 字段时仍按一条项目级日志渲染：外层是条目列表，每条有版本标题 + 文档排版的正文。
            StackPanel changelogContent = Assert.IsType<StackPanel>(view.FindControl<ContentControl>("DetailChangelogHost")!.Content);
            StackPanel changelogDoc = Assert.Single(changelogContent.Children.OfType<StackPanel>().SelectMany(block => block.Children.OfType<StackPanel>()).Where(panel => panel.Classes.Contains("md-doc")));
            Assert.Contains("md-doc", changelogDoc.Classes);
            // 条目自己的版本标题（14px、带专属类）与正文内 Markdown 二级标题（md-doc-h2，16px）互不混淆。
            TextBlock changelogHeading = Assert.Single(changelogContent.Children.OfType<StackPanel>().SelectMany(block => block.Children.OfType<StackPanel>()).SelectMany(heading => heading.Children.OfType<TextBlock>()), t => t.Classes.Contains("changelog-version-title"));
            Assert.Contains("md-doc-title", changelogHeading.Classes);
            Assert.Equal("0.100.0", changelogHeading.Text);
            Assert.Equal(14, changelogHeading.FontSize);
            Assert.DoesNotContain(changelogHeading.Classes, name => name.StartsWith("md-doc-h", StringComparison.Ordinal));
            TextBlock changelogH2 = Assert.Single(changelogDoc.GetVisualDescendants().OfType<TextBlock>(), t => t.Classes.Contains("md-doc-h2"));
            Assert.Equal(16, changelogH2.FontSize);
            TextBlock changelogH2Title = Assert.Single(changelogDoc.GetVisualDescendants().OfType<TextBlock>(), t => t.Classes.Contains("md-doc-title"));
            Assert.Equal(16, changelogH2Title.FontSize);
            Run changelogBold = changelogDoc.GetVisualDescendants().OfType<TextBlock>()
                .SelectMany(t => t.Inlines?.OfType<Run>() ?? Enumerable.Empty<Run>())
                .Single(r => (r.Text ?? string.Empty) == "星图");
            Assert.Equal(FontWeight.SemiBold, changelogBold.FontWeight);
            expander.IsExpanded = false;
            env.Relayout();
        });
    }

    private static string InlineText(TextBlock text) =>
        text.Inlines is { Count: > 0 } inlines
            ? string.Concat(inlines.OfType<Run>().Select(run => run.Text ?? string.Empty))
            : text.Text ?? string.Empty;
}

