using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Mofumofu.ExtensionAPI;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Creator;
using Mofumofu.Launcher.Services.Plugins;
using NekoUI.Controls;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

/// <summary>
/// 插件清单与发布工作台（API 1.0）：真实 9 个权限区、plugin.yaml 实时生成与导入、
/// 可直接 dotnet build 的 C# 开发工程骨架、Release 编译与标准四件套 .nekoex 打包。
/// </summary>
public sealed class PluginManifestPage : UserControl
{
    private readonly TextBox _idBox = MakeInput("my-plugin");
    private readonly TextBox _nameBox = MakeInput(L.T("Creator.Plugin.NameDefault", "我的插件"));
    private readonly TextBox _versionBox = MakeInput("1.0.0");
    private readonly TextBox _apiBox = MakeInput(PluginApi.VersionText);
    private readonly TextBox _authorBox = MakeInput("Mofumofu");
    private readonly TextBox _descBox = MakeInput(L.T("Creator.Plugin.DescDefault", "在桌面加一个小组件"), multiline: true);
    private readonly TextBox _dllBox = MakeInput(string.Empty, placeholder: "bin/Release/net10.0/MyPlugin.dll");
    private readonly TextBox _buildLogBox = new()
    {
        IsReadOnly = true,
        FontFamily = ThemeTokens.MonoFont,
        FontSize = 11,
        TextWrapping = TextWrapping.Wrap,
        Height = 88,
        Margin = new Thickness(0, 8, 0, 0),
        IsVisible = false,
    };

    private readonly StackPanel _permissionsPanel = new() { Spacing = 4 };
    private readonly Dictionary<string, CheckBox> _permissionChecks = new(StringComparer.Ordinal);
    private readonly List<(PluginStarterTemplate Template, Button Button)> _templateButtons = new();
    private readonly List<(int Mode, Button Button)> _previewTabButtons = new();

    private readonly TextBlock _validationText = new() { TextWrapping = TextWrapping.Wrap, FontSize = 11.5 };
    private readonly TextBlock _permissionCountText = new() { FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _projectDirText = new()
    {
        FontSize = 11.5,
        TextWrapping = TextWrapping.Wrap,
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly TextBlock _iconPathText = new()
    {
        FontSize = 11,
        TextWrapping = TextWrapping.Wrap,
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly Image _iconPreview = new() { Width = 40, Height = 40 };

    private readonly SelectableTextBlock _previewBlock = new()
    {
        TextWrapping = TextWrapping.Wrap,
        FontSize = 12,
        FontFamily = ThemeTokens.MonoFont,
    };
    private readonly TextBlock _previewFooter = new() { FontSize = 11.5, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _statusLeft = new() { TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _statusRight = new();
    private readonly Grid _mainGrid = new();

    private readonly Button _scaffoldButton = new();
    private readonly Button _packageButton = new();
    private readonly Button _buildPackageButton = new();
    private readonly Button _openProjectButton = new();

    private readonly byte[] _defaultIconBytes = PluginManifestGenerator.CreateDefaultIconPng("#A855F7");
    private PluginStarterTemplate _template = PluginStarterTemplate.Widget;
    private string? _projectDirectory;
    private string? _iconPath;
    private int _previewMode; // 0 plugin.yaml / 1 description.md / 2 包内容
    private bool _suppressEvents;
    private bool _busy;

    public PluginManifestPage()
    {
        ConfigureFields();
        Content = BuildLayout();
        UpdateTemplateHighlight();
        UpdateIconPreview();
        Refresh();
    }

    private void ConfigureFields()
    {
        _nameBox.Name = "PluginNameInput";
        _idBox.Name = "PluginIdInput";
        _versionBox.Name = "PluginVersionInput";
        _apiBox.Name = "PluginApiVersionInput";
        _authorBox.Name = "PluginAuthorInput";
        _descBox.Name = "PluginDescInput";
        _dllBox.Name = "PluginDllPathBox";

        _idBox.TextChanged += (_, _) => { if (!_suppressEvents) Refresh(); };
        _nameBox.TextChanged += (_, _) => { if (!_suppressEvents) Refresh(); };
        _versionBox.TextChanged += (_, _) => { if (!_suppressEvents) Refresh(); };
        _apiBox.TextChanged += (_, _) => { if (!_suppressEvents) Refresh(); };
        _authorBox.TextChanged += (_, _) => { if (!_suppressEvents) Refresh(); };
        _descBox.TextChanged += (_, _) => { if (!_suppressEvents) Refresh(); };
        _dllBox.TextChanged += (_, _) => { if (!_suppressEvents) Refresh(); };

        this.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Enter && e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                e.Handled = true;
                _ = CopyCurrentPreviewAsync();
            }
        }, RoutingStrategies.Tunnel);
    }

    private Control BuildLayout()
    {
        var toolbar = BuildToolbar();
        BuildPermissionPanel(out Control leftColumn);
        BuildMiddleColumn(out Grid middleColumn);
        BuildPreviewColumn(out Control rightColumn);

        _mainGrid.Name = "PluginManifestMainGrid";
        _mainGrid.ColumnDefinitions = new ColumnDefinitions("304,*,364");
        _mainGrid.ColumnSpacing = 12;
        _mainGrid.Children.Add(leftColumn);
        Grid.SetColumn(middleColumn, 1);
        _mainGrid.Children.Add(middleColumn);
        Grid.SetColumn(rightColumn, 2);
        _mainGrid.Children.Add(rightColumn);

        _statusLeft.Classes.Add("caption");
        _statusLeft.FontSize = 11.5;
        _statusLeft.Foreground = ThemeTokens.Brush("NekoDimBrush");
        _statusLeft.VerticalAlignment = VerticalAlignment.Center;

        _statusRight.Classes.Add("caption");
        _statusRight.FontSize = 11.5;
        _statusRight.Foreground = ThemeTokens.Brush("NekoDimBrush");
        _statusRight.VerticalAlignment = VerticalAlignment.Center;
        _statusRight.Text = L.T("Creator.PluginStudio.Shortcut", "Ctrl + Enter 复制当前预览");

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
            Name = "PluginManifestRoot",
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            Margin = new Thickness(2, 0, 10, 10),
        };
        root.Children.Add(toolbar);
        Grid.SetRow(_mainGrid, 1);
        root.Children.Add(_mainGrid);
        Grid.SetRow(statusBar, 2);
        root.Children.Add(statusBar);

        root.SizeChanged += (_, e) => UpdateResponsiveLayout(e.NewSize.Width);
        UpdateResponsiveLayout(1400);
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
                    Text = L.T("Creator.Tool.plugin.Title", "插件清单生成"),
                    FontSize = 16,
                    FontWeight = FontWeight.Bold,
                    Foreground = ThemeTokens.Brush("NekoTextBrush"),
                },
                new TextBlock
                {
                    Text = L.T("Creator.PluginStudio.Subtitle", "基于插件 API 1.0：plugin.yaml、真实权限区、C# 工程骨架与标准 .nekoex"),
                    FontSize = 11.5,
                    Foreground = ThemeTokens.Brush("NekoDimBrush"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                },
            },
        };

