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

    /// <summary>一块毛玻璃面的身份（顺序按绘制先后）。</summary>
    public sealed class GlassItem
    {
        public int Index { get; set; }
        public string Type { get; set; } = "";
        public string Name { get; set; } = "";
        public string Classes { get; set; } = "";
        public double X { get; set; }
        public double Y { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
        public double AreaDevicePx { get; set; }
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

        /// <summary>滚动场景：实际执行的滚动步数。步数固定后 A/B 的滚动距离才可比。</summary>
        public int ScrollSteps { get; set; }

        /// <summary>滚动场景：视口内可见的毛玻璃面数量。成本是否随面数增长，靠这个判定。</summary>
        public int GlassSurfaces { get; set; }

        /// <summary>滚动场景：视口内可见毛玻璃面的设备像素面积（已乘渲染缩放平方）。</summary>
        public double GlassAreaDevicePx { get; set; }

        /// <summary>滚动场景：每个滚动帧消耗的进程 CPU 时间（含渲染线程）。绕开 vsync 量化看真实成本。</summary>
        public double CpuMsPerFrame { get; set; }

        /// <summary>滚动场景：本段滚动总共消耗的进程 CPU 时间。</summary>
        public double CpuMs { get; set; }

        /// <summary>滚动场景：视口内每块毛玻璃面的身份与位置，用来做逐块成本归因。</summary>
        public List<GlassItem> GlassItems { get; set; } = [];

        /// <summary>诊断或跳过原因（例如该页没有可滚内容）。</summary>
        public string Note { get; set; } = "";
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
        string[] pages = ["instances", "download", "music", "settings", Mofumofu.Launcher.Views.ToolPages.PageId("command"), "account"];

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
                Control scope = host ?? root;
                ScrollViewer? viewer = FindScrollViewer(scope);
                if (viewer is null || viewer.Extent.Height <= viewer.Viewport.Height + 1)
                {
                    // 明确留一条「这页没有可滚内容」，别让缺失的页面在报告里凭空消失。
                    results.Add(new FrameProbe.ScenarioResult
                    {
                        Name = "scroll-" + page + "-skipped",
                        Note = viewer is null ? "当前页面没有 ScrollViewer" : "内容未超出视口，没有可滚距离",
                        ScrollExtent = viewer?.Extent.Height ?? 0,
                    });
                    continue;
                }

                // 视口内有多少块毛玻璃面（以及它们的设备像素面积）决定了这一页滚动的下限成本。
                // 只在产品默认状态下量一次，诊断变体改动的面数不参与统计。
                Rect viewportRect = RectIn(top, viewer);
                (List<FrameProbe.GlassItem> glassItems, double glassArea) =
                    CollectGlass(top, scope, viewportRect, top.RenderScaling);

                foreach (string variant in probeVariants)
                {
                    ApplyEffectMode(root, variant);
                    ApplyGlassLimit(top, scope, viewportRect, variant);
                    Border? sharedLayer = InstallSharedGlass(top, scope, viewportRect, variant);
                    (Action Update, Action Cleanup)? imageGlass =
                        top is Control window ? InstallImageGlass(top, window, scope, viewportRect, variant, top.RenderScaling) : null;
                    (Action Update, Action Cleanup)? brushGlass =
                        top is Control brushWindow ? InstallBrushGlass(top, brushWindow, scope, viewportRect, variant, top.RenderScaling) : null;

                    Control? wallpaper = FindByName(root, "InAppWallpaper");
                    if (variant.StartsWith("wallcache", StringComparison.Ordinal) && wallpaper is not null)
                        wallpaper.CacheMode = FrameProbe.BitmapCacheMode;
                    if (variant == "wallcache-noglass")
                        ApplyEffectMode(root, "dropbackdrop");

                    await Task.Delay(300);

                    var sampler = new FrameSampler();
                    double startMs = FrameSampler.NowMs;
                    sampler.Start(top);

                    // 固定步数 + 逐帧推进：步数一致，滚动距离才一致；由渲染帧驱动，
                    // 才不会被定时器 15.6ms 精度限住（120Hz 屏上那是致命的）。
                    int steps = ScrollSteps;
                    double travel = 0;
                    TimeSpan cpuBefore = Process.GetCurrentProcess().TotalProcessorTime;
                    await ScrollByFrames(top, viewer, steps, (_, moved) =>
                    {
                        travel = moved;
                        imageGlass?.Update();
                        brushGlass?.Update();
                    });
                    TimeSpan cpuAfter = Process.GetCurrentProcess().TotalProcessorTime;

                    sampler.Stop();
                    // 活跃区间按实际滚动时长补记：慢变体的窗口更长，不能沿用固定窗口。
                    sampler.MarkActive(startMs, FrameSampler.NowMs);

                    // 抓帧放到采样结束之后：抓帧本身要花几十毫秒，夹在滚动中间会污染统计。
                    if (variant is "plain" or "shared" or "image" or "imagefixed" or "imagets")
                    {
                        double middle = Math.Max(0, (viewer.Extent.Height - viewer.Viewport.Height) / 2);
                        viewer.Offset = new Vector(viewer.Offset.X, middle);
                        await Task.Delay(250);
                        string shotName = "scroll-" + page + "-" + variant + "-mid.png";
                        string? shotDir = Path.GetDirectoryName(Path.GetFullPath(FrameProbe.ReportPath ?? "perf-frames.json"));
                        FrameProbeRunner.Capture(root, Path.Combine(shotDir ?? ".", Path.GetFileNameWithoutExtension(FrameProbe.ReportPath ?? "perf-frames.json") + "." + shotName));
                    }
                    if (host is not null) host.CacheMode = null;
                    if (wallpaper is not null) wallpaper.CacheMode = null;
                    if (sharedLayer?.Parent is Panel owner) owner.Children.Remove(sharedLayer);
                    imageGlass?.Cleanup();
                    brushGlass?.Cleanup();
                    RestoreEffects(root);
                    var result = sampler.Summarize("scroll-" + page + "-" + variant);
                    result.ScrollExtent = viewer.Extent.Height;
                    result.ScrollTravel = travel;
                    result.ScrollSteps = steps;
                    result.CpuMs = (cpuAfter - cpuBefore).TotalMilliseconds;
                    result.CpuMsPerFrame = steps > 0 ? result.CpuMs / steps : 0;
                    result.GlassSurfaces = glassItems.Count;
                    result.GlassAreaDevicePx = glassArea;
                    result.GlassItems = glassItems;
                    results.Add(result);
                    await Task.Delay(300);
                }
            }
        }

        // 5) 分栏扫描：逐个切换页面内的 NekoSideView 分栏，量切栏动画的帧时间，并把每一栏抓一张图。
        if (await ShouldRun("tabs"))
        {
            string tabPage = Environment.GetEnvironmentVariable("MOFU_PROBE_TAB_PAGE") ?? "settings";
            navigate(tabPage);
            await Task.Delay(900);

            Control? host = currentHost?.Invoke();
            Control scope = host ?? root;
            NekoUI.Controls.NekoSideView? side = null;
            try
            {
                side = scope.GetVisualDescendants().OfType<NekoUI.Controls.NekoSideView>().FirstOrDefault();
            }
            catch
            {
            }

            if (side is null || side.ItemCount < 2)
            {
                results.Add(new FrameProbe.ScenarioResult
                {
                    Name = "tabs-skipped",
                    Note = side is null ? "当前页面没有分栏控件" : "分栏数量不足",
                });
            }
            else
            {
                string? dir = Path.GetDirectoryName(Path.GetFullPath(FrameProbe.ReportPath ?? "perf-frames.json"));
                string baseName = Path.GetFileNameWithoutExtension(FrameProbe.ReportPath ?? "perf-frames.json");

                // 先抓当前（默认）那一栏做对照，后面每切一次再抓一张。
                FrameProbeRunner.Capture(root, Path.Combine(dir ?? ".", baseName + ".tab-0.png"), top.RenderScaling);

                for (int index = 1; index < side.ItemCount; index++)
                {
                    var sampler = new FrameSampler();
                    double startMs = FrameSampler.NowMs;
                    sampler.Start(top);

                    // 换栏的同步耗时（构造分栏内容 + 套毛玻璃）与动画帧分开记：
                    // 只有同步耗时才会把动画卡在那不动。
                    var switchWatch = System.Diagnostics.Stopwatch.StartNew();
                    side.SelectedIndex = index;
                    double syncMs = switchWatch.Elapsed.TotalMilliseconds;
                    await Task.Delay(700);

                    sampler.Stop();
                    sampler.MarkActive(startMs, FrameSampler.NowMs);
                    var tabResult = sampler.Summarize("tab-switch-" + index);
                    tabResult.SwitchMs = [syncMs];
                    results.Add(tabResult);

                    FrameProbeRunner.Capture(root, Path.Combine(dir ?? ".", baseName + ".tab-" + index + ".png"), top.RenderScaling);
                    await Task.Delay(250);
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

    /// <summary>滚动场景的步数：固定下来 A/B 才能对齐滚动距离。</summary>
    private const int ScrollSteps = 240;

    /// <summary>
    /// 按帧驱动滚动：每来一帧推进一次偏移。用计时器驱动会被 15.6ms 的定时器精度限住，
    /// 量到的不是界面出帧能力，而是定时器的分辨率。
    /// </summary>
    private static Task ScrollByFrames(TopLevel top, ScrollViewer viewer, int steps, Action<int, double> onStep)
    {
        var done = new TaskCompletionSource();
        int step = 0;
        double direction = 1;
        double travel = 0;

        void Next(TimeSpan _)
        {
            double extent = Math.Max(0, viewer.Extent.Height - viewer.Viewport.Height);
            double offset = viewer.Offset.Y + direction * 24d;
            if (offset <= 0 || offset >= extent)
            {
                direction = -direction;
                offset = Math.Clamp(offset, 0, extent);
            }

            travel += Math.Abs(offset - viewer.Offset.Y);
            viewer.Offset = new Vector(viewer.Offset.X, offset);
            onStep(step, travel);
            step++;
            if (step >= steps)
            {
                done.SetResult();
                return;
            }

            top.RequestAnimationFrame(Next);
        }

        top.RequestAnimationFrame(Next);
        return done.Task;
    }

    /// <summary>把视觉元素换算成窗口坐标系里的矩形。</summary>
    private static Rect RectIn(Visual top, Visual visual)
    {
        try
        {
            Matrix? matrix = visual.TransformToVisual(top);
            return matrix is null ? default : new Rect(visual.Bounds.Size).TransformToAABB(matrix.Value);
        }
        catch
        {
            return default;
        }
    }

    /// <summary>收集视口内可见的毛玻璃面（按绘制先后），并算好各自的设备像素面积。</summary>
    private static (List<FrameProbe.GlassItem> Items, double AreaDevicePx) CollectGlass(
        Visual top, Control scope, Rect viewport, double scaling)
    {
        List<FrameProbe.GlassItem> items = [];
        double area = 0;
        try
        {
            foreach (Visual visual in scope.GetVisualDescendants())
            {
                if (visual.BackdropEffect is null) continue;
                Rect bounds = RectIn(top, visual);
                Rect visible = bounds.Intersect(viewport);
                if (visible.Width <= 0 || visible.Height <= 0) continue;

                double itemArea = visible.Width * visible.Height * scaling * scaling;
                area += itemArea;
                items.Add(new FrameProbe.GlassItem
                {
                    Index = items.Count,
                    Type = visual.GetType().Name,
                    Name = visual.Name ?? "",
                    Classes = visual is Control control ? string.Join(' ', control.Classes) : "",
                    X = Math.Round(bounds.X),
                    Y = Math.Round(bounds.Y),
                    Width = Math.Round(bounds.Width),
                    Height = Math.Round(bounds.Height),
                    AreaDevicePx = Math.Round(itemArea),
                });
            }
        }
        catch
        {
        }

        return (items, area);
    }

    /// <summary>
    /// 诊断变体：capN 只保留前 N 块毛玻璃面，onlyN 只保留第 N 块（其余临时摘掉效果）。
    /// 用来判断成本是随面数增长还是某些面特别贵。
    /// </summary>
    private static void ApplyGlassLimit(Visual top, Control scope, Rect viewport, string variant)
    {
        bool keepFirst = variant.StartsWith("cap", StringComparison.Ordinal);
        bool keepOnly = variant.StartsWith("only", StringComparison.Ordinal);
        if (!keepFirst && !keepOnly) return;

        int offset = keepFirst ? 3 : 4;
        if (!int.TryParse(variant.AsSpan(offset), NumberStyles.Integer, CultureInfo.InvariantCulture, out int limit)) return;

        int seen = 0;
        try
        {
            foreach (Visual visual in scope.GetVisualDescendants())
            {
                if (visual.BackdropEffect is null) continue;
                Rect visible = RectIn(top, visual).Intersect(viewport);
                if (visible.Width <= 0 || visible.Height <= 0) continue;

                bool keep = keepFirst ? seen < limit : seen == limit;
                seen++;
                if (keep) continue;
                visual.BackdropEffect = null;
            }
        }
        catch
        {
        }
    }

    /// <summary>
    /// 诊断变体 shared / sharedfull：把页面里所有卡片的毛玻璃合并到「一块」页面级玻璃层上。
    /// shared 用卡片轮廓裁剪（只在卡片底下模糊），sharedfull 整页模糊（对照组）。
    /// 用来验证「毛玻璃成本随面数超线性增长」这个假设。
    /// </summary>
    private static Border? InstallSharedGlass(Visual top, Control scope, Rect viewport, string variant)
    {
        if (variant is not ("shared" or "sharedfull")) return null;
        if (top is not Control window || FindByName(window, "PageHost") is not Panel panel) return null;

        try
        {
            var layer = new Border
            {
                IsHitTestVisible = false,
                BackdropEffect = new BlurEffect { Radius = GlassEffects.BlurRadius },
                BackdropEffectCache = NekoUI.Controls.NekoGlass.RetainedCache,
            };

            if (variant == "shared")
            {
                Rect layerRect = RectIn(top, panel);
                var group = new GeometryGroup { FillRule = FillRule.NonZero };
                foreach (Visual visual in scope.GetVisualDescendants())
                {
                    if (visual.BackdropEffect is null) continue;
                    Rect visible = RectIn(top, visual).Intersect(viewport);
                    if (visible.Width <= 0 || visible.Height <= 0) continue;

                    var local = new Rect(
                        visible.X - layerRect.X, visible.Y - layerRect.Y, visible.Width, visible.Height);
                    group.Children.Add(new RectangleGeometry(local, 18, 18));
                }

                layer.Clip = group;
            }

            panel.Children.Insert(0, layer);

            // 页面里的卡片自己不再各截一张 backdrop
            foreach (Visual visual in scope.GetVisualDescendants())
            {
                if (visual.BackdropEffect is not null) visual.BackdropEffect = null;
            }

            return layer;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 诊断变体 image：把静态背景预模糊成一张位图，每张卡片前面放一层按自身位置采样这张图的表面。
    /// 滚动期间既不截背景也不做模糊，成本应当接近「无玻璃」。
    /// </summary>
    /// <summary>
    /// 诊断变体 brush / brushfixed：直接把卡片底色换成「预模糊壁纸」位图笔刷，
    /// 每帧只改 DestinationRect（笔刷采样矩形），不改布局。用来隔离
    /// 「每帧重写一次笔刷」本身是否便宜——这是把该方案落到 NekoCard 模板里的前提。
    /// </summary>
    private static (Action Update, Action Cleanup)? InstallBrushGlass(
        Visual top, Control window, Control scope, Rect viewport, string variant, double scaling)
    {
        if (variant is not ("brush" or "brushfixed")) return null;
        if (FindByName(window, "PageHost") is not Panel) return null;

        try
        {
            RenderTargetBitmap? blurred = BuildBlurredBackdrop(window, scaling);
            if (blurred is null) return null;

            double width = blurred.Size.Width;
            double height = blurred.Size.Height;

            List<(Border Border, IBrush? Original)> restore = [];
            List<(Visual Card, ImageBrush Brush)> layers = [];
            foreach (Visual visual in scope.GetVisualDescendants())
            {
                if (visual.BackdropEffect is null) continue;
                Rect visible = RectIn(top, visual).Intersect(viewport);
                if (visible.Width <= 0 || visible.Height <= 0) continue;
                if (visual is not Border border) continue;

                var brush = new ImageBrush(blurred) { Stretch = Stretch.None, TileMode = TileMode.None };
                restore.Add((border, border.Background));
                border.BackdropEffect = null;
                border.Background = brush;
                layers.Add((visual, brush));
            }

            void Update()
            {
                foreach ((Visual card, ImageBrush brush) in layers)
                {
                    Rect rect = RectIn(top, card);
                    brush.DestinationRect = new RelativeRect(-rect.X, -rect.Y, width, height, RelativeUnit.Absolute);
                }
            }

            Update();

            Action perFrame = variant is "brush" ? Update : () => { };
            return (perFrame, () =>
            {
                foreach ((Border border, IBrush? original) in restore) border.Background = original;
                blurred.Dispose();
            });
        }
        catch (Exception error)
        {
            MofuCore.Log.LogWrite.Write("ERROR", "[FrameProbe] 笔刷玻璃安装失败：" + error.Message);
            return null;
        }
    }

    private static (Action Update, Action Cleanup)? InstallImageGlass(
        Visual top, Control window, Control scope, Rect viewport, string variant, double scaling)
    {
        if (variant is not ("image" or "imagefixed" or "imagets")) return null;
        bool byTransform = variant == "imagets";
        if (FindByName(window, "PageHost") is not Panel pageHost) return null;

        try
        {
            List<Visual> cards = [];
            foreach (Visual visual in scope.GetVisualDescendants())
            {
                if (visual.BackdropEffect is null) continue;
                Rect visible = RectIn(top, visual).Intersect(viewport);
                if (visible.Width <= 0 || visible.Height <= 0) continue;
                cards.Add(visual);
                visual.BackdropEffect = null;
            }

            RenderTargetBitmap? blurred = BuildBlurredBackdrop(window, scaling);
            if (blurred is null) return null;

            List<(Border Layer, Visual Card, ImageBrush Brush)> layers = [];
            foreach (Visual card in cards)
            {
                var brush = new ImageBrush(blurred)
                {
                    Stretch = Stretch.Fill,
                    TileMode = TileMode.None,
                    SourceRect = new RelativeRect(0, 0, 1, 1, RelativeUnit.Relative),
                    DestinationRect = new RelativeRect(0, 0, 1, 1, RelativeUnit.Relative),
                };

                Border layer;
                if (byTransform)
                {
                    // 整张预模糊图铺满窗口，靠变换把它挪到卡片位置：每帧只写变换，不动纹理。
                    var image = new Border
                    {
                        Width = window.Bounds.Width,
                        Height = window.Bounds.Height,
                        Background = brush,
                        RenderTransform = new TranslateTransform(),
                    };
                    layer = new Border
                    {
                        IsHitTestVisible = false,
                        HorizontalAlignment = HorizontalAlignment.Left,
                        VerticalAlignment = VerticalAlignment.Top,
                        ClipToBounds = true,
                        RenderTransform = new TranslateTransform(),
                        Child = image,
                    };
                }
                else
                {
                    layer = new Border
                    {
                        IsHitTestVisible = false,
                        HorizontalAlignment = HorizontalAlignment.Left,
                        VerticalAlignment = VerticalAlignment.Top,
                        Background = brush,
                        ClipToBounds = true,
                    };
                }

                pageHost.Children.Insert(0, layer);
                layers.Add((layer, card, brush));
            }

            void Update()
            {
                Rect hostRect = RectIn(top, pageHost);
                foreach ((Border layer, Visual card, ImageBrush brush) in layers)
                {
                    Rect rect = RectIn(top, card);
                    if (byTransform)
                    {
                        if (layer.RenderTransform is TranslateTransform move)
                        {
                            move.X = rect.X - hostRect.X;
                            move.Y = rect.Y - hostRect.Y;
                        }

                        if (layer.Child is Border image && image.RenderTransform is TranslateTransform inverse)
                        {
                            inverse.X = -rect.X;
                            inverse.Y = -rect.Y;
                        }

                        layer.Width = Math.Max(1, rect.Width);
                        layer.Height = Math.Max(1, rect.Height);
                        continue;
                    }

                    layer.Margin = new Thickness(rect.X - hostRect.X, rect.Y - hostRect.Y, 0, 0);
                    layer.Width = Math.Max(1, rect.Width);
                    layer.Height = Math.Max(1, rect.Height);
                    brush.SourceRect = new RelativeRect(rect, RelativeUnit.Absolute);
                }
            }

            Update();

            // imagefixed：装好就不动，用来隔离「每帧改采样矩形」的成本
            Action perFrame = variant is "image" or "imagets" ? Update : () => { };
            return (perFrame, () =>
            {
                foreach ((Border layer, _, _) in layers) pageHost.Children.Remove(layer);
                blurred.Dispose();
            });
        }
        catch (Exception error)
        {
            MofuCore.Log.LogWrite.Write("ERROR", "[FrameProbe] 预模糊玻璃安装失败：" + error.Message);
            return null;
        }
    }

    /// <summary>把窗口背景层（壁纸 + 渐变 + 光斑）渲染成一张模糊后的位图。</summary>
    private static RenderTargetBitmap? BuildBlurredBackdrop(Control window, double scaling)
    {
        double width = window.Bounds.Width;
        double height = window.Bounds.Height;
        if (width <= 1 || height <= 1) return null;

        var pixelSize = new PixelSize((int)Math.Ceiling(width * scaling), (int)Math.Ceiling(height * scaling));
        var dpi = new Vector(96 * scaling, 96 * scaling);

        List<Control> hidden = [];
        if (FindByName(window, "PageHost") is Panel pageHost)
        {
            foreach (Control child in pageHost.Children.OfType<Control>())
            {
                if (child.Opacity <= 0) continue;
                hidden.Add(child);
                child.Opacity = 0;
            }
        }

        try
        {
            using var raw = new RenderTargetBitmap(pixelSize, dpi);
            raw.Render(window);

            var stage = new Border
            {
                Width = width,
                Height = height,
                Background = new ImageBrush(raw) { Stretch = Stretch.Fill },
                Effect = new BlurEffect { Radius = GlassEffects.BlurRadius },
            };
            stage.Measure(new Size(width, height));
            stage.Arrange(new Rect(0, 0, width, height));

            var blurred = new RenderTargetBitmap(pixelSize, dpi);
            blurred.Render(stage);
            return blurred;
        }
        catch (Exception error)
        {
            MofuCore.Log.LogWrite.Write("ERROR", "[FrameProbe] 背景预模糊失败：" + error.Message);
            return null;
        }
        finally
        {
            foreach (Control child in hidden) child.Opacity = 1;
        }
    }

    /// <summary>把当前界面渲染成 PNG，用于视觉回归对照。</summary>
    public static void Capture(Control root, string path, double scaling = 1)
    {
        try
        {
            // 按真实缩放抓帧：1x 抓帧看不到 ClearType 这类只在设备像素上出现的差异。
            scaling = scaling <= 0 ? 1 : scaling;
            int width = Math.Max(1, (int)Math.Ceiling(root.Bounds.Width * scaling));
            int height = Math.Max(1, (int)Math.Ceiling(root.Bounds.Height * scaling));
            using var bitmap = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96 * scaling, 96 * scaling));
            bitmap.Render(root);

            string full = Path.GetFullPath(path);
            string? directory = Path.GetDirectoryName(full);
            if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
            bitmap.Save(full, PngBitmapEncoderOptions.Default);
        }
        catch (Exception error)
        {
            MofuCore.Log.LogWrite.Write("ERROR", "[FrameProbe] 截图失败：" + error.Message);
        }
    }
}
