using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Mofumofu.ExtensionAPI;
using Mofumofu.PluginProtocol;

namespace Mofumofu.Launcher.Services.Plugins;

public enum PluginRuntimeState
{
    Loaded,

    Disabled,

    Refused,

    Error,

    Incompatible,

    Broken,

    PendingConsent,

    /// <summary>工作进程正在启动 / 插件正在初始化。</summary>
    Loading,
}

public sealed class PluginRuntime
{
    public PluginManifest Manifest { get; init; } = null!;
    public PluginRuntimeState State { get; set; } = PluginRuntimeState.Broken;
    public string Error { get; set; } = string.Empty;

    /// <summary>宿主侧会话（工作进程 + 管道）；未加载时为 null。</summary>
    internal PluginSession? Session { get; set; }

    /// <summary>插件自报的分类标签（来自工作进程里的 IMofuPlugin.ExtensionType）。</summary>
    public string ExtensionType { get; set; } = string.Empty;

    internal bool LaunchHook { get; set; }
}

public static class PluginManager
{
    /// <summary>宿主实现的插件 API 版本：与契约库的 <see cref="PluginApi.Version"/> 保持一致。
    /// 清单声明的主版本不一致或高于它则判不兼容（主版本破坏性 +1、次版本新增 API +1）。</summary>
    public static readonly Version HostApiVersion = PluginApi.Version;

    private static readonly object Gate = new();
    private static readonly List<PluginRuntime> Plugins = new();
    private static bool _initialized;

    /// <summary>插件工作进程启动 + 初始化 的总超时。</summary>
    internal static TimeSpan InitTimeout { get; set; } = TimeSpan.FromSeconds(20);

    public static event Action? PluginsChanged;

    public static IReadOnlyList<PluginRuntime> All
    {
        get { lock (Gate) return Plugins.ToList(); }
    }

