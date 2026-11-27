using System;

namespace Mofumofu.Launcher.Services;

public static class ExamCountdownSchedule
{
    public static DateTime Gaokao(DateTime today) => NextAnnualDate(today, 6, 7);

    public static DateTime? Zhongkao(DateTime today, int month, int day) =>
        IsRecurringMonthDay(month, day) ? NextAnnualDate(today, month, day) : null;

    public static bool IsRecurringMonthDay(int month, int day)
    {
        if (month is < 1 or > 12 || day < 1) return false;

        try
        {
            _ = new DateTime(2001, month, day);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    public static int DaysUntil(DateTime today, DateTime target) =>
        (target.Date - today.Date).Days;

    private static DateTime NextAnnualDate(DateTime today, int month, int day)
    {
        var date = today.Date;
        var target = new DateTime(date.Year, month, day);
        return target < date ? target.AddYears(1) : target;
    }
}
