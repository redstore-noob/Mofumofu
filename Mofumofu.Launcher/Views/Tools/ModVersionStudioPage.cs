using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using MofuCore.Log;
using MofuCore.Tools;
using Mofumofu.Launcher.Services;
using NekoUI.Controls;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

/// <summary>
/// 模组版本修改工作台：选择 jar 后读取加载器元数据，填写并校验目标 Minecraft 版本范围，
/// 在写入前预览旧值／新值与输出位置，再交给 ModVersionPatcher 另存为新 jar。
/// 只做版本范围字符串改写，页面顶部始终原样展示核心库的免责说明。
/// </summary>
public sealed class ModVersionStudioPage : UserControl
{
    private const string KeyPrefix = "Creator.ModVersionStudio.";
    private const double DefaultWidth = 1400;

    private enum InspectState
    {
        Empty,
        Ready,
        MissingMetadata,
        Error,
    }

    private readonly Grid _mainGrid = new() { Name = "ModVersionMainGrid" };
    private readonly TextBox _jarPathBox = new() { Name = "ModVersionJarPathBox" };
    private readonly TextBox _versionBox = new() { Name = "ModVersionVersionBox" };
    private readonly TextBox _outputBox = new() { Name = "ModVersionOutputBox" };
    private readonly Button _pickButton = new() { Name = "ModVersionPickButton" };
    private readonly Button _topPickButton = new() { Name = "ModVersionTopPickButton" };
    private readonly Button _browseButton = new() { Name = "ModVersionBrowseButton" };
    private readonly Button _generateButton = new() { Name = "ModVersionGenerateButton" };
    private readonly Button _useCurrentButton = new() { Name = "ModVersionUseCurrentButton" };
    private readonly Button _openFolderButton = new() { Name = "ModVersionOpenFolderButton" };
    private readonly Button _clearButton = new() { Name = "ModVersionClearButton" };
    private readonly TextBlock _fileStateText = new() { Name = "ModVersionFileStateText" };
    private readonly TextBlock _metaPlaceholder = new() { Name = "ModVersionMetaPlaceholder" };
    private readonly StackPanel _metaDetails = new() { Name = "ModVersionMetaDetails" };
    private readonly TextBlock _metaKindText = new() { Name = "ModVersionMetaKindText" };
    private readonly TextBlock _metaEntryText = new() { Name = "ModVersionMetaEntryText" };
    private readonly TextBlock _metaCurrentText = new() { Name = "ModVersionMetaCurrentText" };
    private readonly TextBlock _metaOthersLabel = new() { Name = "ModVersionMetaOthersLabel" };
    private readonly TextBlock _metaOthersText = new() { Name = "ModVersionMetaOthersText" };
    private readonly TextBlock _validationText = new() { Name = "ModVersionValidationText" };
    private readonly TextBlock _previewOldText = new() { Name = "ModVersionPreviewOldText" };
    private readonly TextBlock _previewNewText = new() { Name = "ModVersionPreviewNewText" };
    private readonly TextBlock _previewEntryText = new() { Name = "ModVersionPreviewEntryText" };
    private readonly TextBlock _previewKindText = new() { Name = "ModVersionPreviewKindText" };
    private readonly TextBlock _previewHintText = new() { Name = "ModVersionPreviewHintText" };
    private readonly TextBlock _outputWarning = new() { Name = "ModVersionOutputWarning" };
    private readonly TextBlock _statusLeft = new() { Name = "ModVersionStatusText" };

    private ModVersionInfo? _info;
    private InspectState _inspectState = InspectState.Empty;
    private string _inspectMessage = string.Empty;
    private bool _suppressEvents;
    private bool _busy;
    private string? _lastOutputPath;
    private string? _statusMessage;
    private int _statusLevel;

    public ModVersionStudioPage()
    {
        Content = BuildLayout();
        ApplyInspection(string.Empty);
    }

    // ---------------- 布局 ----------------

