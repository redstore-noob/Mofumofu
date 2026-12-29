using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MofuCore.Download.CurseForge;
using MofuCore.Download.Mcbbs;
using MofuCore.Download.Modrinth;
using MofuCore.Download.Prism;
using MofuCore.Log;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using NekoUI.Assists;
using NekoUI.Controls;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

/// <summary>
/// 整合包制作页：左侧按实例列出可打包内容（分组 / 三态勾选 / 搜索），
/// 右侧设置格式、元数据、图标与导出偏好，真实调用 Modrinth / Prism / CurseForge 打包器。
/// </summary>
internal sealed class ModpackStudioPage : UserControl
{
    private static readonly string[] GroupOrder =
    [
        ModrinthBundleMake.CategoryRoot,
        ModrinthBundleMake.CategoryConfig,
        ModrinthBundleMake.CategoryMods,
        ModrinthBundleMake.CategoryResourcePacks,
        ModrinthBundleMake.CategoryShaderPacks,
        ModrinthBundleMake.CategorySaves,
    ];

    private sealed class ContentEntry
    {
        public ContentEntry(ModpackContentItem item, bool defaultSelected)
        {
            Item = item;
            DefaultSelected = defaultSelected;
            Selected = defaultSelected;
        }

        public ModpackContentItem Item { get; }
        public bool DefaultSelected { get; }
        public bool Selected { get; set; }
        public string Category => Item.Category;
        public string RelativePath => Item.RelativePath;
        public string Name => Item.Name;
        public long SizeBytes => Item.SizeBytes;
        public bool IsDirectory => Item.IsDirectory;
    }

    private sealed record ExportOutcome(string Path, long SizeBytes, long ElapsedMs, int Entries, IReadOnlyList<string> Warnings);

    private readonly List<InstanceInfo> _instances = [];
    private readonly List<ContentEntry> _entries = [];

    private InstanceInfo? _instance;
    private string? _contentDirectory;
    private string _query = string.Empty;
    private int _format;
    private bool _preferModrinth = true;
    private bool _busy;
    private bool _suppressInstanceChange;
    private bool _suppressSearch;
    private string _iconPath = string.Empty;
    private ExportOutcome? _lastOutcome;
    private double _rightColumnWidth = 392;
    private ProgressBar? _progressBar;

    private readonly ComboBox _instanceCombo;
    private readonly Button _reloadButton;
    private readonly TextBox _searchBox;
    private readonly TextBlock _titleCount;
    private readonly StackPanel _treePanel = new();
    private readonly TextBlock _statusLeft;
    private readonly TextBlock _statusRight;
    private readonly WrapPanel _formatPanel = new() { Orientation = Orientation.Horizontal };
    private readonly RadioButton _formatModrinth;
    private readonly RadioButton _formatMultiMc;
    private readonly RadioButton _formatCurseForge;
    private readonly RadioButton _formatMcbbs;
    private readonly TextBox _nameBox;
    private readonly TextBox _versionBox;
    private readonly TextBox _authorBox;
    private readonly TextBox _linkBox;
    private readonly TextBox _descBox;
    private readonly Button _iconButton;
    private readonly Button _clearIconButton;
    private readonly TextBlock _iconName;
    private readonly CheckBox _preferCheck;
    private readonly TextBlock _noteText = new();
    private readonly StackPanel _exportHost = new();
    private readonly Grid _mainGrid = new();

