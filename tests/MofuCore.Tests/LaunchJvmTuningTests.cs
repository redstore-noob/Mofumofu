using MofuCore.Launch;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// JVM 分档调优（对照 HMCL DefaultLauncher 的生成调优段与 Base64Utils 安全矩阵）：
/// Java 版本、32/64 位、物理内存、用户 GC 选择与 CVE-2026-114938 的 BASE64 intrinsics 开关。
/// </summary>
public sealed class LaunchJvmTuningTests
{
    // ---------------------------------------------------------------- G1 开关与用户 GC

    [Fact]
    public void G1_tuning_is_only_added_for_java_8_and_newer()
    {
        IReadOnlyList<string> java7 = Tuning(7, memoryMb: 8192);
        Assert.DoesNotContain("-XX:+UseG1GC", java7);
        Assert.DoesNotContain(java7, static argument => argument.StartsWith("-XX:G1", StringComparison.Ordinal));
        Assert.Contains("-XX:+UnlockExperimentalVMOptions", java7);
        Assert.Contains("-XX:-OmitStackTraceInFastThrow", java7);

        IReadOnlyList<string> java8 = Tuning(8, memoryMb: 8192);
        Assert.Contains("-XX:+UseG1GC", java8);

        IReadOnlyList<string> java21 = Tuning(21, memoryMb: 8192);
        Assert.Contains("-XX:+UseG1GC", java21);
    }

    [Fact]
    public void User_gc_choice_in_user_or_profile_arguments_suppresses_g1_tuning()
    {
        IReadOnlyList<string> zgc = Tuning(17, user: ["-XX:+UseZGC"]);
        Assert.DoesNotContain("-XX:+UseG1GC", zgc);
        Assert.DoesNotContain(zgc, static argument => argument.StartsWith("-XX:G1", StringComparison.Ordinal));
        Assert.DoesNotContain("-XX:+AlwaysActAsServerClassMachine", zgc);
        Assert.Contains("-XX:-OmitStackTraceInFastThrow", zgc);

        IReadOnlyList<string> shenandoah = Tuning(17, profile: ["-XX:+UseShenandoahGC"]);
        Assert.DoesNotContain("-XX:+UseG1GC", shenandoah);

        IReadOnlyList<string> negated = Tuning(17, user: ["-XX:-UseG1GC"]);
        Assert.DoesNotContain("-XX:+UseG1GC", negated);

        // 不是 GC 选择的 -XX:+Use* 参数不影响 G1 调优。
        IReadOnlyList<string> nonGc = Tuning(17, user: ["-XX:+UseStringDeduplication"]);
        Assert.Contains("-XX:+UseG1GC", nonGc);
    }

    [Fact]
    public void Tuning_off_returns_no_tuning_arguments_at_all()
    {
        Assert.Empty(LaunchJvmTuning.Build(MinecraftArgumentBuilder.TuningOff, 8192, Runtime(17, memoryMb: 16384)));
        Assert.Empty(LaunchJvmTuning.Build("none", 8192, Runtime(17, memoryMb: 16384)));
        // 兼容性参数不受调优档位影响。
        Assert.Contains("--sun-misc-unsafe-memory-access=allow",
            LaunchJvmTuning.BuildCompatibilityArguments(Runtime(25)));
    }

    [Fact]
    public void Max_inline_level_is_only_emitted_for_java_8_and_older()
    {
        Assert.Contains("-XX:MaxInlineLevel=15", Tuning(8));
        Assert.Contains("-XX:MaxInlineLevel=15", Tuning(7));
        Assert.DoesNotContain("-XX:MaxInlineLevel=15", Tuning(9));
        Assert.DoesNotContain("-XX:MaxInlineLevel=15", Tuning(17));
        Assert.DoesNotContain("-XX:MaxInlineLevel=15", Tuning(21));
    }

    // ---------------------------------------------------------------- 内存 / 位数 / JIT 分档

