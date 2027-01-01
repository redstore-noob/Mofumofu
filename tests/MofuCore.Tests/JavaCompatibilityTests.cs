using System.Text.Json;
using MofuCore.Launch;
using Xunit;

namespace MofuCore.Tests;

/// <summary>Java 版本兼容规则：对照 HMCL 的最低版本表与 LaunchWrapper 的 Java 8 上限。</summary>
public sealed class JavaCompatibilityTests
{
    [Theory]
    [InlineData("openjdk version \"21.0.2\"", 21)]
    [InlineData("openjdk version 25.0.1", 25)]
    [InlineData("JAVA VERSION \"1.8.0_442\"", 8)]
    public void Launcher_recognizes_the_same_java_version_formats_as_settings(string output, int expected)
    {
        Assert.Equal(expected, JavaRuntimeLocator.ParseJavaMajorVersion(output));
    }

    [Theory]
    [InlineData("1.7.10", 8)]
    [InlineData("1.12.2", 8)]
    [InlineData("1.16.5", 8)]
    [InlineData("1.17", 16)]
    [InlineData("1.17.1", 16)]
    [InlineData("1.18", 17)]
    [InlineData("1.20.4", 17)]
    [InlineData("1.20.5", 21)]
    [InlineData("1.20.5-pre1", 21)]
    [InlineData("1.21.1", 21)]
    [InlineData("26.1", 25)]
    [InlineData("26.1.1", 25)]
    [InlineData("26.1-snapshot-1", 25)]
    [InlineData("26.2", 25)]
    public void Minimum_java_matches_hmcl_table(string gameVersion, int expected)
    {
        Assert.Equal(expected, JavaCompatibility.GetMinimumJavaMajor(gameVersion));
    }

    [Theory]
    [InlineData("1.12.2-forge-14.23.5.2859", 8)]
    [InlineData("forge-1.12.2-14.23.5.2859", 8)]
    [InlineData("fabric-loader-0.15.11-1.20.1", 17)]
    [InlineData("fabric-loader-0.26.1-1.21.1", 21)]
    [InlineData("1.20.1-forge-47.2.0", 17)]
    [InlineData("neoforge-26.1.0.1", 25)]
    [InlineData("b1.7.3", 8)]
    public void Minimum_java_is_extracted_from_loader_ids_and_snapshots(string versionText, int expected)
    {
        Assert.Equal(expected, JavaCompatibility.GetMinimumJavaMajor(versionText));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("24w14a")]
    [InlineData("rd-132211")]
    [InlineData("forge-47.2.0")]
    [InlineData("forge-36.2.42")]
    public void Unrecognized_versions_have_no_derived_minimum(string? versionText)
    {
        Assert.Null(JavaCompatibility.GetMinimumJavaMajor(versionText));
    }

    [Fact]
    public void Declared_java_version_wins_over_game_version()
    {
        var profile = new LaunchProfile
        {
            Id = "custom",
            ClientVersion = "1.12.2",
            RequiredJavaMajorVersion = 21,
        };

        Assert.Equal(21, JavaCompatibility.GetMinimumJavaMajor(profile));
    }

    [Fact]
    public void Client_version_wins_over_inherits_from_and_source_id()
    {
        var profile = new LaunchProfile
        {
            Id = "instance",
            ClientVersion = "1.20.1",
            InheritsFrom = "1.12.2",
            SourceId = "forge-1.12.2",
        };

        Assert.Equal("1.20.1", JavaCompatibility.ExtractGameVersion(profile));
        Assert.Equal(17, JavaCompatibility.GetMinimumJavaMajor(profile));
    }

    [Fact]
    public void Inherits_from_is_used_when_client_version_is_absent()
    {
        var profile = new LaunchProfile
        {
            Id = "instance",
            InheritsFrom = "1.20.5",
            SourceId = "neoforge-21.0.1",
        };

        Assert.Equal("1.20.5", JavaCompatibility.ExtractGameVersion(profile));
        Assert.Equal(21, JavaCompatibility.GetMinimumJavaMajor(profile));
    }

