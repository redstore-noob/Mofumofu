using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Creator;
using NekoUI.Controls;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

/// <summary>
/// 渐变文字工作台：左侧预设色板，中间多行文本 / 输出格式 / 可视化色标编辑，
/// 右侧逐字素簇真实预览（非 CSS 近似）与可复制代码。布局参照指令生成器工作室。
/// </summary>
public sealed class GradientTextPage : UserControl
{
    private const double DefaultWidth = 1400;

    private static readonly (string Name, string[] Colors)[] Palettes =
    [
        ("Mofumofu", ["#38BDF8", "#A855F7", "#F472B6"]),
        ("日落熔金", ["#F97316", "#FB7185", "#FACC15"]),
        ("海洋之心", ["#06B6D4", "#3B82F6", "#6366F1"]),
        ("樱花物语", ["#FDA4AF", "#F472B6", "#C084FC"]),
        ("翡翠森林", ["#34D399", "#A3E635", "#FDE047"]),
        ("熔岩余烬", ["#EF4444", "#F97316", "#FDE047"]),
        ("银河漫游", ["#6366F1", "#A855F7", "#EC4899"]),
        ("冰川薄荷", ["#2DD4BF", "#67E8F9", "#E0F2FE"]),
        ("彩虹糖果", ["#FB7185", "#FBBF24", "#4ADE80", "#38BDF8", "#A78BFA"]),
        ("暮色玫瑰", ["#F43F5E", "#A855F7", "#3B82F6"]),
    ];

    private readonly List<string> _stops = new() { "#38BDF8", "#A855F7", "#F472B6" };
    private readonly List<TextBox> _stopHexBoxes = new();
    private readonly List<Button> _stopSwatches = new();

    private readonly Grid _mainGrid = new();
    private readonly StackPanel _stopsHost = new();
    private readonly TextBox _inputBox = new();
    private readonly TextBox _importBox = new();
    private readonly Border _importPanel = new();
    private readonly ComboBox _formatCombo = new();
    private readonly ComboBox _colorSpaceCombo = new();
    private readonly ComboBox _spreadCombo = new();
    private readonly ComboBox _previewBgCombo = new();

    private readonly ToggleSwitch _boldSwitch = new();
    private readonly ToggleSwitch _italicSwitch = new();
    private readonly ToggleSwitch _underlineSwitch = new();
    private readonly ToggleSwitch _strikeSwitch = new();
    private readonly ToggleSwitch _obfuscatedSwitch = new();
    private readonly List<ToggleSwitch> _styleSwitches = new();

    private readonly CheckBox _ignoreWhitespaceCheck = new();
    private readonly CheckBox _appendResetCheck = new();
    private readonly CheckBox _nativeMiniCheck = new();

    private readonly StackPanel _previewHost = new();
    private readonly HashSet<Run> _explicitColorRuns = new();
    private readonly Border _previewSurface = new();
    private readonly SelectableTextBlock _outputBlock = new();
    private readonly TextBlock _inputCountText = new();
    private readonly TextBlock _stopsCountText = new();
    private readonly TextBlock _lengthChip = new();
    private readonly TextBlock _statusLeft = new();
    private readonly TextBlock _statusRight = new();
    private readonly Border _gradientBar = new();

    private NekoColorPicker? _picker;
    private Border _pickerCard = null!;
    private TextBlock? _pickerTitle;
    private int _selectedStop = -1;
    private int _stopGeneration;
    private bool _suppressEvents;
    private string _generatedCode = string.Empty;

    public GradientTextPage()
    {
        _inputBox.Text = "Mofumofu";
        BuildLayout();
        RefreshStops();
        RefreshPreviewAndCode();
    }

    private void BuildLayout()
    {
        ConfigureInputAndCombos();

        var toolbar = BuildToolbar();
        BuildImportPanel();
        BuildPaletteCard(out Border paletteCard);
        BuildWorkspaceCard(out Border workspaceCard);
        BuildRightColumn(out Grid rightColumn);

        _mainGrid.Name = "GradientMainGrid";
        _mainGrid.ColumnDefinitions = new ColumnDefinitions("248,*,364");
        _mainGrid.ColumnSpacing = 12;
        _mainGrid.Children.Add(paletteCard);
        Grid.SetColumn(workspaceCard, 1);
        _mainGrid.Children.Add(workspaceCard);
        Grid.SetColumn(rightColumn, 2);
        _mainGrid.Children.Add(rightColumn);

        _statusLeft.Classes.Add("caption");
        _statusLeft.FontSize = 11.5;
        _statusLeft.Foreground = ThemeTokens.Brush("NekoDimBrush");
        _statusLeft.VerticalAlignment = VerticalAlignment.Center;
        _statusLeft.TextTrimming = TextTrimming.CharacterEllipsis;

        _statusRight.Classes.Add("caption");
        _statusRight.FontSize = 11.5;
        _statusRight.Foreground = ThemeTokens.Brush("NekoDimBrush");
        _statusRight.VerticalAlignment = VerticalAlignment.Center;
        _statusRight.Text = L.T("Creator.GradientStudio.Shortcut", "Ctrl + Enter 复制");

        var statusBar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(2, 8, 2, 0),
        };
        statusBar.Children.Add(_statusLeft);
        Grid.SetColumn(_statusRight, 1);
        statusBar.Children.Add(_statusRight);

        var root = new Grid
        {
            Name = "GradientTextRoot",
            RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto"),
            Margin = new Thickness(2, 0, 10, 10),
        };
        root.Children.Add(toolbar);
        Grid.SetRow(_importPanel, 1);
        root.Children.Add(_importPanel);
        Grid.SetRow(_mainGrid, 2);
        root.Children.Add(_mainGrid);
        Grid.SetRow(statusBar, 3);
        root.Children.Add(statusBar);

        root.SizeChanged += (_, e) => UpdateResponsiveLayout(e.NewSize.Width);
        UpdateResponsiveLayout(DefaultWidth);
        Content = root;

