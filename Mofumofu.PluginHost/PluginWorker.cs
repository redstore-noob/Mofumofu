using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Threading.Channels;
using Mofumofu.ExtensionAPI;
using Mofumofu.PluginProtocol;

namespace Mofumofu.PluginHost;

internal readonly record struct CallbackArgs(string? Text, bool? Flag);

internal sealed class CallbackRegistry
{
    private const int MaxCallbacks = 50_000;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Action<CallbackArgs>> _handlers = new();
    // 登记顺序：达到上限时淘汰最旧的（通常是早已重建掉的旧界面回调或一次性的弹窗/编辑回调），
    // 而不是抛异常让之后所有界面构建永久失败。撤销时 O(1) 从链表和字典同时移除，不留垃圾。
    private readonly LinkedList<string> _order = new();
    private readonly Dictionary<string, LinkedListNode<string>> _nodes = new();
    private readonly object _gate = new();
    private long _next;

    public string Register(Action<CallbackArgs> handler)
    {
        string id;
        lock (_gate)
        {
            while (_handlers.Count >= MaxCallbacks && _order.First is { } oldest)
            {
                _order.RemoveFirst();
                _handlers.TryRemove(oldest.Value, out _);
                _nodes.Remove(oldest.Value);
            }
            id = "cb" + Interlocked.Increment(ref _next);
            _handlers[id] = handler;
            _nodes[id] = _order.AddLast(id);
        }
        return id;
    }

    public void Unregister(string? id)
    {
        if (string.IsNullOrEmpty(id)) return;
        lock (_gate)
        {
            if (_nodes.Remove(id, out LinkedListNode<string>? node))
            {
                _order.Remove(node);
            }
            _handlers.TryRemove(id, out _);
        }
    }

    public int Count
    {
        get { lock (_gate) return _handlers.Count; }
    }

    public void Invoke(string id, string? text, bool? flag)
    {
        if (!_handlers.TryGetValue(id, out Action<CallbackArgs>? handler)) return;
        try { handler(new CallbackArgs(text, flag)); }
        catch (Exception error) { Console.Error.WriteLine("[plugin] 回调异常：" + error); }
    }
}

/// <summary>
/// 插件工作进程的运行时：加载插件程序集、承接宿主的请求（初始化 / 构建界面 / 启动钩子）、
/// 把宿主发来的通知分发给插件。
/// </summary>
internal sealed class PluginWorker
{
    /// <summary>界面节点树的硬上限：防止恶意插件用超深 / 超大节点树把宿主拖死。</summary>
    private const int MaxUiDepth = 64;
    private const int MaxUiNodes = 10_000;

    private readonly RpcConnection _rpc;
    private readonly CallbackRegistry _callbacks = new();
    private readonly object _factoriesGate = new();
    private readonly Dictionary<string, Func<UiNode>> _factories = new();
    private readonly Dictionary<string, Func<WidgetLayoutContext, UiNode>> _responsiveFactories = new();
    private readonly object _scopesGate = new();
    // 句柄 → 当前这一轮界面构建绑定出去的回调 id；下次重建或撤销句柄时整批回收。
    private readonly Dictionary<string, List<string>> _handleCallbacks = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Action<JsonElement>> _progress = new();
    private long _nextHandle;
    private long _nextProgress;
    private IMofuPlugin? _instance;
    private AssemblyLoadContext? _alc;
    private WorkerContext? _context;