    public ModpackStudioPage()
    {
        _instanceCombo = new ComboBox
        {
            Width = 280,
            Height = 36,
            FontSize = 13,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _instanceCombo.SelectionChanged += OnInstanceSelectionChanged;

        _reloadButton = new Button
        {
            Classes = { "ghost" },
            Height = 34,
            Padding = new Thickness(13, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Content = MakeIconText("IconRefresh", L.T("Creator.ModpackStudio.Reload", "重新读取内容")),
        };
        _reloadButton.Click += (_, _) => ReloadCurrent();

        _searchBox = new TextBox
        {
            PlaceholderText = L.T("Creator.ModpackStudio.SearchPlaceholder", "搜索名称或路径…"),
            Height = 34,
            FontSize = 12.5,
        };
        _searchBox.TextChanged += (_, _) =>
        {
            if (_suppressSearch) return;
            _query = _searchBox.Text ?? string.Empty;
            RefreshTree();
        };

        _titleCount = new TextBlock
        {
            FontSize = 13.5,
            FontWeight = FontWeight.Bold,
            Foreground = ThemeTokens.Brush("NekoAccentTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _statusLeft = new TextBlock
        {
            FontSize = 11.5,
            Foreground = ThemeTokens.Brush("NekoDimBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        _statusRight = new TextBlock
        {
            FontSize = 11.5,
            Foreground = ThemeTokens.Brush("NekoDimBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };

        _formatModrinth = MakeFormatRadio(L.T("Creator.ModpackStudio.Format.Modrinth", "Modrinth（.mrpack）"), 0, "ModpackStudioFormat");
        _formatMultiMc = MakeFormatRadio(L.T("Creator.ModpackStudio.Format.MultiMc", "MultiMC（.zip）"), 1, "ModpackStudioFormat");
        _formatCurseForge = MakeFormatRadio(L.T("Creator.ModpackStudio.Format.CurseForge", "CurseForge（.zip）"), 2, "ModpackStudioFormat");
        _formatMcbbs = MakeFormatRadio(L.T("Creator.ModpackStudio.Format.Mcbbs", "MCBBS（.zip）"), 3, "ModpackStudioFormat");
        _formatPanel.Children.Add(_formatModrinth);
        _formatPanel.Children.Add(_formatMultiMc);
        _formatPanel.Children.Add(_formatCurseForge);
        _formatPanel.Children.Add(_formatMcbbs);

        _nameBox = MakeField();
        _nameBox.TextChanged += (_, _) => UpdateOutputName();
        _versionBox = MakeField();
        _versionBox.Text = "1.0.0";
        _versionBox.TextChanged += (_, _) => UpdateOutputName();
        _authorBox = MakeField(placeholder: L.T("Creator.ModpackStudio.AuthorPlaceholder", "你的名字"));
        _linkBox = MakeField(placeholder: "https://…");
        _descBox = MakeField(multiline: true, placeholder: L.T("Creator.ModpackStudio.DescPlaceholder", "介绍一下你的整合包…"));

        _iconButton = new Button
        {
            Classes = { "ghost" },
            Content = L.T("Creator.ModpackStudio.IconPick", "选择图标…"),
            Height = 28,
            Padding = new Thickness(10, 0),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _iconButton.Click += async (_, _) => await PickIconAsync();
        _iconName = new TextBlock
        {
            FontSize = 11.5,
            Foreground = ThemeTokens.Brush("NekoDimBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 150,
            IsVisible = false,
        };
        _clearIconButton = MakeLinkButton(L.T("Creator.ModpackStudio.IconClear", "清除"), ClearIcon);
        _clearIconButton.IsVisible = false;

        _preferCheck = new CheckBox
        {
            Content = L.T("Creator.ModpackStudio.PreferModrinth", "优先通过 Modrinth 直链收录模组"),
            IsChecked = true,
            FontSize = 12.5,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
            Padding = new Thickness(0),
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        SelectionControlAssist.SetSize(_preferCheck, 18);
        _preferCheck.Tag = "prefer";
        ToolTip.SetTip(_preferCheck, L.T("Creator.ModpackStudio.PreferModrinth.Tip", "仅 Modrinth .mrpack 使用直链声明，其他格式会把模组直接打进压缩包"));
        _preferCheck.Click += (_, _) => _preferModrinth = _preferCheck.IsChecked == true;

        _noteText.FontSize = 11.5;
        _noteText.Foreground = ThemeTokens.Brush("NekoMutedBrush");
        _noteText.TextWrapping = TextWrapping.Wrap;
        _noteText.LineHeight = 18;

        Content = BuildLayout();
        LoadInstances();
    }

    // ---------------- 布局 ----------------

    private Control BuildLayout()
    {
        var toolbar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Margin = new Thickness(0, 12, 0, 12),
        };
        toolbar.Children.Add(ToolUi.BackButton());
        toolbar.Children.Add(_instanceCombo);
        toolbar.Children.Add(_reloadButton);

        _mainGrid.ColumnDefinitions = new ColumnDefinitions("*,392");
        _mainGrid.ColumnSpacing = 14;
        _mainGrid.Children.Add(BuildTreeCard());
        Control settingsCard = BuildSettingsCard();
        Grid.SetColumn(settingsCard, 1);
        _mainGrid.Children.Add(settingsCard);

        var statusBar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(0, 10, 0, 0),
        };
        statusBar.Children.Add(_statusLeft);
        _statusRight.Margin = new Thickness(10, 0, 0, 0);
        Grid.SetColumn(_statusRight, 1);
        statusBar.Children.Add(_statusRight);

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            Margin = new Thickness(2, 0, 10, 10),
        };
        root.Children.Add(toolbar);
        Grid.SetRow(_mainGrid, 1);
        root.Children.Add(_mainGrid);
        Grid.SetRow(statusBar, 2);
        root.Children.Add(statusBar);

        root.SizeChanged += (_, e) => UpdateResponsiveWidth(e.NewSize.Width);
        return root;
    }

    private Control BuildTreeCard()
    {
        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(16, 14, 16, 10),
        };

        var title = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        title.Children.Add(new TextBlock
        {
            Text = L.T("Creator.ModpackStudio.ContentTitle", "打包内容 · "),
            FontSize = 13.5,
            FontWeight = FontWeight.Bold,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        title.Children.Add(_titleCount);
        header.Children.Add(title);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
        };
        actions.Children.Add(MakeLinkButton(L.T("Creator.ModpackStudio.SelectAll", "全选"), () => SetAll(true)));
        actions.Children.Add(MakeLinkButton(L.T("Creator.ModpackStudio.SelectNone", "全不选"), () => SetAll(false)));
        actions.Children.Add(MakeLinkButton(L.T("Creator.ModpackStudio.ResetDefault", "恢复默认"), ResetDefaults));
        Grid.SetColumn(actions, 1);
        header.Children.Add(actions);

        var searchWrap = new Border { Padding = new Thickness(16, 0, 16, 10), Child = _searchBox };

        _treePanel.Margin = new Thickness(10, 0, 10, 12);
        var treeScroll = new ScrollViewer
        {
            Content = _treePanel,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };

        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*") };
        grid.Children.Add(header);
        Grid.SetRow(searchWrap, 1);
        grid.Children.Add(searchWrap);
        Grid.SetRow(treeScroll, 2);
        grid.Children.Add(treeScroll);

        return new Border
        {
            Classes = { "card" },
            Padding = new Thickness(0),
            ClipToBounds = true,
            Child = grid,
        };
    }

    private Control BuildSettingsCard()
    {
        var iconRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        iconRow.Children.Add(_iconButton);
        iconRow.Children.Add(_iconName);
        iconRow.Children.Add(_clearIconButton);

        var settings = new StackPanel { Spacing = 12, Margin = new Thickness(16, 16, 18, 18) };
        settings.Children.Add(Block(L.T("Creator.ModpackStudio.FormatLabel", "打包格式"), _formatPanel));
        settings.Children.Add(Block(L.T("Creator.ModpackStudio.NameLabel", "整合包名称"), _nameBox));

        var twoColumn = new Grid { ColumnDefinitions = new ColumnDefinitions("*,12,*") };
        twoColumn.Children.Add(Block(L.T("Creator.ModpackStudio.VersionLabel", "版本号"), _versionBox));
        Control authorBlock = Block(L.T("Creator.ModpackStudio.AuthorLabel", "作者"), _authorBox);
        Grid.SetColumn(authorBlock, 2);
        twoColumn.Children.Add(authorBlock);
        settings.Children.Add(twoColumn);

        settings.Children.Add(Block(L.T("Creator.ModpackStudio.LinkLabel", "更新链接（主页 / 发布页）"), _linkBox));
        settings.Children.Add(Block(L.T("Creator.ModpackStudio.DescLabel", "整合包描述"), _descBox));
        settings.Children.Add(Block(L.T("Creator.ModpackStudio.IconLabel", "图标（png）"), iconRow));
        settings.Children.Add(_preferCheck);
        settings.Children.Add(new Border
        {
            Classes = { "card-soft" },
            Padding = new Thickness(10, 12),
            Child = _noteText,
        });
        settings.Children.Add(_exportHost);

        var scroll = new ScrollViewer
        {
            Content = settings,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };

        return new Border
        {
            Classes = { "card" },
            Padding = new Thickness(0),
            ClipToBounds = true,
            Child = scroll,
        };
    }

    private void UpdateResponsiveWidth(double width)
    {
        double target = width >= 1180 ? 392 : width >= 980 ? 340 : 300;
        if (Math.Abs(target - _rightColumnWidth) < 0.5) return;
        _rightColumnWidth = target;
        if (_mainGrid.ColumnDefinitions.Count > 1)
        {
            _mainGrid.ColumnDefinitions[1].Width = new GridLength(target);
        }
    }

    // ---------------- 实例与内容 ----------------

    private void LoadInstances()
    {
        _instances.Clear();
        _instances.AddRange(ToolPages.RealInstances());

        // 实例页「导出整合包」/底栏切换会先把当前实例写入 LocalSettings.SelectedInstanceId；
        // 创作中心优先选中它，找不到（已删除/当前是隐藏的原版基础版本）再退回第一个实例。
        int preferred = 0;
        string selectedId = (LocalSettings.Current.SelectedInstanceId ?? string.Empty).Trim();
        if (selectedId.Length > 0)
        {
            int match = _instances.FindIndex(item =>
                string.Equals(item.Name, selectedId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(item.Id, selectedId, StringComparison.OrdinalIgnoreCase));
            if (match >= 0) preferred = match;
        }

        _suppressInstanceChange = true;
        _instanceCombo.ItemsSource = _instances.Select(instance => instance.Name).ToList();
        _instanceCombo.SelectedIndex = _instances.Count > 0 ? preferred : -1;
        _instanceCombo.PlaceholderText = _instances.Count > 0 ? string.Empty : L.T("Creator.Modpack.NoInstances", "本机还没有 Minecraft 实例。");
        _suppressInstanceChange = false;
        _instanceCombo.IsEnabled = _instances.Count > 0;

        if (_instances.Count > 0)
        {
            LoadInstance(preferred, keepMeta: false);
            return;
        }

        _instance = null;
        _contentDirectory = null;
        _entries.Clear();
        _query = string.Empty;
        _suppressSearch = true;
        _searchBox.Text = string.Empty;
        _suppressSearch = false;
        _lastOutcome = null;
        _reloadButton.IsEnabled = false;
        UpdateNote();
        RefreshTree();
        ApplyFormatChange();
        UpdateIconUi();
    }

    private void OnInstanceSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressInstanceChange || _busy) return;
        int index = _instanceCombo.SelectedIndex;
        if (index < 0 || index >= _instances.Count) return;
        LoadInstance(index, keepMeta: false);
    }

    private void LoadInstance(int index, bool keepMeta)
    {
        if (index < 0 || index >= _instances.Count) return;

        InstanceInfo instance = _instances[index];
        _instance = instance;
        _contentDirectory = ToolPages.FindInstanceContentDirectory(instance);
        _entries.Clear();
        if (_contentDirectory is not null)
        {
            foreach (ModpackContentItem item in ModrinthBundleMake.CollectContent(_contentDirectory))
            {
                bool defaultSelected = item.Category != ModrinthBundleMake.CategorySaves
                    && !item.RelativePath.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase);
                _entries.Add(new ContentEntry(item, defaultSelected));
            }
        }

        _query = string.Empty;
        _suppressSearch = true;
        _searchBox.Text = string.Empty;
        _suppressSearch = false;
        _lastOutcome = null;
        _reloadButton.IsEnabled = !_busy;

        if (!keepMeta)
        {
            _nameBox.Text = instance.Name;
        }

        UpdateNote();
        RefreshTree();
        ApplyFormatChange();
        UpdateIconUi();
    }

    private void ReloadCurrent()
    {
        if (_busy || _instance is null) return;
        int index = _instanceCombo.SelectedIndex;
        LoadInstance(index < 0 ? 0 : index, keepMeta: true);
        Toast(L.T("Creator.ModpackStudio.ReloadToast", "已重新读取 {0} 个内容条目", _entries.Count));
    }

    // ---------------- 内容树 ----------------

    private IEnumerable<ContentEntry> VisibleEntries()
    {
        string query = _query.Trim();
        if (query.Length == 0) return _entries;
        return _entries.Where(entry =>
            entry.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            entry.RelativePath.Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    private void RefreshTree()
    {
        _treePanel.Children.Clear();

        int selectedCount = _entries.Count(entry => entry.Selected);
        long selectedBytes = _entries.Where(entry => entry.Selected).Sum(entry => entry.SizeBytes);
        _titleCount.Text = L.T("Creator.ModpackStudio.SelectedSummary", "已选 {0} / {1} 项（{2}）", selectedCount, _entries.Count, FormatSize(selectedBytes));

        List<ContentEntry> visible = VisibleEntries().ToList();
        if (_entries.Count == 0)
        {
            string message = _instance is null
                ? L.T("Creator.Modpack.NoInstances", "本机还没有 Minecraft 实例。")
                : _contentDirectory is null
                    ? L.T("Creator.Modpack.Reason.NoInstanceDir", "本机没有对应的 .minecraft/versions 目录")
                    : L.T("Creator.ModpackStudio.Empty", "这个实例里没有可打包的内容");
            _treePanel.Children.Add(EmptyMessage(message));
        }
        else if (visible.Count == 0)
        {
            _treePanel.Children.Add(EmptyMessage(L.T("Creator.ModpackStudio.EmptySearch", "没有匹配的内容条目")));
        }
        else
        {
            IEnumerable<string> categories = GroupOrder
                .Concat(_entries.Select(entry => entry.Category).Where(category => !GroupOrder.Contains(category)).Distinct());
            foreach (string category in categories)
            {
                List<ContentEntry> groupAll = _entries.Where(entry => entry.Category == category).ToList();
                if (groupAll.Count == 0) continue;
                List<ContentEntry> groupVisible = visible.Where(entry => entry.Category == category).ToList();
                if (groupVisible.Count == 0) continue;
                _treePanel.Children.Add(BuildGroup(category, groupAll, groupVisible));
            }
        }

        if (!_busy) UpdateLoadedStatus();
    }

    private Control BuildGroup(string category, List<ContentEntry> groupAll, List<ContentEntry> groupVisible)
    {
        int selected = groupAll.Count(entry => entry.Selected);
        long selectedBytes = groupAll.Where(entry => entry.Selected).Sum(entry => entry.SizeBytes);
        bool? state = selected == 0 ? false : selected == groupAll.Count ? true : null;

        var rowGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto"),
        };

        CheckBox check = MakeTriCheck(state, () => SetGroup(category, selected != groupAll.Count), threeState: true);
        check.Tag = "group:" + category;
        rowGrid.Children.Add(check);

        var left = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 0, 0),
        };
        left.Children.Add(new TextBlock
        {
            Text = GroupDisplayName(category),
            FontSize = 13,
            FontWeight = FontWeight.Bold,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        left.Children.Add(new Border
        {
            Background = ThemeTokens.Brush("NekoAccentSoftBrush"),
            CornerRadius = UiShapes.Chip,
            Padding = new Thickness(8, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = L.T("Creator.ModpackStudio.GroupSelected", "已选 {0} / {1}", selected, groupAll.Count),
                FontSize = 11,
                Foreground = ThemeTokens.Brush("NekoAccentTextBrush"),
            },
        });
        Grid.SetColumn(left, 1);
        rowGrid.Children.Add(left);

        var meta = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
        };
        meta.Children.Add(new TextBlock
        {
            Text = FormatSize(selectedBytes),
            FontSize = 11.5,
            Foreground = ThemeTokens.Brush("NekoDimBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        meta.Children.Add(MakeLinkButton(L.T("Creator.ModpackStudio.SelectAll", "全选"), () => SetGroup(category, true)));
        meta.Children.Add(MakeLinkButton(L.T("Creator.ModpackStudio.SelectNone", "全不选"), () => SetGroup(category, false)));
        Grid.SetColumn(meta, 3);
        rowGrid.Children.Add(meta);

        var groupPanel = new StackPanel { Margin = new Thickness(0, 0, 0, 4) };
        var headerRow = new Border
        {
            Child = rowGrid,
            Padding = new Thickness(8, 9),
            CornerRadius = UiShapes.Button,
            Background = Brushes.Transparent,
        };
        AttachRowHover(headerRow);
        groupPanel.Children.Add(headerRow);

        foreach (ContentEntry entry in groupVisible)
        {
            groupPanel.Children.Add(BuildEntryRow(entry));
        }

        return groupPanel;
    }

    private Control BuildEntryRow(ContentEntry entry)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };

        CheckBox entryCheck = MakeTriCheck(entry.Selected, () =>
        {
            entry.Selected = !entry.Selected;
            RefreshTree();
        });
        entryCheck.Tag = "entry:" + entry.RelativePath;
        grid.Children.Add(entryCheck);

        var text = new StackPanel
        {
            Spacing = 1,
            Margin = new Thickness(10, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        text.Children.Add(new TextBlock
        {
            Text = entry.Name,
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        text.Children.Add(new TextBlock
        {
            Text = entry.RelativePath,
            FontSize = 11,
            Foreground = ThemeTokens.Brush("NekoDimBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var size = new TextBlock
        {
            Text = FormatSize(entry.SizeBytes),
            FontSize = 11.5,
            Foreground = ThemeTokens.Brush("NekoDimBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(size, 2);
        grid.Children.Add(size);

        var row = new Border
        {
            Child = grid,
            Padding = new Thickness(34, 7, 8, 7),
            CornerRadius = UiShapes.Button,
            Background = Brushes.Transparent,
        };
        AttachRowHover(row);
        return row;
    }

    private void SetAll(bool selected)
    {
        foreach (ContentEntry entry in _entries) entry.Selected = selected;
        RefreshTree();
    }

    private void SetGroup(string category, bool selected)
    {
        foreach (ContentEntry entry in _entries)
        {
            if (entry.Category == category) entry.Selected = selected;
        }

        RefreshTree();
    }

    private void ResetDefaults()
    {
        foreach (ContentEntry entry in _entries) entry.Selected = entry.DefaultSelected;
        RefreshTree();
        Toast(L.T("Creator.ModpackStudio.ResetToast", "已恢复默认勾选"));
    }

    // ---------------- 右侧设置与状态 ----------------

    private void ApplyFormatChange()
    {
        _preferCheck.IsEnabled = !_busy && _format == 0;
        RenderExportArea();
        UpdateOutputName();
    }

    private void UpdateNote()
    {
        InlineCollection inlines = _noteText.Inlines ??= new InlineCollection();
        inlines.Clear();
        inlines.Add(new Run
        {
            Text = L.T("Creator.ModpackStudio.Requirement.Label", "打包要求："),
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
        });

        string body;
        if (_instance is null)
        {
            body = L.T("Creator.ModpackStudio.Requirement.NoInstance", "请先选择一个 Minecraft 实例。");
        }
        else if (string.Equals(_instance.Loader, "Vanilla", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(_instance.Loader))
        {
            body = L.T("Creator.ModpackStudio.Requirement.Vanilla", "Minecraft {0}（原版），来源实例：{1}。", _instance.Version, _instance.Name);
        }
        else
        {
            string loaderVersion = ToolPages.ResolveLoaderVersion(_instance);
            body = string.IsNullOrWhiteSpace(loaderVersion)
                ? L.T("Creator.ModpackStudio.Requirement.NoLoaderVersion", "Minecraft {0} + {1}，来源实例：{2}。", _instance.Version, _instance.Loader, _instance.Name)
                : L.T("Creator.ModpackStudio.Requirement.Loader", "Minecraft {0} + {1} {2}，来源实例：{3}。", _instance.Version, _instance.Loader, loaderVersion, _instance.Name);
        }

        inlines.Add(new Run { Text = body });
    }

    private void UpdateOutputName()
    {
        if (_instance is null)
        {
            _statusRight.Text = string.Empty;
            return;
        }

        _statusRight.Text = L.T("Creator.ModpackStudio.OutputName", "输出：{0}", SuggestedFileName());
    }

    private void UpdateLoadedStatus()
    {
        if (_instance is null)
        {
            _statusLeft.Text = L.T("Creator.Modpack.NoInstances", "本机还没有 Minecraft 实例。");
            return;
        }

        if (_contentDirectory is null)
        {
            _statusLeft.Text = L.T("Creator.Modpack.Reason.NoInstanceDir", "本机没有对应的 .minecraft/versions 目录");
            return;
        }

        long totalBytes = _entries.Sum(entry => entry.SizeBytes);
        _statusLeft.Text = L.T("Creator.ModpackStudio.Loaded", "已读取 {0} 个内容条目（{1}）", _entries.Count, FormatSize(totalBytes));
    }

    private void SetBusyUi(bool busy)
    {
        _instanceCombo.IsEnabled = !busy && _instances.Count > 0;
        _reloadButton.IsEnabled = !busy && _instance is not null;
        _formatPanel.IsEnabled = !busy;
        _preferCheck.IsEnabled = !busy && _format == 0;
    }

    private void RenderExportArea()
    {
        _exportHost.Children.Clear();
        _progressBar = null;

        if (_busy)
        {
            var bar = new ProgressBar
            {
                Minimum = 0,
                Maximum = 100,
                Height = 6,
                Value = 0,
                Foreground = ThemeTokens.Brush("NekoAccentBrush"),
                Background = ThemeTokens.Brush("NekoAccentSoftBrush"),
            };
            _progressBar = bar;
            _exportHost.Children.Add(bar);
            _exportHost.Children.Add(new TextBlock
            {
                Text = L.T("Creator.ModpackStudio.Export.Running", "正在打包 {0}…", SuggestedFileName()),
                FontSize = 11.5,
                Foreground = ThemeTokens.Brush("NekoMutedBrush"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 0),
            });
            return;
        }

        Button exportButton = ToolUi.PrimaryButton(L.T("Creator.ModpackStudio.ExportButton", "开始打包并保存…"));
        exportButton.HorizontalAlignment = HorizontalAlignment.Left;
        exportButton.IsEnabled = _instance is not null;
        exportButton.Click += async (_, _) => await ExportAsync();
        _exportHost.Children.Add(exportButton);

        if (_lastOutcome is not { } outcome) return;

        var saved = new TextBlock
        {
            FontSize = 11.5,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0),
        };
        InlineCollection savedInlines = saved.Inlines ??= new InlineCollection();
        savedInlines.Add(new Run
        {
            Text = L.T("Creator.ModpackStudio.Result.Saved", "已保存："),
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
        });
        savedInlines.Add(new Run
        {
            Text = outcome.Path,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
        });
        _exportHost.Children.Add(saved);
        _exportHost.Children.Add(new TextBlock
        {
            Text = L.T("Creator.ModpackStudio.Result.Summary", "{0} · {1} ms · {2} 个条目", FormatSize(outcome.SizeBytes), outcome.ElapsedMs, outcome.Entries),
            FontSize = 11.5,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 3, 0, 0),
        });
        if (outcome.Warnings.Count > 0)
        {
            _exportHost.Children.Add(new TextBlock
            {
                Text = L.T("Creator.ModpackStudio.Result.Warnings", "提示（{0}）：{1}", outcome.Warnings.Count, string.Join("；", outcome.Warnings.Take(3))),
                FontSize = 11.5,
                Foreground = ThemeTokens.Brush("NekoWarningBrush"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0),
            });
        }
    }

    // ---------------- 图标选择 ----------------

    private async Task PickIconAsync()
    {
        if (_busy) return;
        IStorageProvider? storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null)
        {
            Toast(L.T("Creator.Common.NoStorage", "文件对话框不可用"));
            return;
        }

        try
        {
            IReadOnlyList<IStorageFile> picks = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = L.T("Creator.ModpackStudio.Icon.Title", "选择整合包图标"),
                AllowMultiple = false,
                FileTypeFilter = new FilePickerFileType[1]
                {
                    new FilePickerFileType(L.T("Creator.ModpackStudio.Icon.FileType", "PNG 图片"))
                    {
                        Patterns = new string[1] { "*.png" },
                        MimeTypes = new string[1] { "image/png" },
                    },
                },
            });
            if (picks.Count == 0) return;

            string path = picks[0].Path.LocalPath;
            if (!path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            {
                Toast(L.T("Creator.ModpackStudio.Toast.IconMustBePng", "图标必须是 PNG 文件"));
                return;
            }

            _iconPath = path;
            UpdateIconUi();
        }
        catch (Exception ex)
        {
            Toast(L.T("Creator.Common.OperationFailed", "操作失败：{0}", ex.Message));
        }
    }

    private void ClearIcon()
    {
        _iconPath = string.Empty;
        UpdateIconUi();
    }

    private void UpdateIconUi()
    {
        bool hasIcon = _iconPath.Length > 0;
        _iconName.Text = hasIcon ? Path.GetFileName(_iconPath) : string.Empty;
        _iconName.IsVisible = hasIcon;
        _clearIconButton.IsVisible = hasIcon;
        ToolTip.SetTip(_iconName, hasIcon ? _iconPath : null);
    }

    // ---------------- 导出 ----------------

    private async Task ExportAsync()
    {
        if (!TryValidateInput(out _, out _, out _)) return;

        IStorageProvider? storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null)
        {
            Toast(L.T("Creator.Common.NoStorage", "文件对话框不可用"));
            return;
        }

        string extension = FormatExtension(_format);
        string suggested = SuggestedFileName();
        string formatName = _format switch
        {
            1 => L.T("Creator.ModpackStudio.Export.FileType.MultiMc", "MultiMC / Prism 实例包"),
            2 => L.T("Creator.ModpackStudio.Export.FileType.CurseForge", "CurseForge 整合包"),
            3 => L.T("Creator.ModpackStudio.Export.FileType.Mcbbs", "MCBBS 整合包"),
            _ => L.T("Creator.ModpackStudio.Export.FileType.Modrinth", "Modrinth 整合包"),
        };

        IStorageFile? file;
        try
        {
            file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = L.T("Creator.ModpackStudio.Export.Title", "保存整合包"),
                SuggestedFileName = suggested,
                DefaultExtension = extension.TrimStart('.'),
                FileTypeChoices = new FilePickerFileType[1]
                {
                    new FilePickerFileType(formatName)
                    {
                        Patterns = new string[1] { "*" + extension },
                    },
                },
            });
        }
        catch (Exception ex)
        {
            Toast(L.T("Creator.Modpack.Status.Failed", "导出整合包失败：{0}", ex.Message));
            return;
        }

        if (file is null) return;
        await ExportToPathAsync(file.Path.LocalPath);
    }

    private bool TryValidateInput(out string name, out string version, out string link)
    {
        name = string.Empty;
        version = string.Empty;
        link = string.Empty;
        if (_busy || _instance is null) return false;
        if (_contentDirectory is null)
        {
            Toast(L.T("Creator.Modpack.Reason.NoInstanceDir", "本机没有对应的 .minecraft/versions 目录"));
            return false;
        }

        if (!_entries.Any(entry => entry.Selected))
        {
            Toast(L.T("Creator.ModpackStudio.Toast.NoSelection", "没有选中任何内容条目"));
            return false;
        }

        name = (_nameBox.Text ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            Toast(L.T("Creator.ModpackStudio.Toast.NameRequired", "请填写整合包名称"));
            _nameBox.Focus();
            return false;
        }

        version = string.IsNullOrWhiteSpace(_versionBox.Text) ? "1.0.0" : _versionBox.Text.Trim();
        link = (_linkBox.Text ?? string.Empty).Trim();
        if (link.Length > 0 &&
            !link.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !link.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            Toast(L.T("Creator.Solo.Status.BadUpdateLink", "更新链接必须以 http:// 或 https:// 开头"));
            _linkBox.Focus();
            return false;
        }

        if (_iconPath.Length > 0 && !File.Exists(_iconPath))
        {
            _iconPath = string.Empty;
            UpdateIconUi();
            Toast(L.T("Creator.ModpackStudio.Toast.IconMissing", "选择的图标文件不存在，请重新选择"));
            return false;
        }

        return true;
    }

    internal async Task<bool> ExportToPathAsync(string outputPath)
    {
        if (!TryValidateInput(out string name, out string version, out string link)) return false;
        if (_instance is null || _contentDirectory is null) return false;

        List<ContentEntry> selected = _entries.Where(entry => entry.Selected).ToList();
        string contentDirectory = _contentDirectory;
        var options = new ModpackExportOptions
        {
            PackName = name,
            PackVersion = version,
            Author = (_authorBox.Text ?? string.Empty).Trim(),
            UpdateLink = link,
            Description = (_descBox.Text ?? string.Empty).Trim(),
            MinecraftVersion = _instance.Version,
            LoaderName = _instance.Loader,
            LoaderVersion = ToolPages.ResolveLoaderVersion(_instance),
            IconPngPath = _iconPath,
            IncludedPaths = selected.Select(entry => entry.RelativePath).ToList(),
            ResolveModrinthLinks = _format == 0 && _preferModrinth,
            OnlyModrinthContent = false,
        };

        _busy = true;
        _lastOutcome = null;
        SetBusyUi(true);
        RenderExportArea();

        Stopwatch stopwatch = Stopwatch.StartNew();
        try
        {
            Progress<ModpackExportProgress> reporter = new(report => Dispatcher.UIThread.Post(() =>
            {
                if (!_busy) return;
                if (_progressBar is not null)
                {
                    _progressBar.Value = report.Total > 0
                        ? Math.Clamp((double)report.Current * 100.0 / report.Total, 0.0, 100.0)
                        : 0.0;
                }

                _statusLeft.Text = L.T("Creator.Modpack.Status.Progress", "{0}（{1}/{2}）", report.Phase, report.Current, report.Total);
            }));

            string written;
            List<string> warnings;
            switch (_format)
            {
                case 1:
                {
                    PrismExportResult result = await PrismBundleMake.ExportAsync(options, contentDirectory, outputPath, reporter);
                    written = result.OutputPath;
                    warnings = result.Warnings;
                    break;
                }
                case 2:
                {
                    CurseForgeExportResult result = await CurseForgeBundleMake.ExportAsync(options, contentDirectory, outputPath, reporter);
                    written = result.OutputPath;
                    warnings = result.Warnings;
                    break;
                }
                case 3:
                {
                    McbbsExportResult result = await McbbsBundleMake.ExportAsync(options, contentDirectory, outputPath, reporter);
                    written = result.OutputPath;
                    warnings = result.Warnings;
                    break;
                }
                default:
                {
                    ModpackExportResult result = await ModrinthBundleMake.ExportAsync(options, contentDirectory, outputPath, reporter);
                    written = result.OutputPath;
                    warnings = result.Warnings;
                    break;
                }
            }

            stopwatch.Stop();
            if (_progressBar is not null) _progressBar.Value = 100.0;

            long size = File.Exists(written) ? new FileInfo(written).Length : 0;
            _lastOutcome = new ExportOutcome(written, size, stopwatch.ElapsedMilliseconds, selected.Count, warnings);
            Toast(L.T("Creator.ModpackStudio.Toast.Done", "打包完成"));
            Log("INFO", $"创作中心导出整合包：{written}（{FormatSize(size)}，{stopwatch.ElapsedMilliseconds} ms，{selected.Count} 个条目）");
            if (warnings.Count > 0)
            {
                Log("WARN", $"创作中心导出整合包提示：{string.Join("；", warnings)}");
            }

            return true;
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            string message = L.T("Creator.Modpack.Status.Failed", "导出整合包失败：{0}", ex.Message);
            Toast(message);
            Log("ERROR", "创作中心导出整合包失败：" + ex.Message);
            return false;
        }
        finally
        {
            _busy = false;
            SetBusyUi(false);
            RenderExportArea();
            UpdateLoadedStatus();
        }
    }

    // ---------------- 控件与工具 ----------------

    private RadioButton MakeFormatRadio(string text, int index, string groupName)
    {
        var radio = new RadioButton
        {
            Content = text,
            GroupName = groupName,
            FontSize = 12.5,
            Margin = new Thickness(0, 0, 16, 6),
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
            VerticalContentAlignment = VerticalAlignment.Center,
            IsChecked = index == 0,
        };
        SelectionControlAssist.SetSize(radio, 16);
        radio.Click += (_, _) =>
        {
            if (_format == index) return;
            _format = index;
            _lastOutcome = null;
            ApplyFormatChange();
        };
        return radio;
    }

    private static CheckBox MakeTriCheck(bool? state, Action onClick, bool threeState = false)
    {
        var check = new CheckBox
        {
            IsThreeState = threeState,
            IsChecked = state,
            Padding = new Thickness(0),
            MinWidth = 0,
            MinHeight = 0,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        SelectionControlAssist.SetSize(check, 18);
        check.Click += (_, _) => onClick();
        return check;
    }

    private static TextBox MakeField(bool multiline = false, string? placeholder = null)
    {
        var box = new TextBox
        {
            FontSize = 12.5,
            PlaceholderText = placeholder ?? string.Empty,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        if (multiline)
        {
            box.AcceptsReturn = true;
            box.TextWrapping = TextWrapping.Wrap;
            box.MinHeight = 88;
            box.MaxHeight = 140;
            box.VerticalContentAlignment = VerticalAlignment.Top;
            box.Padding = new Thickness(10, 8);
        }
        else
        {
            box.Height = 34;
            box.VerticalContentAlignment = VerticalAlignment.Center;
        }

        return box;
    }

    private static StackPanel Block(string label, Control control) => new()
    {
        Spacing = 6,
        Children =
        {
            new TextBlock
            {
                Text = label,
                FontSize = 12,
                Foreground = ThemeTokens.Brush("NekoMutedBrush"),
                TextWrapping = TextWrapping.Wrap,
            },
            control,
        },
    };

    private static Button MakeLinkButton(string text, Action onClick)
    {
        var button = new Button
        {
            Content = text,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(6, 4),
            FontSize = 12,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        button.Click += (_, _) => onClick();
        button.PointerEntered += (_, _) => button.Foreground = ThemeTokens.Brush("NekoAccentTextBrush");
        button.PointerExited += (_, _) => button.Foreground = ThemeTokens.Brush("NekoTextBrush");
        return button;
    }

    private static Control MakeIconText(string icon, string text)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 7,
            VerticalAlignment = VerticalAlignment.Center,
        };
        panel.Children.Add(new IconParkIcon
        {
            Kind = icon,
            Width = 14,
            Height = 14,
            VerticalAlignment = VerticalAlignment.Center,
        });
        panel.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 13,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        return panel;
    }

    private static void AttachRowHover(Border row)
    {
        row.PointerEntered += (_, _) => row.Background = ThemeTokens.Brush("NekoFieldSoftBrush");
        row.PointerExited += (_, _) => row.Background = Brushes.Transparent;
    }

    private static TextBlock EmptyMessage(string text) => new()
    {
        Text = text,
        FontSize = 12,
        Foreground = ThemeTokens.Brush("NekoDimBrush"),
        HorizontalAlignment = HorizontalAlignment.Center,
        TextAlignment = TextAlignment.Center,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(12, 28, 12, 28),
    };

    private string SuggestedFileName()
    {
        string name = (_nameBox.Text ?? string.Empty).Trim();
        if (name.Length == 0) name = _instance?.Name ?? "modpack";
        string version = string.IsNullOrWhiteSpace(_versionBox.Text) ? "1.0.0" : _versionBox.Text.Trim();
        return Slug(name) + "-" + version + FormatExtension(_format);
    }

    private static string FormatExtension(int format) => format == 0 ? ".mrpack" : ".zip";

    private static string GroupDisplayName(string category) => category switch
    {
        ModrinthBundleMake.CategoryRoot => L.T("Creator.ModpackStudio.Group.root", "根文件"),
        ModrinthBundleMake.CategoryConfig => L.T("Creator.ModpackStudio.Group.config", "配置"),
        ModrinthBundleMake.CategoryMods => L.T("Creator.ModpackStudio.Group.mods", "模组"),
        ModrinthBundleMake.CategoryResourcePacks => L.T("Creator.ModpackStudio.Group.resourcepacks", "资源包"),
        ModrinthBundleMake.CategoryShaderPacks => L.T("Creator.ModpackStudio.Group.shaderpacks", "光影包"),
        ModrinthBundleMake.CategorySaves => L.T("Creator.ModpackStudio.Group.saves", "存档"),
        _ => category,
    };

    private static string Slug(string value)
    {
        StringBuilder builder = new(value.Length);
        foreach (char raw in value.ToLowerInvariant())
        {
            if (raw < '\u0080' && char.IsLetterOrDigit(raw))
            {
                builder.Append(raw);
            }
            else
            {
                builder.Append('-');
            }
        }

        string slug = builder.ToString().Trim('-');
        while (slug.Contains("--", StringComparison.Ordinal))
        {
            slug = slug.Replace("--", "-", StringComparison.Ordinal);
        }

        return slug.Length == 0 ? "modpack" : slug;
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.0} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024.0:0.0} MB",
        _ => $"{bytes / 1024.0 / 1024.0 / 1024.0:0.00} GB",
    };

    private static void Toast(string message) => Shell.Toast(message);

    private static void Log(string type, string message)
    {
        try
        {
            LogWrite.AddLogAsync(type, message);
        }
        catch
        {
        }
    }
}
