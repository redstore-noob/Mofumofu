using System;
using Mofumofu.Launcher.Services;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>闲置内存回收的对外契约：统计只在操作成功后累加，非 Windows 上工作集裁剪安全地不生效。</summary>
public sealed class MemoryReclaimerTests
{
    [Fact]
    public void Collect_managed_garbage_increments_completed_collection_counter()
    {
        int before = MemoryReclaimer.CollectCount;
        MemoryReclaimer.CollectManagedGarbage();
        Assert.Equal(before + 1, MemoryReclaimer.CollectCount);
    }

    [Fact]
    public void Trim_working_set_reports_windows_support_truthfully()
    {
        int before = MemoryReclaimer.WorkingSetTrimCount;
        bool trimmed = MemoryReclaimer.TrimWorkingSet();
        if (OperatingSystem.IsWindows()) Assert.True(trimmed);
        else Assert.False(trimmed);
        Assert.Equal(before + (trimmed ? 1 : 0), MemoryReclaimer.WorkingSetTrimCount);
    }
}
