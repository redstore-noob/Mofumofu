using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CoreKind = MofuCore.Server.ServerDownload.CoreKind;
using Mofumofu.Launcher.Services.Servers;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.ViewModels;

/// <summary>版本列表中的一项（供列表 DataTemplate 绑定）。</summary>
public sealed class ServerVersionOption
{
    public string Name { get; init; } = string.Empty;

    public bool IsLatest { get; init; }
}

/// <summary>
/// “新建服务器”对话框的视图模型：持有全部可绑定状态（版本列表 / 搜索 / 核心选择 / 表单校验 / 创建进度），
/// 通过 <see cref="IServerCreationService"/> 与核心库和浏览器解耦，不引用任何 Avalonia 控件或窗口。
/// </summary>
public partial class ServerCreateViewModel : ObservableObject
{
    private readonly IServerCreationService _service;
    private IReadOnlyList<string> _allVersions = [];
    private CancellationTokenSource? _loadCts;
    private bool _initialized;

    public ServerCreateViewModel(IServerCreationService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        _service = service;
        Name = L.T("Servers.Create.DefaultName", "Mofu Server");
        PortText = "25565";
        EmptyMessage = L.T("Servers.Create.LoadingVersions", "正在载入版本列表…");
        // 与旧对话框初始状态一致：加载前就显示“正在载入版本列表…”，避免首帧闪烁。
        IsEmptyVisible = true;
    }

    public ObservableCollection<ServerVersionOption> VisibleVersions { get; } = new();

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private string _portText = string.Empty;

    [ObservableProperty]
    private string _versionSearch = string.Empty;

    [ObservableProperty]
    private ServerVersionOption? _selectedVersion;

    [ObservableProperty]
    private string _versionCountText = "—";

    [ObservableProperty]
    private string _emptyMessage = string.Empty;

    [ObservableProperty]
    private bool _isEmptyVisible;

    [ObservableProperty]
    private string _versionHint = string.Empty;

    [ObservableProperty]
    private bool _acceptEula;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private bool _isStatusError;

