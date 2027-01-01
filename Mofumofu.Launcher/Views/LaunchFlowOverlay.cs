using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Log;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.LogShare;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

/// <summary>全局启动浮层的展示阶段。</summary>
public enum LaunchFlowPhase
{
    Hidden,
    Launching,
    Running,
    Failed,
}

/// <summary>
/// 全局启动浮层：由 MainWindow 挂在窗口最上层，订阅 <see cref="LaunchController"/> /
/// <see cref="LaunchProgress"/>。任何入口点击启动后都会立即出现，切页不中断。
/// 它只读取启动状态，不负责发起或改变启动流程。
/// </summary>
public sealed class LaunchFlowOverlay : UserControl
{
    private const double OverlayWidth = 420;

    private Border _card = null!;
    private ScrollViewer _bodyScroll = null!;
    private TopLevel? _topLevel;
    private Border _phaseDot = null!;
    private TextBlock _titleText = null!;
    private TextBlock _elapsedText = null!;
    private TextBlock _targetText = null!;
    private TextBlock _activityText = null!;
    private ProgressBar _progressBar = null!;
    private TextBlock _percentText = null!;
    private Grid _progressHost = null!;
    private StackPanel _stagesSection = null!;
    private TextBlock _stepsHeaderText = null!;
    private StackPanel _rowsHost = null!;
    private StackPanel _logsSection = null!;
    private TextBlock _logsHeaderText = null!;
    private TextBlock _logText = null!;
    private Border _failurePanel = null!;
    private TextBlock _failureStageText = null!;
    private TextBlock _failureReasonText = null!;
    private TextBlock _suggestionText = null!;
    private WrapPanel _actions = null!;
    private Button _cancelButton = null!;
    private Button _toggleStepsButton = null!;
    private Button _logsButton = null!;
    private Button _folderButton = null!;
    private Button _stopButton = null!;
    private Button _retryButton = null!;
    private Button _closeButton = null!;
    private readonly List<StageRowView> _rows = [];

    private LaunchFlowPhase _phase = LaunchFlowPhase.Hidden;
    private bool _expanded = true;
    private bool _attached;
    private DateTimeOffset _launchVisibleAtUtc = DateTimeOffset.UtcNow;
    private DispatcherTimer? _ticker;

    public LaunchFlowOverlay()
    {
        IsVisible = false;
        HorizontalAlignment = HorizontalAlignment.Right;
        VerticalAlignment = VerticalAlignment.Bottom;
        Margin = new Thickness(24, 0, 24, 84);
        Width = OverlayWidth;
        Content = BuildContent();
        AttachedToVisualTree += OnOverlayAttached;
        DetachedFromVisualTree += OnOverlayDetached;
    }

