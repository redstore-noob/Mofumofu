using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using MofuCore.Config;
using MofuCore.Download;
using MofuCore.Download.Modrinth;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Services;
using NekoUI.Controls;
using NekoUI.Services;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

// 资源详情页（下载 / Mod信息 / 星图 三个标签）、图库灯箱、安装前冲突确认浮层。
public partial class DownloadView
{
    private sealed record PendingInstall(ResourceInstallPlan Plan, InstallConflictReport Report);

    private IResourceDetailProvider _resourceDetailProvider = new ModrinthResourceDetailProvider();
    private IInstallConflictChecker _conflictChecker = new CoreInstallConflictChecker();

    /// <summary>测试接缝：替换详情数据来源（默认走 MofuCore 的 Modrinth 详情 / 星图 API）。</summary>
    internal IResourceDetailProvider ResourceDetailProvider
    {
        get => _resourceDetailProvider;
        set => _resourceDetailProvider = value ?? new ModrinthResourceDetailProvider();
    }

    /// <summary>测试接缝：替换安装前冲突检查器（默认走 MofuCore.Mods.ModConflictChecker）。</summary>
    internal IInstallConflictChecker ConflictChecker
    {
        get => _conflictChecker;
        set => _conflictChecker = value ?? new CoreInstallConflictChecker();
    }

    /// <summary>测试接缝：替代真正的下载安装（为空时走 InstallResourceAsync）。</summary>
    internal Func<ResourceInstallPlan, Task>? InstallExecutor { get; set; }

    /// <summary>测试接缝：替代版本列表的网络加载（为空时走 ModrinthResourceDetails.GetVersionsAsync）。</summary>
    internal Func<ResourceDetailRequest, CancellationToken, Task<IReadOnlyList<ModrinthVersion>>>? DetailVersionsLoader { get; set; }

    private ResourceDetailRequest? _detailRequest;
    private ResourceInfoSnapshot? _detailInfo;
    private StarMapGraph? _detailGraph;
    private CancellationTokenSource? _detailInfoCts;
    private CancellationTokenSource? _detailGraphCts;
    private CancellationTokenSource? _detailConflictCts;
    private CancellationTokenSource? _galleryPreviewCts;
    private bool _detailInfoLoading;
    private bool _detailGraphLoading;
    private bool _detailInfoFailed;
    private bool _detailInstallBusy;
    private bool _detailTabSuppress;
    private string _detailGraphSignature = string.Empty;
    private string _activeDetailTab = "download";
    private string? _changelogSource;
    /// <summary>用户在下拉里选中的目标实例对应的游戏版本；选中后版本列表优先按它过滤，直到用户手动改游戏版本。</summary>
    private string? _detailTargetGameVersion;
    private readonly List<ResourceDetailRequest> _detailBackStack = new();
    private readonly List<ModGalleryItem> _galleryItems = new();
    private int _galleryIndex = -1;
    private PendingInstall? _pendingInstall;
    private bool _pendingConflictAutoFix;
    private bool _pendingConflictBlocking;
    private bool _pendingConflictHasWarnings;
    private bool _pendingConflictHasErrors;

    /// <summary>构造末尾调用一次：设置新 UI 文案、订阅星图事件。</summary>
    private void InitializeResourceDetailFeature()
    {
        DetailTabDownloadItem.Header = L.T("Download.Detail.Tab.Download", "下载");
        DetailTabInfoItem.Header = L.T("Download.Detail.Tab.Info", "Mod信息");
        DetailTabStarMapItem.Header = L.T("Download.Detail.Tab.StarMap", "星图");

        DetailOpenSourceText.Text = L.T("Download.Detail.OpenSource", "打开项目页");
        ToolTip.SetTip(DetailOpenSourceButton, L.T("Download.Detail.OpenSource.Tip", "在浏览器中打开项目页面"));

        DetailGalleryTitle.Text = L.T("Download.Detail.Gallery.Title", "预览图");
        DetailGalleryEmptyText.Text = L.T("Download.Detail.Gallery.Empty", "空");
        DetailAboutTitle.Text = L.T("Download.Detail.About.Title", "简介");
        DetailChangelogTitle.Text = L.T("Download.Detail.Changelog.Title", "更新日志");
        DetailChangelogEmptyText.Text = L.T("Download.Detail.Changelog.Empty", "该项目暂未提供更新日志");
        DetailBodyEmptyText.Text = L.T("Download.Detail.About.Empty", "该项目没有填写简介。");
        DetailFactsTitle.Text = L.T("Download.Detail.Facts.Title", "项目信息");
        DetailDownloadsLabel.Text = L.T("Download.Detail.Facts.Downloads", "下载量");
        DetailFollowsLabel.Text = L.T("Download.Detail.Facts.Follows", "关注数");
        DetailLicenseLabel.Text = L.T("Download.Detail.Facts.License", "许可证");
        DetailPublishedLabel.Text = L.T("Download.Detail.Facts.Published", "发布时间");
        DetailUpdatedLabel.Text = L.T("Download.Detail.Facts.Updated", "最近更新");
        DetailEnvironmentsLabel.Text = L.T("Download.Detail.Facts.Environments", "环境支持");
        DetailCategoriesTitle.Text = L.T("Download.Detail.Side.Categories", "分类");
        DetailLoadersTitle.Text = L.T("Download.Detail.Side.Loaders", "加载器");
        DetailVersionsTitle.Text = L.T("Download.Detail.Side.Versions", "支持版本");
        DetailLinksTitle.Text = L.T("Download.Detail.Side.Links", "相关链接");
        DetailCategoriesEmpty.Text = L.T("Download.Detail.Side.None", "—");
        DetailLoadersEmpty.Text = L.T("Download.Detail.Side.None", "—");
        DetailVersionsEmpty.Text = L.T("Download.Detail.Side.None", "—");
        DetailLinksEmpty.Text = L.T("Download.Detail.Side.NoLinks", "暂无相关链接");

        DetailInfoLoadingText.Text = L.T("Download.Detail.Info.Loading", "正在加载项目详情…");
        DetailInfoRetryButton.Content = L.T("Download.Detail.Retry", "重试");
        DetailStarMapLoadingText.Text = L.T("Download.Detail.StarMap.Loading", "正在分析依赖关系…");
        DetailStarMapRetryButton.Content = L.T("Download.Detail.Retry", "重试");
        DetailStarMapHintText.Text = L.T("Download.Detail.StarMap.Hint", "滚轮缩放 · 拖拽平移 · 点击节点打开对应项目");
        DetailStarMapEmptyHint.Text = L.T("Download.Detail.StarMap.EmptyHint", "可能是网络不可用，或该项目暂时没有可分析的依赖数据。");
        ToolTip.SetTip(DetailStarMapZoomInButton, L.T("Download.Detail.StarMap.ZoomIn", "放大"));
        ToolTip.SetTip(DetailStarMapZoomOutButton, L.T("Download.Detail.StarMap.ZoomOut", "缩小"));
        ToolTip.SetTip(DetailStarMapResetButton, L.T("Download.Detail.StarMap.ZoomReset", "重置视图"));
        DetailStarMap.NodeActivated += OnStarMapNodeActivated;
        DetailStarMap.ZoomChanged += OnStarMapZoomChanged;
        DetailTargetCombo.SelectionChanged += OnDetailTargetChanged;

        ConflictCancelButton.Content = L.T("Download.Conflict.Cancel", "取消");
        ConflictConfirmButton.Content = L.T("Download.Conflict.InstallAnyway", "仍然安装");
        ConflictInstallDepsCheck.Content = L.T("Download.Conflict.AutoInstallDeps", "同时自动安装缺失的必需前置");
        ConflictInstallDepsCheck.IsCheckedChanged += OnConflictInstallDepsChanged;

        GalleryPreviewPrevButton.Content = L.T("Download.Detail.Gallery.Prev", "‹ 上一张");
        GalleryPreviewNextButton.Content = L.T("Download.Detail.Gallery.Next", "下一张 ›");
        GalleryPreviewFailedText.Text = L.T("Download.Detail.Gallery.LoadFailed", "图片加载失败，已回退显示项目图标");
        ToolTip.SetTip(GalleryPreviewCloseButton, L.T("Download.Detail.Gallery.Close", "关闭预览（Esc）"));

    }

    private static ModrinthProject ToProjectStub(ResourceDetailRequest request) => new()
    {
        ProjectId = request.ProjectId,
        Slug = request.Slug,
        Title = request.Title,
        Description = request.Description,
        IconUrl = request.IconUrl,
        ProjectType = request.ProjectType,
    };

    private static string IconCacheKey(ResourceDetailRequest request) =>
        string.Equals(request.Source, ResourceDetailRequest.CurseForgeSource, StringComparison.OrdinalIgnoreCase)
            ? "curseforge:" + (string.IsNullOrWhiteSpace(request.ProjectId) ? request.Slug : request.ProjectId)
            : "modrinth:" + (string.IsNullOrWhiteSpace(request.ProjectId) ? request.Slug : request.ProjectId);

    // ── 打开 / 返回 / 重置 ──────────────────────────────────────────────────────

