using NekoUI.Controls;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using MofuCore.Download.Minecraft;
using MofuCore.Java;
using MofuCore.Launch;
using MofuCore.Log;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Wallpaper;
using NekoUI.Services;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

public sealed class SettingsJavaRow
{
    public string Path { get; init; } = string.Empty;

    public string Version { get; init; } = string.Empty;

    public string Detail { get; init; } = string.Empty;

    public bool HasVersion => Version.Length > 0;

    public bool IsDefault { get; init; }

    public bool CanSetDefault => !IsDefault;
}

public partial class SettingsView : UserControl, IRetainedPage
{
    private static readonly string[] CloseActions = ["tray", "exit", "ask"];

    private bool _loading = true;
    private int _activeTab;
    private TextBox? _searchBox;
    private enum Tab { Game, General, Appearance, Network, Agent, About }
    private readonly StackPanel?[] _tabPanels = new StackPanel?[6];
    private bool _pageActive;
    private readonly bool _oreDesign;
    private StackPanel _tabsHost = null!;
    private ScrollViewer _contentScroll = null!;
    private StackPanel _searchHeader = null!;
    private TextBlock _searchSummary = null!;
    private Control[] _tabButtons = Array.Empty<Control>();
    private bool _syncingTabs;
    private readonly List<Border> _accentSwatches = new();

    private static WeakReference<SettingsView>? _current;
    private static bool _agentTabRequested;

    private DateTime _lastSearchReveal = DateTime.MinValue;
    private DateTime _aboutVersionLastTap;
    private int _aboutVersionTapCount;

    // Mofu Metro 更新色块（莓红 #9C2366）上的提示文字：普通态纯白，警告态浅琥珀（对比度约 5.6:1）。
    private static readonly IBrush AboutMetroHintBrush = new SolidColorBrush(Color.Parse("#FFFFFF"));
    private static readonly IBrush AboutMetroWarningBrush = new SolidColorBrush(Color.Parse("#FFDD8A"));

    /// <summary>调试页 / 命令行截图用：直接切到「关于」分栏。</summary>
    public void ShowAboutTab() => Select(Tab.About);

    /// <summary>调试页 / 命令行截图用：直接切到「通用」分栏。</summary>
    public void ShowGeneralTab() => Select(Tab.General);

    /// <summary>测试 / 调试用：直接切到「网络」分栏。</summary>
    public void ShowNetworkTab() => Select(Tab.Network);

    internal ComboBox NetworkSourceCombo => DownloadSourceCombo;
    internal ComboBox NetworkFallbackCombo => DownloadFallbackCombo;

    /// <summary>调试页 / 命令行截图用：直接切到「界面」分栏并露出动画开关。</summary>
    public void ShowAppearanceTab()
    {
        Select(Tab.Appearance);
        DispatcherTimer.RunOnce(() => CustomChromeToggle.BringIntoView(), TimeSpan.FromMilliseconds(600));
    }

    /// <summary>直接切到「MofuAgent」分栏。</summary>
    public void ShowAgentTab()
    {
        _agentTabRequested = false;
        Select(Tab.Agent);
    }

    /// <summary>聊天页 / 旧 mofuagent-settings 页面 id 跳转用：打开设置页并落在「MofuAgent」分栏。</summary>
    public static void RequestAgentTab()
    {
        _agentTabRequested = true;
        if (_current is { } reference && reference.TryGetTarget(out SettingsView? view)) view.ShowAgentTab();
    }

    private void Select(Tab tab) => SelectTab((int)tab);

    public SettingsView()
    {
        InitializeComponent();

        // NekoUI 与 OreUI 是两套独立的设置页设计：按当前界面风格只展示对应那一套。
        _oreDesign = ThemeManager.IsOreUI;
        if (_oreDesign)
        {
            NekoDesignRoot.IsVisible = false;
            OreDesignRoot.IsVisible = true;
            _tabsHost = OreTabsHost;
            _contentScroll = OreContentScroll;
            _searchHeader = OreSearchHeader;
            _searchSummary = OreSearchSummary;
            _tabButtons = [OreTabGame, OreTabGeneral, OreTabAppearance, OreTabNetwork, OreTabAgent, OreTabAbout];
        }
        else
        {
            OreDesignRoot.IsVisible = false;
            NekoDesignRoot.IsVisible = true;
            _tabsHost = TabsHost;
            _contentScroll = ContentScroll;
            _searchHeader = SearchHeader;
            _searchSummary = SearchSummary;
            _tabButtons = [TabGame, TabGeneral, TabAppearance, TabNetwork, TabAgent, TabAbout];
        }

        _searchBox = SearchBox;
        _current = new WeakReference<SettingsView>(this);

        // 下载服务的全局设置不依赖网络分栏是否已打开。
        DownloadSourceSettings.Apply(LocalSettings.Current);
        DownloadSettings.ParallelDownloads = Math.Clamp(LocalSettings.Current.ParallelDownloads, 1, 128);
        RestoreActiveTab();
        _loading = false;

        AttachedToVisualTree += (_, _) => ActivatePage();
        DetachedFromVisualTree += (_, _) => DeactivatePage();
    }

    public void ActivatePage()
    {
        if (_pageActive) return;
        _pageActive = true;
        if (HasTab(Tab.About))
        {
            HookAboutUpdate();
            RenderAboutUpdateState(UpdateCenter.Current);
        }
        if (HasTab(Tab.Agent)) AgentSettingsControl.ActivatePanel();
        if (HasTab(Tab.Appearance)) WallpaperPickerControl.ActivatePanel();
        if (_agentTabRequested) ShowAgentTab();
        if (HasTab(Tab.Game) && (_activeTab == (int)Tab.Game || _searchHeader.IsVisible))
        {
            RefreshGameDirectory();
            RefreshJavaList();
        }
        // 外观变更由各设置项实时应用；重复激活无需刷新所有窗口的玻璃效果。
        if (!LocalSettings.Current.AccentFollowBackground) return;
        Dispatcher.UIThread.Post(async () =>
        {
            if (!_pageActive || !LocalSettings.Current.AccentFollowBackground) return;
            await ApplyAccentFromWallpaperAsync(silent: true);
            if (_pageActive && HasTab(Tab.Appearance)) UpdateAccentSelection();
        });
    }

    public void DeactivatePage()
    {
        if (!_pageActive) return;
        _pageActive = false;
        UnhookAboutUpdate();
        if (HasTab(Tab.General)) LanguageGlobeControl.SetLanguage(LocalSettings.Current.Language);
        if (HasTab(Tab.Agent)) AgentSettingsControl.DeactivatePanel();
        if (HasTab(Tab.Appearance)) WallpaperPickerControl.DeactivatePanel();
        LocalSettings.Save();
    }

    private bool HasTab(Tab tab) => _tabPanels[(int)tab] is not null;

    // 模板只在首次访问时构造。插入时保持分栏顺序，避免搜索结果随访问顺序变化。
    private void EnsureTab(int index)
    {
        if (_tabPanels[index] is not null) return;
        var tab = (Tab)index;
        var template = (Avalonia.Controls.Templates.IControlTemplate)_tabsHost.Resources[$"{tab}Panel"]!;
        bool wasLoading = _loading;
        _loading = true;
        try
        {
            var result = template.Build(this)!;
            var panel = (StackPanel)result.Result;
            NameScope.SetNameScope(panel, result.NameScope);
            _tabPanels[index] = panel;
            panel.IsVisible = index == _activeTab;
            switch (tab)
            {
                case Tab.Game: LoadGame(); break;
                case Tab.General: LoadGeneral(); break;
                case Tab.Appearance: LoadAppearance(); break;
                case Tab.Network: LoadNetwork(); break;
                case Tab.About: RefreshAboutVersions(); break;
            }
            int position = 1; // SearchHeader
            for (int i = 0; i < index; i++)
                if (_tabPanels[i] is not null) position++;
            _tabsHost.Children.Insert(position, panel);
            if (_pageActive && !_oreDesign) GlassEffects.ApplyToPage(panel);
        }
        finally
        {
            _loading = wasLoading;
        }
    }

    private void LoadGame()
    {
        var memorySettings = YamlRead.LoadGlobalLaunchSettings();
        var memory = MemoryAllocation.Resolve(memorySettings);
        MaxMemorySlider.Maximum = MemoryAllocation.SliderMaximum(memory.TotalMb, memorySettings.MaximumMemoryMb);
        MaxMemorySlider.Value = memorySettings.MaximumMemoryMb;
        AutomaticMemoryToggle.IsChecked = memorySettings.AutomaticMemory;
        TrustVersionJvmToggle.IsChecked = memorySettings.AllowUnsafeVersionJvmArguments;
        MaxMemorySlider.IsEnabled = !memorySettings.AutomaticMemory;
        MaxMemoryValue.Text = $"{memory.MaximumMb} MiB";
        MemoryPreviewText.Text = MemoryPresentation.Describe(memory);
        if (_pageActive)
        {
            RefreshGameDirectory();
            RefreshJavaList();
        }
    }

    private void LoadGeneral()
    {
        var settings = LocalSettings.Current;
        LanguageGlobeControl.LanguageSelected += OnGlobeLanguageSelected;
        CloseActionCombo.SelectedIndex = Math.Max(0, Array.IndexOf(CloseActions, settings.CloseAction));
        SingleInstanceToggle.IsChecked = settings.SingleInstance;
        PerformanceProfileCombo.SelectedIndex = (int)PerformancePolicy.Parse(settings.PerformanceProfile);
        SoftwareRenderingToggle.IsChecked = settings.SoftwareRendering;

        LanguageGlobeControl.SetLanguage(settings.Language);
    }

