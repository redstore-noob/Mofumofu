using System.Text;
using System.Text.Json;
using Mofumofu.ExtensionAPI;
using Mofumofu.PluginProtocol;

namespace Mofumofu.PluginHost;

/// <summary>
/// 插件侧的 IPluginContext 实现：每个成员都是转发到宿主的 RPC 代理。
/// 这里没有宿主对象、没有令牌、也没有启动器程序集；所有权限校验、路径校验与真实操作都在宿主进程里完成。
/// </summary>
internal sealed class WorkerContext : IPluginContext
{
    private readonly PluginWorker _worker;
    private readonly WorkerUi _ui;
    private readonly WorkerGame _game;
    private readonly WorkerInstances _instances;
    private readonly WorkerDownloads _downloads;
    private readonly WorkerConfig _config;
    private readonly WorkerSandbox _sandbox;
    private readonly WorkerHost _host;

    public WorkerContext(PluginWorker worker, RpcPluginInitArgs init)
    {
        _worker = worker;
        PluginId = init.Id;
        _ui = new WorkerUi(this);
        _game = new WorkerGame(this);
        _instances = new WorkerInstances(this);
        _downloads = new WorkerDownloads(this);
        _config = new WorkerConfig(this);
        _sandbox = new WorkerSandbox(this, init.Id, init.SandboxDirectory);
        _host = new WorkerHost(this);
    }

    internal string PluginId { get; }

    internal PluginWorker Worker => _worker;

    public IUi UI => _ui;
    public IGame Game => _game;
    public IInstances Instances => _instances;
    public IDownloads Downloads => _downloads;
    public IConfig Config => _config;
    public IPluginSandbox Sandbox => _sandbox;
    public IHost Host => _host;

    public void Log(string message) => FireAndForget(PluginHostApi.Log, new RpcLogArgs { Message = message ?? string.Empty });

    internal WorkerUi Ui => _ui;
    internal WorkerGame GameState => _game;
    internal WorkerDownloads DownloadsState => _downloads;

    internal void FireAndForget(string method, object? args)
    {
        _ = Task.Run(async () =>
        {
            try { await RequestRawAsync(method, args).ConfigureAwait(false); }
            catch { /* 日志等单向调用失败不影响插件 */ }
        });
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

    /// <summary>登记句柄的宿主请求失败时（权限不足 / 参数被拒 / 连接断开）回收本地工厂与回调，不能把它们留在注册表里。</summary>
    internal void RegisterHandleOrRelease(string handle, string method, object? args, string? extraCallback = null)
    {
        try
        {
            RequestSyncVoid(method, args);
        }
        catch
        {
            _worker.ReleaseHandle(handle);
            if (extraCallback is not null) _worker.UnregisterCallback(extraCallback);
            throw;
        }
    }

    internal UiNode Bind(UiNode node, string? scope = null) => _worker.Bind(node, scope);

    internal string RegisterCallback(Action<CallbackArgs> handler) => _worker.RegisterCallback(handler);

    internal void UnregisterCallback(string callbackId) => _worker.UnregisterCallback(callbackId);

    internal void ReleaseHandle(string handle) => _worker.ReleaseHandle(handle);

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

    internal void RaiseThemeChanged() => _ui.ThemeState.Raise();
    internal void RaiseGameLaunched() => _game.RaiseLaunched();
    internal void RaiseGameExited(int exitCode) => _game.RaiseExited(exitCode);
    internal void RaiseTaskCompleted(int taskNumber, string title) => _downloads.RaiseTaskCompleted(taskNumber, title);
    internal void RaiseTaskFailed(int taskNumber, string title, string reason) => _downloads.RaiseTaskFailed(taskNumber, title, reason);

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
            try { _owner.RequestSyncVoid(PluginHostApi.Dispose, new RpcHandleArgs { Handle = _handle }); }
            catch { /* 宿主已断开 / 已回收，静默忽略 */ }
            finally { _owner.ReleaseHandle(_handle); }
        }
    }
}

// ---------------------------------------------------------------------------
// UI 域
// ---------------------------------------------------------------------------