    [Fact]
    public void Large_memory_64bit_runtime_enables_jit_and_code_cache_tier()
    {
        IReadOnlyList<string> big = Tuning(17, memoryMb: 16384);
        Assert.Contains("-XX:-DontCompileHugeMethods", big);
        Assert.Contains("-XX:MaxNodeLimit=240000", big);
        Assert.Contains("-XX:NodeLimitFudgeFactor=8000", big);
        Assert.Contains("-XX:TieredCompileTaskTimeout=10000", big);
        Assert.Contains("-XX:ReservedCodeCacheSize=400M", big);
        Assert.Contains("-XX:NonNMethodCodeHeapSize=12M", big);
        Assert.Contains("-XX:ProfiledCodeHeapSize=194M", big);
        Assert.Contains("-XX:NmethodSweepActivity=1", big);

        // 4GB 及以下不启用；Java 8 不启用 NonNMethod/ProfiledCodeHeapSize（Java 9+ 才有这两个选项）。
        IReadOnlyList<string> lowMemory = Tuning(17, memoryMb: 4096);
        Assert.DoesNotContain("-XX:-DontCompileHugeMethods", lowMemory);
        Assert.DoesNotContain("-XX:ReservedCodeCacheSize=400M", lowMemory);

        IReadOnlyList<string> java8 = Tuning(8, memoryMb: 16384);
        Assert.Contains("-XX:ReservedCodeCacheSize=400M", java8);
        Assert.DoesNotContain("-XX:NonNMethodCodeHeapSize=12M", java8);
        Assert.DoesNotContain("-XX:ProfiledCodeHeapSize=194M", java8);

        // 32 位即便物理内存很大也不启用。
        IReadOnlyList<string> x86 = Tuning(17, architecture: "x86", memoryMb: 16384);
        Assert.DoesNotContain("-XX:-DontCompileHugeMethods", x86);
        Assert.DoesNotContain("-XX:ReservedCodeCacheSize=400M", x86);
    }

    [Fact]
    public void Thirty_two_bit_runtime_gets_smaller_thread_stack_unless_user_overrides()
    {
        IReadOnlyList<string> x86 = Tuning(8, architecture: "x86", memoryMb: 4096);
        Assert.Contains("-Xss1m", x86);

        IReadOnlyList<string> x86User = Tuning(8, architecture: "x86", memoryMb: 4096, user: ["-Xss2m"]);
        Assert.DoesNotContain("-Xss1m", x86User);

        IReadOnlyList<string> x86Profile = Tuning(8, architecture: "x86", memoryMb: 4096, profile: ["-Xss4m"]);
        Assert.DoesNotContain("-Xss1m", x86Profile);

        IReadOnlyList<string> x64 = Tuning(8, architecture: "x64", memoryMb: 16384);
        Assert.DoesNotContain("-Xss1m", x64);
    }

    [Fact]
    public void Compact_object_headers_only_for_x64_java_25_and_26()
    {
        Assert.Contains("-XX:+UseCompactObjectHeaders", Tuning(25, architecture: "x64"));
        Assert.Contains("-XX:+UseCompactObjectHeaders", Tuning(26, architecture: "x64"));
        Assert.DoesNotContain("-XX:+UseCompactObjectHeaders", Tuning(24, architecture: "x64"));
        Assert.DoesNotContain("-XX:+UseCompactObjectHeaders", Tuning(27, architecture: "x64"));
        Assert.DoesNotContain("-XX:+UseCompactObjectHeaders", Tuning(25, architecture: "x86"));
        Assert.DoesNotContain("-XX:+UseCompactObjectHeaders", Tuning(25, architecture: "aarch64"));
    }