    private void LoadAppearance()
    {
        var settings = LocalSettings.Current;
        UpdateThemeButtons();
        UpdateUiStyleButtons();

        BuildAccentSwatches();
        UpdateAccentSelection();

        AccentFollowToggle.IsChecked = settings.AccentFollowBackground;
        IconPaletteCombo.SelectedIndex = settings.IconPalette?.ToLowerInvariant() switch
        {
            "theme" => 0,
            "mono" => 2,
            _ => 1,
        };
        PanelBlurToggle.IsChecked = settings.PanelBlur;
        GlowToggle.IsChecked = settings.ControlGlow;
        UiAnimationsToggle.IsChecked = settings.UiAnimations;
        WindowAnimationsToggle.IsChecked = settings.WindowAnimations;
        SkipSplashToggle.IsChecked = settings.SkipSplash;
        CustomChromeToggle.IsChecked = settings.CustomWindowChrome;
        int panelOpacity = LocalSettings.NormalizePanelOpacity(settings.PanelOpacity);
        if (panelOpacity != settings.PanelOpacity) settings.PanelOpacity = panelOpacity;
        PanelOpacitySlider.Value = panelOpacity;
        PanelOpacityValue.Text = $"{panelOpacity}%";
        BackgroundOpacitySlider.Value = settings.BackgroundOpacity;
        BackgroundOpacityValue.Text = $"{settings.BackgroundOpacity}%";
        int gridColumns = LocalSettings.NormalizeHomeGridColumns(settings.HomeGridColumns);
        int gridRows = LocalSettings.NormalizeHomeGridRows(settings.HomeGridRows);
        if (gridColumns != settings.HomeGridColumns) settings.HomeGridColumns = gridColumns;
        if (gridRows != settings.HomeGridRows) settings.HomeGridRows = gridRows;
        HomeGridColumnsSlider.Value = gridColumns;
        HomeGridRowsSlider.Value = gridRows;
        HomeGridColumnsValue.Text = $"{gridColumns}";
        HomeGridRowsValue.Text = $"{gridRows}";
        HomeFreeScrollToggle.IsChecked = settings.HomeFreeScroll;

        StartBarPlacementCombo.SelectedIndex = settings.StartBarPlacement switch
        {
            "left" => 1,
            "right" => 2,
            "top" => 3,
            _ => 0,
        };

        StartBarAutoHideToggle.IsChecked = settings.StartBarAutoHide;
        StartBarMergedToggle.IsChecked = settings.StartBarMerged;
        StartBarStyleCombo.SelectedIndex = settings.StartBarStyle?.Trim().ToLowerInvariant() == "island" ? 1 : 0;
        StartBarIslandFillToggle.IsChecked = settings.StartBarIslandFill;
        StartMenuFullscreenToggle.IsChecked = settings.StartMenuFullscreen;
        StartMenuFullscreenMaskToggle.IsChecked = settings.StartMenuFullscreenMask;
        UpdateStartBarControlsEnabled();
    }

    private void LoadNetwork()
    {
        var settings = LocalSettings.Current;
        DownloadSourceCombo.SelectedIndex = SourceIndex(settings.DownloadSource);
        DownloadFallbackCombo.SelectedIndex = FallbackIndex(settings.DownloadFallbackSource);
        CustomSourceNameBox.Text = settings.CustomDownloadSourceName;
        CustomSourceUrlBox.Text = settings.CustomDownloadSourceUrl;
        UpdateCustomSourceRowVisibility();

        var parallel = Math.Clamp(settings.ParallelDownloads, 1, 128);
        ParallelSlider.Value = parallel;
        ParallelValue.Text = L.T("Settings.Network.Download.ParallelValue", "{0} 线程", parallel);

        CurseForgeKeyBox.Text = settings.CurseForgeApiKey;
        AutoDependenciesToggle.IsChecked = settings.AutoInstallDependencies;
        LoadGameProxyControls(settings);
    }

    private void LoadGameProxyControls(LocalSettings settings)
    {
        GameProxyModeCombo.SelectedIndex = GameProxyModeIndex(settings.GameProxyMode);
        GameProxyHostBox.Text = settings.GameProxyHost ?? string.Empty;
        GameProxyPortBox.Text = settings.GameProxyPort > 0
            ? settings.GameProxyPort.ToString(CultureInfo.InvariantCulture)
            : string.Empty;
        GameProxyUsernameBox.Text = settings.GameProxyUsername ?? string.Empty;
        GameProxyPasswordBox.Text = settings.GameProxyPassword ?? string.Empty;
        UpdateGameProxyState(settings.BuildLaunchProxySettings());
    }

    private static int GameProxyModeIndex(string? mode) => (mode ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "direct" => 1,
        "http" => 2,
        "socks5" => 3,
        _ => 0,
    };

    private static string GameProxyModeKey(int index) => index switch
    {
        1 => "direct",
        2 => "http",
        3 => "socks5",
        _ => "system",
    };

