using NekoUI.Controls;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Threading;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Mock;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Music;
using NekoUI.Services;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views.Widgets;

internal static partial class WidgetCards
{
    private static readonly string[] WeekdayKeys =
    {
        "Home.Weekday.Sun", "Home.Weekday.Mon", "Home.Weekday.Tue", "Home.Weekday.Wed",
        "Home.Weekday.Thu", "Home.Weekday.Fri", "Home.Weekday.Sat",
    };

    private static readonly string[] WeekdayFallbacks = { "周日", "周一", "周二", "周三", "周四", "周五", "周六" };

    private static string WeekdayName(DayOfWeek day) =>
        L.T(WeekdayKeys[(int)day], WeekdayFallbacks[(int)day]);

    public static Control Music()
    {
        var service = MusicService.Instance;

        var emptyHint = WidgetChrome.Empty(L.T("Home.Music.EmptyHint", "还没有在播放音乐，去音乐页挑一首吧"));

        var titleText = WidgetChrome.Text("—", WidgetChrome.BodySize, "NekoTextBrush", FontWeight.SemiBold);
        titleText.TextTrimming = TextTrimming.CharacterEllipsis;
        titleText.MaxLines = 1;

        var metaText = WidgetChrome.Muted("—");
        metaText.TextTrimming = TextTrimming.CharacterEllipsis;
        metaText.MaxLines = 1;

        var playIcon = WidgetChrome.Icon("IconPlay", 13, "NekoTextBrush");
        playIcon.HorizontalAlignment = HorizontalAlignment.Center;
        playIcon.VerticalAlignment = VerticalAlignment.Center;
        var playButton = new Button
        {
            Width = 30,
            Height = 30,
            Padding = new Thickness(0),
            Background = ThemeTokens.Brush("NekoAccentSoftBrush"),
            BorderThickness = new Thickness(0),
            CornerRadius = UiShapes.IconButton,
            Content = playIcon,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(playButton, L.T("Pages.Music.Play", "播放"));
        playButton.Click += (_, _) =>
        {
            if (service.HasTrack) service.Toggle();
            else Shell.Go("music");
        };

        var prevButton = WidgetChrome.IconButton("IconMediaPrevious",
            L.T("Pages.Music.Prev", "上一首"), () => service.Previous());
        var nextButton = WidgetChrome.IconButton("IconMediaNext",
            L.T("Pages.Music.Next", "下一首"), () => service.Next());

        var controls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children = { prevButton, playButton, nextButton },
        };

        var playingBody = WidgetChrome.Column(6, titleText, metaText, controls);
        var root = WidgetChrome.Column(0, emptyHint, playingBody);

        void Update()
        {
            MusicItem? item = service.Current;
            bool hasContent = item is not null || service.HasTrack;
            emptyHint.IsVisible = !hasContent;
            playingBody.IsVisible = hasContent;
            if (item is null) return;

            titleText.Text = item.Title;
            metaText.Text = string.IsNullOrWhiteSpace(item.Artist) ? item.FileInfo : item.Artist;
            bool playing = service.IsPlaying;
            ((IconParkIcon)playIcon).Kind = playing ? "IconPause" : "IconPlay";
            ToolTip.SetTip(playButton, playing
                ? L.T("Pages.Music.Pause", "暂停")
                : L.T("Pages.Music.Play", "播放"));
        }

        service.StateChanged += Update;
        WidgetChrome.OnDetach(root, () => service.StateChanged -= Update);
        Update();

        var musicAction = WidgetChrome.IconButton("IconFluentMusic", L.T("Home.Music.Page", "音乐页"), () => Shell.Go("music"));
        var musicContent = new StackPanel { Spacing = 6 };
        musicContent.Children.Add(root);
        musicContent.Children.Add(WidgetChrome.Line(WidgetChrome.Caption(L.T("Widgets.music.Title", "音乐控制")), musicAction));
        return WidgetChrome.Card(musicContent);
    }

