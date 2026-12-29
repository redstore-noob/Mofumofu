using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Mofumofu.Launcher.Services;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Controls;

/// <summary>
/// 开始栏下载进度环点开的任务面板：每个任务一条明了的进度条 + 百分比 / 状态 / 速度 / 大小。
/// 订阅 <see cref="DownloadTaskService"/> 的事件实时刷新——挂进可视树时订阅，摘掉时退订，
/// 弹窗关闭后不会继续收到回调。
/// </summary>
public sealed class DownloadTasksPanel : UserControl
{
    private sealed class TaskRow
    {
        public string Id = string.Empty;
        public Border Root = null!;
        public ProgressBar Bar = null!;
        public TextBlock PercentText = null!;
        public TextBlock StatusText = null!;
        public Border StatusBadge = null!;
        public TextBlock InfoText = null!;
        public TextBlock DetailText = null!;
    }

    private readonly Dictionary<string, TaskRow> _rows = new(StringComparer.Ordinal);
    private readonly StackPanel _list = new() { Spacing = 10 };
    private readonly TextBlock _header;
    private readonly TextBlock _empty;
    private readonly ScrollViewer _scroll;
    private bool _subscribed;

    public DownloadTasksPanel()
    {
        _header = new TextBlock
        {
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
        };

        _empty = MofuDialog.Message(L.T("Shell.Download.NoTasks", "当前没有下载任务。"));

        _scroll = new ScrollViewer
        {
            Content = _list,
            MaxHeight = 420,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };

        Width = 520;
        Content = new StackPanel
        {
            Spacing = 12,
            Children = { _header, _empty, _scroll },
        };

        AttachedToVisualTree += OnAttached;
        DetachedFromVisualTree += OnDetached;

        Reconcile();
    }

    private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (_subscribed) return;
        _subscribed = true;

        DownloadTaskService.Added += OnTaskAdded;
        DownloadTaskService.Changed += OnTaskChanged;
        DownloadTaskService.Removed += OnTaskRemoved;
        DownloadTaskService.FinishedCleared += OnFinishedCleared;