internal sealed class WorkerUi : IUi
{
    private readonly WorkerContext _ctx;
    public WorkerUi(WorkerContext ctx)
    {
        _ctx = ctx;
        Popup = new PopupProxy(ctx);
        Pages = new PagesProxy(ctx);
        Widgets = new WidgetsProxy(ctx);
        Taskbar = new TaskbarProxy(ctx);
        Tray = new TrayProxy(ctx);
        Wallpaper = new WallpaperProxy(ctx);
        Styles = new StylesProxy(ctx);
        ThemeState = new ThemeProxy(ctx);
        Icons = new IconsProxy(ctx);
    }

    public IPopup Popup { get; }
    public IPages Pages { get; }
    public IWidgets Widgets { get; }
    public ITaskbar Taskbar { get; }
    public ITray Tray { get; }
    public IWallpaper Wallpaper { get; }
    public IStyles Styles { get; }
    public ITheme Theme => ThemeState;
    public IIcons Icons { get; }
    internal ThemeProxy ThemeState { get; }

    private sealed class PopupProxy : IPopup
    {
        private readonly WorkerContext _ctx;
        public PopupProxy(WorkerContext ctx) => _ctx = ctx;

        public void Toast(string message) =>
            _ctx.RequestSyncVoid(PluginHostApi.PopupToast, new RpcToastArgs { Message = message ?? string.Empty });

        public void Dialog(UiNode content, string title) =>
            _ctx.RequestSyncVoid(PluginHostApi.PopupDialog, new RpcDialogArgs
            {
                Title = title ?? string.Empty,
                Content = _ctx.Bind(content ?? new UiNode()),
            });
    }

    private sealed class PagesProxy : IPages
    {
        private readonly WorkerContext _ctx;
        public PagesProxy(WorkerContext ctx) => _ctx = ctx;

        public IDisposable Inject(string pageId, PageSlot slot, Func<UiNode> content, int order = 0)
        {
            ArgumentNullException.ThrowIfNull(content);
            string handle = _ctx.Worker.NextHandle();
            _ctx.Worker.RegisterFactory(handle, content);
            _ctx.RegisterHandleOrRelease(handle, PluginHostApi.PagesInject, new RpcPagesInjectArgs
            {
                PageId = pageId ?? string.Empty,
                Slot = slot,
                Order = order,
                Handle = handle,
            });
            return _ctx.TrackHandle(handle);
        }

        public IDisposable Register(string name, Func<UiNode> content, UiNode? icon = null, bool isTool = false)
        {
            ArgumentNullException.ThrowIfNull(content);
            string handle = _ctx.Worker.NextHandle();
            _ctx.Worker.RegisterFactory(handle, content);
            // 图标只在注册时绑定一次，不属于页面内容工厂的重建批次；若归到页面句柄上，
            // 首次重建页面内容时的 BeginBuildScope 会把导航图标的回调一并回收。
            UiNode? boundIcon = icon is null ? null : _ctx.Bind(icon);
            _ctx.RegisterHandleOrRelease(handle, PluginHostApi.PagesRegister, new RpcPagesRegisterArgs
            {
                Name = name ?? string.Empty,
                Icon = boundIcon,
                IsTool = isTool,
                Handle = handle,
            });
            return _ctx.TrackHandle(handle);
        }

