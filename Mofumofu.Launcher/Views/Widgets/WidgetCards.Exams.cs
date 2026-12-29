using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Services;
using NekoUI.Services;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views.Widgets;

internal static partial class WidgetCards
{
    public static Control Exams()
    {
        Border? card = null;
        TextBlock? valueText = null;
        bool askedForDate = false;
        Action refresh = () => { };

        var gaokaoDate = WidgetChrome.Caption(string.Empty);
        var gaokaoDays = WidgetChrome.Text("—", WidgetChrome.BodySize, "NekoTextBrush", FontWeight.Bold);
        gaokaoDays.TextAlignment = TextAlignment.Right;
        var gaokaoRow = ExamRow(L.T("Home.Exams.Gaokao", "高考"), gaokaoDate, gaokaoDays);

        var zhongkaoDate = WidgetChrome.Caption(string.Empty);
        var zhongkaoDays = WidgetChrome.Text("—", WidgetChrome.BodySize, "NekoTextBrush", FontWeight.Bold);
        zhongkaoDays.TextAlignment = TextAlignment.Right;
        var setDateButton = WidgetChrome.LinkButton(
            L.T("Home.Exams.SetDate", "设置中考日期"), () => ShowZhongkaoDateDialog(card!, refresh), "IconFluentCalendar");
        var zhongkaoRow = ExamRow(L.T("Home.Exams.Zhongkao", "中考"), zhongkaoDate, zhongkaoDays, setDateButton);

        var nearestText = WidgetChrome.Caption(string.Empty);
        var body = WidgetChrome.Column(8, nearestText, gaokaoRow, zhongkaoRow);
        var editButton = WidgetChrome.IconButton("IconFluentCalendar",
            L.T("Home.Exams.EditDate", "修改中考日期"), () => ShowZhongkaoDateDialog(card!, refresh));

        (card, valueText) = WidgetChrome.CardWithValue("—", editButton, body);
        valueText.FontSize = 13;
        valueText.FontWeight = FontWeight.SemiBold;
        valueText.Foreground = ThemeTokens.Brush("NekoAccentTextBrush");
        body.Children.Add(WidgetChrome.Line(valueText, editButton));

        void Render()
        {
            var today = DateTime.Today;
            var gaokao = ExamCountdownSchedule.Gaokao(today);
            var zhongkao = ExamCountdownSchedule.Zhongkao(
                today, LocalSettings.Current.ZhongkaoMonth, LocalSettings.Current.ZhongkaoDay);

            gaokaoDate.Text = ExamDateLine(gaokao);
            gaokaoDays.Text = ExamDaysLabel(ExamCountdownSchedule.DaysUntil(today, gaokao));

            if (zhongkao is null)
            {
                zhongkaoDate.Text = string.Empty;
                zhongkaoDays.Text = "—";
                zhongkaoDays.IsVisible = false;
                setDateButton.IsVisible = true;
            }
            else
            {
                zhongkaoDate.Text = ExamDateLine(zhongkao.Value);
                zhongkaoDays.Text = ExamDaysLabel(ExamCountdownSchedule.DaysUntil(today, zhongkao.Value));
                zhongkaoDays.IsVisible = true;
                setDateButton.IsVisible = false;
            }

            var gaokaoRemaining = ExamCountdownSchedule.DaysUntil(today, gaokao);
            var zhongkaoRemaining = zhongkao is null
                ? int.MaxValue
                : ExamCountdownSchedule.DaysUntil(today, zhongkao.Value);
            var zhongkaoIsNearest = zhongkaoRemaining < gaokaoRemaining;
            var nearestName = zhongkaoIsNearest
                ? L.T("Home.Exams.Zhongkao", "中考")
                : L.T("Home.Exams.Gaokao", "高考");

            valueText!.Text = ExamDaysLabel(zhongkaoIsNearest ? zhongkaoRemaining : gaokaoRemaining);
            nearestText.Text = L.T("Home.Exams.Nearest", "最近 · {0}", nearestName);
        }

        void MaybeAskForDate()
        {
            if (!card!.IsEffectivelyVisible || askedForDate) return;
            if (ExamCountdownSchedule.Zhongkao(DateTime.Today,
                    LocalSettings.Current.ZhongkaoMonth, LocalSettings.Current.ZhongkaoDay) is not null) return;

            askedForDate = true;
            ShowZhongkaoDateDialog(card, refresh);
        }

        refresh = Render;
        card.LayoutUpdated += (_, _) => MaybeAskForDate();
        card.AttachedToVisualTree += (_, _) => MaybeAskForDate();

        var timer = AmbientTimers.Create(TimeSpan.FromMinutes(1));
        timer.Tick += (_, _) =>
        {
            if (card.IsEffectivelyVisible) Render();
        };
        timer.Start();
        WidgetChrome.OnDetach(card, timer.Stop);

        Render();
        return card;
    }

