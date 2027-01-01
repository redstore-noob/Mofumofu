using System;
using Mofumofu.Launcher.Services;
using NekoUI.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 三档动画策略：精美（所有动效）、关闭、动态（游戏运行时关闭）。
/// 缓存预算不再随档位变化，只受内存压力和测试覆盖控制。
/// </summary>
[Collection("AgentSettings")]
public sealed class PerformancePolicyTests : IDisposable
{
    private readonly PerformanceProfile _previousProfile;
    private readonly string _previousSetting;
    private readonly bool _previousRawEnabled;
    private readonly bool _previousSuspended;
    private readonly bool _previousWindowActive;
    private readonly bool _previousWindowAnimations;
    private readonly bool _previousUiAnimations;
    private readonly bool? _previousMemoryOverride;
    private readonly int? _previousPageBudgetOverride;
    private readonly bool _previousGlobalAnimations;

    public PerformancePolicyTests()
    {
        _previousProfile = PerformancePolicy.Profile;
        _previousSetting = LocalSettings.Current.PerformanceProfile;
        _previousUiAnimations = LocalSettings.Current.UiAnimations;
        _previousWindowAnimations = LocalSettings.Current.WindowAnimations;
        _previousMemoryOverride = PerformancePolicy.MemoryPressureOverride;
        _previousPageBudgetOverride = PerformancePolicy.PageCacheBudgetOverride;
        _previousGlobalAnimations = NekoWindow.GlobalAnimationsEnabled;

        // 生效开关受策略与挂起标志影响；先临时放开，才能读到并完整恢复用户的原始开关。
        _previousSuspended = UiAnimations.Suspended;
        UiAnimations.Suspended = false;
        _previousWindowActive = UiAnimations.WindowActive;
        UiAnimations.WindowActive = true;
        PerformancePolicy.SetProfile(PerformanceProfile.Beautiful, persist: false);
        _previousRawEnabled = UiAnimations.Enabled;
        PerformancePolicy.SetProfile(_previousProfile, persist: false);
        UiAnimations.Suspended = _previousSuspended;

        // 预算断言必须与真实机器的内存占用解耦：固定成「不紧张」。
        PerformancePolicy.MemoryPressureOverride = false;
        PerformancePolicy.PageCacheBudgetOverride = null;
    }

    public void Dispose()
    {
        UiAnimations.Suspended = false;
        if (PerformancePolicy.GameSessionActive) PerformancePolicy.LeaveGameSession();
        PerformancePolicy.MemoryPressureOverride = _previousMemoryOverride;
        PerformancePolicy.PageCacheBudgetOverride = _previousPageBudgetOverride;
        PerformancePolicy.SetProfile(PerformanceProfile.Beautiful, persist: false);
        UiAnimations.Enabled = _previousRawEnabled;
        UiAnimations.WindowActive = _previousWindowActive;
        UiAnimations.Suspended = _previousSuspended;
        LocalSettings.Current.UiAnimations = _previousUiAnimations;
        LocalSettings.Current.WindowAnimations = _previousWindowAnimations;
        PerformancePolicy.SetProfile(_previousProfile, persist: false);
        LocalSettings.Current.PerformanceProfile = _previousSetting;
        NekoWindow.GlobalAnimationsEnabled = _previousGlobalAnimations;
    }

    /// <summary>每个用例从「精美 + 用户动画开启 + 预算未覆盖」的干净状态开始。</summary>
    private static void StartFresh()
    {
        PerformancePolicy.MemoryPressureOverride = false;
        PerformancePolicy.PageCacheBudgetOverride = null;
        LocalSettings.Current.WindowAnimations = true;
        UiAnimations.WindowActive = true;
        UiAnimations.Suspended = false;
        UiAnimations.Enabled = true;
        PerformancePolicy.SetProfile(PerformanceProfile.Beautiful, persist: false);
        UiAnimations.Enabled = true;
    }

    [Fact]
    public void Short_reading_breaks_keep_pages_warm_but_memory_sensitive_states_reclaim_early()
    {
        Assert.Equal((60_000, false), PerformancePolicy.IdleReclaimPolicy(hidden: false, gameWindowReady: false));
        Assert.Equal((400, true), PerformancePolicy.IdleReclaimPolicy(hidden: true, gameWindowReady: false));
        Assert.Equal((2_500, true), PerformancePolicy.IdleReclaimPolicy(hidden: false, gameWindowReady: true));
        PerformancePolicy.MemoryPressureOverride = true;
        Assert.Equal((2_500, true), PerformancePolicy.IdleReclaimPolicy(hidden: false, gameWindowReady: false));
    }

