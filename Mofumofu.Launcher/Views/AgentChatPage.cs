using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Agent;
using Mofumofu.Launcher.Services.Agent.Mcp;
using NekoUI.Controls;
using NekoUI.Services;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

/// <summary>
/// MofuAgent 聊天页。布局：
/// 顶栏（标题 / 状态 / 供应商与模型 / 新对话 / 检查器开关 / 设置）
/// + 三栏主体：可折叠会话栏、居中消息流 + 悬浮输入卡、右侧检查器。
///
/// 界面全部在代码里搭建，样式走 Styles/AgentChatStyles.axaml 的 ag-* 与 md-* 类。
/// 设置已经并入启动器「设置」页的 MofuAgent 分栏，这里只订阅
/// <see cref="AgentSettingsStore.SettingsSaved"/> 与 <see cref="AgentMcp.Changed"/> 刷新。
/// </summary>
public partial class AgentChatPage : UserControl
{
    private sealed class MessageRow
    {
        public AgentMessage Message = null!;
        public Border Root = null!;
        public StackPanel Body = null!;
        public List<string> ToolKeys { get; } = new();
    }

    private readonly AgentSettings _settings = AgentSettingsStore.Load();
    private readonly AgentSession _session;
    private readonly Dictionary<AgentMessage, MessageRow> _rows = new();
    private readonly Dictionary<string, TextBlock> _toolStatus = new(StringComparer.Ordinal);
    private readonly HashSet<AgentMessage> _dirty = new();
    private readonly DispatcherTimer _streamTimer;

    private CancellationTokenSource? _run;
    private AgentTaskDraft? _pendingTask;
    private Control? _emptyState;
    private bool _suppressProviderEvents;

    private Grid _body = null!;
    private Control _sidebar = null!;
    private Control _sidebarExpanded = null!;
    private Control _sidebarRail = null!;
    private ComboBox _providerBox = null!;
    private ComboBox _modelBox = null!;
    private TextBox _searchBox = null!;
    private StackPanel _sessionList = null!;
    private StackPanel _messageHost = null!;
    private ScrollViewer _scroller = null!;
    private TextBox _input = null!;
    private Button _sendButton = null!;
    private Button _stopButton = null!;
    private Button _modeButton = null!;
    private ComboBox _approvalBox = null!;
    private bool _suppressApprovalEvents;
    private TextBlock _modeText = null!;
    private TextBlock _stateText = null!;
    private TextBlock _estimateText = null!;
    private Border _taskCard = null!;
    private TextBlock _taskText = null!;
    private Border _planCard = null!;
    private TextBlock _planTitle = null!;
    private TextBlock _planProgress = null!;
    private StackPanel _planSteps = null!;
    private NekoCard _inspector = null!;
    private ProgressBar _contextBar = null!;
    private TextBlock _contextText = null!;
    private TextBlock _contextDetail = null!;
    private TextBlock _usageText = null!;
    private TextBlock _providerText = null!;
    private StackPanel _toolList = null!;
    private StackPanel _mcpList = null!;
    private TextBlock _memoryText = null!;

    public AgentChatPage()
    {
        _settings.EnsureProvider();
        _session = new AgentSession(_settings)
        {
            AskHandler = PromptUserAsync,
            ConfirmHandler = ApproveToolAsync,
        };

        _streamTimer = AmbientTimers.Create(TimeSpan.FromMilliseconds(70));
        _streamTimer.Tick += (_, _) => FlushStreaming();

        BuildUi();
        HookSession();

        AgentSettingsStore.SettingsSaved += OnSettingsSaved;
        AgentMcp.Changed += OnMcpChanged;
        DetachedFromVisualTree += (_, _) =>
        {
            AgentSettingsStore.SettingsSaved -= OnSettingsSaved;
            AgentMcp.Changed -= OnMcpChanged;
        };

        RestoreConversation();
        RefreshSessions();
        RefreshProviderBoxes();
        SyncLayout();
        SyncModeUi();
        SyncInspector();
        UpdateBusy();

        // MCP 服务器在后台连：连上以后 AgentMcp.Changed 会把工具与状态刷进检查器。
        _ = AgentMcp.RefreshAsync(_settings);
    }

    /// <summary>由启动器其它页面投递一个只读诊断任务；成功载入并开跑时返回 true。</summary>
    public bool TryPrepareTask(AgentTaskDraft task)
    {
        if (_session.IsBusy) return false;
        if (_session.Conversation.Messages.Count > 0) BeginConversation();

        _pendingTask = task;
        _taskText.Text = task.Context;
        _taskCard.IsVisible = true;
        _input.Text = task.Prompt;
        _input.Focus();
        Send();
        return true;
    }

    // ---------- 界面搭建 ----------

    private void BuildUi()
    {
        Background = Brushes.Transparent;
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        root.Children.Add(BuildTopBar());

        _body = new Grid { ColumnDefinitions = new ColumnDefinitions("264,*,Auto"), ColumnSpacing = 12 };
        _sidebar = BuildSidebar();
        Control chat = BuildChat();
        _inspector = BuildInspector();
        Grid.SetColumn(chat, 1);
        Grid.SetColumn(_inspector, 2);
        _body.Children.Add(_sidebar);
        _body.Children.Add(chat);
        _body.Children.Add(_inspector);
        Grid.SetRow(_body, 1);
        root.Children.Add(_body);

        Content = root;
    }

