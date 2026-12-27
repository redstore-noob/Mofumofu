using MofuCore.Config;
using MofuCore.Tools;

namespace MofuCore.Launch;

/// <summary>容量单位均为 MiB。</summary>
public static class MemoryAllocation
{
    public const int MinimumMb = 1024;
    public const int DefaultMaximumMb = 4096;
    public const int MaximumMb = 1048576;

    /// <summary>32 位 JVM 的自动堆上下限；手动选择的堆内存不在这里擅自改写。</summary>
    public const int Minimum32BitAutomaticMb = 256;
    public const int Maximum32BitAutomaticMb = 768;

    public static int NormalizeMaximum(int value) => Math.Clamp(value, MinimumMb, MaximumMb);

    public static MemoryAllocationResult Resolve(GlobalLaunchSettings global, InstanceJavaConfig? instance = null,
        int modCount = 0, bool modded = false)
    {
        var (total, available) = MemoryRead.ReadPhysicalMemory();
        return Calculate(global, instance, total / 1048576, available < 0 ? -1 : available / 1048576, modCount, modded);
    }

    /// <summary>自动模式预留系统和 JVM 非堆开销，手动模式沿用用户选择。</summary>
    public static MemoryAllocationResult Calculate(GlobalLaunchSettings global, InstanceJavaConfig? instance,
        long totalMb, long availableMb, int modCount = 0, bool modded = false)
    {
        bool automatic = instance?.AutomaticMemory ??
            (instance is { MaxMemoryMB: > 0 } ? false : global.AutomaticMemory);
        int recommended = modCount switch
        {
            >= 250 => 12288,
            >= 150 => 10240,
            >= 80 => 8192,
            >= 30 => 6144,
            _ => modded || modCount > 0 ? 5120 : DefaultMaximumMb,
        };
        int maximum;
        if (automatic)
        {
            if (totalMb > 0)
            {
                // 总量约束始终生效；读不到可用量时只用总量约束。
                long budget = Math.Min(totalMb / 2, totalMb - Math.Max(1024, totalMb / 4));
                if (availableMb >= 0)
                    budget = Math.Min(budget, Math.Max(0, availableMb - Math.Clamp(totalMb / 16, 768, 2048)));
                maximum = (int)Math.Clamp(Math.Min(recommended, budget) / 256 * 256, MinimumMb, MaximumMb);
            }
            else
            {
                maximum = Math.Min(recommended, DefaultMaximumMb);
            }
        }
        else
        {
            maximum = NormalizeMaximum(instance is { MaxMemoryMB: > 0 }
                ? instance.MaxMemoryMB : global.MaximumMemoryMb);
        }

        // 无论走哪条分支，结果都必须落在合法区间。
        maximum = NormalizeMaximum(maximum);
        int minimum = Math.Clamp(automatic ? MinimumMb :
            (instance is { MinMemoryMB: > 0 } ? instance.MinMemoryMB : global.MinimumMemoryMb),
            MinimumMb, maximum);
        return new(minimum, maximum, automatic, totalMb, availableMb)
        {
            RecommendedMb = NormalizeMaximum(recommended),
        };
    }

    /// <summary>
    /// 实际选中的 Java 已明确识别为 32 位时，把自动模式的堆限制在 JVM 可寻址范围内。
    /// 必须在选好运行时（探测版本、位数）之后、生成 JVM 参数之前调用；架构未知或 64 位时保持原值。
    /// </summary>
    public static void ApplyRuntimeLimits(MinecraftLaunchOptions options, LaunchJvmRuntimeInfo? runtime)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.AutomaticMemory || runtime is not { Is32Bit: true })
        {
            return;
        }

        int maximum = Math.Clamp(options.MaximumMemoryMb, Minimum32BitAutomaticMb, Maximum32BitAutomaticMb);
        options.MaximumMemoryMb = maximum;
        options.MinimumMemoryMb = Math.Min(options.MinimumMemoryMb, Math.Min(Minimum32BitAutomaticMb, maximum));
    }

    public static int SliderMaximum(long totalMb, int configuredMb) =>
        NormalizeMaximum((int)Math.Min(MaximumMb, Math.Max(totalMb > 0 ? totalMb / 256 * 256 : 16384, configuredMb)));
}

public sealed record MemoryAllocationResult(int MinimumMb, int MaximumMb, bool Automatic,
    long TotalMb, long AvailableMb)
{
    public int RecommendedMb { get; init; }

    public bool BelowRecommendation => Automatic && MaximumMb < RecommendedMb;
}