    private static Grid ExamRow(string name, Control date, Control days, Control? fallbackAction = null)
    {
        var title = WidgetChrome.Text(name, WidgetChrome.BodySize, "NekoTextBrush", FontWeight.SemiBold);
        var left = WidgetChrome.Column(1, title, date);
        var actions = new Grid
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
            Children = { days },
        };
        if (fallbackAction is not null)
        {
            fallbackAction.VerticalAlignment = VerticalAlignment.Center;
            actions.Children.Add(fallbackAction);
        }

        return WidgetChrome.Line(left, actions);
    }

    private static string ExamDateLine(DateTime date) =>
        L.T("Home.Exams.DateLine", "{0} 年 {1} 月 {2} 日 · {3}",
            date.Year, date.Month, date.Day, WeekdayName(date.DayOfWeek));

    private static string ExamDaysLabel(int days) => days switch
    {
        0 => L.T("Home.Exams.Today", "今天开考"),
        1 => L.T("Home.Exams.Tomorrow", "明天开考"),
        _ => L.T("Home.Exams.InDays", "{0} 天后", days),
    };

    private static void ShowZhongkaoDateDialog(Border anchor, Action? onSaved = null)
    {
        var today = DateTime.Today;
        var selected = ExamCountdownSchedule.Zhongkao(
            today, LocalSettings.Current.ZhongkaoMonth, LocalSettings.Current.ZhongkaoDay)
            ?? new DateTime(today.Year, 6, 15);
        if (selected.Date < today) selected = selected.AddYears(1);

        var picker = new DatePicker
        {
            SelectedDate = selected,
            YearVisible = false,
            MinYear = new DateTimeOffset(today.Year, today.Month, today.Day, 0, 0, 0, TimeSpan.Zero),
            MaxYear = new DateTimeOffset(today.Year + 1, 12, 31, 23, 59, 59, TimeSpan.Zero),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Background = ThemeTokens.Brush("NekoFieldBrush"),
            BorderBrush = ThemeTokens.Brush("NekoBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = UiShapes.Card,
        };

        var form = MofuDialog.Stack();

        void Submit()
        {
            var date = picker.SelectedDate?.Date;
            if (date is null || !ExamCountdownSchedule.IsRecurringMonthDay(date.Value.Month, date.Value.Day))
            {
                Shell.Toast(L.T("Home.Exams.DateInvalid", "请选择有效的中考起始日"));
                return;
            }

            LocalSettings.Current.ZhongkaoMonth = date.Value.Month;
            LocalSettings.Current.ZhongkaoDay = date.Value.Day;
            LocalSettings.Save();
            MofuDialog.Close(form);
            onSaved?.Invoke();
            Shell.Toast(L.T("Home.Exams.Saved", "中考起始日已设为 {0:yyyy-MM-dd}", date.Value));
        }

        var cancel = MofuDialog.Cancel(L.T("Common.Cancel", "取消"), () => MofuDialog.Close(form));
        var save = MofuDialog.Primary(L.T("Common.Save", "保存"), Submit);

        form.Children.Add(MofuDialog.Message(L.T("Home.Exams.DialogHint",
            "各地中考日期不同，请选择考试起始日；之后会按每年的同月同日自动倒数。")));
        form.Children.Add(MofuDialog.Field(L.T("Home.Exams.DateLabel", "考试起始日"), picker));
        form.Children.Add(MofuDialog.Footer(cancel, save));

        Shell.Dialog(form, L.T("Home.Exams.DialogTitle", "设置中考起始日"), anchor);
    }
}
