using MofuCore.Config;
using MofuCore.Launch;
using Xunit;

namespace MofuCore.Tests;

/// <summary>启动内存分配：自动模式按主机预算取整，手动模式沿用用户选择。</summary>
public sealed class MemoryAllocationTests
{
    [Theory]
    [InlineData(0, MemoryAllocation.MinimumMb)]
    [InlineData(512, MemoryAllocation.MinimumMb)]
    [InlineData(2048, 2048)]
    [InlineData(int.MaxValue, MemoryAllocation.MaximumMb)]
    public void NormalizeMaximum_clamps_into_the_legal_range(int input, int expected)
    {
        Assert.Equal(expected, MemoryAllocation.NormalizeMaximum(input));
    }

    [Fact]
    public void Calculate_manual_mode_uses_instance_value_first()
    {
        MemoryAllocationResult result = MemoryAllocation.Calculate(
            new GlobalLaunchSettings { AutomaticMemory = false, MinimumMemoryMb = 1024, MaximumMemoryMb = 4096 },
            new InstanceJavaConfig { AutomaticMemory = false, MaxMemoryMB = 8192, MinMemoryMB = 2048 },
            totalMb: 32768, availableMb: 16384);

        Assert.False(result.Automatic);
        Assert.Equal(8192, result.MaximumMb);
        Assert.Equal(2048, result.MinimumMb);
    }

    [Fact]
    public void Calculate_manual_mode_falls_back_to_global_values()
    {
        MemoryAllocationResult result = MemoryAllocation.Calculate(
            new GlobalLaunchSettings { AutomaticMemory = false, MinimumMemoryMb = 1024, MaximumMemoryMb = 3072 },
            instance: null,
            totalMb: 16384, availableMb: 8192);

        Assert.False(result.Automatic);
        Assert.Equal(3072, result.MaximumMb);
        Assert.Equal(1024, result.MinimumMb);
    }

    [Fact]
    public void Calculate_manual_mode_keeps_minimum_below_maximum()
    {
        MemoryAllocationResult result = MemoryAllocation.Calculate(
            new GlobalLaunchSettings { AutomaticMemory = false, MinimumMemoryMb = 8192, MaximumMemoryMb = 2048 },
            instance: null,
            totalMb: 16384, availableMb: 8192);

        Assert.Equal(2048, result.MaximumMb);
        Assert.Equal(2048, result.MinimumMb);
    }

    [Fact]
    public void Calculate_automatic_mode_respects_host_budget()
    {
        MemoryAllocationResult result = MemoryAllocation.Calculate(
            new GlobalLaunchSettings { AutomaticMemory = true },
            instance: null,
            totalMb: 8192, availableMb: 4096,
            modCount: 300, modded: true);

        Assert.True(result.Automatic);
        Assert.Equal(12288, result.RecommendedMb);
        Assert.True(result.MaximumMb <= 4096);
        Assert.True(result.MaximumMb >= MemoryAllocation.MinimumMb);
        Assert.True(result.BelowRecommendation);
        Assert.Equal(MemoryAllocation.MinimumMb, result.MinimumMb);
    }

    [Fact]
    public void Calculate_automatic_mode_uses_recommendation_on_big_hosts()
    {
        MemoryAllocationResult result = MemoryAllocation.Calculate(
            new GlobalLaunchSettings { AutomaticMemory = true },
            instance: null,
            totalMb: 65536, availableMb: 49152,
            modCount: 10, modded: true);

        Assert.True(result.Automatic);
        Assert.Equal(5120, result.RecommendedMb);
        Assert.Equal(5120, result.MaximumMb);
        Assert.False(result.BelowRecommendation);
    }

    [Fact]
    public void Calculate_automatic_mode_without_host_information_uses_defaults()
    {
        MemoryAllocationResult result = MemoryAllocation.Calculate(
            new GlobalLaunchSettings { AutomaticMemory = true },
            instance: null,
            totalMb: 0, availableMb: -1);

        Assert.True(result.Automatic);
        Assert.Equal(MemoryAllocation.DefaultMaximumMb, result.MaximumMb);
        Assert.Equal(MemoryAllocation.MinimumMb, result.MinimumMb);
    }

