using System.Text.Json;
using MofuCore.Launch;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 版本清单规范化（对照 HMCL LaunchManifestNormalizer / GameInstanceLibraryBuilder / GameComponentAnalyzer）：
/// 库去重与旧坐标淘汰（LWJGL2→3、icu4j、jna、oshi）、LaunchWrapper tweaker 修复、
/// Forge+OptiFine ModLauncher transformer、BootstrapLauncher ignoreList、LegacyFabric asm 冲突、
/// 旧 log4j-patch 清理。
/// </summary>
public sealed class LaunchManifestNormalizerTests : IDisposable
{
    private const string ForgeLegacyTweaker = "cpw.mods.fml.common.launcher.FMLTweaker";

    private const string ForgeNewTweaker = "net.minecraftforge.fml.common.launcher.FMLTweaker";

    private const string LiteLoaderTweaker = "com.mumfrey.liteloader.launch.LiteLoaderTweaker";

    private const string OptiFineTweaker = "optifine.OptiFineTweaker";

    private const string OptiFineForgeTweaker = "optifine.OptiFineForgeTweaker";

    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "test-data", "launch-normalizer-" + Guid.NewGuid().ToString("N"));

    public LaunchManifestNormalizerTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // ---------------------------------------------------------------- 去重与元数据

    [Fact]
    public void Highest_version_wins_and_stays_at_first_position()
    {
        LaunchProfile profile = NewProfile(
            Lib("g:a:1.0"),
            Lib("g:b:1.0"),
            Lib("g:a:1.2"),
            Lib("g:a:1.1"),
            Lib("g:c:3.0"));

        LaunchProfile result = LaunchManifestNormalizer.NormalizeLibraries(profile);

        Assert.Equal(["g:a:1.2", "g:b:1.0", "g:c:3.0"], Names(result));
        Assert.Equal(["g:a:1.0", "g:b:1.0", "g:a:1.2", "g:a:1.1", "g:c:3.0"], Names(profile));
    }

    [Fact]
    public void Equivalent_versions_keep_the_first_until_a_higher_version_appears()
    {
        LaunchProfile profile = NewProfile(Lib("g:a:1.0"), Lib("g:a:1.0.0"), Lib("g:a:1.0.1"));
        LaunchProfile result = LaunchManifestNormalizer.NormalizeLibraries(profile);
        Assert.Equal(["g:a:1.0.1"], Names(result));

        LaunchProfile onlyEquivalent = NewProfile(Lib("g:a:1.0"), Lib("g:a:1.0.0"), Lib("g:b:2.0"));
        LaunchProfile equivalentResult = LaunchManifestNormalizer.NormalizeLibraries(onlyEquivalent);
        Assert.Equal(["g:a:1.0", "g:b:2.0"], Names(equivalentResult));
    }

    [Fact]
    public void Richer_metadata_wins_same_version_in_either_order()
    {
        const string rich =
            """{"name":"g:a:1.0","downloads":{"artifact":{"sha1":"abc","url":"https://example.invalid/a.jar","size":100,"path":"g/a/1.0/a-1.0.jar"}}}""";

        LaunchProfile plainFirst = NewProfile(Lib("g:a:1.0"), Lib(rich));
        LaunchProfile plainFirstResult = LaunchManifestNormalizer.NormalizeLibraries(plainFirst);
        Assert.Single(plainFirstResult.Libraries);
        Assert.True(plainFirstResult.Libraries[0].TryGetProperty("downloads", out _));

        LaunchProfile richFirst = NewProfile(Lib(rich), Lib("g:a:1.0"));
        LaunchProfile richFirstResult = LaunchManifestNormalizer.NormalizeLibraries(richFirst);
        Assert.Single(richFirstResult.Libraries);
        Assert.True(richFirstResult.Libraries[0].TryGetProperty("downloads", out _));
    }

    [Fact]
    public void Metadata_rich_library_wins_even_when_listed_later()
    {
        const string rich =
            """{"name":"g:a:1.0","url":"https://example.invalid/maven","checksums":{"sha1":"abc"},"extract":{"exclude":["META-INF/"]}}""";
        LaunchProfile result = LaunchManifestNormalizer.NormalizeLibraries(NewProfile(Lib("g:a:1.0"), Lib(rich)));
        Assert.Single(result.Libraries);
        Assert.True(result.Libraries[0].TryGetProperty("checksums", out _));
    }

    [Fact]
    public void Classifier_and_extension_have_independent_versions()
    {
        LaunchProfile profile = NewProfile(
            Lib("g:a:1.0"),
            Lib("g:a:1.0:linux"),
            Lib("g:a:1.0@zip"),
            Lib("g:a:1.1:linux"),
            Lib("g:a:1.0@pom"));

        LaunchProfile result = LaunchManifestNormalizer.NormalizeLibraries(profile);

        Assert.Equal(["g:a:1.0", "g:a:1.1:linux", "g:a:1.0@zip", "g:a:1.0@pom"], Names(result));
    }

    [Fact]
    public void Legacy_lwjgl2_natives_deduplicate_by_current_os()
    {
        string natives = OperatingSystem == "windows" ? "natives-windows" : OperatingSystem == "osx" ? "natives-osx" : "natives-linux";
        string json = "{\"name\":\"org.lwjgl.lwjgl:lwjgl-platform:2.9.2\",\"natives\":{\"" + OperatingSystem + "\":\"" + natives + "\"}}";
        string newer = "{\"name\":\"org.lwjgl.lwjgl:lwjgl-platform:2.9.4\",\"natives\":{\"" + OperatingSystem + "\":\"" + natives + "\"}}";

        LaunchProfile result = LaunchManifestNormalizer.NormalizeLibraries(NewProfile(Lib(json), Lib(newer)));
        Assert.Single(result.Libraries);
        Assert.Equal("org.lwjgl.lwjgl:lwjgl-platform:2.9.4", NameOf(result.Libraries[0]));
    }

    [Fact]
    public void Libraries_not_applicable_to_current_environment_are_left_untouched()
    {
        string otherOs = OperatingSystem == "windows" ? "linux" : "windows";
        string foreign = "{\"name\":\"g:nativeonly:1.0\",\"rules\":[{\"action\":\"allow\",\"os\":{\"name\":\"" + otherOs + "\"}}]}";
        LaunchProfile profile = NewProfile(Lib(foreign), Lib("g:nativeonly:2.0"), Lib("g:nativeonly:1.0"));

        LaunchProfile result = LaunchManifestNormalizer.NormalizeLibraries(profile);

        Assert.Equal(2, result.Libraries.Count);
        Assert.Equal($"g:nativeonly:1.0(rules:{otherOs})", Describe(result.Libraries[0]));
        Assert.Equal("g:nativeonly:2.0", NameOf(result.Libraries[1]));
    }

    // ---------------------------------------------------------------- 旧坐标淘汰

    [Fact]
    public void Lwjgl3_supersedes_the_whole_lwjgl2_group()
    {
        LaunchProfile profile = NewProfile(
            Lib("org.lwjgl.lwjgl:lwjgl:2.9.4"),
            Lib("""{"name":"org.lwjgl.lwjgl:lwjgl-platform:2.9.4","natives":{"windows":"natives-windows","linux":"natives-linux","osx":"natives-osx"}}"""),
            Lib("org.lwjgl:lwjgl:3.3.3"),
            Lib("org.lwjgl:lwjgl:3.3.3:natives-windows"));

        LaunchProfile result = LaunchManifestNormalizer.NormalizeLibraries(profile);

        Assert.Equal(["org.lwjgl:lwjgl:3.3.3", "org.lwjgl:lwjgl:3.3.3:natives-windows"], Names(result));
    }

    [Fact]
    public void Lwjgl2_is_kept_without_an_active_lwjgl3_successor()
    {
        LaunchProfile profile = NewProfile(
            Lib("org.lwjgl.lwjgl:lwjgl:2.9.4"),
            Lib("""{"name":"org.lwjgl.lwjgl:lwjgl-platform:2.9.4","natives":{"windows":"natives-windows","linux":"natives-linux","osx":"natives-osx"}}"""));

        LaunchProfile result = LaunchManifestNormalizer.NormalizeLibraries(profile);

        Assert.Equal(2, result.Libraries.Count);
    }

    [Fact]
    public void Icu4j_core_mojang_is_superseded_by_active_icu4j_at_same_or_higher_version()
    {
        LaunchProfile superseded = LaunchManifestNormalizer.NormalizeLibraries(NewProfile(
            Lib("com.ibm.icu:icu4j-core-mojang:51.2"),
            Lib("com.ibm.icu:icu4j:51.2")));
        Assert.Equal(["com.ibm.icu:icu4j:51.2"], Names(superseded));

        LaunchProfile kept = LaunchManifestNormalizer.NormalizeLibraries(NewProfile(
            Lib("com.ibm.icu:icu4j-core-mojang:51.2"),
            Lib("com.ibm.icu:icu4j:51.1")));
        Assert.Equal(["com.ibm.icu:icu4j-core-mojang:51.2", "com.ibm.icu:icu4j:51.1"], Names(kept));
    }

    [Fact]
    public void Jna_platform_is_superseded_by_jna_platform()
    {
        LaunchProfile profile = NewProfile(
            Lib("net.java.dev.jna:platform:3.4.0"),
            Lib("net.java.dev.jna:jna-platform:5.6.0"),
            Lib("net.java.dev.jna:jna:5.6.0"));

        LaunchProfile result = LaunchManifestNormalizer.NormalizeLibraries(profile);

        Assert.Equal(["net.java.dev.jna:jna-platform:5.6.0", "net.java.dev.jna:jna:5.6.0"], Names(result));
    }

    [Theory]
    [InlineData("com.github.oshi:oshi-core:6.11.0")]
    [InlineData("com.github.oshi:oshi-core-java11:6.11.0")]
    [InlineData("com.github.oshi:oshi-core-java25:6.11.0")]
    [InlineData("com.github.oshi:oshi-common:6.6.5")]
    public void Old_oshi_core_is_superseded_by_modern_oshi_coordinates(string successor)
    {
        LaunchProfile result = LaunchManifestNormalizer.NormalizeLibraries(NewProfile(
            Lib("oshi-project:oshi-core:6.6.5"),
            Lib(successor)));

        Assert.Equal([successor], Names(result));
    }

    [Theory]
    [InlineData("com.github.oshi:oshi-core:6.12.0")]
    [InlineData("com.github.oshi:oshi-core-java11:6.12.0")]
    [InlineData("com.github.oshi:oshi-core-java25:6.12.0")]
    [InlineData("com.github.oshi:oshi-common:6.5.0")]
    public void Old_oshi_core_is_kept_at_and_after_the_6_12_0_split_or_old_common(string successor)
    {
        LaunchProfile result = LaunchManifestNormalizer.NormalizeLibraries(NewProfile(
            Lib("oshi-project:oshi-core:6.6.5"),
            Lib(successor)));

        Assert.Equal(["oshi-project:oshi-core:6.6.5", successor], Names(result));
    }

    // ---------------------------------------------------------------- LaunchWrapper tweaker 修复

    [Fact]
    public void Forge_and_optifine_tweakers_are_repaired_and_reserved_at_front_of_legacy_arguments()
    {
        LaunchProfile profile = NewProfile(
            [
                Lib("net.minecraftforge:forge:1.12.2-14.23.5.2859"),
                Lib("optifine:OptiFine:1.12.2_HD_U_G5"),
            ],
            legacyArgs: $"--username Steve --tweakClass {OptiFineTweaker} --tweakClass {ForgeLegacyTweaker}");

        LaunchProfile result = LaunchManifestNormalizer.RepairForLaunch(profile);

        Assert.Equal(
            ["--tweakClass", ForgeLegacyTweaker, "--tweakClass", OptiFineForgeTweaker, "--username", "Steve"],
            CommandLineTokenizer.Split(result.LegacyGameArguments!));
        Assert.Equal(LaunchManifestNormalizer.LaunchWrapperMain, result.MainClass);
    }

    [Fact]
    public void Forge_and_liteloader_tweakers_are_reserved_at_front_of_legacy_arguments()
    {
        LaunchProfile profile = NewProfile(
            [Lib("net.minecraftforge:forge:1.12.2-14.23.5.2859"), Lib("com.mumfrey:liteloader:1.12.2-R0.1-SNAPSHOT")],
            legacyArgs: $"--username Steve --tweakClass {LiteLoaderTweaker} --tweakClass {ForgeLegacyTweaker}");

        LaunchProfile result = LaunchManifestNormalizer.RepairForLaunch(profile);

        Assert.Equal(
            ["--tweakClass", ForgeLegacyTweaker, "--tweakClass", LiteLoaderTweaker, "--username", "Steve"],
            CommandLineTokenizer.Split(result.LegacyGameArguments!));
    }

    [Fact]
    public void Liteloader_and_optifine_convert_optifine_tweaker_without_forge()
    {
        LaunchProfile profile = NewProfile(
            [
                Lib("com.mumfrey:liteloader:1.12.2-R0.1-SNAPSHOT"),
                Lib("optifine:OptiFine:1.12.2_HD_U_G5"),
            ],
            legacyArgs: $"--username Steve --tweakClass {OptiFineTweaker} --tweakClass {LiteLoaderTweaker}");

        LaunchProfile result = LaunchManifestNormalizer.RepairForLaunch(profile);

        Assert.Equal(
            ["--tweakClass", OptiFineForgeTweaker, "--tweakClass", LiteLoaderTweaker, "--username", "Steve"],
            CommandLineTokenizer.Split(result.LegacyGameArguments!));
    }

    [Fact]
    public void Absent_forge_does_not_get_a_tweaker_added()
    {
        LaunchProfile profile = NewProfile(
            [Lib("optifine:OptiFine:1.12.2_HD_U_G5")],
            legacyArgs: $"--username Steve --tweakClass {OptiFineTweaker}");

        LaunchProfile result = LaunchManifestNormalizer.RepairForLaunch(profile);

        Assert.Equal(
            ["--username", "Steve", "--tweakClass", OptiFineTweaker],
            CommandLineTokenizer.Split(result.LegacyGameArguments!));
    }

    [Fact]
    public void Standalone_optifine_forge_tweaker_is_converted_to_plain_tweaker()
    {
        LaunchProfile profile = NewProfile(
            [Lib("optifine:OptiFine:1.12.2_HD_U_G5")],
            legacyArgs: $"--username Steve --tweakClass {OptiFineForgeTweaker}");

        LaunchProfile result = LaunchManifestNormalizer.RepairForLaunch(profile);

        Assert.Equal(
            ["--tweakClass", OptiFineTweaker, "--username", "Steve"],
            CommandLineTokenizer.Split(result.LegacyGameArguments!));
    }

    [Fact]
    public void Stale_tweakers_are_removed_when_libraries_do_not_support_them()
    {
        LaunchProfile profile = NewProfile(
            [Lib("com.example:unrelated:1.0")],
            legacyArgs: $"--username Steve --tweakClass {ForgeLegacyTweaker} --tweakClass {ForgeNewTweaker} " +
                        $"--tweakClass {OptiFineTweaker} --tweakClass {OptiFineForgeTweaker} --tweakClass {LiteLoaderTweaker}");

        LaunchProfile result = LaunchManifestNormalizer.RepairForLaunch(profile);

        Assert.Equal(["--username", "Steve"], CommandLineTokenizer.Split(result.LegacyGameArguments!));
    }

    [Fact]
    public void Modern_game_arguments_tweaker_is_moved_to_other_arguments_when_forge_present()
    {
        LaunchProfile profile = NewProfile(
            [Lib("net.minecraftforge:forge:1.12.2-14.23.5.2859")],
            gameArgs: JsonStrings("""["--username","Steve","--tweakClass","cpw.mods.fml.common.launcher.FMLTweaker"]"""));

        LaunchProfile result = LaunchManifestNormalizer.RepairForLaunch(profile);

        Assert.Equal(
            ["--tweakClass", ForgeLegacyTweaker, "--username", "Steve"],
            result.GameArguments.Select(static element => element.GetString()!).ToArray());
    }

    [Fact]
    public void Conditional_tweak_objects_are_not_treated_as_tweakclass()
    {
        const string conditional =
            """{"rules":[{"action":"allow","os":{"name":"windows"}}],"value":["--tweakClass","cpw.mods.fml.common.launcher.FMLTweaker"]}""";
        LaunchProfile profile = NewProfile(
            [Lib("net.minecraftforge:forge:1.12.2-14.23.5.2859")],
            gameArgs: JsonStrings($"[{conditional}]"));

        LaunchProfile result = LaunchManifestNormalizer.RepairForLaunch(profile);

        Assert.Single(result.GameArguments);
        Assert.Equal(JsonValueKind.Object, result.GameArguments[0].ValueKind);
    }

    // ---------------------------------------------------------------- Forge + OptiFine on ModLauncher

    [Fact]
    public void Forge_plus_optifine_on_modlauncher_appends_transformer_candidates()
    {
        LaunchProfile profile = NewProfile(
            [
                Lib("net.minecraftforge:forge:1.16.5-36.2.39"),
                Lib("optifine:OptiFine:1.16.5_HD_U_G8"),
            ],
            mainClass: LaunchManifestNormalizer.ModLauncherMain,
            jvmArgs: JsonStrings("""["-DignoreList=bootstraplauncher,securejarhandler"]"""));

        LaunchProfile result = LaunchManifestNormalizer.RepairForLaunch(profile);

        string[] jvm = result.JvmArguments.Select(static element => element.GetString()!).ToArray();
        Assert.Contains(
            "-Dhmcl.transformer.candidates=${library_directory}/optifine/OptiFine/1.16.5_HD_U_G8/OptiFine-1.16.5_HD_U_G8.jar",
            jvm);
        Assert.Equal(3, result.Libraries.Count);
        Assert.Contains(LaunchTransformerDiscoveryService.Coordinate, Names(result));

        // 幂等：再跑一次不会重复追加。
        LaunchProfile again = LaunchManifestNormalizer.RepairForLaunch(result);
        Assert.Equal(jvm.Length, again.JvmArguments.Count);
        Assert.Equal(3, again.Libraries.Count);
    }

    [Fact]
    public void Transformer_discovery_service_is_added_even_when_jar_is_not_installed_yet()
    {
        LaunchProfile missingJar = NewProfile(
            [Lib("net.minecraftforge:forge:1.16.5-36.2.39"), Lib("optifine:OptiFine:1.16.5_HD_U_G8")],
            mainClass: LaunchManifestNormalizer.ModLauncherMain,
            minecraftDirectory: _root);
        LaunchProfile repaired = LaunchManifestNormalizer.RepairForLaunch(missingJar);
        Assert.Equal(3, repaired.Libraries.Count);
        Assert.Contains(LaunchTransformerDiscoveryService.Coordinate, Names(repaired));
        Assert.False(File.Exists(Path.Combine(_root, "libraries", LaunchTransformerDiscoveryService.RelativePath)));

        // 已显式带 service 的清单不重复追加。
        LaunchProfile explicitService = LaunchManifestNormalizer.RepairForLaunch(
            NewProfile(
                [
                    Lib("net.minecraftforge:forge:1.16.5-36.2.39"),
                    Lib("optifine:OptiFine:1.16.5_HD_U_G8"),
                    Lib(LaunchTransformerDiscoveryService.Coordinate),
                ],
                mainClass: LaunchManifestNormalizer.ModLauncherMain,
                minecraftDirectory: _root));
        Assert.Equal(1, explicitService.Libraries.Count(library => NameOf(library) == LaunchTransformerDiscoveryService.Coordinate));
        Assert.Equal(3, explicitService.Libraries.Count);
    }

    [Fact]
    public async Task Embedded_transformer_discovery_service_is_extracted_idempotently_and_resolved_on_classpath()
    {
        LaunchProfile repaired = LaunchManifestNormalizer.RepairForLaunch(
            NewProfile(
                [Lib("net.minecraftforge:forge:1.16.5-36.2.39"), Lib("optifine:OptiFine:1.16.5_HD_U_G8")],
                mainClass: LaunchManifestNormalizer.ModLauncherMain,
                minecraftDirectory: _root));

        string? target = await LaunchTransformerDiscoveryService.EnsureExtractedAsync(repaired);
        string expectedPath = Path.Combine(_root, "libraries", LaunchTransformerDiscoveryService.RelativePath);
        Assert.Equal(expectedPath, target);
        byte[] written = await File.ReadAllBytesAsync(expectedPath);

        await using Stream? expectedStream = typeof(LaunchTransformerDiscoveryService).Assembly
            .GetManifestResourceStream(LaunchTransformerDiscoveryService.ResourceName);
        Assert.NotNull(expectedStream);
        using MemoryStream expected = new();
        await expectedStream.CopyToAsync(expected);
        Assert.Equal(expected.ToArray(), written);

        // 内嵌 jar 必须是 ModLauncher 可发现的 Java 8 服务提供者，而不是占位文件。
        using (System.IO.Compression.ZipArchive archive = System.IO.Compression.ZipFile.OpenRead(expectedPath))
        {
            Assert.Contains(archive.Entries, entry => entry.FullName ==
                "META-INF/services/cpw.mods.modlauncher.serviceapi.ITransformerDiscoveryService");
            Assert.Contains(archive.Entries, entry => entry.FullName ==
                "org/jackhuang/hmcl/HMCLTransformerDiscoveryService.class");
        }

        // 文件内容已经一致时不重写（保留时间戳）。
        DateTime marker = new(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(expectedPath, marker);
        Assert.Equal(expectedPath, await LaunchTransformerDiscoveryService.EnsureExtractedAsync(repaired));
        Assert.Equal(marker, File.GetLastWriteTimeUtc(expectedPath));

        // 被截断或篡改的 jar 会被内嵌副本原子修复，不留下临时文件。
        await File.WriteAllBytesAsync(expectedPath, [0x50, 0x4B]);
        Assert.Equal(expectedPath, await LaunchTransformerDiscoveryService.EnsureExtractedAsync(repaired));
        Assert.Equal(written, await File.ReadAllBytesAsync(expectedPath));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(expectedPath)!, "*.tmp-*"));

        // 模拟新装的 Forge + OptiFine：没有旧 jar 时也能通过启动前 classpath 解析。
        string libraries = Path.Combine(_root, "libraries");
        foreach (string relative in new[]
        {
            "net/minecraftforge/forge/1.16.5-36.2.39/forge-1.16.5-36.2.39.jar",
            "optifine/OptiFine/1.16.5_HD_U_G8/OptiFine-1.16.5_HD_U_G8.jar",
        })
        {
            string path = Path.Combine(libraries, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, [0x50, 0x4B]);
        }
        string clientDirectory = Path.Combine(_root, "versions", repaired.ClientJarVersionId);
        Directory.CreateDirectory(clientDirectory);
        await File.WriteAllBytesAsync(Path.Combine(clientDirectory, repaired.ClientJarVersionId + ".jar"), [0x50, 0x4B]);

        MofuCore.Download.Minecraft.ResolvedLibraries resolved = await new MofuCore.Download.Minecraft.LibraryResolver()
            .ResolveAsync(repaired, _root, MinecraftRuleEvaluator.CreateDefaultFeatures(false));
        Assert.Contains(expectedPath, resolved.Classpath);

        // 非 Forge + OptiFine 档案不写任何文件。
        LaunchProfile vanilla = LaunchManifestNormalizer.RepairForLaunch(NewProfile([Lib("g:a:1.0")], minecraftDirectory: _root));
        Assert.Null(await LaunchTransformerDiscoveryService.EnsureExtractedAsync(vanilla));
    }

    [Fact]
    public void Modlauncher_without_forge_and_optifine_is_unchanged()
    {
        LaunchProfile profile = NewProfile(
            [Lib("net.minecraftforge:forge:1.20.1-47.2.0"), Lib("net.optifine:OptiFine:1.20.1_HD_U_I6")],
            mainClass: LaunchManifestNormalizer.ModLauncherMain);
        LaunchProfile result = LaunchManifestNormalizer.RepairForLaunch(profile);
        Assert.Empty(result.JvmArguments);
        Assert.Equal(["net.minecraftforge:forge:1.20.1-47.2.0", "net.optifine:OptiFine:1.20.1_HD_U_I6"], Names(result));
    }

    // ---------------------------------------------------------------- BootstrapLauncher

    [Fact]
    public void Bootstrap_launcher_from_0_1_17_appends_primary_jar_name_to_ignore_list()
    {
        LaunchProfile profile = NewProfile(
            [
                Lib("net.minecraftforge:forge:1.17.1-37.0.104"),
                Lib("cpw.mods:bootstraplauncher:0.1.17"),
            ],
            mainClass: LaunchManifestNormalizer.BootstrapLauncherMain,
            jvmArgs: JsonStrings("""["-DignoreList=bootstraplauncher,securejarhandler","-Djava.library.path=x"]"""));

        LaunchProfile result = LaunchManifestNormalizer.RepairForLaunch(profile);

        string[] jvm = result.JvmArguments.Select(static element => element.GetString()!).ToArray();
        Assert.Equal(["-DignoreList=bootstraplauncher,securejarhandler,${primary_jar_name}", "-Djava.library.path=x"], jvm);

        LaunchProfile again = LaunchManifestNormalizer.RepairForLaunch(result);
        Assert.Equal(jvm, again.JvmArguments.Select(static element => element.GetString()!).ToArray());
    }

    [Fact]
    public void Bootstrap_launcher_ignore_list_is_not_duplicated_or_patched_before_0_1_17()
    {
        LaunchProfile already = NewProfile(
            [Lib("net.minecraftforge:forge:1.17.1-37.0.104"), Lib("cpw.mods:bootstraplauncher:0.1.17")],
            mainClass: LaunchManifestNormalizer.BootstrapLauncherMain,
            jvmArgs: JsonStrings("""["-DignoreList=a,${primary_jar_name}"]"""));
        LaunchProfile alreadyResult = LaunchManifestNormalizer.RepairForLaunch(already);
        Assert.Equal(["-DignoreList=a,${primary_jar_name}"],
            alreadyResult.JvmArguments.Select(static element => element.GetString()!).ToArray());

        LaunchProfile old = NewProfile(
            [Lib("net.minecraftforge:forge:1.17.1-37.0.104"), Lib("cpw.mods:bootstraplauncher:0.1.16")],
            mainClass: LaunchManifestNormalizer.BootstrapLauncherMain,
            jvmArgs: JsonStrings("""["-DignoreList=a,b"]"""));
        LaunchProfile oldResult = LaunchManifestNormalizer.RepairForLaunch(old);
        Assert.Equal(["-DignoreList=a,b"], oldResult.JvmArguments.Select(static element => element.GetString()!).ToArray());
    }

    [Fact]
    public void Neoforge_bootstrap_launcher_ignore_list_is_patched()
    {
        LaunchProfile profile = NewProfile(
            [
                Lib("net.neoforged.fancymodloader:loader:2.0.0"),
                Lib("cpw.mods:bootstraplauncher:0.1.20"),
            ],
            mainClass: LaunchManifestNormalizer.BootstrapLauncherMain,
            jvmArgs: JsonStrings("""["-DignoreList=bootstraplauncher"]"""));

        LaunchProfile result = LaunchManifestNormalizer.RepairForLaunch(profile);

        Assert.Equal(["-DignoreList=bootstraplauncher,${primary_jar_name}"],
            result.JvmArguments.Select(static element => element.GetString()!).ToArray());
    }

    // ---------------------------------------------------------------- LegacyFabric asm 冲突

    [Fact]
    public void Legacy_fabric_removes_asm_all_but_keeps_asm()
    {
        LaunchProfile profile = NewProfile(
            [
                Lib("net.fabricmc:fabric-loader:0.14.21"),
                Lib("net.legacyfabric:legacy-fabric-api-base:1.0"),
                Lib("org.ow2.asm:asm:9.5"),
                Lib("org.ow2.asm:asm-all:5.2"),
            ],
            mainClass: "net.fabricmc.loader.impl.launch.knot.KnotClient");

        LaunchProfile result = LaunchManifestNormalizer.RepairForLaunch(profile);

        Assert.Equal(
            ["net.fabricmc:fabric-loader:0.14.21", "net.legacyfabric:legacy-fabric-api-base:1.0", "org.ow2.asm:asm:9.5"],
            Names(result));
    }

    [Fact]
    public void Non_legacy_fabric_keeps_asm_all()
    {
        LaunchProfile profile = NewProfile(
            [Lib("net.fabricmc:fabric-loader:0.14.21"), Lib("org.ow2.asm:asm-all:5.2")],
            mainClass: "net.fabricmc.loader.impl.launch.knot.KnotClient");

        LaunchProfile result = LaunchManifestNormalizer.RepairForLaunch(profile);

        Assert.Equal(["net.fabricmc:fabric-loader:0.14.21", "org.ow2.asm:asm-all:5.2"], Names(result));
    }

    // ---------------------------------------------------------------- log4j-patch 清理

    [Fact]
    public void Legacy_log4j_patch_libraries_are_removed()
    {
        LaunchProfile profile = NewProfile(
            [
                Lib("org.glavo:log4j-patch:1.0"),
                Lib("org.glavo:log4j-patch-beta9:1.0"),
                Lib("org.glavo:log4j-patch:2.0"),
                Lib("org.glavo:other:1.0"),
                Lib("com.example:log4j-patch:1.0"),
            ],
            mainClass: "net.minecraft.client.main.Main");

        LaunchProfile result = LaunchManifestNormalizer.RepairForLaunch(profile);

        Assert.Equal(["org.glavo:other:1.0", "com.example:log4j-patch:1.0"], Names(result));
    }

    // ---------------------------------------------------------------- 不可变性与快捷返回

    [Fact]
    public void Repair_does_not_mutate_the_input_profile()
    {
        LaunchProfile profile = NewProfile(
            [Lib("org.lwjgl.lwjgl:lwjgl:2.9.4"), Lib("org.lwjgl:lwjgl:3.3.3")],
            mainClass: "net.minecraft.client.main.Main");
        IReadOnlyList<JsonElement> original = profile.Libraries;

        LaunchProfile result = LaunchManifestNormalizer.RepairForLaunch(profile);

        Assert.NotSame(profile, result);
        Assert.Same(original, profile.Libraries);
        Assert.Equal(2, profile.Libraries.Count);
        Assert.Equal(["org.lwjgl:lwjgl:3.3.3"], Names(result));
    }

    [Fact]
    public void Already_normalized_profile_is_returned_as_same_instance()
    {
        LaunchProfile profile = NewProfile(
            [Lib("g:a:1.0"), Lib("g:b:1.0")],
            mainClass: "net.minecraft.client.main.Main");
        Assert.Same(profile, LaunchManifestNormalizer.RepairForLaunch(profile));
    }

    // ---------------------------------------------------------------- helpers

    private static string OperatingSystem => MinecraftRuleEvaluator.OperatingSystemName;

    private static JsonElement Lib(string name)
    {
        if (name.StartsWith('{'))
        {
            using JsonDocument document = JsonDocument.Parse(name);
            return document.RootElement.Clone();
        }

        using JsonDocument simple = JsonDocument.Parse($$"""{"name":"{{name}}"}""");
        return simple.RootElement.Clone();
    }

    private static List<JsonElement> JsonStrings(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.EnumerateArray().Select(static element => element.Clone()).ToList();
    }

    private static LaunchProfile NewProfile(params JsonElement[] libraries)
        => NewProfile((IEnumerable<JsonElement>)libraries);

    private static LaunchProfile NewProfile(
        IEnumerable<JsonElement> libraries,
        string mainClass = LaunchManifestNormalizer.LaunchWrapperMain,
        string? legacyArgs = null,
        IEnumerable<JsonElement>? gameArgs = null,
        IEnumerable<JsonElement>? jvmArgs = null,
        string? minecraftDirectory = null)
    {
        return new LaunchProfile
        {
            Id = "instance",
            MinecraftDirectory = minecraftDirectory ?? string.Empty,
            MainClass = mainClass,
            ClientJarVersionId = "1.20.1",
            LegacyGameArguments = legacyArgs ?? string.Empty,
            Libraries = libraries.ToList(),
            GameArguments = gameArgs?.ToList() ?? [],
            JvmArguments = jvmArgs?.ToList() ?? [],
        };
    }

    private static string? NameOf(JsonElement library)
        => library.TryGetProperty("name", out JsonElement name) && name.ValueKind == JsonValueKind.String
            ? name.GetString()
            : null;

    private static List<string> Names(LaunchProfile profile)
        => profile.Libraries.Select(library => NameOf(library)!).ToList();

    private static string Describe(JsonElement library)
        => library.TryGetProperty("name", out JsonElement name) &&
           library.TryGetProperty("rules", out JsonElement rules)
            ? $"{name.GetString()}(rules:{rules[0].GetProperty("os").GetProperty("name").GetString()})"
            : NameOf(library) ?? string.Empty;
}
