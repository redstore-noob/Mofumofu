using System;
using Mofumofu.Launcher.Services;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>考试倒计时日期推算。</summary>
public sealed class ExamCountdownScheduleTests
{
    [Fact]
    public void Gaokao_is_june_seventh_and_rolls_over_afterwards()
    {
        Assert.Equal(new DateTime(2027, 6, 7), ExamCountdownSchedule.Gaokao(new DateTime(2026, 11, 28)));
        Assert.Equal(new DateTime(2027, 6, 7), ExamCountdownSchedule.Gaokao(new DateTime(2027, 6, 7)));
        Assert.Equal(new DateTime(2028, 6, 7), ExamCountdownSchedule.Gaokao(new DateTime(2027, 6, 8)));
    }

    [Fact]
    public void Zhongkao_reuses_the_configured_month_and_day()
    {
        Assert.Equal(new DateTime(2027, 6, 30), ExamCountdownSchedule.Zhongkao(new DateTime(2026, 11, 28), 6, 30));
        Assert.Equal(new DateTime(2028, 6, 30), ExamCountdownSchedule.Zhongkao(new DateTime(2027, 7, 1), 6, 30));
        Assert.Equal(new DateTime(2027, 7, 1), ExamCountdownSchedule.Zhongkao(new DateTime(2027, 7, 1), 7, 1));
    }

    [Fact]
    public void Zhongkao_rejects_missing_or_impossible_dates()
    {
        DateTime today = new(2026, 11, 28);

        Assert.Null(ExamCountdownSchedule.Zhongkao(today, 0, 0));
        Assert.Null(ExamCountdownSchedule.Zhongkao(today, 2, 30));
        Assert.Null(ExamCountdownSchedule.Zhongkao(today, 13, 1));
        Assert.False(ExamCountdownSchedule.IsRecurringMonthDay(2, 29));
        Assert.True(ExamCountdownSchedule.IsRecurringMonthDay(6, 30));
    }

    [Fact]
    public void DaysUntil_counts_whole_calendar_days()
    {
        Assert.Equal(0, ExamCountdownSchedule.DaysUntil(new DateTime(2027, 6, 7, 23, 0, 0), new DateTime(2027, 6, 7)));
        Assert.Equal(1, ExamCountdownSchedule.DaysUntil(new DateTime(2027, 6, 6), new DateTime(2027, 6, 7)));
        Assert.Equal(30, ExamCountdownSchedule.DaysUntil(new DateTime(2027, 5, 8), new DateTime(2027, 6, 7)));
    }
}
