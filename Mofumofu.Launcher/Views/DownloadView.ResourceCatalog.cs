using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using MofuCore.Download;
using MofuCore.Download.CurseForge;
using MofuCore.Download.Modrinth;
using MofuCore.Tools;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

// 资源列表：游戏版本 / 加载器 / 排序 / 来源筛选，加载 / 空态 / 离线态，筛选记忆。
public partial class DownloadView
{
    private sealed class ResourceFilterOption
    {
        public string Key { get; init; } = string.Empty;
        public string Label { get; init; } = string.Empty;
        public override string ToString() => Label;
    }

    private static readonly string[] FallbackGameVersions =
    [
        "1.21.8", "1.21.7", "1.21.6", "1.21.5", "1.21.4", "1.21.3", "1.21.2", "1.21.1", "1.21",
        "1.20.6", "1.20.5", "1.20.4", "1.20.2", "1.20.1", "1.20",
        "1.19.4", "1.19.2", "1.18.2", "1.16.5", "1.12.2", "1.8.9", "1.7.10",
    ];

    private void EnsureResourceTabCore(string type)
    {
        if (_resourceTabs.ContainsKey(type)) return;
        var (host, suffix) = type switch
        {
            "mod" => (ModPanel, "Mod"),
            "modpack" => (ModpackPanel, "Modpack"),
            "shader" => (ShaderPanel, "Shader"),
            "resourcepack" => (ResourcePackPanel, "ResourcePack"),
            _ => ((Grid?)null, ""),
        };
        if (host is null) return;
        var template = (Avalonia.Controls.Templates.IControlTemplate)Resources["ResourcePanelTemplate"]!;
        var built = template.Build(this)!;
        var root = built.Result!;
        NameScope.SetNameScope(root, built.NameScope);
        var tab = new ResourceTab(root);
        _resourceTabs.Add(type, tab);
        tab.Search.Bind(TextBox.PlaceholderTextProperty, tab.Search.GetResourceObservable("L.Download.Resource.Search" + suffix));

        // 新 UI 文案走 L.T（不改 Localization/*.json）。
        tab.SourceFilterLabel.Text = L.T("Download.Resource.Filter.Source", "来源");
        tab.GameVersionFilterLabel.Text = L.T("Download.Resource.Filter.GameVersion", "游戏版本");
        tab.LoaderFilterLabel.Text = L.T("Download.Resource.Filter.Loader", "加载器");
        tab.SortFilterLabel.Text = L.T("Download.Resource.Filter.Sort", "排序");
        tab.ResetButton.Content = L.T("Download.Resource.Filter.Reset", "重置筛选");
        tab.EmptyResetButton.Content = L.T("Download.Resource.Empty.Reset", "清除筛选");
        tab.RetryButton.Content = L.T("Download.Resource.Retry", "重试");
        tab.LoadingStateText.Text = L.T("Download.Resource.Loading", "正在加载列表…");
        tab.OfflineStateHint.Text = L.T("Download.Resource.OfflineHint", "请检查网络连接，或稍后重试。");
        tab.ResetButton.Tag = type;
        tab.EmptyResetButton.Tag = type;
        tab.RetryButton.Tag = type;
        tab.ResetButton.IsVisible = false;

        tab.SourceFilter.ItemsSource = BuildSourceFilterOptions(type);
        tab.SourceFilter.SelectedIndex = 0;
        tab.SourceFilterGroup.IsVisible = tab.SourceFilter.ItemCount > 1;

        tab.GameVersionFilter.ItemsSource = BuildGameVersionFilterOptions();
        tab.GameVersionFilter.SelectedIndex = 0;

        tab.LoaderFilter.ItemsSource = BuildLoaderFilterOptions(type);
        tab.LoaderFilter.SelectedIndex = 0;
        tab.LoaderFilterGroup.IsVisible = tab.LoaderFilter.ItemCount > 1;

        tab.SortFilter.ItemsSource = BuildSortFilterOptions();
        tab.SortFilter.SelectedIndex = 1;
        tab.SortIndex = "downloads";

        tab.Search.TextChanged += (_, _) =>
        {
            if (tab.Suppress) return;
            OnResourceQueryChanged(type, tab);
        };
        tab.SourceFilter.SelectionChanged += (_, _) =>
        {
            if (tab.Suppress || tab.SourceFilter.SelectedItem is not ResourceFilterOption option) return;
            bool sourceChanged = !string.Equals(tab.Source, option.Key, StringComparison.OrdinalIgnoreCase);
            tab.Source = option.Key;
            if (sourceChanged) ResetResourceListForSourceSwitch(tab);
            TriggerResourceFilterSearch(type, tab);
        };
        tab.GameVersionFilter.SelectionChanged += (_, _) =>
        {
            if (tab.Suppress || tab.GameVersionFilter.SelectedItem is not ResourceFilterOption option) return;
            tab.GameVersion = option.Key;
            TriggerResourceFilterSearch(type, tab);
        };
        tab.LoaderFilter.SelectionChanged += (_, _) =>
        {
            if (tab.Suppress || tab.LoaderFilter.SelectedItem is not ResourceFilterOption option) return;
            tab.Loader = option.Key;
            TriggerResourceFilterSearch(type, tab);
        };
        tab.SortFilter.SelectionChanged += (_, _) =>
        {
            if (tab.Suppress || tab.SortFilter.SelectedItem is not ResourceFilterOption option) return;
            tab.SortIndex = option.Key;
            tab.SortUserPicked = true;
            TriggerResourceFilterSearch(type, tab);
        };
        tab.Pager.PageChanged += page =>
        {
            if (_active && !tab.Suppress) _ = SearchResourcesAsync(type, false, page);
            else tab.PendingPage = page;
        };
        tab.Hint.Text = L.T("Download.Resource.Loading", "正在加载列表…");
        tab.Hint.IsVisible = true;
        host.Children.Add(root);
        if (_active) GlassEffects.ApplyToPage(root);
    }