    [Fact]
    public void Existing_threshold_semantics_are_preserved_between_modes()
    {
        IReadOnlyList<string> default2048 = Tuning(17, memoryMb: 2048, maximumMemoryMb: 2048);
        Assert.DoesNotContain("-XX:+UseStringDeduplication", default2048);
        Assert.Contains("-XX:InitiatingHeapOccupancyPercent=40", default2048);
        Assert.DoesNotContain("-XX:+AlwaysPreTouch", default2048);
        Assert.DoesNotContain("-XX:G1HeapRegionSize=32M", default2048);

        IReadOnlyList<string> default4096 = Tuning(17, memoryMb: 4096, maximumMemoryMb: 4096);
        Assert.Contains("-XX:+UseStringDeduplication", default4096);
        Assert.DoesNotContain("-XX:+AlwaysPreTouch", default4096);
        Assert.Contains("-XX:InitiatingHeapOccupancyPercent=40", default4096);

        // 默认档的 pre-touch / 大堆阈值是 8192 / 16384（激进档才是 4096 / 8192）。
        IReadOnlyList<string> default8192 = Tuning(17, memoryMb: 8192, maximumMemoryMb: 8192);
        Assert.Contains("-XX:+AlwaysPreTouch", default8192);
        Assert.Contains("-XX:G1HeapRegionSize=32M", default8192);
        Assert.Contains("-XX:InitiatingHeapOccupancyPercent=15", default8192);
        Assert.DoesNotContain("-XX:SurvivorRatio=32", default8192);

        IReadOnlyList<string> aggressive2048 = Tuning(17, memoryMb: 2048, maximumMemoryMb: 2048,
            mode: MinecraftArgumentBuilder.TuningAggressive);
        Assert.Contains("-XX:+UseStringDeduplication", aggressive2048);
        Assert.DoesNotContain("-XX:+AlwaysPreTouch", aggressive2048);

        IReadOnlyList<string> aggressive4096 = Tuning(17, memoryMb: 4096, maximumMemoryMb: 4096,
            mode: MinecraftArgumentBuilder.TuningAggressive);
        Assert.Contains("-XX:+AlwaysPreTouch", aggressive4096);

        IReadOnlyList<string> default16384 = Tuning(17, memoryMb: 16384, maximumMemoryMb: 16384);
        Assert.Contains("-XX:SurvivorRatio=32", default16384);
        Assert.Contains("-XX:MaxTenuringThreshold=1", default16384);
    }

    // ---------------------------------------------------------------- CVE-2026-114938 Base64 intrinsics

    [Theory]
    [InlineData("18.0.2", true)]
    [InlineData("19.0.2", true)]
    [InlineData("20.0.2", true)]
    [InlineData("22.0.2", true)]
    [InlineData("23.0.2", true)]
    [InlineData("24.0.2", true)]
    [InlineData("26.0.1", true)]
    [InlineData("17.0.5", false)]
    [InlineData("17.0.6", true)]
    [InlineData("17.0.20", true)]
    [InlineData("17.0.21", true)]
    [InlineData("17.0.21.1", false)]
    [InlineData("17.0.22", false)]
    [InlineData("21.0.2", true)]
    [InlineData("21.0.13", true)]
    [InlineData("21.0.13.1", false)]
    [InlineData("21.0.14", false)]
    [InlineData("25.0.4", true)]
    [InlineData("25.0.5", true)]
    [InlineData("25.0.5.1", false)]
    [InlineData("25.0.6", false)]
    [InlineData("27.0.1", true)]
    [InlineData("27.0.1.1", false)]
    [InlineData("27.0.2", false)]
    [InlineData("8.0.402", false)]
    [InlineData("", false)]
    public void Base64_intrinsics_follow_the_affected_x64_jdk_matrix(string version, bool expected)
    {
        LaunchJvmRuntimeInfo runtime = RuntimeFromVersion(version, "x64");
        Assert.Equal(expected, LaunchJvmTuning.ShouldDisableBase64Intrinsics(runtime));
        IReadOnlyList<string> tuning = Tuning(0, version: version, memoryMb: 8192);
        Assert.Equal(expected, tuning.Contains("-XX:-UseBASE64Intrinsics"));
    }

