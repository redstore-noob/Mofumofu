using System.Text;
using System.Text.Json;
using Mofumofu.ExtensionAPI;
using Mofumofu.ExtensionAPI.Actions;
using Mofumofu.ExtensionAPI.Data;
using Mofumofu.ExtensionAPI.Downloads;
using Mofumofu.ExtensionAPI.Game;
using Mofumofu.ExtensionAPI.Java;
using Mofumofu.ExtensionAPI.Sandbox;
using Mofumofu.ExtensionAPI.Tools;
using Mofumofu.ExtensionAPI.UI;
using Mofumofu.PluginProtocol;

namespace Mofumofu.PluginHost;

/// <summary>
/// 插件侧的 IPluginContext 实现：每个成员都是转发到宿主的 RPC 代理。
/// 这里没有宿主对象、没有令牌、也没有宿主文件路径以外的任何东西；
/// 所有权限校验、路径校验与真实操作都在宿主进程里完成。
/// </summary>
internal sealed class WorkerContext : IPluginContext
{
    private readonly PluginWorker _worker;
    private readonly PopupProxy _popup = null!;
    private readonly PagesProxy _pages = null!;
    private readonly PageRegisterProxy _pageRegister = null!;
    private readonly CreatorToolProxy _creatorTools = null!;
    private readonly WidgetProxy _widget = null!;
    private readonly WallpaperProxy _wallpaper = null!;
    private readonly StyleProxy _style = null!;
    private readonly GameProxy _game = null!;
    private readonly DownloadsProxy _downloads = null!;
    private readonly DownloadActionProxy _downloadAction = null!;
    private readonly ResourceDownloadProxy _resourceDownload = null!;
    private readonly JavaProxy _java = null!;
    private readonly InstanceActionProxy _instanceAction = null!;
    private readonly TaskbarProxy _taskbar = null!;
    private readonly ThemeProxy _theme = null!;
    private readonly SystemTrayProxy _systemTray = null!;
    private readonly ConfigProxy _config = null!;
    private readonly ServerStatusProxy _serverStatus = null!;
    private readonly LogWriteProxy _logWrite = null!;
    private readonly MemoryInfoProxy _memoryInfo = null!;
    private readonly SandboxProxy _sandbox = null!;
    private readonly HostInfoProxy _host = null!;

    public WorkerContext(PluginWorker worker, RpcPluginInitArgs init)
    {
        _worker = worker;
        PluginId = init.Id;
        _popup = new PopupProxy(this);
        _pages = new PagesProxy(this);
        _pageRegister = new PageRegisterProxy(this);
        _creatorTools = new CreatorToolProxy(this);
        _widget = new WidgetProxy(this);
        _wallpaper = new WallpaperProxy(this);
        _style = new StyleProxy(this);
        _game = new GameProxy(this);
        _downloads = new DownloadsProxy(this);
        _downloadAction = new DownloadActionProxy(this);
        _resourceDownload = new ResourceDownloadProxy(this);
        _java = new JavaProxy(this);
        _instanceAction = new InstanceActionProxy(this);
        _taskbar = new TaskbarProxy(this);
        _theme = new ThemeProxy(this);
        _systemTray = new SystemTrayProxy(this);
        _config = new ConfigProxy(this);
        _serverStatus = new ServerStatusProxy(this);
        _logWrite = new LogWriteProxy(this);
        _memoryInfo = new MemoryInfoProxy(this);
        _sandbox = new SandboxProxy(this, init.Id, init.SandboxDirectory);
        _host = new HostInfoProxy(this);
    }

    internal string PluginId { get; }

    internal PluginWorker Worker => _worker;

    // ---- IPluginContext ----
    public IPopup Popup => _popup;
    public IPageContentHost Pages => _pages;
    public IPageRegister PageRegister => _pageRegister;
    public ICreatorToolRegister CreatorTools => _creatorTools;
    public IWidgetAdd Widget => _widget;
    public IWallpaperEdit Wallpaper => _wallpaper;
    public IStyleLoad Style => _style;
    public IGameLaunch Game => _game;
    public IInstanceDownload Downloads => _downloads;
    public IDownloadAction DownloadAction => _downloadAction;
    public IResourceDownload ResourceDownload => _resourceDownload;
    public IJavaDownload Java => _java;
    public IInstanceAction InstanceAction => _instanceAction;
    public ITaskbarTray Taskbar => _taskbar;
    public ITheme Theme => _theme;
    public ISystemTray SystemTray => _systemTray;
    public IConfig Config => _config;
    public IServerStatus ServerStatus => _serverStatus;
    public ILogWrite LogWrite => _logWrite;
    public IMemoryInfo MemoryInfo => _memoryInfo;
    public IPluginSandbox Sandbox => _sandbox;
    public IHostInfo Host => _host;