    private static List<ResourceFilterOption> BuildSourceFilterOptions(string type)
    {
        // 只有配置了 CurseForge API Key 才提供第二个来源；未配置时保持 Modrinth-only，来源选择组按 ItemCount 自动隐藏。
        List<ResourceFilterOption> options = [new ResourceFilterOption { Key = ResourceDetailRequest.ModrinthSource, Label = "Modrinth" }];
        if (CurseForgeCatalog.IsConfigured(LocalSettings.Current.CurseForgeApiKey))
        {
            options.Add(new ResourceFilterOption { Key = ResourceDetailRequest.CurseForgeSource, Label = "CurseForge" });
        }
        return options;
    }

    private List<ResourceFilterOption> BuildGameVersionFilterOptions()
    {
        var options = new List<ResourceFilterOption>
        {
            new() { Key = string.Empty, Label = L.T("Download.Resource.Filter.AllVersions", "全部版本") },
        };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IEnumerable<string> source;
        if (_allVersions.Count > 0)
        {
            List<string> releases = _allVersions.Where(version => IsReleaseVersion(version.Id)).Select(version => version.Id).ToList();
            source = releases.Count > 0 ? releases : _allVersions.Select(version => version.Id);
        }
        else
        {
            source = FallbackGameVersions;
        }
        foreach (string id in source)
        {
            if (string.IsNullOrWhiteSpace(id) || !seen.Add(id)) continue;
            options.Add(new ResourceFilterOption { Key = id, Label = id });
            if (options.Count >= 31) break;
        }
        return options;
    }

    private static List<ResourceFilterOption> BuildLoaderFilterOptions(string type)
    {
        var options = new List<ResourceFilterOption>
        {
            new() { Key = string.Empty, Label = L.T("Download.Resource.Filter.AllLoaders", "全部加载器") },
        };
        (string Key, string Label)[] entries = type switch
        {
            "shader" => [("iris", "Iris"), ("optifine", "OptiFine"), ("vanilla", "Vanilla")],
            "resourcepack" => [("minecraft", "Minecraft")],
            _ => [("fabric", "Fabric"), ("forge", "Forge"), ("neoforge", "NeoForge"), ("quilt", "Quilt")],
        };
        foreach ((string key, string label) in entries) options.Add(new ResourceFilterOption { Key = key, Label = label });
        return options;
    }

