using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Threading;
using MofuCore.Download.CurseForge;
using MofuCore.Download.Minecraft;
using MofuCore.Download.Modrinth;
using MofuCore.Java;
using MofuCore.Launch;
using Mofumofu.ExtensionAPI;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Views.Widgets;
using Mofumofu.PluginProtocol;
using NekoUI.Controls;
using NekoUI.Services;
using ApiBreakpoint = Mofumofu.ExtensionAPI.WidgetBreakpoint;
using CreatorToolModel = Mofumofu.Launcher.Models.CreatorTool;
using HostBreakpoint = Mofumofu.Launcher.Views.Widgets.WidgetBreakpoint;

namespace Mofumofu.Launcher.Services.Plugins;

/// <summary>
/// 一个插件的宿主侧会话：持有它的独立工作进程（受限令牌沙箱 + Job 对象）、通信管道与 RPC 分发。
///
/// 插件代码全部跑在工作进程里；宿主进程只认消息、不认对象：
/// 每条来自插件的请求都先做权限校验，再把参数当纯数据使用（界面节点渲染成宿主控件、事件用回调标识回传）。
/// 工作进程里没有启动器的程序集、内存与文件访问也被系统沙箱限制，因此插件拿不到令牌等隐私数据。
/// </summary>
internal sealed class PluginSession : IDisposable
{
    private readonly PluginRuntime _runtime;
    private readonly PluginSandbox _sandbox;
    private readonly PluginUiRenderer _renderer;
    private readonly string _pluginId;
    private readonly string _pluginName;
    private readonly object _gate = new();
    private readonly Dictionary<string, IDisposable> _handles = new(StringComparer.Ordinal);

    private RpcConnection? _rpc;
    private IPluginWorkerProcess? _process;
    private bool _disposed;
    private bool _themeSubscribed;
    private bool _gameSubscribed;
    private int _gone;

    private static readonly object SourceGate = new();
    private static bool _launchEventsHooked;
    private static event Action? SourceGameLaunched;
    private static event Action<int>? SourceGameExited;

    /// <summary>工作进程意外退出 / 被击杀时触发；参数是给用户看的原因。</summary>
    public event Action<PluginSession, string>? Terminated;

    public PluginSession(PluginRuntime runtime)
    {
        _runtime = runtime;
        _pluginId = runtime.Manifest.Id;
        _pluginName = runtime.Manifest.Name;
        _sandbox = PluginSandboxRegistry.Create(_pluginId);
        _renderer = new PluginUiRenderer(_pluginName, (id, text, flag) => SendCallback(id, text, flag));
    }

    public string PluginId => _pluginId;

    public PluginSandbox Sandbox => _sandbox;

    public bool IsRunning => _process is not null && _disposed == false && _rpc is { IsClosed: false };

    /// <summary>测试用：当前工作进程的 PID。</summary>
    internal int? WorkerProcessId => _process?.Process.Id;

    // ------------------------------------------------------------------
    // 启动 / 终止
    // ------------------------------------------------------------------

    public async Task<RpcPluginInitResult> StartAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        string pluginDir = Path.GetFullPath(_runtime.Manifest.Directory);
        string sandboxDir = _sandbox.DataDirectory;
        string workerDir = ResolveWorkerDirectory();
        string pipeName = "mofumofu-plugin-" + Guid.NewGuid().ToString("N");

        // 进程在平台沙箱里启动（Windows 受限令牌+ACL+Job / Linux bubblewrap / 其它平台独立进程）；
        // 失败的异常由调用方按 fail-closed 处理（不加载插件）。
        // 沙箱启动是纯 Win32 / ACL 工作（递归给限制 SID 授权 + 受限令牌建进程），冷启动实测 6 秒级。
        // 它原来跑在调用线程（UI 线程）上，会把整个界面冻住：窗口不会报「未响应」，但点什么都没反应。
        // 挪到线程池，宿主界面在插件启动期间保持可交互。
        IPluginWorkerProcess process = await Task.Run(
            () => PluginProcessSandbox.Start(_pluginId, pluginDir, sandboxDir, workerDir, pipeName),
            cancellationToken).ConfigureAwait(true);
        _process = process;
        PluginLog.Host($"{_pluginId} 工作进程已启动（pid {process.Process.Id}，隔离方式：{process.Isolation}）");

        var rpc = new RpcConnection(process.PipeStream);
        _rpc = rpc;
        rpc.OnRequest = HandleRequestAsync;
        rpc.OnNotify = HandleWorkerNotify;
        rpc.Closed += OnConnectionClosed;