    [Fact]
    public void Policy_exposes_exactly_three_modes()
    {
        Assert.Equal(
            new[] { PerformanceProfile.Beautiful, PerformanceProfile.Off, PerformanceProfile.Dynamic },
            Enum.GetValues<PerformanceProfile>());
        Assert.Equal(0, (int)PerformanceProfile.Beautiful);
        Assert.Equal(1, (int)PerformanceProfile.Off);
        Assert.Equal(2, (int)PerformanceProfile.Dynamic);
    }

    [Fact]
    public void Beautiful_keeps_every_animation_running_even_during_a_game_session()
    {
        StartFresh();
        PerformancePolicy.SetProfile(PerformanceProfile.Beautiful, persist: false);

        Assert.Equal(PerformanceProfile.Beautiful, PerformancePolicy.Profile);
        Assert.True(PerformancePolicy.AnimationsAllowed);
        Assert.True(UiAnimations.Enabled);
        Assert.Equal(16, UiAnimations.DecorativeFrameMilliseconds);

        PerformancePolicy.EnterGameSession();

        Assert.True(PerformancePolicy.GameSessionActive);
        Assert.True(PerformancePolicy.AnimationsAllowed);
        Assert.True(UiAnimations.Enabled);
        Assert.Equal(16, UiAnimations.DecorativeFrameMilliseconds);
    }

    [Fact]
    public void Off_stops_all_animations_and_ignores_the_game_session()
    {
        StartFresh();
        PerformancePolicy.SetProfile(PerformanceProfile.Off, persist: false);

        Assert.False(PerformancePolicy.AnimationsAllowed);
        Assert.False(UiAnimations.Enabled);
        Assert.Equal(33, UiAnimations.DecorativeFrameMilliseconds);

        PerformancePolicy.EnterGameSession();
        Assert.False(PerformancePolicy.AnimationsAllowed);
        Assert.False(UiAnimations.Enabled);

        PerformancePolicy.LeaveGameSession();
        Assert.False(PerformancePolicy.AnimationsAllowed);
        Assert.False(UiAnimations.Enabled);

        PerformancePolicy.SetProfile(PerformanceProfile.Beautiful, persist: false);
        Assert.True(PerformancePolicy.AnimationsAllowed);
        Assert.True(UiAnimations.Enabled);
        Assert.Equal(16, UiAnimations.DecorativeFrameMilliseconds);
    }

    [Fact]
    public void Dynamic_follows_the_game_session_and_restores_after_exit()
    {
        StartFresh();
        PerformancePolicy.SetProfile(PerformanceProfile.Dynamic, persist: false);

        Assert.True(PerformancePolicy.AnimationsAllowed);
        Assert.True(UiAnimations.Enabled);
        Assert.Equal(16, UiAnimations.DecorativeFrameMilliseconds);

        PerformancePolicy.EnterGameSession();
        PerformancePolicy.EnterGameSession();

        Assert.True(PerformancePolicy.GameSessionActive);
        Assert.Equal(PerformanceProfile.Dynamic, PerformancePolicy.Profile);
        Assert.False(PerformancePolicy.AnimationsAllowed);
        Assert.False(UiAnimations.Enabled);
        Assert.Equal(33, UiAnimations.DecorativeFrameMilliseconds);

        PerformancePolicy.LeaveGameSession();
        PerformancePolicy.LeaveGameSession();

        Assert.False(PerformancePolicy.GameSessionActive);
        Assert.Equal(PerformanceProfile.Dynamic, PerformancePolicy.Profile);
        Assert.True(PerformancePolicy.AnimationsAllowed);
        Assert.True(UiAnimations.Enabled);
        Assert.Equal(16, UiAnimations.DecorativeFrameMilliseconds);
    }

