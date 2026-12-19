using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using MofuCore.Config;
using Mofumofu.Launcher.Services.Agent;
using Mofumofu.Launcher.Services.Plugins;
using Mofumofu.Launcher.Views.Widgets;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 「能编译、能正常使用」回归：官方示例插件用仓库里的真实 plugin.yaml 安装后要能跑起来，
/// 跨平台工作进程启动路径要能清理环境变量，工作进程目录探测要按平台识别扁平发布产物。
/// </summary>
[Collection("AgentSettings")]
public sealed class PluginUsageTests : IDisposable
{
    private readonly string _root;
    private readonly string _oldDataRoot;
    private readonly bool _oldSuppress;
    private readonly List<PluginStateEntry> _oldPluginStates;
    private readonly TimeSpan _oldInitTimeout;
    private readonly bool _oldProtectProfile;
    private readonly List<string> _installed = [];

    public PluginUsageTests()
    {
        _oldDataRoot = YamlRead.DataRoot;
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "plugin-usage-" + Guid.NewGuid().ToString("N"));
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
        try { PluginManager.ResetForTests(); } catch { }
        PluginManager.InitTimeout = _oldInitTimeout;
        if (OperatingSystem.IsWindows())
        {
            SandboxedPluginProcess.ProtectUserProfileDirectories = _oldProtectProfile;
        }
        PluginProcessSandbox.ForcePortableWorkerForTests = false;
        PluginProcessSandbox.AllowProcessOnlyIsolationForTests = false;
        LocalSettings.Current.PluginStates = _oldPluginStates;
        LocalSettings.SuppressPersistence = _oldSuppress;
        YamlRead.DataRoot = _oldDataRoot;
        AgentSecretProtector.ResetKey();
        AgentSecretProtector.OverrideKeyDirectories(null);
        AgentSecretProtector.ResetFlags();
        Environment.SetEnvironmentVariable("MOFU_TEST_CANARY_TOKEN", null);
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

    private string InstallPluginFromDirectory(string id, string sourceDirectory, string dllName)
    {
        string dir = Path.Combine(_root, "Mofumofu", "plugins", id);
        Directory.CreateDirectory(dir);
        string dll = Path.Combine(sourceDirectory, dllName);
        Assert.True(File.Exists(dll), "缺少测试插件：目标没有编译或没有被复制到测试输出 " + dll);
        File.Copy(dll, Path.Combine(dir, "extension.dll"), overwrite: true);
        foreach (string extra in new[] { "plugin.yaml", "description.md" })
        {
            string path = Path.Combine(sourceDirectory, extra);
            if (File.Exists(path)) File.Copy(path, Path.Combine(dir, extra), overwrite: true);
        }
        PluginManifest? manifest = PluginManifest.TryLoad(dir);
        Assert.NotNull(manifest);
        string hash = PluginConsent.ComputeDllHash(manifest!) ?? "missing";
        PluginConsent.Grant(manifest!, hash);
        _installed.Add(id);
        return dir;
    }

    private string InstallAdversary(string id, params string[] attacks)
    {
        string dir = Path.Combine(_root, "Mofumofu", "plugins", id);
        Directory.CreateDirectory(dir);
        string dll = Path.Combine(AppContext.BaseDirectory, "TestPlugins", "AdversaryFixture.dll");
        Assert.True(File.Exists(dll), "缺少测试夹具：" + dll);
        File.Copy(dll, Path.Combine(dir, "extension.dll"), overwrite: true);
        File.WriteAllText(Path.Combine(dir, "plugin.yaml"),
            $"id: {id}\nname: {id}\nversion: 1.0.0\nauthor: test\ndescription: test\napiVersion: 2.0.0\npermissions: readonly\n");
        File.WriteAllText(Path.Combine(dir, "attack.txt"), string.Join("\n", attacks));
        File.WriteAllText(Path.Combine(dir, "target-pid.txt"), Environment.ProcessId.ToString());
        PluginManifest? manifest = PluginManifest.TryLoad(dir);
        Assert.NotNull(manifest);
        string hash = PluginConsent.ComputeDllHash(manifest!) ?? "missing";
        PluginConsent.Grant(manifest!, hash);
        _installed.Add(id);
        return dir;
    }

    [Fact]
    public void Official_sample_plugin_compiles_and_runs_normally()
    {
        string sampleDir = Path.Combine(AppContext.BaseDirectory, "TestPlugins", "MofuPulse");
        Assert.True(File.Exists(Path.Combine(sampleDir, "Mofumofu.Extension.MofuPulse.dll")), "示例插件没有编译完成");
        string dir = InstallPluginFromDirectory("MofuPulse", sampleDir, "Mofumofu.Extension.MofuPulse.dll");

        PluginManifest manifest = PluginManifest.TryLoad(dir)!;
        Assert.Equal("2.0.0", manifest.ApiVersion);

        PluginManager.Rescan();
        PluginRuntime runtime = WaitFor("MofuPulse",
            r => r.State is PluginRuntimeState.Loaded or PluginRuntimeState.Error or PluginRuntimeState.Refused or PluginRuntimeState.PendingConsent, 25);

        Assert.True(runtime.State == PluginRuntimeState.Loaded, $"官方示例插件加载失败：{runtime.State} {runtime.Error}");
        Assert.Equal("General", runtime.ExtensionType);
        int? workerPid = runtime.Session?.WorkerProcessId;
        Assert.NotNull(workerPid);
        Assert.NotEqual(Environment.ProcessId, workerPid!.Value);

        // 示例插件写了自己的沙箱配置（context.Config）并注册了响应式小组件（context.Widget）。
        string config = Path.Combine(_root, "Mofumofu", "plugin", "MofuPulse", "config.yaml");
        Assert.True(File.Exists(config), "示例插件没有把配置写进自己的沙箱目录");
        Assert.Contains("greeting", File.ReadAllText(config), StringComparison.Ordinal);
        Assert.Contains(WidgetRegistry.DynamicIds, id => string.Equals(id, "MofuPulse.panel", StringComparison.OrdinalIgnoreCase));

        PluginManager.Unload("MofuPulse");
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (IsProcessAlive(workerPid.Value) && DateTime.UtcNow < deadline) Thread.Sleep(50);
        Assert.False(IsProcessAlive(workerPid.Value), "卸载示例插件后工作进程仍然存活");
    }