    private void OnOverlayAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _topLevel = TopLevel.GetTopLevel(this);
        if (_topLevel is not null)
        {
            _topLevel.SizeChanged += OnTopLevelSizeChanged;
            UpdateSizing();
        }
    }

    private void OnOverlayDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (_topLevel is not null)
        {
            _topLevel.SizeChanged -= OnTopLevelSizeChanged;
            _topLevel = null;
        }
    }

    private void OnTopLevelSizeChanged(object? sender, SizeChangedEventArgs e) => UpdateSizing();

    /// <summary>
    /// 浮层高度随窗口可用空间收紧：正文区内部滚动、操作区固定在卡片底部。
    /// 之前失败态同时展开 7 个阶段 + 失败原因 + 日志，卡片在 768p/900p 窗口里会顶出窗口或被开始栏挡住底部按钮。
    /// </summary>
    private void UpdateSizing()
    {
        TopLevel? top = _topLevel ?? TopLevel.GetTopLevel(this);
        if (top is null || _card is null) return;
        double height = top.ClientSize.Height;
        if (height > 0)
        {
            const double BottomClearance = 10;
            double reserved = Math.Max(Margin.Bottom, 84) + BottomClearance + 6;
            _card.MaxHeight = Math.Max(240, height - reserved);
        }
    }

    internal double CardMaxHeight => _card?.MaxHeight ?? double.PositiveInfinity;

    internal ScrollViewer BodyScroll => _bodyScroll;

    internal LaunchFlowPhase Phase => _phase;

    internal bool IsExpanded => _expanded;

    internal IReadOnlyList<StageRowView> Rows => _rows;

    internal string TitleText => _titleText.Text ?? string.Empty;

    internal string TargetText => _targetText.Text ?? string.Empty;

    internal string ActivityText => _activityText.Text ?? string.Empty;

    internal string PercentText => _percentText.Text ?? string.Empty;

    internal string ElapsedText => _elapsedText.Text ?? string.Empty;

    internal string FailureStageText => _failureStageText.Text ?? string.Empty;

    internal string FailureReasonText => _failureReasonText.Text ?? string.Empty;

    internal string SuggestionText => _suggestionText.Text ?? string.Empty;

    internal string LogText => _logText.Text ?? string.Empty;

    internal double OverallValue => _progressBar.Value;

    internal bool StagesVisible => _stagesSection.IsVisible;

    internal bool FailureVisible => _failurePanel.IsVisible;

    internal IReadOnlyList<string> ActionTexts
    {
        get
        {
            List<string> texts = [];
            foreach (Control child in _actions.Children)
            {
                if (child.IsVisible && child is Button { Content: string text }) texts.Add(text);
            }
            return texts;
        }
    }

    internal string StepsHeaderText => _stepsHeaderText.Text ?? string.Empty;

    internal Button CancelButton => _cancelButton;

    internal Button StepsToggleButton => _toggleStepsButton;

    internal Button LogsButton => _logsButton;

    internal Button FolderButton => _folderButton;

    internal Button StopButton => _stopButton;

    internal Button RetryButton => _retryButton;

    internal Button CloseButton => _closeButton;

    internal sealed class StageRowView
    {
        public LaunchStage Stage { get; init; } = null!;
        public TextBlock Glyph { get; init; } = null!;
        public TextBlock Title { get; init; } = null!;
        public TextBlock State { get; init; } = null!;
        public TextBlock Duration { get; init; } = null!;
        public TextBlock Detail { get; init; } = null!;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_attached) return;
        _attached = true;
        LaunchController.Shared.StateChanged += OnStateChanged;
        LaunchProgress.Shared.StageChanged += OnStageChanged;
        LaunchProgress.Shared.LogAppended += OnLogAppended;
        LaunchProgress.Shared.Completed += OnCompleted;
        Mofumofu.Launcher.Localization.Localization.LanguageChanged += OnLanguageChanged;
        SyncFromCurrentState();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        LaunchController.Shared.StateChanged -= OnStateChanged;
        LaunchProgress.Shared.StageChanged -= OnStageChanged;
        LaunchProgress.Shared.LogAppended -= OnLogAppended;
        LaunchProgress.Shared.Completed -= OnCompleted;
        Mofumofu.Launcher.Localization.Localization.LanguageChanged -= OnLanguageChanged;
        StopTicker();
        base.OnDetachedFromVisualTree(e);
    }

    private void SyncFromCurrentState()
    {
        LaunchUiState state = LaunchController.Shared.State;
        if (state == LaunchUiState.Launching)
        {
            _phase = LaunchFlowPhase.Launching;
            _expanded = true;
            _launchVisibleAtUtc = DateTimeOffset.UtcNow;
        }
        else if (state == LaunchUiState.Running)
        {
            _phase = LaunchFlowPhase.Running;
            _expanded = false;
        }
        else
        {
            LaunchCompletedEventArgs? last = LaunchProgress.Shared.LastCompleted;
            _phase = last is { Success: false, Cancelled: false } ? LaunchFlowPhase.Failed : LaunchFlowPhase.Hidden;
            _expanded = _phase == LaunchFlowPhase.Failed;
        }

        SyncPresentation();
    }

    private void OnStateChanged(LaunchUiState state)
    {
        OnUi(() =>
        {
            if (!_attached) return;
            switch (state)
            {
                case LaunchUiState.Launching:
                    _phase = LaunchFlowPhase.Launching;
                    _expanded = true;
                    _launchVisibleAtUtc = DateTimeOffset.UtcNow;
                    break;
                case LaunchUiState.Running:
                    _phase = LaunchFlowPhase.Running;
                    // 窗口已就绪：自动收起步骤，只留一张小卡片，不挡住游戏。
                    _expanded = false;
                    break;
                default:
                    // 失败时 Completed 事件紧接着会把浮层切到 Failed，这里先收起。
                    _phase = LaunchFlowPhase.Hidden;
                    _expanded = false;
                    break;
            }
            SyncPresentation();
        });
    }

    private void OnStageChanged(object? sender, LaunchStageChangedEventArgs e)
    {
        OnUi(() =>
        {
            if (_attached && _phase == LaunchFlowPhase.Launching) Refresh();
        });
    }

    private void OnLogAppended(LaunchLogEntry entry)
    {
        OnUi(() =>
        {
            if (_attached && IsVisible) Refresh();
        });
    }

    private void OnCompleted(object? sender, LaunchCompletedEventArgs e)
    {
        OnUi(() =>
        {
            if (!_attached) return;
            if (e.Cancelled || e.Success)
            {
                _phase = LaunchFlowPhase.Hidden;
                _expanded = false;
            }
            else
            {
                _phase = LaunchFlowPhase.Failed;
                _expanded = true;
            }
            SyncPresentation();
        });
    }

    private void OnLanguageChanged()
    {
        OnUi(() =>
        {
            if (_attached && IsVisible) Refresh();
        });
    }

    private void SyncPresentation()
    {
        if (!_attached) return;
        if (_phase == LaunchFlowPhase.Hidden)
        {
            IsVisible = false;
            StopTicker();
            return;
        }

        IsVisible = true;
        Refresh();
        EnsureTicker();
    }

    private void EnsureTicker()
    {
        if (_phase is not (LaunchFlowPhase.Launching or LaunchFlowPhase.Running))
        {
            StopTicker();
            return;
        }

        _ticker ??= CreateTicker();
        if (!_ticker.IsEnabled) _ticker.Start();
    }

    private DispatcherTimer CreateTicker()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) =>
        {
            if (_attached && IsVisible) Refresh();
        };
        return timer;
    }

    private void StopTicker()
    {
        if (_ticker is { IsEnabled: true }) _ticker.Stop();
    }

    private Control BuildContent()
    {
        IBrush text = ThemeTokens.Brush("NekoTextBrush");
        IBrush muted = ThemeTokens.Brush("NekoMutedBrush");
        IBrush dim = ThemeTokens.Brush("NekoDimBrush");
        IBrush accent = ThemeTokens.Brush("NekoAccentBrush");
        IBrush success = ThemeTokens.Brush("NekoSuccessBrush");
        IBrush danger = ThemeTokens.Brush("NekoDangerBrush");

        var body = new StackPanel { Spacing = 8 };

        _phaseDot = new Border
        {
            Width = 9,
            Height = 9,
            CornerRadius = new CornerRadius(5),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
            Background = accent,
        };
        _titleText = new TextBlock
        {
            FontSize = 15.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = text,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        _elapsedText = new TextBlock
        {
            FontSize = 11,
            FontFamily = ThemeTokens.MonoFont,
            Foreground = muted,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
        };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        header.Children.Add(_phaseDot);
        Grid.SetColumn(_titleText, 1);
        header.Children.Add(_titleText);
        Grid.SetColumn(_elapsedText, 2);
        header.Children.Add(_elapsedText);
        body.Children.Add(header);

        _targetText = new TextBlock
        {
            FontSize = 12,
            Foreground = muted,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
        };
        body.Children.Add(_targetText);

        _activityText = new TextBlock
        {
            FontSize = 12.5,
            Foreground = text,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19,
        };
        body.Children.Add(_activityText);

        _progressBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Height = 9,
            IsIndeterminate = false,
            Foreground = accent,
            Background = ThemeTokens.Brush("NekoFieldSoftBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _percentText = new TextBlock
        {
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            FontFamily = ThemeTokens.MonoFont,
            Foreground = text,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            TextAlignment = TextAlignment.Right,
            MinWidth = 36,
            Margin = new Thickness(10, 0, 0, 0),
        };
        _progressHost = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 2, 0, 2) };
        _progressHost.Children.Add(_progressBar);
        Grid.SetColumn(_percentText, 1);
        _progressHost.Children.Add(_percentText);
        body.Children.Add(_progressHost);

        _failureStageText = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Foreground = danger,
            TextWrapping = TextWrapping.Wrap,
        };
        _failureReasonText = new TextBlock
        {
            FontSize = 12.5,
            Foreground = text,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19,
        };
        _suggestionText = new TextBlock
        {
            FontSize = 12,
            Foreground = muted,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 18,
        };
        _failurePanel = new Border
        {
            Background = ThemeTokens.Brush("NekoDangerSoftBrush"),
            BorderBrush = danger,
            BorderThickness = new Thickness(1),
            CornerRadius = UiShapes.Card,
            Padding = new Thickness(12, 9),
            IsVisible = false,
            Child = new StackPanel
            {
                Spacing = 4,
                Children = { _failureStageText, _failureReasonText, _suggestionText },
            },
        };
        body.Children.Add(_failurePanel);

        _stepsHeaderText = new TextBlock
        {
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Foreground = muted,
        };
        _rowsHost = new StackPanel { Spacing = 4 };
        _stagesSection = new StackPanel { Spacing = 5 };
        _stagesSection.Children.Add(_stepsHeaderText);
        _stagesSection.Children.Add(_rowsHost);
        body.Children.Add(_stagesSection);
        BuildStageRows();

        _logsHeaderText = new TextBlock
        {
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Foreground = muted,
        };
        _logText = new TextBlock
        {
            FontSize = 10.5,
            FontFamily = ThemeTokens.MonoFont,
            Foreground = muted,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 16,
            MaxLines = 4,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        _logsSection = new StackPanel { Spacing = 4 };
        _logsSection.Children.Add(_logsHeaderText);
        _logsSection.Children.Add(_logText);
        body.Children.Add(_logsSection);

        _cancelButton = MakeAction(() => LaunchController.Shared.Cancel());
        _toggleStepsButton = MakeAction(ToggleExpanded);
        _logsButton = MakeAction(OpenLogDialog);
        _folderButton = MakeAction(OpenGameFolder);
        _stopButton = MakeAction(() => LaunchController.Shared.Stop());
        _retryButton = MakeAction(() => LaunchController.Shared.StartInteractive());
        _closeButton = MakeAction(DismissFailure);

        _actions = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            ItemSpacing = 6,
            LineSpacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 2, 0, 0),
        };
        foreach (Button button in new[] { _cancelButton, _toggleStepsButton, _logsButton, _folderButton, _stopButton, _retryButton, _closeButton })
        {
            button.IsVisible = false;
            _actions.Children.Add(button);
        }
        _bodyScroll = new ScrollViewer
        {
            Content = body,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false,
            Margin = new Thickness(0, 0, 2, 0),
        };
        // 操作区固定在卡片底部，只有正文滚动：失败时「查看日志 / 重试 / 关闭」永远可见、可点。
        var layout = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        layout.Children.Add(_bodyScroll);
        Grid.SetRow(_actions, 1);
        layout.Children.Add(_actions);

        _card = new Border
        {
            Background = ThemeTokens.Brush("NekoDialogBrush"),
            BorderBrush = ThemeTokens.Brush("NekoBorderStrongBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = UiShapes.Card,
            Padding = new Thickness(16, 13, 16, 14),
            BoxShadow = BoxShadows.Parse("0 18 48 0 #66000000"),
            Child = layout,
        };
        return _card;
    }

    private static Button MakeAction(Action onClick)
    {
        var button = new Button
        {
            FontSize = 12,
            Height = 30,
            Padding = new Thickness(12, 0),
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0),
        };
        button.Click += (_, _) => onClick();
        return button;
    }

    private void BuildStageRows()
    {
        IBrush text = ThemeTokens.Brush("NekoTextBrush");
        IBrush muted = ThemeTokens.Brush("NekoMutedBrush");

        foreach (LaunchStage stage in LaunchProgress.Shared.Stages)
        {
            var glyph = new TextBlock
            {
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Top,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 1, 0, 0),
                Foreground = muted,
            };
            var title = new TextBlock
            {
                FontSize = 12.5,
                Foreground = text,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            var state = new TextBlock
            {
                FontSize = 11,
                Foreground = muted,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(8, 0, 0, 0),
            };
            var duration = new TextBlock
            {
                FontSize = 10.5,
                FontFamily = ThemeTokens.MonoFont,
                Foreground = muted,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right,
                TextAlignment = TextAlignment.Right,
                MinWidth = 38,
                Margin = new Thickness(8, 0, 0, 0),
            };
            var detail = new TextBlock
            {
                FontSize = 11,
                Foreground = muted,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 16,
                IsVisible = false,
                Margin = new Thickness(0, 0, 0, 2),
            };

            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("16,*,Auto,Auto"),
                RowDefinitions = new RowDefinitions("Auto,Auto"),
            };
            row.Children.Add(glyph);
            Grid.SetColumn(title, 1);
            row.Children.Add(title);
            Grid.SetColumn(state, 2);
            row.Children.Add(state);
            Grid.SetColumn(duration, 3);
            row.Children.Add(duration);
            Grid.SetRow(detail, 1);
            Grid.SetColumn(detail, 1);
            Grid.SetColumnSpan(detail, 3);
            row.Children.Add(detail);

            _rowsHost.Children.Add(row);
            _rows.Add(new StageRowView
            {
                Stage = stage,
                Glyph = glyph,
                Title = title,
                State = state,
                Duration = duration,
                Detail = detail,
            });
        }
    }

    private void Refresh()
    {
        LaunchProgress progress = LaunchProgress.Shared;
        LaunchController controller = LaunchController.Shared;

        bool preparing = _phase == LaunchFlowPhase.Launching
                         && controller.State == LaunchUiState.Launching
                         && !progress.IsRunning;

        IBrush text = ThemeTokens.Brush("NekoTextBrush");
        IBrush muted = ThemeTokens.Brush("NekoMutedBrush");
        IBrush dim = ThemeTokens.Brush("NekoDimBrush");
        IBrush accent = ThemeTokens.Brush("NekoAccentBrush");
        IBrush success = ThemeTokens.Brush("NekoSuccessBrush");
        IBrush danger = ThemeTokens.Brush("NekoDangerBrush");

        switch (_phase)
        {
            case LaunchFlowPhase.Launching:
                _titleText.Text = L.T("Launch.Flow.Title.Launching", "正在启动游戏");
                _phaseDot.Background = accent;
                _card.BorderBrush = ThemeTokens.Brush("NekoAccentLineBrush");
                break;
            case LaunchFlowPhase.Running:
                _titleText.Text = L.T("Launch.Flow.Title.Running", "游戏运行中");
                _phaseDot.Background = success;
                _card.BorderBrush = ThemeTokens.Brush("NekoBorderStrongBrush");
                break;
            case LaunchFlowPhase.Failed:
                _titleText.Text = L.T("Launch.Failed.Title", "启动失败");
                _phaseDot.Background = danger;
                _card.BorderBrush = danger;
                break;
        }

        TimeSpan elapsed;
        if (_phase == LaunchFlowPhase.Launching && preparing)
        {
            elapsed = DateTimeOffset.UtcNow - _launchVisibleAtUtc;
        }
        else
        {
            elapsed = progress.Elapsed;
        }
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        _elapsedText.Text = L.T("Launch.Flow.Elapsed", "已用时 {0:0.0}s", elapsed.TotalSeconds);

        string instance = ResolveInstanceDisplay(progress, preparing);
        _targetText.Text = L.T("Launch.Flow.Target", "目标实例：{0}", instance);

        switch (_phase)
        {
            case LaunchFlowPhase.Launching:
            {
                string activity = preparing
                    ? L.T("Launch.Flow.Preparing", "正在解析实例与 Java 运行时…")
                    : controller.Activity;
                if (string.IsNullOrWhiteSpace(activity))
                    activity = L.T("Launch.Flow.Preparing", "正在解析实例与 Java 运行时…");
                _activityText.Text = L.T("Launch.Flow.CurrentStage", "当前阶段：{0}", activity);
                break;
            }
            case LaunchFlowPhase.Running:
                _activityText.Text = L.T("Launch.Flow.WindowReady", "游戏窗口已就绪，可以开始游玩了");
                break;
            case LaunchFlowPhase.Failed:
                _activityText.Text = L.T("Launch.Flow.FailedHint", "启动未完成，请查看失败原因后重试");
                break;
        }

        double overall = _phase switch
        {
            LaunchFlowPhase.Running => 100,
            LaunchFlowPhase.Failed => Math.Clamp(controller.OverallProgress, 0, 100),
            _ => Math.Clamp(controller.OverallProgress, 0, 100),
        };
        _progressBar.Value = overall;
        _percentText.Text = overall.ToString("0", CultureInfo.InvariantCulture) + "%";
        _progressHost.IsVisible = _phase == LaunchFlowPhase.Launching;

        bool showDetails = _phase == LaunchFlowPhase.Launching
                           || _phase == LaunchFlowPhase.Failed
                           || (_phase == LaunchFlowPhase.Running && _expanded);
        _stagesSection.IsVisible = showDetails;
        _logsSection.IsVisible = showDetails;
        _failurePanel.IsVisible = _phase == LaunchFlowPhase.Failed;

        List<LaunchStage> stages = [];
        foreach (LaunchStage stage in progress.Stages) stages.Add(stage);
        int done = 0;
        for (int i = 0; i < _rows.Count && i < stages.Count; i++)
        {
            StageRowView row = _rows[i];
            LaunchStage stage = stages[i];
            LaunchStageState displayState = preparing ? LaunchStageState.Pending : stage.State;
            if (displayState is LaunchStageState.Succeeded or LaunchStageState.Skipped) done++;

            row.Title.Text = stage.Title;
            row.State.Text = StateText(displayState);
            row.State.Foreground = displayState switch
            {
                LaunchStageState.Running => accent,
                LaunchStageState.Succeeded => success,
                LaunchStageState.Failed => danger,
                LaunchStageState.Skipped => dim,
                _ => dim,
            };
            row.Glyph.Text = displayState switch
            {
                LaunchStageState.Running => "●",
                LaunchStageState.Succeeded => "✓",
                LaunchStageState.Failed => "✕",
                LaunchStageState.Skipped => "–",
                _ => "○",
            };
            row.Glyph.Foreground = displayState switch
            {
                LaunchStageState.Running => accent,
                LaunchStageState.Succeeded => success,
                LaunchStageState.Failed => danger,
                LaunchStageState.Skipped => dim,
                _ => dim,
            };
            row.Title.Foreground = displayState switch
            {
                LaunchStageState.Failed => danger,
                LaunchStageState.Succeeded => text,
                LaunchStageState.Running => text,
                LaunchStageState.Skipped => dim,
                _ => muted,
            };

            double? seconds = null;
            if (displayState != LaunchStageState.Pending)
            {
                if (displayState == LaunchStageState.Running)
                {
                    DateTimeOffset started = stage.StartedAtUtc ?? _launchVisibleAtUtc;
                    seconds = Math.Max(0, (DateTimeOffset.UtcNow - started).TotalSeconds);
                }
                else if (stage.Duration is { } duration)
                {
                    seconds = duration.TotalSeconds;
                }
            }
            row.Duration.Text = seconds is null
                ? string.Empty
                : string.Format(CultureInfo.InvariantCulture, "{0:0.0}s", seconds.Value);

            bool showDetail = displayState is LaunchStageState.Running or LaunchStageState.Failed;
            row.Detail.IsVisible = showDetail;
            if (showDetail) row.Detail.Text = stage.Detail;
        }

        int total = stages.Count;
        _stepsHeaderText.Text = L.T("Launch.Flow.Steps", "启动步骤 · {0}/{1}", done, total);

        _logsHeaderText.Text = L.T("Launch.Flow.RecentLogs", "最近日志");
        _logText.Text = BuildRecentLogText(progress.LogEntries, preparing);

        if (_phase == LaunchFlowPhase.Failed)
        {
            LaunchStage? failedStage = null;
            foreach (LaunchStage stage in progress.Stages)
            {
                if (stage.State == LaunchStageState.Failed) { failedStage = stage; break; }
            }
            string stageTitle = failedStage?.Title ?? L.T("Launch.Flow.FailedStageUnknown", "启动准备");
            _failureStageText.Text = L.T("Launch.Flow.FailedStage", "失败阶段：{0}", stageTitle);

            LaunchCompletedEventArgs? last = progress.LastCompleted;
            string reason = last?.Message ?? string.Empty;
            if (string.IsNullOrWhiteSpace(reason)) reason = failedStage?.Detail ?? string.Empty;
            if (string.IsNullOrWhiteSpace(reason)) reason = L.T("Launch.Flow.UnknownReason", "未知原因，请查看日志");
            _failureReasonText.Text = reason;
            _suggestionText.Text = L.T("Launch.Flow.Suggestion", "下一步建议：{0}",
                LaunchFailureGuidance.SuggestionFor(failedStage?.Id));
        }

        bool launching = _phase == LaunchFlowPhase.Launching;
        bool running = _phase == LaunchFlowPhase.Running;
        bool failed = _phase == LaunchFlowPhase.Failed;

        _cancelButton.IsVisible = launching;
        _toggleStepsButton.IsVisible = running;
        _logsButton.IsVisible = launching || running || failed;
        _folderButton.IsVisible = running;
        _stopButton.IsVisible = running;
        _retryButton.IsVisible = failed;
        _closeButton.IsVisible = failed;

        _cancelButton.Content = L.T("Launch.Flow.Cancel", "取消启动");
        _toggleStepsButton.Content = _expanded
            ? L.T("Launch.Flow.HideSteps", "收起步骤")
            : L.T("Launch.Flow.ViewSteps", "查看步骤");
        _logsButton.Content = L.T("Launch.Flow.ViewLogs", "查看日志");
        _folderButton.Content = L.T("Launch.Flow.OpenFolder", "打开游戏目录");
        _stopButton.Content = L.T("Launch.Flow.StopGame", "停止游戏");
        _retryButton.Content = L.T("Launch.Failed.Retry", "重试");
        _closeButton.Content = L.T("Launch.Failed.Close", "关闭");

        string? gameDirectory = progress.GameDirectory;
        _folderButton.IsEnabled = !string.IsNullOrWhiteSpace(gameDirectory) && Directory.Exists(gameDirectory);
    }

    private static string ResolveInstanceDisplay(LaunchProgress progress, bool preparing)
    {
        if (preparing && GameState.HasSelectedVersion && !string.IsNullOrWhiteSpace(GameState.SelectedVersion))
            return GameState.SelectedVersion;
        if (!string.IsNullOrWhiteSpace(progress.InstanceName)) return progress.InstanceName;
        return LaunchProgress.DefaultInstanceName;
    }

    private static string StateText(LaunchStageState state) => state switch
    {
        LaunchStageState.Running => L.T("Launch.State.Running", "进行中"),
        LaunchStageState.Succeeded => L.T("Launch.State.Succeeded", "已完成"),
        LaunchStageState.Failed => L.T("Launch.State.Failed", "失败"),
        LaunchStageState.Skipped => L.T("Launch.State.Skipped", "已跳过"),
        _ => L.T("Launch.State.Pending", "待开始"),
    };

    internal static string BuildRecentLogText(IReadOnlyList<LaunchLogEntry> entries, bool preparing)
    {
        if (preparing) return L.T("Launch.Flow.WaitingLogs", "等待启动日志…");
        if (entries.Count == 0) return L.T("Launch.Flow.NoLogs", "暂无日志");
        var builder = new StringBuilder();
        int start = Math.Max(0, entries.Count - 4);
        for (int i = start; i < entries.Count; i++)
        {
            if (builder.Length > 0) builder.Append('\n');
            builder.Append(FormatLogLine(entries[i]));
        }
        return builder.ToString();
    }

    internal static string FormatLogLine(LaunchLogEntry entry)
    {
        string mark = entry.Level switch
        {
            LaunchLogLevel.Error => "✕",
            LaunchLogLevel.Warning => "!",
            LaunchLogLevel.Success => "✓",
            _ => "·",
        };
        return string.Format(CultureInfo.InvariantCulture, "{0} [{1:0.0}s] {2}", mark, entry.Elapsed.TotalSeconds, entry.Text);
    }

    private void ToggleExpanded()
    {
        if (_phase != LaunchFlowPhase.Running) return;
        _expanded = !_expanded;
        Refresh();
    }

    private void DismissFailure()
    {
        if (_phase != LaunchFlowPhase.Failed) return;
        _phase = LaunchFlowPhase.Hidden;
        _expanded = false;
        SyncPresentation();
    }

    private void OpenLogDialog()
    {
        Shell.Dialog(LaunchLogDialogContent.Build(), L.T("Launch.Flow.LogTitle", "启动日志"));
    }

    private void OpenGameFolder()
    {
        LaunchShellActions.OpenExistingFolder(LaunchProgress.Shared.GameDirectory);
    }

    private static void OnUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
    }
}

