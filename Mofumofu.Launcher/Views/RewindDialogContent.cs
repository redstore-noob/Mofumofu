using Mofumofu.Launcher.Controls;
using NekoUI.Controls;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using MofuCore.Tools;
using Mofumofu.Launcher.Mock;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using NekoUI.Services;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

public static class RewindDialogContent
{
    /// <summary>
    /// 一条快照在时间轴上的展示数据。
    /// 正式路径由 <see cref="RewindSystem"/> 的真实快照转换而来；
    /// 调试页的 UI 演示可以直接塞几条假数据，不必真去建快照。
    /// </summary>
    public sealed record SnapshotEntry(
        string Id,
        DateTime CreatedAt,
        string Label,
        string ReasonLabel,
        string ReasonColor,
        string Size,
        string Color,
        bool IsSafetySnapshot,
        bool IsReal);

    private const double EmptyStateHeight = 132;
    /// <summary>时间轴左右留白：半个最大卡片宽，保证滚动时首尾卡片不被切。</summary>
    private const double CardEdgePadding = 76;
    private const double CardAreaHeight = 120;
    /// <summary>快照卡片高度：固定值，保证时间轴上每张卡片一样高。</summary>
    private const double CardHeight = 76;
    private const double AxisRowHeight = 48;
    private const double TimelineHeight = CardAreaHeight * 2 + AxisRowHeight;
    private const double AxisCenterY = CardAreaHeight + AxisRowHeight / 2.0;
    private const double DayMarkerWidth = 68;
    // 槽位宽度：收窄后一屏能放下更多快照，横向滚动条尽量不出现。
    // 出现滚动条本身不是问题，问题是滚动后左边缘会露出半张卡片。
    private const double MinimumSlotWidth = 148;
    private const double MaximumSlotWidth = 220;
    private const double MinimumCardWidth = 128;

    private static readonly int[] IntervalMinutes = [1, 5, 15, 30];

    private static readonly (string Color, string Key, string Fallback)[] ColorChoices =
    [
        ("", "Rewind.Color.None", "无标记"),
        ("primary", "Rewind.Color.Primary", "主题色"),
        ("warning", "Rewind.Color.Warning", "琥珀"),
        ("success", "Rewind.Color.Success", "绿色"),
        ("danger", "Rewind.Color.Danger", "红色"),
    ];

    private static IBrush TextBrush => ThemeTokens.Brush("NekoTextBrush");
    private static IBrush MutedBrush => ThemeTokens.Brush("NekoMutedBrush");
    private static IBrush DimBrush => ThemeTokens.Brush("NekoDimBrush");
    private static IBrush BorderBrush => ThemeTokens.Brush("NekoBorderBrush");
    private static IBrush AccentBrush => ThemeTokens.Brush("NekoAccentBrush");
    private static IBrush AccentSoftBrush => ThemeTokens.Brush("NekoAccentSoftBrush");
    private static IBrush FieldSoftBrush => ThemeTokens.Brush("NekoFieldSoftBrush");
    private static IBrush DangerBrush => ThemeTokens.Brush("NekoDangerBrush");
    private static IBrush WarningBrush => ThemeTokens.Brush("NekoWarningBrush");
    private static IBrush WarningSoftBrush => ThemeTokens.Brush("NekoWarningSoftBrush");
    private static IBrush SuccessBrush => ThemeTokens.Brush("NekoSuccessBrush");
    private static IBrush SuccessSoftBrush => ThemeTokens.Brush("NekoSuccessSoftBrush");
    private static IBrush InfoBrush => ThemeTokens.Brush("NekoInfoBrush");
    private static IBrush InfoSoftBrush => ThemeTokens.Brush("NekoInfoSoftBrush");

    private static IBrush DotBrush(string color)
    {
        if (color.StartsWith('#') && Color.TryParse(color, out var custom))
        {
            return new SolidColorBrush(ThemeManager.IsLight ? custom : LiftForDark(custom));
        }

        return color switch
        {
            "warning" => WarningBrush,
            "success" => SuccessBrush,
            "danger" => DangerBrush,
            "primary" => AccentBrush,
            "secondary" => MutedBrush,
            _ => DimBrush,
        };
    }

    private static Color LiftForDark(Color color)
    {
        double Luma(Color value) => value.R * 0.299 + value.G * 0.587 + value.B * 0.114;

        var result = color;
        for (int step = 0; step < 8 && Luma(result) < 110; step++)
        {
            result = ThemeTokens.Blend(result, Colors.White, 0.14);
        }

        return result;
    }

    private static (IBrush Background, IBrush Foreground) ReasonColors(string reasonColor) => reasonColor switch
    {
        "warning" => (WarningSoftBrush, WarningBrush),
        "success" => (SuccessSoftBrush, SuccessBrush),
        "info" => (InfoSoftBrush, InfoBrush),
        _ => (AccentSoftBrush, AccentBrush),
    };