    private Control BuildLayout()
    {
        Control toolbar = BuildToolbar();

        var disclaimer = new NekoInfoBar
        {
            Name = "ModVersionDisclaimer",
            Severity = NekoInfoBarSeverity.Warning,
            Margin = new Thickness(0, 0, 0, 12),
            Content = new TextBlock
            {
                Text = ModVersionPatcher.Disclaimer,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12.5,
            },
        };

        _mainGrid.ColumnDefinitions = new ColumnDefinitions("268,*,356");
        _mainGrid.ColumnSpacing = 12;
        _mainGrid.Children.Add(BuildLeftColumn());
        Control center = BuildCenterColumn();
        Grid.SetColumn(center, 1);
        _mainGrid.Children.Add(center);
        Control right = BuildRightColumn();
        Grid.SetColumn(right, 2);
        _mainGrid.Children.Add(right);

        _statusLeft.FontSize = 11.5;
        _statusLeft.Foreground = ThemeTokens.Brush("NekoDimBrush");
        _statusLeft.VerticalAlignment = VerticalAlignment.Center;
        _statusLeft.TextTrimming = TextTrimming.CharacterEllipsis;

        var statusRight = new TextBlock
        {
            Text = L.T(KeyPrefix + "Shortcut", "Ctrl + Enter 生成"),
            FontSize = 11.5,
            Foreground = ThemeTokens.Brush("NekoDimBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
        };

        var statusBar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(2, 8, 2, 0),
        };
        statusBar.Children.Add(_statusLeft);
        Grid.SetColumn(statusRight, 1);
        statusBar.Children.Add(statusRight);

        var root = new Grid
        {
            Name = "ModVersionRoot",
            RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto"),
            Margin = new Thickness(2, 0, 10, 10),
        };
        root.Children.Add(toolbar);
        Grid.SetRow(disclaimer, 1);
        root.Children.Add(disclaimer);
        Grid.SetRow(_mainGrid, 2);
        root.Children.Add(_mainGrid);
        Grid.SetRow(statusBar, 3);
        root.Children.Add(statusBar);

        root.SizeChanged += (_, e) => UpdateResponsiveLayout(e.NewSize.Width);
        UpdateResponsiveLayout(DefaultWidth);

        this.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Enter && e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                e.Handled = true;
                _ = GenerateAsync();
            }
        }, RoutingStrategies.Tunnel);

        return root;
    }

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
                    Text = L.T("Creator.Tool.modversion.Title", "模组版本修改"),
                    FontSize = 16,
                    FontWeight = FontWeight.Bold,
                    Foreground = ThemeTokens.Brush("NekoTextBrush"),
                },
                new TextBlock
                {
                    Text = L.T(KeyPrefix + "Subtitle", "读取 jar 元数据，校验并改写 Minecraft 版本范围，再另存一个新 jar"),
                    FontSize = 11.5,
                    Foreground = ThemeTokens.Brush("NekoDimBrush"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                },
            },
        };

        _clearButton.Content = L.T(KeyPrefix + "Clear", "清空");
        _clearButton.Classes.Add("ghost");
        _clearButton.Height = 32;
        _clearButton.Padding = new Thickness(12, 0);
        _clearButton.FontSize = 12;
        _clearButton.Click += (_, _) => ClearAll();

        _topPickButton.Content = L.T(KeyPrefix + "Pick", "选择 jar…");
        _topPickButton.Classes.Add("primary");
        _topPickButton.Height = 34;
        _topPickButton.Padding = new Thickness(14, 0);
        _topPickButton.FontSize = 12;
        _topPickButton.Click += async (_, _) => await PickJarAsync();

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        actions.Children.Add(_clearButton);
        actions.Children.Add(_topPickButton);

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

    private Control BuildLeftColumn()
    {
        var column = new StackPanel { Spacing = 12 };
        column.Children.Add(BuildFileCard());
        column.Children.Add(BuildMetaCard());
        return column;
    }

    private Control BuildCenterColumn()
    {
        var column = new StackPanel { Spacing = 12 };
        column.Children.Add(BuildTargetCard());
        column.Children.Add(BuildSyntaxCard());
        return column;
    }

    private Control BuildRightColumn()
    {
        var column = new StackPanel { Spacing = 12 };
        column.Children.Add(BuildPreviewCard());
        column.Children.Add(BuildOutputCard());
        return column;
    }

    private Control BuildFileCard()
    {
        _jarPathBox.FontSize = 12;
        _jarPathBox.FontFamily = ThemeTokens.MonoFont;
        _jarPathBox.Height = 34;
        _jarPathBox.PlaceholderText = L.T(KeyPrefix + "FilePathPlaceholder", "选择 .jar，或粘贴路径后按 Enter");
        _jarPathBox.TextChanged += (_, _) =>
        {
            if (!_suppressEvents) ApplyInspection(_jarPathBox.Text ?? string.Empty);
        };
        _jarPathBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                LoadJar(_jarPathBox.Text ?? string.Empty);
            }
        };

        _pickButton.Content = L.T(KeyPrefix + "Pick", "选择 jar…");
        _pickButton.Classes.Add("ghost");
        _pickButton.Height = 34;
        _pickButton.Padding = new Thickness(12, 0);
        _pickButton.FontSize = 12;
        _pickButton.Click += async (_, _) => await PickJarAsync();

        var pickRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 6,
        };
        pickRow.Children.Add(_jarPathBox);
        Grid.SetColumn(_pickButton, 1);
        pickRow.Children.Add(_pickButton);

        _fileStateText.FontSize = 11.5;
        _fileStateText.TextWrapping = TextWrapping.Wrap;
        _fileStateText.LineHeight = 18;
        _fileStateText.Foreground = ThemeTokens.Brush("NekoMutedBrush");

        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(BuildStepHeader(1, "StepFile", "StepFileHint"));
        body.Children.Add(pickRow);
        body.Children.Add(_fileStateText);
        return MakeCard("ModVersionFileCard", WithPadding(body, 14));
    }

    private Control BuildMetaCard()
    {
        _metaPlaceholder.FontSize = 12.5;
        _metaPlaceholder.TextWrapping = TextWrapping.Wrap;
        _metaPlaceholder.LineHeight = 19;
        _metaPlaceholder.Foreground = ThemeTokens.Brush("NekoMutedBrush");

        _metaKindText.FontSize = 12.5;
        _metaKindText.Foreground = ThemeTokens.Brush("NekoTextBrush");
        _metaKindText.TextWrapping = TextWrapping.Wrap;
        _metaEntryText.Foreground = ThemeTokens.Brush("NekoTextBrush");
        _metaEntryText.FontFamily = ThemeTokens.MonoFont;
        _metaEntryText.FontSize = 11.5;
        _metaEntryText.TextWrapping = TextWrapping.Wrap;
        _metaCurrentText.FontFamily = ThemeTokens.MonoFont;
        _metaCurrentText.FontSize = 13;
        _metaCurrentText.TextWrapping = TextWrapping.Wrap;
        _metaCurrentText.Foreground = ThemeTokens.Brush("NekoAccentBrush");
        _metaOthersLabel.FontSize = 10.5;
        _metaOthersLabel.Foreground = ThemeTokens.Brush("NekoMutedBrush");
        _metaOthersText.FontSize = 11.5;
        _metaOthersText.TextWrapping = TextWrapping.Wrap;
        _metaOthersText.Foreground = ThemeTokens.Brush("NekoMutedBrush");
        _metaOthersText.LineHeight = 18;

        _metaDetails.Spacing = 6;
        _metaDetails.Children.Add(MakeMetaField(L.T(KeyPrefix + "KindLabel", "加载器"), _metaKindText));
        _metaDetails.Children.Add(MakeMetaField(L.T(KeyPrefix + "EntryLabel", "元数据文件"), _metaEntryText));

        var currentBox = new Border
        {
            Classes = { "card-soft" },
            Padding = new Thickness(10, 8),
            Child = new StackPanel
            {
                Spacing = 3,
                Children =
                {
                    new TextBlock
                    {
                        Text = L.T(KeyPrefix + "CurrentLabel", "当前版本范围"),
                        FontSize = 10.5,
                        Foreground = ThemeTokens.Brush("NekoMutedBrush"),
                    },
                    _metaCurrentText,
                },
            },
        };
        _metaDetails.Children.Add(currentBox);

        var others = new StackPanel
        {
            Spacing = 3,
            Children = { _metaOthersLabel, _metaOthersText },
        };
        _metaDetails.Children.Add(others);

        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(BuildStepHeader(2, "StepMeta", "StepMetaHint"));
        body.Children.Add(_metaPlaceholder);
        body.Children.Add(_metaDetails);
        return MakeCard("ModVersionMetaCard", WithPadding(body, 14));
    }

    private Control BuildTargetCard()
    {
        _versionBox.FontFamily = ThemeTokens.MonoFont;
        _versionBox.FontSize = 15;
        _versionBox.Height = 44;
        _versionBox.HorizontalAlignment = HorizontalAlignment.Stretch;
        _versionBox.PlaceholderText = L.T(KeyPrefix + "VersionPlaceholder", "例如 >=1.21- <1.21.6-");
        _versionBox.TextChanged += (_, _) =>
        {
            if (_suppressEvents) return;
            _statusMessage = null;
            _statusLevel = 0;
            UpdateState();
        };

        var targetField = new Border
        {
            Child = new StackPanel
            {
                Spacing = 5,
                Children =
                {
                    new TextBlock
                    {
                        Text = L.T(KeyPrefix + "TargetLabel", "Minecraft 版本范围"),
                        FontSize = 11.5,
                        Foreground = ThemeTokens.Brush("NekoMutedBrush"),
                    },
                    _versionBox,
                },
            },
        };

        var presets = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, -2, 0, 0),
        };
        (string Code, string LabelKey, string Fallback)[] presetItems =
        [
            ("*", "PresetAny", "任意版本"),
            ("=1.21.*", "PresetWildcard", "小版本通配"),
            (">=1.21- <1.21.6-", "PresetRange", "版本区间"),
            (">=1.21", "PresetAtLeast", "及以上"),
        ];
        foreach ((string code, string labelKey, string fallback) in presetItems)
        {
            Button preset = MakePresetButton(code, L.T(KeyPrefix + labelKey, fallback));
            preset.Click += (_, _) =>
            {
                _versionBox.Text = code;
                _versionBox.CaretIndex = code.Length;
            };
            presets.Children.Add(preset);
        }

        _useCurrentButton.Content = L.T(KeyPrefix + "UseCurrent", "用当前值");
        _useCurrentButton.Classes.Add("ghost");
        _useCurrentButton.Height = 30;
        _useCurrentButton.Padding = new Thickness(10, 0);
        _useCurrentButton.FontSize = 11.5;
        _useCurrentButton.Margin = new Thickness(0, 0, 6, 6);
        _useCurrentButton.Click += (_, _) =>
        {
            if (_info?.MinecraftVersion is { } current) _versionBox.Text = current;
        };
        presets.Children.Add(_useCurrentButton);

        _validationText.FontSize = 11.5;
        _validationText.TextWrapping = TextWrapping.Wrap;
        _validationText.LineHeight = 18;

        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(BuildStepHeader(3, "StepTarget", "StepTargetHint"));
        body.Children.Add(targetField);
        body.Children.Add(new TextBlock
        {
            Text = L.T(KeyPrefix + "PresetLabel", "快速填入"),
            FontSize = 10.5,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
            Margin = new Thickness(0, 2, 0, -2),
        });
        body.Children.Add(presets);
        body.Children.Add(_validationText);
        return MakeCard("ModVersionTargetCard", WithPadding(body, 14));
    }

    private Control BuildSyntaxCard()
    {
        var body = new StackPanel { Spacing = 6 };
        body.Children.Add(BuildStepHeader(4, "StepSyntax", "StepSyntaxHint"));
        body.Children.Add(MakeSyntaxRow(">=1.21- <1.21.6-",
            L.T(KeyPrefix + "SyntaxRangeDesc", "大于等于 1.21，且小于 1.21.6")));
        body.Children.Add(MakeSyntaxRow("=1.21.*",
            L.T(KeyPrefix + "SyntaxWildcardDesc", "用 * 通配 1.21 的任意小版本")));
        body.Children.Add(MakeSyntaxRow("*",
            L.T(KeyPrefix + "SyntaxAnyDesc", "任意版本都接受")));
        body.Children.Add(MakeSyntaxRow("\\u003e=1.21",
            L.T(KeyPrefix + "SyntaxEscapedDesc", "与 > 等价，用于 JSON 转义")));

        body.Children.Add(new TextBlock
        {
            Text = L.T(KeyPrefix + "SyntaxNote", "多个条件用空格表示「并且」；- 表示「及以上」；= 表示精确匹配。"),
            FontSize = 11.5,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 18,
            Margin = new Thickness(0, 2, 0, 0),
        });
        return MakeCard("ModVersionSyntaxCard", WithPadding(body, 14));
    }

    private Control BuildPreviewCard()
    {
        _previewOldText.FontFamily = ThemeTokens.MonoFont;
        _previewOldText.FontSize = 12;
        _previewOldText.TextWrapping = TextWrapping.Wrap;
        _previewNewText.FontFamily = ThemeTokens.MonoFont;
        _previewNewText.FontSize = 12;
        _previewNewText.TextWrapping = TextWrapping.Wrap;
        _previewNewText.FontWeight = FontWeight.SemiBold;

        var compare = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,*"),
            ColumnSpacing = 8,
        };
        compare.Children.Add(MakeRangePanel(L.T(KeyPrefix + "PreviewBefore", "当前范围"), _previewOldText));
        var arrow = new TextBlock
        {
            Text = "→",
            FontSize = 16,
            Foreground = ThemeTokens.Brush("NekoDimBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(arrow, 1);
        compare.Children.Add(arrow);
        Border after = MakeRangePanel(L.T(KeyPrefix + "PreviewAfter", "修改后"), _previewNewText);
        Grid.SetColumn(after, 2);
        compare.Children.Add(after);

        _previewEntryText.Foreground = ThemeTokens.Brush("NekoTextBrush");
        _previewEntryText.FontFamily = ThemeTokens.MonoFont;
        _previewEntryText.FontSize = 11.5;
        _previewEntryText.TextWrapping = TextWrapping.Wrap;
        _previewKindText.FontSize = 12.5;
        _previewKindText.Foreground = ThemeTokens.Brush("NekoTextBrush");

        _previewHintText.FontSize = 11.5;
        _previewHintText.TextWrapping = TextWrapping.Wrap;
        _previewHintText.LineHeight = 18;
        _previewHintText.Margin = new Thickness(0, 2, 0, 0);

        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(BuildStepHeader(5, "PreviewStep", "PreviewStepHint"));
        body.Children.Add(compare);
        body.Children.Add(MakeMetaField(L.T(KeyPrefix + "PreviewEntry", "写入位置"), _previewEntryText));
        body.Children.Add(MakeMetaField(L.T(KeyPrefix + "PreviewKind", "元数据格式"), _previewKindText));
        body.Children.Add(_previewHintText);
        body.Children.Add(new Border
        {
            Classes = { "card-soft" },
            Padding = new Thickness(10, 8),
            Child = new TextBlock
            {
                Text = L.T(KeyPrefix + "PreviewKeep", "只替换这条版本范围；模组代码、资源与 jar 内其它条目保持原样。"),
                FontSize = 11.5,
                Foreground = ThemeTokens.Brush("NekoDimBrush"),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 18,
            },
        });
        return MakeCard("ModVersionPreviewCard", WithPadding(body, 14));
    }

    private Control BuildOutputCard()
    {
        _outputBox.FontSize = 12;
        _outputBox.FontFamily = ThemeTokens.MonoFont;
        _outputBox.Height = 34;
        _outputBox.PlaceholderText = L.T(KeyPrefix + "OutputPlaceholder", "选择模组后自动生成 …-patched.jar");
        _outputBox.TextChanged += (_, _) =>
        {
            if (_suppressEvents) return;
            _statusMessage = null;
            _statusLevel = 0;
            if (_lastOutputPath is not null && !SamePath(_outputBox.Text ?? string.Empty, _lastOutputPath))
                _lastOutputPath = null;
            UpdateState();
        };

        _browseButton.Content = L.T(KeyPrefix + "Browse", "浏览…");
        _browseButton.Classes.Add("ghost");
        _browseButton.Height = 34;
        _browseButton.Padding = new Thickness(10, 0);
        _browseButton.FontSize = 12;
        _browseButton.Click += async (_, _) => await BrowseOutputAsync();

        var outputRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 6,
        };
        outputRow.Children.Add(_outputBox);
        Grid.SetColumn(_browseButton, 1);
        outputRow.Children.Add(_browseButton);

        _outputWarning.FontSize = 11.5;
        _outputWarning.TextWrapping = TextWrapping.Wrap;
        _outputWarning.LineHeight = 18;
        _outputWarning.IsVisible = false;

        _generateButton.Content = L.T(KeyPrefix + "Generate", "生成修改后的 jar");
        _generateButton.Classes.Add("primary");
        _generateButton.Height = 38;
        _generateButton.HorizontalAlignment = HorizontalAlignment.Stretch;
        _generateButton.HorizontalContentAlignment = HorizontalAlignment.Center;
        _generateButton.FontSize = 12.5;
        _generateButton.Margin = new Thickness(0, 4, 0, 0);
        _generateButton.Click += async (_, _) => await GenerateAsync();

        _openFolderButton.Content = L.T(KeyPrefix + "OpenFolder", "打开所在文件夹");
        _openFolderButton.Classes.Add("ghost");
        _openFolderButton.Height = 30;
        _openFolderButton.Padding = new Thickness(10, 0);
        _openFolderButton.FontSize = 11.5;
        _openFolderButton.HorizontalAlignment = HorizontalAlignment.Left;
        _openFolderButton.Click += (_, _) => OpenOutputFolder();

        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(BuildStepHeader(6, "StepOutput", "StepOutputHint"));
        body.Children.Add(MakeLabeledControl(L.T(KeyPrefix + "OutputLabel", "输出路径"), outputRow));
        body.Children.Add(_outputWarning);
        body.Children.Add(_generateButton);
        body.Children.Add(_openFolderButton);
        return MakeCard("ModVersionOutputCard", WithPadding(body, 14));
    }

    // ---------------- 交互与状态 ----------------

    /// <summary>供测试或外部入口直接装载 jar 路径，与文件选择框走同一套检查。</summary>
    public void LoadJar(string path)
    {
        string normalized = NormalizePath(path);
        _suppressEvents = true;
        try
        {
            _jarPathBox.Text = normalized;
        }
        finally
        {
            _suppressEvents = false;
        }

        ApplyInspection(normalized);
    }

    private void ClearAll()
    {
        if (_busy) return;
        _suppressEvents = true;
        try
        {
            _jarPathBox.Text = string.Empty;
            _versionBox.Text = string.Empty;
            _outputBox.Text = string.Empty;
        }
        finally
        {
            _suppressEvents = false;
        }

        ApplyInspection(string.Empty);
    }

    private void ApplyInspection(string rawPath)
    {
        string path = NormalizePath(rawPath);
        _info = null;
        _inspectState = InspectState.Empty;
        _inspectMessage = string.Empty;
        _lastOutputPath = null;
        _statusMessage = null;
        _statusLevel = 0;

        if (path.Length > 0)
        {
            try
            {
                if (!File.Exists(path))
                {
                    _inspectState = InspectState.Error;
                    _inspectMessage = L.T(KeyPrefix + "FileMissing", "找不到文件：{0}", path);
                }
                else
                {
                    ModVersionInfo? info = ModVersionPatcher.Inspect(path);
                    if (info is null)
                    {
                        _inspectState = InspectState.MissingMetadata;
                        _inspectMessage = L.T(KeyPrefix + "MetaNoneFound",
                            "没有找到可修改的元数据。支持 fabric.mod.json、quilt.mod.json、META-INF/mods.toml 与 META-INF/neoforge.mods.toml。");
                    }
                    else
                    {
                        _info = info;
                        _inspectState = InspectState.Ready;
                    }
                }
            }
            catch (Exception ex)
            {
                _inspectState = InspectState.Error;
                _inspectMessage = L.T(KeyPrefix + "ReadFailed", "读取失败：{0}", ex.Message);
            }
        }

        _suppressEvents = true;
        try
        {
            if (_inspectState == InspectState.Ready && _info is not null)
            {
                _versionBox.Text = _info.MinecraftVersion ?? string.Empty;
                _outputBox.Text = SuggestOutputPath(path);
                _metaKindText.Text = _info.Kind.ToString();
                _metaEntryText.Text = _info.EntryName;
                _metaCurrentText.Text = _info.MinecraftVersion ?? L.T(KeyPrefix + "NoRange", "未声明 minecraft 依赖");
                _metaOthersLabel.Text = L.T(KeyPrefix + "OthersCount", "其它依赖（不修改）· {0} 项", _info.OtherDependencies.Count);
                _metaOthersText.Text = _info.OtherDependencies.Count == 0
                    ? L.T(KeyPrefix + "OthersEmpty", "无")
                    : string.Join(Environment.NewLine, _info.OtherDependencies);
                _metaDetails.IsVisible = true;
                _metaPlaceholder.IsVisible = false;
                _fileStateText.Text = L.T(KeyPrefix + "FileReady", "已读取 {0} 元数据", _info.Kind);
                _fileStateText.Foreground = ThemeTokens.Brush("NekoSuccessBrush");
            }
            else
            {
                _versionBox.Text = string.Empty;
                _outputBox.Text = string.Empty;
                _metaDetails.IsVisible = false;
                _metaPlaceholder.IsVisible = true;
                _metaPlaceholder.Text = _inspectState switch
                {
                    InspectState.MissingMetadata or InspectState.Error => _inspectMessage,
                    _ => L.T(KeyPrefix + "MetaPlaceholder",
                        "选择模组后，这里会显示加载器、元数据文件和 Minecraft 依赖。"),
                };
                _metaPlaceholder.Foreground = _inspectState switch
                {
                    InspectState.Error => ThemeTokens.Brush("NekoDangerBrush"),
                    InspectState.MissingMetadata => ThemeTokens.Brush("NekoWarningBrush"),
                    _ => ThemeTokens.Brush("NekoMutedBrush"),
                };
                _fileStateText.Text = _inspectState switch
                {
                    InspectState.Error => _inspectMessage,
                    InspectState.MissingMetadata => L.T(KeyPrefix + "FileNoMetadata", "没有可修改的元数据。"),
                    _ => L.T(KeyPrefix + "FileEmpty",
                        "还没有选择模组。支持 Fabric / Quilt / Forge / NeoForge 的 jar。"),
                };
                _fileStateText.Foreground = _inspectState switch
                {
                    InspectState.Error => ThemeTokens.Brush("NekoDangerBrush"),
                    InspectState.MissingMetadata => ThemeTokens.Brush("NekoWarningBrush"),
                    _ => ThemeTokens.Brush("NekoMutedBrush"),
                };
            }
        }
        finally
        {
            _suppressEvents = false;
        }

        UpdateState();
    }

    private void UpdateState()
    {
        string path = NormalizePath(_jarPathBox.Text);
        string version = (_versionBox.Text ?? string.Empty).Trim();
        string output = (_outputBox.Text ?? string.Empty).Trim();

        bool ready = _inspectState == InspectState.Ready && _info is not null;
        bool hasMinecraft = ready && _info!.MinecraftVersion is not null;
        string? validation = ready ? ModVersionPatcher.ValidateVersion(version) : null;
        bool sameVersion = hasMinecraft &&
            string.Equals(version, _info!.MinecraftVersion, StringComparison.Ordinal);

        if (!ready)
        {
            _validationText.Text = L.T(KeyPrefix + "NeedFile", "先选择模组，再填写目标版本范围。");
            _validationText.Foreground = ThemeTokens.Brush("NekoMutedBrush");
        }
        else if (!hasMinecraft)
        {
            _validationText.Text = L.T(KeyPrefix + "ValidationNoDependency",
                "这个模组没有声明 minecraft 依赖，无法只靠字符串修改新增依赖。");
            _validationText.Foreground = ThemeTokens.Brush("NekoDangerBrush");
        }
        else if (validation is not null)
        {
            _validationText.Text = validation;
            _validationText.Foreground = ThemeTokens.Brush("NekoDangerBrush");
        }
        else if (sameVersion)
        {
            _validationText.Text = L.T(KeyPrefix + "ValidationSame", "与当前范围相同，不需要改写。");
            _validationText.Foreground = ThemeTokens.Brush("NekoWarningBrush");
        }
        else
        {
            _validationText.Text = L.T(KeyPrefix + "ValidationOk", "写法可用，生成后按新范围写入元数据。");
            _validationText.Foreground = ThemeTokens.Brush("NekoSuccessBrush");
        }

        string? outputWarning = null;
        bool outputBlocking = false;
        if (ready)
        {
            if (string.IsNullOrWhiteSpace(output))
            {
                outputBlocking = true;
                outputWarning = L.T(KeyPrefix + "OutputEmpty", "请填写输出路径。");
            }
            else if (SamePath(output, path))
            {
                outputBlocking = true;
                outputWarning = L.T(KeyPrefix + "OutputSame", "输出路径不能与原始 jar 相同。");
            }
            else if (File.Exists(output))
            {
                outputWarning = L.T(KeyPrefix + "OutputExists", "同名文件已存在，生成时会覆盖它。");
            }
        }

        _outputWarning.IsVisible = outputWarning is not null;
        _outputWarning.Text = outputWarning ?? string.Empty;
        _outputWarning.Foreground = outputBlocking
            ? ThemeTokens.Brush("NekoDangerBrush")
            : ThemeTokens.Brush("NekoWarningBrush");

        _previewOldText.Text = ready
            ? (_info!.MinecraftVersion ?? L.T(KeyPrefix + "NoRange", "未声明 minecraft 依赖"))
            : "—";
        _previewNewText.Text = string.IsNullOrWhiteSpace(version) ? "—" : version;
        _previewEntryText.Text = ready ? _info!.EntryName : "—";
        _previewKindText.Text = ready ? _info!.Kind.ToString() : "—";

        string previewHint;
        IBrush previewBrush;
        if (!ready)
        {
            previewHint = L.T(KeyPrefix + "PreviewEmpty", "选择模组并填写目标版本后，这里会显示改写前后。");
            previewBrush = ThemeTokens.Brush("NekoMutedBrush");
            _previewNewText.Foreground = ThemeTokens.Brush("NekoMutedBrush");
        }
        else if (!hasMinecraft)
        {
            previewHint = L.T(KeyPrefix + "ValidationNoDependency",
                "这个模组没有声明 minecraft 依赖，无法只靠字符串修改新增依赖。");
            previewBrush = ThemeTokens.Brush("NekoDangerBrush");
            _previewNewText.Foreground = ThemeTokens.Brush("NekoDangerBrush");
        }
        else if (validation is not null)
        {
            previewHint = validation;
            previewBrush = ThemeTokens.Brush("NekoDangerBrush");
            _previewNewText.Foreground = ThemeTokens.Brush("NekoDangerBrush");
        }
        else if (sameVersion)
        {
            previewHint = L.T(KeyPrefix + "PreviewUnchanged", "与当前值相同，不会发生改写。");
            previewBrush = ThemeTokens.Brush("NekoWarningBrush");
            _previewNewText.Foreground = ThemeTokens.Brush("NekoWarningBrush");
        }
        else
        {
            previewHint = L.T(KeyPrefix + "PreviewReady", "将按上面的新范围改写。");
            previewBrush = ThemeTokens.Brush("NekoSuccessBrush");
            _previewNewText.Foreground = ThemeTokens.Brush("NekoAccentBrush");
        }

        _previewHintText.Text = previewHint;
        _previewHintText.Foreground = previewBrush;
        _previewOldText.Foreground = ready
            ? ThemeTokens.Brush("NekoTextBrush")
            : ThemeTokens.Brush("NekoMutedBrush");

        bool canGenerate = ready && hasMinecraft && validation is null && !sameVersion &&
            !outputBlocking && !_busy;
        _generateButton.IsEnabled = canGenerate;
        _generateButton.Content = _busy
            ? L.T(KeyPrefix + "Generating", "正在生成…")
            : L.T(KeyPrefix + "Generate", "生成修改后的 jar");
        _useCurrentButton.IsEnabled = hasMinecraft && !_busy;
        _browseButton.IsEnabled = ready && !_busy;
        _openFolderButton.IsEnabled = _lastOutputPath is not null && File.Exists(_lastOutputPath);
        _versionBox.IsEnabled = !_busy;
        _outputBox.IsEnabled = !_busy;
        _jarPathBox.IsEnabled = !_busy;
        _pickButton.IsEnabled = !_busy;
        _topPickButton.IsEnabled = !_busy;
        _clearButton.IsEnabled = !_busy;

        if (!string.IsNullOrWhiteSpace(_statusMessage))
        {
            _statusLeft.Text = _statusMessage;
            _statusLeft.Foreground = _statusLevel switch
            {
                1 => ThemeTokens.Brush("NekoSuccessBrush"),
                2 => ThemeTokens.Brush("NekoDangerBrush"),
                _ => ThemeTokens.Brush("NekoDimBrush"),
            };
        }
        else if (!ready)
        {
            _statusLeft.Text = L.T(KeyPrefix + "StatusIdle", "选择模组并填写目标版本后开始。");
            _statusLeft.Foreground = ThemeTokens.Brush("NekoDimBrush");
        }
        else if (canGenerate)
        {
            _statusLeft.Text = L.T(KeyPrefix + "StatusReady", "就绪：确认右侧预览后即可生成。");
            _statusLeft.Foreground = ThemeTokens.Brush("NekoSuccessBrush");
        }
        else
        {
            string baseMessage = validation
                ?? (sameVersion ? L.T(KeyPrefix + "ValidationSame", "与当前范围相同，不需要改写。") : null)
                ?? outputWarning
                ?? L.T(KeyPrefix + "StatusIdle", "选择模组并填写目标版本后开始。");
            _statusLeft.Text = baseMessage;
            _statusLeft.Foreground = (validation is not null || outputBlocking || !hasMinecraft)
                ? ThemeTokens.Brush("NekoDangerBrush")
                : ThemeTokens.Brush("NekoWarningBrush");
        }
    }

    private async Task PickJarAsync()
    {
        IStorageProvider? storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null)
        {
            Shell.Toast(L.T("Creator.Common.NoStorage", "文件对话框不可用"));
            return;
        }

        try
        {
            IReadOnlyList<IStorageFile> files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = L.T(KeyPrefix + "PickTitle", "选择模组 jar"),
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType(L.T(KeyPrefix + "FileType", "Minecraft 模组"))
                    {
                        Patterns = ["*.jar"],
                    },
                ],
            });
            if (files.Count == 0) return;
            LoadJar(files[0].Path.LocalPath);
        }
        catch (Exception ex)
        {
            Shell.Toast(L.T(KeyPrefix + "ReadFailed", "读取失败：{0}", ex.Message));
        }
    }

    private async Task BrowseOutputAsync()
    {
        IStorageProvider? storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null)
        {
            Shell.Toast(L.T("Creator.Common.NoStorage", "文件对话框不可用"));
            return;
        }

        string current = (_outputBox.Text ?? string.Empty).Trim();
        string suggested = string.IsNullOrWhiteSpace(current) ? "patched.jar" : Path.GetFileName(current);
        try
        {
            IStorageFile? file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = L.T(KeyPrefix + "BrowseTitle", "另存修改后的模组"),
                SuggestedFileName = suggested,
                DefaultExtension = "jar",
                FileTypeChoices =
                [
                    new FilePickerFileType(L.T(KeyPrefix + "OutputFileType", "修改后的模组 jar"))
                    {
                        Patterns = ["*.jar"],
                    },
                ],
            });
            if (file is null) return;
            _outputBox.Text = file.Path.LocalPath;
        }
        catch (Exception ex)
        {
            Shell.Toast(L.T(KeyPrefix + "OpenFolderFailed", "打开目录失败：{0}", ex.Message));
        }
    }

    private async Task GenerateAsync()
    {
        if (_busy) return;
        string path = NormalizePath(_jarPathBox.Text);
        string version = (_versionBox.Text ?? string.Empty).Trim();
        string output = (_outputBox.Text ?? string.Empty).Trim();
        if (_info is null || _inspectState != InspectState.Ready) return;
        if (!_generateButton.IsEnabled) return;

        _busy = true;
        _statusMessage = L.T(KeyPrefix + "Generating", "正在生成…");
        _statusLevel = 0;
        UpdateState();
        try
        {
            ModVersionPatchResult result = await Task.Run(() => ModVersionPatcher.Patch(path, output, version));
            if (result.Success)
            {
                _lastOutputPath = result.OutputPath ?? output;
                _statusMessage = L.T(KeyPrefix + "GeneratedStatus", "已生成：{0}", _lastOutputPath);
                _statusLevel = 1;
                Shell.Toast(L.T(KeyPrefix + "ToastDone", "已生成修改后的 jar"));
                try { _ = LogWrite.AddLogAsync("modversion", result.Message); } catch { }
            }
            else
            {
                _statusMessage = L.T(KeyPrefix + "GenerateFailed", "生成失败：{0}", result.Message);
                _statusLevel = 2;
                Shell.Toast(result.Message);
            }
        }
        catch (Exception ex)
        {
            _statusMessage = L.T(KeyPrefix + "GenerateFailed", "生成失败：{0}", ex.Message);
            _statusLevel = 2;
            Shell.Toast(_statusMessage);
        }
        finally
        {
            _busy = false;
            UpdateState();
        }
    }

    private void OpenOutputFolder()
    {
        if (_lastOutputPath is null) return;
        try
        {
            string? directory = Path.GetDirectoryName(_lastOutputPath);
            if (string.IsNullOrEmpty(directory)) return;
            Process.Start(new ProcessStartInfo { FileName = directory, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Shell.Toast(L.T(KeyPrefix + "OpenFolderFailed", "打开目录失败：{0}", ex.Message));
        }
    }

    private void UpdateResponsiveLayout(double width)
    {
        double left = width >= 1240 ? 268 : width >= 1080 ? 240 : 216;
        double right = width >= 1240 ? 356 : width >= 1080 ? 328 : 300;
        _mainGrid.ColumnDefinitions[0].Width = new GridLength(left, GridUnitType.Pixel);
        _mainGrid.ColumnDefinitions[2].Width = new GridLength(right, GridUnitType.Pixel);
    }

    // ---------------- 小控件 ----------------

    private static string NormalizePath(string? path) => (path ?? string.Empty).Trim().Trim('"');

    private static string SuggestOutputPath(string jarPath)
    {
        if (string.IsNullOrWhiteSpace(jarPath)) return string.Empty;
        string directory = Path.GetDirectoryName(jarPath) ?? string.Empty;
        string name = Path.GetFileNameWithoutExtension(jarPath);
        return Path.Combine(directory, name + "-patched.jar");
    }

    private static bool SamePath(string left, string right)
    {
        try
        {
            return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);
        }
    }

    private static Border MakeCard(string name, Control child) => new()
    {
        Name = name,
        Padding = new Thickness(0),
        ClipToBounds = true,
        Child = child,
        Classes = { "card" },
        VerticalAlignment = VerticalAlignment.Stretch,
    };

    private static Control WithPadding(Control content, double padding) => new Border
    {
        Padding = new Thickness(padding),
        Child = content,
    };

    private static StackPanel MakeMetaField(string label, TextBlock value)
    {
        if (value.Foreground is null) value.Foreground = ThemeTokens.Brush("NekoTextBrush");
        return new StackPanel
        {
            Spacing = 2,
            Children =
            {
                new TextBlock
                {
                    Text = label,
                    FontSize = 10.5,
                    Foreground = ThemeTokens.Brush("NekoMutedBrush"),
                },
                value,
            },
        };
    }

    private static Border MakeLabeledControl(string label, Control control) => new()
    {
        Child = new StackPanel
        {
            Spacing = 5,
            Children =
            {
                new TextBlock
                {
                    Text = label,
                    FontSize = 11.5,
                    Foreground = ThemeTokens.Brush("NekoMutedBrush"),
                },
                control,
            },
        },
    };

    private static Button MakePresetButton(string code, string label)
    {
        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = code,
                    FontFamily = ThemeTokens.MonoFont,
                    FontSize = 11.5,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = ThemeTokens.Brush("NekoAccentBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                },
                new TextBlock
                {
                    Text = label,
                    FontSize = 11.5,
                    Foreground = ThemeTokens.Brush("NekoTextBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                },
            },
        };
        var button = new Button
        {
            Content = content,
            Classes = { "ghost" },
            Height = 30,
            Padding = new Thickness(10, 0),
            Margin = new Thickness(0, 0, 6, 6),
        };
        ToolTip.SetTip(button, code);
        return button;
    }

    private static Border MakeRangePanel(string label, TextBlock value) => new()
    {
        Classes = { "card-soft" },
        Padding = new Thickness(10, 8),
        Child = new StackPanel
        {
            Spacing = 3,
            Children =
            {
                new TextBlock
                {
                    Text = label,
                    FontSize = 10.5,
                    Foreground = ThemeTokens.Brush("NekoMutedBrush"),
                },
                value,
            },
        },
    };

    private static Grid MakeSyntaxRow(string code, string description)
    {
        var codeBlock = new Border
        {
            Classes = { "card-soft" },
            Padding = new Thickness(8, 4),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = code,
                FontFamily = ThemeTokens.MonoFont,
                FontSize = 11.5,
                Foreground = ThemeTokens.Brush("NekoAccentBrush"),
            },
        };
        var desc = new TextBlock
        {
            Text = description,
            FontSize = 11.5,
            Foreground = ThemeTokens.Brush("NekoDimBrush"),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 8,
        };
        row.Children.Add(codeBlock);
        Grid.SetColumn(desc, 1);
        row.Children.Add(desc);
        return row;
    }

    private static Grid BuildStepHeader(int step, string titleKey, string hintKey)
    {
        var badge = new Border
        {
            Width = 26,
            Height = 26,
            CornerRadius = new CornerRadius(8),
            Background = ThemeTokens.Brush("NekoAccentSoftBrush"),
            VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock
            {
                Text = step.ToString(),
                FontSize = 12,
                FontWeight = FontWeight.Bold,
                Foreground = ThemeTokens.Brush("NekoAccentBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        var textStack = new StackPanel
        {
            Spacing = 2,
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = L.T(KeyPrefix + titleKey, titleKey),
                    FontSize = 13.5,
                    FontWeight = FontWeight.Bold,
                    Foreground = ThemeTokens.Brush("NekoTextBrush"),
                },
                new TextBlock
                {
                    Text = L.T(KeyPrefix + hintKey, hintKey),
                    FontSize = 11.5,
                    Foreground = ThemeTokens.Brush("NekoDimBrush"),
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 17,
                },
            },
        };
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
        };
        grid.Children.Add(badge);
        Grid.SetColumn(textStack, 1);
        grid.Children.Add(textStack);
        return grid;
    }
}