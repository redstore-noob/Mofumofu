using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform;
using Mofumofu.Launcher.Web;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 第三轮 shell 审计：WebView2 脚本队列线程亲和、本地资源路径解析与前端 skin 页面回归。
/// </summary>
public sealed class Round3ShellWebTests
{
    // ---------- WebView2 脚本泵 ----------

    private sealed class RecordingSyncContext : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback Callback, object? State)> _queue = new();

        public override void Post(SendOrPostCallback d, object? state)
        {
            lock (_queue) _queue.Enqueue((d, state));
        }

        public override void Send(SendOrPostCallback d, object? state) => d(state);

        public void Drain()
        {
            while (true)
            {
                (SendOrPostCallback Callback, object? State) item;
                lock (_queue)
                {
                    if (_queue.Count == 0) return;
                    item = _queue.Dequeue();
                }

                item.Callback(item.State);
            }
        }
    }

    [Fact]
    public void Queued_scripts_continue_on_the_captured_ui_context()
    {
        var context = new RecordingSyncContext();
        SynchronizationContext? previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            var firstCompletion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var seenContexts = new List<SynchronizationContext?>();
            int calls = 0;
            var pump = new WebScriptPump(
                canRun: () => true,
                execute: _ =>
                {
                    calls++;
                    seenContexts.Add(SynchronizationContext.Current);
                    return calls == 1 ? firstCompletion.Task : Task.CompletedTask;
                });

            pump.Enqueue("first");
            pump.Enqueue("second");
            Assert.Equal(1, calls);

            // 模拟 WebView2 在别的线程上完成异步脚本回调：续体必须回到捕获的 UI 上下文。
            Task.Run(() => firstCompletion.SetResult("ok")).Wait(TimeSpan.FromSeconds(5));
            for (int i = 0; i < 200 && calls < 2; i++)
            {
                context.Drain();
                if (calls >= 2) break;
                Thread.Sleep(5);
            }

            Assert.Equal(2, calls);
            Assert.Same(context, seenContexts[0]);
            Assert.Same(context, seenContexts[1]);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Fact]
    public void Script_pump_runs_scripts_in_fifo_order_and_drops_them_when_disabled()
    {
        var executed = new List<string>();
        bool enabled = true;
        var pump = new WebScriptPump(() => enabled, script =>
        {
            executed.Add(script);
            return Task.CompletedTask;
        });

        pump.Enqueue("a");
        pump.Enqueue("b");
        Assert.Equal(new[] { "a", "b" }, executed);

        enabled = false;
        pump.Enqueue("c");
        Assert.Equal(new[] { "a", "b" }, executed);

        pump.Clear();
        enabled = true;
        pump.Drain();
        Assert.Equal(new[] { "a", "b" }, executed);
    }

    // ---------- WebViewAssets 请求解析 ----------

    private static Uri RequestUri(string relativePathAndQuery) =>
        new("https://" + WebViewAssets.VirtualHost + "/" + relativePathAndQuery.TrimStart('/'));

    private static string ReadEmbeddedAsset(string relative)
    {
        using var stream = AssetLoader.Open(new Uri("avares://Mofumofu.Launcher/WebAssets/" + relative));
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    [Fact]
    public void Rejected_local_requests_get_an_error_response_instead_of_falling_through_to_the_network()
    {
        // 目录穿越（URL 编码后的 ..）必须被明确拒绝，而不是不设响应让 WebView2 继续发网络请求。
        WebViewAssets.WebAssetResponse? traversal =
            WebViewAssets.ResolveResponse("https://mofumofu.local/%2e%2e/secret.txt", root: null);
        Assert.NotNull(traversal);
        Assert.Equal(403, traversal!.StatusCode);

        WebViewAssets.WebAssetResponse? backslash =
            WebViewAssets.ResolveResponse("https://mofumofu.local/skin/..%5c..%5csecret.txt", root: null);
        Assert.NotNull(backslash);
        Assert.Equal(403, backslash!.StatusCode);

        WebViewAssets.WebAssetResponse? encodedSlash =
            WebViewAssets.ResolveResponse("https://mofumofu.local/skin/%2f..%2fsecret.txt", root: null);
        Assert.NotNull(encodedSlash);
        Assert.Equal(403, encodedSlash!.StatusCode);

        // 非白名单主机 / 协议同样不能透传给网络。
        WebViewAssets.WebAssetResponse? foreign =
            WebViewAssets.ResolveResponse("https://example.com/skin/index.html", root: null);
        Assert.NotNull(foreign);
        Assert.Equal(403, foreign!.StatusCode);

        WebViewAssets.WebAssetResponse? http =
            WebViewAssets.ResolveResponse("http://mofumofu.local/skin/index.html", root: null);
        Assert.NotNull(http);
        Assert.Equal(403, http!.StatusCode);
    }

    [Fact]
    public void Malformed_or_nul_request_path_is_rejected_without_throwing()
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "r3-web-nul-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            WebAssetResponseProbe(result => Assert.Equal(403, result.StatusCode), "https://mofumofu.local/%00", dir);
            WebAssetResponseProbe(result => Assert.Equal(403, result.StatusCode), "https://mofumofu.local/skin/%00.html", dir);
            WebAssetResponseProbe(result => Assert.Equal(403, result.StatusCode), "https://mofumofu.local/C:/Windows/win.ini", dir);
            WebAssetResponseProbe(result => Assert.Equal(403, result.StatusCode), "https://mofumofu.local/c:/Windows/win.ini", dir);
            WebAssetResponseProbe(result => Assert.Equal(403, result.StatusCode), "https://mofumofu.local/C:%5cWindows%5cwin.ini", dir);
            WebAssetResponseProbe(result => Assert.Equal(403, result.StatusCode), "https://mofumofu.local/%43%3a/Windows/win.ini", dir);
        }
        finally
        {
            TryDeleteDirectory(dir);
        }
    }

    private static void WebAssetResponseProbe(Action<WebViewAssets.WebAssetResponse> assert, string uri, string root)
    {
        WebViewAssets.WebAssetResponse? response = null;
        Exception? error = Record.Exception(() => response = WebViewAssets.ResolveResponse(uri, root));
        Assert.Null(error);
        Assert.NotNull(response);
        assert(response!);
    }

    [Fact]
    public void Rooted_paths_cannot_escape_the_web_assets_directory()
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "r3-web-root-" + Guid.NewGuid().ToString("N"));
        string root = Directory.CreateDirectory(Path.Combine(dir, "WebAssets")).FullName;
        string secret = Path.Combine(dir, "secret.txt");
        try
        {
            File.WriteAllText(Path.Combine(root, "ok.txt"), "hello");
            File.WriteAllText(secret, "outside");

            WebViewAssets.WebAssetResponse? inside = WebViewAssets.ResolveResponse(
                "https://mofumofu.local/ok.txt", root);
            Assert.NotNull(inside);
            Assert.Equal(200, inside!.StatusCode);
            Assert.Equal("hello", Encoding.UTF8.GetString(inside.Body!));

            foreach (string escaped in new[]
                     {
                         "https://mofumofu.local/skin/..%5csecret.txt",
                         "https://mofumofu.local/%2e%2e%5csecret.txt",
                         "https://mofumofu.local/skin/%2f..%2fsecret.txt",
                     })
            {
                WebViewAssets.WebAssetResponse? blocked = WebViewAssets.ResolveResponse(escaped, root);
                Assert.NotNull(blocked);
                Assert.Equal(403, blocked!.StatusCode);
                Assert.Null(blocked.Body);
            }
        }
        finally
        {
            TryDelete(secret);
            TryDelete(Path.Combine(root, "ok.txt"));
            TryDeleteDirectory(root);
            TryDeleteDirectory(dir);
        }
    }

    [Fact]
    public void Locked_disk_asset_returns_an_error_response_instead_of_throwing()
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "r3-web-locked-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, "locked.txt");
        try
        {
            File.WriteAllText(file, "locked");
            using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                WebViewAssets.WebAssetResponse? response = null;
                Exception? error = Record.Exception(
                    () => response = WebViewAssets.ResolveResponse("https://mofumofu.local/locked.txt", dir));
                Assert.Null(error);
                Assert.NotNull(response);
                Assert.Equal(404, response!.StatusCode);
            }
        }
        finally
        {
            TryDelete(file);
            TryDeleteDirectory(dir);
        }
    }

    [Fact]
    public void Embedded_web_assets_are_served_with_expected_content_types()
    {
        WebViewAssets.WebAssetResponse? index = WebViewAssets.ResolveResponse(
            RequestUri("/skin/index.html").AbsoluteUri, root: null);
        Assert.NotNull(index);
        Assert.Equal(200, index!.StatusCode);
        Assert.StartsWith("text/html", index.ContentType);
        Assert.Contains("skin", Encoding.UTF8.GetString(index.Body!));

        WebViewAssets.WebAssetResponse? script = WebViewAssets.ResolveResponse(
            RequestUri("/skin/app.js").AbsoluteUri, root: null);
        Assert.NotNull(script);
        Assert.Equal(200, script!.StatusCode);
        Assert.StartsWith("text/javascript", script.ContentType);

        WebViewAssets.WebAssetResponse? missing = WebViewAssets.ResolveResponse(
            RequestUri("/skin/does-not-exist.js").AbsoluteUri, root: null);
        Assert.NotNull(missing);
        Assert.Equal(404, missing!.StatusCode);
        Assert.Null(missing.Body);

        // 根路径默认落到 index.html；但 WebAssets 根目录没有 index.html，应返回 404 而不是抛异常。
        WebViewAssets.WebAssetResponse? rootPath = WebViewAssets.ResolveResponse(
            "https://mofumofu.local/", root: null);
        Assert.NotNull(rootPath);
    }

    // ---------- skin 前端资产 ----------

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { Directory.Delete(path, recursive: false); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string? FindNode()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("node", "--version")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (process is null) return null;
            process.WaitForExit(5000);
            return process.ExitCode == 0 ? "node" : null;
        }
        catch
        {
            return null;
        }
    }

    private static (int ExitCode, string Output) CheckJavaScript(string source)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "r3-js-" + Guid.NewGuid().ToString("N") + ".js");
        try
        {
            File.WriteAllText(path, source, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            using var process = Process.Start(new ProcessStartInfo("node", "--check \"" + path + "\"")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            })!;
            string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
            process.WaitForExit(10000);
            return (process.ExitCode, output);
        }
        finally
        {
            TryDelete(path);
        }
    }

    [Fact]
    public void Skin_page_inline_scripts_are_syntactically_valid()
    {
        string? node = FindNode();
        if (node is null) return; // 没有 Node 的环境不阻塞其它断言

        string html = ReadEmbeddedAsset("skin/index.html");
        MatchCollection scripts = Regex.Matches(
            html, @"<script(?![^>]*\bsrc=)[^>]*>(.*?)</script>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        Assert.NotEmpty(scripts);

        int index = 0;
        foreach (Match match in scripts)
        {
            index++;
            (int exitCode, string output) = CheckJavaScript(match.Groups[1].Value);
            Assert.True(exitCode == 0, $"index.html 第 {index} 段内联脚本语法错误：{output}");
        }
    }

    [Fact]
    public void Skin_bundle_is_syntactically_valid()
    {
        if (FindNode() is null) return;
        string appJs = ReadEmbeddedAsset("skin/app.js");
        (int exitCode, string output) = CheckJavaScript(appJs);
        Assert.True(exitCode == 0, "skin/app.js 语法错误：" + output);
    }

    [Fact]
    public void Skin_editor_cape_checkbox_updates_the_cape_visibility_state()
    {
        string appJs = ReadEmbeddedAsset("skin/app.js");
        // Mn() 读取的是 Ie.cape；只传 capeVisible 会让勾选「显示披风」完全无效。
        Assert.DoesNotContain("Mn({capeVisible:", appJs);
        Assert.Contains("Cr.addEventListener(\"change\",()=>Mn({cape:Cr.checked}))", appJs);
    }

    [Fact]
    public void Editor_channel_applies_cape_visibility_to_the_model()
    {
        string appJs = ReadEmbeddedAsset("skin/app.js");
        int start = appJs.IndexOf("if(i===\"editor\")", StringComparison.Ordinal);
        Assert.True(start >= 0, "未找到 editor 通道处理分支");
        int end = appJs.IndexOf("if(i===\"skin/parts\")", start, StringComparison.Ordinal);
        Assert.True(end > start, "未找到 skin/parts 分支边界");
        string branch = appJs.Substring(start, end - start);
        Assert.Contains("Mn({cape:t.capeVisible})", branch);
    }

    [Fact]
    public void Imported_texture_is_persisted_before_switching_model()
    {
        string appJs = ReadEmbeddedAsset("skin/app.js");
        int start = appJs.IndexOf("function Qc(i){", StringComparison.Ordinal);
        Assert.True(start >= 0, "未找到 Qc");
        int end = appJs.IndexOf("function Qn(", start, StringComparison.Ordinal);
        Assert.True(end > start, "未找到 Qn 边界");
        string qc = appJs.Substring(start, end - start);

        // 导入后必须把编辑画布写回 Ie.texture（Qn()），否则切换模型时 Mn() 会用旧贴图覆盖刚导入的皮肤。
        Assert.DoesNotContain("Qn(!1)", qc);
        Assert.Contains("Qn()", qc);
        // 64x32 旧格式皮肤不能被拉伸成 64x64。
        Assert.DoesNotContain("Kt.drawImage(e,0,0,64,64)", qc);
        Assert.Contains("Kt.drawImage(e,0,0,64,Math.min(64,e.naturalHeight||64))", qc);
    }
}