    private static List<ResourceFilterOption> BuildSortFilterOptions() =>
    [
        new() { Key = "relevance", Label = L.T("Download.Resource.Sort.Relevance", "最相关") },
        new() { Key = "downloads", Label = L.T("Download.Resource.Sort.Downloads", "下载最多") },
        new() { Key = "follows", Label = L.T("Download.Resource.Sort.Follows", "关注最多") },
        new() { Key = "newest", Label = L.T("Download.Resource.Sort.Newest", "最新发布") },
        new() { Key = "updated", Label = L.T("Download.Resource.Sort.Updated", "最近更新") },
    ];

    private static bool HasActiveResourceFilters(ResourceTab tab) =>
        !string.IsNullOrWhiteSpace(tab.Search.Text) ||
        !string.IsNullOrWhiteSpace(tab.GameVersion) ||
        !string.IsNullOrWhiteSpace(tab.Loader) ||
        !string.Equals(tab.Source, ResourceDetailRequest.ModrinthSource, StringComparison.OrdinalIgnoreCase) ||
        !string.Equals(tab.SortIndex, "downloads", StringComparison.Ordinal) ||
        tab.SortUserPicked;

    /// <summary>
    /// 切换来源（Modrinth ↔ CurseForge）时清空上一个来源的列表 / 分页 / 空态：
    /// 不同目录的结果不能混显示，且新来源首次加载失败应显示离线态，而不是「保留旧结果」提示条。
    /// </summary>
    private static void ResetResourceListForSourceSwitch(ResourceTab tab)
    {
        tab.List.ItemsSource = null;
        tab.Count.Text = string.Empty;
        tab.Hint.IsVisible = false;
        tab.Hint.Text = string.Empty;
        tab.LoadingState.IsVisible = false;
        tab.OfflineState.IsVisible = false;
        tab.EmptyState.IsVisible = false;
        tab.ResetButton.IsVisible = false;
        tab.Pager.SetPageCount(1, 0);
    }

    /// <summary>搜索框内容变化：空 ↔ 非空时自动在「下载最多 / 最相关」之间切换（用户手动选过排序后不自动切）。</summary>
    private void OnResourceQueryChanged(string type, ResourceTab tab)
    {
        string query = (tab.Search.Text ?? string.Empty).Trim();
        if (!tab.SortUserPicked)
        {
            string wanted = query.Length > 0 ? "relevance" : "downloads";
            if (!string.Equals(tab.SortIndex, wanted, StringComparison.Ordinal))
            {
                ResourceFilterOption? option = (tab.SortFilter.ItemsSource as IEnumerable<ResourceFilterOption>)?
                    .FirstOrDefault(item => string.Equals(item.Key, wanted, StringComparison.Ordinal));
                if (option is not null)
                {
                    tab.Suppress = true;
                    tab.SortFilter.SelectedItem = option;
                    tab.SortIndex = wanted;
                    tab.Suppress = false;
                }
            }
        }
        tab.PendingPage = 0;
        if (_active) _ = SearchResourcesAsync(type, true);
    }

    private void TriggerResourceFilterSearch(string type, ResourceTab tab)
    {
        tab.PendingPage = 0;
        if (_active) _ = SearchResourcesAsync(type, false, 0);
    }

