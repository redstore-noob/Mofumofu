using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;

namespace Mofumofu.Launcher.Services;

/// <summary>
/// 帧率探针：按渲染时钟逐帧采样真实的帧间隔，在切页、滚动、持续动画等场景下
/// 记录平均帧、95/99 分位、最差帧与超预算帧数，写成 JSON 报告。
/// <para>
/// 口径说明：连续渲染期间的帧间隔进入「帧统计」；两帧之间超过 100 ms 的空档单独归类为
/// 「停顿」或「空闲间隔」，不会混进平均值里把数字做漂亮。
/// </para>
/// </summary>
public static class FrameProbe
{
    /// <summary>转场 / 滚动期间用的位图缓存模式（Avalonia 12 的 Visual.CacheMode）。</summary>
    public static readonly CacheMode? BitmapCacheMode = CacheMode.Parse("BitmapCache");

    /// <summary>探针模式：跳过单实例锁、不写设置。</summary>
    public static bool ProbeMode { get; private set; }

    /// <summary>报告输出路径（<c>--perf-frames</c> 参数）。</summary>
    public static string? ReportPath { get; private set; }

    /// <summary>要跑的场景名（<c>--perf-scenarios</c> 参数），空表示全部场景。</summary>
    public static string[] Scenarios { get; private set; } = [];

    /// <summary>单帧预算（毫秒），60 Hz 为 16.67。</summary>
    public const double Budget60Hz = 1000d / 60d;

    /// <summary>超过这个间隔算「空档」，不进入平均帧统计。</summary>
    private const double GapThresholdMs = 100d;

    /// <summary>解析探针参数；返回是否进入探针模式。</summary>
    public static bool ParseArguments(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--perf-frames", StringComparison.OrdinalIgnoreCase))
            {
                ProbeMode = true;
                ReportPath = i + 1 < args.Length ? args[i + 1] : "perf-frames.json";
            }
            else if (string.Equals(args[i], "--perf-scenarios", StringComparison.OrdinalIgnoreCase) &&
                     i + 1 < args.Length)
            {
                Scenarios = args[i + 1]
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            }
        }

