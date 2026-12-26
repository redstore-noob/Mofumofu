using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MofuCore.Servers;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views.Widgets;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

public partial class OnlineView : UserControl
{
    private readonly MofuCore.OnlineGame.Terracotta _terracotta = new();

    private bool _initialized;
    private bool _roomReady;
    private bool _serviceRunning;
    private int _providerIndex;
    private string _servicePath = string.Empty;

    /// <summary>实际交给陶瓦联机的可执行文件路径（与服务卡片上显示的路径同源）。</summary>
    private string _servicePathSource = string.Empty;

    // ── 已保存的服务器（当前实例的 servers.dat）状态 ──
    private readonly List<ServerListRow> _savedServerRows = new();
    private InstanceServerListService? _serverListService;
    private string _savedServersSignature = string.Empty;
    private int _selectedServerIndex = -1;
    private int _pendingDeleteServerIndex = -1;
    private bool _suppressServerListEvents;
    private bool _attachedForServers;
    private bool _gameStateSubscribed;
    private int _pingGeneration;

    public OnlineView()
    {
        InitializeComponent();
        HostTab.Header = L.T("Pages.Online.Tab.Host", "开房");
        JoinTab.Header = L.T("Pages.Online.Tab.Join", "进房");
        JoinFormatHint.Text = L.T("Pages.Online.Join.FormatHint",
            "房间码由房主提供，以 U/ 开头，例如 U/7F2A-9C31-D40E。");
        LoadProviderData();
        NicknameBox.Text = LocalSettings.Current.SelectedAccountName ?? string.Empty;
        OnlinePlayersText.Text = "0";
        ApplyServiceState();
        UpdateProviderDisplay();
        ReloadSavedServers(keepSelection: false, announce: false);
        _initialized = true;

        AttachedToVisualTree += (_, _) => PlayEnterAnimation();
    }

    private void PlayEnterAnimation()
    {
        UiAnimations.Reset(BodyGrid);
        UiAnimations.FadeSlideIn(BodyGrid, 0.99, 10, 200);
    }

    private static void AnimateAppear(Control? target, double fromScale = 0.99, double offsetY = 8)
    {
        if (target is null) return;

        UiAnimations.Reset(target);
        UiAnimations.FadeSlideIn(target, fromScale, offsetY, 170);
    }

    private static readonly OnlineProvider TerracottaProvider = new(
        "terracotta", "陶瓦联机",
        "基于 Terracotta 的虚拟局域网联机，房主需要安装 Terracotta。",
        "https://github.com/burningtnt/Terracotta", false, true,
        "房主需要安装 Terracotta 并安装联机模组。", "房主会给你一个 U/ 开头的房间码。");

    private static OnlineProvider? ProviderAt(int index) => index == 0 ? TerracottaProvider : null;

    private object? FindRes(string key) =>
        (this.TryFindResource(key, out var local) ? local : null)
        ?? (Application.Current is { } app && app.TryFindResource(key, out var global) ? global : null);

    private void LoadProviderData()
    {
        var terracotta = ProviderAt(0);
        if (terracotta is not null)
        {
            MofuCore.OnlineGame.TerracottaProviderInfo info = _terracotta.GetInfo();
            MofuCore.OnlineGame.TerracottaRuntime runtime = _terracotta.GetRuntime();
            TerracottaName.Text = ProviderText(terracotta, "Name", terracotta.Name);
            TerracottaSummary.Text = ProviderText(terracotta, "Summary", info.Summary);
            TerracottaNote.Text = ProviderText(terracotta, "HostNote", info.HostNote);
            TerracottaReadyBadgeText.Text = info.Ready
                ? L.T("Pages.Online.Badge.Available", "可用")
                : L.T("Pages.Online.Badge.NotReady", "未就绪");
            TerracottaReadyBadgeText.Foreground = (IBrush?)FindRes(
                info.Ready ? "NekoSuccessBrush" : "NekoWarningBrush");
            TerracottaModBadge.IsVisible = terracotta.NeedsMod;
            TerracottaReadyBadgeText.Text = info.Ready
                ? L.T("Pages.Online.Badge.Available", "可用")
                : L.T("Pages.Online.Badge.NotReady", "未就绪");
            _servicePath = runtime.Binary;
        }

        _terracotta.StatusChanged = status => Dispatcher.UIThread.Post(() => ApplyTerracottaStatus(status));
        _terracotta.Log = line => Debug.WriteLine("[terracotta] " + line);

    }

    /// <summary>供应商专名/介绍按 id 走语言包，MockData 里的中文只作兜底（数据文件不翻译）。</summary>
    private static string ProviderText(OnlineProvider provider, string field, string fallback)
    {
        var prefix = provider.Id switch
        {
            "terracotta" => "Pages.Online.Provider.Terracotta.",
            _ => string.Empty,
        };

        return prefix.Length == 0 ? fallback : L.T(prefix + field, fallback);
    }

    private static string ProviderName(OnlineProvider? provider, string fallback)
    {
        return provider is null ? fallback : ProviderText(provider, "Name", provider.Name);
    }