        var importButton = MakeGhostButton(L.T("Creator.PluginStudio.Import", "导入 plugin.yaml"));
        importButton.Name = "PluginImportButton";
        importButton.Click += async (_, _) => await ImportYamlAsync();

        var saveButton = MakeGhostButton(L.T("Creator.PluginStudio.SaveYaml", "保存清单…"));
        saveButton.Click += async (_, _) => await SaveYamlAsync();

        var copyButton = new Button
        {
            Name = "PluginToolbarCopyButton",
            Content = L.T("Creator.Plugin.Copy", "复制 plugin.yaml"),
            Classes = { "primary" },
            Height = 34,
            Padding = new Thickness(14, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        copyButton.Click += async (_, _) =>
        {
            await CopyTextAsync(BuildYaml(), L.T("Creator.Plugin.Toast.Copied", "plugin.yaml 已复制到剪贴板"));
            AddHistoryEntry("yaml");
        };

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        actions.Children.Add(importButton);
        actions.Children.Add(saveButton);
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

    private void BuildPermissionPanel(out Control leftColumn)
    {
        var presetStack = new StackPanel { Spacing = 8 };
        presetStack.Children.Add(FieldBlock(
            L.T("Creator.PluginStudio.TemplateLabel", "入口模板（用于生成工程）"),
            BuildTemplateButtons()));

        var permHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 2, 0, 8) };
        var titleStack = new StackPanel { Spacing = 1 };
        titleStack.Children.Add(ToolUi.Header("IconFluentCheck", L.T("Creator.Plugin.Permissions", "权限声明"), null));
        permHeader.Children.Add(titleStack);

        var clearPerms = MakeSmallGhostButton(L.T("Creator.PluginStudio.PermNone", "清空"));
        clearPerms.Click += (_, _) =>
        {
            foreach (CheckBox check in _permissionChecks.Values) check.IsChecked = false;
            Refresh();
        };
        Grid.SetColumn(clearPerms, 1);
        permHeader.Children.Add(clearPerms);

        var permTop = new StackPanel();
        permTop.Children.Add(permHeader);

        var permScroll = new ScrollViewer
        {
            Content = _permissionsPanel,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(0, 0, 6, 0),
        };

        var permPanel = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*"), RowSpacing = 4 };
        permPanel.Children.Add(permTop);
        _permissionCountText.Foreground = ThemeTokens.Brush("NekoDimBrush");
        _permissionCountText.Margin = new Thickness(0, 0, 0, 4);
        Grid.SetRow(_permissionCountText, 1);
        permPanel.Children.Add(_permissionCountText);
        Grid.SetRow(permScroll, 2);
        permPanel.Children.Add(permScroll);

        var templateCard = MakeCard("PluginTemplateCard", WithPadding(presetStack, 14, 12, 14, 10));
        // padding 放在内层 Border 内，避免 ScrollViewer 被裁切；一次性挂载避免重复设置 Child。
        var permCard = MakeCard("PluginPermissionsCard", new Border { Padding = new Thickness(14), Child = permPanel });
        permCard.Padding = new Thickness(0);
        permCard.ClipToBounds = true;

        var column = new Grid
        {
            Name = "PluginLeftColumn",
            RowDefinitions = new RowDefinitions("Auto,*"),
            RowSpacing = 12,
        };
        column.Children.Add(templateCard);
        Grid.SetRow(permCard, 1);
        column.Children.Add(permCard);
        leftColumn = column;
    }