        return ProbeMode;
    }

    /// <summary>一次切页的同步耗时拆分。</summary>
    public sealed class NavigationTiming
    {
        /// <summary>整段同步耗时。</summary>
        public double SyncMs { get; set; }

        /// <summary>把宿主挂回视觉树的耗时（首次进入该页时会带样式与逻辑树附加）。</summary>
        public double AttachMs { get; set; }

        /// <summary>把已挂载页面重新置为可见的耗时（会触发整棵子树重新测量）。</summary>
        public double ShowMs { get; set; }

        /// <summary>本次是否真的挂回了视觉树。</summary>
        public bool Attached { get; set; }
    }

    /// <summary>一次切页的细节。</summary>
    public sealed class NavInfo
    {
        public string Page { get; set; } = "";
        public bool Cached { get; set; }
        public double SyncMs { get; set; }
        public double AttachMs { get; set; }
        public double ShowMs { get; set; }
        public bool Attached { get; set; }
        public int FramesInWindow { get; set; }
        public double MaxIntervalInWindowMs { get; set; }
        public double FirstFrameLatencyMs { get; set; }
    }

    /// <summary>单个场景的统计结果。</summary>
    public sealed class ScenarioResult
    {
        public string Name { get; set; } = "";
        public int Frames { get; set; }
        public double DurationMs { get; set; }
        public double AvgMs { get; set; }
        public double P50Ms { get; set; }
        public double P95Ms { get; set; }
        public double P99Ms { get; set; }
        public double MaxMs { get; set; }
        public double Fps { get; set; }
        public int OverBudgetFrames { get; set; }
        public int Stalls { get; set; }
        public double WorstStallMs { get; set; }
        public int IdleGaps { get; set; }
        public List<double> SwitchMs { get; set; } = [];
        public List<NavInfo> Navs { get; set; } = [];

        /// <summary>逐帧时间线（相对毫秒:间隔毫秒），用于定位卡顿落在哪一帧。</summary>
        public List<string> Timeline { get; set; } = [];

        /// <summary>滚动场景：内容高度与实际滚动的距离。</summary>
        public double ScrollExtent { get; set; }
        public double ScrollTravel { get; set; }
    }

    /// <summary>把结果写成 JSON 报告。</summary>
    public static void WriteReport(IReadOnlyList<ScenarioResult> results, string path, double renderScaling)
    {
        var payload = new
        {
            runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            os = Environment.OSVersion.VersionString,
            refreshRateHz = DisplayRefreshRate(),
            renderScaling,
            budgetMs = Budget60Hz,
            scenarios = results,
        };

        var options = new JsonSerializerOptions { WriteIndented = true };
        string json = JsonSerializer.Serialize(payload, options);

        try
        {
            string full = Path.GetFullPath(path);
            string? directory = Path.GetDirectoryName(full);
            if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(full, json, new UTF8Encoding(false));
        }
        catch (Exception error)
        {
            MofuCore.Log.LogWrite.Write("ERROR", "[FrameProbe] 写报告失败：" + error.Message);
        }
    }

    /// <summary>读取当前显示器的刷新率（Hz）；读不到时返回 0。</summary>
    public static int DisplayRefreshRate()
    {
        if (!OperatingSystem.IsWindows()) return 0;

        try
        {
            const int size = 220; // DEVMODEW
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                for (int i = 0; i < size; i++) Marshal.WriteByte(buffer, i, 0);
                Marshal.WriteInt16(buffer, 68, size);            // dmSize
                Marshal.WriteInt32(buffer, 72, 0x400000);        // dmFields: DM_DISPLAYFREQUENCY
                if (!EnumDisplaySettings(null, -1, buffer)) return 0;
                return Marshal.ReadInt32(buffer, 184);           // dmDisplayFrequency
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch
        {
            return 0;
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettings(string? deviceName, int modeNum, IntPtr devMode);
}

/// <summary>
/// 逐帧采样器：回调到达时刻即视为「这一帧被处理完的时刻」，
/// 因此 UI 线程卡住会直接体现为两次回调之间的时间变长。
/// </summary>
public sealed class FrameSampler
{
    private readonly List<(double AtMs, double IntervalMs)> _samples = new(4096);
    private readonly List<(double FromMs, double ToMs)> _active = [];
    private TopLevel? _top;
    private double _lastMs = -1;
    private bool _running;

    /// <summary>开始采样：请求渲染时钟的下一帧回调。</summary>
    public void Start(TopLevel top)
    {
        _top = top;
        _samples.Clear();
        _active.Clear();
        _lastMs = -1;
        _running = true;
        top.RequestAnimationFrame(OnFrame);
    }

    /// <summary>停止采样。</summary>
    public void Stop() => _running = false;

    /// <summary>采样是否仍在进行。</summary>
    public bool IsRunning => _running;

    /// <summary>标记一段「界面应当持续出帧」的活跃区间（毫秒，基于同一条时间轴）。</summary>
    public void MarkActive(double fromMs, double toMs) => _active.Add((fromMs, toMs));

    /// <summary>当前时间轴（毫秒），与采样使用同一基准。</summary>
    public static double NowMs => Stopwatch.GetElapsedTime(ProcessStart).TotalMilliseconds;

    private static readonly long ProcessStart = Stopwatch.GetTimestamp();

    private void OnFrame(TimeSpan tick)
    {
        if (!_running) return;

        double now = NowMs;
        if (_lastMs >= 0)
        {
            double interval = now - _lastMs;
            if (interval > 0 && interval < 60000) _samples.Add((now, interval));
        }

        _lastMs = now;
        _top?.RequestAnimationFrame(OnFrame);
    }

    /// <summary>汇总统计：连续帧与空档分开算。</summary>
    public FrameProbe.ScenarioResult Summarize(string name)
    {
        var result = new FrameProbe.ScenarioResult { Name = name };

        List<double> continuous = [];
        foreach ((double at, double interval) in _samples)
        {
            if (interval < 100d) continuous.Add(interval);
            else if (IsActive(at - interval, at)) result.Stalls++;
            else result.IdleGaps++;
        }

        if (continuous.Count > 0)
        {
            double[] sorted = continuous.OrderBy(v => v).ToArray();
            result.Frames = sorted.Length;
            result.AvgMs = sorted.Average();
            result.P50Ms = Percentile(sorted, 0.50);
            result.P95Ms = Percentile(sorted, 0.95);
            result.P99Ms = Percentile(sorted, 0.99);
            result.MaxMs = sorted[^1];
            result.Fps = result.AvgMs > 0 ? 1000d / result.AvgMs : 0;
            result.OverBudgetFrames = sorted.Count(v => v > FrameProbe.Budget60Hz * 1.5);
        }

        foreach ((double at, double interval) in _samples)
        {
            if (interval >= 100d && IsActive(at - interval, at))
                result.WorstStallMs = Math.Max(result.WorstStallMs, interval);
        }

        if (_samples.Count > 0)
        {
            double first = _samples[0].AtMs - _samples[0].IntervalMs;
            result.DurationMs = _samples[^1].AtMs - first;
        }

        return result;
    }

    private bool IsActive(double fromMs, double toMs)
    {
        foreach ((double from, double to) in _active)
        {
            if (from <= toMs && to >= fromMs) return true;
        }

        return false;
    }

    /// <summary>取某个时间窗口内的帧数与最长帧间隔。</summary>
    public (int Frames, double MaxInterval, double FirstFrameLatency) Inspect(double fromMs, double toMs)
    {
        int frames = 0;
        double maxInterval = 0;
        double firstLatency = -1;

        foreach ((double at, double interval) in _samples)
        {
            if (at < fromMs || at > toMs) continue;
            frames++;
            if (interval > maxInterval) maxInterval = interval;
            if (firstLatency < 0) firstLatency = at - fromMs;
        }

        return (frames, maxInterval, firstLatency);
    }

    /// <summary>逐帧时间线（相对毫秒:间隔毫秒）。</summary>
    public List<string> BuildTimeline(int maxEntries = 600)
    {
        var lines = new List<string>();
        if (_samples.Count == 0) return lines;

        double origin = _samples[0].AtMs - _samples[0].IntervalMs;
        foreach ((double at, double interval) in _samples)
        {
            if (lines.Count >= maxEntries) break;
            lines.Add((at - origin).ToString("F1", CultureInfo.InvariantCulture) + ":" +
                      interval.ToString("F1", CultureInfo.InvariantCulture));
        }

        return lines;
    }

    private static double Percentile(double[] sorted, double percentile)
    {
        if (sorted.Length == 0) return 0;
        double position = percentile * (sorted.Length - 1);
        int lower = (int)Math.Floor(position);
        int upper = (int)Math.Ceiling(position);
        if (lower == upper) return sorted[lower];
        double weight = position - lower;
        return sorted[lower] * (1 - weight) + sorted[upper] * weight;
    }
}

/// <summary>
/// 场景执行器：按固定脚本驱动主窗口（切页、滚动、静止），在每个场景里采集帧间隔。
/// 只读取界面状态，不改变任何视觉设置。
/// </summary>
public static class FrameProbeRunner
{
    /// <summary>跑完全部场景并返回统计结果。</summary>
    public static async Task<List<FrameProbe.ScenarioResult>> RunAsync(
        Func<string, FrameProbe.NavigationTiming> navigate,
        Control root,
        TopLevel top,
        Func<string, bool>? isCached = null,
        Func<Control?>? currentHost = null,
        IReadOnlyList<string>? only = null)
    {
        var results = new List<FrameProbe.ScenarioResult>();
        var wanted = only is { Count: > 0 } ? new HashSet<string>(only, StringComparer.OrdinalIgnoreCase)
                                            : null;

        async Task<bool> ShouldRun(string name) => wanted is null || wanted.Contains(name);

        // 1) 静止：窗口不做任何事。持续动画（吉祥物、壁纸）若在跑，这里会看到连续帧。
        if (await ShouldRun("idle"))
        {
            var sampler = new FrameSampler();
            sampler.Start(top);
            await Task.Delay(600);
            sampler.MarkActive(FrameSampler.NowMs, FrameSampler.NowMs + 2000);
            await Task.Delay(2000);
            sampler.Stop();
            var idleResult = sampler.Summarize("idle");
            idleResult.Timeline = sampler.BuildTimeline();
            results.Add(idleResult);
        }

        // 页面数控制在缓存预算（默认 8 页）以内，热切页才是真的「热」。
        string[] pages = ["instances", "download", "music", "settings", "creator", "account"];

        async Task<List<FrameProbe.NavInfo>> RunNavigationPass(FrameSampler sampler, List<double> switches)
        {
            var navs = new List<FrameProbe.NavInfo>();

            foreach (string page in pages.Append("home"))
            {
                bool cached = isCached?.Invoke(page) ?? false;
                double start = FrameSampler.NowMs;
                FrameProbe.NavigationTiming timing = navigate(page);
                switches.Add(timing.SyncMs);
                double windowEnd = start + 450;
                sampler.MarkActive(start, windowEnd);
                await Task.Delay(450);

                var (frames, maxInterval, firstLatency) = sampler.Inspect(start, windowEnd);
                navs.Add(new FrameProbe.NavInfo
                {
                    Page = page,
                    Cached = cached,
                    SyncMs = timing.SyncMs,
                    AttachMs = timing.AttachMs,
                    ShowMs = timing.ShowMs,
                    Attached = timing.Attached,
                    FramesInWindow = frames,
                    MaxIntervalInWindowMs = maxInterval,
                    FirstFrameLatencyMs = firstLatency,
                });
            }

            return navs;
        }

        // 2) 冷切页：每个页面第一次打开，含构造与数据加载。
        if (await ShouldRun("nav-cold"))
        {
            var sampler = new FrameSampler();
            sampler.Start(top);
            var switches = new List<double>();
            var navs = await RunNavigationPass(sampler, switches);
            sampler.Stop();

            var result = sampler.Summarize("nav-cold");
            result.SwitchMs = switches;
            result.Navs = navs;
            result.Timeline = sampler.BuildTimeline();
            results.Add(result);
        }

        // 3) 热切页：页面已缓存，只剩过渡动画的开销。
        if (await ShouldRun("nav-warm"))
        {
            var sampler = new FrameSampler();
            sampler.Start(top);
            var switches = new List<double>();
            var navs = await RunNavigationPass(sampler, switches);
            sampler.Stop();

            var result = sampler.Summarize("nav-warm");
            result.SwitchMs = switches;
            result.Navs = navs;
            result.Timeline = sampler.BuildTimeline();
            results.Add(result);
        }

        // 4) 滚动：在有可滚内容的页面来回滚，制造持续的重绘与合成压力。
        //    第二遍把页面也放进位图缓存：滚动只改偏移不改内容，缓存应当命中。
        if (await ShouldRun("scroll"))
        {
            string[] probePages = (Environment.GetEnvironmentVariable("MOFU_PROBE_SCROLL_PAGES") ?? "settings,creator,music,instances,download")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            string[] probeVariants = (Environment.GetEnvironmentVariable("MOFU_PROBE_SCROLL_VARIANTS") ?? "plain")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            foreach (string page in probePages)
            {
            navigate(page);
            await Task.Delay(700);

            // 只在当前页面宿主里找滚动容器：整棵树里还挂着已停用页面（保留挂载），
            // 它们的滚动容器根本不在屏幕上，测到的帧率没有意义。
            Control? host = currentHost?.Invoke();
            ScrollViewer? viewer = FindScrollViewer(host ?? root);
            if (viewer is not null && viewer.Extent.Height > viewer.Viewport.Height)
            {
                foreach (string variant in probeVariants)
                {
                    ApplyEffectMode(root, variant);

                    Control? wallpaper = FindByName(root, "InAppWallpaper");
                    if (variant.StartsWith("wallcache", StringComparison.Ordinal) && wallpaper is not null)
                        wallpaper.CacheMode = FrameProbe.BitmapCacheMode;
                    if (variant == "wallcache-noglass")
                        ApplyEffectMode(root, "dropbackdrop");

                    await Task.Delay(300);

                    var sampler = new FrameSampler();
                    sampler.Start(top);
                    sampler.MarkActive(FrameSampler.NowMs, FrameSampler.NowMs + 2400);

                    double direction = 1;
                    double travel = 0;
                    double lastOffset = viewer.Offset.Y;
                    for (int i = 0; i < 120 && sampler.IsRunning; i++)
                    {
                        double extent = Math.Max(0, viewer.Extent.Height - viewer.Viewport.Height);
                        double offset = viewer.Offset.Y + direction * 24d;
                        if (offset <= 0 || offset >= extent)
                        {
                            direction = -direction;
                            offset = Math.Clamp(offset, 0, extent);
                        }

                        viewer.Offset = new Vector(viewer.Offset.X, offset);
                        travel += Math.Abs(viewer.Offset.Y - lastOffset);
                        lastOffset = viewer.Offset.Y;
                        if (i == 60)
                        {
                            string shotName = "scroll-" + variant + "-mid.png";
                            string? shotDir = Path.GetDirectoryName(Path.GetFullPath(FrameProbe.ReportPath ?? "perf-frames.json"));
                            FrameProbeRunner.Capture(root, Path.Combine(shotDir ?? ".", Path.GetFileNameWithoutExtension(FrameProbe.ReportPath ?? "perf-frames.json") + "." + shotName));
                        }
                        await Task.Delay(16);
                    }

                    sampler.Stop();
                    if (host is not null) host.CacheMode = null;
                    if (wallpaper is not null) wallpaper.CacheMode = null;
                    RestoreEffects(root);
                    var result = sampler.Summarize("scroll-" + page + "-" + variant);
                    result.ScrollExtent = viewer.Extent.Height;
                    result.ScrollTravel = travel;
                    results.Add(result);
                    await Task.Delay(300);
                }
            }
            }
        }

        // 9) 整页缩放微基准：直接缩放当前页面宿主，量出「缩放 × 页面内容」的成本；
        //    再关一次玻璃模糊重复，隔离毛玻璃在缩放过程中的占比。
        if (await ShouldRun("page-scale-bench") && currentHost is not null)
        {
            foreach (bool glass in new[] { true, false })
            {
                GlassEffects.SetEnabled(glass);
                await Task.Delay(500);

                Control? host = currentHost();
                if (host is null) continue;

                var scale = new ScaleTransform(1, 1);
                host.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);
                host.RenderTransform = scale;

                var sampler = new FrameSampler();
                sampler.Start(top);
                sampler.MarkActive(FrameSampler.NowMs, FrameSampler.NowMs + 2000);
                for (int i = 0; i < 120 && sampler.IsRunning; i++)
                {
                    double phase = (i % 40) / 40.0;
                    double value = 0.92 + 0.08 * (phase < 0.5 ? phase * 2 : 2 - phase * 2);
                    scale.ScaleX = value;
                    scale.ScaleY = value;
                    await Task.Delay(16);
                }

                sampler.Stop();
                host.RenderTransform = null;
                var result = sampler.Summarize("page-scale-bench-" + (glass ? "glass" : "noglass"));
                result.Timeline = sampler.BuildTimeline();
                results.Add(result);
                await Task.Delay(400);
            }

            GlassEffects.SetEnabled(LocalSettings.Current.PanelBlur);
        }

        // 8) 转场瞬间取证：在淡入淡出进行到一半时抓帧，
        //    用来确认转场视觉（交叉淡入 + 缩放）没有被优化改动影响。
        if (await ShouldRun("transition-shot"))
        {
            string? directory = Path.GetDirectoryName(Path.GetFullPath(FrameProbe.ReportPath ?? "perf-frames.json"));
            string baseName = Path.GetFileNameWithoutExtension(FrameProbe.ReportPath ?? "perf-frames.json");

            navigate("settings");
            await Task.Delay(700);
            navigate("home");
            await Task.Delay(45);
            FrameProbeRunner.Capture(root, Path.Combine(directory ?? ".", baseName + ".transition-45ms.png"));
            await Task.Delay(75);
            FrameProbeRunner.Capture(root, Path.Combine(directory ?? ".", baseName + ".transition-120ms.png"));
            await Task.Delay(500);

            // 账号页里有 WebView2 与 3D 皮肤预览：位图缓存能否正确捕获原生控件？
            navigate("home");
            await Task.Delay(700);
            navigate("account");
            await Task.Delay(60);
            FrameProbeRunner.Capture(root, Path.Combine(directory ?? ".", baseName + ".account-60ms.png"));
            await Task.Delay(80);
            FrameProbeRunner.Capture(root, Path.Combine(directory ?? ".", baseName + ".account-140ms.png"));
            await Task.Delay(600);
            FrameProbeRunner.Capture(root, Path.Combine(directory ?? ".", baseName + ".account-settled.png"));
        }

        // 7) 缩放微基准：只缩放一个小控件，隔离「缩放导致整棵子树重新栅格化」的成本。
        //    empty=空容器，text=带文字，blur=带毛玻璃。用来判断重新栅格化到底贵在哪。
        if (await ShouldRun("scale-bench"))
        {
            foreach (string kind in new[] { "empty", "text", "blur" })
            {
                Control bench = BuildScaleBench(kind);
                ((Panel)root).Children.Add(bench);
                await Task.Delay(300);

                var sampler = new FrameSampler();
                sampler.Start(top);
                sampler.MarkActive(FrameSampler.NowMs, FrameSampler.NowMs + 2000);

                var scale = new ScaleTransform(0.92, 0.92);
                bench.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);
                bench.RenderTransform = scale;
                for (int i = 0; i < 120 && sampler.IsRunning; i++)
                {
                    double phase = (i % 40) / 40.0;
                    double value = 0.92 + 0.08 * (phase < 0.5 ? phase * 2 : 2 - phase * 2);
                    scale.ScaleX = value;
                    scale.ScaleY = value;
                    await Task.Delay(16);
                }

                sampler.Stop();
                ((Panel)root).Children.Remove(bench);
                var result = sampler.Summarize("scale-bench-" + kind);
                result.Timeline = sampler.BuildTimeline();
                results.Add(result);
                await Task.Delay(300);
            }
        }

        // 6) 收尾的静止段：此时多个页面已经停用并留在树上，
        //    这一段能看出「停用页面留在树上」本身有没有额外渲染开销。
        if (await ShouldRun("idle-after"))
        {
            var sampler = new FrameSampler();
            sampler.Start(top);
            await Task.Delay(600);
            sampler.MarkActive(FrameSampler.NowMs, FrameSampler.NowMs + 2000);
            await Task.Delay(2000);
            sampler.Stop();
            results.Add(sampler.Summarize("idle-after"));
        }

        // 5) 3D 皮肤预览：账号页的实时渲染与动画负载。
        if (await ShouldRun("skin"))
        {
            navigate("account");
            await Task.Delay(800);

            var sampler = new FrameSampler();
            sampler.Start(top);
            sampler.MarkActive(FrameSampler.NowMs, FrameSampler.NowMs + 2500);
            await Task.Delay(2500);
            sampler.Stop();
            results.Add(sampler.Summarize("skin"));
        }

        return results;
    }

    /// <summary>按名字找控件。</summary>
    private static Control? FindByName(Control root, string name)
    {
        try
        {
            return root.GetVisualDescendants().OfType<Control>().FirstOrDefault(c => c.Name == name);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>诊断用：临时去掉某类毛玻璃效果，看哪一类在花钱。</summary>
    private static void ApplyEffectMode(Control root, string mode)
    {
        try
        {
            foreach (Visual visual in root.GetVisualDescendants())
            {
                if (mode is "dropbackdrop" or "dropboth")
                    visual.BackdropEffect = null;
            }
        }
        catch
        {
        }
    }

    /// <summary>把被诊断改动的效果还原（走产品自己的刷新逻辑，避免猜错半径）。</summary>
    private static void RestoreEffects(Control root)
    {
        try
        {
            GlassEffects.Refresh();
        }
        catch
        {
        }
    }

    /// <summary>把所有带 backdrop 效果的视觉改用子树包围盒采样。</summary>
    private static void SetBackdropBoundsSubtree(Control root)
    {
        try
        {
            foreach (Visual visual in root.GetVisualDescendants())
            {
                if (visual.BackdropEffect is not null)
                    visual.BackdropEffectBoundsSource = BackdropEffectBoundsSource.Subtree;
            }
        }
        catch
        {
        }
    }

    /// <summary>缩放微基准用的小控件。</summary>
    private static Control BuildScaleBench(string kind)
    {
        var grid = new Grid
        {
            Width = 320,
            Height = 200,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Background = new SolidColorBrush(Color.FromArgb(120, 30, 30, 40)),
        };

        if (kind == "text")
        {
            grid.Children.Add(new TextBlock
            {
                Text = "Mofumofu 启动器 · 60 FPS 缩放微基准",
                Foreground = Brushes.White,
                FontSize = 18,
            });
        }
        else if (kind == "blur")
        {
            grid.Children.Add(new Border
            {
                Width = 220,
                Height = 120,
                Background = new SolidColorBrush(Color.FromArgb(110, 255, 255, 255)),
                Effect = new BlurEffect { Radius = 24 },
            });
        }

        return grid;
    }

    /// <summary>在视觉树里找可滚动高度最大的容器（只看内容高度，不看视口）。</summary>
    private static ScrollViewer? FindScrollViewer(Control root)
    {
        try
        {
            return root.GetVisualDescendants()
                .OfType<ScrollViewer>()
                .Where(viewer => viewer.IsVisible)
                .OrderByDescending(viewer => viewer.Extent.Height - viewer.Viewport.Height)
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>把当前界面渲染成 PNG，用于视觉回归对照。</summary>
    public static void Capture(Control root, string path)
    {
        try
        {
            int width = Math.Max(1, (int)Math.Ceiling(root.Bounds.Width));
            int height = Math.Max(1, (int)Math.Ceiling(root.Bounds.Height));
            using var bitmap = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
            bitmap.Render(root);

            string full = Path.GetFullPath(path);
            string? directory = Path.GetDirectoryName(full);
            if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
            bitmap.Save(full);
        }
        catch (Exception error)
        {
            MofuCore.Log.LogWrite.Write("ERROR", "[FrameProbe] 截图失败：" + error.Message);
        }
    }
}
