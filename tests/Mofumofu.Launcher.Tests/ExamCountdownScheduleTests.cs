using Mofumofu.Launcher.Services;
using Xunit;

namespace Mofumofu.Launcher.Tests;

public sealed class ExamCountdownScheduleTests
{
    [Fact]
    public void Gaokao_uses_june_seventh_and_rolls_to_next_year()
    {
        Assert.Equal(new DateTime(2027, 6, 7), ExamCountdownSchedule.Gaokao(new DateTime(2026, 11, 28)));
        Assert.Equal(new DateTime(2027, 6, 7), ExamCountdownSchedule.Gaokao(new DateTime(2027, 6, 7)));
        Assert.Equal(new DateTime(2028, 6, 7), ExamCountdownSchedule.Gaokao(new DateTime(2027, 6, 8)));
    }

    [Fact]
    public void Zhongkao_reuses_month_and_day_each_year()
    {
        DateTime today = new(2026, 11, 28);
        Assert.Equal(new DateTime(2027, 6, 30), ExamCountdownSchedule.Zhongkao(today, 6, 30));
        Assert.Equal(new DateTime(2028, 6, 30), ExamCountdownSchedule.Zhongkao(new DateTime(2027, 7, 1), 6, 30));
        Assert.Equal(new DateTime(2027, 7, 1), ExamCountdownSchedule.Zhongkao(new DateTime(2027, 7, 1), 7, 1));
    }

    [Fact]
    public void Missing_or_invalid_zhongkao_dates_are_rejected()
    {
        Assert.Null(ExamCountdownSchedule.Zhongkao(new DateTime(2026, 11, 28), 0, 0));
        Assert.Null(ExamCountdownSchedule.Zhongkao(new DateTime(2026, 11, 28), 2, 30));
        Assert.Null(ExamCountdownSchedule.Zhongkao(new DateTime(2026, 11, 28), 13, 1));
        Assert.False(ExamCountdownSchedule.IsRecurringMonthDay(2, 29));
        Assert.True(ExamCountdownSchedule.IsRecurringMonthDay(6, 30));
    }

    [Fact]
    public void Days_until_counts_calendar_days()
    {
        Assert.Equal(0, ExamCountdownSchedule.DaysUntil(new DateTime(2027, 6, 7, 23, 0, 0), new DateTime(2027, 6, 7)));
        Assert.Equal(1, ExamCountdownSchedule.DaysUntil(new DateTime(2027, 6, 6), new DateTime(2027, 6, 7)));
    }
}