    public void Log(string message) => FireAndForget(PluginHostApi.Log, new RpcLogArgs { Message = message ?? string.Empty });

    internal void FireAndForget(string method, object? args)
    {
        _ = Task.Run(async () =>
        {
            try { await RequestRawAsync(method, args).ConfigureAwait(false); }
            catch { /* 日志等单向调用失败不影响插件 */ }
        });
    }

    public UiNode? CreateIcon(string kind, double size = 16)
    {
        if (string.IsNullOrEmpty(kind)) return null;
        try
        {
            bool exists = RequestSync<bool>(PluginHostApi.IconHas, new RpcKindArgs { Kind = kind });
            return exists ? new UiNode { Type = UiNodeTypes.Icon, Kind = kind, Size = size } : null;
        }
        catch
        {
            return null;
        }
    }

    public bool HasIcon(string kind)
    {
        if (string.IsNullOrEmpty(kind)) return false;
        try
        {
            return RequestSync<bool>(PluginHostApi.IconHas, new RpcKindArgs { Kind = kind });
        }
        catch
        {
            return false;
        }
    }

    public IReadOnlyList<string> IconKinds
    {
        get
        {
            try
            {
                return RequestSync<string[]>(PluginHostApi.IconKinds) ?? [];
            }
            catch
            {
                return [];
            }
        }
    }

    // ---- 转发到宿主的基础设施 ----

    internal async Task<JsonElement?> RequestRawAsync(string method, object? args, CancellationToken cancellationToken = default)
    {
        try
        {
            return await _worker.Rpc.RequestAsync(method, args, cancellationToken).ConfigureAwait(false);
        }
        catch (RpcRemoteException error)
        {
            throw Translate(error);
        }
    }

    internal async Task<T?> RequestAsync<T>(string method, object? args, CancellationToken cancellationToken = default)
    {
        JsonElement? result = await RequestRawAsync(method, args, cancellationToken).ConfigureAwait(false);
        return result is null ? default : result.Value.Deserialize<T>(ProtocolJson.Options);
    }

    internal T? RequestSync<T>(string method, object? args = null) =>
        RequestAsync<T>(method, args).GetAwaiter().GetResult();

    internal void RequestSyncVoid(string method, object? args = null) =>
        RequestRawAsync(method, args).GetAwaiter().GetResult();

    internal UiNode Bind(UiNode node) => _worker.Bind(node);

    internal string RegisterCallback(Action<CallbackArgs> handler) => _worker.RegisterCallback(handler);

    internal IDisposable TrackHandle(string handle) => new HandleToken(this, handle);

    internal string? RegisterProgress<T>(IProgress<T>? progress, Func<JsonElement, T> parse) =>
        _worker.RegisterProgress(progress, parse);

    internal void UnregisterProgress(string? progressId) => _worker.UnregisterProgress(progressId);

    private static Exception Translate(RpcRemoteException error) => error.Code switch
    {
        RpcErrorCodes.Permission => new PluginPermissionException(error.Detail ?? string.Empty, error.Message),
        RpcErrorCodes.Argument => new ArgumentException(error.Message),
        RpcErrorCodes.NotSupported => new NotSupportedException(error.Message),
        RpcErrorCodes.InvalidOperation => new InvalidOperationException(error.Message),
        RpcErrorCodes.NotFound => new FileNotFoundException(error.Message),
        RpcErrorCodes.Cancelled => new OperationCanceledException(error.Message),
        _ => new Exception(error.Message),
    };

    // ---- 事件回调（由 PluginWorker 收到宿主通知后调用）----

    internal void RaiseThemeChanged() => _theme.Raise();
    internal void RaiseGameLaunched() => _game.RaiseLaunched();
    internal void RaiseGameExited(int exitCode) => _game.RaiseExited(exitCode);

    private sealed class HandleToken : IDisposable
    {
        private readonly WorkerContext _owner;
        private readonly string _handle;
        private int _disposed;

        public HandleToken(WorkerContext owner, string handle)
        {
            _owner = owner;
            _handle = handle;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try
            {
                _owner.RequestSyncVoid(PluginHostApi.Dispose, new RpcHandleArgs { Handle = _handle });
            }
            catch
            {
                // 宿主已断开 / 已回收，静默忽略。
            }
        }
    }