        this.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Enter && e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                e.Handled = true;
                _ = CopyTextAsync(_generatedCode, L.T("Creator.Gradient.Toast.Copied", "渐变颜色码已复制到剪贴板"));
            }
        }, RoutingStrategies.Tunnel);
    }

    private void ConfigureInputAndCombos()
    {
        _inputBox.Name = "GradientInputBox";
        _inputBox.AcceptsReturn = true;
        _inputBox.TextWrapping = TextWrapping.Wrap;
        _inputBox.MinHeight = 92;
        _inputBox.MaxHeight = 132;
        _inputBox.Height = 104;
        _inputBox.FontSize = 14;
        _inputBox.PlaceholderText = L.T("Creator.Gradient.TextPlaceholder", "输入要着色的文字（支持中文）");
        _inputBox.HorizontalAlignment = HorizontalAlignment.Stretch;

        _formatCombo.Name = "GradientFormatCombo";
        _formatCombo.ItemsSource = FormatLabels();
        _formatCombo.SelectedIndex = 0;

        _colorSpaceCombo.Name = "GradientColorSpaceCombo";
        _colorSpaceCombo.ItemsSource = new[]
        {
            L.T("Creator.GradientStudio.ColorSpaceOklab", "Oklab 感知插值（更均匀）"),
            L.T("Creator.GradientStudio.ColorSpaceRgb", "RGB 线性插值（传统）"),
        };
        _colorSpaceCombo.SelectedIndex = 0;

        _spreadCombo.Name = "GradientSpreadCombo";
        _spreadCombo.ItemsSource = new[]
        {
            L.T("Creator.GradientStudio.SpreadContinuous", "整段连续渐变"),
            L.T("Creator.GradientStudio.SpreadPerLine", "每一行独立渐变"),
        };
        _spreadCombo.SelectedIndex = 0;

        _previewBgCombo.ItemsSource = new[]
        {
            L.T("Creator.GradientStudio.PreviewBgDark", "深色聊天栏"),
            L.T("Creator.GradientStudio.PreviewBgLight", "浅色背景"),
            L.T("Creator.GradientStudio.PreviewBgTheme", "主题背景"),
        };
        _previewBgCombo.SelectedIndex = 0;
        _previewBgCombo.Width = 120;
        _previewBgCombo.Height = 30;
        _previewBgCombo.FontSize = 11.5;

        foreach (ComboBox combo in new[] { _formatCombo, _colorSpaceCombo, _spreadCombo, _previewBgCombo })
        {
            combo.HorizontalAlignment = HorizontalAlignment.Stretch;
            combo.MinWidth = 0;
        }
        _previewBgCombo.HorizontalAlignment = HorizontalAlignment.Right;
    }

    private static string[] FormatLabels() =>
    [
        L.T("Creator.GradientStudio.FormatMiniMessage", "MiniMessage · <gradient> / <#hex>"),
        L.T("Creator.GradientStudio.FormatSection", "Java 原版 · §x§R§R§G§G§B§B"),
        L.T("Creator.GradientStudio.FormatAmp", "Bukkit / Paper · &x&R&R…"),
        L.T("Creator.GradientStudio.FormatLegacy", "Paper 简写 · &#RRGGBB"),
        L.T("Creator.GradientStudio.FormatJson", "JSON 文本组件数组"),
    ];

    private Control BuildToolbar()
    {
        var titleStack = new StackPanel
        {
            Spacing = 1,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = L.T("Creator.Tool.gradient.Title", "渐变文字"),
                    FontSize = 16,
                    FontWeight = FontWeight.Bold,
                    Foreground = ThemeTokens.Brush("NekoTextBrush"),
                },
                new TextBlock
                {
                    Text = L.T("Creator.GradientStudio.Subtitle", "调色板、逐字预览并生成可直接粘贴的 Minecraft 彩色文本"),
                    FontSize = 11.5,
                    Foreground = ThemeTokens.Brush("NekoDimBrush"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                },
            },
        };

        var importButton = MakeGhostButton(L.T("Creator.GradientStudio.Import", "解析颜色码"));
        importButton.Click += (_, _) => _importPanel.IsVisible = !_importPanel.IsVisible;

        var copyButton = new Button
        {
            Name = "GradientToolbarCopy",
            Content = L.T("Creator.Gradient.Copy", "复制颜色码"),
            Classes = { "primary" },
            Height = 34,
            Padding = new Thickness(14, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        copyButton.Click += async (_, _) =>
            await CopyTextAsync(_generatedCode, L.T("Creator.Gradient.Toast.Copied", "渐变颜色码已复制到剪贴板"));

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        actions.Children.Add(importButton);
        actions.Children.Add(copyButton);

        var toolbar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            ColumnSpacing = 10,
            Margin = new Thickness(0, 12, 0, 12),
        };
        toolbar.Children.Add(ToolUi.BackButton());
        Grid.SetColumn(titleStack, 1);
        toolbar.Children.Add(titleStack);
        Grid.SetColumn(actions, 2);
        toolbar.Children.Add(actions);
        return toolbar;
    }

    private void BuildImportPanel()
    {
        _importBox.PlaceholderText = L.T("Creator.GradientStudio.ImportPlaceholder", "粘贴已有的 &x / §x / &# / <gradient:…> / <#hex> 颜色码…");
        _importBox.Height = 34;
        _importBox.HorizontalAlignment = HorizontalAlignment.Stretch;

        var apply = MakePrimaryButton(L.T("Creator.GradientStudio.ImportApply", "应用解析结果"));
        apply.Click += (_, _) => ApplyImport();

        var close = MakeGhostButton(L.T("Creator.GradientStudio.ImportClose", "收起"));
        close.Click += (_, _) => _importPanel.IsVisible = false;

        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
            ColumnSpacing = 8,
        };
        row.Children.Add(_importBox);
        Grid.SetColumn(apply, 1);
        row.Children.Add(apply);
        Grid.SetColumn(close, 2);
        row.Children.Add(close);

        _importPanel.Name = "GradientImportPanel";
        _importPanel.Classes.Add("card");
        _importPanel.Padding = new Thickness(12);
        _importPanel.Margin = new Thickness(0, 0, 0, 10);
        _importPanel.IsVisible = false;
        _importPanel.Child = row;
    }

    private void ApplyImport()
    {
        if (!GradientTextEngine.TryImport(_importBox.Text ?? string.Empty, out GradientImportResult? imported) || imported is null)
        {
            Shell.Toast(L.T("Creator.GradientStudio.ImportFailed", "未能识别颜色码，请粘贴包含十六进制颜色标签的文本"));
            return;
        }

        _suppressEvents = true;
        try
        {
            _inputBox.Text = imported.Text;
            _stops.Clear();
            _stops.AddRange(imported.Stops);
            _formatCombo.SelectedIndex = Array.IndexOf(new[]
            {
                GradientOutputFormat.MiniMessage,
                GradientOutputFormat.SectionHex,
                GradientOutputFormat.AmpHex,
                GradientOutputFormat.LegacyHex,
            }, imported.Format);
            _nativeMiniCheck.IsChecked = imported.NativeMiniMessage;
        }
        finally
        {
            _suppressEvents = false;
        }

        _selectedStop = -1;
        _pickerCard.IsVisible = false;
        RefreshStops();
        RefreshPreviewAndCode();
        Shell.Toast(L.T("Creator.GradientStudio.ImportDone", "已解析文字与 {0} 个代表色标", _stops.Count));
    }

    private void BuildPaletteCard(out Border card)
    {
        var list = new StackPanel { Spacing = 6 };
        for (int paletteIndex = 0; paletteIndex < Palettes.Length; paletteIndex++)
        {
            (string name, string[] colors) = Palettes[paletteIndex];
            string localizedName = L.T($"Creator.GradientStudio.Preset.{paletteIndex}", name);
            string[] localColors = colors;
            var content = new StackPanel { Spacing = 5 };
            content.Children.Add(new TextBlock
            {
                Text = localizedName,
                FontSize = 12,
                Foreground = ThemeTokens.Brush("NekoTextBrush"),
            });
            content.Children.Add(new Border
            {
                Height = 6,
                CornerRadius = new CornerRadius(3),
                Background = BuildGradientBrush(localColors),
            });

            var button = new Button
            {
                Classes = { "ghost" },
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(10, 8),
                Content = content,
            };
            button.Click += (_, _) => ApplyPalette(localColors);
            list.Children.Add(button);
        }

        var random = MakeGhostButton(L.T("Creator.GradientStudio.RandomPalette", "随机配色"));
        random.HorizontalAlignment = HorizontalAlignment.Stretch;
        random.HorizontalContentAlignment = HorizontalAlignment.Center;
        random.Click += (_, _) => RandomizePalette();

        var reverse = MakeGhostButton(L.T("Creator.GradientStudio.Reverse", "反转色标"));
        reverse.HorizontalAlignment = HorizontalAlignment.Stretch;
        reverse.HorizontalContentAlignment = HorizontalAlignment.Center;
        reverse.Click += (_, _) =>
        {
            _stops.Reverse();
            RefreshStops();
            RefreshPreviewAndCode();
        };

        var bottomActions = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 8, Margin = new Thickness(12, 6, 12, 12) };
        bottomActions.Children.Add(random);
        Grid.SetColumn(reverse, 1);
        bottomActions.Children.Add(reverse);

        var scroll = new ScrollViewer
        {
            Content = list,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(10, 2, 10, 4),
        };

        var header = new Border
        {
            Padding = new Thickness(14, 12, 14, 8),
            Child = ToolUi.Header("IconFluentPaint",
                L.T("Creator.GradientStudio.PresetsTitle", "灵感色板"), null),
        };
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        grid.Children.Add(header);
        Grid.SetRow(scroll, 1);
        grid.Children.Add(scroll);
        Grid.SetRow(bottomActions, 2);
        grid.Children.Add(bottomActions);

        card = MakeCard("GradientPaletteCard", grid);
    }

    private void BuildWorkspaceCard(out Border card)
    {
        _inputCountText.Classes.Add("caption");
        _inputCountText.Foreground = ThemeTokens.Brush("NekoDimBrush");
        _inputCountText.VerticalAlignment = VerticalAlignment.Center;

        var inputHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 0, 0, 8) };
        inputHeader.Children.Add(SectionTitle(L.T("Creator.GradientStudio.TextSection", "文字内容")));
        Grid.SetColumn(_inputCountText, 1);
        inputHeader.Children.Add(_inputCountText);

        var clearCodes = MakeSmallGhostButton(L.T("Creator.GradientStudio.ClearCodes", "清除旧颜色码"));
        clearCodes.Click += (_, _) =>
        {
            _inputBox.Text = GradientTextEngine.StripLegacyCodes(_inputBox.Text ?? string.Empty);
        };
        var clearText = MakeSmallGhostButton(L.T("Creator.GradientStudio.ClearText", "清空"));
        clearText.Click += (_, _) => _inputBox.Text = string.Empty;

        var inputActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 6, 0, 0) };
        inputActions.Children.Add(clearCodes);
        inputActions.Children.Add(clearText);

        var formatGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("1.35*,1,1"),
            ColumnSpacing = 8,
            Margin = new Thickness(0, 10, 0, 0),
        };
        var csField = FieldBlock(L.T("Creator.GradientStudio.ColorSpaceLabel", "插值方式"), _colorSpaceCombo);
        Grid.SetColumn(csField, 1);
        var spreadField = FieldBlock(L.T("Creator.GradientStudio.SpreadLabel", "渐变范围"), _spreadCombo);
        Grid.SetColumn(spreadField, 2);
        formatGrid.Children.Add(FieldBlock(L.T("Creator.GradientStudio.FormatLabel", "输出格式"), _formatCombo));
        formatGrid.Children.Add(csField);
        formatGrid.Children.Add(spreadField);

        var inputPanel = new StackPanel { Margin = new Thickness(16, 14, 16, 14) };
        inputPanel.Children.Add(inputHeader);
        inputPanel.Children.Add(_inputBox);
        inputPanel.Children.Add(inputActions);
        inputPanel.Children.Add(formatGrid);

        // 输入区固定、色标区独立滚动
        _stopsCountText.Classes.Add("caption");
        _stopsCountText.Foreground = ThemeTokens.Brush("NekoDimBrush");
        _stopsCountText.VerticalAlignment = VerticalAlignment.Center;

        var addStop = MakeSmallPrimaryButton(L.T("Creator.GradientStudio.AddStop", "添加色标"));
        addStop.Name = "GradientAddStopButton";
        addStop.Click += (_, _) =>
        {
            if (_stops.Count >= GradientTextEngine.MaxStops)
            {
                Shell.Toast(L.T("Creator.GradientStudio.MaxStopsToast", "最多 16 个色标"));
                return;
            }

            // 新色标取当前末端颜色，方便用户立刻改色
            _stops.Add(_stops[^1]);
            _selectedStop = _stops.Count - 1;
            RebuildStops();
            ShowStopPicker(_selectedStop);
            RefreshPreviewAndCode();
        };

        var stopsHeaderLeft = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { SectionTitle(L.T("Creator.GradientStudio.StopsSection", "渐变色标")), _stopsCountText },
        };
        var stopsHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(16, 12, 16, 8) };
        stopsHeader.Children.Add(stopsHeaderLeft);
        Grid.SetColumn(addStop, 1);
        stopsHeader.Children.Add(addStop);

        _gradientBar.Height = 14;
        _gradientBar.CornerRadius = new CornerRadius(7);
        _gradientBar.Margin = new Thickness(16, 0, 16, 10);
        _gradientBar.ClipToBounds = true;

        _stopsHost.Spacing = 6;
        var stopsScroll = new ScrollViewer
        {
            Content = _stopsHost,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(14, 0, 10, 12),
        };

        _ignoreWhitespaceCheck.Content = L.T("Creator.GradientStudio.IgnoreWhitespace", "空格不占色");
        _ignoreWhitespaceCheck.IsChecked = true;
        _ignoreWhitespaceCheck.FontSize = 11.5;
        _appendResetCheck.Content = L.T("Creator.GradientStudio.AppendReset", "每行结尾加重置");
        _appendResetCheck.IsChecked = true;
        _appendResetCheck.FontSize = 11.5;
        _nativeMiniCheck.Content = L.T("Creator.GradientStudio.NativeMiniMessage", "原生 <gradient> 标签");
        _nativeMiniCheck.IsChecked = true;
        _nativeMiniCheck.FontSize = 11.5;

        _pickerCard = BuildInlinePicker();

        var optionWrap = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(16, 2, 10, 8),
        };
        foreach (Control option in new Control[] { _ignoreWhitespaceCheck, _appendResetCheck, _nativeMiniCheck })
        {
            option.Margin = new Thickness(0, 0, 14, 4);
            optionWrap.Children.Add(option);
        }

        _pickerCard.Margin = new Thickness(14, 0, 14, 10);
        _pickerCard.IsVisible = false;

        var bottomHost = new StackPanel();
        bottomHost.Children.Add(optionWrap);
        bottomHost.Children.Add(_pickerCard);

        var stopsGrid = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto") };
        stopsGrid.Children.Add(stopsHeader);
        Grid.SetRow(_gradientBar, 1);
        stopsGrid.Children.Add(_gradientBar);
        Grid.SetRow(stopsScroll, 2);
        stopsGrid.Children.Add(stopsScroll);
        Grid.SetRow(bottomHost, 3);
        stopsGrid.Children.Add(bottomHost);

        var inputCard = MakeCard("GradientInputCard", inputPanel);
        var stopsCard = MakeCard("GradientStopsCard", stopsGrid);
        var workspace = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 12 };
        workspace.Children.Add(inputCard);
        Grid.SetRow(stopsCard, 1);
        workspace.Children.Add(stopsCard);

        card = MakeCard("GradientWorkspaceOuter", workspace, withCardStyle: false);

        _inputBox.TextChanged += (_, _) => { if (!_suppressEvents) RefreshPreviewAndCode(); };
        foreach (ComboBox combo in new[] { _formatCombo, _colorSpaceCombo, _spreadCombo })
            combo.SelectionChanged += (_, _) => { if (!_suppressEvents) RefreshPreviewAndCode(); };
        _previewBgCombo.SelectionChanged += (_, _) => { if (!_suppressEvents) UpdatePreviewBackground(); };
        foreach (CheckBox check in new[] { _ignoreWhitespaceCheck, _appendResetCheck, _nativeMiniCheck })
            check.IsCheckedChanged += (_, _) => { if (!_suppressEvents) RefreshPreviewAndCode(); };
    }

    private Border BuildInlinePicker()
    {
        _picker = new NekoColorPicker
        {
            Name = "GradientStopColorPicker",
            Color = Color.Parse(_stops[0]),
            OriginalColor = Color.Parse(_stops[0]),
            InvalidHexMessage = L.T("Creator.GradientStudio.InvalidHex", "颜色格式不正确，请输入 #RRGGBB"),
            Width = 280,
            Height = 360,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        _picker.ColorChanged += color =>
        {
            if (_suppressEvents || _selectedStop < 0 || _selectedStop >= _stops.Count) return;
            string hex = $"#{color.R:X2}{color.G:X2}{color.B:X2}";
            _stops[_selectedStop] = hex;
            SyncStopEditor(_selectedStop, hex);
            RefreshPreviewAndCode();
        };

        _pickerTitle = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var pickerCard = new Border
        {
            Classes = { "card-soft" },
            Padding = new Thickness(10),
        };
        var close = MakeSmallGhostButton(L.T("Creator.GradientStudio.PickerClose", "完成"));
        close.Click += (_, _) => pickerCard.IsVisible = false;

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 0, 0, 6) };
        header.Children.Add(_pickerTitle);
        Grid.SetColumn(close, 1);
        header.Children.Add(close);

        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(header);
        panel.Children.Add(_picker);
        pickerCard.Child = panel;
        return pickerCard;
    }

    private void BuildRightColumn(out Grid rightColumn)
    {
        _previewSurface.Classes.Add("card-soft");
        _previewSurface.Padding = new Thickness(14, 12);
        _previewSurface.MinHeight = 112;
        _previewSurface.Child = new ScrollViewer
        {
            Content = _previewHost,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = 168,
        };

        var styleGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto"),
            ColumnSpacing = 8,
            RowSpacing = 2,
            Margin = new Thickness(0, 10, 0, 0),
        };
        (string Label, ToggleSwitch Toggle)[] styleItems =
        [
            (L.T("Creator.Gradient.Style.Bold", "粗体"), _boldSwitch),
            (L.T("Creator.Gradient.Style.Italic", "斜体"), _italicSwitch),
            (L.T("Creator.Gradient.Style.Underline", "下划线"), _underlineSwitch),
            (L.T("Creator.Gradient.Style.Strike", "删除线"), _strikeSwitch),
            (L.T("Creator.Gradient.Style.Obfuscated", "乱码"), _obfuscatedSwitch),
        ];
        _styleSwitches.AddRange(styleItems.Select(item => item.Toggle));
        for (int i = 0; i < styleItems.Length; i++)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            row.Children.Add(new TextBlock
            {
                Text = styleItems[i].Label,
                FontSize = 12,
                Foreground = ThemeTokens.Brush("NekoTextBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });
            styleItems[i].Toggle.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetColumn(styleItems[i].Toggle, 1);
            row.Children.Add(styleItems[i].Toggle);
            row.Margin = new Thickness(0, 3, 0, 3);
            Grid.SetRow(row, i / 2);
            Grid.SetColumn(row, i % 2);
            styleGrid.Children.Add(row);
        }

        var previewHeader = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8,
            Margin = new Thickness(0, 0, 0, 8),
        };
        previewHeader.Children.Add(ToolUi.Header("IconFluentImage", L.T("Creator.Gradient.Preview", "实时预览"), null));
        Grid.SetColumn(_previewBgCombo, 1);
        previewHeader.Children.Add(_previewBgCombo);

        var previewPanel = new StackPanel();
        previewPanel.Children.Add(previewHeader);
        previewPanel.Children.Add(_previewSurface);
        previewPanel.Children.Add(styleGrid);
        var previewCard = MakeCard("GradientPreviewCard", WithPadding(previewPanel, 14));

        _lengthChip.Classes.Add("caption");
        _lengthChip.FontSize = 11;
        _lengthChip.Foreground = ThemeTokens.Brush("NekoDimBrush");

        _outputBlock.Name = "GradientOutputText";
        _outputBlock.FontFamily = ThemeTokens.MonoFont;
        _outputBlock.FontSize = 12;
        _outputBlock.TextWrapping = TextWrapping.Wrap;
        _outputBlock.Foreground = ThemeTokens.Brush("NekoTextBrush");

        var outputSurface = new Border
        {
            Classes = { "card-soft" },
            Padding = new Thickness(12),
            Child = new ScrollViewer
            {
                Content = _outputBlock,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            },
        };

        var copyOutput = new Button
        {
            Name = "GradientOutputCopyButton",
            Content = L.T("Creator.Gradient.Copy", "复制颜色码"),
            Classes = { "primary" },
            Height = 34,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
        };
        copyOutput.Click += async (_, _) =>
            await CopyTextAsync(_generatedCode, L.T("Creator.Gradient.Toast.Copied", "渐变颜色码已复制到剪贴板"));

        var copyPlain = MakeGhostButton(L.T("Creator.GradientStudio.CopyPlain", "复制纯文本"));
        copyPlain.Height = 34;
        copyPlain.Click += async (_, _) =>
            await CopyTextAsync(_inputBox.Text ?? string.Empty, L.T("Creator.GradientStudio.CopyPlainDone", "纯文本已复制"));

        var buttonGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8,
            Margin = new Thickness(0, 10, 0, 0),
        };
        buttonGrid.Children.Add(copyOutput);
        Grid.SetColumn(copyPlain, 1);
        buttonGrid.Children.Add(copyPlain);

        var outputPanel = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            Margin = new Thickness(14),
        };
        var outHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 0, 0, 8) };
        outHeader.Children.Add(ToolUi.Header("IconFluentCode", L.T("Creator.GradientStudio.OutputTitle", "颜色代码"), null));
        Grid.SetColumn(_lengthChip, 1);
        outHeader.Children.Add(_lengthChip);
        outputPanel.Children.Add(outHeader);
        Grid.SetRow(outputSurface, 1);
        outputPanel.Children.Add(outputSurface);
        Grid.SetRow(buttonGrid, 2);
        outputPanel.Children.Add(buttonGrid);

        var outputCard = MakeCard("GradientOutputCard", outputPanel);

        rightColumn = new Grid
        {
            Name = "GradientRightColumn",
            RowDefinitions = new RowDefinitions("Auto,*"),
            RowSpacing = 12,
        };
        rightColumn.Children.Add(previewCard);
        Grid.SetRow(outputCard, 1);
        rightColumn.Children.Add(outputCard);

        foreach (ToggleSwitch toggle in _styleSwitches)
            toggle.IsCheckedChanged += (_, _) => { if (!_suppressEvents) RefreshPreviewAndCode(); };
    }

    private void RefreshStops()
    {
        _stopsCountText.Text = L.T("Creator.GradientStudio.StopCount", "{0} 个色标", _stops.Count);
        RebuildStops();
    }

    private void RebuildStops()
    {
        _stopsHost.Children.Clear();
        _stopHexBoxes.Clear();
        _stopSwatches.Clear();
        int generation = ++_stopGeneration;

        for (int index = 0; index < _stops.Count; index++)
        {
            int i = index;
            int rowGeneration = generation;
            string normalized = _stops[i];

            var swatch = new Button
            {
                Width = 38,
                Height = 32,
                Padding = new Thickness(5),
                CornerRadius = new CornerRadius(6),
                Background = Solid(normalized),
                BorderBrush = ThemeTokens.Brush("NekoBorderBrush"),
                BorderThickness = new Thickness(1),
            };
            ToolTip.SetTip(swatch, L.T("Creator.GradientStudio.PickColorTip", "打开取色器编辑这个色标"));
            swatch.Click += (_, _) => ShowStopPicker(i);

            var hexBox = new TextBox
            {
                Text = normalized,
                Height = 32,
                FontSize = 12,
                FontFamily = ThemeTokens.MonoFont,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            hexBox.TextChanged += (_, _) =>
            {
                if (rowGeneration != generation || i >= _stops.Count || _suppressEvents) return;
                string hex = GradientTextEngine.NormalizeHex(hexBox.Text ?? string.Empty);
                if (hex.Length == 0)
                {
                    hexBox.Foreground = ThemeTokens.Brush("NekoDangerBrush");
                    return;
                }

                hexBox.Foreground = ThemeTokens.Brush("NekoTextBrush");
                _stops[i] = hex;
                swatch.Background = Solid(hex);
                RefreshPreviewAndCode();
            };

            var up = MakeSmallGhostButton("↑");
            up.Width = 30;
            up.IsEnabled = i > 0;
            ToolTip.SetTip(up, L.T("Creator.GradientStudio.MoveUp", "上移色标"));
            up.Click += (_, _) => MoveStop(i, i - 1);

            var down = MakeSmallGhostButton("↓");
            down.Width = 30;
            down.IsEnabled = i < _stops.Count - 1;
            ToolTip.SetTip(down, L.T("Creator.GradientStudio.MoveDown", "下移色标"));
            down.Click += (_, _) => MoveStop(i, i + 1);

            var remove = MakeSmallGhostButton("×");
            remove.Width = 30;
            remove.IsEnabled = _stops.Count > 1;
            ToolTip.SetTip(remove, L.T("Common.Remove", "移除"));
            remove.Click += (_, _) =>
            {
                if (_stops.Count <= 1) return;
                _stops.RemoveAt(i);
                if (_selectedStop >= _stops.Count) _selectedStop = _stops.Count - 1;
                if (_selectedStop >= 0 && _pickerCard.IsVisible) ShowStopPicker(_selectedStop);
                RefreshStops();
                RefreshPreviewAndCode();
            };

            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto,Auto"),
                ColumnSpacing = 6,
            };
            row.Children.Add(swatch);
            Grid.SetColumn(hexBox, 1);
            row.Children.Add(hexBox);
            Grid.SetColumn(up, 2);
            row.Children.Add(up);
            Grid.SetColumn(down, 3);
            row.Children.Add(down);
            Grid.SetColumn(remove, 4);
            row.Children.Add(remove);

            _stopsHost.Children.Add(row);
            _stopHexBoxes.Add(hexBox);
            _stopSwatches.Add(swatch);
        }

        if (_selectedStop >= _stops.Count) _selectedStop = _stops.Count - 1;
        _stopsCountText.Text = L.T("Creator.GradientStudio.StopCount", "{0} 个色标", _stops.Count);
    }

    private void ShowStopPicker(int index)
    {
        if (_picker is null || index < 0 || index >= _stops.Count) return;
        _selectedStop = index;
        _suppressEvents = true;
        try
        {
            Color color = Color.Parse(_stops[index]);
            _picker.Color = color;
            _picker.OriginalColor = color;
        }
        finally
        {
            _suppressEvents = false;
        }

        if (_pickerTitle is not null) _pickerTitle.Text = $"{L.T("Creator.Gradient.StopLabel", "色标 {0}", index + 1)} · {_stops[index]}";
        _pickerCard.IsVisible = true;
    }

    private void SyncStopEditor(int index, string hex)
    {
        if (index < 0 || index >= _stopHexBoxes.Count) return;
        _suppressEvents = true;
        try
        {
            _stopHexBoxes[index].Text = hex;
            _stopSwatches[index].Background = Solid(hex);
        }
        finally
        {
            _suppressEvents = false;
        }

        if (_selectedStop == index && _pickerTitle is not null)
            _pickerTitle.Text = $"{L.T("Creator.Gradient.StopLabel", "色标 {0}", index + 1)} · {hex}";
    }

    private void MoveStop(int from, int to)
    {
        if (from < 0 || from >= _stops.Count) return;
        to = Math.Clamp(to, 0, _stops.Count - 1);
        if (from == to) return;
        string item = _stops[from];
        _stops.RemoveAt(from);
        _stops.Insert(to, item);
        _selectedStop = to;
        RefreshStops();
        if (_pickerCard.IsVisible) ShowStopPicker(_selectedStop);
        RefreshPreviewAndCode();
    }

    private void ApplyPalette(string[] colors)
    {
        _stops.Clear();
        _stops.AddRange(colors);
        _selectedStop = -1;
        _pickerCard.IsVisible = false;
        RefreshStops();
        RefreshPreviewAndCode();
    }

    private void RandomizePalette()
    {
        var rng = Random.Shared;
        double baseHue = rng.NextDouble() * 360;
        double step = 35 + rng.NextDouble() * 55;
        if (rng.Next(2) == 0) step = -step;
        int count = 3 + rng.Next(3);
        _stops.Clear();
        for (int i = 0; i < count; i++)
            _stops.Add(HsvToHex((baseHue + step * i + 360) % 360, 0.72, 0.96));
        _selectedStop = -1;
        _pickerCard.IsVisible = false;
        RefreshStops();
        RefreshPreviewAndCode();
    }

    private void RefreshPreviewAndCode()
    {
        string format = CurrentFormatKey();
        bool isMini = format == "minimessage";
        bool isLegacy = format is "section" or "amp" or "legacy";

        _nativeMiniCheck.IsEnabled = isMini;
        _appendResetCheck.IsEnabled = isLegacy;
        bool nativeEffective = isMini && _nativeMiniCheck.IsChecked == true;
        _ignoreWhitespaceCheck.IsEnabled = !nativeEffective;

        var options = BuildOptions();
        GradientGenerationResult result = GradientTextEngine.Generate(options);
        _generatedCode = result.Code;
        _outputBlock.Text = result.Code;

        RenderPreview(result, options);
        UpdatePreviewBackground();

        _inputCountText.Text = L.T("Creator.GradientStudio.CharCount", "{0} 字素", CountVisible(_inputBox.Text ?? string.Empty));
        _lengthChip.Text = L.T("Creator.GradientStudio.CodeLength", "{0} 字符", result.Code.Length);

        string formatLabel = FormatLabels()[Math.Clamp(_formatCombo.SelectedIndex, 0, 4)];
        _statusLeft.Text = L.T("Creator.GradientStudio.StatusSummary", "可见 {0} 字 · {1} 行 · 代码 {2} 字符 · {3}",
            result.VisibleElements, result.LineCount, result.Code.Length, formatLabel);
        if (result.Code.Length > 256 && format != "json")
            _statusLeft.Text += L.T("Creator.GradientStudio.StatusTooLong", "（超过 256 字符，可改用 MiniMessage 原生标签缩短）");
    }

    private void RenderPreview(GradientGenerationResult result, GradientTextOptions options)
    {
        _previewHost.Children.Clear();
        _explicitColorRuns.Clear();
        _previewHost.Spacing = 4;

        foreach (GradientPreviewLine line in result.PreviewLines)
        {
            var textBlock = new TextBlock
            {
                FontSize = 24,
                FontWeight = options.Styles.Bold ? FontWeight.Bold : FontWeight.Medium,
                FontStyle = options.Styles.Italic ? FontStyle.Italic : FontStyle.Normal,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 30,
            };

            int glyphIndex = 0;
            foreach (GradientPreviewRun run in line.Runs)
            {
                string display = options.Styles.Obfuscated
                    ? string.Concat(run.Text.Select(ch => char.IsWhiteSpace(ch) ? ch : "▓▒░█"[glyphIndex++ % 4]))
                    : run.Text;
                var inline = new Run(display);
                if (!string.IsNullOrEmpty(run.Hex) && Color.TryParse(run.Hex, out Color color))
                {
                    inline.Foreground = new SolidColorBrush(color);
                    _explicitColorRuns.Add(inline);
                }
                else
                {
                    inline.Foreground = PreviewFallbackBrush(_previewBgCombo.SelectedIndex);
                }

                bool under = options.Styles.Underline;
                bool strike = options.Styles.Strikethrough;
                if (under || strike)
                {
                    var decorations = new TextDecorationCollection();
                    if (under) foreach (TextDecoration item in TextDecorations.Underline) decorations.Add(item);
                    if (strike) foreach (TextDecoration item in TextDecorations.Strikethrough) decorations.Add(item);
                    inline.TextDecorations = decorations;
                }

                textBlock.Inlines?.Add(inline);
            }

            if (textBlock.Inlines is null || textBlock.Inlines.Count == 0) textBlock.Text = " ";
            _previewHost.Children.Add(textBlock);
        }

        if (_previewHost.Children.Count == 0)
            _previewHost.Children.Add(new TextBlock { Text = " ", FontSize = 24 });
    }

    private void UpdatePreviewBackground()
    {
        int index = _previewBgCombo.SelectedIndex;
        IBrush foreground;
        if (index == 0)
        {
            _previewSurface.Background = new SolidColorBrush(Color.Parse("#FF20222B"));
            _previewSurface.BorderBrush = new SolidColorBrush(Color.Parse("#FF343746"));
            _previewSurface.BorderThickness = new Thickness(1);
            foreground = new SolidColorBrush(Color.Parse("#FFE5E7EB"));
        }
        else if (index == 1)
        {
            _previewSurface.Background = new SolidColorBrush(Color.Parse("#FFF3F4F6"));
            _previewSurface.BorderBrush = new SolidColorBrush(Color.Parse("#FFD1D5DB"));
            _previewSurface.BorderThickness = new Thickness(1);
            foreground = new SolidColorBrush(Color.Parse("#FF1F2937"));
        }
        else
        {
            _previewSurface.Background = ThemeTokens.Brush("NekoFieldBrush");
            _previewSurface.BorderBrush = ThemeTokens.Brush("NekoBorderBrush");
            _previewSurface.BorderThickness = new Thickness(1);
            foreground = ThemeTokens.Brush("NekoTextBrush");
        }

        foreach (TextBlock block in _previewHost.Children.OfType<TextBlock>())
        {
            if (block.Inlines is null) continue;
            foreach (Run inline in block.Inlines.OfType<Run>())
            {
                if (!_explicitColorRuns.Contains(inline)) inline.Foreground = foreground;
            }
        }
    }

    private static IBrush PreviewFallbackBrush(int backgroundIndex) => backgroundIndex switch
    {
        0 => new SolidColorBrush(Color.Parse("#FFE5E7EB")),
        1 => new SolidColorBrush(Color.Parse("#FF1F2937")),
        _ => ThemeTokens.Brush("NekoTextBrush"),
    };

    private GradientTextOptions BuildOptions() => new()
    {
        Text = _inputBox.Text ?? string.Empty,
        Stops = _stops.ToArray(),
        Format = CurrentFormat(),
        ColorSpace = _colorSpaceCombo.SelectedIndex == 1 ? GradientColorSpace.Rgb : GradientColorSpace.Oklab,
        Spread = _spreadCombo.SelectedIndex == 1 ? GradientSpreadMode.PerLine : GradientSpreadMode.Continuous,
        IgnoreWhitespace = _ignoreWhitespaceCheck.IsChecked == true,
        MiniMessageNativeGradient = _nativeMiniCheck.IsChecked == true,
        AppendReset = _appendResetCheck.IsChecked == true,
        Styles = new GradientStyleOptions(
            _boldSwitch.IsChecked == true,
            _italicSwitch.IsChecked == true,
            _underlineSwitch.IsChecked == true,
            _strikeSwitch.IsChecked == true,
            _obfuscatedSwitch.IsChecked == true),
    };

    private string CurrentFormatKey() => CurrentFormat() switch
    {
        GradientOutputFormat.SectionHex => "section",
        GradientOutputFormat.AmpHex => "amp",
        GradientOutputFormat.LegacyHex => "legacy",
        GradientOutputFormat.JsonText => "json",
        _ => "minimessage",
    };

    private GradientOutputFormat CurrentFormat() => Math.Clamp(_formatCombo.SelectedIndex, 0, 4) switch
    {
        1 => GradientOutputFormat.SectionHex,
        2 => GradientOutputFormat.AmpHex,
        3 => GradientOutputFormat.LegacyHex,
        4 => GradientOutputFormat.JsonText,
        _ => GradientOutputFormat.MiniMessage,
    };

    private void UpdateResponsiveLayout(double width)
    {
        if (width <= 0) return;
        double left = width >= 1240 ? 248 : width >= 1080 ? 228 : 208;
        double right = width >= 1240 ? 364 : width >= 1080 ? 336 : 304;
        _mainGrid.ColumnDefinitions[0].Width = new GridLength(left, GridUnitType.Pixel);
        _mainGrid.ColumnDefinitions[2].Width = new GridLength(right, GridUnitType.Pixel);
    }

    private async Task CopyTextAsync(string text, string successMessage)
    {
        if (string.IsNullOrEmpty(text))
        {
            Shell.Toast(L.T("Creator.GradientStudio.EmptyCopy", "还没有可复制的颜色代码"));
            return;
        }

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
        {
            Shell.Toast(L.T("Creator.GradientStudio.NoClipboard", "剪贴板不可用"));
            return;
        }

        await clipboard.SetTextAsync(text);
        Shell.Toast(successMessage);
    }

    private static int CountVisible(string text)
    {
        int count = 0;
        TextElementEnumerator elements = StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext())
        {
            if (elements.GetTextElement() is { } element && !element.All(char.IsWhiteSpace)) count++;
        }
        return count;
    }

    private static IBrush Solid(string hex) =>
        Color.TryParse(hex, out Color color) ? new SolidColorBrush(color) : ThemeTokens.Brush("NekoFieldBrush");

    private static LinearGradientBrush BuildGradientBrush(IReadOnlyList<string> stops)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
        };
        var clean = GradientTextEngine.CleanStops(stops);
        for (int i = 0; i < clean.Count; i++)
        {
            double offset = clean.Count <= 1 ? 0 : (double)i / (clean.Count - 1);
            brush.GradientStops.Add(new GradientStop(Color.Parse(clean[i]), offset));
        }

        return brush;
    }

    private static string HsvToHex(double h, double s, double v)
    {
        double c = v * s;
        double x = c * (1 - Math.Abs((h / 60 % 2) - 1));
        double m = v - c;
        (double r, double g, double b) = h switch
        {
            < 60 => (c, x, 0d),
            < 120 => (x, c, 0d),
            < 180 => (0d, c, x),
            < 240 => (0d, x, c),
            < 300 => (x, 0d, c),
            _ => (c, 0d, x),
        };
        return $"#{ToByte((r + m) * 255):X2}{ToByte((g + m) * 255):X2}{ToByte((b + m) * 255):X2}";
    }

    private static byte ToByte(double value) => (byte)Math.Clamp(Math.Round(value), 0, 255);

    private static Border MakeCard(string name, Control child, bool withCardStyle = true)
    {
        var card = new Border
        {
            Name = name,
            Padding = new Thickness(0),
            ClipToBounds = true,
            Child = child,
        };
        if (withCardStyle) card.Classes.Add("card");
        card.VerticalAlignment = VerticalAlignment.Stretch;
        return card;
    }

    private static Control WithPadding(Control content, double padding) => new Border
    {
        Padding = new Thickness(padding),
        Child = content,
    };

    private static TextBlock SectionTitle(string text) => new()
    {
        Text = text,
        FontSize = 13.5,
        FontWeight = FontWeight.Bold,
        Foreground = ThemeTokens.Brush("NekoTextBrush"),
        VerticalAlignment = VerticalAlignment.Center,
    };

    private static Border FieldBlock(string label, Control control)
    {
        control.HorizontalAlignment = HorizontalAlignment.Stretch;
        return new Border
        {
            Child = new StackPanel
            {
                Spacing = 5,
                Children =
                {
                    new TextBlock { Text = label, FontSize = 11.5, Foreground = ThemeTokens.Brush("NekoMutedBrush") },
                    control,
                },
            },
        };
    }

    private static Button MakeGhostButton(string text) => new()
    {
        Content = text,
        Classes = { "ghost" },
        Height = 32,
        Padding = new Thickness(12, 0),
        FontSize = 12,
    };

    private static Button MakeSmallGhostButton(string text) => new()
    {
        Content = text,
        Classes = { "ghost" },
        Height = 30,
        Padding = new Thickness(10, 0),
        FontSize = 11.5,
    };

    private static Button MakePrimaryButton(string text) => new()
    {
        Content = text,
        Classes = { "primary" },
        Height = 34,
        Padding = new Thickness(14, 0),
        FontSize = 12,
    };

    private static Button MakeSmallPrimaryButton(string text) => new()
    {
        Content = text,
        Classes = { "primary" },
        Height = 30,
        Padding = new Thickness(12, 0),
        FontSize = 11.5,
    };
}
