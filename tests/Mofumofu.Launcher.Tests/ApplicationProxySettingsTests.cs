using System;
using System.IO;
using System.Net;
using System.Net.Http;
using MofuCore.Config;
using Mofumofu.Launcher.Services;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>设置页的共享代理必须真正接入当前进程的默认 HttpClient，并在加载、保存、即时刷新与重启重读时保持生效。</summary>
public sealed class ApplicationProxySettingsTests : IDisposable
{
    private readonly string _previousDataRoot;
    private readonly string _root;
    private readonly bool _previousSuppress;
    private readonly string _previousProxyMode;
    private readonly string _previousProxyHost;
    private readonly int _previousProxyPort;
    private readonly string _previousProxyUsername;
    private readonly string _previousProxyPassword;

    public ApplicationProxySettingsTests()
    {
        _previousDataRoot = YamlRead.DataRoot;
        _previousSuppress = LocalSettings.SuppressPersistence;
        LocalSettings current = LocalSettings.Current;
        _previousProxyMode = current.GameProxyMode;
        _previousProxyHost = current.GameProxyHost;
        _previousProxyPort = current.GameProxyPort;
        _previousProxyUsername = current.GameProxyUsername;
        _previousProxyPassword = current.GameProxyPassword;
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "application-proxy-" + Guid.NewGuid().ToString("N"));
        YamlRead.DataRoot = _root;
        Directory.CreateDirectory(YamlRead.ConfigDirectory);
    }

    public void Dispose()
    {
        YamlRead.DataRoot = _previousDataRoot;
        LocalSettings.SuppressPersistence = _previousSuppress;
        LocalSettings.Load();
        // 原数据根没有 settings.yaml 时 Load() 会沿用本用例改过的 Current，
        // 进程默认代理会停在 127.0.0.1:18081，污染后续走默认 HttpClient 的用例。
        // 这里把构造前保存的代理配置写回去并立即刷新进程代理。
        LocalSettings current = LocalSettings.Current;
        current.GameProxyMode = _previousProxyMode;
        current.GameProxyHost = _previousProxyHost;
        current.GameProxyPort = _previousProxyPort;
        current.GameProxyUsername = _previousProxyUsername;
        current.GameProxyPassword = _previousProxyPassword;
        LocalSettings.RefreshApplicationProxy();
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }
        catch
        {
        }
    }

    [Fact]
    public void Settings_load_save_and_live_refresh_update_the_default_proxy()
    {
        string settingsFile = Path.Combine(YamlRead.ConfigDirectory, "settings.yaml");
        File.WriteAllText(settingsFile, string.Join('\n',
            "GameProxyMode: http",
            "GameProxyHost: 127.0.0.1",
            "GameProxyPort: 18080",
            ""));
        Uri probe = new("https://example.invalid/probe");

        LocalSettings.Load();
        Assert.Equal(new Uri("http://127.0.0.1:18080/"), HttpClient.DefaultProxy.GetProxy(probe));
        Assert.False(HttpClient.DefaultProxy.IsBypassed(probe));

        LocalSettings settings = LocalSettings.Current;
        settings.GameProxyMode = "socks5";
        settings.GameProxyHost = "proxy.example";
        settings.GameProxyPort = 1080;
        LocalSettings.RefreshApplicationProxy();
        Assert.Equal(new Uri("socks5://proxy.example:1080/"), HttpClient.DefaultProxy.GetProxy(probe));

        settings.GameProxyMode = " http ";
        settings.GameProxyHost = "127.0.0.1";
        settings.GameProxyPort = 18081;
        settings.GameProxyUsername = "alice";
        settings.GameProxyPassword = string.Empty;
        LocalSettings.SuppressPersistence = false;
        LocalSettings.Save();
        Assert.Equal(new Uri("http://127.0.0.1:18081/"), HttpClient.DefaultProxy.GetProxy(probe));

        settings.GameProxyMode = "direct";
        LocalSettings.RefreshApplicationProxy();
        Assert.Null(HttpClient.DefaultProxy.GetProxy(probe));
        Assert.True(HttpClient.DefaultProxy.IsBypassed(probe));

        LocalSettings.Load();
        Assert.Equal("http", LocalSettings.Current.GameProxyMode);
        Assert.Equal(18081, LocalSettings.Current.GameProxyPort);
        Assert.Equal("alice", LocalSettings.Current.GameProxyUsername);
        Assert.Equal(new Uri("http://127.0.0.1:18081/"), HttpClient.DefaultProxy.GetProxy(probe));
    }
}
