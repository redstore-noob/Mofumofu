using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Rendering;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Log;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Services;
using NekoUI.Controls;
using NekoUI.Services;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

/// <summary>日志面板的一行（XAML DataTemplate 反射绑定，必须公开）。</summary>
public sealed class DebugLogLine
{
    public string Time { get; init; } = string.Empty;
    public string Level { get; init; } = string.Empty;
    public string Text { get; init; } = string.Empty;
    public IBrush LevelBrush { get; init; } = Brushes.Transparent;
    public IBrush LevelBackground { get; init; } = Brushes.Transparent;
    public IBrush TextBrush { get; init; } = Brushes.Transparent;
}

/// <summary>
/// 调试页：查看启动器日志 + NekoUI 全控件画廊 + FPS。
/// 本地构建从菜单进入；CI 构建默认隐藏入口，可在关于页连点版本号 5 下解锁。
/// </summary>
public partial class DebugView : UserControl
{
    private const int LogTailBytes = 256 * 1024;
    private const int MaxLogLines = 1000;

    private static readonly Regex LogLinePattern = new(
        @"^\[(?<time>[^\]]+)\]\[(?<level>[^\]]+)\](?<text>.*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly List<DebugLogLine> _allLogLines = [];
    private DispatcherTimer? _logTimer;
    private bool _loading;
    private bool _updatingLogFiles;
    private string _currentLogPath = string.Empty;
    private DateTime _lastLoadedAt;
    private long _lastLogLength = -1;
    private DateTime _lastLogWriteUtc;

    private bool _fpsSampling;
    private TimeSpan _fpsLastTick;
    private readonly List<double> _fpsIntervals = new(128);

    public DebugView()
    {
        InitializeComponent();

        BuildRuntimeInfo();
        BuildIconGallery();
        BuildNukeDemo();
        BuildRewindDemo();

        DebugColorPicker.ColorChanged += color => DebugColorWheel.Color = color;
        DebugColorWheel.ColorChanged += color => DebugColorPicker.Color = color;
        if (DebugColorPicker.Color is { } pickerColor)
            DebugColorWheel.Color = pickerColor;

        _loading = true;
        DebugBlurToggle.IsChecked = GlassEffects.Enabled;
        PerformanceModeToggle.IsChecked = LocalSettings.Current.PerformanceMode;
        SkipSplashToggle.IsChecked = LocalSettings.Current.SkipSplash;
        PerfDiagnosticsToggle.IsChecked = LocalSettings.Current.PerfDiagnostics;
        _loading = false;
        UpdateBlurStatus();
        UpdatePerformanceStatus();

        // 这块示例玻璃面板不在 NekoCard 体系内，主动补一次。
        GlassEffects.ApplyToGlassSurface(DebugGlassSurface);

        LoadLogFiles();
        ReloadLog();

        _logTimer = AmbientTimers.Create(TimeSpan.FromSeconds(1.5));
        _logTimer.Tick += OnLogTimerTick;
        AttachedToVisualTree += (_, _) =>
        {
            BuildRuntimeInfo();
            Dispatcher.UIThread.Post(UpdateRenderInfo, DispatcherPriority.Loaded);
            _logTimer?.Start();
            GlassEffects.Refresh();
            UpdatePerformanceStatus();
            if (FpsOverlayToggle.IsChecked == true) StartFpsSampling();
            if (PerfDiagnosticsToggle.IsChecked == true) StartPerfDiagnostics();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _logTimer?.Stop();
            StopFpsSampling(turnOffOverlay: true);
            StopPerfDiagnostics();
        };
    }

    /// <summary>命令行截图用：直接切到日志分栏。</summary>
    public void ShowLogsTab() => DebugTabs.SelectedIndex = 1;

    /// <summary>命令行测试用：开启 FPS 叠层与 UI 帧间隔采样。</summary>
    public void EnableFpsOverlay() => FpsOverlayToggle.IsChecked = true;

    /// <summary>命令行测试用：直接打开 NekoWindow 示例。</summary>
    public void OpenNekoWindowSample() => OnOpenNekoWindowClick(this, new RoutedEventArgs());

    /// <summary>命令行截图用：把控件画廊滚到底部。</summary>
    public void ScrollGalleryToEnd() =>
        DispatcherTimer.RunOnce(() =>
        {
            GalleryScroll.Offset = new Vector(0,
                Math.Max(0, GalleryScroll.Extent.Height - GalleryScroll.Viewport.Height));
        }, TimeSpan.FromMilliseconds(700));

    private void BuildRuntimeInfo()
    {
        var assembly = typeof(DebugView).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                      ?? assembly.GetName().Version?.ToString(3)
                      ?? "?";
        VersionValue.Text = version;
        RuntimeValue.Text = RuntimeInformation.FrameworkDescription;
        UpdateRenderInfo();

        ThemeChipText.Text = ThemeManager.IsLight
            ? $"THEME light · {ThemeManager.CurrentAccent}"
            : $"THEME dark · {ThemeManager.CurrentAccent}";
        UpdateBlurStatus();
    }

    private void UpdateRenderInfo()
    {
        var top = TopLevel.GetTopLevel(this);
        RenderValue.Text = top is null
            ? "—"
            : $"{top.RenderScaling:0.##}x · {top.Bounds.Width:0}×{top.Bounds.Height:0}";
        RenderLoopValue.Text = "60 Hz（默认）";
        if (TopLevel.GetTopLevel(this) is NekoWindow window)
        {
            ChromeValue.Text =
                $"Chrome: {(window.CustomChrome ? "custom" : "native")} · {window.WindowDecorations}" +
                $" · anim={(window.AnimationsEnabled ? "on" : "off")}";
        }
    }

    private void OnFpsOverlayChanged(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;

        if (FpsOverlayToggle.IsChecked == true)
            StartFpsSampling();
        else
            StopFpsSampling(turnOffOverlay: true);
    }

    private void StartFpsSampling()
    {
        if (_fpsSampling) return;

        TopLevel? top = TopLevel.GetTopLevel(this);
        if (top is null) return;

        _fpsSampling = true;
        _fpsLastTick = default;
        _fpsIntervals.Clear();
        FpsStatsText.Text = "采样中…";
        top.RendererDiagnostics.DebugOverlays = RendererDebugOverlays.Fps;
        top.RequestAnimationFrame(OnFpsFrame);
    }

    private void StopFpsSampling(bool turnOffOverlay)
    {
        _fpsSampling = false;
        _fpsIntervals.Clear();

        if (turnOffOverlay && TopLevel.GetTopLevel(this) is { } top)
            top.RendererDiagnostics.DebugOverlays = RendererDebugOverlays.None;

        FpsStatsText.Text = "已关闭";
    }

    private void OnFpsFrame(TimeSpan tick)
    {
        if (!_fpsSampling) return;

        if (_fpsLastTick != default && tick > _fpsLastTick)
        {
            double ms = (tick - _fpsLastTick).TotalMilliseconds;
            if (ms > 0.05 && ms < 1000)
                _fpsIntervals.Add(ms);
        }
        _fpsLastTick = tick;

        if (_fpsIntervals.Count >= 120)
        {
            double[] sorted = _fpsIntervals.OrderBy(value => value).ToArray();
            double average = sorted.Average();
            int worstCount = Math.Max(1, (int)Math.Ceiling(sorted.Length * 0.01));
            double worst = 0;
            for (int i = sorted.Length - worstCount; i < sorted.Length; i++)
                worst += sorted[i];
            worst /= worstCount;

            FpsStatsText.Text =
                $"UI {1000.0 / average:0.0} FPS · 1% low {1000.0 / worst:0.0} FPS · {average:0.0} ms";
            _fpsIntervals.Clear();
        }

        TopLevel.GetTopLevel(this)?.RequestAnimationFrame(OnFpsFrame);
    }

    private void OnDisableDeveloperModeClick(object? sender, RoutedEventArgs e)
    {
        LocalSettings.Current.DebugModeEnabled = false;
        LocalSettings.Save();

        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop &&
            desktop.MainWindow is MainWindow main)
        {
            main.RefreshStartMenu();
        }

        Shell.Toast(L.T("Settings.About.DebugModeOff", "已关闭开发者模式"));
        Shell.Go("home");
    }