    [Fact]
    public void Raw_user_preferences_are_preserved_but_gated_by_the_policy()
    {
        StartFresh();
        bool savedUserSetting = LocalSettings.Current.UiAnimations;

        UiAnimations.Enabled = false;
        Assert.False(UiAnimations.Enabled);
        Assert.True(PerformancePolicy.AnimationsAllowed);

        PerformancePolicy.SetProfile(PerformanceProfile.Off, persist: false);
        // 关闭档下打开原始开关只改偏好：生效开关仍被策略挡住，也不改写持久化的用户设置。
        UiAnimations.Enabled = true;
        Assert.False(UiAnimations.Enabled);
        Assert.Equal(savedUserSetting, LocalSettings.Current.UiAnimations);

        PerformancePolicy.SetProfile(PerformanceProfile.Beautiful, persist: false);
        Assert.True(UiAnimations.Enabled);

        PerformancePolicy.SetProfile(PerformanceProfile.Dynamic, persist: false);
        PerformancePolicy.EnterGameSession();
        UiAnimations.Suspended = true;
        Assert.False(UiAnimations.Enabled);

        PerformancePolicy.LeaveGameSession();
        Assert.False(UiAnimations.Enabled);

        UiAnimations.Suspended = false;
        Assert.True(UiAnimations.Enabled);
    }

    [Fact]
    public void Cache_budgets_are_fixed_for_every_mode()
    {
        StartFresh();

        foreach (PerformanceProfile profile in Enum.GetValues<PerformanceProfile>())
        {
            PerformancePolicy.SetProfile(profile, persist: false);

            Assert.Equal(8, PerformancePolicy.PageCacheBudget);
            Assert.Equal(256, PerformancePolicy.IconCacheBudget);
            Assert.Equal(128, PerformancePolicy.CoverCacheBudget);
            Assert.Equal(96, PerformancePolicy.WallpaperThumbnailBudget);
            Assert.Equal(profile != PerformanceProfile.Off, PerformancePolicy.AnimationsAllowed);
        }

        PerformancePolicy.SetProfile(PerformanceProfile.Off, persist: false);
        PerformancePolicy.SetProfile(PerformanceProfile.Dynamic, persist: false);
        PerformancePolicy.EnterGameSession();
        Assert.False(PerformancePolicy.AnimationsAllowed);
        Assert.Equal(8, PerformancePolicy.PageCacheBudget);
        Assert.Equal(256, PerformancePolicy.IconCacheBudget);
        Assert.Equal(128, PerformancePolicy.CoverCacheBudget);
        Assert.Equal(96, PerformancePolicy.WallpaperThumbnailBudget);
    }

    [Fact]
    public void Memory_pressure_halves_budgets_without_changing_animation_policy()
    {
        StartFresh();
        PerformancePolicy.SetProfile(PerformanceProfile.Beautiful, persist: false);
        Assert.False(PerformancePolicy.UnderMemoryPressure);

        PerformancePolicy.MemoryPressureOverride = true;
        Assert.True(PerformancePolicy.UnderMemoryPressure);
        Assert.True(PerformancePolicy.AnimationsAllowed);
        Assert.True(UiAnimations.Enabled);
        Assert.Equal(4, PerformancePolicy.PageCacheBudget);
        Assert.Equal(128, PerformancePolicy.IconCacheBudget);
        Assert.Equal(64, PerformancePolicy.CoverCacheBudget);
        Assert.Equal(48, PerformancePolicy.WallpaperThumbnailBudget);

        PerformancePolicy.SetProfile(PerformanceProfile.Off, persist: false);
        Assert.False(PerformancePolicy.AnimationsAllowed);
        Assert.Equal(4, PerformancePolicy.PageCacheBudget);
        Assert.Equal(128, PerformancePolicy.IconCacheBudget);

        PerformancePolicy.MemoryPressureOverride = false;
        Assert.False(PerformancePolicy.UnderMemoryPressure);
        Assert.Equal(8, PerformancePolicy.PageCacheBudget);
        Assert.Equal(256, PerformancePolicy.IconCacheBudget);
        Assert.Equal(128, PerformancePolicy.CoverCacheBudget);
        Assert.Equal(96, PerformancePolicy.WallpaperThumbnailBudget);
    }

