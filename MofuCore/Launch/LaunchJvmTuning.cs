using System.Text.RegularExpressions;
using MofuCore.Java;
using MofuCore.Tools;

namespace MofuCore.Launch;

/// <summary>启动时实际选中的 Java 运行时特征，用于分档 JVM 调优（只影响建议参数，不影响启动可行性）。</summary>
public sealed record LaunchJvmRuntimeInfo(string VersionString, int MajorVersion, string Architecture, long TotalPhysicalMemoryMb)
{
    public static LaunchJvmRuntimeInfo Unknown { get; } = new(string.Empty, 0, string.Empty, 0);

    /// <summary>
    /// 已知是 32 位（仅 JavaPathSearch 输出含 "32-bit" 时才为 x86）。Java 8 的 32 位 Client VM
    /// 只打印 "Client VM"，没有 "32-bit"/"x86_64" 字样，探测结果是空架构。
    /// </summary>
    public bool Is32Bit => string.Equals(Architecture, "x86", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 明确识别为 64 位架构时才为 true（x64 / amd64 / x86_64 / aarch64 / arm64）。
    /// 架构未知时按「既非已知 32 位也非已知 64 位」保守处理：不追加 -Xss1m，也不追加
    /// ReservedCodeCacheSize=400M / NonNMethodCodeHeapSize 等 64 位大内存 JIT 参数——
    /// 否则 32 位 Java 8（探测结果为空架构）会被当成 64 位，在 32 位 JVM 上塞入 400M 代码缓存档。
    /// </summary>
    public bool Is64Bit => Architecture.ToLowerInvariant() is "x64" or "amd64" or "x86_64" or "aarch64" or "arm64";

    /// <summary>HMCL 的 is64Bit 判断：System.getProperty("os.arch") 为 x86 才算 32 位；这里的 x64/amd64/x86_64 都算 64 位。</summary>
    public bool IsX64 => string.Equals(Architecture, "x64", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(Architecture, "amd64", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(Architecture, "x86_64", StringComparison.OrdinalIgnoreCase);

    public static LaunchJvmRuntimeInfo From(JavaRuntime? runtime, int? fallbackMajorVersion, long totalPhysicalMemoryMb)
    {
        int major = runtime?.MajorVersion ?? fallbackMajorVersion ?? 0;
        return new LaunchJvmRuntimeInfo(
            runtime?.VersionString ?? string.Empty,
            major,
            runtime?.Architecture ?? string.Empty,
            totalPhysicalMemoryMb > 0 ? totalPhysicalMemoryMb : 0);
    }

    /// <summary>探测 java 可执行文件与物理内存；任何探测失败都回退到 Unknown/未知档，不阻塞启动。</summary>
    public static async Task<LaunchJvmRuntimeInfo> DetectAsync(
        string javaExecutable,
        int? fallbackMajorVersion,
        CancellationToken cancellationToken = default)
    {
        JavaRuntime? runtime = null;
        try
        {
            runtime = await JavaPathSearch.DetectAsync(javaExecutable, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // 探测失败不阻塞启动：运行时信息未知时按保守档处理。
        }

        long totalMegabytes = 0;
        try
        {
            totalMegabytes = MemoryRead.ReadPhysicalMemory().TotalBytes / (1024 * 1024);
        }
        catch
        {
            // 读不到物理内存时按 <=4GB 处理（不启用大内存 JIT 参数）。
        }

        return From(runtime, fallbackMajorVersion, totalMegabytes);
    }
}

/// <summary>
/// 按 Java 主版本 / 位数 / 用户 GC 选择分档 JVM 调优参数。对齐 HMCL <c>DefaultLauncher</c> 的生成调优段
/// （DefaultLauncher.java:204-267）：只在 Java 8+ 且用户没有显式选择 GC 时加 G1 调优；
/// 64 位 + 大内存加 JIT/代码缓存参数；Java 25/26 加紧凑对象头；按 CVE-2026-114938 矩阵关闭 BASE64 intrinsics；
/// 32 位加 -Xss1m；Java 16/24/25 的兼容性标志与 FML 默认属性独立于调优档位。
/// 现有"默认/激进/关闭"三档以及堆大小阈值语义保留，便于设置页与既有测试平滑过渡。
/// </summary>
public static class LaunchJvmTuning
{
    private static readonly Regex VersionDigits = new(@"\d+", RegexOptions.Compiled);

    public static string NormalizeTuningMode(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "off" or "none" or "disabled" or "disable" => MinecraftArgumentBuilder.TuningOff,
        "aggressive" or "max" or "extreme" => MinecraftArgumentBuilder.TuningAggressive,
        _ => MinecraftArgumentBuilder.TuningDefault,
    };

    /// <summary>参数里是否已经显式选择了 GC（HMCL：-XX:-UseG1GC 或任何 -XX:+Use*GC）。</summary>
    public static bool HasGcChoice(IEnumerable<string>? arguments)
    {
        if (arguments is null)
        {
            return false;
        }

        foreach (string argument in arguments)
        {
            if (string.Equals(argument, "-XX:-UseG1GC", StringComparison.Ordinal))
            {
                return true;
            }

            if (argument.StartsWith("-XX:+Use", StringComparison.Ordinal) &&
                argument.EndsWith("GC", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>HMCL Base64Utils.shouldDisableBase64Intrinsics：受影响 x86_64 JDK 关闭 BASE64 intrinsics（CVE-2026-114938）。</summary>
    public static bool ShouldDisableBase64Intrinsics(LaunchJvmRuntimeInfo? runtime)
    {
        if (runtime is null || !runtime.IsX64)
        {
            return false;
        }

        int[] components = ParseVersionComponents(runtime);
        if (components.Length == 0)
        {
            return false;
        }

        int feature = components[0];

        switch (feature)
        {
            case 18:
            case 19:
            case 20:
            case 22:
            case 23:
            case 24:
            case 26:
                return true;
            case 17:
                return CompareComponents(components, [17, 0, 6, 0]) >= 0 && CompareComponents(components, [17, 0, 21, 1]) < 0;
            case 21:
                return CompareComponents(components, [21, 0, 13, 1]) < 0;
            case 25:
                return CompareComponents(components, [25, 0, 5, 1]) < 0;
            case 27:
                return CompareComponents(components, [27, 0, 1, 1]) < 0;
            default:
                return false;
        }
    }

    /// <summary>生成调优参数（受调优档位控制，可整体关闭）。</summary>
    public static IReadOnlyList<string> Build(
        string? tuningMode,
        int maximumMemoryMb,
        LaunchJvmRuntimeInfo? runtime,
        IReadOnlyList<string>? userJvmArguments = null,
        IReadOnlyList<string>? profileJvmArguments = null)
    {
        string mode = NormalizeTuningMode(tuningMode);
        if (mode == MinecraftArgumentBuilder.TuningOff)
        {
            return [];
        }

        runtime ??= LaunchJvmRuntimeInfo.Unknown;
        int javaMajor = runtime.MajorVersion;
        bool javaAtLeast8 = javaMajor == 0 || javaMajor >= 8;
        bool javaAtLeast9 = javaMajor == 0 || javaMajor >= 9;
        bool userChoseGc = HasGcChoice(userJvmArguments) || HasGcChoice(profileJvmArguments);

        bool aggressive = mode == MinecraftArgumentBuilder.TuningAggressive;
        int dedupThreshold = aggressive ? 2048 : 4096;
        int preTouchThreshold = aggressive ? 4096 : 8192;
        int bigHeapThreshold = aggressive ? 8192 : 16384;

        List<string> arguments =
        [
            "-XX:+IgnoreUnrecognizedVMOptions",
            "-XX:+UnlockExperimentalVMOptions",
            "-XX:+UnlockDiagnosticVMOptions",
        ];

        // HMCL：Java 8+ 且用户没有显式 GC 选择时才注入 G1 调优；用户写了 -XX:+UseZGC 等时不再抢 GC。
        if (javaAtLeast8 && !userChoseGc)
        {
            arguments.AddRange(
            [
                "-XX:+UseG1GC",
                "-XX:G1NewSizePercent=20",
                "-XX:G1MaxNewSizePercent=60",
                "-XX:G1ReservePercent=20",
                "-XX:MaxGCPauseMillis=50",
                "-XX:G1HeapWastePercent=5",
                "-XX:G1MixedGCCountTarget=4",
                "-XX:G1MixedGCLiveThresholdPercent=90",
            ]);

            if (maximumMemoryMb >= dedupThreshold)
            {
                arguments.Add("-XX:+UseStringDeduplication");
                arguments.Add("-XX:StringDeduplicationAgeThreshold=1");
            }

            if (maximumMemoryMb >= preTouchThreshold)
            {
                arguments.Add("-XX:+AlwaysPreTouch");
                arguments.Add("-XX:G1HeapRegionSize=32M");
                arguments.Add("-XX:InitiatingHeapOccupancyPercent=15");
            }
            else
            {
                arguments.Add("-XX:InitiatingHeapOccupancyPercent=40");
            }

            if (maximumMemoryMb >= bigHeapThreshold)
            {
                arguments.Add("-XX:G1NewSizePercent=30");
                arguments.Add("-XX:G1MaxNewSizePercent=50");
                arguments.Add("-XX:SurvivorRatio=32");
                arguments.Add("-XX:MaxTenuringThreshold=1");
            }

            // 这三项都与 GC 相关（选择 server-class GC、禁止显式 GC、并行引用处理）：
            // 用户显式选了 ZGC/Shenandoah 等时一并让位，不抢 GC。
            arguments.Add("-XX:+ParallelRefProcEnabled");
            arguments.Add("-XX:+DisableExplicitGC");
            arguments.Add("-XX:+AlwaysActAsServerClassMachine");
        }

        arguments.AddRange(
        [
            "-XX:+PerfDisableSharedMem",
            "-XX:-OmitStackTraceInFastThrow",
        ]);

        // HMCL：Java <= 8 才加 MaxInlineLevel=15；Java 9+ 默认内联层级已足够，且对启动速度有负面影响。
        if (javaMajor == 0 || javaMajor <= 8)
        {
            arguments.Add("-XX:MaxInlineLevel=15");
        }

        // HMCL：64 位且物理内存 > 4GB 时放松 JIT 限制，避免大型整合包/高版本服务端编译瓶颈。
        if (runtime.Is64Bit && runtime.TotalPhysicalMemoryMb > 4096)
        {
            arguments.Add("-XX:-DontCompileHugeMethods");
            arguments.Add("-XX:MaxNodeLimit=240000");
            arguments.Add("-XX:NodeLimitFudgeFactor=8000");
            arguments.Add("-XX:TieredCompileTaskTimeout=10000");
            arguments.Add("-XX:ReservedCodeCacheSize=400M");
            if (javaAtLeast9)
            {
                arguments.Add("-XX:NonNMethodCodeHeapSize=12M");
                arguments.Add("-XX:ProfiledCodeHeapSize=194M");
            }

            arguments.Add("-XX:NmethodSweepActivity=1");
        }

        // HMCL：Java 25/26（x64）启用紧凑对象头；其它版本/32 位不传，避免 Unrecognized VM option。
        if (runtime.Is64Bit && runtime.IsX64 && javaMajor is 25 or 26)
        {
            arguments.Add("-XX:+UseCompactObjectHeaders");
        }

        if (ShouldDisableBase64Intrinsics(runtime))
        {
            arguments.Add("-XX:-UseBASE64Intrinsics");
        }

        // 32 位 JVM 地址空间有限，线程栈用 1m；用户自己写了 -Xss 时尊重用户。
        if (runtime.Is32Bit && !HasPrefix(userJvmArguments, "-Xss") && !HasPrefix(profileJvmArguments, "-Xss"))
        {
            arguments.Add("-Xss1m");
        }

        return arguments;
    }

    /// <summary>
    /// 与调优档位无关的兼容性标志（对齐 HMCL 在优化参数块之外用 addDefault 追加的参数）：
    /// Java 16 的 --illegal-access=permit（旧 Forge/反射模组需要）、Java 24/25 的
    /// --sun-misc-unsafe-memory-access=allow（1.20 及更早的 LWJGL/Forge 在 JVM 24+ 上需要），
    /// 以及 Forge 默认忽略证书/补丁差异。用户显式写了同名参数时不追加。
    /// </summary>
    public static IReadOnlyList<string> BuildCompatibilityArguments(
        LaunchJvmRuntimeInfo? runtime,
        IReadOnlyList<string>? userJvmArguments = null,
        IReadOnlyList<string>? profileJvmArguments = null)
    {
        runtime ??= LaunchJvmRuntimeInfo.Unknown;
        List<string> arguments = [];
        int javaMajor = runtime.MajorVersion;
        List<string>?[] all = [userJvmArguments?.ToList(), profileJvmArguments?.ToList()];

        if (javaMajor == 16 && !HasAnyPrefix(all, "--illegal-access"))
        {
            arguments.Add("--illegal-access=permit");
        }

        if (javaMajor is 24 or 25 && !HasAnyPrefix(all, "--sun-misc-unsafe-memory-access"))
        {
            arguments.Add("--sun-misc-unsafe-memory-access=allow");
        }

        if (!HasAnyPrefix(all, "-Dfml.ignoreInvalidMinecraftCertificates"))
        {
            arguments.Add("-Dfml.ignoreInvalidMinecraftCertificates=true");
        }

        if (!HasAnyPrefix(all, "-Dfml.ignorePatchDiscrepancies"))
        {
            arguments.Add("-Dfml.ignorePatchDiscrepancies=true");
        }

        return arguments;
    }

    private static bool HasPrefix(IReadOnlyList<string>? arguments, string prefix)
    {
        if (arguments is null)
        {
            return false;
        }

        foreach (string argument in arguments)
        {
            if (argument.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasAnyPrefix(List<string>?[] groups, string prefix)
    {
        foreach (List<string>? group in groups)
        {
            if (group is not null && HasPrefix(group, prefix))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>把 Java 版本字符串解析为 [feature, minor, patch, build]；Java 8 的 "1.8.0_402" 归一化为 8.0.402.0。</summary>
    internal static int[] ParseVersionComponents(LaunchJvmRuntimeInfo runtime)
    {
        List<int> numbers = [];
        foreach (Match match in VersionDigits.Matches(runtime.VersionString ?? string.Empty))
        {
            if (int.TryParse(match.Value, out int value))
            {
                numbers.Add(value);
            }

            if (numbers.Count >= 4)
            {
                break;
            }
        }

        if (numbers.Count == 0)
        {
            return [];
        }

        if (numbers[0] == 1 && numbers.Count > 1 && numbers[1] is >= 5 and <= 8)
        {
            // 1.8.0_402 → 8.0.402 (or 1.8.0_402-b06)
            List<int> normalized = [numbers[1]];
            if (numbers.Count > 2)
            {
                normalized.Add(numbers[2]);
            }

            if (numbers.Count > 3)
            {
                normalized.Add(numbers[3]);
            }

            return normalized.ToArray();
        }

        return numbers.ToArray();
    }

    private static int CompareComponents(int[] left, int[] right)
    {
        for (int index = 0; index < 4; index++)
        {
            int a = index < left.Length ? left[index] : 0;
            int b = index < right.Length ? right[index] : 0;
            if (a != b)
            {
                return a < b ? -1 : 1;
            }
        }

        return 0;
    }
}
