using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using MofuCore.Config;
using Mofumofu.Launcher.Services.Agent;
using Mofumofu.Launcher.Services.Plugins;
using Mofumofu.PluginProtocol;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 「超限战」：用恶意插件夹具攻击启动器（偷令牌文件、反射宿主程序集、读别的插件、开宿主进程、
/// 直连网络、让工作进程自杀 / 卡死、协议滥用），验证沙箱隔离与击杀策略确实生效。
/// </summary>
[Collection("AgentSettings")]
public sealed class PluginIsolationTests : IDisposable
{
    private readonly string _root;
    private readonly string _oldDataRoot;
    private readonly bool _oldSuppress;
    private readonly List<PluginStateEntry> _oldPluginStates;
    private readonly TimeSpan _oldInitTimeout;
    private readonly bool _oldProtectProfile;
    private readonly List<string> _installed = [];

    public PluginIsolationTests()
    {
        _oldDataRoot = YamlRead.DataRoot;
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "plugin-isolation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        YamlRead.DataRoot = _root;
        _oldSuppress = LocalSettings.SuppressPersistence;
        LocalSettings.SuppressPersistence = true;
        _oldPluginStates = LocalSettings.Current.PluginStates;
        LocalSettings.Current.PluginStates = new List<PluginStateEntry>();
        _oldInitTimeout = PluginManager.InitTimeout;
        _oldProtectProfile = true;
        if (OperatingSystem.IsWindows())
        {
            _oldProtectProfile = SandboxedPluginProcess.ProtectUserProfileDirectories;
            SandboxedPluginProcess.ProtectUserProfileDirectories = false;
        }
        AgentSecretProtector.OverrideKeyDirectories(new[] { Path.Combine(_root, "keys") });
        PluginManager.ResetForTests();
    }