    private sealed class PopupProxy : IPopup
    {
        private readonly WorkerContext _ctx;
        public PopupProxy(WorkerContext ctx) => _ctx = ctx;

        public void Dialog(UiNode content, string title) =>
            _ctx.RequestSyncVoid(PluginHostApi.PopupDialog, new RpcDialogArgs
            {
                Title = title ?? string.Empty,
                Content = _ctx.Bind(content ?? new UiNode()),
            });

        public void Toast(string message) =>
            _ctx.RequestSyncVoid(PluginHostApi.PopupToast, new RpcToastArgs { Message = message ?? string.Empty });
    }

    private sealed class PagesProxy : IPageContentHost
    {
        private readonly WorkerContext _ctx;
        public PagesProxy(WorkerContext ctx) => _ctx = ctx;

        public IDisposable Add(string pageId, PageSlot slot, Func<UiNode> factory, int order = 0)
        {
            ArgumentNullException.ThrowIfNull(factory);
            string handle = _ctx.Worker.NextHandle();
            _ctx.Worker.RegisterFactory(handle, factory);
            _ctx.RequestSyncVoid(PluginHostApi.PageContentAdd, new RpcPageContentAddArgs
            {
                PageId = pageId ?? string.Empty,
                Slot = slot,
                Order = order,
                Handle = handle,
            });
            return _ctx.TrackHandle(handle);
        }
    }

    private sealed class PageRegisterProxy : IPageRegister
    {
        private readonly WorkerContext _ctx;
        public PageRegisterProxy(WorkerContext ctx) => _ctx = ctx;

        public IDisposable RegisterPage(string pageName, Func<UiNode> createPage, UiNode? icon, bool isTool)
        {
            ArgumentNullException.ThrowIfNull(createPage);
            string handle = _ctx.Worker.NextHandle();
            _ctx.Worker.RegisterFactory(handle, createPage);
            _ctx.RequestSyncVoid(PluginHostApi.PageRegister, new RpcPageRegisterArgs
            {
                PageName = pageName ?? string.Empty,
                Icon = icon is null ? null : _ctx.Bind(icon),
                IsTool = isTool,
                Handle = handle,
            });
            return _ctx.TrackHandle(handle);
        }
    }

    private sealed class CreatorToolProxy : ICreatorToolRegister
    {
        private readonly WorkerContext _ctx;
        public CreatorToolProxy(WorkerContext ctx) => _ctx = ctx;

        public IDisposable RegisterTool(string id, string title, string description, string iconKind, Func<UiNode> createPage)
        {
            ArgumentNullException.ThrowIfNull(createPage);
            string handle = _ctx.Worker.NextHandle();
            _ctx.Worker.RegisterFactory(handle, createPage);
            _ctx.RequestSyncVoid(PluginHostApi.CreatorToolRegister, new RpcCreatorToolRegisterArgs
            {
                Id = id ?? string.Empty,
                Title = title ?? string.Empty,
                Description = description ?? string.Empty,
                IconKind = iconKind ?? string.Empty,
                Handle = handle,
            });
            return _ctx.TrackHandle(handle);
        }
    }

    private sealed class WidgetProxy : IWidgetAdd
    {
        private readonly WorkerContext _ctx;
        public WidgetProxy(WorkerContext ctx) => _ctx = ctx;

        public IDisposable WidgetAdd(string id, UiNode widget)
        {
            string handle = _ctx.Worker.NextHandle();
            _ctx.RequestSyncVoid(PluginHostApi.WidgetAdd, new RpcWidgetAddArgs
            {
                Id = id ?? string.Empty,
                Widget = _ctx.Bind(widget ?? new UiNode()),
                Handle = handle,
            });
            return _ctx.TrackHandle(handle);
        }

        public void WidgetTitleEdit(string id, string newTitle) =>
            _ctx.RequestSyncVoid(PluginHostApi.WidgetTitleEdit, new RpcWidgetTitleEditArgs
            {
                Id = id ?? string.Empty,
                NewTitle = newTitle ?? string.Empty,
            });

        public void WidgetEdit(string id, UiNode newWidget) =>
            _ctx.RequestSyncVoid(PluginHostApi.WidgetEdit, new RpcWidgetEditArgs
            {
                Id = id ?? string.Empty,
                Widget = _ctx.Bind(newWidget ?? new UiNode()),
            });

