using System;
using Mofumofu.Launcher.Services;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 四档性能策略：档位越省，缓存预算越小；游戏运行期间自动降到最低档，退出后回到用户选择。
/// </summary>
[Collection("AgentSettings")]
public sealed class PerformancePolicyTests : IDisposable
{
    private readonly PerformanceProfile _previousProfile;
    private readonly string _previousSetting;

    public PerformancePolicyTests()
    {
        _previousProfile = PerformancePolicy.Profile;
        _previousSetting = LocalSettings.Current.PerformanceProfile;
        // 预算断言必须与真实机器的内存占用解耦：固定成「不紧张」。
        PerformancePolicy.MemoryPressureOverride = false;
    }

    public void Dispose()
    {
        PerformancePolicy.MemoryPressureOverride = null;
        PerformancePolicy.SetProfile(_previousProfile, persist: false);
        LocalSettings.Current.PerformanceProfile = _previousSetting;
    }

    [Fact]
    public void Default_profile_preserves_the_full_visual_experience()
    {
        PerformancePolicy.SetProfile(PerformanceProfile.Beautiful, persist: false);

        Assert.Equal(PerformanceProfile.Beautiful, PerformancePolicy.Profile);
        Assert.False(PerformancePolicy.IsGameMode);
        Assert.True(PerformancePolicy.AmbientMotionEnabled);
        Assert.Equal(1, PerformancePolicy.PollIntervalScale);
        Assert.Equal(8, PerformancePolicy.PageCacheBudget);
        Assert.Equal(256, PerformancePolicy.IconCacheBudget);
        Assert.Equal(128, PerformancePolicy.CoverCacheBudget);
        Assert.Equal(96, PerformancePolicy.WallpaperThumbnailBudget);
    }

    [Fact]
    public void Budgets_shrink_monotonically_across_profiles()
    {
        int[] pages = new int[4];
        int[] icons = new int[4];

        foreach (PerformanceProfile profile in Enum.GetValues<PerformanceProfile>())
        {
            PerformancePolicy.SetProfile(profile, persist: false);
            pages[(int)profile] = PerformancePolicy.PageCacheBudget;
            icons[(int)profile] = PerformancePolicy.IconCacheBudget;
        }

        for (int i = 1; i < pages.Length; i++)
        {
            Assert.True(pages[i] <= pages[i - 1], $"页面缓存预算应逐档收紧：{string.Join('/', pages)}");
            Assert.True(icons[i] <= icons[i - 1], $"图标缓存预算应逐档收紧：{string.Join('/', icons)}");
        }
    }

    [Fact]
    public void Lightweight_pauses_ambient_motion_without_touching_page_transitions()
    {
        PerformancePolicy.SetProfile(PerformanceProfile.Lightweight, persist: false);

        Assert.False(PerformancePolicy.AmbientMotionEnabled);
        Assert.False(PerformancePolicy.IsGameMode);
        Assert.True(PerformancePolicy.PollIntervalScale > 1);
    }

    [Fact]
    public void Game_session_drops_to_the_lowest_budget_and_restores_after_exit()
    {
        PerformancePolicy.SetProfile(PerformanceProfile.Beautiful, persist: false);
        int idleBudget = PerformancePolicy.PageCacheBudget;

        PerformancePolicy.EnterGameSession();
        Assert.True(PerformancePolicy.GameSessionActive);
        Assert.True(PerformancePolicy.IsGameMode);
        Assert.False(PerformancePolicy.AmbientMotionEnabled);
        Assert.Equal(2, PerformancePolicy.PageCacheBudget);
        Assert.Equal(64, PerformancePolicy.IconCacheBudget);
        // 用户选择的档位不被静默改写。
        Assert.Equal(PerformanceProfile.Beautiful, PerformancePolicy.Profile);

        PerformancePolicy.LeaveGameSession();
        Assert.False(PerformancePolicy.GameSessionActive);
        Assert.Equal(idleBudget, PerformancePolicy.PageCacheBudget);
        Assert.True(PerformancePolicy.AmbientMotionEnabled);
    }

    [Fact]
    public void Enter_and_leave_are_idempotent()
    {
        PerformancePolicy.LeaveGameSession();
        PerformancePolicy.EnterGameSession();
        PerformancePolicy.EnterGameSession();
        Assert.True(PerformancePolicy.GameSessionActive);

        PerformancePolicy.LeaveGameSession();
        PerformancePolicy.LeaveGameSession();
        Assert.False(PerformancePolicy.GameSessionActive);
    }