    private void UpdateProviderDisplay()
    {
        var provider = ProviderAt(_providerIndex);
        if (provider is not null)
        {
            ServiceTitle.Text = ProviderName(provider, provider.Name);
        }

        ProviderCombo.SelectedIndex = _providerIndex;
    }

    private void SetRoomState(bool ready, string code, string address, bool joined)
    {
        _roomReady = ready;
        var provider = ProviderAt(_providerIndex);
        var providerName = ProviderName(provider, L.T("Pages.Online.Provider.Fallback", "联机"));

        TerracottaReady.IsVisible = ready;
        HostCreateRoomButton.IsVisible = !ready;
        HostCreateRoomButton.IsEnabled = !ready;

        // 房间状态卡片两个标签共用：进房成功就切到「进房」，开房成功留在「开房」
        RoomTitle.Text = joined
            ? L.T("Pages.Online.Room.Theirs", "已加入的房间")
            : L.T("Pages.Online.Room.Mine", "我的房间");
        if (ready)
        {
            ModeTabs.SelectedIndex = joined ? 1 : 0;
        }

        if (ready)
        {
            var time = DateTime.Now.ToString("HH:mm:ss");
            var detail = joined
                ? L.T("Pages.Online.Detail.Joined", "已加入房间 · 开始于 {0}", time)
                : L.T("Pages.Online.Detail.Hosted", "房间已就绪 · 开始于 {0}", time);

            TerracottaCode.Text = code;
            TerracottaAddress.Text = address;
            TerracottaDetail.Text = detail;

            SessionHint.Text = joined
                ? L.T("Pages.Online.Session.Joined", "房客 · {0} · {1}", providerName, code)
                : L.T("Pages.Online.Session.Host", "房主 · {0} · 把房间码发给房客", providerName);

            AnimateAppear(TerracottaReady);
        }
        else
        {
            SessionHint.Text = L.T("Pages.Online.Session.None", "尚未创建或加入房间");
        }

    }

    private void ApplyServiceState()
    {
        MofuCore.OnlineGame.TerracottaRuntime runtime = _terracotta.GetRuntime();
        _serviceRunning = runtime.Running;
        // 始终以本次解析结果为准：二进制被删除后不能还沿用上次的旧路径来显示/保存。
        _servicePath = runtime.Binary;

        ServiceStatusText.Text = _serviceRunning
            ? L.T("Pages.Online.Service.Running", "后台服务：已运行")
            : L.T("Pages.Online.Service.NotRunning", "后台服务：未运行");
        ServiceStatusText.Foreground = (IBrush?)FindRes(
            _serviceRunning ? "NekoSuccessBrush" : "NekoMutedBrush");
        bool hasPath = !string.IsNullOrWhiteSpace(_servicePath);
        ServicePathText.Text = hasPath ? _servicePath : string.Empty;
        ServicePathHint.IsVisible = !hasPath;
        // 只有真实路径才交给 Terracotta.BinaryPath；没检测到就是空，不能把界面提示文案当路径。
        _servicePathSource = hasPath ? _servicePath : string.Empty;
        AutoInstallButton.IsVisible = !_serviceRunning;
    }

    private void OnRefreshClick(object? sender, RoutedEventArgs e)
    {
        LoadProviderData();
        UpdateProviderDisplay();
        ApplyServiceState();
        ReloadSavedServers(keepSelection: true, announce: false);
        Shell.Toast(L.T("Pages.Online.Toast.Refreshed", "联机状态已刷新"));
    }

    private void OnToggleSettingsClick(object? sender, RoutedEventArgs e)
    {
        bool expand = !SettingsBody.IsVisible;
        SettingsBody.IsVisible = expand;
        SettingsDivider.IsVisible = expand;
        SettingsChevron.Kind = expand ? "IconChevronDown" : "IconChevronRight";

        if (expand)
        {
            AnimateAppear(SettingsBody, 0.98, 10);
        }

        SettingsPanel.BringIntoView();

        Shell.Toast(expand
            ? L.T("Pages.Online.Toast.SettingsShown", "已展开联机设置")
            : L.T("Pages.Online.Toast.SettingsHidden", "已收起联机设置"));
    }

