using System;
using Avalonia.Threading;

namespace Mofumofu.Launcher.Services;

/// <summary>性能策略档位：越靠后越省资源，动画 / 缓存 / 采样频率逐级收紧。</summary>
public enum PerformanceProfile
{
    /// <summary>精美（默认）：完整视觉效果与动画，缓存给足。</summary>
    Beautiful = 0,

    /// <summary>均衡：效果不变，缓存预算略收，后台采样降频。</summary>
    Balanced = 1,

    /// <summary>轻量：保留过渡动画，暂停装饰性轮播与高频采样，明显缩小缓存。</summary>
    Lightweight = 2,

    /// <summary>游戏：只保底保留界面，给 Minecraft 让出 CPU / GPU / 内存。</summary>
    Game = 3,
}

/// <summary>
/// 统一的性能策略：四档用户可选项 + Minecraft 运行时的自动游戏模式。
///
/// 这里只调整「缓存预算、非必要轮询频率、装饰性动效」这类可逆的软策略，
/// 不改窗口特效的用户设置，也不靠提高进程优先级刷指标。
/// 游戏退出后调用 <see cref="LeaveGameSession"/> 平滑回到用户选择的档位。
/// </summary>
public static class PerformancePolicy
{
    private static readonly object Gate = new();

    private static PerformanceProfile _profile = PerformanceProfile.Beautiful;
    private static bool _gameSession;

    /// <summary>策略变化（用户切换档位 / 进入或退出游戏模式）。</summary>
    public static event Action? Changed;

    public static PerformanceProfile Profile
    {
        get
        {
            lock (Gate) return _profile;
        }
    }

    /// <summary>Minecraft 正在运行（由 <see cref="GameState"/> 的启动 / 停止驱动）。</summary>
    public static bool GameSessionActive
    {
        get
        {
            lock (Gate) return _gameSession;
        }
    }

    /// <summary>是否处于低资源状态：用户选了游戏档，或者有游戏在跑。</summary>
    public static bool IsGameMode
    {
        get
        {
            lock (Gate) return _gameSession || _profile == PerformanceProfile.Game;
        }
    }

    /// <summary>装饰性 / 轮播类动效是否还值得跑（页面过渡动画不受影响）。</summary>
    public static bool AmbientMotionEnabled => !IsGameMode && Profile != PerformanceProfile.Lightweight;

    /// <summary>保留在内存里的页面宿主数量上限。</summary>
    public static int PageCacheBudget => Shrink(ProfileOf(8, 6, 4, 2));

    public static int IconCacheBudget => Shrink(ProfileOf(256, 192, 128, 64));

    public static int CoverCacheBudget => Shrink(ProfileOf(128, 96, 64, 32));

    public static int WallpaperThumbnailBudget => Shrink(ProfileOf(96, 64, 32, 16));

    /// <summary>
    /// 系统内存吃紧：最多每 30 秒重新采样一次，读取只是一次 <see cref="GC.GetGCMemoryInfo"/>，
    /// 监控本身不产生可观测开销。命中后所有缓存预算减半，缓存下次淘汰时自然收缩。
    /// </summary>
    public static bool UnderMemoryPressure
    {
        get
        {
            if (MemoryPressureOverride is { } forced) return forced;

            long now = Environment.TickCount64;
            long last = System.Threading.Volatile.Read(ref _memoryProbeTick);
            if (last != 0 && now - last < MemoryProbeIntervalMs) return _memoryPressure;

            System.Threading.Volatile.Write(ref _memoryProbeTick, now);
            bool pressure = false;
            try
            {
                GCMemoryInfo info = GC.GetGCMemoryInfo();
                long total = info.TotalAvailableMemoryBytes;
                if (total > 0) pressure = info.MemoryLoadBytes > total * PressureThreshold;
            }
            catch (Exception)
            {
                // 采样失败按「不紧张」处理，不影响正常使用。
            }

            _memoryPressure = pressure;
            return pressure;
        }
    }