    private void UpdatePerformanceStatus()
    {
        PerformanceHintText.Text = LocalSettings.Current.PerformanceMode
            ? PerformanceTuning.Status
            : "已关闭：使用系统默认调度";
    }

    private void UpdateBlurStatus()
    {
        bool active = GlassEffects.BlurActive;
        BlurChipText.Text = active ? "BLUR on" : "BLUR off";
        BlurHintText.Text = active
            ? $"NekoGlass.Enabled = true · Radius = {NekoGlass.BlurRadius:0} · 所有卡片 / 弹层 / 普通 Border 面板共用这一档"
            : GlassEffects.Enabled
                ? "开关已打开，但当前壁纸模式下无法采样背景（视频壁纸会暂时关闭玻璃）"
                : "全局毛玻璃已关闭：面板会切回实色底，新建的 NekoCard 也不会再带模糊";
    }

    private void BuildIconGallery()
    {
        IconGallery.Children.Clear();
        foreach (string key in IconParkGlyphs.ByKey.Keys.OrderBy(key => key, StringComparer.Ordinal))
        {
            var icon = new IconParkIcon
            {
                Kind = key,
                Width = 22,
                Height = 22,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var tile = new Border
            {
                Width = 40,
                Height = 40,
                CornerRadius = NekoShape.IconContainer,
                Background = ThemeTokens.Brush("NekoFieldSoftBrush"),
                BorderBrush = ThemeTokens.Brush("NekoBorderBrush"),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 8, 8),
                Child = icon,
            };
            ToolTip.SetTip(tile, key);
            IconGallery.Children.Add(tile);
        }
    }