    [Theory]
    [InlineData("x86")]
    [InlineData("aarch64")]
    [InlineData("arm")]
    public void Base64_intrinsics_are_not_disabled_for_non_x64_architectures(string architecture)
    {
        LaunchJvmRuntimeInfo runtime = RuntimeFromVersion("18.0.2", architecture);
        Assert.False(LaunchJvmTuning.ShouldDisableBase64Intrinsics(runtime));
    }

    // ---------------------------------------------------------------- 与调优档位无关的兼容性参数

    [Fact]
    public void Compatibility_arguments_follow_the_selected_java_version()
    {
        Assert.Contains("--illegal-access=permit", LaunchJvmTuning.BuildCompatibilityArguments(Runtime(16)));
        Assert.DoesNotContain("--illegal-access=permit", LaunchJvmTuning.BuildCompatibilityArguments(Runtime(17)));
        Assert.Contains("--sun-misc-unsafe-memory-access=allow", LaunchJvmTuning.BuildCompatibilityArguments(Runtime(24)));
        Assert.Contains("--sun-misc-unsafe-memory-access=allow", LaunchJvmTuning.BuildCompatibilityArguments(Runtime(25)));
        Assert.DoesNotContain("--sun-misc-unsafe-memory-access=allow", LaunchJvmTuning.BuildCompatibilityArguments(Runtime(23)));
        Assert.DoesNotContain("--sun-misc-unsafe-memory-access=allow", LaunchJvmTuning.BuildCompatibilityArguments(Runtime(26)));
    }

    [Fact]
    public void Fml_defaults_are_added_unless_user_or_profile_sets_them()
    {
        IReadOnlyList<string> defaults = LaunchJvmTuning.BuildCompatibilityArguments(Runtime(17));
        Assert.Contains("-Dfml.ignoreInvalidMinecraftCertificates=true", defaults);
        Assert.Contains("-Dfml.ignorePatchDiscrepancies=true", defaults);

        IReadOnlyList<string> userOverride = LaunchJvmTuning.BuildCompatibilityArguments(
            Runtime(17), userJvmArguments: ["-Dfml.ignoreInvalidMinecraftCertificates=false"]);
        Assert.DoesNotContain("-Dfml.ignoreInvalidMinecraftCertificates=true", userOverride);
        Assert.Contains("-Dfml.ignorePatchDiscrepancies=true", userOverride);

        IReadOnlyList<string> profileOverride = LaunchJvmTuning.BuildCompatibilityArguments(
            Runtime(17), profileJvmArguments: ["-Dfml.ignorePatchDiscrepancies=false"]);
        Assert.Contains("-Dfml.ignoreInvalidMinecraftCertificates=true", profileOverride);
        Assert.DoesNotContain("-Dfml.ignorePatchDiscrepancies=true", profileOverride);
    }

    [Fact]
    public void Unknown_runtime_falls_back_to_conservative_defaults_without_unsupported_flags()
    {
        IReadOnlyList<string> tuning = LaunchJvmTuning.Build(MinecraftArgumentBuilder.TuningDefault, 2048, null);
        Assert.Contains("-XX:+UseG1GC", tuning);
        Assert.Contains("-XX:MaxInlineLevel=15", tuning);
        Assert.DoesNotContain("-XX:+UseCompactObjectHeaders", tuning);
        Assert.DoesNotContain("-XX:-UseBASE64Intrinsics", tuning);
        Assert.DoesNotContain("-Xss1m", tuning);
        Assert.DoesNotContain("-XX:ReservedCodeCacheSize=400M", tuning);
        IReadOnlyList<string> compatibility = LaunchJvmTuning.BuildCompatibilityArguments(null);
        Assert.Contains("-Dfml.ignoreInvalidMinecraftCertificates=true", compatibility);
        Assert.DoesNotContain(compatibility, static argument => argument.StartsWith("--", StringComparison.Ordinal));
    }