    [ObservableProperty]
    private double _progressValue;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVanillaCore))]
    [NotifyPropertyChangedFor(nameof(IsPaperCore))]
    [NotifyPropertyChangedFor(nameof(IsFabricCore))]
    [NotifyPropertyChangedFor(nameof(IsNeoForgeCore))]
    private CoreKind _selectedCore = CoreKind.Vanilla;

    public bool IsVanillaCore => SelectedCore == CoreKind.Vanilla;

    public bool IsPaperCore => SelectedCore == CoreKind.Paper;

    public bool IsFabricCore => SelectedCore == CoreKind.Fabric;

    public bool IsNeoForgeCore => SelectedCore == CoreKind.NeoForge;

    /// <summary>
    /// 能否点击“创建”。既有语义：已加载到版本后即使搜索无匹配也可点击，由点击后的校验提示“请选择版本”。
    /// </summary>
    public bool CanCreate => !IsBusy && _allVersions.Count > 0;

    public bool CanCancel => !IsBusy;

    /// <summary>服务器创建完成，参数为服务器 ID。</summary>
    public event Action<string>? ServerCreated;

    /// <summary>请求关闭对话框（取消或创建成功）。</summary>
    public event Action? CloseRequested;

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanCreate));
        OnPropertyChanged(nameof(CanCancel));
    }

    partial void OnSelectedVersionChanged(ServerVersionOption? value)
    {
        if (value is not null)
        {
            VersionHint = string.Empty;
        }
    }

    partial void OnVersionSearchChanged(string value)
    {
        if (!_initialized) return;
        ApplyVersionFilter(selectFirst: false);
    }

    /// <summary>对话框显示后载入一次版本列表；重复调用无副作用。</summary>
    public async Task InitializeAsync()
    {
        if (_initialized) return;
        _initialized = true;
        await LoadVersionsAsync();
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task SelectCoreAsync(string? tag)
    {
        if (IsBusy || tag is null) return;
        CoreKind core = KindOf(tag);
        if (core == SelectedCore) return;
        SelectedCore = core;
        await LoadVersionsAsync();
    }

    [RelayCommand]
    private void OpenEula() => _service.OpenEulaPage();

    [RelayCommand]
    private void Cancel()
    {
        if (IsBusy) return;
        CloseRequested?.Invoke();
    }

    [RelayCommand]
    private async Task CreateAsync()
    {
        if (IsBusy) return;
        if (!AcceptEula)
        {
            SetError(L.T("Servers.Create.EulaRequired", "需要先勾选同意 Minecraft EULA 才能创建服务器"));
            return;
        }
        if (SelectedVersion is not ServerVersionOption version)
        {
            SetError(L.T("Servers.Create.SelectVersion", "请选择一个 Minecraft 版本"));
            return;
        }
        if (!int.TryParse((PortText ?? string.Empty).Trim(), out int port) || port is <= 0 or > 65535)
        {
            SetError(L.T("Servers.Create.PortInvalid", "端口需要是 1 - 65535 之间的数字"));
            return;
        }

        string name = (Name ?? string.Empty).Trim();
        if (name.Length == 0) name = L.T("Servers.Create.DefaultName", "Mofu Server");

        string minecraftVersion = version.Name;
        CoreKind core = SelectedCore;

        IsBusy = true;
        ProgressValue = 0;
        SetInfo(L.T("Servers.Create.Preparing", "正在准备服务端…"));

        try
        {
            var progress = new Progress<ServerInstallProgress>(value =>
            {
                ProgressValue = value.Percentage;
                if (!string.IsNullOrWhiteSpace(value.Detail))
                {
                    SetInfo(value.Detail);
                }
            });
            string serverId = await _service.CreateServerAsync(
                new ServerCreateRequest(name, port, minecraftVersion, core, AcceptEula: true, MaxPlayers: 20),
                progress);
            SetInfo(L.T("Servers.Create.Done", "服务器创建完成"));
            ServerCreated?.Invoke(serverId);
            CloseRequested?.Invoke();
        }
        catch (Exception ex)
        {
            SetError(L.T("Servers.Create.Failed", "创建服务器失败：{0}", ex.Message));
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static CoreKind KindOf(string tag) => tag switch
    {
        "Paper" => CoreKind.Paper,
        "Fabric" => CoreKind.Fabric,
        "NeoForge" => CoreKind.NeoForge,
        _ => CoreKind.Vanilla,
    };

    private async Task LoadVersionsAsync()
    {
        _loadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _loadCts = cts;

        _allVersions = [];
        VisibleVersions.Clear();
        VersionCountText = "—";
        EmptyMessage = L.T("Servers.Create.LoadingVersions", "正在载入版本列表…");
        IsEmptyVisible = true;
        VersionHint = string.Empty;
        OnPropertyChanged(nameof(CanCreate));

        try
        {
            IReadOnlyList<string> versions = await _service.ListMinecraftVersionsAsync(SelectedCore, cts.Token);
            if (cts.IsCancellationRequested) return;

            _allVersions = versions;
            ApplyVersionFilter(selectFirst: true);

            if (versions.Count == 0)
            {
                VersionHint = L.T("Servers.Create.NoVersions", "没有获取到可用的 Minecraft 版本");
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (cts.IsCancellationRequested) return;
            VersionHint = L.T("Servers.Create.LoadFailed", "获取版本列表失败：{0}", ex.Message);
            IsEmptyVisible = true;
            EmptyMessage = L.T("Servers.Create.NoMatch", "没有匹配的版本");
        }
        finally
        {
            if (!cts.IsCancellationRequested)
            {
                OnPropertyChanged(nameof(CanCreate));
            }
        }
    }

    private void ApplyVersionFilter(bool selectFirst)
    {
        string query = (VersionSearch ?? string.Empty).Trim();
        string? previousName = SelectedVersion?.Name;

        VisibleVersions.Clear();
        for (int index = 0; index < _allVersions.Count; index++)
        {
            string name = _allVersions[index];
            if (query.Length > 0 && !name.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
            VisibleVersions.Add(new ServerVersionOption { Name = name, IsLatest = index == 0 });
        }

        VersionCountText = L.T("Servers.Create.VersionCount", "{0} 个可用版本", VisibleVersions.Count);
        EmptyMessage = _allVersions.Count == 0
            ? L.T("Servers.Create.LoadingVersions", "正在载入版本列表…")
            : L.T("Servers.Create.NoMatch", "没有匹配的版本");
        IsEmptyVisible = VisibleVersions.Count == 0;

        if (VisibleVersions.Count == 0)
        {
            SelectedVersion = null;
            return;
        }

        if (!selectFirst && previousName is not null)
        {
            ServerVersionOption? previous = VisibleVersions.FirstOrDefault(item => item.Name == previousName);
            if (previous is not null)
            {
                SelectedVersion = previous;
                return;
            }
        }

        SelectedVersion = VisibleVersions[0];
    }

    private void SetError(string message)
    {
        StatusMessage = message;
        IsStatusError = true;
    }

    private void SetInfo(string message)
    {
        StatusMessage = message;
        IsStatusError = false;
    }
}
