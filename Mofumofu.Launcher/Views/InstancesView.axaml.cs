using Mofumofu.Launcher.Controls;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data.Converters;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Transformation;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using MofuCore.Download.Minecraft;
using MofuCore.Download.Modrinth;
using MofuCore.Java;
using MofuCore.Launch;
using MofuCore.Tools;
using Mofumofu.Launcher.Mock;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Agent;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

public sealed class InstanceIconConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        // 示例图标全是 SVG：统一走 InstanceIcons，解析成矢量 Drawing，列表里不落位图
        return value is string path ? InstanceIcons.Load(path) : null;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class ContentEntry
{
    public string Name { get; set; } = string.Empty;

    public string Version { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    public string FilePath { get; set; } = string.Empty;

    public string? IconPath { get; set; }
}

public sealed class InstalledJavaEntry
{
    public string DisplayName { get; init; } = string.Empty;

    public string JavaPath { get; init; } = string.Empty;

    public string Version { get; init; } = string.Empty;

    public bool IsDefault { get; init; }

    public bool IsSavedOnly { get; init; }
}

public partial class InstancesView : UserControl, IRetainedPage
{
    private bool _pageActive;
    private bool _addonInstalling;
    private const int MaxVisibleContentRows = 80;
    private const int MaxVersionCandidates = 200;

    /// <summary>新建实例对话框里「加载器」下拉中 NeoForge 所在的下标。</summary>
    private const int NeoForgeLoaderIndex = 4;

    /// <summary>目录弹层的最小宽度：左栏收窄后芯片只有两百多像素，行里要放得下路径和「主目录」标记。</summary>
    private const double MinDirectoryPopoverWidth = 280;

    private const int ReplayTabIndex = 6;
    private const int PacksTabIndex = 7;

    private readonly List<Control> _tabPanels = new();

    private InstanceInfo? _current;
    private bool _ready;
    private bool _initializationStarted;
    private bool _suppressSelection;
    private int _activeTabIndex;
    private int _lastInstanceIndex;
    private List<InstalledJavaEntry> _installedJava = new();
    private CancellationTokenSource? _javaCts;
    private List<InstanceInfo> _instances = [];
    private bool _installing;
    private bool _updating;
    private bool _updateDialogOpen;
    private string _gameDirectory = string.Empty;
    private bool _loadingMemory;
    private int _contentSection;
    private int _detailDiskRequest;

    private List<ModrinthUpdateCandidate> _modUpdates = [];
    private bool _modUpdateBusy;
    private int _modUpdateCheckedFiles;

    public InstancesView()
    {
        InitializeComponent();

        // 这里只保留廉价的控件本地初始化。目录恢复、实例扫描和详情读取全部延后到
        // Attached 后的独立渲染阶段，避免首次导航时整页工作与淡入动画挤在同一帧。
        _tabPanels.AddRange(new Control[]
        {
            OverviewPanel, LaunchSettingsPanel, JavaPanel,
            ContentPanel, GameSettingsPanel, ManagePanel, ReplayPanel, PacksPanel,
        });

        RestoreActiveTab();
        WorldsList.ItemsSource = Array.Empty<WorldInfo>();
        ApplyStaticText();
        ShowContentSection(0);
    }

    private async void InitializeStaged()
    {
        if (_initializationStarted) return;
        _initializationStarted = true;

        // 先让页面骨架完成一次布局与绘制，再开始数据工作。
        await YieldToRenderAsync();

        _gameDirectory = EnsureGameDirectory();
        try
        {
            await Task.Run(() => InstanceUpdate.RecoverPendingUpdates(_gameDirectory));
        }
        catch (Exception ex)
        {
            Shell.Toast(L.T("Instances.Update.RecoveryFailed",
                "检测到未完成的实例更新，自动恢复失败：{0}", ex.Message));
        }

        // 目录枚举 / 版本 JSON 读取都在后台线程完成，UI 线程只负责把结果装进列表。
        bool local = await Task.Run(ScanInstances);
        ScanStatusText.Text = L.T("Instances.Scan.Status", "已检测到 {0} 个实例 · {1} 个账户 · 最后扫描 {2}",
            _instances.Count, CountAccounts(),
            local ? L.T("Instances.Scan.JustNow", "刚刚") : L.T("Instances.Scan.NotScanned", "尚未扫描"));
        _ = UpdateDiskUsageAsync(_gameDirectory);
        JavaListStatus.Text = L.T("Instances.Java.Detecting", "正在检测本机 Java 运行时…");
        RefreshGameDirectoryChip();

        InstanceList.ItemsSource = _instances;
        InstanceCountText.Text = $"{_instances.Count} / {_instances.Count}";

        InstanceInfo? selected = null;
        string selectedId = LocalSettings.Current.SelectedInstanceId;
        if (!string.IsNullOrWhiteSpace(selectedId))
        {
            selected = _instances.FirstOrDefault(instance =>
                string.Equals(instance.Id, selectedId, StringComparison.OrdinalIgnoreCase));
        }
        selected ??= _instances.FirstOrDefault();

        if (selected is null)
        {
            _ready = true;
            if (_activeTabIndex == ReplayTabIndex || _activeTabIndex == PacksTabIndex)
                RefreshContentTab(_activeTabIndex);
            return;
        }

        _suppressSelection = true;
        InstanceList.SelectedItem = selected;
        _suppressSelection = false;
        _lastInstanceIndex = IndexOfInstance(selected);

        // 第二阶段只放标题和选中态；存档、模组、Java、options 等磁盘读取放到下一帧。
        ShowInstance(selected, loadDetails: false);
        await YieldToRenderAsync();
        LoadInstanceDetails(selected);
        _ready = true;
    }

    private static Task YieldToRenderAsync()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(() => completion.TrySetResult(), DispatcherPriority.Render);
        return completion.Task;
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        ApplyResponsiveLayout(e.NewSize.Width);
    }

    /// <summary>窗口变窄时收窄左侧实例列表卡片，把空间让给右侧详情区，避免两栏互相挤压。</summary>
    private void ApplyResponsiveLayout(double width)
    {
        double sidebar = width < 1120 ? 268 : 330;
        if (ContentGrid.ColumnDefinitions.Count > 0)
        {
            ColumnDefinition first = ContentGrid.ColumnDefinitions[0];
            if (Math.Abs(first.Width.Value - sidebar) > 0.5)
            {
                first.Width = new GridLength(sidebar);
            }
        }

        // 概览指标卡：宽窗口四列一行排开，窗口收窄后改成两列，数值不会因为卡片变窄而被省略号截断。
        if (OverviewStatsGrid is not null)
        {
            OverviewStatsGrid.Columns = width < 1320 ? 2 : 4;
        }

        HeaderActionsPanel.MaxWidth = Math.Max(320, width - 80);
    }

    public string? CurrentInstanceId => _current?.Id;

    public static string? ResolveDroppedInstanceId(object? source)
    {
        if (source is not Visual visual) return null;
        ListBoxItem? item = visual as ListBoxItem ?? visual.FindAncestorOfType<ListBoxItem>();
        if (item is null || item.FindAncestorOfType<InstancesView>() is null) return null;
        return (item.DataContext as InstanceInfo)?.Id;
    }

    private void OnDragImported()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(OnDragImported);
            return;
        }

        RefreshInstanceList();
        if (_current is not null) LoadContentLists(_current);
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
            Directory.CreateDirectory(Path.Combine(directory, "versions"));
            return directory;
        }
        catch (Exception)
        {
            return Path.GetFullPath(".minecraft");
        }
    }

    private bool ScanInstances()
    {
        _instances = [];
        string versionsRoot = Path.Combine(_gameDirectory, "versions");

        if (Directory.Exists(versionsRoot))
        {
            GlobalLaunchSettings launch = YamlRead.LoadGlobalLaunchSettings();
            string defaultJava = SafeDefaultJava();
            string[] directories;
            try
            {
                directories = Directory.GetDirectories(versionsRoot);
            }
            catch (Exception)
            {
                return false;
            }

            // 加载器版本会继承原版本体目录；本体只是依赖，不再作为独立实例展示。
            HashSet<string> hiddenBaseIds = InstanceCatalog.GetHiddenBaseVersionIds(_gameDirectory);
            string unknown = L.T("Instances.Detail.Unknown", "未记录");
            foreach (string directory in directories)
            {
                string id = Path.GetFileName(directory);
                if (id.StartsWith(".mofu-update-", StringComparison.OrdinalIgnoreCase)) continue;
                if (hiddenBaseIds.Contains(id)) continue;

                try
                {
                    // 版本名 / 加载器 / mod 数量与底栏共用 InstanceCatalog 的解析缓存，
                    // 同一份版本 JSON 不会被两处各解析一遍。
                    InstanceFacts? facts = InstanceCatalog.ReadInstanceFacts(_gameDirectory, id);
                    if (facts is null) continue;

                    string icon = InstanceIconFor(facts.Loader, facts.Version, facts.Type);
                    string lastPlayed = FormatLastPlayed(facts.LastPlayed, DateTime.Now, out string lastPlayedExact);

                    _instances.Add(new InstanceInfo(
                        id,
                        id,
                        facts.Version,
                        facts.Loader,
                        icon,
                        lastPlayed,
                        unknown,
                        string.IsNullOrWhiteSpace(defaultJava) ? string.Empty : defaultJava,
                        launch.MaximumMemoryMb,
                        facts.ModCount,
                        CountDirectories(Path.Combine(InstanceRoot(id), "saves")) + CountDirectories(Path.Combine(_gameDirectory, "saves")))
                    {
                        LastPlayedExact = lastPlayedExact,
                    });
                }
                catch (Exception)
                {
                }
            }
        }

        return _instances.Count > 0;
    }

    private string InstanceRoot(string id)
    {
        return YamlRead.DefaultVersionIsolation
            ? Path.Combine(_gameDirectory, "versions", id)
            : _gameDirectory;
    }

    /// <summary>
    /// 实例列表右侧的上次游玩：列表很窄，这里只写相对时间——今天 / 昨天带时刻，一周内写几天前，
    /// 同年只留月日，跨年才带年份；完整时间由 <paramref name="exact"/> 带出去放进 ToolTip。
    /// </summary>
    internal static string FormatLastPlayed(DateTime time, DateTime now, out string exact)
    {
        exact = time.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        double days = (now.Date - time.Date).TotalDays;
        // 时钟被拨到未来：只显示日期，不出现「-3 天前」
        if (days < 0) return time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        string clock = time.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (days == 0) return L.T("Instances.List.LastPlayedToday", "今天 {0}", clock);
        if (days == 1) return L.T("Instances.List.LastPlayedYesterday", "昨天 {0}", clock);
        if (days < 7) return L.T("Instances.List.LastPlayedDaysAgo", "{0} 天前", (int)days);

        return time.Year == now.Year
            ? time.ToString("MM-dd", CultureInfo.InvariantCulture)
            : time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private string ContentDirectoryFor(string id, string name)
    {
        string isolated = Path.Combine(InstanceRoot(id), name);
        if (Directory.Exists(isolated)) return isolated;
        return Path.Combine(_gameDirectory, name);
    }

    private static string InstanceIconFor(string loader, string version, string type) =>
        InstanceIcons.ForLoader(loader, version, type);

    private static int CountDirectories(string directory)
    {
        try
        {
            return Directory.Exists(directory) ? Directory.GetDirectories(directory).Length : 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.##} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.#} MB",
        >= 1L << 10 => $"{bytes / (double)(1L << 10):0.#} KB",
        _ => $"{bytes} B",
    };

    private static long GetDirectorySize(string directory)
    {
        try
        {
            if (!Directory.Exists(directory)) return 0;
            return Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Sum(file =>
            {
                try
                {
                    return new FileInfo(file).Length;
                }
                catch (Exception)
                {
                    return 0L;
                }
            });
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private void LoadContentLists(InstanceInfo info)
    {
        // 每一类内容都维护自己的空态：没有内容时给出可读提示，而不是留一张空卡片。
        List<ContentEntry> mods = ScanContent(info, "mods");
        ModsList.ItemsSource = mods;
        ModsList.IsVisible = mods.Count > 0;
        ModsEmptyHint.IsVisible = mods.Count == 0;
        ModContentCount.Text = L.T("Instances.Count.Units", "{0} 个", mods.Count);

        List<ContentEntry> packs = ScanContent(info, "resourcepacks");
        ResourcePacksList.ItemsSource = packs;
        ResourcePacksList.IsVisible = packs.Count > 0;
        PacksEmptyHint.IsVisible = packs.Count == 0;
        PackContentCount.Text = L.T("Instances.Count.Units", "{0} 个", packs.Count);

        List<ContentEntry> shaders = ScanContent(info, "shaderpacks");
        ShadersList.ItemsSource = shaders;
        ShadersList.IsVisible = shaders.Count > 0;
        ShadersEmptyHint.IsVisible = shaders.Count == 0;
        ShaderContentCount.Text = L.T("Instances.Count.Units", "{0} 个", shaders.Count);

        List<ContentEntry> worlds = ScanSaves(info);
        WorldsContentList.ItemsSource = worlds;
        WorldsContentList.IsVisible = worlds.Count > 0;
        WorldsContentEmptyHint.IsVisible = worlds.Count == 0;
        WorldContentCount.Text = L.T("Instances.Count.Units", "{0} 个", worlds.Count);
        // 概览的「最近世界」显示世界目录的最后修改时间，方便辨认最近玩过的存档。
        WorldsList.ItemsSource = worlds
            .Select(world => new WorldInfo(world.Name,
                L.T("Instances.Worlds.Modified", "最后修改于 {0}", world.Version),
                string.Empty, "IconFluentGlobe", world.FilePath))
            .ToList();
        WorldsList.IsVisible = worlds.Count > 0;
        WorldsEmptyHint.IsVisible = worlds.Count == 0;
        WorldsManageButton.IsVisible = worlds.Count > 0;
        WorldCountText.Text = L.T("Instances.Worlds.Count", "共 {0} 个世界", worlds.Count);
    }

    private List<ContentEntry> ScanContent(InstanceInfo info, string directoryName)
    {
        List<ContentEntry> result = [];
        string directory = ContentDirectoryFor(info.Id, directoryName);
        if (!Directory.Exists(directory)) return result;

        foreach (string file in Directory.GetFiles(directory))
        {
            string fileName = Path.GetFileName(file);
            string lower = fileName.ToLowerInvariant();
            if (!lower.EndsWith(".jar") && !lower.EndsWith(".jar.disabled")
                && !lower.EndsWith(".zip") && !lower.EndsWith(".zip.disabled"))
            {
                continue;
            }

            long size = 0;
            try
            {
                size = new FileInfo(file).Length;
            }
            catch (Exception)
            {
            }

            result.Add(new ContentEntry
            {
                Name = fileName,
                Version = FormatSize(size),
                Enabled = !lower.EndsWith(".disabled"),
                FilePath = file,
                IconPath = file,
            });
        }

        result.Sort((left, right) => string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase));
        return result;
    }

    private List<ContentEntry> ScanSaves(InstanceInfo info)
    {
        List<ContentEntry> result = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (string directory in new[]
                 {
                     Path.Combine(InstanceRoot(info.Id), "saves"),
                     Path.Combine(_gameDirectory, "saves"),
                 })
        {
            if (!Directory.Exists(directory)) continue;
            foreach (string save in Directory.GetDirectories(directory))
            {
                string name = Path.GetFileName(save);
                if (!seen.Add(name)) continue;
                string icon = Path.Combine(save, "icon.png");
                result.Add(new ContentEntry
                {
                    Name = name,
                    Version = File.GetLastWriteTime(Path.Combine(save, "level.dat")) is { } levelTime &&
                              File.Exists(Path.Combine(save, "level.dat"))
                        ? levelTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                        : Directory.GetLastWriteTime(save).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                    Enabled = true,
                    FilePath = save,
                    IconPath = File.Exists(icon) ? icon : null,
                });
            }
        }

        result.Sort((left, right) => string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase));
        return result;
    }

    private void OnContentIconLoaded(object? sender, RoutedEventArgs e)
    {
        if (sender is not Image { Tag: ContentEntry entry } image) return;
        if (string.IsNullOrWhiteSpace(entry.IconPath) || !File.Exists(entry.IconPath))
        {
            IconPlaceholder.SetVisible(image, true);
            return;
        }

        string key = $"instance:{_current?.Id}:{Path.GetFileName(entry.FilePath)}";
        _ = ResourceIconCache.LoadAsync(entry.IconPath, key).ContinueWith(task =>
        {
            if (!task.IsCompletedSuccessfully || task.Result is null)
            {
                Dispatcher.UIThread.Post(() => IconPlaceholder.SetVisible(image, true));
                return;
            }

            Dispatcher.UIThread.Post(() =>
            {
                image.Source = task.Result;
                IconPlaceholder.SetVisible(image, false);
            });
        }, TaskScheduler.Default);
    }

    private void OnContentToggled(object? sender, RoutedEventArgs e)
    {
        if (!_ready || sender is not ToggleSwitch toggle || toggle.DataContext is not ContentEntry entry) return;
        if (string.IsNullOrWhiteSpace(entry.FilePath) || !File.Exists(entry.FilePath)) return;
        bool desired = toggle.IsChecked == true;
        if (desired == entry.Enabled) return;

        try
        {
            string target = desired
                ? entry.FilePath[..^".disabled".Length]
                : entry.FilePath + ".disabled";
            if (File.Exists(target)) throw new InvalidOperationException(
                L.T("Instances.Content.Exists", "同名文件已存在：{0}", Path.GetFileName(target)));
            File.Move(entry.FilePath, target);
            entry.FilePath = target;
            entry.Enabled = desired;
            Shell.Toast(desired
                ? L.T("Instances.Content.Enabled", "已启用 {0}", Path.GetFileName(target))
                : L.T("Instances.Content.Disabled", "已停用 {0}", Path.GetFileName(entry.FilePath)));
        }
        catch (Exception ex)
        {
            toggle.IsChecked = entry.Enabled;
            Shell.Toast(L.T("Instances.Content.ToggleFailed", "切换启用状态失败：{0}", ex.Message));
        }
    }


    private async void OnCheckModUpdatesClick(object? sender, RoutedEventArgs e)
    {
        if (_current is null || _modUpdateBusy) return;

        _modUpdateBusy = true;
        ModUpdateCheckButton.IsEnabled = false;
        ModUpdateCheckButton.Content = L.T("Instances.Content.CheckingUpdates", "检查中…");

        try
        {
            List<ContentEntry> mods = ScanContent(_current, "mods")
                .Where(entry => entry.FilePath.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (mods.Count == 0)
            {
                Shell.Toast(L.T("Instances.Content.NoMods", "这个实例还没有安装模组"));
                return;
            }

            var entries = await Task.Run(() => mods
                .Select(entry => new ModFileEntry(entry.FilePath, ModrinthUpdateChecker.Sha1OfFile(entry.FilePath)))
                .Where(entry => entry.Sha1.Length > 0)
                .ToList());

            if (entries.Count == 0)
            {
                Shell.Toast(L.T("Instances.Content.NoModsReadable", "模组文件读不出来，检查一下文件权限"));
                return;
            }

            var progress = new Progress<string>(text => ModUpdateHint.Text = text);
            var updates = await ModrinthUpdateChecker.CheckAsync(
                entries,
                _current.Version,
                _current.Loader,
                progress);

            _modUpdateCheckedFiles = entries.Count;
            RenderModUpdates(updates, notifyWhenEmpty: true);
        }
        catch (Exception ex)
        {
            Shell.Toast(L.T("Instances.Content.CheckUpdatesFailed", "检查更新失败：{0}", ex.Message));
        }
        finally
        {
            _modUpdateBusy = false;
            ModUpdateCheckButton.IsEnabled = true;
            ModUpdateCheckButton.Content = L.T("Instances.Content.CheckUpdates", "检查更新");
        }
    }

    private void RenderModUpdates(IReadOnlyList<ModrinthUpdateCandidate> updates, bool notifyWhenEmpty)
    {
        _modUpdates = [.. updates];

        if (_modUpdates.Count == 0)
        {
            ModUpdatePanel.IsVisible = false;
            if (notifyWhenEmpty)
            {
                Shell.Toast(L.T("Instances.Content.UpToDate", "已是最新：检查了 {0} 个文件", _modUpdateCheckedFiles));
            }
            return;
        }

        ModUpdateList.ItemsSource = null;
        ModUpdateList.ItemsSource = _modUpdates;

        ModUpdateTitle.Text = L.T("Instances.Content.UpdateAvailable", "{0} 个模组可更新", _modUpdates.Count);
        ModUpdateHint.Text = L.T("Instances.Content.UpdateChecked", "共检查 {0} 个文件",
            _modUpdateCheckedFiles);
        ModUpdateAllButton.Content = L.T("Instances.Content.UpdateAll", "全部更新");
        ModUpdateAllButton.IsEnabled = true;
        ModUpdatePanel.IsVisible = true;
    }

    private void OnModUpdateIconLoaded(object? sender, RoutedEventArgs e)
    {
        if (sender is not Image { Tag: ModrinthUpdateCandidate candidate } image) return;
        if (string.IsNullOrWhiteSpace(candidate.ProjectIcon))
        {
            IconPlaceholder.SetVisible(image, true);
            return;
        }

        _ = ResourceIconCache.LoadAsync(candidate.ProjectIcon, $"modrinth:{candidate.ProjectId}")
            .ContinueWith(task =>
            {
                if (!task.IsCompletedSuccessfully || task.Result is null)
                {
                    Dispatcher.UIThread.Post(() => IconPlaceholder.SetVisible(image, true));
                    return;
                }

                Dispatcher.UIThread.Post(() =>
                {
                    image.Source = task.Result;
                    IconPlaceholder.SetVisible(image, false);
                });
            }, TaskScheduler.Default);
    }

    private async void OnUpdateOneModClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ModrinthUpdateCandidate candidate } button) return;
        if (_current is null || _modUpdateBusy) return;

        _modUpdateBusy = true;
        button.IsEnabled = false;

        try
        {
            await ApplyModUpdateAsync(candidate);
            _modUpdates.Remove(candidate);
            RenderModUpdates(_modUpdates, notifyWhenEmpty: false);
        }
        catch (Exception ex)
        {
            button.IsEnabled = true;
            Shell.Toast(L.T("Instances.Content.UpdateOneFailed", "更新「{0}」失败：{1}", candidate.DisplayTitle, ex.Message));
        }
        finally
        {
            _modUpdateBusy = false;
        }
    }

    private async void OnUpdateAllModsClick(object? sender, RoutedEventArgs e)
    {
        if (_current is null || _modUpdateBusy || _modUpdates.Count == 0) return;

        _modUpdateBusy = true;
        ModUpdateAllButton.IsEnabled = false;

        int succeeded = 0;
        int failed = 0;

        try
        {
            foreach (var candidate in _modUpdates.ToList())
            {
                try
                {
                    await ApplyModUpdateAsync(candidate);
                    _modUpdates.Remove(candidate);
                    succeeded++;
                }
                catch
                {
                    failed++;
                }

                RenderModUpdates(_modUpdates, notifyWhenEmpty: false);
            }
        }
        finally
        {
            _modUpdateBusy = false;
            RenderModUpdates(_modUpdates, notifyWhenEmpty: false);

            Shell.Toast(failed == 0
                ? L.T("Instances.Content.UpdateAllDone", "全部更新完成：{0} 个模组", succeeded)
                : L.T("Instances.Content.UpdateAllPartial", "更新完成 {0} 个，失败 {1} 个（旧文件已备份）",
                    succeeded, failed));
        }
    }

    private async Task ApplyModUpdateAsync(ModrinthUpdateCandidate candidate)
    {
        if (_current is null) return;

        string modsDirectory = ContentDirectoryFor(_current.Id, "mods");

        Shell.Toast(L.T("Instances.Content.UpdatingOne", "正在更新「{0}」…", candidate.DisplayTitle));

        await ModrinthUpdateChecker.ApplyUpdateAsync(candidate, modsDirectory);

        LoadContentLists(_current);

        Shell.Toast(L.T("Instances.Content.UpdatedOne", "已更新「{0}」到 {1}",
            candidate.DisplayTitle, candidate.LatestVersionNumber));
    }

    private void OnCloseModUpdatesClick(object? sender, RoutedEventArgs e) => ModUpdatePanel.IsVisible = false;

    private void ShowInstance(InstanceInfo info) => ShowInstance(info, loadDetails: true);

    private void ShowInstance(InstanceInfo info, bool loadDetails)
    {
        _current = info;
        LocalSettings.Current.SelectedInstanceId = info.Id;
        LocalSettings.Save();

        DetailIcon.Source = LoadBitmap(info.Icon);
        DetailName.Text = info.Name;
        DetailSub.Text = $"{info.Version} · {info.Loader}";
        if (!loadDetails) return;

        LoadInstanceDetails(info);
    }

    private void LoadInstanceDetails(InstanceInfo info)
    {
        if (!ReferenceEquals(_current, info)) return;

        // 概览页的关键信息：存档数量 / 上次游玩 / 游玩时间，都从实例的 saves 目录现读
        InstanceActivityInfo activity = ReadActivity(info);
        string playtime = FormatPlaytime(activity.Playtime);
        string lastPlayed = activity.LastPlayed?.ToString("yyyy-MM-dd HH:mm")
                            ?? L.T("Instances.Detail.Unknown", "未记录");

        StatPlaytime.Text = playtime;
        StatMods.Text = L.T("Instances.Count.Units", "{0} 个", info.ModCount);
        StatWorlds.Text = L.T("Instances.Count.Units", "{0} 个", activity.WorldCount);
        StatLastPlayed.Text = lastPlayed;

        // 头部状态芯片与管理页的实例信息：都跟随当前选中的实例刷新。
        HeroChipModsText.Text = L.T("Instances.Hero.Mods", "模组 {0}", info.ModCount);
        HeroChipWorldsText.Text = L.T("Instances.Hero.Worlds", "世界 {0}", activity.WorldCount);
        _ = UpdateDetailDiskChipAsync(info);
        ManageInfoName.Text = info.Name;
        ManageInfoVersion.Text = $"{info.Version} · {info.Loader}";
        ManageInfoPath.Text = InstanceRoot(info.Id);
        ToolTip.SetTip(ManageInfoPath, ManageInfoPath.Text);

        var requiredJava = MofuCore.Server.ServerManage.RequiredJavaMajorVersion(info.Version);
        JavaRequirementText.Text = L.T("Instances.Java.RequirementCurrent",
            "当前实例要求 Java {0}（{1}）。",
            requiredJava?.ToString(CultureInfo.InvariantCulture) ?? "?",
            $"{info.Version} · {info.Loader}");

        LoadInstanceMemory(info);
        JavaPathBox.Text = info.JavaPath;
        GlobalLaunchSettings launchSettings = YamlRead.LoadGlobalLaunchSettings();
        InstanceJavaConfig instanceJava = YamlRead.LoadInstanceJavaConfig(InstanceRoot(info.Id));
        JvmArgsBox.Text = CommandLineTokenizer.Join(instanceJava.AdditionalJvmArguments);
        FullscreenToggle.IsChecked = launchSettings.LaunchFullscreen;
        WindowSizeCombo.SelectedIndex = WindowSizeIndexOf(launchSettings.WindowWidth, launchSettings.WindowHeight);
        JvmTuningCombo.SelectedIndex = launchSettings.JvmTuning switch
        {
            MinecraftArgumentBuilder.TuningOff => 1,
            MinecraftArgumentBuilder.TuningAggressive => 2,
            _ => 0,
        };

        LoadContentLists(info);
        LoadOptions(info);
        RefreshContentTab(_activeTabIndex);
    }

    /// <summary>读实例的存档数量 / 上次游玩 / 游玩时间：隔离目录优先，非隔离时与游戏根目录去重。</summary>
    private InstanceActivityInfo ReadActivity(InstanceInfo info)
    {
        string isolated = Path.Combine(InstanceRoot(info.Id), "saves");
        string shared = Path.Combine(_gameDirectory, "saves");
        return InstanceActivity.Read(isolated, shared);
    }

    /// <summary>游玩时长文案：读不到统计文件时显示「未记录」，不猜。</summary>
    private static string FormatPlaytime(TimeSpan span)
    {
        if (span <= TimeSpan.Zero) return L.T("Instances.Detail.Unknown", "未记录");

        int hours = (int)span.TotalHours;
        int minutes = span.Minutes;
        if (hours <= 0 && minutes <= 0) return L.T("Instances.Playtime.LessThanMinute", "不足 1 分钟");
        if (hours <= 0) return L.T("Instances.Playtime.Minutes", "{0} 分钟", minutes);
        return L.T("Instances.Playtime.HoursMinutes", "{0} 小时 {1} 分", hours, minutes);
    }

    private string? OptionsPath(InstanceInfo info)
    {
        string isolated = Path.Combine(InstanceRoot(info.Id), "options.txt");
        if (File.Exists(isolated)) return isolated;
        string shared = Path.Combine(_gameDirectory, "options.txt");
        return File.Exists(shared) ? shared : isolated;
    }

    private static Dictionary<string, string> ReadOptions(string? path)
    {
        Dictionary<string, string> values = new(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return values;

        try
        {
            foreach (string line in File.ReadAllLines(path))
            {
                if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#')) continue;
                int index = line.IndexOf(':');
                if (index <= 0) continue;
                values[line[..index].Trim()] = line[(index + 1)..].Trim();
            }
        }
        catch (Exception)
        {
        }

        return values;
    }

    private static int ReadInt(Dictionary<string, string> values, string key, int fallback) =>
        values.TryGetValue(key, out string? text) && int.TryParse(text, NumberStyles.Integer,
            CultureInfo.InvariantCulture, out int number)
            ? number
            : fallback;

    private static double ReadDouble(Dictionary<string, string> values, string key, double fallback) =>
        values.TryGetValue(key, out string? text) && double.TryParse(text, NumberStyles.Float,
            CultureInfo.InvariantCulture, out double number)
            ? number
            : fallback;

    private void LoadOptions(InstanceInfo info)
    {
        Dictionary<string, string> options = ReadOptions(OptionsPath(info));
        RenderDistanceSlider.Value = Math.Clamp(ReadInt(options, "renderDistance", 12), 2, 32);
        SimulationDistanceSlider.Value = Math.Clamp(ReadInt(options, "simulationDistance", 10), 2, 32);
        FovSlider.Value = Math.Clamp(ReadInt(options, "fov", 70), 30, 110);
        SensitivitySlider.Value = Math.Clamp(
            Math.Round(ReadDouble(options, "mouseSensitivity", 0.5) * 100), 0, 100);
        GuiScaleCombo.SelectedIndex = Math.Clamp(ReadInt(options, "guiScale", 1), 0, 4);

        int maxFps = ReadInt(options, "maxFps", 60);
        MaxFpsCombo.SelectedIndex = maxFps switch
        {
            0 => 0,
            <= 60 => 1,
            <= 120 => 2,
            <= 144 => 3,
            _ => 4,
        };
    }

    private void SaveOptions(InstanceInfo info)
    {
        string? path = OptionsPath(info);
        if (string.IsNullOrWhiteSpace(path)) return;

        Dictionary<string, string> desired = new(StringComparer.OrdinalIgnoreCase)
        {
            ["renderDistance"] = ((int)Math.Round(RenderDistanceSlider.Value)).ToString(CultureInfo.InvariantCulture),
            ["simulationDistance"] = ((int)Math.Round(SimulationDistanceSlider.Value)).ToString(CultureInfo.InvariantCulture),
            ["fov"] = ((int)Math.Round(FovSlider.Value)).ToString(CultureInfo.InvariantCulture),
            ["mouseSensitivity"] = (Math.Round(SensitivitySlider.Value) / 100.0)
                .ToString("0.00", CultureInfo.InvariantCulture),
            ["guiScale"] = Math.Max(0, GuiScaleCombo.SelectedIndex).ToString(CultureInfo.InvariantCulture),
            ["maxFps"] = (MaxFpsCombo.SelectedIndex switch
            {
                0 => 0,
                1 => 60,
                2 => 120,
                3 => 144,
                _ => 240,
            }).ToString(CultureInfo.InvariantCulture),
        };

        List<string> output = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(path))
        {
            foreach (string line in File.ReadAllLines(path))
            {
                int index = line.IndexOf(':');
                string key = index > 0 ? line[..index].Trim() : string.Empty;
                if (index > 0 && desired.TryGetValue(key, out string? value))
                {
                    output.Add(key + ":" + value);
                    seen.Add(key);
                }
                else
                {
                    output.Add(line);
                }
            }
        }

        foreach (var (key, value) in desired)
        {
            if (seen.Add(key)) output.Add(key + ":" + value);
        }

        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        File.WriteAllText(path, string.Join(Environment.NewLine, output) + Environment.NewLine);
    }

    private static IImage? LoadBitmap(string uri) => InstanceIcons.Load(uri);

    private static string JavaLabel(string path)
    {
        if (path.Contains("temurin-21", StringComparison.OrdinalIgnoreCase)) return "Temurin 21";
        if (path.Contains("temurin-17", StringComparison.OrdinalIgnoreCase)) return "Temurin 17";
        if (path.Contains("jre8", StringComparison.OrdinalIgnoreCase)) return "JRE 8";
        return L.T("Instances.Detail.JavaCustom", "自定义 Java");
    }

    private object? FindRes(string key) =>
        (this.TryFindResource(key, out var local) ? local : null)
        ?? (Application.Current is { } app && app.TryFindResource(key, out var global) ? global : null);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ((IRetainedPage)this).ActivatePage();
    }

    void IRetainedPage.ActivatePage()
    {
        if (_pageActive) return;
        _pageActive = true;
        InitializeStaged();
        LaunchController.Shared.StateChanged += OnLaunchStateChanged;
        DragImportService.Imported += OnDragImported;
        SyncLaunchState();
        _ = LoadJavaAsync();
        if (_ready && (_activeTabIndex == ReplayTabIndex || _activeTabIndex == PacksTabIndex))
            RefreshContentTab(_activeTabIndex);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ((IRetainedPage)this).DeactivatePage();
        base.OnDetachedFromVisualTree(e);
    }

    void IRetainedPage.DeactivatePage()
    {
        if (!_pageActive) return;
        _pageActive = false;
        LaunchController.Shared.StateChanged -= OnLaunchStateChanged;
        DragImportService.Imported -= OnDragImported;
        CancelCts(ref _javaCts);
        ReplayPanel.Content = null;
        PacksPanel.Content = null;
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

    private void SyncLaunchState()
    {
        if (DetailLaunchText is null) return;

        LaunchUiState state = LaunchController.Shared.State;
        DetailLaunchText.Text = state switch
        {
            LaunchUiState.Launching => L.T("Launch.Button.Cancel", "取消启动"),
            LaunchUiState.Running => L.T("Instances.Detail.Stop", "停止游戏"),
            _ => L.T("Instances.Detail.Launch", "启动游戏"),
        };
        DetailLaunchIcon.Kind = state == LaunchUiState.Idle ? "IconPlay" : "IconStop";
        // 概览的「启动游戏」快捷入口跟随同一个启动状态，避免主按钮已变成「停止游戏」而快捷入口还写着「启动游戏」。
        if (OverviewQuickLaunchTitle is not null) OverviewQuickLaunchTitle.Text = DetailLaunchText.Text;
        if (OverviewQuickLaunchIcon is not null) OverviewQuickLaunchIcon.Kind = DetailLaunchIcon.Kind;
    }

    private void OnLaunchStateChanged(LaunchUiState state) => SyncLaunchState();

    private async void OnAgentInstanceCheck(object? sender, RoutedEventArgs e)
    {
        if (_current is not { } instance || sender is not Button button) return;
        string minecraftDirectory = _gameDirectory;
        string gameDirectory = InstanceRoot(instance.Id);
        button.IsEnabled = false;
        try
        {
            var draft = await Task.Run(() => LauncherAgentTasks.InspectInstance(instance, minecraftDirectory, gameDirectory));
            if (IsLoaded && _current?.Id == instance.Id) Shell.OpenAgentTask(draft);
        }
        catch (Exception)
        {
            Shell.Toast(L.T("Agent.Task.Instance.CheckFailed", "无法读取该实例的启动资料。"));
        }
        finally { button.IsEnabled = true; }
    }

    private void OnLaunchClick(object? sender, RoutedEventArgs e)
    {
        if (BlockInstanceMutationWhileUpdating()) return;

        LaunchController.Shared.Toggle();
    }

    private void OnInstanceSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelection) return;
        if (InstanceList.SelectedItem is not InstanceInfo info) return;

        var index = IndexOfInstance(info);
        var direction = index >= _lastInstanceIndex ? 1 : -1;
        if (index >= 0) _lastInstanceIndex = index;

        ShowInstance(info);
        AnimateDetailSwitch(direction);
    }

    private int IndexOfInstance(InstanceInfo info)
    {
        for (var i = 0; i < _instances.Count; i++)
        {
            if (ReferenceEquals(_instances[i], info)) return i;
        }
        return -1;
    }

    private void OnInstanceSearchChanged(object? sender, TextChangedEventArgs e)
    {
        if (!_ready) return;

        var query = InstanceSearchBox.Text?.Trim() ?? string.Empty;
        var list = string.IsNullOrEmpty(query)
            ? _instances.ToList()
            : _instances
                .Where(i => i.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                            || i.Loader.Contains(query, StringComparison.OrdinalIgnoreCase)
                            || i.Version.Contains(query, StringComparison.OrdinalIgnoreCase))
                .ToList();

        var keep = _current;
        InstanceList.ItemsSource = list;
        InstanceCountText.Text = $"{list.Count} / {_instances.Count}";
        InstanceEmptyHint.IsVisible = list.Count == 0;
        AnimateListRefresh(InstanceList);

        if (list.Count == 0)
        {
            _suppressSelection = true;
            InstanceList.SelectedItem = null;
            _suppressSelection = false;
            return;
        }

        var target = keep is not null && list.Contains(keep) ? keep : list[0];
        if (!ReferenceEquals(target, _current))
        {
            var index = IndexOfInstance(target);
            var direction = index >= _lastInstanceIndex ? 1 : -1;
            if (index >= 0) _lastInstanceIndex = index;
            ShowInstance(target);
            AnimateDetailSwitch(direction);
        }

        _suppressSelection = true;
        InstanceList.SelectedItem = target;
        _suppressSelection = false;
    }

    private void RefreshInstanceList(string? selectId = null)
    {
        ScanInstances();
        InstanceList.ItemsSource = null;
        InstanceList.ItemsSource = _instances;
        InstanceCountText.Text = $"{_instances.Count} / {_instances.Count}";

        InstanceInfo? selected = null;
        string targetId = selectId ?? _current?.Id ?? LocalSettings.Current.SelectedInstanceId;
        if (!string.IsNullOrWhiteSpace(targetId))
        {
            selected = _instances.FirstOrDefault(instance =>
                string.Equals(instance.Id, targetId, StringComparison.OrdinalIgnoreCase));
        }
        selected ??= _instances.FirstOrDefault();

        _suppressSelection = true;
        InstanceList.SelectedItem = selected;
        _suppressSelection = false;
        if (selected is not null)
        {
            _lastInstanceIndex = IndexOfInstance(selected);
            ShowInstance(selected);
        }
        else if (_activeTabIndex == ReplayTabIndex || _activeTabIndex == PacksTabIndex)
        {
            RefreshContentTab(_activeTabIndex);
        }

        bool local = Directory.Exists(Path.Combine(_gameDirectory, "versions"));
        ScanStatusText.Text = L.T("Instances.Scan.Status", "已检测到 {0} 个实例 · {1} 个账户 · 最后扫描 {2}",
            _instances.Count, CountAccounts(), L.T("Instances.Scan.JustNow", "刚刚"));
        _ = UpdateDiskUsageAsync(_gameDirectory);
        _ = local;
    }

    /// <summary>
    /// 递归统计整个游戏目录可能涉及数万个文件，绝不能放在导航 / 构造函数里同步做。
    /// 后台统计完成后只更新文本；目录已切换时丢弃旧结果。
    /// </summary>
    private async Task UpdateDiskUsageAsync(string directory)
    {
        long bytes = await Task.Run(() => GetDirectorySize(directory));
        if (!string.Equals(directory, _gameDirectory, StringComparison.OrdinalIgnoreCase)) return;
        DiskUsageText.Text = L.T("Instances.Scan.DiskUsage", "磁盘占用 {0}", FormatSize(bytes));
    }

    private static int CountAccounts()
    {
        try
        {
            MofuCore.Account.MinecraftTokenHandle handle = new();
            return handle.LoadMicrosoftAccounts().Count
                   + handle.LoadAuthlibCredentials().Count
                   + handle.LoadOfflineAccounts().Count;
        }
        catch
        {
            return 0;
        }
    }

    private async void OnImportClick(object? sender, RoutedEventArgs e)
    {
        if (BlockInstanceMutationWhileUpdating()) return;
        try
        {
            TopLevel? topLevel = TopLevel.GetTopLevel(this);
            if (topLevel?.StorageProvider is not { } storage)
            {
                Shell.Toast(L.T("Instances.Import.NoPicker", "当前环境无法打开文件夹选择器"));
                return;
            }

            IReadOnlyList<IStorageFolder> folders = await storage.OpenFolderPickerAsync(
                new FolderPickerOpenOptions
                {
                    Title = L.T("Instances.Import.PickFolder", "选择其他启动器的 .minecraft 目录"),
                    AllowMultiple = false,
                });
            if (folders.Count == 0) return;

            string source = folders[0].TryGetLocalPath() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(source)) return;

            string? versionsRoot = Directory.Exists(Path.Combine(source, "versions"))
                ? Path.Combine(source, "versions")
                : Directory.Exists(Path.Combine(source, ".minecraft", "versions"))
                    ? Path.Combine(source, ".minecraft", "versions")
                    : null;
            if (versionsRoot is null)
            {
                Shell.Toast(L.T("Instances.Import.NoVersions", "所选目录下没有 versions 文件夹"));
                return;
            }

            string targetRoot = Path.Combine(_gameDirectory, "versions");
            Directory.CreateDirectory(targetRoot);
            int imported = 0;
            int skipped = 0;
            foreach (string directory in Directory.GetDirectories(versionsRoot))
            {
                string name = Path.GetFileName(directory);
                if (!File.Exists(Path.Combine(directory, name + ".json")))
                {
                    skipped++;
                    continue;
                }

                string destination = Path.Combine(targetRoot, name);
                if (Directory.Exists(destination))
                {
                    skipped++;
                    continue;
                }

                CopyDirectory(directory, destination);
                imported++;
            }

            RefreshInstanceList();
            Shell.Toast(L.T("Instances.Import.Done",
                "已导入 {0} 个实例（跳过 {1} 个已存在/无效）", imported, skipped));
        }
        catch (Exception ex)
        {
            Shell.Toast(L.T("Instances.Import.Failed", "导入实例失败：{0}", ex.Message));
        }
    }

    private void OnRescanClick(object? sender, RoutedEventArgs e)
    {
        RefreshInstanceList();
        Shell.Toast(L.T("Instances.Toast.Rescanned", "已重新扫描游戏目录，{0} 个实例就绪", _instances.Count));
    }

    private void OnOpenGameDirClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_gameDirectory);
            Process.Start(new ProcessStartInfo(_gameDirectory) { UseShellExecute = true });
            Shell.Toast(L.T("Instances.Toast.OpenGameDir", "打开游戏目录 {0}", _gameDirectory));
        }
        catch (Exception ex)
        {
            Shell.Toast(L.T("Instances.Toast.OpenGameDirFailed", "打开游戏目录失败：{0}", ex.Message));
        }
    }

    private void OnRewindClick(object? sender, RoutedEventArgs e)
    {
        Shell.Dialog(RewindDialogContent.Build(_current?.Name ?? L.T("Instances.Current", "当前实例")), "Rewind", sender as Control);
    }

    /// <summary>把某个已登记的 Minecraft 文件夹设成当前主目录，并刷新整页。</summary>
    private void ApplyPrimaryDirectory(string path, bool notify)
    {
        _gameDirectory = path;
        YamlRead.SetPrimaryGameDirectory(path);
        // 游戏目录变了：共享快照必须失效，否则开始栏 / 插件还会拿旧目录的实例列表。
        InstanceCatalog.Invalidate();
        RefreshGameDirectoryChip();
        RefreshInstanceList();
        if (notify)
        {
            Shell.Toast(L.T("Instances.Toast.DirChanged", "已切换游戏目录到 {0}", path));
        }
    }

    /// <summary>刷新目录芯片：显示当前主目录的短路径，完整路径进 ToolTip。</summary>
    private void RefreshGameDirectoryChip()
    {
        string primary = YamlRead.GameDirectory;
        if (string.IsNullOrWhiteSpace(primary)) primary = _gameDirectory;
        GameDirName.Text = DisplayPath(primary);
        ToolTip.SetTip(GameDirChip, primary);
    }

    /// <summary>目录弹层里的行：主目录排最前面，其余按登记顺序；一个都没登记时退回主目录。</summary>
    private List<GameDirectoryRow> BuildDirectoryRows()
    {
        var rows = new List<GameDirectoryRow>();
        string primary = YamlRead.GameDirectory;

        foreach (string path in InstanceCatalog.ResolveGameDirectories())
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            rows.Add(BuildDirectoryRow(path, primary));
        }

        if (rows.Count == 0 && !string.IsNullOrWhiteSpace(primary))
        {
            rows.Add(BuildDirectoryRow(primary, primary));
        }

        return rows;
    }

    private static GameDirectoryRow BuildDirectoryRow(string path, string primary)
    {
        return new GameDirectoryRow
        {
            Path = path,
            Display = DisplayPath(path),
            CountText = L.T("Instances.Folders.InstanceCount", "{0} 个实例", InstanceCatalog.CountInstances(path)),
            IsPrimary = string.Equals(path, primary, StringComparison.OrdinalIgnoreCase),
        };
    }

    /// <summary>下拉里显示的短路径：太长时只留最后两级，完整路径放在 ToolTip 里。</summary>
    private static string DisplayPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        if (path.Length <= 36) return path;

        string[] parts = path.Split(
            new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
        {
            return string.Concat("…", Path.DirectorySeparatorChar, parts[^2], Path.DirectorySeparatorChar, parts[^1]);
        }

        return path;
    }

    /// <summary>目录芯片：贴着芯片弹出目录弹层，切换 / 新增 / 移除都在里面。</summary>
    private void OnGameDirChipClick(object? sender, RoutedEventArgs e)
    {
        // 弹层宽度跟着芯片走，与芯片右缘对齐；窄窗口下也不少于放得下一行路径的宽度
        var popover = new GameDirectoryPopover(BuildDirectoryRows())
        {
            Width = Math.Max(MinDirectoryPopoverWidth, GameDirChip.Bounds.Width),
        };
        popover.PickRequested += (_, row) => SwitchGameDirectory(row, popover);
        popover.RemoveRequested += (_, row) => RemoveGameDirectory(row, popover);
        popover.AddRequested += (_, _) =>
        {
            // 文件夹选择器是系统窗口：先把弹层收起，选完再按结果刷新
            MofuPopover.Close(popover);
            _ = AddGameDirectoryAsync();
        };
        MofuPopover.Show(GameDirChip, popover, true);
    }

    /// <summary>点弹层里的一行：切到该文件夹并收起弹层；点的就是当前目录时只收起。</summary>
    private void SwitchGameDirectory(GameDirectoryRow row, GameDirectoryPopover popover)
    {
        if (BlockInstanceMutationWhileUpdating()) return;

        MofuPopover.Close(popover);
        if (string.IsNullOrWhiteSpace(row.Path)) return;
        if (string.Equals(row.Path, _gameDirectory, StringComparison.OrdinalIgnoreCase)) return;

        ApplyPrimaryDirectory(row.Path, notify: true);
    }

    /// <summary>移除弹层里的一个文件夹：只动登记表，不碰磁盘；弹层原地刷新，可以接着移除下一个。</summary>
    private void RemoveGameDirectory(GameDirectoryRow row, GameDirectoryPopover popover)
    {
        if (row.IsPrimary) return;

        if (!YamlRead.UnregisterGameDirectory(row.Path))
        {
            Shell.Toast(L.T("Instances.Folders.RemoveFailed", "移除 Minecraft 文件夹失败：{0}", row.Path));
            return;
        }

        Shell.Toast(L.T("Instances.Folders.Removed", "已移除 Minecraft 文件夹：{0}", row.Path));
        InstanceCatalog.Invalidate();
        popover.Rows = BuildDirectoryRows();
    }

    /// <summary>「新增文件夹目录」：挑一个已有的 Minecraft 根目录登记进来，并切过去。</summary>
    private async Task AddGameDirectoryAsync()
    {
        if (BlockInstanceMutationWhileUpdating()) return;

        string? root = await PickMinecraftRootAsync(L.T("Instances.Folders.PickTitle", "选择 Minecraft 文件夹目录"));
        if (root is null) return;

        if (YamlRead.RegisterGameDirectory(root))
        {
            Shell.Toast(L.T("Instances.Folders.Added", "已添加 Minecraft 文件夹：{0}", root));
        }
        else
        {
            Shell.Toast(L.T("Instances.Folders.Exists", "该 Minecraft 文件夹已经在列表里了"));
        }

        ApplyPrimaryDirectory(root, notify: false);
    }

    /// <summary>挑一个 Minecraft 根目录：目录里要有 versions（也接受 .minecraft 子目录）。</summary>
    private async Task<string?> PickMinecraftRootAsync(string title)
    {
        TopLevel? topLevel = TopLevel.GetTopLevel(this);
        if (topLevel?.StorageProvider is not { } storage)
        {
            Shell.Toast(L.T("Instances.Import.NoPicker", "当前环境无法打开文件夹选择器"));
            return null;
        }

        IReadOnlyList<IStorageFolder> folders = await storage.OpenFolderPickerAsync(
            new FolderPickerOpenOptions
            {
                Title = title,
                AllowMultiple = false,
            });
        if (folders.Count == 0) return null;

        string source = folders[0].TryGetLocalPath() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(source)) return null;

        string? root = ResolveMinecraftRoot(source);
        if (root is null)
        {
            Shell.Toast(L.T("Instances.Import.NoVersions", "所选目录下没有 versions 文件夹"));
            return null;
        }

        return root;
    }

    private static string? ResolveMinecraftRoot(string source)
    {
        try
        {
            if (Directory.Exists(Path.Combine(source, "versions"))) return Path.GetFullPath(source);

            string nested = Path.Combine(source, ".minecraft");
            if (Directory.Exists(Path.Combine(nested, "versions"))) return Path.GetFullPath(nested);
        }
        catch (Exception)
        {
        }

        return null;
    }

    private async void OnNewInstanceClick(object? sender, RoutedEventArgs e)
    {
        if (BlockInstanceMutationWhileUpdating()) return;
        if (_installing) return;
        _installing = true;
        try
        {
            Shell.Toast(L.T("Instances.Create.LoadingVersions", "正在获取可安装的 Minecraft 版本…"));
            IReadOnlyList<MinecraftVersion> versions = await MinecraftDownload.GetVersionsAsync();
            List<MinecraftVersion> candidates = versions
                .Where(version => version.Type is "release" or "snapshot")
                .Take(MaxVisibleContentRows)
                .ToList();
            if (candidates.Count == 0)
            {
                Shell.Toast(L.T("Instances.Create.NoVersions", "没有获取到可安装的 Minecraft 版本"));
                return;
            }

            var versionCombo = new ComboBox
            {
                ItemsSource = candidates.Select(version => version.Id).ToList(),
                SelectedIndex = 0,
                Height = 38,
            };
            var loaderCombo = new ComboBox
            {
                ItemsSource = new List<string>
                {
                    L.T("Download.Minecraft.Vanilla", "原版"),
                    ModLoaderInstaller.DisplayName(ModLoaderKind.Fabric),
                    ModLoaderInstaller.DisplayName(ModLoaderKind.Quilt),
                    ModLoaderInstaller.DisplayName(ModLoaderKind.Forge),
                    ModLoaderInstaller.DisplayName(ModLoaderKind.NeoForge),
                    ModLoaderInstaller.DisplayName(ModLoaderKind.OptiFine),
                    ModLoaderInstaller.DisplayName(ModLoaderKind.LiteLoader),
                    ModLoaderInstaller.DisplayName(ModLoaderKind.Cleanroom),
                    ModLoaderInstaller.DisplayName(ModLoaderKind.LegacyFabric),
                },
                SelectedIndex = 0,
                Height = 38,
            };
            var nameBox = new TextBox
            {
                Height = 38,
                PlaceholderText = L.T("Instances.Create.NameHint", "实例名称（留空自动生成）"),
            };
            nameBox.Classes.Add("field");
            var statusText = new TextBlock
            {
                FontSize = 11.5,
                Foreground = ThemeTokens.Brush("NekoMutedBrush"),
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            };
            var progressBar = new ProgressBar
            {
                Height = 6,
                Minimum = 0,
                Maximum = 100,
                IsVisible = false,
            };
            var installButton = new Button
            {
                Content = L.T("Instances.Create.Install", "安装实例"),
                Classes = { "primary", "dialog-action" },
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
            };

            var panel = new StackPanel { Spacing = 8, Width = 380 };
            panel.Children.Add(new TextBlock
            {
                Text = L.T("Instances.Create.Version", "Minecraft 版本"),
                Classes = { "field-label" },
            });
            panel.Children.Add(versionCombo);
            panel.Children.Add(new TextBlock
            {
                Text = L.T("Instances.Create.Loader", "加载器"),
                Classes = { "field-label" },
                Margin = new Thickness(0, 6, 0, 0),
            });
            panel.Children.Add(loaderCombo);

            // 选中 NeoForge 时给红字预警：它的下载源近期在大陆被拦截
            var neoForgeNotice = LoaderNotice.NeoForgeBlocked();
            neoForgeNotice.IsVisible = loaderCombo.SelectedIndex == NeoForgeLoaderIndex;
            neoForgeNotice.Margin = new Thickness(0, 2, 0, 0);
            panel.Children.Add(neoForgeNotice);
            loaderCombo.SelectionChanged += (_, _) =>
                neoForgeNotice.IsVisible = loaderCombo.SelectedIndex == NeoForgeLoaderIndex;

            panel.Children.Add(new TextBlock
            {
                Text = L.T("Instances.Create.Name", "实例名称"),
                Classes = { "field-label" },
                Margin = new Thickness(0, 6, 0, 0),
            });
            panel.Children.Add(nameBox);
            panel.Children.Add(installButton);
            panel.Children.Add(progressBar);
            panel.Children.Add(statusText);

            installButton.Click += async (_, _) =>
            {
                if (installButton.IsEnabled is false) return;
                installButton.IsEnabled = false;
                progressBar.IsVisible = true;
                DownloadTaskHandle? installTask = null;
                try
                {
                    string versionId = versionCombo.SelectedItem as string ?? candidates[0].Id;
                    int loaderIndex = Math.Max(0, loaderCombo.SelectedIndex);
                    ModLoaderKind loaderKind = loaderIndex switch
                    {
                        1 => ModLoaderKind.Fabric,
                        2 => ModLoaderKind.Quilt,
                        3 => ModLoaderKind.Forge,
                        4 => ModLoaderKind.NeoForge,
                        5 => ModLoaderKind.OptiFine,
                        6 => ModLoaderKind.LiteLoader,
                        7 => ModLoaderKind.Cleanroom,
                        8 => ModLoaderKind.LegacyFabric,
                        _ => ModLoaderKind.Vanilla,
                    };
                    string loaderName = ModLoaderInstaller.DisplayName(loaderKind);
                    string name = (nameBox.Text ?? string.Empty).Trim();
                    bool autoName = name.Length == 0;
                    if (autoName)
                    {
                        name = loaderKind == ModLoaderKind.Vanilla
                            ? versionId
                            : ModLoaderInstaller.DefaultInstanceName(loaderKind, versionId, string.Empty);
                    }

                    if (loaderKind == ModLoaderKind.Vanilla)
                    {
                        name = versionId;
                    }

                    MinecraftDownload.ValidateVersionId(name);
                    if (loaderKind != ModLoaderKind.Vanilla &&
                        string.Equals(name, versionId, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException(
                            L.T("Instances.Create.SameName", "实例名称不能与原版版本号相同"));
                    }

                    string instanceDirectory = Path.Combine(_gameDirectory, "versions", name);
                    if (loaderKind == ModLoaderKind.Vanilla && Directory.Exists(instanceDirectory))
                    {
                        throw new InvalidOperationException(
                            L.T("Instances.Create.Exists", "实例「{0}」已存在", name));
                    }

                    if (loaderKind == ModLoaderKind.Vanilla)
                    {
                        MinecraftVersion target = candidates.First(version => version.Id == versionId);
                        var download = new MinecraftDownload(_gameDirectory);
                        installTask = DownloadTaskService.Start(
                            $"Minecraft {versionId}",
                            L.T("Download.Version.Preparing", "准备下载"), canPause: true);
                        var installProgress = new Progress<MinecraftInstallProgress>(value =>
                        {
                            installTask.Report(value.Percentage,
                                string.IsNullOrWhiteSpace(value.Detail) ? value.StageName : $"{value.StageName} · {value.Detail}",
                                value.BytesPerSecond > 0 ? MofuCore.Tools.MemoryRead.FormatBytes((long)value.BytesPerSecond) + "/s" : null,
                                value.TotalBytes > 0
                                    ? $"{MofuCore.Tools.MemoryRead.FormatBytes(value.CompletedBytes)} / {MofuCore.Tools.MemoryRead.FormatBytes(value.TotalBytes)}"
                                    : null);
                            Dispatcher.UIThread.Post(() => progressBar.Value = value.Percentage);
                        });

                        await download.InstallAsync(target, installProgress, installTask.Token, installTask.Gate);
                        installTask.Complete();
                    }
                    else
                    {
                        statusText.Text = L.T("Instances.Create.InstallingLoader",
                            "正在准备 {0}…", loaderName);
                        IReadOnlyList<ModLoaderVersionInfo> loaderVersions = await ModLoaderInstaller
                            .GetVersionsAsync(loaderKind, versionId);
                        ModLoaderVersionInfo? loaderVersion = loaderVersions
                            .FirstOrDefault(version => version.IsStable) ?? loaderVersions.FirstOrDefault();
                        if (loaderVersion is null)
                        {
                            throw new InvalidOperationException(
                                L.T("Instances.Create.NoLoader", "没有找到适配 {0} 的 {1} 版本", versionId, loaderName));
                        }

                        if (autoName)
                        {
                            name = ModLoaderInstaller.DefaultInstanceName(
                                loaderKind, versionId, loaderVersion.LoaderVersion);
                        }

                        instanceDirectory = Path.Combine(_gameDirectory, "versions", name);
                        if (Directory.Exists(instanceDirectory))
                        {
                            throw new InvalidOperationException(
                                L.T("Instances.Create.Exists", "实例「{0}」已存在", name));
                        }

                        installTask = DownloadTaskService.Start(
                            $"Minecraft {versionId} · {ModLoaderInstaller.DisplayName(loaderKind)} {loaderVersion.LoaderVersion}",
                            L.T("Download.Version.Preparing", "准备下载"), canPause: true);
                        var installProgress = new Progress<ModLoaderInstallProgress>(value =>
                        {
                            installTask.Report(value.Percentage,
                                string.IsNullOrWhiteSpace(value.Detail) ? value.StageName : $"{value.StageName} · {value.Detail}",
                                value.BytesPerSecond > 0 ? MofuCore.Tools.MemoryRead.FormatBytes((long)value.BytesPerSecond) + "/s" : null,
                                value.TotalBytes > 0
                                    ? $"{MofuCore.Tools.MemoryRead.FormatBytes(value.CompletedBytes)} / {MofuCore.Tools.MemoryRead.FormatBytes(value.TotalBytes)}"
                                    : null);
                            Dispatcher.UIThread.Post(() => progressBar.Value = value.Percentage);
                        });

                        await ModLoaderInstaller.InstallAsync(
                            loaderVersion, _gameDirectory, name, installProgress, installTask.Token, installTask.Gate);
                        installTask.Complete();
                    }

                    statusText.Text = L.T("Instances.Create.Done", "安装完成");
                    RefreshInstanceList();
                    Shell.Toast(L.T("Instances.Create.Done", "安装完成"));
                }
                catch (OperationCanceledException)
                {
                    installTask?.MarkCancelled();
                    statusText.Text = L.T("Instances.Create.Cancelled", "已取消安装");
                }
                catch (Exception ex)
                {
                    installTask?.Fail(ex.Message);
                    statusText.Text = L.T("Instances.Create.Failed", "安装失败：{0}", ex.Message);
                }
                finally
                {
                    installButton.IsEnabled = true;
                    progressBar.IsVisible = false;
                }
            };

            Shell.Dialog(panel, L.T("Instances.Create.Title", "新建实例"), sender as Control);
        }
        catch (Exception ex)
        {
            Shell.Toast(L.T("Instances.Create.Failed", "安装失败：{0}", ex.Message));
        }
        finally
        {
            _installing = false;
        }
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(source, file);
            string destination = Path.Combine(target, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, true);
        }
    }

    /// <summary>恢复上次停留的详情标签（越界时回到第一个）。</summary>
    private void RestoreActiveTab()
    {
        int index = LocalSettings.Current.InstancesActiveTab;
        if (index <= 0 || index >= _tabPanels.Count) return;

        _activeTabIndex = index;
        for (var i = 0; i < _tabPanels.Count; i++)
        {
            _tabPanels[i].IsVisible = i == index;
            _tabPanels[i].ZIndex = 0;
            _tabPanels[i].IsHitTestVisible = true;
        }

        if (DetailTabs is not null) DetailTabs.SelectedIndex = index;
    }

    /// <summary>当前选中且仍存在于实例列表里的实例；删光实例后不再返回悬空引用。</summary>
    private InstanceInfo? CurrentContentInstance =>
        _current is { } current && _instances.Any(item => string.Equals(item.Id, current.Id, StringComparison.Ordinal))
            ? current
            : null;

    /// <summary>只为当前选中的实例重建 Replay / 资源包标签页，内容始终跟随选中实例。</summary>
    private void RefreshContentTab(int index)
    {
        if (index == ReplayTabIndex)
        {
            ReplayPanel.Content = ContentManagerPages.BuildReplayPage(CurrentContentInstance, _gameDirectory);
        }
        else if (index == PacksTabIndex)
        {
            PacksPanel.Content = ContentManagerPages.BuildPacksPage(CurrentContentInstance, _gameDirectory);
        }
    }

    private void OnDetailTabChanged(object? sender, SelectionChangedEventArgs e)
    {
        // 初始化期间事件先从 TabControl 自身 EndInit 抛出，命名字段尚未赋值，只能走 sender
        if (sender is not TabControl tabs) return;
        var next = tabs.SelectedIndex;
        if (next < 0 || next == _activeTabIndex || next >= _tabPanels.Count) return;

        int previous = _activeTabIndex;
        _activeTabIndex = next;
        if (next == ReplayTabIndex || next == PacksTabIndex) RefreshContentTab(next);

        // 记住停在哪个标签，下次打开实例页直接接着看。
        if (LocalSettings.Current.InstancesActiveTab != next)
        {
            LocalSettings.Current.InstancesActiveTab = next;
            LocalSettings.Save();
        }

        // 四个面板叠放在 DetailScroll 里同一个 Grid 格子：旧面板荡出、新面板荡入叠成交叉过渡。
        // 其余面板藏掉、ZIndex 归零，保证只有这两层参与叠放。
        for (var i = 0; i < _tabPanels.Count; i++)
        {
            if (i == previous) continue;
            _tabPanels[i].IsVisible = i == next;
            _tabPanels[i].ZIndex = 0;
            _tabPanels[i].IsHitTestVisible = true;
        }

        // 切换标签后回到顶部，避免上一个长页面的滚动位置带过来
        DetailScroll.Offset = default;
        UiAnimations.SwingSwap(_tabPanels[previous], _tabPanels[next], next >= previous ? 1 : -1);
    }

    /// <summary>
    /// 本页新增的说明文案统一在这里用 L.T(key, 中文默认) 写到控件上：
    /// 不新增 / 修改 Localization 资源文件，缺失键时回退到中文默认值。
    /// </summary>
    private void ApplyStaticText()
    {
        // 概览
        OverviewQuickTitle.Text = L.T("Instances.Overview.QuickTitle", "快捷操作");
        OverviewQuickHint.Text = L.T("Instances.Overview.QuickHint", "常用操作一键直达，无需在标签页之间来回切换。");
        OverviewQuickLaunchHint.Text = L.T("Instances.Overview.LaunchHint", "使用当前设置直接进入游戏");
        OverviewQuickLaunchSettingsHint.Text = L.T("Instances.Overview.LaunchSettingsHint", "调整内存、Java 与 JVM 参数");
        OverviewQuickContentHint.Text = L.T("Instances.Overview.ContentHint", "管理模组、资源包、光影与存档");
        OverviewQuickGameHint.Text = L.T("Instances.Overview.GameHint", "修改渲染距离、帧率等游戏选项");
        WorldsRecentHint.Text = L.T("Instances.Worlds.RecentHint", "快速进入世界或回退时间线；备份、导出等更多操作在「内容」标签页。");
        WorldsEmptyHint.Text = L.T("Instances.Worlds.Empty", "还没有世界存档，启动游戏创建一个新世界吧。");
        WorldsManageButtonText.Text = L.T("Instances.Worlds.ManageAll", "管理全部存档");

        // 启动设置
        LaunchJavaHint.Text = L.T("Instances.Launch.JavaHint", "留空时使用全局默认 Java；也可以填写当前实例专用的 java 可执行文件路径。");
        LaunchJvmHint.Text = L.T("Instances.Launch.JvmArgsHint", "多个参数用空格分隔；包含空格的参数请用英文引号包裹，追加在启动器默认参数之后。");
        LaunchJvmTuningHint.Text = L.T("Instances.Launch.JvmTuningHint", "由启动器自动补充一组经过验证的 GC 与性能参数。");
        LaunchWindowTitle.Text = L.T("Instances.Launch.WindowTitle", "游戏窗口");
        LaunchWindowHint.Text = L.T("Instances.Launch.WindowHint", "全屏启动时忽略窗口大小；窗口模式按选定分辨率打开游戏。");
        LaunchFooterHint.Text = L.T("Instances.Launch.FooterHint", "修改内存、Java 或窗口设置后，点击「保存设置」应用到当前实例。");

        // Java 设置
        JavaIntroText.Text = L.T("Instances.Java.Intro", "这里列出检测到的本机 Java 与已保存的运行时；点击「使用」会把它设为全局默认 Java。");

        // 内容页分段
        ModsSectionHint.Text = L.T("Instances.Content.ModsHint", "放入 mods 目录的模组会列在这里；右侧开关可启用或停用。");
        PacksSectionHint.Text = L.T("Instances.Content.PacksHint", "启用后会出现在游戏的资源包列表中；右侧开关可启用或停用。");
        ShadersSectionHint.Text = L.T("Instances.Content.ShadersHint", "光影包需要搭配 Iris 等光影加载器使用；右侧开关可启用或停用。");
        WorldsSectionHint.Text = L.T("Instances.Content.WorldsHint", "进入世界、回退时间线、备份、导出或导入存档都在这里。");
        ModsEmptyHint.Text = L.T("Instances.Content.NoMods", "这个实例还没有安装模组");
        PacksEmptyHint.Text = L.T("Instances.Content.NoPacks", "这个实例还没有资源包");
        ShadersEmptyHint.Text = L.T("Instances.Content.NoShaders", "这个实例还没有光影包");
        WorldsContentEmptyHint.Text = L.T("Instances.Content.NoWorlds", "还没有找到存档，启动游戏创建一个世界吧。");

        // 游戏设置
        GameIntroTitle.Text = L.T("Instances.Game.PanelTitle", "游戏内设置");
        GameIntroText.Text = L.T("Instances.Game.PanelHint", "这些选项会写入实例的 options.txt；版本隔离关闭时会写入游戏根目录。");
        GameWorldTitle.Text = L.T("Instances.Game.Card.World", "世界渲染");
        GameWorldHint.Text = L.T("Instances.Game.Card.WorldHint", "渲染距离与模拟距离决定客户端能看到、能计算多远的区块，越远越吃性能。");
        GameCameraTitle.Text = L.T("Instances.Game.Card.Camera", "视角与操作");
        GameCameraHint.Text = L.T("Instances.Game.Card.CameraHint", "视场角与鼠标灵敏度直接影响第一人称的操作手感。");
        GameInterfaceTitle.Text = L.T("Instances.Game.Card.Interface", "界面与性能");
        GameInterfaceHint.Text = L.T("Instances.Game.Card.InterfaceHint", "GUI 缩放改变界面大小；帧率上限设为无限制时由显卡与垂直同步决定。");
        GameFooterHint.Text = L.T("Instances.Game.FooterHint", "修改滑块或下拉选项后点击「保存到 options.txt」才会写入磁盘。");

        // 管理页
        ManageInfoTitle.Text = L.T("Instances.Manage.InfoTitle", "实例信息");
        ManageInfoHint.Text = L.T("Instances.Manage.InfoHint", "确认当前操作对象；路径为实例在磁盘上的实际位置。");
        ManageInfoNameLabel.Text = L.T("Instances.Manage.InfoName", "实例名称");
        ManageInfoVersionLabel.Text = L.T("Instances.Manage.InfoVersion", "版本与加载器");
        ManageInfoPathLabel.Text = L.T("Instances.Manage.InfoPath", "实例目录");
        ManageMaintainTitle.Text = L.T("Instances.Manage.MaintainTitle", "维护与更新");
        ManageMaintainHint.Text = L.T("Instances.Manage.MaintainHint", "更新 Minecraft 版本、重命名实例，或为 Fabric / Quilt 实例补充加载器 API。");
        ManageMigrationTitle.Text = L.T("Instances.Manage.MigrationTitle", "复制与迁移");
        ManageMigrationHint.Text = L.T("Instances.Manage.MigrationHint", "复制一份相同实例、打开实例所在目录，或打包成可分享的整合包。");
    }

    /// <summary>后台统计当前实例目录的磁盘占用并写入头部芯片；切换实例后旧请求的结果直接丢弃。</summary>
    private async Task UpdateDetailDiskChipAsync(InstanceInfo info)
    {
        int request = ++_detailDiskRequest;
        string id = info.Id;
        HeroChipDiskText.Text = L.T("Instances.Hero.DiskComputing", "占用 计算中…");
        long bytes;
        try
        {
            bytes = await Task.Run(() => GetDirectorySize(InstanceRoot(id)));
        }
        catch (Exception)
        {
            return;
        }

        if (request != _detailDiskRequest || !string.Equals(_current?.Id, id, StringComparison.OrdinalIgnoreCase)) return;
        HeroChipDiskText.Text = L.T("Instances.Hero.Disk", "占用 {0}", FormatSize(bytes));
    }

    /// <summary>切到指定详情标签（概览快捷入口 / 存档入口共用），复用正常的标签持久化与切换动画。</summary>
    private void SelectDetailTab(int index)
    {
        if (index < 0 || index >= _tabPanels.Count) return;
        if (DetailTabs.SelectedIndex == index)
        {
            RefreshContentTab(index);
            return;
        }

        DetailTabs.SelectedIndex = index;
    }

    private void OnOverviewOpenTabClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button button && int.TryParse(button.Tag?.ToString(), out int index))
        {
            SelectDetailTab(index);
        }
    }

    private void OnOpenWorldsFromOverviewClick(object? sender, RoutedEventArgs e)
    {
        ShowContentSection(3);
        SelectDetailTab(3);
    }

    private void OnContentSectionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button button && int.TryParse(button.Tag?.ToString(), out int index))
        {
            ShowContentSection(index);
        }
    }

    /// <summary>
    /// 内容页一次只展开一类内容（模组 / 资源包 / 光影包 / 存档）：
    /// 分段按钮的选中态与四个内容区的显隐在这里统一切换，列表数据仍由 LoadContentLists 填。
    /// </summary>
    private void ShowContentSection(int index)
    {
        if (index < 0 || index > 3) index = 0;
        _contentSection = index;
        Border[] panels = [ModsSectionPanel, PacksSectionPanel, ShadersSectionPanel, WorldsSectionPanel];
        Button[] tabs = [ModsSectionTab, PacksSectionTab, ShadersSectionTab, WorldsSectionTab];
        for (var i = 0; i < panels.Length; i++)
        {
            panels[i].IsVisible = i == index;
            tabs[i].Classes.Set("active", i == index);
        }
    }

    private void OnMemoryChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_loadingMemory) UpdateInstanceMemoryPreview();
    }

    private void LoadInstanceMemory(InstanceInfo info)
    {
        _loadingMemory = true;
        try
        {
            var global = YamlRead.LoadGlobalLaunchSettings();
            var config = YamlRead.LoadInstanceJavaConfig(InstanceRoot(info.Id));
            var memory = MemoryAllocation.Resolve(global, config, info.ModCount, info.Loader != "Vanilla");
            int manual = config.MaxMemoryMB > 0 ? MemoryAllocation.NormalizeMaximum(config.MaxMemoryMB) : global.MaximumMemoryMb;
            MemorySlider.Maximum = MemoryAllocation.SliderMaximum(memory.TotalMb, manual);
            MemorySlider.Value = manual;
            InstanceMemoryMode.SelectedIndex = config.AutomaticMemory == true ? 1
                : config.AutomaticMemory == false || config.MaxMemoryMB > 0 ? 2 : 0;

        }
        finally { _loadingMemory = false; }
        UpdateInstanceMemoryPreview();
    }

    private InstanceJavaConfig MemoryDraft()
    {
        return new InstanceJavaConfig
        {
            AutomaticMemory = InstanceMemoryMode.SelectedIndex switch { 1 => true, 2 => false, _ => null },
            MaxMemoryMB = InstanceMemoryMode.SelectedIndex == 2 ? (int)Math.Round(MemorySlider.Value) : 0,
        };
    }

    private void OnInstanceMemoryModeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_loadingMemory) UpdateInstanceMemoryPreview();
    }

    private void UpdateInstanceMemoryPreview()
    {
        if (_current is null || MemoryValueText is null || InstanceMemoryPreview is null || InstanceMemoryMode is null) return;
        MemorySlider.IsEnabled = InstanceMemoryMode.SelectedIndex == 2;
        var memory = MemoryAllocation.Resolve(YamlRead.LoadGlobalLaunchSettings(), MemoryDraft(),
            _current.ModCount, _current.Loader != "Vanilla");
        MemoryValueText.Text = $"{memory.MaximumMb} MiB · {memory.MaximumMb / 1024d:0.##} GiB";
        InstanceMemoryPreview.Text = MemoryPresentation.Describe(memory);
    }

    private static readonly (int Width, int Height)[] WindowSizes =
    [
        (854, 480), (1280, 720), (1600, 900), (1920, 1080),
    ];

    private static int WindowSizeIndexOf(int width, int height)
    {
        for (int index = 0; index < WindowSizes.Length; index++)
        {
            if (WindowSizes[index].Width == width && WindowSizes[index].Height == height)
            {
                return index;
            }
        }

        return 0;
    }

    private void OnResetLaunchSettingsClick(object? sender, RoutedEventArgs e)
    {
        GlobalLaunchSettings settings = YamlRead.LoadGlobalLaunchSettings();
        InstanceMemoryMode.SelectedIndex = 0;
        MemorySlider.Value = settings.MaximumMemoryMb;
        UpdateInstanceMemoryPreview();
        JavaPathBox.Text = string.Empty;
        JvmArgsBox.Text = CommandLineTokenizer.Join(["-XX:+UseG1GC", "-XX:+AlwaysPreTouch"]);
        WindowSizeCombo.SelectedIndex = 0;
        JvmTuningCombo.SelectedIndex = 0;
        FullscreenToggle.IsChecked = settings.LaunchFullscreen;
        Shell.Toast(L.T("Instances.Toast.LaunchReset", "已恢复默认启动设置"));
    }

    private void OnSaveLaunchSettingsClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (_current is null) return;
            GlobalLaunchSettings settings = YamlRead.LoadGlobalLaunchSettings();
            var config = YamlRead.LoadInstanceJavaConfig(InstanceRoot(_current.Id));
            var draft = MemoryDraft();
            config.AutomaticMemory = draft.AutomaticMemory;
            config.MaxMemoryMB = draft.MaxMemoryMB;
            config.MinMemoryMB = 0;

            if (!CommandLineTokenizer.TrySplit(JvmArgsBox.Text, out List<string> jvmArguments, out string? jvmError))
            {
                Shell.Toast(L.T("Instances.Toast.JvmArgsInvalid", "JVM 参数无法解析：{0}", jvmError ?? "引号不配对"));
                return;
            }

            config.AdditionalJvmArguments = jvmArguments;
            if (!YamlRead.SaveInstanceJavaConfig(InstanceRoot(_current.Id), config))
            {
                Shell.Toast(L.T("Memory.SaveFailed", "保存内存设置失败"));
                return;
            }
            int mb = MemoryAllocation.Resolve(settings, config, _current.ModCount, _current.Loader != "Vanilla").MaximumMb;

            settings.JavaExecutable = (JavaPathBox.Text ?? string.Empty).Trim();
            settings.AdditionalJvmArguments = jvmArguments;
            settings.LaunchFullscreen = FullscreenToggle.IsChecked == true;
            (int windowWidth, int windowHeight) = WindowSizes[Math.Clamp(WindowSizeCombo.SelectedIndex, 0, WindowSizes.Length - 1)];
            settings.WindowWidth = windowWidth;
            settings.WindowHeight = windowHeight;
            settings.JvmTuning = JvmTuningCombo.SelectedIndex switch
            {
                1 => MinecraftArgumentBuilder.TuningOff,
                2 => MinecraftArgumentBuilder.TuningAggressive,
                _ => MinecraftArgumentBuilder.TuningDefault,
            };

            if (!YamlRead.SaveGlobalLaunchSettings(settings))
            {
                Shell.Toast(L.T("Instances.Toast.LaunchSaveFailed", "保存启动设置失败"));
                return;
            }

            if (_current is not null)
            {
                _current = _current with
                {
                    MemoryMb = mb,
                    JavaPath = settings.JavaExecutable,
                };

            }

            Shell.Toast(L.T("Instances.Toast.LaunchSaved", "已保存 {0} 的启动设置 · 内存 {1} MB",
                _current?.Name ?? L.T("Instances.Current", "当前实例"), mb));
        }
        catch (Exception ex)
        {
            Shell.Toast(L.T("Instances.Toast.LaunchSaveFailed", "保存启动设置失败") + "：" + ex.Message);
        }
    }

    private async Task LoadJavaAsync()
    {
        CancelCts(ref _javaCts);
        _javaCts = new CancellationTokenSource();
        var token = _javaCts.Token;

        try
        {
            string gameDirectory = SafeGameDirectory();
            string? runtimeDirectory = gameDirectory.Length == 0
                ? null
                : Path.Combine(gameDirectory, "runtime");
            IReadOnlyList<JavaRuntime> runtimes = await Task.Run(() => JavaPathSearch.FindAllJavaAsync(runtimeDirectory, token), token);
            if (token.IsCancellationRequested) return;

            string defaultJava = SafeDefaultJava();
            List<InstalledJavaEntry> entries = runtimes
                .Select(runtime => new InstalledJavaEntry
                {
                    DisplayName = JavaDisplayName(runtime),
                    JavaPath = runtime.JavaPath,
                    Version = runtime.MajorVersion?.ToString(CultureInfo.InvariantCulture) ?? runtime.VersionString,
                    IsDefault = string.Equals(runtime.JavaPath, defaultJava, StringComparison.OrdinalIgnoreCase),
                })
                .ToList();

            foreach (JavaPathItem item in YamlRead.GetJavaPaths())
            {
                if (string.IsNullOrWhiteSpace(item.Path)
                    || entries.Any(entry => string.Equals(entry.JavaPath, item.Path, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                entries.Add(new InstalledJavaEntry
                {
                    DisplayName = L.T("Instances.Java.SavedJava", "已保存 · Java {0}", item.Version),
                    JavaPath = item.Path,
                    Version = item.Version,
                    IsDefault = string.Equals(item.Path, defaultJava, StringComparison.OrdinalIgnoreCase),
                    IsSavedOnly = true,
                });
            }

            Dispatcher.UIThread.Post(() =>
            {
                _installedJava = entries;
                InstalledJavaList.ItemsSource = entries;
                JavaListStatus.Text = entries.Count == 0
                    ? L.T("Instances.Java.NoRuntimes", "未检测到本机 Java 运行时，请先安装或手动添加。")
                    : L.T("Instances.Java.Detected", "已检测到 {0} 个 Java 运行时（默认 Java 会用于启动所有实例）", entries.Count);
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() => JavaListStatus.Text =
                L.T("Instances.Java.DetectFailed", "Java 检测失败：{0}", ex.Message));
        }
    }

    private static string JavaDisplayName(JavaRuntime runtime)
    {
        string version = runtime.VersionString.Length > 0
            ? runtime.VersionString
            : runtime.MajorVersion?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        return $"{runtime.VendorName} {version}".Trim();
    }

    private async void OnAddJavaClick(object? sender, RoutedEventArgs e)
    {
        if (_installing) return;
        _installing = true;
        try
        {
            var majorCombo = new ComboBox
            {
                ItemsSource = new List<string> { "8", "17", "21" },
                SelectedIndex = 2,
                Height = 34,
            };
            var statusText = new TextBlock
            {
                FontSize = 11.5,
                Foreground = ThemeTokens.Brush("NekoMutedBrush"),
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            };
            var progressBar = new ProgressBar
            {
                Height = 6,
                Minimum = 0,
                Maximum = 100,
                IsVisible = false,
            };
            var installButton = new Button
            {
                Content = L.T("Instances.Java.Download", "下载并启用"),
                Classes = { "primary", "dialog-action" },
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
            };

            var panel = new StackPanel { Spacing = 8, Width = 340 };
            panel.Children.Add(new TextBlock
            {
                Text = L.T("Instances.Java.AddTitle", "选择要安装的 Java 主版本"),
                Classes = { "field-label" },
            });
            panel.Children.Add(majorCombo);
            panel.Children.Add(installButton);
            panel.Children.Add(progressBar);
            panel.Children.Add(statusText);

            installButton.Click += async (_, _) =>
            {
                if (installButton.IsEnabled is false) return;
                installButton.IsEnabled = false;
                progressBar.IsVisible = true;
                DownloadTaskHandle? installTask = null;
                try
                {
                    if (!int.TryParse(majorCombo.SelectedItem as string, out int major)) major = 21;
                    installTask = DownloadTaskService.Start(
                        $"{L.T("Download.Java.Runtime", "Java 运行时")} {major}",
                        L.T("Download.Java.Preparing", "正在准备下载…"));
                    var progress = new Progress<JavaRuntimeInstallProgress>(value =>
                    {
                        installTask.Report(value.Percent, value.Phase);
                        Dispatcher.UIThread.Post(() =>
                        {
                            progressBar.Value = value.Percent;
                            statusText.Text = value.Phase;
                        });
                    });

                    InstalledJavaRuntime? runtime = await JavaDownload.InstallForMajorVersionAsync(
                        major, _gameDirectory, progress, installTask.Token);
                    if (runtime is null)
                    {
                        throw new InvalidOperationException(
                            L.T("Instances.Java.NoRuntime", "Mojang 没有提供 Java {0} 的运行时", major));
                    }

                    YamlRead.SaveJava(runtime.JavaExecutablePath, runtime.VersionName);
                    installTask.Complete();
                    await LoadJavaAsync();
                    if (JavaPathBox is not null) JavaPathBox.Text = runtime.JavaExecutablePath;
                    statusText.Text = L.T("Instances.Java.Installed", "已安装 Java {0}", runtime.VersionName);
                    Shell.Toast(L.T("Instances.Java.Installed", "已安装 Java {0}", runtime.VersionName));
                }
                catch (OperationCanceledException)
                {
                    installTask?.MarkCancelled();
                    statusText.Text = L.T("Instances.Create.Cancelled", "已取消安装");
                }
                catch (Exception ex)
                {
                    installTask?.Fail(ex.Message);
                    statusText.Text = ex.Message;
                }
                finally
                {
                    installButton.IsEnabled = true;
                    progressBar.IsVisible = false;
                }
            };

            Shell.Dialog(panel, L.T("Instances.Java.AddTitle", "选择要安装的 Java 主版本"), sender as Control);
        }
        finally
        {
            _installing = false;
        }
    }

    private void OnUseJavaClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string javaPath } || string.IsNullOrWhiteSpace(javaPath)) return;

        try
        {
            InstalledJavaEntry? entry = _installedJava.FirstOrDefault(item =>
                string.Equals(item.JavaPath, javaPath, StringComparison.OrdinalIgnoreCase));
            string version = string.IsNullOrWhiteSpace(entry?.Version) ? "unknown" : entry.Version;
            if (!YamlRead.SaveJava(javaPath, version))
            {
                Shell.Toast(L.T("Instances.Toast.SaveDefaultJavaFailed", "保存默认 Java 失败"));
                return;
            }

            if (JavaPathBox is not null) JavaPathBox.Text = javaPath;
            _ = LoadJavaAsync();
            Shell.Toast(L.T("Instances.Toast.SetDefaultJava", "已将 {0} 设为默认 Java",
                entry?.DisplayName ?? javaPath));
        }
        catch (Exception ex)
        {
            Shell.Toast(L.T("Instances.Toast.SetDefaultJavaFailed", "设置默认 Java 失败：{0}", ex.Message));
        }
    }

    private void OnDeleteJavaClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string javaPath } || string.IsNullOrWhiteSpace(javaPath)) return;

        try
        {
            bool removed = YamlRead.RemoveJava(javaPath);
            if (removed)
            {
                _ = LoadJavaAsync();
                Shell.Toast(L.T("Instances.Toast.JavaRemoved", "已从列表移除该 Java（不会删除磁盘上的文件）"));
            }
            else
            {
                Shell.Toast(L.T("Instances.Toast.JavaNotInList", "该 Java 不在已保存列表中"));
            }
        }
        catch (Exception ex)
        {
            Shell.Toast(L.T("Instances.Toast.JavaRemoveFailed", "移除 Java 失败：{0}", ex.Message));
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

    private static string SafeDefaultJava()
    {
        try
        {
            return YamlRead.JavaExecutable;
        }
        catch
        {
            return string.Empty;
        }
    }

    private void OnAddContentClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string group }) return;
        Shell.Toast(L.T("Instances.Toast.SearchContent", "在下载大厅搜索并安装{0}", L.T(group, group)));
        Shell.Go("download");
    }

    private void OnEnterWorldClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string name } || _current is null) return;
        string saves = ContentDirectoryFor(_current.Id, "saves");
        string target = Path.Combine(saves, name);
        try
        {
            if (!Directory.Exists(target))
            {
                Shell.Toast(L.T("Instances.Worlds.Missing", "世界目录不存在：{0}", target));
                return;
            }

            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
            Shell.Toast(L.T("Instances.Worlds.Opened", "已打开世界目录：{0}", name));
        }
        catch (Exception ex)
        {
            Shell.Toast(L.T("Instances.Worlds.OpenFailed", "打开世界目录失败：{0}", ex.Message));
        }
    }

    private static (string Name, string Directory)? ResolveWorldRow(object? dataContext)
    {
        return dataContext switch
        {
            ContentEntry entry when !string.IsNullOrWhiteSpace(entry.FilePath) => (entry.Name, entry.FilePath),
            WorldInfo world when !string.IsNullOrWhiteSpace(world.FilePath) => (world.Name, world.FilePath),
            _ => null,
        };
    }

    private void OnWorldRewindClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || ResolveWorldRow(button.DataContext) is not { } world) return;
        Shell.Dialog(RewindDialogContent.Build(world.Name, null, world.Directory), "Rewind", sender as Control);
    }

    private void OnWorldOpenClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || ResolveWorldRow(button.DataContext) is not { } world) return;
        try
        {
            if (!Directory.Exists(world.Directory))
            {
                Shell.Toast(L.T("Instances.Worlds.Missing", "世界目录不存在：{0}", world.Directory));
                return;
            }

            Process.Start(new ProcessStartInfo(world.Directory) { UseShellExecute = true });
            Shell.Toast(L.T("Instances.Worlds.Opened", "已打开世界目录：{0}", world.Name));
        }
        catch (Exception ex)
        {
            Shell.Toast(L.T("Instances.Worlds.OpenFailed", "打开世界目录失败：{0}", ex.Message));
        }
    }

    private void OnBackupWorldClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || ResolveWorldRow(button.DataContext) is not { } world) return;
        try
        {
            if (!Directory.Exists(world.Directory))
            {
                Shell.Toast(L.T("Instances.Worlds.Missing", "世界目录不存在：{0}", world.Directory));
                return;
            }

            string savesRoot = Path.GetDirectoryName(
                world.Directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))!;
            string stamp = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            string target = Path.Combine(savesRoot, $"{world.Name} copy {stamp}");
            for (int suffix = 2; Directory.Exists(target); suffix++)
            {
                target = Path.Combine(savesRoot, $"{world.Name} copy {stamp} ({suffix})");
            }

            CopyDirectoryRecursive(world.Directory, target);
            Shell.Toast(L.T("Instances.Worlds.Backup.Done", "已备份：{0}", Path.GetFileName(target)));
        }
        catch (Exception ex)
        {
            Shell.Toast(L.T("Instances.Worlds.Backup.Failed", "备份失败：{0}", ex.Message));
        }
    }

    private async void OnExportWorldClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || ResolveWorldRow(button.DataContext) is not { } world) return;
        TopLevel? topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null || !Directory.Exists(world.Directory)) return;
        try
        {
            Avalonia.Platform.Storage.IStorageFile? target =
                await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = L.T("Instances.Worlds.Export.Title", "导出存档为 ZIP"),
                SuggestedFileName = SanitizeFileName(world.Name),
                DefaultExtension = "zip",
                FileTypeChoices = [new FilePickerFileType("ZIP") { Patterns = ["*.zip"] }],
            });
            if (target is null) return;

            string zipPath = target.Path.LocalPath;
            if (File.Exists(zipPath)) File.Delete(zipPath);
            ZipFile.CreateFromDirectory(world.Directory, zipPath, CompressionLevel.Optimal,
                includeBaseDirectory: false);
            Shell.Toast(L.T("Instances.Worlds.Export.Done", "已导出：{0}", Path.GetFileName(zipPath)));
        }
        catch (Exception ex)
        {
            Shell.Toast(L.T("Instances.Worlds.Export.Failed", "导出失败：{0}", ex.Message));
        }
    }

    private async void OnImportWorldClick(object? sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        TopLevel? topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null) return;
        try
        {
            IReadOnlyList<IStorageFile> files = await topLevel.StorageProvider.OpenFilePickerAsync(
                new FilePickerOpenOptions
                {
                    AllowMultiple = false,
                    Title = L.T("Instances.Worlds.Import.Title", "选择要导入的存档 ZIP"),
                    FileTypeFilter = [new FilePickerFileType("ZIP") { Patterns = ["*.zip"] }],
                });
            if (files.Count == 0) return;

            string savesRoot = ContentDirectoryFor(_current.Id, "saves");
            string worldName = ImportWorldFromZip(files[0].Path.LocalPath, savesRoot);
            Shell.Toast(L.T("Instances.Worlds.Import.Done", "已导入存档：{0}", worldName));
            if (_current is not null) LoadContentLists(_current);
        }
        catch (Exception ex)
        {
            Shell.Toast(L.T("Instances.Worlds.Import.Failed", "导入存档失败：{0}", ex.Message));
        }
    }

    /// <summary>
    /// 从 zip 导入世界：兼容两种打包方式——level.dat 在压缩包根目录，
    /// 或整个世界在压缩包里唯一的子文件夹中。返回导入后的世界名。
    /// </summary>
    private string ImportWorldFromZip(string zipPath, string savesRoot)
    {
        string temporary = Path.Combine(Path.GetTempPath(), "mofumofu-import-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(temporary);
            ZipFile.ExtractToDirectory(zipPath, temporary, overwriteFiles: false);

            string worldRoot;
            string worldName;
            if (File.Exists(Path.Combine(temporary, "level.dat")))
            {
                worldRoot = temporary;
                worldName = Path.GetFileNameWithoutExtension(zipPath);
            }
            else
            {
                string? candidate = Directory.GetDirectories(temporary).FirstOrDefault(directory =>
                    File.Exists(Path.Combine(directory, "level.dat")));
                if (candidate is null)
                {
                    throw new InvalidOperationException(L.T("Instances.Worlds.Import.NoLevel",
                        "ZIP 里没有找到 level.dat（需要放在压缩包根目录或唯一子文件夹内）"));
                }

                worldRoot = candidate;
                worldName = Path.GetFileName(candidate);
            }

            Directory.CreateDirectory(savesRoot);
            worldName = SanitizeFileName(worldName);
            if (worldName.Length == 0) worldName = "world";

            string target = Path.Combine(savesRoot, worldName);
            for (int suffix = 2; Directory.Exists(target); suffix++)
            {
                target = Path.Combine(savesRoot, $"{worldName} ({suffix})");
            }

            CopyDirectoryRecursive(worldRoot, target);
            return Path.GetFileName(target);
        }
        finally
        {
            try
            {
                Directory.Delete(temporary, true);
            }
            catch
            {
            }
        }
    }

    private static void CopyDirectoryRecursive(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            string relative = file[(source.Length + 1)..];
            string destination = Path.Combine(target, relative);
            string? destinationDirectory = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(destinationDirectory))
            {
                Directory.CreateDirectory(destinationDirectory);
            }

            File.Copy(file, destination, overwrite: true);
        }
    }

    private static string SanitizeFileName(string name)
    {
        string cleaned = string.Concat(
            name.Select(character => Path.GetInvalidFileNameChars().Contains(character) ? '_' : character));
        return cleaned.Trim();
    }

    private void OnOptionSliderChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (RenderDistanceValue is null) return;

        if (ReferenceEquals(sender, RenderDistanceSlider))
        {
            RenderDistanceValue.Text = L.T("Instances.Game.Chunks", "{0} 区块",
                (int)Math.Round(RenderDistanceSlider.Value));
        }
        else if (ReferenceEquals(sender, SimulationDistanceSlider))
        {
            SimulationDistanceValue.Text = L.T("Instances.Game.Chunks", "{0} 区块",
                (int)Math.Round(SimulationDistanceSlider.Value));
        }
        else if (ReferenceEquals(sender, FovSlider))
        {
            FovValue.Text = $"{(int)Math.Round(FovSlider.Value)}°";
        }
        else if (ReferenceEquals(sender, SensitivitySlider))
        {
            SensitivityValue.Text = $"{(int)Math.Round(SensitivitySlider.Value)}%";
        }
    }

    private void OnResetGameSettingsClick(object? sender, RoutedEventArgs e)
    {
        RenderDistanceSlider.Value = 12;
        SimulationDistanceSlider.Value = 10;
        FovSlider.Value = 70;
        SensitivitySlider.Value = 50;
        GuiScaleCombo.SelectedIndex = 1;
        MaxFpsCombo.SelectedIndex = 1;

        if (_current is not null)
        {
            try
            {
                SaveOptions(_current);
            }
            catch (Exception ex)
            {
                Shell.Toast(L.T("Instances.Toast.GameSaveFailed", "保存 options.txt 失败：{0}", ex.Message));
                return;
            }
        }

        Shell.Toast(L.T("Instances.Toast.GameReset", "已还原 options.txt 默认值"));
    }

    private void OnSaveGameSettingsClick(object? sender, RoutedEventArgs e)
    {
        if (_current is null) return;

        try
        {
            SaveOptions(_current);
            Shell.Toast(L.T("Instances.Toast.GameSaved", "已保存 {0} 的 options.txt", _current.Name));
        }
        catch (Exception ex)
        {
            Shell.Toast(L.T("Instances.Toast.GameSaveFailed", "保存 options.txt 失败：{0}", ex.Message));
        }
    }

    private sealed record InstanceSnapshotEntry(string Id, string MinecraftVersion, DateTime CreatedAt);

    private List<InstanceSnapshotEntry> FindInstanceSnapshots(string instanceId)
    {
        var result = new List<InstanceSnapshotEntry>();
        string versionsRoot = Path.Combine(_gameDirectory, "versions");
        if (!Directory.Exists(versionsRoot)) return result;

        string prefix = instanceId + "-snapshot";
        string[] directories;
        try
        {
            directories = Directory.GetDirectories(versionsRoot);
        }
        catch (Exception)
        {
            return result;
        }

        foreach (string directory in directories)
        {
            string id = Path.GetFileName(directory);
            if (!id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            string suffix = id[prefix.Length..];
            if (suffix.Length == 0 || !char.IsDigit(suffix[0])) continue;

            string jsonPath = Path.Combine(directory, id + ".json");
            if (!File.Exists(jsonPath)) continue;

            string minecraftVersion = suffix;
            try
            {
                using System.Text.Json.JsonDocument document =
                    System.Text.Json.JsonDocument.Parse(File.ReadAllText(jsonPath));
                if (document.RootElement.TryGetProperty("inheritsFrom", out var inherits) &&
                    inherits.ValueKind == System.Text.Json.JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(inherits.GetString()))
                {
                    minecraftVersion = inherits.GetString()!.Trim();
                }
            }
            catch (Exception)
            {
            }

            DateTime createdAt;
            try
            {
                createdAt = Directory.GetCreationTime(directory);
            }
            catch (Exception)
            {
                createdAt = DateTime.MinValue;
            }

            result.Add(new InstanceSnapshotEntry(id, minecraftVersion, createdAt));
        }

        return result
            .OrderByDescending(entry => entry.CreatedAt)
            .ThenBy(entry => entry.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private bool BlockInstanceMutationWhileUpdating()
    {
        if (!_updating) return false;
        Shell.Toast(L.T("Instances.Update.Busy", "实例正在更新，请等待更新与备份流程完成"));
        return true;
    }

    /// <summary>
    /// 给 Fabric / Quilt / LegacyFabric 实例补装官方 API。API 是实例级内容，安装器只往该实例的
    /// mods 目录写入 jar，不改写版本清单；Fabric API 与 Quilt API 分开选择，避免装错配方/事件 API。
    /// </summary>
    private async void OnInstallAddonClick(object? sender, RoutedEventArgs e)
    {
        if (_current is null || _addonInstalling) return;
        InstanceInfo instance = _current;
        ModLoaderKind? addonKind = instance.Loader switch
        {
            "Fabric" => ModLoaderKind.FabricApi,
            "Quilt" => ModLoaderKind.QuiltApi,
            "LegacyFabric" => ModLoaderKind.LegacyFabricApi,
            _ => null,
        };
        if (addonKind is not { } kind)
        {
            Shell.Toast(L.T("Instances.Addon.Unsupported",
                "当前实例使用 {0}，没有可安装的加载器 API", instance.Loader));
            return;
        }
        if (LaunchController.Shared.State != LaunchUiState.Idle)
        {
            Shell.Toast(L.T("Instances.Addon.Running",
                "游戏正在运行或启动中，请先关闭游戏再安装 API"));
            return;
        }

        string minecraftVersion = string.IsNullOrWhiteSpace(instance.Version)
            ? instance.Id
            : instance.Version;
        string apiName = ModLoaderInstaller.DisplayName(kind);
        var loaderCombo = new ComboBox { Height = 38, IsEnabled = false };
        var statusText = new TextBlock
        {
            FontSize = 11.5,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
        };
        var progressBar = new ProgressBar
        {
            Height = 6,
            Minimum = 0,
            Maximum = 100,
            IsVisible = false,
        };
        var installButton = new Button
        {
            Content = L.T("Instances.Addon.Install", "安装 API"),
            Classes = { "primary", "dialog-action" },
            IsEnabled = false,
        };

        var panel = MofuDialog.Stack(width: 440, spacing: 12);
        var closeButton = MofuDialog.Cancel(
            L.T("Common.Cancel", "取消"), () => MofuDialog.Close(panel));
        panel.Children.Add(MofuDialog.Message(L.T("Instances.Update.Current",
            "当前实例：{0} · Minecraft {1} · {2}", instance.Name, instance.Version, instance.Loader)));
        panel.Children.Add(MofuDialog.Field(
            L.T("Instances.Update.LoaderVersion", "{0} 版本", apiName), loaderCombo));
        panel.Children.Add(MofuDialog.Footer(closeButton, installButton));
        panel.Children.Add(progressBar);
        panel.Children.Add(statusText);

        _addonInstalling = true;
        var cts = new CancellationTokenSource();
        DownloadTaskHandle? activeTask = null;
        List<ModLoaderVersionInfo> versions = [];
        panel.DetachedFromVisualTree += (_, _) =>
        {
            cts.Cancel();
            cts.Dispose();
            if (activeTask is not null) DownloadTaskService.TryCancel(activeTask.Id);
            _addonInstalling = false;
        };

        installButton.Click += async (_, _) =>
        {
            int selectedIndex = loaderCombo.SelectedIndex;
            if (selectedIndex < 0 || selectedIndex >= versions.Count)
            {
                statusText.Text = L.T("Instances.Addon.PickVersion", "请先选择要安装的 API 版本");
                return;
            }
            if (LaunchController.Shared.State != LaunchUiState.Idle)
            {
                statusText.Text = L.T("Instances.Addon.Running",
                    "游戏正在运行或启动中，请先关闭游戏再安装 API");
                return;
            }

            ModLoaderVersionInfo selected = versions[selectedIndex];
            installButton.IsEnabled = false;
            loaderCombo.IsEnabled = false;
            progressBar.IsVisible = true;
            progressBar.Value = 0;
            statusText.Text = L.T("Instances.Addon.Installing", "正在安装 {0}…", selected.DisplayName);
            activeTask = DownloadTaskService.Start(
                $"Minecraft {minecraftVersion} · {selected.DisplayName}",
                L.T("Download.Version.Preparing", "准备下载"), canPause: true);
            var installProgress = new Progress<ModLoaderInstallProgress>(value =>
            {
                activeTask?.Report(value.Percentage,
                    string.IsNullOrWhiteSpace(value.Detail) ? value.StageName : $"{value.StageName} · {value.Detail}",
                    value.BytesPerSecond > 0
                        ? MofuCore.Tools.MemoryRead.FormatBytes((long)value.BytesPerSecond) + "/s"
                        : null,
                    value.TotalBytes > 0
                        ? $"{MofuCore.Tools.MemoryRead.FormatBytes(value.CompletedBytes)} / {MofuCore.Tools.MemoryRead.FormatBytes(value.TotalBytes)}"
                        : null);
                Dispatcher.UIThread.Post(() => progressBar.Value = value.Percentage);
            });

            try
            {
                await ModLoaderInstaller.InstallAsync(
                    selected, _gameDirectory, instance.Id, installProgress, activeTask.Token, activeTask.Gate);
                activeTask.Complete();
                string done = L.T("Instances.Addon.Done",
                    "{0} 已安装到实例「{1}」", selected.DisplayName, instance.Name);
                statusText.Text = done;
                Shell.Toast(done);
                RefreshInstanceList();
            }
            catch (OperationCanceledException)
            {
                activeTask?.MarkCancelled();
                statusText.Text = L.T("Instances.Addon.Cancelled", "已取消安装");
            }
            catch (Exception ex)
            {
                activeTask?.Fail(ex.Message);
                statusText.Text = L.T("Instances.Addon.Failed", "安装失败：{0}", ex.Message);
            }
            finally
            {
                installButton.IsEnabled = true;
                loaderCombo.IsEnabled = true;
                progressBar.IsVisible = false;
            }
        };

        Shell.Dialog(panel, L.T("Instances.Addon.Title", "安装加载器 API"), sender as Control);
        statusText.Text = L.T("Instances.Addon.Loading", "正在获取可安装的 API 版本…");
        try
        {
            IReadOnlyList<ModLoaderVersionInfo> fetched = await ModLoaderInstaller.GetVersionsAsync(
                kind, minecraftVersion, cts.Token);
            if (cts.IsCancellationRequested) return;
            versions = fetched.ToList();
            loaderCombo.ItemsSource = versions.Select(version => version.DisplayName).ToList();
            int stable = versions.FindIndex(version => version.IsStable);
            loaderCombo.SelectedIndex = stable >= 0 ? stable : versions.Count > 0 ? 0 : -1;
            loaderCombo.IsEnabled = versions.Count > 0;
            if (versions.Count == 0)
            {
                statusText.Text = L.T("Instances.Addon.NoVersions",
                    "没有找到适配 Minecraft {0} 的 {1} 版本", minecraftVersion, apiName);
            }
            else
            {
                statusText.Text = string.Empty;
                installButton.IsEnabled = true;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (cts.IsCancellationRequested) return;
            statusText.Text = L.T("Instances.Addon.LoadFailed",
                "获取 API 版本失败：{0}", ex.Message);
        }
    }

    private async void OnUpdateInstanceClick(object? sender, RoutedEventArgs e)
    {
        if (_current is null || _updating || _updateDialogOpen) return;
        InstanceInfo instance = _current;
        string gameDirectory = _gameDirectory;

        if (LaunchController.Shared.State != LaunchUiState.Idle)
        {
            Shell.Toast(L.T("Instances.Update.Running", "游戏正在运行或启动中，请先关闭游戏再更新实例"));
            return;
        }

        ModLoaderKind? detectedLoader = instance.Loader switch
        {
            "Vanilla" => ModLoaderKind.Vanilla,
            "Fabric" => ModLoaderKind.Fabric,
            "Quilt" => ModLoaderKind.Quilt,
            "Forge" => ModLoaderKind.Forge,
            "NeoForge" => ModLoaderKind.NeoForge,
            "OptiFine" => ModLoaderKind.OptiFine,
            "LiteLoader" => ModLoaderKind.LiteLoader,
            "Cleanroom" => ModLoaderKind.Cleanroom,
            "LegacyFabric" => ModLoaderKind.LegacyFabric,
            _ => null,
        };
        if (detectedLoader is not { } loaderKind)
        {
            Shell.Toast(L.T("Instances.Update.Unsupported",
                "暂不支持更新使用 {0} 的实例，请新建实例后迁移内容", instance.Loader));
            return;
        }

        _updateDialogOpen = true;
        bool dialogShown = false;
        try
        {
            Shell.Toast(L.T("Instances.Update.LoadingVersions", "正在获取 Minecraft 版本清单…"));
            IReadOnlyList<MinecraftVersion> versions = await MinecraftDownload.GetVersionsAsync();
            List<MinecraftVersion> candidates = versions
                .Where(version => version.Type is "release" or "snapshot" or "old_beta" or "old_alpha")
                .Take(MaxVersionCandidates)
                .ToList();
            if (candidates.Count == 0)
            {
                Shell.Toast(L.T("Instances.Update.NoVersions", "没有获取到可更新的 Minecraft 版本"));
                return;
            }

            var timeline = new VersionTimeline { Height = 220 };
            var searchBox = MofuDialog.Input(
                null, L.T("Instances.Update.SearchVersion", "搜索 Minecraft 版本，例如 1.20"));

            static CheckBox FilterCheck(string text, bool isChecked) => new()
            {
                Content = text,
                IsChecked = isChecked,
                FontSize = 12,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            };

            var releaseCheck = FilterCheck(L.T("Download.Version.Type.Release", "正式版"), true);
            var snapshotCheck = FilterCheck(L.T("Download.Version.Type.Snapshot", "快照"), true);
            var oldCheck = FilterCheck(L.T("Download.Version.Type.Old", "远古"), false);
            var typeFilters = new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal,
                Spacing = 12,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 0, 0),
            };
            typeFilters.Children.Add(releaseCheck);
            typeFilters.Children.Add(snapshotCheck);
            typeFilters.Children.Add(oldCheck);

            var filterRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            filterRow.Children.Add(searchBox);
            Grid.SetColumn(typeFilters, 1);
            filterRow.Children.Add(typeFilters);

            var timelineBlock = new StackPanel { Spacing = 8 };
            timelineBlock.Children.Add(MofuDialog.Label(
                L.T("Instances.Update.Timeline", "版本时间轴")));
            timelineBlock.Children.Add(filterRow);
            timelineBlock.Children.Add(timeline);

            var loaderCombo = new ComboBox { Height = 38 };
            var loaderField = MofuDialog.Field(
                L.T("Instances.Update.LoaderVersion", "{0} 版本", ModLoaderInstaller.DisplayName(loaderKind)),
                loaderCombo);
            loaderField.IsVisible = loaderKind != ModLoaderKind.Vanilla;

            var statusText = new TextBlock
            {
                FontSize = 11.5,
                Foreground = ThemeTokens.Brush("NekoMutedBrush"),
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            };
            var progressBar = new ProgressBar
            {
                Height = 6,
                Minimum = 0,
                Maximum = 100,
                IsVisible = false,
            };
            var updateButton = new Button
            {
                Content = L.T("Instances.Update.Action", "备份并更新"),
                Classes = { "primary", "dialog-action" },
                IsEnabled = loaderKind == ModLoaderKind.Vanilla,
            };

            var panel = MofuDialog.Stack(width: 460, spacing: 12);
            var closeButton = MofuDialog.Cancel(
                L.T("Common.Cancel", "取消"), () => MofuDialog.Close(panel));
            panel.Children.Add(MofuDialog.Message(L.T("Instances.Update.Current",
                "当前实例：{0} · Minecraft {1} · {2}", instance.Name, instance.Version, instance.Loader)));
            panel.Children.Add(timelineBlock);
            panel.Children.Add(loaderField);
            if (loaderKind == ModLoaderKind.NeoForge)
            {
                panel.Children.Add(LoaderNotice.NeoForgeBlocked());
            }

            panel.Children.Add(MofuDialog.Footer(closeButton, updateButton));
            panel.Children.Add(progressBar);
            panel.Children.Add(statusText);

            List<InstanceSnapshotEntry> snapshots = FindInstanceSnapshots(instance.Id);
            MinecraftVersion? selectedTarget = candidates.FirstOrDefault(version => version.IsLatestRelease)
                                               ?? candidates[0];
            var nodes = new List<VersionTimelineNode>();
            var currentNode = new VersionTimelineNode
            {
                Title = "Minecraft " + instance.Version,
                Subtitle = instance.Loader + " · " + L.T("Instances.Update.InUse", "当前正在使用"),
                Badge = L.T("Instances.Update.CurrentBadge", "当前"),
                BadgeTone = "NekoAccent",
                IsCurrent = true,
                IsSelectable = false,
            };

            void RebuildTimeline()
            {
                nodes.Clear();
                foreach (InstanceSnapshotEntry snapshot in snapshots)
                {
                    nodes.Add(new VersionTimelineNode
                    {
                        Title = "Minecraft " + snapshot.MinecraftVersion,
                        Subtitle = L.T("Instances.Update.SnapshotMeta", "原版本快照 · {0}",
                            snapshot.CreatedAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)),
                        Badge = L.T("Instances.Update.SnapshotBadge", "快照"),
                        BadgeTone = "NekoMuted",
                        IsSelectable = false,
                        Tag = snapshot,
                    });
                }

                nodes.Add(currentNode);

                string filter = (searchBox.Text ?? string.Empty).Trim();
                bool showRelease = releaseCheck.IsChecked == true;
                bool showSnapshot = snapshotCheck.IsChecked == true;
                bool showOld = oldCheck.IsChecked == true;
                string? lastYear = null;
                foreach (MinecraftVersion version in candidates)
                {
                    bool visible = version.Type switch
                    {
                        "release" => showRelease,
                        "snapshot" => showSnapshot,
                        "old_beta" or "old_alpha" => showOld,
                        _ => true,
                    };
                    if (!visible) continue;
                    if (filter.Length > 0 &&
                        version.Id.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        continue;
                    }

                    string year = version.ReleaseTime.Year.ToString(CultureInfo.InvariantCulture);
                    string group = string.Equals(year, lastYear, StringComparison.Ordinal)
                        ? string.Empty
                        : L.T("Instances.Update.YearLabel", "{0} 年", year);
                    lastYear = year;

                    nodes.Add(new VersionTimelineNode
                    {
                        Title = "Minecraft " + version.Id,
                        Subtitle = (version.Type switch
                                       {
                                           "release" => L.T("Instances.Update.ReleaseType", "正式版"),
                                           "snapshot" => L.T("Instances.Update.SnapshotType", "快照版"),
                                           _ => L.T("Instances.Update.OldType", "远古版"),
                                       })
                                   + " · " + version.ReleaseTime.ToString(
                                       "yyyy-MM-dd", CultureInfo.InvariantCulture),
                        Badge = version.IsLatestRelease
                            ? L.T("Instances.Update.LatestBadge", "最新")
                            : string.Empty,
                        BadgeTone = "NekoSuccess",
                        GroupLabel = group,
                        Tag = version,
                    });
                }

                VersionTimelineNode? selectedNode = nodes.FirstOrDefault(node =>
                    node.Tag is MinecraftVersion version && ReferenceEquals(version, selectedTarget));
                timeline.SetNodes(nodes, selectedNode);
                timeline.ScrollToSelected();
            }

            List<ModLoaderVersionInfo> loaderVersions = [];
            CancellationTokenSource? loaderCts = null;
            DownloadTaskHandle? activeUpdateTask = null;
            int loaderRevision = 0;
            bool loadingLoader = false;

            async Task LoadLoaderVersionsAsync()
            {
                int revision = ++loaderRevision;
                loaderCts?.Cancel();
                loaderCts = new CancellationTokenSource();
                CancellationToken token = loaderCts.Token;
                if (loaderKind == ModLoaderKind.Vanilla) return;

                string minecraftVersion = selectedTarget?.Id ?? string.Empty;
                if (string.IsNullOrWhiteSpace(minecraftVersion)) return;

                loadingLoader = true;
                updateButton.IsEnabled = false;
                loaderCombo.IsEnabled = false;
                loaderCombo.ItemsSource = null;
                statusText.Text = L.T("Instances.Update.LoadingLoader",
                    "正在获取适配所选版本的 {0}…", ModLoaderInstaller.DisplayName(loaderKind));
                try
                {
                    IReadOnlyList<ModLoaderVersionInfo> fetched = await ModLoaderInstaller
                        .GetVersionsAsync(loaderKind, minecraftVersion, token);
                    if (revision != loaderRevision || token.IsCancellationRequested) return;

                    loaderVersions = fetched.ToList();
                    loaderCombo.ItemsSource = loaderVersions
                        .Select(version => version.DisplayName)
                        .ToList();
                    int stable = loaderVersions.FindIndex(version => version.IsStable);
                    loaderCombo.SelectedIndex = stable >= 0 ? stable : loaderVersions.Count > 0 ? 0 : -1;
                    statusText.Text = loaderVersions.Count == 0
                        ? L.T("Instances.Update.NoLoader", "没有找到兼容的 {0} 版本，请换一个 Minecraft 版本",
                            ModLoaderInstaller.DisplayName(loaderKind))
                        : L.T("Instances.Update.Ready", "已就绪，默认选择最新稳定加载器；开始更新前会再次确认运行状态");
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    if (revision != loaderRevision) return;
                    loaderVersions = [];
                    statusText.Text = L.T("Instances.Update.LoaderFailed", "获取加载器版本失败：{0}", ex.Message);
                }
                finally
                {
                    if (revision == loaderRevision)
                    {
                        loadingLoader = false;
                        loaderCombo.IsEnabled = true;
                        updateButton.IsEnabled = selectedTarget is not null && loaderVersions.Count > 0;
                    }
                }
            }

            void SelectTarget(MinecraftVersion version)
            {
                selectedTarget = version;
                _ = LoadLoaderVersionsAsync();
            }

            searchBox.TextChanged += (_, _) => RebuildTimeline();
            releaseCheck.IsCheckedChanged += (_, _) => RebuildTimeline();
            snapshotCheck.IsCheckedChanged += (_, _) => RebuildTimeline();
            oldCheck.IsCheckedChanged += (_, _) => RebuildTimeline();
            timeline.NodeSelected += (_, node) =>
            {
                if (node.Tag is MinecraftVersion version) SelectTarget(version);
            };

            RebuildTimeline();
            panel.DetachedFromVisualTree += (_, _) =>
            {
                _updateDialogOpen = false;
                loaderCts?.Cancel();
                if (_updating && activeUpdateTask is not null)
                {
                    DownloadTaskService.TryCancel(activeUpdateTask.Id);
                }
            };

            updateButton.Click += async (_, _) =>
            {
                if (_updating || loadingLoader || selectedTarget is null) return;
                if (LaunchController.Shared.State != LaunchUiState.Idle)
                {
                    statusText.Text = L.T("Instances.Update.Running",
                        "游戏正在运行或启动中，请先关闭游戏再更新实例");
                    return;
                }

                MinecraftVersion target = selectedTarget;
                ModLoaderVersionInfo? selectedLoader = loaderKind == ModLoaderKind.Vanilla
                    ? null
                    : loaderCombo.SelectedIndex >= 0 && loaderCombo.SelectedIndex < loaderVersions.Count
                        ? loaderVersions[loaderCombo.SelectedIndex]
                        : null;
                if (loaderKind != ModLoaderKind.Vanilla && selectedLoader is null)
                {
                    statusText.Text = L.T("Instances.Update.NoLoader", "没有找到兼容的 {0} 版本，请换一个 Minecraft 版本",
                        ModLoaderInstaller.DisplayName(loaderKind));
                    return;
                }

                _updating = true;
                updateButton.IsEnabled = false;
                closeButton.IsEnabled = false;
                timeline.IsEnabled = false;
                loaderCombo.IsEnabled = false;
                progressBar.IsVisible = true;
                DownloadTaskHandle? updateTask = null;
                try
                {
                    updateTask = DownloadTaskService.Start(
                        L.T("Instances.Update.TaskTitle", "更新实例 {0}", instance.Name),
                        L.T("Instances.Update.Preparing", "准备备份并更新到 Minecraft {0}", target.Id));
                    activeUpdateTask = updateTask;
                    var updateProgress = new Progress<InstanceUpdateProgress>(value =>
                    {
                        string detail = string.IsNullOrWhiteSpace(value.Detail)
                            ? value.StageName
                            : $"{value.StageName} · {value.Detail}";
                        updateTask!.Report(value.Percentage, detail,
                            value.BytesPerSecond > 0
                                ? MofuCore.Tools.MemoryRead.FormatBytes((long)value.BytesPerSecond) + "/s"
                                : null,
                            value.TotalBytes > 0
                                ? $"{MofuCore.Tools.MemoryRead.FormatBytes(value.CompletedBytes)} / {MofuCore.Tools.MemoryRead.FormatBytes(value.TotalBytes)}"
                                : null);
                        Dispatcher.UIThread.Post(() =>
                        {
                            progressBar.Value = value.Percentage;
                            statusText.Text = detail;
                        });
                    });

                    InstanceUpdateResult result = await new InstanceUpdate(gameDirectory).UpdateAsync(
                        instance.Id, target, selectedLoader, updateProgress, updateTask.Token);
                    updateTask.Complete();
                    if (string.Equals(_gameDirectory, gameDirectory, StringComparison.OrdinalIgnoreCase))
                    {
                        RefreshInstanceList(result.InstanceId);
                        GameState.SetVersion(result.InstanceId);
                    }
                    LaunchBarRefresh.Request();
                    statusText.Text = L.T("Instances.Update.DoneBackup",
                        "更新完成。原版本已保留为快照：{0}", result.SnapshotInstanceId);
                    Shell.Toast(L.T("Instances.Update.Done",
                        "实例「{0}」已更新到 Minecraft {1}，原版本已保留为 {2}",
                        instance.Name, target.Id, result.SnapshotInstanceId));
                }
                catch (OperationCanceledException) when (updateTask?.Token.IsCancellationRequested == true)
                {
                    updateTask.MarkCancelled();
                    statusText.Text = L.T("Instances.Update.Cancelled", "已取消更新，原实例已恢复");
                }
                catch (Exception ex)
                {
                    updateTask?.Fail(ex.Message);
                    statusText.Text = L.T("Instances.Update.Failed", "更新失败：{0}", ex.Message);
                    Shell.Toast(statusText.Text);
                }
                finally
                {
                    activeUpdateTask = null;
                    _updating = false;
                    closeButton.IsEnabled = true;
                    timeline.IsEnabled = true;
                    loaderCombo.IsEnabled = loaderKind != ModLoaderKind.Vanilla;
                    updateButton.IsEnabled = selectedTarget is not null &&
                                             (loaderKind == ModLoaderKind.Vanilla ||
                                              loaderCombo.SelectedIndex >= 0);
                }
            };

            Shell.Dialog(panel, L.T("Instances.Update.Title", "更新实例"), sender as Control);
            dialogShown = true;
            _ = LoadLoaderVersionsAsync();
        }
        catch (Exception ex)
        {
            Shell.Toast(L.T("Instances.Update.Failed", "更新失败：{0}", ex.Message));
        }
        finally
        {
            if (!dialogShown) _updateDialogOpen = false;
        }
    }

    private void OnOpenFolderClick(object? sender, RoutedEventArgs e)
    {
        if (_current is null) return;

        try
        {
            string directory = InstanceRoot(_current.Id);
            Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
            Shell.Toast(L.T("Instances.Toast.OpenInstanceDir", "打开实例目录 {0}", directory));
        }
        catch (Exception ex)
        {
            Shell.Toast(L.T("Instances.Toast.OpenInstanceDirFailed", "打开实例目录失败：{0}", ex.Message));
        }
    }

    private void OnRenameInstanceClick(object? sender, RoutedEventArgs e)
    {
        if (BlockInstanceMutationWhileUpdating()) return;
        if (_current is null) return;

        var nameBox = MofuDialog.Input(_current.Id);
        var statusText = new TextBlock
        {
            FontSize = 11.5,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
        };

        var panel = MofuDialog.Stack(width: 340);
        panel.Children.Add(MofuDialog.Field(L.T("Instances.Manage.NewName", "新的实例名称"), nameBox));
        panel.Children.Add(statusText);

        var cancel = MofuDialog.Cancel(L.T("Common.Cancel", "取消"), () => MofuDialog.Close(panel));
        var confirm = MofuDialog.Primary(L.T("Instances.Manage.Rename", "重命名实例"), () =>
        {
            if (_current is null) return;
            try
            {
                string newName = (nameBox.Text ?? string.Empty).Trim();
                if (newName.Length == 0 || newName == _current.Id) return;
                string currentDirectory = Path.Combine(_gameDirectory, "versions", _current.Id);
                string targetDirectory = Path.Combine(_gameDirectory, "versions", newName);
                if (!Directory.Exists(currentDirectory))
                {
                    throw new DirectoryNotFoundException(currentDirectory);
                }
                if (Directory.Exists(targetDirectory))
                {
                    throw new InvalidOperationException(
                        L.T("Instances.Create.Exists", "实例「{0}」已存在", newName));
                }

                Directory.Move(currentDirectory, targetDirectory);
                string oldJson = Path.Combine(targetDirectory, _current.Id + ".json");
                string newJson = Path.Combine(targetDirectory, newName + ".json");
                if (File.Exists(oldJson)) File.Move(oldJson, newJson);
                MofuDialog.Close(panel);
                RefreshInstanceList(newName);
                Shell.Toast(L.T("Instances.Toast.Rename", "重命名实例「{0}」", newName));
            }
            catch (Exception ex)
            {
                statusText.Text = ex.Message;
            }
        });

        panel.Children.Add(MofuDialog.Footer(cancel, confirm));

        Shell.Dialog(panel, L.T("Instances.Manage.Rename", "重命名实例"), sender as Control);
    }

    private void OnDuplicateInstanceClick(object? sender, RoutedEventArgs e)
    {
        if (BlockInstanceMutationWhileUpdating()) return;
        if (_current is null) return;

        var nameBox = MofuDialog.Input(_current.Id + "-copy");
        var statusText = new TextBlock
        {
            FontSize = 11.5,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
        };

        var panel = MofuDialog.Stack(width: 340);
        panel.Children.Add(MofuDialog.Field(L.T("Instances.Manage.NewName", "新的实例名称"), nameBox));
        panel.Children.Add(statusText);

        var cancel = MofuDialog.Cancel(L.T("Common.Cancel", "取消"), () => MofuDialog.Close(panel));
        var confirm = MofuDialog.Primary(L.T("Instances.Manage.Duplicate", "复制实例"), () =>
        {
            if (_current is null) return;
            try
            {
                string newName = (nameBox.Text ?? string.Empty).Trim();
                if (newName.Length == 0) return;
                string source = Path.Combine(_gameDirectory, "versions", _current.Id);
                string target = Path.Combine(_gameDirectory, "versions", newName);
                if (!Directory.Exists(source)) throw new DirectoryNotFoundException(source);
                if (Directory.Exists(target))
                {
                    throw new InvalidOperationException(
                        L.T("Instances.Create.Exists", "实例「{0}」已存在", newName));
                }

                CopyDirectory(source, target);
                string sourceJson = Path.Combine(target, _current.Id + ".json");
                string targetJson = Path.Combine(target, newName + ".json");
                if (File.Exists(sourceJson)) File.Move(sourceJson, targetJson);
                MofuDialog.Close(panel);
                RefreshInstanceList(newName);
                Shell.Toast(L.T("Instances.Toast.Duplicate", "已复制实例「{0}」", newName));
            }
            catch (Exception ex)
            {
                statusText.Text = ex.Message;
            }
        });

        panel.Children.Add(MofuDialog.Footer(cancel, confirm));

        Shell.Dialog(panel, L.T("Instances.Manage.Duplicate", "复制实例"), sender as Control);
    }

    private void OnExportModpackClick(object? sender, RoutedEventArgs e)
    {
        Shell.GoTool("modpack");
    }

    private void OnDeleteInstanceClick(object? sender, RoutedEventArgs e)
    {
        if (BlockInstanceMutationWhileUpdating()) return;
        if (_current is null) return;

        InstanceInfo target = _current;
        var statusText = new TextBlock
        {
            FontSize = 11.5,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
        };

        var panel = MofuDialog.Stack();
        panel.Children.Add(MofuDialog.Notice(L.T("Instances.Manage.DangerHint",
            "删除实例会移除 mods、config 与存档目录，此操作不可撤销。")));
        panel.Children.Add(statusText);

        var cancel = MofuDialog.Cancel(L.T("Common.Cancel", "取消"), () => MofuDialog.Close(panel));
        var confirm = MofuDialog.Danger(L.T("Instances.Manage.Delete", "删除实例"), () =>
        {
            try
            {
                string directory = Path.Combine(_gameDirectory, "versions", target.Id);
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, true);
                }

                MofuDialog.Close(panel);
                RefreshInstanceList();
                Shell.Toast(L.T("Instances.Toast.Deleted", "已删除实例「{0}」", target.Name));
            }
            catch (Exception ex)
            {
                statusText.Text = ex.Message;
            }
        });

        panel.Children.Add(MofuDialog.Footer(cancel, confirm));

        Shell.Dialog(panel, L.T("Instances.Manage.Delete", "删除实例"), sender as Control);
    }

    private static readonly TimeSpan DetailSwitchDuration = TimeSpan.FromMilliseconds(340);
    private static readonly TimeSpan ListRefreshDuration = TimeSpan.FromMilliseconds(160);

    private void AnimateDetailSwitch(int direction)
    {
        ResetMotion(DetailPanel);
        if (!UiAnimations.Enabled) return;

        DetailPanel.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = DetailSwitchDuration,
                Easing = new CubicEaseOut(),
            },
            new TransformOperationsTransition
            {
                Property = Visual.RenderTransformProperty,
                Duration = DetailSwitchDuration,
                Easing = new CubicEaseOut(),
            },
        };

        var offset = (direction >= 0 ? 30 : -30).ToString(CultureInfo.InvariantCulture);
        DetailPanel.Opacity = 0;
        DetailPanel.RenderTransform = TransformOperations.Parse($"translateX({offset}px) scale(0.985)");
        Dispatcher.UIThread.Post(() =>
        {
            DetailPanel.Opacity = 1;
            DetailPanel.RenderTransform = TransformOperations.Parse("translateX(0px) scale(1)");
        }, DispatcherPriority.Render);
    }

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
        };
        target.Opacity = 0;
        Dispatcher.UIThread.Post(() => target.Opacity = 1, DispatcherPriority.Render);
    }

    private static void ResetMotion(Control? target)
    {
        if (target is null) return;
        target.Opacity = 1;
        target.RenderTransform = TransformOperations.Parse("translateX(0px) scale(1)");
    }
}