    [Fact]
    public void Page_cache_budget_override_does_not_depend_on_animation_policy()
    {
        StartFresh();
        Assert.Equal(8, PerformancePolicy.PageCacheBudget);

        PerformancePolicy.PageCacheBudgetOverride = 2;
        Assert.Equal(2, PerformancePolicy.PageCacheBudget);

        foreach (PerformanceProfile profile in Enum.GetValues<PerformanceProfile>())
        {
            PerformancePolicy.SetProfile(profile, persist: false);
            Assert.Equal(2, PerformancePolicy.PageCacheBudget);
        }

        // 内存压力同样会折半被覆盖的页面预算，但不会解除覆盖。
        PerformancePolicy.MemoryPressureOverride = true;
        Assert.Equal(1, PerformancePolicy.PageCacheBudget);
        Assert.True(PerformancePolicy.AnimationsAllowed);

        PerformancePolicy.MemoryPressureOverride = false;
        Assert.Equal(2, PerformancePolicy.PageCacheBudget);
        PerformancePolicy.PageCacheBudgetOverride = null;
        Assert.Equal(8, PerformancePolicy.PageCacheBudget);
    }

    [Fact]
    public void TrimCaches_is_safe_to_call_for_every_profile()
    {
        foreach (PerformanceProfile profile in Enum.GetValues<PerformanceProfile>())
        {
            PerformancePolicy.SetProfile(profile, persist: false);
            PerformancePolicy.TrimCaches();
        }

        Assert.True(PerformancePolicy.IconCacheBudget > 0);
    }

    [Theory]
    [InlineData("Beautiful", PerformanceProfile.Beautiful)]
    [InlineData(" beautifUL ", PerformanceProfile.Beautiful)]
    [InlineData("Off", PerformanceProfile.Off)]
    [InlineData(" off ", PerformanceProfile.Off)]
    [InlineData("Dynamic", PerformanceProfile.Dynamic)]
    [InlineData("DYNAMIC", PerformanceProfile.Dynamic)]
    // 旧四档配置的迁移：均衡保留全部动效；轻量 / 游戏都是「不播放动效」，归为关闭。
    [InlineData("Balanced", PerformanceProfile.Beautiful)]
    [InlineData("balanced", PerformanceProfile.Beautiful)]
    [InlineData("Lightweight", PerformanceProfile.Off)]
    [InlineData("lightweight", PerformanceProfile.Off)]
    [InlineData("Game", PerformanceProfile.Off)]
    [InlineData("GAME", PerformanceProfile.Off)]
    [InlineData("", PerformanceProfile.Beautiful)]
    [InlineData(null, PerformanceProfile.Beautiful)]
    [InlineData("turbo", PerformanceProfile.Beautiful)]
    [InlineData("99", PerformanceProfile.Beautiful)]
    public void Stored_values_and_legacy_tiers_resolve_to_a_three_mode_policy(string? stored, PerformanceProfile expected)
    {
        Assert.Equal(expected, PerformancePolicy.Parse(stored));
    }

    [Fact]
    public void Loading_legacy_stored_values_migrates_the_profile_in_memory()
    {
        StartFresh();

        (string Stored, PerformanceProfile Expected)[] cases =
        [
            ("Balanced", PerformanceProfile.Beautiful),
            ("Lightweight", PerformanceProfile.Off),
            ("Game", PerformanceProfile.Off),
            ("Dynamic", PerformanceProfile.Dynamic),
            ("Off", PerformanceProfile.Off),
        ];

        foreach ((string stored, PerformanceProfile expected) in cases)
        {
            LocalSettings.Current.PerformanceProfile = stored;
            PerformancePolicy.Load();
            Assert.Equal(expected, PerformancePolicy.Profile);
        }
    }

    [Fact]
    public void Setting_the_profile_persists_the_new_mode_name()
    {
        LocalSettings.SuppressPersistence = true;
        try
        {
            PerformancePolicy.SetProfile(PerformanceProfile.Dynamic);
            Assert.Equal("Dynamic", LocalSettings.Current.PerformanceProfile);
            Assert.Equal(PerformanceProfile.Dynamic, PerformancePolicy.Profile);

            PerformancePolicy.SetProfile(PerformanceProfile.Off);
            Assert.Equal("Off", LocalSettings.Current.PerformanceProfile);
            Assert.Equal(PerformanceProfile.Off, PerformancePolicy.Profile);

            PerformancePolicy.SetProfile(PerformanceProfile.Beautiful);
            Assert.Equal("Beautiful", LocalSettings.Current.PerformanceProfile);
            Assert.Equal(PerformanceProfile.Beautiful, PerformancePolicy.Profile);
        }
        finally
        {
            LocalSettings.SuppressPersistence = false;
        }
    }
}