    [Fact]
    public void Source_id_then_instance_id_are_fallbacks()
    {
        var withSource = new LaunchProfile { Id = "instance", SourceId = "fabric-loader-0.15.11-1.19.4" };
        Assert.Equal("fabric-loader-0.15.11-1.19.4", JavaCompatibility.ExtractGameVersion(withSource));
        Assert.Equal(17, JavaCompatibility.GetMinimumJavaMajor(withSource));

        var withId = new LaunchProfile { Id = "1.21.1-custom" };
        Assert.Equal("1.21.1-custom", JavaCompatibility.ExtractGameVersion(withId));
        Assert.Equal(21, JavaCompatibility.GetMinimumJavaMajor(withId));
    }

    [Fact]
    public void Unparseable_profile_has_no_derived_minimum()
    {
        var profile = new LaunchProfile
        {
            Id = "24w14a-snapshot",
            ClientVersion = "23w51b",
            InheritsFrom = "23w51b",
            SourceId = "24w14a",
        };

        Assert.Null(JavaCompatibility.ExtractGameVersion(profile));
        Assert.Null(JavaCompatibility.GetMinimumJavaMajor(profile));
    }

    [Fact]
    public void Launch_wrapper_is_capped_at_java_8()
    {
        var legacyForge = new LaunchProfile
        {
            Id = "1.12.2-forge",
            ClientVersion = "1.12.2",
            MainClass = " net.minecraft.launchwrapper.Launch ",
        };

        Assert.Equal(8, JavaCompatibility.GetMinimumJavaMajor(legacyForge));
        Assert.Equal(8, JavaCompatibility.GetMaximumJavaMajor(legacyForge));
    }

    [Fact]
    public void Modern_optifine_launchwrapper_is_not_capped_at_java_8()
    {
        var profile = new LaunchProfile
        {
            Id = "OptiFine_1.20.1_HD_U_I6",
            ClientVersion = "1.20.1",
            RequiredJavaMajorVersion = 17,
            MainClass = JavaCompatibility.LaunchWrapperMainClass,
            Libraries = [JsonDocument.Parse("""{"name":"optifine:launchwrapper-of:2.3"}""").RootElement.Clone()],
        };

        Assert.Equal(17, JavaCompatibility.GetMinimumJavaMajor(profile));
        Assert.Null(JavaCompatibility.GetMaximumJavaMajor(profile));
    }

    [Fact]
    public void Non_launch_wrapper_versions_have_no_upper_bound()
    {
        var modern = new LaunchProfile
        {
            Id = "1.20.1-forge",
            ClientVersion = "1.20.1",
            MainClass = "cpw.mods.modlauncher.Launcher",
        };

        Assert.Equal(17, JavaCompatibility.GetMinimumJavaMajor(modern));
        Assert.Null(JavaCompatibility.GetMaximumJavaMajor(modern));
    }

    [Theory]
    [InlineData(8, 8, 8, true)]
    [InlineData(17, 8, 8, false)]
    [InlineData(21, 21, null, true)]
    [InlineData(25, 21, null, true)]
    [InlineData(8, 17, null, false)]
    [InlineData(8, null, null, true)]
    [InlineData(25, null, 8, false)]
    [InlineData(8, 8, null, true)]
    [InlineData(21, 8, null, true)]
    public void Compatibility_checks_both_bounds(int major, int? minimum, int? maximum, bool expected)
    {
        Assert.Equal(expected, JavaCompatibility.IsCompatible(major, minimum, maximum));
    }

    [Fact]
    public void Launch_wrapper_selection_never_falls_back_past_java_8()
    {
        JavaSelectionCandidate[] onlyNew = [new("java-21", 21, false, 0), new("java-25", 25, false, 1)];
        Assert.Null(JavaCompatibility.SelectExecutable(onlyNew, 8, 8));

        JavaSelectionCandidate[] withJava8 =
        [
            new("java-21", 21, true, 0),
            new("java-8", 8, false, 1),
        ];
        Assert.Equal("java-8", JavaCompatibility.SelectExecutable(withJava8, 8, 8));
    }

    [Fact]
    public void Exact_minimum_match_wins_over_newer_preferred()
    {
        JavaSelectionCandidate[] candidates =
        [
            new("java-25", 25, true, 0),
            new("java-17", 17, false, 1),
            new("java-21", 21, false, 2),
        ];

        Assert.Equal("java-17", JavaCompatibility.SelectExecutable(candidates, 17, null));
    }

