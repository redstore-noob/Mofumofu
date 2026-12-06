using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Agent;
using NekoUI.Controls;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

/// <summary>
/// MofuAgent 设置页：供应商、生成参数、上下文策略、工具开关与本地记忆。
/// 任何改动都会防抖落盘，并通过 <see cref="SettingsChanged"/> 通知聊天页刷新。
/// </summary>
public partial class AgentOptionsPage : UserControl
{
    /// <summary>设置已落盘后触发，聊天页据此重载供应商、模型与检查器。</summary>
    public static event Action? SettingsChanged;

    private static bool _providerFocusRequested;

    private readonly AgentSettings _settings = AgentSettingsStore.Load();
    private readonly AgentToolRegistry _registry = AgentToolRegistry.CreateDefault();
    private readonly DispatcherTimer _saveTimer;

    private string _tab = "provider";
    private AgentProviderConfig? _editing;
    private TextBox? _providerNameBox;

    private NekoSideView _side = null!;
    private readonly Dictionary<string, NekoSideViewItem> _navItems = new();
    private NekoInfoBar _errorText = null!;
    private TextBlock _errorBody = null!;
    private TextBlock _footerText = null!;
    private TextBlock _footerStatus = null!;

    public AgentOptionsPage()
    {
        _settings.EnsureProvider();
        _editing = _settings.ActiveProvider;

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            Commit();
        };

        BuildUi();
        ShowSection(_tab);