/// <summary>
/// 策略切换要跨出纯计算的边界：在真正的 UI 线程上同时更新页面动效、窗口动画与引擎广播。
/// 这些断言依赖 Dispatcher / NekoWindow 的线程语义，所以带上 Category=UI，只在无头套件里跑。
/// </summary>
[Collection("AgentSettings")]
[Trait("Category", "UI")]
public sealed class PerformancePolicyUiTests
{
    [Fact]
    public void Ui_engines_window_animations_and_notifications_follow_the_policy()
    {
        HeadlessUi.Run(() =>
        {
            PerformanceProfile previousProfile = PerformancePolicy.Profile;
            string previousSetting = LocalSettings.Current.PerformanceProfile;
            bool previousWindowAnimations = LocalSettings.Current.WindowAnimations;
            bool previousSuspended = UiAnimations.Suspended;
            bool previousWindowActive = UiAnimations.WindowActive;
            bool? previousMemory = PerformancePolicy.MemoryPressureOverride;
            int? previousPageOverride = PerformancePolicy.PageCacheBudgetOverride;
            bool previousGlobalAnimations = NekoWindow.GlobalAnimationsEnabled;

            UiAnimations.Suspended = false;
            UiAnimations.WindowActive = true;
            PerformancePolicy.SetProfile(PerformanceProfile.Beautiful, persist: false);
            bool previousRawEnabled = UiAnimations.Enabled;
            UiAnimations.Suspended = previousSuspended;
            PerformancePolicy.SetProfile(previousProfile, persist: false);

            try
            {
                PerformancePolicy.MemoryPressureOverride = false;
                PerformancePolicy.PageCacheBudgetOverride = null;
                LocalSettings.Current.WindowAnimations = true;
                UiAnimations.Suspended = false;
                UiAnimations.WindowActive = true;
                UiAnimations.Enabled = true;
                PerformancePolicy.SetProfile(PerformanceProfile.Beautiful, persist: false);
                UiAnimations.Enabled = true;

                var probe = new NekoWindow();
                int animationsChanged = 0;
                void OnEnabledChanged() => animationsChanged++;
                UiAnimations.EnabledChanged += OnEnabledChanged;
                int policyChanged = 0;
                void OnPolicyChanged() => policyChanged++;
                PerformancePolicy.Changed += OnPolicyChanged;
                try
                {
                    Assert.True(UiAnimations.Enabled);
                    Assert.True(NekoWindow.GlobalAnimationsEnabled);
                    Assert.Equal(NekoWindow.WindowAnimationsSupported, probe.AnimationsEnabled);
                    Assert.Equal(16, UiAnimations.DecorativeFrameMilliseconds);

                    PerformancePolicy.SetProfile(PerformanceProfile.Off, persist: false);
                    Assert.False(PerformancePolicy.AnimationsAllowed);
                    Assert.False(UiAnimations.Enabled);
                    Assert.False(NekoWindow.GlobalAnimationsEnabled);
                    Assert.False(probe.AnimationsEnabled);
                    Assert.Equal(33, UiAnimations.DecorativeFrameMilliseconds);
                    Assert.Equal(1, animationsChanged);
                    Assert.Equal(1, policyChanged);

                    // 同一档位再写一次：不重复广播。
                    PerformancePolicy.SetProfile(PerformanceProfile.Off, persist: false);
                    Assert.Equal(1, animationsChanged);
                    Assert.Equal(1, policyChanged);

                    // 关闭档下拨动用户动画开关：只改原始偏好，不重复广播，也不重新启动引擎。
                    UiAnimations.Enabled = false;
                    UiAnimations.Enabled = true;
                    Assert.False(UiAnimations.Enabled);
                    Assert.Equal(1, animationsChanged);
                    Assert.Equal(1, policyChanged);

                    PerformancePolicy.SetProfile(PerformanceProfile.Beautiful, persist: false);
                    Assert.True(UiAnimations.Enabled);
                    Assert.Equal(NekoWindow.WindowAnimationsSupported, probe.AnimationsEnabled);
                    Assert.Equal(16, UiAnimations.DecorativeFrameMilliseconds);
                    Assert.Equal(2, animationsChanged);
                    Assert.Equal(2, policyChanged);

                    PerformancePolicy.SetProfile(PerformanceProfile.Dynamic, persist: false);
                    Assert.True(UiAnimations.Enabled);
                    Assert.Equal(2, animationsChanged);
                    Assert.Equal(3, policyChanged);

                    PerformancePolicy.EnterGameSession();
                    Assert.False(UiAnimations.Enabled);
                    Assert.False(NekoWindow.GlobalAnimationsEnabled);
                    Assert.False(probe.AnimationsEnabled);
                    Assert.Equal(33, UiAnimations.DecorativeFrameMilliseconds);
                    Assert.Equal(3, animationsChanged);
                    Assert.Equal(4, policyChanged);

                    PerformancePolicy.EnterGameSession();
                    Assert.Equal(3, animationsChanged);
                    Assert.Equal(4, policyChanged);

                    // 退出游戏后页面动效恢复；但用户本来就关掉的窗口动画仍保持关闭。
                    LocalSettings.Current.WindowAnimations = false;
                    PerformancePolicy.LeaveGameSession();
                    Assert.True(UiAnimations.Enabled);
                    Assert.False(NekoWindow.GlobalAnimationsEnabled);
                    Assert.False(probe.AnimationsEnabled);
                    Assert.Equal(4, animationsChanged);
                    Assert.Equal(5, policyChanged);

                    PerformancePolicy.SetProfile(PerformanceProfile.Off, persist: false);
                    Assert.False(UiAnimations.Enabled);
                    Assert.Equal(5, animationsChanged);
                    Assert.Equal(6, policyChanged);
                    Assert.False(NekoWindow.GlobalAnimationsEnabled);
                }
                finally
                {
                    UiAnimations.EnabledChanged -= OnEnabledChanged;
                    PerformancePolicy.Changed -= OnPolicyChanged;
                }
            }
            finally
            {
                if (PerformancePolicy.GameSessionActive) PerformancePolicy.LeaveGameSession();
                PerformancePolicy.MemoryPressureOverride = previousMemory;
                PerformancePolicy.PageCacheBudgetOverride = previousPageOverride;
                LocalSettings.Current.WindowAnimations = previousWindowAnimations;
                UiAnimations.Suspended = false;
                PerformancePolicy.SetProfile(PerformanceProfile.Beautiful, persist: false);
                UiAnimations.Enabled = previousRawEnabled;
                UiAnimations.WindowActive = previousWindowActive;
                UiAnimations.Suspended = previousSuspended;
                PerformancePolicy.SetProfile(previousProfile, persist: false);
                LocalSettings.Current.PerformanceProfile = previousSetting;
                NekoWindow.GlobalAnimationsEnabled = previousGlobalAnimations;
            }
        });
    }

