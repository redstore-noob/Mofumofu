using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Agent;
using Mofumofu.Launcher.Services.Agent.Mcp;
using NekoUI.Controls;
using NekoUI.Services;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

/// <summary>
/// MofuAgent 设置面板：挂在启动器「设置」页里的独立分栏（供应商 / 生成参数 / 上下文 /
/// 工具 / MCP 服务器 / 记忆）。所有改动防抖落盘，成功后通过
/// <see cref="AgentSettingsStore.SettingsSaved"/> 通知聊天页重载。
///
/// 结构与设置页其它分栏完全一致：setting-group 卡片 + setting-row 行，控件只用
/// ToggleSwitch / ComboBox / TextBox / Slider.ctl 与 primary / ghost 按钮，不加额外装饰。
/// </summary>
public sealed class AgentSettingsPanel : UserControl
{
    private readonly AgentSettings _settings = AgentSettingsStore.Load();
    private readonly AgentToolRegistry _registry = CreateRegistry();
    private readonly DispatcherTimer _saveTimer;

    private AgentProviderConfig? _editing;
    private McpServerConfig? _editingServer;
    private bool _mcpDirty;
    private bool _panelActive;
    private bool _wasActive;
    private bool _showProviderAdvanced;
    private bool _showServerAdvanced;
    private bool _showGenerationAdvanced;
    private bool _showContextAdvanced;
    private bool _showToolsAdvanced;
    private bool _showMcpAdvanced;
    private bool _showMcpServerAdvanced;

    private StackPanel _content = null!;
    private StackPanel _toolListHost = null!;
    private TextBlock _mcpStatus = null!;
    private TextBlock _mcpServerStatus = null!;

    private static AgentToolRegistry CreateRegistry()
    {
        AgentToolRegistry registry = AgentToolRegistry.CreateDefault();
        registry.AddProvider(() => AgentMcp.Tools);
        return registry;
    }

    public AgentSettingsPanel()
    {
        _settings.EnsureProvider();
        _editing = _settings.ActiveProvider;
        _editingServer = _settings.Mcp.Servers.FirstOrDefault();

        _saveTimer = AmbientTimers.Create(TimeSpan.FromMilliseconds(400));
        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            Commit();
        };

        BuildUi();

