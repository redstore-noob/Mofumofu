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

    public ApplicationProxySettingsTests()
    {
        _previousDataRoot = YamlRead.DataRoot;
        _previousSuppress = LocalSettings.SuppressPersistence;
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "application-proxy-" + Guid.NewGuid().ToString("N"));
        YamlRead.DataRoot = _root;
        Directory.CreateDirectory(YamlRead.ConfigDirectory);
    }

    public void Dispose()
    {
        YamlRead.DataRoot = _previousDataRoot;
        LocalSettings.SuppressPersistence = _previousSuppress;
        LocalSettings.Load();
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
