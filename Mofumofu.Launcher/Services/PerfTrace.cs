using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using MofuCore.Log;

namespace Mofumofu.Launcher.Services;

/// <summary>
/// 启动阶段计时与运行时采样：一次启动只记录十余个时间点，开销在微秒级，
/// 正常使用时只写一行 INFO 汇总，不参与任何热路径。
/// <c>--perf-report &lt;file&gt;</c> 会把完整报告写到文件后退出，供对照测试重复执行。
/// </summary>
public static class PerfTrace
{
    private static readonly long StartTicks = Stopwatch.GetTimestamp();
    private static readonly object Gate = new();
    private static readonly List<(string Name, double Milliseconds)> Marks = new(32);

    private static bool _startupReported;

    /// <summary>性能探针模式：跳过单实例锁、不写设置，测完写报告退出。</summary>
    public static bool ProbeMode { get; private set; }

    /// <summary>探针报告输出路径（<c>--perf-report</c> 参数）。</summary>
    public static string? ProbePath { get; private set; }

    /// <summary>探针里按顺序切换的页面 id（<c>--perf-pages a,b,c</c>）。</summary>
    public static string[] ProbePages { get; private set; } = [];

    /// <summary>
    /// 探针切完页面后的静置时长（<c>--perf-hold ms</c>）。
    /// 异步加载、转场动画收尾和延迟的 GC 都落定后内存才是稳态，样本之间的离散度也会小很多。
    /// </summary>
    public static int ProbeHoldMs { get; private set; }

    /// <summary>
    /// 页面缓存条目数的取值回调：由 <see cref="MainWindow"/> 在构造时注册。
    /// 诊断设施不直接引用窗口类型，避免在没有 UI 的宿主里把整条窗口初始化链拉起来。
    /// </summary>
    public static Func<int>? PageCacheProbe { get; set; }

    /// <summary>从进程内第一行可执行代码起算的毫秒数。</summary>
    public static double ElapsedMs => Stopwatch.GetElapsedTime(StartTicks).TotalMilliseconds;

    public static IReadOnlyList<(string Name, double Milliseconds)> Snapshot()
    {
        lock (Gate) return Marks.ToArray();
    }

    /// <summary>记录一个启动阶段。同一阶段名重复记录时只保留第一次。</summary>
    public static void Mark(string name)
    {
        double elapsed = ElapsedMs;
        lock (Gate)
        {
            foreach (var mark in Marks)
            {
                if (string.Equals(mark.Name, name, StringComparison.Ordinal)) return;
            }

            Marks.Add((name, elapsed));
        }
    }

