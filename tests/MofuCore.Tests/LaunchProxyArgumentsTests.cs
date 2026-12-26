using MofuCore.Account;
using MofuCore.Launch;

using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 启动参数工厂接入游戏代理：系统代理、HTTP、SOCKS5、用户参数优先、无效配置安全降级，
/// 以及代理密码在命令/日志脱敏中不会泄露。
/// </summary>
public sealed class LaunchProxyArgumentsTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "test-data", "launch-proxy-" + Guid.NewGuid().ToString("N"));

    public LaunchProxyArgumentsTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void Default_options_enable_system_proxy_without_game_proxy_arguments()
    {
        IReadOnlyList<string> arguments = Build(NewOptions());
        Assert.Contains("-Djava.net.useSystemProxies=true", arguments);
        Assert.Equal(1, arguments.Count(argument => argument == "-Djava.net.useSystemProxies=true"));
        Assert.DoesNotContain("--proxyHost", arguments);
        Assert.DoesNotContain(arguments, argument => argument.StartsWith("-Dhttp.proxy", StringComparison.Ordinal));
    }

    [Fact]
    public void Http_proxy_with_credentials_passes_jvm_properties()
    {
        MinecraftLaunchOptions options = NewOptions();
        options.Proxy = LaunchProxySettings.Http("127.0.0.1", 7890, "alice", "hunter2");
        IReadOnlyList<string> arguments = Build(options);
        Assert.Contains("-Dhttp.proxyHost=127.0.0.1", arguments);
        Assert.Contains("-Dhttp.proxyPort=7890", arguments);
        Assert.Contains("-Dhttps.proxyHost=127.0.0.1", arguments);
        Assert.Contains("-Dhttps.proxyPort=7890", arguments);
        Assert.Contains("-Dhttp.proxyUser=alice", arguments);
        Assert.Contains("-Dhttp.proxyPassword=hunter2", arguments);
        Assert.DoesNotContain("-Djava.net.useSystemProxies=true", arguments);
        Assert.DoesNotContain("--proxyHost", arguments);
    }

    [Fact]
    public void Socks_proxy_passes_jvm_properties_and_minecraft_game_arguments()
    {
        MinecraftLaunchOptions options = NewOptions();
        options.Proxy = LaunchProxySettings.Socks5("127.0.0.1", 1080, "bob", "secret");
        IReadOnlyList<string> arguments = Build(options);
        Assert.Contains("-DsocksProxyHost=127.0.0.1", arguments);
        Assert.Contains("-DsocksProxyPort=1080", arguments);
        Assert.Contains("-Djava.net.socks.username=bob", arguments);
        Assert.Contains("-Djava.net.socks.password=secret", arguments);
        AssertPair(arguments, "--proxyHost", "127.0.0.1");
        AssertPair(arguments, "--proxyPort", "1080");
        AssertPair(arguments, "--proxyUser", "bob");
        AssertPair(arguments, "--proxyPass", "secret");
        Assert.DoesNotContain("-Djava.net.useSystemProxies=true", arguments);
    }

    [Fact]
    public void User_supplied_proxy_arguments_win_over_generated_defaults()
    {
        MinecraftLaunchOptions options = NewOptions();
        options.Proxy = LaunchProxySettings.Http("127.0.0.1", 7890, "alice", "generated");
        options.AdditionalJvmArguments = ["-Dhttp.proxyHost=corp.example", "-Dhttp.proxyPort=3128"];
        IReadOnlyList<string> arguments = Build(options);
        Assert.Contains("-Dhttp.proxyHost=corp.example", arguments);
        Assert.DoesNotContain("-Dhttp.proxyHost=127.0.0.1", arguments);
        Assert.DoesNotContain("-Dhttp.proxyPassword=generated", arguments);
        Assert.DoesNotContain("-Dhttps.proxyHost=127.0.0.1", arguments);
    }

    [Fact]
    public void User_supplied_game_proxy_host_is_not_duplicated()
    {
        MinecraftLaunchOptions options = NewOptions();
        options.Proxy = LaunchProxySettings.Socks5("127.0.0.1", 1080);
        options.AdditionalGameArguments = ["--proxyHost", "custom.example"];
        IReadOnlyList<string> arguments = Build(options);
        Assert.Equal(1, arguments.Count(argument => argument == "--proxyHost"));
        Assert.Contains("custom.example", arguments);
        Assert.DoesNotContain("1080", arguments);
        // JVM 代理属性仍会生成，用户只覆盖了游戏参数。
        Assert.Contains("-DsocksProxyHost=127.0.0.1", arguments);
    }

    [Fact]
    public void Invalid_manual_proxy_is_ignored_instead_of_failing_launch()
    {
        MinecraftLaunchOptions options = NewOptions();
        options.Proxy = LaunchProxySettings.Http("", 0, "alice", "secret");
        IReadOnlyList<string> arguments = Build(options);
        Assert.DoesNotContain(arguments, argument => argument.Contains("proxyHost", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(arguments, argument => argument.Contains("proxyPassword", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("-Djava.net.useSystemProxies=true", arguments);
    }

    [Fact]
    public void Proxy_password_is_redacted_from_command_line_and_log_text()
    {
        string commandLine = CrashDiagnosis.DescribeCommandLine("java", new[]
        {
            "-Dhttp.proxyPassword=hunter2",
            "-Djava.net.socks.password=socks-secret",
            "--proxyUser", "bob", "--proxyPass", "game-secret",
        });
        Assert.DoesNotContain("hunter2", commandLine);
        Assert.DoesNotContain("socks-secret", commandLine);
        Assert.DoesNotContain("game-secret", commandLine);
        Assert.Contains("-Dhttp.proxyPassword=[REDACTED]", commandLine);
        Assert.Contains("--proxyPass [REDACTED]", commandLine);
        string log = CrashDiagnosis.RedactSecrets("Caused by -Dhttp.proxyPassword=leak and --proxyPass leak2");
        Assert.DoesNotContain("leak", log.Replace("[REDACTED]", string.Empty));
    }

    private MinecraftLaunchOptions NewOptions() => new()
    {
        MinecraftDirectory = _root,
        VersionId = "instance",
        WindowWidth = 854,
        WindowHeight = 480,
        MinimumMemoryMb = 512,
        MaximumMemoryMb = 2048,
        LauncherName = "Mofumofu",
        LauncherVersion = "Mofumofu/0.1.0",
        JvmTuning = MinecraftArgumentBuilder.TuningOff,
    };

    private LaunchProfile NewProfile() => new()
    {
        Id = "1.12.2",
        MinecraftDirectory = _root,
        ClientVersion = "1.12.2",
        ClientJarVersionId = "1.12.2",
        AssetsId = "legacy",
        MainClass = "net.minecraft.client.Minecraft",
        LegacyGameArguments = "--username ${auth_player_name} --version ${version_name} --gameDir ${game_directory} --assetsDir ${game_assets} --width ${resolution_width} --height ${resolution_height}",
    };

    private IReadOnlyList<string> Build(MinecraftLaunchOptions options)
    {
        GameLaunch.CompactUuid(OfflineAccount.Create("Tester").Uuid);
        return new MinecraftArgumentBuilder().Build(
            NewProfile(),
            options,
            OfflineAccount.Create("Tester"),
            Path.Combine(_root, "natives"),
            ["C:/libs/a.jar"],
            "net.minecraft.client.Minecraft",
            additionalJvmArguments: null,
            gameDirectory: _root,
            gameAssetsDirectory: Path.Combine(_root, "assets"),
            jvmRuntime: null,
            log4jConfigurationPath: null);
    }

    private static void AssertPair(IReadOnlyList<string> arguments, string flag, string value)
    {
        for (int index = 0; index + 1 < arguments.Count; index++)
        {
            if (arguments[index] == flag && arguments[index + 1] == value)
            {
                return;
            }
        }

        Assert.Fail($"未找到成对参数 {flag} {value}；实际参数：{string.Join(" | ", arguments)}");
    }
}