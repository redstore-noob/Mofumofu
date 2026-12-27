using System.Net;
using MofuCore.Launch;

namespace MofuCore.Net;

/// <summary>
/// 把启动器里配置的代理应用到当前进程所有未显式指定代理的 HttpClient。
/// 使用一个长期安装的动态代理，之后在设置页切换模式或修改主机时，已经创建的客户端也会立即生效。
/// 只影响 .NET 的 HTTP 栈；游戏 JVM 的代理仍由 LaunchProxySettings 生成参数。
/// </summary>
public static class ApplicationProxy
{
    private static readonly object Gate = new();
    private static readonly IWebProxy SystemDefault = HttpClient.DefaultProxy;
    private static readonly DynamicProxy Installed = new(SystemDefault);
    private static bool _installed;

    /// <summary>当前安装的动态代理；未显式设置 Proxy 的 HttpClient 会经它判断走系统代理、直连还是手动代理。</summary>
    internal static IWebProxy InstalledProxy => Installed;

    /// <summary>
    /// 应用代理设置。system 沿用进程启动时捕获的系统代理；direct 强制直连；
    /// http / socks5 使用手动端点与可选的基本认证。手动配置无效时回退系统代理，避免破坏启动器联网。
    /// </summary>
    public static void Apply(LaunchProxySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        IWebProxy active = CreateProxy(settings, SystemDefault);
        lock (Gate)
        {
            Installed.Replace(active);
            if (_installed) return;
            try
            {
                HttpClient.DefaultProxy = Installed;
                _installed = true;
            }
            catch (Exception exception) when (exception is PlatformNotSupportedException or NotSupportedException)
            {
                // 非桌面运行时没有可替换的全局代理，保留平台默认行为。
            }
        }
    }

    internal static IWebProxy CreateProxy(LaunchProxySettings settings, IWebProxy systemDefault)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(systemDefault);
        if (settings.Mode == LaunchProxyMode.Direct) return DirectProxy.Instance;
        if (!settings.IsValid) return systemDefault;
        if (settings.Mode == LaunchProxyMode.System) return systemDefault;

        string scheme = settings.Mode == LaunchProxyMode.Socks5 ? "socks5" : "http";
        string host = settings.Host.Trim();
        if (host.Length >= 2 && host[0] == '[' && host[^1] == ']') host = host[1..^1];
        Uri address;
        try
        {
            address = new UriBuilder(scheme, host, settings.Port).Uri;
        }
        catch (UriFormatException)
        {
            return systemDefault;
        }
        WebProxy proxy = new(address) { BypassProxyOnLocal = false };
        if (!string.IsNullOrWhiteSpace(settings.Username))
        {
            proxy.Credentials = new NetworkCredential(settings.Username.Trim(), settings.Password ?? string.Empty);
        }
        return proxy;
    }

    private sealed class DynamicProxy(IWebProxy systemDefault) : IWebProxy
    {
        private volatile IWebProxy _active = systemDefault;

        internal void Replace(IWebProxy proxy) => _active = proxy;

        public ICredentials? Credentials
        {
            get => _active.Credentials;
            set
            {
                if (_active is WebProxy webProxy) webProxy.Credentials = value;
            }
        }

        public Uri? GetProxy(Uri destination) => _active.GetProxy(destination);

        public bool IsBypassed(Uri host) => _active.IsBypassed(host);
    }

    private sealed class DirectProxy : IWebProxy
    {
        internal static DirectProxy Instance { get; } = new();

        public ICredentials? Credentials { get; set; }

        public Uri? GetProxy(Uri destination) => null;

        public bool IsBypassed(Uri host) => true;
    }
}