    [Fact]
    public void Page_budget_override_notifies_only_when_the_value_changes()
    {
        HeadlessUi.Run(() =>
        {
            PerformanceProfile previousProfile = PerformancePolicy.Profile;
            bool? previousMemory = PerformancePolicy.MemoryPressureOverride;
            int? previousOverride = PerformancePolicy.PageCacheBudgetOverride;

            try
            {
                PerformancePolicy.MemoryPressureOverride = false;
                PerformancePolicy.PageCacheBudgetOverride = null;

                int changes = 0;
                void OnChanged() => changes++;
                PerformancePolicy.Changed += OnChanged;
                try
                {
                    PerformancePolicy.PageCacheBudgetOverride = 2;
                    Assert.Equal(2, PerformancePolicy.PageCacheBudget);
                    Assert.Equal(1, changes);

                    PerformancePolicy.PageCacheBudgetOverride = 2;
                    Assert.Equal(1, changes);

                    PerformancePolicy.PageCacheBudgetOverride = null;
                    Assert.Equal(8, PerformancePolicy.PageCacheBudget);
                    Assert.Equal(2, changes);
                }
                finally
                {
                    PerformancePolicy.Changed -= OnChanged;
                }
            }
            finally
            {
                PerformancePolicy.MemoryPressureOverride = previousMemory;
                PerformancePolicy.PageCacheBudgetOverride = previousOverride;
                PerformancePolicy.SetProfile(previousProfile, persist: false);
            }
        });
    }
}