        public IDisposable WidgetAddResponsive(string id, Func<WidgetLayoutContext, UiNode> factory)
        {
            ArgumentNullException.ThrowIfNull(factory);
            string handle = _ctx.Worker.NextHandle();
            _ctx.Worker.RegisterResponsiveFactory(handle, factory);
            _ctx.RequestSyncVoid(PluginHostApi.WidgetAddResponsive, new RpcWidgetAddResponsiveArgs
            {
                Id = id ?? string.Empty,
                Handle = handle,
            });
            return _ctx.TrackHandle(handle);
        }
    }

    private sealed class WallpaperProxy : IWallpaperEdit
    {
        private readonly WorkerContext _ctx;
        public WallpaperProxy(WorkerContext ctx) => _ctx = ctx;

        public IDisposable WallpaperTakeOver(UiNode wallpaperContent)
        {
            string handle = _ctx.Worker.NextHandle();
            _ctx.RequestSyncVoid(PluginHostApi.WallpaperTakeover, new RpcWallpaperTakeoverArgs
            {
                Content = _ctx.Bind(wallpaperContent ?? new UiNode()),
                Handle = handle,
            });
            return _ctx.TrackHandle(handle);
        }
    }

    private sealed class StyleProxy : IStyleLoad
    {
        private readonly WorkerContext _ctx;
        public StyleProxy(WorkerContext ctx) => _ctx = ctx;

        public IDisposable StyleEdit(Stream xamlStream)
        {
            ArgumentNullException.ThrowIfNull(xamlStream);
            using var memory = new MemoryStream();
            xamlStream.CopyTo(memory);
            return StyleEditXaml(Encoding.UTF8.GetString(memory.ToArray()));
        }

        public IDisposable StyleEdit(string xamlPath)
        {
            string handle = _ctx.Worker.NextHandle();
            _ctx.RequestSyncVoid(PluginHostApi.StyleEditPath, new RpcStylePathArgs
            {
                Path = xamlPath ?? string.Empty,
                Handle = handle,
            });
            return _ctx.TrackHandle(handle);
        }

        public IDisposable StyleEditXaml(string xaml)
        {
            string handle = _ctx.Worker.NextHandle();
            _ctx.RequestSyncVoid(PluginHostApi.StyleEditXaml, new RpcStyleXamlArgs
            {
                Xaml = xaml ?? string.Empty,
                Handle = handle,
            });
            return _ctx.TrackHandle(handle);
        }
    }

    private sealed class TaskbarProxy : ITaskbarTray
    {
        private readonly WorkerContext _ctx;
        public TaskbarProxy(WorkerContext ctx) => _ctx = ctx;

        public IDisposable AddWidget(string id, UiNode icon, Action click)
        {
            ArgumentNullException.ThrowIfNull(click);
            string callbackId = _ctx.RegisterCallback(_ => click());
            string handle = _ctx.Worker.NextHandle();
            _ctx.RequestSyncVoid(PluginHostApi.TaskbarAddWidget, new RpcTaskbarAddArgs
            {
                Id = id ?? string.Empty,
                Icon = _ctx.Bind(icon ?? new UiNode()),
                CallbackId = callbackId,
                Handle = handle,
            });
            return _ctx.TrackHandle(handle);
        }

        public void NavigateTo(string pageId) =>
            _ctx.RequestSyncVoid(PluginHostApi.TaskbarNavigateTo, new RpcNavigateArgs { PageId = pageId ?? string.Empty });
    }

    private sealed class SystemTrayProxy : ISystemTray
    {
        private readonly WorkerContext _ctx;
        public SystemTrayProxy(WorkerContext ctx) => _ctx = ctx;

        public IDisposable AddMenuItem(string label, Action click)
        {
            ArgumentNullException.ThrowIfNull(click);
            string callbackId = _ctx.RegisterCallback(_ => click());
            string handle = _ctx.Worker.NextHandle();
            _ctx.RequestSyncVoid(PluginHostApi.SystemTrayAddMenuItem, new RpcMenuItemArgs
            {
                Label = label ?? string.Empty,
                CallbackId = callbackId,
                Handle = handle,
            });
            return _ctx.TrackHandle(handle);
        }

        public void ShowNotification(string title, string message) =>
            _ctx.RequestSyncVoid(PluginHostApi.SystemTrayNotify, new RpcNotificationArgs
            {
                Title = title ?? string.Empty,
                Message = message ?? string.Empty,
            });
    }