    private void OnProviderHomepageClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string url }) return;

        bool opened = OpenLinkBrowser.TryOpen(url, out string error);
        Shell.Toast(opened
            ? L.T("Pages.Online.Toast.HomeOpened", "已在浏览器打开项目主页")
            : L.T("Pages.Online.Toast.HomeOpenFailed", "打开项目主页失败：{0}", error));
    }

    private async void OnCreateTerracottaClick(object? sender, RoutedEventArgs e)
    {
        _providerIndex = 0;
        UpdateProviderDisplay();
        _terracotta.BinaryPath = _servicePathSource.Trim();
        try
        {
            await _terracotta.HostAsync((NicknameBox.Text ?? string.Empty).Trim());
        }
        catch (Exception ex)
        {
            Shell.Toast(L.T("Pages.Online.Toast.HostFailed", "创建房间失败：{0}", ex.Message));
        }
    }

    /// <summary>开房页上的「进房」入口：只是切到进房标签，不直接加入。</summary>
    private void OnGoJoinClick(object? sender, RoutedEventArgs e) => ModeTabs.SelectedIndex = 1;

    private async void OnExitRoomClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            await _terracotta.LeaveAsync();
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[terracotta] leave failed: " + ex.Message);
        }

        SetRoomState(false, string.Empty, string.Empty, joined: false);
        JoinCodeBox.Text = string.Empty;
        Shell.Toast(L.T("Pages.Online.Toast.LeftRoom", "已退出房间"));
    }

    private async void OnJoinRoomClick(object? sender, RoutedEventArgs e)
    {
        var input = (JoinCodeBox.Text ?? string.Empty).Trim();
        if (input.Length == 0)
        {
            Shell.Toast(L.T("Pages.Online.Toast.NeedInput", "请输入房间码"));
            return;
        }

        if (!input.StartsWith("U/", StringComparison.OrdinalIgnoreCase))
        {
            Shell.Toast(L.T("Pages.Online.Toast.BadFormat",
                "房间码格式不正确，应以 U/ 开头，例如 U/7F2A-9C31-D40E"));
            return;
        }

        _terracotta.BinaryPath = _servicePathSource.Trim();
        try
        {
            await _terracotta.JoinAsync(input, (NicknameBox.Text ?? string.Empty).Trim());
            Shell.Toast(L.T("Pages.Online.Toast.Joined", "正在加入房间：{0}", input));
        }
        catch (Exception ex)
        {
            Shell.Toast(L.T("Pages.Online.Toast.JoinFailed", "加入房间失败：{0}", ex.Message));
        }
    }

    private void OnSaveSettingsClick(object? sender, RoutedEventArgs e)
    {
        _terracotta.BinaryPath = _servicePathSource.Trim();
        LoadProviderData();
        UpdateProviderDisplay();
        Shell.Toast(L.T("Pages.Online.Toast.SettingsSaved", "联机设置已保存"));
    }

    private void ApplyTerracottaStatus(MofuCore.OnlineGame.TerracottaStatus status)
    {
        TerracottaDetail.Text = string.IsNullOrWhiteSpace(status.Phase) ? status.Tip : status.Phase;
        OnlinePlayersText.Text = status.Players.Count.ToString();

        if (status.State is MofuCore.OnlineGame.Terracotta.StateHosting or MofuCore.OnlineGame.Terracotta.StateJoined)
        {
            string code = MofuCore.OnlineGame.RoomCode.FormatForDisplay(status.Room);
            string address = string.IsNullOrWhiteSpace(status.Address) ? status.LocalAddress : status.Address;
            SetRoomState(true, code, address, status.State == MofuCore.OnlineGame.Terracotta.StateJoined);
            JoinCodeBox.Text = code;
            return;
        }

        if (status.State == MofuCore.OnlineGame.Terracotta.StateError)
        {
            SetRoomState(false, string.Empty, string.Empty, joined: false);
            Shell.Toast(L.T("Pages.Online.Toast.HostFailed", "创建房间失败：{0}",
                string.IsNullOrWhiteSpace(status.Error) ? status.Tip : status.Error));
        }
    }

    private void OnProviderChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_initialized) return;

        _providerIndex = ProviderCombo.SelectedIndex < 0 ? 0 : ProviderCombo.SelectedIndex;

        // 换供应商会失效当前房间，直接退出，避免两套状态打架
        if (_roomReady)
        {
            SetRoomState(false, string.Empty, string.Empty, joined: false);
            JoinCodeBox.Text = string.Empty;
        }

        UpdateProviderDisplay();

        var provider = ProviderAt(_providerIndex);
        Shell.Toast(L.T("Pages.Online.Toast.ProviderSwitched", "已切换供应商：{0}",
            ProviderName(provider, L.T("Pages.Online.Provider.Unknown", "未知"))));
    }

    private async void OnAutoInstallClick(object? sender, RoutedEventArgs e)
    {
        AutoInstallButton.IsEnabled = false;
        var task = DownloadTaskService.Start(
            L.T("Pages.Online.Service.TaskTitle", "陶瓦联机组件"),
            L.T("Pages.Online.Service.Downloading", "正在下载…"));
        try
        {
            MofuCore.OnlineGame.TerracottaInstallResult result = await _terracotta.InstallAsync();
            if (result.ManualHint.Length > 0)
            {
                task.Fail(result.ManualHint);
                Shell.Toast(result.ManualHint);
                return;
            }

            _servicePath = result.Path;
            task.Complete(L.T("Pages.Online.Toast.Downloaded", "已下载陶瓦联机：{0}", result.Path));
            ApplyServiceState();
            Shell.Toast(L.T("Pages.Online.Toast.Downloaded", "已下载陶瓦联机：{0}", result.Path));
        }
        catch (Exception ex)
        {
            task.Fail(ex.Message);
            Shell.Toast(L.T("Pages.Online.Toast.InstallFailed", "自动安装失败：{0}", ex.Message));
        }
        finally
        {
            AutoInstallButton.IsEnabled = true;
        }
    }

    private async void OnPickExecutableClick(object? sender, RoutedEventArgs e)
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null) return;

        var files = await storage.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
        {
            Title = L.T("Pages.Online.PickExecutable", "选择 terracotta 可执行文件"),
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new Avalonia.Platform.Storage.FilePickerFileType("Terracotta")
                {
                    Patterns = new[] { "terracotta*.exe", "*.exe" },
                },
            },
        });

        if (files.Count == 0) return;
        string? path = files[0].TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;

        _terracotta.BinaryPath = path;
        _servicePath = path;
        ApplyServiceState();
        LoadProviderData();
        Shell.Toast(L.T("Pages.Online.Toast.ExecutablePicked", "已选择可执行文件：{0}", path));
    }

    private void OnRecheckServiceClick(object? sender, RoutedEventArgs e)
    {
        ApplyServiceState();
        Shell.Toast(_serviceRunning
            ? L.T("Pages.Online.Toast.ServiceOk", "后台服务运行正常")
            : L.T("Pages.Online.Toast.ServiceMissing", "未检测到后台服务，请先「自动下载并安装」"));
    }

    private async void OnStopServiceClick(object? sender, RoutedEventArgs e)
    {
        if (!_serviceRunning)
        {
            Shell.Toast(L.T("Pages.Online.Toast.ServiceNotRunning", "后台服务本来就未运行"));
            return;
        }

        try
        {
            await _terracotta.ShutdownAsync();
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[terracotta] shutdown failed: " + ex.Message);
        }

        ApplyServiceState();
        Shell.Toast(L.T("Pages.Online.Toast.ServiceStopped", "后台服务已关闭"));
    }

    // ── 已保存的服务器（当前实例的 servers.dat）──────────────────────────────

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attachedForServers = true;
        if (!_gameStateSubscribed)
        {
            GameState.Changed += OnGameStateChangedForServers;
            _gameStateSubscribed = true;
        }

        // 页面可能来自缓存：每次回到页面都重新读取当前实例的 servers.dat，吸收游戏内或其它程序的修改。
        ReloadSavedServers(keepSelection: true, announce: false);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attachedForServers = false;
        if (_gameStateSubscribed)
        {
            GameState.Changed -= OnGameStateChangedForServers;
            _gameStateSubscribed = false;
        }

        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty && change.GetNewValue<bool>() && _attachedForServers)
        {
            // 页面被停用（仍挂在树上但隐藏）期间实例可能已切换或在游戏里改了列表；重新显示时以磁盘为准。
            ReloadSavedServers(keepSelection: true, announce: false);
        }
    }

    private void OnGameStateChangedForServers()
    {
        if (!_attachedForServers || !IsVisible) return;

        // 底栏切换实例后，服务器列表跟着切到新实例；非法 ID / 无实例由 Reload 内部兜底。
        ReloadSavedServers(keepSelection: false, announce: false);
    }

    private ServerListEntry? SelectedServerEntry
    {
        get
        {
            InstanceServerListService? service = _serverListService;
            if (service is null || _selectedServerIndex < 0 || _selectedServerIndex >= service.Entries.Count)
            {
                return null;
            }

            return service.Entries[_selectedServerIndex];
        }
    }

    /// <summary>重新解析当前实例并加载（或刷新）它的 servers.dat，然后把整个卡片状态重绘一遍。</summary>
    private void ReloadSavedServers(bool keepSelection, bool announce)
    {
        string root = InstanceCatalog.ResolveGameDirectory();
        bool isolated = MofuCore.Config.YamlRead.DefaultVersionIsolation;
        string instanceId = GameState.HasSelectedVersion ? (GameState.SelectedVersion ?? string.Empty).Trim() : string.Empty;

        if (instanceId.Length == 0)
        {
            _serverListService = null;
            _savedServersSignature = string.Empty;
            _selectedServerIndex = -1;
            _pendingDeleteServerIndex = -1;
            SavedServersInstanceText.Text = L.T("Online.Servers.NoInstance", "未选择实例");
            RenderSavedServers();
            if (announce)
            {
                Shell.Toast(L.T("Online.Servers.NoInstanceToast", "未选择实例，无法管理服务器列表"));
            }

            return;
        }

        try
        {
            string path = InstanceServerListService.ResolveServersDatPath(root, instanceId, isolated);
            string signature = path + "|" + (isolated ? "1" : "0");
            if (_serverListService is null || !string.Equals(_savedServersSignature, signature, StringComparison.Ordinal))
            {
                _serverListService = InstanceServerListService.ForInstance(root, instanceId, isolated);
                _savedServersSignature = signature;
                keepSelection = false;
            }
            else
            {
                _serverListService.Refresh();
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // 实例 ID 非法等极端情况：按未选择实例处理，绝不触碰磁盘上的任何文件。
            Debug.WriteLine("[online] servers.dat path rejected: " + ex.Message);
            _serverListService = null;
            _savedServersSignature = string.Empty;
            _selectedServerIndex = -1;
            _pendingDeleteServerIndex = -1;
            SavedServersInstanceText.Text = L.T("Online.Servers.NoInstance", "未选择实例");
            RenderSavedServers();
            if (announce)
            {
                Shell.Toast(L.T("Online.Servers.Toast.OperationFailed", "操作失败：{0}", ex.Message));
            }

            return;
        }

        SavedServersInstanceText.Text = L.T("Online.Servers.InstanceChip", "实例：{0}", instanceId);
        if (!keepSelection)
        {
            _selectedServerIndex = -1;
            _pendingDeleteServerIndex = -1;
        }

        RenderSavedServers();

        if (announce)
        {
            InstanceServerListService? service = _serverListService;
            if (service is { HasError: false })
            {
                Shell.Toast(L.T("Online.Servers.Reloaded", "服务器列表已重新加载"));
            }
            else if (service is not null)
            {
                Shell.Toast(L.T("Online.Servers.Toast.OperationFailed", "操作失败：{0}", ErrorTitle(service.ErrorKind)));
            }
        }
    }

    /// <summary>根据服务状态重绘：错误面板、空状态、列表行、选中态、删除确认与表单可用性。</summary>
    private void RenderSavedServers()
    {
        InstanceServerListService? service = _serverListService;
        List<ServerListRow> rows = BuildServerRows(service);
        ApplyServerRows(rows);

        bool noInstance = service is null;
        bool hasError = service is { HasError: true };
        bool hasRows = rows.Count > 0;

        SavedServersReloadButton.IsEnabled = !noInstance;
        SavedServersCountText.Text = noInstance || hasError
            ? string.Empty
            : L.T("Online.Servers.Count", "{0} 个服务器", rows.Count);

        if (hasError)
        {
            SavedServersErrorTitle.Text = ErrorTitle(service!.ErrorKind);
            string detail = service.ErrorDetail ?? string.Empty;
            SavedServersErrorDetail.Text = detail.Length == 0
                ? string.Empty
                : L.T("Online.Servers.Error.Detail", "详细信息：{0}", detail);
            SavedServersErrorDetail.IsVisible = detail.Length > 0;
            SavedServersErrorPanel.IsVisible = true;
        }
        else
        {
            SavedServersErrorPanel.IsVisible = false;
            SavedServersErrorTitle.Text = string.Empty;
            SavedServersErrorDetail.Text = string.Empty;
            SavedServersErrorDetail.IsVisible = false;
        }

        SavedServersList.IsVisible = hasRows;
        SavedServersEmptyText.IsVisible = !hasRows && !hasError;
        SavedServersEmptyText.Text = noInstance
            ? L.T("Online.Servers.InstanceUnavailable",
                "未选择实例。请先在底栏或实例页选择一个实例，再管理它的 servers.dat 服务器列表。")
            : L.T("Online.Servers.Empty",
                "这个实例还没有保存的服务器；在下面填写名称和地址添加第一个。");

        if (_selectedServerIndex < 0 || _selectedServerIndex >= rows.Count)
        {
            _selectedServerIndex = -1;
        }

        if (_pendingDeleteServerIndex < 0 || _pendingDeleteServerIndex >= rows.Count)
        {
            _pendingDeleteServerIndex = -1;
        }

        bool previous = _suppressServerListEvents;
        _suppressServerListEvents = true;
        try
        {
            SavedServersList.SelectedIndex = _selectedServerIndex;
        }
        finally
        {
            _suppressServerListEvents = previous;
        }

        ShowFormError(null);
        UpdateDeleteConfirmPanel();
        ResetPingStatus();
        ApplyServerSelectionToForm();
    }

    private List<ServerListRow> BuildServerRows(InstanceServerListService? service)
    {
        var rows = new List<ServerListRow>();
        if (service is null) return rows;

        string unnamed = L.T("Online.Servers.Unnamed", "（未命名）");
        string policyEnabled = L.T("Online.Servers.PackPolicyBadge.Enabled", "资源包：允许");
        string policyDisabled = L.T("Online.Servers.PackPolicyBadge.Disabled", "资源包：拒绝");
        string hidden = L.T("Online.Servers.HiddenBadge", "已隐藏");
        bool canEdit = service.CanEdit;
        foreach (ServerListEntry entry in service.Entries)
        {
            string fallbackName = string.IsNullOrWhiteSpace(entry.Address) ? unnamed : entry.Address;
            string policyBadge = entry.PackPolicy switch
            {
                ServerPackPolicy.Enabled => policyEnabled,
                ServerPackPolicy.Disabled => policyDisabled,
                _ => string.Empty,
            };
            rows.Add(new ServerListRow(
                entry,
                fallbackName,
                "—",
                policyBadge,
                entry.Hidden ? hidden : string.Empty,
                canEdit));
        }

        return rows;
    }

    private void ApplyServerRows(List<ServerListRow> rows)
    {
        bool previous = _suppressServerListEvents;
        _suppressServerListEvents = true;
        try
        {
            SavedServersList.ItemsSource = null;
            SavedServersList.SelectedIndex = -1;
            foreach (ServerListRow old in _savedServerRows)
            {
                old.Dispose();
            }

            _savedServerRows.Clear();
            _savedServerRows.AddRange(rows);
            SavedServersList.ItemsSource = _savedServerRows;
        }
        finally
        {
            _suppressServerListEvents = previous;
        }
    }

    private void ApplyServerSelectionToForm()
    {
        InstanceServerListService? service = _serverListService;
        ServerListEntry? entry = SelectedServerEntry;
        bool editing = entry is not null;
        bool canEdit = service is { CanEdit: true };

        SavedServersFormTitle.Text = editing
            ? L.T("Online.Servers.EditTitle", "编辑服务器")
            : L.T("Online.Servers.AddTitle", "添加服务器");
        SavedServerCancelEditButton.IsVisible = editing;
        SavedServerSubmitButton.Content = editing
            ? L.T("Online.Servers.SaveEdit", "保存修改")
            : L.T("Common.Add", "添加");
        SavedServerForm.IsEnabled = canEdit;
        SavedServerSubmitButton.IsEnabled = canEdit;

        if (editing)
        {
            SavedServerNameBox.Text = entry!.Name;
            SavedServerAddressBox.Text = entry.Address;
            SavedServerPackCombo.SelectedIndex = entry.PackPolicy switch
            {
                ServerPackPolicy.Enabled => 1,
                ServerPackPolicy.Disabled => 2,
                _ => 0,
            };
        }
        else
        {
            SavedServerNameBox.Text = string.Empty;
            SavedServerAddressBox.Text = string.Empty;
            SavedServerPackCombo.SelectedIndex = 0;
        }
    }

    private void ResetPingStatus()
    {
        // 递增代号让仍在路上的 ping 结果作废，避免把上一个服务器的延迟写到新选中的行上。
        _pingGeneration++;
        SavedServerPingText.Text = string.Empty;
        SavedServerPingText.Foreground = (IBrush?)FindRes("NekoMutedBrush");
        bool hasSelection = SelectedServerEntry is not null;
        SavedServerPingButton.IsEnabled = hasSelection;
        SavedServerJoinButton.IsEnabled = hasSelection;
    }

    private void ShowFormError(string? message)
    {
        SavedServerFormError.Text = message ?? string.Empty;
        SavedServerFormError.IsVisible = !string.IsNullOrEmpty(message);
    }

    private void UpdateDeleteConfirmPanel()
    {
        InstanceServerListService? service = _serverListService;
        if (_pendingDeleteServerIndex < 0 || service is null || !service.CanEdit
            || _pendingDeleteServerIndex >= service.Entries.Count)
        {
            _pendingDeleteServerIndex = -1;
            SavedServersConfirmPanel.IsVisible = false;
            SavedServersConfirmText.Text = string.Empty;
            return;
        }

        ServerListEntry entry = service.Entries[_pendingDeleteServerIndex];
        SavedServersConfirmText.Text = L.T("Online.Servers.ConfirmDelete",
            "确定要删除「{0}」吗？删除后会立即写回当前实例的 servers.dat。", DisplayNameOf(entry));
        SavedServersConfirmPanel.IsVisible = true;
    }

    private static string DisplayNameOf(ServerListEntry entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.Name)) return entry.Name;
        if (!string.IsNullOrWhiteSpace(entry.Address)) return entry.Address;
        return L.T("Online.Servers.Unnamed", "（未命名）");
    }

    private static string ErrorTitle(ServerListErrorKind kind)
    {
        return kind switch
        {
            ServerListErrorKind.MalformedFile => L.T("Online.Servers.Error.Malformed",
                "servers.dat 已损坏或格式不受支持；原文件没有被改写。修复或删除该文件后点「重新加载」。"),
            ServerListErrorKind.ModifiedExternally => L.T("Online.Servers.Error.Modified",
                "servers.dat 已被其他程序修改，已拒绝覆盖写入；请点「重新加载」获取最新列表后重试。"),
            ServerListErrorKind.IoError => L.T("Online.Servers.Error.Io",
                "读取 servers.dat 失败；原文件保持原样。"),
            ServerListErrorKind.NoInstance => L.T("Online.Servers.NoInstance", "未选择实例"),
            _ => string.Empty,
        };
    }

    private static string ValidationMessage(ServerListInputError error)
    {
        return error switch
        {
            ServerListInputError.NameEmpty => L.T("Online.Servers.Validation.NameEmpty", "请填写服务器名称"),
            ServerListInputError.NameTooLong => L.T("Online.Servers.Validation.NameTooLong", "服务器名称不能超过 32 个字符"),
            ServerListInputError.NameContainsControlCharacters => L.T("Online.Servers.Validation.NameControl", "服务器名称不能包含控制字符"),
            ServerListInputError.AddressEmpty => L.T("Online.Servers.Validation.AddressEmpty", "请填写服务器地址"),
            ServerListInputError.AddressContainsWhitespaceOrControl => L.T("Online.Servers.Validation.AddressWhitespace", "服务器地址不能包含空白或控制字符"),
            ServerListInputError.AddressMissingHost => L.T("Online.Servers.Validation.AddressMissingHost", "服务器地址缺少主机名"),
            ServerListInputError.AddressInvalidHost => L.T("Online.Servers.Validation.AddressInvalidHost", "服务器地址包含非法字符，请填写 host 或 host:port"),
            ServerListInputError.AddressInvalidIPv6 => L.T("Online.Servers.Validation.AddressInvalidIPv6", "IPv6 地址格式不正确，请使用 [::1] 或 [::1]:25565"),
            ServerListInputError.AddressInvalidPort => L.T("Online.Servers.Validation.AddressInvalidPort", "端口必须是 0–65535 之间的数字"),
            ServerListInputError.AddressInvalidFormat => L.T("Online.Servers.Validation.AddressInvalidFormat", "服务器地址格式不正确"),
            _ => string.Empty,
        };
    }

    private static ServerPackPolicy PackPolicyAt(int index)
    {
        return index switch
        {
            1 => ServerPackPolicy.Enabled,
            2 => ServerPackPolicy.Disabled,
            _ => ServerPackPolicy.Prompt,
        };
    }

    private void OnReloadSavedServersClick(object? sender, RoutedEventArgs e)
    {
        ReloadSavedServers(keepSelection: true, announce: true);
    }

    private void OnSavedServerSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressServerListEvents) return;

        int index = SavedServersList.SelectedIndex;
        if (index == _selectedServerIndex) return;

        _selectedServerIndex = index;
        _pendingDeleteServerIndex = -1;
        UpdateDeleteConfirmPanel();
        ShowFormError(null);
        ResetPingStatus();
        ApplyServerSelectionToForm();
    }

    private void OnCancelEditServerClick(object? sender, RoutedEventArgs e)
    {
        _selectedServerIndex = -1;
        _pendingDeleteServerIndex = -1;
        UpdateDeleteConfirmPanel();
        ShowFormError(null);

        bool previous = _suppressServerListEvents;
        _suppressServerListEvents = true;
        try
        {
            SavedServersList.SelectedIndex = -1;
        }
        finally
        {
            _suppressServerListEvents = previous;
        }

        ResetPingStatus();
        ApplyServerSelectionToForm();
    }

    private void OnSubmitSavedServerClick(object? sender, RoutedEventArgs e)
    {
        InstanceServerListService? service = _serverListService;
        if (service is null)
        {
            Shell.Toast(L.T("Online.Servers.NoInstanceToast", "未选择实例，无法管理服务器列表"));
            return;
        }

        if (!service.CanEdit)
        {
            ShowFormError(ErrorTitle(service.ErrorKind));
            return;
        }

        ShowFormError(null);
        string name = SavedServerNameBox.Text ?? string.Empty;
        string address = SavedServerAddressBox.Text ?? string.Empty;
        ServerPackPolicy policy = PackPolicyAt(SavedServerPackCombo.SelectedIndex);
        bool editing = _selectedServerIndex >= 0;
        ServerListOperationResult result = editing
            ? service.Edit(_selectedServerIndex, name, address, policy)
            : service.Add(name, address, policy);

        if (result.Success)
        {
            string displayName = name.Trim();
            ReloadSavedServers(keepSelection: editing, announce: false);
            Shell.Toast(editing
                ? L.T("Online.Servers.Edited", "已保存服务器修改：{0}", displayName)
                : L.T("Online.Servers.Added", "已添加服务器：{0}", displayName));
            return;
        }

        if (result.Status == ServerListOperationStatus.ValidationFailed)
        {
            ShowFormError(ValidationMessage(result.InputError));
            return;
        }

        // 写盘失败（多数是被游戏/其它程序改写后拒绝覆盖）：核心已回滚，重绘错误面板且不动磁盘。
        RenderSavedServers();
        Shell.Toast(L.T("Online.Servers.Toast.OperationFailed", "操作失败：{0}", ErrorTitle(service.ErrorKind)));
    }

    private void OnSavedServerDeleteClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: ServerListRow row })
        {
            InstanceServerListService? service = _serverListService;
            if (service is null || !service.CanEdit) return;

            _pendingDeleteServerIndex = row.Index;
            UpdateDeleteConfirmPanel();
        }
    }

    private void OnCancelDeleteServerClick(object? sender, RoutedEventArgs e)
    {
        _pendingDeleteServerIndex = -1;
        UpdateDeleteConfirmPanel();
    }

    private void OnConfirmDeleteServerClick(object? sender, RoutedEventArgs e)
    {
        InstanceServerListService? service = _serverListService;
        int index = _pendingDeleteServerIndex;
        _pendingDeleteServerIndex = -1;
        UpdateDeleteConfirmPanel();

        if (service is null || index < 0 || index >= service.Entries.Count)
        {
            return;
        }

        string displayName = DisplayNameOf(service.Entries[index]);
        ServerListOperationResult result = service.Delete(index);
        if (result.Success)
        {
            if (_selectedServerIndex == index)
            {
                _selectedServerIndex = -1;
            }
            else if (_selectedServerIndex > index)
            {
                _selectedServerIndex--;
            }

            ReloadSavedServers(keepSelection: _selectedServerIndex >= 0, announce: false);
            Shell.Toast(L.T("Online.Servers.Deleted", "已删除服务器：{0}", displayName));
            return;
        }

        RenderSavedServers();
        Shell.Toast(L.T("Online.Servers.Toast.OperationFailed", "操作失败：{0}", ErrorTitle(service.ErrorKind)));
    }

    private async void OnPingSavedServerClick(object? sender, RoutedEventArgs e)
    {
        ServerListEntry? entry = SelectedServerEntry;
        if (entry is null) return;

        string address = entry.Address;
        int generation = ++_pingGeneration;
        SavedServerPingText.Foreground = (IBrush?)FindRes("NekoMutedBrush");
        SavedServerPingText.Text = L.T("Online.Servers.PingRunning", "正在检测…");
        SavedServerPingButton.IsEnabled = false;
        try
        {
            if (!ServerListValidation.TryParseHostAndPort(address, out string host, out int port))
            {
                if (generation == _pingGeneration)
                {
                    SavedServerPingText.Foreground = (IBrush?)FindRes("NekoDangerBrush");
                    SavedServerPingText.Text = L.T("Online.Servers.PingInvalid", "地址无法解析，未发送状态请求");
                }

                return;
            }

            var watch = Stopwatch.StartNew();
            MofuCore.OnlineGame.ServerPingResult result = await MofuCore.OnlineGame.ServerListPing.PingAsync(host, port);
            watch.Stop();

            // 选择/刷新已变化：丢弃过期结果，不能写到别的服务器行上。
            if (generation != _pingGeneration) return;

            if (result.Online)
            {
                string version = string.IsNullOrWhiteSpace(result.VersionName) ? string.Empty : result.VersionName.Trim();
                SavedServerPingText.Foreground = (IBrush?)FindRes("NekoSuccessBrush");
                SavedServerPingText.Text = version.Length == 0
                    ? L.T("Online.Servers.PingOnlineNoVersion", "在线 · {0}/{1} 玩家 · {2} ms",
                        result.OnlinePlayers, result.MaxPlayers, watch.ElapsedMilliseconds)
                    : L.T("Online.Servers.PingOnline", "在线 · {0}/{1} 玩家 · {2} ms · {3}",
                        result.OnlinePlayers, result.MaxPlayers, watch.ElapsedMilliseconds, version);
            }
            else
            {
                SavedServerPingText.Foreground = (IBrush?)FindRes("NekoDangerBrush");
                SavedServerPingText.Text = L.T("Online.Servers.PingOffline", "无法连接（服务器离线或地址不可达）");
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[online] ping failed: " + ex.Message);
            if (generation == _pingGeneration)
            {
                SavedServerPingText.Foreground = (IBrush?)FindRes("NekoDangerBrush");
                SavedServerPingText.Text = L.T("Online.Servers.PingOffline", "无法连接（服务器离线或地址不可达）");
            }
        }
        finally
        {
            if (generation == _pingGeneration)
            {
                SavedServerPingButton.IsEnabled = SelectedServerEntry is not null;
            }
        }
    }

    private void OnJoinSavedServerClick(object? sender, RoutedEventArgs e)
    {
        ServerListEntry? entry = SelectedServerEntry;
        if (entry is null) return;

        string address = entry.Address;
        string displayName = DisplayNameOf(entry);
        if (!ServerListValidation.TryParseHostAndPort(address, out string host, out int port))
        {
            Shell.Toast(L.T("Online.Servers.JoinInvalidAddress", "地址无法解析，无法直接进入：{0}", address));
            return;
        }

        string instanceId = (_serverListService?.InstanceId ?? string.Empty).Trim();
        string root = _serverListService?.GameDirectory ?? InstanceCatalog.ResolveGameDirectory();
        string? gameVersion = null;
        try
        {
            gameVersion = InstanceCatalog.ReadInstanceFacts(root, instanceId)?.Version;
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[online] instance facts failed: " + ex.Message);
        }

        // 与首页「快捷服务器」同一套直连逻辑：1.20+ 用 quick-play，旧版本退回 --server/--port。
        var arguments = MofuCore.Launch.GameLaunch.BuildServerArguments(host, port, gameVersion);
        WidgetQuickLaunch.Launch(instanceId, arguments,
            L.T("Online.Servers.Joining", "正在启动并进入 {0}…", displayName));
    }

}