    // 通知（回调 / 事件 / 进度）一律由单独的有序泵串行执行，绝不在 RPC 读取循环上直接跑插件代码。
    // 插件处理器里同步调用宿主 API（如 onClick 里 Popup.Toast）时会等待宿主回包；若读取循环
    // 正卡在处理器里读不到回包，双方就会永久互等。保持单一消费者同时保留通知的先后顺序。
    private readonly Channel<(string Method, JsonElement? Parameters)> _notifications =
        Channel.CreateUnbounded<(string Method, JsonElement? Parameters)>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true,
        });
    private readonly object _notificationGate = new();
    private Task? _notificationPump;

    public PluginWorker(RpcConnection rpc) => _rpc = rpc;

    public RpcConnection Rpc => _rpc;

    public WorkerContext? Context => _context;

    public string NextHandle() => "h" + Interlocked.Increment(ref _nextHandle);

    public string? RegisterProgress<T>(IProgress<T>? progress, Func<JsonElement, T> parse)
    {
        if (progress is null) return null;
        string id = "p" + Interlocked.Increment(ref _nextProgress);
        _progress[id] = value =>
        {
            try { progress.Report(parse(value)); }
            catch (Exception error) { Console.Error.WriteLine("[plugin] 进度回调异常：" + error.Message); }
        };
        return id;
    }

    public void UnregisterProgress(string? id)
    {
        if (id is not null) _progress.TryRemove(id, out _);
    }

    public string RegisterCallback(Action<CallbackArgs> handler) => _callbacks.Register(handler);

    public void UnregisterCallback(string? callbackId) => _callbacks.Unregister(callbackId);

    public void RegisterFactory(string handle, Func<UiNode> factory)
    {
        lock (_factoriesGate) _factories[handle] = factory;
    }

    public void RegisterResponsiveFactory(string handle, Func<WidgetLayoutContext, UiNode> factory)
    {
        lock (_factoriesGate) _responsiveFactories[handle] = factory;
    }

    /// <summary>
    /// 句柄即将重建界面：先撤销上一轮构建登记的全部回调，避免每次重建都在工作进程里永久累积。
    /// 必须在调用工厂 / Bind 之前调用。
    /// </summary>
    public void BeginBuildScope(string handle)
    {
        if (string.IsNullOrEmpty(handle)) return;
        List<string>? previous;
        lock (_scopesGate) _handleCallbacks.Remove(handle, out previous);
        if (previous is not null)
        {
            foreach (string id in previous) _callbacks.Unregister(id);
        }
    }

    /// <summary>句柄被插件撤销（Dispose）或登记失败时回收它的界面工厂与全部回调。</summary>
    public void ReleaseHandle(string handle)
    {
        if (string.IsNullOrEmpty(handle)) return;
        BeginBuildScope(handle);
        lock (_factoriesGate)
        {
            _factories.Remove(handle);
            _responsiveFactories.Remove(handle);
        }
    }

    /// <summary>
    /// 把节点树里的委托换成回调标识，并限制树的深度与节点数；返回的树只含纯数据。
    /// <paramref name="scope"/> 非空时（界面工厂 / 长期注册的资源）回调归属该句柄，重建或撤销时可整批回收；
    /// 为空时是一次性绑定（弹窗 / 编辑内容），仅在注册表达到上限时按最旧优先淘汰。
    /// </summary>
    public UiNode Bind(UiNode root, string? scope = null)
    {
        if (root is null) throw new ArgumentNullException(nameof(root));

        int count = 0;
        List<string>? registered = scope is null ? null : new List<string>();
        var stack = new Stack<(UiNode Node, int Depth)>();
        stack.Push((root, 1));
        try
        {
            while (stack.Count > 0)
            {
                (UiNode node, int depth) = stack.Pop();
                if (depth > MaxUiDepth) throw new InvalidOperationException("界面节点树嵌套过深。");
                if (++count > MaxUiNodes) throw new InvalidOperationException("界面节点数量超过上限。");

                // 只绑定该节点类型真正会触发的委托：旧实现把三个委托都注册上去，后者覆盖 Callback，
                // 前者永远不会被调用却永久占着注册表。
                string? id = node.Type switch
                {
                    UiNodeTypes.Input when node.OnTextChanged is { } onTextChanged =>
                        _callbacks.Register(args => onTextChanged(args.Text ?? string.Empty)),
                    UiNodeTypes.Toggle when node.OnToggled is { } onToggled =>
                        _callbacks.Register(args => onToggled(args.Flag ?? false)),
                    UiNodeTypes.Input or UiNodeTypes.Toggle => null,
                    _ when node.OnClick is { } onClick => _callbacks.Register(_ => onClick()),
                    _ => null,
                };
                if (id is not null)
                {
                    node.Callback = id;
                    registered?.Add(id);
                }

                if (node.Children is { } children)
                {
                    foreach (UiNode child in children)
                    {
                        if (child is not null) stack.Push((child, depth + 1));
                    }
                }
            }
        }
        catch
        {
            // 构建失败（超深 / 超节点 / 委托异常）：本次已登记的回调全部回滚，不能留在注册表里。
            if (registered is not null)
            {
                foreach (string id in registered) _callbacks.Unregister(id);
            }
            throw;
        }

        if (scope is not null && registered is { Count: > 0 })
        {
            lock (_scopesGate)
            {
                if (_handleCallbacks.TryGetValue(scope, out List<string>? existing)) existing.AddRange(registered);
                else _handleCallbacks[scope] = registered;
            }
        }

        return root;
    }

    public async Task<object?> HandleRequestAsync(string method, JsonElement? parameters, CancellationToken cancellationToken)
    {
        WorkerLog.Write("request: " + method);
        try
        {
            return await HandleRequestCoreAsync(method, parameters, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            WorkerLog.Write("request failed: " + method + " → " + error);
            throw;
        }
    }

    private async Task<object?> HandleRequestCoreAsync(string method, JsonElement? parameters, CancellationToken cancellationToken)
    {
        switch (method)
        {
            case PluginWorkerApi.Init:
                return HandleInit(ProtocolJson.FromElement<RpcPluginInitArgs>(parameters) ?? new RpcPluginInitArgs());

            case PluginWorkerApi.UiBuild:
                return HandleUiBuild(ProtocolJson.FromElement<RpcUiBuildArgs>(parameters) ?? new RpcUiBuildArgs());

            case PluginWorkerApi.LaunchHook:
                return await HandleLaunchHookAsync(
                    ProtocolJson.FromElement<RpcLaunchHookArgs>(parameters) ?? new RpcLaunchHookArgs(),
                    cancellationToken).ConfigureAwait(false);

            default:
                throw new RpcRemoteException(RpcErrorCodes.NotSupported, "工作进程不支持的方法：" + method);
        }
    }

    private RpcPluginInitResult HandleInit(RpcPluginInitArgs args)
    {
        try
        {
            string directory = Path.GetFullPath(args.PluginDirectory);
            string? dllPath = ResolveDllPath(directory);
            if (dllPath is null) return new RpcPluginInitResult { Accepted = false, Error = "插件目录里没有可加载的插件程序集（缺少 extension.dll，且没有 DLL 声明 IMofuPlugin 实现）" };

            var alc = new PluginAssemblyLoadContext(args.Id, directory);
            Assembly assembly = alc.LoadFromAssemblyPath(Path.GetFullPath(dllPath));
            Type? entryType = FindPluginEntry(assembly);
            if (entryType is null) return new RpcPluginInitResult { Accepted = false, Error = "extension.dll 中没有 IMofuPlugin 实现" };

            if (Activator.CreateInstance(entryType) is not IMofuPlugin instance)
            {
                return new RpcPluginInitResult { Accepted = false, Error = "无法实例化插件入口类型" };
            }

            _alc = alc;
            _instance = instance;
            _context = new WorkerContext(this, args);

            bool accepted;
            try
            {
                accepted = instance.Init(_context);
            }
            catch (Exception error)
            {
                WorkerLog.Write("Init 异常：" + error);
                Console.Error.WriteLine("[plugin] Init 异常：" + error);
                return new RpcPluginInitResult
                {
                    Accepted = false,
                    LaunchHook = instance is ILaunchHook,
                    Error = error.Message,
                };
            }

            return new RpcPluginInitResult
            {
                Accepted = accepted,
                LaunchHook = instance is ILaunchHook,
                ExtensionType = instance.Kind.ToString(),
                Error = accepted ? null : "插件 Init 返回 false，拒绝加载",
            };
        }
        catch (Exception error)
        {
            WorkerLog.Write("加载失败：" + error);
            Console.Error.WriteLine("[plugin] 加载失败：" + error);
            return new RpcPluginInitResult { Accepted = false, Error = error.Message };
        }
    }

    // 与宿主 PluginManager.ResolveDllPath 共用 PluginProtocol 里的同一套规则：
    // 优先 extension.dll；否则只选元数据里确实实现 IMofuPlugin 的 DLL，跳过依赖 / 框架程序集。
    private static string? ResolveDllPath(string directory) => PluginAssemblyResolver.Resolve(directory);

    private static Type? FindPluginEntry(Assembly assembly)
    {
        Type[] types;
        try { types = assembly.GetTypes(); }
        catch (ReflectionTypeLoadException error) { types = error.Types.Where(t => t is not null).Select(t => t!).ToArray(); }

        return types.FirstOrDefault(t =>
            t is { IsAbstract: false, IsInterface: false } && typeof(IMofuPlugin).IsAssignableFrom(t));
    }

    private RpcUiBuildResult HandleUiBuild(RpcUiBuildArgs args)
    {
        try
        {
            if (args.Kind == "widgetResponsive")
            {
                Func<WidgetLayoutContext, UiNode>? factory;
                lock (_factoriesGate) _responsiveFactories.TryGetValue(args.Handle, out factory);
                if (factory is null) return new RpcUiBuildResult { Error = "未找到界面工厂" };

                BeginBuildScope(args.Handle);
                var layout = new WidgetLayoutContext(
                    args.Width ?? 1,
                    args.Height ?? 1,
                    (WidgetBreakpoint)Math.Clamp(args.Breakpoint ?? (int)WidgetBreakpoint.Medium, 0, 2));
                UiNode? node = factory(layout);
                return new RpcUiBuildResult { Node = node is null ? null : Bind(node, args.Handle) };
            }

            Func<UiNode>? plain;
            lock (_factoriesGate) _factories.TryGetValue(args.Handle, out plain);
            if (plain is null) return new RpcUiBuildResult { Error = "未找到界面工厂" };

            BeginBuildScope(args.Handle);
            UiNode? built = plain();
            return new RpcUiBuildResult { Node = built is null ? null : Bind(built, args.Handle) };
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("[plugin] 界面构建异常：" + error.Message);
            return new RpcUiBuildResult { Error = error.Message };
        }
    }

    private async Task<RpcLaunchHookResult> HandleLaunchHookAsync(RpcLaunchHookArgs args, CancellationToken cancellationToken)
    {
        if (_instance is not ILaunchHook hook) return new RpcLaunchHookResult { Allow = true };

        var context = new LaunchContextProxy(args);
        try
        {
            // 宿主给单个钩子的预算与文档一致为 5 秒（PluginManager 传 5s）。这里不能提前到 4 秒：
            // 提前超时会被当成「放行」，让本想 Cancel 的慢钩子失去拦截机会。
            bool allow = await hook.LaunchingAsync(context)
                .WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)
                .ConfigureAwait(false);

            return new RpcLaunchHookResult
            {
                Allow = allow,
                CancelReason = context.IsCancelled ? context.CancelReason : null,
                JvmArguments = context.SnapshotArguments(),
            };
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("[plugin] 启动钩子异常：" + error.Message);
            return new RpcLaunchHookResult
            {
                Allow = true,
                JvmArguments = context.SnapshotArguments(),
                Error = error.Message,
            };
        }
    }

    /// <summary>由 RPC 读取循环调用：只入队，不执行任何插件代码，保证读取循环始终能读到宿主回包。</summary>
    public void HandleNotify(string method, JsonElement? parameters)
    {
        EnsureNotificationPump();
        _notifications.Writer.TryWrite((method, parameters));
    }

    private void EnsureNotificationPump()
    {
        if (_notificationPump is not null) return;
        lock (_notificationGate)
        {
            _notificationPump ??= Task.Run(PumpNotificationsAsync);
        }
    }

    private async Task PumpNotificationsAsync()
    {
        try
        {
            while (await _notifications.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (_notifications.Reader.TryRead(out (string Method, JsonElement? Parameters) item))
                {
                    HandleNotifyCore(item.Method, item.Parameters);
                }
            }
        }
        catch (Exception error)
        {
            WorkerLog.Write("notification pump failed: " + error);
        }
    }

    private void HandleNotifyCore(string method, JsonElement? parameters)
    {
        try
        {
            switch (method)
            {
                case PluginNotify.Callback:
                {
                    RpcCallbackArgs? args = ProtocolJson.FromElement<RpcCallbackArgs>(parameters);
                    if (args is not null) _callbacks.Invoke(args.Id, args.Text, args.Flag);
                    break;
                }

                case PluginNotify.Progress:
                {
                    RpcProgressArgs? args = ProtocolJson.FromElement<RpcProgressArgs>(parameters);
                    if (args is not null && _progress.TryGetValue(args.ProgressId, out Action<JsonElement>? sink)) sink(args.Value);
                    break;
                }

                case PluginNotify.ThemeChanged:
                    _context?.RaiseThemeChanged();
                    break;

                case PluginNotify.GameLaunched:
                    _context?.RaiseGameLaunched();
                    break;

                case PluginNotify.GameExited:
                    _context?.RaiseGameExited(ProtocolJson.FromElement<RpcGameExitedArgs>(parameters)?.ExitCode ?? -1);
                    break;

                case PluginNotify.GameCrashed:
                {
                    if (_instance is ILaunchHook hook)
                    {
                        string log = ProtocolJson.FromElement<RpcGameCrashedArgs>(parameters)?.CrashedLog ?? string.Empty;
                        HookGuard(() => hook.GameCrashed(log));
                    }
                    break;
                }

                case PluginNotify.GameStopped:
                {
                    if (_instance is ILaunchHook hook)
                    {
                        GameSession? session = ProtocolJson.FromElement<RpcGameStoppedArgs>(parameters)?.Session;
                        if (session is not null) HookGuard(() => hook.GameStopped(session));
                    }
                    break;
                }

                case PluginNotify.TaskCompleted:
                {
                    RpcTaskHookArgs? args = ProtocolJson.FromElement<RpcTaskHookArgs>(parameters);
                    if (args is not null) _context?.RaiseTaskCompleted(args.TaskNumber, args.Title);
                    break;
                }

                case PluginNotify.TaskFailed:
                {
                    RpcTaskHookArgs? args = ProtocolJson.FromElement<RpcTaskHookArgs>(parameters);
                    if (args is not null) _context?.RaiseTaskFailed(args.TaskNumber, args.Title, args.Reason ?? string.Empty);
                    break;
                }
            }
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("[plugin] 通知处理异常：" + error.Message);
        }
    }

    private static void HookGuard(Action hook)
    {
        try { hook(); }
        catch (Exception error) { Console.Error.WriteLine("[plugin] 钩子异常：" + error.Message); }
    }

    /// <summary>插件侧的启动上下文：JVM 参数列表按白名单守卫（与宿主同规则），取消原因随结果回传宿主。</summary>
    private sealed class LaunchContextProxy : ILaunchContext
    {
        private readonly GuardedArguments _arguments;

        public LaunchContextProxy(RpcLaunchHookArgs args)
        {
            InstanceId = args.InstanceId;
            VersionId = args.VersionId;
            GameDirectory = args.GameDirectory;
            _arguments = new GuardedArguments(args.JvmArguments ?? []);
        }

        public string InstanceId { get; }
        public string VersionId { get; }
        public string GameDirectory { get; }
        public IReadOnlyList<string> JvmArguments => _arguments;
        public bool IsCancelled { get; private set; }
        public string CancelReason { get; private set; } = string.Empty;

        public void Cancel(string reason)
        {
            IsCancelled = true;
            CancelReason = reason;
        }

        public string[] SnapshotArguments() => _arguments.ToArray();

        private sealed class GuardedArguments : IList<string>, IReadOnlyList<string>
        {
            private readonly List<string> _inner;

            public GuardedArguments(IEnumerable<string> initial) => _inner = initial.ToList();

            public string this[int index]
            {
                get => _inner[index];
                set { if (JvmArgumentPolicy.IsAllowed(value)) _inner[index] = value; }
            }

            public int Count => _inner.Count;
            public bool IsReadOnly => false;

            public void Add(string item)
            {
                if (JvmArgumentPolicy.IsAllowed(item)) _inner.Add(item);
            }

            public void Insert(int index, string item)
            {
                if (JvmArgumentPolicy.IsAllowed(item)) _inner.Insert(index, item);
            }

            public void Clear() { }
            public bool Contains(string item) => _inner.Contains(item);
            public void CopyTo(string[] array, int arrayIndex) => _inner.CopyTo(array, arrayIndex);
            public IEnumerator<string> GetEnumerator() => _inner.GetEnumerator();
            public int IndexOf(string item) => _inner.IndexOf(item);

            public bool Remove(string item) =>
                JvmArgumentPolicy.IsAllowed(item) && _inner.Remove(item);

            public void RemoveAt(int index)
            {
                if (index >= 0 && index < _inner.Count && JvmArgumentPolicy.IsAllowed(_inner[index])) _inner.RemoveAt(index);
            }

            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        }
    }
}