    private sealed class ThemeProxy : ITheme
    {
        private readonly WorkerContext _ctx;
        private event Action? Changed;

        public ThemeProxy(WorkerContext ctx) => _ctx = ctx;

        public string AccentColorHex => _ctx.RequestSync<RpcThemeState>(PluginHostApi.ThemeGet)?.AccentColorHex ?? "#2F88FF";
        public string ThemeMode => _ctx.RequestSync<RpcThemeState>(PluginHostApi.ThemeGet)?.ThemeMode ?? "dark";
        public bool IsLight => _ctx.RequestSync<RpcThemeState>(PluginHostApi.ThemeGet)?.IsLight ?? false;

        public event Action ThemeChanged
        {
            add
            {
                bool first = Changed is null;
                Changed += value;
                if (first)
                {
                    try { _ctx.RequestSyncVoid(PluginHostApi.ThemeSubscribe); } catch { }
                }
            }
            remove => Changed -= value;
        }

        internal void Raise()
        {
            if (Changed is not { } handlers) return;
            foreach (Delegate handler in handlers.GetInvocationList())
            {
                try { ((Action)handler)(); }
                catch (Exception error) { Console.Error.WriteLine("[plugin] ThemeChanged 回调异常：" + error.Message); }
            }
        }
    }

    private sealed class GameProxy : IGameLaunch
    {
        private readonly WorkerContext _ctx;
        private event Action? Launched;
        private event Action<int>? Exited;
        private bool _subscribed;

        public GameProxy(WorkerContext ctx) => _ctx = ctx;

        public async Task<IReadOnlyList<InstanceInfo>> GetInstancesAsync(CancellationToken cancellationToken = default)
        {
            InstanceInfo[]? items = await _ctx.RequestAsync<InstanceInfo[]>(PluginHostApi.GameGetInstances, null, cancellationToken).ConfigureAwait(false);
            return items ?? [];
        }

        public async Task<InstanceInfo?> GetSelectedInstanceAsync(CancellationToken cancellationToken = default) =>
            await _ctx.RequestAsync<InstanceInfo>(PluginHostApi.GameGetSelectedInstance, null, cancellationToken).ConfigureAwait(false);

        public async Task LaunchSelectedAsync(CancellationToken cancellationToken = default) =>
            await _ctx.RequestRawAsync(PluginHostApi.GameLaunchSelected, null, cancellationToken).ConfigureAwait(false);

        public bool IsGameRunning => _ctx.RequestSync<bool>(PluginHostApi.GameIsRunning);

        public event Action GameLaunched
        {
            add
            {
                EnsureSubscribed();
                Launched += value;
            }
            remove => Launched -= value;
        }

        public event Action<int> GameExited
        {
            add
            {
                EnsureSubscribed();
                Exited += value;
            }
            remove => Exited -= value;
        }

        private void EnsureSubscribed()
        {
            if (_subscribed) return;
            _subscribed = true;
            _ = _ctx.RequestAsync<object>(PluginHostApi.GameSubscribe, null);
        }

        internal void RaiseLaunched()
        {
            if (Launched is not { } handlers) return;
            foreach (Delegate handler in handlers.GetInvocationList())
            {
                try { ((Action)handler)(); }
                catch (Exception error) { Console.Error.WriteLine("[plugin] GameLaunched 回调异常：" + error.Message); }
            }
        }

        internal void RaiseExited(int exitCode)
        {
            if (Exited is not { } handlers) return;
            foreach (Delegate handler in handlers.GetInvocationList())
            {
                try { ((Action<int>)handler)(exitCode); }
                catch (Exception error) { Console.Error.WriteLine("[plugin] GameExited 回调异常：" + error.Message); }
            }
        }
    }

    private sealed class DownloadsProxy : IInstanceDownload
    {
        private readonly WorkerContext _ctx;
        public DownloadsProxy(WorkerContext ctx) => _ctx = ctx;

        public async Task<IReadOnlyList<DownloadableVersionInfo>> GetVersionsAsync(CancellationToken cancellationToken = default) =>
            await _ctx.RequestAsync<DownloadableVersionInfo[]>(PluginHostApi.DownloadGetVersions, null, cancellationToken).ConfigureAwait(false) ?? [];