        AttachedToVisualTree += (_, _) => ActivatePanel();
        DetachedFromVisualTree += (_, _) => DeactivatePanel();
    }

    internal void ActivatePanel()
    {
        if (_panelActive) return;
        _panelActive = true;
        AgentMcp.Changed += OnMcpChanged;
        if (_wasActive) OnMcpChanged();
        else if (_settings.Mcp.Servers.Count > 0 && AgentMcp.Status.Count == 0) _ = RefreshMcpAsync();
        _wasActive = true;
    }

    internal void DeactivatePanel()
    {
        if (!_panelActive) return;
        _panelActive = false;
        AgentMcp.Changed -= OnMcpChanged;
        _saveTimer.Stop();
        Commit();
    }

    // ---------- 骨架 ----------

    private void BuildUi()
    {
        Background = Brushes.Transparent;

        _content = new StackPanel();
        Content = _content;
        Rebuild();

        string? error = AgentSettingsStore.LastError;
        if (!string.IsNullOrWhiteSpace(error)) Shell.Toast(error);
    }

    private void Rebuild()
    {
        _content.Children.Clear();
        _content.Children.Add(BuildProviderGroup());
        _content.Children.Add(BuildGenerationGroup());
        _content.Children.Add(BuildContextGroup());
        _content.Children.Add(BuildToolsGroup());
        _content.Children.Add(BuildMcpGroup());
        _content.Children.Add(BuildMcpServerGroup());
        _content.Children.Add(BuildMemoryGroup());
    }

    // ---------- 供应商 ----------

    private Control BuildProviderGroup()
    {
        var stack = new StackPanel();

        var picker = new ComboBox
        {
            ItemsSource = _settings.Providers,
            SelectedIndex = _editing is null ? -1 : _settings.Providers.IndexOf(_editing),
        };
        picker.SelectionChanged += (_, _) =>
        {
            if (picker.SelectedItem is not AgentProviderConfig provider) return;
            _editing = provider;
            Rebuild();
        };
        stack.Children.Add(SettingRow(L.T("Agent.Settings.Editing", "正在编辑"), null, picker));

        var presets = new ComboBox
        {
            ItemsSource = AgentProviderPresets.All.Select(preset => preset.Name + " · " + preset.Note).ToList(),
            SelectedIndex = 0,
        };
        var add = new Button
        {
            Classes = { "ghost" },
            Content = L.T("Agent.Settings.AddProvider", "添加供应商"),
        };
        add.Click += (_, _) => AddProvider(presets.SelectedIndex);
        stack.Children.Add(SettingRow(L.T("Agent.Settings.Presets", "从预设添加"), null, Row(presets, add)));

        if (_editing is null)
        {
            stack.Children.Add(Hint(L.T("Agent.Settings.NoProvider", "还没有供应商。上面选一个预设添加，填好 Key 与模型就能用。")));
            return Group(L.T("Agent.Settings.Tab.Provider", "供应商"), "IconFluentPlug", stack);
        }

        AgentProviderConfig provider2 = _editing;

        // 常用项只留三行：接口地址、API Key、模型列表。
        stack.Children.Add(TextRow(L.T("Agent.Settings.BaseUrl", "接口地址"),
            L.T("Agent.Settings.BaseUrlHint", "不写协议时，本机地址按 http、其它按 https 补全。"),
            provider2.BaseUrl,
            text =>
            {
                provider2.BaseUrl = AgentProviderPresets.NormalizeBaseUrl(text);
                if (provider2.BaseUrl.Length == 0 && text.Trim().Length > 0)
                    Shell.Toast(L.T("Agent.Settings.BadUrl", "这个地址不可用（协议或主机不被允许）。"));
            }));

        stack.Children.Add(TextRow(L.T("Agent.Settings.ApiKey", "API Key"),
            L.T("Agent.Settings.ApiKeyHint", "本机服务（Ollama / LM Studio）可以留空。"),
            provider2.ApiKey, text => { provider2.ApiKey = text; }, password: true));

        // 模型列表：同步 / 手动添加 + 逐个开关，不再用一大块文本框。
        var sync = new Button
        {
            Classes = { "ghost" },
            Content = L.T("Agent.Settings.SyncModels", "同步模型"),
        };
        sync.Click += (_, _) => _ = SyncModelsAsync(provider2);
        stack.Children.Add(SettingRow(L.T("Agent.Settings.Models", "模型列表"),
            L.T("Agent.Settings.ModelsHint", "从接口同步或手动添加；关掉的模型不会出现在聊天页的模型下拉里。"),
            sync));

        var modelInput = new TextBox
        {
            Width = 250,
            Height = 32,
            PlaceholderText = L.T("Agent.Settings.ModelId", "模型 id"),
        };
        var addModel = new Button
        {
            Classes = { "ghost" },
            Content = L.T("Agent.Settings.AddModel", "添加"),
        };
        addModel.Click += (_, _) => AddModel(provider2, modelInput.Text);
        stack.Children.Add(SettingRow(L.T("Agent.Settings.AddModelRow", "手动添加"), null, Row(modelInput, addModel)));

        if (provider2.Models.Count == 0)
        {
            stack.Children.Add(Hint(L.T("Agent.Settings.NoModels",
                "还没有模型。点「同步模型」从接口拉取，或手动添加一个模型 id。")));
        }

        // 模型行：等宽 id + 开关 + 移除；关掉的模型整行淡化。
        var modelList = new StackPanel();
        foreach (string model in provider2.Models)
        {
            string current = model;
            bool enabled = !provider2.DisabledModels.Contains(current, StringComparer.OrdinalIgnoreCase);

            var line = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
            var idText = new TextBlock
            {
                Classes = { "row-label" },
                Text = current,
                FontFamily = ThemeTokens.MonoFont,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 0, 16, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = enabled ? 1.0 : 0.45,
            };
            line.Children.Add(idText);

            var modelToggle = new ToggleSwitch { IsChecked = enabled, VerticalAlignment = VerticalAlignment.Center };
            modelToggle.IsCheckedChanged += (_, _) =>
            {
                bool on = modelToggle.IsChecked == true;
                provider2.DisabledModels.RemoveAll(name => string.Equals(name, current, StringComparison.OrdinalIgnoreCase));
                if (!on) provider2.DisabledModels.Add(current);
                idText.Opacity = on ? 1.0 : 0.45;
                _settings.EnsureProvider();
                RequestSave();
            };
            Grid.SetColumn(modelToggle, 1);
            line.Children.Add(modelToggle);

            var removeModel = MiniIcon("IconFluentDismiss", L.T("Agent.Settings.RemoveModel", "移除这个模型"), () =>
            {
                provider2.Models.Remove(current);
                provider2.DisabledModels.RemoveAll(name => string.Equals(name, current, StringComparison.OrdinalIgnoreCase));
                _settings.EnsureProvider();
                RequestSave();
                Rebuild();
            });
            Grid.SetColumn(removeModel, 2);
            line.Children.Add(removeModel);

            modelList.Children.Add(new Border { Classes = { "setting-row" }, Child = line });
        }

        // 同步一次可能拉回几十个模型：超过 8 个就限高自滚动，免得把后面的分组顶到很远。
        // 限高取 6 行整（每行 44），右侧留出细线滚动条的位置，别压在「移除」图标上。
        if (provider2.Models.Count > 8)
        {
            modelList.Margin = new Thickness(0, 0, 14, 0);
            stack.Children.Add(new ScrollViewer
            {
                Content = modelList,
                MaxHeight = 264,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            });
        }
        else
        {
            stack.Children.Add(modelList);
        }

        // 名称 / 接口类型 / 额外请求头 / 窗口覆盖 / 工具开关收进「高级选项」，默认折叠。
        var advanced = new StackPanel { IsVisible = _showProviderAdvanced };

        advanced.Children.Add(TextRow(L.T("Agent.Settings.Name", "名称"), null,
            provider2.Name, text => { provider2.Name = text; }));

        var kindBox = new ComboBox
        {
            ItemsSource = AgentProviderPresets.AllKinds.Select(AgentProviderPresets.DescribeKind).ToList(),
            SelectedIndex = AgentProviderPresets.IndexOfKind(provider2.Kind),
        };
        kindBox.SelectionChanged += (_, _) =>
        {
            provider2.Kind = AgentProviderPresets.KindAt(kindBox.SelectedIndex);
            RequestSave();
        };
        advanced.Children.Add(SettingRow(L.T("Agent.Settings.Kind", "接口类型"), null, kindBox));

        advanced.Children.Add(TextAreaRow(L.T("Agent.Settings.Headers", "额外请求头"),
            L.T("Agent.Settings.HeadersHint", "每行一条，格式 Name: Value。只对官方端点生效。"),
            provider2.ExtraHeaders, text => { provider2.ExtraHeaders = text; }));

        advanced.Children.Add(TextRow(L.T("Agent.Settings.ProviderWindow", "上下文窗口覆盖"),
            L.T("Agent.Settings.ProviderWindowHint", "填 0 表示跟随「上下文」里的全局值。"),
            provider2.ContextWindow.ToString(), text => { provider2.ContextWindow = ParseInt(text, 0); }));

        advanced.Children.Add(ToggleRow(L.T("Agent.Settings.SupportsTools", "该接口支持工具调用"),
            L.T("Agent.Settings.SupportsToolsHint", "关掉后不会向这个供应商暴露任何工具（含 MCP）。"),
            provider2.SupportsTools, value => { provider2.SupportsTools = value; }));

        stack.Children.Add(AdvancedRow(L.T("Agent.Settings.Advanced", "高级选项"),
            L.T("Agent.Settings.AdvancedHint", "名称、接口类型、额外请求头、上下文窗口覆盖与工具调用开关。"),
            _showProviderAdvanced, advanced, value => _showProviderAdvanced = value));
        stack.Children.Add(advanced);

        var activate = new Button
        {
            Classes = { "primary" },
            Content = L.T("Agent.Settings.Activate", "设为当前供应商"),
            IsEnabled = _settings.ActiveProviderId != provider2.Id,
        };
        activate.Click += (_, _) =>
        {
            _settings.ActiveProviderId = provider2.Id;
            _settings.EnsureProvider();
            RequestSave();
            Rebuild();
        };

        var test = new Button
        {
            Classes = { "ghost" },
            Content = L.T("Agent.Settings.Test", "测试连接"),
        };
        test.Click += (_, _) => _ = TestProviderAsync(provider2);

        var remove = new Button
        {
            Classes = { "ghost" },
            Content = L.T("Agent.Settings.Remove", "删除"),
        };
        remove.Click += (_, _) => RemoveProvider(provider2);
        stack.Children.Add(Actions(test, remove, activate));

        return Group(L.T("Agent.Settings.Tab.Provider", "供应商"), "IconFluentPlug", stack);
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
            // 预设自带当前在售的推荐模型，省得再去翻各家文档；之后仍可同步 / 增删。
            Models = new List<string>(preset.Models),
        };

        _settings.Providers.Add(provider);
        _settings.ActiveProviderId = provider.Id;
        _settings.EnsureProvider();
        _editing = provider;
        RequestSave();
        Rebuild();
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
            Rebuild();
        });
        var cancel = MofuDialog.Cancel(L.T("Common.Cancel", "取消"), () => MofuDialog.Close(panel));
        panel.Children.Add(MofuDialog.Footer(cancel, confirm));
        Shell.Dialog(panel, L.T("Agent.Settings.Remove", "删除供应商"), this);
    }

    private async Task SyncModelsAsync(AgentProviderConfig provider)
    {
        Commit();
        (bool ok, string message, List<string> models) =
            await AgentClient.ListModelsAsync(provider.Clone(), CancellationToken.None);
        if (!ok)
        {
            Shell.Toast(message);
            return;
        }

        int added = 0;
        foreach (string id in models)
        {
            if (provider.Models.Contains(id, StringComparer.OrdinalIgnoreCase)) continue;
            provider.Models.Add(id);
            added++;
        }

        _settings.EnsureProvider();
        RequestSave();
        Rebuild();
        Shell.Toast(added > 0
            ? L.T("Agent.Settings.ModelsSynced", "已同步：新增 {0} 个，共 {1} 个模型。", added, provider.Models.Count)
            : L.T("Agent.Settings.ModelsUpToDate", "模型列表已是最新（共 {0} 个）。", provider.Models.Count));
    }

    private void AddModel(AgentProviderConfig provider, string? text)
    {
        string id = (text ?? string.Empty).Trim();
        if (id.Length == 0) return;

        if (!provider.Models.Contains(id, StringComparer.OrdinalIgnoreCase)) provider.Models.Add(id);
        provider.DisabledModels.RemoveAll(name => string.Equals(name, id, StringComparison.OrdinalIgnoreCase));
        _settings.EnsureProvider();
        RequestSave();
        Rebuild();
    }

    private async Task TestProviderAsync(AgentProviderConfig provider)
    {
        List<string> enabled = provider.EnabledModels;
        string model = enabled.Contains(_settings.ActiveModel, StringComparer.Ordinal)
            ? _settings.ActiveModel
            : enabled.FirstOrDefault() ?? string.Empty;
        if (model.Length == 0)
        {
            Shell.Toast(L.T("Agent.Settings.TestNoModel", "先给这个供应商填至少一个模型。"));
            return;
        }

        Commit();
        (bool ok, string message) = await AgentClient.TestAsync(provider.Clone(), model, CancellationToken.None);
        Shell.Toast(ok ? L.T("Agent.Settings.TestOk", "连接正常") + " · " + message : message);
    }

    // ---------- 生成参数 ----------

    private Control BuildGenerationGroup()
    {
        var stack = new StackPanel();

        // 常用项只留系统提示词；数值类参数很少动，收进「高级选项」。
        stack.Children.Add(TextAreaRow(L.T("Agent.Settings.SystemPrompt", "系统提示词"), null,
            _settings.SystemPrompt, text => { _settings.SystemPrompt = text; }, 150));

        var reset = new Button
        {
            Classes = { "ghost" },
            Content = L.T("Agent.Settings.ResetPrompt", "恢复默认提示词"),
        };
        reset.Click += (_, _) =>
        {
            _settings.SystemPrompt = AgentSettings.DefaultSystemPrompt;
            RequestSave();
            Rebuild();
        };
        stack.Children.Add(Actions(reset));

        var advanced = new StackPanel { IsVisible = _showGenerationAdvanced };

        advanced.Children.Add(TextRow(L.T("Agent.Settings.MaxOutput", "单次最大输出 tokens"), null,
            _settings.MaxOutputTokens.ToString(),
            text => { _settings.MaxOutputTokens = Math.Clamp(ParseInt(text, _settings.MaxOutputTokens), 1, AgentOutputLimits.Maximum); }));

        var thinkingBox = new ComboBox
        {
            ItemsSource = AgentThinking.All.Select(AgentThinking.Describe).ToList(),
            SelectedIndex = AgentThinking.IndexOf(_settings.Thinking),
            Width = 250,
        };
        thinkingBox.SelectionChanged += (_, _) =>
        {
            if (thinkingBox.SelectedIndex < 0) return;
            _settings.Thinking = AgentThinking.At(thinkingBox.SelectedIndex);
            RequestSave();
        };
        advanced.Children.Add(SettingRow(L.T("Agent.Settings.Thinking", "思考强度"),
            L.T("Agent.Settings.ThinkingHint", "推理模型想多少：默认不干预；调高更准，但更慢更贵。接口不认这个参数时会自动去掉。"),
            thinkingBox));

        advanced.Children.Add(SliderRow(L.T("Agent.Settings.TopP", "Top P"), null,
            0.1, 1.0, 0.05, _settings.TopP, value => { _settings.TopP = value; }));

        advanced.Children.Add(ToggleRow(L.T("Agent.Settings.Streaming", "流式输出"),
            L.T("Agent.Settings.StreamingHint", "关掉后会等整段回复生成完再显示。"),
            _settings.Streaming, value => { _settings.Streaming = value; }));

        advanced.Children.Add(SliderRow(L.T("Agent.Settings.ToolRounds", "单轮最多工具轮次"),
            L.T("Agent.Settings.ToolRoundsHint", "防止模型反复调用工具陷入死循环。"),
            1, 20, 1, _settings.MaxToolRounds, value => { _settings.MaxToolRounds = (int)value; }, "0"));

        stack.Children.Add(AdvancedRow(L.T("Agent.Settings.Advanced", "高级选项"),
            L.T("Agent.Settings.GenerationAdvancedHint", "单次最大输出、Top P、流式输出与单轮工具轮次。"),
            _showGenerationAdvanced, advanced, value => _showGenerationAdvanced = value));
        stack.Children.Add(advanced);

        return Group(L.T("Agent.Settings.Tab.Generation", "生成参数"), "IconFluentSparkle", stack);
    }

    // ---------- 上下文 ----------

    private Control BuildContextGroup()
    {
        var stack = new StackPanel();

        // 常用项只留一个开关；窗口大小与缩减阈值属于调参，收进「高级选项」。
        stack.Children.Add(ToggleRow(L.T("Agent.Settings.AutoCompact", "自动缩减上下文"),
            L.T("Agent.Settings.AutoCompactHint", "占用超过阈值时只发送最近若干条消息，本地记录保持不变。"),
            _settings.AutoCompact, value => { _settings.AutoCompact = value; }));

        var advanced = new StackPanel { IsVisible = _showContextAdvanced };

        advanced.Children.Add(TextRow(L.T("Agent.Settings.Window", "全局上下文窗口"),
            L.T("Agent.Settings.WindowHint", "供应商单独填了覆盖值时以供应商为准。"),
            _settings.ContextWindow.ToString(),
            text => { _settings.ContextWindow = Math.Max(2048, ParseInt(text, _settings.ContextWindow)); }));

        advanced.Children.Add(SliderRow(L.T("Agent.Settings.CompactAt", "触发阈值"),
            L.T("Agent.Settings.CompactAtHint", "上下文占用超过这个比例时开始缩减。"),
            0.3, 0.95, 0.05, _settings.CompactAt, value => { _settings.CompactAt = value; }));

        advanced.Children.Add(SliderRow(L.T("Agent.Settings.KeepRecent", "保留最近消息数"),
            L.T("Agent.Settings.KeepRecentHint", "缩减后至少保留这么多条最近消息。"),
            2, 60, 1, _settings.KeepRecentMessages, value => { _settings.KeepRecentMessages = (int)value; }, "0"));

        stack.Children.Add(AdvancedRow(L.T("Agent.Settings.Advanced", "高级选项"),
            L.T("Agent.Settings.ContextAdvancedHint", "全局上下文窗口、触发阈值与保留最近消息数。"),
            _showContextAdvanced, advanced, value => _showContextAdvanced = value));
        stack.Children.Add(advanced);

        return Group(L.T("Agent.Settings.Tab.Context", "上下文"), "IconFluentBox", stack);
    }

    // ---------- 工具 ----------

    private Control BuildToolsGroup()
    {
        var stack = new StackPanel();

        // 常用项只留「启用工具」和「写入前先确认」两个开关；
        // 逐个工具的开关有十几行，默认折叠起来。
        stack.Children.Add(ToggleRow(L.T("Agent.Settings.ToolsEnabled", "启用工具"),
            L.T("Agent.Settings.ToolsEnabledHint", "关掉后 MofuAgent 只能聊天，不能操作启动器，也不能用 MCP 工具。"),
            _settings.Tools.Enabled, value => { _settings.Tools.Enabled = value; }));

        // 权限三档取代了原来的「写入前先确认」开关：ConfirmWrites 仍然保留在设置里，跟随这里的选项。
        var approvalBox = new ComboBox
        {
            ItemsSource = AgentApproval.All.Select(AgentApproval.Describe).ToList(),
            SelectedIndex = AgentApproval.IndexOf(_settings.Tools.Approval),
            Width = 250,
        };
        approvalBox.SelectionChanged += (_, _) =>
        {
            if (approvalBox.SelectedIndex < 0) return;
            AgentApprovalMode mode = AgentApproval.At(approvalBox.SelectedIndex);
            _settings.Tools.Approval = mode;
            _settings.Tools.ConfirmWrites = mode != AgentApprovalMode.Always;
            RequestSave();
        };
        stack.Children.Add(SettingRow(L.T("Agent.Settings.Approval", "权限模式"),
            L.T("Agent.Settings.ApprovalHint", "写入类操作怎么放行：每次询问 / 始终允许。聊天输入框旁也能切。"),
            approvalBox));

        stack.Children.Add(TextRow(L.T("Agent.Settings.Workspace", "工作目录"),
            L.T("Agent.Settings.WorkspaceHint", "Shell 模式下文件工具与命令的工作目录；留空 = 启动器所在目录。目录之外的路径一律拒绝。"),
            _settings.Tools.WorkspaceRoot, text => { _settings.Tools.WorkspaceRoot = text.Trim(); }));

        var advanced = new StackPanel { IsVisible = _showToolsAdvanced };

        advanced.Children.Add(ToggleRow(L.T("Agent.Settings.LauncherControl", "允许操作启动器"),
            L.T("Agent.Settings.LauncherControlHint", "关闭后不会暴露 launcher.* 系列工具。"),
            _settings.Tools.LauncherControl, value => { _settings.Tools.LauncherControl = value; }));

        advanced.Children.Add(SliderRow(L.T("Agent.Settings.Timeout", "单个工具超时（秒）"), null,
            3, 120, 1, _settings.Tools.TimeoutSeconds, value => { _settings.Tools.TimeoutSeconds = (int)value; }, "0"));

        _toolListHost = new StackPanel();
        advanced.Children.Add(_toolListHost);
        FillToolList();

        stack.Children.Add(AdvancedRow(L.T("Agent.Settings.Advanced", "高级选项"),
            L.T("Agent.Settings.ToolsAdvancedHint", "允许操作启动器、单工具超时与逐个工具的开关。"),
            _showToolsAdvanced, advanced, value => _showToolsAdvanced = value));
        stack.Children.Add(advanced);

        return Group(L.T("Agent.Settings.Tab.Tools", "工具"), "IconFluentWrench", stack);
    }

    private void FillToolList()
    {
        _toolListHost.Children.Clear();

        List<AgentToolDefinition> tools = _registry.All.OrderBy(tool => tool.Name, StringComparer.Ordinal).ToList();
        if (tools.Count == 0)
        {
            _toolListHost.Children.Add(Hint(L.T("Agent.Settings.NoTools", "当前没有任何可用工具。")));
            return;
        }

        foreach (AgentToolDefinition tool in tools)
        {
            AgentToolDefinition current = tool;
            bool enabled = !_settings.Tools.DisabledTools.Contains(current.Name, StringComparer.OrdinalIgnoreCase);
            _toolListHost.Children.Add(ToggleRow(current.Name, current.Description, enabled, value =>
            {
                _settings.Tools.DisabledTools.RemoveAll(name => string.Equals(name, current.Name, StringComparison.OrdinalIgnoreCase));
                if (!value) _settings.Tools.DisabledTools.Add(current.Name);
            }));
        }
    }

    // ---------- MCP ----------

    private Control BuildMcpGroup()
    {
        var stack = new StackPanel();

        stack.Children.Add(ToggleRow(L.T("Agent.Settings.Mcp.Enabled", "启用 MCP 服务器"),
            L.T("Agent.Settings.Mcp.EnabledHint", "把外部 MCP 服务器提供的工具并入 MofuAgent 的工具列表。"),
            _settings.Mcp.Enabled, value => { _settings.Mcp.Enabled = value; TouchMcp(); }));


        if (_settings.Mcp.Servers.Count > 0)
        {
            var picker = new ComboBox
            {
                ItemsSource = _settings.Mcp.Servers,
                SelectedIndex = _editingServer is null ? -1 : _settings.Mcp.Servers.IndexOf(_editingServer),
            };
            picker.SelectionChanged += (_, _) =>
            {
                if (picker.SelectedItem is not McpServerConfig server) return;
                _editingServer = server;
                Rebuild();
            };
            stack.Children.Add(SettingRow(L.T("Agent.Settings.Editing", "正在编辑"), null, picker));
        }

        if (_editingServer is not null) BuildServerEditor(stack, _editingServer);

        _mcpStatus = new TextBlock
        {
            Classes = { "row-hint" },
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(2, 8, 0, 0),
        };
        stack.Children.Add(_mcpStatus);
        UpdateMcpStatus();

        var add = new Button
        {
            Classes = { "primary" },
            Content = L.T("Agent.Settings.Mcp.Add", "添加服务器"),
        };
        add.Click += (_, _) => AddServer();

        var import = new Button
        {
            Classes = { "ghost" },
            Content = L.T("Agent.Settings.Mcp.Import", "导入 JSON"),
        };
        import.Click += (_, _) => ImportJson();

        var reconnect = new Button
        {
            Classes = { "ghost" },
            Content = L.T("Agent.Settings.Mcp.Reconnect", "重新连接"),
        };
        reconnect.Click += (_, _) => _ = RefreshMcpAsync();

        if (_editingServer is null)
        {
            stack.Children.Add(Actions(import, reconnect, add));
        }
        else
        {
            McpServerConfig current = _editingServer;
            var test = new Button
            {
                Classes = { "ghost" },
                Content = L.T("Agent.Settings.Mcp.Test", "测试连接"),
            };
            test.Click += (_, _) => _ = TestServerAsync(current);

            var remove = new Button
            {
                Classes = { "ghost" },
                Content = L.T("Agent.Settings.Mcp.Remove", "删除服务器"),
            };
            remove.Click += (_, _) => RemoveServer(current);
            stack.Children.Add(Actions(import, reconnect, test, remove, add));
        }

        // 非官方端点放行开关属于安全项，默认关闭且收进「高级选项」。
        var advanced = new StackPanel { IsVisible = _showMcpAdvanced };
        advanced.Children.Add(ToggleRow(L.T("Agent.Settings.Mcp.Untrusted", "允许自定义 / 本机端点使用 MCP 工具"),
            L.T("Agent.Settings.Mcp.UntrustedHint", "默认关闭：MCP 工具可能读取本机信息，不暴露给非官方端点。"),
            _settings.Mcp.AllowUntrustedEndpoints, value => { _settings.Mcp.AllowUntrustedEndpoints = value; TouchMcp(); }));

        stack.Children.Add(AdvancedRow(L.T("Agent.Settings.Mcp.Security", "安全选项"),
            L.T("Agent.Settings.McpAdvancedHint", "是否允许自定义 / 本机端点使用 MCP 工具。"),
            _showMcpAdvanced, advanced, value => _showMcpAdvanced = value));
        stack.Children.Add(advanced);

        return Group(L.T("Agent.Settings.Tab.Mcp", "MCP 服务器"), "IconFluentServer", stack);
    }

    private void BuildServerEditor(StackPanel stack, McpServerConfig server)
    {
        McpServerConfig current = server;

        stack.Children.Add(ToggleRow(L.T("Agent.Settings.Mcp.ServerEnabled", "启用这个服务器"), null,
            current.Enabled, value => { current.Enabled = value; TouchMcp(); }));

        var transport = new ComboBox
        {
            ItemsSource = new List<string> { "stdio（本机进程）", "HTTP（远程 / 本机端点）" },
            SelectedIndex = current.Transport == McpTransport.Http ? 1 : 0,
        };
        transport.SelectionChanged += (_, _) =>
        {
            current.Transport = transport.SelectedIndex == 1 ? McpTransport.Http : McpTransport.Stdio;
            TouchMcp();
            Rebuild();
        };
        stack.Children.Add(SettingRow(L.T("Agent.Settings.Mcp.Transport", "传输方式"), null, transport));

        var advanced = new StackPanel { IsVisible = _showServerAdvanced };

        if (current.Transport == McpTransport.Stdio)
        {
            stack.Children.Add(TextRow(L.T("Agent.Settings.Mcp.Command", "启动命令"),
                L.T("Agent.Settings.Mcp.CommandHint", "可执行文件路径，或 PATH 里的命令名，例如 npx、uvx、python。"),
                current.Command, text => { current.Command = text; TouchMcp(); }));

            stack.Children.Add(TextRow(L.T("Agent.Settings.Mcp.Arguments", "参数"),
                L.T("Agent.Settings.Mcp.ArgumentsHint", "一整行命令行参数，带空格的用双引号包起来。"),
                current.Arguments, text => { current.Arguments = text; TouchMcp(); }));

            advanced.Children.Add(TextRow(L.T("Agent.Settings.Mcp.WorkDir", "工作目录"),
                L.T("Agent.Settings.Mcp.WorkDirHint", "留空则继承启动器的工作目录。"),
                current.WorkingDirectory, text => { current.WorkingDirectory = text; TouchMcp(); }));

            advanced.Children.Add(TextAreaRow(L.T("Agent.Settings.Mcp.Environment", "环境变量"),
                L.T("Agent.Settings.Mcp.EnvironmentHint", "每行一条 KEY=VALUE，落盘时加密。"),
                current.Environment, text => { current.Environment = text; TouchMcp(); }));
        }
        else
        {
            stack.Children.Add(TextRow(L.T("Agent.Settings.Mcp.Url", "服务器地址"),
                L.T("Agent.Settings.Mcp.UrlHint", "Streamable HTTP 端点，例如 http://localhost:3000/mcp。"),
                current.Url, text => { current.Url = text; TouchMcp(); }));

            advanced.Children.Add(TextAreaRow(L.T("Agent.Settings.Mcp.Headers", "请求头"),
                L.T("Agent.Settings.Mcp.HeadersHint", "每行一条 Name: Value，落盘时加密。"),
                current.Headers, text => { current.Headers = text; TouchMcp(); }));
        }

        advanced.Children.Add(TextRow(L.T("Agent.Settings.Name", "名称"), null,
            current.Name, text => { current.Name = text; TouchMcp(); }));

        advanced.Children.Add(ToggleRow(L.T("Agent.Settings.Mcp.AutoApprove", "免确认执行"),
            L.T("Agent.Settings.Mcp.AutoApproveHint", "勾上后这个服务器的工具不再逐次弹窗确认。"),
            current.AutoApprove, value => { current.AutoApprove = value; TouchMcp(); }));

        advanced.Children.Add(SliderRow(L.T("Agent.Settings.Mcp.Timeout", "单次请求超时（秒）"), null,
            5, 300, 5, Math.Clamp(current.TimeoutSeconds, 5, 300), value => { current.TimeoutSeconds = (int)value; TouchMcp(); }, "0"));

        stack.Children.Add(AdvancedRow(L.T("Agent.Settings.Advanced", "高级选项"),
            L.T("Agent.Settings.Mcp.AdvancedHint", "名称、免确认执行、工作目录、环境变量 / 请求头与单次请求超时。"),
            _showServerAdvanced, advanced, value => _showServerAdvanced = value));
        stack.Children.Add(advanced);
    }

    private void UpdateMcpStatus()
    {
        if (_mcpStatus is null) return;

        if (_settings.Mcp.Servers.Count == 0)
        {
            _mcpStatus.Text = L.T("Agent.Settings.Mcp.Empty",
                "还没有 MCP 服务器。可以手动添加，也可以直接导入常见的 mcpServers 配置 JSON。");
            return;
        }

        if (!_settings.Mcp.Enabled)
        {
            _mcpStatus.Text = L.T("Agent.Settings.Mcp.Off", "MCP 已关闭。");
            return;
        }

        McpServerConfig? current = _editingServer;
        McpServerStatus? status = current is null
            ? null
            : AgentMcp.Status.FirstOrDefault(item => item.Id == current.Id);
        _mcpStatus.Text = current is null ? string.Empty : DescribeStatus(current, status);
    }

    private static string DescribeStatus(McpServerConfig server, McpServerStatus? status)
    {
        if (!server.Enabled) return L.T("Agent.Settings.Mcp.Disabled", "已停用");
        if (status is null) return L.T("Agent.Settings.Mcp.NotConnected", "尚未连接");
        if (!status.Connected) return status.Error ?? L.T("Agent.Settings.Mcp.Failed", "连接失败");
        return L.T("Agent.Settings.Mcp.Connected", "已连接 · {0} 个工具", status.ToolCount);
    }

    private void AddServer()
    {
        var server = new McpServerConfig
        {
            Name = L.T("Agent.Settings.Mcp.NewName", "新服务器"),
            Transport = McpTransport.Stdio,
        };

        _settings.Mcp.Servers.Add(server);
        _editingServer = server;
        TouchMcp();
        Rebuild();
    }

    private void RemoveServer(McpServerConfig server)
    {
        var panel = MofuDialog.Stack();
        panel.Children.Add(MofuDialog.Message(
            L.T("Agent.Settings.Mcp.RemoveConfirm", "删除 MCP 服务器「{0}」？", server.DisplayName)));
        var confirm = MofuDialog.Danger(L.T("Agent.Settings.Mcp.Remove", "删除服务器"), () =>
        {
            _settings.Mcp.Servers.Remove(server);
            if (ReferenceEquals(_editingServer, server)) _editingServer = _settings.Mcp.Servers.FirstOrDefault();
            TouchMcp();
            Rebuild();
        });
        var cancel = MofuDialog.Cancel(L.T("Common.Cancel", "取消"), () => MofuDialog.Close(panel));
        panel.Children.Add(MofuDialog.Footer(cancel, confirm));
        Shell.Dialog(panel, L.T("Agent.Settings.Mcp.Remove", "删除服务器"), this);
    }

    private void ImportJson()
    {
        var panel = MofuDialog.Stack(520);
        panel.Children.Add(MofuDialog.Message(
            L.T("Agent.Settings.Mcp.ImportHint", "粘贴 mcpServers 配置 JSON（Claude Desktop / Cursor / VS Code 那种格式都行）：")));

        var box = new TextBox
        {
            AcceptsReturn = true,
            Height = 260,
            TextWrapping = TextWrapping.NoWrap,
            PlaceholderText = "{ \"mcpServers\": { \"名字\": { \"command\": \"...\", \"args\": [] } } }",
        };
        panel.Children.Add(box);

        var cancel = MofuDialog.Cancel(L.T("Common.Cancel", "取消"), () => MofuDialog.Close(panel));
        var confirm = MofuDialog.Confirm(L.T("Common.OK", "确定"), () =>
        {
            (IReadOnlyList<McpServerConfig> servers, string? error) = McpConfigJson.Parse(box.Text);
            if (error is not null)
            {
                Shell.Toast(error);
                return;
            }

            foreach (McpServerConfig server in servers) _settings.Mcp.Servers.Add(server);
            _editingServer = servers.LastOrDefault() ?? _editingServer;
            MofuDialog.Close(panel);
            TouchMcp();
            Rebuild();
            Shell.Toast(L.T("Agent.Settings.Mcp.Imported", "已导入 {0} 个服务器。", servers.Count));
        });
        panel.Children.Add(MofuDialog.Footer(cancel, confirm));
        Shell.Dialog(panel, L.T("Agent.Settings.Mcp.Import", "导入 MCP 配置"), this);
    }

    private async Task TestServerAsync(McpServerConfig server)
    {
        Commit();
        _mcpStatus.Text = L.T("Agent.Settings.Mcp.Testing", "正在测试 MCP 连接…");
        (bool ok, string message) = await AgentMcp.TestAsync(server, CancellationToken.None);
        UpdateMcpStatus();
        Shell.Toast(ok ? L.T("Agent.Settings.TestOk", "连接正常") + " · " + message : message);
    }

    private async Task RefreshMcpAsync()
    {
        _mcpStatus.Text = L.T("Agent.Settings.Mcp.Connecting", "正在连接 MCP 服务器…");
        try
        {
            await AgentMcp.RefreshAsync(_settings);
            UpdateMcpStatus();
        }
        catch (Exception error)
        {
            _mcpStatus.Text = L.T("Agent.Settings.TestFailed", "连接失败");
            Shell.Toast(error.Message);
        }
    }

    private void OnMcpChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (!_panelActive || _toolListHost is null) return;
        FillToolList();
        UpdateMcpStatus();
    });

    private void TouchMcp()
    {
        _mcpDirty = true;
        RequestSave();
    }

    // ---------- MCP 服务端（对外） ----------

    private Control BuildMcpServerGroup()
    {
        var stack = new StackPanel();

        stack.Children.Add(ToggleRow(L.T("Agent.Settings.McpServer.Enabled", "允许外部工具连接"),
            L.T("Agent.Settings.McpServer.EnabledHint", "把启动器作为 MCP 服务器开放给外部工具（Claude Code / Cursor 等），只监听本机回环地址。"),
            _settings.McpServer.Enabled, value =>
            {
                _settings.McpServer.Enabled = value;
                LauncherMcpServer.Apply(_settings);
                UpdateMcpServerStatus();
            }));

        stack.Children.Add(ToggleRow(L.T("Agent.Settings.McpServer.AllowWrites", "允许外部工具执行写操作"),
            L.T("Agent.Settings.McpServer.AllowWritesHint", "默认只开放只读工具。打开后外部工具可以启动游戏、切换页面、弹提示，每次调用仍会在启动器里弹窗确认。"),
            _settings.McpServer.AllowWrites, value => { _settings.McpServer.AllowWrites = value; }));

        _mcpServerStatus = Hint(string.Empty);
        UpdateMcpServerStatus();
        stack.Children.Add(_mcpServerStatus);

        var advanced = new StackPanel { IsVisible = _showMcpServerAdvanced };

        advanced.Children.Add(TextRow(L.T("Agent.Settings.McpServer.Port", "端口"),
            L.T("Agent.Settings.McpServer.PortHint", "填 0 表示每次启动自动挑一个空闲端口；改了会立刻重启端点。"),
            _settings.McpServer.Port.ToString(),
            text => { _settings.McpServer.Port = Math.Clamp(ParseInt(text, 0), 0, 65535); }));

        var copy = new Button
        {
            Classes = { "ghost" },
            Content = L.T("Agent.Settings.McpServer.Copy", "复制配置 JSON"),
        };
        copy.Click += (_, _) => _ = CopyServerConfigAsync();
        advanced.Children.Add(Actions(copy));

        stack.Children.Add(AdvancedRow(L.T("Agent.Settings.Advanced", "高级选项"),
            L.T("Agent.Settings.McpServer.AdvancedHint", "监听端口与外部工具的接入配置。"),
            _showMcpServerAdvanced, advanced, value => _showMcpServerAdvanced = value));
        stack.Children.Add(advanced);

        return Group(L.T("Agent.Settings.Tab.McpServer", "MCP 服务端（对外）"), "IconFluentServer", stack);
    }

    private void UpdateMcpServerStatus()
    {
        if (_mcpServerStatus is null) return;

        _mcpServerStatus.Text = LauncherMcpServer.IsRunning
            ? L.T("Agent.Settings.McpServer.Running", "已启动 · {0}", LauncherMcpServer.Endpoint)
            : LauncherMcpServer.Error is { Length: > 0 } failure
                ? failure
                : L.T("Agent.Settings.McpServer.Stopped", "未启动。打开上面的开关后，外部工具就能连进来。");
    }

    /// <summary>外部工具的接入配置：把启动器当 stdio MCP 服务器拉起来。</summary>
    private async Task CopyServerConfigAsync()
    {
        string exe = (Environment.ProcessPath ?? "Mofumofu.Launcher.exe").Replace("\\", "\\\\");
        string json =
            "{\n  \"mcpServers\": {\n    \"mofuagent\": {\n      \"command\": \"" + exe + "\",\n      \"args\": [\"--mcp\"]\n    }\n  }\n}";

        try
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(json);
            Shell.Toast(L.T("Agent.Settings.McpServer.Copied", "已复制配置，粘贴到外部工具的 MCP 配置里即可。"));
        }
        catch (Exception error)
        {
            Shell.Toast(error.Message);
        }
    }

    // ---------- 记忆 ----------

    private Control BuildMemoryGroup()
    {
        var stack = new StackPanel();

        var input = new TextBox
        {
            Width = 250,
            Height = 32,
            PlaceholderText = L.T("Agent.Settings.MemoryHint", "写一条想让 MofuAgent 长期记住的事"),
        };
        var add = new Button
        {
            Classes = { "ghost" },
            Content = L.T("Agent.Settings.MemoryAdd", "添加"),
        };
        add.Click += (_, _) =>
        {
            string note = input.Text?.Trim() ?? string.Empty;
            if (note.Length == 0) return;
            AgentMemory.Add(note);
            Rebuild();
        };
        stack.Children.Add(SettingRow(L.T("Agent.Settings.Memory", "本地记忆"),
            L.T("Agent.Settings.MemoryHint", "写一条想让 MofuAgent 长期记住的事"), Row(input, add)));

        IReadOnlyList<string> notes = AgentMemory.All();
        if (notes.Count == 0)
            stack.Children.Add(Hint(L.T("Agent.Settings.MemoryEmpty", "还没有记忆。MofuAgent 也可以在对话里自己记。")));

        var noteList = new StackPanel();

        for (int index = notes.Count - 1; index >= 0; index--)
        {
            string note = notes[index];
            var line = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            line.Children.Add(new TextBlock
            {
                Classes = { "row-label" },
                Text = note,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 16, 0),
                VerticalAlignment = VerticalAlignment.Center,
            });

            var remove = MiniIcon("IconFluentDismiss", L.T("Agent.Settings.MemoryRemove", "删除这条记忆"), () =>
            {
                AgentMemory.Remove(note);
                Rebuild();
            });
            Grid.SetColumn(remove, 1);
            line.Children.Add(remove);
            noteList.Children.Add(new Border { Classes = { "setting-row" }, Child = line });
        }

        // 记忆攒多了同样限高自滚动，不把整页撑长。
        if (notes.Count > 8)
        {
            noteList.Margin = new Thickness(0, 0, 14, 0);
            stack.Children.Add(new ScrollViewer
            {
                Content = noteList,
                MaxHeight = 264,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            });
        }
        else
        {
            stack.Children.Add(noteList);
        }

        return Group(L.T("Agent.Settings.Tab.Memory", "记忆"), "IconMemory", stack);
    }

    // ---------- 控件工厂 ----------

    private static NekoCard Group(string title, string icon, Control content)
    {
        var card = new NekoCard
        {
            Classes = { "setting-group" },
            Padding = new Thickness(18, 14),
            Margin = new Thickness(0, 0, 0, 12),
        };
        UiShapes.BindCorner(card, NekoCard.CornerRadiusProperty, "ShapeCard");

        var stack = new StackPanel();
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Margin = new Thickness(0, 0, 0, 8) };
        head.Children.Add(new Border
        {
            Width = 30,
            Height = 30,
            CornerRadius = UiShapes.IconContainer,
            Background = ThemeTokens.Brush("NekoAccentSoftBrush"),
            Child = new IconParkIcon
            {
                Kind = icon,
                Width = 15,
                Height = 15,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        });

        var titleText = new TextBlock
        {
            Classes = { "group-title" },
            Text = title,
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(titleText, 1);
        head.Children.Add(titleText);

        stack.Children.Add(head);
        stack.Children.Add(content);

        card.Content = stack;
        card.Loaded += (_, _) => GlassEffects.ApplyToCard(card);
        return card;
    }

    private static Control SettingRow(string label, string? hint, Control control)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var text = new StackPanel
        {
            Spacing = 2,
            Margin = new Thickness(0, 0, 16, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        text.Children.Add(new TextBlock { Classes = { "row-label" }, Text = label });
        if (!string.IsNullOrWhiteSpace(hint))
            text.Children.Add(new TextBlock { Classes = { "row-hint" }, Text = hint });
        grid.Children.Add(text);

        control.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(control, 1);
        grid.Children.Add(control);
        return new Border { Classes = { "setting-row" }, Child = grid };
    }

    private Control TextRow(string label, string? hint, string value, Action<string> onChange, bool password = false)
    {
        var box = new TextBox { Text = value, Width = 250, Height = 32 };
        if (password) box.PasswordChar = '●';
        box.TextChanged += (_, _) =>
        {
            onChange(box.Text ?? string.Empty);
            RequestSave();
        };
        return SettingRow(label, hint, box);
    }

    private Control TextAreaRow(string label, string? hint, string value, Action<string> onChange, double height = 110)
    {
        var box = new TextBox
        {
            Text = value,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = height,
        };
        box.TextChanged += (_, _) =>
        {
            onChange(box.Text ?? string.Empty);
            RequestSave();
        };

        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(new TextBlock { Classes = { "row-label" }, Text = label });
        stack.Children.Add(box);
        if (!string.IsNullOrWhiteSpace(hint))
            stack.Children.Add(new TextBlock { Classes = { "row-hint" }, Text = hint });
        return new Border { Classes = { "setting-row" }, Child = stack };
    }

    private Control ToggleRow(string label, string? hint, bool value, Action<bool> onChange)
    {
        var toggle = new ToggleSwitch { IsChecked = value, VerticalAlignment = VerticalAlignment.Center };
        toggle.IsCheckedChanged += (_, _) =>
        {
            onChange(toggle.IsChecked == true);
            RequestSave();
        };
        return SettingRow(label, hint, toggle);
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
            IsSnapToTickEnabled = true,
        };
        var text = new TextBlock
        {
            Classes = { "value-text" },
            Text = value.ToString(format),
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

        var right = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center,
        };
        right.Children.Add(text);
        right.Children.Add(slider);
        return SettingRow(label, hint, right);
    }

    /// <summary>「高级选项」开关行：只控制给定内容块的显隐，不触发落盘。</summary>
    private static Control AdvancedRow(string label, string hint, bool expanded, Control content, Action<bool> onChange)
    {
        var toggle = new ToggleSwitch { IsChecked = expanded, VerticalAlignment = VerticalAlignment.Center };
        toggle.IsCheckedChanged += (_, _) =>
        {
            bool value = toggle.IsChecked == true;
            content.IsVisible = value;
            onChange(value);
        };
        return SettingRow(label, hint, toggle);
    }

    private static StackPanel Row(params Control[] controls)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        foreach (Control control in controls) row.Children.Add(control);
        return row;
    }

    private static StackPanel Actions(params Button[] buttons)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 8, 0, 0),
        };
        foreach (Button button in buttons) row.Children.Add(button);
        return row;
    }

    private static TextBlock Hint(string text) => new()
    {
        Classes = { "row-hint" },
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(2, 8, 0, 0),
    };

    private static Button MiniIcon(string kind, string tip, Action onClick)
    {
        var button = new Button
        {
            Classes = { "icon" },
            Width = 24,
            Height = 24,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            Content = new IconParkIcon { Kind = kind, Width = 13, Height = 13 },
        };
        ToolTip.SetTip(button, tip);
        button.Click += (_, _) => onClick();
        return button;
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
        // 聊天页会单独写回会话 id / 检查器开关 / 侧栏折叠态：落盘前从磁盘取回，避免两边互相覆盖。
        AgentSettings onDisk = AgentSettingsStore.Load();
        _settings.LastConversationId = onDisk.LastConversationId;
        _settings.ShowInspector = onDisk.ShowInspector;
        _settings.SessionsCollapsed = onDisk.SessionsCollapsed;

        if (!AgentSettingsStore.Save(_settings))
            Shell.Toast(AgentSettingsStore.LastError ?? L.T("Agent.Settings.SaveFailed", "保存失败。"));

        if (!_mcpDirty) return;
        _mcpDirty = false;
        _ = RefreshMcpAsync();
    }
}
