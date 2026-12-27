using System.Text.Json;
using MofuCore.Account;
using MofuCore.Launch;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// HMCL DefaultLauncher 对 BootstrapLauncher &lt; 0.1.17 的 ignoreList 修正：
/// 把按文件名子串匹配的短词改写为本次真正使用的类路径精确路径，避免游戏目录含 asm 等字样时误忽略库。
/// </summary>
public sealed class LaunchLegacyBootstrapTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "test-data", "legacy-bootstrap-" + Guid.NewGuid().ToString("N"));

    public LaunchLegacyBootstrapTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void Old_bootstrap_launcher_rewrites_substrings_to_exact_classpath_paths()
    {
        string libs = Path.Combine(_root, "libraries");
        string asm = Path.Combine(libs, "org", "ow2", "asm", "asm", "9.5", "asm-9.5.jar");
        string boot = Path.Combine(libs, "cpw", "mods", "bootstraplauncher", "0.1.16", "bootstraplauncher-0.1.16.jar");
        string clientExtra = Path.Combine(libs, "net", "minecraft", "client", "client-extra", "1.17.1", "client-extra-1.17.1.jar");
        string externalAsm = Path.Combine(_root, "asm-cache", "vendor", "asm-helper.jar");
        string directoryOnlyMatch = Path.Combine(libs, "asm", "foo-1.0.jar");
        string unrelated = Path.Combine(libs, "org", "slf4j", "slf4j-api", "2.0.9", "slf4j-api-2.0.9.jar");
        string primary = Path.Combine(_root, "versions", "client-1.17.1", "client-1.17.1.jar");
        LaunchProfile profile = Profile("net.minecraftforge:forge:1.17.1-37.0.104", "cpw.mods:bootstraplauncher:0.1.16");
        // 游戏目录故意含 asm：旧实现的整条类路径 matches("asm") 会忽略所有路径含 asm 的库。
        string gameDir = Path.Combine(_root, "users", "asm");
        string[] classpath = [unrelated, primary, asm, boot, clientExtra, externalAsm, directoryOnlyMatch];

        IReadOnlyList<string> args = Build(profile, new MinecraftLaunchOptions { MinecraftDirectory = _root }, classpath, gameDir);

        string expected = "-DignoreList=" + string.Join(",", primary, asm, boot, clientExtra, externalAsm);
        Assert.Contains(expected, args);
        string ignore = Assert.Single(args, a => a.StartsWith("-DignoreList=", StringComparison.Ordinal));
        Assert.DoesNotContain("${", ignore);
        Assert.DoesNotContain(directoryOnlyMatch, ignore);
        Assert.DoesNotContain(unrelated, ignore);
        Assert.Equal(1, ignore["-DignoreList=".Length..].Split(',').Count(part => part == primary));
    }

    [Fact]
    public void Neoforge_old_bootstrap_uses_the_same_exact_rewrite()
    {
        string libs = Path.Combine(_root, "libraries");
        string boot = Path.Combine(libs, "cpw", "mods", "bootstraplauncher", "0.1.12", "bootstraplauncher-0.1.12.jar");
        string secureJar = Path.Combine(libs, "cpw", "mods", "securejarhandler", "0.9", "securejarhandler-0.9.jar");
        string primary = Path.Combine(_root, "versions", "client-1.17.1", "client-1.17.1.jar");
        LaunchProfile profile = Profile("net.neoforged.fancymodloader:loader:1.0.0", "cpw.mods:bootstraplauncher:0.1.12", "securejarhandler,bootstraplauncher,missing");
        IReadOnlyList<string> args = Build(profile, new MinecraftLaunchOptions { MinecraftDirectory = _root }, [secureJar, boot, primary]);
        Assert.Contains("-DignoreList=" + string.Join(",", primary, secureJar, boot), args);
    }

    [Theory]
    [InlineData("cpw.mods:bootstraplauncher:0.1.17", LaunchManifestNormalizer.BootstrapLauncherMain)]
    [InlineData("cpw.mods:bootstraplauncher:0.1.20", LaunchManifestNormalizer.BootstrapLauncherMain)]
    [InlineData("cpw.mods:bootstraplauncher:0.1.16", "net.minecraft.client.Minecraft")]
    public void New_bootstrap_or_other_main_classes_keep_the_manifest_value(string bootstrap, string mainClass)
    {
        LaunchProfile profile = Profile("net.minecraftforge:forge:1.17.1-37.0.104", bootstrap, mainClass: mainClass);
        IReadOnlyList<string> args = Build(profile, new MinecraftLaunchOptions { MinecraftDirectory = _root }, [Path.Combine(_root, "libraries", "asm-9.5.jar")]);
        Assert.Contains("-DignoreList=bootstraplauncher,asm,client-extra", args);
    }

    [Fact]
    public void Non_loader_profiles_are_not_rewritten()
    {
        LaunchProfile profile = Profile("net.fabricmc:fabric-loader:0.15.0", "cpw.mods:bootstraplauncher:0.1.16");
        IReadOnlyList<string> args = Build(profile, new MinecraftLaunchOptions { MinecraftDirectory = _root }, [Path.Combine(_root, "libraries", "asm-9.5.jar")]);
        Assert.Contains("-DignoreList=bootstraplauncher,asm,client-extra", args);
    }

    [Fact]
    public void User_supplied_ignore_list_is_not_rewritten()
    {
        string lib = Path.Combine(_root, "libraries", "asm-9.5.jar");
        string primary = Path.Combine(_root, "versions", "client-1.17.1", "client-1.17.1.jar");
        LaunchProfile profile = Profile("net.minecraftforge:forge:1.17.1-37.0.104", "cpw.mods:bootstraplauncher:0.1.16");
        MinecraftLaunchOptions options = new() { MinecraftDirectory = _root };
        options.AdditionalJvmArguments.Add("-DignoreList=asm,user-token");
        IReadOnlyList<string> args = Build(profile, options, [lib]);
        Assert.Contains("-DignoreList=asm,user-token", args);
        Assert.Contains("-DignoreList=" + string.Join(",", primary, lib), args);
        Assert.DoesNotContain("{primary_jar}", string.Join(' ', args));
    }

    private LaunchProfile Profile(string forge, string bootstrap, string ignore = "bootstraplauncher,asm,client-extra",
        string mainClass = LaunchManifestNormalizer.BootstrapLauncherMain)
    {
        using JsonDocument arguments = JsonDocument.Parse("[" + JsonSerializer.Serialize("-DignoreList=" + ignore) + ",\"-cp\",\"${classpath}\"]");
        using JsonDocument games = JsonDocument.Parse("[\"--username\",\"${auth_player_name}\"]");
        return new LaunchProfile
        {
            Id = "legacy-bootstrap",
            MinecraftDirectory = _root,
            ClientVersion = "1.17.1",
            ClientJarVersionId = "client-1.17.1",
            AssetsId = "1.17",
            VersionType = "release",
            MainClass = mainClass,
            JvmArguments = arguments.RootElement.EnumerateArray().Select(element => element.Clone()).ToList(),
            GameArguments = games.RootElement.EnumerateArray().Select(element => element.Clone()).ToList(),
            Libraries = [Lib(forge), Lib(bootstrap)],
        };
    }

    private static JsonElement Lib(string name) => JsonSerializer.SerializeToElement(new { name });

    private static IReadOnlyList<string> Build(LaunchProfile profile, MinecraftLaunchOptions options,
        IReadOnlyList<string> classpath, string? gameDirectory = null)
    {
        options.WindowWidth = 854;
        options.WindowHeight = 480;
        options.LauncherName = "Mofumofu";
        options.LauncherVersion = "test";
        options.MinimumMemoryMb = 512;
        options.MaximumMemoryMb = 1024;
        options.JvmTuning = MinecraftArgumentBuilder.TuningOff;
        return new MinecraftArgumentBuilder().Build(profile, options, OfflineAccount.Create("Tester"),
            Path.Combine(options.MinecraftDirectory, "natives"), classpath, profile.MainClass,
            gameDirectory: gameDirectory ?? Path.Combine(options.MinecraftDirectory, "game"));
    }
}