        public IDisposable RegisterTool(string id, string title, string description, string iconKind, Func<UiNode> content)
        {
            ArgumentNullException.ThrowIfNull(content);
            string handle = _ctx.Worker.NextHandle();
            _ctx.Worker.RegisterFactory(handle, content);
            _ctx.RegisterHandleOrRelease(handle, PluginHostApi.PagesRegisterTool, new RpcPagesRegisterToolArgs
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

    private sealed class WidgetsProxy : IWidgets
    {
        private readonly WorkerContext _ctx;
        public WidgetsProxy(WorkerContext ctx) => _ctx = ctx;

        public IDisposable Add(string id, UiNode content)
        {
            string handle = _ctx.Worker.NextHandle();
            UiNode boundContent = _ctx.Bind(content ?? new UiNode(), handle);
            _ctx.RegisterHandleOrRelease(handle, PluginHostApi.WidgetsAdd, new RpcWidgetsAddArgs
            {
                Id = id ?? string.Empty,
                Content = boundContent,
                Handle = handle,
            });
            return _ctx.TrackHandle(handle);
        }

        public IDisposable AddResponsive(string id, Func<WidgetLayoutContext, UiNode> content)
        {
            ArgumentNullException.ThrowIfNull(content);
            string handle = _ctx.Worker.NextHandle();
            _ctx.Worker.RegisterResponsiveFactory(handle, content);
            _ctx.RegisterHandleOrRelease(handle, PluginHostApi.WidgetsAddResponsive, new RpcWidgetsAddResponsiveArgs
            {
                Id = id ?? string.Empty,
                Handle = handle,
            });
            return _ctx.TrackHandle(handle);
        }

        public void Edit(string id, UiNode content) =>
            _ctx.RequestSyncVoid(PluginHostApi.WidgetsEdit, new RpcWidgetsEditArgs
            {
                Id = id ?? string.Empty,
                Content = _ctx.Bind(content ?? new UiNode()),
            });

        public void SetTitle(string id, string title) =>
            _ctx.RequestSyncVoid(PluginHostApi.WidgetsSetTitle, new RpcWidgetsSetTitleArgs
            {
                Id = id ?? string.Empty,
                Title = title ?? string.Empty,
            });
    }

    private sealed class TaskbarProxy : ITaskbar
    {
        private readonly WorkerContext _ctx;
        public TaskbarProxy(WorkerContext ctx) => _ctx = ctx;

        public IDisposable Add(string id, UiNode icon, Action onClick)
        {
            ArgumentNullException.ThrowIfNull(onClick);
            string callbackId = _ctx.RegisterCallback(_ => onClick());
            string handle = _ctx.Worker.NextHandle();
            UiNode boundIcon = _ctx.Bind(icon ?? new UiNode(), handle);
            _ctx.RegisterHandleOrRelease(handle, PluginHostApi.TaskbarAdd, new RpcTaskbarAddArgs
            {
                Id = id ?? string.Empty,
                Icon = boundIcon,
                CallbackId = callbackId,
                Handle = handle,
            }, callbackId);
            return _ctx.TrackHandle(handle);
        }

        public void NavigateTo(string pageId) =>
            _ctx.RequestSyncVoid(PluginHostApi.TaskbarNavigateTo, new RpcNavigateArgs { PageId = pageId ?? string.Empty });
    }

    private sealed class TrayProxy : ITray
    {
        private readonly WorkerContext _ctx;
        public TrayProxy(WorkerContext ctx) => _ctx = ctx;

        public IDisposable AddMenuItem(string label, Action onClick)
        {
            ArgumentNullException.ThrowIfNull(onClick);
            string callbackId = _ctx.RegisterCallback(_ => onClick());
            string handle = _ctx.Worker.NextHandle();
            _ctx.RegisterHandleOrRelease(handle, PluginHostApi.TrayAddMenuItem, new RpcTrayMenuItemArgs
            {
                Label = label ?? string.Empty,
                CallbackId = callbackId,
                Handle = handle,
            }, callbackId);
            return _ctx.TrackHandle(handle);
        }

        public void Notify(string title, string message) =>
            _ctx.RequestSyncVoid(PluginHostApi.TrayNotify, new RpcTrayNotifyArgs
            {
                Title = title ?? string.Empty,
                Message = message ?? string.Empty,
            });
    }

    private sealed class WallpaperProxy : IWallpaper
    {
        private readonly WorkerContext _ctx;
        public WallpaperProxy(WorkerContext ctx) => _ctx = ctx;

        public IDisposable TakeOver(UiNode content)
        {
            string handle = _ctx.Worker.NextHandle();
            UiNode boundContent = _ctx.Bind(content ?? new UiNode(), handle);
            _ctx.RegisterHandleOrRelease(handle, PluginHostApi.WallpaperTakeOver, new RpcWallpaperArgs
            {
                Content = boundContent,
                Handle = handle,
            });
            return _ctx.TrackHandle(handle);
        }
    }

    private sealed class StylesProxy : IStyles
    {
        private readonly WorkerContext _ctx;
        public StylesProxy(WorkerContext ctx) => _ctx = ctx;

        public IDisposable Add(string xaml)
        {
            string handle = _ctx.Worker.NextHandle();
            _ctx.RequestSyncVoid(PluginHostApi.StylesAddXaml, new RpcStyleXamlArgs
            {
                Xaml = xaml ?? string.Empty,
                Handle = handle,
            });
            return _ctx.TrackHandle(handle);
        }

        public IDisposable AddFile(string relativePath)
        {
            string handle = _ctx.Worker.NextHandle();
            _ctx.RequestSyncVoid(PluginHostApi.StylesAddFile, new RpcStylePathArgs
            {
                Path = relativePath ?? string.Empty,
                Handle = handle,
            });
            return _ctx.TrackHandle(handle);
        }

        public IDisposable Add(Stream xamlStream)
        {
            ArgumentNullException.ThrowIfNull(xamlStream);
            using var memory = new MemoryStream();
            xamlStream.CopyTo(memory);
            return Add(Encoding.UTF8.GetString(memory.ToArray()));
        }
    }

    internal sealed class ThemeProxy : ITheme
    {
        private readonly WorkerContext _ctx;
        private event Action? Handlers;

        public ThemeProxy(WorkerContext ctx) => _ctx = ctx;

        public string AccentHex => _ctx.RequestSync<RpcThemeState>(PluginHostApi.ThemeGet)?.AccentHex ?? "#2F88FF";
        public string Mode => _ctx.RequestSync<RpcThemeState>(PluginHostApi.ThemeGet)?.Mode ?? "dark";
        public bool IsLight => _ctx.RequestSync<RpcThemeState>(PluginHostApi.ThemeGet)?.IsLight ?? false;

        public event Action Changed
        {
            add
            {
                bool first = Handlers is null;
                Handlers += value;
                if (first)
                {
                    try { _ctx.RequestSyncVoid(PluginHostApi.ThemeSubscribe); } catch { }
                }
            }
            remove => Handlers -= value;
        }

        internal void Raise()
        {
            if (Handlers is not { } handlers) return;
            foreach (Delegate handler in handlers.GetInvocationList())
            {
                try { ((Action)handler)(); }
                catch (Exception error) { Console.Error.WriteLine("[plugin] Theme.Changed 回调异常：" + error.Message); }
            }
        }
    }

    private sealed class IconsProxy : IIcons
    {
        private readonly WorkerContext _ctx;
        public IconsProxy(WorkerContext ctx) => _ctx = ctx;

        public IReadOnlyList<string> All => _ctx.RequestSync<string[]>(PluginHostApi.IconKinds) ?? [];

        public bool Exists(string kind)
        {
            if (string.IsNullOrEmpty(kind)) return false;
            try { return _ctx.RequestSync<bool>(PluginHostApi.IconHas, new RpcKindArgs { Kind = kind }); }
            catch { return false; }
        }

        public UiNode? Create(string kind, double size = 16)
        {
            if (string.IsNullOrEmpty(kind)) return null;
            return Exists(kind) ? new UiNode { Type = UiNodeTypes.Icon, Kind = kind, Size = size } : null;
        }
    }
}

// ---------------------------------------------------------------------------
// 游戏 / 实例 / 下载 / 配置 / 沙箱 / 宿主
// ---------------------------------------------------------------------------

internal sealed class WorkerGame : IGame
{
    private readonly WorkerContext _ctx;
    private event Action? LaunchedHandlers;
    private event Action<int>? ExitedHandlers;
    private bool _subscribed;

    public WorkerGame(WorkerContext ctx) => _ctx = ctx;

    public async Task<IReadOnlyList<InstanceInfo>> GetInstancesAsync(CancellationToken cancellationToken = default)
    {
        InstanceInfo[]? items = await _ctx.RequestAsync<InstanceInfo[]>(PluginHostApi.GameGetInstances, null, cancellationToken).ConfigureAwait(false);
        return items ?? [];
    }

    public async Task<InstanceInfo?> GetSelectedInstanceAsync(CancellationToken cancellationToken = default) =>
        await _ctx.RequestAsync<InstanceInfo>(PluginHostApi.GameGetSelectedInstance, null, cancellationToken).ConfigureAwait(false);

    public async Task LaunchSelectedAsync(CancellationToken cancellationToken = default) =>
        await _ctx.RequestRawAsync(PluginHostApi.GameLaunchSelected, null, cancellationToken).ConfigureAwait(false);

    public bool IsRunning => _ctx.RequestSync<bool>(PluginHostApi.GameIsRunning);

    public event Action Launched
    {
        add { EnsureSubscribed(); LaunchedHandlers += value; }
        remove => LaunchedHandlers -= value;
    }

    public event Action<int> Exited
    {
        add { EnsureSubscribed(); ExitedHandlers += value; }
        remove => ExitedHandlers -= value;
    }

    private void EnsureSubscribed()
    {
        if (_subscribed) return;
        _subscribed = true;
        try { _ctx.RequestSyncVoid(PluginHostApi.GameSubscribe); } catch { }
    }

    internal void RaiseLaunched()
    {
        if (LaunchedHandlers is not { } handlers) return;
        foreach (Delegate handler in handlers.GetInvocationList())
        {
            try { ((Action)handler)(); }
            catch (Exception error) { Console.Error.WriteLine("[plugin] Game.Launched 回调异常：" + error.Message); }
        }
    }

    internal void RaiseExited(int exitCode)
    {
        if (ExitedHandlers is not { } handlers) return;
        foreach (Delegate handler in handlers.GetInvocationList())
        {
            try { ((Action<int>)handler)(exitCode); }
            catch (Exception error) { Console.Error.WriteLine("[plugin] Game.Exited 回调异常：" + error.Message); }
        }
    }
}

internal sealed class WorkerInstances : IInstances
{
    private readonly WorkerContext _ctx;
    public WorkerInstances(WorkerContext ctx) => _ctx = ctx;

    public async Task<IReadOnlyList<ModFileInfo>> GetModsAsync(string instanceId, CancellationToken cancellationToken = default) =>
        await _ctx.RequestAsync<ModFileInfo[]>(PluginHostApi.InstancesGetMods,
            new RpcInstanceArgs { InstanceId = instanceId ?? string.Empty }, cancellationToken).ConfigureAwait(false) ?? [];

    public async Task<bool> SetModEnabledAsync(string instanceId, string fileName, bool enabled) =>
        await _ctx.RequestAsync<bool>(PluginHostApi.InstancesSetModEnabled, new RpcModSetArgs
        {
            InstanceId = instanceId ?? string.Empty,
            FileName = fileName ?? string.Empty,
            Enabled = enabled,
        }).ConfigureAwait(false);

    public async Task<bool> DeleteModAsync(string instanceId, string fileName) =>
        await _ctx.RequestAsync<bool>(PluginHostApi.InstancesDeleteMod, new RpcModDeleteArgs
        {
            InstanceId = instanceId ?? string.Empty,
            FileName = fileName ?? string.Empty,
        }).ConfigureAwait(false);
}

internal sealed class WorkerDownloads : IDownloads
{
    private sealed class ProgressDto
    {
        public int Completed { get; set; }
        public int Total { get; set; }
        public string Detail { get; set; } = string.Empty;
    }

    private sealed class JavaProgressDto
    {
        public string Phase { get; set; } = string.Empty;
        public long CompletedBytes { get; set; }
        public long TotalBytes { get; set; }
    }

    private readonly WorkerContext _ctx;
    private int[]? _supported;
    private event Action<int, string>? Completed;
    private event Action<int, string, string>? Failed;
    private bool _subscribed;

    public WorkerDownloads(WorkerContext ctx) => _ctx = ctx;

    public async Task<IReadOnlyList<DownloadableVersionInfo>> GetVersionsAsync(CancellationToken cancellationToken = default) =>
        await _ctx.RequestAsync<DownloadableVersionInfo[]>(PluginHostApi.DownloadsGetVersions, null, cancellationToken).ConfigureAwait(false) ?? [];

    public async Task<IReadOnlyList<LoaderVersionInfo>> GetLoaderVersionsAsync(ModLoaderType loader, string gameVersion, CancellationToken cancellationToken = default) =>
        await _ctx.RequestAsync<LoaderVersionInfo[]>(PluginHostApi.DownloadsGetLoaderVersions,
            new RpcLoaderVersionsArgs { Loader = loader, GameVersion = gameVersion ?? string.Empty }, cancellationToken).ConfigureAwait(false) ?? [];

    public async Task<InstanceInfo> InstallInstanceAsync(InstanceInstallRequest request, IProgress<InstanceInstallProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        string? progressId = _ctx.RegisterProgress(progress, el => el.Deserialize<InstanceInstallProgress>(ProtocolJson.Options)!);
        try
        {
            return await _ctx.RequestAsync<InstanceInfo>(PluginHostApi.DownloadsInstallInstance,
                new RpcInstallInstanceArgs { Request = request, ProgressId = progressId }, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("宿主没有返回安装结果。");
        }
        finally
        {
            _ctx.UnregisterProgress(progressId);
        }
    }

    public async Task<IReadOnlyList<ResourceProject>> SearchResourcesAsync(string query, ResourceKind kind, string? gameVersion = null, string? loader = null, int limit = 20, int offset = 0, CancellationToken cancellationToken = default) =>
        await _ctx.RequestAsync<ResourceProject[]>(PluginHostApi.DownloadsSearchResources, new RpcSearchResourcesArgs
        {
            Query = query ?? string.Empty,
            Kind = kind,
            GameVersion = gameVersion,
            Loader = loader,
            Limit = limit,
            Offset = offset,
        }, cancellationToken).ConfigureAwait(false) ?? [];

    public async Task<IReadOnlyList<ResourceFileInfo>> GetResourceFilesAsync(string projectId, string? gameVersion = null, string? loader = null, CancellationToken cancellationToken = default) =>
        await _ctx.RequestAsync<ResourceFileInfo[]>(PluginHostApi.DownloadsGetResourceFiles, new RpcResourceFilesArgs
        {
            ProjectId = projectId ?? string.Empty,
            GameVersion = gameVersion,
            Loader = loader,
        }, cancellationToken).ConfigureAwait(false) ?? [];

    public async Task<ResourceDownloadResult> DownloadResourceAsync(string versionId, ResourceKind kind, string instanceId, string? gameVersion = null, string? loader = null, bool includeDependencies = true, IProgress<ResourceDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        string? progressId = _ctx.RegisterProgress(progress, el =>
        {
            ProgressDto dto = el.Deserialize<ProgressDto>(ProtocolJson.Options) ?? new ProgressDto();
            return new ResourceDownloadProgress(dto.Completed, dto.Total, dto.Detail);
        });
        try
        {
            return await _ctx.RequestAsync<ResourceDownloadResult>(PluginHostApi.DownloadsDownloadResource, new RpcDownloadResourceArgs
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

    public async Task<ResourceDownloadResult> DownloadCurseForgeModAsync(int modId, int fileId, string instanceId, IProgress<ResourceDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        string? progressId = _ctx.RegisterProgress(progress, el =>
        {
            ProgressDto dto = el.Deserialize<ProgressDto>(ProtocolJson.Options) ?? new ProgressDto();
            return new ResourceDownloadProgress(dto.Completed, dto.Total, dto.Detail);
        });
        try
        {
            return await _ctx.RequestAsync<ResourceDownloadResult>(PluginHostApi.DownloadsDownloadCurseForgeMod, new RpcCurseForgeArgs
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

    public IReadOnlyList<int> SupportedJavaMajors =>
        _supported ??= _ctx.RequestSync<int[]>(PluginHostApi.DownloadsSupportedJavaMajors) ?? [];

    public async Task<IReadOnlyList<JavaRuntimeChoice>> GetJavaRuntimesAsync(CancellationToken cancellationToken = default) =>
        await _ctx.RequestAsync<JavaRuntimeChoice[]>(PluginHostApi.DownloadsGetJavaRuntimes, null, cancellationToken).ConfigureAwait(false) ?? [];

    public async Task<InstalledJavaInfo?> InstallJavaAsync(int majorVersion, IProgress<JavaInstallProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        string? progressId = _ctx.RegisterProgress(progress, el =>
        {
            JavaProgressDto dto = el.Deserialize<JavaProgressDto>(ProtocolJson.Options) ?? new JavaProgressDto();
            return new JavaInstallProgress(dto.Phase, dto.CompletedBytes, dto.TotalBytes);
        });
        try
        {
            return await _ctx.RequestAsync<InstalledJavaInfo>(PluginHostApi.DownloadsInstallJava, new RpcJavaInstallArgs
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

    public async Task<IReadOnlyList<InstalledJavaInfo>> GetInstalledJavaAsync(CancellationToken cancellationToken = default) =>
        await _ctx.RequestAsync<InstalledJavaInfo[]>(PluginHostApi.DownloadsGetInstalledJava, null, cancellationToken).ConfigureAwait(false) ?? [];

    public async Task<DownloadTask?> GetTaskAsync(int taskNumber, CancellationToken cancellationToken = default) =>
        await _ctx.RequestAsync<DownloadTask>(PluginHostApi.TasksGet, new RpcTaskNumberArgs { TaskNumber = taskNumber }, cancellationToken).ConfigureAwait(false);

    public async Task<bool> CancelTaskAsync(int taskNumber) =>
        await _ctx.RequestAsync<bool>(PluginHostApi.TasksCancel, new RpcTaskNumberArgs { TaskNumber = taskNumber }).ConfigureAwait(false);

    public async Task<bool> SetTaskPausedAsync(int taskNumber, bool paused) =>
        await _ctx.RequestAsync<bool>(PluginHostApi.TasksSetPaused, new RpcTaskPauseArgs { TaskNumber = taskNumber, Paused = paused }).ConfigureAwait(false);

    public event Action<int, string> TaskCompleted
    {
        add { EnsureSubscribed(); Completed += value; }
        remove => Completed -= value;
    }

    public event Action<int, string, string> TaskFailed
    {
        add { EnsureSubscribed(); Failed += value; }
        remove => Failed -= value;
    }

    private void EnsureSubscribed()
    {
        if (_subscribed) return;
        _subscribed = true;
        try { _ctx.RequestSyncVoid(PluginHostApi.TasksSubscribe); } catch { }
    }

    internal void RaiseTaskCompleted(int taskNumber, string title)
    {
        if (Completed is not { } handlers) return;
        foreach (Delegate handler in handlers.GetInvocationList())
        {
            try { ((Action<int, string>)handler)(taskNumber, title); }
            catch (Exception error) { Console.Error.WriteLine("[plugin] Downloads.TaskCompleted 回调异常：" + error.Message); }
        }
    }

    internal void RaiseTaskFailed(int taskNumber, string title, string reason)
    {
        if (Failed is not { } handlers) return;
        foreach (Delegate handler in handlers.GetInvocationList())
        {
            try { ((Action<int, string, string>)handler)(taskNumber, title, reason); }
            catch (Exception error) { Console.Error.WriteLine("[plugin] Downloads.TaskFailed 回调异常：" + error.Message); }
        }
    }
}

internal sealed class WorkerConfig : IConfig
{
    private readonly WorkerContext _ctx;
    public WorkerConfig(WorkerContext ctx) => _ctx = ctx;

    public string? Get(string key) =>
        _ctx.RequestSync<string>(PluginHostApi.ConfigGet, new RpcConfigKeyArgs { Key = key ?? string.Empty });

    public bool Set(string key, string value) =>
        _ctx.RequestSync<bool>(PluginHostApi.ConfigSet, new RpcConfigSetArgs { Key = key ?? string.Empty, Value = value ?? string.Empty });

    public bool Remove(string key) =>
        _ctx.RequestSync<bool>(PluginHostApi.ConfigRemove, new RpcConfigKeyArgs { Key = key ?? string.Empty });
}

internal sealed class WorkerSandbox : IPluginSandbox
{
    private readonly WorkerContext _ctx;

    public WorkerSandbox(WorkerContext ctx, string sandboxId, string dataDirectory)
    {
        _ctx = ctx;
        Id = sandboxId;
        DataDirectory = dataDirectory;
    }

    public string Id { get; }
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

internal sealed class WorkerHost : IHost
{
    private readonly WorkerContext _ctx;
    private RpcHostInfoData? _cache;

    public WorkerHost(WorkerContext ctx) => _ctx = ctx;

    private RpcHostInfoData Data => _cache ??= _ctx.RequestSync<RpcHostInfoData>(PluginHostApi.HostInfo) ?? new RpcHostInfoData();

    public string LauncherVersion => Data.LauncherVersion;
    public string PluginApiVersion => Data.PluginApiVersion;
    public int InstanceCount => Data.InstanceCount;
    public int AccountCount => Data.AccountCount;
    public string ThemeName => Data.ThemeName;
    public int RemainingMemoryMb => Data.RemainingMemoryMb;

    public async Task<ServerStatus> GetServerStatusAsync(string serverUrl, CancellationToken cancellationToken = default) =>
        await _ctx.RequestAsync<ServerStatus>(PluginHostApi.HostServerStatus,
            new RpcServerStatusArgs { ServerUrl = serverUrl ?? string.Empty }, cancellationToken).ConfigureAwait(false)
        ?? throw new InvalidOperationException("宿主没有返回服务器状态。");
}