/// <summary>
/// 插件专属加载上下文：系统程序集与契约 / 协议库回退到工作进程自己的那一份（保证接口类型同一性），
/// 其它依赖只从插件目录加载。工作进程里不存在任何启动器程序集，插件无从“回退到宿主”。
/// </summary>
internal sealed class PluginAssemblyLoadContext : AssemblyLoadContext
{
    private readonly string _pluginDirectory;

    public PluginAssemblyLoadContext(string name, string pluginDirectory)
        : base($"plugin:{name}", isCollectible: true)
    {
        _pluginDirectory = pluginDirectory;
    }

    private static bool IsSharedAssembly(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        return string.Equals(name, "Mofumofu.ExtensionAPI", StringComparison.OrdinalIgnoreCase)
               || string.Equals(name, "Mofumofu.PluginProtocol", StringComparison.OrdinalIgnoreCase)
               || name.StartsWith("System", StringComparison.OrdinalIgnoreCase)
               || name.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase)
               || name is "netstandard" or "mscorlib";
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        if (IsSharedAssembly(assemblyName.Name)) return null;

        string local = Path.Combine(_pluginDirectory, assemblyName.Name + ".dll");
        return File.Exists(local) ? LoadFromAssemblyPath(Path.GetFullPath(local)) : null;
    }
}