    [Fact]
    public void Without_upper_bound_newer_java_is_an_accepted_fallback()
    {
        JavaSelectionCandidate[] candidates = [new("java-25", 25, true, 0), new("java-22", 22, false, 1)];
        Assert.Equal("java-25", JavaCompatibility.SelectExecutable(candidates, 21, null));

        JavaSelectionCandidate[] exactWins = [new("java-25", 25, true, 0), new("java-21", 21, false, 1)];
        Assert.Equal("java-21", JavaCompatibility.SelectExecutable(exactWins, 21, null));

        JavaSelectionCandidate[] onlyNewer = [new("java-25", 25, false, 0)];
        Assert.Equal("java-25", JavaCompatibility.SelectExecutable(onlyNewer, 21, null));

        JavaSelectionCandidate[] onlyOlder = [new("java-17", 17, false, 0)];
        Assert.Null(JavaCompatibility.SelectExecutable(onlyOlder, 21, null));
    }

    [Fact]
    public void Upper_bound_alone_still_filters_candidates()
    {
        JavaSelectionCandidate[] candidates = [new("java-17", 17, true, 0), new("java-8", 8, false, 1)];
        Assert.Equal("java-8", JavaCompatibility.SelectExecutable(candidates, null, 8));
        Assert.Null(JavaCompatibility.SelectExecutable([new("java-17", 17, false, 0)], null, 8));
    }

    [Fact]
    public void Contradictory_bounds_select_nothing()
    {
        JavaSelectionCandidate[] candidates = [new("java-17", 17, false, 0)];
        Assert.Null(JavaCompatibility.SelectExecutable(candidates, 21, 8));
    }

    [Theory]
    [InlineData(null, null, "任意 Java 运行时")]
    [InlineData(8, 8, "Java 8")]
    [InlineData(17, null, "Java 17 或更高版本")]
    [InlineData(null, 8, "不高于 Java 8（推荐 Java 8）")]
    [InlineData(17, 21, "Java 17–21（优先 Java 17）")]
    public void Describe_requirement_matches_java_bounds(int? minimum, int? maximum, string expected)
    {
        Assert.Equal(expected, JavaRuntimeLocator.DescribeRequirement(minimum, maximum));
    }

    [Fact]
    public void Launch_wrapper_requirement_describes_single_java_8_range()
    {
        LaunchProfile profile = new()
        {
            Id = "1.12.2-forge-14.23.5.2859",
            MainClass = JavaCompatibility.LaunchWrapperMainClass,
        };

        int? minimum = JavaCompatibility.GetMinimumJavaMajor(profile);
        int? maximum = JavaCompatibility.GetMaximumJavaMajor(profile);

        Assert.Equal(8, minimum);
        Assert.Equal(8, maximum);
        Assert.Equal("Java 8", JavaRuntimeLocator.DescribeRequirement(minimum, maximum));
    }

    private static LaunchProfile CleanroomProfile(string version, string? id = null, string? declaredVersion = null)
    {
        JsonElement[] libraries = string.IsNullOrEmpty(declaredVersion)
            ? [JsonDocument.Parse($"{{\"name\":\"com.cleanroommc:cleanroom:{version}\"}}").RootElement.Clone()]
            : [];
        return new LaunchProfile
        {
            Id = id ?? $"1.12.2-cleanroom-{version}",
            ClientVersion = "1.12.2",
            MainClass = " net.minecraft.launchwrapper.Launch ",
            Libraries = libraries,
            RequiredJavaMajorVersion = declaredVersion is null ? null : int.Parse(declaredVersion),
        };
    }

    [Theory]
    [InlineData("0.4.15-alpha", 21)]
    [InlineData("0.5.0-alpha", 25)]
    [InlineData("0.5.1-beta", 25)]
    [InlineData("0.6.13-alpha", 25)]
    [InlineData("0.10.0", 25)]
    public void Cleanroom_requires_modern_java_despite_using_launchwrapper_main(string version, int expected)
    {
        LaunchProfile profile = CleanroomProfile(version);
        Assert.Equal(version, JavaCompatibility.FindCleanroomVersion(profile));
        Assert.Equal(expected, JavaCompatibility.GetMinimumJavaMajor(profile));
        Assert.Null(JavaCompatibility.GetMaximumJavaMajor(profile));
        Assert.Null(JavaCompatibility.GetMaximumJavaMajor(profile, linuxX64: true));
    }