/// <summary>启动浮层 / 失败弹窗共用的本地化提示与阶段标题查询。</summary>
public static class LaunchFailureGuidance
{
    public static string StageTitle(string? stageId)
    {
        if (string.IsNullOrWhiteSpace(stageId)) return string.Empty;
        foreach (LaunchStage stage in LaunchProgress.Shared.Stages)
        {
            if (string.Equals(stage.Id, stageId, StringComparison.OrdinalIgnoreCase)) return stage.Title;
        }
        return L.T("Launch.Stage." + stageId + ".Title", stageId);
    }

    public static string SuggestionFor(string? stageId)
    {
        string key = string.IsNullOrWhiteSpace(stageId)
            ? "Launch.Flow.Suggestion.default"
            : "Launch.Flow.Suggestion." + stageId;
        return L.T(key, FallbackSuggestion(stageId));
    }

    private static string FallbackSuggestion(string? stageId) => stageId switch
    {
        "verify" => "请到实例页确认版本配置与游戏目录完整后重试。",
        "download" => "检查网络连接与磁盘空间后重试；下载支持断点续传。",
        "natives" => "确认游戏目录可写、磁盘空间充足，然后重试。",
        "java" => "确认 Java 运行时可用，或让启动器重新下载所需 Java 后重试。",
        "arguments" => "检查实例配置与启动参数，确认后重试。",
        "process" => "确认 java.exe 可以执行、安全软件未拦截，然后重试。",
        "window" => "查看最近日志与崩溃分析，确认显卡驱动与游戏文件完整后重试。",
        _ => "请查看日志定位原因，确认实例配置与游戏目录后重试。",
    };
}