    private Control BuildTopBar()
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            Height = 48,
            Margin = new Thickness(0, 0, 0, 10),
        };
        Button backButton = IconButton("IconArrowLeft", L.T("Agent.Chat.Back", "返回桌面"), () => Shell.BackToDesktop());
        backButton.Name = "AgentBackButton";
        // 与其他页面左上角返回按钮一致：不透明底 + 可见描边，避免页面背景透出后只剩一个隐约的箭头。
        backButton.Classes.Add("page-back");
        grid.Children.Add(backButton);

        var title = new StackPanel
        {
            Spacing = 1,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(11, 0, 12, 0),
        };
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        line.Children.Add(new TextBlock { Text = "MofuAgent", FontSize = 20, FontWeight = FontWeight.Bold });
        var badge = new Border
        {
            Padding = new Thickness(5, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Background = ThemeTokens.Brush("NekoAccentSoftBrush"),
            BorderBrush = ThemeTokens.Brush("NekoAccentLineBrush"),
            BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                Text = "AGENT",
                FontSize = 8.5,
                FontWeight = FontWeight.Bold,
                LetterSpacing = 1.2,
                Foreground = ThemeTokens.Brush("NekoAccentBrush"),
            },
        };
        UiShapes.BindCorner(badge, Border.CornerRadiusProperty, "ShapeChip");
        line.Children.Add(badge);
        title.Children.Add(line);
        _stateText = Muted(L.T("Agent.Chat.Ready", "就绪"), 11);
        title.Children.Add(_stateText);
        Grid.SetColumn(title, 1);
        grid.Children.Add(title);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _providerBox = new ComboBox { Classes = { "ag-field" }, Width = 148, Height = 30, VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(_providerBox, L.T("Agent.Chat.Provider", "供应商"));
        _providerBox.SelectionChanged += HandleProviderPicked;
        _modelBox = new ComboBox { Classes = { "ag-field" }, Width = 160, Height = 30, VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(_modelBox, L.T("Agent.Chat.Model", "模型"));
        _modelBox.SelectionChanged += HandleModelPicked;
        actions.Children.Add(_providerBox);
        actions.Children.Add(_modelBox);
        actions.Children.Add(IconButton("IconPlus", L.T("Agent.Chat.New", "新对话"), BeginConversation));
        actions.Children.Add(IconButton("IconFluentGrid", L.T("Agent.Chat.Inspector", "显示或隐藏检查器"), ToggleInspector));
        actions.Children.Add(IconButton("IconFluentSettings", L.T("Agent.Chat.Settings", "MofuAgent 设置"), OpenSettings));
        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);

        return grid;
    }

    private Control BuildSidebar()
    {
        var card = Card(10);
        var host = new Grid();

        var expanded = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*"), RowSpacing = 8 };

        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
        head.Children.Add(Label(L.T("Agent.Chat.Sessions", "会话")));
        var add = IconButton("IconPlus", L.T("Agent.Chat.New", "新对话"), BeginConversation);
        Grid.SetColumn(add, 1);
        head.Children.Add(add);
        var collapse = IconButton("IconFluentList", L.T("Agent.Chat.Collapse", "收起会话栏"), ToggleSidebar);
        Grid.SetColumn(collapse, 2);
        head.Children.Add(collapse);
        expanded.Children.Add(head);

        _searchBox = new TextBox
        {
            Classes = { "ag-field" },
            PlaceholderText = L.T("Agent.Chat.Search", "搜索会话"),
        };
        _searchBox.TextChanged += (_, _) => RefreshSessions();
        Grid.SetRow(_searchBox, 1);
        expanded.Children.Add(_searchBox);

        _sessionList = new StackPanel { Spacing = 3 };
        var scroll = new ScrollViewer
        {
            Content = _sessionList,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        Grid.SetRow(scroll, 2);
        expanded.Children.Add(scroll);

        var rail = new StackPanel
        {
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
        };
        rail.Children.Add(IconButton("IconPlus", L.T("Agent.Chat.New", "新对话"), BeginConversation));
        rail.Children.Add(IconButton("IconFluentList", L.T("Agent.Chat.Expand", "展开会话栏"), ToggleSidebar));

        _sidebarExpanded = expanded;
        _sidebarRail = rail;
        host.Children.Add(expanded);
        host.Children.Add(rail);

        card.Content = host;
        return card;
    }

    private Control BuildChat()
    {
        var panel = Card(0);
        var grid = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };

        _messageHost = new StackPanel { Spacing = 12 };
        var centered = new Border
        {
            MaxWidth = 880,
            HorizontalAlignment = HorizontalAlignment.Center,
            Padding = new Thickness(18, 16),
            Child = _messageHost,
        };
        _scroller = new ScrollViewer
        {
            Content = centered,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        _scroller.PropertyChanged += (_, args) =>
        {
            if (args.Property.Name == nameof(ScrollViewer.Viewport)) UpdateEmptyStateHeight();
        };
        grid.Children.Add(_scroller);

        Control composer = BuildComposer();
        Grid.SetRow(composer, 1);
        grid.Children.Add(composer);

        panel.Content = grid;
        return panel;
    }

    private Control BuildComposer()
    {
        var border = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            BorderBrush = ThemeTokens.Brush("NekoBorderBrush"),
            Padding = new Thickness(14, 10),
        };

        var stack = new StackPanel { Spacing = 8 };

        _planTitle = new TextBlock { Classes = { "ag-label" }, TextWrapping = TextWrapping.Wrap };
        _planProgress = Muted(string.Empty, 10.5);
        _planProgress.VerticalAlignment = VerticalAlignment.Center;
        _planSteps = new StackPanel { Spacing = 2 };
        var planHead = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        planHead.Children.Add(_planTitle);
        Grid.SetColumn(_planProgress, 1);
        planHead.Children.Add(_planProgress);
        _planCard = new Border
        {
            Classes = { "ag-tool-card" },
            IsVisible = false,
            Child = new StackPanel
            {
                Spacing = 4,
                Children = { planHead, _planSteps },
            },
        };
        stack.Children.Add(_planCard);

        _taskText = new TextBlock { Classes = { "ag-mono" }, TextWrapping = TextWrapping.Wrap, MaxHeight = 130 };
        _taskCard = new Border
        {
            Classes = { "ag-tool-card" },
            IsVisible = false,
            Child = new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    Label(L.T("Agent.Chat.TaskInfo", "随任务附带的资料")),
                    _taskText,
                },
            },
        };
        stack.Children.Add(_taskCard);

        var inputHost = new Border { Classes = { "ag-composer" } };
        _input = new TextBox
        {
            Classes = { "ag-field", "ag-composer-input" },
            // AcceptsReturn 必须保持 false：TextBox 对回车的处理是类处理，
            // 一旦 AcceptsReturn=true，基类会先插入换行并把事件标记成 Handled，
            // 下面挂的 KeyDown 处理器就再也收不到回车（Enter 永远发不出去）。
            // Shift+Enter 的换行由 OnInputKeyDown 自己插。
            AcceptsReturn = false,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 46,
            MaxHeight = 170,
            PlaceholderText = L.T("Agent.Chat.Placeholder", "说点什么..."),
        };
        _input.KeyDown += OnInputKeyDown;
        _input.TextChanged += (_, _) => UpdateEstimate();
        inputHost.Child = _input;
        stack.Children.Add(inputHost);

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(IconButton("IconFluentDismiss", L.T("Agent.Chat.Clear", "清空当前会话"), ClearConversation));
        left.Children.Add(IconButton("IconFluentArrowClockwise", L.T("Agent.Chat.Regenerate", "重新生成上一条回答"), Regenerate));
        left.Children.Add(IconButton("IconFluentHistory", L.T("Agent.Chat.Compact", "缩减发给模型的上下文"), CompactContext));

        // 模式与权限：跟输入框放在一起，切之前一眼能看到当前是 Normal 还是 Shell。
        _modeButton = new Button
        {
            Classes = { "ag-chip" },
            Height = 30,
            Padding = new Thickness(10, 0),
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _modeButton.Click += (_, _) => ToggleMode();
        left.Children.Add(_modeButton);

        _approvalBox = new ComboBox
        {
            Classes = { "ag-field" },
            Width = 132,
            Height = 30,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _approvalBox.ItemsSource = AgentApproval.All.Select(AgentApproval.Describe).ToList();
        _approvalBox.SelectionChanged += HandleApprovalPicked;
        left.Children.Add(_approvalBox);

        row.Children.Add(left);

        _estimateText = Muted(string.Empty, 10.5);
        _estimateText.VerticalAlignment = VerticalAlignment.Center;
        _estimateText.HorizontalAlignment = HorizontalAlignment.Center;
        Grid.SetColumn(_estimateText, 1);
        row.Children.Add(_estimateText);

        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        _stopButton = new Button
        {
            Classes = { "ghost" },
            Content = L.T("Agent.Chat.Stop", "停止"),
            Height = 32,
            IsVisible = false,
        };
        _stopButton.Click += (_, _) => Stop();
        _sendButton = new Button
        {
            Classes = { "primary" },
            Content = L.T("Agent.Chat.Send", "发送"),
            Height = 32,
            Padding = new Thickness(16, 0),
        };
        _sendButton.Click += (_, _) => Send();
        right.Children.Add(_stopButton);
        right.Children.Add(_sendButton);
        Grid.SetColumn(right, 2);
        row.Children.Add(right);

        stack.Children.Add(row);
        border.Child = stack;
        return border;
    }

    /// <summary>把会话里的任务计划渲染到输入框上方；步骤完成后划线、全部完成则收起标题状态。</summary>
    private void SyncPlan()
    {
        AgentPlan? plan = _session.Conversation.Plan;
        if (plan is null || plan.Steps.Count == 0)
        {
            _planCard.IsVisible = false;
            _planSteps.Children.Clear();
            return;
        }

        _planTitle.Text = string.IsNullOrWhiteSpace(plan.Title)
            ? L.T("Agent.Plan.Title", "任务计划")
            : plan.Title;
        _planProgress.Text = plan.IsComplete
            ? L.T("Agent.Plan.Done", "全部完成")
            : L.T("Agent.Plan.Progress", "{0}/{1} 步已完成", plan.Completed, plan.Steps.Count);
        _planSteps.Children.Clear();
        foreach (AgentPlanStep step in plan.Steps)
        {
            string line = (step.Done ? "☑ " : "☐ ") + step.Title;
            if (!string.IsNullOrWhiteSpace(step.Note)) line += " — " + step.Note;
            _planSteps.Children.Add(new TextBlock
            {
                Text = line,
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeTokens.Brush(step.Done ? "NekoMutedBrush" : "NekoTextBrush"),
            });
        }
        _planCard.IsVisible = true;
    }

    private NekoCard BuildInspector()
    {
        _inspector = Card(12);
        _inspector.Width = 300;
        var stack = new StackPanel { Spacing = 12 };

        stack.Children.Add(Label(L.T("Agent.Chat.Inspector.Context", "上下文占用")));
        var meter = new Border { Classes = { "ag-meter" } };
        var meterStack = new StackPanel { Spacing = 6 };
        _contextText = new TextBlock { Classes = { "ag-metric" }, Text = "-" };
        meterStack.Children.Add(_contextText);
        // 主题用 Background 画轨道、Foreground 画填充；轨道必须压成中性色，否则和填充糊成一条。
        _contextBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Height = 6,
            Value = 0,
            Background = ThemeTokens.Brush("NekoBorderBrush"),
        };
        meterStack.Children.Add(_contextBar);
        _contextDetail = new TextBlock { Classes = { "ag-mono" }, TextWrapping = TextWrapping.Wrap };
        meterStack.Children.Add(_contextDetail);
        meter.Child = meterStack;
        stack.Children.Add(meter);

        stack.Children.Add(Label(L.T("Agent.Chat.Inspector.Usage", "本轮用量")));
        _usageText = new TextBlock { Classes = { "ag-mono" }, TextWrapping = TextWrapping.Wrap };
        stack.Children.Add(_usageText);

        stack.Children.Add(Label(L.T("Agent.Chat.Inspector.Provider", "当前模型")));
        _providerText = new TextBlock { Classes = { "ag-mono" }, TextWrapping = TextWrapping.Wrap };
        stack.Children.Add(_providerText);

        stack.Children.Add(Label(L.T("Agent.Chat.Inspector.Mode", "模式与权限")));
        _modeText = new TextBlock { Classes = { "ag-mono" }, TextWrapping = TextWrapping.Wrap };
        stack.Children.Add(_modeText);

        stack.Children.Add(Label(L.T("Agent.Chat.Inspector.Tools", "本轮可用工具")));
        _toolList = new StackPanel { Spacing = 4 };
        stack.Children.Add(_toolList);

        stack.Children.Add(Label(L.T("Agent.Chat.Inspector.Mcp", "MCP 服务器")));
        _mcpList = new StackPanel { Spacing = 4 };
        stack.Children.Add(_mcpList);

        stack.Children.Add(Label(L.T("Agent.Chat.Inspector.Memory", "本地记忆")));
        var memoryRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        _memoryText = new TextBlock { Classes = { "ag-mono" }, VerticalAlignment = VerticalAlignment.Center };
        memoryRow.Children.Add(_memoryText);
        var manage = new Button
        {
            Classes = { "ghost" },
            Content = L.T("Agent.Chat.Inspector.Manage", "管理"),
            Height = 26,
            Padding = new Thickness(10, 0),
        };
        manage.Click += (_, _) => OpenSettings();
        Grid.SetColumn(manage, 1);
        memoryRow.Children.Add(manage);
        stack.Children.Add(memoryRow);

        _inspector.Content = new ScrollViewer
        {
            Content = stack,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        return _inspector;
    }

    private Control BuildEmptyState()
    {
        var panel = new StackPanel
        {
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 520,
        };
        panel.Children.Add(new TextBlock
        {
            Text = L.T("Agent.Chat.Hello", "想聊点什么？"),
            FontSize = 19,
            FontWeight = FontWeight.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
        });
        panel.Children.Add(Muted(L.T("Agent.Chat.HelloHint", "我可以查看实例、启动游戏、跳转页面，也可以直接聊 Minecraft。"), 12));

        var quickPanel = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center };
        quickPanel.Children.Add(Muted(L.T("Agent.Chat.QuickTitle", "快捷操作"), 11));
        var quick = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            MaxWidth = 520,
        };
        var instanceAction = new Button
        {
            Name = "AgentQuickInstance",
            Classes = { "ag-chip" },
            Content = L.T("Agent.Chat.QuickInstance", "体检当前实例"),
            Margin = new Thickness(0, 0, 8, 4),
        };
        ToolTip.SetTip(instanceAction, L.T("Agent.Chat.QuickInstanceTip", "读取当前实例的版本、Java、内存与模组数量，交给 MofuAgent 给出检查建议"));
        instanceAction.Click += (_, _) => RunQuickInstanceCheck();
        quick.Children.Add(instanceAction);
        var crashAction = new Button
        {
            Name = "AgentQuickCrash",
            Classes = { "ag-chip" },
            Content = L.T("Agent.Chat.QuickCrash", "诊断最近一次崩溃"),
            Margin = new Thickness(0, 0, 8, 4),
        };
        ToolTip.SetTip(crashAction, L.T("Agent.Chat.QuickCrashTip", "分析游戏目录里最新的崩溃报告与 latest.log"));
        crashAction.Click += (_, _) => _ = RunQuickCrashAsync();
        quick.Children.Add(crashAction);
        quickPanel.Children.Add(quick);
        panel.Children.Add(quickPanel);

        var chips = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            MaxWidth = 520,
        };
        foreach (string suggestion in Suggestions())
        {
            string text = suggestion;
            var chip = new Button
            {
                Classes = { "ag-chip" },
                Content = text,
                Margin = new Thickness(0, 0, 8, 8),
            };
            chip.Click += (_, _) =>
            {
                _input.Text = text;
                Send();
            };
            chips.Children.Add(chip);
        }
        panel.Children.Add(chips);

        // 空态吃满消息区视口高度，内容自己在中间，而不是贴着顶部。
        return new Border { Child = panel };
    }

    /// <summary>空态容器跟随消息区视口高度，保持垂直居中。</summary>
    private void UpdateEmptyStateHeight()
    {
        if (_emptyState is not Border host) return;
        host.MinHeight = Math.Max(0, _scroller.Viewport.Height - 32);
    }

    private static IReadOnlyList<string> Suggestions() => new[]
    {
        L.T("Agent.Chat.Suggest1", "我装了什么实例？"),
        L.T("Agent.Chat.Suggest2", "现在启动器是什么状态？"),
        L.T("Agent.Chat.Suggest3", "看看当前实例的模组"),
        L.T("Agent.Chat.Suggest4", "打开音乐页"),
        L.T("Agent.Chat.Suggest5", "看看最近的游戏日志，找找报错"),
    };

    /// <summary>快捷操作：用当前选中的实例直接生成「实例体检」任务并发送。</summary>
    private void RunQuickInstanceCheck()
    {
        if (_session.IsBusy)
        {
            Shell.Toast(L.T("Agent.Chat.Busy", "正在回复，先停止再切换会话。"));
            return;
        }

        string gameDirectory = (YamlRead.GameDirectory ?? string.Empty).Trim();
        if (gameDirectory.Length == 0)
        {
            Shell.Toast(L.T("Agent.Chat.QuickNoGameDir", "还没有设置游戏目录，请先选择游戏目录。"));
            return;
        }

        try
        {
            (InstanceInfo? instance, string instanceRoot) = FindSelectedInstance(gameDirectory);
            if (instance is null)
            {
                Shell.Toast(L.T("Agent.Chat.QuickInstanceNone", "还没有可体检的实例，请先创建一个实例。"));
                return;
            }

            AgentTaskDraft draft = LauncherAgentTasks.InspectInstance(instance, gameDirectory, instanceRoot);
            if (!TryPrepareTask(draft))
                Shell.Toast(L.T("Agent.Chat.Busy", "正在回复，先停止再切换会话。"));
        }
        catch (Exception)
        {
            Shell.Toast(L.T("Agent.Chat.QuickFailed", "无法准备这个快捷任务，请稍后再试。"));
        }
    }

    /// <summary>快捷操作：自动找最新崩溃报告和 latest.log，生成只读崩溃诊断任务。</summary>
    private async Task RunQuickCrashAsync()
    {
        if (_session.IsBusy)
        {
            Shell.Toast(L.T("Agent.Chat.Busy", "正在回复，先停止再切换会话。"));
            return;
        }

        string gameDirectory = (YamlRead.GameDirectory ?? string.Empty).Trim();
        if (gameDirectory.Length == 0)
        {
            Shell.Toast(L.T("Agent.Chat.QuickNoGameDir", "还没有设置游戏目录，请先选择游戏目录。"));
            return;
        }

        try
        {
            // 版本隔离开启时崩溃报告与 latest.log 在 versions/<选中实例>/ 下。
            string logDirectory = AgentGameDirectory.ResolveActive(gameDirectory);
            AgentTaskDraft? draft = await Task.Run(() => LauncherAgentTasks.DiagnoseLatestCrash(logDirectory));
            if (draft is null)
            {
                Shell.Toast(L.T("Agent.Chat.QuickCrashNone", "还没有找到崩溃报告；也可以让我看看 latest.log。"));
                return;
            }

            if (!TryPrepareTask(draft))
                Shell.Toast(L.T("Agent.Chat.Busy", "正在回复，先停止再切换会话。"));
        }
        catch (Exception)
        {
            Shell.Toast(L.T("Agent.Chat.QuickFailed", "无法准备这个快捷任务，请稍后再试。"));
        }
    }

    /// <summary>优先取启动器里选中的实例；没有选中/记录失效时取最近改动的实例。</summary>
    internal static (InstanceInfo? Instance, string Root) FindSelectedInstance(string gameDirectory)
    {
        try
        {
            string versionsRoot = Path.Combine(gameDirectory, "versions");
            string? id = AgentGameDirectory.FindSelectedInstanceId(gameDirectory);
            if (string.IsNullOrWhiteSpace(id)) return (null, gameDirectory);

            InstanceFacts? facts = InstanceCatalog.ReadInstanceFacts(gameDirectory, id);
            if (facts is null) return (null, gameDirectory);
            string root = YamlRead.DefaultVersionIsolation ? Path.Combine(versionsRoot, id) : gameDirectory;
            var instance = new InstanceInfo(id, id, facts.Version, facts.Loader, string.Empty, string.Empty,
                string.Empty, string.Empty, 0, facts.ModCount, 0);
            return (instance, root);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return (null, gameDirectory);
        }
    }

    private static Button IconButton(string kind, string tip, Action onClick)
    {
        var button = new Button
        {
            Classes = { "icon" },
            Width = 30,
            Height = 30,
            VerticalAlignment = VerticalAlignment.Center,
            Content = new IconParkIcon { Kind = kind, Width = 14, Height = 14 },
        };
        ToolTip.SetTip(button, tip);
        button.Click += (_, _) => onClick();
        return button;
    }

    private static Button MiniIcon(string kind, string tip, Action onClick)
    {
        var button = new Button
        {
            Classes = { "icon" },
            Width = 22,
            Height = 22,
            Padding = new Thickness(0),
            Content = new IconParkIcon { Kind = kind, Width = 12, Height = 12 },
        };
        ToolTip.SetTip(button, tip);
        button.Click += (_, _) => onClick();
        return button;
    }

    private static TextBlock Muted(string text, double size = 11) => new()
    {
        Text = text,
        FontSize = size,
        TextWrapping = TextWrapping.Wrap,
        Foreground = ThemeTokens.Brush("NekoMutedBrush"),
    };

    private static TextBlock Label(string text) => new() { Classes = { "ag-label" }, Text = text };

    /// <summary>面板卡片：走 NekoCard 的圆角裁剪与全局毛玻璃，底色 / 描边由主题令牌接管。</summary>
    private static NekoCard Card(double padding)
    {
        var card = new NekoCard { Padding = new Thickness(padding) };
        card.Loaded += (_, _) => GlassEffects.ApplyToCard(card);
        return card;
    }

    /// <summary>可折叠细节：NekoExpander 自带 0.5s 高度动画与箭头旋转。</summary>
    private static NekoExpander Details(string header, Control content, bool expanded = false) => new()
    {
        Header = new TextBlock
        {
            Text = header,
            FontSize = 11.5,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
        },
        IsExpanded = expanded,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        Content = content,
    };

    /// <summary>图标 + 文字的小胶囊：消息时间、token 数、工具风险等级这类短标签。</summary>
    private static NekoCapsule Capsule(string text, string icon) => new() { Text = text, IconKind = icon };

    /// <summary>带严重级别的提示条：系统消息与检查器里的空状态。</summary>
    private static NekoInfoBar Info(string text, NekoInfoBarSeverity severity) => new()
    {
        Severity = severity,
        Content = new TextBlock
        {
            Text = text,
            FontSize = 12.5,
            LineHeight = 20,
            TextWrapping = TextWrapping.Wrap,
        },
    };

    // ---------- 会话事件 ----------

    private void HookSession()
    {
        _session.MessageAdded += message => Post(() => AddMessage(message, scroll: true));
        _session.MessageUpdated += message => Post(() =>
        {
            if (!_rows.TryGetValue(message, out MessageRow? row)) return;
            RenderRow(row);
            ScrollToEnd();
        });
        _session.MessagesReset += () => Post(RebuildMessages);
        _session.TextDelta += _ => Post(MarkStreaming);
        _session.ReasoningDelta += _ => Post(MarkStreaming);
        _session.ToolStarted += call => Post(() =>
            SetToolStatus(call.Id, L.T("Agent.Tool.Running", "执行中…"), null));
        _session.ToolFinished += (call, content, isError, elapsed) => Post(() =>
            SetToolStatus(call.Id,
                (isError ? L.T("Agent.Tool.Failed", "失败") : L.T("Agent.Tool.Done", "完成")) +
                " · " + (int)Math.Max(1, elapsed.TotalMilliseconds) + " ms",
                isError));
        _session.StateChanged += (state, detail) => Post(() => UpdateState(state, detail));
        _session.UsageChanged += () => Post(SyncInspector);
        _session.PlanChanged += () => Post(SyncPlan);
        _session.Notice += text => Post(() => Shell.Toast(text));
    }

    private static void Post(Action action) => Dispatcher.UIThread.Post(action);

    private void MarkStreaming()
    {
        List<AgentMessage> messages = _session.Conversation.Messages;
        for (int i = messages.Count - 1; i >= 0; i--)
        {
            if (messages[i].Role != AgentRole.Assistant) continue;
            _dirty.Add(messages[i]);
            break;
        }

        if (!_streamTimer.IsEnabled) _streamTimer.Start();
    }

    private void FlushStreaming()
    {
        if (_dirty.Count == 0)
        {
            _streamTimer.Stop();
            return;
        }

        foreach (AgentMessage message in _dirty.ToList())
            if (_rows.TryGetValue(message, out MessageRow? row))
                RenderRow(row);

        _dirty.Clear();
        ScrollToEnd();
    }

    // ---------- 消息渲染 ----------

    private void RebuildMessages()
    {
        _rows.Clear();
        _toolStatus.Clear();
        _dirty.Clear();
        _messageHost.Children.Clear();
        _emptyState = null;

        foreach (AgentMessage message in _session.Conversation.Messages)
            AddMessage(message, scroll: false);

        if (_session.Conversation.Messages.Count == 0)
        {
            _emptyState = BuildEmptyState();
            _messageHost.Children.Add(_emptyState);
            UpdateEmptyStateHeight();
        }

        SyncPlan();
        ScrollToEnd();
    }

    private void AddMessage(AgentMessage message, bool scroll)
    {
        if (_rows.ContainsKey(message)) return;
        if (_emptyState is not null)
        {
            _messageHost.Children.Remove(_emptyState);
            _emptyState = null;
        }

        var row = new MessageRow
        {
            Message = message,
            Root = new Border(),
            Body = new StackPanel { Spacing = 6 },
        };
        row.Root.Child = row.Body;
        _rows[message] = row;
        _messageHost.Children.Add(row.Root);
        RenderRow(row);
        if (scroll) ScrollToEnd();
    }

    private void RenderRow(MessageRow row)
    {
        AgentMessage message = row.Message;
        foreach (string key in row.ToolKeys) _toolStatus.Remove(key);
        row.ToolKeys.Clear();
        row.Body.Children.Clear();

        row.Root.Classes.Clear();
        row.Root.Classes.Add("ag-bubble");
        row.Root.Classes.Add(message.Role switch
        {
            AgentRole.User => "user",
            AgentRole.Assistant => "assistant",
            AgentRole.Tool => "tool",
            _ => "system",
        });

        row.Body.Children.Add(BuildMessageHeader(message));

        if (!string.IsNullOrWhiteSpace(message.Reasoning))
        {
            row.Body.Children.Add(Details(L.T("Agent.Chat.Reasoning", "思考过程"),
                new TextBlock
                {
                    Classes = { "ag-mono" },
                    Text = message.Reasoning,
                    TextWrapping = TextWrapping.Wrap,
                },
                message.IsIncomplete));
        }

        switch (message.Role)
        {
            case AgentRole.Assistant:
                if (message.Text.Length > 0)
                    row.Body.Children.Add(MofuMarkdown.Render(message.Text, text => _ = CopyAsync(text)));
                else if (message.IsIncomplete)
                    row.Body.Children.Add(Muted("…", 13));

                foreach (AgentToolCall call in message.ToolCalls)
                    row.Body.Children.Add(BuildToolCallCard(row, call));
                break;

            case AgentRole.User:
                row.Body.Children.Add(new TextBlock
                {
                    Text = message.Text,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 13,
                    LineHeight = 21,
                    Foreground = ThemeTokens.Brush("NekoTextBrush"),
                });
                break;

            case AgentRole.Tool:
                row.Body.Children.Add(ComposeToolOutcome(message));
                break;

            default:
                row.Body.Children.Add(Info(message.Text,
                    message.IsError ? NekoInfoBarSeverity.Error : NekoInfoBarSeverity.Information));
                break;
        }

        if (message.Role == AgentRole.Assistant && !message.IsIncomplete && message.Text.Length > 0)
        {
            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                HorizontalAlignment = HorizontalAlignment.Right,
            };
            actions.Children.Add(MiniIcon("IconFluentDocument", L.T("Agent.Chat.Copy", "复制"), () => _ = CopyAsync(message.Text)));
            if (ReferenceEquals(message, _session.Conversation.Messages.LastOrDefault()))
                actions.Children.Add(MiniIcon("IconFluentArrowClockwise", L.T("Agent.Chat.Regenerate", "重新生成"), Regenerate));
            row.Body.Children.Add(actions);
        }
    }

    private static Control BuildMessageHeader(AgentMessage message)
    {
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        head.Children.Add(new TextBlock
        {
            Text = RoleName(message.Role),
            FontSize = 11.5,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeTokens.Brush(RoleColor(message.Role)),
        });
        head.Children.Add(Capsule(message.Time.ToString("HH:mm"), "IconFluentClock"));
        if (message.Tokens > 0)
            head.Children.Add(Capsule(TokenEstimator.Format(message.Tokens) + " tok", "IconFluentCode"));
        if (message.IsIncomplete)
            head.Children.Add(Capsule(L.T("Agent.Chat.Streaming", "生成中…"), "IconFluentSparkle"));

        return head;
    }

    private Control BuildToolCallCard(MessageRow row, AgentToolCall call)
    {
        var card = new Border { Classes = { "ag-tool-card" } };
        var stack = new StackPanel { Spacing = 5 };

        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        head.Children.Add(new TextBlock
        {
            Classes = { "ag-mono" },
            Text = call.Name,
            VerticalAlignment = VerticalAlignment.Center,
        });
        var status = new TextBlock
        {
            Classes = { "ag-mono" },
            Text = L.T("Agent.Tool.Pending", "等待执行"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(status, 1);
        head.Children.Add(status);
        stack.Children.Add(head);

        _toolStatus[call.Id] = status;
        row.ToolKeys.Add(call.Id);

        if (!string.IsNullOrWhiteSpace(call.ArgumentsJson) && call.ArgumentsJson != "{}")
            stack.Children.Add(Details(L.T("Agent.Tool.Arguments", "参数"), CodeScroll(PrettyJson(call.ArgumentsJson))));

        card.Child = stack;
        return card;
    }

    private Control ComposeToolOutcome(AgentMessage message)
    {
        var card = new Border { Classes = { "ag-tool-card" } };
        var stack = new StackPanel { Spacing = 5 };

        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        head.Children.Add(new TextBlock
        {
            Classes = { "ag-mono" },
            Text = message.ToolName ?? L.T("Agent.Role.Tool", "工具"),
        });
        head.Children.Add(new TextBlock
        {
            Classes = { "ag-mono" },
            Text = message.IsError ? L.T("Agent.Tool.Failed", "失败") : L.T("Agent.Tool.Done", "完成"),
            Foreground = ThemeTokens.Brush(message.IsError ? "NekoDangerBrush" : "NekoSuccessBrush"),
        });
        stack.Children.Add(head);

        if (message.Change is { } change)
        {
            var summary = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            summary.Children.Add(new TextBlock
            {
                Classes = { "ag-mono" },
                Text = (change.Created ? L.T("Agent.Tool.Created", "新建") : L.T("Agent.Tool.Modified", "修改")) +
                       " " + change.Path,
                VerticalAlignment = VerticalAlignment.Center,
            });
            summary.Children.Add(DiffStat("+" + change.Added, "NekoSuccessBrush"));
            summary.Children.Add(DiffStat("-" + change.Removed, "NekoDangerBrush"));
            stack.Children.Add(summary);

            if (change.Lines.Count > 0)
                stack.Children.Add(Details(L.T("Agent.Tool.Diff", "查看改动"), BuildDiffView(change)));

            // 只给同一路径最后一次写入提供撤销，避免旧卡片上的按钮实际撤掉更新的写入。
            bool latest = ReferenceEquals(
                _session.Conversation.Messages.LastOrDefault(item => item.Change is not null &&
                    string.Equals(item.Change.Path, change.Path, StringComparison.OrdinalIgnoreCase)),
                message);
            if (!message.IsError && latest &&
                AgentWriteUndo.CanUndo(AgentWorkspace.ResolveRoot(_settings.Tools), change.Path))
            {
                string path = change.Path;
                var undo = new Button
                {
                    Classes = { "ghost" },
                    Content = L.T("Agent.Tool.Undo", "撤销这次写入"),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Height = 28,
                    Padding = new Thickness(10, 0),
                };
                ToolTip.SetTip(undo, L.T("Agent.Tool.UndoTitle", "撤销文件写入"));
                undo.Click += (_, _) => ConfirmUndo(path);
                stack.Children.Add(undo);
            }
        }

        // 短结果直接给，长结果折进 expander：执行了什么、输出了什么都要能一眼看完，而不是糊一屏。
        string text = message.Text;
        if (text.Length <= 240)
        {
            stack.Children.Add(new TextBlock
            {
                Classes = { "ag-mono" },
                Text = text,
                TextWrapping = TextWrapping.Wrap,
            });
        }
        else
        {
            stack.Children.Add(Details(
                L.T("Agent.Tool.Output", "输出（{0} 字符）", text.Length),
                CodeScroll(text)));
        }

        card.Child = stack;
        return card;
    }

    /// <summary>撤销前弹窗确认；撤销会再校验文件仍等于写入后的内容，被改过就拒绝。</summary>
    private void ConfirmUndo(string path)
    {
        string root = AgentWorkspace.ResolveRoot(_settings.Tools);
        if (!AgentWriteUndo.CanUndo(root, path))
        {
            Shell.Toast(L.T("Agent.Undo.NoRecord", "没有可撤销的写入记录。"));
            RebuildMessages();
            return;
        }

        var panel = MofuDialog.Stack();
        panel.Children.Add(MofuDialog.Message(L.T("Agent.Tool.UndoConfirm",
            "撤销 Agent 对 {0} 的这次写入，恢复写入前的内容？若文件之后又被改动，撤销会被拒绝。", path)));
        var confirm = MofuDialog.Primary(L.T("Agent.Tool.Undo", "撤销这次写入"), () =>
        {
            MofuDialog.Close(panel);
            string currentRoot = AgentWorkspace.ResolveRoot(_settings.Tools);
            AgentWriteUndo.TryUndo(currentRoot, path, out string message);
            Shell.Toast(message);
            RebuildMessages();
            SyncInspector();
        }, DialogIcon.Refresh);
        var cancel = MofuDialog.Cancel(L.T("Common.Cancel", "取消"), () => MofuDialog.Close(panel));
        panel.Children.Add(MofuDialog.Footer(cancel, confirm));
        Shell.Dialog(panel, L.T("Agent.Tool.UndoTitle", "撤销文件写入"), this);
    }

    /// <summary>等宽代码块 + 自带滚动：参数与工具输出都可能很长，不能靠撑高容器来显示。</summary>
    private static Control CodeScroll(string text, double maxHeight = 280) => new ScrollViewer
    {
        MaxHeight = maxHeight,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        Content = new TextBlock
        {
            Classes = { "ag-mono" },
            Text = text,
            TextWrapping = TextWrapping.NoWrap,
        },
    };

    /// <summary>把工具参数排版成多行 JSON；不是合法 JSON 就原样返回。</summary>
    private static string PrettyJson(string json)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            return JsonSerializer.Serialize(document.RootElement, new JsonSerializerOptions { WriteIndented = true });
        }
        catch (JsonException)
        {
            return json;
        }
    }

    /// <summary>改动统计：绿色 +N、红色 -M，和别的 Agent 改文件时的提示一致。</summary>
    private static TextBlock DiffStat(string text, string brush) => new()
    {
        Classes = { "ag-mono" },
        Text = text,
        FontWeight = FontWeight.SemiBold,
        VerticalAlignment = VerticalAlignment.Center,
        Foreground = ThemeTokens.Brush(brush),
    };

    private static Control BuildDiffView(AgentFileChange change)
    {
        var list = new StackPanel { Spacing = 0 };
        foreach (AgentDiffLine line in change.Lines)
        {
            bool added = line.Kind == AgentDiffKind.Add;
            bool removed = line.Kind == AgentDiffKind.Remove;
            list.Children.Add(new Border
            {
                Background = added
                    ? ThemeTokens.Brush("NekoSuccessSoftBrush")
                    : removed
                        ? ThemeTokens.Brush("NekoDangerSoftBrush")
                        : Brushes.Transparent,
                Padding = new Thickness(4, 0),
                Child = new TextBlock
                {
                    Classes = { "ag-mono" },
                    Text = (added ? "+" : removed ? "-" : " ") + line.Text,
                    TextWrapping = TextWrapping.NoWrap,
                    Foreground = ThemeTokens.Brush(added
                        ? "NekoSuccessBrush"
                        : removed
                            ? "NekoDangerBrush"
                            : "NekoMutedBrush"),
                },
            });
        }

        if (change.Truncated)
            list.Children.Add(Muted(L.T("Agent.Tool.DiffTruncated", "改动太多，只显示前 {0} 行。", AgentDiff.MaxStoredLines), 10.5));

        return new ScrollViewer
        {
            Content = list,
            MaxHeight = 320,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
    }

    private void SetToolStatus(string id, string text, bool? isError)
    {
        if (!_toolStatus.TryGetValue(id, out TextBlock? block)) return;
        block.Text = text;
        block.Foreground = ThemeTokens.Brush(isError switch
        {
            true => "NekoDangerBrush",
            false => "NekoSuccessBrush",
            _ => "NekoMutedBrush",
        });
    }

    private static string RoleName(AgentRole role) => role switch
    {
        AgentRole.User => L.T("Agent.Role.User", "你"),
        AgentRole.Assistant => "MofuAgent",
        AgentRole.Tool => L.T("Agent.Role.Tool", "工具"),
        _ => L.T("Agent.Role.System", "系统"),
    };

    private static string RoleColor(AgentRole role) => role switch
    {
        AgentRole.User => "NekoAccentBrush",
        AgentRole.Assistant => "NekoTextBrush",
        AgentRole.Tool => "NekoMutedBrush",
        _ => "NekoInfoBrush",
    };

    private static string RiskIcon(AgentToolRisk risk) => risk switch
    {
        AgentToolRisk.Write => "IconFluentWrench",
        AgentToolRisk.Interactive => "IconFluentChat",
        _ => "IconSearch",
    };

    private static string RiskText(AgentToolRisk risk) => risk switch
    {
        AgentToolRisk.Write => L.T("Agent.Risk.Write", "写入"),
        AgentToolRisk.Interactive => L.T("Agent.Risk.Interactive", "交互"),
        _ => L.T("Agent.Risk.Read", "只读"),
    };

    // ---------- 会话列表 ----------

    private void RefreshSessions()
    {
        _sessionList.Children.Clear();
        string filter = _searchBox.Text?.Trim() ?? string.Empty;
        foreach (AgentConversation conversation in AgentStore.List())
        {
            if (filter.Length > 0 && !conversation.Title.Contains(filter, StringComparison.OrdinalIgnoreCase))
                continue;
            _sessionList.Children.Add(ComposeSessionEntry(conversation));
        }

        if (_sessionList.Children.Count == 0)
            _sessionList.Children.Add(Muted(L.T("Agent.Chat.NoSessions", "还没有会话。"), 11.5));
    }

    private Control ComposeSessionEntry(AgentConversation conversation)
    {
        var row = new Border { Classes = { "ag-session" } };
        if (string.Equals(conversation.Id, _session.Conversation.Id, StringComparison.Ordinal))
            row.Classes.Add("active");

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var info = new StackPanel { Spacing = 2 };
        info.Children.Add(new TextBlock
        {
            Text = conversation.Title,
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
        });
        info.Children.Add(Muted(
            conversation.DisplayTime + " · " +
            L.T("Agent.Chat.MessageCount", "{0} 条消息", conversation.Messages.Count), 10.5));
        grid.Children.Add(info);

        var tools = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
        };
        tools.Children.Add(MiniIcon("IconFluentDocument", L.T("Agent.Chat.Export", "导出 Markdown"),
            () => ExportConversation(conversation)));
        tools.Children.Add(MiniIcon("IconFluentDismiss", L.T("Agent.Chat.Delete", "删除会话"),
            () => RemoveConversation(conversation)));
        Grid.SetColumn(tools, 1);
        grid.Children.Add(tools);

        row.Child = grid;
        row.PointerPressed += (_, args) =>
        {
            if (args.Source is Control source && source.FindAncestorOfType<Button>() is not null) return;
            LoadConversation(conversation);
        };
        return row;
    }

    private void RestoreConversation()
    {
        AgentConversation? last = AgentStore.List()
            .FirstOrDefault(conversation => conversation.Id == _settings.LastConversationId);
        if (last is not null) _session.TryLoad(last);
        RebuildMessages();
    }

    private void LoadConversation(AgentConversation conversation)
    {
        if (_session.IsBusy)
        {
            Shell.Toast(L.T("Agent.Chat.Busy", "正在回复，先停止再切换会话。"));
            return;
        }

        if (!_session.TryLoad(conversation)) return;
        RememberConversation();
        RefreshSessions();
        SyncModeUi();
        SyncInspector();
    }

    private void BeginConversation()
    {
        if (_session.IsBusy)
        {
            Shell.Toast(L.T("Agent.Chat.Busy", "正在回复，先停止再切换会话。"));
            return;
        }

        if (!_session.TryLoad(new AgentConversation())) return;
        _taskCard.IsVisible = false;
        _pendingTask = null;
        RememberConversation();
        RefreshSessions();
        SyncModeUi();
        SyncInspector();
        _input.Focus();
    }

    private void RememberConversation()
    {
        _settings.LastConversationId = _session.Conversation.Id;
        AgentSettingsStore.Save(_settings);
    }

    private void RemoveConversation(AgentConversation conversation)
    {
        if (_session.IsBusy)
        {
            Shell.Toast(L.T("Agent.Chat.Busy", "正在回复，先停止再切换会话。"));
            return;
        }

        var panel = MofuDialog.Stack();
        panel.Children.Add(MofuDialog.Message(
            L.T("Agent.Chat.DeleteConfirm", "删除会话「{0}」？本地记录无法恢复。", conversation.Title)));
        var confirm = MofuDialog.Danger(L.T("Agent.Chat.Delete", "删除"), () =>
        {
            if (!AgentStore.Delete(conversation.Id)) return;
            if (string.Equals(conversation.Id, _session.Conversation.Id, StringComparison.Ordinal))
                BeginConversation();
            else
                RefreshSessions();
        });
        var cancel = MofuDialog.Cancel(L.T("Common.Cancel", "取消"), () => MofuDialog.Close(panel));
        panel.Children.Add(MofuDialog.Footer(cancel, confirm));
        Shell.Dialog(panel, L.T("Agent.Chat.Delete", "删除会话"), this);
    }

    private void ExportConversation(AgentConversation conversation)
    {
        string markdown = AgentStore.ExportMarkdown(conversation);
        var panel = MofuDialog.Stack(520);
        panel.Children.Add(new TextBox
        {
            Classes = { "ag-field" },
            Text = markdown,
            IsReadOnly = true,
            AcceptsReturn = true,
            Height = 320,
            TextWrapping = TextWrapping.NoWrap,
        });
        var copy = MofuDialog.Primary(L.T("Agent.Chat.Copy", "复制"), () =>
        {
            _ = CopyAsync(markdown);
            MofuDialog.Close(panel);
        }, DialogIcon.Copy);
        var close = MofuDialog.Secondary(L.T("Common.Close", "关闭"), () => MofuDialog.Close(panel));
        panel.Children.Add(MofuDialog.Footer(close, copy));
        Shell.Dialog(panel, L.T("Agent.Chat.Export", "导出 Markdown"), this);
    }

    // ---------- 发送与控制 ----------

    /// <summary>
    /// 回车发送；Shift+回车换行。
    /// 依赖输入框的 AcceptsReturn = false —— 见输入框创建处的注释。
    /// </summary>
    private void OnInputKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key != Key.Enter) return;

        if (args.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            // AcceptsReturn=false 时基类不插换行，这里自己按光标位置插一个。
            args.Handled = true;
            InsertNewLine();
            return;
        }

        args.Handled = true;
        Send();
    }

    /// <summary>在光标处插入一个换行，并把光标挪到换行之后。</summary>
    private void InsertNewLine()
    {
        string text = _input.Text ?? string.Empty;
        int caret = Math.Clamp(_input.SelectionEnd, 0, text.Length);

        _input.Text = text.Insert(caret, "\n");

        // 设置 Text 会把光标弹到末尾，这里再挪回插入点后面。
        _input.SelectionStart = caret + 1;
        _input.SelectionEnd = caret + 1;
    }

    private async void Send()
    {
        if (_session.IsBusy) return;
        string text = _input.Text?.Trim() ?? string.Empty;
        if (text.Length == 0) return;

        AgentTaskDraft? task = _pendingTask;
        _pendingTask = null;
        _input.Text = string.Empty;
        _run = new CancellationTokenSource();
        UpdateBusy();

        try
        {
            await _session.SendAsync(text, _run.Token, task);
        }
        catch (Exception error)
        {
            Shell.Toast(error.Message);
        }
        finally
        {
            _run = null;
            _taskCard.IsVisible = false;
            Post(() =>
            {
                UpdateBusy();
                RememberConversation();
                RefreshSessions();
                SyncInspector();
            });
        }
    }

    private async void Regenerate()
    {
        if (_session.IsBusy || _session.Conversation.Messages.Count == 0) return;
        _run = new CancellationTokenSource();
        UpdateBusy();
        try
        {
            await _session.RegenerateAsync(_run.Token);
        }
        catch (Exception error)
        {
            Shell.Toast(error.Message);
        }
        finally
        {
            _run = null;
            Post(() =>
            {
                UpdateBusy();
                RefreshSessions();
                SyncInspector();
            });
        }
    }

    private void Stop()
    {
        try
        {
            _run?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void ClearConversation()
    {
        if (_session.IsBusy || _session.Conversation.Messages.Count == 0) return;

        var panel = MofuDialog.Stack();
        panel.Children.Add(MofuDialog.Message(L.T("Agent.Chat.ClearConfirm", "清空当前会话的全部消息？会话本身会保留。")));
        var confirm = MofuDialog.Danger(L.T("Agent.Chat.Clear", "清空"), () =>
        {
            if (_session.TryClear())
            {
                _taskCard.IsVisible = false;
                RefreshSessions();
                SyncInspector();
            }
        });
        var cancel = MofuDialog.Cancel(L.T("Common.Cancel", "取消"), () => MofuDialog.Close(panel));
        panel.Children.Add(MofuDialog.Footer(cancel, confirm));
        Shell.Dialog(panel, L.T("Agent.Chat.Clear", "清空会话"), this);
    }

    private void CompactContext()
    {
        if (_session.IsBusy) return;
        if (!_session.CompactContext())
            Shell.Toast(L.T("Agent.Chat.CompactNothing", "当前上下文已经是最小范围。"));
        SyncInspector();
    }

    private void ToggleInspector()
    {
        _settings.ShowInspector = !_settings.ShowInspector;
        AgentSettingsStore.Save(_settings);
        SyncLayout();
    }

    private void ToggleSidebar()
    {
        _settings.SessionsCollapsed = !_settings.SessionsCollapsed;
        AgentSettingsStore.Save(_settings);
        SyncLayout();
    }

    /// <summary>三栏状态统一落点：会话栏折叠 / 展开、检查器显隐。</summary>
    private void SyncLayout()
    {
        bool collapsed = _settings.SessionsCollapsed;
        bool inspector = _settings.ShowInspector;

        _sidebarExpanded.IsVisible = !collapsed;
        _sidebarRail.IsVisible = collapsed;
        _inspector.IsVisible = inspector;
        _body.ColumnDefinitions = new ColumnDefinitions((collapsed ? "56" : "264") + ",*,Auto");
        if (inspector) SyncInspector();
    }

    private void OpenSettings()
    {
        SettingsView.RequestAgentTab();
        Shell.Go("settings");
    }

    private void UpdateBusy()
    {
        bool busy = _session.IsBusy;
        _sendButton.IsEnabled = !busy;
        _stopButton.IsVisible = busy;
    }

    private void UpdateState(AgentSessionState state, string detail)
    {
        _stateText.Text = detail;
        _stateText.Foreground = ThemeTokens.Brush(state switch
        {
            AgentSessionState.Error => "NekoDangerBrush",
            AgentSessionState.Idle => "NekoMutedBrush",
            _ => "NekoAccentBrush",
        });
        UpdateBusy();
    }

    private void ScrollToEnd() =>
        Dispatcher.UIThread.Post(() => _scroller.ScrollToEnd(), DispatcherPriority.Background);

    // ---------- 供应商 / 模型 ----------

    private void RefreshProviderBoxes()
    {
        _suppressProviderEvents = true;
        try
        {
            _providerBox.ItemsSource = _settings.Providers;
            _providerBox.SelectedIndex = _settings.Providers.FindIndex(provider => provider.Id == _settings.ActiveProviderId);

            AgentProviderConfig? provider = _settings.ActiveProvider;
            List<string> models = provider?.EnabledModels ?? new List<string>();
            _modelBox.ItemsSource = models;
            _modelBox.SelectedIndex = models.IndexOf(_settings.ActiveModel);
        }
        finally
        {
            _suppressProviderEvents = false;
        }
    }

    private void HandleProviderPicked(object? sender, SelectionChangedEventArgs args)
    {
        if (_suppressProviderEvents) return;
        if (_providerBox.SelectedItem is not AgentProviderConfig provider) return;

        _settings.ActiveProviderId = provider.Id;
        _settings.EnsureProvider();
        AgentSettingsStore.Save(_settings);
        RefreshProviderBoxes();
        _session.RecalculateContext();
        SyncInspector();
    }

    private void HandleModelPicked(object? sender, SelectionChangedEventArgs args)
    {
        if (_suppressProviderEvents) return;
        if (_modelBox.SelectedItem is not string model) return;

        _settings.ActiveModel = model;
        AgentSettingsStore.Save(_settings);
        _session.RecalculateContext();
        SyncInspector();
    }

    private void OnSettingsSaved()
    {
        // 设置页保存会触发；当前会话 id 属于聊天页自己的状态，不跟着覆盖。
        string conversation = _settings.LastConversationId;
        _settings.CopyFrom(AgentSettingsStore.Load());
        _settings.LastConversationId = conversation;
        _settings.EnsureProvider();
        RefreshProviderBoxes();
        _session.RecalculateContext();
        SyncLayout();
        SyncModeUi();
        SyncInspector();
    }

    // ---------- 模式与权限 ----------

    private void ToggleMode()
    {
        if (_session.IsBusy)
        {
            Shell.Toast(L.T("Agent.Chat.Busy", "正在回复，先停止再切换会话。"));
            return;
        }

        _session.Mode = _session.Mode == AgentMode.Shell ? AgentMode.Normal : AgentMode.Shell;
        AgentStore.Save(_session.Conversation);
        SyncModeUi();
        SyncInspector();
        Shell.Toast(_session.Mode == AgentMode.Shell
            ? L.T("Agent.Chat.Mode.ShellOn", "Shell 模式：可以读写工作目录文件并执行系统命令。")
            : L.T("Agent.Chat.Mode.ShellOff", "已回到 Normal 模式。"));
    }

    private void HandleApprovalPicked(object? sender, SelectionChangedEventArgs args)
    {
        if (_suppressApprovalEvents || _approvalBox.SelectedIndex < 0) return;

        AgentApprovalMode mode = AgentApproval.At(_approvalBox.SelectedIndex);
        if (_settings.Tools.Approval == mode) return;

        _settings.Tools.Approval = mode;
        // 「始终允许」等价于关掉写入确认，两者保持同一份状态。
        _settings.Tools.ConfirmWrites = mode != AgentApprovalMode.Always;
        AgentSettingsStore.Save(_settings);
        SyncModeUi();
    }

    private void SyncModeUi()
    {
        bool shell = _session.Mode == AgentMode.Shell;
        _modeButton.Content = shell
            ? L.T("Agent.Chat.Mode.Shell", "Shell 模式")
            : L.T("Agent.Chat.Mode.Normal", "Normal 模式");
        _modeButton.Foreground = ThemeTokens.Brush(shell ? "NekoAccentBrush" : "NekoTextBrush");
        ToolTip.SetTip(_modeButton, shell
            ? L.T("Agent.Chat.Mode.ShellHint", "已开放工作目录文件读写与系统 Shell。点一下回到 Normal 模式。")
            : L.T("Agent.Chat.Mode.NormalHint", "只有启动器与 MCP 工具。点一下切到 Shell 模式。"));

        _suppressApprovalEvents = true;
        try
        {
            _approvalBox.SelectedIndex = AgentApproval.IndexOf(_settings.Tools.Approval);
        }
        finally
        {
            _suppressApprovalEvents = false;
        }

        ToolTip.SetTip(_approvalBox, AgentApproval.Hint(_settings.Tools.Approval));
    }

    private void OnMcpChanged() => Post(() =>
    {
        _session.RecalculateContext();
        SyncInspector();
    });

    // ---------- 检查器 ----------

    private void SyncInspector()
    {
        if (!_settings.ShowInspector) return;

        int window = Math.Max(1, _session.ContextWindow);
        _contextText.Text = TokenEstimator.Format(_session.ContextUsed) + " / " + TokenEstimator.Format(window);
        _contextBar.Value = Math.Clamp(_session.ContextRatio * 100, 0, 100);
        _contextBar.Foreground = ThemeTokens.Brush(_session.ContextRatio > 0.85
            ? "NekoDangerBrush"
            : _session.ContextRatio > 0.6 ? "NekoWarningBrush" : "NekoAccentBrush");
        _contextDetail.Text = L.T("Agent.Chat.Inspector.Detail",
            "系统提示 {0} · 工具定义 {1} · 输出预留 {2}",
            TokenEstimator.Format(_session.ContextSystemTokens),
            TokenEstimator.Format(_session.ContextToolTokens),
            TokenEstimator.Format(_settings.MaxOutputTokens));

        AgentUsage usage = _session.LastUsage;
        _usageText.Text = usage.Total == 0
            ? L.T("Agent.Chat.Inspector.NoUsage", "还没有产生用量。")
            : L.T("Agent.Chat.Inspector.UsageLine", "输入 {0} · 输出 {1} · 合计 {2}",
                usage.PromptTokens, usage.CompletionTokens, usage.Total);

        AgentProviderConfig? provider = _settings.ActiveProvider;
        _providerText.Text = provider is null
            ? L.T("Agent.Chat.Inspector.NoProvider", "还没有配置供应商")
            : AgentProviderPresets.Summarize(provider, _settings.ActiveModel) + " · " +
              AgentProviderPresets.DescribeStatus(provider).Text;

        _toolList.Children.Clear();
        IReadOnlyList<AgentToolDefinition> tools = _session.ActiveTools;
        if (tools.Count == 0)
        {
            _toolList.Children.Add(Info(L.T("Agent.Chat.Inspector.NoTools", "本轮不会向模型暴露工具。"),
                NekoInfoBarSeverity.Information));
        }
        else
        {
            foreach (AgentToolDefinition tool in tools)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                row.Children.Add(new TextBlock
                {
                    Classes = { "ag-mono" },
                    Text = tool.Name,
                    VerticalAlignment = VerticalAlignment.Center,
                });
                row.Children.Add(Capsule(RiskText(tool.Risk), RiskIcon(tool.Risk)));
                _toolList.Children.Add(row);
            }
        }

        _mcpList.Children.Clear();
        if (!_settings.Mcp.Enabled)
        {
            _mcpList.Children.Add(Muted(L.T("Agent.Chat.Inspector.McpOff", "MCP 已在设置里关闭。"), 11.5));
        }
        else if (AgentMcp.Status.Count == 0)
        {
            _mcpList.Children.Add(Muted(L.T("Agent.Chat.Inspector.McpNone", "还没有配置 MCP 服务器。"), 11.5));
        }
        else
        {
            foreach (McpServerStatus status in AgentMcp.Status)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                row.Children.Add(new TextBlock
                {
                    Classes = { "ag-mono" },
                    Text = status.Name,
                    VerticalAlignment = VerticalAlignment.Center,
                });
                row.Children.Add(Capsule(
                    !status.Enabled
                        ? L.T("Agent.Chat.Inspector.McpDisabled", "停用")
                        : status.Connected
                            ? L.T("Agent.Chat.Inspector.McpTools", "{0} 个工具", status.ToolCount)
                            : L.T("Agent.Chat.Inspector.McpFailed", "连接失败"),
                    status.Connected ? "IconFluentServer" : "IconFluentPlug"));
                _mcpList.Children.Add(row);

                if (status is { Connected: false, Error: { Length: > 0 } error })
                    _mcpList.Children.Add(Muted(error, 10.5));
            }
        }

        _modeText.Text = (_session.Mode == AgentMode.Shell
                             ? L.T("Agent.Chat.Mode.Shell", "Shell 模式")
                             : L.T("Agent.Chat.Mode.Normal", "Normal 模式")) +
                         " · " + AgentApproval.Describe(_settings.Tools.Approval) + "\n" +
                         AgentWorkspace.ResolveRoot(_settings.Tools);

        _memoryText.Text = L.T("Agent.Chat.Inspector.MemoryCount", "{0} 条", AgentMemory.All().Count);
        UpdateEstimate();
    }

    private void UpdateEstimate()
    {
        string text = _input.Text ?? string.Empty;
        _estimateText.Text = text.Length == 0
            ? string.Empty
            : L.T("Agent.Chat.Estimate", "约 {0} tokens", TokenEstimator.Estimate(text));
    }

    // ---------- 交互式提问与确认 ----------

    private Task<string> PromptUserAsync(string question, IReadOnlyList<string> options, bool freeText,
        CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        Post(() =>
        {
            var panel = MofuDialog.Stack();
            panel.Children.Add(MofuDialog.Message(question));

            if (options.Count > 0)
            {
                var list = new StackPanel { Spacing = 6 };
                foreach (string option in options.Take(4))
                {
                    string answer = option;
                    var button = new Button
                    {
                        Classes = { "ghost" },
                        Content = answer,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Left,
                    };
                    button.Click += (_, _) =>
                    {
                        completion.TrySetResult(answer);
                        MofuDialog.Close(panel);
                    };
                    list.Children.Add(button);
                }

                panel.Children.Add(list);
            }

            TextBox? input = null;
            if (freeText)
            {
                input = MofuDialog.Input(hint: L.T("Agent.Ask.FreeText", "也可以直接输入"));
                panel.Children.Add(input);
            }

            var submit = MofuDialog.Primary(L.T("Common.OK", "确定"), () =>
            {
                completion.TrySetResult(input?.Text?.Trim() ?? string.Empty);
                MofuDialog.Close(panel);
            });
            panel.Children.Add(MofuDialog.Footer(submit));
            Shell.Dialog(panel, L.T("Agent.Ask.Title", "MofuAgent 想确认一下"), this);
        });

        cancellationToken.Register(() => completion.TrySetResult(L.T("Agent.Ask.Cancelled", "（玩家没有回答）")));
        return completion.Task;
    }

    private Task<bool> ApproveToolAsync(AgentToolDefinition tool, string arguments, CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        Post(() =>
        {
            var panel = MofuDialog.Stack(480);
            var body = new StackPanel { Spacing = 8 };
            body.Children.Add(MofuDialog.Message(L.T("Agent.Confirm.Message", "MofuAgent 想要执行这个操作：")));
            body.Children.Add(new TextBlock
            {
                Classes = { "ag-mono" },
                Text = tool.Name + " · " + RiskText(tool.Risk),
                TextWrapping = TextWrapping.Wrap,
            });
            body.Children.Add(Muted(tool.Description, 11.5));

            // 参数可能是一整份文件内容：默认折起来，展开后自己滚动，不再把弹窗撑出屏幕。
            if (!string.IsNullOrWhiteSpace(arguments) && arguments != "{}")
                body.Children.Add(Details(L.T("Agent.Tool.Arguments", "参数"), CodeScroll(PrettyJson(arguments))));

            panel.Children.Add(new ScrollViewer
            {
                Content = body,
                MaxHeight = 440,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            });

            var allow = MofuDialog.Confirm(L.T("Agent.Confirm.Allow", "允许执行"), () =>
            {
                completion.TrySetResult(true);
                MofuDialog.Close(panel);
            });
            var deny = MofuDialog.Cancel(L.T("Agent.Confirm.Deny", "拒绝"), () =>
            {
                completion.TrySetResult(false);
                MofuDialog.Close(panel);
            });
            panel.Children.Add(MofuDialog.Footer(deny, allow));
            Shell.Dialog(panel, L.T("Agent.Confirm.Title", "确认工具调用"), this);
        });

        cancellationToken.Register(() => completion.TrySetResult(false));
        return completion.Task;
    }

    private async Task CopyAsync(string text)
    {
        try
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
            {
                Shell.Toast(L.T("Agent.Chat.NoClipboard", "剪贴板不可用"));
                return;
            }

            await clipboard.SetTextAsync(text);
            Shell.Toast(L.T("Agent.Chat.Copied", "已复制"));
        }
        catch (Exception error)
        {
            Shell.Toast(error.Message);
        }
    }
}
