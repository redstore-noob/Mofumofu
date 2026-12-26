using MofuCore.Launch;

using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 启动代理参数生成（对齐 HMCL DefaultLauncher 的 ProxyOption）：
/// 系统代理、直连、HTTP、SOCKS5、鉴权、用户参数覆盖与密码脱敏。
/// </summary>
public sealed class LaunchProxySettingsTests
{
    [Fact]
    public void System_proxy_enables_system_proxies_only()
    {
        Assert.Equal(["-Djava.net.useSystemProxies=true"], LaunchProxySettings.System.BuildJvmArguments());
        Assert.Empty(LaunchProxySettings.System.BuildGameArguments());
        Assert.True(LaunchProxySettings.System.IsValid);
        Assert.Equal("system", LaunchProxySettings.System.ToString());
    }

    [Fact]
    public void Direct_proxy_adds_nothing()
    {
        Assert.Empty(LaunchProxySettings.Direct.BuildJvmArguments());
        Assert.Empty(LaunchProxySettings.Direct.BuildGameArguments());
        Assert.True(LaunchProxySettings.Direct.IsValid);
        Assert.Equal("direct", LaunchProxySettings.Direct.ToString());
    }

    [Fact]
    public void Http_proxy_sets_http_and_https_hosts_and_ports()
    {
        LaunchProxySettings proxy = LaunchProxySettings.Http("127.0.0.1", 7890);
        Assert.Equal(new[]
        {
            "-Dhttp.proxyHost=127.0.0.1", "-Dhttp.proxyPort=7890",
            "-Dhttps.proxyHost=127.0.0.1", "-Dhttps.proxyPort=7890",
        }, proxy.BuildJvmArguments());
        Assert.Empty(proxy.BuildGameArguments());
        Assert.False(proxy.HasPassword);
    }

    [Fact]
    public void Http_proxy_with_credentials_emits_auth_for_both_schemes()
    {
        LaunchProxySettings proxy = LaunchProxySettings.Http("proxy.example", 8080, "alice", "s3cret");
        string[] args = proxy.BuildJvmArguments().ToArray();
        Assert.Contains("-Dhttp.proxyUser=alice", args);
        Assert.Contains("-Dhttp.proxyPassword=s3cret", args);
        Assert.Contains("-Dhttps.proxyUser=alice", args);
        Assert.Contains("-Dhttps.proxyPassword=s3cret", args);
        Assert.True(proxy.HasPassword);
        Assert.DoesNotContain("s3cret", proxy.ToString());
        Assert.DoesNotContain("s3cret", proxy.ValidationError);
    }

    [Fact]
    public void Http_proxy_with_blank_username_omits_credentials()
    {
        LaunchProxySettings proxy = LaunchProxySettings.Http("proxy.example", 8080, "   ", "ignored");
        Assert.DoesNotContain(proxy.BuildJvmArguments(), arg => arg.Contains("proxyUser", StringComparison.Ordinal) || arg.Contains("proxyPassword", StringComparison.Ordinal));
    }

    [Fact]
    public void Socks_proxy_sets_jvm_properties_and_minecraft_game_arguments()
    {
        LaunchProxySettings proxy = LaunchProxySettings.Socks5("127.0.0.1", 1080);
        Assert.Equal(new[] { "-DsocksProxyHost=127.0.0.1", "-DsocksProxyPort=1080" }, proxy.BuildJvmArguments());
        Assert.Equal(new[] { "--proxyHost", "127.0.0.1", "--proxyPort", "1080" }, proxy.BuildGameArguments());
    }

    [Fact]
    public void Socks_proxy_with_credentials_passes_them_to_jvm_and_game()
    {
        LaunchProxySettings proxy = LaunchProxySettings.Socks5("::1", 1080, "bob", "pw");
        string[] jvm = proxy.BuildJvmArguments().ToArray();
        Assert.Contains("-DsocksProxyHost=::1", jvm);
        Assert.Contains("-Djava.net.socks.username=bob", jvm);
        Assert.Contains("-Djava.net.socks.password=pw", jvm);
        Assert.Equal(new[] { "--proxyHost", "::1", "--proxyPort", "1080", "--proxyUser", "bob", "--proxyPass", "pw" }, proxy.BuildGameArguments());
        Assert.DoesNotContain("pw", proxy.ToString());
    }

    [Theory]
    [InlineData("-Dhttp.proxyHost=corp")]
    [InlineData("-Dhttps.proxyHost=corp")]
    [InlineData("-DsocksProxyHost=corp")]
    [InlineData("-Djava.net.useSystemProxies=true")]
    [InlineData("-Djava.net.socks.username=me")]
    public void Existing_user_proxy_argument_suppresses_generated_proxy_defaults(string existing)
    {
        LaunchProxySettings proxy = LaunchProxySettings.Http("127.0.0.1", 7890, "alice", "pw");
        Assert.Empty(proxy.BuildJvmArguments(["-Xmx2G", existing]));
    }

    [Fact]
    public void Unrelated_user_arguments_do_not_suppress_generated_proxy_defaults()
    {
        LaunchProxySettings proxy = LaunchProxySettings.System;
        Assert.Equal(["-Djava.net.useSystemProxies=true"], proxy.BuildJvmArguments(["-Xmx2G", "-Dfile.encoding=UTF-8"]));
    }

    [Theory]
    [InlineData("", 7890)]
    [InlineData("   ", 7890)]
    [InlineData("bad host", 7890)]
    [InlineData("127.0.0.1", 0)]
    [InlineData("127.0.0.1", 65536)]
    [InlineData("127.0.0.1", -1)]
    public void Manual_proxy_with_invalid_endpoint_is_reported_and_rejected(string host, int port)
    {
        foreach (LaunchProxySettings proxy in new[] { LaunchProxySettings.Http(host, port, "u", "p"), LaunchProxySettings.Socks5(host, port, "u", "p") })
        {
            Assert.False(proxy.IsValid);
            Assert.NotEmpty(proxy.ValidationError);
            Assert.Throws<ArgumentException>(() => proxy.BuildJvmArguments());
            if (proxy.Mode == LaunchProxyMode.Socks5)
            {
                Assert.Throws<ArgumentException>(() => proxy.BuildGameArguments());
            }
            else
            {
                Assert.Empty(proxy.BuildGameArguments());
            }
        }
    }

    [Fact]
    public void Manual_proxy_description_lists_endpoint_and_user_but_not_password()
    {
        LaunchProxySettings proxy = LaunchProxySettings.Http("proxy.example", 8080, "alice", "hunter2");
        string text = proxy.ToString();
        Assert.Contains("http", text);
        Assert.Contains("proxy.example:8080", text);
        Assert.Contains("alice", text);
        Assert.DoesNotContain("hunter2", text);
    }
}