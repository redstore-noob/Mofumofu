using MofuCore.Launch;

using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 启动游戏代理设置的持久化与归一化：默认跟随系统，非法模式回退，别名 socks 归一为 socks5，
/// 密码经保护后写入 YAML 且往返可解密，转换为核心 LaunchProxySettings 时字段不丢失。
/// </summary>
[Collection("AgentSettings")]
public sealed class GameProxySettingsPersistenceTests
{
    [Fact]
    public void Defaults_to_system_proxy()
    {
        LocalSettings settings = new();
        Assert.Equal("system", settings.GameProxyMode);
        LaunchProxySettings proxy = settings.BuildLaunchProxySettings();
        Assert.Equal(LaunchProxyMode.System, proxy.Mode);
        Assert.Equal(["-Djava.net.useSystemProxies=true"], proxy.BuildJvmArguments());
    }

    [Theory]
    [InlineData("socks", "socks5")]
    [InlineData("SOCKS5", "socks5")]
    [InlineData(" HTTP ", "http")]
    [InlineData("direct", "direct")]
    [InlineData("garbage", "system")]
    [InlineData("", "system")]
    [InlineData(null, "system")]
    public void Mode_is_normalized_and_unknown_values_fall_back_to_system(string? input, string expected)
    {
        LocalSettings settings = new() { GameProxyMode = input! };
        settings.Normalize();
        Assert.Equal(expected, settings.GameProxyMode);
    }

    [Fact]
    public void Host_username_and_port_are_normalized()
    {
        LocalSettings settings = new()
        {
            GameProxyMode = "HTTP",
            GameProxyHost = "  proxy.example  ",
            GameProxyPort = 70000,
            GameProxyUsername = "  alice  ",
        };
        settings.Normalize();
        Assert.Equal("http", settings.GameProxyMode);
        Assert.Equal("proxy.example", settings.GameProxyHost);
        Assert.Equal(65535, settings.GameProxyPort);
        Assert.Equal("alice", settings.GameProxyUsername);
    }

    [Fact]
    public void Http_settings_round_trip_through_yaml_with_protected_password()
    {
        LocalSettings settings = new()
        {
            GameProxyMode = "http",
            GameProxyHost = "127.0.0.1",
            GameProxyPort = 7890,
            GameProxyUsername = "alice",
            GameProxyPassword = "hunter2-secret",
        };

        string yaml = LocalSettings.SerializeToYaml(settings);
        LocalSettings parsed = LocalSettings.DeserializeFromYaml(yaml);

        Assert.Equal("http", parsed.GameProxyMode);
        Assert.Equal("127.0.0.1", parsed.GameProxyHost);
        Assert.Equal(7890, parsed.GameProxyPort);
        Assert.Equal("alice", parsed.GameProxyUsername);
        Assert.Equal("hunter2-secret", parsed.GameProxyPassword);
        Assert.DoesNotContain("hunter2-secret", yaml);

        LaunchProxySettings proxy = parsed.BuildLaunchProxySettings();
        Assert.Equal(LaunchProxyMode.Http, proxy.Mode);
        string[] args = proxy.BuildJvmArguments().ToArray();
        Assert.Contains("-Dhttp.proxyHost=127.0.0.1", args);
        Assert.Contains("-Dhttp.proxyPort=7890", args);
        Assert.Contains("-Dhttp.proxyPassword=hunter2-secret", args);
    }

    [Fact]
    public void Socks_settings_map_to_jvm_and_game_arguments()
    {
        LocalSettings settings = new()
        {
            GameProxyMode = "socks",
            GameProxyHost = "127.0.0.1",
            GameProxyPort = 1080,
            GameProxyUsername = "bob",
            GameProxyPassword = "pw",
        };
        settings.Normalize();

        LaunchProxySettings proxy = settings.BuildLaunchProxySettings();
        Assert.Equal(LaunchProxyMode.Socks5, proxy.Mode);
        Assert.Equal(new[] { "-DsocksProxyHost=127.0.0.1", "-DsocksProxyPort=1080", "-Djava.net.socks.username=bob", "-Djava.net.socks.password=pw" }, proxy.BuildJvmArguments());
        Assert.Equal(new[] { "--proxyHost", "127.0.0.1", "--proxyPort", "1080", "--proxyUser", "bob", "--proxyPass", "pw" }, proxy.BuildGameArguments());
    }
}