        public async Task<IReadOnlyList<LoaderVersionInfo>> GetLoaderVersionsAsync(ModLoaderType loader, string gameVersion, CancellationToken cancellationToken = default) =>
            await _ctx.RequestAsync<LoaderVersionInfo[]>(PluginHostApi.DownloadGetLoaderVersions,
                new RpcLoaderVersionsArgs { Loader = loader, GameVersion = gameVersion ?? string.Empty }, cancellationToken).ConfigureAwait(false) ?? [];

        public async Task<InstanceInfo> DownloadAsync(InstanceDownloadRequest request, IProgress<InstanceDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            string? progressId = _ctx.RegisterProgress(progress, el => el.Deserialize<InstanceDownloadProgress>(ProtocolJson.Options)!);
            try
            {
                return await _ctx.RequestAsync<InstanceInfo>(PluginHostApi.DownloadInstance,
                    new RpcInstanceDownloadArgs { Request = request, ProgressId = progressId }, cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("宿主没有返回安装结果。");
            }
            finally
            {
                _ctx.UnregisterProgress(progressId);
            }
        }
    }

    private sealed class DownloadActionProxy : IDownloadAction
    {
        private readonly WorkerContext _ctx;
        public DownloadActionProxy(WorkerContext ctx) => _ctx = ctx;

        public async Task<DownloadTaskData?> GetTaskAsync(int taskNumber, CancellationToken cancellationToken = default) =>
            await _ctx.RequestAsync<DownloadTaskData>(PluginHostApi.TaskGet, new RpcTaskNumberArgs { TaskNumber = taskNumber }, cancellationToken).ConfigureAwait(false);

        public bool Cancel(int taskNumber) =>
            _ctx.RequestSync<bool>(PluginHostApi.TaskCancel, new RpcTaskNumberArgs { TaskNumber = taskNumber });

        public bool SetPaused(int taskNumber, bool paused) =>
            _ctx.RequestSync<bool>(PluginHostApi.TaskSetPaused, new RpcTaskPauseArgs { TaskNumber = taskNumber, Paused = paused });
    }

    private sealed class ResourceProgressDto
    {
        public int Completed { get; set; }
        public int Total { get; set; }
        public string Detail { get; set; } = string.Empty;
    }

    private sealed class ResourceDownloadProxy : IResourceDownload
    {
        private readonly WorkerContext _ctx;
        public ResourceDownloadProxy(WorkerContext ctx) => _ctx = ctx;

        public async Task<IReadOnlyList<ResourceProject>> SearchAsync(string query, ResourceKind kind, string? gameVersion = null, string? loader = null, int limit = 20, int offset = 0, CancellationToken cancellationToken = default) =>
            await _ctx.RequestAsync<ResourceProject[]>(PluginHostApi.ResourceSearch, new RpcResourceSearchArgs
            {
                Query = query ?? string.Empty,
                Kind = kind,
                GameVersion = gameVersion,
                Loader = loader,
                Limit = limit,
                Offset = offset,
            }, cancellationToken).ConfigureAwait(false) ?? [];

        public async Task<IReadOnlyList<ResourceFileInfo>> GetFilesAsync(string projectId, string? gameVersion = null, string? loader = null, CancellationToken cancellationToken = default) =>
            await _ctx.RequestAsync<ResourceFileInfo[]>(PluginHostApi.ResourceGetFiles, new RpcResourceFilesArgs
            {
                ProjectId = projectId ?? string.Empty,
                GameVersion = gameVersion,
                Loader = loader,
            }, cancellationToken).ConfigureAwait(false) ?? [];