    private Control BuildTemplateButtons()
    {
        var panel = new StackPanel { Spacing = 6 };
        (PluginStarterTemplate Template, string Title, string Hint)[] items =
        [
            (PluginStarterTemplate.Widget, L.T("Creator.PluginStudio.Template.Widget", "桌面小组件"), L.T("Creator.PluginStudio.Template.WidgetHint", "声明 widget 权限并注册示例小组件")),
            (PluginStarterTemplate.ToolPage, L.T("Creator.PluginStudio.Template.ToolPage", "页面 / 创作工具"), L.T("Creator.PluginStudio.Template.ToolPageHint", "在创作中心注册独立工具页")),
            (PluginStarterTemplate.Minimal, L.T("Creator.PluginStudio.Template.Minimal", "极简入口"), L.T("Creator.PluginStudio.Template.MinimalHint", "仅实现 IMofuPlugin 五个必需成员")),
        ];

        foreach (var item in items)
        {
            var button = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(11, 8),
                Classes = { "ghost" },
                Tag = item.Template,
            };
            var text = new StackPanel { Spacing = 2 };
            text.Children.Add(new TextBlock { Text = item.Title, FontSize = 12.5, FontWeight = FontWeight.SemiBold });
            text.Children.Add(new TextBlock
            {
                Text = item.Hint,
                FontSize = 11,
                Foreground = ThemeTokens.Brush("NekoDimBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
            button.Content = text;

            var capturedTemplate = item.Template;
            button.Click += (_, _) => ApplyTemplate(capturedTemplate);
            _templateButtons.Add((item.Template, button));
            panel.Children.Add(button);
        }

        return panel;
    }

    private void ApplyTemplate(PluginStarterTemplate template)
    {
        _template = template;
        // 切换模板时同步推荐的最小权限，避免生成工程与默认声明脱节
        var recommended = template switch
        {
            PluginStarterTemplate.Widget => new[] { PluginPermissions.Widget },
            PluginStarterTemplate.ToolPage => new[] { PluginPermissions.Widget },
            _ => Array.Empty<string>(),
        };
        foreach (var (zone, check) in _permissionChecks)
            check.IsChecked = recommended.Contains(zone, StringComparer.Ordinal);
        UpdateTemplateHighlight();
        Refresh();
    }

    private void UpdateTemplateHighlight()
    {
        foreach ((PluginStarterTemplate template, Button button) in _templateButtons)
        {
            bool active = template == _template;
            button.Background = active ? ThemeTokens.Brush("NekoAccentSoftBrush") : ThemeTokens.Brush("NekoFieldBrush");
            button.BorderBrush = active ? ThemeTokens.Brush("NekoAccentBrush") : ThemeTokens.Brush("NekoBorderBrush");
            button.BorderThickness = new Thickness(1);
        }
    }

    private void BuildPermissionChecks()
    {
        _permissionsPanel.Children.Clear();
        _permissionChecks.Clear();

        foreach (PluginPermissionZoneInfo zoneInfo in PluginManifestGenerator.PermissionCatalog)
        {
            string zone = zoneInfo.Zone;
            bool defaultChecked = _template == PluginStarterTemplate.Widget && zone == PluginPermissions.Widget;

            var check = new CheckBox
            {
                IsChecked = defaultChecked,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(6, 5),
                Tag = zone,
            };
            var body = new StackPanel { Spacing = 2, Margin = new Thickness(4, 0, 0, 0) };
            var topRow = new WrapPanel { Orientation = Orientation.Horizontal };
            topRow.Children.Add(new TextBlock
            {
                Text = L.T($"Creator.PluginStudio.Perm.{zone}.Title", PermissionFallback(zone).Title),
                FontSize = 12.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = ThemeTokens.Brush("NekoTextBrush"),
            });
            topRow.Children.Add(new TextBlock
            {
                Text = "  " + zone + (zoneInfo.Sensitive ? "  · " + L.T("Creator.PluginStudio.Sensitive", "敏感") : string.Empty),
                FontSize = 11,
                Foreground = ThemeTokens.Brush(zoneInfo.Sensitive ? "NekoWarningBrush" : "NekoMutedBrush"),
                FontFamily = ThemeTokens.MonoFont,
            });
            body.Children.Add(topRow);
            body.Children.Add(new TextBlock
            {
                Text = L.T($"Creator.PluginStudio.Perm.{zone}.Desc", PermissionFallback(zone).Description),
                FontSize = 11,
                Foreground = ThemeTokens.Brush("NekoDimBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
            check.Content = body;
            check.IsCheckedChanged += (_, _) => { if (!_suppressEvents) Refresh(); };
            _permissionChecks[zone] = check;
            _permissionsPanel.Children.Add(check);
        }
    }

    private static (string Title, string Description) PermissionFallback(string zone) => zone switch
    {
        "notify" => ("通知与弹窗", "Toast 轻提示、对话框与托盘通知"),
        "widget" => ("界面与小组件", "桌面小组件、页面/工具注册、任务栏、壁纸与样式"),
        "storage" => ("配置与日志", "读写插件自己的沙箱配置、写启动器日志"),
        "readonly" => ("游戏与宿主查询", "读取游戏状态、实例模组列表、Java 与宿主概览"),
        "networkReadonly" => ("只读网络查询", "查询游戏版本、搜索资源、获取下载任务状态"),
        "serverStatus" => ("服务器状态查询", "通过宿主查询远程服务器在线状态"),
        "network" => ("网络下载与安装", "下载资源/Java、安装实例与模组、商店安装"),
        "instanceWrite" => ("实例文件修改", "启用/禁用或删除实例模组（删除不可恢复）"),
        "launch" => ("启动游戏与钩子", "启动游戏并注册启动钩子"),
        _ => (zone, string.Empty),
    };

    private void BuildMiddleColumn(out Grid middleColumn)
    {
        BuildPermissionChecks();

        var form = new StackPanel { Spacing = 10, Margin = new Thickness(16, 0, 16, 14) };
        form.Children.Add(ToolUi.Header("IconFluentPuzzle",
            L.T("Creator.Plugin.Card.Title", "清单字段"),
            L.T("Creator.PluginStudio.ManifestHint", "对应 API 1.0 的 plugin.yaml / info.yaml，实时校验")));

        form.Children.Add(FieldBlock(L.T("Creator.Plugin.Id", "插件 id"), _idBox));
        form.Children.Add(FieldBlock(L.T("Creator.Plugin.Name", "名称"), _nameBox));

        var versionRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 10 };
        var apiField = FieldBlock(L.T("Creator.Plugin.ApiVersion", "API 版本"), _apiBox);
        var versionField = FieldBlock(L.T("Creator.Modpack.Version", "版本号"), _versionBox);
        Grid.SetColumn(apiField, 1);
        versionRow.Children.Add(versionField);
        versionRow.Children.Add(apiField);
        form.Children.Add(versionRow);

        form.Children.Add(FieldBlock(L.T("Creator.Plugin.Author", "作者"), _authorBox));
        form.Children.Add(FieldBlock(L.T("Creator.Plugin.Desc", "简介"), _descBox));
        _validationText.Name = "PluginValidationText";
        _validationText.Margin = new Thickness(0, 2, 0, 0);
        form.Children.Add(_validationText);

        var divider = new Border { Classes = { "divider" }, Opacity = 0.7, Margin = new Thickness(0, 2) };
        form.Children.Add(divider);
        form.Children.Add(SectionTitle(L.T("Creator.PluginStudio.PackageSourceTitle", "编译产物与工程目录")));

        var pickFolder = MakeSmallGhostButton(L.T("Creator.PluginStudio.PickProjectDir", "选择目录…"));
        pickFolder.Click += async (_, _) => await PickProjectDirectoryAsync();
        _openProjectButton.Content = L.T("Creator.Plugin.OpenFolder", "打开目录");
        _openProjectButton.Classes.Add("ghost");
        _openProjectButton.Height = 30;
        _openProjectButton.Padding = new Thickness(10, 0);
        _openProjectButton.FontSize = 11.5;
        _openProjectButton.Click += (_, _) =>
        {
            if (_projectDirectory is not null && Directory.Exists(_projectDirectory)) OpenInExplorer(_projectDirectory);
        };
        _openProjectButton.IsEnabled = false;

        var projectActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        projectActions.Children.Add(pickFolder);
        projectActions.Children.Add(_openProjectButton);
        var projectRow = new StackPanel { Spacing = 5 };
        projectRow.Children.Add(projectActions);
        projectRow.Children.Add(_projectDirText);
        form.Children.Add(projectRow);

        var pickDll = MakeSmallGhostButton(L.T("Creator.PluginStudio.PickDll", "选择 DLL…"));
        pickDll.Click += async (_, _) => await PickDllAsync();
        var dllRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        dllRow.Children.Add(_dllBox);
        Grid.SetColumn(pickDll, 1);
        dllRow.Children.Add(pickDll);
        form.Children.Add(FieldBlock(L.T("Creator.PluginStudio.MainDllLabel", "插件 DLL（打包为 extension.dll）"), dllRow));

        var pickIcon = MakeSmallGhostButton(L.T("Creator.PluginStudio.PickIcon", "选择 PNG…"));
        pickIcon.Click += async (_, _) => await PickIconAsync();
        var resetIcon = MakeSmallGhostButton(L.T("Creator.PluginStudio.DefaultIcon", "默认图标"));
        resetIcon.Click += (_, _) =>
        {
            _iconPath = null;
            UpdateIconPreview();
            Refresh();
        };
        var iconButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        iconButtons.Children.Add(pickIcon);
        iconButtons.Children.Add(resetIcon);

        var iconBox = new Border
        {
            Width = 48,
            Height = 48,
            Classes = { "card-soft" },
            Padding = new Thickness(3),
            Child = _iconPreview,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var iconTextColumn = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        iconTextColumn.Children.Add(_iconPathText);
        iconTextColumn.Children.Add(iconButtons);

        var iconRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 10,
        };
        iconRow.Children.Add(iconBox);
        Grid.SetColumn(iconTextColumn, 1);
        iconRow.Children.Add(iconTextColumn);
        form.Children.Add(FieldBlock(L.T("Creator.PluginStudio.IconLabel", "图标（icon.png）"), iconRow));

        var formScroll = new ScrollViewer
        {
            Content = form,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(0, 12, 4, 0),
        };

        ConfigureActionButton(_scaffoldButton, "PluginScaffoldButton",
            L.T("Creator.PluginStudio.CreateScaffold", "生成 C# 开发工程…"), primary: false);
        _scaffoldButton.Click += async (_, _) => await CreateScaffoldAsync();

        ConfigureActionButton(_packageButton, "PluginPackageButton",
            L.T("Creator.Plugin.Package", "打包 .nekoex"), primary: true);
        _packageButton.Click += async (_, _) => await PackageAsync(afterBuild: false);

        ConfigureActionButton(_buildPackageButton, "PluginBuildPackageButton",
            L.T("Creator.PluginStudio.BuildAndPackage", "编译 Release 并打包…"), primary: false);
        _buildPackageButton.Click += async (_, _) => await PackageAsync(afterBuild: true);

        var actionButtons = new StackPanel { Spacing = 6 };
        actionButtons.Children.Add(_packageButton);
        var secondaryActions = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            ColumnSpacing = 6,
        };
        _scaffoldButton.HorizontalAlignment = HorizontalAlignment.Stretch;
        _buildPackageButton.HorizontalAlignment = HorizontalAlignment.Stretch;
        secondaryActions.Children.Add(_scaffoldButton);
        Grid.SetColumn(_buildPackageButton, 1);
        secondaryActions.Children.Add(_buildPackageButton);
        actionButtons.Children.Add(secondaryActions);

        var bottomActionContent = new StackPanel { Spacing = 0 };
        bottomActionContent.Children.Add(actionButtons);
        bottomActionContent.Children.Add(_buildLogBox);
        var bottomActionCard = MakeCard("PluginActionsCard", WithPadding(bottomActionContent, 12, 10, 12, 10));

        var workspaceCard = MakeCard("PluginManifestWorkspaceCard", new Border());
        var workspaceGrid = new Grid { RowDefinitions = new RowDefinitions("*") };
        workspaceGrid.Children.Add(formScroll);
        workspaceCard.Child = workspaceGrid;

        middleColumn = new Grid
        {
            Name = "PluginMiddleColumn",
            RowDefinitions = new RowDefinitions("*,Auto"),
            RowSpacing = 12,
        };
        middleColumn.Children.Add(workspaceCard);
        Grid.SetRow(bottomActionCard, 1);
        middleColumn.Children.Add(bottomActionCard);
    }

    private static void ConfigureActionButton(Button button, string name, string content, bool primary)
    {
        button.Name = name;
        button.Content = content;
        button.Classes.Clear();
        button.Classes.Add(primary ? "primary" : "ghost");
        button.Height = 36;
        button.Padding = new Thickness(12, 0);
        button.FontSize = 12.5;
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
    }

    private void BuildPreviewColumn(out Control rightColumn)
    {
        var tabPanel = new WrapPanel { Orientation = Orientation.Horizontal };
        (string Label, int Mode)[] tabs =
        [
            ("plugin.yaml", 0),
            ("description.md", 1),
            (L.T("Creator.PluginStudio.PreviewFilesTab", "包内容"), 2),
        ];
        foreach ((string label, int mode) in tabs)
        {
            var button = new Button
            {
                Name = mode switch { 0 => "PluginPreviewTabManifest", 1 => "PluginPreviewTabReadme", _ => "PluginPreviewTabFiles" },
                Content = label,
                Classes = { "ghost" },
                Height = 28,
                Padding = new Thickness(10, 0),
                FontSize = 11.5,
                Margin = new Thickness(0, 0, 6, 0),
                Tag = mode,
            };
            button.Click += (_, _) =>
            {
                _previewMode = mode;
                RefreshPreviewText();
            };
            _previewTabButtons.Add((mode, button));
            tabPanel.Children.Add(button);
        }

        var previewScroll = new ScrollViewer
        {
            Content = _previewBlock,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        var previewSurface = new Border
        {
            Classes = { "card-soft" },
            Padding = new Thickness(12),
            Child = previewScroll,
        };

        _previewBlock.Name = "PluginManifestPreview";
        _previewBlock.Foreground = ThemeTokens.Brush("NekoTextBrush");

        var copyPreview = new Button
        {
            Content = L.T("Creator.PluginStudio.CopyPreview", "复制当前预览"),
            Classes = { "ghost" },
            Height = 32,
            Padding = new Thickness(12, 0),
            FontSize = 11.5,
        };
        copyPreview.Click += async (_, _) => await CopyCurrentPreviewAsync();

        var bottomRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8,
            Margin = new Thickness(0, 10, 0, 0),
        };
        bottomRow.Children.Add(_previewFooter);
        Grid.SetColumn(copyPreview, 1);
        bottomRow.Children.Add(copyPreview);

        var panel = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto"),
            Margin = new Thickness(14),
        };
        var header = new Border { Margin = new Thickness(0, 0, 0, 4), Child = ToolUi.Header("IconFluentDocument", L.T("Creator.PluginStudio.PreviewTitle", "实时预览"), null) };
        panel.Children.Add(header);
        Grid.SetRow(tabPanel, 1);
        tabPanel.Margin = new Thickness(0, 0, 0, 8);
        panel.Children.Add(tabPanel);
        Grid.SetRow(previewSurface, 2);
        panel.Children.Add(previewSurface);
        Grid.SetRow(bottomRow, 3);
        panel.Children.Add(bottomRow);

        rightColumn = MakeCard("PluginPreviewCard", panel);
    }

    private void Refresh(bool preserveStatus = false)
    {
        var spec = CurrentSpec();
        var issues = PluginManifestGenerator.Validate(spec);

        if (issues.Count == 0)
        {
            _validationText.Text = L.T("Creator.PluginStudio.ValidHint", "✓ 符合宿主 API {0} 校验；权限声明 {1} 项", PluginApi.VersionText, spec.Permissions.Count);
            _validationText.Foreground = ThemeTokens.Brush("NekoSuccessBrush");
        }
        else
        {
            _validationText.Text = "• " + string.Join("\n• ", issues.Select(ValidationMessage));
            _validationText.Foreground = ThemeTokens.Brush("NekoDangerBrush");
        }

        bool valid = issues.Count == 0;
        _scaffoldButton.IsEnabled = valid && !_busy;
        _packageButton.IsEnabled = valid && !_busy;
        _buildPackageButton.IsEnabled = valid && !_busy && HasProjectCsproj();
        _openProjectButton.IsEnabled = _projectDirectory is not null && Directory.Exists(_projectDirectory) && !_busy;

        _permissionCountText.Text = L.T("Creator.PluginStudio.SelectedPermissions", "已声明 {0} / 9 个权限区（未声明的 API 调用会被宿主拒绝）", spec.Permissions.Count);
        _projectDirText.Text = _projectDirectory is not null && Directory.Exists(_projectDirectory)
            ? L.T("Creator.PluginStudio.ProjectDirLabel", "工程目录：{0}", _projectDirectory)
            : L.T("Creator.PluginStudio.NoProjectDir", "尚未选择工程目录；可先「生成 C# 开发工程」或选择已有目录。");

        if (!preserveStatus)
        {
            _statusLeft.Text = valid
                ? L.T("Creator.PluginStudio.StatusReady", "清单已就绪：可复制/保存 plugin.yaml，或生成工程并打包 .nekoex")
                : L.T("Creator.PluginStudio.StatusFix", "请先修正上方 {0} 处清单问题", issues.Count);
            _statusLeft.Foreground = ThemeTokens.Brush(valid ? "NekoDimBrush" : "NekoDangerBrush");
        }

        RefreshPreviewText();
    }

    private void RefreshPreviewText()
    {
        var spec = CurrentSpec();
        string text = _previewMode switch
        {
            0 => BuildYaml(),
            1 => BuildDescriptionMarkdown(spec),
            _ => BuildPackagePreviewText(spec),
        };
        _previewBlock.Text = text;
        _previewFooter.Text = L.T("Creator.PluginStudio.PreviewFooter", "apiVersion {0} · 权限 {1} 项 · 打包写入根目录四件套",
            spec.ApiVersion, spec.Permissions.Count);

        foreach ((int mode, Button button) in _previewTabButtons)
        {
            button.Background = mode == _previewMode
                ? ThemeTokens.Brush("NekoAccentSoftBrush")
                : Brushes.Transparent;
        }
    }

    private string BuildPackagePreviewText(PluginManifestSpec spec)
    {
        string? dll = Value(_dllBox).Length > 0 ? Value(_dllBox) : (_projectDirectory is not null ? PluginManifestGenerator.FindMainDll(_projectDirectory) : null);
        bool dllOk = dll is not null && File.Exists(dll);
        string iconText = _iconPath is not null && File.Exists(_iconPath)
            ? _iconPath
            : L.T("Creator.PluginStudio.DefaultIconName", "自动生成的默认 icon.png");

        return $"""
            {L.T("Creator.PluginStudio.PackageTreeTitle", "导出 .nekoex 根目录将包含：")}

            ✓ info.yaml
                {L.T("Creator.PluginStudio.TreeManifest", "内容与上方 plugin.yaml 一致（{0}）", spec.Id)}
            {(dllOk ? "✓" : "⚠")} extension.dll
                {(dllOk ? dll : L.T("Creator.PluginStudio.TreeNoDll", "尚未找到编译 DLL：请选择 DLL 或先编译工程"))}
            ✓ icon.png
                {iconText}
            ✓ description.md
                {L.T("Creator.PluginStudio.TreeReadme", "由右侧详情预览生成（{0} 字符）", BuildDescriptionMarkdown(spec).Length)}

            {L.T("Creator.PluginStudio.TreeDepsHint", "若 DLL 同目录还有其他第三方依赖 DLL，会自动一并打入根目录（自动排除宿主共享程序集）。")}
            """;
    }

    private string BuildYaml() => PluginManifestGenerator.BuildYaml(CurrentSpec());
    private string BuildDescriptionMarkdown(PluginManifestSpec spec) =>
        PluginManifestGenerator.BuildDescriptionMarkdown(spec);

    private PluginManifestSpec CurrentSpec() => new()
    {
        Id = Value(_idBox),
        Name = Value(_nameBox),
        Version = Value(_versionBox),
        Author = Value(_authorBox),
        Description = Value(_descBox),
        ApiVersion = Value(_apiBox),
        Permissions = _permissionChecks.Where(pair => pair.Value.IsChecked == true).Select(pair => pair.Key).ToList(),
    };

    private void ApplySpec(PluginManifestSpec spec)
    {
        _suppressEvents = true;
        try
        {
            _idBox.Text = spec.Id;
            _nameBox.Text = spec.Name;
            _versionBox.Text = spec.Version;
            _apiBox.Text = string.IsNullOrWhiteSpace(spec.ApiVersion) ? PluginApi.VersionText : spec.ApiVersion;
            _authorBox.Text = spec.Author;
            _descBox.Text = spec.Description;
            foreach (var (zone, check) in _permissionChecks)
                check.IsChecked = spec.Permissions.Contains(zone, StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            _suppressEvents = false;
        }

        Refresh();
    }

    private string ValidationMessage(PluginValidationIssue issue)
    {
        string field = issue.Field switch
        {
            "id" => "id",
            "name" => L.T("Creator.Plugin.Name", "名称"),
            "version" => L.T("Creator.Modpack.Version", "版本号"),
            "apiVersion" => L.T("Creator.Plugin.ApiVersion", "API 版本"),
            "author" => L.T("Creator.Plugin.Author", "作者"),
            _ => L.T("Creator.Plugin.Desc", "简介"),
        };
        string detail = issue.Code switch
        {
            "IdRequired" => L.T("Creator.PluginStudio.Error.IdRequired", "不能为空"),
            "IdChars" => L.T("Creator.PluginStudio.Error.IdChars", "仅允许英文、数字、点(.)、下划线(_)和连字符(-)，且不能是 . 或 .."),
            "IdTooLong" => L.T("Creator.PluginStudio.Error.IdTooLong", "长度不能超过 64 字符"),
            "IdReserved" => L.T("Creator.PluginStudio.Error.IdReserved", "是系统保留名称（如 CON/NUL）"),
            "NameRequired" => L.T("Creator.PluginStudio.Error.NameRequired", "显示名称不能为空"),
            "VersionInvalid" => L.T("Creator.PluginStudio.Error.VersionInvalid", "需为 x.y.z 版本格式（可带 -beta / +build 后缀）"),
            "ApiVersionIncompatible" => L.T("Creator.PluginStudio.Error.ApiVersion", "需与当前宿主 API {0} 兼容（主版本一致且不高于宿主）", PluginApi.VersionText),
            "AuthorTooLong" => L.T("Creator.PluginStudio.Error.AuthorTooLong", "作者名过长（最多 80 字符）"),
            "DescriptionTooLong" => L.T("Creator.PluginStudio.Error.DescTooLong", "简介过长（最多 300 字符）"),
            _ => issue.Code,
        };
        return $"{field}：{detail}";
    }

    private bool HasProjectCsproj() =>
        _projectDirectory is not null && Directory.Exists(_projectDirectory)
        && Directory.EnumerateFiles(_projectDirectory, "*.csproj", SearchOption.TopDirectoryOnly).Any();

    private async Task CreateScaffoldAsync()
    {
        if (_busy) return;
        IStorageProvider? storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null) { Shell.Toast(L.T("Creator.Common.NoStorage", "文件对话框不可用")); return; }

        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = L.T("Creator.Plugin.Create.Title", "选择插件创建位置"),
            AllowMultiple = false,
        });
        if (folders.Count == 0) return;

        PluginManifestSpec spec = CurrentSpec();
        string extensionApiPath = ResolveExtensionApiPath();
        _busy = true;
        Refresh(preserveStatus: true);
        _statusLeft.Text = L.T("Creator.PluginStudio.CreatingScaffold", "正在写入 C# 工程骨架…");
        try
        {
            string parent = folders[0].Path.LocalPath;
            PluginScaffoldResult result = await Task.Run(() =>
                PluginManifestGenerator.CreateScaffold(parent, spec, _template, extensionApiPath));
            _projectDirectory = result.ProjectDirectory;
            TryAutoFillDllAndIcon();
            _buildLogBox.IsVisible = false;
            Refresh();
            _statusLeft.Text = L.T("Creator.PluginStudio.ScaffoldDone", "工程已生成：{0}（{1} 个文件），可直接编译 Release", result.ProjectDirectory, result.FileCount);
            _statusLeft.Foreground = ThemeTokens.Brush("NekoSuccessBrush");
            Shell.Toast(L.T("Creator.Plugin.Toast.Created", "插件骨架已创建：{0}", result.ProjectDirectory));
            AddHistoryEntry("scaffold");
        }
        catch (PluginGeneratorException error)
        {
            string message = LocalizeGeneratorError(error.Code);
            _statusLeft.Text = message;
            _statusLeft.Foreground = ThemeTokens.Brush("NekoDangerBrush");
            Shell.Toast(message);
        }
        catch (Exception error)
        {
            _statusLeft.Text = L.T("Creator.Plugin.Status.CreateFailed", "创建插件骨架失败：{0}", error.Message);
            _statusLeft.Foreground = ThemeTokens.Brush("NekoDangerBrush");
            Shell.Toast(_statusLeft.Text);
        }
        finally
        {
            _busy = false;
            Refresh(preserveStatus: true);
        }
    }