    /// <summary>解析探针参数；返回是否进入探针模式。</summary>
    public static bool ParseProbeArguments(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--perf-report", StringComparison.OrdinalIgnoreCase))
            {
                ProbeMode = true;
                ProbePath = i + 1 < args.Length ? args[i + 1] : "perf-report.txt";
            }
            else if (string.Equals(args[i], "--perf-pages", StringComparison.OrdinalIgnoreCase) &&
                     i + 1 < args.Length)
            {
                ProbePages = args[i + 1]
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            }
            else if (string.Equals(args[i], "--perf-hold", StringComparison.OrdinalIgnoreCase) &&
                     i + 1 < args.Length &&
                     int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int hold))
            {
                ProbeHoldMs = Math.Clamp(hold, 0, 60_000);
            }
        }

        return ProbeMode;
    }

    /// <summary>
    /// 测试用：复原探针静态开关。否则本地非 MOFU_CI 构建里，后续打开的 MainWindow 会在首帧后进入探针并 Exit(0)。
    /// </summary>
    internal static void ResetProbeForTests()
    {
        ProbeMode = false;
        ProbePath = null;
        ProbePages = [];
        ProbeHoldMs = 0;
    }

    /// <summary>首次进入主窗口时把启动汇总写进日志（一次启动一行）。</summary>
    public static void ReportStartupOnce()
    {
        if (ProbeMode) return;

        lock (Gate)
        {
            if (_startupReported) return;
            _startupReported = true;
        }

        if (!LocalSettings.Current.PerfDiagnostics) return;

        var builder = new StringBuilder("[Perf] 启动阶段：");
        foreach (var (name, milliseconds) in Snapshot())
        {
            builder.Append(name).Append('=').Append(milliseconds.ToString("F1", CultureInfo.InvariantCulture)).Append("ms ");
        }

        builder.Append("工作集=").Append(ToMiB(Environment.WorkingSet).ToString("F1", CultureInfo.InvariantCulture)).Append("MiB");
        builder.Append(" 托管堆=").Append(ToMiB(GC.GetTotalMemory(false)).ToString("F1", CultureInfo.InvariantCulture)).Append("MiB");
        LogWrite.Write("INFO", builder.ToString());
    }

    /// <summary>把完整诊断报告写到 <see cref="ProbePath"/>。</summary>
    public static void WriteProbeReport(IEnumerable<(string Name, double Milliseconds)> pageSwitches)
    {
        if (ProbePath is not { Length: > 0 } path) return;

        var builder = new StringBuilder();
        builder.AppendLine("Mofumofu.Launcher performance probe");
        builder.AppendLine("runtime=" + System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription);
        builder.AppendLine("os=" + Environment.OSVersion.VersionString);
        builder.AppendLine();

        builder.AppendLine("[startup phases]");
        foreach (var (name, milliseconds) in Snapshot())
        {
            builder.AppendLine($"{name}\t{milliseconds.ToString("F2", CultureInfo.InvariantCulture)}");
        }

        builder.AppendLine();
        builder.AppendLine("[page switches]");
        foreach (var (name, milliseconds) in pageSwitches)
        {
            builder.AppendLine($"{name}\t{milliseconds.ToString("F2", CultureInfo.InvariantCulture)}");
        }

        builder.AppendLine();
        builder.AppendLine("[memory]");
        builder.AppendLine($"workingSetMiB\t{ToMiB(Environment.WorkingSet).ToString("F2", CultureInfo.InvariantCulture)}");
        using (var process = Process.GetCurrentProcess())
        {
            builder.AppendLine($"privateMiB\t{ToMiB(process.PrivateMemorySize64).ToString("F2", CultureInfo.InvariantCulture)}");
            builder.AppendLine($"peakWorkingSetMiB\t{ToMiB(process.PeakWorkingSet64).ToString("F2", CultureInfo.InvariantCulture)}");
            builder.AppendLine($"threads\t{process.Threads.Count}");
        }

        builder.AppendLine($"managedHeapMiB\t{ToMiB(GC.GetTotalMemory(false)).ToString("F2", CultureInfo.InvariantCulture)}");
        try
        {
            GCMemoryInfo gcInfo = GC.GetGCMemoryInfo();
            builder.AppendLine($"gcCommittedMiB\t{ToMiB(gcInfo.TotalCommittedBytes).ToString("F2", CultureInfo.InvariantCulture)}");
            builder.AppendLine($"gcHeapSizeMiB\t{ToMiB(gcInfo.HeapSizeBytes).ToString("F2", CultureInfo.InvariantCulture)}");
            builder.AppendLine($"gcFragmentationMiB\t{ToMiB(gcInfo.FragmentedBytes).ToString("F2", CultureInfo.InvariantCulture)}");
        }
        catch (Exception)
        {
            // 诊断字段读取失败不影响报告其它内容。
        }
        builder.AppendLine($"gc0\t{GC.CollectionCount(0)}");
        builder.AppendLine($"gc1\t{GC.CollectionCount(1)}");
        builder.AppendLine($"gc2\t{GC.CollectionCount(2)}");
        builder.AppendLine($"allocatedMiB\t{ToMiB(GC.GetTotalAllocatedBytes(false)).ToString("F2", CultureInfo.InvariantCulture)}");
        builder.AppendLine($"threadPoolThreads\t{ThreadPool.ThreadCount}");
        builder.AppendLine($"threadPoolPending\t{ThreadPool.PendingWorkItemCount}");
        builder.AppendLine($"uptimeMs\t{ElapsedMs.ToString("F2", CultureInfo.InvariantCulture)}");
        builder.AppendLine($"idleReclaimCollects\t{MemoryReclaimer.CollectCount}");
        builder.AppendLine($"idleReclaimWorkingSetTrims\t{MemoryReclaimer.WorkingSetTrimCount}");

        builder.AppendLine();
        builder.AppendLine("[caches]");
        builder.AppendLine($"pageCache\t{PageCacheProbe?.Invoke() ?? 0}");
        builder.AppendLine($"instanceSnapshot\t{InstanceCatalog.CachedCount}");
        builder.AppendLine($"iconCache\t{ResourceIconCache.CachedCount}");
        builder.AppendLine($"coverCache\t{Music.CoverCache.CachedCount}");
        builder.AppendLine($"skinHeadCache\t{SkinHeadService.CachedCount}");
        builder.AppendLine($"wallpaperThumbnails\t{Wallpaper.WallpaperThumbnails.CachedCount}");

        try
        {
            string full = Path.GetFullPath(path);
            string? directory = Path.GetDirectoryName(full);
            if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(full, builder.ToString(), new UTF8Encoding(false));
        }
        catch (Exception error)
        {
            LogWrite.Write("ERROR", "[Perf] 写探针报告失败：" + error.Message);
        }
    }

    /// <summary>字节 → MiB。</summary>
    public static double ToMiB(long bytes) => bytes / (1024d * 1024d);

    /// <summary>当前活跃的 <see cref="System.Diagnostics.Stopwatch"/> 计时点数量，仅调试页用。</summary>
    public static int MarkCount
    {
        get
        {
            lock (Gate) return Marks.Count;
        }
    }
}