    private const int MemoryProbeIntervalMs = 30_000;
    private const double PressureThreshold = 0.8;

    /// <summary>测试用：强制指定内存压力状态；null 表示按真实采样。</summary>
    internal static bool? MemoryPressureOverride { get; set; }

    private static long _memoryProbeTick;
    private static bool _memoryPressure;

    private static int Shrink(int budget) =>
        UnderMemoryPressure ? Math.Max(1, budget / 2) : budget;

    /// <summary>把所有图片缓存压回当前预算（切换档位 / 进入游戏 / 最小化时调用）。</summary>
    public static void TrimCaches()
    {
        ResourceIconCache.TrimToBudget();
        Music.CoverCache.TrimToBudget();
        Wallpaper.WallpaperThumbnails.TrimToBudget();
    }

    /// <summary>后台轮询间隔的放大倍数（1 = 保持原频率）。</summary>
    public static double PollIntervalScale => Profile switch
    {
        PerformanceProfile.Balanced => 1.5,
        PerformanceProfile.Lightweight => 2.5,
        PerformanceProfile.Game => 5,
        _ => 1,
    };

    /// <summary>按策略缩放一个轮询间隔。</summary>
    public static TimeSpan ScalePollInterval(TimeSpan interval)
    {
        double scale = PollIntervalScale;
        return scale <= 1 ? interval : TimeSpan.FromMilliseconds(interval.TotalMilliseconds * scale);
    }

    /// <summary>启动时套用本地设置里的档位。</summary>
    public static void Load()
    {
        SetProfile(Parse(LocalSettings.Current.PerformanceProfile), persist: false);
    }

    /// <summary>用户切换档位：写入设置并广播。</summary>
    public static void SetProfile(PerformanceProfile profile, bool persist = true)
    {
        bool changed;
        lock (Gate)
        {
            changed = _profile != profile;
            _profile = profile;
        }

        if (persist)
        {
            LocalSettings.Current.PerformanceProfile = profile.ToString();
            LocalSettings.Save();
        }

        if (changed)
        {
            TrimCaches();
            RaiseChanged();
        }
    }

    /// <summary>Minecraft 启动成功：进入低资源游戏模式（不覆盖用户选择的档位）。</summary>
    public static void EnterGameSession()
    {
        lock (Gate)
        {
            if (_gameSession) return;
            _gameSession = true;
        }

        TrimCaches();
        RaiseChanged();
    }

    /// <summary>最后一个游戏进程退出：回到用户选择的档位。</summary>
    public static void LeaveGameSession()
    {
        lock (Gate)
        {
            if (!_gameSession) return;
            _gameSession = false;
        }

        RaiseChanged();
    }

    public static string DisplayName(PerformanceProfile profile) => profile switch
    {
        PerformanceProfile.Balanced => "均衡",
        PerformanceProfile.Lightweight => "轻量",
        PerformanceProfile.Game => "游戏",
        _ => "精美",
    };

    /// <summary>把配置里的字符串解析成档位；未知值退回精美（老配置没有这个键时保持原样）。</summary>
    public static PerformanceProfile Parse(string? value) =>
        Enum.TryParse(value, ignoreCase: true, out PerformanceProfile parsed) &&
        Enum.IsDefined(parsed)
            ? parsed
            : PerformanceProfile.Beautiful;

    private static int ProfileOf(int beautiful, int balanced, int lightweight, int game)
    {
        lock (Gate)
        {
            if (_gameSession) return game;

            return _profile switch
            {
                PerformanceProfile.Balanced => balanced,
                PerformanceProfile.Lightweight => lightweight,
                PerformanceProfile.Game => game,
                _ => beautiful,
            };
        }
    }

    private static void RaiseChanged()
    {
        Action? handler = Changed;
        if (handler is null) return;

        if (Dispatcher.UIThread.CheckAccess()) handler();
        else Dispatcher.UIThread.Post(handler);
    }
}