    [Fact]
    public void Memory_pressure_halves_every_cache_budget()
    {
        PerformancePolicy.SetProfile(PerformanceProfile.Beautiful, persist: false);
        Assert.False(PerformancePolicy.UnderMemoryPressure);
        int pages = PerformancePolicy.PageCacheBudget;
        int icons = PerformancePolicy.IconCacheBudget;
        int covers = PerformancePolicy.CoverCacheBudget;
        int thumbs = PerformancePolicy.WallpaperThumbnailBudget;

        PerformancePolicy.MemoryPressureOverride = true;
        try
        {
            Assert.True(PerformancePolicy.UnderMemoryPressure);
            Assert.Equal(Math.Max(1, pages / 2), PerformancePolicy.PageCacheBudget);
            Assert.Equal(Math.Max(1, icons / 2), PerformancePolicy.IconCacheBudget);
            Assert.Equal(Math.Max(1, covers / 2), PerformancePolicy.CoverCacheBudget);
            Assert.Equal(Math.Max(1, thumbs / 2), PerformancePolicy.WallpaperThumbnailBudget);
        }
        finally
        {
            // 回到「不紧张」，不要恢复成真实采样：这台机器可能正好处于高负载。
            PerformancePolicy.MemoryPressureOverride = false;
        }

        Assert.Equal(pages, PerformancePolicy.PageCacheBudget);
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

    /// <summary>最小化 / 托盘时挂起装饰动画：不动用户设置，恢复后按原设置继续。</summary>
    [Fact]
    public void Suspending_animations_does_not_touch_the_user_setting()
    {
        bool previousSuspended = UiAnimations.Suspended;
        UiAnimations.Suspended = false;
        bool previousEnabled = UiAnimations.Enabled;
        bool userSetting = LocalSettings.Current.UiAnimations;
        try
        {
            UiAnimations.Enabled = true;
            Assert.True(UiAnimations.Enabled);

            int notifications = 0;
            void OnChanged() => notifications++;
            UiAnimations.EnabledChanged += OnChanged;
            try
            {
                UiAnimations.Suspended = true;
                Assert.False(UiAnimations.Enabled);
                // 挂起只是临时状态，不改写用户的动画开关。
                Assert.Equal(userSetting, LocalSettings.Current.UiAnimations);

                UiAnimations.Suspended = false;
                Assert.True(UiAnimations.Enabled);
            }
            finally
            {
                UiAnimations.EnabledChanged -= OnChanged;
            }

            // 两次切换各广播一次，持续动画控件才能跟着停表 / 恢复。
            Assert.Equal(2, notifications);
        }
        finally
        {
            UiAnimations.Suspended = false;
            UiAnimations.Enabled = previousEnabled;
            UiAnimations.Suspended = previousSuspended;
        }
    }

    [Theory]
    [InlineData("Balanced", PerformanceProfile.Balanced)]
    [InlineData("lightweight", PerformanceProfile.Lightweight)]
    [InlineData("GAME", PerformanceProfile.Game)]
    [InlineData("", PerformanceProfile.Beautiful)]
    [InlineData(null, PerformanceProfile.Beautiful)]
    [InlineData("turbo", PerformanceProfile.Beautiful)]
    [InlineData("99", PerformanceProfile.Beautiful)]
    public void Unknown_stored_values_fall_back_to_beautiful(string? stored, PerformanceProfile expected)
    {
        Assert.Equal(expected, PerformancePolicy.Parse(stored));
    }

    [Fact]
    public void Setting_the_profile_persists_to_local_settings()
    {
        LocalSettings.SuppressPersistence = true;
        try
        {
            PerformancePolicy.SetProfile(PerformanceProfile.Lightweight);
            Assert.Equal("Lightweight", LocalSettings.Current.PerformanceProfile);
            Assert.Equal(PerformanceProfile.Lightweight, PerformancePolicy.Profile);
        }
        finally
        {
            LocalSettings.SuppressPersistence = false;
        }
    }

    [Fact]
    public void Poll_interval_scales_with_the_profile()
    {
        PerformancePolicy.SetProfile(PerformanceProfile.Beautiful, persist: false);
        Assert.Equal(TimeSpan.FromSeconds(2), PerformancePolicy.ScalePollInterval(TimeSpan.FromSeconds(2)));

        PerformancePolicy.SetProfile(PerformanceProfile.Game, persist: false);
        TimeSpan scaled = PerformancePolicy.ScalePollInterval(TimeSpan.FromSeconds(2));
        Assert.True(scaled > TimeSpan.FromSeconds(2));
    }
}
