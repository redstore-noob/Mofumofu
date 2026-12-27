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
    private const int ChangelogPageSize = 5;
    /// <summary>项目级更新日志的全部条目（按发布时间从新到旧；CurseForge 会按需追加已加载的条目）。</summary>
    private readonly List<ResourceChangelogEntry> _changelogEntries = [];
    /// <summary>当前已经渲染的条目数量：Modrinth 每点一次「显示更多」增加一页；CurseForge 为当前已加载的条目数。</summary>
    private int _changelogShown;
    /// <summary>上一次渲染进 DetailChangelogHost 的条目指纹，避免切回标签时重复构建同一份内容。</summary>
    private string _changelogRenderKey = string.Empty;
    /// <summary>当前更新日志条目来自哪一份详情快照；快照换了就重新初始化条目与分页。</summary>
    private ResourceInfoSnapshot? _changelogSeedInfo;
    /// <summary>CurseForge 是否正在拉取一批文件的更新日志。</summary>
    private bool _changelogLoadingMore;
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
        if (DetailChangelogMoreText is not null) DetailChangelogMoreText.Text = L.T("Download.Detail.Changelog.More", "显示更多更新日志");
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
        ResetChangelogState();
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
        ResetChangelogState();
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
        DetailGallerySection.IsVisible = false;
        DetailGalleryList.ItemsSource = null;
        DetailGalleryEmptyText.IsVisible = false;
        DetailGalleryCountText.Text = string.Empty;
        DetailBodyHost.Content = null;
        DetailBodyHost.IsVisible = false;
        DetailBodyEmptyText.IsVisible = false;
        DetailSummaryText.Text = string.Empty;
        ResetChangelogState();
        DetailChangelogExpander.IsVisible = false;
        DetailChangelogExpander.IsExpanded = false;
        DetailChangelogEmpty.IsVisible = false;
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
    }

    /// <summary>清空项目级更新日志的条目、分页与待加载状态（打开另一项目 / 重置信息标签时调用）。</summary>
    private void ResetChangelogState()
    {
        CancelCts(ref _cfChangelogCts);
        _changelogLoadingMore = false;
        _changelogEntries.Clear();
        _changelogShown = 0;
        _changelogRenderKey = string.Empty;
        _changelogSeedInfo = null;
        if (DetailChangelogHost is not null) DetailChangelogHost.Content = null;
        if (DetailChangelogVersionText is not null) DetailChangelogVersionText.Text = string.Empty;
        if (DetailChangelogMoreButton is not null) DetailChangelogMoreButton.IsVisible = false;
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
                ShowInfoError(L.T("Download.Detail.Info.Partial", "详情数据暂不可用，当前显示基础信息。"));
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
        if (IsCurseForgeDetail)
        {
            // 重试时允许重新拉取之前失败或为空的 CF 文件更新日志：清空已尝试标记与旧条目，详情返回后重新按项目汇总。
            CancelCts(ref _cfChangelogCts);
            _changelogLoadingMore = false;
            _cfChangelogAttempted.Clear();
            _changelogSeedInfo = null;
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
            DetailBodyHost.Content = info.BodyIsHtml
                ? MofuHtmlDocument.Render(info.Body)
                : MofuMarkdown.Render(info.Body, document: true);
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

        // 项目级更新日志：汇总所有版本，不随下载版本的选择变化。
        ApplyProjectChangelog(info);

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

    /// <summary>
    /// 项目级更新日志：Modrinth 直接展示所有版本的非空日志；CurseForge 先展示快照里的主文件日志，
    /// 其余文件由 <see cref="EnsureCurseForgeChangelogAsync"/> 按批懒加载。切换下载版本不会重置这里的分页。
    /// </summary>
    private void ApplyProjectChangelog(ResourceInfoSnapshot info)
    {
        if (!ReferenceEquals(_changelogSeedInfo, info))
        {
            _changelogSeedInfo = info;
            _changelogEntries.Clear();
            _changelogRenderKey = string.Empty;
            _changelogShown = 0;
            if (info.ChangelogEntries.Count > 0)
            {
                foreach (ResourceChangelogEntry entry in info.ChangelogEntries)
                {
                    if (entry is null || string.IsNullOrWhiteSpace(entry.Changelog)) continue;
                    _changelogEntries.Add(entry);
                }
            }
            else if (!string.IsNullOrWhiteSpace(info.Changelog))
            {
                // 兼容旧快照（以及 CurseForge Provider 目前只预取主文件日志的快照）：单条日志同样按项目级条目展示。
                _changelogEntries.Add(new ResourceChangelogEntry
                {
                    VersionId = info.ChangelogFileKey ?? string.Empty,
                    Title = string.IsNullOrWhiteSpace(info.ChangelogVersion)
                        ? L.T("Download.Detail.Changelog.Current", "当前版本")
                        : info.ChangelogVersion!,
                    Changelog = info.Changelog!,
                    IsHtml = info.ChangelogIsHtml,
                });
            }
            if (IsCurseForgeDetail && info.HasChangelog && !string.IsNullOrWhiteSpace(info.ChangelogFileKey))
            {
                // 快照里的主文件日志已经拿到，避免懒加载时重复请求同一文件。
                _cfChangelogAttempted.Add(info.ChangelogFileKey!);
            }
            _changelogShown = Math.Min(_changelogEntries.Count, ChangelogPageSize);
        }
        RenderChangelog();
        if (IsCurseForgeDetail) _ = EnsureCurseForgeChangelogAsync();
    }

    /// <summary>按当前条目数、已显示数量与 CurseForge 待加载状态刷新更新日志展开器；不修改下载版本列表。</summary>
    private void RenderChangelog()
    {
        int visible = Math.Min(_changelogShown, _changelogEntries.Count);
        bool cfWaitingForFiles = IsCurseForgeDetail && _detailLoading && _cfFiles.Count == 0;
        bool cfBusy = IsCurseForgeDetail && (_changelogLoadingMore || cfWaitingForFiles);
        bool cfPending = cfBusy || (IsCurseForgeDetail && HasPendingCurseForgeChangelogFiles());

        if (_changelogEntries.Count == 0)
        {
            DetailChangelogExpander.IsExpanded = false;
            DetailChangelogExpander.IsVisible = false;
            DetailChangelogHost.Content = null;
            DetailChangelogMoreButton.IsVisible = false;
            DetailChangelogVersionText.Text = string.Empty;
            _changelogRenderKey = string.Empty;
            DetailChangelogEmpty.IsVisible = _detailInfo is not null && !_detailInfo.IsPartial && !cfPending;
            DetailChangelogEmptyText.Text = L.T("Download.Detail.Changelog.Empty", "该项目暂未提供更新日志");
            return;
        }

        DetailChangelogEmpty.IsVisible = false;
        DetailChangelogTitle.Text = L.T("Download.Detail.Changelog.Title", "更新日志");
        DetailChangelogVersionText.Text = cfPending
            ? L.T("Download.Detail.Changelog.LoadedCount", "已加载 {0} 个版本", _changelogEntries.Count)
            : L.T("Download.Detail.Changelog.Count", "共 {0} 个版本", _changelogEntries.Count);
        ToolTip.SetTip(DetailChangelogVersionText, L.T("Download.Detail.Changelog.CountHint", "汇总该项目所有提供更新日志的版本，与当前选中的下载版本无关"));
        string renderKey = string.Join("\u001f", _changelogEntries.Take(visible).Select(entry =>
            entry.VersionId + "\u001e" + entry.Title + "\u001e" + (entry.IsHtml ? "html" : "md") + "\u001e" + entry.Changelog));
        if (!string.Equals(_changelogRenderKey, renderKey, StringComparison.Ordinal) || DetailChangelogHost.Content is null)
        {
            DetailChangelogHost.Content = BuildChangelogContent(visible);
            _changelogRenderKey = renderKey;
        }
        DetailChangelogExpander.IsVisible = true;
        bool hasMore = visible < _changelogEntries.Count || cfPending;
        DetailChangelogMoreButton.IsVisible = hasMore;
        DetailChangelogMoreButton.IsEnabled = hasMore && !cfBusy;
        DetailChangelogMoreText.Text = cfBusy
            ? L.T("Download.Detail.Changelog.LoadingMore", "正在加载…")
            : L.T("Download.Detail.Changelog.More", "显示更多更新日志");
    }

    /// <summary>把前 count 条日志排成一篇「发行说明集」：每条有独立的版本标题、正文排版与分隔线。</summary>
    private Control BuildChangelogContent(int count)
    {
        var root = new StackPanel { Spacing = 2 };
        for (int i = 0; i < count && i < _changelogEntries.Count; i++)
        {
            ResourceChangelogEntry entry = _changelogEntries[i];
            if (i > 0) root.Children.Add(new Border { Classes = { "md-doc-rule" } });
            var block = new StackPanel { Spacing = 6 };
            string title = string.IsNullOrWhiteSpace(entry.Title)
                ? L.T("Download.Detail.Changelog.Current", "当前版本")
                : entry.Title;
            var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            heading.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 14,
                FontWeight = FontWeight.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                Classes = { "md-doc-title", "changelog-version-title" },
            });
            if (!string.IsNullOrWhiteSpace(entry.VersionType))
            {
                heading.Children.Add(new Border
                {
                    Background = (IBrush?)Application.Current?.FindResource("NekoAccentSoftBrush"),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(7, 2),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = entry.VersionType,
                        FontSize = 10.5,
                        FontWeight = FontWeight.Medium,
                        Foreground = (IBrush?)Application.Current?.FindResource("NekoAccentBrush"),
                    },
                });
            }
            block.Children.Add(heading);
            block.Children.Add(entry.IsHtml
                ? MofuHtmlDocument.Render(entry.Changelog)
                : MofuMarkdown.Render(entry.Changelog, document: true));
            root.Children.Add(block);
        }
        return root;
    }

    /// <summary>「显示更多」：Modrinth 直接展开下一页；CurseForge 再懒加载一批文件的更新日志。</summary>
    private void OnChangelogMoreClick(object? sender, RoutedEventArgs e)
    {
        if (_changelogLoadingMore) return;
        if (IsCurseForgeDetail)
        {
            _ = EnsureCurseForgeChangelogAsync();
            return;
        }
        _changelogShown = Math.Min(_changelogEntries.Count, _changelogShown + ChangelogPageSize);
        RenderChangelog();
    }

    /// <summary>下载标签里切换版本 / 筛选后只同步 CurseForge 懒加载；更新日志与星图都是项目级，不随所选版本变化。</summary>
    private void OnDetailVersionsFiltered()
    {
        if (_detailRequest is null) return;
        if (IsCurseForgeDetail) _ = EnsureCurseForgeChangelogAsync();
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

    /// <summary>星图按项目本身汇总全部版本的依赖声明，与当前选中的下载版本、筛选条件或目标实例无关。</summary>
    private ResourceGraphRequest BuildGraphRequest() => new();

    /// <summary>当前选中版本自身声明的加载器：未勾选加载器筛选时用于安装冲突检查的兜底。</summary>
    private string? SelectedVersionLoader()
    {
        string? loader = _detailSelectedVersion?.Loaders?.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        return string.IsNullOrWhiteSpace(loader) ? null : loader.Trim().ToLowerInvariant();
    }

    private static string BuildGraphSignature(ResourceDetailRequest request) =>
        string.Join("|", request.Source ?? string.Empty, request.ProjectId, request.Slug);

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
        string signature = BuildGraphSignature(request);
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
        DetailStarMapLoadingText.Text = L.T("Download.Detail.StarMap.Loading", "正在汇总全部版本的依赖关系…");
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
    /// 应用一份项目级依赖图到星图：正常有依赖时直接绘制；汇总全部版本后仍未发现任何依赖时显示醒目的说明空态，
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
            DetailStarMapEmptyText.Text = L.T("Download.Detail.StarMap.NoDependencies", "该项目未声明任何依赖关系");
            DetailStarMapEmptyHint.Text = L.T("Download.Detail.StarMap.NoDependenciesHint", "已汇总所有版本的依赖声明；星图只包含当前项目本身。");
        }
        UpdateStarMapFooter();
    }

    private void UpdateStarMapFooter()
    {
        StarMapGraph? graph = _detailGraph;
        int nodeCount = graph?.Nodes.Count ?? 0;
        int edgeCount = graph?.Edges.Count ?? 0;
        bool truncated = graph?.Truncated == true;
        DetailStarMapCountText.Text = graph is null || graph.IsEmpty
            ? string.Empty
            : truncated
                ? L.T("Download.Detail.StarMap.CountTruncated", "{0}+ 个依赖 · {1} 条连线", nodeCount, edgeCount)
                : L.T("Download.Detail.StarMap.Count", "{0} 个依赖 · {1} 条连线", nodeCount, edgeCount);
        DetailStarMapHintText.Text = graph is null || graph.IsEmpty
            ? string.Empty
            : nodeCount == 0
                ? L.T("Download.Detail.StarMap.None", "汇总全部版本后未发现任何依赖；星图只包含当前项目本身。")
                : truncated
                    ? L.T("Download.Detail.StarMap.TruncatedHint", "汇总全部版本，仅展示前 {0} 个依赖 · 滚轮缩放 · 拖拽平移 · 点击节点打开对应项目", nodeCount)
                    : L.T("Download.Detail.StarMap.Hint", "汇总全部版本 · 滚轮缩放 · 拖拽平移 · 点击节点打开对应项目");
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


    /// <summary>星图自绘画布跟随 ActualThemeVariant；这里同步它外层的浮层、工具条与空状态，深色保持原配色。</summary>
    private void ApplyStarMapTheme()
    {
        if (DetailStarMapToolbar is null) return;
        bool light = ThemeManager.IsLight;
        static IBrush Brush(string hex) => new SolidColorBrush(Color.Parse(hex));

        DetailStarMapToolbar.Background = Brush(light ? "#E8FFFFFF" : "#D90F1A2E");
        DetailStarMapToolbar.BorderBrush = Brush(light ? "#33436CA8" : "#33FFFFFF");
        DetailStarMapZoomText.Foreground = Brush(light ? "#2A426B" : "#DCE8FF");
        foreach (Button button in new[] { DetailStarMapZoomOutButton, DetailStarMapZoomInButton, DetailStarMapResetButton })
        {
            button.Classes.Set("light", light);
            // 自绘画布是瞬间换色的，工具条图标也去掉颜色过渡并写入本地值：
            // 一方面避免 OreUI 的按钮覆盖样式压过类选择器，另一方面不会出现夜空已变亮、图标还停留在浅色中间帧的低对比状态。
            button.Transitions = null;
            button.Foreground = Brush(light ? "#2A426B" : "#DCE8FF");
        }

        // 重试按钮同样叠在会瞬间换色的浮层上；保留 OreUI 的前景色过渡会让文字短暂淡成接近背景的灰色。
        DetailStarMapRetryButton.Transitions = null;

        DetailStarMapLoading.Background = Brush(light ? "#E6F4F8FF" : "#CC0A1120");
        DetailStarMapLoadingText.Foreground = Brush(light ? "#455E85" : "#C7D6EF");
        DetailStarMapEmpty.Background = Brush(light ? "#E6F4F8FF" : "#CC0A1120");
        DetailStarMapEmptyIconHost.Background = Brush(light ? "#162C64B4" : "#1AFFFFFF");
        DetailStarMapEmptyText.Foreground = Brush(light ? "#1B2E4F" : "#EEF4FF");
        DetailStarMapEmptyHint.Foreground = Brush(light ? "#586E91" : "#A8BBD8");
        DetailStarMapRetryButton.Foreground = Brush(light ? "#285AAB" : "#EEF4FF");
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
        if (autoFix && !report.HasWarnings)
        {
            // 只缺必需前置时不再让用户二次确认：点击安装后直接连同前置一起安装。
            // 仍有警告 / 硬冲突时保留确认浮层，由用户明确决定是否继续。
            DetailStatusText.Text = L.T("Download.Detail.AutoInstallingWithDeps", "正在自动安装「{0}」并补齐必需前置…", plan.DisplayName);
            await ExecuteInstallPlanAsync(WithAutoDependencies(plan, report));
            return;
        }
        if (!needsOverlay)
        {
            await ExecuteInstallPlanAsync(plan);
            return;
        }
        ShowConflictOverlay(plan, report, autoFix, blocking, targetName);
    }

    /// <summary>把仅缺必需前置的报告合并进安装计划：递归下载由各来源的安装器按 IncludeDependencies 处理。</summary>
    private static ResourceInstallPlan WithAutoDependencies(ResourceInstallPlan plan, InstallConflictReport report) => plan with
    {
        IncludeDependencies = true,
        ExtraDependencies = report.MissingDependencies.Where(dependency => dependency.AutoInstallable).ToList(),
    };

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
