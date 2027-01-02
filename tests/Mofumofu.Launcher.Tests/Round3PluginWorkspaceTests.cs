using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using Mofumofu.ExtensionAPI;
using Mofumofu.Launcher.Services.Plugins;
using Mofumofu.PluginProtocol;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 第三轮审计回归（纯进程内单元测试，不启动真实插件工作进程）：
/// R1 工作进程的回调 / 工厂注册表必须随界面重建与句柄撤销释放、达到上限时淘汰最旧项而不是永久失败；
/// R3 宿主与工作进程解析插件入口程序集时必须选中含 IMofuPlugin 实现的 DLL，而不是目录里排序靠前的依赖 DLL。
/// </summary>
[Trait("Category", "PluginIntegration")]
public sealed class Round3PluginWorkspaceTests
{
    private static readonly Lazy<Assembly> PluginHostAssembly = new(() =>
    {
        string path = Path.Combine(AppContext.BaseDirectory, "PluginHost", "Mofumofu.PluginHost.dll");
        Assert.True(File.Exists(path), "缺少插件工作进程程序集：" + path);
        // 不能 Assembly.LoadFrom(path)：本测试进程加载后会把共享的 PluginHost 产物一直映射住（Windows 上
        // 对它的写打开 / FileShare.None 探测全部失败），干扰 PluginIsolationTests 的崩溃后产物锁检查，
        // 也会让同进程后面的 dotnet build 复制产物失败。从内存加载字节不占用文件锁。
        using MemoryStream image = new(File.ReadAllBytes(path));
        return AssemblyLoadContext.Default.LoadFromStream(image);
    });

    private static Type WorkerType => PluginHostAssembly.Value.GetType("Mofumofu.PluginHost.PluginWorker", throwOnError: true)!;

    private static object CreateWorker(RpcConnection rpc)
    {
        ConstructorInfo ctor = WorkerType.GetConstructor(
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
            null, new[] { typeof(RpcConnection) }, null)!;
        Assert.NotNull(ctor);
        return ctor.Invoke(new object?[] { rpc });
    }

    private static object Invoke(object target, string method, Type[] parameterTypes, params object?[] args)
    {
        MethodInfo? info = target.GetType().GetMethod(method,
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, parameterTypes, null);
        Assert.NotNull(info);
        try
        {
            object? result = info!.Invoke(target, args);
            return result!;
        }
        catch (TargetInvocationException error) when (error.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }
    }

