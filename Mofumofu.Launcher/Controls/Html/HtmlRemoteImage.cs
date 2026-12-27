using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Services;

namespace Mofumofu.Launcher.Controls.Html;

/// <summary>
/// 文档内嵌位图：只在附加到可视树后按需下载 http(s) 图片，限制大小与重定向次数；
/// 离开可视树会取消未完成的下载，失败时保留替代文字，不影响正文其余部分。
/// </summary>
internal sealed class HtmlRemoteImage : Border
{
    private const long MaxBytes = 8L * 1024 * 1024;
    private static readonly HttpClient Http = CreateClient();

    private readonly Uri _uri;
    private readonly string _alt;
    private readonly TextBlock _placeholder;
    private readonly Image _image;
    private CancellationTokenSource? _cts;
    private Bitmap? _bitmap;
    private bool _started;

    public HtmlRemoteImage(string url, string? alt)
    {
        _uri = new Uri(url, UriKind.Absolute);
        _alt = string.IsNullOrWhiteSpace(alt) ? string.Empty : alt.Trim();
        Classes.Add("md-html-image");
        HorizontalAlignment = HorizontalAlignment.Left;
        MaxWidth = 560;
        Child = BuildContent(out _placeholder, out _image);
        AttachedToVisualTree += OnAttached;
        DetachedFromVisualTree += OnDetached;
    }

    internal static string NormalizeAlt(string? alt) => string.IsNullOrWhiteSpace(alt) ? "图片" : alt.Trim();

    private Control BuildContent(out TextBlock placeholder, out Image image)
    {
        placeholder = new TextBlock
        {
            Classes = { "md-html-image-alt" },
            Text = "图片：" + NormalizeAlt(_alt),
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        image = new Image
        {
            Stretch = Avalonia.Media.Stretch.Uniform,
            MaxWidth = 560,
            MaxHeight = 480,
            IsVisible = false,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        var host = new StackPanel { Orientation = Orientation.Vertical };
        host.Children.Add(placeholder);
        host.Children.Add(image);
        return host;
    }

    private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (_started) return;
        _started = true;
        var cts = new CancellationTokenSource();
        _cts = cts;
        _ = LoadAsync(cts);
    }

    private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (_cts is { } cts)
        {
            cts.Cancel();
            cts.Dispose();
            _cts = null;
        }
        _started = false;
    }

    private async Task LoadAsync(CancellationTokenSource cts)
    {
        byte[]? bytes = null;
        try
        {
            bytes = await LoadBytesAsync(_uri, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception)
        {
            bytes = null;
        }

        if (cts.IsCancellationRequested || !ReferenceEquals(_cts, cts)) return;
        if (bytes is not { Length: > 0 })
        {
            _placeholder.Text = "图片无法加载：" + NormalizeAlt(_alt);
            return;
        }

        try
        {
            using var stream = new MemoryStream(bytes);
            _bitmap = new Bitmap(stream);
            _image.Source = _bitmap;
            _image.IsVisible = true;
            _placeholder.IsVisible = false;
        }
        catch (Exception)
        {
            _placeholder.Text = "图片无法解码：" + NormalizeAlt(_alt);
        }
    }

    private static async Task<byte[]?> LoadBytesAsync(Uri uri, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using HttpResponseMessage response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode) return null;
        string? mediaType = response.Content.Headers.ContentType?.MediaType;
        if (string.IsNullOrWhiteSpace(mediaType) || !mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return null;
        if (mediaType.Contains("svg", StringComparison.OrdinalIgnoreCase)) return null;
        if (response.Content.Headers.ContentLength is > MaxBytes) return null;

        await using Stream network = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[64 * 1024];
        while (true)
        {
            int read = await network.ReadAsync(chunk, cancellationToken);
            if (read == 0) break;
            if (buffer.Length + read > MaxBytes) return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.Length == 0 ? null : buffer.ToArray();
    }

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 3,
            ConnectTimeout = TimeSpan.FromSeconds(5),
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
    }
}
