using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using Avalonia.Threading;
using MofuCore.Config;
using Mofumofu.ExtensionAPI;
using Mofumofu.Launcher.Services.Agent;
using Mofumofu.Launcher.Services.Plugins;
using Mofumofu.PluginProtocol;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 第二轮审计回归：宿主经通知通道发来的按钮回调在插件工作进程里同步调用宿主 API（例如
/// BenignFixture 的「点我」→ UI.Popup.Toast）时，RPC 读取循环不能被回调阻塞，否则插件
/// 读不到 Toast 的回包、宿主也读不到后续 ui.build 的响应，双方永久互等。
/// </summary>
[Collection("AgentSettings")]
[Trait("Category", "PluginIntegration")]
public sealed class Round2PluginCallbackTests : IDisposable
{
    private readonly string _root;
    private readonly string _oldDataRoot;
    private readonly bool _oldSuppress;
    private readonly List<PluginStateEntry> _oldPluginStates;
    private readonly TimeSpan _oldInitTimeout;
    private readonly bool _oldProtectProfile;
    private readonly List<string> _installed = [];

    public Round2PluginCallbackTests()
    {
        _oldDataRoot = YamlRead.DataRoot;
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "round2-plugin-callback-" + Guid.NewGuid().ToString("N"));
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

    private void InstallBenign(string id, string permissions)
    {
        string dir = Path.Combine(_root, "Mofumofu", "plugins", id);
        Directory.CreateDirectory(dir);
        string source = Path.Combine(AppContext.BaseDirectory, "TestPlugins", "BenignFixture.dll");
        Assert.True(File.Exists(source), "缺少测试夹具：" + source);
        File.Copy(source, Path.Combine(dir, "extension.dll"), overwrite: true);
        File.WriteAllText(Path.Combine(dir, "plugin.yaml"),
            $"id: {id}\nname: {id}\nversion: 1.0.0\nauthor: test\ndescription: test\napiVersion: 1.0.0\npermissions: {permissions}\n");
        PluginManifest? manifest = PluginManifest.TryLoad(dir);
        Assert.NotNull(manifest);
        string hash = PluginConsent.ComputeDllHash(manifest!) ?? "missing";
        PluginConsent.Grant(manifest!, hash);
        _installed.Add(id);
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

    [Fact]
    public void Button_callback_can_call_host_api_without_deadlocking_worker_read_loop()
    {
        HeadlessUi.Run(() =>
        {
            InstallBenign("benign", "readonly, widget, notify, storage");
            PluginManager.Rescan();
            PluginRuntime runtime = WaitForPumping("benign",
                r => r.State is PluginRuntimeState.Loaded or PluginRuntimeState.Error or PluginRuntimeState.Refused or PluginRuntimeState.PendingConsent, 25);
            Assert.True(runtime.State == PluginRuntimeState.Loaded, $"正常插件加载失败：{runtime.State} {runtime.Error}");
            PluginSession session = runtime.Session!;

            // 找到页面工厂产出的「点我」按钮（带回调标识）。
            RpcUiBuildArgs? pageArgs = null;
            string? callbackId = null;
            for (int i = 1; i <= 8 && callbackId is null; i++)
            {
                var args = new RpcUiBuildArgs { Kind = "page", Handle = "h" + i };
                RpcUiBuildResult result = session.BuildUiAsync(args).GetAwaiter().GetResult();
                UiNode? button = result.Node is null ? null : FindButton(result.Node, "点我");
                if (button?.Callback is { Length: > 0 } id)
                {
                    callbackId = id;
                    pageArgs = args;
                }
            }
            Assert.NotNull(callbackId);
            Assert.NotNull(pageArgs);

            // 模拟宿主渲染器点击按钮：SendCallback 与真实 UI 走同一条 FireNotify → callback.invoke 通知路径。
            MethodInfo? sendCallback = typeof(PluginSession).GetMethod("SendCallback", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(sendCallback);
            sendCallback!.Invoke(session, new object?[] { callbackId, null, null });

            // 给工作进程足够时间读到通知并进入回调（旧实现此时读取循环会卡死在 Popup.Toast 的同步等待上）。
            Thread.Sleep(300);

            var stopwatch = Stopwatch.StartNew();
            // 旧实现：ui.build 请求再也无人读取，BuildUiAsync 10 秒超时返回 Error；新实现应立即重建成功。
            RpcUiBuildResult rebuilt = session.BuildUiAsync(pageArgs!).GetAwaiter().GetResult();
            stopwatch.Stop();
            Dispatcher.UIThread.RunJobs();

            Assert.True(rebuilt.Error is null, "回调里同步调用宿主 API 后工作进程失去响应：" + rebuilt.Error);
            Assert.NotNull(rebuilt.Node);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), "回调之后重建界面耗时过长：" + stopwatch.Elapsed);

            // 再点一次，确认通知泵持续可用且顺序处理。
            sendCallback.Invoke(session, new object?[] { callbackId, null, null });
            Thread.Sleep(200);
            RpcUiBuildResult second = session.BuildUiAsync(pageArgs!).GetAwaiter().GetResult();
            Dispatcher.UIThread.RunJobs();
            Assert.True(second.Error is null, "第二次回调之后工作进程失去响应：" + second.Error);
            Assert.NotNull(second.Node);
        });
    }

    private static UiNode? FindButton(UiNode root, string text)
    {
        var stack = new Stack<UiNode>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            UiNode node = stack.Pop();
            if (node.Type == UiNodeTypes.Button && node.Text == text && !string.IsNullOrEmpty(node.Callback)) return node;
            if (node.Children is null) continue;
            foreach (UiNode child in node.Children)
            {
                if (child is not null) stack.Push(child);
            }
        }
        return null;
    }
}