        // 连接竞速：工作进程提前退出（例如 sandbox-exec / bwrap 启动失败）时立刻失败并带上诊断日志，
        // 不要干等 15 秒只报一句“A task was canceled”。
        Task connectTask = process.EnsureConnectedAsync(cancellationToken);
        Task exitTask = process.Process.WaitForExitAsync(CancellationToken.None);
        Task delayTask = Task.Delay(TimeSpan.FromSeconds(15), cancellationToken);
        Task finished = await Task.WhenAny(connectTask, exitTask, delayTask).ConfigureAwait(false);
        if (finished == connectTask)
        {
            await connectTask.ConfigureAwait(false);
        }
        else
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (finished == exitTask)
            {
                int exitCode = -1;
                try { exitCode = process.Process.ExitCode; } catch { }
                throw new InvalidOperationException(
                    $"插件工作进程在连接前退出（退出码 {exitCode}）。{ReadWorkerDiagnostics(sandboxDir)}");
            }
            throw new TimeoutException("插件工作进程在 15 秒内没有连接宿主。" + ReadWorkerDiagnostics(sandboxDir));
        }

        rpc.Start();

        try
        {
            process.Process.EnableRaisingEvents = true;
            process.Process.Exited += (_, _) => OnWorkerGone("插件进程已退出");
        }
        catch
        {
            // 拿不到退出事件时靠管道断开感知。
        }

        var initArgs = new RpcPluginInitArgs
        {
            Id = _pluginId,
            Name = _pluginName,
            Version = _runtime.Manifest.Version,
            Description = _runtime.Manifest.Description,
            Permissions = _runtime.Manifest.Permissions.ToArray(),
            PluginDirectory = pluginDir,
            SandboxDirectory = sandboxDir,
            ApiVersion = _runtime.Manifest.ApiVersion,
        };

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        try
        {
            return await rpc.RequestAsync<RpcPluginInitResult>(PluginWorkerApi.Init, initArgs, timeoutCts.Token)
                       .ConfigureAwait(false)
                   ?? new RpcPluginInitResult { Accepted = false, Error = "工作进程没有响应初始化请求" };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("插件初始化超时（" + timeout.TotalSeconds.ToString("0") + " 秒）");
        }
    }

    /// <summary>读取工作进程诊断日志（不抛异常），优先保留 stderr / 工作进程日志，拼进启动失败错误里方便定位。</summary>
    private static string ReadWorkerDiagnostics(string sandboxDirectory)
    {
        var parts = new List<string>();
        string launchPath = Path.Combine(sandboxDirectory, "worker-launch.log");
        try
        {
            if (File.Exists(launchPath))
            {
                string text = ReadSharedText(launchPath, 64 * 1024);
                var kept = new List<string>();
                foreach (string rawLine in text.Replace("\r", string.Empty).Split('\n'))
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0 || line.StartsWith("args=", StringComparison.Ordinal)) continue;
                    if (line.StartsWith("[stderr]", StringComparison.Ordinal)
                        || line.StartsWith("isolation=", StringComparison.Ordinal)
                        || line.StartsWith("command=", StringComparison.Ordinal)
                        || line.StartsWith("dotnet=", StringComparison.Ordinal))
                    {
                        kept.Add(line);
                    }
                }
                if (kept.Count > 0)
                {
                    string joined = string.Join(" | ", kept);
                    if (joined.Length > 1000) joined = joined[^1000..];
                    parts.Add("launch: " + joined);
                }
            }
        }
        catch
        {
        }

        string logPath = Path.Combine(sandboxDirectory, "worker.log");
        try
        {
            if (File.Exists(logPath))
            {
                string text = ReadSharedText(logPath, 4096).Trim().Replace("\r", " ").Replace("\n", " | ");
                if (text.Length > 800) text = text[^800..];
                if (text.Length > 0) parts.Add("worker.log: " + text);
            }
        }
        catch
        {
        }

        return parts.Count == 0 ? "（未找到工作进程日志）" : string.Join("；", parts);
    }

    private static string ReadSharedText(string path, int maxChars)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var buffer = new char[4096];
        var builder = new StringBuilder();
        while (builder.Length < maxChars)
        {
            int read = reader.Read(buffer, 0, buffer.Length);
            if (read <= 0) break;
            builder.Append(buffer, 0, read);
        }
        return builder.ToString();
    }

    private static string ResolveWorkerDirectory()
    {
        string nested = Path.Combine(AppContext.BaseDirectory, "PluginHost");
        if (PluginProcessSandbox.WorkerExists(nested)) return nested;
        if (PluginProcessSandbox.WorkerExists(AppContext.BaseDirectory)) return AppContext.BaseDirectory;
        return nested;
    }

    private void OnConnectionClosed(Exception? error) => OnWorkerGone("插件工作进程已结束");

    private void OnWorkerGone(string reason)
    {
        if (_disposed) return;
        if (Interlocked.Exchange(ref _gone, 1) != 0) return;

        string detail = reason;
        try
        {
            if (_process is { } process && process.Process.HasExited)
            {
                detail = reason + "（退出码 " + process.Process.ExitCode + "）";
            }
        }
        catch
        {
        }

        Terminated?.Invoke(this, detail);
    }

    /// <summary>安全违规 / 恶意行为：立刻终止工作进程，并通知管理器把插件标成异常。</summary>
    internal void ReportViolation(string reason)
    {
        if (_disposed) return;
        PluginLog.Host($"{_pluginId} 触发安全违规：{reason}");
        OnWorkerGone("安全违规：" + reason);
        try { _process?.Terminate(); } catch { }
        try { _rpc?.Dispose(); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_themeSubscribed)
        {
            _themeSubscribed = false;
            try { ThemeManager.ThemeChanged -= OnHostThemeChanged; } catch { }
        }

        if (_gameSubscribed)
        {
            _gameSubscribed = false;
            try
            {
                SourceGameLaunched -= OnSourceGameLaunched;
                SourceGameExited -= OnSourceGameExited;
            }
            catch
            {
            }
        }

        // 回收插件登记的全部界面注册句柄（在 UI 线程上撤销）。
        List<IDisposable> registrations = DisposeAndCollectRegistrations();
        if (registrations.Count > 0)
        {
            void Release()
            {
                foreach (IDisposable registration in registrations)
                {
                    try { registration.Dispose(); } catch (Exception error) { PluginLog.Host($"回收 {_pluginId} 的注册句柄失败：{error.Message}"); }
                }
            }

            try
            {
                if (!PluginUiDispatch.HasApplication || Dispatcher.UIThread.CheckAccess()) Release();
                else Dispatcher.UIThread.InvokeAsync(Release).GetTask().Wait(TimeSpan.FromSeconds(3));
            }
            catch
            {
                Release();
            }
        }

        // 先终止整个工作进程树，再关闭管道：反过来（先关管道）会让工作进程先正常退出，
        // macOS 上根进程已退出时就无法枚举并清理它已经拉起、被重新挂到 launchd 的子孙进程。
        try { _process?.Dispose(); } catch { }
        try { _rpc?.Dispose(); } catch { }
        _rpc = null;
        _process = null;

        PluginSandboxRegistry.Destroy(_pluginId);
    }

    private List<IDisposable> DisposeAndCollectRegistrations()
    {
        List<IDisposable> registrations = [];
        lock (_gate)
        {
            registrations.AddRange(_handles.Values);
            _handles.Clear();
            registrations.AddRange(_sessionRegistrations);
            _sessionRegistrations.Clear();
        }
        return registrations;
    }

    private readonly List<IDisposable> _sessionRegistrations = [];

    private void AddHandle(string handle, IDisposable registration)
    {
        bool duplicate;
        lock (_gate)
        {
            if (_handles.ContainsKey(handle))
            {
                duplicate = true;
            }
            else
            {
                _handles[handle] = registration;
                duplicate = false;
            }
        }

        if (!duplicate) return;

        // 重复句柄不能静默覆盖：被覆盖的旧注册会脱离 _handles 的回收列表，插件卸载 / 重登后仍留在宿主里
        //（例如 Styles 永久挂在 App.Styles 上）。撤销这次刚创建的新注册并把错误回传插件。
        void Release()
        {
            try { registration.Dispose(); }
            catch (Exception error) { PluginLog.Host($"撤销 {_pluginId} 重复句柄 {handle} 的注册失败：{error.Message}"); }
        }
        try
        {
            if (!PluginUiDispatch.HasApplication || Dispatcher.UIThread.CheckAccess()) Release();
            else Dispatcher.UIThread.Post(Release);
        }
        catch
        {
            Release();
        }
        throw new InvalidOperationException("句柄已被占用：" + handle);
    }

    private void AddSessionRegistration(IDisposable registration)
    {
        lock (_gate) _sessionRegistrations.Add(registration);
    }

    // ------------------------------------------------------------------
    // 宿主 → 工作进程 的调用与通知
    // ------------------------------------------------------------------

    private void FireNotify(string method, object? args)
    {
        if (_disposed || _rpc is not { } rpc) return;
        try
        {
            Task task = rpc.NotifyAsync(method, args);
            _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
        catch
        {
            // 连接已断，忽略。
        }
    }

    private void SendCallback(string callbackId, string? text, bool? flag) =>
        FireNotify(PluginNotify.Callback, new RpcCallbackArgs { Id = callbackId, Text = text, Flag = flag });

    private void SendProgress<T>(string? progressId, T value)
    {
        if (string.IsNullOrEmpty(progressId)) return;
        FireNotify(PluginNotify.Progress, new RpcProgressArgs
        {
            ProgressId = progressId!,
            Value = ProtocolJson.ToElement(value) ?? default,
        });
    }

    private sealed class RelayProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private IProgress<T>? RemoteProgress<T>(string? progressId) =>
        string.IsNullOrEmpty(progressId) ? null : new RelayProgress<T>(value => SendProgress(progressId, value));

    /// <summary>宿主向工作进程请求构建一棵界面树（页面 / 小组件 / 内容工厂）。</summary>
    public async Task<RpcUiBuildResult> BuildUiAsync(RpcUiBuildArgs args, CancellationToken cancellationToken = default)
    {
        if (_disposed || _rpc is not { IsClosed: false } rpc) return new RpcUiBuildResult { Error = "插件已卸载" };
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            RpcUiBuildResult? result = await rpc.RequestAsync<RpcUiBuildResult>(PluginWorkerApi.UiBuild, args, cts.Token)
                .ConfigureAwait(false);
            return result ?? new RpcUiBuildResult();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new RpcUiBuildResult { Error = "界面构建超时" };
        }
        catch (Exception error)
        {
            return new RpcUiBuildResult { Error = error.Message };
        }
    }

    /// <summary>让工作进程执行启动钩子 LaunchingAsync；超时或异常一律按放行处理（由 PluginManager 决定策略）。</summary>
    public async Task<RpcLaunchHookResult?> RunLaunchHookAsync(RpcLaunchHookArgs args, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (_disposed || _rpc is not { IsClosed: false } rpc) return null;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);
            return await rpc.RequestAsync<RpcLaunchHookResult>(PluginWorkerApi.LaunchHook, args, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            PluginLog.Write(_pluginId, "启动钩子超时，按放行处理");
            return null;
        }
        catch (Exception error)
        {
            PluginLog.Write(_pluginId, "启动钩子异常（按放行处理）：" + error.Message);
            return null;
        }
    }

    public void NotifyGameCrashed(string crashedLog) =>
        FireNotify(PluginNotify.GameCrashed, new RpcGameCrashedArgs { CrashedLog = crashedLog ?? string.Empty });

    public void NotifyGameStopped(GameSession session) =>
        FireNotify(PluginNotify.GameStopped, new RpcGameStoppedArgs { Session = session });

    public void NotifyTaskCompleted(int taskNumber, string title) =>
        FireNotify(PluginNotify.TaskCompleted, new RpcTaskHookArgs { TaskNumber = taskNumber, Title = title });

    public void NotifyTaskFailed(int taskNumber, string title, string reason) =>
        FireNotify(PluginNotify.TaskFailed, new RpcTaskHookArgs { TaskNumber = taskNumber, Title = title, Reason = reason });

    private void OnHostThemeChanged() => FireNotify(PluginNotify.ThemeChanged, null);

    private void OnSourceGameLaunched() => FireNotify(PluginNotify.GameLaunched, null);

    private void OnSourceGameExited(int exitCode) =>
        FireNotify(PluginNotify.GameExited, new RpcGameExitedArgs { ExitCode = exitCode });

    private void EnsureThemeSubscription()
    {
        if (_themeSubscribed) return;
        _themeSubscribed = true;
        ThemeManager.ThemeChanged += OnHostThemeChanged;
    }

    private void EnsureGameSubscription()
    {
        lock (SourceGate)
        {
            if (!_launchEventsHooked)
            {
                _launchEventsHooked = true;
                LaunchProgress.Shared.ProcessStarted += _ => SourceGameLaunched?.Invoke();
                LaunchProgress.Shared.Completed += (_, e) => SourceGameExited?.Invoke(e.ExitCode ?? -1);
            }
        }

        if (_gameSubscribed) return;
        _gameSubscribed = true;
        SourceGameLaunched += OnSourceGameLaunched;
        SourceGameExited += OnSourceGameExited;
    }

    // ------------------------------------------------------------------
    // 工作进程 → 宿主 的请求分发
    // ------------------------------------------------------------------

    public async Task<object?> HandleRequestAsync(string method, JsonElement? parameters, CancellationToken cancellationToken)
    {
        if (_disposed) throw new RpcRemoteException(RpcErrorCodes.Failed, "插件已卸载。");

        try
        {
            switch (method)
            {
                case PluginHostApi.Log:
                    PluginLog.Write(_pluginId, Req<RpcLogArgs>(parameters).Message);
                    return null;

                case PluginHostApi.IconHas:
                {
                    string kind = Req<RpcKindArgs>(parameters).Kind;
                    // IconParkGlyphs 里的 Geometry 是线程亲和的 Avalonia 对象：静态构造归属首次访问的线程。
                    // RPC 请求跑在线程池线程上，必须回到 UI 线程查表，避免把整份图标缓存归属到后台线程。
                    return await OnUiAsync(() => IsKnownIcon(kind)).ConfigureAwait(false);
                }

                case PluginHostApi.IconKinds:
                    return await OnUiAsync(() =>
                        IconParkGlyphs.ByKey.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray()).ConfigureAwait(false);

                case PluginHostApi.PopupToast:
                {
                    Demand(PluginPermissions.Notify);
                    string message = Req<RpcToastArgs>(parameters).Message;
                    await OnUiAsync(() => Shell.Toast($"[{_pluginName}] {message}")).ConfigureAwait(false);
                    return null;
                }

                case PluginHostApi.PopupDialog:
                {
                    Demand(PluginPermissions.Notify);
                    RpcDialogArgs args = Req<RpcDialogArgs>(parameters);
                    await OnUiAsync(() => Shell.Dialog(_renderer.Render(args.Content), args.Title)).ConfigureAwait(false);
                    return null;
                }

                case PluginHostApi.PagesInject:
                {
                    Demand(PluginPermissions.Widget);
                    RpcPagesInjectArgs args = Req<RpcPagesInjectArgs>(parameters);
                    string handle = args.Handle;
                    IDisposable registration = await OnUiAsync(() =>
                        PageComposer.Current.Add(args.PageId ?? string.Empty, args.Slot,
                            () => CreateAsyncControl("pageContent", handle, null), args.Order)).ConfigureAwait(false);
                    AddHandle(handle, registration);
                    return null;
                }

                case PluginHostApi.PagesRegister:
                {
                    Demand(PluginPermissions.Widget);
                    RpcPagesRegisterArgs args = Req<RpcPagesRegisterArgs>(parameters);
                    string handle = args.Handle;
                    string pageId = $"ext:{_pluginId}:{Guid.NewGuid():N}";
                    IDisposable registration = await OnUiAsync(() =>
                    {
                        Control icon = args.Icon is null ? CreateDefaultIcon() : _renderer.Render(args.Icon);
                        return MainWindow.RegisterPluginPage(pageId, args.Name ?? string.Empty, icon,
                            () => CreateAsyncControl("page", handle, null), args.IsTool);
                    }).ConfigureAwait(false);
                    AddHandle(handle, registration);
                    return null;
                }

                case PluginHostApi.PagesRegisterTool:
                {
                    Demand(PluginPermissions.Widget);
                    RpcPagesRegisterToolArgs args = Req<RpcPagesRegisterToolArgs>(parameters);
                    if (string.IsNullOrWhiteSpace(args.Id)) throw new ArgumentException("工具 id 不能为空。");
                    string handle = args.Handle;
                    IDisposable registration = await OnUiAsync(() =>
                    {
                        string toolId = ClaimResource(args.Id);
                        var tool = new CreatorToolModel(
                            toolId,
                            string.IsNullOrWhiteSpace(args.Title) ? toolId : args.Title,
                            args.Description ?? string.Empty,
                            string.IsNullOrWhiteSpace(args.IconKind) ? "IconFluentPuzzle" : args.IconKind,
                            "#3FC6C1");
                        return CreatorToolCatalog.Register(tool, () => CreateAsyncControl("creatorTool", handle, null));
                    }).ConfigureAwait(false);
                    AddHandle(handle, registration);
                    return null;
                }

                case PluginHostApi.WidgetsAdd:
                {
                    Demand(PluginPermissions.Widget);
                    RpcWidgetsAddArgs args = Req<RpcWidgetsAddArgs>(parameters);
                    UiNode widget = args.Content;
                    IDisposable registration = await OnUiAsync(() =>
                    {
                        string uniqueId = ClaimResource(args.Id);
                        return WidgetRegistry.RegisterDynamic(
                            uniqueId,
                            Localization.Localization.T($"Widgets.{uniqueId}.Title", _pluginName),
                            _runtime.Manifest.Description,
                            () => _renderer.Render(widget),
                            4, 3);
                    }).ConfigureAwait(false);
                    AddHandle(args.Handle, registration);
                    return null;
                }

                case PluginHostApi.WidgetsAddResponsive:
                {
                    Demand(PluginPermissions.Widget);
                    RpcWidgetsAddResponsiveArgs args = Req<RpcWidgetsAddResponsiveArgs>(parameters);
                    string handle = args.Handle;
                    IDisposable registration = await OnUiAsync(() =>
                    {
                        string uniqueId = ClaimResource(args.Id);
                        return WidgetRegistry.RegisterDynamicResponsive(
                            uniqueId,
                            Localization.Localization.T($"Widgets.{uniqueId}.Title", _pluginName),
                            _runtime.Manifest.Description,
                            size => CreateAsyncControl("widgetResponsive", handle, size),
                            4, 3);
                    }).ConfigureAwait(false);
                    AddHandle(handle, registration);
                    return null;
                }

                case PluginHostApi.WidgetsSetTitle:
                {
                    Demand(PluginPermissions.Widget);
                    RpcWidgetsSetTitleArgs args = Req<RpcWidgetsSetTitleArgs>(parameters);
                    string uniqueId = _pluginId + "." + args.Id;
                    await OnUiAsync(() => WidgetRegistry.EditDynamicTitle(uniqueId, args.Title)).ConfigureAwait(false);
                    return null;
                }

                case PluginHostApi.WidgetsEdit:
                {
                    Demand(PluginPermissions.Widget);
                    RpcWidgetsEditArgs args = Req<RpcWidgetsEditArgs>(parameters);
                    string uniqueId = _pluginId + "." + args.Id;
                    UiNode widget = args.Content;
                    await OnUiAsync(() => WidgetRegistry.EditDynamicContent(uniqueId, () => _renderer.Render(widget))).ConfigureAwait(false);
                    return null;
                }

                case PluginHostApi.WallpaperTakeOver:
                {
                    Demand(PluginPermissions.Widget);
                    RpcWallpaperArgs args = Req<RpcWallpaperArgs>(parameters);
                    IDisposable registration = await OnUiAsync(() =>
                        MainWindow.TakeOverWallpaper(_renderer.Render(args.Content))).ConfigureAwait(false);
                    AddHandle(args.Handle, registration);
                    return null;
                }

                case PluginHostApi.StylesAddXaml:
                {
                    Demand(PluginPermissions.Widget);
                    RpcStyleXamlArgs args = Req<RpcStyleXamlArgs>(parameters);
                    IDisposable registration = await LoadStyleFromXamlAsync(args.Xaml).ConfigureAwait(false);
                    AddHandle(args.Handle, registration);
                    return null;
                }

                case PluginHostApi.StylesAddFile:
                {
                    Demand(PluginPermissions.Widget);
                    RpcStylePathArgs args = Req<RpcStylePathArgs>(parameters);
                    string xaml = ReadPluginFile(args.Path);
                    IDisposable registration = await LoadStyleFromXamlAsync(xaml).ConfigureAwait(false);
                    AddHandle(args.Handle, registration);
                    return null;
                }

                case PluginHostApi.TaskbarAdd:
                {
                    Demand(PluginPermissions.Widget);
                    RpcTaskbarAddArgs args = Req<RpcTaskbarAddArgs>(parameters);
                    string callbackId = args.CallbackId;
                    IDisposable registration = await OnUiAsync(() =>
                    {
                        string uniqueId = ClaimResource(args.Id);
                        return MainWindow.AppendPluginTrayWidget(uniqueId, _renderer.Render(args.Icon),
                            () => SendCallback(callbackId, null, null));
                    }).ConfigureAwait(false);
                    AddHandle(args.Handle, registration);
                    return null;
                }

                case PluginHostApi.TaskbarNavigateTo:
                {
                    Demand(PluginPermissions.Widget);
                    string pageId = Req<RpcNavigateArgs>(parameters).PageId;
                    await OnUiAsync(() => MainWindow.NavigateFromPlugin(pageId)).ConfigureAwait(false);
                    return null;
                }

                case PluginHostApi.TrayAddMenuItem:
                {
                    Demand(PluginPermissions.Widget);
                    RpcTrayMenuItemArgs args = Req<RpcTrayMenuItemArgs>(parameters);
                    string callbackId = args.CallbackId;
                    IDisposable registration = await OnUiAsync(() =>
                    {
                        string uniqueId = ClaimResource(args.Label);
                        return MainWindow.AppendPluginTrayMenuItem(uniqueId, args.Label,
                            () => SendCallback(callbackId, null, null));
                    }).ConfigureAwait(false);
                    AddHandle(args.Handle, registration);
                    return null;
                }

                case PluginHostApi.TrayNotify:
                {
                    Demand(PluginPermissions.Notify);
                    RpcTrayNotifyArgs args = Req<RpcTrayNotifyArgs>(parameters);
                    await OnUiAsync(() => MainWindow.ShowPluginTrayNotification(args.Title, args.Message)).ConfigureAwait(false);
                    return null;
                }

                case PluginHostApi.Dispose:
                {
                    RpcHandleArgs args = Req<RpcHandleArgs>(parameters);
                    IDisposable? registration;
                    lock (_gate) _handles.Remove(args.Handle, out registration);
                    if (registration is not null)
                    {
                        await OnUiAsync(() =>
                        {
                            try { registration.Dispose(); }
                            catch (Exception error) { PluginLog.Write(_pluginId, "撤销注册失败：" + error.Message); }
                        }).ConfigureAwait(false);
                    }
                    return null;
                }

                case PluginHostApi.ThemeGet:
                    return ReadThemeState();

                case PluginHostApi.ThemeSubscribe:
                    EnsureThemeSubscription();
                    return null;

                case PluginHostApi.GameGetInstances:
                    Demand(PluginPermissions.Readonly);
                    return await Task.Run(ScanInstances, cancellationToken).ConfigureAwait(false);

                case PluginHostApi.GameGetSelectedInstance:
                {
                    Demand(PluginPermissions.Readonly);
                    IReadOnlyList<InstanceInfo> instances = await Task.Run(ScanInstances, cancellationToken).ConfigureAwait(false);
                    string selected = LocalSettings.Current.SelectedInstanceId;
                    return instances.FirstOrDefault(instance =>
                        string.Equals(instance.Id, selected, StringComparison.OrdinalIgnoreCase));
                }

                case PluginHostApi.GameLaunchSelected:
                {
                    Demand(PluginPermissions.Launch);
                    await OnUiAsync(LaunchSelectedOnUi).ConfigureAwait(false);
                    return null;
                }

                case PluginHostApi.GameIsRunning:
                    Demand(PluginPermissions.Readonly);
                    return GameLaunch.Shared.IsGameRunning;

                case PluginHostApi.GameSubscribe:
                    Demand(PluginPermissions.Readonly);
                    EnsureGameSubscription();
                    return null;

                case PluginHostApi.InstancesGetMods:
                {
                    Demand(PluginPermissions.Readonly);
                    string instanceId = Req<RpcInstanceArgs>(parameters).InstanceId;
                    string modsDirectory = ResolveModsDirectory(instanceId);
                    return await Task.Run<IReadOnlyList<ModFileInfo>>(() =>
                    {
                        if (Directory.Exists(modsDirectory) == false) return [];
                        var result = new List<ModFileInfo>();
                        foreach (string path in Directory.EnumerateFiles(modsDirectory, "*.jar*"))
                        {
                            string name = Path.GetFileName(path);
                            bool disabled = name.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase);
                            result.Add(new ModFileInfo(
                                disabled ? name[..^".disabled".Length] : name,
                                disabled == false,
                                File.Exists(path) ? new FileInfo(path).Length : 0));
                        }
                        result.Sort((left, right) => string.Compare(left.FileName, right.FileName, StringComparison.OrdinalIgnoreCase));
                        return result;
                    }, cancellationToken).ConfigureAwait(false);
                }

                case PluginHostApi.InstancesSetModEnabled:
                {
                    Demand(PluginPermissions.InstanceWrite);
                    RpcModSetArgs args = Req<RpcModSetArgs>(parameters);
                    string mods = ResolveModsDirectory(args.InstanceId);
                    string safeName = Path.GetFileName(args.FileName ?? string.Empty);
                    string enabledPath = Path.Combine(mods, safeName);
                    string disabledPath = enabledPath + ".disabled";
                    string current = args.Enabled ? disabledPath : enabledPath;
                    string target = args.Enabled ? enabledPath : disabledPath;
                    try
                    {
                        if (File.Exists(current) == false) return false;
                        if (File.Exists(target)) return false;
                        File.Move(current, target);
                        return true;
                    }
                    catch (Exception error)
                    {
                        PluginLog.Write(_pluginId, $"SetModEnabled({args.FileName}) 失败：{error.Message}");
                        return false;
                    }
                }

                case PluginHostApi.InstancesDeleteMod:
                {
                    Demand(PluginPermissions.InstanceWrite);
                    RpcModDeleteArgs args = Req<RpcModDeleteArgs>(parameters);
                    string mods = ResolveModsDirectory(args.InstanceId);
                    string safeName = Path.GetFileName(args.FileName ?? string.Empty);
                    string enabledPath = Path.Combine(mods, safeName);
                    string disabledPath = enabledPath + ".disabled";
                    string path = File.Exists(enabledPath) ? enabledPath : File.Exists(disabledPath) ? disabledPath : string.Empty;
                    try
                    {
                        if (path.Length == 0) return false;
                        File.Delete(path);
                        return true;
                    }
                    catch (Exception error)
                    {
                        PluginLog.Write(_pluginId, $"DeleteMod({args.FileName}) 失败：{error.Message}");
                        return false;
                    }
                }

                case PluginHostApi.DownloadsGetVersions:
                {
                    Demand(PluginPermissions.NetworkReadonly);
                    IReadOnlyList<MinecraftVersion> versions = await MinecraftDownload.GetVersionsAsync(cancellationToken).ConfigureAwait(false);
                    return versions.Select(v => new DownloadableVersionInfo(v.Id, v.Type, v.ReleaseTime.UtcDateTime)).ToList();
                }

                case PluginHostApi.DownloadsGetLoaderVersions:
                {
                    Demand(PluginPermissions.NetworkReadonly);
                    RpcLoaderVersionsArgs args = Req<RpcLoaderVersionsArgs>(parameters);
                    IReadOnlyList<ModLoaderVersionInfo> versions = await ModLoaderInstaller.GetVersionsAsync(
                        ToLoaderKind(args.Loader), args.GameVersion, cancellationToken).ConfigureAwait(false);
                    return versions.Select(v => new LoaderVersionInfo(args.Loader, v.MinecraftVersion, v.LoaderVersion, v.IsStable)).ToList();
                }

                case PluginHostApi.DownloadsInstallInstance:
                    return await DownloadInstanceAsync(Req<RpcInstallInstanceArgs>(parameters), cancellationToken).ConfigureAwait(false);

                case PluginHostApi.DownloadsSearchResources:
                {
                    Demand(PluginPermissions.NetworkReadonly);
                    RpcSearchResourcesArgs args = Req<RpcSearchResourcesArgs>(parameters);
                    IReadOnlyList<ModrinthProject> hits = await ModrinthResourceSearch.SearchAsync(
                        args.Query, ToModrinthType(args.Kind), args.GameVersion,
                        string.IsNullOrWhiteSpace(args.Loader) ? null : [args.Loader!],
                        Math.Clamp(args.Limit, 1, 100), args.Offset, "relevance", cancellationToken).ConfigureAwait(false);
                    return hits.Select(ToResourceProject).ToList();
                }

                case PluginHostApi.DownloadsGetResourceFiles:
                {
                    Demand(PluginPermissions.NetworkReadonly);
                    RpcResourceFilesArgs args = Req<RpcResourceFilesArgs>(parameters);
                    IReadOnlyList<ModrinthVersion> versions = await ModrinthResourceDownload.GetVersionsForComboAsync(
                        args.ProjectId, args.GameVersion ?? string.Empty, args.Loader ?? string.Empty, cancellationToken).ConfigureAwait(false);
                    return versions.Select(ToResourceFileInfo).Where(info => info is not null).Select(info => info!).ToList();
                }

                case PluginHostApi.DownloadsDownloadResource:
                {
                    Demand(PluginPermissions.Network);
                    RpcDownloadResourceArgs args = Req<RpcDownloadResourceArgs>(parameters);
                    string targetDirectory = ResolveInstanceSubDirectory(args.InstanceId, args.Kind);
                    Directory.CreateDirectory(targetDirectory);
                    // 用同步中继而不是 Progress<T>：RPC 处理线程没有同步上下文，进度直接转发给工作进程。
                    IProgress<ModrinthDownloadProgress>? progressAdapter =
                        string.IsNullOrEmpty(args.ProgressId)
                            ? null
                            : new RelayProgress<ModrinthDownloadProgress>(value =>
                                SendProgress(args.ProgressId, new { completed = value.Completed, total = value.Total, detail = value.Detail }));
                    ModrinthDownloadResult result = await ModrinthResourceDownload.DownloadWithDependenciesAsync(
                        args.VersionId, targetDirectory, args.IncludeDependencies,
                        args.GameVersion, args.Loader, progressAdapter, cancellationToken).ConfigureAwait(false);
                    return new ResourceDownloadResult(targetDirectory, result.Files.Select(file => file.FilePath).ToList());
                }

                case PluginHostApi.DownloadsDownloadCurseForgeMod:
                {
                    Demand(PluginPermissions.Network);
                    RpcCurseForgeArgs args = Req<RpcCurseForgeArgs>(parameters);
                    string apiKey = _sandbox.TryGetSecret("curseforgeApiKey", out string key) ? key : string.Empty;
                    if (string.IsNullOrWhiteSpace(apiKey))
                    {
                        throw new InvalidOperationException(
                            "插件尚未配置自己的 CurseForge API Key。请让插件把密钥写进自己的沙箱" +
                            "（IPluginSandbox.SetSecret(\"curseforgeApiKey\", ...)），宿主不会把启动器的全局密钥下发给插件。");
                    }

                    string targetDirectory = ResolveInstanceSubDirectory(args.InstanceId, ResourceKind.Mod);
                    IProgress<(int Completed, int Total, string Detail)>? progress =
                        string.IsNullOrEmpty(args.ProgressId)
                            ? null
                            : new RelayProgress<(int Completed, int Total, string Detail)>(value =>
                                SendProgress(args.ProgressId, new { completed = value.Completed, total = value.Total, detail = value.Detail }));
                    string? file = await CurseForgeBundleInstall.DownloadModFileAsync(
                        args.ModId, args.FileId, targetDirectory, apiKey, progress, cancellationToken).ConfigureAwait(false);
                    return new ResourceDownloadResult(targetDirectory, file is null ? [] : [file]);
                }

                case PluginHostApi.DownloadsSupportedJavaMajors:
                    return VendorJavaInstaller.SupportedVersions.ToArray();

                case PluginHostApi.DownloadsGetJavaRuntimes:
                {
                    Demand(PluginPermissions.NetworkReadonly);
                    IReadOnlyList<MojangJavaRuntime> runtimes = await JavaDownload.GetAvailableAsync(null, cancellationToken).ConfigureAwait(false);
                    return runtimes.Select(runtime => new JavaRuntimeChoice(
                        runtime.Component, runtime.VersionName, runtime.MajorVersion, runtime.Released)).ToList();
                }

                case PluginHostApi.DownloadsInstallJava:
                    return await InstallJavaAsync(Req<RpcJavaInstallArgs>(parameters), cancellationToken).ConfigureAwait(false);

                case PluginHostApi.DownloadsGetInstalledJava:
                {
                    Demand(PluginPermissions.Readonly);
                    string? gameDirectory = MofuCore.Config.YamlRead.GameDirectory;
                    IReadOnlyList<JavaRuntime> runtimes = await JavaPathSearch.FindAllJavaAsync(
                        gameDirectory is null ? null : JavaDownload.GetRuntimeDirectory(gameDirectory), cancellationToken).ConfigureAwait(false);
                    return runtimes.Where(runtime => runtime.MajorVersion is not null)
                        .Select(runtime => new InstalledJavaInfo(runtime.JavaPath, runtime.HomePath, string.Empty, runtime.MajorVersion))
                        .ToList();
                }

                case PluginHostApi.TasksGet:
                {
                    Demand(PluginPermissions.NetworkReadonly);
                    int taskNumber = Req<RpcTaskNumberArgs>(parameters).TaskNumber;
                    DownloadTaskSnapshot? snapshot = DownloadTaskService.Snapshots
                        .FirstOrDefault(item => item.ShortId == taskNumber.ToString("0000"));
                    return snapshot is null ? null : ToTaskData(snapshot);
                }

                case PluginHostApi.TasksCancel:
                {
                    Demand(PluginPermissions.Network);
                    int taskNumber = Req<RpcTaskNumberArgs>(parameters).TaskNumber;
                    string? id = FindTaskId(taskNumber);
                    return id is not null && DownloadTaskService.TryCancel(id);
                }

                case PluginHostApi.TasksSetPaused:
                {
                    Demand(PluginPermissions.Network);
                    RpcTaskPauseArgs args = Req<RpcTaskPauseArgs>(parameters);
                    string? id = FindTaskId(args.TaskNumber);
                    return id is not null && DownloadTaskService.TrySetPaused(id, args.Paused);
                }

                case PluginHostApi.ConfigSet:
                {
                    Demand(PluginPermissions.Storage);
                    RpcConfigSetArgs args = Req<RpcConfigSetArgs>(parameters);
                    return ConfigWrite(args.Key, args.Value);
                }

                case PluginHostApi.ConfigRemove:
                {
                    Demand(PluginPermissions.Storage);
                    string key = Req<RpcConfigKeyArgs>(parameters).Key;
                    return ConfigRemoveKey(key);
                }

                case PluginHostApi.ConfigGet:
                {
                    Demand(PluginPermissions.Storage);
                    string key = Req<RpcConfigKeyArgs>(parameters).Key;
                    if (string.IsNullOrWhiteSpace(key)) return null;
                    try
                    {
                        Dictionary<string, string> values = PluginManifest.ParseYamlLines(_sandbox.ConfigPath);
                        return values.TryGetValue(key, out string? value) ? value : null;
                    }
                    catch (Exception error)
                    {
                        PluginLog.Write(_pluginId, "Config.Get(" + key + ") 失败：" + error.Message);
                        return null;
                    }
                }

                case PluginHostApi.HostServerStatus:
                    return await GetServerStatusAsync(Req<RpcServerStatusArgs>(parameters).ServerUrl, cancellationToken).ConfigureAwait(false);

                case PluginHostApi.SandboxResolvePath:
                    return _sandbox.ResolvePath(Req<RpcSandboxResolveArgs>(parameters).RelativePath);

                case PluginHostApi.SandboxContains:
                    return _sandbox.Contains(Req<RpcSandboxContainsArgs>(parameters).Path);

                case PluginHostApi.SandboxGetSecret:
                {
                    string name = Req<RpcConfigKeyArgs>(parameters).Key;
                    bool found = _sandbox.TryGetSecret(name, out string value);
                    return new RpcSecretGetResult { Found = found, Value = value };
                }

                case PluginHostApi.SandboxSetSecret:
                {
                    RpcSecretSetArgs args = Req<RpcSecretSetArgs>(parameters);
                    _sandbox.SetSecret(args.Name, args.Value);
                    return null;
                }

                case PluginHostApi.SandboxRemoveSecret:
                    _sandbox.RemoveSecret(Req<RpcSecretRemoveArgs>(parameters).Name);
                    return null;

                case PluginHostApi.TasksSubscribe:
                    return null;

                case PluginHostApi.HostInfo:
                    return ReadHostInfo();

                default:
                    ReportViolation("调用了不存在的宿主 API：" + method);
                    throw new RpcRemoteException(RpcErrorCodes.Violation, "不允许的宿主 API 调用：" + method);
            }
        }
        catch (PluginPermissionException error)
        {
            throw new RpcRemoteException(RpcErrorCodes.Permission, error.Message, error.Permission);
        }
        catch (ArgumentException error)
        {
            throw new RpcRemoteException(RpcErrorCodes.Argument, error.Message);
        }
        catch (NotSupportedException error)
        {
            throw new RpcRemoteException(RpcErrorCodes.NotSupported, error.Message);
        }
        catch (InvalidOperationException error)
        {
            throw new RpcRemoteException(RpcErrorCodes.InvalidOperation, error.Message);
        }
        catch (FileNotFoundException error)
        {
            throw new RpcRemoteException(RpcErrorCodes.NotFound, error.Message);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (RpcRemoteException)
        {
            throw;
        }
        catch (Exception error)
        {
            PluginLog.Write(_pluginId, "宿主 API 处理异常：" + error);
            throw new RpcRemoteException(RpcErrorCodes.Failed, error.Message);
        }
    }

    private void HandleWorkerNotify(string method, JsonElement? parameters)
    {
        // 工作进程不应主动发通知；出现就按协议异常处理。
        ReportViolation("发送了未定义的通知：" + method);
    }

    private static T Req<T>(JsonElement? parameters) where T : new() =>
        ProtocolJson.FromElement<T>(parameters) ?? new T();

    private void Demand(string zone) => PluginPermissions.Demand(_runtime, zone);

    private static Task OnUiAsync(Action action) => PluginUiDispatch.InvokeAsync(action);

    private static Task<T> OnUiAsync<T>(Func<T> func) => PluginUiDispatch.InvokeAsync(func);

    // ------------------------------------------------------------------
    // 界面辅助
    // ------------------------------------------------------------------

    private static bool IsKnownIcon(string? kind) =>
        !string.IsNullOrEmpty(kind) && IconParkGlyphs.ByKey.ContainsKey(kind);

    private static Control CreateDefaultIcon() => new Border { Width = 16, Height = 16 };

    private string ClaimResource(string id)
    {
        string uniqueId = _pluginId + "." + (id ?? string.Empty);
        if (PluginSandboxRegistry.TryClaimResource(_pluginId, uniqueId) == false)
        {
            throw new InvalidOperationException($"界面资源 {uniqueId} 已被其它插件占用，换一个 id 试试。");
        }
        return uniqueId;
    }

    /// <summary>
    /// 工厂类界面（页面 / 页面内容 / 创作工具 / 响应式小组件）：先返回占位控件，异步向工作进程要节点树再填充。
    /// 不阻塞 UI 线程，因此插件在工厂里反向调用宿主 API（Toast、WidgetEdit 等）不会死锁。
    /// </summary>
    private Control CreateAsyncControl(string kind, string handle, WidgetSizeContext? layout)
    {
        var host = new ContentControl { Content = PluginUiRenderer.CreatePlaceholder("…") };
        var args = new RpcUiBuildArgs
        {
            Kind = kind,
            Handle = handle,
        };
        if (layout is { } size)
        {
            args.Width = size.Columns;
            args.Height = size.Rows;
            args.Breakpoint = size.Breakpoint switch
            {
                HostBreakpoint.Small => (int)ApiBreakpoint.Small,
                HostBreakpoint.Large => (int)ApiBreakpoint.Large,
                _ => (int)ApiBreakpoint.Medium,
            };
        }

        _ = Task.Run(async () =>
        {
            RpcUiBuildResult result = await BuildUiAsync(args).ConfigureAwait(false);
            await PluginUiDispatch.InvokeAsync(() =>
            {
                try
                {
                    if (!string.IsNullOrEmpty(result.Error))
                    {
                        host.Content = PluginUiRenderer.CreatePlaceholder(
                            Localization.Localization.T("Pages.Plugins.ContentFailed", "插件 {0} 的内容构建失败", _pluginName));
                    }
                    else if (result.Node is { } node)
                    {
                        host.Content = _renderer.Render(node);
                    }
                    else
                    {
                        host.Content = new Border();
                    }
                }
                catch (Exception error)
                {
                    PluginLog.Write(_pluginId, "界面填充失败：" + error.Message);
                }
            });
        });

        return host;
    }

    private async Task<IDisposable> LoadStyleFromXamlAsync(string xaml)
    {
        IStyle? style = null;
        await OnUiAsync(() =>
        {
            try
            {
                using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xaml ?? string.Empty));
                style = AvaloniaRuntimeXamlLoader.Load(stream) as IStyle;
            }
            catch (Exception error)
            {
                PluginLog.Write(_pluginId, "样式加载失败：" + error);
                throw new InvalidOperationException("axaml 样式解析失败：" + error.Message, error);
            }

            if (style is null)
            {
                throw new InvalidOperationException("axaml 根节点必须是 Styles（<Styles xmlns='https://github.com/avaloniaui'>）");
            }

            App.Current!.Styles.Add(style);
        }).ConfigureAwait(false);

        IStyle applied = style!;
        return new StyleRegistration(() =>
        {
            if (PluginUiDispatch.HasApplication == false || Dispatcher.UIThread.CheckAccess()) App.Current?.Styles.Remove(applied);
            else Dispatcher.UIThread.Post(() => App.Current?.Styles.Remove(applied));
        });
    }

    private string ReadPluginFile(string relativePath)
    {
        string pluginDir = Path.GetFullPath(_runtime.Manifest.Directory);
        string prefix = pluginDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string full = Path.GetFullPath(Path.Combine(pluginDir, relativePath ?? string.Empty));
        if (full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == false)
        {
            throw new InvalidOperationException("axaml 路径越出插件目录：" + relativePath);
        }
        if (File.Exists(full) == false)
        {
            throw new FileNotFoundException("插件目录下找不到 axaml 文件：" + relativePath);
        }
        return File.ReadAllText(full);
    }

    private sealed class StyleRegistration(Action remove) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            remove();
        }
    }

    // ------------------------------------------------------------------
    // 各能力的宿主实现（与旧 PluginContextImpl 行为保持一致）
    // ------------------------------------------------------------------

    private static RpcThemeState ReadThemeState()
    {
        // 直接取当前实际生效的主题色：预设按深 / 浅取对应的一套，自定义色取它本身。
        string accent = ThemeAccents.HexRgb(ThemeManager.AccentColor(ThemeManager.CurrentAccent));
        return new RpcThemeState
        {
            AccentHex = accent,
            Mode = ThemeManager.CurrentTheme,
            IsLight = ThemeManager.IsLight,
        };
    }

    private static RpcHostInfoData ReadHostInfo()
    {
        var info = new HostInfoImpl();
        int remaining = 0;
        try
        {
            (long _, long availableBytes) = MofuCore.Tools.MemoryRead.ReadPhysicalMemory();
            if (availableBytes <= 0) availableBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            remaining = (int)Math.Clamp(availableBytes / (1024 * 1024), 0L, int.MaxValue);
        }
        catch
        {
        }
        return new RpcHostInfoData
        {
            LauncherVersion = info.LauncherVersion,
            PluginApiVersion = info.PluginApiVersion,
            InstanceCount = info.InstanceCount,
            AccountCount = info.AccountCount,
            ThemeName = info.ThemeName,
            RemainingMemoryMb = remaining,
        };
    }

    private static List<InstanceInfo> ScanInstances()
    {
        List<InstanceInfo> result = [];
        try
        {
            string? gameRoot = MofuCore.Config.YamlRead.GameDirectory;
            if (string.IsNullOrWhiteSpace(gameRoot)) return result;

            string versions = Path.Combine(gameRoot, "versions");
            if (Directory.Exists(versions) == false) return result;

            HashSet<string> hiddenBaseIds = InstanceCatalog.GetHiddenBaseVersionIds(gameRoot);
            foreach (string directory in Directory.GetDirectories(versions))
            {
                string id = Path.GetFileName(directory);
                if (string.IsNullOrWhiteSpace(id) || hiddenBaseIds.Contains(id)) continue;
                if (!File.Exists(Path.Combine(directory, id + ".json"))) continue;
                result.Add(new InstanceInfo(id, id, id, string.Empty, null, TimeSpan.Zero, 0, 0, 0));
            }
        }
        catch
        {
        }

        return result;
    }

    private void LaunchSelectedOnUi()
    {
        if (GameLaunch.Shared.IsGameRunning)
        {
            throw new InvalidOperationException("游戏已经在运行。");
        }

        if (LaunchRequestResolver.TryResolve(out MinecraftLaunchOptions options, out string displayName,
                out string versionLabel, out string reason) == false)
        {
            throw new InvalidOperationException(reason);
        }

        if (LaunchController.Shared.Start(options, displayName, versionLabel) == false)
        {
            throw new InvalidOperationException(Localization.Localization.T("Pages.Plugins.LaunchBusy", "启动器正忙，请稍后再试"));
        }
    }

    internal string ResolveInstanceSubDirectory(string instanceId, ResourceKind kind)
    {
        string rootFull = Path.GetFullPath(Path.Combine(MofuCore.Config.YamlRead.GameDirectory ?? string.Empty, "versions"));
        string rootPrefix = rootFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (instanceId.Contains(Path.DirectorySeparatorChar) || instanceId.Contains(Path.AltDirectorySeparatorChar))
        {
            throw new InvalidOperationException("实例不存在：" + instanceId);
        }
        string instanceDirectory = Path.GetFullPath(Path.Combine(rootFull, instanceId));
        if (instanceDirectory.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) == false || Directory.Exists(instanceDirectory) == false)
        {
            throw new InvalidOperationException("实例不存在：" + instanceId);
        }

        string sub = kind switch
        {
            ResourceKind.Mod => "mods",
            ResourceKind.Shader => "shaderpacks",
            _ => "resourcepacks",
        };
        return Path.Combine(instanceDirectory, sub);
    }

    private string ResolveModsDirectory(string instanceId) => ResolveInstanceSubDirectory(instanceId, ResourceKind.Mod);

    private static ModLoaderKind ToLoaderKind(ModLoaderType loader) => loader switch
    {
        ModLoaderType.NeoForge => ModLoaderKind.NeoForge,
        ModLoaderType.Fabric => ModLoaderKind.Fabric,
        ModLoaderType.Quilt => ModLoaderKind.Quilt,
        _ => ModLoaderKind.Forge,
    };

    private async Task<InstanceInfo> DownloadInstanceAsync(RpcInstallInstanceArgs args, CancellationToken cancellationToken)
    {
        Demand(PluginPermissions.Network);
        InstanceInstallRequest request = args.Request;
        string gameDirectory = MofuCore.Config.YamlRead.EnsureGameDirectory()
            ?? throw new InvalidOperationException("无法确定游戏目录。");
        string displayName = request.DisplayName ?? request.VersionId;

        if (request.Loader is { } loader)
        {
            IReadOnlyList<ModLoaderVersionInfo> loaderVersions = await ModLoaderInstaller.GetVersionsAsync(
                ToLoaderKind(loader), request.VersionId, cancellationToken).ConfigureAwait(false);
            if (loaderVersions.Count == 0)
            {
                throw new InvalidOperationException(loader + " 没有适配 " + request.VersionId + " 的版本。");
            }

            ModLoaderVersionInfo? chosen = request.LoaderVersion is null
                ? loaderVersions.FirstOrDefault(v => v.IsStable) ?? loaderVersions[0]
                : loaderVersions.FirstOrDefault(v => string.Equals(v.LoaderVersion, request.LoaderVersion, StringComparison.OrdinalIgnoreCase));
            if (chosen is null)
            {
                throw new InvalidOperationException(
                    loader + " " + request.LoaderVersion + " 不在适配 " + request.VersionId + " 的版本列表里。");
            }

            IProgress<ModLoaderInstallProgress>? loaderProgress =
                string.IsNullOrEmpty(args.ProgressId)
                    ? null
                    : new RelayProgress<ModLoaderInstallProgress>(value => SendProgress(args.ProgressId, new InstanceInstallProgress(
                        value.StageName + (value.Detail.Length > 0 ? " · " + value.Detail : string.Empty),
                        value.CompletedBytes, value.TotalBytes, (long)value.BytesPerSecond, 0, 0)));

            string installedId = await ModLoaderInstaller.InstallAsync(
                chosen, gameDirectory, displayName, loaderProgress, cancellationToken).ConfigureAwait(false);

            return new InstanceInfo(installedId, displayName, request.VersionId, chosen.Kind.ToString(), null, TimeSpan.Zero, 0, 0, 0);
        }

        string? metadataUrl = await MinecraftDownload.FindVersionMetadataUrlAsync(request.VersionId, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(metadataUrl))
        {
            throw new InvalidOperationException($"版本清单中没有找到 {request.VersionId} 的元数据。");
        }

        var download = new MinecraftDownload(gameDirectory);
        IProgress<MinecraftInstallProgress>? installProgress =
            string.IsNullOrEmpty(args.ProgressId)
                ? null
                : new RelayProgress<MinecraftInstallProgress>(value => SendProgress(args.ProgressId, new InstanceInstallProgress(
                    value.StageName, value.CompletedBytes, value.TotalBytes, (long)value.BytesPerSecond, 0, 0)));

        await download.InstallAsync(request.VersionId, metadataUrl, installProgress, cancellationToken).ConfigureAwait(false);
        return new InstanceInfo(request.VersionId, displayName, request.VersionId, string.Empty, null, TimeSpan.Zero, 0, 0, 0);
    }

    private async Task<InstalledJavaInfo?> InstallJavaAsync(RpcJavaInstallArgs args, CancellationToken cancellationToken)
    {
        Demand(PluginPermissions.Network);
        string gameDirectory = MofuCore.Config.YamlRead.EnsureGameDirectory()
            ?? throw new InvalidOperationException("无法确定游戏目录。");

        IProgress<JavaRuntimeInstallProgress>? progressAdapter =
            string.IsNullOrEmpty(args.ProgressId)
                ? null
                : new RelayProgress<JavaRuntimeInstallProgress>(value =>
                    SendProgress(args.ProgressId, new { phase = value.Phase, completedBytes = value.CompletedBytes, totalBytes = value.TotalBytes }));

        InstalledJavaRuntime? installed = await JavaDownload.InstallForMajorVersionAsync(
            args.MajorVersion, gameDirectory, progressAdapter, cancellationToken).ConfigureAwait(false);
        if (installed is null || string.IsNullOrWhiteSpace(installed.JavaExecutablePath)) return null;

        return new InstalledJavaInfo(installed.JavaExecutablePath, installed.DirectoryPath, installed.Component, installed.MajorVersion);
    }

    private static string ToModrinthType(ResourceKind kind) => kind switch
    {
        ResourceKind.Mod => "mod",
        ResourceKind.Shader => "shader",
        _ => "resourcepack",
    };

    private static ResourceProject ToResourceProject(ModrinthProject project) => new(
        project.ProjectId, project.Title, project.Description, string.Empty, project.Downloads,
        string.IsNullOrWhiteSpace(project.IconUrl) ? null : project.IconUrl);

    private static ResourceFileInfo? ToResourceFileInfo(ModrinthVersion version)
    {
        ModrinthVersionFile? file = version.PrimaryFile();
        return file is null ? null : new ResourceFileInfo(version.Id, version.VersionNumber, file.Filename, file.Size);
    }

    private static DownloadTask ToTaskData(DownloadTaskSnapshot snapshot) => new(
        int.Parse(snapshot.ShortId),
        snapshot.Title,
        snapshot.State switch
        {
            DownloadTaskState.Downloading => Mofumofu.ExtensionAPI.DownloadTaskState.Downloading,
            DownloadTaskState.Paused => Mofumofu.ExtensionAPI.DownloadTaskState.Paused,
            DownloadTaskState.Done => Mofumofu.ExtensionAPI.DownloadTaskState.Done,
            DownloadTaskState.Cancelled => Mofumofu.ExtensionAPI.DownloadTaskState.Cancelled,
            _ => Mofumofu.ExtensionAPI.DownloadTaskState.Failed,
        },
        snapshot.Percent, snapshot.SpeedText, snapshot.SizeText, snapshot.CanPause);

    private static string? FindTaskId(int taskNumber) =>
        DownloadTaskService.Snapshots.FirstOrDefault(item => item.ShortId == taskNumber.ToString("0000"))?.Id;

    private bool ConfigWrite(string key, string value)
    {
        try
        {
            string path = _sandbox.ConfigPath;
            Dictionary<string, string> values = PluginManifest.ParseYamlLines(path);
            values[key] = value;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllLines(path, values.Select(pair => $"{pair.Key}: {pair.Value}"));
            return true;
        }
        catch (Exception error)
        {
            PluginLog.Write(_pluginId, $"Config.Set({key}) 失败：{error.Message}");
            return false;
        }
    }

    private bool ConfigRemoveKey(string key)
    {
        try
        {
            string path = _sandbox.ConfigPath;
            Dictionary<string, string> values = PluginManifest.ParseYamlLines(path);
            if (values.Remove(key) == false) return false;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllLines(path, values.Select(pair => $"{pair.Key}: {pair.Value}"));
            return true;
        }
        catch (Exception error)
        {
            PluginLog.Write(_pluginId, $"Config.Remove({key}) 失败：{error.Message}");
            return false;
        }
    }

    private async Task<ServerStatus> GetServerStatusAsync(string serverURL, CancellationToken cancellationToken)
    {
        Demand(PluginPermissions.ServerStatus);
        if (string.IsNullOrWhiteSpace(serverURL)) throw new ArgumentException("serverURL 不能为空。", nameof(serverURL));

        MofuCore.OnlineGame.ServerPingResult ping = await MofuCore.OnlineGame.ServerListPing
            .PingAsync(serverURL.Trim()).ConfigureAwait(false);

        int version = int.TryParse(ping.VersionName, out int parsed) ? parsed : 0;
        UiNode icon = new()
        {
            Type = UiNodeTypes.Image,
            Width = 32,
            Height = 32,
            Source = ping.FaviconPng is { Length: > 0 } bytes
                ? "data:image/png;base64," + Convert.ToBase64String(bytes)
                : null,
        };

        return new ServerStatus(ping.Motd ?? string.Empty, icon, ping.OnlinePlayers, ping.MaxPlayers, version, version);
    }
}
