using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform;
using Microsoft.Web.WebView2.Core;

namespace Mofumofu.Launcher.Web;

public static class WebViewAssets
{
    public const string VirtualHost = "mofumofu.local";

    public static string? Root =>
        Directory.Exists(Path.Combine(AppContext.BaseDirectory, "WebAssets"))
            ? Path.Combine(AppContext.BaseDirectory, "WebAssets")
            : null;

    public static string Url(string relativePath) =>
        $"https://{VirtualHost}/{relativePath.TrimStart('/')}";

    public static async Task<CoreWebView2Environment> CreateEnvironmentAsync()
    {
        var userDataFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Mofumofu.Launcher",
            "WebView2");
        Directory.CreateDirectory(userDataFolder);

        // 本机可能有全局 WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS（例如统一 9223 调试端口），
        // 这里只在自身进程内摘掉端口，避免和别的 WebView2 应用抢端口。
        var inherited = Environment.GetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS");
        if (!string.IsNullOrWhiteSpace(inherited))
        {
            var cleaned = System.Text.RegularExpressions.Regex.Replace(
                inherited, @"--remote-debugging-port=(\d+|0)", " ").Trim();
            Environment.SetEnvironmentVariable(
                "WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS", cleaned, EnvironmentVariableTarget.Process);
        }

        var arguments = "--disable-features=CalculateNativeWinOcclusion";
#if DEBUG
        // 调试端口只在开发构建里启用，且必须校验为 1..65535 的纯数字，
        // 避免把不受信环境变量原样拼进浏览器参数（可能注入其它开关）。
        var debugPort = Environment.GetEnvironmentVariable("MOFU_WEBVIEW_DEBUG_PORT");
        if (int.TryParse(debugPort, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int port)
            && port is > 0 and <= 65535)
        {
            arguments += $" --remote-debugging-port={port}";
        }
#endif