    public static Control DailyLuck()
    {
        var now = DateTime.Now;
        var day = now.ToString("yyyy-MM-dd");
        var luck = ComputeFortune(day);

        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(new TextBlock
        {
            Text = $"{day} {WeekdayName(now.DayOfWeek)}",
            FontSize = WidgetChrome.BodySize,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
        });

        body.Children.Add(WidgetChrome.Row(6,
            WidgetChrome.Pill(L.T("Home.Luck.Good", "宜"), "NekoSuccessBrush", "NekoSuccessSoftBrush"),
            WidgetChrome.Text(luck.Good, WidgetChrome.BodySize, "NekoMutedBrush")));
        body.Children.Add(WidgetChrome.Row(6,
            WidgetChrome.Pill(L.T("Home.Luck.Bad", "忌"), "NekoDangerBrush", "NekoDangerSoftBrush"),
            WidgetChrome.Text(luck.Bad, WidgetChrome.BodySize, "NekoMutedBrush")));

        var dot = new Border
        {
            Width = 10,
            Height = 10,
            CornerRadius = UiShapes.Full,
            Background = ThemeTokens.FromHex(luck.ColorHex),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var colorLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        colorLine.Children.Add(dot);
        colorLine.Children.Add(WidgetChrome.Caption(luck.ColorName));
        body.Children.Add(WidgetChrome.Line(
            WidgetChrome.InlineIcon("IconFluentSparkle", L.T("Home.Luck.LuckyNumber", "幸运数字 {0}", luck.Number), "NekoDimBrush"),
            colorLine));

        body.Children.Insert(0, WidgetChrome.Pill(LuckLevelName(luck.Level)));
        return WidgetChrome.Card(body);
    }

    private static string LuckLevelName(string level) => level switch
    {
        "大吉" => L.T("Home.Luck.Level.Great", "大吉"),
        "中吉" => L.T("Home.Luck.Level.Good", "中吉"),
        "小吉" => L.T("Home.Luck.Level.Small", "小吉"),
        "末吉" => L.T("Home.Luck.Level.Late", "末吉"),
        "凶" => L.T("Home.Luck.Level.Bad", "凶"),
        "大凶" => L.T("Home.Luck.Level.Worst", "大凶"),
        _ => L.T("Home.Luck.Level.Normal", "吉"),
    };

    private sealed record Fortune(string Level, int Score, string Good, string Bad, string ColorName, string ColorHex, int Number);

    private static Fortune ComputeFortune(string day)
    {
        var seed = day.Aggregate(2166136261u, (current, ch) => (current ^ ch) * 16777619u);
        var rand = new Random(unchecked((int)seed));

        var levels = new (string Label, int Weight, int Min, int Max)[]
        {
            ("大吉", 12, 90, 100), ("中吉", 20, 75, 89), ("小吉", 20, 60, 74),
            ("吉", 24, 45, 59), ("末吉", 10, 30, 44), ("凶", 10, 12, 29), ("大凶", 4, 0, 11),
        };

        var total = levels.Sum(level => level.Weight);
        var ticket = rand.Next(total);
        var chosen = levels[0];
        foreach (var level in levels)
        {
            ticket -= level.Weight;
            if (ticket < 0)
            {
                chosen = level;
                break;
            }
        }

        var good = WidgetData.GoodAt[rand.Next(WidgetData.GoodAt.Count)];
        var bad = WidgetData.BadAt[rand.Next(WidgetData.BadAt.Count)];
        var color = WidgetData.LuckyColors[rand.Next(WidgetData.LuckyColors.Count)];

        return new Fortune(chosen.Label, rand.Next(chosen.Min, chosen.Max + 1), good, bad, color.Name, color.Hex, rand.Next(1, 100));
    }

    private static Avalonia.Media.Imaging.Bitmap? AssetBitmap(string assetUri)
    {
        try
        {
            return new Avalonia.Media.Imaging.Bitmap(Avalonia.Platform.AssetLoader.Open(new Uri(assetUri)));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>出处行：「—— 作者《作品》」，缺作者或作品时退化成只有其中一段。</summary>
    private static string HitokotoSource(HitokotoQuote quote)
    {
        string from = quote.From ?? string.Empty;
        string who = quote.FromWho ?? string.Empty;

        if (who.Length > 0 && from.Length > 0) return $"—— {who}《{from}》";
        if (from.Length > 0) return $"—— 《{from}》";
        if (who.Length > 0) return $"—— {who}";
        return string.Empty;
    }

    public static Control Hitokoto()
    {
        var quoteText = WidgetChrome.Text(string.Empty, WidgetChrome.BodySize + 1, "NekoTextBrush");
        quoteText.TextWrapping = TextWrapping.Wrap;

        var sourceText = WidgetChrome.Caption(string.Empty);
        sourceText.TextTrimming = TextTrimming.CharacterEllipsis;
        sourceText.MaxLines = 1;

        // 拉取失败时才出现：内容只来自接口，失败就直说，不拿内置句子顶。
        var offlineText = WidgetChrome.Caption(L.T("Home.Hitokoto.Offline", "一言接口连不上，点右上角重试"));
        offlineText.IsVisible = false;

        var body = new StackPanel { Spacing = 6, Children = { quoteText, sourceText, offlineText } };

        void Apply(HitokotoQuote quote)
        {
            quoteText.Text = L.T("Home.Hitokoto.Quote", "「{0}」", quote.Text);
            sourceText.Text = HitokotoSource(quote);
            sourceText.IsVisible = sourceText.Text.Length > 0;
            offlineText.IsVisible = false;
        }

        // 上次取到的一言（如果有）先垫底，卡片不会空白着等网络；没有内置兜底，取不到就是空的。
        if (HitokotoService.Last is { } cached) Apply(cached);

        // 切页会把卡片摘下再挂回：摘下时取消在途请求，挂回时换一个新的令牌并恢复响应。
        CancellationTokenSource cts = new();
        var detached = false;
        var started = false;

        async Task RefreshAsync()
        {
            HitokotoQuote? quote = await HitokotoService.FetchAsync(cts.Token).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                if (detached) return;

                if (quote is not null)
                {
                    Apply(quote);
                    return;
                }

                // 接口不可用：保留已经显示的内容（如果有），只把失败提示亮出来。
                offlineText.IsVisible = true;
            });
        }

        var refresh = WidgetChrome.IconButton("IconFluentArrowClockwise", L.T("Home.Hitokoto.Another", "换一条"),
            async button =>
            {
                button.IsEnabled = false;
                await RefreshAsync();
                if (!detached) button.IsEnabled = true;
            });

        body.Children.Add(WidgetChrome.Line(WidgetChrome.Caption(L.T("Home.Hitokoto.Title", "一言")), refresh));
        var card = WidgetChrome.Card(body);

        // 卡片真正上树后才发第一次请求；重新挂回树上（切页回来）不再重复请求。
        WidgetChrome.OnBecameVisible(card, () =>
        {
            detached = false;
            if (cts.IsCancellationRequested) cts = new CancellationTokenSource();

            // 只在第一次上树时发请求；切页回来直接用已取到的一言，不重复请求。
            if (started) return;
            started = true;
            _ = RefreshAsync();
        });

        WidgetChrome.OnDetach(card, () =>
        {
            detached = true;
            cts.Cancel();
        });

        return card;
    }

    public static Control Countdown()
    {
        var now = DateTime.Now;
        var targets = BuildCountdownTargets(now);
        var primary = targets.FirstOrDefault();

        var body = new StackPanel { Spacing = 6 };
        if (primary is not null)
        {
            body.Children.Add(WidgetChrome.Line(
                new TextBlock
                {
                    Text = primary.Name,
                    FontSize = WidgetChrome.BodySize + 1,
                    FontWeight = FontWeight.Bold,
                    Foreground = ThemeTokens.Brush("NekoTextBrush"),
                },
                WidgetChrome.Caption(L.T("Home.Countdown.DateLine", "{0} 月 {1} 日 · {2}",
                    primary.Date.Month, primary.Date.Day, WeekdayName(primary.Date.DayOfWeek)))));
        }

        foreach (var target in targets.Skip(1).Take(3))
        {
            body.Children.Add(WidgetChrome.Line(
                WidgetChrome.Muted(target.Name),
                WidgetChrome.Caption(DaysLabel(target.Days))));
        }

        if (targets.Count == 0)
        {
            body.Children.Add(WidgetChrome.Empty(L.T("Home.Countdown.None", "近期没有节假日")));
        }

        var value = primary is null
            ? (now.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday
                ? L.T("Home.Countdown.WeekendNow", "周末进行中")
                : L.T("Home.Countdown.NoTarget", "暂无目标"))
            : DaysLabel(primary.Days);
        body.Children.Insert(0, WidgetChrome.Text(value, 14, "NekoAccentBrush", FontWeight.SemiBold));
        return WidgetChrome.Card(body);
    }

    private sealed record CountdownTarget(string Name, DateTime Date, int Days);

    private static List<CountdownTarget> BuildCountdownTargets(DateTime now)
    {
        var today = now.Date;
        var targets = new List<CountdownTarget>();

        for (var year = now.Year; year <= now.Year + 1; year++)
        {
            foreach (var (month, day, name) in WidgetData.HolidayTable(year))
            {
                var date = new DateTime(year, month, day);
                var days = (int)Math.Round((date - today).TotalDays);
                if (days >= 0) targets.Add(new CountdownTarget(name, date, days));
            }
        }

        var saturday = today.AddDays(((int)DayOfWeek.Saturday - (int)today.DayOfWeek + 7) % 7);
        var saturdayDays = (int)(saturday - today).TotalDays;
        if (saturdayDays > 0) targets.Add(new CountdownTarget(L.T("Home.Countdown.Weekend", "周末"), saturday, saturdayDays));

        targets.Sort((left, right) => left.Days != right.Days ? left.Days.CompareTo(right.Days) : left.Date.CompareTo(right.Date));

        var seen = new HashSet<int>();
        var unique = new List<CountdownTarget>();
        foreach (var target in targets)
        {
            if (!seen.Add(target.Days)) continue;
            unique.Add(target);
            if (unique.Count >= 4) break;
        }

        return unique;
    }

    private static string DaysLabel(int days) => days switch
    {
        <= 0 => L.T("Home.Countdown.Today", "就是今天"),
        1 => L.T("Home.Countdown.Tomorrow", "明天"),
        _ => L.T("Home.Countdown.InDays", "{0} 天后", days),
    };

    public static Control Clock()
    {
        var timeText = WidgetChrome.Text(DateTime.Now.ToString("HH:mm:ss"), 26, "NekoTextBrush", FontWeight.Bold);
        var dateText = WidgetChrome.Caption(L.T("Home.Clock.Date", "{0} 月 {1} 日 {2}",
            DateTime.Now.Month, DateTime.Now.Day, WeekdayName(DateTime.Now.DayOfWeek)));

        var timer = AmbientTimers.Create(TimeSpan.FromSeconds(1));
        timer.Tick += (_, _) =>
        {
            var now = DateTime.Now;
            timeText.Text = now.ToString("HH:mm:ss");
            dateText.Text = L.T("Home.Clock.Date", "{0} 月 {1} 日 {2}", now.Month, now.Day, WeekdayName(now.DayOfWeek));
        };
        timer.Start();

        var body = new StackPanel { Spacing = 2, Children = { timeText, dateText } };
        var card = WidgetChrome.Card(body);
        WidgetChrome.OnDetach(card, () => timer.Stop());
        return card;
    }

    public static Control Calendar()
    {
        var offset = 0;
        var headerText = WidgetChrome.Text(string.Empty, WidgetChrome.ValueSize - 3, "NekoTextBrush", FontWeight.Bold);
        var grid = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,Auto,Auto,Auto"),
            ColumnDefinitions = new ColumnDefinitions("*,*,*,*,*,*,*"),
        };

        void Refresh()
        {
            var view = new DateTime(DateTime.Now.Year, DateTime.Now.Month, 1).AddMonths(offset);
            headerText.Text = L.T("Home.Calendar.MonthTitle", "{0} 年 {1} 月", view.Year, view.Month);

            grid.Children.Clear();
            for (var column = 0; column < 7; column++)
            {
                var label = new TextBlock
                {
                    Text = L.T(CalendarWeekdayKeys[column], CalendarWeekdayFallbacks[column]),
                    FontSize = WidgetChrome.CaptionSize - 0.5,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Foreground = ThemeTokens.Brush(column is 0 or 6 ? "NekoDangerBrush" : "NekoDimBrush"),
                };
                Grid.SetColumn(label, column);
                grid.Children.Add(label);
            }

            var first = view.AddDays(1 - view.Day);
            var start = first.AddDays(-(int)first.DayOfWeek);
            var today = DateTime.Today;

            for (var index = 0; index < 42; index++)
            {
                var date = start.AddDays(index);
                var isToday = date == today;
                var inMonth = date.Month == view.Month;
                var holiday = WidgetData.HolidayTable(date.Year).Any(item => item.Month == date.Month && item.Day == date.Day);
                var isWeekend = date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
                var isChristmas = inMonth && date is { Month: 12, Day: 25 };

                Control dayContent = new TextBlock
                {
                    Text = date.Day.ToString(),
                    FontSize = WidgetChrome.CaptionSize,
                    FontWeight = isToday ? FontWeight.Bold : FontWeight.Normal,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = ThemeTokens.Brush(
                        isToday ? "NekoAccentOnBrush"
                        : !inMonth ? "NekoDimBrush"
                        : holiday || isWeekend ? "NekoDangerBrush"
                        : "NekoTextBrush"),
                };
                if (isChristmas)
                {
                    var label = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        VerticalAlignment = VerticalAlignment.Center,
                        Spacing = 1,
                    };
                    label.Children.Add(dayContent);
                    label.Children.Add(new SnowGlobeIcon
                    {
                        Width = 13,
                        Height = 13,
                        IsHitTestVisible = false,
                    });
                    dayContent = label;
                }

                var cell = new Border
                {
                    Width = isChristmas ? 28 : 22,
                    Height = 20,
                    CornerRadius = UiShapes.IconContainer,
                    Background = isToday ? ThemeTokens.Brush("NekoAccentBrush") : Brushes.Transparent,
                    Child = dayContent,
                    HorizontalAlignment = HorizontalAlignment.Center,
                };

                if (isChristmas)
                    cell.PointerPressed += OnCalendarChristmasPressed;

                Grid.SetRow(cell, 1 + index / 7);
                Grid.SetColumn(cell, index % 7);
                grid.Children.Add(cell);
            }
        }