    [Fact]
    public void Portable_worker_path_runs_plugin_and_sanitizes_environment()
    {
        if (OperatingSystem.IsWindows() == false) return; // 非 Windows 的正常路径本身就是 Portable，由隔离测试覆盖

        Environment.SetEnvironmentVariable("MOFU_TEST_CANARY_TOKEN", "CANARY-ENV-VALUE-9d2f");
        PluginProcessSandbox.ForcePortableWorkerForTests = true;
        PluginProcessSandbox.AllowProcessOnlyIsolationForTests = true;
        try
        {
            InstallAdversary("portable", "baseline", "env-secrets");
            PluginManager.Rescan();
            PluginRuntime runtime = WaitFor("portable", r => r.State is PluginRuntimeState.Loaded or PluginRuntimeState.Error, 25);
            Assert.True(runtime.State == PluginRuntimeState.Loaded, $"Portable 启动路径加载失败：{runtime.State} {runtime.Error}");
            Assert.NotEqual(Environment.ProcessId, runtime.Session?.WorkerProcessId);

            string resultFile = Path.Combine(_root, "Mofumofu", "plugin", "portable", "attack-result.txt");
            Assert.True(File.Exists(resultFile), "Portable 工作进程没有写出结果文件");
            // 直接按完整文本断言，避免复用主隔离测试的解析器。
            string text = File.ReadAllText(resultFile);
            Assert.Contains("baseline => OK:pid=", text, StringComparison.Ordinal);
            Assert.Contains("env-secrets => CLEAN:", text, StringComparison.Ordinal);
            Assert.DoesNotContain("MOFU_TEST_CANARY_TOKEN", text, StringComparison.Ordinal);
            PluginManager.Unload("portable");
        }
        finally
        {
            PluginProcessSandbox.ForcePortableWorkerForTests = false;
            PluginProcessSandbox.AllowProcessOnlyIsolationForTests = false;
            Environment.SetEnvironmentVariable("MOFU_TEST_CANARY_TOKEN", null);
        }
    }

    [Fact]
    public void Environment_whitelist_blocks_token_variables()
    {
        Assert.False(WorkerEnvironmentPolicy.IsAllowedWindowsVariable("MOFU_TEST_CANARY_TOKEN"));
        Assert.False(WorkerEnvironmentPolicy.IsAllowedWindowsVariable("GITHUB_TOKEN"));
        Assert.False(WorkerEnvironmentPolicy.IsAllowedWindowsVariable("AWS_SECRET_ACCESS_KEY"));
        Assert.False(WorkerEnvironmentPolicy.IsAllowedWindowsVariable("CURSEFORGE_API_KEY"));
        Assert.True(WorkerEnvironmentPolicy.IsAllowedWindowsVariable("SystemRoot"));

        string? previous = Environment.GetEnvironmentVariable("MOFU_TEST_CANARY_TOKEN");
        Environment.SetEnvironmentVariable("MOFU_TEST_CANARY_TOKEN", "canary");
        try
        {
            var info = new ProcessStartInfo();
            WorkerEnvironmentPolicy.ApplySafeEnvironment(info, "/sandbox/x", "/sandbox/x/temp");
            Assert.False(info.Environment.ContainsKey("MOFU_TEST_CANARY_TOKEN"));
            Assert.Equal("/sandbox/x", info.Environment["HOME"]);
            Assert.Equal("/sandbox/x/temp", info.Environment["TMPDIR"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MOFU_TEST_CANARY_TOKEN", previous);
        }
    }

    [Fact]
    public void Worker_directory_detection_matches_current_platform_layout()
    {
        string dir = Path.Combine(_root, "layout");
        Directory.CreateDirectory(dir);
        Assert.False(PluginProcessSandbox.WorkerExists(dir));

        File.WriteAllText(Path.Combine(dir, "Mofumofu.PluginHost.dll"), string.Empty);
        Assert.True(PluginProcessSandbox.WorkerExists(dir));

        if (OperatingSystem.IsWindows() == false)
        {
            // Unix 上跨平台发布残留的 .exe 不能被当成可用工作进程。
            Directory.Delete(dir, recursive: true);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "Mofumofu.PluginHost.exe"), string.Empty);
            Assert.False(PluginProcessSandbox.WorkerExists(dir));
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using Process process = Process.GetProcessById(pid);
            return process.HasExited == false;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch
        {
            return false;
        }
    }
}