    [Theory]
    [InlineData(0, false, MemoryAllocation.DefaultMaximumMb)]
    [InlineData(10, true, 5120)]
    [InlineData(30, true, 6144)]
    [InlineData(80, true, 8192)]
    [InlineData(150, true, 10240)]
    [InlineData(250, true, 12288)]
    public void Calculate_recommendation_scales_with_mod_count(int modCount, bool modded, int expected)
    {
        MemoryAllocationResult result = MemoryAllocation.Calculate(
            new GlobalLaunchSettings { AutomaticMemory = true },
            instance: null,
            totalMb: 262144, availableMb: 196608,
            modCount: modCount, modded: modded);

        Assert.Equal(expected, result.RecommendedMb);
    }

    [Fact]
    public void Calculate_instance_switch_disables_automatic_mode()
    {
        MemoryAllocationResult result = MemoryAllocation.Calculate(
            new GlobalLaunchSettings { AutomaticMemory = true },
            new InstanceJavaConfig { AutomaticMemory = false, MaxMemoryMB = 6144, MinMemoryMB = 1024 },
            totalMb: 32768, availableMb: 16384);

        Assert.False(result.Automatic);
        Assert.Equal(6144, result.MaximumMb);
    }

    [Theory]
    [InlineData(1024, 4096)]
    [InlineData(1024, 12288)]
    public void Automatic_memory_is_capped_for_a_detected_32_bit_runtime(int minimum, int maximum)
    {
        var options = new MinecraftLaunchOptions
        {
            AutomaticMemory = true,
            MinimumMemoryMb = minimum,
            MaximumMemoryMb = maximum,
        };
        var runtime = new LaunchJvmRuntimeInfo("1.8.0_402", 8, "x86", 16384);

        MemoryAllocation.ApplyRuntimeLimits(options, runtime);

        Assert.Equal(MemoryAllocation.Minimum32BitAutomaticMb, options.MinimumMemoryMb);
        Assert.Equal(MemoryAllocation.Maximum32BitAutomaticMb, options.MaximumMemoryMb);
        Assert.True(options.MinimumMemoryMb <= options.MaximumMemoryMb);
    }

    [Theory]
    [InlineData("x64")]
    [InlineData("aarch64")]
    [InlineData("")]
    public void Automatic_memory_is_unchanged_when_runtime_is_not_known_32_bit(string architecture)
    {
        var options = new MinecraftLaunchOptions
        {
            AutomaticMemory = true,
            MinimumMemoryMb = 1024,
            MaximumMemoryMb = 5120,
        };

        MemoryAllocation.ApplyRuntimeLimits(options, new LaunchJvmRuntimeInfo("21.0.5", 21, architecture, 16384));

        Assert.Equal(1024, options.MinimumMemoryMb);
        Assert.Equal(5120, options.MaximumMemoryMb);
    }

    [Fact]
    public void Manual_memory_is_preserved_even_when_runtime_is_32_bit()
    {
        var options = new MinecraftLaunchOptions
        {
            AutomaticMemory = false,
            MinimumMemoryMb = 1024,
            MaximumMemoryMb = 2048,
        };

        MemoryAllocation.ApplyRuntimeLimits(options, new LaunchJvmRuntimeInfo("1.8.0_402", 8, "x86", 16384));

        Assert.Equal(1024, options.MinimumMemoryMb);
        Assert.Equal(2048, options.MaximumMemoryMb);
    }

    [Fact]
    public void SliderMaximum_never_drops_below_the_configured_value()
    {
        Assert.Equal(MemoryAllocation.NormalizeMaximum(8192),
            MemoryAllocation.SliderMaximum(4096, 8192));
        Assert.True(MemoryAllocation.SliderMaximum(65536, 2048) >= 2048);
        Assert.Equal(MemoryAllocation.MaximumMb, MemoryAllocation.SliderMaximum(long.MaxValue / 1024, 2048));
    }
}