        Refresh();

        var nav = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        nav.Children.Add(WidgetChrome.IconButton("IconFluentArrowCounterclockwise", L.T("Home.Calendar.PrevMonth", "上个月"), () =>
        {
            offset--;
            Refresh();
        }));
        nav.Children.Add(WidgetChrome.IconButton("IconFluentArrowClockwise", L.T("Home.Calendar.NextMonth", "下个月"), () =>
        {
            offset++;
            Refresh();
        }));
        nav.Children.Add(WidgetChrome.IconButton("IconFluentTarget", L.T("Home.Calendar.Today", "回到今天"), () =>
        {
            offset = 0;
            Refresh();
        }));

        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(WidgetChrome.Line(headerText, nav));
        content.Children.Add(grid);

        return WidgetChrome.Card(content);
    }

    private static void OnCalendarChristmasPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border cell || !e.GetCurrentPoint(cell).Properties.IsLeftButtonPressed) return;
        Shell.RequestChristmasCard();
        e.Handled = true;
    }

    private static readonly string[] CalendarWeekdayKeys =
    {
        "Home.Calendar.WeekdaySun", "Home.Calendar.WeekdayMon", "Home.Calendar.WeekdayTue",
        "Home.Calendar.WeekdayWed", "Home.Calendar.WeekdayThu", "Home.Calendar.WeekdayFri",
        "Home.Calendar.WeekdaySat",
    };

    private static readonly string[] CalendarWeekdayFallbacks = { "日", "一", "二", "三", "四", "五", "六" };

    public static Control Screenshots()
    {
        var shots = new List<WidgetBackend.ScreenshotInfo>();
        var busy = false;

        var thumbHost = new Grid
        {
            RowDefinitions = new RowDefinitions("*,*"),
            ColumnDefinitions = new ColumnDefinitions("*,*,*"),
            ColumnSpacing = 6,
            RowSpacing = 6,
            IsVisible = false,
        };

        var empty = WidgetChrome.Empty(
            L.T("Home.Screenshots.EmptyHint", "在游戏里按 F2 截图后，最近的照片会出现在这里"));
        empty.IsVisible = false;

        var body = new Grid();
        body.Children.Add(thumbHost);
        body.Children.Add(empty);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var content = new StackPanel { Spacing = 6 };
        content.Children.Add(body);
        var (card, valueText) = WidgetChrome.CardWithValue(
            L.T("Home.Screenshots.Loading", "扫描中…"),
            actions,
            content);
        content.Children.Add(WidgetChrome.Line(valueText, actions));

        actions.Children.Add(WidgetChrome.IconButton("IconFluentArrowClockwise",
            L.T("Home.Screenshots.Refresh", "重新扫描截图"), () => Refresh()));

        async void Refresh()
        {
            if (busy) return;
            busy = true;

            try
            {
                var items = await WidgetBackend.LoadAllScreenshotsAsync();
                shots.Clear();
                shots.AddRange(items);
                Render();
            }
            catch
            {
                valueText.Text = L.T("Home.Screenshots.Count", "{0} 张截图", 0);
                thumbHost.IsVisible = false;
                empty.IsVisible = true;
            }
            finally
            {
                busy = false;
            }
        }

        void Render()
        {
            thumbHost.Children.Clear();
            valueText.Text = L.T("Home.Screenshots.Count", "{0} 张截图", shots.Count);

            bool any = shots.Count > 0;
            thumbHost.IsVisible = any;
            empty.IsVisible = !any;
            if (!any) return;

            var recent = shots.Take(6).ToList();
            for (int i = 0; i < recent.Count; i++)
            {
                int captured = i;
                var tile = ScreenshotViewer.Tile(recent[i], () => ScreenshotViewer.Show(shots, captured), 320);
                Grid.SetRow(tile, i / 3);
                Grid.SetColumn(tile, i % 3);
                thumbHost.Children.Add(tile);
            }
        }

        WidgetChrome.OnBecameVisible(card, () => { if (shots.Count == 0) Refresh(); });
        Refresh();
        return card;
    }

    public static Control Pomodoro()
    {
        TimeSpan FocusDuration() => TimeSpan.FromMinutes(25);
        TimeSpan BreakDuration() => TimeSpan.FromMinutes(5);

        var isBreak = false;
        var running = false;
        var hasStarted = false;
        var remaining = FocusDuration();
        var endsAt = DateTimeOffset.UtcNow;

        TimeSpan CurrentDuration() => isBreak ? BreakDuration() : FocusDuration();

        var phasePill = WidgetChrome.Pill(string.Empty);
        var phasePillText = (TextBlock)phasePill.Child!;
        var stateText = WidgetChrome.Caption(string.Empty);
        stateText.TextAlignment = TextAlignment.Right;
        var progress = WidgetChrome.Bar(0);

        var toggleIcon = WidgetChrome.Icon("IconPlay", 13, "NekoTextBrush");
        toggleIcon.HorizontalAlignment = HorizontalAlignment.Center;
        toggleIcon.VerticalAlignment = VerticalAlignment.Center;
        var toggleButton = new Button
        {
            Width = 32,
            Height = 32,
            Padding = new Thickness(0),
            Background = ThemeTokens.Brush("NekoAccentSoftBrush"),
            BorderThickness = new Thickness(0),
            CornerRadius = UiShapes.IconButton,
            Content = toggleIcon,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };

        var controls = WidgetChrome.Row(8, toggleButton);
        controls.HorizontalAlignment = HorizontalAlignment.Center;

        var body = WidgetChrome.Column(8,
            WidgetChrome.Line(phasePill, stateText),
            progress,
            controls,
            WidgetChrome.Caption(L.T("Home.Pomodoro.DurationHint", "25 分钟专注 · 5 分钟休息")));

        var (card, valueText) = WidgetChrome.CardWithValue("25:00", null, body, true);
        valueText.FontFamily = ThemeTokens.MonoFont;
        valueText.FontSize = 24;
        valueText.Foreground = ThemeTokens.Brush("NekoTextBrush");
        body.Children.Insert(0, valueText);

        void Render()
        {
            var totalSeconds = Math.Max(0, (int)Math.Ceiling(remaining.TotalSeconds));
            valueText.Text = $"{totalSeconds / 60:00}:{totalSeconds % 60:00}";

            phasePillText.Text = isBreak
                ? L.T("Home.Pomodoro.Break", "休息")
                : L.T("Home.Pomodoro.Focus", "专注");
            phasePill.Background = ThemeTokens.Brush(isBreak ? "NekoSuccessSoftBrush" : "NekoAccentSoftBrush");
            phasePillText.Foreground = ThemeTokens.Brush(isBreak ? "NekoSuccessBrush" : "NekoAccentBrush");

            stateText.Text = running
                ? L.T("Home.Pomodoro.Running", "计时中")
                : hasStarted
                    ? L.T("Home.Pomodoro.Paused", "已暂停")
                    : L.T("Home.Pomodoro.Ready", "准备好了");

            ((IconParkIcon)toggleIcon).Kind = running ? "IconPause" : "IconPlay";
            ToolTip.SetTip(toggleButton, running
                ? L.T("Home.Pomodoro.PauseTip", "暂停番茄钟")
                : L.T("Home.Pomodoro.StartTip", "开始 / 继续番茄钟"));

            var durationSeconds = Math.Max(1, CurrentDuration().TotalSeconds);
            SetBar(progress, (durationSeconds - remaining.TotalSeconds) / durationSeconds * 100);
        }

        void AdvancePhase(bool notify)
        {
            isBreak = !isBreak;
            remaining = CurrentDuration();
            hasStarted = running;
            if (running) endsAt = DateTimeOffset.UtcNow + remaining;

            if (notify)
            {
                Shell.Toast(isBreak
                    ? L.T("Home.Pomodoro.FocusCompleted", "专注完成，休息 5 分钟吧")
                    : L.T("Home.Pomodoro.BreakCompleted", "休息结束，开始下一轮专注"));
            }

            Render();
        }

        void Toggle()
        {
            if (running)
            {
                remaining = endsAt - DateTimeOffset.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    AdvancePhase(true);
                    return;
                }

                running = false;
            }
            else
            {
                if (remaining <= TimeSpan.Zero) remaining = CurrentDuration();
                endsAt = DateTimeOffset.UtcNow + remaining;
                running = true;
                hasStarted = true;
            }

            Render();
        }

        toggleButton.Click += (_, _) => Toggle();
        controls.Children.Add(WidgetChrome.IconButton("IconFluentArrowClockwise",
            L.T("Home.Pomodoro.ResetTip", "重置当前阶段"), () =>
            {
                running = false;
                hasStarted = false;
                remaining = CurrentDuration();
                Render();
            }));
        controls.Children.Add(WidgetChrome.IconButton("IconMediaNext",
            L.T("Home.Pomodoro.SkipTip", "跳到下一阶段"), () => AdvancePhase(false)));

        var timer = AmbientTimers.Create(TimeSpan.FromMilliseconds(250));
        timer.Tick += (_, _) =>
        {
            if (!running) return;
            remaining = endsAt - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) AdvancePhase(true);
            else Render();
        };
        timer.Start();
        WidgetChrome.OnDetach(card, timer.Stop);

        Render();
        return card;
    }

    public static Control DailySeed()
    {
        var currentDay = string.Empty;
        var seed = string.Empty;
        Border? card = null;
        TextBlock? valueText = null;
        var dateText = WidgetChrome.Caption(string.Empty);

        void Refresh()
        {
            var today = DateTime.Today;
            var day = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (day == currentDay) return;

            currentDay = day;
            seed = ComputeDailySeed(today).ToString(CultureInfo.InvariantCulture);
            valueText!.Text = seed;
            dateText.Text = L.T("Home.DailySeed.Date", "本地日期 · {0:yyyy-MM-dd}", today);
        }

        async void CopySeed()
        {
            Refresh();
            try
            {
                var clipboard = TopLevel.GetTopLevel(card)?.Clipboard;
                if (clipboard is null)
                {
                    Shell.Toast(L.T("Home.DailySeed.NoClipboard", "剪贴板不可用"));
                    return;
                }

                await clipboard.SetTextAsync(seed);
                Shell.Toast(L.T("Home.DailySeed.Copied", "已复制今日种子：{0}", seed));
            }
            catch
            {
                Shell.Toast(L.T("Home.DailySeed.CopyFailed", "复制种子失败，请重试"));
            }
        }

        var copyAction = WidgetChrome.IconButton("IconFluentDocument",
            L.T("Home.DailySeed.Copy", "复制种子"), CopySeed);
        var body = WidgetChrome.Column(8,
            dateText,
            WidgetChrome.LinkButton(L.T("Home.DailySeed.Copy", "复制种子"), CopySeed, "IconFluentDocument"));

        (card, valueText) = WidgetChrome.CardWithValue(string.Empty, copyAction, body);
        valueText.FontFamily = ThemeTokens.MonoFont;
        valueText.FontSize = 13;
        valueText.Foreground = ThemeTokens.Brush("NekoTextBrush");
        body.Children.Insert(1, valueText);

        var timer = AmbientTimers.Create(TimeSpan.FromMinutes(1));
        timer.Tick += (_, _) =>
        {
            if (card.IsEffectivelyVisible) Refresh();
        };
        timer.Start();
        WidgetChrome.OnBecameVisible(card, Refresh);
        WidgetChrome.OnDetach(card, timer.Stop);

        Refresh();
        return card;
    }

    private static long ComputeDailySeed(DateTime date)
    {
        var key = "Mofumofu:" + date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        unchecked
        {
            ulong hash = 14695981039346656037UL;
            foreach (var ch in key)
            {
                hash ^= ch;
                hash *= 1099511628211UL;
            }

            return (long)hash;
        }
    }
}