        var options = new CoreWebView2EnvironmentOptions { AdditionalBrowserArguments = arguments };
        return await CoreWebView2Environment.CreateAsync(null, userDataFolder, options);
    }

    public static void ConfigureCore(CoreWebView2 core, string previewName)
    {
        var settings = core.Settings;
        settings.IsStatusBarEnabled = false;
        settings.AreDefaultContextMenusEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = true;
        settings.IsGeneralAutofillEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.IsWebMessageEnabled = true;
#if DEBUG
        settings.AreDevToolsEnabled = true;
#else
        settings.AreDevToolsEnabled = false;
#endif

        core.AddWebResourceRequestedFilter(
            $"https://{VirtualHost}/*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += OnWebResourceRequested;
        AttachNavigationGuard(core);

        AttachPreviewCapture(core, previewName);
    }

    /// <summary>
    /// 导航白名单：本地虚拟域页面只允许停留在 https://mofumofu.local/*。
    /// 主框架 / 子框架导航到任意其它地址一律取消，新窗口请求直接阻止（不交给系统浏览器，
    /// 避免打开不受控的远程页面）。本地资源仍由 WebResourceRequested 的既有路径校验把关。
    /// </summary>
    private static void AttachNavigationGuard(CoreWebView2 core)
    {
        bool IsAllowed(string? uriText) =>
            Uri.TryCreate(uriText, UriKind.Absolute, out Uri? uri) &&
            uri.Scheme == Uri.UriSchemeHttps &&
            string.Equals(uri.Host, VirtualHost, StringComparison.OrdinalIgnoreCase);

        core.NavigationStarting += (_, args) =>
        {
            if (!IsAllowed(args.Uri)) args.Cancel = true;
        };
        core.FrameNavigationStarting += (_, args) =>
        {
            if (!IsAllowed(args.Uri)) args.Cancel = true;
        };
        core.NewWindowRequested += (_, args) =>
        {
            args.Handled = true;
        };
    }

    /// <summary>一次本地资源请求解析出的响应；<see cref="Body"/> 为 null 时表示只回状态码。</summary>
    internal sealed record WebAssetResponse(int StatusCode, string Reason, string ContentType, byte[]? Body)
    {
        public string Headers => $"Content-Type: {ContentType}\r\nCache-Control: no-store";
    }

    /// <summary>
    /// 把 <c>https://mofumofu.local/...</c> 请求映射为磁盘文件（优先）或嵌入的 WebAssets 资源。
    /// 返回 null 表示不接管该请求。
    /// </summary>
    internal static WebAssetResponse? ResolveResponse(string? requestUri, string? root)
    {
        if (!Uri.TryCreate(requestUri, UriKind.Absolute, out Uri? uri)) return null;
        // 只接管本地虚拟域；其它主机 / 协议一律拒绝，不能把请求透传到网络。
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.Host.Equals(VirtualHost, StringComparison.OrdinalIgnoreCase))
            return Forbidden();
        // .NET 的 Uri 会把 %2e%2e/ 规范化为 ../ 再折叠掉，AbsolutePath 里已经看不到 ..
        // 了；必须在原始字符串上再查一遍解码后的路径段。
        if (HasRawDotDotSegment(uri.OriginalString)) return Forbidden();

        string relative;
        try
        {
            relative = Uri.UnescapeDataString(uri.AbsolutePath);
        }
        catch (Exception)
        {
            return Forbidden();
        }

        // NUL 或其它控制字符会让 Path.GetFullPath 抛异常，必须在进入文件系统前拒绝。
        foreach (char ch in relative)
        {
            if (ch == '\0' || char.IsControl(ch)) return Forbidden();
        }

        relative = relative.TrimStart('/');
        // Windows 盘符路径（C:/...、C:\...）在 Unix 上 Path.IsPathRooted 返回 false，会被当成相对路径继续查找并变成 404；
        // 按 Windows 语义它是绝对路径，必须在所有平台统一 403 拒绝（含 URL 编码后的 %43%3a / %5c）。
        if (relative.Length >= 2 && char.IsAsciiLetter(relative[0]) && relative[1] == ':') return Forbidden();
        // URL 解码后再校验：拒绝含 .. 段的相对路径，避免解码后才出现的目录穿越。
        if (Array.IndexOf(relative.Replace('\\', '/').Split('/'), "..") >= 0) return Forbidden();
        if (string.IsNullOrEmpty(relative)) relative = "index.html";
        var relativePath = relative.Replace('/', Path.DirectorySeparatorChar);
        // 根路径（如 /C:/Windows/win.ini）会覆盖 Path.Combine 的 root，必须直接拒绝。
        if (Path.IsPathRooted(relativePath)) return Forbidden();

        if (root is not null)
        {
            try
            {
                var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar)
                               + Path.DirectorySeparatorChar;
                var full = Path.GetFullPath(Path.Combine(rootFull, relativePath));
                // 前缀比较必须带尾部分隔符，否则 ../ 逃逸到同名前缀目录（如 WebAssetsBak）会被放行。
                if (full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase) && File.Exists(full))
                {
                    var bytes = File.ReadAllBytes(full);
                    return new WebAssetResponse(200, "OK", ContentTypeFor(full), bytes);
                }
            }
            catch (UnauthorizedAccessException)
            {
                return NotFound();
            }
            catch (IOException)
            {
                return NotFound();
            }
            catch (ArgumentException)
            {
                return Forbidden();
            }
            catch (NotSupportedException)
            {
                return Forbidden();
            }
        }

        var avaresUri = new Uri($"avares://Mofumofu.Launcher/WebAssets/{relative}");
        try
        {
            using var stream = AssetLoader.Open(avaresUri);
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            return new WebAssetResponse(200, "OK", ContentTypeFor(relative), memory.ToArray());
        }
        catch
        {
            return NotFound();
        }
    }

    private static bool HasRawDotDotSegment(string original)
    {
        int scheme = original.IndexOf("://", StringComparison.Ordinal);
        if (scheme < 0) return false;
        int pathStart = original.IndexOf('/', scheme + 3);
        if (pathStart < 0) return false;
        int pathEnd = original.IndexOfAny(new[] { '?', '#' }, pathStart);
        string raw = pathEnd < 0 ? original[pathStart..] : original[pathStart..pathEnd];
        string decoded;
        try
        {
            decoded = Uri.UnescapeDataString(raw);
        }
        catch (Exception)
        {
            return true;
        }

        return Array.IndexOf(decoded.Replace('\\', '/').Split('/'), "..") >= 0;
    }

    private static WebAssetResponse Forbidden() => new(403, "Forbidden", "text/plain", null);

    private static WebAssetResponse NotFound() => new(404, "Not Found", "text/plain", null);

    private static void OnWebResourceRequested(
        object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        if (sender is not CoreWebView2 core) return;

        WebAssetResponse? response = ResolveResponse(e.Request.Uri, Root);
        if (response is null) return;

        e.Response = core.Environment.CreateWebResourceResponse(
            response.Body is null ? null : new MemoryStream(response.Body, writable: false),
            response.StatusCode, response.Reason, response.Headers);
    }

    private static string ContentTypeFor(string path) =>
        Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".html" or ".htm" => "text/html; charset=utf-8",
            ".js" or ".mjs" => "text/javascript; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".json" => "application/json; charset=utf-8",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".svg" => "image/svg+xml",
            ".woff2" => "font/woff2",
            _ => "application/octet-stream",
        };

    private sealed class PreviewState
    {
        public readonly CancellationTokenSource Cancellation = new();
        public Task? Capture;
    }

    private static readonly ConditionalWeakTable<CoreWebView2, PreviewState> PreviewStates = new();

    internal static void StopPreviewCapture(CoreWebView2? core)
    {
        if (core is null || !PreviewStates.TryGetValue(core, out PreviewState? state) || state is null) return;
        try
        {
            state.Cancellation.Cancel();
        }
        catch (Exception)
        {
        }
    }

    /// <summary>验收用：页面加载完成后把 WebView2 内容截成 PNG（MOFU_WEBVIEW_PREVIEW_DIR）。</summary>
    private static void AttachPreviewCapture(CoreWebView2 core, string previewName)
    {
        var previewDir = Environment.GetEnvironmentVariable("MOFU_WEBVIEW_PREVIEW_DIR");
        if (string.IsNullOrWhiteSpace(previewDir)) return;

        PreviewState state = PreviewStates.GetValue(core, static _ => new PreviewState());
        // 事件处理器保持同步：把耗时的截图工作交给一个可观察、可取消的 Task，
        // 避免 async void 的异常无法观察，以及宿主关闭后任务继续写截图文件。
        core.NavigationCompleted += (_, args) =>
        {
            if (!args.IsSuccess) return;
            lock (state)
            {
                if (state.Capture is { IsCompleted: false }) return;
                state.Capture = CapturePreviewAsync(core, previewName, previewDir!, state.Cancellation.Token);
            }
        };
    }

    private static async Task CapturePreviewAsync(
        CoreWebView2 core, string previewName, string previewDir, CancellationToken cancellationToken)
    {
        try
        {
            // 等页面真正画出一帧（skinview3d / three.js 都要先建 canvas 并渲染），
            // 否则截到的是空白页（0 字节或极小文件）。
            await WaitForRenderedFrameAsync(core, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            Directory.CreateDirectory(previewDir);
            var path = Path.Combine(previewDir, previewName + ".png");

            for (var attempt = 1; attempt <= 3; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await using (var stream = File.Create(path))
                {
                    await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
                }

                if (new FileInfo(path).Length > 1024) return;
                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private static async Task WaitForRenderedFrameAsync(CoreWebView2 core, CancellationToken cancellationToken)
    {
        const string probe =
            "(function(){try{return (document.readyState==='complete' && document.querySelector('canvas')!==null)?'1':'0';}catch(e){return '0';}})()";

        for (var attempt = 0; attempt < 32; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
            bool ready = false;
            try
            {
                var result = await core.ExecuteScriptAsync(probe);
                ready = result is not null && result.Contains('1');
            }
            catch
            {
            }

            if (ready)
            {
                await Task.Delay(900, cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        await Task.Delay(1500, cancellationToken).ConfigureAwait(false);
    }
}