    private void OnResourceResetFiltersClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string type } || !_resourceTabs.TryGetValue(type, out ResourceTab? tab)) return;
        ResetResourceFilters(type, tab);
    }

    private void OnResourceRetryClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string type } || !_resourceTabs.ContainsKey(type)) return;
        _ = SearchResourcesAsync(type, false, 0);
    }

    private static void SelectFilterOption(ComboBox combo, string key)
    {
        if (combo.ItemsSource is not IEnumerable<ResourceFilterOption> options) return;
        ResourceFilterOption? match = options.FirstOrDefault(option => string.Equals(option.Key, key, StringComparison.OrdinalIgnoreCase))
            ?? options.FirstOrDefault();
        if (match is not null) combo.SelectedItem = match;
    }

    private void ResetResourceFilters(string type, ResourceTab tab)
    {
        tab.Suppress = true;
        tab.Search.Text = string.Empty;
        bool sourceChanged = !string.Equals(tab.Source, ResourceDetailRequest.ModrinthSource, StringComparison.OrdinalIgnoreCase);
        SelectFilterOption(tab.SourceFilter, ResourceDetailRequest.ModrinthSource);
        tab.Source = ResourceDetailRequest.ModrinthSource;
        SelectFilterOption(tab.GameVersionFilter, string.Empty);
        tab.GameVersion = string.Empty;
        SelectFilterOption(tab.LoaderFilter, string.Empty);
        tab.Loader = string.Empty;
        SelectFilterOption(tab.SortFilter, "downloads");
        tab.SortIndex = "downloads";
        tab.SortUserPicked = false;
        tab.Suppress = false;
        if (sourceChanged) ResetResourceListForSourceSwitch(tab);
        tab.PendingPage = 0;
        if (_active) _ = SearchResourcesAsync(type, false, 0);
    }

    /// <summary>版本清单加载后刷新各资源标签的游戏版本下拉项（保留当前选择）。</summary>
    private void RefreshResourceFilterOptions()
    {
        foreach (var (_, tab) in _resourceTabs)
        {
            tab.Suppress = true;
            string current = tab.GameVersion;
            tab.GameVersionFilter.ItemsSource = BuildGameVersionFilterOptions();
            SelectFilterOption(tab.GameVersionFilter, current);
            tab.GameVersion = current;
            tab.Suppress = false;
        }
    }

    private void ShowResourceLoadingState(string type, ResourceTab tab)
    {
        tab.EmptyState.IsVisible = false;
        tab.OfflineState.IsVisible = false;
        tab.Hint.IsVisible = true;
        if (tab.List.ItemsSource is null)
        {
            tab.LoadingStateText.Text = L.T("Download.Resource.Loading", "正在加载列表…");
            tab.LoadingState.IsVisible = true;
            tab.Hint.Text = L.T("Download.Resource.Loading", "正在加载列表…");
        }
        else
        {
            tab.LoadingState.IsVisible = false;
            tab.Hint.Text = L.T("Download.Resource.Updating", "正在更新列表…");
        }
    }

    private async Task RunResourceSearchAsync(string type, string? query, CancellationToken token, bool debounce, int page)
    {
        ResourceTab tab = _resourceTabs[type];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        bool hasQuery = !string.IsNullOrWhiteSpace(query);
        string source = tab.Source;
        string gameVersion = tab.GameVersion;
        string loader = tab.Loader;
        string sort = tab.SortIndex;
        try
        {
            // 输入法连续输入时合并请求。
            if (debounce) await Task.Delay(350, timeout.Token);
            if (token.IsCancellationRequested) return;
            ShowResourceLoadingState(type, tab);
            if (IsCurseForgeSource(source))
            {
                // CurseForge 第二来源：独立目录映射 / 错误提示，结果仍走同一套列表 / 分页 / 空态 / 离线态。
                await RunCurseForgeSearchAsync(type, tab, query, gameVersion, loader, sort, page, timeout.Token);
                return;
            }
            int offset = Math.Max(0, page) * ResourcePageSize;
            if (!hasQuery && string.Equals(sort, "relevance", StringComparison.Ordinal)) sort = "downloads";
            string? versionFilter = string.IsNullOrWhiteSpace(gameVersion) ? null : gameVersion.Trim();
            List<string>? loaderFilter = string.IsNullOrWhiteSpace(loader) ? null : [loader.Trim()];
            ModrinthSearchResult result;
            if (!hasQuery)
            {
                result = await ModrinthResourceSearch.BrowseAsync(
                    type, versionFilter, loaderFilter, ResourcePageSize, offset, sort, timeout.Token);
            }
            else
            {
                string keyword = ChineseResourceName.ToSearchKeyword(query!);
                result = await ModrinthResourceSearch.SearchPageAsync(
                    keyword, type, versionFilter, loaderFilter, ResourcePageSize, offset, sort, timeout.Token);
            }
            if (token.IsCancellationRequested) return;
            tab.PendingPage = null;
            tab.HasLoadedOnce = true;
            ApplyResourceResults(type, result.Hits, result.TotalHits, page);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // 新请求取代了旧请求：静默丢弃。
        }
        catch (OperationCanceledException)
        {
            if (!token.IsCancellationRequested) ShowResourceOfflineState(type, L.T("Download.Resource.Timeout", "请求超时"));
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested) ShowResourceOfflineState(type, ex.Message);
        }
    }

    private void ApplyResourceResults(string type, IReadOnlyList<ModrinthProject> projects, int totalHits, int page)
    {
        List<ResourceItem> items = projects.Select(project => ToResourceItem(project, type)).ToList();
        for (var index = 0; index < items.Count && index < projects.Count; index++)
        {
            _resourceSources.Add(items[index], new ResourceSource(projects[index], type));
        }
        ApplyResourceListUi(type, items, totalHits, page);
    }

    /// <summary>Modrinth / CurseForge 共用的列表渲染：分页、计数、空态 / 离线态复位与滚动位置。totalHits 用 long 以承载 CF 的 totalCount。</summary>
    private void ApplyResourceListUi(string type, List<ResourceItem> items, long totalHits, int page)
    {
        var tab = _resourceTabs[type];
        int pageCount = Math.Max(1, (int)((totalHits + ResourcePageSize - 1) / ResourcePageSize));
        tab.List.ItemsSource = items;
        tab.Count.Text = L.T("Download.Resource.Count", "共 {0} 项", totalHits);
        tab.Hint.IsVisible = false;
        tab.Hint.Text = string.Empty;
        tab.LoadingState.IsVisible = false;
        tab.OfflineState.IsVisible = false;
        tab.Pager.SetPageCount(pageCount, page);
        bool empty = items.Count == 0;
        tab.EmptyState.IsVisible = empty;
        bool hasFilters = HasActiveResourceFilters(tab);
        if (empty)
        {
            tab.EmptyStateText.Text = L.T("Download.Resource.Empty.Title", "没有找到匹配的资源");
            tab.EmptyStateHint.Text = hasFilters
                ? L.T("Download.Resource.Empty.HintFilters", "试试更换关键词，或放宽游戏版本、加载器筛选。")
                : L.T("Download.Resource.Empty.Hint", "这里暂时没有可展示的资源，稍后再来看看。");
            tab.EmptyResetButton.IsVisible = hasFilters;
        }
        tab.ResetButton.IsVisible = hasFilters;
        tab.Scroll.Offset = new Vector(0, 0);
        AnimateListRefresh(tab.List);
    }

    private void ShowResourceOfflineState(string type, string message)
    {
        var tab = _resourceTabs[type];
        string title = type switch
        {
            "modpack" => L.T("Download.Resource.OfflineModpack", "无法获取整合包列表（离线或网络错误），请稍后重试"),
            "shader" => L.T("Download.Resource.OfflineShader", "无法获取光影包列表（离线或网络错误），请稍后重试"),
            "resourcepack" => L.T("Download.Resource.OfflineResourcePack", "无法获取材质包列表（离线或网络错误），请稍后重试"),
            _ => L.T("Download.Resource.OfflineMod", "无法获取 Mod 列表（离线或网络错误），请稍后重试"),
        };
        tab.LoadingState.IsVisible = false;
        tab.EmptyState.IsVisible = false;
        if (tab.List.ItemsSource is not null)
        {
            // 已有结果时保留旧列表，用顶部提示条说明刷新失败。
            tab.Hint.Text = L.T("Download.Resource.OfflineStale", "无法刷新列表（{0}），当前显示上次结果。", message);
            tab.Hint.IsVisible = true;
            tab.OfflineState.IsVisible = false;
        }
        else
        {
            tab.Hint.IsVisible = false;
            tab.OfflineStateText.Text = title;
            tab.OfflineStateHint.Text = string.IsNullOrWhiteSpace(message)
                ? L.T("Download.Resource.OfflineHint", "请检查网络连接，或稍后重试。")
                : L.T("Download.Resource.OfflineDetail", "{0} · 请检查网络连接，或稍后重试。", message);
            tab.OfflineState.IsVisible = true;
            tab.Pager.SetPageCount(1, 0);
        }
        tab.ResetButton.IsVisible = HasActiveResourceFilters(tab);
        Shell.Toast(IsCurseForgeSource(tab.Source)
            ? L.T("Download.Resource.SearchFailedCurseForge", "CurseForge 搜索失败：{0}", message)
            : L.T("Download.Resource.SearchFailed", "Modrinth 搜索失败：{0}", message));
    }
}