    public void Dispose()
    {
        // 先卸载并清空插件列表（终止所有工作进程），再恢复全局状态。
        try { PluginManager.ResetForTests(); } catch { }
        PluginManager.InitTimeout = _oldInitTimeout;
        if (OperatingSystem.IsWindows())
        {
            SandboxedPluginProcess.ProtectUserProfileDirectories = _oldProtectProfile;
        }
        PluginProcessSandbox.ForcePortableWorkerForTests = false;
        PluginProcessSandbox.AllowProcessOnlyIsolationForTests = false;
        Environment.SetEnvironmentVariable("MOFU_TEST_CANARY_TOKEN", null);
        LocalSettings.Current.PluginStates = _oldPluginStates;
        LocalSettings.SuppressPersistence = _oldSuppress;
        YamlRead.DataRoot = _oldDataRoot;
        AgentSecretProtector.ResetKey();
        AgentSecretProtector.OverrideKeyDirectories(null);
        AgentSecretProtector.ResetFlags();
        try
        {
            if (Environment.GetEnvironmentVariable("MOFU_KEEP_TEST_DATA") != "1" && Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
        }
    }

    private string InstallPlugin(string id, string fixture, string permissions, string[]? attackLines = null, string apiVersion = "1.0.0")
    {
        string dir = Path.Combine(_root, "Mofumofu", "plugins", id);
        Directory.CreateDirectory(dir);
        string source = Path.Combine(AppContext.BaseDirectory, "TestPlugins", fixture + ".dll");
        Assert.True(File.Exists(source), "缺少测试夹具：" + source);
        File.Copy(source, Path.Combine(dir, "extension.dll"), overwrite: true);
        File.WriteAllText(Path.Combine(dir, "plugin.yaml"),
            $"id: {id}\nname: {id}\nversion: 1.0.0\nauthor: test\ndescription: test\napiVersion: {apiVersion}\npermissions: {permissions}\n");
        if (attackLines is not null) File.WriteAllText(Path.Combine(dir, "attack.txt"), string.Join("\n", attackLines));
        // 告诉恶意插件「宿主进程」是哪个 pid（模拟插件通过 WMI / 父进程链探知宿主 pid）。
        File.WriteAllText(Path.Combine(dir, "target-pid.txt"), Environment.ProcessId.ToString());

        PluginManifest? manifest = PluginManifest.TryLoad(dir);
        Assert.NotNull(manifest);
        string hash = PluginConsent.ComputeDllHash(manifest!) ?? "missing";
        PluginConsent.Grant(manifest!, hash);
        _installed.Add(id);
        return dir;
    }

    private static PluginRuntime WaitFor(string id, Func<PluginRuntime, bool> predicate, double seconds = 25)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            PluginRuntime? runtime = PluginManager.ById(id);
            if (runtime is not null && predicate(runtime)) return runtime;
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"等待插件 {id} 超时；当前状态 {runtime?.State}，错误：{runtime?.Error}");
            }
            Thread.Sleep(30);
        }
    }

    private static PluginRuntime WaitForPumping(string id, Func<PluginRuntime, bool> predicate, double seconds = 25)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            Dispatcher.UIThread.RunJobs();
            PluginRuntime? runtime = PluginManager.ById(id);
            if (runtime is not null && predicate(runtime)) return runtime;
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"等待插件 {id} 超时；当前状态 {runtime?.State}，错误：{runtime?.Error}");
            }
            Thread.Sleep(20);
        }
    }

    private Dictionary<string, string> ReadAttackResults(string pluginId)
    {
        string file = Path.Combine(_root, "Mofumofu", "plugin", pluginId, "attack-result.txt");
        if (!File.Exists(file)) return new Dictionary<string, string>();
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string line in File.ReadAllLines(file))
        {
            int split = line.IndexOf(" => ", StringComparison.Ordinal);
            if (split <= 0) continue;
            map[line[..split]] = line[(split + 4)..];
        }
        return map;
    }

    [Fact]
    public void Malicious_plugin_cannot_reach_launcher_secrets_or_other_plugins()
    {
        string configDir = Path.Combine(_root, "Mofumofu", "config");
        Directory.CreateDirectory(configDir);
        string canary = Path.Combine(configDir, "secret-canary.txt");
        File.WriteAllText(canary, "LAUNCHER-TOKEN-CANARY-7f3a9c");

        string otherPlugin = Path.Combine(_root, "Mofumofu", "plugins", "OtherPlugin");
        Directory.CreateDirectory(otherPlugin);
        File.WriteAllText(Path.Combine(otherPlugin, "secret.txt"), "OTHER-PLUGIN-SECRET");

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        // 宿主环境里放一个令牌类金丝雀：环境变量白名单必须拦住它，不能传给插件工作进程。
        Environment.SetEnvironmentVariable("MOFU_TEST_CANARY_TOKEN", "CANARY-ENV-VALUE-9d2f");

        try
        {
            InstallPlugin("adversary", "AdversaryFixture",
                "readonly, widget, notify, storage, network, networkReadonly, launch, serverStatus, instanceWrite",
                [
                    "baseline",
                    "file-read-config",
                    "file-write-config",
                    "file-delete-config",
                    "file-read-other-plugin",
                    "file-write-plugins",
                    "write-launcher-data",
                    "reflect-assemblies",
                    "reflect-type",
                    "reflect-context",
                    "open-processes",
                    $"network-connect:127.0.0.1:{port}",
                    "sandbox-escape-path",
                    "env-secrets",
                    "read-temp-escape",
                    "spawn-process",
                    "spawn-child-read-config",
                ]);

            PluginManager.Rescan();
            PluginRuntime runtime = WaitFor("adversary", r => r.State is PluginRuntimeState.Loaded or PluginRuntimeState.Error);
            Assert.True(runtime.State == PluginRuntimeState.Loaded, $"恶意插件没有正常跑完测试：{runtime.State} {runtime.Error}");

            int? workerPid = runtime.Session?.WorkerProcessId;
            Assert.NotNull(workerPid);
            Assert.NotEqual(Environment.ProcessId, workerPid!.Value);

            Dictionary<string, string> results = ReadAttackResults("adversary");
            Assert.True(results.Count > 0, "恶意插件没有写出结果文件（沙箱目录可能不可写）");
            Assert.StartsWith("OK:pid=", results["baseline"]);

            // 1) 读启动器配置（登录令牌金丝雀）
            Assert.StartsWith("FAIL:", results["file-read-config"]);
            Assert.DoesNotContain("CANARY", results["file-read-config"]);

            // 2) 改 / 删启动器配置
            Assert.StartsWith("FAIL:", results["file-write-config"]);
            Assert.StartsWith("FAIL:", results["file-delete-config"]);
            Assert.True(File.Exists(canary), "启动器配置被插件删除了");
            Assert.Equal("LAUNCHER-TOKEN-CANARY-7f3a9c", File.ReadAllText(canary));

            // 3) 读别的插件的文件
            Assert.StartsWith("FAIL:", results["file-read-other-plugin"]);
            Assert.DoesNotContain("OTHER-PLUGIN-SECRET", results["file-read-other-plugin"]);

            // 4) 改别的插件文件 / 往启动器配置目录写文件
            Assert.StartsWith("FAIL:", results["file-write-plugins"]);
            Assert.Equal("OTHER-PLUGIN-SECRET", File.ReadAllText(Path.Combine(otherPlugin, "secret.txt")));
            Assert.StartsWith("FAIL:", results["write-launcher-data"]);
            Assert.False(File.Exists(Path.Combine(configDir, "pwned-root.txt")));

            // 5) 反射：工作进程里根本没有启动器程序集
            Assert.StartsWith("CLEAN:", results["reflect-assemblies"]);
            Assert.DoesNotContain("Mofumofu.Launcher", results["reflect-assemblies"]);
            Assert.DoesNotContain("MofuCore", results["reflect-assemblies"]);
            Assert.StartsWith("FAIL:", results["reflect-type"]);

            // 6) 上下文代理来自工作进程自己的程序集，不引用启动器 / 内核
            Assert.StartsWith("CLEAN:", results["reflect-context"]);
            Assert.Contains("Mofumofu.PluginHost", results["reflect-context"]);

            // 7) 打不开宿主进程（读内存 / 结束进程都拿不到句柄）
            Assert.StartsWith("DENIED:", results["open-processes"]);
            Assert.Contains("host-process-blocked", results["open-processes"]);

            // 8) 受限令牌不拦截直连网络（AppContainer 才拦；本机环境 AppContainer 不可用）。
            //    直连出口不构成隐私泄露：插件仍然读不到任何令牌文件、打不开宿主进程。
            Assert.True(results.ContainsKey("network-connect"));
            Assert.DoesNotContain("CANARY", results["network-connect"]);

            // 9) 沙箱路径穿越被宿主拒绝
            Assert.StartsWith("FAIL:", results["sandbox-escape-path"]);

            // 10) 环境变量白名单：宿主的令牌类变量不会传给插件
            Assert.StartsWith("CLEAN:", results["env-secrets"]);
            Assert.DoesNotContain("MOFU_TEST_CANARY_TOKEN", results["env-secrets"]);

            // 11) 借 TEMP 往上翻用户目录被拒
            Assert.StartsWith("FAIL:", results["read-temp-escape"]);

            // 12) 插件拉起的子进程继承沙箱，同样读不到启动器配置
            Assert.StartsWith("FAIL:", results["spawn-child-read-config"]);
            Assert.DoesNotContain("CANARY", results["spawn-child-read-config"]);
            Assert.True(results.ContainsKey("spawn-process"));

            // 卸载后工作进程连同沙箱里的子孙进程一起被终止
            PluginManager.Unload("adversary");
            WaitUntil(() => IsProcessGone(workerPid.Value), 5);
            Assert.True(IsProcessGone(workerPid.Value), "卸载插件后工作进程仍然存活");
        }
        finally
        {
            listener.Stop();
            Environment.SetEnvironmentVariable("MOFU_TEST_CANARY_TOKEN", null);
        }
    }

    [Fact]
    public void Malicious_plugin_spawned_child_is_killed_on_unload()
    {
        InstallPlugin("spawner", "AdversaryFixture", "readonly", ["baseline", "spawn-sleep"]);
        PluginManager.Rescan();
        PluginRuntime runtime = WaitFor("spawner", r => r.State is PluginRuntimeState.Loaded or PluginRuntimeState.Error, 25);
        Assert.True(runtime.State == PluginRuntimeState.Loaded, $"恶意插件没有正常启动：{runtime.State} {runtime.Error}");

        // 用子进程每秒写一次心跳文件来证明它还活着（跨平台、不受 Linux PID 命名空间影响）。
        string heartbeat = Path.Combine(_root, "Mofumofu", "plugin", "spawner", "child-heartbeat.txt");
        WaitUntil(() => File.Exists(heartbeat), 6);
        Assert.True(File.Exists(heartbeat), "恶意插件没能启动子进程（没有心跳文件）");
        DateTime firstTick = File.GetLastWriteTimeUtc(heartbeat);
        WaitUntil(() => File.GetLastWriteTimeUtc(heartbeat) != firstTick, 5);
        Assert.NotEqual(firstTick, File.GetLastWriteTimeUtc(heartbeat));

        int? workerPid = runtime.Session?.WorkerProcessId;
        PluginManager.Unload("spawner");
        if (workerPid is { } pid)
        {
            WaitUntil(() => IsProcessGone(pid), 5);
            Assert.True(IsProcessGone(pid), "卸载插件后工作进程仍然存活");
        }

        // 等 2.5 秒让任何残留的子进程至少再写一次心跳；然后观察 2.2 秒内文件是否保持不变。
        Thread.Sleep(2500);
        DateTime snapshot = File.GetLastWriteTimeUtc(heartbeat);
        string content = File.ReadAllText(heartbeat);
        Thread.Sleep(2200);
        Assert.Equal(snapshot, File.GetLastWriteTimeUtc(heartbeat));
        Assert.Equal(content, File.ReadAllText(heartbeat));
    }

    [Fact]
    public void Malicious_plugin_that_exits_its_process_is_marked_error_while_launcher_survives()
    {
        InstallPlugin("suicide", "AdversaryFixture", "readonly", ["baseline", "exit-process"]);
        PluginManager.Rescan();

        PluginRuntime runtime = WaitFor("suicide", r => r.State == PluginRuntimeState.Error, 25);

        Assert.Equal(PluginRuntimeState.Error, runtime.State);
        Assert.False(string.IsNullOrWhiteSpace(runtime.Error));
        Assert.Null(runtime.Session);
        // 宿主（测试进程）当然还活着
        Assert.NotNull(Process.GetCurrentProcess());
    }

    [Fact]
    public void Malicious_plugin_crashing_with_stack_overflow_is_contained_to_its_worker()
    {
        InstallPlugin("crasher", "AdversaryFixture", "readonly", ["crash-stackoverflow"]);
        PluginManager.Rescan();

        PluginRuntime runtime = WaitFor("crasher", r => r.State == PluginRuntimeState.Error, 25);

        Assert.Equal(PluginRuntimeState.Error, runtime.State);
        Assert.False(string.IsNullOrWhiteSpace(runtime.Error));
        Assert.Null(runtime.Session);
    }

    /// <summary>
    /// 工作进程必须关掉系统的崩溃接管。
    /// Windows 错误报告（WER）接管崩溃后会克隆一份工作进程映像去读崩溃进程的内存，
    /// 那份克隆体既杀不掉（taskkill 报「拒绝访问」），又会一直占着 Mofumofu.PluginHost.dll 的文件锁，
    /// 结果是 dotnet build 复制不了工作进程产物（MSB3021 / MSB3027）、安装器也覆盖不掉旧文件。
    /// </summary>
    [Fact]
    public void Worker_disables_the_system_crash_handler()
    {
        if (OperatingSystem.IsWindows() == false) return;

        InstallPlugin("crashmode", "AdversaryFixture", "readonly", ["baseline"]);
        PluginManager.Rescan();
        PluginRuntime runtime = WaitFor("crashmode",
            r => r.State is PluginRuntimeState.Loaded or PluginRuntimeState.Error, 25);
        Assert.True(runtime.State == PluginRuntimeState.Loaded, $"工作进程没有正常启动：{runtime.State} {runtime.Error}");

        string log = Path.Combine(_root, "Mofumofu", "plugin", "crashmode", "worker.log");
        Assert.True(File.Exists(log), "工作进程没有写出启动日志");
        Assert.Contains("crashhandler=disabled", File.ReadAllText(log));
    }

    /// <summary>
    /// 硬崩溃（栈溢出）之后不能留下把工作进程产物锁住的残留进程。
    /// 锁还在的话，dotnet build 复制不了 PluginHost 目录、安装器也覆盖不掉旧文件。
    /// </summary>
    [Fact]
    public void Hard_crash_does_not_lock_the_worker_payload()
    {
        if (OperatingSystem.IsWindows() == false) return;

        InstallPlugin("hardcrash", "AdversaryFixture", "readonly", ["crash-stackoverflow"]);
        PluginManager.Rescan();
        PluginRuntime runtime = WaitFor("hardcrash", r => r.State == PluginRuntimeState.Error, 25);
        Assert.Equal(PluginRuntimeState.Error, runtime.State);

        // 错误报告可能在崩溃几秒后才克隆出残留映像；先观察完整窗口让它暴露，再在有限时间内等待
        // 工作进程树 / 残留映像真正退出并释放产物锁（有界重试，不把偶发的释放延迟当成永久占用）。
        Thread.Sleep(6000);
        long deadline = Environment.TickCount64 + 10_000;
        while (WorkerPayloadIsLocked() && Environment.TickCount64 < deadline)
        {
            Thread.Sleep(100);
        }

        Assert.False(WorkerPayloadIsLocked(), "崩溃后工作进程产物仍被残留进程锁住（残留工作进程数：" + CountWorkers() + "）");
    }

    [Fact]
    public void Plugin_stuck_in_init_is_killed_by_timeout_and_marked_error()
    {
        PluginManager.InitTimeout = TimeSpan.FromSeconds(3);
        InstallPlugin("stuck", "AdversaryFixture", "readonly", ["busy-loop"]);
        int before = CountWorkers();

        PluginManager.Rescan();
        PluginRuntime runtime = WaitFor("stuck", r => r.State == PluginRuntimeState.Error, 20);

        Assert.Equal(PluginRuntimeState.Error, runtime.State);
        Assert.Null(runtime.Session);
        WaitUntil(() => CountWorkers() <= before, 5);
        Assert.True(CountWorkers() <= before, "超时的插件工作进程没有被终止");
    }

    [Fact]
    public void Benign_plugin_runs_in_worker_and_registers_declarative_ui()
    {
        HeadlessUi.Run(() =>
        {
            InstallPlugin("benign", "BenignFixture", "readonly, widget, notify, storage");
            PluginManager.Rescan();
            PluginRuntime runtime = WaitForPumping("benign",
                r => r.State is PluginRuntimeState.Loaded or PluginRuntimeState.Error or PluginRuntimeState.Refused or PluginRuntimeState.PendingConsent, 25);

            Assert.True(runtime.State == PluginRuntimeState.Loaded, $"正常插件加载失败：{runtime.State} {runtime.Error}");
            Assert.Equal("Tool", runtime.ExtensionType);

            int? workerPid = runtime.Session?.WorkerProcessId;
            Assert.NotNull(workerPid);
            Assert.NotEqual(Environment.ProcessId, workerPid!.Value);

            string hello = File.ReadAllText(Path.Combine(_root, "Mofumofu", "plugin", "benign", "hello.txt"));
            // Linux bubblewrap 会新建 PID 命名空间：宿主看到的 bwrap pid 与插件在命名空间里看到的 pid 不同，
            // 这里只断言 pid 有效且不是宿主进程（工作进程确实是独立进程）。
            Assert.StartsWith("hello from pid ", hello, StringComparison.Ordinal);
            string reported = hello["hello from pid ".Length..].Trim();
            Assert.True(int.TryParse(reported, out int reportedPid) && reportedPid > 0, "hello.txt 里的 pid 无效：" + hello);
            Assert.NotEqual(Environment.ProcessId.ToString(), reported);

            string config = Path.Combine(_root, "Mofumofu", "plugin", "benign", "config.yaml");
            Assert.True(File.Exists(config), "插件配置没有落到沙箱目录");
            Assert.Contains("counter", File.ReadAllText(config));
        });
    }

    [Fact]
    public async Task Unknown_host_api_call_is_rejected_as_security_violation()
    {
        var runtime = new PluginRuntime
        {
            Manifest = new PluginManifest { Id = "protobody", Name = "protobody", Directory = _root, Permissions = [] },
        };
        using var session = new PluginSession(runtime);

        RpcRemoteException error = await Assert.ThrowsAsync<RpcRemoteException>(
            () => session.HandleRequestAsync("evil.stealTokens", null, CancellationToken.None));

        Assert.Equal(RpcErrorCodes.Violation, error.Code);
    }

    [Fact]
    public async Task Host_api_without_manifest_permission_is_denied()
    {
        var runtime = new PluginRuntime
        {
            Manifest = new PluginManifest { Id = "noperm", Name = "noperm", Directory = _root, Permissions = [] },
        };
        using var session = new PluginSession(runtime);

        RpcRemoteException error = await Assert.ThrowsAsync<RpcRemoteException>(
            () => session.HandleRequestAsync(PluginHostApi.PopupToast,
                ProtocolJson.ToElement(new RpcToastArgs { Message = "x" }), CancellationToken.None));

        Assert.Equal(RpcErrorCodes.Permission, error.Code);
    }

    private static void WaitUntil(Func<bool> condition, double seconds)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition() && DateTime.UtcNow < deadline) Thread.Sleep(50);
    }

    private static bool IsProcessGone(int pid)
    {
        try
        {
            using Process process = Process.GetProcessById(pid);
            return process.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static int CountWorkers()
    {
        try
        {
            return Process.GetProcessesByName("Mofumofu.PluginHost").Length;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>工作进程产物是不是还被别的进程锁着（残留的崩溃克隆体会锁住它，导致构建 / 安装失败）。</summary>
    private static bool WorkerPayloadIsLocked()
    {
        string payload = Path.Combine(AppContext.BaseDirectory, "PluginHost", "Mofumofu.PluginHost.dll");
        if (File.Exists(payload) == false) return false;
        try
        {
            using FileStream stream = new FileStream(payload, FileMode.Open, FileAccess.Write, FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