    private async Task PackageAsync(bool afterBuild)
    {
        if (_busy) return;
        IStorageProvider? storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null) { Shell.Toast(L.T("Creator.Common.NoStorage", "文件对话框不可用")); return; }

        _busy = true;
        Refresh(preserveStatus: true);
        var stopwatch = Stopwatch.StartNew();
        try
        {
            string projectDir = _projectDirectory ?? string.Empty;
            string dllPath = Value(_dllBox);

            if (afterBuild)
            {
                if (!HasProjectCsproj())
                {
                    Shell.Toast(L.T("Creator.PluginStudio.NeedProject", "请先生成或选择一个包含 .csproj 的工程目录"));
                    return;
                }

                _statusLeft.Text = L.T("Creator.PluginStudio.Building", "正在执行 dotnet build -c Release（最长 180 秒）…");
                _statusLeft.Foreground = ThemeTokens.Brush("NekoAccentBrush");
                (int exitCode, string output) = await RunDotnetBuildAsync(projectDir);
                if (exitCode != 0)
                {
                    string tail = LastLines(output, 16);
                    _buildLogBox.Text = tail;
                    _buildLogBox.IsVisible = true;
                    _statusLeft.Text = L.T("Creator.PluginStudio.BuildFailed", "编译失败（退出码 {0}），错误详情见下方日志", exitCode);
                    _statusLeft.Foreground = ThemeTokens.Brush("NekoDangerBrush");
                    Shell.Toast(L.T("Creator.PluginStudio.BuildFailedShort", "Release 编译失败，请查看日志"));
                    return;
                }

                dllPath = PluginManifestGenerator.FindMainDll(projectDir) ?? string.Empty;
                _dllBox.Text = dllPath;
                _buildLogBox.Text = LastLines(output, 6);
                _buildLogBox.IsVisible = _buildLogBox.Text.Length > 0;
            }

            if (string.IsNullOrWhiteSpace(dllPath) || !File.Exists(dllPath))
            {
                Shell.Toast(L.T("Creator.PluginStudio.PickDllFirst", "请先选择编译后的插件 DLL 文件"));
                await PickDllAsync();
                dllPath = Value(_dllBox);
                if (string.IsNullOrWhiteSpace(dllPath) || !File.Exists(dllPath)) return;
            }

            var spec = CurrentSpec();
            string description = BuildDescriptionMarkdown(spec);
            string? iconPath = _iconPath;
            string suggested = $"{Sanitize(spec.Id)}-{Sanitize(spec.Version)}.nekoex";
            IStorageFile? file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = L.T("Creator.Plugin.Package.Title", "打包插件"),
                SuggestedFileName = suggested,
                DefaultExtension = "nekoex",
                FileTypeChoices =
                [
                    new FilePickerFileType(L.T("Creator.Plugin.Package.FileType", "Mofumofu 插件包")) { Patterns = ["*.nekoex"] },
                ],
            });
            if (file is null) return;

            _statusLeft.Text = L.T("Creator.PluginStudio.Packaging", "正在写入 .nekoex…");
            _statusLeft.Foreground = ThemeTokens.Brush("NekoAccentBrush");
            string target = file.Path.LocalPath;
            PluginPackageResult result = await Task.Run(() =>
                PluginManifestGenerator.PackageNekoex(target, spec, description, dllPath, iconPath, _defaultIconBytes));

            _statusLeft.Text = L.T("Creator.Plugin.Status.Packaged",
                "已打包：{0}（{1} 个文件，{2}，{3} ms）", result.PackagePath, result.EntryCount, FormatSize(result.SizeBytes), stopwatch.ElapsedMilliseconds);
            _statusLeft.Foreground = ThemeTokens.Brush("NekoSuccessBrush");
            Shell.Toast(L.T("Creator.Plugin.Toast.Packaged", "插件已打包：{0}", result.PackagePath));
        }
        catch (PluginGeneratorException error)
        {
            string message = LocalizeGeneratorError(error.Code);
            _statusLeft.Text = message;
            _statusLeft.Foreground = ThemeTokens.Brush("NekoDangerBrush");
            Shell.Toast(message);
        }
        catch (Exception error)
        {
            _statusLeft.Text = L.T("Creator.Plugin.Status.PackageFailed", "打包插件失败：{0}", error.Message);
            _statusLeft.Foreground = ThemeTokens.Brush("NekoDangerBrush");
            Shell.Toast(_statusLeft.Text);
        }
        finally
        {
            _busy = false;
            Refresh(preserveStatus: true);
        }
    }

    private async Task PickProjectDirectoryAsync()
    {
        IStorageProvider? storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null) return;
        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = L.T("Creator.PluginStudio.PickProjectDir", "选择目录…"),
            AllowMultiple = false,
        });
        if (folders.Count == 0) return;
        _projectDirectory = folders[0].Path.LocalPath;
        TryAutoFillDllAndIcon();
        Refresh();
    }

    private async Task PickDllAsync()
    {
        IStorageProvider? storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null) return;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L.T("Creator.PluginStudio.PickDllTitle", "选择编译好的插件 DLL"),
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("动态链接库 (*.dll)") { Patterns = ["*.dll"] }],
        });
        if (files.Count == 0) return;
        _dllBox.Text = files[0].Path.LocalPath;
        string? folder = Path.GetDirectoryName(_dllBox.Text);
        if (_projectDirectory is null && folder is not null) _projectDirectory = folder;
        Refresh();
    }

    private async Task PickIconAsync()
    {
        IStorageProvider? storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null) return;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L.T("Creator.PluginStudio.PickIconTitle", "选择插件图标 PNG"),
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("PNG 图片 (*.png)") { Patterns = ["*.png"] }],
        });
        if (files.Count == 0) return;
        _iconPath = files[0].Path.LocalPath;
        UpdateIconPreview();
        Refresh();
    }

    private void TryAutoFillDllAndIcon()
    {
        if (_projectDirectory is null || !Directory.Exists(_projectDirectory)) return;
        if (string.IsNullOrWhiteSpace(Value(_dllBox)))
        {
            string? dll = PluginManifestGenerator.FindMainDll(_projectDirectory);
            if (dll is not null) _dllBox.Text = dll;
        }

        if (_iconPath is null)
        {
            string? icon = PluginManifestGenerator.FindIconPng(_projectDirectory);
            if (icon is not null)
            {
                _iconPath = icon;
                UpdateIconPreview();
            }
        }
    }

    private void UpdateIconPreview()
    {
        try
        {
            (_iconPreview.Source as IDisposable)?.Dispose();
            Bitmap bitmap;
            if (_iconPath is not null && File.Exists(_iconPath))
            {
                using var stream = File.OpenRead(_iconPath);
                bitmap = new Bitmap(stream);
                _iconPathText.Text = _iconPath;
            }
            else
            {
                bitmap = new Bitmap(new MemoryStream(_defaultIconBytes));
                _iconPathText.Text = L.T("Creator.PluginStudio.DefaultIconDesc", "默认渐变图标（打包时写入 icon.png）");
            }
            _iconPreview.Source = bitmap;
        }
        catch
        {
            _iconPathText.Text = L.T("Creator.PluginStudio.IconReadFailed", "图标无法读取，将使用默认图标");
        }
    }

    private async Task ImportYamlAsync()
    {
        IStorageProvider? storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null) { Shell.Toast(L.T("Creator.Common.NoStorage", "文件对话框不可用")); return; }
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L.T("Creator.PluginStudio.ImportTitle", "选择 plugin.yaml / info.yaml"),
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("YAML 清单 (*.yaml, *.yml)") { Patterns = ["*.yaml", "*.yml"] }],
        });
        if (files.Count == 0) return;
        try
        {
            using Stream stream = await files[0].OpenReadAsync();
            using var reader = new StreamReader(stream);
            string yaml = await reader.ReadToEndAsync();
            ApplySpec(PluginManifestGenerator.ParseYaml(yaml));

            string? dir = Path.GetDirectoryName(files[0].Path.LocalPath);
            if (dir is not null)
            {
                _projectDirectory = dir;
                TryAutoFillDllAndIcon();
            }
            Refresh();
            Shell.Toast(L.T("Creator.PluginStudio.ImportedToast", "已导入清单并回填字段与权限"));
        }
        catch (Exception error)
        {
            Shell.Toast(L.T("Creator.PluginStudio.ImportFailed", "导入清单失败：{0}", error.Message));
        }
    }

    private async Task SaveYamlAsync()
    {
        IStorageProvider? storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null) { Shell.Toast(L.T("Creator.Common.NoStorage", "文件对话框不可用")); return; }
        IStorageFile? file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = L.T("Creator.PluginStudio.SaveYamlTitle", "保存 plugin.yaml"),
            SuggestedFileName = "plugin.yaml",
            DefaultExtension = "yaml",
            FileTypeChoices = [new FilePickerFileType("YAML 清单") { Patterns = ["*.yaml", "*.yml"] }],
        });
        if (file is null) return;
        try
        {
            byte[] bytes = new UTF8Encoding(false).GetBytes(BuildYaml() + "\n");
            await using Stream stream = await file.OpenWriteAsync();
            stream.SetLength(0);
            await stream.WriteAsync(bytes);
            Shell.Toast(L.T("Creator.PluginStudio.SavedYamlToast", "已保存：{0}", file.Path.LocalPath));
        }
        catch (Exception error)
        {
            Shell.Toast(L.T("Creator.PluginStudio.Error.WriteFailed", "写入失败：{0}", error.Message));
        }
    }

    private async Task CopyCurrentPreviewAsync()
    {
        string label = _previewMode switch
        {
            0 => "plugin.yaml",
            1 => "description.md",
            _ => L.T("Creator.PluginStudio.PackageSummaryLabel", "包内容清单"),
        };
        await CopyTextAsync(_previewBlock.Text ?? string.Empty,
            L.T("Creator.PluginStudio.CopiedLabel", "已复制 {0}", label));
    }

    private async Task CopyTextAsync(string text, string successMessage)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) { Shell.Toast(L.T("Creator.GradientStudio.NoClipboard", "剪贴板不可用")); return; }
        await clipboard.SetTextAsync(text);
        Shell.Toast(successMessage);
    }

    private void AddHistoryEntry(string kind)
    {
        // 保留扩展点：轻量记录到启动器日志，不触碰 LocalSettings 持久化结构
        try { MofuCore.Log.LogWrite.AddLogAsync("INFO", $"插件清单工具操作：{kind}（id={Value(_idBox)}）"); } catch { }
    }

    private static async Task<(int ExitCode, string Output)> RunDotnetBuildAsync(string projectDirectory)
    {
        string? csproj = Directory.EnumerateFiles(projectDirectory, "*.csproj", SearchOption.TopDirectoryOnly).FirstOrDefault();
        if (csproj is null) return (-1, "目录内找不到 .csproj 文件");

        var startInfo = new ProcessStartInfo("dotnet", $"build \"{csproj}\" -c Release --nologo -v minimal")
        {
            WorkingDirectory = projectDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        startInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        startInfo.Environment["DOTNET_NOLOGO"] = "1";

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("无法启动 dotnet CLI");
        Task<string> stdOut = process.StandardOutput.ReadToEndAsync();
        Task<string> stdErr = process.StandardError.ReadToEndAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        try
        {
            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            return (-1, "dotnet build 超过 180 秒已终止");
        }

        string output = (await stdOut + "\n" + await stdErr).Trim();
        return (process.ExitCode, output);
    }

    private static string ResolveExtensionApiPath()
    {
        string location = typeof(PluginApi).Assembly.Location;
        if (location.Length > 0 && File.Exists(location)) return location;
        string fallback = Path.Combine(AppContext.BaseDirectory, "Mofumofu.ExtensionAPI.dll");
        return File.Exists(fallback) ? fallback : location;
    }

    private static string LocalizeGeneratorError(string code) => code switch
    {
        "TargetExists" => L.T("Creator.PluginStudio.Error.TargetExists", "目标插件目录已存在且非空。为避免覆盖已有文件，请换一个父目录或修改 id。"),
        "DllMissing" => L.T("Creator.PluginStudio.Error.DllMissing", "找不到插件 DLL，请先选择编译产物或先编译工程。"),
        "ParentMissing" => L.T("Creator.PluginStudio.Error.ParentMissing", "未选择有效的父目录。"),
        "TooManyDependencies" => L.T("Creator.PluginStudio.Error.TooManyDependencies", "依赖 DLL 数量过多，超过 .nekoex 条目上限。"),
        _ => L.T("Creator.PluginStudio.Error.Code", "操作失败：{0}", code),
    };

    private void UpdateResponsiveLayout(double width)
    {
        if (width <= 0) return;
        double left = width >= 1260 ? 304 : width >= 1100 ? 280 : 260;
        double right = width >= 1260 ? 364 : width >= 1100 ? 336 : 306;
        _mainGrid.ColumnDefinitions[0].Width = new GridLength(left, GridUnitType.Pixel);
        _mainGrid.ColumnDefinitions[2].Width = new GridLength(right, GridUnitType.Pixel);
    }

    private static void OpenInExplorer(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch (Exception error)
        {
            Shell.Toast(error.Message);
        }
    }

    private static string LastLines(string text, int maxLines)
    {
        string[] lines = (text ?? string.Empty).Replace("\r\n", "\n").Split('\n');
        string[] tail = lines.Skip(Math.Max(0, lines.Length - maxLines)).ToArray();
        return string.Join("\n", tail).Trim();
    }

    private static string Sanitize(string value)
    {
        string cleaned = string.Concat(value.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
        return string.IsNullOrWhiteSpace(cleaned) ? "plugin" : cleaned.Trim();
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.0} KB",
        _ => $"{bytes / 1024.0 / 1024.0:0.0} MB",
    };

    private static string Value(TextBox box) => (box.Text ?? string.Empty).Trim();

    private static TextBox MakeInput(string text, bool multiline = false, string? placeholder = null) => new()
    {
        Text = text,
        PlaceholderText = placeholder,
        FontSize = 12.5,
        Height = multiline ? 68 : 34,
        AcceptsReturn = multiline,
        TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
        HorizontalAlignment = HorizontalAlignment.Stretch,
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

    private static TextBlock SectionTitle(string text) => new()
    {
        Text = text,
        FontSize = 13,
        FontWeight = FontWeight.Bold,
        Foreground = ThemeTokens.Brush("NekoTextBrush"),
    };

    private static Button MakeGhostButton(string text) => new()
    {
        Content = text,
        Classes = { "ghost" },
        Height = 34,
        Padding = new Thickness(13, 0),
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

    private static Border WithPadding(Control child, double l, double t, double r, double b) => new()
    {
        Padding = new Thickness(l, t, r, b),
        Child = child,
    };

    private static Border MakeCard(string name, Control child) => new()
    {
        Name = name,
        Classes = { "card" },
        Padding = new Thickness(0),
        ClipToBounds = true,
        VerticalAlignment = VerticalAlignment.Stretch,
        Child = child,
    };
}