    private static string? InvokeWorkerResolve(string directory)
    {
        MethodInfo? resolve = WorkerType.GetMethod("ResolveDllPath",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(string) }, null);
        Assert.NotNull(resolve);
        try
        {
            return (string?)resolve!.Invoke(null, new object?[] { directory });
        }
        catch (TargetInvocationException error) when (error.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }
    }

    private static int HandlerCount(object worker)
    {
        object registry = WorkerType.GetField("_callbacks", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(worker)!;
        object handlers = registry.GetType().GetField("_handlers", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(registry)!;
        return (int)handlers.GetType().GetProperty("Count")!.GetValue(handlers)!;
    }

    private static int CountDictionary(object? dictionary) =>
        dictionary is null ? 0 : (int)dictionary.GetType().GetProperty("Count")!.GetValue(dictionary)!;

    private static void InvokeCallback(object worker, string? id)
    {
        object registry = WorkerType.GetField("_callbacks", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(worker)!;
        MethodInfo? invoke = registry.GetType().GetMethod("Invoke", BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(invoke);
        invoke!.Invoke(registry, new object?[] { id, null, null });
    }

    [Fact]
    public void Host_and_worker_pick_plugin_assembly_instead_of_dependency_dll()
    {
        string root = Path.Combine(AppContext.BaseDirectory, "test-data", "round3-resolve-" + Guid.NewGuid().ToString("N"));
        string pluginDir = Path.Combine(root, "plugin");
        Directory.CreateDirectory(pluginDir);
        try
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, "TestPlugins", "BenignFixture.dll"),
                Path.Combine(pluginDir, "ZzPlugin.dll"), overwrite: true);
            // 排序靠前的依赖 DLL（不含 IMofuPlugin 实现）。旧实现会直接选中它。
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Mofumofu.ExtensionAPI.dll"),
                Path.Combine(pluginDir, "AaDependency.dll"), overwrite: true);
            string protocol = Path.Combine(AppContext.BaseDirectory, "Mofumofu.PluginProtocol.dll");
            if (File.Exists(protocol))
            {
                File.Copy(protocol, Path.Combine(pluginDir, "AbDependency.dll"), overwrite: true);
            }

            File.WriteAllText(Path.Combine(pluginDir, "plugin.yaml"),
                "id: resolvecheck\nname: resolvecheck\nauthor: t\nversion: 1.0.0\ndescription: t\napiVersion: 1.0.0\npermissions: \n");
            PluginManifest? manifest = PluginManifest.TryLoad(pluginDir);
            Assert.NotNull(manifest);

            string? hostChoice = PluginManager.ResolveDllPath(manifest!);
            Assert.Equal("ZzPlugin.dll", Path.GetFileName(hostChoice));
            Assert.Equal("ZzPlugin.dll", Path.GetFileName(InvokeWorkerResolve(pluginDir)));

            // 标准打包布局：extension.dll 永远优先。
            File.WriteAllBytes(Path.Combine(pluginDir, "extension.dll"), new byte[] { 0x4d, 0x5a });
            Assert.Equal("extension.dll", Path.GetFileName(PluginManager.ResolveDllPath(manifest!)));
            Assert.Equal("extension.dll", Path.GetFileName(InvokeWorkerResolve(pluginDir)));
            File.Delete(Path.Combine(pluginDir, "extension.dll"));

            // 目录里只有依赖 DLL：不能再把依赖当插件主程序集返回。
            File.Delete(Path.Combine(pluginDir, "ZzPlugin.dll"));
            Assert.Null(PluginManager.ResolveDllPath(manifest!));
            Assert.Null(InvokeWorkerResolve(pluginDir));
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Worker_bind_releases_previous_build_callbacks_and_release_handle_clears_factories()
    {
        using var rpc = new RpcConnection(new MemoryStream());
        object worker = CreateWorker(rpc);
        Type uiNode = typeof(UiNode);

        MethodInfo? bind = WorkerType.GetMethod("Bind", BindingFlags.Public | BindingFlags.Instance,
            null, new[] { uiNode, typeof(string) }, null);
        Assert.NotNull(bind);
        MethodInfo? beginBuildScope = WorkerType.GetMethod("BeginBuildScope", BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(beginBuildScope);
        MethodInfo? releaseHandle = WorkerType.GetMethod("ReleaseHandle", BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(releaseHandle);

        UiNode tree = Ui.Stack(
            Ui.Button("按钮", () => { }),
            Ui.Input("文本", _ => { }),
            Ui.Toggle("开关", true, _ => { }));

        for (int i = 0; i < 200; i++)
        {
            beginBuildScope!.Invoke(worker, new object?[] { "h1" });
            bind!.Invoke(worker, new object?[] { tree, "h1" });
        }

        // 每次重建都会先撤销上一轮的 3 个回调，而不是无限累积。
        Assert.Equal(3, HandlerCount(worker));

        releaseHandle!.Invoke(worker, new object?[] { "h1" });
        Assert.Equal(0, HandlerCount(worker));

        Func<UiNode> factory = () => tree;
        Invoke(worker, "RegisterFactory", new[] { typeof(string), typeof(Func<UiNode>) }, "h1", factory);
        Assert.Equal(1, CountDictionary(WorkerType.GetField("_factories", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(worker)));
        releaseHandle.Invoke(worker, new object?[] { "h1" });
        Assert.Equal(0, CountDictionary(WorkerType.GetField("_factories", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(worker)));

        // 一个节点同时挂了多个委托时，只绑定该节点类型真正会触发的那一个（旧实现会把 OnClick 与 OnToggled 都注册，Callback 被后者覆盖，前者永久泄漏）。
        var both = new UiNode { Type = UiNodeTypes.Toggle, OnClick = () => { }, OnToggled = _ => { } };
        beginBuildScope.Invoke(worker, new object?[] { "h2" });
        bind!.Invoke(worker, new object?[] { both, "h2" });
        Assert.Equal(1, HandlerCount(worker));
        Assert.False(string.IsNullOrEmpty(both.Callback));
    }

    [Fact]
    public void Worker_bind_evicts_oldest_callbacks_at_cap_instead_of_permanently_failing()
    {
        using var rpc = new RpcConnection(new MemoryStream());
        object worker = CreateWorker(rpc);
        MethodInfo? bind = WorkerType.GetMethod("Bind", BindingFlags.Public | BindingFlags.Instance,
            null, new[] { typeof(UiNode), typeof(string) }, null);
        Assert.NotNull(bind);

        int clicks = 0;
        var node = Ui.Button("点我", () => Interlocked.Increment(ref clicks));
        bind!.Invoke(worker, new object?[] { node, null });
        string? firstId = node.Callback;
        Assert.False(string.IsNullOrEmpty(firstId));

        // 50,000 是旧实现的硬上限；超过后旧实现永久抛「回调数量超过上限」。
        for (int i = 0; i < 50_060; i++)
        {
            bind.Invoke(worker, new object?[] { node, null });
        }

        Assert.InRange(HandlerCount(worker), 1, 50_000);
        string? latestId = node.Callback;
        Assert.NotEqual(firstId, latestId);

        // 最旧的已被淘汰，最新的仍可用。
        InvokeCallback(worker, firstId);
        Assert.Equal(0, Volatile.Read(ref clicks));
        InvokeCallback(worker, latestId);
        Assert.Equal(1, Volatile.Read(ref clicks));
    }
}