    private void OnRefreshAllClick(object? sender, RoutedEventArgs e)
    {
        BuildRuntimeInfo();
        LoadLogFiles(SelectedLogPath());
        ReloadLog();
        GlassEffects.Refresh();
        UpdateBlurStatus();
        UpdatePerformanceStatus();
        Shell.Toast("调试页已刷新");
    }

    private void OnRefreshGlassClick(object? sender, RoutedEventArgs e)
    {
        GlassEffects.Refresh();
        UpdateBlurStatus();
        Shell.Toast("已重新扫描毛玻璃表面");
    }

    private void OnDebugBlurChanged(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;

        bool enabled = DebugBlurToggle.IsChecked == true;
        LocalSettings.Current.PanelBlur = enabled;
        GlassEffects.SetEnabled(enabled);

        // 跟设置页一样，窗口透明档位 / 背景层也要重新应用，否则只改到卡片层。
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop &&
            desktop.MainWindow is MainWindow main)
        {
            main.ApplyAppearanceSettings();
        }

        UpdateBlurStatus();
    }

    private void OnPerformanceModeChanged(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;

        bool enabled = PerformanceModeToggle.IsChecked == true;
        LocalSettings.Current.PerformanceMode = enabled;
        if (enabled)
            PerformanceTuning.Apply();
        else
            PerformanceTuning.Disable();

        UpdatePerformanceStatus();
        LocalSettings.Save();
    }

    private void OnSkipSplashChanged(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;

        // 启动页只在启动时出现，改完要下次启动才看得到。
        LocalSettings.Current.SkipSplash = SkipSplashToggle.IsChecked == true;
        LocalSettings.Save();
    }

    // ---------------------------------------------------------------- 性能诊断

    private DispatcherTimer? _perfTimer;

    private void OnPerfDiagnosticsChanged(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;

        bool enabled = PerfDiagnosticsToggle.IsChecked == true;
        LocalSettings.Current.PerfDiagnostics = enabled;
        LocalSettings.Save();

        if (enabled) StartPerfDiagnostics();
        else StopPerfDiagnostics();
    }

    private void StartPerfDiagnostics()
    {
        if (_perfTimer is null)
        {
            // 2 秒一次已经足够看趋势；采样本身只读计数器，不开计时器之外的任何工作。
            _perfTimer = AmbientTimers.Create(TimeSpan.FromSeconds(2));
            _perfTimer.Tick += (_, _) => UpdatePerfDiagnostics();
        }

        UpdatePerfDiagnostics();
        _perfTimer.Start();
    }

    private void StopPerfDiagnostics()
    {
        _perfTimer?.Stop();
        if (PerfDiagnosticsText is not null) PerfDiagnosticsText.Text = "诊断已关闭";
    }

    private void UpdatePerfDiagnostics()
    {
        if (PerfDiagnosticsText is null) return;

        var builder = new StringBuilder();
        builder.Append("性能档位 ").Append(PerformancePolicy.Profile.ToString());
        if (PerformancePolicy.GameSessionActive) builder.Append("（游戏运行中：让出资源）");
        builder.Append(" · 页面缓存预算 ").Append(PerformancePolicy.PageCacheBudget);
        builder.AppendLine();

        using (var process = Process.GetCurrentProcess())
        {
            process.Refresh();
            builder.Append("内存 工作集 ").Append((process.WorkingSet64 / 1024d / 1024d).ToString("F1", CultureInfo.InvariantCulture))
                .Append(" MiB · 私有 ").Append((process.PrivateMemorySize64 / 1024d / 1024d).ToString("F1", CultureInfo.InvariantCulture))
                .Append(" MiB · 托管堆 ").Append((GC.GetTotalMemory(false) / 1024d / 1024d).ToString("F1", CultureInfo.InvariantCulture))
                .Append(" MiB · 线程 ").Append(process.Threads.Count);
            builder.AppendLine();
        }

        builder.Append("GC Gen0/1/2 ").Append(GC.CollectionCount(0)).Append('/')
            .Append(GC.CollectionCount(1)).Append('/').Append(GC.CollectionCount(2))
            .Append(" · 线程池 ").Append(ThreadPool.ThreadCount)
            .Append(" · 累计分配 ").Append((GC.GetTotalAllocatedBytes(false) / 1024d / 1024d).ToString("F0", CultureInfo.InvariantCulture))
            .Append(" MiB");
        builder.AppendLine();

        builder.Append("活跃计时器 ").Append(AmbientTimers.ActiveCount)
            .Append(" / 登记 ").Append(AmbientTimers.TrackedCount)
            .Append(" · 内存压力 ").Append(PerformancePolicy.UnderMemoryPressure ? "吃紧（缓存预算减半）" : "正常");
        builder.AppendLine();

        builder.Append("缓存 页面 ").Append(MainWindow.PageCacheCount)
            .Append(" · 实例快照 ").Append(InstanceCatalog.CachedCount)
            .Append(" · 图标 ").Append(ResourceIconCache.CachedCount)
            .Append(" · 封面 ").Append(Services.Music.CoverCache.CachedCount)
            .Append(" · 皮肤头 ").Append(SkinHeadService.CachedCount)
            .Append(" · 壁纸缩略图 ").Append(Services.Wallpaper.WallpaperThumbnails.CachedCount);
        builder.AppendLine();
        builder.Append("启动阶段 共 ").Append(PerfTrace.MarkCount).Append(" 个时间点");

        foreach (var (name, milliseconds) in PerfTrace.Snapshot())
        {
            builder.AppendLine();
            builder.Append("  ").Append(name).Append(' ')
                .Append(milliseconds.ToString("F1", CultureInfo.InvariantCulture)).Append(" ms");
        }

        builder.AppendLine();
        builder.Append("本次运行 ").Append(PerfTrace.ElapsedMs.ToString("F0", CultureInfo.InvariantCulture)).Append(" ms");

        PerfDiagnosticsText.Text = builder.ToString();
    }

    private async void OnOpenNekoWindowClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var window = new NekoWindow
            {
                Title = "NekoWindow · 调试示例",
                Width = 560,
                Height = 440,
                MinWidth = 420,
                MinHeight = 300,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
            };
            window.Content = BuildNekoWindowSample(window);
            if (TopLevel.GetTopLevel(this) is Window owner)
                window.Show(owner);
            else
                window.Show();
            await Task.Yield();
            GlassEffects.Refresh();
        }
        catch (Exception error)
        {
            Shell.Toast("打开 NekoWindow 失败：" + error.Message);
        }
    }

    private static Control BuildNekoWindowSample(Window window)
    {
        var panel = new StackPanel
        {
            Margin = new Thickness(22, 18, 22, 22),
            Spacing = 12,
        };

        panel.Children.Add(new TextBlock
        {
            Text = "NekoWindow 示例",
            FontSize = 18,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
        });
        panel.Children.Add(new TextBlock
        {
            Text = "自绘标题栏、最小化 / 最大化 / 还原 / 关闭按钮，以及可复用的窗口打开 / 关闭动画。",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
        });
        panel.Children.Add(new NekoInfoBar
        {
            Severity = NekoInfoBarSeverity.Information,
            Content = new TextBlock { Text = "这是一个 NekoInfoBar 示例。", FontSize = 12 },
        });
        panel.Children.Add(new NekoCard
        {
            CornerRadius = NekoShape.Card,
            Padding = new Thickness(14),
            Content = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock
                    {
                        Text = "NekoCard",
                        FontSize = 13,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = ThemeTokens.Brush("NekoTextBrush"),
                    },
                    new TextBlock
                    {
                        Text = "卡片会自动套用当前毛玻璃状态。",
                        FontSize = 11.5,
                        Foreground = ThemeTokens.Brush("NekoMutedBrush"),
                    },
                },
            },
        });
        panel.Children.Add(new TextBox { PlaceholderText = "测试输入框…", Height = 36 });
        var close = new Button
        {
            Content = "关闭示例",
            Classes = { "ghost" },
            HorizontalAlignment = HorizontalAlignment.Left,
            Height = 32,
            Padding = new Thickness(14, 0),
        };
        close.Click += (_, _) => window.Close();
        panel.Children.Add(close);

        return new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            Content = panel,
        };
    }

    // ---------------------------------------------------------------- nuke demo

    /// <summary>内嵌一颗演示用核弹按钮：发射后只播放动画，再换一颗新的方便反复试。</summary>
    private void BuildNukeDemo() => NukeDemoHost.Content = CreateDemoNukeButton();

    private Control CreateDemoNukeButton()
    {
        var button = new NukeHoldButton();
        button.Launched += () =>
        {
            Shell.Toast("演示结束：未执行重置");
            if (NukeDemoHost.Content == button) NukeDemoHost.Content = CreateDemoNukeButton();
        };
        return button;
    }

    private void OnOpenResetDemoClick(object? sender, RoutedEventArgs e)
    {
        var content = MofuDialog.Stack(width: 420);
        content.Children.Add(MofuDialog.Message(L.T("Settings.About.ResetConfirmBody",
            "将恢复主题、语言、窗口、下载参数、插件开关、收藏服务器和主页布局等默认设置。当前账号与实例选择会保留，首次设置向导会在下次启动时重新弹出。")));
        content.Children.Add(MofuDialog.Notice("演示模式：发射后只播放爆炸与「热核战争」超事件，不会真的重置设置。",
            "NekoWarning"));

        var button = new NukeHoldButton();
        button.Launched += () =>
        {
            MofuDialog.Close(content);
            Shell.Toast("演示结束：未执行重置");
        };
        content.Children.Add(button);

        Shell.Dialog(content, "重置演示（不会真的重置）", sender as Control);
    }

    private async void OnSaveScreenshotClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var top = TopLevel.GetTopLevel(this);
            Visual target = (Visual?)top ?? this;
            int width = Math.Max(1, (int)Math.Round(target.Bounds.Width));
            int height = Math.Max(1, (int)Math.Round(target.Bounds.Height));
            using var bitmap = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
            bitmap.Render(target);

            string path = Path.Combine(Path.GetTempPath(),
                $"mofu-debug-{DateTime.Now:yyyyMMdd-HHmmss}.png");
            bitmap.Save(path, PngBitmapEncoderOptions.Default);
            Shell.Toast("截图已保存：" + path);
            OpenFolder(Path.GetDirectoryName(path) ?? Path.GetTempPath());
        }
        catch (Exception error)
        {
            Shell.Toast("截图失败：" + error.Message);
        }
    }

    // ---------------------------------------------------------------- logs

    private void LoadLogFiles(string? selectPath = null)
    {
        string? previous = selectPath ?? SelectedLogPath();

        // 重建下拉列表时会同步触发 SelectionChanged。这里统一挡住，
        // 避免在 Items.Clear / Add 的半成品状态里 ReloadLog 去取越界索引。
        _updatingLogFiles = true;
        try
        {
            LogFileCombo.SelectedIndex = -1;
            LogFileCombo.Items.Clear();

            var files = new List<FileInfo>();
            try
            {
                if (Directory.Exists(LogWrite.LogDirectory))
                {
                    files = new DirectoryInfo(LogWrite.LogDirectory)
                        .EnumerateFiles("*.txt")
                        .OrderByDescending(file => file.LastWriteTimeUtc)
                        .ToList();
                }
            }
            catch
            {
            }

            foreach (FileInfo file in files)
            {
                var item = new ComboBoxItem
                {
                    Content = file.Name,
                    Tag = file.FullName,
                };
                LogFileCombo.Items.Add(item);
            }

            if (LogFileCombo.Items.Count == 0)
            {
                LogFileCombo.Items.Add(new ComboBoxItem
                {
                    Content = "（没有日志文件）",
                    Tag = string.Empty,
                });
            }

            int index = 0;
            if (!string.IsNullOrWhiteSpace(previous))
            {
                int i = 0;
                foreach (object? entry in LogFileCombo.Items)
                {
                    if (entry is ComboBoxItem item &&
                        string.Equals(item.Tag as string, previous, StringComparison.OrdinalIgnoreCase))
                    {
                        index = i;
                        break;
                    }
                    i++;
                }
            }

            LogFileCombo.SelectedIndex = index;
        }
        finally
        {
            _updatingLogFiles = false;
        }
    }

    private string? SelectedLogPath() =>
        LogFileCombo.SelectedItem is ComboBoxItem item ? item.Tag as string : null;

    private void OnLogFileChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingLogFiles) return;
        ReloadLog();
    }

    private void OnRefreshLogClick(object? sender, RoutedEventArgs e) => ReloadLog();

    private void OnLogFilterChanged(object? sender, TextChangedEventArgs e) => ApplyLogFilter();

    private void OnOpenLogFolderClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(LogWrite.LogDirectory);
            OpenFolder(LogWrite.LogDirectory);
        }
        catch (Exception error)
        {
            Shell.Toast("打开日志目录失败：" + error.Message);
        }
    }

    private async void OnCopyLogClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null)
            {
                Shell.Toast("剪贴板不可用");
                return;
            }

            string text = string.Join(Environment.NewLine,
                (_visibleLogLines.Count > 0 ? _visibleLogLines : _allLogLines).Select(line =>
                    $"[{line.Time}][{line.Level}]{line.Text}"));
            await clipboard.SetTextAsync(text);
            Shell.Toast("已复制当前日志视图");
        }
        catch (Exception error)
        {
            Shell.Toast("复制日志失败：" + error.Message);
        }
    }

    private List<DebugLogLine> _visibleLogLines = [];

    private void ReloadLog()
    {
        _currentLogPath = SelectedLogPath() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(_currentLogPath) || !File.Exists(_currentLogPath))
        {
            _allLogLines.Clear();
            ApplyLogFilter();
            LogStatusText.Text = "没有可显示的日志文件";
            return;
        }

        try
        {
            string text = ReadTail(_currentLogPath, LogTailBytes);
            _allLogLines.Clear();
            LogPalette palette = ReadLogPalette();
            foreach (string line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                _allLogLines.Add(ParseLogLine(line, palette));
            }

            _lastLoadedAt = DateTime.Now;
            var info = new FileInfo(_currentLogPath);
            _lastLogLength = info.Exists ? info.Length : -1;
            _lastLogWriteUtc = info.Exists ? info.LastWriteTimeUtc : default;
            ApplyLogFilter();
            LogUpdateText.Text = $"读取于 {_lastLoadedAt:HH:mm:ss}";
            LogPathText.Text = _currentLogPath;
        }
        catch (Exception error)
        {
            LogStatusText.Text = "读取日志失败：" + error.Message;
        }
    }

    private void OnLogTimerTick(object? sender, EventArgs e)
    {
        if (_loading || AutoRefreshCheck.IsChecked != true) return;
        if (DebugTabs.SelectedIndex != 1) return;
        if (string.IsNullOrWhiteSpace(_currentLogPath) ||
            !string.Equals(_currentLogPath, LogWrite.LogFilePath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // 日志没增长就不重读、不重建视图；空闲时只有一次 FileInfo 查询。
        try
        {
            var info = new FileInfo(_currentLogPath);
            if (info.Exists && info.Length == _lastLogLength &&
                info.LastWriteTimeUtc == _lastLogWriteUtc)
            {
                return;
            }
        }
        catch
        {
            return;
        }

        ReloadLog();
    }

    /// <summary>
    /// 日志行用到的画笔一次性取好：之前每行要查 5 次资源字典，一次刷新 1000 行就是 5000 次查找。
    /// 每次重读日志时重新取一遍，主题切换后自然跟着更新。
    /// </summary>
    private readonly record struct LogPalette(
        IBrush Error, IBrush ErrorBackground,
        IBrush Warning, IBrush WarningBackground,
        IBrush Info, IBrush InfoBackground,
        IBrush Dim, IBrush FieldSoft, IBrush Text);

    private static LogPalette ReadLogPalette() => new(
        ThemeTokens.Brush("NekoDangerBrush"), ThemeTokens.Brush("NekoDangerSoftBrush"),
        ThemeTokens.Brush("NekoWarningBrush"), ThemeTokens.Brush("NekoWarningSoftBrush"),
        ThemeTokens.Brush("NekoInfoBrush"), ThemeTokens.Brush("NekoInfoSoftBrush"),
        ThemeTokens.Brush("NekoDimBrush"), ThemeTokens.Brush("NekoFieldSoftBrush"),
        ThemeTokens.Brush("NekoTextBrush"));

    private static DebugLogLine ParseLogLine(string raw, LogPalette palette)
    {
        Match match = LogLinePattern.Match(raw);
        string time;
        string level;
        string text;
        if (match.Success)
        {
            time = match.Groups["time"].Value;
            level = match.Groups["level"].Value.ToUpperInvariant();
            text = match.Groups["text"].Value;
        }
        else
        {
            time = DateTime.Now.ToString("HH:mm:ss");
            level = "LOG";
            text = raw;
        }

        var (levelBrush, levelBackground) = level switch
        {
            "ERROR" => (palette.Error, palette.ErrorBackground),
            "WARN" or "WARNING" => (palette.Warning, palette.WarningBackground),
            "INFO" => (palette.Info, palette.InfoBackground),
            _ => (palette.Dim, palette.FieldSoft),
        };

        return new DebugLogLine
        {
            Time = time,
            Level = level,
            Text = text,
            LevelBrush = levelBrush,
            LevelBackground = levelBackground,
            TextBrush = palette.Text,
        };
    }

    private void ApplyLogFilter()
    {
        string filter = LogFilterBox.Text?.Trim() ?? string.Empty;

        IEnumerable<DebugLogLine> source = _allLogLines;
        if (filter.Length > 0)
        {
            source = source.Where(line =>
                line.Time.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                line.Level.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                line.Text.Contains(filter, StringComparison.OrdinalIgnoreCase));
        }

        // ItemsControl 绑定的是旧 List 时不要再原地 Clear/Add，直接换一份新列表，
        // 否则滚动 / 自动刷新时容易在容器生成过程中撞到越界索引。
        var visible = new List<DebugLogLine>(Math.Min(MaxLogLines, _allLogLines.Count));
        visible.AddRange(source.TakeLast(MaxLogLines));
        _visibleLogLines = visible;
        LogLineList.ItemsSource = null;
        LogLineList.ItemsSource = visible;
        LogLineCountText.Text = filter.Length > 0
            ? $"{visible.Count} / {_allLogLines.Count} 行"
            : $"{_allLogLines.Count} 行";

        LogStatusText.Text = filter.Length > 0
            ? $"筛选：“{filter}”"
            : "显示最近 1000 行；可切换文件或使用筛选定位问题";

        if (AutoRefreshCheck.IsChecked == true)
            ScrollLogToEnd();
    }

    private void OnAutoRefreshChanged(object? sender, RoutedEventArgs e)
    {
        if (AutoRefreshCheck.IsChecked == true) ReloadLog();
    }

    private void ScrollLogToEnd()
    {
        Dispatcher.UIThread.Post(() =>
        {
            // 虚拟化列表只滚动到最后一行的容器，不再依赖外层 ScrollViewer 的 Extent。
            if (_visibleLogLines.Count > 0) LogLineList.ScrollIntoView(_visibleLogLines[^1]);
        }, DispatcherPriority.Background);
    }

    private static string ReadTail(string path, int maxBytes)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        long start = Math.Max(0, stream.Length - maxBytes);
        stream.Seek(start, SeekOrigin.Begin);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        string text = reader.ReadToEnd();
        if (start > 0)
        {
            int newline = text.IndexOf('\n');
            if (newline >= 0) text = text[(newline + 1)..];
        }
        return text;
    }

    private static void OpenFolder(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true,
            });
        }
        catch
        {
        }
    }
}