    public static PluginRuntime? ById(string id)
    {
        lock (Gate) return Plugins.FirstOrDefault(p =>
            string.Equals(p.Manifest.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    public static string PluginsRoot => Path.Combine(
        MofuCore.Config.YamlRead.DataRoot,
        MofuCore.Config.YamlRead.DataDirectoryName,
        "plugins");

    /// <summary>
    /// 校验插件 id 白名单并把基于它的路径规范化到 pluginsRoot 之下。
    /// 含路径分隔符、..、绝对路径或规范化后越出 pluginsRoot 的 id 一律拒绝（fail-closed）。
    /// suffix 用于拼 ".nekoex" 等文件名后缀；返回规范化后的绝对路径。
    /// </summary>
    internal static string ResolvePluginPath(string id, string? suffix = null)
    {
        if (PluginManifest.IsValidPluginId(id) == false)
        {
            throw new InvalidOperationException("非法的插件 id：" + id);
        }

        string rootFull = Path.GetFullPath(PluginsRoot);
        string rootPrefix = rootFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                            + Path.DirectorySeparatorChar;
        string full = Path.GetFullPath(Path.Combine(rootFull, id + (suffix ?? string.Empty)));
        if (full.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) == false)
        {
            throw new InvalidOperationException("插件路径越出 pluginsRoot：" + id);
        }
        return full;
    }

    public static void Initialize()
    {
        lock (Gate)
        {
            if (_initialized) return;
            _initialized = true;
        }

        HookDownloadEvents();
        HookLaunchSessionEvents();
        Rescan();
    }

    /// <summary>
    /// 启动扫描的异步版本：解包与清单读取（纯文件 IO）放到线程池；
    /// 插件激活改为独立工作进程，异步逐个启动，不阻塞 UI 线程。
    /// </summary>
    public static async Task InitializeAsync()
    {
        lock (Gate)
        {
            if (_initialized) return;
            _initialized = true;
        }

        HookDownloadEvents();
        HookLaunchSessionEvents();

        List<PluginManifest> manifests;
        try
        {
            manifests = await Task.Run(() =>
            {
                ExtractLoosePackages();
                return ScanManifests();
            }).ConfigureAwait(true);
        }
        catch (Exception error)
        {
            PluginLog.Host("插件扫描失败：" + error.Message);
            return;
        }

        UnloadAll();
        List<PluginRuntime> pending = ApplyManifests(manifests);
        PluginsChanged?.Invoke();

        foreach (PluginRuntime runtime in pending)
        {
            await ActivateAsync(runtime).ConfigureAwait(true);
        }
    }

    private static string _sessionInstanceId = string.Empty;
    private static string _sessionVersionId = string.Empty;
    private static DateTime? _sessionStartedAt;
    private static bool _launchSessionHooked;

    /// <summary>
    /// 启动前跑一圈启动钩子 ILaunchAction.LaunchingAsync（在工作进程里执行，单钩子 5 秒超时、异常视为放行）。
    /// 钩子可追加受白名单约束的 JVM 参数（返回结果由宿主重新校验后合并回列表）。
    /// </summary>
    /// <returns>是否放行；false 时 Reason 为拦截原因（可直接展示给玩家）。</returns>
    public static async Task<(bool Proceed, string? Reason)> RunLaunchHooks(
        MofuCore.Launch.MinecraftLaunchOptions options, string instanceId)
    {
        _sessionInstanceId = instanceId;
        _sessionVersionId = options.VersionId;
        _sessionStartedAt = null;

        List<PluginRuntime> hookPlugins;
        lock (Gate)
        {
            hookPlugins = Plugins
                .Where(p => p.State == PluginRuntimeState.Loaded && p.LaunchHook && p.Session is not null)
                .ToList();
        }

        if (hookPlugins.Count == 0) return (true, null);

        foreach (PluginRuntime runtime in hookPlugins)
        {
            PluginSession? session = runtime.Session;
            if (session is null) continue;

            // 启动钩子参与启动流程：派发前按用途做权限校验（fail-closed）。
            try
            {
                PluginPermissions.Demand(runtime, PluginPermissions.Launch);
            }
            catch (PluginPermissionException)
            {
                continue;
            }
            catch (Exception error)
            {
                PluginLog.Write(runtime.Manifest.Id, "启动钩子权限检查异常：" + error.Message);
                continue;
            }

            string[] originalArguments = options.AdditionalJvmArguments.ToArray();
            var hookArgs = new RpcLaunchHookArgs
            {
                InstanceId = instanceId,
                VersionId = options.VersionId,
                GameDirectory = options.MinecraftDirectory,
                JvmArguments = originalArguments,
            };

            RpcLaunchHookResult? result = await session
                .RunLaunchHookAsync(hookArgs, TimeSpan.FromSeconds(5))
                .ConfigureAwait(false);

            if (result is null)
            {
                // 超时 / 异常 / 会话断开：按放行处理（RunLaunchHookAsync 已记日志）。
                continue;
            }

            if (!string.IsNullOrEmpty(result.Error))
            {
                PluginLog.Write(runtime.Manifest.Id, "启动钩子异常（按放行处理）：" + result.Error);
            }

            // 把工作进程返回的完整参数表合并回宿主列表：只接受原本就有的参数或通过白名单的新参数。
            if (result.JvmArguments is { } returned)
            {
                options.AdditionalJvmArguments.Clear();
                foreach (string argument in returned)
                {
                    bool existed = originalArguments.Contains(argument, StringComparer.Ordinal);
                    if (existed || JvmArgumentPolicy.IsAllowed(argument))
                    {
                        options.AdditionalJvmArguments.Add(argument);
                    }
                }
            }

            if (!string.IsNullOrEmpty(result.CancelReason))
            {
                PluginLog.Write(runtime.Manifest.Id, "启动被插件拦截：" + result.CancelReason);
                return (false, result.CancelReason);
            }

            if (result.Allow == false)
            {
                PluginLog.Write(runtime.Manifest.Id, "启动被插件拦截（返回 false）");
                return (false, "插件 " + runtime.Manifest.Name + " 拒绝了本次启动");
            }
        }

        return (true, null);
    }

    private static void HookLaunchSessionEvents()
    {
        if (_launchSessionHooked) return;
        _launchSessionHooked = true;

        LaunchProgress.Shared.ProcessStarted += _ => _sessionStartedAt = DateTime.Now;
        LaunchProgress.Shared.Completed += (_, args) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_sessionStartedAt is not { } startedAt) return;

            DateTime started = startedAt;
            _sessionStartedAt = null;
            string instanceId = _sessionInstanceId;
            string versionId = _sessionVersionId;

            bool crashed = args.Success == false
                           && args.Cancelled == false
                           && args.ExitCode is int code and not 0;

            List<PluginRuntime> hookPlugins;
            lock (Gate)
            {
                hookPlugins = Plugins
                    .Where(p => p.State == PluginRuntimeState.Loaded && p.LaunchHook && p.Session is not null)
                    .ToList();
            }

            foreach (PluginRuntime runtime in hookPlugins)
            {
                PluginSession? session = runtime.Session;
                if (session is null) continue;
                try
                {
                    if (crashed)
                    {
                        session.NotifyGameCrashed(args.Message);
                    }
                    else
                    {
                        session.NotifyGameStopped(new GameSession(
                            instanceId,
                            instanceId,
                            versionId,
                            started,
                            args.Duration,
                            args.ExitCode ?? -1,
                            crashed,
                            crashed ? args.Message : null));
                    }
                }
                catch (Exception error)
                {
                    PluginLog.Write(runtime.Manifest.Id, "会话通知钩子异常：" + error.Message);
                }
            }
        });
    }

    private static void HookDownloadEvents()
    {
        if (_downloadEventsHooked) return;
        _downloadEventsHooked = true;

        Services.DownloadTaskService.Changed += snapshot =>
        {
            if (snapshot.State is not (Services.DownloadTaskState.Done or Services.DownloadTaskState.Failed))
            {
                return;
            }

            if (int.TryParse(snapshot.ShortId, out int taskNumber) == false) return;

            // 锁内只取待派发列表；回调一律移到锁外执行，避免单个插件阻塞/重入拖住插件管理。
            // 任务完成 / 失败事件需要 networkReadonly 权限（未声明 / 已关闭的插件不派发）。
            var targets = new List<(PluginSession Session, string Id)>();
            lock (Gate)
            {
                foreach (var runtime in Plugins.Where(p => p.State == PluginRuntimeState.Loaded))
                {
                    if (runtime.Session is not { } session) continue;
                    try
                    {
                        PluginPermissions.Demand(runtime, PluginPermissions.NetworkReadonly);
                    }
                    catch (PluginPermissionException)
                    {
                        continue;
                    }
                    catch (Exception error)
                    {
                        PluginLog.Write(runtime.Manifest.Id, "权限检查异常：" + error.Message);
                        continue;
                    }

                    targets.Add((session, runtime.Manifest.Id));
                }
            }

            foreach (var (session, id) in targets)
            {
                try
                {
                    if (snapshot.State == Services.DownloadTaskState.Done)
                    {
                        session.NotifyTaskCompleted(taskNumber, snapshot.Title);
                    }
                    else
                    {
                        session.NotifyTaskFailed(taskNumber, snapshot.Title, snapshot.Detail);
                    }
                }
                catch (Exception error)
                {
                    PluginLog.Write(id, "下载任务事件派发异常：" + error.Message);
                }
            }
        };
    }

    private static bool _downloadEventsHooked;

    public static void Rescan()
    {
        UnloadAll();
        ExtractLoosePackages();
        List<PluginRuntime> pending = ApplyManifests(ScanManifests());
        PluginsChanged?.Invoke();
        foreach (PluginRuntime runtime in pending)
        {
            _ = ActivateAsync(runtime);
        }
    }

    /// <summary>测试用：卸载全部插件并允许重新初始化（不再扫描插件目录）。</summary>
    internal static void ResetForTests()
    {
        UnloadAll();
        _initialized = false;
    }

    private static void UnloadAll()
    {
        lock (Gate)
        {
            foreach (PluginRuntime runtime in Plugins.ToList())
            {
                UnloadRuntime(runtime);
            }

            Plugins.Clear();
        }
    }

    /// <summary>读取插件根目录下的全部清单（纯 IO，可在后台线程调用）。</summary>
    private static List<PluginManifest> ScanManifests()
    {
        var manifests = new List<PluginManifest>();
        if (!Directory.Exists(PluginsRoot)) return manifests;

        foreach (string directory in Directory.GetDirectories(PluginsRoot))
        {
            PluginManifest? manifest = PluginManifest.TryLoad(directory);
            if (manifest is not null) manifests.Add(manifest);
        }

        return manifests;
    }

    /// <summary>按清单顺序登记插件并返回待激活列表（异步激活由调用方负责）。</summary>
    private static List<PluginRuntime> ApplyManifests(List<PluginManifest> manifests)
    {
        var pending = new List<PluginRuntime>();
        foreach (PluginManifest manifest in manifests)
        {
            var runtime = new PluginRuntime { Manifest = manifest };
            lock (Gate) Plugins.Add(runtime);

            if (IsEnabled(manifest.Id) == false)
            {
                runtime.State = PluginRuntimeState.Disabled;
                continue;
            }

            pending.Add(runtime);
        }

        return pending;
    }

    public static PluginRuntime? LoadPlugin(string directory, string? sourcePackagePath = null)
    {
        PluginManifest? manifest = PluginManifest.TryLoad(directory);
        if (manifest is null) return null;
        manifest.SourcePackagePath = sourcePackagePath;

        lock (Gate)
        {
            PluginRuntime? existing = Plugins.FirstOrDefault(p =>
                string.Equals(p.Manifest.Id, manifest.Id, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                UnloadRuntime(existing);
                Plugins.Remove(existing);
            }
        }

        var runtime = new PluginRuntime { Manifest = manifest };
        lock (Gate) Plugins.Add(runtime);
        _ = ActivateAsync(runtime);
        PluginsChanged?.Invoke();
        return runtime;
    }

    /// <summary>
    /// 启动插件：同意门 → 起沙箱工作进程 → 工作进程里加载程序集并调用 Init。
    /// 在调用线程上异步执行，不阻塞 UI 线程（插件初始化里可以正常调用需要 UI 线程的宿主 API）。
    /// </summary>
    private static async Task ActivateAsync(PluginRuntime runtime)
    {
        try
        {
            string? dllPath = ResolveDllPath(runtime.Manifest);
            if (dllPath is null)
            {
                runtime.State = PluginRuntimeState.Broken;
                runtime.Error = "插件目录里没有可加载的插件程序集（缺少 extension.dll，且没有 DLL 声明 IMofuPlugin 实现）";
                return;
            }

            string? incompatible = IncompatibilityReason(runtime.Manifest);
            if (incompatible is not null)
            {
                runtime.State = PluginRuntimeState.Incompatible;
                runtime.Error = incompatible;
                PluginLog.Host($"{runtime.Manifest.Id} API 版本不兼容：{incompatible}");
                return;
            }

            // 同意门：先同意、后加载。未授权（首次安装/指纹变化/新增权限）一律不起工作进程。
            PluginConsentState consent = PluginConsent.Evaluate(runtime.Manifest, out _);
            if (consent != PluginConsentState.Granted)
            {
                runtime.State = PluginRuntimeState.PendingConsent;
                runtime.Error = consent switch
                {
                    PluginConsentState.Changed => "插件文件已变化（指纹不一致），需要重新授权",
                    PluginConsentState.NewPermissions => "清单新增了权限声明，需要重新授权",
                    _ => "首次安装，等待玩家授权",
                };
                PluginLog.Host($"{runtime.Manifest.Id} 待授权（{runtime.Error}），未加载");
                return;
            }

            runtime.State = PluginRuntimeState.Loading;
            runtime.Error = string.Empty;

            var session = new PluginSession(runtime);
            runtime.Session = session;
            session.Terminated += OnSessionTerminated;

            RpcPluginInitResult result;
            try
            {
                result = await session.StartAsync(InitTimeout).ConfigureAwait(true);
            }
            catch (Exception error)
            {
                bool stillMine = ReferenceEquals(runtime.Session, session) && runtime.State == PluginRuntimeState.Loading;
                PluginLog.Host($"{runtime.Manifest.Id} 工作进程启动失败：{error}");
                if (stillMine)
                {
                    runtime.State = PluginRuntimeState.Error;
                    runtime.Error = "插件工作进程启动失败：" + error.Message;
                }
                runtime.Session = null;
                session.Terminated -= OnSessionTerminated;
                TryDispose(session);
                return;
            }

            if (!ReferenceEquals(runtime.Session, session) || runtime.State != PluginRuntimeState.Loading)
            {
                // 启动过程中插件被停用 / 卸载 / 重扫。
                session.Terminated -= OnSessionTerminated;
                TryDispose(session);
                return;
            }

            if (!result.Accepted)
            {
                runtime.Session = null;
                runtime.State = PluginRuntimeState.Refused;
                runtime.Error = result.Error ?? "插件拒绝加载";
                session.Terminated -= OnSessionTerminated;
                TryDispose(session);
                PluginLog.Write(runtime.Manifest.Id, "Init 未通过：" + runtime.Error);
                return;
            }

            runtime.LaunchHook = result.LaunchHook;
            runtime.ExtensionType = result.ExtensionType ?? string.Empty;
            runtime.State = PluginRuntimeState.Loaded;
            PluginLog.Write(runtime.Manifest.Id, $"已加载 v{runtime.Manifest.Version}");
            PluginsChanged?.Invoke();
        }
        catch (Exception error)
        {
            runtime.State = PluginRuntimeState.Error;
            runtime.Error = error.Message;
            PluginLog.Host($"{runtime.Manifest.Id} 激活失败：{error}");
        }
        finally
        {
            PluginsChanged?.Invoke();
        }
    }

    private static void TryDispose(PluginSession session)
    {
        try { session.Dispose(); } catch { }
    }

    /// <summary>工作进程意外退出（崩溃 / 被击杀 / 触发安全违规）：把插件标成异常并清理注册。</summary>
    private static void OnSessionTerminated(PluginSession session, string reason)
    {
        void Apply()
        {
            PluginRuntime? runtime = ById(session.PluginId);
            if (runtime is not null && ReferenceEquals(runtime.Session, session))
            {
                runtime.Session = null;
                runtime.State = PluginRuntimeState.Error;
                runtime.Error = reason;
                PluginLog.Host($"{session.PluginId} 工作进程结束：{reason}");
                PluginsChanged?.Invoke();
            }

            // 会话一定要回收，哪怕运行时已经换掉了这个会话（插件重装 / 重扫）：
            // 早退的话工作进程的 Job 句柄会一直留在宿主里，
            // 插件自己拉起的子孙进程与系统错误报告克隆体就永远等不到「关掉 Job 即终止」。
            session.Terminated -= OnSessionTerminated;
            TryDispose(session);
        }

        PluginUiDispatch.PostOrRun(Apply);
    }

    private static string? IncompatibilityReason(PluginManifest manifest)
    {
        if (string.IsNullOrWhiteSpace(manifest.ApiVersion))
        {
            return "清单未声明 apiVersion（宿主为 " + HostApiVersion + "，需要 " + HostApiVersion.Major + ".x）";
        }

        if (Version.TryParse(manifest.ApiVersion.Trim().TrimStart('v', 'V').Split('+', '-')[0], out Version? declared) == false)
        {
            return $"清单声明的 apiVersion \"{manifest.ApiVersion}\" 无法解析（宿主为 {HostApiVersion}，需要 {HostApiVersion.Major}.x）";
        }

        // 版本规则：破坏性变更主版本 +1，新增 API 次版本 +1。宿主只加载主版本一致、次版本不高于宿主的插件。
        if (declared.Major != HostApiVersion.Major)
        {
            return $"清单声明 apiVersion {manifest.ApiVersion}，宿主为 {HostApiVersion}（仅支持 {HostApiVersion.Major}.x）";
        }

        if (declared.Minor > HostApiVersion.Minor || (declared.Minor == HostApiVersion.Minor && declared.Build > HostApiVersion.Build))
        {
            return $"清单声明 apiVersion {manifest.ApiVersion}，高于宿主支持的 {HostApiVersion}（请升级启动器）";
        }

        return null;
    }

    /// <summary>
    /// 测试用 / 守门用：清单里的 apiVersion 是否与当前宿主 API 兼容。
    /// 规则：主版本必须一致（破坏性变更 +1 后老插件拒绝加载），次版本不能高于宿主（新增 API +1 后旧宿主拒绝新插件）。
    /// </summary>
    internal static bool IsApiVersionCompatible(string? apiVersion)
    {
        if (string.IsNullOrWhiteSpace(apiVersion)) return false;
        if (Version.TryParse(apiVersion.Trim().TrimStart('v', 'V').Split('+', '-')[0], out Version? declared) == false) return false;
        if (declared.Major != HostApiVersion.Major) return false;
        if (declared.Minor > HostApiVersion.Minor) return false;
        return declared.Minor < HostApiVersion.Minor || declared.Build <= HostApiVersion.Build;
    }

    internal static string? ResolveDllPath(PluginManifest manifest)
    {
        if (File.Exists(manifest.DllPath)) return manifest.DllPath;
        // 与工作进程 PluginWorker.ResolveDllPath 共用同一套规则（PluginProtocol 的 PluginAssemblyResolver），
        // 只接受元数据里确实实现 IMofuPlugin 的 DLL，不能按文件名把依赖 DLL 当插件主程序集。
        return PluginAssemblyResolver.Resolve(manifest.Directory);
    }

    public static void Unload(string pluginId)
    {
        PluginRuntime? runtime = ById(pluginId);
        if (runtime is null) return;

        lock (Gate) UnloadRuntime(runtime);
        runtime.State = PluginRuntimeState.Disabled;
        runtime.Error = string.Empty;
        PluginsChanged?.Invoke();
    }

    public static void SetEnabled(string pluginId, bool enabled)
    {
        // 插件状态的「查找 / 新增 / 修改 / 保存」整段走 LocalSettings 的 Gate，
        // 与 SaveCore 的序列化互斥，避免并发枚举抛「集合已修改」。
        LocalSettings.MutatePluginStates(states =>
        {
            var state = states.FirstOrDefault(entry =>
                string.Equals(entry.Id, pluginId, StringComparison.OrdinalIgnoreCase));
            if (state is null)
            {
                state = new PluginStateEntry { Id = pluginId };
                states.Add(state);
            }

            state.Enabled = enabled;
            LocalSettings.Save();
        });

        PluginRuntime? runtime = ById(pluginId);
        if (runtime is null) return;

        if (enabled && runtime.State is PluginRuntimeState.Disabled
                         or PluginRuntimeState.Refused
                         or PluginRuntimeState.Error
                         or PluginRuntimeState.Broken
                         or PluginRuntimeState.Incompatible
                         or PluginRuntimeState.PendingConsent)
        {
            lock (Gate)
            {
                UnloadRuntime(runtime);
                Plugins.Remove(runtime);
            }

            var fresh = new PluginRuntime { Manifest = runtime.Manifest };
            lock (Gate) Plugins.Add(fresh);
            _ = ActivateAsync(fresh);
        }
        else if (!enabled && runtime.State is PluginRuntimeState.Loaded or PluginRuntimeState.Loading)
        {
            Unload(pluginId);
        }

        PluginsChanged?.Invoke();
    }

    public static bool IsEnabled(string pluginId)
    {
        return LocalSettings.WithPluginStates(states =>
            states.FirstOrDefault(entry =>
                string.Equals(entry.Id, pluginId, StringComparison.OrdinalIgnoreCase))?.Enabled ?? true);
    }

    private static void UnloadRuntime(PluginRuntime runtime)
    {
        PluginSession? session = runtime.Session;
        runtime.Session = null;
        if (session is not null)
        {
            session.Terminated -= OnSessionTerminated;
            try
            {
                session.Dispose();
            }
            catch (Exception error)
            {
                PluginLog.Host($"回收 {runtime.Manifest.Id} 的会话失败：{error.Message}");
            }
        }

        runtime.LaunchHook = false;

        // 回收沙箱：释放资源归属登记，避免下次加载时残留别人的占用。
        PluginSandboxRegistry.Destroy(runtime.Manifest.Id);
    }

    private static void ExtractLoosePackages()
    {
        try
        {
            if (Directory.Exists(PluginsRoot) == false) return;

            foreach (string package in Directory.GetFiles(PluginsRoot, "*.nekoex"))
            {
                string id = Path.GetFileNameWithoutExtension(package);
                if (PluginManifest.IsValidPluginId(id) == false)
                {
                    PluginLog.Host("跳过 id 非法的 .nekoex：" + Path.GetFileName(package));
                    continue;
                }
                string target = ResolvePluginPath(id);
                if (Directory.Exists(target) && Directory.EnumerateFiles(target).Any()) continue;

                NekoexInstaller.ExtractPackage(package, target);
                PluginLog.Host($"已解包 {Path.GetFileName(package)} → plugins/{id}/");
            }
        }
        catch (Exception error)
        {
            PluginLog.Host("解包 .nekoex 失败：" + error.Message);
        }
    }
}
