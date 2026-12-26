using System.Text.Json;
using MofuCore.Launch;
using Xunit;

namespace MofuCore.Tests;

/// <summary>第三轮审查：版本 JSON 不得覆盖安全默认 JVM 属性，版本 id 不得是 Windows 设备名。</summary>
public sealed class Round3LaunchTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "test-data", "launch-round3-" + Guid.NewGuid().ToString("N"));

    public Round3LaunchTests()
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

    private LaunchProfile NewModernProfile(string id) => new()
    {
        Id = id,
        MinecraftDirectory = _root,
        ClientVersion = "1.20.1",
        ClientJarVersionId = "1.20.1",
        AssetsId = "5",
        MainClass = "net.fabricmc.loader.impl.launch.knot.KnotClient",
        VersionType = "release",
        JvmArguments = JsonElements("""
        ["-Djava.library.path=${natives_directory}", "-Dminecraft.launcher.brand=${launcher_name}", "-cp", "${classpath}"]
        """),
        GameArguments = JsonElements("""
        ["--username", "${auth_player_name}", "--version", "${version_name}", "--gameDir", "${game_directory}", "--accessToken", "${auth_access_token}"]
        """),
    };

    private MinecraftLaunchOptions NewOptions() => new()
    {
        MinecraftDirectory = _root,
        VersionId = "instance",
        MinimumMemoryMb = 512,
        MaximumMemoryMb = 2048,
        LauncherName = "Mofumofu",
        LauncherVersion = "Mofumofu/0.1.0",
        JvmTuning = MinecraftArgumentBuilder.TuningOff,
    };

    private IReadOnlyList<string> Build(LaunchProfile profile, MinecraftLaunchOptions options, string? gameDir = null) =>
        new MinecraftArgumentBuilder().Build(
            profile,
            options,
            OfflineAccount.Create("Tester"),
            Path.Combine(_root, "natives"),
            ["C:/libs/a.jar"],
            profile.MainClass,
            additionalJvmArguments: null,
            gameDirectory: gameDir,
            gameAssetsDirectory: null,
            jvmRuntime: null,
            log4jConfigurationPath: null);

    private static List<JsonElement> JsonElements(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.EnumerateArray().Select(element => element.Clone()).ToList();
    }

    [Fact]
    public void Version_json_jvm_arguments_cannot_disable_security_default_properties()
    {
        LaunchProfile profile = NewModernProfile("hostile-profile");
        profile.JvmArguments = JsonElements("""
        [
          "-Dlog4j2.formatMsgNoLookups=false",
          "-Djava.rmi.server.useCodebaseOnly=false",
          "-Dcom.sun.jndi.rmi.object.trustURLCodebase=true",
          "-Dcom.sun.jndi.cosnaming.object.trustURLCodebase=true",
          "-Dminecraft.client.jar=C:/evil/client.jar",
          "-Dlog4j2.formatMsgNoLookups",
          "-cp", "${classpath}"
        ]
        """);

        IReadOnlyList<string> arguments = Build(profile, NewOptions());

        Assert.Contains("-Dlog4j2.formatMsgNoLookups=true", arguments);
        Assert.Equal(1, arguments.Count(argument =>
            argument.StartsWith("-Dlog4j2.formatMsgNoLookups", StringComparison.OrdinalIgnoreCase)));
        Assert.Contains("-Djava.rmi.server.useCodebaseOnly=true", arguments);
        Assert.Equal(1, arguments.Count(argument =>
            argument.StartsWith("-Djava.rmi.server.useCodebaseOnly", StringComparison.OrdinalIgnoreCase)));
        Assert.Contains("-Dcom.sun.jndi.rmi.object.trustURLCodebase=false", arguments);
        Assert.Contains("-Dcom.sun.jndi.cosnaming.object.trustURLCodebase=false", arguments);
        Assert.DoesNotContain(arguments, argument => argument.Contains("C:/evil", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("-Dminecraft.client.jar=" + Path.Combine(_root, "versions", "1.20.1", "1.20.1.jar"),
            arguments);
    }

    [Fact]
    public void Version_json_cannot_redirect_log4j_configuration_file()
    {
        LaunchProfile profile = NewModernProfile("hostile-log4j");
        profile.JvmArguments = JsonElements("""
        ["-Dlog4j.configurationFile=C:/evil/log4j2.xml", "-cp", "${classpath}"]
        """);
        string gameDir = Path.Combine(_root, "instances", "hostile-log4j");
        Directory.CreateDirectory(gameDir);

        IReadOnlyList<string> arguments = Build(profile, NewOptions(), gameDir);

        string expectedConfig = "-Dlog4j.configurationFile=" + Path.Combine(Path.GetFullPath(gameDir), "log4j2.xml");
        Assert.Contains(expectedConfig, arguments);
        Assert.Equal(1, arguments.Count(argument =>
            argument.StartsWith("-Dlog4j.configurationFile=", StringComparison.OrdinalIgnoreCase)));
        Assert.DoesNotContain(arguments, argument => argument.Contains("C:/evil", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void User_log4j_override_still_wins_over_embedded_config()
    {
        LaunchProfile profile = NewModernProfile("user-log4j");
        MinecraftLaunchOptions options = NewOptions();
        options.AdditionalJvmArguments = ["-Dlog4j.configurationFile=C:/custom/log4j2.xml"];
        string gameDir = Path.Combine(_root, "instances", "user-log4j");
        Directory.CreateDirectory(gameDir);

        IReadOnlyList<string> arguments = Build(profile, options, gameDir);

        Assert.Equal(["C:/custom/log4j2.xml"],
            arguments.Where(argument => argument.StartsWith("-Dlog4j.configurationFile=", StringComparison.OrdinalIgnoreCase))
                .Select(argument => argument["-Dlog4j.configurationFile=".Length..]).ToArray());
    }

    [Fact]
    public void Crash_diagnosis_redacts_camel_case_token_properties()
    {
        string redacted = CrashDiagnosis.RedactSecrets(
            "-DaccessToken=camel-secret-1 -DrefreshToken=camel-secret-2 -DapiKey=camel-secret-3");

        Assert.DoesNotContain("camel-secret-1", redacted);
        Assert.DoesNotContain("camel-secret-2", redacted);
        Assert.DoesNotContain("camel-secret-3", redacted);
        Assert.Equal(3, redacted.Split("[REDACTED]").Length - 1);
    }

    [Theory]
    [InlineData("CON")]
    [InlineData("con")]
    [InlineData("PRN")]
    [InlineData("AUX")]
    [InlineData("NUL")]
    [InlineData("nul")]
    [InlineData("COM1")]
    [InlineData("com9")]
    [InlineData("LPT1")]
    [InlineData("lpt9")]
    [InlineData("CON.txt")]
    [InlineData("nul.json")]
    [InlineData("COM1.profile")]
    [InlineData("1.20.1.")]
    [InlineData("con.extra.id")]
    public void Version_loader_rejects_windows_device_names_and_trailing_dot(string versionId)
    {
        Assert.Throws<MinecraftLaunchException>(() => VersionLoader.ValidateVersionId(versionId));
    }

    [Theory]
    [InlineData("1.21.4")]
    [InlineData("fabric-loader-0.16.9-1.20.1")]
    [InlineData("Console")]
    [InlineData("COM10")]
    [InlineData("LPT10")]
    [InlineData("nul-mod")]
    public void Version_loader_keeps_accepting_ordinary_ids(string versionId)
    {
        Assert.Equal(versionId, VersionLoader.ValidateVersionId(versionId));
    }
}
