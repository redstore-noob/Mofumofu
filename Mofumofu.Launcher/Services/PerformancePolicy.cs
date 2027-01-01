using System;
using Avalonia.Threading;
using NekoUI.Controls;

namespace Mofumofu.Launcher.Services;

/// <summary>动画策略档位：精美始终开启，关闭始终停用，动态随游戏运行自动关闭。</summary>
public enum PerformanceProfile
{
    /// <summary>精美（默认）：保留全部动效。</summary>
    Beautiful = 0,

    /// <summary>关闭：停用全部动效（页面过渡、窗口动画与装饰性动画）。</summary>
    Off = 1,

    /// <summary>动态：平时保留全部动效，Minecraft 运行时自动关闭，退出后恢复。</summary>
    Dynamic = 2,
}

/// <summary>
/// 统一的性能策略：三档动画选项（精美 / 关闭 / 动态）+ Minecraft 运行时的游戏会话。
///
/// 「关闭」和「动态」只影响实际动效是否播放，不改写用户的动画偏好设置；
/// 动态档在游戏退出后自动回到用户选择的动效状态。
/// 缓存预算不再随档位变化，只在系统内存吃紧时减半。
/// </summary>
public static class PerformancePolicy
{
    private static readonly object Gate = new();

    private const int BasePageCacheBudget = 8;
    private const int BaseIconCacheBudget = 256;
    private const int BaseCoverCacheBudget = 128;
    private const int BaseWallpaperThumbnailBudget = 96;

    private static PerformanceProfile _profile = PerformanceProfile.Beautiful;
    private static bool _gameSession;
    private static int? _pageCacheBudgetOverride;

    /// <summary>策略变化（用户切换档位 / 进入或退出游戏模式 / 页面缓存预算被覆盖）。</summary>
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

    /// <summary>
    /// 当前是否允许播放动效：精美始终允许；关闭始终不允许；
    /// 动态在没有游戏运行时允许，进入游戏会话后停用。直接读取用户设置的原始值，不会覆盖它。
    /// </summary>
    public static bool AnimationsAllowed
    {
        get
        {
            lock (Gate) return AnimationsAllowedLocked();
        }
    }

    /// <summary>保留在内存里的页面宿主数量上限。</summary>
    public static int PageCacheBudget => Shrink(PageCacheBudgetBase);

    // 可见窗口短暂停顿时保留 LRU 中的页面，避免刚预热完就清空并反复触发完整 GC。
    // 游戏窗口首次就绪仍由 MainWindow 立即回收，这里只决定后续闲置策略。
    internal static (int DelayMs, bool Repeat) IdleReclaimPolicy(bool hidden, bool gameWindowReady)
    {
        if (hidden) return (400, true);
        if (gameWindowReady || UnderMemoryPressure) return (2_500, true);
        return (60_000, false);
    }

    public static int IconCacheBudget => Shrink(BaseIconCacheBudget);

    public static int CoverCacheBudget => Shrink(BaseCoverCacheBudget);

    public static int WallpaperThumbnailBudget => Shrink(BaseWallpaperThumbnailBudget);

    /// <summary>测试用：强制指定页面缓存的基础预算；null 表示使用默认值。</summary>
    internal static int? PageCacheBudgetOverride
    {
        get
        {
            lock (Gate) return _pageCacheBudgetOverride;
        }
        set
        {
            bool changed;
            lock (Gate)
            {
                changed = _pageCacheBudgetOverride != value;
                _pageCacheBudgetOverride = value;
            }

            if (changed) RaiseChanged();
        }
    }

    private static int PageCacheBudgetBase
    {
        get
        {
            lock (Gate) return _pageCacheBudgetOverride ?? BasePageCacheBudget;
        }
    }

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

    private static bool AnimationsAllowedLocked() => _profile switch
    {
        PerformanceProfile.Off => false,
        PerformanceProfile.Dynamic => !_gameSession,
        _ => true,
    };

    private static int Shrink(int budget) =>
        UnderMemoryPressure ? Math.Max(1, budget / 2) : budget;

    /// <summary>把所有图片缓存压回当前预算（进入游戏 / 最小化时调用）。</summary>
    public static void TrimCaches()
    {
        ResourceIconCache.TrimToBudget();
        Music.CoverCache.TrimToBudget();
        Wallpaper.WallpaperThumbnails.TrimToBudget();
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

        if (changed) RaiseChanged();
    }

    /// <summary>Minecraft 启动成功：进入游戏会话（不覆盖用户选择的档位）。</summary>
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

    /// <summary>
    /// 把配置里的字符串解析成档位。旧版「均衡」映射到精美的全部动效；
    /// 旧版「轻量 / 游戏」映射到关闭，避免升级后无意中恢复满速动效。
    /// 未知值退回精美（老配置没有这个键时保持原样）。
    /// </summary>
    public static PerformanceProfile Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return PerformanceProfile.Beautiful;

        string trimmed = value.Trim();
        if (trimmed.Equals("Balanced", StringComparison.OrdinalIgnoreCase))
            return PerformanceProfile.Beautiful;
        if (trimmed.Equals("Lightweight", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("Game", StringComparison.OrdinalIgnoreCase))
            return PerformanceProfile.Off;

        return Enum.TryParse(trimmed, ignoreCase: true, out PerformanceProfile parsed) &&
               Enum.IsDefined(parsed)
            ? parsed
            : PerformanceProfile.Beautiful;
    }

    /// <summary>
    /// 广播策略变化。无论有没有订阅者，都要先让窗口动画开关与 <see cref="UiAnimations"/>
    /// 按当前有效状态重新同步，否则关闭 / 动态档下订阅动画开关的控件不会停表。
    /// </summary>
    private static void RaiseChanged()
    {
        void Apply()
        {
            NekoWindow.GlobalAnimationsEnabled =
                AnimationsAllowed && LocalSettings.Current.WindowAnimations;
            UiAnimations.RefreshPolicy();
            Changed?.Invoke();
        }

        if (Dispatcher.UIThread.CheckAccess()) Apply();
        else Dispatcher.UIThread.Post(Apply);
    }
}