    private void OnGameProxyModeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        LocalSettings.Current.GameProxyMode = GameProxyModeKey(GameProxyModeCombo.SelectedIndex);
        UpdateGameProxyState(LocalSettings.Current.BuildLaunchProxySettings());
        LocalSettings.RefreshApplicationProxy();
    }

    private void OnGameProxyFieldLostFocus(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        CommitGameProxyFields();
    }

    private void CommitGameProxyFields()
    {
        LocalSettings settings = LocalSettings.Current;
        settings.GameProxyHost = (GameProxyHostBox.Text ?? string.Empty).Trim();
        settings.GameProxyPort = int.TryParse(
            (GameProxyPortBox.Text ?? string.Empty).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int port)
            ? Math.Clamp(port, 0, 65535)
            : 0;
        settings.GameProxyUsername = (GameProxyUsernameBox.Text ?? string.Empty).Trim();
        settings.GameProxyPassword = GameProxyPasswordBox.Text ?? string.Empty;
        UpdateGameProxyState(settings.BuildLaunchProxySettings());
        LocalSettings.RefreshApplicationProxy();
    }

    private void UpdateGameProxyState(LaunchProxySettings proxy)
    {
        bool manual = proxy.Mode is LaunchProxyMode.Http or LaunchProxyMode.Socks5;
        GameProxyDetailsPanel.IsVisible = manual;
        bool invalid = manual && !proxy.IsValid;
        GameProxyErrorText.IsVisible = invalid;
        if (invalid)
        {
            GameProxyErrorText.Text = L.T("Settings.Network.Proxy.Invalid", "代理主机或端口无效（端口 1–65535）。");
        }
    }

    internal static string AccentKey(string key) =>
        "Settings.Appearance.Accent." + (key.Length == 0 ? key : char.ToUpperInvariant(key[0]) + key[1..]);

    internal static string AccentLabel(string key)
    {
        if (ThemeManager.IsCustomAccent(key))
        {
            return L.T("Settings.Appearance.Accent.Custom", "自定义");
        }

        var fallback = key;
        foreach (var option in ThemeManager.AccentOptions)
        {
            if (option.Key != key) continue;
            fallback = option.Name;
            break;
        }

        return L.T(AccentKey(key), fallback);
    }

    private static void RequestAppearanceApply()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;
        if (desktop.MainWindow is not { } window) return;

        try
        {
            window.GetType()
                .GetMethod("ApplyAppearanceSettings", BindingFlags.Public | BindingFlags.Instance)
                ?.Invoke(window, null);
        }
        catch
        {
        }
    }

    private void SelectTab(int index)
    {
        if (_loading || index < 0 || index >= _tabPanels.Length) return;
        bool refreshGame = index == (int)Tab.Game && HasTab(Tab.Game);
        EnsureTab(index);
        int previous = _activeTab;
        var direction = index >= previous ? 1 : -1;
        PersistActiveTab(index);
        SyncTabSelection(index);

        if (_searchBox is not null && !string.IsNullOrWhiteSpace(_searchBox.Text))
        {
            _searchBox.Text = string.Empty;
        }
        else
        {
            ApplySearch(string.Empty);
        }

        if (refreshGame)
        {
            RefreshGameDirectory();
            RefreshJavaList();
        }

        // 动画打在整个内容区（ScrollViewer）上而不是单个面板上：面板在 ScrollViewer 里会被裁掉转角，
        // 而且各面板是竖着排的 StackPanel，没法叠在一起。旧内容先顺着方向被推走，送完再换页推入——
        // 用的是和侧栏内置内容区同一套推页引擎。
        bool animateOut = UiAnimations.Enabled && previous != index
                          && previous >= 0 && previous < _tabPanels.Length
                          && _tabPanels[previous]?.IsVisible == true;
        if (animateOut)
        {
            UiAnimations.PushOut(_contentScroll, direction, () =>
            {
                _activeTab = index;
                _contentScroll.Offset = new Avalonia.Vector(0, 0);
                ApplySearch(_searchBox?.Text);
                UiAnimations.PushIn(_contentScroll, direction);
            });
            return;
        }

        _activeTab = index;
        _contentScroll.Offset = new Avalonia.Vector(0, 0);
        // 无动画分支必须同步刷新面板可见性；否则 SelectedIndex 变了，内容还停在上一页。
        ApplySearch(_searchBox?.Text);
        UiAnimations.PushIn(_contentScroll, direction);
    }

    private void OnSideSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_oreDesign || _syncingTabs) return;
        if (sender is NekoSideView { SelectedIndex: >= 0 } sideView)
            SelectTab(sideView.SelectedIndex);
    }

    private void OnOreTabClick(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        if (sender is not ToggleButton { Tag: string tag } || !int.TryParse(tag, out int index)) return;
        if (index == _activeTab)
        {
            // 当前分栏再点一次不重放转场 / 重置滚动，只把勾选状态收回来。
            SyncTabSelection(index);
            return;
        }
        SelectTab(index);
    }

    /// <summary>把当前设计下对应分栏的导航项同步为选中状态。</summary>
    private void SyncTabSelection(int index)
    {
        for (int i = 0; i < _tabButtons.Length; i++)
        {
            if (_tabButtons[i] is ToggleButton toggle) toggle.IsChecked = i == index;
        }

        if (_oreDesign) return;
        if (SideTabs.SelectedIndex == index) return;
        _syncingTabs = true;
        try
        {
            SideTabs.SelectedIndex = index;
        }
        finally
        {
            _syncingTabs = false;
        }
    }

    /// <summary>恢复上次停留的分栏：老配置没有这个键时留在第一个分栏。</summary>
    private void RestoreActiveTab()
    {
        int index = _agentTabRequested ? (int)Tab.Agent
            : LauncherUiState.NormalizeSettingsTab(LocalSettings.Current.SettingsActiveTab);
        if (_agentTabRequested)
        {
            _agentTabRequested = false;
            PersistActiveTab(index);
        }
        _activeTab = index;
        EnsureTab(index);
        SyncTabSelection(index);
    }

    /// <summary>记住当前所在的分栏，下次启动回到同一个分栏。</summary>
    private static void PersistActiveTab(int index)
    {
        int value = LauncherUiState.NormalizeSettingsTab(index);
        if (LocalSettings.Current.SettingsActiveTab == value) return;
        LocalSettings.Current.SettingsActiveTab = value;
        LocalSettings.Save();
    }

    private void OnSearchTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_loading) return;
        if (sender is TextBox textBox) ApplySearch(textBox.Text);
    }

    private void ApplySearch(string? raw)
    {
        var query = (raw ?? string.Empty).Trim();
        var searching = query.Length > 0;
        var anyVisible = false;
        var matchCount = 0;

        for (var i = 0; i < _tabPanels.Length; i++)
        {
            if (searching) EnsureTab(i);
            if (_tabPanels[i] is not { } panel) continue;
            if (!searching && !_searchHeader.IsVisible)
            {
                panel.IsVisible = i == _activeTab;
                continue;
            }
            var tabVisible = false;

            var groups = panel.GetLogicalDescendants()
                .OfType<Control>()
                .Where(c => c.Classes.Contains("setting-group"))
                .ToList();

            foreach (var group in groups)
            {
                var groupMatch = searching && Matches(group, query);
                var anyRowVisible = false;

                foreach (var row in group.GetLogicalDescendants()
                             .OfType<Control>()
                             .Where(c => c.Classes.Contains("setting-row")))
                {
                    var rowMatch = !searching || groupMatch || Matches(row, query);
                    row.IsVisible = rowMatch;
                    if (!rowMatch) continue;

                    anyRowVisible = true;
                    matchCount++;
                }

                var groupVisible = !searching || groupMatch || anyRowVisible;
                group.IsVisible = groupVisible;
                if (groupVisible) tabVisible = true;
            }

            panel.IsVisible = searching ? tabVisible : i == _activeTab;
            anyVisible |= panel.IsVisible;

            if (i < _tabButtons.Length)
            {
                _tabButtons[i].Classes.Set("dim", searching && !tabVisible);
            }
        }

        var headerWasVisible = _searchHeader.IsVisible;
        _searchHeader.IsVisible = searching;
        if (searching)
        {
            _searchSummary.Text = anyVisible
                ? L.T("Settings.Search.Summary", "在全部设置中找到 {0} 项与「{1}」相关的选项", matchCount, query)
                : L.T("Settings.Search.Empty", "没有找到与「{0}」相关的设置项，换个关键词试试。", query);

            if (!headerWasVisible || (DateTime.UtcNow - _lastSearchReveal).TotalMilliseconds > 200)
            {
                _lastSearchReveal = DateTime.UtcNow;
                UiAnimations.FadeSlideIn(_searchHeader, 0.99, 4, 140);
                foreach (var panel in _tabPanels)
                {
                    if (panel?.IsVisible == true) UiAnimations.FadeSwap(panel, 160);
                }
            }
        }

        // 搜索会把所有行重新设为可见，壁纸面板里按模式隐藏的行要拉回来。
        if (HasTab(Tab.Appearance)) WallpaperPickerControl.SyncModeVisibility();
        if (!searching && HasTab(Tab.Network)) UpdateCustomSourceRowVisibility();
        if (!searching && HasTab(Tab.Appearance)) UpdateStartBarControlsEnabled();

        _contentScroll.Offset = new Avalonia.Vector(0, 0);
    }

    private static bool Matches(Control control, string query)
    {
        if (control.Tag is string tag &&
            tag.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (var textBlock in control.GetLogicalDescendants().OfType<TextBlock>())
        {
            var text = textBlock.Text;
            if (!string.IsNullOrEmpty(text) &&
                text.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string DefaultGameDirectory => Path.Combine(AppContext.BaseDirectory, ".minecraft");

    private static string CurrentGameDirectory()
    {
        var configured = YamlRead.GameDirectory;
        return string.IsNullOrWhiteSpace(configured) ? DefaultGameDirectory : configured;
    }

    private void RefreshGameDirectory()
    {
        var path = CurrentGameDirectory();
        GameDirPathText.Text = path;
        VersionIsolationToggle.IsChecked = YamlRead.DefaultVersionIsolation;
        try
        {
            if (!Directory.Exists(path))
            {
                GameDirStatusText.Text = L.T("Settings.Game.Directory.MissingHint",
                    "目录不存在，打开或启动游戏时会自动创建");
                return;
            }

            var versionsPath = Path.Combine(path, "versions");
            var versions = Directory.Exists(versionsPath) ? Directory.GetDirectories(versionsPath).Length : 0;
            GameDirStatusText.Text = L.T("Settings.Game.Directory.ExistsHint", "已存在 · {0} 个版本", versions);
        }
        catch (Exception ex)
        {
            GameDirStatusText.Text = L.T("Settings.Game.Directory.Invalid", "目录不可用：{0}", ex.Message);
        }
    }

    private async void OnChangeGameDirClick(object? sender, RoutedEventArgs e)
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null)
        {
            Shell.Toast(L.T("Settings.Game.Directory.Invalid", "目录不可用：{0}",
                L.T("Common.NotFound", "未找到")));
            return;
        }

        try
        {
            var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = L.T("Settings.Game.Directory.PickTitle", "选择游戏目录（.minecraft）"),
                AllowMultiple = false,
            });

            if (folders.Count == 0) return;

            var path = folders[0].Path.LocalPath;
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            {
                Shell.Toast(L.T("Settings.Game.Directory.Invalid", "目录不可用：{0}", path));
                return;
            }

            if (!YamlRead.SaveGameDirectory(path))
            {
                Shell.Toast(L.T("Settings.Game.Directory.SaveFailed", "保存游戏目录失败"));
                return;
            }

            RefreshGameDirectory();
            RefreshJavaList();
            Shell.Toast(L.T("Settings.Toast.GameDirChanged", "已更改游戏目录：{0}", path));
        }
        catch (Exception ex)
        {
            Shell.Toast(L.T("Settings.Game.Directory.Invalid", "目录不可用：{0}", ex.Message));
        }
    }

    private void OnOpenGameDirClick(object? sender, RoutedEventArgs e)
    {
        var path = CurrentGameDirectory();

        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true,
            });
            RefreshGameDirectory();
            Shell.Toast(L.T("Settings.Toast.GameDirOpening", "已打开游戏目录"));
        }
        catch (Exception ex)
        {
            Shell.Toast(L.T("Settings.Game.Directory.OpenFailed", "打开目录失败：{0}", ex.Message));
        }
    }

    private void OnResetGameDirClick(object? sender, RoutedEventArgs e)
    {
        YamlRead.ClearGameDirectory();
        RefreshGameDirectory();
        RefreshJavaList();
        Shell.Toast(L.T("Settings.Toast.GameDirReset", "已恢复默认游戏目录"));
    }

    private void OnVersionIsolationChanged(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;

        bool enabled = VersionIsolationToggle.IsChecked == true;
        if (!YamlRead.SaveDefaultVersionIsolation(enabled))
        {
            Shell.Toast(L.T("Settings.Toast.SaveFailed", "保存失败"));
        }
    }

    private void RefreshJavaList()
    {
        var saved = YamlRead.GetJavaPaths();
        var rows = new List<SettingsJavaRow>(saved.Count);

        for (var i = 0; i < saved.Count; i++)
        {
            var item = saved[i];
            if (string.IsNullOrWhiteSpace(item.Path)) continue;

            rows.Add(new SettingsJavaRow
            {
                Path = item.Path,
                Version = string.Equals(item.Version, "unknown", StringComparison.OrdinalIgnoreCase)
                    ? string.Empty
                    : item.Version,
                Detail = i == 0
                    ? L.T("Settings.Game.Java.DefaultDetail", "默认 Java · 启动时优先使用")
                    : L.T("Settings.Game.Java.SavedDetail", "已保存"),
                IsDefault = i == 0,
            });
        }

        JavaList.ItemsSource = rows;
        JavaInstalledCountText.Text = rows.Count.ToString(CultureInfo.InvariantCulture);
        ApplyJavaDefaultSummary(rows);
        JavaStatusText.Text = rows.Count == 0
            ? L.T("Settings.Game.Java.Empty", "未配置 Java：点「自动检索」扫描本机，或「添加」选择 java.exe")
            : L.T("Settings.Game.Java.Detected", "已保存 {0} 个 Java 运行时", rows.Count);
    }

    private void ApplyJavaDefaultSummary(IReadOnlyList<SettingsJavaRow> rows)
    {
        SettingsJavaRow? primary = rows.FirstOrDefault(row => row.IsDefault);
        if (primary is null)
        {
            JavaDefaultNameText.Text = L.T("Download.Java.Auto", "自动选择最佳运行时");
            JavaDefaultPathText.Text = L.T("Download.Java.AutoHint", "启动时按版本要求自动检测本机 Java");
            JavaDefaultTag.IsVisible = false;
            return;
        }

        string folderName = Path.GetFileName(Path.GetDirectoryName(primary.Path) ?? string.Empty);
        JavaDefaultNameText.Text = string.IsNullOrWhiteSpace(primary.Version)
            ? (folderName.Length > 0 ? folderName : primary.Path)
            : $"Java {primary.Version}";
        JavaDefaultPathText.Text = primary.Path;
        JavaDefaultTag.IsVisible = true;
    }

    private void OnOpenJavaDirClick(object? sender, RoutedEventArgs e)
    {
        var directory = System.IO.Path.Combine(CurrentGameDirectory(), "runtime");

        try
        {
            Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo
            {
                FileName = directory,
                UseShellExecute = true,
            });
            Shell.Toast(L.T("Download.Java.OpenJavaDir", "打开 Java 运行时目录 {0}", directory));
        }
        catch (Exception ex)
        {
            Shell.Toast(L.T("Settings.Game.Directory.OpenFailed", "打开目录失败：{0}", ex.Message));
        }
    }

    private static string JavaVersionText(JavaRuntime runtime)
    {
        if (runtime.MajorVersion is { } major) return major.ToString(CultureInfo.InvariantCulture);
        return runtime.VersionString.Length > 0 ? runtime.VersionString : "unknown";
    }

    private async void OnAutoDetectJavaClick(object? sender, RoutedEventArgs e)
    {
        if (JavaDetectButton is not null) JavaDetectButton.IsEnabled = false;
        JavaStatusText.Text = L.T("Settings.Game.Java.Detecting", "正在检索本机 Java 运行时…");

        try
        {
            var runtimeDirectory = Path.Combine(CurrentGameDirectory(), "runtime");
            IReadOnlyList<JavaRuntime> runtimes =
                await Task.Run(() => JavaPathSearch.FindAllJavaAsync(runtimeDirectory));

            var hadPrimary = YamlRead.GetJavaPaths().Count > 0;
            foreach (var runtime in runtimes)
            {
                if (string.IsNullOrWhiteSpace(runtime.JavaPath)) continue;
                YamlRead.AddJava(runtime.JavaPath, JavaVersionText(runtime));
            }

            if (!hadPrimary)
            {
                var first = runtimes.FirstOrDefault(runtime => !string.IsNullOrWhiteSpace(runtime.JavaPath));
                if (first is not null)
                {
                    YamlRead.SetPrimaryJava(first.JavaPath);
                }
            }

            RefreshJavaList();
            Shell.Toast(L.T("Settings.Toast.JavaDetected", "自动检索完成：发现 {0} 个 Java 运行时", runtimes.Count));
        }
        catch (Exception ex)
        {
            JavaStatusText.Text = L.T("Settings.Game.Java.DetectFailed", "Java 检索失败：{0}", ex.Message);
            Shell.Toast(L.T("Settings.Game.Java.DetectFailed", "Java 检索失败：{0}", ex.Message));
        }
        finally
        {
            if (JavaDetectButton is not null) JavaDetectButton.IsEnabled = true;
        }
    }

    private async void OnAddJavaClick(object? sender, RoutedEventArgs e)
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null) return;

        try
        {
            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = L.T("Settings.Game.Java.PickTitle", "选择 java 可执行文件"),
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType(L.T("Settings.Game.Java.PickFileType", "Java 可执行文件"))
                    {
                        Patterns = new[] { "java.exe", "java" },
                    },
                },
            });

            if (files.Count == 0) return;

            var path = files[0].Path.LocalPath;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                Shell.Toast(L.T("Settings.Game.Java.PickInvalid", "所选文件不是可用的 java 可执行文件"));
                return;
            }

            var runtime = await Task.Run(() => JavaPathSearch.Detect(path));
            var version = runtime is null ? "unknown" : JavaVersionText(runtime);
            var hadPrimary = YamlRead.GetJavaPaths().Count > 0;

            if (!YamlRead.AddJava(path, version))
            {
                Shell.Toast(L.T("Settings.Game.Java.SaveFailed", "保存 Java 运行时失败"));
                return;
            }

            if (!hadPrimary)
            {
                YamlRead.SetPrimaryJava(path);
            }

            RefreshJavaList();
            Shell.Toast(L.T("Settings.Toast.JavaAdded", "已添加 Java 运行时：{0}", path));
        }
        catch (Exception ex)
        {
            Shell.Toast(L.T("Settings.Game.Java.DetectFailed", "Java 检索失败：{0}", ex.Message));
        }
    }

    private void OnSetDefaultJavaClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string path } || string.IsNullOrWhiteSpace(path)) return;

        if (!YamlRead.SetPrimaryJava(path))
        {
            Shell.Toast(L.T("Settings.Game.Java.SaveFailed", "保存 Java 运行时失败"));
            return;
        }

        RefreshJavaList();
        Shell.Toast(L.T("Settings.Toast.JavaDefaultSet", "已设为默认 Java 运行时"));
    }

    private void OnRemoveJavaClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string path } || string.IsNullOrWhiteSpace(path)) return;

        if (!YamlRead.RemoveJava(path))
        {
            Shell.Toast(L.T("Settings.Game.Java.RemoveFailed", "该 Java 不在已保存列表中"));
            return;
        }

        RefreshJavaList();
        Shell.Toast(L.T("Settings.Toast.JavaRemoved", "已移除 Java 运行时"));
    }

    private void UpdateMemoryPreview()
    {
        if (!HasTab(Tab.Game)) return;
        bool automatic = AutomaticMemoryToggle.IsChecked == true;
        MaxMemorySlider.IsEnabled = !automatic;
        int mb = (int)Math.Round(MaxMemorySlider.Value);
        var settings = YamlRead.LoadGlobalLaunchSettings();
        settings.AutomaticMemory = automatic;
        settings.MaximumMemoryMb = mb;
        var memory = MemoryAllocation.Resolve(settings);
        MaxMemoryValue.Text = $"{memory.MaximumMb} MiB";
        MemoryPreviewText.Text = MemoryPresentation.Describe(memory);
    }

    private void OnMaxMemoryChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_loading) UpdateMemoryPreview();
    }

    private void OnAutomaticMemoryChanged(object? sender, RoutedEventArgs e)
    {
        if (!_loading) UpdateMemoryPreview();
    }

    private void OnSaveMemoryClick(object? sender, RoutedEventArgs e)
    {
        int mb = (int)Math.Round(MaxMemorySlider.Value);
        try
        {
            var launch = YamlRead.LoadGlobalLaunchSettings();
            launch.AutomaticMemory = AutomaticMemoryToggle.IsChecked == true;
            launch.MaximumMemoryMb = mb;
            launch.MinimumMemoryMb = Math.Min(launch.MinimumMemoryMb, mb);
            launch.AllowUnsafeVersionJvmArguments = TrustVersionJvmToggle.IsChecked == true;
            if (!YamlRead.SaveGlobalLaunchSettings(launch))
            {
                Shell.Toast(L.T("Memory.SaveFailed", "保存内存设置失败"));
                return;
            }
        }
        catch (Exception ex)
        {
            Shell.Toast(L.T("Memory.SaveFailed", "保存内存设置失败") + "：" + ex.Message);
            return;
        }

        UpdateMemoryPreview();
        Shell.Toast(L.T("Memory.Saved", "已保存内存设置"));
    }

    private void OnCloseActionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;

        var index = CloseActionCombo.SelectedIndex;
        var action = index >= 0 && index < CloseActions.Length ? CloseActions[index] : "exit";
        LocalSettings.Current.CloseAction = action;
    }

    private void OnSingleInstanceChanged(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;

        LocalSettings.Current.SingleInstance = SingleInstanceToggle.IsChecked == true;
    }

    private void OnPerformanceProfileChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;

        var profile = PerformanceProfileCombo.SelectedIndex switch
        {
            1 => PerformanceProfile.Off,
            2 => PerformanceProfile.Dynamic,
            _ => PerformanceProfile.Beautiful,
        };

        PerformancePolicy.SetProfile(profile);
    }

    private void OnGlobeLanguageSelected(string code)
    {
        if (_loading) return;
        if (string.Equals(code, LocalSettings.Current.Language, StringComparison.OrdinalIgnoreCase)) return;

        LocalSettings.Current.Language = code;
        L.SetLanguage(code);
        Shell.Toast(L.T("Settings.General.Language.Changed", "已切换界面语言"));
    }

    private void OnIconPaletteChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;

        var mode = IconPaletteCombo.SelectedIndex switch
        {
            0 => "theme",
            2 => "mono",
            _ => "colorful",
        };
        LocalSettings.Current.IconPalette = mode;
        IconParkIcon.PaletteMode = mode;
    }

    private void UpdateThemeButtons()
    {
        string theme = LocalSettings.Current.Theme;
        ThemeDarkButton.IsChecked = theme != "light" && theme != "system";
        ThemeLightButton.IsChecked = theme == "light";
        ThemeSystemButton.IsChecked = theme == "system";
    }

    private void OnThemeChoiceClick(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        if (sender is not ToggleButton { Tag: string theme }) return;

        LocalSettings.Current.Theme = theme;
        ThemeManager.Apply(theme, LocalSettings.Current.AccentColor);
        UpdateThemeButtons();
        // 色块取的是当前深 / 浅色下真正会用的那套颜色，换主题后要重画。
        BuildAccentSwatches();
        UpdateAccentSelection();
    }

    private void UpdateUiStyleButtons()
    {
        bool oreUI = ThemeManager.IsOreUI;
        UiStyleNekoButton.IsChecked = !oreUI;
        UiStyleOreUIButton.IsChecked = oreUI;
    }

    private void OnUiStyleChoiceClick(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        if (sender is not ToggleButton { Tag: string style }) return;

        LocalSettings.Current.UiStyle = style;
        LocalSettings.Save();
        ThemeManager.Apply(LocalSettings.Current.Theme, LocalSettings.Current.AccentColor);
        UpdateUiStyleButtons();
    }

    private void BuildAccentSwatches()
    {
        AccentSwatchHost.Children.Clear();
        _accentSwatches.Clear();

        foreach (var option in ThemeManager.AccentOptions)
        {
            var swatch = new Border
            {
                Background = new SolidColorBrush(Color.Parse(option.Hex)),
                Tag = option.Key,
            };
            swatch.Classes.Add("accent-swatch");
            ToolTip.SetTip(swatch, AccentLabel(option.Key));
            swatch.PointerPressed += OnAccentSwatchPressed;
            AccentSwatchHost.Children.Add(swatch);
            _accentSwatches.Add(swatch);
        }
    }

    private void UpdateAccentSelection()
    {
        var current = ThemeManager.NormalizeAccentKey(LocalSettings.Current.AccentColor);
        foreach (var swatch in _accentSwatches)
        {
            swatch.Classes.Set("selected",
                string.Equals(swatch.Tag as string, current, StringComparison.Ordinal));
        }

        var custom = ThemeManager.IsCustomAccent(current);
        CustomAccentButton.Classes.Set("selected", custom);
        CustomAccentDot.Background = new SolidColorBrush(custom
            ? ThemeManager.AccentColor(current)
            : ThemeTokens.Color("NekoDimBrush"));
        ToolTip.SetTip(CustomAccentButton, custom
            ? L.T("Settings.Appearance.Accent.CustomCurrent", "当前自定义色：{0}", current.ToUpperInvariant())
            : L.T("Settings.Appearance.Accent.Custom", "自定义"));
    }

    private void OnAccentSwatchPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_loading) return;
        if (sender is not Border { Tag: string key }) return;

        ApplyAccent(key);
    }

    private void OnCustomAccentClick(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;

        ShowCustomAccentDialog();
    }

    private void ApplyAccent(string key)
    {
        var normalized = ThemeManager.NormalizeAccentKey(key);

        // 手动选色即视为退出「跟随壁纸」，否则下次进入页面又会被壁纸主色覆盖
        if (AccentFollowToggle.IsChecked == true)
        {
            _loading = true;
            AccentFollowToggle.IsChecked = false;
            _loading = false;
            LocalSettings.Current.AccentFollowBackground = false;
        }

        LocalSettings.Current.AccentColor = normalized;
        ThemeManager.Apply(LocalSettings.Current.Theme, normalized);
        UpdateAccentSelection();
    }

    private void ShowCustomAccentDialog()
    {
        var start = ThemeManager.AccentColor(LocalSettings.Current.AccentColor);
        var originalAccent = LocalSettings.Current.AccentColor;
        var theme = LocalSettings.Current.Theme;

        // 取色器本体在 NekoUI 里；库不做多语言，文案和提示都由这边接事件处理
        var picker = new NekoColorPicker
        {
            Color = start,
            OriginalColor = start,
            InvalidHexMessage = L.T("Settings.Appearance.Accent.Invalid", "颜色格式不正确，请使用 #RRGGBB"),
        };
        picker.HexCopied += hex =>
            Shell.Toast(L.T("Settings.Appearance.Accent.Copied", "已复制颜色 {0}", hex));
        picker.HexCopyFailed += () =>
            Shell.Toast(L.T("Screenshots.NoClipboard", "剪贴板不可用"));

        var recentPanel = new WrapPanel { Orientation = Orientation.Horizontal };
        void RefreshRecent()
        {
            recentPanel.Children.Clear();
            var any = false;
            foreach (var hex in LocalSettings.Current.RecentAccentColors)
            {
                if (!Color.TryParse(hex, out var color)) continue;

                any = true;
                recentPanel.Children.Add(ColorDot(color, 26, () => picker.Color = color));
            }

            if (!any)
            {
                recentPanel.Children.Add(new TextBlock
                {
                    Text = L.T("Settings.Appearance.Accent.NoRecent", "还没有用过自定义颜色"),
                    Classes = { "caption" },
                });
            }
        }
        RefreshRecent();

        var presetRows = new StackPanel { Spacing = 9 };
        foreach (var option in ThemeManager.AccentOptions)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            foreach (var shade in PaletteShades(Color.Parse(option.Hex)))
            {
                row.Children.Add(ColorDot(shade, 22, () => picker.Color = shade));
            }

            presetRows.Children.Add(row);
        }

        var presets = new NekoExpander
        {
            Header = L.T("Settings.Appearance.Accent.Presets", "预设色板"),
            IsExpanded = true,
            Content = presetRows,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        var leftCard = new Border
        {
            Background = ThemeTokens.Brush("NekoCardSoftBrush"),
            BorderBrush = ThemeTokens.Brush("NekoBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = UiShapes.Card,
            Padding = new Thickness(18),
            Child = picker,
        };

        var rightCard = new Border
        {
            Background = ThemeTokens.Brush("NekoCardSoftBrush"),
            BorderBrush = ThemeTokens.Brush("NekoBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = UiShapes.Card,
            Padding = new Thickness(18),
            Child = new StackPanel
            {
                Spacing = 14,
                Children =
                {
                    new TextBlock
                    {
                        Text = L.T("Settings.Appearance.Accent.Recent", "最近使用"),
                        FontSize = 13,
                        FontWeight = FontWeight.SemiBold,
                    },
                    recentPanel,
                    presets,
                },
            },
        };

        var body = new Grid
        {
            Width = 720,
            ColumnDefinitions = new ColumnDefinitions("380,*"),
            ColumnSpacing = 16,
        };
        body.Children.Add(leftCard);
        Grid.SetColumn(rightCard, 1);
        body.Children.Add(rightCard);

        var apply = new Button
        {
            Content = L.T("Common.Apply", "应用"),
            Classes = { "primary", "dialog-action" },
        };
        apply.WithIcon(DialogIcon.Check);
        var cancel = MofuDialog.Cancel(L.T("Common.Cancel", "取消"), () => { });

        var content = new StackPanel
        {
            Spacing = 14,
            Children =
            {
                new TextBlock
                {
                    Text = L.T("Settings.Appearance.Accent.PickerHint",
                        "拖动色相环、圆盘与明度条，或直接输入 HEX / RGB。"),
                    Classes = { "caption" },
                    TextWrapping = TextWrapping.Wrap,
                },
                body,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Children = { cancel, apply },
                },
            },
        };

        Shell.Dialog(content, L.T("Settings.Appearance.Accent.PickerTitle", "自定义主题色"));

        // 实时预览：拖动时只换画刷（不广播 ThemeChanged，避免各页面高频重建），并做节流。
        // 无论以哪种方式关掉弹窗（取消 / Esc / 点遮罩 / 右上角叉），没点「应用」就还原主题色。
        var manager = apply.FindAncestorOfType<MofuDialogHost>(true)?.Manager;
        var previewTimer = AmbientTimers.Create(TimeSpan.FromMilliseconds(90));
        previewTimer.Tick += (_, _) =>
        {
            previewTimer.Stop();
            ThemeManager.Apply(theme, picker.Hex, notify: false);
        };

        // 拖动 / 输入都连续触发，靠定时器节流
        picker.ColorChanged += _ =>
        {
            if (!previewTimer.IsEnabled) previewTimer.Start();
        };

        void ClosePreview(bool commit)
        {
            previewTimer.Stop();
            if (manager is not null) manager.OnDialogDismissed -= OnDialogDismissed;
            CloseActiveDialog(apply);

            if (!commit)
            {
                ThemeManager.Apply(theme, originalAccent);
                return;
            }

            // 输入框里可能还有没提交的文本
            picker.CommitFields();
            var hex = picker.Hex;
            RememberRecentColor(hex);
            ApplyAccent(hex);
        }

        void OnDialogDismissed(object? sender, EventArgs e) => ClosePreview(false);
        if (manager is not null) manager.OnDialogDismissed += OnDialogDismissed;

        apply.Click += (_, _) => ClosePreview(true);
        cancel.Click += (_, _) => ClosePreview(false);

        // 输入框里按 Enter 直接应用
        picker.Confirmed += _ => ClosePreview(true);
    }

    private static Border ColorDot(Color color, double size, Action onPick)
    {
        var dot = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = UiShapes.Full,
            Background = new SolidColorBrush(color),
            BorderThickness = new Thickness(1),
            BorderBrush = ThemeTokens.Brush("NekoBorderBrush"),
            Cursor = new Cursor(StandardCursorType.Hand),
            Margin = new Thickness(0, 0, 4, 4),
        };
        dot.PointerPressed += (_, _) => onPick();
        return dot;
    }

    private static IEnumerable<Color> PaletteShades(Color baseColor)
    {
        var (hue, _, _) = ColorWheel.ToHsv(baseColor);
        double[] values = [0.97, 0.86, 0.72, 0.58, 0.44];
        double[] sats = [0.42, 0.62, 0.80, 0.90, 0.98];

        for (var i = 0; i < values.Length; i++)
        {
            yield return ColorWheel.FromHsv(hue, sats[i], values[i]);
        }
    }

    internal static void RememberRecentColor(string hex)
    {
        var recent = LocalSettings.Current.RecentAccentColors;
        recent.RemoveAll(item => string.Equals(item, hex, StringComparison.OrdinalIgnoreCase));
        recent.Insert(0, hex);
        while (recent.Count > 8) recent.RemoveAt(recent.Count - 1);
    }

    private static void CloseActiveDialog(object? source)
    {
        if (source is Visual visual)
        {
            visual.FindAncestorOfType<MofuDialogHost>(true)?.Manager?.DismissDialog();
        }
    }

    private async void OnAccentFollowChanged(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;

        var enabled = AccentFollowToggle.IsChecked == true;
        LocalSettings.Current.AccentFollowBackground = enabled;

        if (!enabled)
        {
            ThemeManager.Apply(LocalSettings.Current.Theme, LocalSettings.Current.AccentColor);
            Shell.Toast(L.T("Settings.Toast.AccentFollowOff", "已恢复手动主题色"));
            return;
        }

        await ApplyAccentFromWallpaperAsync(silent: false);
    }

    public static async Task<bool> ApplyAccentFromWallpaperAsync(bool silent)
    {
        var preview = WallpaperService.Instance.CurrentImagePath;
        if (string.IsNullOrWhiteSpace(preview) || !File.Exists(preview))
        {
            if (!silent)
            {
                Shell.Toast(L.T("Settings.Toast.AccentFollowFailed", "未选择壁纸或预览图不可用，无法取色"));
            }

            return false;
        }

        var average = await Task.Run(() => AverageColor(preview));
        if (average is null)
        {
            if (!silent)
            {
                Shell.Toast(L.T("Settings.Toast.AccentFollowFailed", "未选择壁纸或预览图不可用，无法取色"));
            }

            return false;
        }

        var best = ThemeManager.NearestAccentKey(average.Value);
        ThemeManager.Apply(LocalSettings.Current.Theme, best);
        if (!silent)
        {
            Shell.Toast(L.T("Settings.Toast.AccentFollowApplied", "已按壁纸主色切换主题色：{0}", AccentLabel(best)));
        }

        return true;
    }

    private static Color? AverageColor(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using Bitmap bitmap = Bitmap.DecodeToWidth(stream, 24);
            var width = bitmap.PixelSize.Width;
            var height = bitmap.PixelSize.Height;
            if (width <= 0 || height <= 0) return null;

            var stride = width * 4;
            var buffer = new byte[stride * height];
            var handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try
            {
                bitmap.CopyPixels(new PixelRect(0, 0, width, height), handle.AddrOfPinnedObject(),
                    buffer.Length, stride);
            }
            finally
            {
                handle.Free();
            }

            long red = 0, green = 0, blue = 0, count = 0;
            for (var i = 0; i + 3 < buffer.Length; i += 4)
            {
                if (buffer[i + 3] < 16) continue;
                blue += buffer[i];
                green += buffer[i + 1];
                red += buffer[i + 2];
                count++;
            }

            if (count == 0) return null;

            return Color.FromRgb((byte)(red / count), (byte)(green / count), (byte)(blue / count));
        }
        catch
        {
            return null;
        }
    }

    private void OnPanelBlurChanged(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;

        LocalSettings.Current.PanelBlur = PanelBlurToggle.IsChecked == true;
        GlassEffects.SetEnabled(LocalSettings.Current.PanelBlur);
        RequestAppearanceApply();
    }

    private void OnGlowChanged(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;

        LocalSettings.Current.ControlGlow = GlowToggle.IsChecked == true;
        NekoGlow.SetEnabled(LocalSettings.Current.ControlGlow);
        LocalSettings.Save();
    }

    private void OnUiAnimationsChanged(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;

        bool enabled = UiAnimationsToggle.IsChecked == true;
        LocalSettings.Current.UiAnimations = enabled;
        UiAnimations.Enabled = enabled;
        LocalSettings.Save();
    }

    private void OnWindowAnimationsChanged(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;

        bool enabled = WindowAnimationsToggle.IsChecked == true;
        LocalSettings.Current.WindowAnimations = enabled;
        NekoWindow.GlobalAnimationsEnabled = enabled && PerformancePolicy.AnimationsAllowed;
        LocalSettings.Save();
    }

    private void OnSoftwareRenderingChanged(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;

        // 渲染后端只在进程启动时选定，这里只写回设置，下次启动才生效。
        LocalSettings.Current.SoftwareRendering = SoftwareRenderingToggle.IsChecked == true;
        LocalSettings.Save();
    }

    private void OnSkipSplashChanged(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;

        // 启动页只在启动时出现，改完要下次启动才看得到。
        LocalSettings.Current.SkipSplash = SkipSplashToggle.IsChecked == true;
        LocalSettings.Save();
    }

    private void OnCustomChromeChanged(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;

        bool enabled = CustomChromeToggle.IsChecked == true;
        LocalSettings.Current.CustomWindowChrome = enabled;
        NekoWindow.GlobalCustomChrome = enabled;
        LocalSettings.Save();
    }

    private void OnPanelOpacityChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        int value = LocalSettings.NormalizePanelOpacity((int)Math.Round(e.NewValue));
        PanelOpacityValue.Text = $"{value}%";
        if (_loading) return;

        LocalSettings.Current.PanelOpacity = value;
        ThemeManager.ApplyPanelOpacity();
    }

    private void OnBackgroundOpacityChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        BackgroundOpacityValue.Text = $"{e.NewValue:0}%";
        if (_loading) return;

        LocalSettings.Current.BackgroundOpacity = (int)Math.Round(e.NewValue);
        RequestAppearanceApply();
    }

    private void OnHomeGridColumnsChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        int value = LocalSettings.NormalizeHomeGridColumns((int)Math.Round(e.NewValue));
        HomeGridColumnsValue.Text = $"{value}";
        if (_loading) return;

        LocalSettings.Current.HomeGridColumns = value;
    }

    private void OnHomeGridRowsChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        int value = LocalSettings.NormalizeHomeGridRows((int)Math.Round(e.NewValue));
        HomeGridRowsValue.Text = $"{value}";
        if (_loading) return;

        LocalSettings.Current.HomeGridRows = value;
    }

    private void OnHomeFreeScrollChanged(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;

        LocalSettings.Current.HomeFreeScroll = HomeFreeScrollToggle.IsChecked == true;
    }

    private void OnStartBarPlacementChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;

        LocalSettings.Current.StartBarPlacement = StartBarPlacementCombo.SelectedIndex switch
        {
            1 => "left",
            2 => "right",
            3 => "top",
            _ => "bottom",
        };
        LocalSettings.Save();
        // 位置立即生效：主窗口重排外壳网格，开始菜单与提示条跟着换边。
        RequestAppearanceApply();
    }

    private void OnStartBarAutoHideChanged(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;

        LocalSettings.Current.StartBarAutoHide = StartBarAutoHideToggle.IsChecked == true;
        LocalSettings.Save();
        RequestAppearanceApply();
    }

    private void OnStartMenuFullscreenChanged(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;

        LocalSettings.Current.StartMenuFullscreen = StartMenuFullscreenToggle.IsChecked == true;
        LocalSettings.Save();
        // 主窗口会把已经开着的浮层按新模式收掉，下次点开始按新模式打开。
        RequestAppearanceApply();
    }

    private void OnStartMenuFullscreenMaskChanged(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;

        LocalSettings.Current.StartMenuFullscreenMask = StartMenuFullscreenMaskToggle.IsChecked == true;
        LocalSettings.Save();
        // 设置页与开始浮层互斥；保存后下次打开按新遮罩模式渲染，已打开时由外观刷新同步。
        RequestAppearanceApply();
    }

    private void OnStartBarMergedChanged(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;

        LocalSettings.Current.StartBarMerged = StartBarMergedToggle.IsChecked == true;
        LocalSettings.Save();
        UpdateStartBarControlsEnabled();
        // 主窗口会把开始栏搬进标题栏（或搬回外壳网格），并按新布局重排页面与开始菜单。
        RequestAppearanceApply();
    }

    private void OnStartBarStyleChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;

        LocalSettings.Current.StartBarStyle = StartBarStyleCombo.SelectedIndex == 1 ? "island" : "land";
        LocalSettings.Save();
        UpdateStartBarControlsEnabled();
        // 陆式 / 岛式切换会改栏的外形与占位，主窗口立即重排。
        RequestAppearanceApply();
    }

    private void OnStartBarIslandFillChanged(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;

        LocalSettings.Current.StartBarIslandFill = StartBarIslandFillToggle.IsChecked == true;
        LocalSettings.Save();
        RequestAppearanceApply();
    }

    /// <summary>二合一开启时位置、自动隐藏与样式都不生效：把这几行置灰，免得以为改了没反应。</summary>
    private void UpdateStartBarControlsEnabled()
    {
        bool merged = StartBarMergedToggle?.IsChecked == true;
        if (StartBarPlacementCombo is not null) StartBarPlacementCombo.IsEnabled = !merged;
        if (StartBarAutoHideToggle is not null) StartBarAutoHideToggle.IsEnabled = !merged;
        if (StartBarStyleCombo is not null) StartBarStyleCombo.IsEnabled = !merged;

        // 「铺满边缘」只在岛式下有意义：陆式本来就整条贴边，二合一只有标题栏那一行。
        bool island = StartBarStyleCombo?.SelectedIndex == 1;
        if (StartBarIslandFillRow is not null) StartBarIslandFillRow.IsVisible = island && !merged;
        if (StartBarIslandFillToggle is not null) StartBarIslandFillToggle.IsEnabled = !merged;
    }

    private static int SourceIndex(string? key) => DownloadSourceSettings.NormalizeKey(key) switch
    {
        DownloadSourceSettings.Auto => 0,
        DownloadSourceSettings.RegionCn => 1,
        DownloadSourceSettings.RegionGlobal => 2,
        DownloadSourceSettings.Bmcl => 3,
        DownloadSourceSettings.Official => 4,
        DownloadSourceSettings.Custom => 5,
        _ => 3,
    };

    private static int FallbackIndex(string? key) => DownloadSourceSettings.NormalizeKey(key) switch
    {
        DownloadSourceSettings.None => 0,
        DownloadSourceSettings.Auto => 1,
        DownloadSourceSettings.RegionCn => 2,
        DownloadSourceSettings.RegionGlobal => 3,
        DownloadSourceSettings.Bmcl => 4,
        DownloadSourceSettings.Official => 5,
        DownloadSourceSettings.Custom => 6,
        _ => 0,
    };

    private static string SourceKeyAt(int index) => index switch
    {
        0 => DownloadSourceSettings.Auto,
        1 => DownloadSourceSettings.RegionCn,
        2 => DownloadSourceSettings.RegionGlobal,
        3 => DownloadSourceSettings.Bmcl,
        4 => DownloadSourceSettings.Official,
        5 => DownloadSourceSettings.Custom,
        _ => DownloadSourceSettings.Bmcl,
    };

    private static string FallbackKeyAt(int index) => index switch
    {
        0 => DownloadSourceSettings.None,
        1 => DownloadSourceSettings.Auto,
        2 => DownloadSourceSettings.RegionCn,
        3 => DownloadSourceSettings.RegionGlobal,
        4 => DownloadSourceSettings.Bmcl,
        5 => DownloadSourceSettings.Official,
        6 => DownloadSourceSettings.Custom,
        _ => DownloadSourceSettings.None,
    };

    private void UpdateCustomSourceRowVisibility()
    {
        CustomSourceRow.IsVisible = DownloadSourceSettings.IsCustom(LocalSettings.Current.DownloadSource) ||
                                    DownloadSourceSettings.IsCustom(LocalSettings.Current.DownloadFallbackSource);
    }

    private async void OnDownloadSourceChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;

        string key = SourceKeyAt(DownloadSourceCombo.SelectedIndex);
        LocalSettings.Current.DownloadSource = key;
        UpdateCustomSourceRowVisibility();

        if (DownloadSourceSettings.IsCustom(key) && DownloadSourceSettings.CreateCustom(LocalSettings.Current) is null)
        {
            Shell.Toast(L.T("Settings.Toast.DownloadSourceInvalid", "自定义源地址无效，需要 HTTPS 地址"));
        }

        await DownloadSourceSettings.ApplyAsync(LocalSettings.Current);
        // 自动选源探测期间用户可能又换了选项：以当前控件状态为准再落一次。
        DownloadSourceSettings.Apply(LocalSettings.Current);
    }

    private async void OnDownloadFallbackChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;

        string key = FallbackKeyAt(DownloadFallbackCombo.SelectedIndex);
        LocalSettings.Current.DownloadFallbackSource = key;
        UpdateCustomSourceRowVisibility();
        await DownloadSourceSettings.ApplyAsync(LocalSettings.Current);
        DownloadSourceSettings.Apply(LocalSettings.Current);
    }

    private void OnCustomSourceChanged(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;

        LocalSettings.Current.CustomDownloadSourceName = CustomSourceNameBox.Text?.Trim() ?? string.Empty;
        LocalSettings.Current.CustomDownloadSourceUrl = CustomSourceUrlBox.Text?.Trim() ?? string.Empty;
        DownloadSourceSettings.Apply(LocalSettings.Current);

        if (DownloadSourceSettings.CreateCustom(LocalSettings.Current) is null &&
            (DownloadSourceSettings.IsCustom(LocalSettings.Current.DownloadSource) ||
             DownloadSourceSettings.IsCustom(LocalSettings.Current.DownloadFallbackSource)))
        {
            Shell.Toast(L.T("Settings.Toast.DownloadSourceInvalid", "自定义源地址无效，需要 HTTPS 地址"));
        }
    }

    private static string FormatLatency(int milliseconds) =>
        milliseconds > 0
            ? $"{milliseconds} ms"
            : L.T("Settings.Network.Download.SpeedTestFailed", "失败");

    private async void OnTestDownloadSourcesClick(object? sender, RoutedEventArgs e)
    {
        SourceTestButton.IsEnabled = false;
        SourceLatencyText.Text = L.T("Settings.Network.Download.SpeedTesting", "测速中…");

        try
        {
            var results = await DownloadSourceProvider.MeasureLatenciesAsync();
            List<string> parts = results
                .Select(result => $"{result.Name}  {FormatLatency(result.LatencyMs)}")
                .ToList();

            DownloadSource? custom = DownloadSourceSettings.CreateCustom(LocalSettings.Current);
            if (custom is not null)
            {
                int latency = await DownloadSourceProvider.MeasureLatencyAsync(custom);
                parts.Add($"{custom.Name}  {FormatLatency(latency)}");
            }

            SourceLatencyText.Text = string.Join("   ·   ", parts);
        }
        catch (Exception error)
        {
            SourceLatencyText.Text = error.Message;
        }
        finally
        {
            SourceTestButton.IsEnabled = true;
        }
    }

    private async void OnApplyFastestSourceClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            IReadOnlyList<SourceLatency> results = await DownloadSourceProvider.MeasureLatenciesAsync();
            SourceLatency? fastest = results
                .Where(result => result.LatencyMs > 0)
                .OrderBy(result => result.LatencyMs)
                .FirstOrDefault();

            if (fastest is null)
            {
                Shell.Toast(L.T("Settings.Toast.DownloadSourceFastestFailed", "测速失败，未切换下载源"));
                return;
            }

            string key = string.Equals(fastest.Name, DownloadSources.Official.Name, StringComparison.Ordinal)
                ? DownloadSourceSettings.Official
                : DownloadSourceSettings.Bmcl;

            LocalSettings.Current.DownloadSource = key;
            LocalSettings.Save();
            DownloadSourceSettings.Apply(LocalSettings.Current);

            _loading = true;
            DownloadSourceCombo.SelectedIndex = SourceIndex(key);
            _loading = false;
            UpdateCustomSourceRowVisibility();

            Shell.Toast(L.T("Settings.Toast.DownloadSourceFastest", "已切换到最快源「{0}」（{1} ms）",
                fastest.Name, fastest.LatencyMs));
        }
        catch (Exception error)
        {
            Shell.Toast(error.Message);
        }
    }

    private void OnParallelChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        var parallel = (int)Math.Round(e.NewValue);
        ParallelValue.Text = L.T("Settings.Network.Download.ParallelValue", "{0} 线程", parallel);
        if (_loading) return;

        LocalSettings.Current.ParallelDownloads = parallel;
        DownloadSettings.ParallelDownloads = parallel;
    }

    private void OnCurseForgeKeyLostFocus(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;

        var key = (CurseForgeKeyBox.Text ?? string.Empty).Trim();
        LocalSettings.Current.CurseForgeApiKey = key;
    }

    private void OnAutoDependenciesChanged(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;

        LocalSettings.Current.AutoInstallDependencies = AutoDependenciesToggle.IsChecked == true;
    }

    private static string LauncherVersion()
    {
        var assembly = typeof(SettingsView).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational)) return informational;
        return "Mofu_Snapshot";
    }

    private static string LauncherFileVersion() =>
        typeof(SettingsView).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    private static string ComponentVersion(Type type)
    {
        var version = type.Assembly.GetName().Version;
        return version is null ? "?" : $"{version.Major}.{version.Minor}.{version.Build}";
    }

    private void RefreshAboutVersions()
    {
        var version = LauncherVersion();
        var fileVersion = LauncherFileVersion();
        AboutVersionText.Text = L.T("Settings.About.VersionLine", "版本 {0}", version);

        // 规格表：UI 框架 / 运行时 / 文件版本
        AboutLabelFramework.Text = L.T("Settings.About.Label.Framework", "UI 框架");
        AboutLabelRuntime.Text = L.T("Settings.About.Label.Runtime", "运行时");
        AboutLabelFileVersion.Text = L.T("Settings.About.Label.FileVersion", "文件版本");
        AboutFrameworkValue.Text = $"Avalonia {ComponentVersion(typeof(Avalonia.Application))}";
        AboutRuntimeValue.Text = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription;
        AboutFileVersionValue.Text = fileVersion;
        AboutLabelOs.Text = L.T("Settings.About.Label.Os", "操作系统");
        AboutOsValue.Text = System.Runtime.InteropServices.RuntimeInformation.OSDescription;

        AutoCheckUpdateToggle.IsChecked = LocalSettings.Current.AutoCheckUpdates;
        // 自编译版没有 CI 注入的发布 tag，自动更新不适用
        AutoCheckUpdateToggle.IsEnabled = !IsSnapshotVersion;
        UpdateChannelCombo.SelectedIndex =
            UpdateChannels.Parse(LocalSettings.Current.UpdateChannel) == UpdateChannel.Preview ? 1 : 0;
        UpdateSourceCombo.SelectedIndex =
            UpdateSources.Parse(LocalSettings.Current.UpdateSource) == UpdateSource.GitHub ? 1 : 0;

        HookAboutUpdate();
        RenderAboutUpdateState(UpdateCenter.Current);
    }

    private void OnAutoCheckUpdatesChanged(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;

        LocalSettings.Current.AutoCheckUpdates = AutoCheckUpdateToggle.IsChecked == true;
    }

    private void OnUpdateChannelChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;

        LocalSettings.Current.UpdateChannel = UpdateChannels.ToStorage(
            UpdateChannelCombo.SelectedIndex == 1 ? UpdateChannel.Preview : UpdateChannel.Stable);
        LocalSettings.Save();
        UpdateCenter.ResetResult();
    }

    private void OnUpdateSourceChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;

        LocalSettings.Current.UpdateSource = UpdateSources.ToStorage(
            UpdateSourceCombo.SelectedIndex == 1 ? UpdateSource.GitHub : UpdateSource.Proxy);
        LocalSettings.Save();
        UpdateCenter.ResetResult();
    }

    private static bool IsSnapshotVersion =>
        LauncherVersion().Contains("Snapshot", StringComparison.OrdinalIgnoreCase);

    private bool _aboutUpdateHooked;

    private void HookAboutUpdate()
    {
        if (_aboutUpdateHooked) return;
        _aboutUpdateHooked = true;
        UpdateCenter.Changed += OnUpdateCenterChanged;
    }

    private void UnhookAboutUpdate()
    {
        if (!_aboutUpdateHooked) return;
        _aboutUpdateHooked = false;
        UpdateCenter.Changed -= OnUpdateCenterChanged;
    }

    private void OnUpdateCenterChanged(UpdateSnapshot snapshot)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            if (HasTab(Tab.About)) RenderAboutUpdateState(snapshot);
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (HasTab(Tab.About)) RenderAboutUpdateState(snapshot);
        });
    }

    /// <summary>把更新状态映射后的文案贴到「关于」页的提示行与按钮上。</summary>
    private void RenderAboutUpdateState(UpdateSnapshot snapshot)
    {
        if (!HasTab(Tab.About)) return;

        UpdateStatusView view = UpdatePresentation.Describe(snapshot, LauncherVersion(), IsSnapshotVersion);
        AboutUpdateHint.Foreground = view.Warning ? AboutMetroWarningBrush : AboutMetroHintBrush;
        AboutUpdateHint.Text = view.Hint;
        AboutUpdateButtonLabel.Text = view.ActionLabel;
        AboutUpdateButton.IsEnabled = view.ButtonEnabled;
    }

    private void OnAboutVersionPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        RegisterAboutVersionTap(DateTime.UtcNow);
    }

    /// <summary>命令行 / 调试验证用：走与真实点击完全相同的连点计数逻辑。</summary>
    public void SimulateAboutVersionTapForDebug() => RegisterAboutVersionTap(DateTime.UtcNow);

    private void RegisterAboutVersionTap(DateTime now)
    {
        if ((now - _aboutVersionLastTap).TotalMilliseconds > 1500)
            _aboutVersionTapCount = 0;
        _aboutVersionLastTap = now;
        _aboutVersionTapCount++;

        if (_aboutVersionTapCount >= 5)
        {
            _aboutVersionTapCount = 0;
            LocalSettings.Current.DebugModeEnabled = true;
            LocalSettings.Save();
            Shell.Toast(L.T("Settings.About.DebugModeOn", "已进入开发者模式"));
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop &&
                desktop.MainWindow is MainWindow main)
            {
                main.RefreshStartMenu();
            }
            Shell.Go("debug");
            return;
        }

        Shell.Toast(L.T("Settings.About.DebugTapHint", "再点 {0} 下进入开发者模式",
            5 - _aboutVersionTapCount));
    }

    private bool _mascotRedhead;
    private int _mascotPokes;

    private void OnAboutMascotPressed(object? sender, PointerPressedEventArgs e)
    {
        if (++_mascotPokes < 5) return;

        _mascotPokes = 0;
        _mascotRedhead = !_mascotRedhead;
        AboutMascotImage.Source = MascotBitmap(_mascotRedhead ? "mascot-redhead.png" : "mascot-neko.png");
        UiAnimations.Pulse(AboutMascotImage);
    }

    private static Bitmap MascotBitmap(string file) =>
        new(Avalonia.Platform.AssetLoader.Open(new Uri($"avares://Mofumofu.Launcher/Assets/{file}")));

    /// <summary>
    /// 「关于」页唯一的更新按钮。按当前状态决定做什么：
    /// 有新版就弹更新说明，正在下载就取消，已下好就进安装确认，其余情况才真正去检查。
    /// </summary>
    private async void OnCheckUpdateClick(object? sender, RoutedEventArgs e)
    {
        UpdateSnapshot snapshot = UpdateCenter.Current;
        switch (snapshot.Stage)
        {
            case UpdateStage.Checking:
                return;
            case UpdateStage.Available when snapshot.Release is not null:
                UpdateUi.Prompt(snapshot.Release);
                return;
            case UpdateStage.Downloading:
                UpdateCenter.CancelDownload();
                return;
            case UpdateStage.Ready:
                _ = UpdateUi.ShowDownloadAsync();
                return;
        }

        await UpdateCenter.CheckAsync().ConfigureAwait(true);
        snapshot = UpdateCenter.Current;
        switch (snapshot.Stage)
        {
            case UpdateStage.Available when snapshot.Release is not null:
                UpdateUi.Prompt(snapshot.Release);
                break;
            case UpdateStage.UpToDate:
                Shell.Toast(L.T("Settings.About.UpdateLatest", "当前已是最新版本 {0}", LauncherVersion()));
                break;
            case UpdateStage.NoRelease:
                Shell.Toast(L.T("Settings.About.UpdateChannelEmpty", "当前通道没有可用的版本。"));
                break;
            case UpdateStage.Failed:
                Shell.Toast(UpdateErrorText.Describe(snapshot.Error));
                break;
        }
    }



    private async void OnClearLogsClick(object? sender, RoutedEventArgs e)
    {
        var content = MofuDialog.Stack(width: 420);
        content.Children.Add(MofuDialog.Message(L.T("Settings.About.ClearLogsConfirmBody",
            "将删除日志目录中的全部 .txt / .log 文件。当前日志会在下次写入时重新创建；此操作不可恢复。")));

        var cancel = MofuDialog.Cancel(L.T("Common.Cancel", "取消"), () => MofuDialog.Close(content));
        var clear = MofuDialog.Danger(L.T("Settings.About.ClearLogsConfirmAction", "清除全部日志"), async () =>
        {
            MofuDialog.Close(content);
            try
            {
                int deleted = await LogWrite.ClearLogsAsync();
                if (deleted < 0)
                {
                    Shell.Toast(L.T("Settings.About.ClearLogsFailed", "清除日志失败"));
                }
                else
                {
                    Shell.Toast(L.T("Settings.About.ClearLogsDone", "已清除 {0} 个日志文件", deleted));
                }
            }
            catch (Exception error)
            {
                Shell.Toast(L.T("Settings.About.ClearLogsFailed", "清除日志失败：{0}", error.Message));
            }
        });

        content.Children.Add(MofuDialog.Footer(cancel, clear));
        Shell.Dialog(content, L.T("Settings.About.ClearLogsConfirmTitle", "确认清除启动器日志？"), sender as Control);
    }

    private void OnResetSettingsClick(object? sender, RoutedEventArgs e)
    {
        var content = MofuDialog.Stack(width: 420);
        content.Children.Add(MofuDialog.Message(L.T("Settings.About.ResetConfirmBody",
            "将恢复主题、语言、窗口、下载参数、插件开关、收藏服务器和主页布局等默认设置。当前账号与实例选择会保留，首次设置向导会在下次启动时重新弹出。")));
        content.Children.Add(MofuDialog.Notice(L.T("Settings.About.ResetConfirmNotice",
            "此操作无法撤销。不会删除账号、实例、游戏文件或插件文件；开始栏布局将在重启后完全恢复。")));

        content.Children.Add(CreateResetLaunchButton(() =>
        {
            MofuDialog.Close(content);
            ResetLauncherSettings();
        }));

        Shell.Dialog(content, L.T("Settings.About.ResetConfirmTitle", "确认重置启动器设置？"), sender as Control);
    }

    private static Control CreateResetLaunchButton(Action onLaunch)
    {
        var button = new NukeHoldButton();
        button.Launched += onLaunch;
        return button;
    }

    private void ResetLauncherSettings()
    {
        // 默认值已经由 ResetToDefaults 落盘；这里直接强制退出，避免关闭询问/托盘拦截，
        // 下次启动会按 OobeCompleted=false 重新进入首次设置向导。
        LocalSettings.ResetToDefaults();
        Shell.Exit();
    }

    private static void DismissDialog(Avalonia.Controls.Control control) =>
        control.FindAncestorOfType<MofuDialogHost>(true)?.Manager?.DismissDialog();

    private void OnOpenProjectHomeClick(object? sender, RoutedEventArgs e)
    {
        bool opened = OpenLinkBrowser.TryOpen("https://github.com/redstore-noob/Mofumofu", out string error);
        Shell.Toast(opened
            ? L.T("Settings.About.HomeOpened", "已在浏览器打开项目主页")
            : L.T("Settings.About.HomeOpenFailed", "打开项目主页失败：{0}", error));
    }

    private void OnOpenProjectSiteClick(object? sender, RoutedEventArgs e)
    {
        bool opened = OpenLinkBrowser.TryOpen("https://redstore-noob.github.io/", out string error);
        Shell.Toast(opened
            ? L.T("Settings.About.SiteOpened", "已在浏览器打开宣传页")
            : L.T("Settings.About.HomeOpenFailed", "打开项目主页失败：{0}", error));
    }

    private async void OnCopyQqGroupClick(object? sender, RoutedEventArgs e)
    {
        const string groupNumber = "1108330006";
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
        {
            Shell.Toast(L.T("Settings.About.QqGroupCopyFailed", "剪贴板不可用，请手动记下群号 {0}", groupNumber));
            return;
        }

        await clipboard.SetTextAsync(groupNumber);
        Shell.Toast(L.T("Settings.About.QqGroupCopied", "群号 {0} 已复制，去 QQ 搜索加入吧", groupNumber));
    }

    private void OnShowLicenseClick(object? sender, RoutedEventArgs e)
    {
        const string licenseBody =
            "Mofumofu Launcher / Mofumofu.Launcher\n" +
            "Apache License, Version 2.0\n\n" +
            "Copyright 2026 Mofumofu\n" +
            "https://github.com/redstore-noob/Mofumofu\n\n" +
            "Licensed under the Apache License, Version 2.0 (the \"License\");\n" +
            "you may not use this file except in compliance with the License.\n" +
            "You may obtain a copy of the License at\n\n" +
            "    http://www.apache.org/licenses/LICENSE-2.0\n\n" +
            "Unless required by applicable law or agreed to in writing, software\n" +
            "distributed under the License is distributed on an \"AS IS\" BASIS,\n" +
            "WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.\n" +
            "See the License for the specific language governing permissions and\n" +
            "limitations under the License.\n\n";

        var licenseText = licenseBody + L.T("Settings.About.LicenseThirdParty",
            "第三方组件许可：\n" +
            "· Avalonia UI 12.2.0 — MIT License\n" +
            "· .NET 10 Runtime — MIT License\n" +
            "· Material Design Icons — Apache License 2.0\n" +
            "· Inter 字体 — SIL Open Font License 1.1");

        Shell.Dialog(new ScrollViewer
        {
            MaxHeight = 420,
            Content = new TextBlock
            {
                Text = licenseText,
                FontSize = 11.5,
                FontFamily = ThemeTokens.MonoFont,
                TextWrapping = TextWrapping.Wrap,
            },
        }, "提示", sender as Control);
    }

    // ControlTemplate 使用独立名称域，不在外层 UserControl 生成 x:Name 字段。
    private T Part<T>(Tab tab, [System.Runtime.CompilerServices.CallerMemberName] string name = "") where T : Control =>
        _tabPanels[(int)tab]?.FindControl<T>(name) ?? throw new InvalidOperationException($"{tab}: {name}");

    private TextBlock GameDirPathText => Part<TextBlock>(Tab.Game);
    private TextBlock GameDirStatusText => Part<TextBlock>(Tab.Game);
    private ToggleSwitch VersionIsolationToggle => Part<ToggleSwitch>(Tab.Game);
    private ToggleSwitch AutomaticMemoryToggle => Part<ToggleSwitch>(Tab.Game);
    private TextBlock MaxMemoryValue => Part<TextBlock>(Tab.Game);
    private Slider MaxMemorySlider => Part<Slider>(Tab.Game);
    private ToggleSwitch TrustVersionJvmToggle => Part<ToggleSwitch>(Tab.Game);
    private TextBlock MemoryPreviewText => Part<TextBlock>(Tab.Game);
    private TextBlock JavaDefaultNameText => Part<TextBlock>(Tab.Game);
    private Border JavaDefaultTag => Part<Border>(Tab.Game);
    private TextBlock JavaDefaultPathText => Part<TextBlock>(Tab.Game);
    private Button JavaDetectButton => Part<Button>(Tab.Game);
    private TextBlock JavaStatusText => Part<TextBlock>(Tab.Game);
    private TextBlock JavaInstalledCountText => Part<TextBlock>(Tab.Game);
    private ItemsControl JavaList => Part<ItemsControl>(Tab.Game);

    private ComboBox CloseActionCombo => Part<ComboBox>(Tab.General);
    private ToggleSwitch SingleInstanceToggle => Part<ToggleSwitch>(Tab.General);
    private ComboBox PerformanceProfileCombo => Part<ComboBox>(Tab.General);
    private ToggleSwitch SoftwareRenderingToggle => Part<ToggleSwitch>(Tab.General);
    private LanguageGlobe LanguageGlobeControl => Part<LanguageGlobe>(Tab.General);

    private ToggleButton ThemeDarkButton => Part<ToggleButton>(Tab.Appearance);
    private ToggleButton ThemeLightButton => Part<ToggleButton>(Tab.Appearance);
    private ToggleButton ThemeSystemButton => Part<ToggleButton>(Tab.Appearance);
    private ToggleButton UiStyleNekoButton => Part<ToggleButton>(Tab.Appearance);
    private ToggleButton UiStyleOreUIButton => Part<ToggleButton>(Tab.Appearance);
    private ComboBox IconPaletteCombo => Part<ComboBox>(Tab.Appearance);
    private StackPanel AccentSwatchHost => Part<StackPanel>(Tab.Appearance);
    private Button CustomAccentButton => Part<Button>(Tab.Appearance);
    private Border CustomAccentDot => Part<Border>(Tab.Appearance);
    private ToggleSwitch AccentFollowToggle => Part<ToggleSwitch>(Tab.Appearance);
    private WallpaperPicker WallpaperPickerControl => Part<WallpaperPicker>(Tab.Appearance);
    private ToggleSwitch PanelBlurToggle => Part<ToggleSwitch>(Tab.Appearance);
    private TextBlock PanelOpacityValue => Part<TextBlock>(Tab.Appearance);
    private Slider PanelOpacitySlider => Part<Slider>(Tab.Appearance);
    private TextBlock BackgroundOpacityValue => Part<TextBlock>(Tab.Appearance);
    private Slider BackgroundOpacitySlider => Part<Slider>(Tab.Appearance);
    private ToggleSwitch GlowToggle => Part<ToggleSwitch>(Tab.Appearance);
    private ToggleSwitch UiAnimationsToggle => Part<ToggleSwitch>(Tab.Appearance);
    private ToggleSwitch WindowAnimationsToggle => Part<ToggleSwitch>(Tab.Appearance);
    private ToggleSwitch SkipSplashToggle => Part<ToggleSwitch>(Tab.Appearance);
    private ToggleSwitch CustomChromeToggle => Part<ToggleSwitch>(Tab.Appearance);
    private TextBlock HomeGridColumnsValue => Part<TextBlock>(Tab.Appearance);
    private Slider HomeGridColumnsSlider => Part<Slider>(Tab.Appearance);
    private TextBlock HomeGridRowsValue => Part<TextBlock>(Tab.Appearance);
    private Slider HomeGridRowsSlider => Part<Slider>(Tab.Appearance);
    private ToggleSwitch HomeFreeScrollToggle => Part<ToggleSwitch>(Tab.Appearance);
    private ToggleSwitch StartBarMergedToggle => Part<ToggleSwitch>(Tab.Appearance);
    private ComboBox StartBarStyleCombo => Part<ComboBox>(Tab.Appearance);
    private Border StartBarIslandFillRow => Part<Border>(Tab.Appearance);
    private ToggleSwitch StartBarIslandFillToggle => Part<ToggleSwitch>(Tab.Appearance);
    private ComboBox StartBarPlacementCombo => Part<ComboBox>(Tab.Appearance);
    private ToggleSwitch StartBarAutoHideToggle => Part<ToggleSwitch>(Tab.Appearance);
    private ToggleSwitch StartMenuFullscreenToggle => Part<ToggleSwitch>(Tab.Appearance);
    private ToggleSwitch StartMenuFullscreenMaskToggle => Part<ToggleSwitch>(Tab.Appearance);

    private ComboBox DownloadSourceCombo => Part<ComboBox>(Tab.Network);
    private ComboBox DownloadFallbackCombo => Part<ComboBox>(Tab.Network);
    private Border CustomSourceRow => Part<Border>(Tab.Network);
    private TextBox CustomSourceNameBox => Part<TextBox>(Tab.Network);
    private TextBox CustomSourceUrlBox => Part<TextBox>(Tab.Network);
    private TextBlock SourceLatencyText => Part<TextBlock>(Tab.Network);
    private Button SourceTestButton => Part<Button>(Tab.Network);
    private TextBlock ParallelValue => Part<TextBlock>(Tab.Network);
    private Slider ParallelSlider => Part<Slider>(Tab.Network);
    private TextBox CurseForgeKeyBox => Part<TextBox>(Tab.Network);
    private ToggleSwitch AutoDependenciesToggle => Part<ToggleSwitch>(Tab.Network);
    private ComboBox GameProxyModeCombo => Part<ComboBox>(Tab.Network);
    private StackPanel GameProxyDetailsPanel => Part<StackPanel>(Tab.Network);
    private TextBox GameProxyHostBox => Part<TextBox>(Tab.Network);
    private TextBox GameProxyPortBox => Part<TextBox>(Tab.Network);
    private TextBox GameProxyUsernameBox => Part<TextBox>(Tab.Network);
    private TextBox GameProxyPasswordBox => Part<TextBox>(Tab.Network);
    private TextBlock GameProxyErrorText => Part<TextBlock>(Tab.Network);

    private AgentSettingsPanel AgentSettingsControl => Part<AgentSettingsPanel>(Tab.Agent);

    private Image AboutMascotImage => Part<Image>(Tab.About);
    private TextBlock AboutVersionText => Part<TextBlock>(Tab.About);
    private TextBlock AboutUpdateHint => Part<TextBlock>(Tab.About);
    private Button AboutUpdateButton => Part<Button>(Tab.About);
    private TextBlock AboutUpdateButtonLabel => Part<TextBlock>(Tab.About);
    private TextBlock AboutLabelFramework => Part<TextBlock>(Tab.About);
    private TextBlock AboutFrameworkValue => Part<TextBlock>(Tab.About);
    private TextBlock AboutLabelRuntime => Part<TextBlock>(Tab.About);
    private TextBlock AboutRuntimeValue => Part<TextBlock>(Tab.About);
    private TextBlock AboutLabelFileVersion => Part<TextBlock>(Tab.About);
    private TextBlock AboutFileVersionValue => Part<TextBlock>(Tab.About);
    private TextBlock AboutLabelOs => Part<TextBlock>(Tab.About);
    private TextBlock AboutOsValue => Part<TextBlock>(Tab.About);
    private ToggleSwitch AutoCheckUpdateToggle => Part<ToggleSwitch>(Tab.About);
    private ComboBox UpdateChannelCombo => Part<ComboBox>(Tab.About);
    private ComboBox UpdateSourceCombo => Part<ComboBox>(Tab.About);
}