    /// <summary>
    /// 构建 Rewind 弹窗内容。
    /// </summary>
    /// <param name="targetName">目标实例 / 存档名。</param>
    /// <param name="onRestored">回滚成功后的回调。</param>
    /// <param name="explicitDirectory">显式指定目标目录。</param>
    /// <param name="explicitKind">显式指定目标类型。</param>
    /// <param name="demoEntries">
    /// 调试页 UI 演示专用：直接指定要展示的快照列表。
    /// 传了它就不去读真实快照，界面上的路径、份数、占用也都按演示数据走。
    /// 正式入口不要传这个参数。
    /// </param>
    public static Control Build(
        string targetName,
        Action? onRestored = null,
        string? explicitDirectory = null,
        RewindKind? explicitKind = null,
        IReadOnlyList<SnapshotEntry>? demoEntries = null)
    {
        targetName = string.IsNullOrWhiteSpace(targetName) ? L.T("Rewind.Target.Default", "当前实例") : targetName.Trim();
        (string Directory, RewindKind Kind)? target =
            !string.IsNullOrWhiteSpace(explicitDirectory) && Directory.Exists(explicitDirectory)
                ? (explicitDirectory, explicitKind ?? RewindKind.Save)
                : FindTargetDirectory(targetName);
        bool isReal = target is not null;

        bool demo = demoEntries is not null;
        List<SnapshotEntry> entries = demoEntries is not null ? [.. demoEntries] : [];
        string? selectedId = entries.Count > 0 ? entries[^1].Id : null;
        string hintText = target is null
            ? (string.IsNullOrWhiteSpace(SafeGameDirectory())
                ? L.T("Rewind.Mock.NoGameDirectory", "未找到游戏目录")
                : L.T("Rewind.Mock.NoInstanceDirectory", "未找到 {0} 的游戏目录", targetName))
            : string.Empty;
        string statusText = demo
            ? L.T("Rewind.Demo.Path", "C:/Users/demo/AppData/.minecraft/saves/{0}", targetName)
            : isReal ? target!.Value.Directory : hintText;

        RewindScheduler? scheduler = null;
        bool initializingAuto = true;
        bool scrollToLatestPending = true;
        // 只有「首次进入 / 新建 / 删除 / 改色」需要入场动画；切换选中不该让整条时间轴重新闪
        bool animatePending = true;

        var timeline = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Height = TimelineHeight,
            Spacing = 0,
            VerticalAlignment = VerticalAlignment.Center,
            // 左右留白：时间轴滚到最右时，最左边那张卡片会被视口边界切掉一半。
            // 留白挂在内容上（而不是 ScrollViewer.Padding），
            // ScrollViewer 加 Padding 会把被裁剪的卡片画到错误的位置。
            Margin = new Thickness(CardEdgePadding, 0, CardEdgePadding, 0),
        };