    [Fact]
    public void Cleanroom_id_is_a_fallback_when_library_list_is_not_merged_yet()
    {
        LaunchProfile profile = new()
        {
            Id = "1.12.2-cleanroom-0.6.13-alpha",
            ClientVersion = "1.12.2",
            MainClass = "net.minecraft.launchwrapper.Launch",
        };
        Assert.Equal("0.6.13-alpha", JavaCompatibility.FindCleanroomVersion(profile));
        Assert.Equal(25, JavaCompatibility.GetMinimumJavaMajor(profile));
        Assert.Null(JavaCompatibility.GetMaximumJavaMajor(profile));
    }

    [Fact]
    public void Cleanroom_library_version_wins_and_higher_declared_java_is_never_downgraded()
    {
        LaunchProfile librarySaysOld = CleanroomProfile("0.4.15-alpha", id: "1.12.2-cleanroom-0.6.13-alpha");
        Assert.Equal(21, JavaCompatibility.GetMinimumJavaMajor(librarySaysOld));
        Assert.Equal(21, JavaCompatibility.GetMinimumJavaMajor(CleanroomProfile("0.4.15-alpha", declaredVersion: "8")));
        Assert.Equal(30, JavaCompatibility.GetMinimumJavaMajor(CleanroomProfile("0.6.13-alpha", declaredVersion: "30")));
        Assert.Null(JavaCompatibility.GetCleanroomJavaMajor("not-a-version"));
    }

    [Fact]
    public void Cleanroom_java_selection_never_falls_back_to_java_8()
    {
        JavaSelectionCandidate[] candidates = [new("java-8", 8, true, 0), new("java-21", 21, false, 1), new("java-25", 25, false, 2)];
        Assert.Equal("java-25", JavaCompatibility.SelectExecutable(candidates, 25, null));
        Assert.Equal("java-21", JavaCompatibility.SelectExecutable(candidates, 21, null));
        Assert.Null(JavaCompatibility.SelectExecutable([new("java-8", 8, false, 0), new("java-17", 17, false, 1)], 21, null));
    }

    [Theory]
    [InlineData("1.7.10")]
    [InlineData("1.12.2")]
    [InlineData("1.12.999")]
    public void Legacy_vanilla_on_linux_x64_is_capped_at_java_8_unless_newer_is_declared(string gameVersion)
    {
        var vanilla = new LaunchProfile { Id = gameVersion, ClientVersion = gameVersion, MainClass = "net.minecraft.client.main.Main" };
        Assert.Equal(8, JavaCompatibility.GetMaximumJavaMajor(vanilla, linuxX64: true));
        Assert.Null(JavaCompatibility.GetMaximumJavaMajor(vanilla, linuxX64: false));
        int? hostLimit = System.OperatingSystem.IsLinux() && System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.X64 ? 8 : null;
        Assert.Equal(hostLimit, JavaCompatibility.GetMaximumJavaMajor(vanilla));

        var declares8 = new LaunchProfile { Id = gameVersion, ClientVersion = gameVersion, RequiredJavaMajorVersion = 8 };
        Assert.Equal(8, JavaCompatibility.GetMaximumJavaMajor(declares8, linuxX64: true));

        var declares17 = new LaunchProfile { Id = gameVersion, ClientVersion = gameVersion, RequiredJavaMajorVersion = 17, MainClass = "net.minecraft.client.main.Main" };
        Assert.Equal(17, JavaCompatibility.GetMinimumJavaMajor(declares17));
        Assert.Null(JavaCompatibility.GetMaximumJavaMajor(declares17, linuxX64: true));
    }

    [Theory]
    [InlineData("1.13")]
    [InlineData("1.16.5")]
    [InlineData("1.20.1")]
    public void Modern_vanilla_is_not_restricted_by_legacy_linux_rule(string gameVersion)
    {
        var vanilla = new LaunchProfile { Id = gameVersion, ClientVersion = gameVersion, MainClass = "net.minecraft.client.main.Main" };
        Assert.Null(JavaCompatibility.GetMaximumJavaMajor(vanilla, linuxX64: true));
    }
}
