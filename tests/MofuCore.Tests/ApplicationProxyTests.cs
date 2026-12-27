using System.Net;
using System.Net.Sockets;
using System.Text;
using MofuCore.Launch;
using MofuCore.Net;
using Xunit;

namespace MofuCore.Tests;

public sealed class ApplicationProxyTests
{
    private sealed class SentinelProxy : IWebProxy
    {
        public ICredentials? Credentials { get; set; }
        public Uri GetProxy(Uri destination) => new("http://system-proxy.invalid:9");
        public bool IsBypassed(Uri host) => false;
    }

    [Fact]
    public void System_and_invalid_manual_settings_keep_the_system_proxy()
    {
        SentinelProxy sentinel = new();
        Assert.Same(sentinel, ApplicationProxy.CreateProxy(LaunchProxySettings.System, sentinel));
        Assert.Same(sentinel, ApplicationProxy.CreateProxy(LaunchProxySettings.Http("", 7890), sentinel));
        Assert.Same(sentinel, ApplicationProxy.CreateProxy(LaunchProxySettings.Socks5("127.0.0.1", 0), sentinel));
        Assert.Same(sentinel, ApplicationProxy.CreateProxy(LaunchProxySettings.Http("bad[host", 7890), sentinel));
    }

    [Fact]
    public void Direct_settings_bypass_even_a_configured_proxy()
    {
        IWebProxy proxy = ApplicationProxy.CreateProxy(LaunchProxySettings.Direct, new SentinelProxy());
        Uri target = new("https://example.invalid/");
        Assert.Null(proxy.GetProxy(target));
        Assert.True(proxy.IsBypassed(target));
    }

    [Fact]
    public void Http_and_socks5_settings_create_authenticated_proxies()
    {
        IWebProxy http = ApplicationProxy.CreateProxy(LaunchProxySettings.Http(" proxy.example ", 8080, " alice ", " p:a@ss "), new SentinelProxy());
        WebProxy httpProxy = Assert.IsType<WebProxy>(http);
        Assert.Equal(new Uri("http://proxy.example:8080/"), httpProxy.Address);
        Assert.False(httpProxy.BypassProxyOnLocal);
        NetworkCredential httpCredentials = Assert.IsType<NetworkCredential>(httpProxy.Credentials);
        Assert.Equal("alice", httpCredentials.UserName);
        Assert.Equal(" p:a@ss ", httpCredentials.Password);

        IWebProxy socks = ApplicationProxy.CreateProxy(LaunchProxySettings.Socks5("::1", 1080, "bob", "secret"), new SentinelProxy());
        WebProxy socksProxy = Assert.IsType<WebProxy>(socks);
        Assert.Equal("socks5", socksProxy.Address!.Scheme);
        Assert.Equal(1080, socksProxy.Address.Port);
        Assert.Equal("bob", Assert.IsType<NetworkCredential>(socksProxy.Credentials).UserName);

        WebProxy anonymous = Assert.IsType<WebProxy>(ApplicationProxy.CreateProxy(LaunchProxySettings.Http("proxy.example", 3128), new SentinelProxy()));
        Assert.Null(anonymous.Credentials);
    }

    [Fact]
    public async Task Http_proxy_setting_routes_an_ordinary_sockets_handler_request()
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
        using TcpListener proxy = new(IPAddress.Loopback, 0);
        proxy.Start();
        int port = ((IPEndPoint)proxy.LocalEndpoint).Port;
        Task<string> requestLine = AcceptOneAsync(proxy, "via-proxy", timeout.Token);

        IWebProxy configured = ApplicationProxy.CreateProxy(LaunchProxySettings.Http("127.0.0.1", port), HttpClient.DefaultProxy);
        using SocketsHttpHandler handler = new() { Proxy = configured, UseProxy = true };
        using HttpClient client = new(handler) { Timeout = TimeSpan.FromSeconds(10) };
        string body = await client.GetStringAsync("http://mofu-proxy-target.invalid/probe?q=1", timeout.Token);

        Assert.Equal("via-proxy", body);
        Assert.Equal("GET http://mofu-proxy-target.invalid/probe?q=1 HTTP/1.1", await requestLine);
    }

    [Fact]
    public async Task Direct_setting_reaches_the_origin_without_a_proxy()
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
        using TcpListener origin = new(IPAddress.Loopback, 0);
        origin.Start();
        int port = ((IPEndPoint)origin.LocalEndpoint).Port;
        Task<string> requestLine = AcceptOneAsync(origin, "direct-ok", timeout.Token);

        IWebProxy configured = ApplicationProxy.CreateProxy(LaunchProxySettings.Direct, HttpClient.DefaultProxy);
        using SocketsHttpHandler handler = new() { Proxy = configured, UseProxy = true };
        using HttpClient client = new(handler) { Timeout = TimeSpan.FromSeconds(10) };
        string body = await client.GetStringAsync($"http://127.0.0.1:{port}/direct", timeout.Token);

        Assert.Equal("direct-ok", body);
        Assert.Equal("GET /direct HTTP/1.1", await requestLine);
    }

    private static async Task<string> AcceptOneAsync(TcpListener listener, string responseBody, CancellationToken cancellationToken)
    {
        using TcpClient connection = await listener.AcceptTcpClientAsync(cancellationToken);
        await using NetworkStream stream = connection.GetStream();
        using StreamReader reader = new(stream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
        string? requestLine = await reader.ReadLineAsync(cancellationToken);
        while (true)
        {
            string? header = await reader.ReadLineAsync(cancellationToken);
            if (string.IsNullOrEmpty(header)) break;
        }
        byte[] payload = Encoding.ASCII.GetBytes(responseBody);
        byte[] head = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {payload.Length}\r\nContent-Type: text/plain\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(head, cancellationToken);
        await stream.WriteAsync(payload, cancellationToken);
        await stream.FlushAsync(cancellationToken);
        return requestLine ?? string.Empty;
    }
}