        public async Task<ResourceDownloadResult> DownloadAsync(string versionId, ResourceKind kind, string instanceId, string? gameVersion = null, string? loader = null, bool includeDependencies = true, IProgress<(int Completed, int Total, string Detail)>? progress = null, CancellationToken cancellationToken = default)
        {
            string? progressId = _ctx.RegisterProgress(progress, el =>
            {
                ResourceProgressDto dto = el.Deserialize<ResourceProgressDto>(ProtocolJson.Options) ?? new ResourceProgressDto();
                return (dto.Completed, dto.Total, dto.Detail);
            });
            try
            {
                return await _ctx.RequestAsync<ResourceDownloadResult>(PluginHostApi.ResourceDownload, new RpcResourceDownloadArgs
                {
                    VersionId = versionId ?? string.Empty,
                    Kind = kind,
                    InstanceId = instanceId ?? string.Empty,
                    GameVersion = gameVersion,
                    Loader = loader,
                    IncludeDependencies = includeDependencies,
                    ProgressId = progressId,
                }, cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException("宿主没有返回下载结果。");
            }
            finally
            {
                _ctx.UnregisterProgress(progressId);
            }
        }

        public async Task<ResourceDownloadResult> DownloadCurseForgeAsync(int modId, int fileId, string instanceId, IProgress<(int Completed, int Total, string Detail)>? progress = null, CancellationToken cancellationToken = default)
        {
            string? progressId = _ctx.RegisterProgress(progress, el =>
            {
                ResourceProgressDto dto = el.Deserialize<ResourceProgressDto>(ProtocolJson.Options) ?? new ResourceProgressDto();
                return (dto.Completed, dto.Total, dto.Detail);
            });
            try
            {
                return await _ctx.RequestAsync<ResourceDownloadResult>(PluginHostApi.ResourceDownloadCurseForge, new RpcCurseForgeArgs
                {
                    ModId = modId,
                    FileId = fileId,
                    InstanceId = instanceId ?? string.Empty,
                    ProgressId = progressId,
                }, cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException("宿主没有返回下载结果。");
            }
            finally
            {
                _ctx.UnregisterProgress(progressId);
            }
        }
    }

    private sealed class JavaProgressDto
    {
        public string Phase { get; set; } = string.Empty;
        public long CompletedBytes { get; set; }
        public long TotalBytes { get; set; }
    }

    private sealed class JavaProxy : IJavaDownload
    {
        private readonly WorkerContext _ctx;
        private int[]? _supported;

        public JavaProxy(WorkerContext ctx) => _ctx = ctx;

        public IReadOnlyList<int> SupportedMajorVersions =>
            _supported ??= _ctx.RequestSync<int[]>(PluginHostApi.JavaSupportedVersions) ?? [];

        public async Task<IReadOnlyList<JavaRuntimeChoice>> GetAvailableAsync(CancellationToken cancellationToken = default) =>
            await _ctx.RequestAsync<JavaRuntimeChoice[]>(PluginHostApi.JavaGetAvailable, null, cancellationToken).ConfigureAwait(false) ?? [];

        public async Task<InstalledJavaInfo?> InstallAsync(int majorVersion, IProgress<(string Phase, long CompletedBytes, long TotalBytes)>? progress = null, CancellationToken cancellationToken = default)
        {
            string? progressId = _ctx.RegisterProgress(progress, el =>
            {
                JavaProgressDto dto = el.Deserialize<JavaProgressDto>(ProtocolJson.Options) ?? new JavaProgressDto();
                return (dto.Phase, dto.CompletedBytes, dto.TotalBytes);
            });
            try
            {
                return await _ctx.RequestAsync<InstalledJavaInfo>(PluginHostApi.JavaInstall, new RpcJavaInstallArgs
                {
                    MajorVersion = majorVersion,
                    ProgressId = progressId,
                }, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _ctx.UnregisterProgress(progressId);
            }
        }

        public async Task<IReadOnlyList<InstalledJavaInfo>> GetInstalledAsync(CancellationToken cancellationToken = default) =>
            await _ctx.RequestAsync<InstalledJavaInfo[]>(PluginHostApi.JavaGetInstalled, null, cancellationToken).ConfigureAwait(false) ?? [];
    }

    private sealed class InstanceActionProxy : IInstanceAction
    {
        private readonly WorkerContext _ctx;
        public InstanceActionProxy(WorkerContext ctx) => _ctx = ctx;

        public async Task<IReadOnlyList<ModFileInfo>> GetModsAsync(string instanceId, CancellationToken cancellationToken = default) =>
            await _ctx.RequestAsync<ModFileInfo[]>(PluginHostApi.InstanceGetMods, new RpcInstanceArgs { InstanceId = instanceId ?? string.Empty }, cancellationToken).ConfigureAwait(false) ?? [];

        public bool SetModEnabled(string instanceId, string fileName, bool enabled) =>
            _ctx.RequestSync<bool>(PluginHostApi.InstanceSetModEnabled, new RpcModSetArgs
            {
                InstanceId = instanceId ?? string.Empty,
                FileName = fileName ?? string.Empty,
                Enabled = enabled,
            });

        public bool DeleteMod(string instanceId, string fileName) =>
            _ctx.RequestSync<bool>(PluginHostApi.InstanceDeleteMod, new RpcModDeleteArgs
            {
                InstanceId = instanceId ?? string.Empty,
                FileName = fileName ?? string.Empty,
            });
    }

    private sealed class ConfigProxy : IConfig
    {
        private readonly WorkerContext _ctx;
        public ConfigProxy(WorkerContext ctx) => _ctx = ctx;

        public bool ConfigAdd(string key, string value) =>
            _ctx.RequestSync<bool>(PluginHostApi.ConfigAdd, new RpcConfigSetArgs { Key = key ?? string.Empty, Value = value ?? string.Empty });

        public bool ConfigRemove(string key) =>
            _ctx.RequestSync<bool>(PluginHostApi.ConfigRemove, new RpcConfigKeyArgs { Key = key ?? string.Empty });

        public string ConfigGet(string key) =>
            _ctx.RequestSync<string>(PluginHostApi.ConfigGet, new RpcConfigKeyArgs { Key = key ?? string.Empty }) ?? string.Empty;
    }

    private sealed class ServerStatusProxy : IServerStatus
    {
        private readonly WorkerContext _ctx;
        public ServerStatusProxy(WorkerContext ctx) => _ctx = ctx;

        public async Task<ServerStatus> GetServerStatus(string serverURL) =>
            await _ctx.RequestAsync<ServerStatus>(PluginHostApi.ServerStatusGet,
                new RpcServerStatusArgs { ServerUrl = serverURL ?? string.Empty }).ConfigureAwait(false)
            ?? throw new InvalidOperationException("宿主没有返回服务器状态。");
    }

    private sealed class LogWriteProxy : ILogWrite
    {
        private readonly WorkerContext _ctx;
        public LogWriteProxy(WorkerContext ctx) => _ctx = ctx;

        public bool LogAdd(string message) =>
            _ctx.RequestSync<bool>(PluginHostApi.LogWriteAdd, new RpcLogArgs { Message = message ?? string.Empty });
    }

    private sealed class MemoryInfoProxy : IMemoryInfo
    {
        private readonly WorkerContext _ctx;
        public MemoryInfoProxy(WorkerContext ctx) => _ctx = ctx;

        public int MemoryRemaining() => _ctx.RequestSync<int>(PluginHostApi.MemoryRemaining);
    }

    private sealed class SandboxProxy : IPluginSandbox
    {
        private readonly WorkerContext _ctx;

        public SandboxProxy(WorkerContext ctx, string sandboxId, string dataDirectory)
        {
            _ctx = ctx;
            SandboxId = sandboxId;
            DataDirectory = dataDirectory;
        }

        public string SandboxId { get; }
        public string DataDirectory { get; }

        public string ResolvePath(string relativePath) =>
            _ctx.RequestSync<string>(PluginHostApi.SandboxResolvePath, new RpcSandboxResolveArgs { RelativePath = relativePath ?? string.Empty })
            ?? throw new InvalidOperationException("宿主没有返回解析结果。");

        public bool Contains(string path) =>
            _ctx.RequestSync<bool>(PluginHostApi.SandboxContains, new RpcSandboxContainsArgs { Path = path ?? string.Empty });

        public bool TryGetSecret(string name, out string value)
        {
            RpcSecretGetResult result = _ctx.RequestSync<RpcSecretGetResult>(PluginHostApi.SandboxGetSecret, new RpcConfigKeyArgs { Key = name ?? string.Empty })
                                        ?? new RpcSecretGetResult();
            value = result.Value;
            return result.Found;
        }

        public void SetSecret(string name, string value) =>
            _ctx.RequestSyncVoid(PluginHostApi.SandboxSetSecret, new RpcSecretSetArgs { Name = name ?? string.Empty, Value = value ?? string.Empty });

        public void RemoveSecret(string name) =>
            _ctx.RequestSyncVoid(PluginHostApi.SandboxRemoveSecret, new RpcSecretRemoveArgs { Name = name ?? string.Empty });
    }

    private sealed class HostInfoProxy : IHostInfo
    {
        private readonly WorkerContext _ctx;
        private RpcHostInfoData? _cache;

        public HostInfoProxy(WorkerContext ctx) => _ctx = ctx;

        private RpcHostInfoData Data => _cache ??= _ctx.RequestSync<RpcHostInfoData>(PluginHostApi.HostInfo) ?? new RpcHostInfoData();

        public string LauncherVersion => Data.LauncherVersion;
        public string PluginApiVersion => Data.PluginApiVersion;
        public int InstanceCount => Data.InstanceCount;
        public int AccountCount => Data.AccountCount;
        public string ThemeName => Data.ThemeName;
    }
}