    [Fact]
    public void Unknown_architecture_is_not_treated_as_64bit_for_jit_and_code_cache_tuning()
    {
        // Java 8 的 32 位 Client VM 执行 java -version 只输出 "Client VM"，既没有 "32-bit" 也没有 "x86_64"，
        // JavaPathSearch.DetectArchitecture 因而返回空架构。未知架构不能按 64 位追加 400M 代码缓存 /
        // 大内存 JIT 参数，否则 32 位 JVM 会被塞进 64 位专用档。
        LaunchJvmRuntimeInfo unknown = new("1.8.0_402", 8, "", 16384);
        IReadOnlyList<string> tuning = LaunchJvmTuning.Build(MinecraftArgumentBuilder.TuningDefault, 4096, unknown);
        Assert.Contains("-XX:+UseG1GC", tuning);
        Assert.Contains("-XX:MaxInlineLevel=15", tuning);
        Assert.DoesNotContain("-XX:-DontCompileHugeMethods", tuning);
        Assert.DoesNotContain("-XX:ReservedCodeCacheSize=400M", tuning);
        Assert.DoesNotContain("-XX:NonNMethodCodeHeapSize=12M", tuning);
        Assert.DoesNotContain("-XX:ProfiledCodeHeapSize=194M", tuning);
        Assert.DoesNotContain("-Xss1m", tuning);

        // 明确识别出的 64 位架构（x64 与 aarch64）仍获得大内存 JIT 档，且不追加 -Xss1m。
        foreach (string architecture in new[] { "x64", "amd64", "x86_64", "aarch64", "arm64" })
        {
            LaunchJvmRuntimeInfo known64 = new("21.0.5", 21, architecture, 16384);
            IReadOnlyList<string> knownTuning = LaunchJvmTuning.Build(MinecraftArgumentBuilder.TuningDefault, 4096, known64);
            Assert.Contains("-XX:ReservedCodeCacheSize=400M", knownTuning);
            Assert.Contains("-XX:-DontCompileHugeMethods", knownTuning);
            Assert.DoesNotContain("-Xss1m", knownTuning);
        }

        // 已知 32 位仍然只加 -Xss1m，不加 64 位档。
        LaunchJvmRuntimeInfo x86 = new("1.8.0_402", 8, "x86", 16384);
        IReadOnlyList<string> x86Tuning = LaunchJvmTuning.Build(MinecraftArgumentBuilder.TuningDefault, 4096, x86);
        Assert.Contains("-Xss1m", x86Tuning);
        Assert.DoesNotContain("-XX:ReservedCodeCacheSize=400M", x86Tuning);
    }

    // ---------------------------------------------------------------- helpers

    private static LaunchJvmRuntimeInfo Runtime(
        int major,
        string architecture = "x64",
        long memoryMb = 8192,
        string version = "")
        => new(version, major, architecture, memoryMb);

    private static LaunchJvmRuntimeInfo RuntimeFromVersion(string version, string architecture)
    {
        int major = 0;
        string first = version.Split('.')[0];
        if (int.TryParse(first, out int parsed))
        {
            major = parsed;
        }

        return new LaunchJvmRuntimeInfo(version, major, architecture, 16384);
    }

    private static IReadOnlyList<string> Tuning(
        int major,
        string architecture = "x64",
        long memoryMb = 8192,
        string mode = MinecraftArgumentBuilder.TuningDefault,
        int maximumMemoryMb = 4096,
        string[]? user = null,
        string[]? profile = null,
        string? version = null)
    {
        LaunchJvmRuntimeInfo runtime = new(version ?? string.Empty, major, architecture, memoryMb);
        return LaunchJvmTuning.Build(mode, maximumMemoryMb, runtime, user, profile);
    }
}