        var timelineScroll = new ScrollViewer
        {
            // 高度交给外层 Grid 的星号行决定：窗口矮时时间轴自己收缩，
            // 弹窗底部不会被裁掉。上下滚动交给内部处理。
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            VerticalContentAlignment = VerticalAlignment.Center,
            // 必须显式裁剪：滚出视口的卡片会继续画到卡片底板上，
            // 表现为弹窗左侧多出一块无内容的白色方块（看着像界面坏掉）。
            ClipToBounds = true,
            // 左边缘渐隐：横向滚动时左边界总会切到上一张卡片，
            // 硬切会留下一块突兀的半截卡片，渐隐后看起来就是"内容还没到"。
            OpacityMask = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Colors.Transparent, 0),
                    new GradientStop(Colors.White, 0.05),
                    new GradientStop(Colors.White, 1),
                },
            },
            Content = timeline,
            Margin = new Thickness(0, 4, 0, 0),
        };

        // 路径可能很长（C:\Users\...\saves\世界名），整行展示会把卡片撑破，
        // 必须限宽 + 省略号，完整路径放进 ToolTip。
        var status = new TextBlock
        {
            Text = statusText,
            FontSize = 10.5,
            Foreground = isReal ? DimBrush : WarningBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        ToolTip.SetTip(status, statusText);

        // 统计信息单独一行：以前是「路径 · 共 N 份 · 占用 X」拼在一起，
        // 路径一长就把统计挤到屏幕外，也没法单独截断。
        var statusTooltip = new TextBlock
        {
            Text = demo
                ? L.T("Rewind.Demo.Count", "共 {0} 份快照 · 占用 {1}", entries.Count, "演示数据")
                : string.Empty,
            FontSize = 10.5,
            Foreground = DimBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        var noteInput = new TextBox
        {
            PlaceholderText = L.T("Rewind.Note.Placeholder", "快照备注（可选）"),
            Height = 32,
            MinWidth = 220,
            Background = FieldSoftBrush,
            BorderBrush = BorderBrush,
            CornerRadius = UiShapes.TextField,
            FontSize = 12,
        };

        void ScrollToLatest()
        {
            void Apply()
            {
                // 视口还没量出来时（内容被嵌进别的滚动容器、或尚未布局）不能写 Offset：
                // 视口宽度为 0 时算出的偏移是脏值，写进去会让 Avalonia 的滚动条
                // 在原生层崩掉。这个内容也会被调试页内嵌预览，所以这里必须挡住。
                double viewport = timelineScroll.Viewport.Width;
                if (viewport <= 0)
                {
                    return;
                }

                // 滚到"最新一张卡片完整可见"的位置，而不是一路滚到最右。
                // 滚到最右时，左侧总会露出半张被切掉的卡片（只剩空白底板，很难看）。
                double maximum = Math.Max(0, timelineScroll.Extent.Width - viewport);
                double latestRight = timeline.Children.Count > 0
                    ? timeline.Children[^1].Bounds.X + timeline.Children[^1].Bounds.Width
                    : maximum;
                // timeline 自身带左右留白（Margin），卡片坐标不含这段留白，
                // 所以要把留白加回去，算出来的才是真实的内容右边缘。
                double target = Math.Clamp(
                    latestRight + CardEdgePadding * 2 - viewport,
                    0,
                    maximum);
                timelineScroll.Offset = new Vector(target, 0);
            }

            Dispatcher.UIThread.Post(Apply, DispatcherPriority.Loaded);
            Dispatcher.UIThread.Post(Apply, DispatcherPriority.Background);
            Dispatcher.UIThread.Post(Apply, DispatcherPriority.Render);
        }

        void Render()
        {
            timeline.Children.Clear();
            if (entries.Count == 0)
            {
                // 空态：空态不该占掉整条时间轴的高度（旧版用 Margin=130 把文字顶到
                // 三百多像素的空白中间，看起来像界面坏掉了）。改成一块紧凑的居中提示。
                // 注意时间轴容器本身也要收起高度，否则 288px 的固定高度会把内容顶出可视区。
                timeline.Height = EmptyStateHeight;
                timeline.HorizontalAlignment = HorizontalAlignment.Center;
                timeline.VerticalAlignment = VerticalAlignment.Center;
                timelineScroll.HorizontalContentAlignment = HorizontalAlignment.Center;
                timelineScroll.VerticalContentAlignment = VerticalAlignment.Center;
                timeline.Children.Add(new StackPanel
                {
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Spacing = 6,
                    Children =
                    {
                        new IconParkIcon
                        {
                            Kind = "IconClock",
                            Width = 20,
                            Height = 20,
                            Opacity = 0.5,
                        },
                        new TextBlock
                        {
                            Text = L.T("Rewind.Empty", "暂无快照"),
                            Foreground = MutedBrush,
                            FontSize = 12.5,
                            HorizontalAlignment = HorizontalAlignment.Center,
                        },
                        new TextBlock
                        {
                            Text = L.T("Home.Rewind.EmptyHint", "在实例页的 Rewind 弹窗里新建快照"),
                            Foreground = DimBrush,
                            FontSize = 11,
                            HorizontalAlignment = HorizontalAlignment.Center,
                        },
                    },
                });
                return;
            }

            timeline.Height = TimelineHeight;
            timeline.VerticalAlignment = VerticalAlignment.Center;
            timelineScroll.VerticalContentAlignment = VerticalAlignment.Center;

            bool single = entries.Count == 1;
            timeline.HorizontalAlignment = single ? HorizontalAlignment.Center : HorizontalAlignment.Left;
            timelineScroll.HorizontalContentAlignment = single ? HorizontalAlignment.Center : HorizontalAlignment.Left;

            Dictionary<DateTime, int> dayCounts = new();
            foreach (SnapshotEntry entry in entries)
            {
                dayCounts[entry.CreatedAt.Date] = dayCounts.TryGetValue(entry.CreatedAt.Date, out int count) ? count + 1 : 1;
            }

            DateTime? previousDate = null;
            DateTime previousTime = entries[0].CreatedAt;
            for (int index = 0; index < entries.Count; index++)
            {
                SnapshotEntry entry = entries[index];
                bool newDay = previousDate is null || previousDate.Value.Date != entry.CreatedAt.Date;
                if (newDay)
                {
                    timeline.Children.Add(BuildDayMarker(entry.CreatedAt, dayCounts[entry.CreatedAt.Date]));
                    previousTime = entry.CreatedAt;
                }

                double slotWidth = index == 0 ? MinimumSlotWidth : SlotWidth(previousTime, entry.CreatedAt);
                bool isLatest = index == entries.Count - 1;
                timeline.Children.Add(BuildSlot(entry, slotWidth, isTop: index % 2 == 0, isLatest, entry.Id == selectedId));

                previousTime = entry.CreatedAt;
                previousDate = entry.CreatedAt;
            }

            if (scrollToLatestPending)
            {
                scrollToLatestPending = false;
                ScrollToLatest();
            }

            if (animatePending)
            {
                animatePending = false;
                UiAnimations.Stagger(timeline.Children, step: 26, milliseconds: 220, offsetY: 10);
            }
        }

        void SelectEntry(SnapshotEntry entry)
        {
            selectedId = entry.Id;
            Render();
        }

        async Task ReloadAsync()
        {
            // 演示模式不碰真实快照
            if (demo)
            {
                return;
            }

            if (target is null)
            {
                Dispatcher.UIThread.Post(Render);
                return;
            }

            try
            {
                RewindTimeline snapshotTimeline = await RewindSystem.GetTimelineAsync(target.Value.Directory);
                Dispatcher.UIThread.Post(() =>
                {
                    entries = ToEntries(snapshotTimeline);
                    if (selectedId is null || entries.All(entry => entry.Id != selectedId))
                    {
                        selectedId = entries.Count > 0 ? entries[^1].Id : null;
                    }

                    status.Text = target.Value.Directory;
                    statusTooltip.Text = L.T(
                        "Rewind.Status.Count",
                        "共 {0} 份快照 · 占用 {1}",
                        snapshotTimeline.SnapshotCount,
                        MemoryRead.FormatBytes(snapshotTimeline.TotalSize));
                    Render();
                    ScrollToLatest();
                });
            }
            catch (Exception ex)
            {
                Dispatcher.UIThread.Post(() => Shell.Toast(L.T("Rewind.Error.Load", "读取快照失败：{0}", ex.Message)));
            }
        }

        async Task CreateSnapshotAsync()
        {
            string label = (noteInput.Text ?? string.Empty).Trim();
            try
            {
                // 演示模式：直接往时间轴追加一条假快照，不碰磁盘
                if (demo)
                {
                    entries.Add(new SnapshotEntry(
                        $"demo-{entries.Count + 1}",
                        DateTime.Now,
                        label.Length > 0 ? label : L.T("Rewind.Demo.Label", "演示快照"),
                        L.T("Rewind.Reason.Manual", "手动"),
                        "primary",
                        "1.2 MB",
                        string.Empty,
                        IsSafetySnapshot: false,
                        IsReal: false));
                    selectedId = entries[^1].Id;
                    noteInput.Text = string.Empty;
                    animatePending = true;
                    scrollToLatestPending = true;
                    Render();
                    ScrollToLatest();
                    Shell.Toast(L.T("Rewind.Demo.Created", "演示：已追加一条快照"));
                    return;
                }

                if (target is null)
                {
                    Shell.Toast(hintText);
                    return;
                }

                await RewindSystem.CreateSnapshotAsync(
                    target.Value.Directory,
                    target.Value.Kind,
                    label.Length > 0 ? label : null);
                noteInput.Text = string.Empty;
                selectedId = null;
                animatePending = true;
                await ReloadAsync();
                Shell.Toast(L.T("Rewind.Toast.Created", "快照已创建"));
            }
            catch (Exception ex)
            {
                Shell.Toast(L.T("Rewind.Error.Create", "创建快照失败：{0}", ex.Message));
            }
        }

        async Task RollbackAsync(SnapshotEntry entry)
        {
            try
            {
                if (!entry.IsReal || target is null)
                {
                    Shell.Toast(L.T("Rewind.Toast.RolledBackMock", "已回滚到 {0} 的快照", entry.CreatedAt.ToString("HH:mm")));
                    onRestored?.Invoke();
                    return;
                }

                RewindRollbackResult result = await RewindSystem.RollbackAsync(
                    target.Value.Directory, entry.Id, target.Value.Kind);
                selectedId = null;
                await ReloadAsync();
                onRestored?.Invoke();
                Shell.Toast(L.T("Rewind.Toast.RolledBack", "已回滚到 {0} 的快照（已自动创建安全快照 {1}）", entry.CreatedAt.ToString("HH:mm"), result.SafetySnapshot.Id));
            }
            catch (Exception ex)
            {
                Shell.Toast(L.T("Rewind.Error.Rollback", "回滚失败：{0}", ex.Message));
            }
        }

        async Task DeleteSnapshotAsync(SnapshotEntry entry)
        {
            try
            {
                if (!entry.IsReal || target is null)
                {
                    entries = entries.Where(item => !string.Equals(item.Id, entry.Id, StringComparison.Ordinal)).ToList();
                    if (string.Equals(selectedId, entry.Id, StringComparison.Ordinal))
                    {
                        selectedId = entries.Count > 0 ? entries[^1].Id : null;
                    }

                    animatePending = true;
                    Render();
                    Shell.Toast(L.T("Rewind.Toast.DeletedMock", "快照已删除"));
                    return;
                }

                await RewindSystem.DeleteSnapshotAsync(target.Value.Directory, entry.Id);
                if (string.Equals(selectedId, entry.Id, StringComparison.Ordinal))
                {
                    selectedId = null;
                }

                animatePending = true;
                await ReloadAsync();
                Shell.Toast(L.T("Rewind.Toast.Deleted", "快照已删除"));
            }
            catch (Exception ex)
            {
                Shell.Toast(L.T("Rewind.Error.Delete", "删除快照失败：{0}", ex.Message));
            }
        }

        async Task SetColorAsync(SnapshotEntry entry, string color)
        {
            try
            {
                if (!entry.IsReal || target is null)
                {
                    string normalized = NormalizeColor(color);
                    entries = entries
                        .Select(item => string.Equals(item.Id, entry.Id, StringComparison.Ordinal) ? item with { Color = normalized } : item)
                        .ToList();
                    Render();
                    Shell.Toast(L.T("Rewind.Toast.ColorUpdatedMock", "已更新标记颜色"));
                    return;
                }

                await RewindSystem.SetSnapshotColorAsync(target.Value.Directory, entry.Id, color);
                await ReloadAsync();
                Shell.Toast(string.IsNullOrEmpty(color)
                    ? L.T("Rewind.Toast.ColorCleared", "已清除标记颜色")
                    : L.T("Rewind.Toast.ColorUpdated", "已更新标记颜色"));
            }
            catch (Exception ex)
            {
                Shell.Toast(L.T("Rewind.Error.Color", "标记颜色失败：{0}", ex.Message));
            }
        }

        void BindConfirm(Button button, object? idleContent, object confirmContent, string hint, Func<Task> action)
        {
            bool armed = false;
            int generation = 0;

            button.Click += async (_, _) =>
            {
                if (!armed)
                {
                    armed = true;
                    int currentGeneration = ++generation;
                    button.Content = confirmContent;
                    Shell.Toast(hint);
                    _ = Task.Delay(5000).ContinueWith(_ => Dispatcher.UIThread.Post(() =>
                    {
                        if (armed && generation == currentGeneration)
                        {
                            armed = false;
                            button.Content = idleContent;
                        }
                    }));
                    return;
                }

                armed = false;
                generation++;
                button.Content = idleContent;
                button.IsEnabled = false;
                try
                {
                    await action();
                }
                catch (Exception ex)
                {
                    Shell.Toast(L.T("Rewind.Error.Action", "操作失败：{0}", ex.Message));
                }
                finally
                {
                    button.IsEnabled = true;
                }
            };
        }

        MenuFlyout BuildColorFlyout(SnapshotEntry entry)
        {
            MenuFlyout flyout = new();

            MenuItem BuildItem(string value, string label, IBrush swatch, bool hollow = false)
            {
                var dot = new Border
                {
                    Width = 11,
                    Height = 11,
                    CornerRadius = UiShapes.Full,
                    Background = hollow ? Brushes.Transparent : swatch,
                    BorderBrush = swatch,
                    BorderThickness = new Thickness(hollow ? 1.4 : 0),
                    VerticalAlignment = VerticalAlignment.Center,
                };

                var item = new MenuItem
                {
                    Header = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 9,
                        Children =
                        {
                            dot,
                            new TextBlock
                            {
                                Text = label,
                                FontSize = 12,
                                VerticalAlignment = VerticalAlignment.Center,
                            },
                        },
                    },
                    ToggleType = MenuItemToggleType.Radio,
                    GroupName = "rewind-mark-color",
                    IsChecked = string.Equals(entry.Color ?? string.Empty, value, StringComparison.OrdinalIgnoreCase),
                };
                item.Click += (_, _) => _ = SetColorAsync(entry, value);
                return item;
            }

            flyout.Items.Add(BuildItem(string.Empty, L.T("Rewind.Color.None", "无标记"), DimBrush, hollow: true));
            flyout.Items.Add(new Separator());

            foreach ((string color, string key, string fallback) in ColorChoices)
            {
                if (color.Length == 0) continue;
                flyout.Items.Add(BuildItem(color, L.T(key, fallback), DotBrush(color)));
            }

            flyout.Items.Add(new Separator());

            foreach ((string accentKey, string accentName, string hex) in ThemeManager.AccentOptions)
            {
                flyout.Items.Add(BuildItem(hex.ToLowerInvariant(), AccentDisplayName(accentKey, accentName),
                    DotBrush(hex.ToLowerInvariant())));
            }

            return flyout;
        }

        Control BuildDayMarker(DateTime date, int count)
        {
            var marker = new Canvas { Width = DayMarkerWidth, Height = TimelineHeight };

            var dashes = new StackPanel { Spacing = 7, Width = 1 };
            for (int index = 0; index < 24; index++)
            {
                dashes.Children.Add(new Border { Width = 1, Height = 5, Background = BorderBrush });
            }

            Canvas.SetLeft(dashes, 19);
            Canvas.SetTop(dashes, 0);
            marker.Children.Add(dashes);

            var axis = new Border { Width = DayMarkerWidth, Height = 1, Background = BorderBrush };
            Canvas.SetLeft(axis, 0);
            Canvas.SetTop(axis, AxisCenterY);
            marker.Children.Add(axis);

            var countBadge = new Border
            {
                Background = AccentSoftBrush,
                CornerRadius = UiShapes.Chip,
                Padding = new Thickness(5, 1),
                Child = new TextBlock
                {
                    Text = L.T("Rewind.Day.Count", "{0} 份", count),
                    FontSize = 9,
                    Foreground = AccentBrush,
                },
            };
            Canvas.SetLeft(countBadge, 26);
            Canvas.SetTop(countBadge, AxisCenterY - 24);
            marker.Children.Add(countBadge);

            var dateLabel = new TextBlock
            {
                Text = FormatDayLabel(date, DateTime.Today),
                FontSize = 10,
                FontWeight = FontWeight.SemiBold,
                Foreground = MutedBrush,
            };
            Canvas.SetLeft(dateLabel, 26);
            Canvas.SetTop(dateLabel, AxisCenterY + 10);
            marker.Children.Add(dateLabel);

            return marker;
        }

        Control BuildSlot(SnapshotEntry entry, double width, bool isTop, bool isLatest, bool isSelected)
        {
            var slot = new Grid
            {
                Width = width,
                Height = TimelineHeight,
                RowDefinitions = new RowDefinitions($"{CardAreaHeight},{AxisRowHeight},{CardAreaHeight}"),
            };

            // 轴线必须落在中间的轴行，否则会浮到卡片区中间把卡片切穿
            var axis = new Border
            {
                Height = 1,
                Background = BorderBrush,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetRow(axis, 1);
            slot.Children.Add(axis);

            var connector = new Border
            {
                Width = 1,
                Height = AxisRowHeight,
                Background = BorderBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetRow(connector, 1);
            slot.Children.Add(connector);

            Control node = BuildNode(entry, isSelected);
            Grid.SetRow(node, 1);
            slot.Children.Add(node);

            Control card = BuildCard(entry, width, isLatest, isSelected);
            Grid.SetRow(card, isTop ? 0 : 2);
            card.HorizontalAlignment = HorizontalAlignment.Center;
            card.VerticalAlignment = isTop ? VerticalAlignment.Bottom : VerticalAlignment.Top;
            slot.Children.Add(card);

            return slot;
        }

        Control BuildNode(SnapshotEntry entry, bool isSelected)
        {
            var inner = new Grid { Width = 24, Height = 24 };
            if (isSelected)
            {
                inner.Children.Add(new Border
                {
                    Width = 22,
                    Height = 22,
                    CornerRadius = UiShapes.Full,
                    BorderBrush = AccentBrush,
                    BorderThickness = new Thickness(2),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }

            double dotSize = isSelected ? 12 : 10;
            inner.Children.Add(new Border
            {
                Width = dotSize,
                Height = dotSize,
                CornerRadius = UiShapes.Full,
                Background = DotBrush(entry.Color),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            });

            var node = new Button
            {
                Width = 24,
                Height = 24,
                Padding = new Thickness(0),
                Background = ThemeTokens.WithAlpha("NekoMutedBrush", 0),
                BorderThickness = new Thickness(0),
                CornerRadius = UiShapes.IconButton,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Content = inner,
            };
            ToolTip.SetTip(node, $"{entry.CreatedAt:yyyy-MM-dd HH:mm:ss} · {entry.ReasonLabel}");
            node.Click += (_, _) => SelectEntry(entry);
            return node;
        }

        Control BuildCard(SnapshotEntry entry, double slotWidth, bool isLatest, bool isSelected)
        {
            double cardWidth = Math.Max(MinimumCardWidth, slotWidth - 20);

            var colorDot = new Button
            {
                Width = 16,
                Height = 16,
                Padding = new Thickness(0),
                Background = ThemeTokens.WithAlpha("NekoMutedBrush", 0),
                BorderThickness = new Thickness(0),
                CornerRadius = UiShapes.IconButton,
                VerticalAlignment = VerticalAlignment.Center,
                Content = new Border
                {
                    Width = 10,
                    Height = 10,
                    CornerRadius = UiShapes.Full,
                    Background = DotBrush(entry.Color),
                    BorderBrush = ThemeTokens.WithAlpha("NekoBorderBrush", 0.9),
                    BorderThickness = new Thickness(0.8),
                },
                Flyout = BuildColorFlyout(entry),
            };
            ToolTip.SetTip(colorDot, L.T("Rewind.Color.Tooltip", "点击选择标记颜色"));

            var header = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                Children =
                {
                    colorDot,
                    new TextBlock
                    {
                        Text = entry.CreatedAt.ToString("HH:mm"),
                        FontSize = 11.5,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = TextBrush,
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                },
            };

            (IBrush reasonBackground, IBrush reasonForeground) = ReasonColors(entry.ReasonColor);
            var reasonBadge = new Border
            {
                Background = reasonBackground,
                CornerRadius = UiShapes.Chip,
                Padding = new Thickness(5, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = entry.ReasonLabel,
                    FontSize = 9,
                    Foreground = reasonForeground,
                },
            };
            header.Children.Add(reasonBadge);

            var headRow = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                Children = { header },
            };
            if (isLatest)
            {
                var latestBadge = new Border
                {
                    Background = AccentSoftBrush,
                    CornerRadius = UiShapes.Chip,
                    Padding = new Thickness(5, 1),
                    Margin = new Thickness(4, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = L.T("Rewind.Latest", "最新"),
                        FontSize = 9,
                        Foreground = AccentBrush,
                    },
                };
                Grid.SetColumn(latestBadge, 1);
                headRow.Children.Add(latestBadge);
            }

            var content = new StackPanel { Spacing = 2, Children = { headRow } };

            if (!string.IsNullOrWhiteSpace(entry.Label))
            {
                content.Children.Add(new TextBlock
                {
                    Text = entry.Label,
                    FontSize = 11,
                    Foreground = TextBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
            }

            content.Children.Add(new TextBlock
            {
                Text = $"{entry.Size} · {entry.CreatedAt:MM-dd}",
                FontSize = 9.5,
                Foreground = DimBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            if (isSelected)
            {
                var rollback = new Button
                {
                    Content = L.T("Rewind.Action.Rollback", "回滚"),
                    Classes = { "ghost" },
                    Height = 24,
                    Padding = new Thickness(8, 0),
                    FontSize = 10.5,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                string rollbackIdle = L.T("Rewind.Action.Rollback", "回滚");
                BindConfirm(
                    rollback,
                    rollbackIdle,
                    L.T("Rewind.Confirm.Rollback", "确认回滚?"),
                    L.T("Rewind.Confirm.RollbackHint", "再次点击确认回滚（会先自动创建安全快照）"),
                    () => RollbackAsync(entry));

                var removeIdle = new TextBlock
                {
                    Text = "✕",
                    FontSize = 11,
                    Foreground = DangerBrush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                var remove = new Button
                {
                    Classes = { "ghost" },
                    Width = 24,
                    Height = 24,
                    Padding = new Thickness(0),
                    Content = removeIdle,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                BindConfirm(remove, removeIdle, new TextBlock
                {
                    Text = L.T("Rewind.Confirm.Delete", "确定?"),
                    FontSize = 9.5,
                    Foreground = DangerBrush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                }, L.T("Rewind.Confirm.DeleteHint", "再次点击删除该快照"), () => DeleteSnapshotAsync(entry));

                content.Children.Add(new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 4,
                    Margin = new Thickness(0, 3, 0, 0),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Children = { rollback, remove },
                });
            }

            var card = new Border
            {
                Width = cardWidth,
                // 固定高度：以前高度随内容变（44~75 不等），卡片大小参差、
                // 贴着轴线的位置也高低不一。统一高度后整条时间轴才整齐。
                Height = CardHeight,
                Background = isSelected ? AccentSoftBrush : FieldSoftBrush,
                BorderBrush = isSelected ? AccentBrush : BorderBrush,
                BorderThickness = new Thickness(isSelected ? 2 : 1),
                CornerRadius = UiShapes.ListItem,
                Padding = new Thickness(8, 6),
                Child = content,
            };
            card.PointerPressed += (_, e) =>
            {
                if (e.Source is Control source && source.FindAncestorOfType<Button>(true) is not null)
                {
                    return;
                }

                SelectEntry(entry);
                e.Handled = true;
            };
            return card;
        }

        var createButton = new Button
        {
            Content = L.T("Rewind.Action.Create", "新建快照"),
            Classes = { "primary" },
            Height = 32,
            Padding = new Thickness(14, 0),
            FontSize = 12,
        };
        createButton.WithIcon(DialogIcon.Add);
        createButton.Click += async (_, _) =>
        {
            createButton.IsEnabled = false;
            try
            {
                await CreateSnapshotAsync();
            }
            finally
            {
                createButton.IsEnabled = true;
            }
        };

        var refreshButton = new Button
        {
            Classes = { "icon" },
            Width = 32,
            Height = 32,
            Content = new IconParkIcon
            {
                Kind = "IconRefresh",
                Width = 13,
                Height = 13,
            },
        };
        refreshButton.Click += async (_, _) =>
        {
            try
            {
                scrollToLatestPending = true;
                await ReloadAsync();
                Shell.Toast(L.T("Rewind.Toast.Refreshed", "快照列表已刷新"));
            }
            catch (Exception ex)
            {
                Shell.Toast(L.T("Rewind.Error.Refresh", "刷新失败：{0}", ex.Message));
            }
        };
        ToolTip.SetTip(refreshButton, L.T("Rewind.Action.Refresh", "刷新"));

        var createRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
        createRow.Children.Add(noteInput);
        Grid.SetColumn(createButton, 1);
        createButton.Margin = new Thickness(8, 0, 0, 0);
        createRow.Children.Add(createButton);
        Grid.SetColumn(refreshButton, 2);
        refreshButton.Margin = new Thickness(8, 0, 0, 0);
        createRow.Children.Add(refreshButton);

        var autoSwitch = new ToggleSwitch
        {
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            // 演示模式下开关可用，方便实际点开 / 关掉看效果
            IsEnabled = isReal || demo,
        };
        var interval = new ComboBox
        {
            // 宽度贴合内容："每 15 分钟" 几个字就够，
            // 之前写死 122 会让下拉框右侧空出一大片，箭头孤零零地杵在最右。
            Width = 104,
            Height = 32,
            ItemsSource = IntervalMinutes.Select(IntervalLabel).ToArray(),
            SelectedIndex = 1,
            FontSize = 11.5,
            IsEnabled = isReal || demo,
        };

        int SelectedIntervalMinutes() =>
            IntervalMinutes[Math.Clamp(interval.SelectedIndex, 0, IntervalMinutes.Length - 1)];

        // 三列：标签 | 开关 | 间隔与间隔下拉。列宽固定为自动，
        // 不会像以前的 StackPanel 那样把整行撑宽。
        var autoRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,Auto"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        autoRow.Children.Add(new TextBlock
        {
            Text = L.T("Rewind.Auto.Label", "定时创建快照"),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = TextBrush,
        });
        autoRow.Children.Add(autoSwitch);
        Grid.SetColumn(autoSwitch, 1);

        var everyLabel = new TextBlock
        {
            Text = L.T("Rewind.Auto.Every", "每"),
            FontSize = 11.5,
            Margin = new Thickness(9, 0, 7, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = DimBrush,
        };
        autoRow.Children.Add(everyLabel);
        Grid.SetColumn(everyLabel, 2);

        var intervalHolder = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { interval },
        };
        autoRow.Children.Add(intervalHolder);
        Grid.SetColumn(intervalHolder, 3);

        var rescueSwitch = new ToggleSwitch
        {
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = isReal || demo,
        };
        bool initializingRescue = true;
        // 同样是两列：标签 | 开关，说明文字跟在开关右边并自己截断。
        var rescueRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        rescueRow.Children.Add(new TextBlock
        {
            Text = L.T("Rewind.Rescue.Label", "救砖模式"),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = TextBrush,
        });
        rescueRow.Children.Add(rescueSwitch);
        Grid.SetColumn(rescueSwitch, 1);

        var rescueHint = new TextBlock
        {
            Text = L.T("Rewind.Rescue.Hint", "启动前自动快照，崩溃时询问是否回档"),
            FontSize = 11.5,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = DimBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
        };
        rescueRow.Children.Add(rescueHint);
        Grid.SetColumn(rescueHint, 2);
        rescueSwitch.IsCheckedChanged += (_, _) =>
        {
            if (initializingRescue) return;
            try
            {
                RewindSettings settings = RewindSystem.LoadSettings();
                settings.RescueEnabled = rescueSwitch.IsChecked == true;
                RewindSystem.SaveSettings(settings);
                Shell.Toast(rescueSwitch.IsChecked == true
                    ? L.T("Rewind.Rescue.On", "已开启救砖模式")
                    : L.T("Rewind.Rescue.Off", "已关闭救砖模式"));
            }
            catch (Exception ex)
            {
                Shell.Toast(L.T("Rewind.Rescue.Error", "救砖设置失败：{0}", ex.Message));
            }
        };

        void StartScheduler()
        {
            // 演示模式不启动真实定时任务
            if (demo || target is null)
            {
                return;
            }

            int seconds = SelectedIntervalMinutes() * 60;
            scheduler?.Dispose();
            scheduler = RewindSystem.StartScheduler(target.Value.Directory, TimeSpan.FromSeconds(seconds), target.Value.Kind);
            scheduler.SnapshotCreated += snapshot =>
                Dispatcher.UIThread.Post(() =>
                {
                    Shell.Toast(L.T("Rewind.Toast.AutoCreated", "已自动创建快照 {0}", snapshot.CreatedAt.ToString("HH:mm")));
                    scrollToLatestPending = true;
                    _ = ReloadAsync();
                });
        }

        void SaveAutoSettings(bool enabled)
        {
            if (target is null)
            {
                return;
            }

            RewindSettings settings = RewindSystem.LoadSettings();
            settings.AutoSnapshotEnabled = enabled;
            settings.AutoSnapshotIntervalSeconds = SelectedIntervalMinutes() * 60;
            RewindSystem.SaveSettings(settings);
        }

        autoSwitch.IsCheckedChanged += (_, _) =>
        {
            if (initializingAuto)
            {
                return;
            }

            bool enabled = autoSwitch.IsChecked == true;
            if (target is null)
            {
                initializingAuto = true;
                autoSwitch.IsChecked = false;
                initializingAuto = false;
                Shell.Toast(L.T("Rewind.Toast.MockNoGameDirectory", "未找到游戏目录"));
                return;
            }

            try
            {
                SaveAutoSettings(enabled);
                if (enabled)
                {
                    StartScheduler();
                    Shell.Toast(L.T("Rewind.Toast.SchedulerOn", "已开启定时快照（每 {0} 分钟）", SelectedIntervalMinutes()));
                }
                else
                {
                    scheduler?.Dispose();
                    scheduler = null;
                    Shell.Toast(L.T("Rewind.Toast.SchedulerOff", "已关闭定时快照"));
                }
            }
            catch (Exception ex)
            {
                Shell.Toast(L.T("Rewind.Error.Scheduler", "定时快照设置失败：{0}", ex.Message));
            }
        };

        interval.SelectionChanged += (_, _) =>
        {
            if (initializingAuto || target is null)
            {
                return;
            }

            try
            {
                SaveAutoSettings(autoSwitch.IsChecked == true);
                if (autoSwitch.IsChecked == true)
                {
                    StartScheduler();
                }
            }
            catch (Exception ex)
            {
                Shell.Toast(L.T("Rewind.Error.Scheduler", "定时快照设置失败：{0}", ex.Message));
            }
        };

        if (target is not null && !demo)
        {
            try
            {
                RewindSettings settings = RewindSystem.LoadSettings();
                initializingAuto = true;
                autoSwitch.IsChecked = settings.AutoSnapshotEnabled;
                interval.SelectedIndex = ClosestIntervalIndex(settings.AutoSnapshotIntervalSeconds);
                initializingAuto = false;
                rescueSwitch.IsChecked = settings.RescueEnabled;
                initializingRescue = false;
                if (settings.AutoSnapshotEnabled)
                {
                    StartScheduler();
                }
            }
            catch (Exception ex)
            {
                initializingAuto = false;
                Shell.Toast(L.T("Rewind.Error.Settings", "读取定时快照设置失败：{0}", ex.Message));
            }
        }

        var titleText = new TextBlock
        {
            Text = L.T("Rewind.Title", "实例快照时间线 · {0}", targetName),
            FontSize = 12,
            Foreground = MutedBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        var separator = new Border
        {
            Height = 1,
            Background = BorderBrush,
            Margin = new Thickness(0, 2),
        };

        var footerText = new TextBlock
        {
            Text = L.T("Rewind.Footer", "横向时间轴：旧 → 新（最右为最新）。每次快照只保存与上一份不同的文件，回滚前会自动创建安全快照。"),
            FontSize = 10.5,
            Foreground = DimBrush,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0),
        };

        var root = new Grid
        {
            // 宽度跟着弹窗卡片走，不写死。
            // 旧版写死 Width=980，而卡片上限只有 880，内容直接溢出卡片，
            // 加上负边距后整块内容被推到屏幕左侧之外（标题和路径被裁掉）。
            // 给出 720 的下限：内容全是自适应宽度时不锁下限，弹窗会缩成一条窄缝。
            MinWidth = 720,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            // 顶部若干行固定高度，时间轴那一行占剩余空间（*）。
            // 窗口矮时（系统缩放 200%）时间轴自己收缩，弹窗底部不会被裁掉。
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,Auto,Auto,Auto,*,Auto"),
            Children =
            {
                titleText,
                status,
                statusTooltip,
                createRow,
                autoRow,
                rescueRow,
                separator,
                timelineScroll,
                footerText,
            },
        };

        // 逐行落位：0 标题 / 1 路径 / 2 统计 / 3 新建 / 4 定时 / 5 救砖 / 6 分隔线 / 7 时间轴(*) / 8 页脚
        Grid.SetRow(titleText, 0);
        Grid.SetRow(status, 1);
        Grid.SetRow(statusTooltip, 2);
        Grid.SetRow(createRow, 3);
        Grid.SetRow(autoRow, 4);
        Grid.SetRow(rescueRow, 5);
        Grid.SetRow(separator, 6);
        Grid.SetRow(timelineScroll, 7);
        Grid.SetRow(footerText, 8);

        // 行高：0 标题 / 1 路径 / 2 统计 / 3 新建 / 4 定时 / 5 救砖 / 6 分隔线 / 7 时间轴(*) / 8 页脚
        root.RowDefinitions[0].Height = new GridLength(20);
        root.RowDefinitions[1].Height = new GridLength(18);
        root.RowDefinitions[2].Height = new GridLength(18);
        root.RowDefinitions[3].Height = new GridLength(36);
        root.RowDefinitions[4].Height = new GridLength(30);
        root.RowDefinitions[5].Height = new GridLength(30);
        root.RowDefinitions[6].Height = GridLength.Auto;
        root.RowDefinitions[7].Height = new GridLength(1, GridUnitType.Star);

        Render();
        if (target is not null && !demo)
        {
            _ = ReloadAsync();
        }

        return new Border
        {
            Background = ThemeTokens.Brush("NekoDialogSolidBrush"),
            CornerRadius = UiShapes.Dialog,
            // 不再用负外边距：负边距会把内容推出卡片边界（内容 x 变成负数，
            // 左侧标题和路径直接被裁掉）。底板改由弹窗卡片自己提供。
            Padding = new Thickness(20, 16, 20, 14),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Child = root,
        };
    }

    private static double SlotWidth(DateTime previous, DateTime current)
    {
        double hours = Math.Max(0, (current - previous).TotalHours);
        double width = MinimumSlotWidth + Math.Min(MaximumSlotWidth - MinimumSlotWidth, Math.Log(1 + hours, 2) * 22);
        return Math.Clamp(width, MinimumSlotWidth, MaximumSlotWidth);
    }

    private static string SafeGameDirectory()
    {
        try
        {
            return YamlRead.GameDirectory;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static (string Directory, RewindKind Kind)? FindTargetDirectory(string targetName)
    {
        try
        {
            string gameDirectory = YamlRead.GameDirectory;
            if (string.IsNullOrWhiteSpace(gameDirectory) || string.IsNullOrWhiteSpace(targetName))
            {
                return null;
            }

            List<(string Directory, RewindKind Kind)> candidates = [];
            string versionsRoot = Path.Combine(gameDirectory, "versions");
            if (Directory.Exists(versionsRoot))
            {
                candidates.Add((Path.Combine(versionsRoot, targetName), RewindKind.Instance));
                TryAddExactMatch(versionsRoot, targetName, RewindKind.Instance, candidates);
            }

            string savesRoot = Path.Combine(gameDirectory, "saves");
            if (Directory.Exists(savesRoot))
            {
                candidates.Add((Path.Combine(savesRoot, targetName), RewindKind.Save));
                TryAddExactMatch(savesRoot, targetName, RewindKind.Save, candidates);
            }

            foreach ((string directory, RewindKind kind) in candidates)
            {
                if (Directory.Exists(directory))
                {
                    return (directory, kind);
                }
            }
        }
        catch
        {
        }

        return null;
    }

    private static void TryAddExactMatch(
        string root,
        string targetName,
        RewindKind kind,
        List<(string Directory, RewindKind Kind)> candidates)
    {
        try
        {
            string? match = Directory.GetDirectories(root)
                .FirstOrDefault(directory => string.Equals(Path.GetFileName(directory), targetName, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                candidates.Add((match, kind));
            }
        }
        catch
        {
        }
    }

    private static List<SnapshotEntry> ToEntries(RewindTimeline timeline)
    {
        return timeline.Days
            .SelectMany(day => day.Snapshots)
            .OrderBy(snapshot => snapshot.CreatedAt)
            .Select(snapshot => new SnapshotEntry(
                snapshot.Id,
                snapshot.CreatedAt.LocalDateTime,
                snapshot.Label,
                ReasonLabel(snapshot.Reason),
                ReasonColor(snapshot.Reason),
                snapshot.TotalSizeDisplay,
                snapshot.Color,
                snapshot.IsSafetySnapshot,
                true))
            .ToList();
    }

    private static string ReasonLabel(string? reason) => reason switch
    {
        RewindReasons.BeforeRollback => L.T("Rewind.Reason.Safety", "安全快照"),
        RewindReasons.BeforeLaunch => L.T("Rewind.Reason.BeforeLaunch", "启动前"),
        RewindReasons.Scheduled => L.T("Rewind.Reason.Scheduled", "定时"),
        _ => L.T("Rewind.Reason.Manual", "手动"),
    };

    private static string ReasonColor(string? reason) => reason switch
    {
        RewindReasons.BeforeRollback => "warning",
        RewindReasons.BeforeLaunch => "info",
        RewindReasons.Scheduled => "success",
        _ => "primary",
    };

    private static string FormatDayLabel(DateTime value, DateTime today)
    {
        if (value.Date == today) return L.T("Rewind.Day.Today", "今天");
        if (value.Date == today.AddDays(-1)) return L.T("Rewind.Day.Yesterday", "昨天");

        string monthName = L.IsChinese
            ? value.Month.ToString(CultureInfo.InvariantCulture)
            : value.ToString("MMM", CultureInfo.GetCultureInfo("en-US"));
        return value.Year == today.Year
            ? L.T("Rewind.Day.ThisYear", "{0} 月 {1} 日", monthName, value.Day)
            : L.T("Rewind.Day.OtherYear", "{2} 年 {0} 月 {1} 日", monthName, value.Day, value.Year);
    }

    private static string IntervalLabel(int minutes) => L.T("Rewind.Interval.Minutes", "{0} 分钟", minutes);

    private static string NormalizeColor(string? color)
    {
        string value = (color ?? string.Empty).Trim().ToLowerInvariant();
        if (value is "" or "primary" or "warning" or "success" or "danger" or "secondary") return value;

        return value.Length == 7 && value[0] == '#' && value[1..].All(Uri.IsHexDigit) ? value : string.Empty;
    }

    private static string AccentDisplayName(string key, string fallback)
    {
        string suffix = key.Length == 0 ? key : char.ToUpperInvariant(key[0]) + key[1..];
        return L.T($"Settings.Appearance.Accent.{suffix}", fallback);
    }

    private static int ClosestIntervalIndex(int seconds)
    {
        int minutes = Math.Max(1, seconds / 60);
        int best = 0;
        int bestDistance = int.MaxValue;
        for (int index = 0; index < IntervalMinutes.Length; index++)
        {
            int distance = Math.Abs(IntervalMinutes[index] - minutes);
            if (distance < bestDistance)
            {
                best = index;
                bestDistance = distance;
            }
        }

        return best;
    }

    private static string StatusTextForReal(string directory, RewindTimeline timeline)
    {
        return L.T(
            "Rewind.Status.Summary",
            "{0} · 共 {1} 份快照 · 占用 {2}",
            directory,
            timeline.SnapshotCount,
            MemoryRead.FormatBytes(timeline.TotalSize));
    }

}