    internal void OpenResourceDetailPage(ResourceDetailRequest request, bool pushHistory = false, bool preserveHistory = false)
    {
        if (pushHistory && _detailRequest is not null &&
            !string.Equals(_detailRequest.ProjectId, request.ProjectId, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(_detailRequest.Slug, request.Slug, StringComparison.OrdinalIgnoreCase))
        {
            _detailBackStack.Add(_detailRequest);
        }
        else if (!pushHistory && !preserveHistory)
        {
            _detailBackStack.Clear();
        }

        _detailRequest = request;
        _detailProject = ToProjectStub(request);
        _detailType = string.IsNullOrWhiteSpace(request.ProjectType) ? "mod" : request.ProjectType;
        _detailSelectedVersion = null;
        _detailGameVersion = null;
        _detailTargetGameVersion = null;
        _detailVersions = [];
        _detailInfo = null;
        _detailGraph = null;
        _detailGraphSignature = string.Empty;
        _detailInfoLoading = false;
        _detailGraphLoading = false;
        _detailInfoFailed = false;
        ResetCurseForgeDetailState();
        _changelogSource = null;
        _galleryItems.Clear();
        _galleryIndex = -1;
        _detailInstallBusy = false;
        _pendingInstall = null;
        HideGalleryPreview();
        HideConflictOverlay();
        CancelCts(ref _detailConflictCts);
        CancelCts(ref _detailInfoCts);
        CancelCts(ref _detailGraphCts);

        string title = ChineseResourceName.Display(request.Title, request.Slug);
        DetailTitleText.Text = title;
        DetailTypeChipText.Text = ResourceKind.DisplayName(_detailType);
        DetailMetaText.Text = BuildHeaderMeta(null);
        DetailDescriptionText.Text = request.Description;
        DetailIcon.Source = null;
        DetailStatusText.Text = string.Empty;
        DetailVersionList.ItemsSource = null;
        DetailVersionsLoading.IsVisible = true;
        DetailVersionCountText.Text = string.Empty;
        DetailOpenSourceButton.IsVisible = !string.IsNullOrWhiteSpace(request.ProjectId) || !string.IsNullOrWhiteSpace(request.Slug);
        DetailTabHintText.Text = string.Equals(request.Source, ResourceDetailRequest.CurseForgeSource, StringComparison.OrdinalIgnoreCase)
            ? "CurseForge" : "Modrinth";

        ResetInfoTabVisuals();
        DetailStarMap.Graph = null;
        DetailStarMapZoomText.Text = "100%";
        DetailStarMapLoading.IsVisible = false;
        DetailStarMapEmpty.IsVisible = false;
        DetailStarMapCountText.Text = string.Empty;
        DetailStarMapHintText.Text = L.T("Download.Detail.StarMap.Hint", "滚轮缩放 · 拖拽平移 · 点击节点打开对应项目");

        SelectDetailTab("download", raiseEvents: false);

        CancelCts(ref _minecraftLoaderCts);
        MinecraftInstallPanel.IsVisible = false;
        ResourceDetailPanel.IsVisible = true;
        ShowDownloadDetailPage(title);
        UiAnimations.Reset(ResourceDetailPanel);
        UiAnimations.FadeSlideIn(ResourceDetailPanel, 0.99, 6, 170);
        _ = LoadDetailRequestIconAsync(request);
        // 资源详情默认展示所有加载器的内容：四个加载器复选框全部留空（未勾选 = 不按加载器过滤），
        // 只有用户手动勾选或显式切换目标实例时才收窄到具体加载器。
        _detailSuppress = true;
        DetailFabricCheck.IsChecked = false;
        DetailForgeCheck.IsChecked = false;
        DetailNeoForgeCheck.IsChecked = false;
        DetailQuiltCheck.IsChecked = false;
        _detailSuppress = false;
        LoadTargetInstances();
        _ = LoadDetailVersionsAsync(request.ProjectId);
        _ = LoadDetailInfoAsync(request, force: false);
    }

    private string BuildHeaderMeta(ResourceInfoSnapshot? info)
    {
        string typeText = ResourceKind.DisplayName(_detailType);
        string? downloads = info?.Downloads;
        string? follows = info?.Follows;
        bool curseForge = IsCurseForgeSource(_detailRequest?.Source);
        if (!curseForge && (string.IsNullOrWhiteSpace(downloads) || string.IsNullOrWhiteSpace(follows)))
        {
            // CurseForge 没有关注数：不拿桩项目的 0 下载 / 0 关注凑数，只显示类型 · 下载量 · CurseForge。
            ModrinthProject? project = _detailProject;
            if (project is not null)
            {
                if (string.IsNullOrWhiteSpace(downloads)) downloads = project.DownloadsDisplay;
                if (string.IsNullOrWhiteSpace(follows)) follows = project.FollowsDisplay;
            }
        }
        var parts = new List<string> { typeText };
        if (!string.IsNullOrWhiteSpace(downloads)) parts.Add(downloads!);
        if (!string.IsNullOrWhiteSpace(follows)) parts.Add(follows!);
        parts.Add(string.Equals(_detailRequest?.Source, ResourceDetailRequest.CurseForgeSource, StringComparison.OrdinalIgnoreCase) ? "CurseForge" : "Modrinth");
        return string.Join(" · ", parts);
    }

    private async Task LoadDetailRequestIconAsync(ResourceDetailRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.IconUrl)) return;
        try
        {
            Bitmap? bitmap = await ResourceIconCache.LoadAsync(request.IconUrl, IconCacheKey(request));
            if (bitmap is null || !ReferenceEquals(_detailRequest, request)) return;
            ApplyDetailIcon(bitmap);
            foreach (ModGalleryItem item in _galleryItems) item.FallbackIcon = bitmap;
        }
        catch (Exception)
        {
        }
    }

    private void ApplyDetailIcon(Bitmap bitmap)
    {
        DetailIcon.Source = bitmap;
        foreach (ModGalleryItem item in _galleryItems) item.FallbackIcon = bitmap;
    }

    /// <summary>返回键：先关浮层，再沿星图跳转历史回退，最后才回到下载列表。</summary>
    private void HandleResourceDetailBack()
    {
        if (InstallConflictOverlay.IsVisible)
        {
            OnConflictCancelClick(null, new RoutedEventArgs());
            return;
        }
        if (GalleryPreviewOverlay.IsVisible)
        {
            HideGalleryPreview();
            return;
        }
        if (_detailBackStack.Count > 0)
        {
            ResourceDetailRequest previous = _detailBackStack[^1];
            _detailBackStack.RemoveAt(_detailBackStack.Count - 1);
            OpenResourceDetailPage(previous, pushHistory: false, preserveHistory: true);
            return;
        }
        OnCloseResourceDetailClick(null, new RoutedEventArgs());
    }

    /// <summary>彻底清空详情页状态（关闭详情页或切走侧栏标签时调用）。</summary>
    private void ResetResourceDetailState()
    {
        CancelCts(ref _detailCts);
        CancelCts(ref _detailInfoCts);
        CancelCts(ref _detailGraphCts);
        CancelCts(ref _detailConflictCts);
        HideGalleryPreview();
        HideConflictOverlay();
        _pendingInstall = null;
        _detailBackStack.Clear();
        _detailProject = null;
        _detailRequest = null;
        _detailInfo = null;
        _detailGraph = null;
        _detailInfoLoading = false;
        _detailGraphLoading = false;
        _detailInfoFailed = false;
        _detailLoading = false;
        _detailInstallBusy = false;
        _detailGraphSignature = string.Empty;
        _activeDetailTab = "download";
        _detailTabSuppress = false;
        _changelogSource = null;
        _galleryItems.Clear();
        _galleryIndex = -1;
        _detailVersions = [];
        _detailSelectedVersion = null;
        _detailGameVersion = null;
        _detailTargetGameVersion = null;
        _detailGameVersions = [];
        if (DetailVersionList is not null) DetailVersionList.ItemsSource = null;
        if (DetailGameVersionList is not null) DetailGameVersionList.ItemsSource = null;
        if (DetailIcon is not null) DetailIcon.Source = null;
        if (DetailStarMap is not null) DetailStarMap.Graph = null;
        if (DetailGalleryList is not null) DetailGalleryList.ItemsSource = null;
        if (DetailBodyHost is not null) DetailBodyHost.Content = null;
        if (DetailChangelogHost is not null) DetailChangelogHost.Content = null;
    }

    private void CloseResourceDetailPage()
    {
        ResetResourceDetailState();
        ResourceDetailPanel.IsVisible = false;
        CloseDownloadDetailPage();
    }

    /// <summary>页面重新激活时恢复被取消的详情加载。</summary>
    private void ResumeResourceDetailLoading()
    {
        if (_detailRequest is null || !ResourceDetailPanel.IsVisible) return;
        if (_detailLoading) _ = LoadDetailVersionsAsync(_detailRequest.ProjectId);
        if (_detailInfo is null && !_detailInfoLoading) _ = LoadDetailInfoAsync(_detailRequest, force: false);
        if (_activeDetailTab == "starmap" && _detailGraph is null && !_detailGraphLoading) _ = LoadDetailGraphAsync(force: false);
    }

    /// <summary>页面停用（离开下载页）时取消详情相关请求，但保留已加载内容与选中的标签。</summary>
    private void CancelResourceDetailFeatureRequests()
    {
        CancelCts(ref _detailInfoCts);
        CancelCts(ref _detailGraphCts);
        CancelCts(ref _detailConflictCts);
        CancelCts(ref _galleryPreviewCts);
        _detailInstallBusy = false;
        if (DetailInstallButton is not null) DetailInstallButton.IsEnabled = true;
    }

    // ── 标签切换 ──────────────────────────────────────────────────────────────

    private void OnDetailTabChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _detailTabSuppress) return;
        string tab = (DetailTabs.SelectedItem as TabItem)?.Tag as string ?? "download";
        SelectDetailTab(tab, raiseEvents: true);
    }

    internal void SelectDetailTabForTests(string tab) => SelectDetailTab(tab, raiseEvents: true);

    internal void OpenResourceDetailForTests(ResourceDetailRequest request, bool pushHistory = false) => OpenResourceDetailPage(request, pushHistory);

    internal int DetailBackStackDepth => _detailBackStack.Count;

    private void SelectDetailTab(string tab, bool raiseEvents)
    {
        ResourceDetailTab resolved = tab switch
        {
            "info" => ResourceDetailTab.Info,
            "starmap" => ResourceDetailTab.StarMap,
            _ => ResourceDetailTab.Download,
        };
        _activeDetailTab = resolved switch
        {
            ResourceDetailTab.Info => "info",
            ResourceDetailTab.StarMap => "starmap",
            _ => "download",
        };
        _detailTabSuppress = true;
        int index = (int)resolved;
        if (DetailTabs.SelectedIndex != index) DetailTabs.SelectedIndex = index;
        _detailTabSuppress = false;
        DetailDownloadTab.IsVisible = resolved == ResourceDetailTab.Download;
        DetailInfoTab.IsVisible = resolved == ResourceDetailTab.Info;
        DetailStarMapTab.IsVisible = resolved == ResourceDetailTab.StarMap;
        if (!raiseEvents || _detailRequest is null) return;
        if (resolved == ResourceDetailTab.Info)
        {
            DetailInfoTab.Offset = default;
            if (_detailInfo is not null) ApplyInfoSnapshot(_detailInfo);
            else if (!_detailInfoLoading) _ = LoadDetailInfoAsync(_detailRequest, force: false);
        }
        else if (resolved == ResourceDetailTab.StarMap)
        {
            _ = LoadDetailGraphAsync(force: false);
            Dispatcher.UIThread.Post(() =>
            {
                if (DetailStarMap is null || !DetailStarMapTab.IsVisible) return;
                DetailStarMap.InvalidateMeasure();
                UpdateStarMapZoomLabel();
            }, DispatcherPriority.Background);
        }
    }

    // ── Mod信息：加载 / 渲染 ──────────────────────────────────────────────────

    private void ResetInfoTabVisuals()
    {
        DetailInfoLoading.IsVisible = false;
        DetailInfoError.IsVisible = false;
        DetailInfoErrorText.Text = string.Empty;
        DetailInfoContent.IsVisible = false;
        DetailInfoNotice.IsVisible = false;
        DetailInfoNotice.Text = string.Empty;
        DetailGallerySection.IsVisible = false;
        DetailGalleryList.ItemsSource = null;
        DetailGalleryEmptyText.IsVisible = false;
        DetailGalleryCountText.Text = string.Empty;
        DetailBodyHost.Content = null;
        DetailBodyHost.IsVisible = false;
        DetailBodyEmptyText.IsVisible = false;
        DetailSummaryText.Text = string.Empty;
        DetailChangelogExpander.IsVisible = false;
        DetailChangelogExpander.IsExpanded = false;
        DetailChangelogHost.Content = null;
        DetailChangelogEmpty.IsVisible = false;
        DetailChangelogVersionText.Text = string.Empty;
        DetailFactsTitle.IsVisible = true;
        DetailDownloadsValue.Text = "—";
        DetailFollowsValue.Text = "—";
        DetailLicenseRow.IsVisible = false;
        DetailUpdatedRow.IsVisible = false;
        DetailEnvironmentsRow.IsVisible = false;
        DetailCategoryList.ItemsSource = null;
        DetailLoaderList.ItemsSource = null;
        DetailInfoVersionList.ItemsSource = null;
        DetailLinkList.ItemsSource = null;
        DetailCategoriesEmpty.IsVisible = false;
        DetailLoadersEmpty.IsVisible = false;
        DetailVersionsEmpty.IsVisible = false;
        DetailLinksEmpty.IsVisible = false;
        DetailTaxonomyCard.IsVisible = true;
        DetailLinksCard.IsVisible = true;
        _changelogSource = null;
    }

    private async Task LoadDetailInfoAsync(ResourceDetailRequest request, bool force = false)
    {
        if (!force && _detailInfo is not null && ReferenceEquals(_detailRequest, request))
        {
            ApplyInfoSnapshot(_detailInfo);
            return;
        }
        CancelCts(ref _detailInfoCts);
        _detailInfoCts = new CancellationTokenSource();
        CancellationToken token = _detailInfoCts.Token;
        _detailInfoLoading = true;
        _detailInfoFailed = false;
        DetailInfoError.IsVisible = false;
        DetailInfoErrorText.Text = string.Empty;
        if (_detailInfo is null)
        {
            DetailInfoLoadingText.Text = L.T("Download.Detail.Info.Loading", "正在加载项目详情…");
            DetailInfoLoading.IsVisible = true;
            DetailInfoContent.IsVisible = false;
        }
        try
        {
            IResourceDetailProvider infoProvider = IsCurseForgeSource(request.Source) ? EnsureCurseForgeDetailProvider() : _resourceDetailProvider;
            ResourceInfoSnapshot snapshot = await infoProvider.LoadInfoAsync(request, token);
            if (token.IsCancellationRequested || !ReferenceEquals(_detailRequest, request)) return;
            _detailInfo = snapshot;
            _detailInfoFailed = snapshot.IsPartial;
            ApplyInfoSnapshot(snapshot);
            if (snapshot.IsPartial)
            {
                ShowInfoError(L.T("Download.Detail.Info.Partial", "详情数据暂不可用，当前显示基础信息。可点击重试重新加载。"));
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested || !ReferenceEquals(_detailRequest, request)) return;
            _detailInfoFailed = true;
            ResourceInfoSnapshot fallback = ResourceDetailFallback.Build(request, ex.Message);
            _detailInfo = fallback;
            ApplyInfoSnapshot(fallback);
            ShowInfoError(L.T("Download.Detail.Info.LoadFailed", "项目详情加载失败：{0}", ex.Message));
        }
        finally
        {
            if (ReferenceEquals(_detailRequest, request))
            {
                _detailInfoLoading = false;
                DetailInfoLoading.IsVisible = false;
            }
        }
    }

    private void ShowInfoError(string message)
    {
        DetailInfoErrorText.Text = message;
        DetailInfoError.IsVisible = true;
    }

    private void OnInfoRetryClick(object? sender, RoutedEventArgs e)
    {
        if (_detailRequest is null) return;
        _detailInfoFailed = false;
        DetailInfoError.IsVisible = false;
        if (IsCurseForgeDetail && _detailSelectedVersion is { } selectedVersion)
        {
            // 重试时同时允许重新拉取所选 CF 文件的更新日志（上次失败 / 为空的会再次请求）。
            _cfChangelogAttempted.Remove(selectedVersion.Id);
        }
        _ = LoadDetailInfoAsync(_detailRequest, force: true);
    }

    private void ApplyInfoSnapshot(ResourceInfoSnapshot info)
    {
        ResourceDetailRequest? request = _detailRequest;
        if (request is null) return;
        _detailInfo = info;

        string title = ChineseResourceName.Display(string.IsNullOrWhiteSpace(info.Title) ? request.Title : info.Title, string.IsNullOrWhiteSpace(info.Subtitle) ? request.Slug : info.Subtitle);
        DetailTitleText.Text = title;
        DetailPageTitle.Text = title;
        DetailTypeChipText.Text = ResourceKind.DisplayName(_detailType);
        DetailMetaText.Text = BuildHeaderMeta(info);
        if (!string.IsNullOrWhiteSpace(info.Summary) || !string.IsNullOrWhiteSpace(info.Body))
        {
            DetailDescriptionText.Text = info.Summary;
        }
        DetailInfoContent.IsVisible = true;
        DetailInfoLoading.IsVisible = false;

        // 图库
        _galleryItems.Clear();
        _galleryItems.AddRange(info.Gallery ?? []);
        Bitmap? fallbackIcon = DetailIcon.Source as Bitmap;
        foreach (ModGalleryItem item in _galleryItems) item.FallbackIcon = fallbackIcon;
        DetailGallerySection.IsVisible = true;
        DetailGalleryList.ItemsSource = _galleryItems.Count > 0 ? _galleryItems : null;
        DetailGalleryCountText.Text = _galleryItems.Count > 0 ? L.T("Download.Detail.Gallery.Count", "共 {0} 张", _galleryItems.Count) : string.Empty;
        DetailGalleryScroll.IsVisible = _galleryItems.Count > 0;
        // 没有预览图时不画占位卡，直接在「预览图」下显示「空」；有图时保留图库与灯箱。
        DetailGalleryEmptyText.IsVisible = _galleryItems.Count == 0;

        // 简介 / 正文
        DetailSummaryText.Text = info.Summary ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(info.Body))
        {
            DetailBodyHost.Content = MofuMarkdown.Render(info.Body, document: true);
            DetailBodyHost.IsVisible = true;
            DetailBodyEmptyText.IsVisible = false;
        }
        else
        {
            DetailBodyHost.Content = null;
            DetailBodyHost.IsVisible = false;
            DetailBodyEmptyText.IsVisible = string.IsNullOrWhiteSpace(info.Summary);
        }
        DetailAboutSection.IsVisible = true;

        // 更新日志跟随当前选中版本；星图尚未选版本时用快照里的最新版本日志
        ApplyChangelogForSelectedVersion(fallbackToInfo: true);
        if (IsCurseForgeDetail) _ = EnsureCurseForgeChangelogAsync();

        // 统计 / 元数据
        DetailDownloadsValue.Text = CleanMetric(info.Downloads);
        DetailFollowsValue.Text = CleanMetric(info.Follows);
        DetailLicenseRow.IsVisible = !string.IsNullOrWhiteSpace(info.License);
        DetailLicenseValue.Text = info.License ?? string.Empty;
        DetailPublishedValue.Text = info.Published ?? string.Empty;
        DetailPublishedLabel.IsVisible = !string.IsNullOrWhiteSpace(info.Published);
        DetailPublishedValue.IsVisible = !string.IsNullOrWhiteSpace(info.Published);
        bool hasUpdated = !string.IsNullOrWhiteSpace(info.Updated) && !string.Equals(info.Updated, info.Published, StringComparison.Ordinal);
        DetailUpdatedRow.IsVisible = hasUpdated;
        DetailUpdatedValue.Text = info.Updated ?? string.Empty;
        bool hasEnvironments = info.Environments is { Count: > 0 };
        DetailEnvironmentsRow.IsVisible = hasEnvironments;
        DetailEnvironmentsValue.Text = hasEnvironments ? string.Join(" · ", info.Environments) : string.Empty;
        DetailInfoNotice.IsVisible = info.IsPartial;
        DetailInfoNotice.Text = info.IsPartial
            ? L.T("Download.Detail.Info.PartialNotice", "当前为降级信息：图库、正文与更新日志可能不完整。")
            : string.Empty;

        // 分类 / 加载器 / 游戏版本
        List<string> categories = (info.Categories ?? [])
            .Where(category => !string.IsNullOrWhiteSpace(category))
            .Where(category => !LoaderOrder.Contains(category, StringComparer.OrdinalIgnoreCase))
            .Select(LocalizedModCategory)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        DetailCategoryList.ItemsSource = categories.Count > 0 ? categories : null;
        DetailCategoriesEmpty.IsVisible = categories.Count == 0;

        List<string> loaders = (info.Loaders ?? [])
            .Where(loader => !string.IsNullOrWhiteSpace(loader))
            .Select(LoaderBadgeForInfo)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        DetailLoaderList.ItemsSource = loaders.Count > 0 ? loaders : null;
        DetailLoadersEmpty.IsVisible = loaders.Count == 0;

        List<string> gameVersions = (info.GameVersions ?? [])
            .Where(version => !string.IsNullOrWhiteSpace(version))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(version => version, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (gameVersions.Count > 18)
        {
            int more = gameVersions.Count - 18;
            gameVersions = gameVersions.Take(18).ToList();
            gameVersions.Add(L.T("Download.Detail.MoreVersions", "+{0}", more));
        }
        DetailInfoVersionList.ItemsSource = gameVersions.Count > 0 ? gameVersions : null;
        DetailVersionsEmpty.IsVisible = gameVersions.Count == 0;

        // 相关链接
        List<ResourceInfoLink> links = (info.Links ?? []).Where(link => link is not null && !string.IsNullOrWhiteSpace(link.Url)).ToList();
        DetailLinkList.ItemsSource = links.Count > 0 ? links : null;
        DetailLinksEmpty.IsVisible = links.Count == 0;
    }

    private static string CleanMetric(string? display)
    {
        if (string.IsNullOrWhiteSpace(display)) return "—";
        string value = display.Trim();
        value = value.Replace(" 下载", string.Empty).Replace("下载", string.Empty).Replace("⭐", string.Empty).Trim();
        return value.Length == 0 ? "—" : value;
    }

    private static string LoaderBadgeForInfo(string loader) => loader.Trim().ToLowerInvariant() switch
    {
        "fabric" => "Fabric",
        "forge" => "Forge",
        "neoforge" => "NeoForge",
        "quilt" => "Quilt",
        "liteloader" => "LiteLoader",
        "rift" => "Rift",
        "iris" => "Iris",
        "optifine" => "OptiFine",
        "minecraft" => "Minecraft",
        "vanilla" => "Vanilla",
        "datapack" => "数据包",
        _ => CapitalizedCategory(loader),
    };

    private void ApplyChangelogForSelectedVersion(bool fallbackToInfo = true)
    {
        string? markdown = null;
        string? label = null;
        ModrinthVersion? selected = _detailSelectedVersion;
        if (selected is not null)
        {
            if (!string.IsNullOrWhiteSpace(selected.Changelog))
            {
                markdown = selected.Changelog;
                label = BuildVersionLabel(selected);
            }
            else if (fallbackToInfo && _detailInfo is { HasChangelog: true } selectedInfo &&
                     !string.IsNullOrWhiteSpace(selectedInfo.ChangelogFileKey) &&
                     string.Equals(selectedInfo.ChangelogFileKey, selected.Id, StringComparison.Ordinal))
            {
                // CurseForge：快照里的更新日志属于当前选中的文件（Modrinth 快照的 ChangelogFileKey 为 null，不会走这里）。
                markdown = selectedInfo.Changelog;
                label = string.IsNullOrWhiteSpace(selectedInfo.ChangelogVersion) ? BuildVersionLabel(selected) : selectedInfo.ChangelogVersion;
            }
        }
        else if (fallbackToInfo && _detailInfo is not null && _detailInfo.HasChangelog)
        {
            markdown = _detailInfo.Changelog;
            label = _detailInfo.ChangelogVersion;
        }

        if (string.IsNullOrWhiteSpace(markdown))
        {
            DetailChangelogExpander.IsExpanded = false;
            DetailChangelogExpander.IsVisible = false;
            DetailChangelogHost.Content = null;
            _changelogSource = null;
            DetailChangelogEmpty.IsVisible = _detailInfo is not null && !_detailInfo.IsPartial;
            DetailChangelogEmptyText.Text = selected is not null
                ? L.T("Download.Detail.Changelog.EmptyVersion", "所选版本没有提供更新日志" )
                : L.T("Download.Detail.Changelog.Empty", "该项目暂未提供更新日志");
            return;
        }

        DetailChangelogEmpty.IsVisible = false;
        DetailChangelogTitle.Text = L.T("Download.Detail.Changelog.Title", "更新日志");
        string versionLabel = string.IsNullOrWhiteSpace(label)
            ? L.T("Download.Detail.Changelog.Current", "当前版本")
            : label!;
        if (versionLabel.Length > 34) versionLabel = versionLabel[..33] + "…";
        DetailChangelogVersionText.Text = versionLabel;
        if (!string.Equals(_changelogSource, markdown, StringComparison.Ordinal))
        {
            DetailChangelogHost.Content = MofuMarkdown.Render(markdown, document: true);
            _changelogSource = markdown;
        }
        DetailChangelogExpander.IsVisible = true;
    }

    private static string BuildVersionLabel(ModrinthVersion version)
    {
        string name = version.DisplayName;
        string date = version.DateDisplay;
        if (string.IsNullOrWhiteSpace(name)) name = version.VersionNumber;
        return string.IsNullOrWhiteSpace(date) ? name : name + " · " + date;
    }

    /// <summary>下载标签里切换版本 / 筛选后同步更新日志与星图（跟随当前选中版本）。</summary>
    private void OnDetailVersionsFiltered()
    {
        if (_detailRequest is null) return;
        ApplyChangelogForSelectedVersion();
        if (IsCurseForgeDetail) _ = EnsureCurseForgeChangelogAsync();
        _detailGraphSignature = string.Empty;
        if (_activeDetailTab == "starmap" && ResourceDetailPanel.IsVisible && !_detailGraphLoading)
        {
            _ = LoadDetailGraphAsync(force: true);
        }
    }

    // ── 图库灯箱 ──────────────────────────────────────────────────────────────

    private async void OnGalleryImageLoaded(object? sender, RoutedEventArgs e)
    {
        if (sender is not Image { Tag: ModGalleryItem item } image) return;
        if (string.IsNullOrWhiteSpace(item.ThumbnailUrl))
        {
            image.Source = null;
            item.Failed = true;
            return;
        }
        try
        {
            Bitmap? bitmap = await ResourceIconCache.LoadAsync(item.ThumbnailUrl, "gallery:" + item.ThumbnailUrl);
            if (bitmap is null)
            {
                image.Source = null;
                item.Failed = true;
                return;
            }
            if (ReferenceEquals(image.Tag, item)) image.Source = bitmap;
        }
        catch (Exception)
        {
            item.Failed = true;
        }
    }

    private void OnGalleryImageClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ModGalleryItem item }) return;
        int index = _galleryItems.IndexOf(item);
        if (index < 0) return;
        ShowGalleryPreview(index);
    }

    private void ShowGalleryPreview(int index)
    {
        if (_galleryItems.Count == 0) return;
        index = ((index % _galleryItems.Count) + _galleryItems.Count) % _galleryItems.Count;
        _galleryIndex = index;
        ModGalleryItem item = _galleryItems[index];
        GalleryPreviewTitle.Text = string.IsNullOrWhiteSpace(item.Title)
            ? L.T("Download.Detail.Gallery.PreviewTitle", "预览图")
            : item.Title!;
        GalleryPreviewCounter.Text = L.T("Download.Detail.Gallery.Counter", "{0} / {1}", index + 1, _galleryItems.Count);
        GalleryPreviewCaption.Text = !string.IsNullOrWhiteSpace(item.Caption) ? item.Caption! : (item.Title ?? string.Empty);
        GalleryPreviewCaption.IsVisible = !string.IsNullOrWhiteSpace(GalleryPreviewCaption.Text);
        GalleryPreviewPrevButton.IsEnabled = _galleryItems.Count > 1;
        GalleryPreviewNextButton.IsEnabled = _galleryItems.Count > 1;
        GalleryPreviewSpinner.IsVisible = true;
        GalleryPreviewFailed.IsVisible = false;
        GalleryPreviewImage.IsVisible = true;
        GalleryPreviewImage.Source = null;
        GalleryPreviewFallbackIcon.Source = item.FallbackIcon ?? (DetailIcon.Source as Bitmap);
        GalleryPreviewOverlay.IsVisible = true;
        _galleryPreviewCts?.Cancel();
        _galleryPreviewCts?.Dispose();
        _galleryPreviewCts = new CancellationTokenSource();
        CancellationToken token = _galleryPreviewCts.Token;
        _ = LoadGalleryPreviewAsync(item, token);
        try { GalleryPreviewCloseButton.Focus(); } catch (Exception) { }
    }

    private async Task LoadGalleryPreviewAsync(ModGalleryItem item, CancellationToken token)
    {
        string url = string.IsNullOrWhiteSpace(item.FullUrl) ? item.ThumbnailUrl : item.FullUrl;
        try
        {
            Bitmap? bitmap = string.IsNullOrWhiteSpace(url) ? null : await ResourceIconCache.LoadAsync(url, "gallery:" + url, token);
            if (token.IsCancellationRequested || _galleryIndex < 0 || _galleryIndex >= _galleryItems.Count || !ReferenceEquals(_galleryItems[_galleryIndex], item)) return;
            if (bitmap is null)
            {
                ShowGalleryPreviewFailed(item);
                return;
            }
            GalleryPreviewImage.Source = bitmap;
            GalleryPreviewImage.IsVisible = true;
            GalleryPreviewFailed.IsVisible = false;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception)
        {
            if (!token.IsCancellationRequested) ShowGalleryPreviewFailed(item);
        }
        finally
        {
            if (!token.IsCancellationRequested) GalleryPreviewSpinner.IsVisible = false;
        }
    }

    private void ShowGalleryPreviewFailed(ModGalleryItem item)
    {
        GalleryPreviewSpinner.IsVisible = false;
        GalleryPreviewImage.IsVisible = false;
        GalleryPreviewImage.Source = null;
        GalleryPreviewFallbackIcon.Source = item.FallbackIcon ?? (DetailIcon.Source as Bitmap);
        GalleryPreviewFailed.IsVisible = true;
    }

    private void ShowGalleryRelative(int delta)
    {
        if (_galleryItems.Count <= 1 || _galleryIndex < 0) return;
        ShowGalleryPreview(_galleryIndex + delta);
    }

    private void HideGalleryPreview()
    {
        CancelCts(ref _galleryPreviewCts);
        if (GalleryPreviewOverlay is null) return;
        GalleryPreviewOverlay.IsVisible = false;
        GalleryPreviewImage.Source = null;
        GalleryPreviewSpinner.IsVisible = false;
        GalleryPreviewFailed.IsVisible = false;
        _galleryIndex = -1;
    }

    private void OnGalleryPreviewCloseClick(object? sender, RoutedEventArgs e) => HideGalleryPreview();
    private void OnGalleryPreviewPrevClick(object? sender, RoutedEventArgs e) => ShowGalleryRelative(-1);
    private void OnGalleryPreviewNextClick(object? sender, RoutedEventArgs e) => ShowGalleryRelative(1);

    // ── 外部链接 ──────────────────────────────────────────────────────────────

    private void OnInfoLinkClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string url }) OpenExternalUrl(url);
    }

    private void OnDetailOpenSourceClick(object? sender, RoutedEventArgs e)
    {
        string? url = _detailInfo?.SourceUrl;
        ResourceDetailRequest? request = _detailRequest;
        if (string.IsNullOrWhiteSpace(url) && request is not null && !string.IsNullOrWhiteSpace(request.ProjectId))
        {
            string type = string.IsNullOrWhiteSpace(request.ProjectType) ? "mod" : request.ProjectType;
            string slug = string.IsNullOrWhiteSpace(request.Slug) ? request.ProjectId : request.Slug;
            url = IsCurseForgeSource(request.Source)
                ? CurseForgeWebLinks.BuildWebUrl(type, slug)
                : $"https://modrinth.com/{Uri.EscapeDataString(type)}/{Uri.EscapeDataString(slug)}";
        }
        OpenExternalUrl(url);
    }

    private static void OpenExternalUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        string trimmed = url.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            Shell.Toast(L.T("Download.Detail.Link.Invalid", "链接无效"));
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Shell.Toast(L.T("Download.Detail.Link.OpenFailed", "无法打开链接：{0}", ex.Message));
        }
    }

    // ── 星图 ──────────────────────────────────────────────────────────────────

    private ResourceGraphRequest BuildGraphRequest()
    {
        string? targetId = (DetailTargetCombo.SelectedItem as TargetInstance)?.Id;
        string? targetGameVersion = string.IsNullOrWhiteSpace(targetId) ? null : GameVersionOfInstance(targetId);
        string? gameVersion = targetGameVersion ?? _detailGameVersion;
        string? loader;
        if (_detailType is "mod" or "modpack")
        {
            // 星图的根节点是当前选中的版本，依赖解析必须用这个版本自己的加载器 / 游戏版本。
            // 目标实例可以属于另一个加载器（例如 1.20.1-forge 实例下查看 Fabric 模组）：
            // 若把目标实例的 Forge 当成依赖的加载器，未固定 version_id 的前置就会查不到版本、星图缺节点。
            // 用户手动勾选加载器时以勾选为准；默认未勾选时用所选版本自身的加载器，最后才回退到目标实例。
            loader = SelectedLoaders().FirstOrDefault() ?? SelectedVersionLoader() ?? NullIfVanilla(LoaderOfInstance(targetId));
            gameVersion = SelectedVersionGameVersion(targetGameVersion ?? _detailGameVersion) ?? gameVersion;
        }
        else
        {
            loader = LoaderOfInstance(targetId);
            if (loader is null or "vanilla") loader = null;
        }
        return new ResourceGraphRequest(_detailSelectedVersion?.Id, gameVersion, loader);
    }

    private static string? NullIfVanilla(string? loader) => loader is null or "vanilla" ? null : loader;

    /// <summary>当前选中版本自身声明的加载器：未勾选加载器筛选时用于星图分析 / 冲突检查的兜底。</summary>
    private string? SelectedVersionLoader()
    {
        string? loader = _detailSelectedVersion?.Loaders?.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        return string.IsNullOrWhiteSpace(loader) ? null : loader.Trim().ToLowerInvariant();
    }

    /// <summary>当前选中版本声明的游戏版本；优先沿用筛选条件 / 目标实例的版本，其次取版本声明的第一个版本。</summary>
    private string? SelectedVersionGameVersion(string? preferred)
    {
        List<string>? declared = _detailSelectedVersion?.GameVersions;
        if (declared is null || declared.Count == 0) return null;
        if (!string.IsNullOrWhiteSpace(preferred))
        {
            string? match = declared.FirstOrDefault(value => string.Equals(value, preferred, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(match)) return match;
        }
        string? first = declared.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        return string.IsNullOrWhiteSpace(first) ? null : first;
    }

    private static string BuildGraphSignature(ResourceDetailRequest request, ResourceGraphRequest graphRequest) =>
        string.Join("|", request.ProjectId, request.Slug, graphRequest.SelectedVersionId ?? string.Empty, graphRequest.GameVersion ?? string.Empty, graphRequest.Loader ?? string.Empty);

    private async Task LoadDetailGraphAsync(bool force = false)
    {
        ResourceDetailRequest? request = _detailRequest;
        if (request is null) return;
        if (IsCurseForgeSource(request.Source))
        {
            // CurseForge 目录没有依赖图接口：展示现有空状态 UI 与诚实说明，不发起任何星图请求。
            ApplyCurseForgeStarMapUnsupportedState();
            return;
        }
        ResourceGraphRequest graphRequest = BuildGraphRequest();
        string signature = BuildGraphSignature(request, graphRequest);
        if (!force && _detailGraph is not null && string.Equals(_detailGraphSignature, signature, StringComparison.Ordinal))
        {
            DetailStarMapLoading.IsVisible = false;
            ApplyStarMapGraphState(_detailGraph);
            return;
        }
        CancelCts(ref _detailGraphCts);
        _detailGraphCts = new CancellationTokenSource();
        CancellationToken token = _detailGraphCts.Token;
        _detailGraphLoading = true;
        DetailStarMapLoadingText.Text = L.T("Download.Detail.StarMap.Loading", "正在分析依赖关系…");
        DetailStarMapLoading.IsVisible = true;
        DetailStarMapEmpty.IsVisible = false;
        try
        {
            StarMapGraph graph = await _resourceDetailProvider.LoadGraphAsync(request, graphRequest, token);
            if (token.IsCancellationRequested || !ReferenceEquals(_detailRequest, request)) return;
            _detailGraph = graph;
            _detailGraphSignature = signature;
            ApplyStarMapGraphState(graph);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested || !ReferenceEquals(_detailRequest, request)) return;
            _detailGraph = null;
            _detailGraphSignature = string.Empty;
            DetailStarMap.Graph = null;
            DetailStarMapCountText.Text = string.Empty;
            DetailStarMapHintText.Text = string.Empty;
            DetailStarMapEmptyText.Text = L.T("Download.Detail.StarMap.LoadFailed", "依赖星图加载失败：{0}", ex.Message);
            DetailStarMapEmptyHint.Text = L.T("Download.Detail.StarMap.EmptyHint", "可能是网络不可用，或该项目暂时没有可分析的依赖数据。");
            DetailStarMapRetryButton.IsVisible = true;
            DetailStarMapEmpty.IsVisible = true;
        }
        finally
        {
            if (ReferenceEquals(_detailRequest, request))
            {
                _detailGraphLoading = false;
                DetailStarMapLoading.IsVisible = false;
            }
        }
    }

    /// <summary>
    /// 应用一份依赖图到星图：正常有依赖时直接绘制；只有根节点（当前版本没有声明任何依赖）时显示醒目的说明空态，
    /// 避免一大片空画布让用户误以为星图加载失败；加载异常仍由调用方设置错误空态。
    /// </summary>
    private void ApplyStarMapGraphState(StarMapGraph graph)
    {
        DetailStarMap.Graph = graph;
        bool rootOnly = !graph.IsEmpty && graph.Nodes.Count == 0;
        DetailStarMapEmpty.IsVisible = rootOnly;
        DetailStarMapRetryButton.IsVisible = false;
        if (rootOnly)
        {
            DetailStarMapEmptyText.Text = L.T("Download.Detail.StarMap.NoDependencies", "当前版本未声明依赖关系");
            DetailStarMapEmptyHint.Text = L.T("Download.Detail.StarMap.NoDependenciesHint", "前置、可选、不兼容与内嵌依赖均为空，因此星图只包含当前项目。可以切换版本、加载器或目标实例后重新分析。");
        }
        UpdateStarMapFooter();
    }

    private void UpdateStarMapFooter()
    {
        StarMapGraph? graph = _detailGraph;
        int nodeCount = graph?.Nodes.Count ?? 0;
        int edgeCount = graph?.Edges.Count ?? 0;
        DetailStarMapCountText.Text = graph is null || graph.IsEmpty
            ? string.Empty
            : L.T("Download.Detail.StarMap.Count", "{0} 个依赖 · {1} 条连线", nodeCount, edgeCount);
        DetailStarMapHintText.Text = graph is null || graph.IsEmpty
            ? string.Empty
            : nodeCount == 0
                ? L.T("Download.Detail.StarMap.None", "当前版本未声明依赖关系，星图只包含当前项目；切换版本、加载器或目标实例后会重新分析。")
                : L.T("Download.Detail.StarMap.Hint", "滚轮缩放 · 拖拽平移 · 点击节点打开对应项目");
    }

    private void OnStarMapNodeActivated(object? sender, StarMapNode node)
    {
        if (node is null || !node.CanOpen || _detailRequest is null) return;
        if (string.Equals(node.ProjectId, _detailRequest.ProjectId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(node.Key, _detailRequest.ProjectId, StringComparison.OrdinalIgnoreCase)) return;
        var next = new ResourceDetailRequest(
            string.IsNullOrWhiteSpace(node.Source) ? ResourceDetailRequest.ModrinthSource : node.Source,
            node.ProjectId,
            node.Slug ?? string.Empty,
            node.Title,
            string.IsNullOrWhiteSpace(node.Type) ? "mod" : node.Type,
            node.Description ?? string.Empty,
            node.IconUrl ?? string.Empty);
        OpenResourceDetailPage(next, pushHistory: true);
    }

    private void OnStarMapZoomInClick(object? sender, RoutedEventArgs e) => DetailStarMap.ZoomIn();
    private void OnStarMapZoomOutClick(object? sender, RoutedEventArgs e) => DetailStarMap.ZoomOut();
    private void OnStarMapResetViewClick(object? sender, RoutedEventArgs e) => DetailStarMap.ResetView();

    private void OnStarMapRetryClick(object? sender, RoutedEventArgs e)
    {
        if (_detailRequest is null) return;
        _ = LoadDetailGraphAsync(force: true);
    }

    private void OnStarMapZoomChanged(object? sender, EventArgs e) => UpdateStarMapZoomLabel();

    private void UpdateStarMapZoomLabel()
    {
        if (DetailStarMapZoomText is null) return;
        int percent = (int)Math.Round(DetailStarMap.Zoom * 100);
        DetailStarMapZoomText.Text = percent + "%";
    }

    // ── 安装前冲突检查 / 确认浮层 ─────────────────────────────────────────────

    /// <summary>安装前检查：无冲突直接安装；有警告 / 缺失前置 / 硬冲突时弹出确认浮层。</summary>
    private async Task BeginDetailInstallAsync()
    {
        if (_detailRequest is null || _detailProject is null || _detailSelectedVersion is null)
        {
            DetailStatusText.Text = L.T("Download.Detail.NoVersion", "没有匹配的版本，换个游戏版本或加载器试试。");
            return;
        }
        if (_detailInstallBusy) return;
        ResourceDetailRequest currentRequest = _detailRequest;
        ModrinthVersion selected = _detailSelectedVersion;
        string? targetId = (DetailTargetCombo.SelectedItem as TargetInstance)?.Id;
        string? targetName = (DetailTargetCombo.SelectedItem as TargetInstance)?.DisplayName;
        string? gameVersion = string.IsNullOrWhiteSpace(targetId) ? _detailGameVersion : GameVersionOfInstance(targetId) ?? _detailGameVersion;
        string? loader = LoaderOfInstance(targetId);
        if (string.IsNullOrWhiteSpace(targetId) && (string.IsNullOrWhiteSpace(loader) || string.Equals(loader, "vanilla", StringComparison.OrdinalIgnoreCase)) && _detailType is "mod" or "modpack")
        {
            // 目标是共享游戏根目录：按详情页勾选的加载器作为冲突检查基准；默认不勾选时跟随所选版本的加载器。
            loader = SelectedLoaders().FirstOrDefault() ?? SelectedVersionLoader();
        }
        if (string.IsNullOrWhiteSpace(targetId) && string.IsNullOrWhiteSpace(gameVersion))
        {
            gameVersion = _detailGameVersion ?? SelectedGameVersion();
        }
        string displayName = DetailTitleText.Text ?? ChineseResourceName.Display(_detailProject.Title, _detailProject.Slug);
        var plan = new ResourceInstallPlan
        {
            Version = selected,
            Type = _detailType,
            GameVersion = gameVersion,
            Loader = loader,
            DisplayName = displayName,
            TargetInstanceId = targetId,
            ProjectId = currentRequest.ProjectId,
            ProjectTitle = displayName,
            ProjectIconUrl = currentRequest.IconUrl,
            IncludeDependencies = true,
        };
        _pendingInstall = null;
        HideConflictOverlay();

        if (!string.Equals(_detailType, "mod", StringComparison.OrdinalIgnoreCase))
        {
            // 整合包 / 光影 / 资源包：不走模组冲突检查，直接安装。
            await ExecuteInstallPlanAsync(plan);
            return;
        }

        string targetDirectory = ResolveInstallTargetDirectory(plan.Type, targetId);
        InstallConflictRequest checkRequest = BuildConflictRequest(plan, targetDirectory);
        InstallConflictReport report;
        _detailInstallBusy = true;
        DetailInstallButton.IsEnabled = false;
        DetailStatusText.Text = L.T("Download.Detail.Checking", "正在检查模组冲突…");
        try
        {
            CancellationToken token = _detailCts?.Token ?? CancellationToken.None;
            report = await _conflictChecker.CheckAsync(checkRequest, token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            report = InstallConflictReport.Unavailable(ex.Message);
        }
        finally
        {
            _detailInstallBusy = false;
            DetailInstallButton.IsEnabled = true;
        }
        if (!ReferenceEquals(_detailRequest, currentRequest) || !ReferenceEquals(_detailSelectedVersion, selected)) return;
        DetailStatusText.Text = L.T("Download.Detail.Selected", "已选择 {0}", selected.DisplayName);
        if (report.CheckUnavailable)
        {
            DetailStatusText.Text = L.T("Download.Detail.ConflictUnavailable", "冲突检查暂不可用（{0}），继续安装。", report.UnavailableReason ?? "未知错误");
            await ExecuteInstallPlanAsync(plan);
            return;
        }

        bool autoFix = IsAutoFixable(report);
        bool blocking = IsBlocking(report, autoFix);
        bool needsOverlay = report.HasErrors || report.HasWarnings || report.HasMissingDependencies;
        if (!needsOverlay)
        {
            await ExecuteInstallPlanAsync(plan);
            return;
        }
        ShowConflictOverlay(plan, report, autoFix, blocking, targetName);
    }

    private static bool IsAutoFixable(InstallConflictReport report) =>
        report.HasMissingDependencies &&
        report.MissingDependencies.All(dependency => dependency.AutoInstallable) &&
        report.Errors.All(item => string.Equals(item.Kind, nameof(MofuCore.Mods.ModConflictCode.MissingRequiredDependency), StringComparison.Ordinal));

    private static bool IsBlocking(InstallConflictReport report, bool autoFix)
    {
        if (autoFix) return false;
        if (report.HasErrors) return true;
        return report.HasMissingDependencies;
    }

    private static string ResolveInstallTargetDirectory(string type, string? targetInstanceId)
    {
        string gameDirectory = EnsureGameDirectory();
        string contentRoot = gameDirectory;
        if (!string.IsNullOrWhiteSpace(targetInstanceId) && YamlRead.DefaultVersionIsolation)
        {
            contentRoot = Path.Combine(gameDirectory, "versions", targetInstanceId!);
        }
        return Path.Combine(contentRoot, type switch
        {
            "resourcepack" => "resourcepacks",
            "shader" => "shaderpacks",
            _ => "mods",
        });
    }

    private InstallConflictRequest BuildConflictRequest(ResourceInstallPlan plan, string targetDirectory)
    {
        ModrinthVersion version = plan.Version;
        ResourceDetailRequest? request = _detailRequest;
        List<ResourceDependencyInfo> dependencies = version.Dependencies
            .Where(dependency => dependency is not null)
            .Select(dependency => new ResourceDependencyInfo(
                dependency.ProjectId ?? string.Empty,
                dependency.VersionId ?? string.Empty,
                string.IsNullOrWhiteSpace(dependency.DependencyType) ? "required" : dependency.DependencyType,
                dependency.FileName ?? string.Empty))
            .ToList();
        return new InstallConflictRequest
        {
            GameDirectory = EnsureGameDirectory(),
            TargetDirectory = targetDirectory,
            TargetInstanceId = plan.TargetInstanceId,
            Source = request?.Source ?? ResourceDetailRequest.ModrinthSource,
            ProjectId = string.IsNullOrWhiteSpace(plan.ProjectId) ? request?.ProjectId ?? string.Empty : plan.ProjectId,
            ProjectTitle = plan.ProjectTitle,
            ProjectIconUrl = plan.ProjectIconUrl,
            Slug = request?.Slug ?? string.Empty,
            VersionId = version.Id,
            VersionName = version.DisplayName,
            FileName = version.PrimaryFile()?.Filename ?? string.Empty,
            GameVersions = version.GameVersions.ToList(),
            Loaders = version.Loaders.ToList(),
            Dependencies = dependencies,
            GameVersion = plan.GameVersion,
            Loader = plan.Loader,
            ProjectType = plan.Type,
        };
    }

    private void HideConflictOverlay()
    {
        if (InstallConflictOverlay is null) return;
        InstallConflictOverlay.IsVisible = false;
        ConflictListHost.Children.Clear();
        ConflictInstallDepsCheck.IsVisible = false;
        ConflictInstallDepsCheck.IsChecked = true;
        _pendingConflictAutoFix = false;
        _pendingConflictBlocking = false;
        _pendingConflictHasWarnings = false;
        _pendingConflictHasErrors = false;
    }

    private void ShowConflictOverlay(ResourceInstallPlan plan, InstallConflictReport report, bool autoFix, bool blocking, string? targetName)
    {
        _pendingInstall = new PendingInstall(plan, report);
        _pendingConflictAutoFix = autoFix;
        _pendingConflictBlocking = blocking;
        _pendingConflictHasWarnings = report.HasWarnings;
        _pendingConflictHasErrors = report.HasErrors;
        ConflictListHost.Children.Clear();

        string accentKey = blocking ? "NekoDangerBrush" : "NekoWarningBrush";
        string softKey = blocking ? "NekoDangerSoftBrush" : "NekoWarningSoftBrush";
        ConflictIconBadge.Background = ThemeTokens.Brush(softKey);
        ConflictIconGlyph.Kind = "IconWarning";

        string targetText = string.IsNullOrWhiteSpace(targetName) ? L.T("Download.Detail.RootTarget", "游戏根目录") : targetName!;
        string versionText = plan.Version.DisplayName;
        ConflictSummaryText.Text = L.T("Download.Conflict.Summary", "即将安装「{0}」{1} → {2}", plan.DisplayName, versionText, targetText);

        if (blocking)
        {
            ConflictTitleText.Text = L.T("Download.Conflict.Title.Blocked", "检测到安装冲突");
            ConflictSubtitleText.Text = L.T("Download.Conflict.Subtitle.Blocked", "以下问题会阻止安装，请先处理后再试。");
            ConflictConfirmButton.Content = L.T("Download.Conflict.Blocked", "存在冲突，无法安装");
        }
        else if (autoFix && report.HasWarnings)
        {
            ConflictTitleText.Text = L.T("Download.Conflict.Title.Confirm", "安装前确认");
            ConflictSubtitleText.Text = L.T("Download.Conflict.Subtitle.AutoFixWarnings", "发现需要确认的提醒与缺失的必需前置。");
            ConflictConfirmButton.Content = L.T("Download.Conflict.InstallAnywayWithDeps", "仍然安装并补齐前置");
        }
        else if (autoFix)
        {
            ConflictTitleText.Text = L.T("Download.Conflict.Title.NeedsDeps", "需要先安装前置模组");
            ConflictSubtitleText.Text = L.T("Download.Conflict.Subtitle.AutoFix", "缺失的必需前置已列出，确认后将自动一并安装。");
            ConflictConfirmButton.Content = L.T("Download.Conflict.InstallWithDeps", "安装并补齐前置");
        }
        else
        {
            ConflictTitleText.Text = L.T("Download.Conflict.Title.Confirm", "安装前确认");
            ConflictSubtitleText.Text = L.T("Download.Conflict.Subtitle.Warnings", "发现以下提醒，请确认是否继续安装。");
            ConflictConfirmButton.Content = L.T("Download.Conflict.InstallAnyway", "仍然安装");
        }

        bool hasMissingSection = report.HasMissingDependencies;
        List<InstallConflictItem> errorRows = report.Errors
            .Where(item => !hasMissingSection || !string.Equals(item.Kind, nameof(MofuCore.Mods.ModConflictCode.MissingRequiredDependency), StringComparison.Ordinal))
            .ToList();
        if (errorRows.Count > 0)
        {
            ConflictListHost.Children.Add(BuildConflictSectionHeader(L.T("Download.Conflict.Section.Errors", "错误 · {0}", errorRows.Count), "NekoDangerBrush"));
            foreach (InstallConflictItem item in errorRows) ConflictListHost.Children.Add(BuildConflictItemRow(item));
        }
        if (hasMissingSection)
        {
            ConflictListHost.Children.Add(BuildConflictSectionHeader(L.T("Download.Conflict.Section.Missing", "缺失的必需前置 · {0}", report.MissingDependencies.Count), autoFix ? "NekoWarningBrush" : "NekoDangerBrush"));
            foreach (MissingDependencyItem dependency in report.MissingDependencies) ConflictListHost.Children.Add(BuildMissingDependencyRow(dependency, autoFix));
        }
        if (report.HasWarnings)
        {
            ConflictListHost.Children.Add(BuildConflictSectionHeader(L.T("Download.Conflict.Section.Warnings", "警告 · {0}", report.Warnings.Count), "NekoWarningBrush"));
            foreach (InstallConflictItem item in report.Warnings) ConflictListHost.Children.Add(BuildConflictItemRow(item));
        }
        if (report.Infos.Count > 0)
        {
            ConflictListHost.Children.Add(BuildConflictSectionHeader(L.T("Download.Conflict.Section.Infos", "提示 · {0}", report.Infos.Count), "NekoMutedBrush"));
            foreach (InstallConflictItem item in report.Infos) ConflictListHost.Children.Add(BuildConflictItemRow(item));
        }

        ConflictInstallDepsCheck.IsVisible = autoFix && report.HasMissingDependencies;
        ConflictInstallDepsCheck.IsChecked = true;
        ConflictInstallDepsCheck.Content = L.T("Download.Conflict.AutoInstallDeps", "同时自动安装缺失的必需前置");
        UpdateConflictConfirmState();
        InstallConflictOverlay.IsVisible = true;
        try { ConflictCancelButton.Focus(); } catch (Exception) { }
    }

    private void UpdateConflictConfirmState()
    {
        if (_pendingInstall is null) return;
        bool blocked = _pendingConflictBlocking;
        if (!blocked && _pendingConflictAutoFix && ConflictInstallDepsCheck.IsChecked != true)
        {
            ConflictConfirmButton.IsEnabled = false;
            ConflictConfirmButton.Content = L.T("Download.Conflict.NeedDepsChecked", "请先勾选自动安装前置");
            return;
        }
        ConflictConfirmButton.IsEnabled = !blocked;
        if (blocked)
        {
            ConflictConfirmButton.Content = L.T("Download.Conflict.Blocked", "存在冲突，无法安装");
        }
        else if (_pendingConflictAutoFix && _pendingConflictHasWarnings)
        {
            ConflictConfirmButton.Content = L.T("Download.Conflict.InstallAnywayWithDeps", "仍然安装并补齐前置");
        }
        else if (_pendingConflictAutoFix)
        {
            ConflictConfirmButton.Content = L.T("Download.Conflict.InstallWithDeps", "安装并补齐前置");
        }
        else
        {
            ConflictConfirmButton.Content = L.T("Download.Conflict.InstallAnyway", "仍然安装");
        }
    }

    private void OnConflictInstallDepsChanged(object? sender, RoutedEventArgs e)
    {
        if (InstallConflictOverlay.IsVisible) UpdateConflictConfirmState();
    }

    private static TextBlock BuildConflictSectionHeader(string text, string colorKey) => new()
    {
        Text = text,
        FontSize = 11.5,
        FontWeight = FontWeight.SemiBold,
        Foreground = ThemeTokens.Brush(colorKey),
        Margin = new Thickness(2, 4, 0, 0),
    };

    private static Border BuildConflictItemRow(InstallConflictItem item)
    {
        (string accentKey, string softKey, string iconKind, string chipText) = item.Severity switch
        {
            InstallConflictSeverity.Error => ("NekoDangerBrush", "NekoDangerSoftBrush", "IconWarning", L.T("Download.Conflict.Chip.Blocking", "阻断")),
            InstallConflictSeverity.Warning => ("NekoWarningBrush", "NekoWarningSoftBrush", "IconWarning", L.T("Download.Conflict.Chip.Confirm", "需确认")),
            _ => ("NekoAccentBrush", "NekoAccentSoftBrush", "IconFluentInfo", L.T("Download.Conflict.Chip.Info", "提示")),
        };
        IBrush accent = ThemeTokens.Brush(accentKey);
        IBrush soft = item.Severity == InstallConflictSeverity.Info ? ThemeTokens.Brush("NekoFieldSoftBrush") : ThemeTokens.Brush(softKey);
        var titleBlock = new TextBlock
        {
            Text = item.Title,
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
        };
        var detailBlock = new TextBlock
        {
            Text = item.Detail ?? string.Empty,
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
            IsVisible = !string.IsNullOrWhiteSpace(item.Detail),
        };
        var textStack = new StackPanel { Spacing = 3 };
        textStack.Children.Add(titleBlock);
        textStack.Children.Add(detailBlock);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 9 };
        var icon = new IconParkIcon { Kind = iconKind, Width = 15, Height = 15, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 0, 0) };
        Grid.SetColumn(textStack, 1);
        var chip = new Border
        {
            Background = soft,
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(7, 2),
            VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock { Text = chipText, FontSize = 9.5, Foreground = accent, FontWeight = FontWeight.SemiBold },
        };
        Grid.SetColumn(chip, 2);
        grid.Children.Add(icon);
        grid.Children.Add(textStack);
        grid.Children.Add(chip);
        return new Border
        {
            Background = soft,
            BorderBrush = ThemeTokens.WithAlpha(accentKey, 0.35),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(10, 8),
            Child = grid,
        };
    }

    private static Border BuildMissingDependencyRow(MissingDependencyItem dependency, bool autoFix)
    {
        bool canAuto = dependency.AutoInstallable && autoFix;
        string accentKey = canAuto ? "NekoAccentBrush" : "NekoDangerBrush";
        string softKey = canAuto ? "NekoFieldSoftBrush" : "NekoDangerSoftBrush";
        IBrush accent = ThemeTokens.Brush(accentKey);
        IBrush soft = ThemeTokens.Brush(softKey);
        var details = new List<string>();
        if (!string.IsNullOrWhiteSpace(dependency.VersionRange)) details.Add(L.T("Download.Conflict.DependencyRange", "要求版本：{0}", dependency.VersionRange!));
        if (dependency.RequiredBy.Count > 0) details.Add(L.T("Download.Conflict.DependencyRequiredBy", "被 {0} 需要", string.Join("、", dependency.RequiredBy)));
        details.Add(canAuto
            ? L.T("Download.Conflict.DependencyWillInstall", "确认后将自动一并安装此必需前置。")
            : L.T("Download.Conflict.DependencyManual", "无法自动安装，请先手动安装该前置后再试。"));
        var textStack = new StackPanel { Spacing = 3 };
        textStack.Children.Add(new TextBlock
        {
            Text = dependency.DisplayTitle,
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
        });
        textStack.Children.Add(new TextBlock
        {
            Text = string.Join(" ", details),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
        });
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 9 };
        var icon = new IconParkIcon { Kind = "IconFluentPuzzle", Width = 15, Height = 15, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 0, 0) };
        Grid.SetColumn(textStack, 1);
        var chip = new Border
        {
            Background = ThemeTokens.Brush(canAuto ? "NekoAccentSoftBrush" : "NekoDangerSoftBrush"),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(7, 2),
            VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock
            {
                Text = canAuto ? L.T("Download.Conflict.Chip.AutoInstall", "自动安装") : L.T("Download.Conflict.Chip.Manual", "需手动安装"),
                FontSize = 9.5,
                Foreground = accent,
                FontWeight = FontWeight.SemiBold,
            },
        };
        Grid.SetColumn(chip, 2);
        grid.Children.Add(icon);
        grid.Children.Add(textStack);
        grid.Children.Add(chip);
        return new Border
        {
            Background = soft,
            BorderBrush = ThemeTokens.WithAlpha(accentKey, 0.35),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(10, 8),
            Child = grid,
        };
    }

    private void OnConflictCancelClick(object? sender, RoutedEventArgs e)
    {
        if (!InstallConflictOverlay.IsVisible) return;
        HideConflictOverlay();
        _pendingInstall = null;
        DetailStatusText.Text = L.T("Download.Detail.InstallCancelled", "已取消安装");
    }

    private void OnConflictConfirmClick(object? sender, RoutedEventArgs e)
    {
        PendingInstall? pending = _pendingInstall;
        if (pending is null || !ConflictConfirmButton.IsEnabled) return;
        bool includeDeps = _pendingConflictAutoFix && ConflictInstallDepsCheck.IsChecked == true;
        List<MissingDependencyItem> extras = includeDeps
            ? pending.Report.MissingDependencies.Where(dependency => dependency.AutoInstallable).ToList()
            : [];
        ResourceInstallPlan finalPlan = pending.Plan with
        {
            IncludeDependencies = true,
            ExtraDependencies = extras,
        };
        HideConflictOverlay();
        _pendingInstall = null;
        _ = ExecuteInstallPlanAsync(finalPlan);
    }

    private async Task ExecuteInstallPlanAsync(ResourceInstallPlan plan)
    {
        if (InstallExecutor is not null)
        {
            await InstallExecutor(plan);
            return;
        }
        if (IsCurseForgeSource(_detailRequest?.Source))
        {
            // CurseForge 安装：按文件 id 解析下载地址 → 校验 SHA-1 → 原子写入目标目录（或 CF 整合包安装器）。
            await InstallCurseForgeResourceAsync(plan);
            return;
        }
        await InstallResourceAsync(plan.Type, plan.Version, plan.GameVersion, plan.Loader, plan.DisplayName, plan.TargetInstanceId, plan.IncludeDependencies, plan.ExtraDependencies);
    }

    /// <summary>可测试接缝：直接给详情页注入一份冲突报告并走与真实安装相同的确认流程。</summary>
    internal void ShowConflictForTests(ResourceInstallPlan plan, InstallConflictReport report, string? targetName = null)
    {
        bool autoFix = IsAutoFixable(report);
        bool blocking = IsBlocking(report, autoFix);
        ShowConflictOverlay(plan, report, autoFix, blocking, targetName);
    }

    // ── 键盘：Esc 关闭浮层 / ←→ 切换灯箱 ─────────────────────────────────────

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (GalleryPreviewOverlay.IsVisible)
            {
                HideGalleryPreview();
                e.Handled = true;
                return;
            }
            if (InstallConflictOverlay.IsVisible)
            {
                OnConflictCancelClick(null, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
        }
        else if (GalleryPreviewOverlay.IsVisible && e.Key is Key.Left or Key.Right)
        {
            ShowGalleryRelative(e.Key == Key.Left ? -1 : 1);
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }
}
