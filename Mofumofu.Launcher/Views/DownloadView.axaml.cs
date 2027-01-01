using NekoUI.Controls;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Transformation;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MofuCore.Config;
using MofuCore.Download;
using MofuCore.Download.CurseForge;
using MofuCore.Download.Minecraft;
using MofuCore.Download.Modrinth;
using MofuCore.Java;
using MofuCore.Mods;
using MofuCore.Tools;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Mock;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Plugins;
using NekoUI.Services;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

public sealed class VersionBadgeBrushConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool background = parameter as string == "bg";
        return (value as string) switch
        {
            "april_fools" => ThemeTokens.Brush(background ? "NekoWarningSoftBrush" : "NekoWarningTextBrush"),
            "combat_test" or "pending" => ThemeTokens.Brush(background ? "NekoInfoSoftBrush" : "NekoInfoTextBrush"),
            "snapshot" => ThemeTokens.Brush(background ? "NekoDangerSoftBrush" : "NekoDangerTextBrush"),
            "old_beta" or "old_alpha" => ThemeTokens.Brush(background ? "NekoFieldHoverBrush" : "NekoTextBrush"),
            _ => ThemeTokens.Brush(background ? "NekoSuccessSoftBrush" : "NekoSuccessTextBrush"),
        };
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public partial class DownloadView : UserControl, IRetainedPage
{
    private const int TaskListExitDelayMs = 160;

    private sealed class TaskCard
    {
        public string TaskId { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public string ShortId { get; init; } = string.Empty;
        public DownloadTaskState State { get; set; } = DownloadTaskState.Downloading;
        public Border Root { get; init; } = null!;
        public ProgressBar Bar { get; init; } = null!;
        public TextBlock DetailText { get; init; } = null!;
        public TextBlock StatusText { get; init; } = null!;
        public TextBlock SizeText { get; init; } = null!;
        public Border StatusBadge { get; init; } = null!;
        public TextBlock SpeedText { get; init; } = null!;
        public TextBlock PercentText { get; init; } = null!;
        public Button Toggle { get; init; } = null!;
        public Button Cancel { get; init; } = null!;

        public bool LogOpen;
        public TextBlock LogHint { get; init; } = null!;
        public Border LogPanel { get; init; } = null!;
        public ScrollViewer LogScroll { get; init; } = null!;
        public SelectableTextBlock LogText { get; init; } = null!;
    }

    /// <summary>意外退出后续传用的安装参数快照。</summary>
    private sealed record MinecraftInstallResumePayload(
        string Kind,
        string VersionId,
        string LoaderVersion,
        string InstallSource,
        string InstanceName,
        string? GameDirectory = null);

    private sealed record ModrinthResourceResumePayload(
        string VersionId,
        string Type,
        string? GameVersion,
        string? Loader,
        string DisplayName,
        string? TargetInstanceId,
        string? GameDirectory = null,
        bool? Isolated = null,
        bool? IncludeDependencies = null,
        IReadOnlyList<MissingDependencyItem>? ExtraDependencies = null);

    private const int VersionPageSize = 50;

    private static string StateLabel(DownloadTaskState state) => state switch
    {
        DownloadTaskState.Done => L.T("Download.Task.Status.Done", "已完成"),
        DownloadTaskState.Paused => L.T("Download.Task.Status.Paused", "暂停中"),
        DownloadTaskState.Cancelled => L.T("Download.Task.Status.Cancelled", "已取消"),
        DownloadTaskState.Failed => L.T("Download.Task.Status.Failed", "失败"),
        _ => L.T("Download.Task.Status.Downloading", "下载中"),
    };

    private readonly List<NekoSideViewItem> _tabButtons = new();
    private readonly List<Control> _tabPanels = new();

    private static event Action? ExtensionTabRequested;

    public static void OpenExtensionTab() => ExtensionTabRequested?.Invoke();

    private void OnExtensionTabRequested()
    {
        var button = _tabButtons.FirstOrDefault(b => string.Equals(b.Tag as string, "extension", StringComparison.Ordinal));
        if (button is not null) SideTabs.SelectedItem = button;
    }

    private readonly Dictionary<string, TaskCard> _taskCards = new();
    private readonly Dictionary<string, MinecraftVersion> _minecraftVersions =
        new(StringComparer.OrdinalIgnoreCase);
    // 行按实例关联原始项目和分栏。翻页后不再持有旧结果，同名项目也不会共用安装目标。
    // 构造保持 (ModrinthProject?, string) 两个参数（既有反射测试直接 Activator.CreateInstance）；CurseForge 项目通过可空 init 属性附加。
    private sealed record ResourceSource(ModrinthProject? Project, string Type)
    {
        public CurseForgeProject? CurseForge { get; init; }
    }
    private readonly ConditionalWeakTable<ResourceItem, ResourceSource> _resourceSources = new();

    private const int ResourcePageSize = 20;

    private List<GameVersion> _allVersions = [];
    private VendorJavaKind _javaVendorKind = VendorJavaKind.Zulu;
    // Java 厂商标签往哪边切的（1 右 / -1 左）：候选列表是异步拉回来再刷新的，刷新时顺着这个方向荡入
    private int _javaVendorDirection = 1;
    private IReadOnlyList<VendorJavaCandidate> _javaCandidates = [];
    private List<ModrinthVersion> _detailVersions = [];
    private List<string> _detailGameVersions = [];
    private ModrinthProject? _detailProject;
    private ModrinthVersion? _detailSelectedVersion;
    private string _detailType = "mod";
    private string? _detailGameVersion;
    private bool _detailLoading;
    private bool _detailSuppress;
    private bool _ready;
    private bool _active;
    private bool _versionsReady;
    private bool _watchingTasks;
    private CancellationTokenSource? _javaCts;
    private int _activeTabIndex;
    private int _versionPage;
    private string _gameDirectory = string.Empty;
    private string _minecraftInstallVersionId = string.Empty;
    private IReadOnlyList<ModLoaderVersionInfo> _minecraftLoaderVersions = [];
    private CancellationTokenSource? _minecraftLoaderCts;
    private bool _minecraftInstallReady;
    private CancellationTokenSource? _versionCts;
    private readonly Dictionary<Button, RotateTransform> _refreshSpinIcons = new();
    private DispatcherTimer? _refreshAnimTimer;
    private long _refreshLastTick;
    private double _refreshAngle;
    private double _skeletonPhase;
    private readonly SolidColorBrush _skeletonBarBrush = new();
    private readonly Dictionary<string, ResourceTab> _resourceTabs = new();
    private CancellationTokenSource? _detailCts;

    /// <summary>测试隔离用的版本缓存目录覆盖；生产环境为 null，走系统 LocalApplicationData。</summary>
    internal static string? CacheDirectoryOverride;

    private static string CacheDirectory => !string.IsNullOrWhiteSpace(CacheDirectoryOverride)
        ? CacheDirectoryOverride!
        : Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Mofumofu.Launcher",
            "cache");

    private static string VersionsCachePath => Path.Combine(CacheDirectory, "versions.json");

    public DownloadView()
    {
        InitializeComponent();
        // 首页不需要为三种互斥的详情页挂树。命名控件仍留在本页，首次打开后复用。
        DetailPanelHost.Children.Remove(ResourceDetailPanel);
        DetailPanelHost.Children.Remove(MinecraftInstallPanel);
        DetailPanelHost.Children.Remove(ExtensionDetailPanel);
        ApplyStarMapTheme();

        _gameDirectory = EnsureGameDirectory();
        VersionLoadingOverlay.IsVisible = true;
        ApplySkeletonBrushes();
        PopulateSkeletonPanel(VersionSkeletonPanel, 7);
        PopulateSkeletonPanel(JavaSkeletonPanel, 7);

        _tabButtons.AddRange(new[]
        {
            TabMinecraft, TabMod, TabModpack, TabShader, TabResourcePack, TabJava, TabExtension, TabTasks,
        });
        _tabPanels.AddRange(new Control[]
        {
            MinecraftPanel, ModPanel, ModpackPanel, ShaderPanel,
            ResourcePackPanel, JavaPanel, ExtensionPanel, TasksPanel,
        });
        AttachPanelsToSideView();

        RegisterResumeHandlers();
        // 恢复由服务负责；历史卡片直到真正查看任务时才构建。
        DownloadTaskService.Restore();

        InitializeExtensionPanel();

        VersionPager.PageChanged += page =>
        {
            _versionPage = page;
            RefreshVersions();
        };

        RefreshVersions();

        RestoreActiveTab();

        _ready = true;
        InitializeResourceDetailFeature();
    }

    /// <summary>
    /// 把 XAML 里声明的面板挂到对应导航项的 Content 上：只有选中的那一页会真正挂上视觉树，
    /// 切换由 NekoSideView 统一播推页动画，页面自己不再管可见性与交叉过渡。
    /// </summary>
    private void AttachPanelsToSideView()
    {
        for (int i = 0; i < _tabButtons.Count && i < _tabPanels.Count; i++)
        {
            Control panel = _tabPanels[i];
            PanelHost.Children.Remove(panel);
            panel.IsVisible = true;
            _tabButtons[i].Content = panel;
        }
    }

    /// <summary>
    /// 恢复上次停留的下载标签。老配置没有这个键时留在默认的第一个标签。
    /// 恢复时不走过渡动画：启动时直接切到目标面板即可。
    /// </summary>
    private void RestoreActiveTab()
    {
        string tab = LauncherUiState.NormalizeDownloadTab(LocalSettings.Current.DownloadActiveTab);

        int next = -1;
        for (int i = 0; i < _tabButtons.Count; i++)
        {
            if (string.Equals(_tabButtons[i].Tag as string, tab, StringComparison.Ordinal))
            {
                next = i;
                break;
            }
        }

        if (next < 0 || next == _activeTabIndex) return;

        _activeTabIndex = next;
        SideTabs.SelectedItem = _tabButtons[next];

        EnsureResourceTab(tab);
    }

    private static VersionCacheFile? ReadVersionCache()
    {
        try
        {
            if (!File.Exists(VersionsCachePath)) return null;
            using var stream = File.OpenRead(VersionsCachePath);
            return JsonSerializer.Deserialize<VersionCacheFile>(stream, ServerJsonOptions);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void WriteVersionCache(IReadOnlyList<GameVersion> versions)
    {
        try
        {
            Directory.CreateDirectory(CacheDirectory);
            VersionCacheFile cache = new()
            {
                SavedAt = DateTimeOffset.UtcNow,
                Versions = versions.Select(version => new VersionCacheEntry
                {
                    Id = version.Id,
                    Type = version.Type,
                    TypeKey = version.TypeKey,
                    ReleaseDate = version.ReleaseDate,
                    Installed = version.Installed,
                    Icon = version.Icon,
                }).ToList(),
            };
            string temporary = VersionsCachePath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(cache, ServerJsonOptions));
            File.Move(temporary, VersionsCachePath, true);
        }
        catch (Exception)
        {
        }
    }

    private static readonly JsonSerializerOptions ServerJsonOptions = new() { WriteIndented = false };

    private static string VersionIcon(string type) => DownloadIconConverter.AssetPath(type switch
    {
        "combat_test" or "pending" => "command_block",
        "april_fools" or "snapshot" => "snapshot_version",
        "old_alpha" or "old_beta" => "old_version",
        _ => "vanilla",
    });

    private static string? LoaderIcon(string loader) => loader switch
    {
        "Vanilla" => DownloadIconConverter.AssetPath("vanilla"),
        "Fabric" or "Quilt" => DownloadIconConverter.AssetPath("fabric"),
        "Forge" => DownloadIconConverter.AssetPath("forge"),
        "NeoForge" => DownloadIconConverter.AssetPath("neoforge"),
        "OptiFine" => DownloadIconConverter.AssetPath("command_block"),
        "LiteLoader" => DownloadIconConverter.AssetPath("liteloader"),
        "Cleanroom" => DownloadIconConverter.AssetPath("forge"),
        "LegacyFabric" => DownloadIconConverter.AssetPath("fabric"),
        _ => null,
    };

    private void OnRetryVersionsClick(object? sender, RoutedEventArgs e)
    {
        VersionRetryButton.IsVisible = false;
        VersionOfflineHint.IsVisible = false;
        _ = LoadVersionsAsync(forceRefresh: true, showSkeleton: true);
    }

    private void ShowVersionError(string message)
    {
        VersionOfflineHint.Text = L.T("Download.Version.Error", "获取版本列表失败：{0}", message);
        VersionOfflineHint.IsVisible = true;
        VersionRetryButton.IsVisible = true;
        // 加载遮罩与列表统一由 LoadVersionsAsync 的 finally 更新一次。
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ActivatePage();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DeactivatePage();
        base.OnDetachedFromVisualTree(e);
    }

    public void ActivatePage()
    {
        if (_active) return;
        _active = true;
        ThemeManager.ThemeChanged += OnThemeChanged;
        ApplyStarMapTheme();
        ExtensionTabRequested += OnExtensionTabRequested;
        ActivateTab((string)_tabButtons[_activeTabIndex].Tag!, resuming: true);
        if (MinecraftInstallPanel.IsVisible && MinecraftLoaderLoadingText.IsVisible)
            _ = LoadMinecraftLoaderVersionsAsync(CurrentMinecraftLoaderKind());
        if (ResourceDetailPanel.IsVisible)
            ResumeResourceDetailLoading();
        if (!_versionsReady)
            Dispatcher.UIThread.Post(() =>
            {
                if (_active && !_versionsReady && _versionCts is null)
                    _ = LoadVersionsAsync(readCache: true);
            }, DispatcherPriority.Background);
    }

    public void DeactivatePage()
    {
        if (!_active) return;
        _active = false;
        ThemeManager.ThemeChanged -= OnThemeChanged;
        ExtensionTabRequested -= OnExtensionTabRequested;
        WatchTasks(false);
        CancelCts(ref _versionCts);
        CancelCts(ref _minecraftLoaderCts);
        CancelCts(ref _javaCts);
        CancelCts(ref _extensionCts);
        foreach (var tab in _resourceTabs.Values) CancelCts(ref tab.Request);
        CancelCts(ref _detailCts);
        CancelResourceDetailFeatureRequests();
        StopAllRefreshVisuals();
    }

    // 只停用 UI 订阅，不取消由服务持有的下载。重返任务页时用快照补全期间的增删和进度。
    private void WatchTasks(bool watch)
    {
        if (_watchingTasks == watch) return;
        _watchingTasks = watch;
        if (!watch)
        {
            DownloadTaskService.Added -= OnTaskAdded;
            DownloadTaskService.Changed -= OnTaskChanged;
            DownloadTaskService.Removed -= OnTaskRemoved;
            DownloadTaskService.FinishedCleared -= OnFinishedTasksCleared;
            return;
        }

        DownloadTaskService.Added += OnTaskAdded;
        DownloadTaskService.Changed += OnTaskChanged;
        DownloadTaskService.Removed += OnTaskRemoved;
        DownloadTaskService.FinishedCleared += OnFinishedTasksCleared;
        var snapshots = DownloadTaskService.Snapshots;
        var current = snapshots.Select(item => item.Id).ToHashSet();
        foreach (string id in _taskCards.Keys.Where(id => !current.Contains(id)).ToArray()) OnTaskRemoved(id);
        foreach (var snapshot in snapshots)
        {
            if (_taskCards.ContainsKey(snapshot.Id)) OnTaskChanged(snapshot);
            else CreateTaskCard(snapshot);
        }
    }

    private static void CancelCts(ref CancellationTokenSource? source)
    {
        var current = source;
        source = null;
        if (current is null) return;
        try
        {
            current.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void OnThemeChanged()
    {
        ApplyStarMapTheme();
        ApplySkeletonBrushes();
        foreach (var card in _taskCards.Values)
        {
            ApplyTaskStatus(card);
        }
    }

    private void OnTaskAdded(DownloadTaskSnapshot snapshot)
    {
        if (!_taskCards.ContainsKey(snapshot.Id))
        {
            CreateTaskCard(snapshot);
        }
    }

    private void OnTaskRemoved(string taskId)
    {
        if (!_taskCards.TryGetValue(taskId, out TaskCard? card)) return;

        _taskCards.Remove(taskId);
        DownloadTaskList.Children.Remove(card.Root);
    }

    /// <summary>注册「按 kind 重新发起下载」的处理者：意外退出后点「继续」时用它断点续传。</summary>
    private static void RegisterResumeHandlers()
    {
        DownloadTaskService.RegisterResumeHandler("minecraft-install", static async payload =>
        {
            MinecraftInstallResumePayload? data = JsonSerializer.Deserialize<MinecraftInstallResumePayload>(payload);
            if (data is null || !Enum.TryParse(data.Kind, ignoreCase: true, out ModLoaderKind kind))
                throw new InvalidOperationException("无法读取下载任务参数。");
            if (string.IsNullOrWhiteSpace(data.GameDirectory) || !Directory.Exists(data.GameDirectory))
                throw new InvalidOperationException("原游戏目录不可用或旧任务未记录目录，请重新发起下载。");

            ModLoaderVersionInfo? loader = kind == ModLoaderKind.Vanilla
                ? null
                : new ModLoaderVersionInfo(kind, data.VersionId, data.LoaderVersion,
                    ModLoaderInstaller.DisplayName(kind), true, data.InstallSource);

            await InstallMinecraftAsync(kind, data.VersionId, loader, data.InstanceName, gameDirectoryOverride: data.GameDirectory);
        });

        DownloadTaskService.RegisterResumeHandler("modrinth-resource", static async payload =>
        {
            ModrinthResourceResumePayload? data = JsonSerializer.Deserialize<ModrinthResourceResumePayload>(payload);
            if (data is null || string.IsNullOrWhiteSpace(data.VersionId)) throw new InvalidOperationException("无法读取下载任务参数。");
            if (string.IsNullOrWhiteSpace(data.GameDirectory) || !Directory.Exists(data.GameDirectory) || data.Isolated is null || data.IncludeDependencies is null)
                throw new InvalidOperationException("原游戏目录或安装选项不可用，请重新发起下载。");

            ModrinthVersion version = await ModrinthResourceDownload.GetVersionAsync(data.VersionId);
            await InstallResourceAsync(data.Type, version, data.GameVersion, data.Loader,
                data.DisplayName, data.TargetInstanceId, data.IncludeDependencies.Value, data.ExtraDependencies,
                data.GameDirectory, data.Isolated.Value);
        });
    }

    private void OnTaskChanged(DownloadTaskSnapshot snapshot)
    {
        if (_taskCards.TryGetValue(snapshot.Id, out TaskCard? card))
        {
            ApplySnapshot(card, snapshot);
            if (card.LogOpen) RefreshTaskLog(card);
        }
    }

    private async void OnFinishedTasksCleared()
    {
        var finished = _taskCards.Values.Where(c => c.State == DownloadTaskState.Done).ToList();
        if (finished.Count == 0) return;

        // 逐卡淡出后再真正摘掉，避免整列表「唰」地跳一下
        foreach (TaskCard card in finished)
        {
            UiAnimations.FadeSlideOut(card.Root, 0.96, 6, 150);
        }

        if (UiAnimations.Enabled) await Task.Delay(TaskListExitDelayMs);

        foreach (TaskCard card in finished)
        {
            DownloadTaskList.Children.Remove(card.Root);
            _taskCards.Remove(card.TaskId);
        }
    }

    private TaskCard CreateTaskCard(DownloadTaskSnapshot snapshot)
    {
        var detailText = new TextBlock
        {
            Text = snapshot.Detail,
            FontSize = 11,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
        };
        var statusText = new TextBlock { Text = StateLabel(snapshot.State), FontSize = 10 };
        var badge = new Border
        {
            CornerRadius = UiShapes.Chip,
            Padding = new Thickness(7, 2, 7, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = statusText,
        };
        var logHint = new TextBlock
        {
            Text = L.T("Download.Task.LogHint", "日志 ▸"),
            FontSize = 10.5,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 9, 0),
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
        };

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(new StackPanel { Spacing = 1, Children =
{
    new TextBlock
    {
        Text = $"#{snapshot.ShortId}  {snapshot.Title}",
        FontSize = 13,
        FontWeight = FontWeight.SemiBold,
        Foreground = ThemeTokens.Brush("NekoAccentTextBrush"),
    },
    detailText,
} });
        var headerActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { logHint, badge },
        };
        Grid.SetColumn(headerActions, 1);
        header.Children.Add(headerActions);

        var bar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Value = snapshot.Percent,
            Height = 6,
            CornerRadius = UiShapes.Progress,
            // 主题把轨道也刷成强调色，整条看起来像已经下满；轨道改成低调底色，只有填充段是强调色。
            Background = ThemeTokens.Brush("NekoFieldSoftBrush"),
            Foreground = ThemeTokens.Brush("NekoAccentBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Transitions = UiAnimations.Enabled
                ? new Transitions
                {
                    new DoubleTransition
                    {
                        Property = RangeBase.ValueProperty,
                        Duration = TimeSpan.FromMilliseconds(200),
                        Easing = new CubicEaseOut(),
                    },
                }
                : null,
        };

        var sizeText = new TextBlock
        {
            Text = snapshot.SizeText,
            FontSize = 11,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
            IsVisible = HasInfo(snapshot.SizeText),
        };
        var speedText = new TextBlock
        {
            Text = snapshot.SpeedText,
            FontSize = 11,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
            IsVisible = HasInfo(snapshot.SpeedText),
        };
        var percentText = new TextBlock
        {
            Text = $"{snapshot.Percent:0}%",
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeTokens.Brush("NekoAccentTextBrush"),
            MinWidth = 40,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
        };

        var progressRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(0, 10, 0, 8),
        };
        progressRow.Children.Add(bar);
        Grid.SetColumn(percentText, 1);
        progressRow.Children.Add(percentText);

        var infoStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { sizeText, speedText },
        };

        var toggle = new Button
        {
            Content = snapshot.State == DownloadTaskState.Done
                ? L.T("Download.Task.ToggleDone", "已完成")
                : L.T("Download.Task.Pause", "暂停"),
            Classes = { "ghost" },
            Height = 30,
            Padding = new Thickness(12, 0, 12, 0),
            IsEnabled = snapshot.State != DownloadTaskState.Done && snapshot.CanPause,
        };
        var cancel = new Button
        {
            Content = L.T("Download.Task.Cancel", "取消"),
            Classes = { "ghost" },
            Height = 30,
            Padding = new Thickness(12, 0, 12, 0),
            IsEnabled = snapshot.State != DownloadTaskState.Done,
        };
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children = { toggle, cancel },
            HorizontalAlignment = HorizontalAlignment.Right,
        };

        var bottom = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        bottom.Children.Add(infoStack);
        Grid.SetColumn(actions, 1);
        bottom.Children.Add(actions);

        var logText = new SelectableTextBlock
        {
            FontFamily = ThemeTokens.MonoFont,
            FontSize = 10.5,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
        };
        var logScroll = new ScrollViewer
        {
            Content = logText,
            MaxHeight = 190,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        var logPanel = new Border
        {
            IsVisible = false,
            Margin = new Thickness(0, 10, 0, 0),
            Padding = new Thickness(10, 8),
            CornerRadius = UiShapes.Card,
            Background = ThemeTokens.Brush("NekoFieldSoftBrush"),
            BorderBrush = ThemeTokens.Brush("NekoBorderBrush"),
            BorderThickness = new Thickness(1),
            Child = logScroll,
        };

        var root = new Border
        {
            Classes = { "card-soft" },
            Padding = new Thickness(14),
            Child = new StackPanel
            {
                Spacing = 0,
                Children = { header, progressRow, bottom, logPanel },
            },
        };

        var card = new TaskCard
        {
            TaskId = snapshot.Id,
            Title = snapshot.Title,
            ShortId = snapshot.ShortId,
            State = snapshot.State,
            Root = root,
            Bar = bar,
            DetailText = detailText,
            StatusText = statusText,
            SizeText = sizeText,
            StatusBadge = badge,
            SpeedText = speedText,
            PercentText = percentText,
            Toggle = toggle,
            Cancel = cancel,
            LogHint = logHint,
            LogPanel = logPanel,
            LogScroll = logScroll,
            LogText = logText,
        };

        toggle.Tag = card;
        cancel.Tag = card;
        toggle.Click += OnTaskToggleClick;
        cancel.Click += OnTaskCancelClick;

        header.Cursor = new Cursor(StandardCursorType.Hand);
        header.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            ToggleTaskLog(card);
        };

        ApplyTaskStatus(card);
        _taskCards[card.TaskId] = card;
        DownloadTaskList.Children.Add(root);
        UiAnimations.FadeSlideIn(root, 0.97, 8, 200);
        return card;
    }

    private void ToggleTaskLog(TaskCard card)
    {
        card.LogOpen = !card.LogOpen;
        _ = UiAnimations.SetExpandedAsync(card.LogPanel, card.LogOpen, 180);
        card.LogHint.Text = card.LogOpen
            ? L.T("Download.Task.LogHintOpen", "日志 ▾")
            : L.T("Download.Task.LogHint", "日志 ▸");
        if (card.LogOpen) RefreshTaskLog(card);
    }

    private void RefreshTaskLog(TaskCard card)
    {
        IReadOnlyList<string> lines = DownloadTaskService.GetLog(card.TaskId);
        card.LogText.Text = lines.Count == 0
            ? L.T("Download.Task.LogEmpty", "暂无日志")
            : string.Join("\n", lines);
        card.LogScroll.ScrollToEnd();
    }

    private void ApplySnapshot(TaskCard card, DownloadTaskSnapshot snapshot)
    {
        card.State = snapshot.State;
        card.Bar.Value = snapshot.Percent;
        card.PercentText.Text = $"{snapshot.Percent:0}%";
        card.DetailText.Text = snapshot.Detail;
        card.SizeText.Text = snapshot.SizeText;
        card.SizeText.IsVisible = HasInfo(snapshot.SizeText);
        card.SpeedText.Text = snapshot.SpeedText;
        card.SpeedText.IsVisible = HasInfo(snapshot.SpeedText);
        switch (snapshot.State)
        {
            case DownloadTaskState.Done:
                card.Toggle.Content = L.T("Download.Task.ToggleDone", "已完成");
                card.Toggle.IsEnabled = false;
                card.Cancel.IsEnabled = false;
                break;
            case DownloadTaskState.Paused:
                card.Toggle.Content = L.T("Download.Task.Resume", "继续");
                break;
            case DownloadTaskState.Downloading:
                card.Toggle.Content = L.T("Download.Task.Pause", "暂停");
                break;
            case DownloadTaskState.Cancelled or DownloadTaskState.Failed:
                card.Toggle.IsEnabled = false;
                card.Cancel.IsEnabled = false;
                break;
        }

        ApplyTaskStatus(card);
    }

    private static bool HasInfo(string? text) => !string.IsNullOrWhiteSpace(text) && text != "—";

    private void ApplyTaskStatus(TaskCard card)
    {
        card.StatusText.Text = StateLabel(card.State);
        var (background, foreground) = card.State switch
        {
            DownloadTaskState.Done => (ThemeTokens.Brush("NekoSuccessSoftBrush"), ThemeTokens.Brush("NekoSuccessBrush")),
            DownloadTaskState.Paused => (ThemeTokens.Brush("NekoWarningSoftBrush"), ThemeTokens.Brush("NekoWarningBrush")),
            DownloadTaskState.Cancelled or DownloadTaskState.Failed => (ThemeTokens.Brush("NekoDangerSoftBrush"), ThemeTokens.Brush("NekoDangerBrush")),
            _ => (ThemeTokens.Brush("NekoAccentSoftBrush"), ThemeTokens.Brush("NekoAccentBrush")),
        };
        card.StatusBadge.Background = background;
        card.StatusText.Foreground = foreground;
    }

    private void OnTaskToggleClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: TaskCard card }) return;

        switch (card.State)
        {
            case DownloadTaskState.Done:
                Shell.Toast(L.T("Download.Task.DoneToast", "「{0}」已完成，无需操作", card.TaskId));
                return;
            case DownloadTaskState.Cancelled:
                Shell.Toast(L.T("Download.Task.CancelledToast", "「{0}」已取消，请重新创建任务", card.TaskId));
                return;
            case DownloadTaskState.Failed:
                Shell.Toast(L.T("Download.Task.FailedToast", "「{0}」下载失败，请重试", card.TaskId));
                return;
            case DownloadTaskState.Paused:
                DownloadTaskService.TrySetPaused(card.TaskId, paused: false);
                Shell.Toast(L.T("Download.Task.Resumed", "已继续下载「{0}」", card.Title));
                return;
            default:
                DownloadTaskService.TrySetPaused(card.TaskId, paused: true);
                Shell.Toast(L.T("Download.Task.PausedToast", "已暂停「{0}」", card.Title));
                return;
        }
    }

    private void OnTaskCancelClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: TaskCard card }) return;

        DownloadTaskService.TryCancel(card.TaskId);
        Shell.Toast(L.T("Download.Task.CancelToast", "已取消下载「{0}」", card.Title));
    }

    private void OnClearFinishedTasksClick(object? sender, RoutedEventArgs e)
    {
        var finishedCount = _taskCards.Values.Count(c => c.State == DownloadTaskState.Done);
        DownloadTaskService.RemoveFinished();

        Shell.Toast(finishedCount == 0
            ? L.T("Download.Task.ClearNone", "没有已完成的任务需要清理")
            : L.T("Download.Task.Cleared", "已清理 {0} 个已完成任务", finishedCount));
    }

    private async void OnRefreshClick(object? sender, RoutedEventArgs e)
    {
        if (_activeTabIndex < 0 || _activeTabIndex >= _tabButtons.Count) return;
        string tab = (string)_tabButtons[_activeTabIndex].Tag!;
        switch (tab)
        {
            case "minecraft":
                await LoadVersionsAsync(forceRefresh: true, showSkeleton: true);
                break;
            case "mod" or "modpack" or "shader" or "resourcepack":
                EnsureResourceTab(tab);
                await SearchResourcesAsync(tab, false, 0, showSkeleton: true);
                break;
            case "java":
                await LoadJavaCandidatesAsync();
                break;
            case "extension":
                await RefreshExtensionEntriesAsync(forceRefresh: true);
                break;
            default:
                AnimateListRefresh(DownloadTaskList);
                break;
        }
    }

    private void OnVersionResetFiltersClick(object? sender, RoutedEventArgs e)
    {
        ShowReleaseCheck.IsChecked = true;
        ShowSnapshotCheck.IsChecked = false;
        ShowOldCheck.IsChecked = false;
        ShowAprilFoolsCheck.IsChecked = true;
        ShowCombatTestCheck.IsChecked = true;
        if (VersionSearchBox.Text?.Length > 0) VersionSearchBox.Text = string.Empty;
        _versionPage = 0;
        RefreshVersions();
    }

    private void OnSideTabSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is NekoSideView { SelectedItem: NekoSideViewItem { Tag: string tab } })
            SelectTab(tab);
    }

    private void SelectTab(string tab)
    {
        int next = _tabButtons.FindIndex(button => string.Equals(button.Tag as string, tab, StringComparison.Ordinal));
        if (next < 0 || next == _activeTabIndex) return;

        if (DownloadDetailPage.IsVisible || MinecraftInstallPanel.IsVisible || ResourceDetailPanel.IsVisible)
        {
            ResetResourceDetailState();
            CancelCts(ref _minecraftLoaderCts);
            MinecraftInstallPanel.IsVisible = false;
            ResourceDetailPanel.IsVisible = false;
            CloseDownloadDetailPage();
        }

        _activeTabIndex = next;

        PersistActiveTab(tab);

        // 面板的挂载与推页动画由 NekoSideView 负责，这里只处理页面自己的状态。
        if (_tabPanels[next] is ScrollViewer scroll)
        {
            scroll.Offset = default;
        }

        if (tab == "java") JavaCandidateScroll.Offset = default;
        EnsureResourceTab(tab);
        if (_active) ActivateTab(tab);
    }

    private void ActivateTab(string tab, bool resuming = false)
    {
        WatchTasks(tab == "tasks");
        if (tab == "java" && (!resuming || _javaCandidates.Count == 0 || JavaLoadingOverlay.IsVisible))
            _ = LoadJavaCandidatesAsync();
        else if (tab == "extension") _ = RefreshExtensionEntriesAsync();
        else if (_resourceTabs.TryGetValue(tab, out var resource) && resource.PendingPage is int page &&
                 resource.Request is null)
            _ = SearchResourcesAsync(tab, false, page);
    }

    /// <summary>记住当前所在的下载标签，下次启动回到同一个标签。</summary>
    private static void PersistActiveTab(string tab)
    {
        if (string.Equals(LocalSettings.Current.DownloadActiveTab, tab, StringComparison.Ordinal)) return;
        LocalSettings.Current.DownloadActiveTab = tab;
        LocalSettings.Save();
    }

    private async Task LoadVersionsAsync(bool readCache = false, bool forceRefresh = false, bool showSkeleton = false)
    {
        CancelCts(ref _versionCts);
        _versionsReady = false;
        _versionCts = new CancellationTokenSource();
        var token = _versionCts.Token;
        VersionLoadingOverlay.IsVisible = showSkeleton || _allVersions.Count == 0;
        VersionEmptyState.IsVisible = false;
        VersionOfflineHint.IsVisible = false;
        VersionRetryButton.IsVisible = false;
        SetRefreshButtonBusy(VersionRefreshButton, true);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            if (readCache && !forceRefresh && _allVersions.Count == 0)
            {
                var cache = await Task.Run(ReadVersionCache, token);
                if (token.IsCancellationRequested) return;
                if (cache?.Versions is { Count: > 0 } && cache.Versions.All(v => v?.TypeKey is not null))
                {
                    _allVersions = cache.Versions.Select(entry => CreateGameVersion(
                        entry.Id,
                        entry.TypeKey.Length > 0 ? entry.TypeKey : entry.Type,
                        entry.ReleaseDate,
                        entry.Installed)).ToList();
                    RefreshVersions();
                    if (!showSkeleton) VersionLoadingOverlay.IsVisible = false;
                }
            }

            var versions = forceRefresh
                ? await MinecraftDownload.RefreshVersionsAsync(timeout.Token)
                : await MinecraftDownload.GetVersionsAsync(timeout.Token);
            if (token.IsCancellationRequested) return;
            // 本地文件系统检查不占用 UI 线程；本地化及图标解析仍在 UI 上做。
            var installed = await Task.Run(() =>
            {
                var ids = new HashSet<string>();
                foreach (var version in versions)
                {
                    token.ThrowIfCancellationRequested();
                    if (_gameDirectory.Length > 0 && Directory.Exists(Path.Combine(_gameDirectory, "versions", version.Id)))
                        ids.Add(version.Id);
                }
                return ids;
            }, token);
            if (token.IsCancellationRequested) return;
            var list = versions.Select(version => ToGameVersion(version, installed.Contains(version.Id))).ToList();
            _minecraftVersions.Clear();
            foreach (var version in versions) _minecraftVersions[version.Id] = version;
            if (list.Count > 0)
            {
                _allVersions = list;
                // 后台校验缓存时用户可能已经翻页，仅手动刷新回到第一页。
                if (forceRefresh) _versionPage = 0;
            }
            VersionOfflineHint.IsVisible = false;
            VersionRetryButton.IsVisible = false;
            _versionsReady = true;
            RefreshResourceFilterOptions();
            if (list.Count > 0) WriteVersionCache(list);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (OperationCanceledException) { ShowVersionError(L.T("Download.Version.Timeout", "请求超时")); }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested) ShowVersionError(ex.Message);
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                VersionLoadingOverlay.IsVisible = false;
                SetRefreshButtonBusy(VersionRefreshButton, false);
                RefreshVersions(preserveIfUnchanged: !forceRefresh);
            }
        }
    }

    private static GameVersion ToGameVersion(MinecraftVersion version, bool installed) =>
        CreateGameVersion(version.Id, version.Type, version.ReleaseTime.LocalDateTime.ToString("yyyy-MM-dd"), installed);

    private static GameVersion CreateGameVersion(string id, string rawTypeOrKey, string releaseDate, bool installed)
    {
        // 特殊分类按版本 ID 识别：即使读的是旧磁盘缓存（TypeKey 仍是 snapshot）也能立即归入愚人节。
        string category = MinecraftSpecialVersions.IsAprilFools(id) ? "april_fools"
            : MinecraftSpecialVersions.IsCombatTest(id) ? "combat_test"
            : VersionTypeKey(rawTypeOrKey);
        string label = category switch
        {
            "april_fools" => L.T("Download.Version.Type.AprilFools", "愚人节"),
            "combat_test" => L.T("Download.Version.Type.CombatTest", "战斗更新测试"),
            "snapshot" => L.T("Download.Version.Type.Snapshot", "快照"),
            "old_beta" or "old_alpha" => L.T("Download.Version.Type.Old", "远古"),
            _ => L.T("Download.Version.Type.Release", "正式版"),
        };
        string keywords = category switch
        {
            "april_fools" => "愚人节 愚人节版本 april fools joke",
            "combat_test" => "战斗更新测试 战斗测试 combat test combat",
            _ => string.Empty,
        };
        return new GameVersion(id, label, releaseDate, installed, VersionIcon(category), category)
        {
            FriendlyName = MinecraftSpecialVersions.CombatDisplayName(id),
            SearchKeywords = keywords,
        };
    }

    private static string VersionTypeKey(string value) => value switch
    {
        "release" or "snapshot" or "old_beta" or "old_alpha" or "april_fools" or "combat_test" => value,
        "pending" => "combat_test",
        _ when value == L.T("Download.Version.Type.AprilFools", "愚人节") => "april_fools",
        _ when value == L.T("Download.Version.Type.CombatTest", "战斗更新测试") => "combat_test",
        _ when value == L.T("Download.Version.Type.Release", "正式版") => "release",
        _ when value == L.T("Download.Version.Type.Snapshot", "快照") => "snapshot",
        _ when value == L.T("Download.Version.Type.Old", "远古") => "old_alpha",
        _ => "release",
    };

    private static string LocalizedVersionType(string type) => VersionTypeKey(type) switch
    {
        "april_fools" => L.T("Download.Version.Type.AprilFools", "愚人节"),
        "combat_test" => L.T("Download.Version.Type.CombatTest", "战斗更新测试"),
        "snapshot" => L.T("Download.Version.Type.Snapshot", "快照"),
        "old_beta" or "old_alpha" => L.T("Download.Version.Type.Old", "远古"),
        _ => L.T("Download.Version.Type.Release", "正式版"),
    };

    private void RefreshVersions(bool preserveIfUnchanged = false)
    {
        var query = VersionSearchBox.Text?.Trim() ?? string.Empty;
        bool hasQuery = query.Length > 0;

        // 搜索时跨类型匹配（输入“愚人节”或“Combat Test”不受未勾选的类型框拦截）；
        // 平时严格按五个分类勾选框过滤。
        var filtered = _allVersions.Where(v =>
            MatchesVersionQuery(v, query) &&
            (hasQuery || VersionTypeKey(v.TypeKey) switch
            {
                "release" => ShowReleaseCheck.IsChecked == true,
                "snapshot" => ShowSnapshotCheck.IsChecked == true,
                "old_beta" or "old_alpha" => ShowOldCheck.IsChecked == true,
                "april_fools" => ShowAprilFoolsCheck.IsChecked == true,
                "combat_test" => ShowCombatTestCheck.IsChecked == true,
                _ => true,
            })).ToList();

        int pageCount = Math.Max(1, (filtered.Count + VersionPageSize - 1) / VersionPageSize);
        _versionPage = Math.Clamp(_versionPage, 0, pageCount - 1);
        var pageItems = filtered
            .Skip(_versionPage * VersionPageSize)
            .Take(VersionPageSize)
            .ToList();

        VersionCountText.Text = L.T("Download.Version.Count", "共 {0} 个版本", filtered.Count);
        VersionPager.SetPageCount(pageCount, _versionPage);
        if (VersionEmptyState is not null)
            VersionEmptyState.IsVisible = filtered.Count == 0 && !VersionLoadingOverlay.IsVisible;

        // 缓存首屏和在线清单通常完全相同。按记录值比较当前页，避免滚动中拆掉整页按钮并跳回顶部。
        if (preserveIfUnchanged && VersionList.ItemsSource is IEnumerable<GameVersion> current &&
            current.SequenceEqual(pageItems)) return;

        VersionList.ItemsSource = pageItems;
        VersionListScroll.Offset = default;
        AnimateListRefresh(VersionList);
    }

    private static bool MatchesVersionQuery(GameVersion version, string query) =>
        query.Length == 0
        || version.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
        || version.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
        || version.SearchKeywords.Contains(query, StringComparison.OrdinalIgnoreCase);

    private void OnVersionSearchChanged(object? sender, TextChangedEventArgs e)
    {
        if (!_ready) return;
        _versionPage = 0;
        RefreshVersions();
    }

    private void OnVersionFilterChanged(object? sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _versionPage = 0;
        RefreshVersions();
    }

    private void OnDownloadVersionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string versionId })
        {
            OpenMinecraftInstallPanel(versionId);
        }
    }

    // TEMP-VERIFY: 打开安装面板并选中指定加载器，验证列表高亮
    internal void DebugOpenInstallPanel(int loaderIndex)
    {
        OpenMinecraftInstallPanel("1.21.4");
        MinecraftLoaderSide.SelectedIndex = loaderIndex;
    }

    // 测试接缝：指定 Minecraft 版本打开安装面板并尝试选中指定加载器（验证旧版本下加载器仍可选、高版本下禁用）。
    internal void DebugOpenInstallPanelForVersion(int loaderIndex, string versionId)
    {
        OpenMinecraftInstallPanel(versionId);
        MinecraftLoaderSide.SelectedIndex = loaderIndex;
    }

    private void OpenMinecraftInstallPanel(string versionId)
    {
        CancelCts(ref _minecraftLoaderCts);
        _minecraftInstallVersionId = versionId;

        _minecraftInstallReady = false;
        RefreshMinecraftLoaderAvailability(versionId);
        MinecraftLoaderSide.SelectedIndex = 0;
        MinecraftLoaderVersionCombo.ItemsSource = null;
        MinecraftLoaderVersionRow.IsVisible = false;
        MinecraftLoaderLoadingText.IsVisible = false;
        _minecraftLoaderVersions = [];
        MinecraftInstanceNameBox.Text = versionId;
        MinecraftInstanceNameBox.IsReadOnly = true;
        MinecraftInstallStatus.Text = string.Empty;
        MinecraftInstallButton.IsEnabled = true;
        _minecraftInstallReady = true;

        ShowDownloadDetailPage(MinecraftInstallPanel, L.T("Download.Minecraft.PageTitle", "安装 Minecraft {0}", versionId));
        UiAnimations.Reset(MinecraftInstallPanel);
        UiAnimations.FadeSlideIn(MinecraftInstallPanel, 0.99, 6, 170);
    }

    private void ShowDownloadDetailPage(NekoCard panel, string title)
    {
        if (panel.Parent is null)
        {
            DetailPanelHost.Children.Add(panel);
            GlassEffects.ApplyToPage(panel);
        }

        ResourceDetailPanel.IsVisible = panel == ResourceDetailPanel;
        MinecraftInstallPanel.IsVisible = panel == MinecraftInstallPanel;
        ExtensionDetailPanel.IsVisible = panel == ExtensionDetailPanel;
        DetailPageTitle.Text = title;
        DownloadHome.IsVisible = false;
        DownloadDetailPage.IsVisible = true;
        UiAnimations.Reset(DownloadDetailPage);
        UiAnimations.FadeSlideIn(DownloadDetailPage);
    }

    private void CloseDownloadDetailPage()
    {
        ExtensionDetailPanel.IsVisible = false;
        DownloadHome.IsVisible = true;
        DownloadDetailPage.IsVisible = false;
        SideTabs.ShowContent = true;
    }

    private void OnDetailPageBackClick(object? sender, RoutedEventArgs e)
    {
        if (MinecraftInstallPanel.IsVisible)
        {
            OnCloseMinecraftInstallClick(sender, e);
            return;
        }

        if (ResourceDetailPanel.IsVisible)
        {
            HandleResourceDetailBack();
            return;
        }

        CloseDownloadDetailPage();
    }

    private void OnCloseMinecraftInstallClick(object? sender, RoutedEventArgs e)
    {
        CancelCts(ref _minecraftLoaderCts);
        MinecraftInstallPanel.IsVisible = false;
        CloseDownloadDetailPage();
    }

    private async void OnMinecraftLoaderChanged(object? sender, SelectionChangedEventArgs e)
    {
        // TabControl 在 XAML 填充期间就会自动选中第一项，那时控件字段还没赋值。
        if (MinecraftLoaderSide is null) return;

        ModLoaderKind kind = CurrentMinecraftLoaderKind();

        // NeoForge 的下载源近期在大陆被拦截：选中它安装时给红字预警。
        // 放在就绪判断之前，面板刚打开、还没开始拉版本时也要显示。
        MinecraftNeoForgeNotice.Text = LoaderNotice.NeoForgeBlockedText;
        MinecraftNeoForgeNotice.IsVisible = kind == ModLoaderKind.NeoForge;

        if (!_minecraftInstallReady) return;

        // 当前 Minecraft 版本不支持的加载器绝不能触发版本加载：回退到原版。
        if (!IsMinecraftLoaderAvailable(kind, _minecraftInstallVersionId))
        {
            CancelCts(ref _minecraftLoaderCts);
            _minecraftLoaderVersions = [];
            MinecraftLoaderVersionCombo.ItemsSource = null;
            if (MinecraftLoaderSide.SelectedIndex != 0)
            {
                // 选中变化会再次进入本方法，由原版分支把面板恢复成原版状态。
                MinecraftLoaderSide.SelectedIndex = 0;
            }
            ShowVanillaLoaderState();
            return;
        }

        CancelCts(ref _minecraftLoaderCts);
        _minecraftLoaderVersions = [];
        MinecraftLoaderVersionCombo.ItemsSource = null;
        MinecraftLoaderVersionRow.IsVisible = kind != ModLoaderKind.Vanilla;
        MinecraftInstallStatus.Text = string.Empty;

        if (kind == ModLoaderKind.Vanilla)
        {
            ShowVanillaLoaderState();
            return;
        }

        MinecraftInstanceNameBox.IsReadOnly = false;
        MinecraftInstanceNameBox.Text = DefaultMinecraftInstanceName(kind, string.Empty);
        MinecraftLoaderVersionRow.IsVisible = true;
        MinecraftLoaderLoadingText.IsVisible = true;
        MinecraftInstallButton.IsEnabled = false;
        await LoadMinecraftLoaderVersionsAsync(kind);
    }

    private void ShowVanillaLoaderState()
    {
        MinecraftLoaderLoadingText.IsVisible = false;
        MinecraftLoaderVersionRow.IsVisible = false;
        MinecraftInstanceNameBox.Text = _minecraftInstallVersionId;
        MinecraftInstanceNameBox.IsReadOnly = true;
        MinecraftInstallButton.IsEnabled = true;
    }

    private void OnMinecraftLoaderVersionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_minecraftInstallReady) return;
        ModLoaderKind kind = CurrentMinecraftLoaderKind();
        if (kind == ModLoaderKind.Vanilla) return;

        MinecraftInstallStatus.Text = string.Empty;
        ModLoaderVersionInfo? version = CurrentMinecraftLoaderVersion();
        MinecraftInstanceNameBox.Text = DefaultMinecraftInstanceName(kind, version?.LoaderVersion ?? string.Empty);
    }

    private async Task LoadMinecraftLoaderVersionsAsync(ModLoaderKind kind)
    {
        // 双保险：即使有调用方绕过选中态校验，也绝不请求不适用于当前 Minecraft 版本的加载器。
        if (!IsMinecraftLoaderAvailable(kind, _minecraftInstallVersionId)) return;

        CancellationTokenSource cts = new();
        _minecraftLoaderCts = cts;
        try
        {
            IReadOnlyList<ModLoaderVersionInfo> versions = await ModLoaderInstaller.GetVersionsAsync(
                kind, _minecraftInstallVersionId, cts.Token);
            if (cts.IsCancellationRequested) return;

            Dispatcher.UIThread.Post(() =>
            {
                if (cts.IsCancellationRequested) return;
                _minecraftLoaderVersions = versions;
                MinecraftLoaderLoadingText.IsVisible = false;
                MinecraftLoaderVersionCombo.ItemsSource = versions
                    .Select(version => version.IsStable
                        ? version.DisplayName
                        : version.DisplayName + " " + L.T("Download.Minecraft.Install.TestBuild", "（测试版）"))
                    .ToList();
                MinecraftLoaderVersionCombo.SelectedIndex = versions.Count > 0 ? 0 : -1;
                MinecraftInstallButton.IsEnabled = versions.Count > 0;
                if (versions.Count == 0)
                {
                    MinecraftInstallStatus.Text = L.T("Download.Minecraft.Install.NoLoaderVersion",
                        "没有找到适配 Minecraft {0} 的 {1} 版本。", _minecraftInstallVersionId,
                        ModLoaderInstaller.DisplayName(kind));
                }
                else
                {
                    MinecraftInstanceNameBox.Text = DefaultMinecraftInstanceName(
                        kind, versions[0].LoaderVersion);
                }
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (cts.IsCancellationRequested) return;
                MinecraftLoaderLoadingText.IsVisible = false;
                MinecraftInstallButton.IsEnabled = false;
                MinecraftInstallStatus.Text = L.T("Download.Minecraft.Install.LoaderFailed",
                    "获取加载器版本失败：{0}", ex.Message);
            });
        }
        finally
        {
            if (ReferenceEquals(_minecraftLoaderCts, cts)) _minecraftLoaderCts = null;
            cts.Dispose();
        }
    }

    private ModLoaderKind CurrentMinecraftLoaderKind() =>
        MinecraftLoaderSide.SelectedItem is NekoSideViewItem { Tag: string tag }
        && Enum.TryParse(tag, out ModLoaderKind kind)
            ? kind
            : ModLoaderKind.Vanilla;

    /// <summary>当前 Minecraft 版本是否可用该安装方式（原版始终可用；仅旧版专用加载器受支持范围限制）。</summary>
    private static bool IsMinecraftLoaderAvailable(ModLoaderKind kind, string minecraftVersion)
        => kind == ModLoaderKind.Vanilla
           || (!MinecraftSpecialVersions.IsCombatTest(minecraftVersion)
               && LoaderCompatibility.IsMinecraftVersionSupported(kind, minecraftVersion));

    /// <summary>加载器不适用于当前 Minecraft 版本时，给禁用项 ToolTip 与安装拦截共用的说明文案。</summary>
    private static string MinecraftLoaderUnavailableMessage(ModLoaderKind kind, string minecraftVersion)
    {
        if (MinecraftSpecialVersions.IsCombatTest(minecraftVersion))
            return L.T("Download.Minecraft.Loader.Unsupported.CombatTest", "战斗更新测试版本仅支持原版");

        return kind switch
        {
            ModLoaderKind.Cleanroom => L.T("Download.Minecraft.Loader.Unsupported.Cleanroom",
                "当前 Minecraft 版本不支持 Cleanroom（{0}）：仅支持 Minecraft 1.12.2。", minecraftVersion),
            ModLoaderKind.LiteLoader => L.T("Download.Minecraft.Loader.Unsupported.LiteLoader",
                "当前 Minecraft 版本不支持 LiteLoader（{0}）：仅支持 Minecraft 1.5.2–1.12.2 的旧版本（如 1.7.10、1.8.9、1.12.2）。", minecraftVersion),
            ModLoaderKind.LegacyFabric => L.T("Download.Minecraft.Loader.Unsupported.LegacyFabric",
                "当前 Minecraft 版本不支持 Legacy Fabric（{0}）：仅支持 Minecraft 1.3.1–1.13.2 的旧版本（含部分快照）。", minecraftVersion),
            _ => L.T("Download.Minecraft.Loader.Unsupported.Generic",
                "当前 Minecraft 版本不支持 {1}（{0}）。", minecraftVersion, ModLoaderInstaller.DisplayName(kind)),
        };
    }

    /// <summary>
    /// 按当前所选 Minecraft 版本刷新安装方式列表：仅 LiteLoader / Cleanroom / Legacy Fabric 有固定的
    /// Minecraft 版本支持范围，其余加载器保持可用。禁用项设置 ToolTip 说明，并保证当前选中项仍然可用。
    /// </summary>
    private void RefreshMinecraftLoaderAvailability(string versionId)
    {
        if (MinecraftLoaderSide is null) return;

        foreach (NekoSideViewItem item in MinecraftLoaderSide.Items.OfType<NekoSideViewItem>())
        {
            if (item.Tag is not string tag || !Enum.TryParse(tag, out ModLoaderKind kind)) continue;

            bool available = IsMinecraftLoaderAvailable(kind, versionId);
            // 让禁用项也能弹出提示，而不是因为 IsEnabled=false 被 ToolTip 忽略。
            ToolTip.SetShowOnDisabled(item, true);
            ToolTip.SetTip(item, available ? null : MinecraftLoaderUnavailableMessage(kind, versionId));
            item.IsEnabled = available;
        }

        // 选中的加载器在新版本下不可用时回退到原版；NekoSideViewItem 被禁用时也会通知 NekoSideView 做同样的回退。
        if (!IsMinecraftLoaderAvailable(CurrentMinecraftLoaderKind(), versionId) &&
            MinecraftLoaderSide.SelectedIndex != 0)
        {
            MinecraftLoaderSide.SelectedIndex = 0;
        }
    }

    private ModLoaderVersionInfo? CurrentMinecraftLoaderVersion()
    {
        int index = MinecraftLoaderVersionCombo.SelectedIndex;
        return index >= 0 && index < _minecraftLoaderVersions.Count
            ? _minecraftLoaderVersions[index]
            : null;
    }

    private string DefaultMinecraftInstanceName(ModLoaderKind kind, string loaderVersion)
    {
        if (kind == ModLoaderKind.Vanilla) return _minecraftInstallVersionId;
        if (loaderVersion.Length == 0)
        {
            return kind switch
            {
                ModLoaderKind.Fabric => $"fabric-loader-{_minecraftInstallVersionId}",
                ModLoaderKind.Quilt => $"quilt-loader-{_minecraftInstallVersionId}",
                ModLoaderKind.NeoForge => $"neoforge-{_minecraftInstallVersionId}",
                ModLoaderKind.OptiFine => $"OptiFine_{_minecraftInstallVersionId}",
                ModLoaderKind.LiteLoader => $"liteloader-{_minecraftInstallVersionId}",
                ModLoaderKind.Cleanroom => $"cleanroom-{_minecraftInstallVersionId}",
                ModLoaderKind.LegacyFabric => $"legacy-fabric-{_minecraftInstallVersionId}",
                _ => $"forge-{_minecraftInstallVersionId}",
            };
        }

        return ModLoaderInstaller.DefaultInstanceName(kind, _minecraftInstallVersionId, loaderVersion);
    }

    private async void OnMinecraftInstallClick(object? sender, RoutedEventArgs e)
    {
        if (!_minecraftInstallReady) return;

        ModLoaderKind kind = CurrentMinecraftLoaderKind();
        if (!IsMinecraftLoaderAvailable(kind, _minecraftInstallVersionId))
        {
            // 不允许通过安装按钮绕过禁用态：不启动下载任务，回退原版并提示原因。
            string reason = MinecraftLoaderUnavailableMessage(kind, _minecraftInstallVersionId);
            if (MinecraftLoaderSide.SelectedIndex != 0)
            {
                MinecraftLoaderSide.SelectedIndex = 0;
            }
            else
            {
                ShowVanillaLoaderState();
            }
            MinecraftInstallStatus.Text = string.Empty;
            Shell.Toast(reason);
            return;
        }

        ModLoaderVersionInfo? loader = kind == ModLoaderKind.Vanilla ? null : CurrentMinecraftLoaderVersion();
        if (kind != ModLoaderKind.Vanilla && loader is null)
        {
            Shell.Toast(L.T("Download.Minecraft.Install.PickLoader", "请先选择加载器版本"));
            return;
        }

        string instanceName = kind == ModLoaderKind.Vanilla
            ? _minecraftInstallVersionId
            : (MinecraftInstanceNameBox.Text ?? string.Empty).Trim();
        if (instanceName.Length == 0)
        {
            instanceName = DefaultMinecraftInstanceName(kind, loader?.LoaderVersion ?? string.Empty);
        }

        try
        {
            MinecraftDownload.ValidateVersionId(instanceName);
            if (kind != ModLoaderKind.Vanilla &&
                string.Equals(instanceName, _minecraftInstallVersionId, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    L.T("Download.Minecraft.Install.SameName", "实例名称不能与原版版本号相同。"));
            }
        }
        catch (Exception ex)
        {
            MinecraftInstallStatus.Text = ex.Message;
            return;
        }

        string versionId = _minecraftInstallVersionId;
        MinecraftInstallPanel.IsVisible = false;
        CloseDownloadDetailPage();

        _minecraftVersions.TryGetValue(versionId, out var version);
        if (await InstallMinecraftAsync(kind, versionId, loader, instanceName, version)) RefreshVersions();
    }

    private static async Task<bool> InstallMinecraftAsync(
        ModLoaderKind kind,
        string versionId,
        ModLoaderVersionInfo? loader,
        string instanceName,
        MinecraftVersion? version = null,
        string? gameDirectoryOverride = null)
    {
        // 最后一道拦截：包括断点续传在内的所有安装路径都必须在创建下载任务前通过版本支持性校验。
        if (!IsMinecraftLoaderAvailable(kind, versionId))
        {
            Shell.Toast(MinecraftLoaderUnavailableMessage(kind, versionId));
            return false;
        }

        string title = kind == ModLoaderKind.Vanilla
            ? $"Minecraft {versionId}"
            : $"Minecraft {versionId} · {ModLoaderInstaller.DisplayName(kind)} {loader!.LoaderVersion}";

        string gameDirectory = gameDirectoryOverride ?? EnsureGameDirectory();
        var resume = new DownloadTaskResume(
            "minecraft-install",
            JsonSerializer.Serialize(new MinecraftInstallResumePayload(
                kind.ToString(), versionId, loader?.LoaderVersion ?? string.Empty,
                loader?.InstallSource ?? string.Empty, instanceName, gameDirectory)));

        var task = DownloadTaskService.Start(title,
            L.T("Download.Version.Preparing", "准备下载"), canPause: true, resume);
        double displayedProgress = 0;

        try
        {
            string installDirectory = Path.Combine(
                gameDirectory, "versions", kind == ModLoaderKind.Vanilla ? versionId : instanceName);
            if (!Directory.Exists(installDirectory)) task.RegisterCleanup(installDirectory);
            task.Log(L.T("Download.Log.TargetDir", "安装目录：{0}", installDirectory));
            if (kind == ModLoaderKind.Vanilla)
            {
                var progress = new Progress<MinecraftInstallProgress>(value =>
                {
                    displayedProgress = Math.Max(displayedProgress, Math.Min(99, value.Percentage));
                    task.Report(displayedProgress,
                        string.IsNullOrWhiteSpace(value.Detail) ? value.StageName : $"{value.StageName} · {value.Detail}",
                        value.BytesPerSecond > 0 ? MemoryRead.FormatBytes((long)value.BytesPerSecond) + "/s" : null,
                        value.TotalBytes > 0
                            ? $"{MemoryRead.FormatBytes(Math.Min(value.CompletedBytes, value.TotalBytes))} / {MemoryRead.FormatBytes(value.TotalBytes)} · {value.CompletedFiles}/{value.TotalFiles} 文件"
                            : null);
                });

                var download = new MinecraftDownload(gameDirectory);
                if (version is not null)
                {
                    await download.InstallAsync(version, progress, task.Token, task.Gate);
                }
                else
                {
                    string? metadataUrl = await MinecraftDownload.FindVersionMetadataUrlAsync(
                        versionId, task.Token);
                    if (string.IsNullOrWhiteSpace(metadataUrl))
                    {
                        throw new InvalidOperationException(L.T("Download.Version.NoMetadata",
                            "版本清单中没有找到该版本的元数据地址。"));
                    }

                    await download.InstallAsync(versionId, metadataUrl, progress, task.Token, task.Gate);
                }
            }
            else
            {
                var progress = new Progress<ModLoaderInstallProgress>(value =>
                {
                    displayedProgress = Math.Max(displayedProgress, Math.Min(99, value.Percentage));
                    task.Report(displayedProgress, value.StageName,
                        value.BytesPerSecond > 0 ? MemoryRead.FormatBytes((long)value.BytesPerSecond) + "/s" : null,
                        value.TotalBytes > 0
                            ? $"{MemoryRead.FormatBytes(Math.Min(value.CompletedBytes, value.TotalBytes))} / {MemoryRead.FormatBytes(value.TotalBytes)}"
                            : null);
                });
                await ModLoaderInstaller.InstallAsync(
                    loader!, gameDirectory, instanceName, progress, task.Token, task.Gate);
            }

            task.Complete();
            if (string.Equals(Path.GetFullPath(YamlRead.GameDirectory), Path.GetFullPath(gameDirectory),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                GameState.SetVersion(instanceName);
            LaunchBarRefresh.Request();
            Shell.Toast(L.T("Download.Version.InstallDone", "Minecraft {0} 安装完成", instanceName));
            return true;
        }
        catch (OperationCanceledException)
        {
            task.MarkCancelled();
            Shell.Toast(L.T("Download.Version.CancelDone", "已取消下载 Minecraft {0}", versionId));
        }
        catch (Exception ex)
        {
            task.Fail(ex.Message);
            Shell.Toast(L.T("Download.Version.Failed", "下载 Minecraft {0} 失败：{1}", versionId, ex.Message));
        }
        return false;
    }

    private sealed class ResourceTab(Control root)
    {
        public TextBox Search { get; } = root.FindControl<TextBox>("Search")!;
        public ItemsControl List { get; } = root.FindControl<ItemsControl>("ResourceList")!;
        public TextBlock Count { get; } = root.FindControl<TextBlock>("Count")!;
        public TextBlock Hint { get; } = root.FindControl<TextBlock>("OfflineHint")!;
        public MofuPager Pager { get; } = root.FindControl<MofuPager>("Pager")!;
        public ScrollViewer Scroll { get; } = root.FindControl<ScrollViewer>("ListScroll")!;
        public ComboBox SourceFilter { get; } = root.FindControl<ComboBox>("SourceFilter")!;
        public ComboBox GameVersionFilter { get; } = root.FindControl<ComboBox>("GameVersionFilter")!;
        public ComboBox LoaderFilter { get; } = root.FindControl<ComboBox>("LoaderFilter")!;
        public ComboBox SortFilter { get; } = root.FindControl<ComboBox>("SortFilter")!;
        public StackPanel SourceFilterGroup { get; } = root.FindControl<StackPanel>("SourceFilterGroup")!;
        public StackPanel LoaderFilterGroup { get; } = root.FindControl<StackPanel>("LoaderFilterGroup")!;
        public Button RefreshButton { get; } = root.FindControl<Button>("ResourceRefreshButton")!;
        public StackPanel SkeletonPanel { get; } = root.FindControl<StackPanel>("ResourceSkeletonPanel")!;
        public Button ResetButton { get; } = root.FindControl<Button>("ResetFiltersButton")!;
        public Button EmptyResetButton { get; } = root.FindControl<Button>("EmptyResetButton")!;
        public Button RetryButton { get; } = root.FindControl<Button>("RetryButton")!;
        public Border LoadingState { get; } = root.FindControl<Border>("LoadingState")!;
        public StackPanel EmptyState { get; } = root.FindControl<StackPanel>("EmptyState")!;
        public StackPanel OfflineState { get; } = root.FindControl<StackPanel>("OfflineState")!;
        public TextBlock LoadingStateText { get; } = root.FindControl<TextBlock>("LoadingStateText")!;
        public TextBlock EmptyStateText { get; } = root.FindControl<TextBlock>("EmptyStateText")!;
        public TextBlock EmptyStateHint { get; } = root.FindControl<TextBlock>("EmptyStateHint")!;
        public TextBlock OfflineStateText { get; } = root.FindControl<TextBlock>("OfflineStateText")!;
        public TextBlock OfflineStateHint { get; } = root.FindControl<TextBlock>("OfflineStateHint")!;
        public TextBlock SourceFilterLabel { get; } = root.FindControl<TextBlock>("SourceFilterLabel")!;
        public TextBlock GameVersionFilterLabel { get; } = root.FindControl<TextBlock>("GameVersionFilterLabel")!;
        public TextBlock LoaderFilterLabel { get; } = root.FindControl<TextBlock>("LoaderFilterLabel")!;
        public TextBlock SortFilterLabel { get; } = root.FindControl<TextBlock>("SortFilterLabel")!;
        public CancellationTokenSource? Request;
        public int? PendingPage = 0;
        public bool Suppress;
        public bool HasLoadedOnce;
        public string Source = ResourceDetailRequest.ModrinthSource;
        public string GameVersion = string.Empty;
        public string Loader = string.Empty;
        public string SortIndex = "downloads";
        public bool SortUserPicked;
    }

    private void EnsureResourceTab(string type) => EnsureResourceTabCore(type);

    private Task SearchResourcesAsync(string type, bool debounce, int page = 0, bool showSkeleton = false)
    {
        var tab = _resourceTabs[type];
        CancelCts(ref tab.Request);
        tab.PendingPage = page;
        var cts = new CancellationTokenSource();
        tab.Request = cts;
        return RunResourceSearchWithIndicatorAsync(type, tab, cts, debounce, page, showSkeleton);
    }

    private async Task RunResourceSearchWithIndicatorAsync(
        string type, ResourceTab tab, CancellationTokenSource cts, bool debounce, int page, bool showSkeleton)
    {
        CancellationToken token = cts.Token;
        SetRefreshButtonBusy(tab.RefreshButton, true);
        try
        {
            await RunResourceSearchAsync(type, tab.Search.Text, token, debounce, page, showSkeleton);
        }
        finally
        {
            // 被新请求或离开页面取消的旧请求不抢停新一轮刷新动画。
            if (!token.IsCancellationRequested && ReferenceEquals(tab.Request, cts))
            {
                tab.LoadingState.IsVisible = false;
                SetRefreshButtonBusy(tab.RefreshButton, false);
            }
        }
    }

    private Task SearchResourcesCoreAsync(string type, string? query, CancellationToken token, bool debounce, int page) =>
        RunResourceSearchAsync(type, query, token, debounce, page);

    private void ApplyResources(string type, IReadOnlyList<ModrinthProject> projects, int totalHits, int page) =>
        ApplyResourceResults(type, projects, totalHits, page);

    private void ShowResourceOffline(string type, string message) => ShowResourceOfflineState(type, message);

    private static ResourceItem ToResourceItem(ModrinthProject project, string type)
    {
        string icon = type switch
        {
            "modpack" => "IconFluentCube",
            "shader" => "IconFluentSparkle",
            "resourcepack" => "IconFluentImage",
            _ => "IconFluentBox",
        };
        string author = string.IsNullOrWhiteSpace(project.Slug) ? "Modrinth" : project.Slug;
        return new ResourceItem(
            ChineseResourceName.Display(project.Title, project.Slug),
            author,
            project.Description,
            project.DownloadsDisplay,
            project.FollowsDisplay,
            project.TypeDisplay,
            icon,
            ResourceBadges(project, type));
    }

    private static readonly string[] LoaderOrder =
        ["fabric", "neoforge", "forge", "quilt", "liteloader", "rift"];

    private static IReadOnlyList<ResourceBadge> ResourceBadges(ModrinthProject project, string type)
    {
        const int categoryLimit = 2;
        List<ResourceBadge> badges = [];
        List<string> categories = project.DisplayCategories.Count > 0
            ? project.DisplayCategories
            : project.Categories;

        foreach (string category in categories)
        {
            if (badges.Count >= categoryLimit) break;
            if (LoaderOrder.Contains(category, StringComparer.OrdinalIgnoreCase)) continue;
            string display = LocalizedModCategory(category);
            if (!badges.Any(badge => badge.Label == display)) badges.Add(new ResourceBadge(display));
        }

        if (type is "mod" or "modpack")
        {
            foreach (string loader in LoaderOrder)
            {
                if (project.Categories.Contains(loader, StringComparer.OrdinalIgnoreCase))
                {
                    string label = LoaderBadge(loader);
                    badges.Add(new ResourceBadge(label, LoaderIcon(label)));
                }
            }
        }

        return badges;
    }

    private static string LoaderBadge(string loader) => loader switch
    {
        "fabric" => "Fabric",
        "forge" => "Forge",
        "neoforge" => "NeoForge",
        "quilt" => "Quilt",
        "liteloader" => "LiteLoader",
        "rift" => "Rift",
        _ => loader,
    };

    private static string LocalizedModCategory(string category) => category switch
    {
        "adventure" => L.T("Download.Resource.Category.Adventure", "冒险"),
        "cursed" => L.T("Download.Resource.Category.Cursed", "诅咒"),
        "decoration" => L.T("Download.Resource.Category.Decoration", "装饰"),
        "economy" => L.T("Download.Resource.Category.Economy", "经济"),
        "equipment" => L.T("Download.Resource.Category.Equipment", "装备"),
        "food" => L.T("Download.Resource.Category.Food", "食物"),
        "game-mechanics" => L.T("Download.Resource.Category.GameMechanics", "游戏机制"),
        "library" => L.T("Download.Resource.Category.Library", "前置库"),
        "magic" => L.T("Download.Resource.Category.Magic", "魔法"),
        "management" => L.T("Download.Resource.Category.Management", "管理"),
        "minigame" => L.T("Download.Resource.Category.Minigame", "小游戏"),
        "mobs" => L.T("Download.Resource.Category.Mobs", "生物"),
        "optimization" => L.T("Download.Resource.Category.Optimization", "优化"),
        "social" => L.T("Download.Resource.Category.Social", "社交"),
        "storage" => L.T("Download.Resource.Category.Storage", "存储"),
        "technology" => L.T("Download.Resource.Category.Technology", "科技"),
        "transportation" => L.T("Download.Resource.Category.Transportation", "交通"),
        "utility" => L.T("Download.Resource.Category.Utility", "实用"),
        "worldgen" => L.T("Download.Resource.Category.WorldGen", "世界生成"),
        "atmosphere" => L.T("Download.Resource.Category.Atmosphere", "大气"),
        "audio" => L.T("Download.Resource.Category.Audio", "音频"),
        "blocks" => L.T("Download.Resource.Category.Blocks", "方块"),
        "bloom" => L.T("Download.Resource.Category.Bloom", "泛光"),
        "colored-lighting" => L.T("Download.Resource.Category.ColoredLighting", "彩色光照"),
        "combat" => L.T("Download.Resource.Category.Combat", "战斗"),
        "core-shaders" => L.T("Download.Resource.Category.CoreShaders", "核心光影"),
        "entities" => L.T("Download.Resource.Category.Entities", "实体"),
        "environment" => L.T("Download.Resource.Category.Environment", "环境"),
        "fantasy" => L.T("Download.Resource.Category.Fantasy", "奇幻"),
        "foliage" => L.T("Download.Resource.Category.Foliage", "植被"),
        "fonts" => L.T("Download.Resource.Category.Fonts", "字体"),
        "gui" => L.T("Download.Resource.Category.Gui", "GUI"),
        "high" => L.T("Download.Resource.Category.High", "高配"),
        "items" => L.T("Download.Resource.Category.Items", "物品"),
        "locale" => L.T("Download.Resource.Category.Locale", "语言"),
        "low" => L.T("Download.Resource.Category.Low", "低配"),
        "medium" => L.T("Download.Resource.Category.Medium", "中配"),
        "modded" => L.T("Download.Resource.Category.Modded", "模组"),
        "models" => L.T("Download.Resource.Category.Models", "模型"),
        "path-tracing" => L.T("Download.Resource.Category.PathTracing", "光追"),
        "pbr" => L.T("Download.Resource.Category.Pbr", "PBR"),
        "potato" => L.T("Download.Resource.Category.Potato", "土豆机"),
        "realistic" => L.T("Download.Resource.Category.Realistic", "写实"),
        "reflections" => L.T("Download.Resource.Category.Reflections", "反射"),
        "semi-realistic" => L.T("Download.Resource.Category.SemiRealistic", "半写实"),
        "shadows" => L.T("Download.Resource.Category.Shadows", "阴影"),
        "simplified" => L.T("Download.Resource.Category.Simplified", "简化"),
        "themed" => L.T("Download.Resource.Category.Themed", "主题"),
        "tweaks" => L.T("Download.Resource.Category.Tweaks", "微调"),
        "vanilla-like" => L.T("Download.Resource.Category.VanillaLike", "原版风"),
        _ => CapitalizedCategory(category),
    };

    private static string CapitalizedCategory(string category)
    {
        string text = category.Replace('-', ' ');
        return text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
    }

    private async void OnResourceIconLoaded(object? sender, RoutedEventArgs e)
    {
        if (sender is not Image { Tag: ResourceItem item } image) return;
        if (!_resourceSources.TryGetValue(item, out var source)) return;
        string iconUrl;
        string cacheKey;
        if (source.CurseForge is { } curseForge)
        {
            iconUrl = curseForge.IconUrl;
            cacheKey = $"curseforge:{curseForge.ProjectId}";
        }
        else if (source.Project is { } project)
        {
            iconUrl = project.IconUrl;
            cacheKey = $"modrinth:{project.ProjectId}";
        }
        else
        {
            IconPlaceholder.SetVisible(image, true);
            return;
        }

        if (string.IsNullOrWhiteSpace(iconUrl))
        {
            IconPlaceholder.SetVisible(image, true);
            return;
        }

        try
        {
            Bitmap? bitmap = await ResourceIconCache.LoadAsync(iconUrl, cacheKey);
            if (bitmap is null)
            {
                IconPlaceholder.SetVisible(image, true);
                return;
            }

            image.Source = bitmap;
            IconPlaceholder.SetVisible(image, false);
        }
        catch (Exception)
        {
            IconPlaceholder.SetVisible(image, true);
        }
    }

    private static async Task InstallResourceAsync(
        string type,
        ModrinthVersion version,
        string? gameVersion,
        string? loader,
        string displayName,
        string? targetInstanceId = null,
        bool includeDependencies = true,
        IReadOnlyList<MissingDependencyItem>? extraDependencies = null,
        string? gameDirectoryOverride = null,
        bool? isolationOverride = null)
    {
        string gameDirectory = gameDirectoryOverride ?? EnsureGameDirectory();
        bool isolated = isolationOverride ?? YamlRead.DefaultVersionIsolation;
        var resume = new DownloadTaskResume(
            "modrinth-resource",
            JsonSerializer.Serialize(new ModrinthResourceResumePayload(
                version.Id, type, gameVersion, loader, displayName, targetInstanceId,
                gameDirectory, isolated, includeDependencies, extraDependencies)));
        var task = DownloadTaskService.Start(displayName,
            L.T("Download.Resource.InstallDetail", "正在准备安装…"), canPause: false, resume);

        try
        {
            var progress = new Progress<ModrinthDownloadProgress>(value =>
            {
                double percent = value.Total > 0
                    ? Math.Clamp(value.Completed * 100.0 / value.Total, 0, 100)
                    : 0;
                task.Report(percent, detail: value.Detail);
            });

            if (type == "modpack")
            {
                await InstallModpackAsync(version, gameDirectory, progress, task.Token, task);
                LaunchBarRefresh.Request();
            }
            else
            {
                string contentRoot = gameDirectory;
                if (!string.IsNullOrWhiteSpace(targetInstanceId) && isolated)
                {
                    contentRoot = Path.Combine(gameDirectory, "versions", targetInstanceId);
                }

                string targetDirectory = Path.Combine(contentRoot, type switch
                {
                    "resourcepack" => "resourcepacks",
                    "shader" => "shaderpacks",
                    _ => "mods",
                });
                Directory.CreateDirectory(targetDirectory);

                foreach (ModrinthVersionFile file in version.Files)
                {
                    string targetPath = Path.Combine(targetDirectory, file.Filename);
                    if (!File.Exists(targetPath)) task.RegisterCleanup(targetPath);
                }

                // 冲突检查确认要一起补齐的缺失必需前置：先安装前置，再安装主版本。
                if (extraDependencies is { Count: > 0 })
                {
                    foreach (MissingDependencyItem dependency in extraDependencies)
                    {
                        task.Report(0, detail: L.T("Download.Resource.InstallingDependency", "正在安装前置 {0}…", dependency.DisplayTitle));
                        ModrinthVersion? dependencyVersion = await ResolveDependencyVersionAsync(dependency, gameVersion, loader, task.Token);
                        if (dependencyVersion is null)
                        {
                            throw new InvalidOperationException(L.T("Download.Resource.DependencyUnresolved", "无法解析前置「{0}」的可用版本", dependency.DisplayTitle));
                        }
                        foreach (ModrinthVersionFile file in dependencyVersion.Files)
                        {
                            string targetPath = Path.Combine(targetDirectory, file.Filename);
                            if (!File.Exists(targetPath)) task.RegisterCleanup(targetPath);
                        }
                        await ModrinthResourceDownload.DownloadWithDependenciesAsync(
                            dependencyVersion.Id,
                            targetDirectory,
                            includeDependencies: true,
                            gameVersion,
                            loader,
                            progress,
                            task.Token);
                    }
                }

                await ModrinthResourceDownload.DownloadWithDependenciesAsync(
                    version.Id,
                    targetDirectory,
                    includeDependencies: includeDependencies,
                    gameVersion,
                    loader,
                    progress,
                    task.Token);
            }

            task.Complete();
            Shell.Toast(L.T("Download.Resource.InstallDone", "已安装「{0}」", displayName));
        }
        catch (OperationCanceledException)
        {
            task.MarkCancelled();
            Shell.Toast(L.T("Download.Resource.InstallCancelled", "已取消安装「{0}」", displayName));
        }
        catch (Exception ex)
        {
            task.Fail(ex.Message);
            Shell.Toast(L.T("Download.Resource.InstallFailed", "安装「{0}」失败：{1}", displayName, ex.Message));
        }
    }

    /// <summary>解析缺失前置的版本：优先冲突报告给的 VersionId，其次按目标游戏版本 / 加载器选最新兼容版本。</summary>
    private static async Task<ModrinthVersion?> ResolveDependencyVersionAsync(
        MissingDependencyItem dependency, string? gameVersion, string? loader, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(dependency.VersionId))
        {
            try
            {
                ModrinthVersion? exact = await ModrinthResourceDownload.GetVersionAsync(dependency.VersionId!, cancellationToken);
                if (exact is not null) return exact;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { }
        }
        if (string.IsNullOrWhiteSpace(dependency.ProjectId)) return null;
        try
        {
            IReadOnlyList<ModrinthVersion> versions = await ModrinthResourceDownload.GetVersionsForComboAsync(
                dependency.ProjectId, gameVersion ?? string.Empty, loader ?? string.Empty, cancellationToken);
            ModrinthVersion? match = versions.FirstOrDefault(candidate => candidate.PrimaryFile() is not null);
            if (match is not null) return match;
            IReadOnlyList<ModrinthVersion> all = await ModrinthResourceDetails.GetVersionsAsync(dependency.ProjectId, null, null, cancellationToken);
            return all.FirstOrDefault(candidate => candidate.PrimaryFile() is not null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return null; }
    }

    private static async Task InstallModpackAsync(
        ModrinthVersion version,
        string gameDirectory,
        IProgress<ModrinthDownloadProgress> progress,
        CancellationToken cancellationToken,
        DownloadTaskHandle task)
    {
        ModrinthVersionFile? primary = version.Files.FirstOrDefault(file => file.Primary)
                                       ?? version.Files.FirstOrDefault();
        if (primary is null) throw new InvalidOperationException("整合包没有可下载的主文件");

        string temporary = Path.Combine(gameDirectory, "downloads");
        Directory.CreateDirectory(temporary);

        string mrpackPath = Path.Combine(temporary, primary.Filename);
        if (!File.Exists(mrpackPath)) task.RegisterCleanup(mrpackPath);

        string instanceName = SanitizeDirectoryName(
            version.Name.Length > 0 ? version.Name : version.VersionNumber);
        // 自包含实例：核心直接把版本 JSON/JAR、mods/config 等写进 versions/<instanceName>，
        // 不再在实例目录里嵌套 versions/ 后再复制出来。
        string instanceDirectory = Path.Combine(gameDirectory, "versions", instanceName);
        bool instanceExisted = Directory.Exists(instanceDirectory);

        string mrpack = await ModrinthResourceDownload.DownloadVersionFileAsync(
            primary, temporary, null, cancellationToken);

        var installProgress = new Progress<ModpackInstallProgress>(value => progress.Report(
            new ModrinthDownloadProgress(value.CompletedFiles, Math.Max(1, value.TotalFiles), value.Phase)));

        ModpackInstallResult result = await ModrinthBundleInstall.InstallAsync(
            mrpack,
            gameDirectory,
            new ModpackInstallOptions
            {
                InstallLoader = true,
                JavaExecutable = YamlRead.JavaExecutable,
                InstanceId = instanceName,
            },
            installProgress,
            cancellationToken);

        if (result.Errors.Count > 0)
        {
            if (!instanceExisted && Directory.Exists(instanceDirectory)
                && !Directory.EnumerateFileSystemEntries(instanceDirectory).Any())
            {
                try { Directory.Delete(instanceDirectory); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            throw new InvalidOperationException(string.Join("；", result.Errors));
        }
    }

    private static string SanitizeDirectoryName(string name)
    {
        foreach (char invalid in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(invalid, '_');
        }

        name = name.Trim().Trim('.');
        return name.Length == 0 ? "modpack" : name;
    }

    private static string EnsureGameDirectory()
    {
        try
        {
            string directory = (YamlRead.GameDirectory ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(directory))
            {
                directory = Path.GetFullPath(".minecraft");
                YamlRead.SaveGameDirectory(directory);
            }

            Directory.CreateDirectory(directory);
            return directory;
        }
        catch (Exception)
        {
            return Path.GetFullPath(".minecraft");
        }
    }

    private static string? SelectedGameVersion()
    {
        try
        {
            string gameDirectory = YamlRead.GameDirectory;
            string versionsRoot = Path.Combine(gameDirectory, "versions");
            if (!Directory.Exists(versionsRoot)) return null;

            List<string> ids = [];
            foreach (string directory in Directory.GetDirectories(versionsRoot))
            {
                string json = Path.Combine(directory, Path.GetFileName(directory) + ".json");
                if (File.Exists(json)) ids.Add(Path.GetFileName(directory));
            }
            if (ids.Count == 0) return null;

            string? selected = LocalSettings.Current.SelectedInstanceId;
            if (!string.IsNullOrWhiteSpace(selected))
            {
                string? match = ids.FirstOrDefault(id =>
                    string.Equals(id, selected, StringComparison.OrdinalIgnoreCase));
                if (match is not null) return match;
                match = ids.FirstOrDefault(id =>
                    selected.Contains(id, StringComparison.OrdinalIgnoreCase));
                if (match is not null) return match;
            }

            return ids[0];
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? SelectedLoader()
    {
        string? version = SelectedGameVersion();
        if (string.IsNullOrWhiteSpace(version)) return null;
        string lower = version.ToLowerInvariant();
        if (lower.Contains("fabric")) return "fabric";
        if (lower.Contains("quilt")) return "quilt";
        if (lower.Contains("neoforge")) return "neoforge";
        if (lower.Contains("forge")) return "forge";
        return "vanilla";
    }

    private sealed class DetailVersionRow
    {
        public required ModrinthVersion Version { get; init; }
        public string Name { get; init; } = string.Empty;
        public string Meta { get; init; } = string.Empty;
        public string Type { get; init; } = string.Empty;
        public string Size { get; init; } = string.Empty;
    }

    private sealed class TargetInstance
    {
        public string Id { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public override string ToString() => DisplayName;
    }

    private void OnOpenResourceDetailClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ResourceItem item }) return;
        OpenResourceDetail(item);
    }

    private void OpenResourceDetail(ResourceItem item)
    {
        if (!_resourceSources.TryGetValue(item, out var source)) return;
        if (source.CurseForge is { } curseForge)
        {
            OpenResourceDetailPage(ResourceDetailRequest.From(curseForge, source.Type), pushHistory: false);
            return;
        }
        if (source.Project is null) return;
        OpenResourceDetailPage(ResourceDetailRequest.From(source.Project, source.Type), pushHistory: false);
    }

    private void OnCloseResourceDetailClick(object? sender, RoutedEventArgs e)
    {
        CloseResourceDetailPage();
    }

    private void LoadTargetInstances()
    {
        List<TargetInstance> targets = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        void Add(string? id)
        {
            string value = (id ?? string.Empty).Trim();
            if (value.Length == 0 || !seen.Add(value)) return;
            targets.Add(new TargetInstance { Id = value, DisplayName = value });
        }

        // 以本地 versions 目录为准：Fabric / Forge / NeoForge / Quilt 等自命名实例不在 Mojang 清单里，
        // 过去只在 _allVersions（清单）里找 Installed，导致模组详情页的下拉根本选不到 1.21.4-fabric 这类实例，
        // 只能装到游戏根目录或原版版本。这里先扫描磁盘上的真实版本（目录内有 <id>.json），再合并清单里的已安装项。
        bool scannedLocal = false;
        if (!string.IsNullOrWhiteSpace(_gameDirectory))
        {
            try
            {
                string versionsRoot = Path.Combine(_gameDirectory, "versions");
                if (Directory.Exists(versionsRoot))
                {
                    scannedLocal = true;
                    foreach (string directory in Directory.GetDirectories(versionsRoot)
                                 .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
                    {
                        string id = Path.GetFileName(directory);
                        if (!string.IsNullOrWhiteSpace(id) &&
                            File.Exists(Path.Combine(directory, id + ".json")))
                        {
                            Add(id);
                        }
                    }
                }
            }
            catch (Exception)
            {
            }
        }

        // 清单标为已安装但磁盘扫描没覆盖到的（例如目录暂时不可读）保留兜底。
        if (!scannedLocal && _allVersions.Count > 0)
        {
            foreach (GameVersion version in _allVersions.Where(version => version.Installed)) Add(version.Id);
        }

        targets.Insert(0, new TargetInstance
        {
            Id = string.Empty,
            DisplayName = L.T("Download.Detail.RootTarget", "游戏根目录"),
        });

        _detailSuppress = true;
        DetailTargetCombo.ItemsSource = targets;
        string? selectedId = SelectedGameVersion();
        DetailTargetCombo.SelectedItem = targets.FirstOrDefault(target =>
            string.Equals(target.Id, selectedId, StringComparison.OrdinalIgnoreCase)) ?? targets[0];
        _detailSuppress = false;
        // 打开详情页时下拉会默认选中当前 Minecraft 版本对应的实例（如 1.21.4-fabric）；
        // 这是程序化选中，不会走 SelectionChanged，必须显式按该实例的 游戏版本 过滤版本列表。
        // 但加载器不跟着默认目标实例收窄：默认展示所有加载器的内容（Forge 等都不默认勾选），
        // 只有用户显式切换目标实例时才按该实例加载器同步勾选。
        ApplyDetailTargetSelection(DetailTargetCombo.SelectedItem as TargetInstance, syncLoaders: false);
    }

    private async Task LoadDetailVersionsAsync(string projectId)
    {
        CancelCts(ref _detailCts);
        _detailCts = new CancellationTokenSource();
        CancellationToken token = _detailCts.Token;

        _detailLoading = true;
        DetailVersionsLoading.IsVisible = true;
        try
        {
            IReadOnlyList<ModrinthVersion> versions;
            ResourceDetailRequest? detailRequest = _detailRequest;
            if (detailRequest is not null && IsCurseForgeSource(detailRequest.Source))
            {
                // CurseForge：项目文件列表映射成版本行（下载地址解析与冲突检查在安装时进行）。
                versions = await LoadCurseForgeVersionsAsync(detailRequest, token);
            }
            else if (DetailVersionsLoader is not null)
            {
                ResourceDetailRequest request = detailRequest ?? new ResourceDetailRequest(
                    ResourceDetailRequest.ModrinthSource, projectId, string.Empty, string.Empty, _detailType, string.Empty, string.Empty);
                versions = await DetailVersionsLoader(request, token);
            }
            else
            {
                // 走核心的详情缓存层（与 Mod信息 页共享同一份版本数据）。
                versions = await ModrinthResourceDetails.GetVersionsAsync(projectId, null, null, token);
            }
            if (token.IsCancellationRequested) return;
            _detailVersions = versions
                .Where(version => version is not null)
                .OrderByDescending(version => ParseDate(version.DatePublished))
                .ToList();
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested) return;
            _detailVersions = [];
            DetailStatusText.Text = L.T("Download.Detail.LoadFailed", "版本列表加载失败：{0}", ex.Message);
        }
        _detailLoading = false;
        DetailVersionsLoading.IsVisible = false;
        BuildDetailGameVersions();
        // CurseForge 的更新日志按文件提供：文件列表就绪后按项目级分页懒加载其余文件的日志。
        if (IsCurseForgeDetail) _ = EnsureCurseForgeChangelogAsync();
    }

    private static DateTimeOffset ParseDate(string value) =>
        DateTimeOffset.TryParse(value, out DateTimeOffset parsed) ? parsed : DateTimeOffset.MinValue;

    /// <summary>
    /// 目标实例变化：把版本列表切到该实例的 Minecraft 版本，并按实例加载器同步勾选。
    /// 之前选完 1.21.4-fabric 后列表仍停在最新的 26.4.1，冲突检查会把 26.4.1 的模组判成与 1.21.4 实例不兼容而无法安装。
    /// </summary>
    private void OnDetailTargetChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_detailSuppress || !_ready) return;
        ApplyDetailTargetSelection(DetailTargetCombo.SelectedItem as TargetInstance);
    }

    /// <summary>把目标实例的 Minecraft 版本与加载器应用到详情页的版本筛选；共享游戏根目录则只清除实例约束。</summary>
    /// <param name="syncLoaders">是否按目标实例加载器改写「下载」标签的加载器复选框；打开详情时的默认实例只同步游戏版本。</param>
    private void ApplyDetailTargetSelection(TargetInstance? target, bool syncLoaders = true)
    {
        if (target is null || string.IsNullOrWhiteSpace(target.Id))
        {
            // 回到共享游戏根目录：尊重用户当前手动选择的游戏版本/加载器，不强制改写。
            _detailTargetGameVersion = null;
            return;
        }
        if (IsCurseForgeDetail)
        {
            // CurseForge 文件列表不按游戏版本裁剪，安装时才解析下载地址；保留全部文件供选择。
            return;
        }
        string? instanceGameVersion = GameVersionOfInstance(target.Id);
        if (string.IsNullOrWhiteSpace(instanceGameVersion)) return;
        _detailTargetGameVersion = instanceGameVersion;
        string? loader = LoaderOfInstance(target.Id);
        if (syncLoaders && _detailType is "mod" or "modpack")
        {
            _detailSuppress = true;
            DetailFabricCheck.IsChecked = loader == "fabric";
            DetailForgeCheck.IsChecked = loader == "forge";
            DetailNeoForgeCheck.IsChecked = loader == "neoforge";
            DetailQuiltCheck.IsChecked = loader == "quilt";
            _detailSuppress = false;
        }
        // 版本数据可能还没加载完（打开详情页时 LoadTargetInstances 先于 LoadDetailVersionsAsync）：
        // 此时只记录实例约束，等 LoadDetailVersionsAsync 完成后的 BuildDetailGameVersions 会按它过滤。
        if (_detailVersions.Count > 0) BuildDetailGameVersions();
    }

    private void BuildDetailGameVersions()
    {
        IEnumerable<string> versions = _detailVersions.SelectMany(version => version.GameVersions);
        if (DetailReleaseOnlyCheck.IsChecked == true)
        {
            versions = versions.Where(IsReleaseVersion);
        }

        _detailGameVersions = versions
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(version => version, StringComparer.OrdinalIgnoreCase)
            .ToList();

        string keyword = (DetailGameVersionSearch.Text ?? string.Empty).Trim();
        if (keyword.Length > 0)
        {
            _detailGameVersions = _detailGameVersions
                .Where(version => version.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        // 目标实例指定的游戏版本优先；即使用户在搜索框里过滤了版本列表，也不把实例版本"回退"成列表第一项。
        string? preferred = _detailTargetGameVersion ?? _detailGameVersion;
        _detailSuppress = true;
        DetailGameVersionList.ItemsSource = _detailGameVersions;
        string? keep;
        if (preferred is not null && _detailGameVersions.Contains(preferred, StringComparer.OrdinalIgnoreCase))
        {
            keep = _detailGameVersions.First(version => string.Equals(version, preferred, StringComparison.OrdinalIgnoreCase));
        }
        else if (_detailTargetGameVersion is not null)
        {
            // 实例版本不在该项目的可用版本里：保留实例版本作为筛选条件，让列表显式为空并提示换版本/加载器。
            keep = null;
        }
        else
        {
            keep = _detailGameVersions.FirstOrDefault();
        }
        DetailGameVersionList.SelectedItem = keep;
        _detailSuppress = false;

        _detailGameVersion = keep ?? (_detailTargetGameVersion is not null ? _detailTargetGameVersion : preferred);
        RefreshDetailVersions();
    }

    private static bool IsReleaseVersion(string version)
    {
        if (version.Length == 0) return false;
        bool hasDot = false;
        foreach (char character in version)
        {
            if (character == '.')
            {
                hasDot = true;
                continue;
            }

            if (!char.IsDigit(character)) return false;
        }

        return hasDot;
    }

    private void OnDetailGameVersionSearchChanged(object? sender, TextChangedEventArgs e)
    {
        if (!_ready || _detailProject is null) return;
        BuildDetailGameVersions();
    }

    private void OnDetailGameVersionFilterChanged(object? sender, RoutedEventArgs e)
    {
        if (!_ready || _detailProject is null) return;
        BuildDetailGameVersions();
    }

    private void OnDetailLoaderChanged(object? sender, RoutedEventArgs e)
    {
        if (!_ready || _detailSuppress) return;
        RefreshDetailVersions();
    }

    private void OnDetailGameVersionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_detailSuppress) return;
        // 用户手动选了别的游戏版本：以手动选择为准，不再被目标实例的默认版本覆盖。
        _detailTargetGameVersion = null;
        _detailGameVersion = DetailGameVersionList.SelectedItem as string;
        RefreshDetailVersions();
    }

    private HashSet<string> SelectedLoaders()
    {
        HashSet<string> loaders = new(StringComparer.OrdinalIgnoreCase);
        if (DetailFabricCheck.IsChecked == true) loaders.Add("fabric");
        if (DetailForgeCheck.IsChecked == true) loaders.Add("forge");
        if (DetailNeoForgeCheck.IsChecked == true) loaders.Add("neoforge");
        if (DetailQuiltCheck.IsChecked == true) loaders.Add("quilt");
        return loaders;
    }

    private void RefreshDetailVersions()
    {
        if (_detailProject is null) return;

        HashSet<string> loaders = SelectedLoaders();
        IEnumerable<ModrinthVersion> filtered = _detailVersions;

        if (!string.IsNullOrWhiteSpace(_detailGameVersion))
        {
            filtered = filtered.Where(version =>
                version.GameVersions.Contains(_detailGameVersion!, StringComparer.OrdinalIgnoreCase));
        }

        if (_detailType is "mod" or "modpack" && loaders.Count > 0)
        {
            filtered = filtered.Where(version =>
                version.Loaders.Count == 0 || version.Loaders.Any(loaders.Contains));
        }

        bool curseForge = IsCurseForgeDetail;
        List<DetailVersionRow> rows = filtered.Select(version =>
        {
            if (curseForge && ResolveCurseForgeFile(version.Id) is { } file)
            {
                // CF 行：文件名 · 日期 · 游戏版本 · 加载器；类型 chip 用 CF 发布类型，大小取 CF fileLength。
                List<string> meta = [file.FileName, file.DateDisplay, version.GameVersionsDisplay, version.LoaderDisplay];
                return new DetailVersionRow
                {
                    Version = version,
                    Name = string.IsNullOrWhiteSpace(version.Name) ? file.FileName : version.Name,
                    Meta = string.Join(" · ", meta.Where(part => !string.IsNullOrWhiteSpace(part))),
                    Type = version.VersionTypeDisplay,
                    Size = file.SizeDisplay,
                };
            }
            return new DetailVersionRow
            {
                Version = version,
                Name = string.IsNullOrWhiteSpace(version.Name) ? version.VersionNumber : version.Name,
                Meta = $"{version.VersionNumber} · {version.GameVersionsDisplay} · {version.LoaderDisplay}",
                Type = version.VersionTypeDisplay,
                Size = version.PrimaryFile()?.SizeDisplay ?? string.Empty,
            };
        }).ToList();

        DetailVersionList.ItemsSource = rows;
        DetailVersionCountText.Text = L.T("Download.Detail.Count", "共 {0} 个可用版本", rows.Count);
        if (rows.Count == 0)
        {
            DetailStatusText.Text = L.T("Download.Detail.NoVersion",
                "没有匹配的版本");
            _detailSelectedVersion = null;
        }
        else
        {
            _detailSelectedVersion = rows[0].Version;
            DetailStatusText.Text = L.T("Download.Detail.Selected", "已选择 {0}", rows[0].Name);
        }
        OnDetailVersionsFiltered();
    }

    private void OnDetailVersionClick(object? sender, RoutedEventArgs e)
    {
        if (_detailInstallBusy || sender is not Button { Tag: DetailVersionRow row }) return;
        _detailSelectedVersion = row.Version;
        DetailStatusText.Text = L.T("Download.Detail.Selected", "已选择 {0}", row.Name);
        OnDetailVersionsFiltered();
        OnDetailInstallClick(sender, e);
    }

    private void OnDetailInstallClick(object? sender, RoutedEventArgs e)
    {
        // CurseForge 文件走自己的解析下载地址 / 冲突适配流程；Modrinth 保持原逻辑。
        if (IsCurseForgeDetail)
        {
            _ = BeginCurseForgeDetailInstallAsync();
            return;
        }
        _ = BeginDetailInstallAsync();
    }

    private static string? GameVersionOfInstance(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        string version = ModTargetContextResolver.Resolve(EnsureGameDirectory(), id).GameVersion;
        return string.IsNullOrWhiteSpace(version) ? null : version;
    }

    private static string? LoaderOfInstance(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        string lower = id.ToLowerInvariant();
        if (lower.Contains("neoforge")) return "neoforge";
        if (lower.Contains("quilt")) return "quilt";
        if (lower.Contains("fabric")) return "fabric";
        if (lower.Contains("forge")) return "forge";
        return "vanilla";
    }

    private async Task LoadJavaCandidatesAsync()
    {
        if (!_active) return;
        CancelCts(ref _javaCts);
        _javaCts = new CancellationTokenSource();
        var token = _javaCts.Token;
        JavaPlatformText.Text = VendorJavaInstaller.GetPlatformDisplayName();
        JavaCandidateStatus.Text = L.T("Download.Java.CandidatesLoading", "正在查询可用 Java 版本…");
        JavaCandidateList.ItemsSource = null;
        JavaEmptyOverlay.IsVisible = false;
        JavaLoadingOverlay.IsVisible = true;
        SetRefreshButtonBusy(JavaRefreshButton, true);

        try
        {
            IReadOnlyList<VendorJavaCandidate> candidates =
                await VendorJavaInstaller.QueryAvailableVersionsAsync(_javaVendorKind, token);
            if (token.IsCancellationRequested) return;
            _javaCandidates = candidates;
            JavaCandidateList.ItemsSource = candidates;
            JavaEmptyOverlay.IsVisible = candidates.Count == 0;
            // 列表是异步回来的：顺着刚才切标签的方向荡入，和其它标签页的切页过场一个语言
            UiAnimations.SwingIn(JavaCandidateList, _javaVendorDirection, 260);
            JavaCandidateStatus.Text = candidates.Count == 0
                ? string.Empty
                : L.T("Download.Java.CandidatesCount", "{0} 个可用版本", candidates.Count);
        }
        catch (Exception error)
        {
            if (token.IsCancellationRequested) return;
            JavaCandidateStatus.Text = L.T("Download.Java.CandidatesFailed",
                "查询 Java 版本失败：{0}", error.Message);
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                JavaLoadingOverlay.IsVisible = false;
                SetRefreshButtonBusy(JavaRefreshButton, false);
            }
        }
    }

    private void OnRefreshJavaCandidatesClick(object? sender, RoutedEventArgs e) =>
        _ = LoadJavaCandidatesAsync();

    private void OnJavaVendorTabChanged(object? sender, SelectionChangedEventArgs e)
    {
        if ((sender as TabControl)?.SelectedItem is not TabItem { Tag: string tag } ||
            !Enum.TryParse(tag, out VendorJavaKind kind))
        {
            return;
        }

        // 记下切页方向：往右切从右侧荡入，往左切从左侧荡入
        if (sender is TabControl vendorTabs && e.AddedItems.Count > 0 && e.RemovedItems.Count > 0)
        {
            int added = vendorTabs.Items.IndexOf(e.AddedItems[0]!);
            int removed = vendorTabs.Items.IndexOf(e.RemovedItems[0]!);
            if (added >= 0 && removed >= 0) _javaVendorDirection = added >= removed ? 1 : -1;
        }

        if (_javaVendorKind == kind && _javaCandidates.Count > 0)
        {
            return;
        }

        _javaVendorKind = kind;
        if (_ready)
        {
            _ = LoadJavaCandidatesAsync();
        }
    }

    private async void OnDownloadJavaCandidateClick(object? sender, RoutedEventArgs e)
    {
        VendorJavaCandidate? candidate = (sender as Button)?.Tag as VendorJavaCandidate;
        if (candidate is null)
        {
            Shell.Toast(L.T("Download.Java.SelectVersion", "请先选择一个 Java 版本"));
            return;
        }

        string gameDirectory = EnsureGameDirectory();
        var installer = new VendorJavaInstaller(gameDirectory);
        var task = DownloadTaskService.Start(
            $"{L.T("Download.Java.Runtime", "Java 运行时")} · {candidate.DisplayName}",
            L.T("Download.Java.Preparing", "正在准备下载…"));
        JavaDownloadProgress.IsVisible = true;
        JavaDownloadProgress.Value = 0;
        JavaDownloadStatus.IsVisible = true;
        JavaDownloadStatus.Text = L.T("Download.Java.Preparing", "正在准备下载…");

        try
        {
            var progress = new Progress<VendorJavaProgress>(value =>
            {
                double percent = value.TotalBytes > 0
                    ? Math.Clamp(value.CompletedBytes * 100.0 / value.TotalBytes, 0, 100)
                    : 0;
                task.Report(percent, value.Phase,
                    null,
                    value.TotalBytes > 0
                        ? $"{MemoryRead.FormatBytes(value.CompletedBytes)} / {MemoryRead.FormatBytes(value.TotalBytes)}"
                        : null);
                Dispatcher.UIThread.Post(() =>
                {
                    JavaDownloadProgress.Value = percent;
                    if (!string.IsNullOrWhiteSpace(value.Phase))
                    {
                        JavaDownloadStatus.Text = $"{value.Phase} · {percent:0}%";
                    }
                });
            });

            VendorJavaRuntime runtime = await installer.InstallCandidateAsync(candidate, progress);
            YamlRead.SaveJava(runtime.JavaExecutablePath, runtime.DisplayName);
            task.Complete(L.T("Download.Java.InstallDone", "已安装并启用 {0}", runtime.DisplayName));
            JavaDownloadProgress.Value = 100;
            JavaDownloadStatus.Text = L.T("Download.Java.InstallDone", "已安装并启用 {0}", runtime.DisplayName);
            Shell.Toast(L.T("Download.Java.InstallDone", "已安装并启用 {0}", runtime.DisplayName));
        }
        catch (Exception error)
        {
            task.Fail(error.Message);
            JavaDownloadStatus.Text = L.T("Download.Java.InstallFailed",
                "Java 运行时安装失败：{0}", error.Message);
            Shell.Toast(JavaDownloadStatus.Text);
        }
    }

    private static string SafeGameDirectory()
    {
        try
        {
            string directory = YamlRead.GameDirectory;
            return string.IsNullOrWhiteSpace(directory) ? string.Empty : directory.Trim();
        }
        catch
        {
            return string.Empty;
        }
    }

    private void ApplySkeletonBrushes()
    {
        Color text = ThemeTokens.Color("NekoTextBrush");
        _skeletonBarBrush.Color = Color.FromArgb(0x2A, text.R, text.G, text.B);
    }

    private Border SkeletonBlock(double width, double height, CornerRadius radius, bool alignRight = false) =>
        new()
        {
            Width = width,
            Height = height,
            CornerRadius = radius,
            Background = _skeletonBarBrush,
            HorizontalAlignment = alignRight ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };

    private void PopulateSkeletonPanel(Panel panel, int count, string? rowTag = null)
    {
        if (panel is null) return;
        panel.Children.Clear();
        for (int i = 0; i < count; i++)
        {
            var textBars = new StackPanel
            {
                Spacing = 8,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 12, 0),
            };
            textBars.Children.Add(SkeletonBlock(150 + (i % 3) * 34, 12, new CornerRadius(6)));
            textBars.Children.Add(SkeletonBlock(90 + (i % 2) * 24, 10, new CornerRadius(5)));

            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
            var iconBlock = SkeletonBlock(38, 38, UiShapes.IconContainer);
            var actionBlock = SkeletonBlock(76, 30, UiShapes.Button, alignRight: true);
            Grid.SetColumn(textBars, 1);
            Grid.SetColumn(actionBlock, 2);
            grid.Children.Add(iconBlock);
            grid.Children.Add(textBars);
            grid.Children.Add(actionBlock);

            var row = new Border
            {
                MinHeight = 54,
                Padding = new Thickness(8, 7),
                Margin = new Thickness(0, 1),
                Child = grid,
                Opacity = 0.85,
                Tag = rowTag,
            };
            panel.Children.Add(row);
        }
    }

    private DispatcherTimer EnsureRefreshTimer()
    {
        if (_refreshAnimTimer is not null) return _refreshAnimTimer;
        _refreshAnimTimer = AmbientTimers.Create(TimeSpan.FromMilliseconds(16));
        _refreshAnimTimer.Tick += (_, _) => TickRefreshAnimation();
        return _refreshAnimTimer;
    }

    /// <summary>刷新图标按真实时间连续旋转（360°/秒），骨架行按相位错峰呼吸。</summary>
    private void TickRefreshAnimation()
    {
        long now = Environment.TickCount64;
        double dt = _refreshLastTick == 0 ? 16 : Math.Clamp(now - _refreshLastTick, 1, 100);
        _refreshLastTick = now;
        _refreshAngle = (_refreshAngle + dt * 0.36) % 360;
        _skeletonPhase = (_skeletonPhase + dt * 0.004) % (Math.PI * 2);

        foreach (RotateTransform rotate in _refreshSpinIcons.Values) rotate.Angle = _refreshAngle;

        if (VersionLoadingOverlay.IsVisible) PulseSkeletonChildren(VersionSkeletonPanel.Children);
        if (JavaLoadingOverlay.IsVisible) PulseSkeletonChildren(JavaSkeletonPanel.Children);
        foreach (ResourceTab tab in _resourceTabs.Values)
        {
            if (tab.LoadingState.IsVisible) PulseSkeletonChildren(tab.SkeletonPanel.Children);
        }

        if (_extensionLoading)
        {
            PulseSkeletonChildren(ExtensionEntryList.Children
                .Where(child => child is Control { Tag: "skeleton" })
                .Cast<Control>());
        }
    }

    private void PulseSkeletonChildren(IEnumerable<Control> rows)
    {
        int index = 0;
        foreach (Control row in rows)
        {
            row.Opacity = 0.45 + 0.5 * (0.5 + 0.5 * Math.Sin(_skeletonPhase - index * 0.55));
            index++;
        }
    }

    private void SetRefreshButtonBusy(Button? button, bool busy)
    {
        if (button is null) return;
        if (!busy)
        {
            button.Classes.Set("refreshing", false);
            if (_refreshSpinIcons.Remove(button, out RotateTransform? transform)) transform.Angle = 0;
            if (_refreshSpinIcons.Count == 0)
            {
                _refreshAnimTimer?.Stop();
                _refreshLastTick = 0;
            }
            return;
        }

        button.Classes.Set("refreshing", true);
        if (_refreshSpinIcons.ContainsKey(button)) return;
        IconParkIcon? icon = button.GetLogicalDescendants().OfType<IconParkIcon>().FirstOrDefault();
        if (icon is null) return;

        var rotate = new RotateTransform { Angle = _refreshAngle };
        icon.RenderTransformOrigin = RelativePoint.Center;
        icon.RenderTransform = rotate;
        _refreshSpinIcons[button] = rotate;

        DispatcherTimer timer = EnsureRefreshTimer();
        _refreshLastTick = Environment.TickCount64;
        if (!timer.IsEnabled) timer.Start();
    }

    private void StopAllRefreshVisuals()
    {
        foreach (Button button in _refreshSpinIcons.Keys.ToList()) SetRefreshButtonBusy(button, false);
        _refreshSpinIcons.Clear();
        _refreshAnimTimer?.Stop();
        _refreshLastTick = 0;

        VersionLoadingOverlay.IsVisible = false;
        JavaLoadingOverlay.IsVisible = false;
        foreach (ResourceTab tab in _resourceTabs.Values) tab.LoadingState.IsVisible = false;
        if (VersionList.ItemsSource is not null) VersionEmptyState.IsVisible = false;
    }

    private static readonly TimeSpan ListRefreshDuration = TimeSpan.FromMilliseconds(180);

    private void AnimateListRefresh(Control? target)
    {
        ResetMotion(target);
        if (!UiAnimations.Enabled || target is null) return;

        target.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = ListRefreshDuration,
                Easing = new CubicEaseOut(),
            },
            new TransformOperationsTransition
            {
                Property = Visual.RenderTransformProperty,
                Duration = ListRefreshDuration,
                Easing = new CubicEaseOut(),
            },
        };

        target.Opacity = 0;
        target.RenderTransform = TransformOperations.Parse("translateY(6px)");
        Dispatcher.UIThread.Post(() =>
        {
            target.Opacity = 1;
            target.RenderTransform = TransformOperations.Parse("translateY(0px)");
        }, DispatcherPriority.Render);
    }

    private static void ResetMotion(Control? target)
    {
        if (target is null) return;
        target.Opacity = 1;
        target.RenderTransform = TransformOperations.Parse("translateX(0px) scale(1)");
    }

}

public sealed class VersionCacheFile
{
    public DateTimeOffset SavedAt { get; set; }

    public List<VersionCacheEntry> Versions { get; set; } = [];
}

public sealed class VersionCacheEntry
{
    public string Id { get; set; } = string.Empty;

    public string Type { get; set; } = string.Empty;

    public string TypeKey { get; set; } = string.Empty;

    public string ReleaseDate { get; set; } = string.Empty;

    public bool Installed { get; set; }

    public string Icon { get; set; } = string.Empty;
}