        // 挂树前可能已经有任务在跑 / 已经下完：先对齐一次当前快照
        Reconcile();
    }

    private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (!_subscribed) return;
        _subscribed = false;

        DownloadTaskService.Added -= OnTaskAdded;
        DownloadTaskService.Changed -= OnTaskChanged;
        DownloadTaskService.Removed -= OnTaskRemoved;
        DownloadTaskService.FinishedCleared -= OnFinishedCleared;
    }

    private void OnTaskAdded(DownloadTaskSnapshot snapshot) => Reconcile();

    private void OnTaskRemoved(string id) => Reconcile();

    private void OnFinishedCleared() => Reconcile();

    private void OnTaskChanged(DownloadTaskSnapshot snapshot)
    {
        if (_rows.TryGetValue(snapshot.Id, out TaskRow? row))
        {
            Apply(row, snapshot);
            return;
        }

        // 事件先于卡片到达（例如刚打开面板就收到进度）：整体对齐一次
        Reconcile();
    }

    /// <summary>按当前快照对齐卡片：删掉已不存在的，补上新出现的，刷新其余的。</summary>
    private void Reconcile()
    {
        IReadOnlyList<DownloadTaskSnapshot> snapshots = DownloadTaskService.Snapshots;

        foreach (string id in _rows.Keys.Where(id => snapshots.All(s => s.Id != id)).ToArray())
        {
            _list.Children.Remove(_rows[id].Root);
            _rows.Remove(id);
        }

        foreach (DownloadTaskSnapshot snapshot in snapshots)
        {
            if (!_rows.TryGetValue(snapshot.Id, out TaskRow? row))
            {
                row = CreateRow(snapshot);
                _rows[snapshot.Id] = row;
            }

            Apply(row, snapshot);
        }

        // 卡片顺序与任务列表保持一致（新建 / 移除时才走到这里，频率很低）
        _list.Children.Clear();
        foreach (DownloadTaskSnapshot snapshot in snapshots)
        {
            _list.Children.Add(_rows[snapshot.Id].Root);
        }

        bool hasTasks = snapshots.Count > 0;
        _header.Text = L.T("Shell.Download.Title", "当前下载任务（{0}）", snapshots.Count);
        _empty.IsVisible = !hasTasks;
        _scroll.IsVisible = hasTasks;
    }

    private static TaskRow CreateRow(DownloadTaskSnapshot snapshot)
    {
        var title = new TextBlock
        {
            Text = "#" + snapshot.ShortId + "  " + snapshot.Title,
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var statusText = new TextBlock { FontSize = 10 };
        var badge = new Border
        {
            CornerRadius = UiShapes.Chip,
            Padding = new Thickness(7, 2, 7, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = statusText,
        };

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(title);
        Grid.SetColumn(badge, 1);
        header.Children.Add(badge);

        var bar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Height = 6,
            CornerRadius = UiShapes.Progress,
            // 与下载页任务卡一致：轨道用低调底色，只有填充段是强调色
            Background = ThemeTokens.Brush("NekoFieldSoftBrush"),
            Foreground = ThemeTokens.Brush("NekoAccentBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Transitions = UiAnimations.Enabled
                ? new Transitions
                {
                    new DoubleTransition
                    {
                        Property = RangeBase.ValueProperty,
                        Duration = TimeSpan.FromMilliseconds(200),
                        Easing = new CubicEaseOut(),
                    },
                }
                : null,
        };

        var percentText = new TextBlock
        {
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeTokens.Brush("NekoAccentTextBrush"),
            MinWidth = 42,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
        };

        var progressRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(0, 8, 0, 6),
        };
        progressRow.Children.Add(bar);
        Grid.SetColumn(percentText, 1);
        progressRow.Children.Add(percentText);

        var infoText = new TextBlock
        {
            FontSize = 11,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        var detailText = new TextBlock
        {
            FontSize = 11,
            Foreground = ThemeTokens.Brush("NekoDimBrush"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0),
        };

        var root = new Border
        {
            Classes = { "card-soft" },
            Padding = new Thickness(12, 10),
            Child = new StackPanel
            {
                Spacing = 0,
                Children = { header, progressRow, infoText, detailText },
            },
        };

        return new TaskRow
        {
            Id = snapshot.Id,
            Root = root,
            Bar = bar,
            PercentText = percentText,
            StatusText = statusText,
            StatusBadge = badge,
            InfoText = infoText,
            DetailText = detailText,
        };
    }

    private static void Apply(TaskRow row, DownloadTaskSnapshot snapshot)
    {
        row.Bar.Value = Math.Clamp(snapshot.Percent, 0, 100);
        row.PercentText.Text = snapshot.Percent.ToString("0") + "%";

        row.StatusText.Text = L.T("Shell.Download.State." + snapshot.State, snapshot.State.ToString());
        var (background, foreground) = snapshot.State switch
        {
            DownloadTaskState.Done => (ThemeTokens.Brush("NekoSuccessSoftBrush"), ThemeTokens.Brush("NekoSuccessBrush")),
            DownloadTaskState.Paused => (ThemeTokens.Brush("NekoWarningSoftBrush"), ThemeTokens.Brush("NekoWarningBrush")),
            DownloadTaskState.Cancelled or DownloadTaskState.Failed =>
                (ThemeTokens.Brush("NekoDangerSoftBrush"), ThemeTokens.Brush("NekoDangerBrush")),
            _ => (ThemeTokens.Brush("NekoAccentSoftBrush"), ThemeTokens.Brush("NekoAccentBrush")),
        };
        row.StatusBadge.Background = background;
        row.StatusText.Foreground = foreground;

        string info = string.Join(" · ", new[] { snapshot.SizeText, snapshot.SpeedText }
            .Where(text => !string.IsNullOrWhiteSpace(text) && text != "—"));
        row.InfoText.Text = info;
        row.InfoText.IsVisible = info.Length > 0;

        row.DetailText.Text = snapshot.Detail;
        row.DetailText.IsVisible = !string.IsNullOrWhiteSpace(snapshot.Detail);
    }
}