/// <summary>
/// 启动日志弹窗：最近日志全文 + 复制 / 打开日志文件夹 / 分享到 mclo.gs / 关闭。
/// 分享会公开上传：先说明并让用户确认，确认后才上传；上传中显示进度并禁用操作；
/// 成功后展示可复制 / 可打开的分享链接，失败给出可读原因并可重试。
/// </summary>
public static class LaunchLogDialogContent
{
    public static Control Build() => Build(
        McloGsService.Shared,
        LaunchProgress.Shared.LogEntries,
        LaunchProgress.Shared.Elapsed.TotalSeconds);

    internal static Control Build(McloGsService shareService, IReadOnlyList<LaunchLogEntry> entries, double elapsedSeconds = 0)
    {
        ArgumentNullException.ThrowIfNull(shareService);
        ArgumentNullException.ThrowIfNull(entries);
        string text = BuildLogText(entries);
        bool hasLogs = entries.Count > 0;

        IBrush textBrush = ThemeTokens.Brush("NekoTextBrush");
        IBrush muted = ThemeTokens.Brush("NekoMutedBrush");

        const double LogScrollMaxHeight = 400;
        // 分享面板展开后（公开说明 + 确认/结果/重试按钮）需要约 130px 高度；
        // 紧凑窗口（720p 或高缩放）里把日志区上限收紧，避免把底部操作按钮顶出卡片被裁切。
        const double LogScrollMaxHeightWithShare = 240;

        var panel = new StackPanel { Width = 620, Spacing = 12 };

        TextBlock subtitle = new()
        {
            Text = L.T("Launch.Flow.LogSubtitle", "本次启动共 {0} 条日志 · 用时 {1:0.0}s",
                entries.Count, elapsedSeconds),
            FontSize = 12,
            Foreground = muted,
            TextWrapping = TextWrapping.Wrap,
        };
        panel.Children.Add(subtitle);

        var scroll = new ScrollViewer
        {
            MaxHeight = LogScrollMaxHeight,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new Border
            {
                Background = ThemeTokens.Brush("NekoFieldSoftBrush"),
                BorderBrush = ThemeTokens.Brush("NekoBorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = UiShapes.Card,
                Padding = new Thickness(12, 10),
                Child = new TextBlock
                {
                    Text = text,
                    FontFamily = ThemeTokens.MonoFont,
                    FontSize = 11,
                    LineHeight = 17,
                    Foreground = textBrush,
                    TextWrapping = TextWrapping.Wrap,
                },
            },
        };
        panel.Children.Add(scroll);

        // ── 分享到 mclo.gs：确认公开上传 → 上传中 → 成功链接 / 失败重试 ─────────────
        TextBlock noticeText = new()
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5,
            LineHeight = 20,
            Foreground = ThemeTokens.Brush("NekoWarningBrush"),
        };
        noticeText.Name = "LaunchLogShareNotice";

        Border noticeCard = new()
        {
            Background = ThemeTokens.Brush("NekoWarningSoftBrush"),
            BorderBrush = ThemeTokens.Brush("NekoWarningBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = UiShapes.Card,
            Padding = new Thickness(12, 10),
            Child = noticeText,
        };

        ProgressBar shareProgress = new()
        {
            IsIndeterminate = true,
            Width = 160,
            Height = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        shareProgress.Name = "LaunchLogShareProgress";

        TextBlock uploadingText = new()
        {
            Text = L.T("Launch.Flow.ShareUploading", "正在上传到 mclo.gs…"),
            FontSize = 12.5,
            Foreground = muted,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        };
        uploadingText.Name = "LaunchLogShareUploadingText";

        var uploadingRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            IsVisible = false,
            Children = { shareProgress, uploadingText },
        };

        SelectableTextBlock shareLink = new()
        {
            Text = string.Empty,
            FontFamily = ThemeTokens.MonoFont,
            FontSize = 12,
            Foreground = textBrush,
            TextWrapping = TextWrapping.Wrap,
        };
        shareLink.Name = "LaunchLogShareLink";

        var linkCard = new Border
        {
            Background = ThemeTokens.Brush("NekoFieldSoftBrush"),
            BorderBrush = ThemeTokens.Brush("NekoBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = UiShapes.Card,
            Padding = new Thickness(12, 9),
            IsVisible = false,
            Child = shareLink,
        };

        // 用 MofuDialog 的 Primary / Secondary / Cancel 创建按钮（图标 + 文字由弹窗按钮统一样式负责），按语义指定左侧图标。
        Button confirmShare = MofuDialog.Primary(L.T("Launch.Flow.ShareConfirm", "确认公开上传"), () => { }, DialogIcon.Upload);
        confirmShare.Name = "LaunchLogConfirmShareButton";
        Button cancelShare = MofuDialog.Secondary(L.T("Launch.Flow.ShareCancel", "取消"), () => { }, DialogIcon.Close);
        cancelShare.Name = "LaunchLogCancelShareButton";
        Button retryShare = MofuDialog.Primary(L.T("Launch.Failed.Retry", "重试"), () => { }, DialogIcon.Refresh);
        retryShare.Name = "LaunchLogRetryShareButton";
        Button copyLink = MofuDialog.Primary(L.T("Launch.Flow.ShareCopyLink", "复制链接"), () => { }, DialogIcon.Copy);
        copyLink.Name = "LaunchLogCopyLinkButton";
        Button openLink = MofuDialog.Secondary(L.T("Launch.Flow.ShareOpenLink", "打开链接"), () => { }, DialogIcon.ArrowRight);
        openLink.Name = "LaunchLogOpenLinkButton";

        var shareActions = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            ItemSpacing = 10,
            LineSpacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancelShare, openLink, retryShare, confirmShare, copyLink },
        };

        var sharePanel = new StackPanel
        {
            Spacing = 8,
            IsVisible = false,
            Children = { noticeCard, uploadingRow, linkCard, shareActions },
        };
        panel.Children.Add(sharePanel);

        var buttons = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            ItemSpacing = 10,
            LineSpacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 4, 0, 0),
        };

        Button share = MofuDialog.Primary(L.T("Launch.Flow.ShareButton", "分享到 mclo.gs"), () => { }, DialogIcon.Upload);
        share.Name = "LaunchLogShareButton";
        buttons.Children.Add(share);

        Button copy = MofuDialog.Secondary(L.T("Launch.Flow.CopyLogs", "复制日志"), () => { }, DialogIcon.Copy);
        copy.Name = "LaunchLogCopyButton";
        copy.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(copy)?.Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync(text);
                Shell.Toast(L.T("Launch.Flow.LogCopied", "已复制启动日志"));
            }
            else
            {
                Shell.Toast(L.T("Launch.Flow.NoClipboard", "剪贴板不可用"));
            }
        };
        buttons.Children.Add(copy);

        Button folder = MofuDialog.Secondary(L.T("Launch.Flow.OpenLogFolder", "打开日志文件夹"), () => { }, DialogIcon.Folder);
        folder.Name = "LaunchLogFolderButton";
        folder.Click += (_, _) => LaunchShellActions.OpenLogFolder();
        buttons.Children.Add(folder);

        Button close = MofuDialog.Cancel(L.T("Launch.Failed.Close", "关闭"), () => { });
        close.Name = "LaunchLogCloseButton";
        close.Click += (_, _) => MofuDialog.Close(buttons);
        buttons.Children.Add(close);
        panel.Children.Add(buttons);

        bool uploading = false;
        bool canShare = hasLogs;
        int uploadAttempt = 0;
        string shareUrl = string.Empty;

        void SetNotice(string tone, string message)
        {
            noticeCard.Background = ThemeTokens.Brush(tone + "SoftBrush");
            noticeCard.BorderBrush = ThemeTokens.Brush(tone + "Brush");
            noticeText.Foreground = ThemeTokens.Brush(tone + "Brush");
            noticeText.Text = message;
        }

        void SetActionsEnabled(bool enabled)
        {
            share.IsEnabled = enabled && canShare;
            copy.IsEnabled = enabled;
            folder.IsEnabled = enabled;
        }

        void ApplyIdle()
        {
            scroll.MaxHeight = LogScrollMaxHeight;
            uploading = false;
            shareUrl = string.Empty;
            shareLink.Text = string.Empty;
            sharePanel.IsVisible = false;
            SetActionsEnabled(true);
        }

        void ApplyConfirm()
        {
            scroll.MaxHeight = LogScrollMaxHeightWithShare;
            uploading = false;
            shareUrl = string.Empty;
            shareLink.Text = string.Empty;
            SetNotice("NekoWarning", L.T("Launch.Flow.ShareNotice", "日志将公开上传到 mclo.gs，任何获得链接的人都能查看。上传前会自动脱敏令牌、密码与本机用户名，但仍请确认日志中没有不希望公开的内容。"));
            linkCard.IsVisible = false;
            uploadingRow.IsVisible = false;
            cancelShare.IsVisible = true;
            cancelShare.IsEnabled = true;
            confirmShare.IsVisible = true;
            confirmShare.IsEnabled = true;
            retryShare.IsVisible = false;
            copyLink.IsVisible = false;
            openLink.IsVisible = false;
            sharePanel.IsVisible = true;
            share.IsEnabled = false;
            copy.IsEnabled = true;
            folder.IsEnabled = true;
        }

        void ApplyUploading()
        {
            scroll.MaxHeight = LogScrollMaxHeightWithShare;
            uploading = true;
            SetNotice("NekoWarning", L.T("Launch.Flow.ShareNotice", "日志将公开上传到 mclo.gs，任何获得链接的人都能查看。上传前会自动脱敏令牌、密码与本机用户名，但仍请确认日志中没有不希望公开的内容。"));
            uploadingRow.IsVisible = true;
            linkCard.IsVisible = false;
            cancelShare.IsVisible = true;
            cancelShare.IsEnabled = false;
            confirmShare.IsVisible = true;
            confirmShare.IsEnabled = false;
            retryShare.IsVisible = false;
            copyLink.IsVisible = false;
            openLink.IsVisible = false;
            sharePanel.IsVisible = true;
            SetActionsEnabled(false);
        }

        void ApplySuccess(McloGsShareResult result)
        {
            scroll.MaxHeight = LogScrollMaxHeightWithShare;
            uploading = false;
            shareUrl = result.Url;
            shareLink.Text = result.Url;
            linkCard.IsVisible = true;
            uploadingRow.IsVisible = false;
            SetNotice("NekoSuccess", L.T("Launch.Flow.ShareSuccess", "日志已公开上传到 mclo.gs，可用下面的链接分享："));
            cancelShare.IsVisible = false;
            confirmShare.IsVisible = false;
            retryShare.IsVisible = false;
            copyLink.IsVisible = true;
            copyLink.IsEnabled = true;
            openLink.IsVisible = true;
            openLink.IsEnabled = true;
            sharePanel.IsVisible = true;
            share.IsEnabled = false;
            copy.IsEnabled = true;
            folder.IsEnabled = true;
        }

        void ApplyError(string message)
        {
            scroll.MaxHeight = LogScrollMaxHeightWithShare;
            uploading = false;
            shareUrl = string.Empty;
            shareLink.Text = string.Empty;
            linkCard.IsVisible = false;
            uploadingRow.IsVisible = false;
            SetNotice("NekoDanger", L.T("Launch.Flow.ShareFailed", "分享失败：{0}", message));
            cancelShare.IsVisible = true;
            cancelShare.IsEnabled = true;
            confirmShare.IsVisible = false;
            retryShare.IsVisible = canShare;
            retryShare.IsEnabled = canShare;
            copyLink.IsVisible = false;
            openLink.IsVisible = false;
            sharePanel.IsVisible = true;
            share.IsEnabled = canShare;
            copy.IsEnabled = true;
            folder.IsEnabled = true;
        }

        async Task UploadAsync()
        {
            if (uploading) return;
            if (!canShare)
            {
                ApplyError(L.T("Launch.Flow.ShareErrorEmpty", "暂无日志可分享，请先启动一次游戏后再试。"));
                return;
            }

            int attempt = ++uploadAttempt;
            ApplyUploading();
            McloGsShareResult result;
            try
            {
                // 上传的是 BuildLogText 生成的本次启动日志，McloGsService 会先脱敏再发给 mclo.gs。
                result = await shareService.ShareAsync(text);
            }
            catch (Exception error)
            {
                result = McloGsShareResult.Failed(McloGsShareErrorKind.Network, error.Message);
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (attempt != uploadAttempt) return;
                if (result.Success) ApplySuccess(result);
                else ApplyError(DescribeShareError(result));
            });
        }

        share.Click += (_, _) =>
        {
            if (uploading || !canShare) return;
            ApplyConfirm();
        };
        confirmShare.Click += (_, _) => _ = UploadAsync();
        retryShare.Click += (_, _) => _ = UploadAsync();
        cancelShare.Click += (_, _) => ApplyIdle();
        copyLink.Click += async (_, _) =>
        {
            if (string.IsNullOrEmpty(shareUrl)) return;
            if (TopLevel.GetTopLevel(copyLink)?.Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync(shareUrl);
                Shell.Toast(L.T("Launch.Flow.ShareLinkCopied", "已复制分享链接"));
            }
            else
            {
                Shell.Toast(L.T("Launch.Flow.NoClipboard", "剪贴板不可用"));
            }
        };
        openLink.Click += (_, _) =>
        {
            if (string.IsNullOrEmpty(shareUrl)) return;
            if (!OpenLinkBrowser.TryOpen(shareUrl, out string error))
            {
                Shell.Toast(L.T("Launch.Flow.ShareOpenFailed", "无法打开链接：{0}", error));
            }
        };

        ApplyIdle();
        if (!canShare)
        {
            share.IsEnabled = false;
            ToolTip.SetTip(share, L.T("Launch.Flow.ShareErrorEmpty", "暂无日志可分享，请先启动一次游戏后再试。"));
        }

        return panel;
    }

    /// <summary>把 mclo.gs 客户端的错误分类翻译成用户可读的本地化提示。</summary>
    private static string DescribeShareError(McloGsShareResult result)
    {
        switch (result.ErrorKind)
        {
            case McloGsShareErrorKind.EmptyContent:
                return L.T("Launch.Flow.ShareErrorEmpty", "暂无日志可分享，请先启动一次游戏后再试。");
            case McloGsShareErrorKind.TooLarge:
                return L.T("Launch.Flow.ShareErrorTooLarge", "日志超过 mclo.gs 限制（最大 10 MiB / 25,000 行），无法分享。");
            case McloGsShareErrorKind.Timeout:
                return L.T("Launch.Flow.ShareErrorTimeout", "连接 mclo.gs 超时，请检查网络后重试。");
            case McloGsShareErrorKind.RateLimited:
                return L.T("Launch.Flow.ShareErrorRateLimited", "上传过于频繁，请稍等片刻后重试。");
            case McloGsShareErrorKind.Rejected when !string.IsNullOrWhiteSpace(result.Error):
                return L.T("Launch.Flow.ShareErrorRejected", "mclo.gs 拒绝了本次上传：{0}", result.Error);
            case McloGsShareErrorKind.Rejected:
            case McloGsShareErrorKind.HttpError:
                return L.T("Launch.Flow.ShareErrorHttp", "mclo.gs 暂时不可用（HTTP {0}），请稍后重试。", result.StatusCode);
            case McloGsShareErrorKind.InvalidResponse:
                return L.T("Launch.Flow.ShareErrorInvalidResponse", "mclo.gs 返回了无法识别的响应，请稍后重试。");
            case McloGsShareErrorKind.Network:
            default:
                return L.T("Launch.Flow.ShareErrorNetwork", "无法连接到 mclo.gs，请检查网络连接后重试。");
        }
    }

    internal static string BuildLogText(IReadOnlyList<LaunchLogEntry> entries)
    {
        if (entries.Count == 0) return L.T("Launch.Flow.NoLogs", "暂无日志");
        var builder = new StringBuilder();
        foreach (LaunchLogEntry entry in entries)
        {
            if (builder.Length > 0) builder.Append('\n');
            builder.Append(LaunchFlowOverlay.FormatLogLine(entry));
        }
        return builder.ToString();
    }
}

/// <summary>打开目录 / 日志文件夹的系统入口（失败静默，不影响启动流程）。</summary>
internal static class LaunchShellActions
{
    public static void OpenExistingFolder(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return;
        OpenExplorer(directory);
    }

    public static void OpenLogFolder()
    {
        try
        {
            Directory.CreateDirectory(LogWrite.LogDirectory);
        }
        catch
        {
        }
        if (Directory.Exists(LogWrite.LogDirectory)) OpenExplorer(LogWrite.LogDirectory);
    }

    private static void OpenExplorer(string directory)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{directory}\"") { UseShellExecute = true });
        }
        catch
        {
        }
    }
}