        AttachedToVisualTree += (_, _) =>
        {
            if (!_providerFocusRequested) return;
            _providerFocusRequested = false;
            ShowSection("provider");
            _providerNameBox?.Focus();
        };
    }

    /// <summary>聊天页在跳转前调用：让设置页打开后直接落在供应商编辑上。</summary>
    public static void RequestProviderFocus() => _providerFocusRequested = true;

    // ---------- 骨架 ----------

    private void BuildUi()
    {
        Background = Brushes.Transparent;
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*") };

        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            Height = 40,
            Margin = new Thickness(0, 0, 0, 10),
        };
        header.Children.Add(IconButton("IconArrowLeft", L.T("Agent.Settings.Back", "返回"), () => Shell.BackToDesktop()));
        var title = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0),
        };
        title.Children.Add(new TextBlock
        {
            Text = L.T("Agent.Settings.Title", "MofuAgent 设置"),
            FontSize = 16,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
        });
        Grid.SetColumn(title, 1);
        header.Children.Add(title);

        var toChat = new Button
        {
            Classes = { "ghost" },
            Height = 30,
            Padding = new Thickness(12, 0),
            Content = L.T("Agent.Settings.ToChat", "回到对话"),
        };
        toChat.Click += (_, _) => Shell.Go("mofuagent");
        Grid.SetColumn(toChat, 2);
        header.Children.Add(toChat);
        root.Children.Add(header);

        _errorBody = new TextBlock { Classes = { "ag-mono" }, TextWrapping = TextWrapping.Wrap };
        _errorText = new NekoInfoBar
        {
            Severity = NekoInfoBarSeverity.Error,
            IsVisible = false,
            Margin = new Thickness(0, 0, 0, 8),
            Content = _errorBody,
        };
        Grid.SetRow(_errorText, 1);
        root.Children.Add(_errorText);

        // 左侧导航 + 右侧内容整体交给 NekoSideView：选中圈 / 指示条会跟着选中项滑动，切页走漂移动画。
        _side = new NekoSideView { ShowContent = true, Footer = BuildSideFooter() };
        foreach ((string id, string label, string icon) in Tabs())
        {
            var item = new NekoSideViewItem { Header = label, IconKind = icon, Tag = id };
            _navItems[id] = item;
            _side.Items.Add(item);
        }
        _side.SelectionChanged += OnSideSelectionChanged;
        Grid.SetRow(_side, 2);
        root.Children.Add(_side);

        Content = root;
        ShowLoadError();
    }

    private void ShowLoadError()
    {
        string? error = AgentSettingsStore.LastError;
        if (string.IsNullOrWhiteSpace(error)) return;
        _errorBody.Text = error;
        _errorText.IsVisible = true;
    }

    private void ShowSection(string tab)
    {
        _tab = tab;
        if (!_navItems.TryGetValue(tab, out NekoSideViewItem? item)) return;

        item.Content = Card(16, 14, new ScrollViewer
        {
            Content = tab switch
            {
                "generation" => BuildGenerationTab(),
                "context" => BuildContextTab(),
                "tools" => BuildToolsTab(),
                "memory" => BuildMemoryTab(),
                _ => BuildProviderTab(),
            },
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        });

        // 内容已经挂在选中项上，这里只把侧栏选中态对齐；同分区不会二次触发。
        if (!ReferenceEquals(_side.SelectedItem, item)) _side.SelectedItem = item;
        SyncSideFooter();
    }

    /// <summary>侧栏切页：选中项的 Tag 就是分区 id，落在当前分区时不重复重建。</summary>
    private void OnSideSelectionChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (_side.SelectedItem is not NekoSideViewItem { Tag: string id }) return;
        if (string.Equals(id, _tab, StringComparison.Ordinal)) return;
        ShowSection(id);
    }

    private static IReadOnlyList<(string Id, string Title, string Icon)> Tabs() => new[]
    {
        ("provider", L.T("Agent.Settings.Tab.Provider", "供应商"), "IconFluentPlug"),
        ("generation", L.T("Agent.Settings.Tab.Generation", "生成参数"), "IconFluentSparkle"),
        ("context", L.T("Agent.Settings.Tab.Context", "上下文"), "IconFluentBox"),
        ("tools", L.T("Agent.Settings.Tab.Tools", "工具"), "IconFluentWrench"),
        ("memory", L.T("Agent.Settings.Tab.Memory", "记忆"), "IconMemory"),
    };

    /// <summary>侧栏底部：当前供应商 / 模型一览，顺手把导航卡下半截的空白用起来。</summary>
    private Control BuildSideFooter()
    {
        var stack = new StackPanel { Spacing = 3, Margin = new Thickness(4, 10, 4, 2) };
        stack.Children.Add(new Border { Classes = { "divider" }, Margin = new Thickness(0, 0, 0, 9) });
        stack.Children.Add(Label(L.T("Agent.Chat.Inspector.Provider", "当前模型")));
        _footerText = new TextBlock
        {
            Classes = { "md-body" },
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        _footerStatus = new TextBlock { Classes = { "ag-mono" }, TextWrapping = TextWrapping.Wrap };
        stack.Children.Add(_footerText);
        stack.Children.Add(_footerStatus);
        return stack;
    }

    private void SyncSideFooter()
    {
        AgentProviderConfig? provider = _settings.ActiveProvider;
        if (provider is null)
        {
            _footerText.Text = L.T("Agent.Chat.Inspector.NoProvider", "还没有配置供应商");
            _footerStatus.Text = string.Empty;
            return;
        }

        _footerText.Text = AgentProviderPresets.Summarize(provider, _settings.ActiveModel);
        (string status, string tone) = AgentProviderPresets.DescribeStatus(provider);
        _footerStatus.Text = status;
        _footerStatus.Foreground = ThemeTokens.Brush(tone == "success" ? "NekoSuccessBrush" : "NekoWarningBrush");
    }

    // ---------- 供应商 ----------

    private Control BuildProviderTab()
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("210,*"), ColumnSpacing = 14 };

        var left = new StackPanel { Spacing = 6 };
        left.Children.Add(Label(L.T("Agent.Settings.Presets", "从预设添加")));
        var presets = AgentProviderPresets.All.Select(preset => preset.Name + " · " + preset.Note).ToList();
        var presetBox = new ComboBox { Classes = { "ag-field" }, ItemsSource = presets, SelectedIndex = 0 };
        left.Children.Add(presetBox);
        var add = new Button
        {
            Classes = { "ghost" },
            Content = L.T("Agent.Settings.AddProvider", "添加供应商"),
            Height = 30,
        };
        add.Click += (_, _) => AddProvider(presetBox.SelectedIndex);
        left.Children.Add(add);

        left.Children.Add(Label(L.T("Agent.Settings.Providers", "已配置")));
        foreach (AgentProviderConfig provider in _settings.Providers)
        {
            AgentProviderConfig current = provider;
            var row = new Border { Classes = { "ag-session" } };
            if (ReferenceEquals(current, _editing)) row.Classes.Add("active");

            var info = new StackPanel { Spacing = 2 };
            info.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(current.Name) ? current.Kind.ToString() : current.Name,
                FontSize = 12,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = ThemeTokens.Brush("NekoTextBrush"),
            });
            (string status, string tone) = AgentProviderPresets.DescribeStatus(current);
            info.Children.Add(new TextBlock
            {
                Classes = { "ag-mono" },
                Text = status,
                Foreground = ThemeTokens.Brush(tone == "success" ? "NekoSuccessBrush" : "NekoWarningBrush"),
            });
            row.Child = info;
            row.PointerPressed += (_, _) =>
            {
                _editing = current;
                ShowSection("provider");
            };
            left.Children.Add(row);
        }

        grid.Children.Add(left);

        var editor = new StackPanel { Spacing = 11 };
        Grid.SetColumn(editor, 1);
        grid.Children.Add(editor);

        if (_editing is null)
        {
            editor.Children.Add(Muted(
                L.T("Agent.Settings.NoProvider", "还没有供应商。左边选一个预设添加，添加后填 Key 与模型即可使用。"), 12));
            return grid;
        }

        AgentProviderConfig provider2 = _editing;
        _providerNameBox = TextField(L.T("Agent.Settings.Name", "名称"), provider2.Name, null,
            text => { provider2.Name = text; });
        editor.Children.Add(Field(L.T("Agent.Settings.Name", "名称"), null, _providerNameBox));

        var kindBox = new ComboBox
        {
            Classes = { "ag-field" },
            ItemsSource = AgentProviderPresets.AllKinds.Select(AgentProviderPresets.DescribeKind).ToList(),
            SelectedIndex = AgentProviderPresets.IndexOfKind(provider2.Kind),
        };
        kindBox.SelectionChanged += (_, _) =>
        {
            provider2.Kind = AgentProviderPresets.KindAt(kindBox.SelectedIndex);
            RequestSave();
        };
        editor.Children.Add(Field(L.T("Agent.Settings.Kind", "接口类型"), null, kindBox));

        var baseUrl = TextField(L.T("Agent.Settings.BaseUrl", "接口地址"), provider2.BaseUrl,
            L.T("Agent.Settings.BaseUrlHint", "不写协议时，本机地址按 http、其它按 https 补全。"),
            text =>
            {
                provider2.BaseUrl = AgentProviderPresets.NormalizeBaseUrl(text);
                if (provider2.BaseUrl.Length == 0 && text.Trim().Length > 0)
                    ShowError(L.T("Agent.Settings.BadUrl", "这个地址不可用（协议或主机不被允许）。"));
                else
                    HideError();
            });
        editor.Children.Add(Field(L.T("Agent.Settings.BaseUrl", "接口地址"),
            L.T("Agent.Settings.BaseUrlHint", "不写协议时，本机地址按 http、其它按 https 补全。"), baseUrl));

        var key = TextField(L.T("Agent.Settings.ApiKey", "API Key"), provider2.ApiKey,
            L.T("Agent.Settings.ApiKeyHint", "本机服务（Ollama / LM Studio）可以留空。"),
            text => { provider2.ApiKey = text; });
        key.PasswordChar = '\u25CF';
        editor.Children.Add(Field(L.T("Agent.Settings.ApiKey", "API Key"),
            L.T("Agent.Settings.ApiKeyHint", "本机服务（Ollama / LM Studio）可以留空。"), key));

        var headers = TextField(L.T("Agent.Settings.Headers", "额外请求头"), provider2.ExtraHeaders,
            L.T("Agent.Settings.HeadersHint", "每行一条，格式 Name: Value。"),
            text => { provider2.ExtraHeaders = text; }, multiline: true);
        editor.Children.Add(Field(L.T("Agent.Settings.Headers", "额外请求头"),
            L.T("Agent.Settings.HeadersHint", "每行一条，格式 Name: Value。"), headers));

        var window = TextField(L.T("Agent.Settings.ProviderWindow", "上下文窗口覆盖"), provider2.ContextWindow.ToString(),
            L.T("Agent.Settings.ProviderWindowHint", "填 0 表示跟随「上下文」页里的全局值。"),
            text => { provider2.ContextWindow = ParseInt(text, 0); });
        editor.Children.Add(Field(L.T("Agent.Settings.ProviderWindow", "上下文窗口覆盖"),
            L.T("Agent.Settings.ProviderWindowHint", "填 0 表示跟随「上下文」页里的全局值。"), window));

        var models = TextField(L.T("Agent.Settings.Models", "模型列表"), string.Join("\n", provider2.Models),
            L.T("Agent.Settings.ModelsHint", "每行一个模型 id。"),
            text =>
            {
                provider2.Models = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                _settings.EnsureProvider();
            }, multiline: true);
        editor.Children.Add(Field(L.T("Agent.Settings.Models", "模型列表"),
            L.T("Agent.Settings.ModelsHint", "每行一个模型 id。"), models));

        editor.Children.Add(CheckRow(L.T("Agent.Settings.SupportsTools", "该接口支持工具调用"),
            L.T("Agent.Settings.SupportsToolsHint", "关掉后不会向这个供应商暴露任何工具。"),
            provider2.SupportsTools, value => { provider2.SupportsTools = value; }));

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var activate = new Button
        {
            Classes = { "primary" },
            Content = L.T("Agent.Settings.Activate", "设为当前供应商"),
            Height = 30,
        };
        activate.Click += (_, _) =>
        {
            _settings.ActiveProviderId = provider2.Id;
            _settings.EnsureProvider();
            RequestSave();
            ShowSection("provider");
        };
        actions.Children.Add(activate);

        var remove = new Button
        {
            Classes = { "ghost" },
            Content = L.T("Agent.Settings.Remove", "删除"),
            Height = 30,
        };
        remove.Click += (_, _) => RemoveProvider(provider2);
        actions.Children.Add(remove);
        editor.Children.Add(actions);

        return grid;
    }

    private void AddProvider(int presetIndex)
    {
        AgentProviderPreset preset = AgentProviderPresets.All[Math.Clamp(presetIndex, 0, AgentProviderPresets.All.Count - 1)];
        var provider = new AgentProviderConfig
        {
            Name = preset.Name,
            Kind = preset.Kind,
            BaseUrl = preset.BaseUrl,
            SupportsTools = true,
        };
        _settings.Providers.Add(provider);
        _settings.ActiveProviderId = provider.Id;
        _settings.EnsureProvider();
        _editing = provider;
        RequestSave();
        ShowSection("provider");
    }

    private void RemoveProvider(AgentProviderConfig provider)
    {
        var panel = MofuDialog.Stack();
        panel.Children.Add(MofuDialog.Message(
            L.T("Agent.Settings.RemoveConfirm", "删除供应商「{0}」？", provider.Name)));
        var confirm = MofuDialog.Danger(L.T("Agent.Settings.Remove", "删除"), () =>
        {
            _settings.Providers.Remove(provider);
            if (ReferenceEquals(_editing, provider)) _editing = _settings.ActiveProvider;
            _settings.EnsureProvider();
            RequestSave();
            ShowSection("provider");
        });
        var cancel = MofuDialog.Cancel(L.T("Common.Cancel", "取消"), () => MofuDialog.Close(panel));
        panel.Children.Add(MofuDialog.Footer(cancel, confirm));
        Shell.Dialog(panel, L.T("Agent.Settings.Remove", "删除供应商"), this);
    }

    // ---------- 生成参数 ----------

    private Control BuildGenerationTab()
    {
        var stack = new StackPanel { Spacing = 4 };

        stack.Children.Add(SliderRow(L.T("Agent.Settings.TopP", "Top P"), null,
            0.1, 1.0, 0.05, _settings.TopP, value => { _settings.TopP = value; }));

        var output = TextField(L.T("Agent.Settings.MaxOutput", "单次最大输出 tokens"),
            _settings.MaxOutputTokens.ToString(), null,
            text => { _settings.MaxOutputTokens = Math.Clamp(ParseInt(text, _settings.MaxOutputTokens), 1, 32768); });
        stack.Children.Add(Field(L.T("Agent.Settings.MaxOutput", "单次最大输出 tokens"), null, output));

        stack.Children.Add(CheckRow(L.T("Agent.Settings.Streaming", "流式输出"),
            L.T("Agent.Settings.StreamingHint", "关掉后会等整段回复生成完再显示。"),
            _settings.Streaming, value => { _settings.Streaming = value; }));

        stack.Children.Add(SliderRow(L.T("Agent.Settings.ToolRounds", "单轮最多工具轮次"),
            L.T("Agent.Settings.ToolRoundsHint", "防止模型反复调用工具陷入死循环。"),
            1, 20, 1, _settings.MaxToolRounds, value => { _settings.MaxToolRounds = (int)value; }, "0"));

        var prompt = TextField(L.T("Agent.Settings.SystemPrompt", "系统提示词"), _settings.SystemPrompt, null,
            text => { _settings.SystemPrompt = text; }, multiline: true);
        prompt.Height = 220;
        stack.Children.Add(Field(L.T("Agent.Settings.SystemPrompt", "系统提示词"), null, prompt));

        var reset = new Button
        {
            Classes = { "ghost" },
            Content = L.T("Agent.Settings.ResetPrompt", "恢复默认提示词"),
            Height = 30,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        reset.Click += (_, _) =>
        {
            _settings.SystemPrompt = AgentSettings.DefaultSystemPrompt;
            RequestSave();
            ShowSection("generation");
        };
        stack.Children.Add(reset);

        return stack;
    }

    // ---------- 上下文 ----------

    private Control BuildContextTab()
    {
        var stack = new StackPanel { Spacing = 4 };

        var window = TextField(L.T("Agent.Settings.Window", "全局上下文窗口"), _settings.ContextWindow.ToString(),
            L.T("Agent.Settings.WindowHint", "供应商单独填了覆盖值时以供应商为准。"),
            text => { _settings.ContextWindow = Math.Max(2048, ParseInt(text, _settings.ContextWindow)); });
        stack.Children.Add(Field(L.T("Agent.Settings.Window", "全局上下文窗口"),
            L.T("Agent.Settings.WindowHint", "供应商单独填了覆盖值时以供应商为准。"), window));

        stack.Children.Add(CheckRow(L.T("Agent.Settings.AutoCompact", "自动缩减上下文"),
            L.T("Agent.Settings.AutoCompactHint", "占用超过阈值时只发送最近若干条消息，本地记录保持不变。"),
            _settings.AutoCompact, value => { _settings.AutoCompact = value; }));

        stack.Children.Add(SliderRow(L.T("Agent.Settings.CompactAt", "触发阈值"),
            L.T("Agent.Settings.CompactAtHint", "上下文占用超过这个比例时开始缩减。"),
            0.3, 0.95, 0.05, _settings.CompactAt, value => { _settings.CompactAt = value; }));

        stack.Children.Add(SliderRow(L.T("Agent.Settings.KeepRecent", "保留最近消息数"),
            L.T("Agent.Settings.KeepRecentHint", "缩减后至少保留这么多条最近消息。"),
            2, 60, 1, _settings.KeepRecentMessages, value => { _settings.KeepRecentMessages = (int)value; }, "0"));

        stack.Children.Add(Muted(
            L.T("Agent.Settings.CompactNote", "聊天页底部的历史按钮可以随时手动缩减一次。"), 11.5));

        return stack;
    }

    // ---------- 工具 ----------

    private Control BuildToolsTab()
    {
        var stack = new StackPanel { Spacing = 4 };

        stack.Children.Add(CheckRow(L.T("Agent.Settings.ToolsEnabled", "启用工具"),
            L.T("Agent.Settings.ToolsEnabledHint", "关掉后 MofuAgent 只能聊天，不能操作启动器。"),
            _settings.Tools.Enabled, value => { _settings.Tools.Enabled = value; }));

        stack.Children.Add(CheckRow(L.T("Agent.Settings.LauncherControl", "允许操作启动器"),
            L.T("Agent.Settings.LauncherControlHint", "关闭后不会暴露 launcher.* 系列工具。"),
            _settings.Tools.LauncherControl, value => { _settings.Tools.LauncherControl = value; }));

        stack.Children.Add(CheckRow(L.T("Agent.Settings.ConfirmWrites", "写入前先确认"),
            L.T("Agent.Settings.ConfirmWritesHint", "启动游戏、跳转页面、发提示这类操作会先弹窗征求同意。"),
            _settings.Tools.ConfirmWrites, value => { _settings.Tools.ConfirmWrites = value; }));

        stack.Children.Add(SliderRow(L.T("Agent.Settings.Timeout", "单个工具超时（秒）"), null,
            3, 120, 1, _settings.Tools.TimeoutSeconds, value => { _settings.Tools.TimeoutSeconds = (int)value; }, "0"));

        stack.Children.Add(Label(L.T("Agent.Settings.ToolList", "逐个开关")));
        foreach (AgentToolDefinition tool in _registry.All.OrderBy(tool => tool.Name, StringComparer.Ordinal))
        {
            AgentToolDefinition current = tool;
            bool enabled = !_settings.Tools.DisabledTools.Contains(current.Name, StringComparer.OrdinalIgnoreCase);
            stack.Children.Add(CheckRow(current.Name, current.Description, enabled, value =>
            {
                _settings.Tools.DisabledTools.RemoveAll(name => string.Equals(name, current.Name, StringComparison.OrdinalIgnoreCase));
                if (!value) _settings.Tools.DisabledTools.Add(current.Name);
            }));
        }

        return stack;
    }

    // ---------- 记忆 ----------

    private Control BuildMemoryTab()
    {
        var stack = new StackPanel { Spacing = 8 };

        var input = new TextBox
        {
            Classes = { "ag-field" },
            PlaceholderText = L.T("Agent.Settings.MemoryHint", "写一条想让 MofuAgent 长期记住的事"),
        };
        var add = new Button
        {
            Classes = { "primary" },
            Content = L.T("Agent.Settings.MemoryAdd", "添加"),
            Height = 30,
        };
        add.Click += (_, _) =>
        {
            string note = input.Text?.Trim() ?? string.Empty;
            if (note.Length == 0) return;
            AgentMemory.Add(note);
            input.Text = string.Empty;
            ShowSection("memory");
        };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        row.Children.Add(input);
        Grid.SetColumn(add, 1);
        row.Children.Add(add);
        stack.Children.Add(row);

        IReadOnlyList<string> notes = AgentMemory.All();
        if (notes.Count == 0)
            stack.Children.Add(Muted(L.T("Agent.Settings.MemoryEmpty", "还没有记忆。MofuAgent 也可以在对话里自己记。"), 11.5));

        for (int index = notes.Count - 1; index >= 0; index--)
        {
            string note = notes[index];
            var line = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            line.Children.Add(new TextBlock
            {
                Classes = { "md-body" },
                Text = note,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
            });
            var remove = MiniIcon("IconFluentDismiss", L.T("Agent.Settings.MemoryRemove", "删除这条记忆"), () =>
            {
                AgentMemory.Remove(note);
                ShowSection("memory");
            });
            Grid.SetColumn(remove, 1);
            line.Children.Add(remove);
            stack.Children.Add(new Border { Classes = { "ag-tool-card" }, Child = line });
        }

        return stack;
    }

    // ---------- 控件工厂 ----------

    private static Control Field(string label, string? hint, Control control)
    {
        var stack = new StackPanel { Spacing = 5 };
        stack.Children.Add(new TextBlock { Classes = { "row-label" }, Text = label });
        stack.Children.Add(control);
        if (!string.IsNullOrWhiteSpace(hint))
            stack.Children.Add(new TextBlock { Classes = { "row-hint" }, Text = hint });
        return stack;
    }

    private TextBox TextField(string label, string value, string? hint, Action<string> onChange, bool multiline = false)
    {
        var box = new TextBox
        {
            Classes = { "ag-field" },
            Text = value,
            AcceptsReturn = multiline,
            TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
        };
        if (multiline) box.Height = 110;
        box.TextChanged += (_, _) =>
        {
            onChange(box.Text ?? string.Empty);
            RequestSave();
        };
        return box;
    }

    private Control CheckRow(string label, string? hint, bool value, Action<bool> onChange)
    {
        var box = new CheckBox { IsChecked = value };
        box.IsCheckedChanged += (_, _) =>
        {
            onChange(box.IsChecked == true);
            RequestSave();
        };
        return SettingRow(label, hint, box);
    }

    private Control SliderRow(string label, string? hint, double min, double max, double step, double value,
        Action<double> onChange, string format = "0.##")
    {
        var slider = new Slider
        {
            Classes = { "ctl" },
            Minimum = min,
            Maximum = max,
            TickFrequency = step,
            Width = 170,
        };
        var text = new TextBlock
        {
            Classes = { "ag-mono" },
            Text = value.ToString(format),
            Width = 46,
            VerticalAlignment = VerticalAlignment.Center,
        };
        slider.PropertyChanged += (_, args) =>
        {
            if (args.Property.Name != nameof(Slider.Value)) return;
            text.Text = slider.Value.ToString(format);
            onChange(slider.Value);
            RequestSave();
        };
        slider.Value = value;

        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        right.Children.Add(slider);
        right.Children.Add(text);
        return SettingRow(label, hint, right);
    }

    private static Control SettingRow(string label, string? hint, Control control)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Classes = { "row-label" }, Text = label });
        if (!string.IsNullOrWhiteSpace(hint))
            text.Children.Add(new TextBlock { Classes = { "row-hint" }, Text = hint });
        grid.Children.Add(text);

        control.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(control, 1);
        grid.Children.Add(control);
        return new Border { Classes = { "setting-row" }, Child = grid };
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
    private static NekoCard Card(double paddingX, double paddingY, Control? content = null)
    {
        var card = new NekoCard { Padding = new Thickness(paddingX, paddingY) };
        if (content is not null) card.Content = content;
        card.Loaded += (_, _) => GlassEffects.ApplyToCard(card);
        return card;
    }

    private static int ParseInt(string? text, int fallback) =>
        int.TryParse((text ?? string.Empty).Trim(), out int value) ? value : fallback;

    // ---------- 落盘 ----------

    private void RequestSave()
    {
        if (!_saveTimer.IsEnabled) _saveTimer.Start();
    }

    private void Commit()
    {
        if (AgentSettingsStore.Save(_settings))
        {
            HideError();
        }
        else
        {
            ShowError(AgentSettingsStore.LastError ?? L.T("Agent.Settings.SaveFailed", "保存失败。"));
        }

        SyncSideFooter();
        SettingsChanged?.Invoke();
    }

    private void ShowError(string text)
    {
        _errorBody.Text = text;
        _errorText.IsVisible = true;
    }

    private void HideError()
    {
        _errorBody.Text = string.Empty;
        _errorText.IsVisible = false;
    }
}
