using System;
using System.IO;
using Mofumofu.Launcher.Services;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 调试页相关的轻量回归：性能探针报告格式与计时器登记表。
/// 调试页整体渲染由 <c>ContrastTests</c> 覆盖（它会构造并布局 DebugView），
/// 这里不再重复构造整页——那份成本会让整个无头套件明显变慢。
/// </summary>
[Collection("AgentSettings")]
[Trait("Category", "UI")]
public sealed class DebugViewPerfTests
{
    /// <summary>计时器登记表要能如实反映「有多少计时器还在跑」，否则诊断数字就是假的。</summary>
    [Fact]
    public void Ambient_timers_registry_tracks_started_and_stopped_timers()    {
        HeadlessUi.Run(() =>
        {
            int before = AmbientTimers.ActiveCount;

            var timer = AmbientTimers.Create(TimeSpan.FromMilliseconds(16));
            Assert.False(timer.IsEnabled);
            Assert.Equal(before, AmbientTimers.ActiveCount);

            timer.Start();
            Assert.True(timer.IsEnabled);
            Assert.Equal(before + 1, AmbientTimers.ActiveCount);

            timer.Stop();
            Assert.Equal(before, AmbientTimers.ActiveCount);

            // 登记过的对象数只增不减（弱引用，等 GC 回收），但活跃数必须回落。
            Assert.True(AmbientTimers.TrackedCount >= 1);
        });
    }

    /// <summary>
    /// 性能探针报告的格式契约：必须包含启动阶段、页面切换、内存与缓存四段，字段名稳定可解析。
    /// 报告会读取窗口 / 缓存统计，所以放在无头 UI 线程上跑（与真实探针一致）。
    /// </summary>
    [Fact]
    public void Probe_report_writes_startup_switch_and_memory_sections()
    {
        HeadlessUi.Run(() =>
        {
            string path = Path.Combine(AppContext.BaseDirectory, "test-data",
                "probe-" + Guid.NewGuid().ToString("N") + ".txt");
            try
            {
                Assert.True(PerfTrace.ParseProbeArguments(
                    new[] { "--perf-report", path, "--perf-pages", "home,settings" }));
                Assert.True(PerfTrace.ProbeMode);
                Assert.Equal(new[] { "home", "settings" }, PerfTrace.ProbePages);

                PerfTrace.Mark("probe-test");
                PerfTrace.WriteProbeReport(new[] { ("warm:home", 1.5) });

                Assert.True(File.Exists(path));
                string report = File.ReadAllText(path);
                Assert.Contains("[startup phases]", report, StringComparison.Ordinal);
                Assert.Contains("probe-test", report, StringComparison.Ordinal);
                Assert.Contains("[page switches]", report, StringComparison.Ordinal);
                Assert.Contains("warm:home", report, StringComparison.Ordinal);
                Assert.Contains("[memory]", report, StringComparison.Ordinal);
                Assert.Contains("idleReclaimCollects", report, StringComparison.Ordinal);
                Assert.Contains("idleReclaimWorkingSetTrims", report, StringComparison.Ordinal);
                // GC 提交量 / 堆大小 / 碎片：区分「GC 保留的提交内存」与「活对象」，后续内存回归靠它们判断。
                Assert.Contains("gcCommittedMiB", report, StringComparison.Ordinal);
                Assert.Contains("gcHeapSizeMiB", report, StringComparison.Ordinal);
                Assert.Contains("gcFragmentationMiB", report, StringComparison.Ordinal);
                Assert.Contains("[caches]", report, StringComparison.Ordinal);
                Assert.Contains("pageCache", report, StringComparison.Ordinal);
            }
            finally
            {
                PerfTrace.ResetProbeForTests();
                Assert.False(PerfTrace.ProbeMode);
                if (File.Exists(path)) File.Delete(path);
            }
        });
    }
}
