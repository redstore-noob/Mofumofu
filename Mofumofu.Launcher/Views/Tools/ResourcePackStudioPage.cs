using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using MofuCore.Config;
using MofuCore.Log;
using MofuCore.Tools;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Services;
using NekoUI.Assists;
using NekoUI.Controls;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

/// <summary>
/// 资源包工作台：左侧草稿与文件列表，中间画板 / 文本 / 物品库 / 原版解包 / 包设置五个工作页，
/// 右侧项目检查与快捷操作；底部状态栏显示统计与导出进度。所有改动自动存进多草稿槽。
/// </summary>
internal sealed partial class ResourcePackStudioPage : UserControl
{
    internal static readonly (string Version, int Format)[] PackFormats =
    [
        ("1.21.4", 46), ("1.21.1", 34), ("1.20.6", 32), ("1.20.4", 22), ("1.20.1", 15),
        ("1.19.4", 13), ("1.18.2", 9), ("1.16.5", 6), ("1.12.2", 3),
    ];

    private static readonly int[] ResolutionValues = [16, 32, 64, 128];

    private ResourcePackProject _project = new();
    private string _draftId = string.Empty;
    private IReadOnlyList<ResourcePackDraftInfo> _drafts = [];
    private bool _dirty;
    private bool _busy;
    private bool _suppressUi;
    private bool _initialized;
    private bool _deletePending;
    private string _selectedFilePath = string.Empty;
    private string _fileQuery = string.Empty;
    private bool _suppressFileSelection;
    private bool _suppressDraftSelection;
    private int _activeTab;
    private double _leftColumnWidth = 224;
    private double _rightColumnWidth = 296;

    private readonly DispatcherTimer _autoSaveTimer;
    private readonly DispatcherTimer _deleteConfirmTimer;

    private readonly Grid _mainGrid = new();
    private Border _inspectorCard = null!;
    private readonly Control[] _tabPanels = new Control[5];
    private readonly Button[] _tabButtons = new Button[5];

    // 工具栏
    private Button _importButton = null!;
    private Button _exportButton = null!;
    private ProgressBar _exportProgress = null!;
    private TextBlock _statusLeft = null!;
    private TextBlock _statusRight = null!;

    // 左侧草稿与文件
    private ComboBox _draftCombo = null!;
    private Button _newDraftButton = null!;
    private Button _saveDraftButton = null!;
    private Button _deleteDraftButton = null!;
    private TextBlock _fileCountChip = null!;
    private TextBox _fileSearchBox = null!;
    private ListBox _fileList = null!;
    private TextBlock _fileEmptyText = null!;
    private Button _newTextureButton = null!;
    private Button _deleteFileButton = null!;
    private List<ResourcePackFile> _visibleFiles = [];

    // 右侧检查
    private TextBlock _statFiles = null!;
    private TextBlock _statSize = null!;
    private TextBlock _statTextures = null!;
    private TextBlock _statModels = null!;
    private TextBlock _statOther = null!;
    private TextBlock _statFormat = null!;
    private StackPanel _warningPanel = null!;
    private TextBlock _lastExportText = null!;
    private Button _openDraftFolderButton = null!;
    private Button _importFolderButton = null!;

    // 包设置
    private TextBox _nameBox = null!;
    private TextBox _descBox = null!;
    private ComboBox _versionCombo = null!;
    private ComboBox _resolutionCombo = null!;
    private SelectableTextBlock _metaPreview = null!;
    private Image _iconImage = null!;
    private TextBlock _iconEmptyText = null!;
    private Border _iconPreviewHost = null!;

    internal Task InitializationTask { get; private set; } = Task.CompletedTask;

    private sealed class DraftOption(ResourcePackDraftInfo info)
    {
        public ResourcePackDraftInfo Info { get; } = info;

        public override string ToString()
        {
            string time = string.Empty;
            if (DateTimeOffset.TryParse(Info.SavedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset saved))
            {
                time = saved.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
            }

            return time.Length > 0 ? $"{Info.Name} · {time}" : Info.Name;
        }
    }

    public ResourcePackStudioPage()
    {
        _autoSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        _autoSaveTimer.Tick += OnAutoSaveTick;
        _deleteConfirmTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _deleteConfirmTimer.Tick += (_, _) => ResetDeleteConfirm();

        Content = BuildLayout();
        InitializationTask = InitializeAsync();
    }

    // ---------------- 布局 ----------------

    private Control BuildLayout()
    {
        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            Margin = new Thickness(2, 0, 10, 10),
        };

        Control toolbar = BuildToolbar();
        root.Children.Add(toolbar);

        _mainGrid.ColumnDefinitions = new ColumnDefinitions("224,*,296");
        _mainGrid.ColumnSpacing = 12;

        Control sidebar = BuildSidebarCard();
        Grid.SetColumn(sidebar, 0);
        _mainGrid.Children.Add(sidebar);

        Control workspace = BuildWorkspace();
        Grid.SetColumn(workspace, 1);
        _mainGrid.Children.Add(workspace);

        _inspectorCard = BuildInspectorCard();
        Grid.SetColumn(_inspectorCard, 2);
        _mainGrid.Children.Add(_inspectorCard);

        Grid.SetRow(_mainGrid, 1);
        root.Children.Add(_mainGrid);

        Control statusBar = BuildStatusBar();
        Grid.SetRow(statusBar, 2);
        root.Children.Add(statusBar);

        root.SizeChanged += (_, e) => UpdateResponsiveLayout(e.NewSize.Width);
        return root;
    }

    private Control BuildToolbar()
    {
        var left = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center,
        };
        left.Children.Add(ToolUi.BackButton());

        var titleStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(new TextBlock
        {
            Text = L.T("Creator.ResourcePackStudio.Title", "资源包编辑器"),
            FontSize = 16,
            FontWeight = FontWeight.Bold,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
        });
        titleStack.Children.Add(new TextBlock
        {
            Text = L.T("Creator.ResourcePackStudio.Subtitle", "绘制贴图、解包原版资源并打包成 .zip"),
            FontSize = 11.5,
            Foreground = ThemeTokens.Brush("NekoDimBrush"),
        });
        left.Children.Add(titleStack);

        _importButton = new Button
        {
            Classes = { "ghost" },
            Height = 34,
            Padding = new Thickness(12, 0),
            Content = MakeIconText("IconFluentDownload", L.T("Creator.ResourcePackStudio.Import", "导入 .zip")),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _importButton.Click += async (_, _) => await ImportPickAsync();

        _exportButton = new Button
        {
            Classes = { "primary" },
            Height = 34,
            Padding = new Thickness(14, 0),
            Content = MakeIconText("IconFluentBox", L.T("Creator.ResourcePackStudio.Export", "打包导出 .zip")),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _exportButton.Click += async (_, _) => await ExportPickAsync();

        var right = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        right.Children.Add(_importButton);
        right.Children.Add(_exportButton);

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            Margin = new Thickness(0, 12, 0, 12),
        };
        grid.Children.Add(left);
        Grid.SetColumn(right, 2);
        grid.Children.Add(right);
        return grid;
    }

    private Control BuildSidebarCard()
    {
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*,Auto") };

        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(14, 12, 14, 8),
        };
        header.Children.Add(new TextBlock
        {
            Text = L.T("Creator.ResourcePackStudio.Sidebar.Title", "草稿与文件"),
            FontSize = 13,
            FontWeight = FontWeight.Bold,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        _fileCountChip = new TextBlock
        {
            Text = L.T("Creator.ResourcePackStudio.FileCount", "{0} 个文件", 0),
            FontSize = 11,
            Foreground = ThemeTokens.Brush("NekoAccentBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(_fileCountChip, 1);
        header.Children.Add(_fileCountChip);
        grid.Children.Add(header);

        var draftPanel = new StackPanel { Spacing = 6, Margin = new Thickness(12, 0, 12, 8) };
        _draftCombo = new ComboBox
        {
            Height = 32,
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        _draftCombo.SelectionChanged += async (_, _) => await OnDraftSelectionChangedAsync();
        draftPanel.Children.Add(_draftCombo);

        _newDraftButton = MakeSmallButton(L.T("Creator.ResourcePackStudio.Draft.New", "新建"), async () => await CreateNewDraftAsync());
        _saveDraftButton = MakeSmallButton(L.T("Creator.ResourcePackStudio.Draft.Save", "保存"), async () => await SaveCurrentDraftAsync(true));
        _deleteDraftButton = MakeSmallButton(L.T("Creator.ResourcePackStudio.Draft.Delete", "删除"), async () => await OnDeleteDraftClickedAsync());
        var draftActions = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*"), ColumnSpacing = 4 };
        draftActions.Children.Add(_newDraftButton);
        Grid.SetColumn(_saveDraftButton, 1);
        draftActions.Children.Add(_saveDraftButton);
        Grid.SetColumn(_deleteDraftButton, 2);
        draftActions.Children.Add(_deleteDraftButton);
        draftPanel.Children.Add(draftActions);
        Grid.SetRow(draftPanel, 1);
        grid.Children.Add(draftPanel);

        _fileSearchBox = new TextBox
        {
            Height = 32,
            FontSize = 12,
            PlaceholderText = L.T("Creator.ResourcePackStudio.Sidebar.Search", "搜索文件路径…"),
            Margin = new Thickness(12, 0, 12, 8),
        };
        _fileSearchBox.TextChanged += (_, _) =>
        {
            _fileQuery = _fileSearchBox.Text ?? string.Empty;
            RefreshFileList();
        };
        Grid.SetRow(_fileSearchBox, 2);
        grid.Children.Add(_fileSearchBox);

        _fileList = MakeListBox();
        _fileList.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<ResourcePackFile>(
            (file, _) => file is null ? new Control() : BuildFileRow(file), supportsRecycling: true);
        _fileList.SelectionChanged += (_, _) => OnFileSelectionChanged();

        _fileEmptyText = new TextBlock
        {
            Text = L.T("Creator.ResourcePackStudio.Sidebar.Empty", "资源包还没有文件"),
            FontSize = 12,
            Foreground = ThemeTokens.Brush("NekoDimBrush"),
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(18, 20, 18, 20),
            IsHitTestVisible = false,
        };

        var listHost = new Grid();
        listHost.Children.Add(_fileList);
        listHost.Children.Add(_fileEmptyText);
        Grid.SetRow(listHost, 3);
        grid.Children.Add(listHost);

        _newTextureButton = MakeSmallButton(L.T("Creator.ResourcePackStudio.File.NewTexture", "新建贴图"), StartNewTexture);
        _deleteFileButton = MakeSmallButton(L.T("Creator.ResourcePackStudio.File.Delete", "删除文件"), DeleteSelectedFile);
        _deleteFileButton.IsEnabled = false;
        var footer = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            ColumnSpacing = 4,
            Margin = new Thickness(12, 8, 12, 12),
        };
        footer.Children.Add(_newTextureButton);
        Grid.SetColumn(_deleteFileButton, 1);
        footer.Children.Add(_deleteFileButton);
        Grid.SetRow(footer, 4);
        grid.Children.Add(footer);

        return new Border
        {
            Classes = { "card" },
            Padding = new Thickness(0),
            ClipToBounds = true,
            Child = grid,
        };
    }

    private Control BuildWorkspace()
    {
        _tabPanels[0] = BuildCanvasTab();
        _tabPanels[1] = BuildTextTab();
        _tabPanels[2] = BuildItemsTab();
        _tabPanels[3] = BuildUnpackTab();
        _tabPanels[4] = BuildSettingsTab();

        var tabStrip = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            Margin = new Thickness(12, 10, 12, 6),
        };
        string[] tabKeys = ["Canvas", "Text", "Items", "Unpack", "Settings"];
        string[] tabFallbacks = ["画板", "文本", "物品库", "原版解包", "包设置"];
        for (int index = 0; index < tabFallbacks.Length; index++)
        {
            int captured = index;
            var button = new Button
            {
                Classes = { "pill" },
                Height = 28,
                Padding = new Thickness(12, 0),
                FontSize = 12,
                Content = L.T("Creator.ResourcePackStudio.Tab." + tabKeys[index], tabFallbacks[index]),
            };
            button.Click += (_, _) => SelectTab(captured);
            _tabButtons[index] = button;
            tabStrip.Children.Add(button);
        }

        var contentHost = new Grid();
        for (int index = 0; index < _tabPanels.Length; index++)
        {
            Control panel = _tabPanels[index];
            panel.IsVisible = index == 0;
            contentHost.Children.Add(panel);
        }

        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        grid.Children.Add(tabStrip);
        Grid.SetRow(contentHost, 1);
        grid.Children.Add(contentHost);

        SelectTab(0);
        return new Border
        {
            Classes = { "card" },
            Padding = new Thickness(0),
            ClipToBounds = true,
            Child = grid,
        };
    }

    private Border BuildInspectorCard()
    {
        var panel = new StackPanel { Spacing = 10, Margin = new Thickness(14, 14, 14, 14) };
        panel.Children.Add(new TextBlock
        {
            Text = L.T("Creator.ResourcePackStudio.Inspector.Title", "项目检查"),
            FontSize = 13,
            FontWeight = FontWeight.Bold,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
        });

        var stats = new StackPanel { Spacing = 6 };
        stats.Children.Add(MakeStatRow(L.T("Creator.ResourcePackStudio.Inspector.Files", "文件数"), out _statFiles));
        stats.Children.Add(MakeStatRow(L.T("Creator.ResourcePackStudio.Inspector.Size", "总体积"), out _statSize));
        stats.Children.Add(MakeStatRow(L.T("Creator.ResourcePackStudio.Inspector.Textures", "贴图"), out _statTextures));
        stats.Children.Add(MakeStatRow(L.T("Creator.ResourcePackStudio.Inspector.Models", "模型"), out _statModels));
        stats.Children.Add(MakeStatRow(L.T("Creator.ResourcePackStudio.Inspector.Other", "文本 / 其他"), out _statOther));
        stats.Children.Add(MakeStatRow("pack_format", out _statFormat));
        panel.Children.Add(new Border
        {
            Classes = { "card-soft" },
            Padding = new Thickness(10, 10),
            Child = stats,
        });

        panel.Children.Add(new TextBlock
        {
            Text = L.T("Creator.ResourcePackStudio.Inspector.Warnings", "检查结果"),
            FontSize = 12,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
        });
        _warningPanel = new StackPanel { Spacing = 6 };
        panel.Children.Add(_warningPanel);

        _lastExportText = new TextBlock
        {
            FontSize = 11.5,
            Foreground = ThemeTokens.Brush("NekoDimBrush"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17,
            IsVisible = false,
        };
        panel.Children.Add(_lastExportText);

        _openDraftFolderButton = new Button
        {
            Classes = { "ghost", "small" },
            Height = 30,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Content = MakeIconText("IconFolder", L.T("Creator.ResourcePackStudio.OpenDraftFolder", "打开草稿目录")),
        };
        _openDraftFolderButton.Click += (_, _) => OpenFolder(ResourcePackMake.DraftsDirectory);
        panel.Children.Add(_openDraftFolderButton);

        _importFolderButton = new Button
        {
            Classes = { "ghost", "small" },
            Height = 30,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Content = MakeIconText("IconFluentFolder", L.T("Creator.ResourcePackStudio.ImportFolder", "导入文件夹…")),
        };
        _importFolderButton.Click += async (_, _) => await ImportFolderPickAsync();
        panel.Children.Add(_importFolderButton);

        panel.Children.Add(new TextBlock
        {
            Text = L.T("Creator.ResourcePackStudio.Inspector.Hint", "把导出的 .zip 放进 .minecraft/resourcepacks，在游戏「资源包」里启用即可。"),
            FontSize = 11,
            Foreground = ThemeTokens.Brush("NekoDimBrush"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17,
        });

        var scroll = new ScrollViewer
        {
            Content = panel,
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

    private Control BuildStatusBar()
    {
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
            Margin = new Thickness(10, 0, 0, 0),
        };
        _exportProgress = new ProgressBar
        {
            Width = 120,
            Height = 4,
            Minimum = 0,
            Maximum = 100,
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false,
        };

        var right = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center,
        };
        right.Children.Add(_exportProgress);
        right.Children.Add(_statusRight);

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(0, 4, 2, 0),
        };
        grid.Children.Add(_statusLeft);
        Grid.SetColumn(right, 1);
        grid.Children.Add(right);
        return grid;
    }

    private void UpdateResponsiveLayout(double width)
    {
        double left = width >= 1180 ? 236 : width >= 980 ? 210 : width >= 860 ? 200 : 188;
        double right = width >= 1180 ? 304 : width >= 980 ? 280 : width >= 860 ? 248 : 0;
        if (Math.Abs(left - _leftColumnWidth) < 0.5 && Math.Abs(right - _rightColumnWidth) < 0.5)
        {
            return;
        }

        _leftColumnWidth = left;
        _rightColumnWidth = right;
        _mainGrid.ColumnDefinitions[0].Width = new GridLength(left);
        _mainGrid.ColumnDefinitions[2].Width = new GridLength(right);
        _inspectorCard.IsVisible = right > 0;
    }

    private static StackPanel MakeStatRow(string label, out TextBlock value)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        grid.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 12,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        value = new TextBlock
        {
            Text = "0",
            FontSize = 12,
            FontFamily = ThemeTokens.MonoFont,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(value, 1);
        grid.Children.Add(value);
        var holder = new StackPanel();
        holder.Children.Add(grid);
        return holder;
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

    private static Control MakeIconText(string icon, string text, double iconSize = 14, double fontSize = 12.5)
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
            Width = iconSize,
            Height = iconSize,
            VerticalAlignment = VerticalAlignment.Center,
        });
        panel.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = fontSize,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        return panel;
    }

    private static Button MakeSmallButton(string text, Action onClick)
    {
        var button = new Button
        {
            Content = text,
            Classes = { "ghost", "small" },
            Height = 28,
            Padding = new Thickness(8, 0),
            FontSize = 11.5,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
        };
        button.Click += (_, _) => onClick();
        return button;
    }

    private static ListBox MakeListBox()
    {
        var list = new ListBox
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(6, 0, 6, 6),
        };
        var style = new Style(x => x.OfType<ListBoxItem>());
        style.Setters.Add(new Setter(ContentControl.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        list.Styles.Add(style);
        return list;
    }

    private Control BuildFileRow(ResourcePackFile file)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 8,
            Margin = new Thickness(2, 1),
        };
        grid.Children.Add(new IconParkIcon
        {
            Kind = FileIconKey(file),
            Width = 14,
            Height = 14,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var stack = new StackPanel { Spacing = 1 };
        stack.Children.Add(new TextBlock
        {
            Text = Path.GetFileName(file.Path),
            FontSize = 12.5,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        string directory = Path.GetDirectoryName(file.Path)?.Replace('\\', '/') ?? string.Empty;
        if (directory.Length > 0)
        {
            stack.Children.Add(new TextBlock
            {
                Text = directory,
                FontSize = 10.5,
                Foreground = ThemeTokens.Brush("NekoDimBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }

        Grid.SetColumn(stack, 1);
        grid.Children.Add(stack);
        return grid;
    }

    private static string FileIconKey(ResourcePackFile file)
    {
        if (file.Path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
        {
            return "IconFluentImage";
        }

        if (file.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
            file.Path.EndsWith(".mcmeta", StringComparison.OrdinalIgnoreCase))
        {
            return "IconFluentDocument";
        }

        return string.Equals(file.Kind, "text", StringComparison.OrdinalIgnoreCase)
            ? "IconFluentDocument"
            : "IconFluentBox";
    }

    // ---------------- 初始化与草稿 ----------------

    private async Task InitializeAsync()
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;
        try
        {
            ResourcePackProject? loaded = null;
            _drafts = await ResourcePackMake.ListDraftSlotsAsync();
            if (_drafts.Count > 0)
            {
                foreach (ResourcePackDraftInfo info in _drafts)
                {
                    try
                    {
                        ResourcePackDraft draft = await ResourcePackMake.LoadDraftSlotAsync(info.Id);
                        if (draft.Found)
                        {
                            loaded = ResourcePackMake.ProjectFromDraft(draft);
                            _draftId = info.Id;
                            break;
                        }
                    }
                    catch (Exception)
                    {
                        // 损坏的草稿槽跳过，尝试下一个
                    }
                }
            }

            if (loaded is null)
            {
                try
                {
                    ResourcePackDraft legacy = await ResourcePackMake.LoadDraftAsync();
                    if (legacy.Found && legacy.Files.Count > 0)
                    {
                        loaded = ResourcePackMake.ProjectFromDraft(legacy);
                        loaded.DraftId = string.Empty;
                    }
                }
                catch (Exception)
                {
                }
            }

            if (loaded is null)
            {
                loaded = CreateBlankProject(ResourcePackMake.DefaultPackName);
            }

            _project = loaded;
            SyncProjectMetaFromPack();
            if (ResourcePackMake.GetFile(_project, ResourcePackMake.PackMetaName) is null)
            {
                WritePackMetaToProject();
            }

            if (_draftId.Length == 0 || !_drafts.Any(item => item.Id == _draftId))
            {
                _draftId = await ResourcePackMake.SaveDraftSlotAsync(_project, null);
            }
            else
            {
                await ResourcePackMake.SaveDraftSlotAsync(_project, _draftId);
            }

            await ReloadDraftListAsync(_draftId);
            LoadProjectIntoUi();
            ResetEditorState();
            RefreshFileList();
            RefreshInspector();
            UpdateBusyUi();
            SetStatus(L.T("Creator.ResourcePackStudio.Status.Ready", "已就绪：选择左侧草稿，或直接在画板 / 物品库里开始编辑。"));
            _ = LoadVersionJarsAsync();
        }
        catch (Exception ex)
        {
            _project ??= CreateBlankProject(ResourcePackMake.DefaultPackName);
            LoadProjectIntoUi();
            RefreshFileList();
            RefreshInspector();
            SetStatus(L.T("Creator.ResourcePackStudio.Status.InitFailed", "初始化资源包工作台失败：{0}", ex.Message));
            Shell.Toast(L.T("Creator.ResourcePackStudio.Toast.InitFailed", "初始化资源包工作台失败：{0}", ex.Message));
        }
    }

    private ResourcePackProject CreateBlankProject(string name)
    {
        ResourcePackProject project = ResourcePackMake.CreateDraft(name);
        project.PackFormat = 34;
        project.Resolution = 16;
        project.Description = name;
        WritePackMetaToProject(project);
        Color accent = ThemeTokens.Color("NekoAccentBrush");
        uint rgb = ((uint)accent.R << 16) | ((uint)accent.G << 8) | accent.B;
        ResourcePackMake.GenerateIcon(project, 128, rgb);
        return project;
    }

    private void SyncProjectMetaFromPack()
    {
        if (ResourcePackMake.TryReadPackMeta(_project, out int format, out string description, out int? minimum))
        {
            _project.PackFormat = format > 0 ? format : 34;
            _project.Description = description;
            _project.MinimumFormat = minimum ?? 0;
        }
    }

    private void WritePackMetaToProject() => WritePackMetaToProject(_project);

    private static void WritePackMetaToProject(ResourcePackProject project)
    {
        int? minimum = project.MinimumFormat > 0 && project.MinimumFormat != project.PackFormat
            ? project.MinimumFormat
            : null;
        // 不要把空描述直接替换成名称：文本编辑器里对象形式的 description 读不回字符串，
        // 交给 WritePackMeta 在合并既有 pack.mcmeta 时决定保留原值还是使用名称兜底。
        ResourcePackMake.WritePackMeta(project, project.PackFormat, project.Description, minimum);
    }

    private async Task ReloadDraftListAsync(string? selectId)
    {
        _drafts = await ResourcePackMake.ListDraftSlotsAsync();
        List<DraftOption> options = _drafts.Select(item => new DraftOption(item)).ToList();
        _suppressDraftSelection = true;
        _draftCombo.ItemsSource = options;
        int index = options.FindIndex(option => option.Info.Id == (selectId ?? _draftId));
        _draftCombo.SelectedIndex = index >= 0 ? index : options.Count > 0 ? 0 : -1;
        _suppressDraftSelection = false;
        UpdateDraftButtons();
    }

    private void UpdateDraftButtons()
    {
        if (_draftCombo is null)
        {
            return;
        }

        _draftCombo.IsEnabled = !_busy && _drafts.Count > 0;
        _newDraftButton.IsEnabled = !_busy;
        _saveDraftButton.IsEnabled = !_busy;
        _deleteDraftButton.IsEnabled = !_busy && _draftId.Length > 0;
    }

    private async Task OnDraftSelectionChangedAsync()
    {
        if (_suppressDraftSelection || _busy || !_initialized)
        {
            return;
        }

        int index = _draftCombo.SelectedIndex;
        if (index < 0 || index >= _drafts.Count)
        {
            return;
        }

        string targetId = _drafts[index].Id;
        if (string.Equals(targetId, _draftId, StringComparison.Ordinal))
        {
            return;
        }

        if (_textDirty && _textFilePath.Length > 0)
        {
            _suppressDraftSelection = true;
            _draftCombo.SelectedIndex = FindDraftIndex(_draftId);
            _suppressDraftSelection = false;
            string pendingTargetId = targetId;
            ShowTextUnsavedDialog(() => SelectDraftAfterUnsavedPrompt(pendingTargetId));
            return;
        }

        _busy = true;
        UpdateBusyUi();
        try
        {
            if (_dirty)
            {
                await SaveCurrentDraftCoreAsync();
            }

            ResourcePackDraft draft = await ResourcePackMake.LoadDraftSlotAsync(targetId);
            if (!draft.Found)
            {
                Shell.Toast(L.T("Creator.ResourcePackStudio.Toast.DraftMissing", "草稿已不存在：{0}", targetId));
                await ReloadDraftListAsync(_draftId);
                return;
            }

            _project = ResourcePackMake.ProjectFromDraft(draft);
            _draftId = targetId;
            int selectedDraftIndex = FindDraftIndex(targetId);
            if (selectedDraftIndex >= 0)
            {
                _suppressDraftSelection = true;
                _draftCombo.SelectedIndex = selectedDraftIndex;
                _suppressDraftSelection = false;
            }
            SyncProjectMetaFromPack();
            if (ResourcePackMake.GetFile(_project, ResourcePackMake.PackMetaName) is null)
            {
                WritePackMetaToProject();
            }

            LoadProjectIntoUi();
            ResetEditorState();
            RefreshFileList();
            RefreshInspector();
            _dirty = false;
            SetStatus(L.T("Creator.ResourcePackStudio.Status.DraftSwitched", "已切换到草稿：{0}（{1} 个文件）", _project.Name, _project.FileCount));
            UpdateStatusRight();
        }
        catch (Exception ex)
        {
            await ReloadDraftListAsync(_draftId);
            SetStatus(L.T("Creator.ResourcePackStudio.Status.DraftSwitchFailed", "切换草稿失败：{0}", ex.Message));
            Shell.Toast(L.T("Creator.ResourcePackStudio.Toast.DraftSwitchFailed", "切换草稿失败：{0}", ex.Message));
        }
        finally
        {
            _busy = false;
            UpdateBusyUi();
        }
    }

    private int FindDraftIndex(string id)
    {
        for (int i = 0; i < _drafts.Count; i++)
        {
            if (string.Equals(_drafts[i].Id, id, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private void SelectDraftAfterUnsavedPrompt(string targetId)
    {
        int index = FindDraftIndex(targetId);
        if (index < 0)
        {
            return;
        }

        _suppressDraftSelection = true;
        _draftCombo.SelectedIndex = index;
        _suppressDraftSelection = false;
        _ = OnDraftSelectionChangedAsync();
    }

    private async Task SaveCurrentDraftAsync(bool explicitSave)
    {
        if (_busy)
        {
            return;
        }

        _autoSaveTimer.Stop();
        if (!FlushPendingTextEdits())
        {
            return;
        }

        try
        {
            if (explicitSave)
            {
                _busy = true;
                UpdateBusyUi();
            }

            await SaveCurrentDraftCoreAsync();
            if (explicitSave)
            {
                Shell.Toast(L.T("Creator.ResourcePackStudio.Toast.Saved", "已保存草稿：{0}", _project.Name));
            }
        }
        catch (Exception ex)
        {
            SetStatus(L.T("Creator.ResourcePackStudio.Status.SaveFailed", "保存草稿失败：{0}", ex.Message));
            if (explicitSave)
            {
                Shell.Toast(L.T("Creator.ResourcePackStudio.Toast.SaveFailed", "保存草稿失败：{0}", ex.Message));
            }
        }
        finally
        {
            if (explicitSave)
            {
                _busy = false;
                UpdateBusyUi();
            }
        }
    }

    private async Task SaveCurrentDraftCoreAsync()
    {
        if (string.IsNullOrWhiteSpace(_project.Name))
        {
            _project.Name = ResourcePackMake.DefaultPackName;
            _suppressUi = true;
            _nameBox.Text = _project.Name;
            _suppressUi = false;
        }

        string targetId = _draftId.Length > 0 ? _draftId : ResourcePackMake.NewDraftId();
        string id = await ResourcePackMake.SaveDraftSlotAsync(_project, targetId);
        _draftId = id;
        _project.DraftId = id;
        _dirty = false;
        await ReloadDraftListAsync(id);
        RefreshInspector();
        SetStatus(L.T("Creator.ResourcePackStudio.Status.AutoSaved", "已自动保存草稿（{0} 个文件）", _project.FileCount));
        UpdateStatusRight();
    }

    private async void OnAutoSaveTick(object? sender, EventArgs e)
    {
        _autoSaveTimer.Stop();
        await RunAutoSaveNowAsync();
    }

    internal bool IsAutoSavePending => _autoSaveTimer.IsEnabled;

    /// <summary>执行自动保存计时器本应执行的落盘流程，供无头测试确定性驱动。</summary>
    internal async Task RunAutoSaveNowAsync()
    {
        if (!_dirty || _busy || !_initialized)
        {
            return;
        }

        if (!FlushPendingTextEdits())
        {
            return;
        }

        try
        {
            await SaveCurrentDraftCoreAsync();
        }
        catch (Exception ex)
        {
            SetStatus(L.T("Creator.ResourcePackStudio.Status.SaveFailed", "保存草稿失败：{0}", ex.Message));
        }
    }

    private async Task CreateNewDraftAsync()
    {
        if (_busy)
        {
            return;
        }

        if (_textDirty && _textFilePath.Length > 0)
        {
            ShowTextUnsavedDialog(() => _ = CreateNewDraftAsync());
            return;
        }

        _busy = true;
        UpdateBusyUi();
        try
        {
            if (_dirty)
            {
                await SaveCurrentDraftCoreAsync();
            }

            string baseName = L.T("Creator.ResourcePackStudio.NewDraftName", "新资源包");
            string name = baseName;
            int counter = 2;
            while (_drafts.Any(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                name = baseName + " " + counter;
                counter++;
            }

            ResourcePackProject project = CreateBlankProject(name);
            project.DraftId = string.Empty;
            string id = await ResourcePackMake.SaveDraftSlotAsync(project, null);
            _project = project;
            _draftId = id;
            _dirty = false;
            await ReloadDraftListAsync(id);
            LoadProjectIntoUi();
            ResetEditorState();
            RefreshFileList();
            RefreshInspector();
            SelectTab(4);
            SetStatus(L.T("Creator.ResourcePackStudio.Status.DraftCreated", "已新建草稿：{0}", name));
            Shell.Toast(L.T("Creator.ResourcePackStudio.Toast.DraftCreated", "已新建资源包草稿：{0}", name));
        }
        catch (Exception ex)
        {
            SetStatus(L.T("Creator.ResourcePackStudio.Status.DraftCreateFailed", "新建草稿失败：{0}", ex.Message));
            Shell.Toast(L.T("Creator.ResourcePackStudio.Toast.DraftCreateFailed", "新建草稿失败：{0}", ex.Message));
        }
        finally
        {
            _busy = false;
            UpdateBusyUi();
        }
    }

    private async Task OnDeleteDraftClickedAsync()
    {
        if (_busy || _draftId.Length == 0)
        {
            return;
        }

        if (!_deletePending)
        {
            _deletePending = true;
            _deleteDraftButton.Content = L.T("Creator.ResourcePackStudio.Draft.DeleteConfirm", "再点一次删除");
            _deleteConfirmTimer.Stop();
            _deleteConfirmTimer.Start();
            return;
        }

        ResetDeleteConfirm();
        if (_textDirty && _textFilePath.Length > 0)
        {
            ShowTextUnsavedDialog(() => _ = DeleteCurrentDraftCoreAsync(), offerSave: false);
            return;
        }

        await DeleteCurrentDraftCoreAsync();
    }

    private async Task DeleteCurrentDraftCoreAsync()
    {
        _busy = true;
        UpdateBusyUi();
        _autoSaveTimer.Stop();
        try
        {
            string removedName = _project.Name;
            await ResourcePackMake.DeleteDraftSlotAsync(_draftId);
            _draftId = string.Empty;
            _dirty = false;
            _drafts = await ResourcePackMake.ListDraftSlotsAsync();
            if (_drafts.Count > 0)
            {
                ResourcePackDraft draft = await ResourcePackMake.LoadDraftSlotAsync(_drafts[0].Id);
                _project = ResourcePackMake.ProjectFromDraft(draft);
                _draftId = _drafts[0].Id;
                SyncProjectMetaFromPack();
            }
            else
            {
                _project = CreateBlankProject(ResourcePackMake.DefaultPackName);
                _draftId = await ResourcePackMake.SaveDraftSlotAsync(_project, null);
            }

            await ReloadDraftListAsync(_draftId);
            LoadProjectIntoUi();
            ResetEditorState();
            RefreshFileList();
            RefreshInspector();
            SetStatus(L.T("Creator.ResourcePackStudio.Status.DraftDeleted", "已删除草稿：{0}", removedName));
            Shell.Toast(L.T("Creator.ResourcePackStudio.Toast.DraftDeleted", "已删除草稿：{0}", removedName));
        }
        catch (Exception ex)
        {
            SetStatus(L.T("Creator.ResourcePackStudio.Status.DraftDeleteFailed", "删除草稿失败：{0}", ex.Message));
            Shell.Toast(L.T("Creator.ResourcePackStudio.Toast.DraftDeleteFailed", "删除草稿失败：{0}", ex.Message));
        }
        finally
        {
            _busy = false;
            UpdateBusyUi();
        }
    }

    private void ResetDeleteConfirm()
    {
        _deleteConfirmTimer.Stop();
        if (!_deletePending && _deleteDraftButton is not null)
        {
            return;
        }

        _deletePending = false;
        if (_deleteDraftButton is not null)
        {
            _deleteDraftButton.Content = L.T("Creator.ResourcePackStudio.Draft.Delete", "删除");
        }
    }

    private void LoadProjectIntoUi()
    {
        _suppressUi = true;
        try
        {
            _nameBox.Text = _project.Name;
            _descBox.Text = _project.Description;
            LoadVersionChoices(_project.PackFormat);
            int resolutionIndex = Array.IndexOf(ResolutionValues, _project.Resolution);
            _resolutionCombo.SelectedIndex = resolutionIndex >= 0 ? resolutionIndex : 0;
        }
        finally
        {
            _suppressUi = false;
        }
    }

    // ---------------- 文件列表与编辑器 ----------------

    private void RefreshFileList(string? selectPath = null)
    {
        if (selectPath is not null)
        {
            _selectedFilePath = selectPath;
        }

        string query = _fileQuery.Trim();
        IEnumerable<ResourcePackFile> source = _project.Files;
        if (query.Length > 0)
        {
            source = source.Where(file => file.Path.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        _visibleFiles = source
            .OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();

        _suppressFileSelection = true;
        _fileList.ItemsSource = _visibleFiles;
        int selectedIndex = _visibleFiles.FindIndex(file =>
            string.Equals(file.Path, _selectedFilePath, StringComparison.OrdinalIgnoreCase));
        _fileList.SelectedIndex = selectedIndex;
        _suppressFileSelection = false;

        _fileCountChip.Text = L.T("Creator.ResourcePackStudio.FileCount", "{0} 个文件", _project.Files.Count);
        _fileEmptyText.IsVisible = _visibleFiles.Count == 0;
        _fileEmptyText.Text = _project.Files.Count == 0
            ? L.T("Creator.ResourcePackStudio.Sidebar.Empty", "资源包还没有文件")
            : L.T("Creator.ResourcePackStudio.Sidebar.EmptySearch", "没有匹配的文件");
        if (selectedIndex < 0)
        {
            _selectedFilePath = string.Empty;
        }

        _deleteFileButton.IsEnabled = _selectedFilePath.Length > 0 && !_busy;
    }

    private void OnFileSelectionChanged()
    {
        if (_suppressFileSelection)
        {
            return;
        }

        if (_fileList.SelectedItem is not ResourcePackFile file)
        {
            _selectedFilePath = string.Empty;
            _deleteFileButton.IsEnabled = false;
            return;
        }

        if (_textDirty && _textFilePath.Length > 0)
        {
            string pendingPath = file.Path;
            int previousIndex = _visibleFiles.FindIndex(item =>
                string.Equals(item.Path, _textFilePath, StringComparison.OrdinalIgnoreCase));
            _suppressFileSelection = true;
            _fileList.SelectedIndex = previousIndex;
            _suppressFileSelection = false;
            ShowTextUnsavedDialog(() => SelectFileAfterUnsavedPrompt(pendingPath));
            return;
        }

        SelectFileFromList(file);
    }

    private void SelectFileFromList(ResourcePackFile file)
    {
        _selectedFilePath = file.Path;
        _deleteFileButton.IsEnabled = !_busy;
        OpenFileInEditor(file);
    }

    private void SelectFileAfterUnsavedPrompt(string path)
    {
        int index = _visibleFiles.FindIndex(item => string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            return;
        }

        _suppressFileSelection = true;
        _fileList.SelectedIndex = index;
        _suppressFileSelection = false;
        SelectFileFromList(_visibleFiles[index]);
    }

    private void OpenFileInEditor(ResourcePackFile file)
    {
        if (file.Path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
        {
            ClearTextEditor();
            try
            {
                byte[] bytes = ResourcePackMake.ReadFileBytes(_project, file.Path);
                ResourcePackImage image = ResourcePackPng.Decode(bytes);
                _pixelCanvas.SetImage(image);
                _canvasPathBox.Text = file.Path;
                UpdateCanvasInfo();
                SetStatus(L.T("Creator.ResourcePackStudio.Status.TextureOpened", "已打开贴图：{0}（{1} × {2}）", file.Path, image.Width, image.Height));
            }
            catch (Exception ex)
            {
                SetStatus(L.T("Creator.ResourcePackStudio.Status.TextureOpenFailed", "无法打开贴图 {0}：{1}", file.Path, ex.Message));
            }

            return;
        }

        if (string.Equals(file.Kind, "text", StringComparison.OrdinalIgnoreCase) ||
            (string.IsNullOrWhiteSpace(file.PngBase64) && string.IsNullOrWhiteSpace(file.Base64)))
        {
            LoadTextFile(file);
            return;
        }

        LoadBinaryInfo(file);
    }

    private void DeleteSelectedFile()
    {
        if (_busy || _selectedFilePath.Length == 0)
        {
            return;
        }

        string path = _selectedFilePath;
        if (_textDirty && _textFilePath.Length > 0 &&
            string.Equals(_textFilePath, path, StringComparison.OrdinalIgnoreCase))
        {
            ShowTextUnsavedDialog(() => DeleteSelectedFileCore(path), offerSave: false);
            return;
        }

        DeleteSelectedFileCore(path);
    }

    private void DeleteSelectedFileCore(string path)
    {
        if (!ResourcePackMake.RemoveFile(_project, path))
        {
            return;
        }

        if (string.Equals(_canvasPathBox.Text?.Trim(), path, StringComparison.OrdinalIgnoreCase))
        {
            _canvasPathBox.Text = string.Empty;
        }

        if (string.Equals(_textFilePath, path, StringComparison.OrdinalIgnoreCase))
        {
            ClearTextEditor();
        }

        _selectedFilePath = string.Empty;
        RefreshFileList();
        RefreshInspector();
        RefreshIconPreview();
        MarkDirty();
        SetStatus(L.T("Creator.ResourcePackStudio.Status.FileDeleted", "已删除文件：{0}", path));
    }

    private void ResetEditorState()
    {
        _suppressFileSelection = true;
        _fileList.SelectedIndex = -1;
        _suppressFileSelection = false;
        _selectedFilePath = string.Empty;
        int size = ResolutionSize(_project.Resolution);
        _pixelCanvas.NewImage(size, size);
        _canvasPathBox.Text = string.Empty;
        UpdateCanvasInfo();
        ClearTextEditor();
        RefreshIconPreview();
        UpdateCanvasSizeButtons();
    }

    private void MarkDirty()
    {
        _dirty = true;
        UpdateStatusRight();
        if (!_busy && _initialized)
        {
            _autoSaveTimer.Stop();
            _autoSaveTimer.Start();
        }
    }

    private void UpdateBusyUi()
    {
        if (_importButton is null)
        {
            return;
        }

        _importButton.IsEnabled = !_busy;
        _exportButton.IsEnabled = !_busy;
        _importFolderButton.IsEnabled = !_busy;
        _openDraftFolderButton.IsEnabled = !_busy;
        _newTextureButton.IsEnabled = !_busy;
        _deleteFileButton.IsEnabled = !_busy && _selectedFilePath.Length > 0;
        _canvasSaveButton.IsEnabled = !_busy;
        _textSaveButton.IsEnabled = !_busy && _textFilePath.Length > 0;
        _draftCombo.IsEnabled = !_busy && _drafts.Count > 0;
        _newDraftButton.IsEnabled = !_busy;
        _saveDraftButton.IsEnabled = !_busy;
        _deleteDraftButton.IsEnabled = !_busy && _draftId.Length > 0;
        _jarCombo.IsEnabled = !_busy && _versionJars.Count > 0;
        _unpackJarCombo.IsEnabled = !_busy && _versionJars.Count > 0;
        _jarPickButton.IsEnabled = !_busy;
        _unpackJarPickButton.IsEnabled = !_busy;
        _jarRefreshButton.IsEnabled = !_busy;
        UpdateItemActionState();
        UpdateUnpackActionState();
        if (_versionCombo is not null)
        {
            _versionCombo.IsEnabled = !_busy;
            _resolutionCombo.IsEnabled = !_busy;
            _nameBox.IsEnabled = !_busy;
            _descBox.IsEnabled = !_busy;
        }
    }

    private void SetStatus(string message)
    {
        if (_statusLeft is not null)
        {
            _statusLeft.Text = message;
        }
    }

    private void UpdateStatusRight()
    {
        if (_statusRight is null)
        {
            return;
        }

        ResourcePackStats stats = ResourcePackMake.Inspect(_project);
        string state = _dirty
            ? L.T("Creator.ResourcePackStudio.Status.Unsaved", "有未保存改动")
            : L.T("Creator.ResourcePackStudio.Status.Saved", "草稿已保存");
        _statusRight.Text = L.T("Creator.ResourcePackStudio.Status.Summary", "{0} 个文件 · {1} · {2}", stats.FileCount, FormatSize(stats.TotalBytes), state);
    }

    private void RefreshInspector()
    {
        ResourcePackStats stats = ResourcePackMake.Inspect(_project);
        _statFiles.Text = stats.FileCount.ToString(CultureInfo.InvariantCulture);
        _statSize.Text = FormatSize(stats.TotalBytes);
        _statTextures.Text = stats.TextureCount.ToString(CultureInfo.InvariantCulture);
        _statModels.Text = stats.ModelCount.ToString(CultureInfo.InvariantCulture);
        _statOther.Text = (stats.TextCount + stats.BinaryCount).ToString(CultureInfo.InvariantCulture);
        _statFormat.Text = _project.PackFormat.ToString(CultureInfo.InvariantCulture);

        _warningPanel.Children.Clear();
        List<(string Text, string ColorKey)> notes = [];
        if (!stats.HasPackMeta)
        {
            notes.Add((L.T("Creator.ResourcePackStudio.Warning.NoMeta", "缺少 pack.mcmeta，导出时会自动补上"), "NekoWarningBrush"));
        }

        if (!stats.HasIcon)
        {
            notes.Add((L.T("Creator.ResourcePackStudio.Warning.NoIcon", "还没有 pack.png 图标，可在「包设置」里生成"), "NekoWarningBrush"));
        }

        if (stats.TextureCount == 0)
        {
            notes.Add((L.T("Creator.ResourcePackStudio.Warning.NoTexture", "还没有贴图，可在画板绘制或从物品库提取"), "NekoMutedBrush"));
        }

        if (string.IsNullOrWhiteSpace(_project.Description))
        {
            notes.Add((L.T("Creator.ResourcePackStudio.Warning.NoDescription", "pack.mcmeta 的描述为空"), "NekoMutedBrush"));
        }

        if (stats.FileCount >= ResourcePackMake.MaximumFiles)
        {
            notes.Add((L.T("Creator.ResourcePackStudio.Warning.FileLimit", "文件数已达上限（{0}），无法继续添加", ResourcePackMake.MaximumFiles), "NekoDangerBrush"));
        }
        else if (stats.FileCount > ResourcePackMake.MaximumFiles * 9 / 10)
        {
            notes.Add((L.T("Creator.ResourcePackStudio.Warning.FileNearLimit", "文件数接近上限（{0} / {1}）", stats.FileCount, ResourcePackMake.MaximumFiles), "NekoWarningBrush"));
        }

        if (stats.TotalBytes > ResourcePackMake.MaximumTotalBytes * 9 / 10)
        {
            notes.Add((L.T("Creator.ResourcePackStudio.Warning.SizeNearLimit", "总体积接近上限（{0} / {1}）", FormatSize(stats.TotalBytes), FormatSize(ResourcePackMake.MaximumTotalBytes)), "NekoWarningBrush"));
        }

        if (notes.Count == 0)
        {
            notes.Add((L.T("Creator.ResourcePackStudio.Warning.Ok", "检查通过，可以导出"), "NekoSuccessBrush"));
        }

        foreach ((string text, string colorKey) in notes)
        {
            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*"),
                ColumnSpacing = 7,
            };
            row.Children.Add(new Border
            {
                Width = 6,
                Height = 6,
                CornerRadius = new CornerRadius(3),
                Background = ThemeTokens.Brush(colorKey),
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(1, 6, 0, 0),
            });
            var label = new TextBlock
            {
                Text = text,
                FontSize = 11.5,
                Foreground = ThemeTokens.Brush("NekoMutedBrush"),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 17,
            };
            Grid.SetColumn(label, 1);
            row.Children.Add(label);
            _warningPanel.Children.Add(row);
        }

        UpdateStatusRight();
        UpdateItemActionState();
        UpdateUnpackActionState();
    }

    private void SelectTab(int index)
    {
        int clamped = Math.Clamp(index, 0, _tabPanels.Length - 1);
        _activeTab = clamped;
        for (int i = 0; i < _tabPanels.Length; i++)
        {
            if (_tabPanels[i] is not null)
            {
                _tabPanels[i].IsVisible = i == clamped;
            }

            if (_tabButtons[i] is not null)
            {
                _tabButtons[i].Classes.Set("active", i == clamped);
            }
        }

        if (clamped is 2 or 3)
        {
            _ = EnsureActiveCatalogAsync();
        }
    }

    // ---------------- 导入与导出 ----------------

    private async Task ImportPickAsync()
    {
        if (_busy)
        {
            return;
        }

        TopLevel? topLevel = TopLevel.GetTopLevel(this);
        IStorageProvider? storage = topLevel?.StorageProvider;
        if (storage is null)
        {
            Shell.Toast(L.T("Creator.Common.NoStorage", "文件对话框不可用"));
            return;
        }

        IReadOnlyList<IStorageFile> picks = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L.T("Creator.ResourcePackStudio.Import.Title", "选择资源包 .zip"),
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType(L.T("Creator.ResourcePack.Export.FileType", "Minecraft 资源包"))
                {
                    Patterns = ["*.zip"],
                },
            ],
        });

        if (picks.Count == 0)
        {
            return;
        }

        await ImportPathAsync(picks[0].Path.LocalPath);
    }

    private async Task ImportFolderPickAsync()
    {
        if (_busy)
        {
            return;
        }

        TopLevel? topLevel = TopLevel.GetTopLevel(this);
        IStorageProvider? storage = topLevel?.StorageProvider;
        if (storage is null)
        {
            Shell.Toast(L.T("Creator.Common.NoStorage", "文件对话框不可用"));
            return;
        }

        IReadOnlyList<IStorageFolder> picks = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = L.T("Creator.ResourcePackStudio.Import.FolderTitle", "选择资源包文件夹"),
            AllowMultiple = false,
        });

        if (picks.Count == 0)
        {
            return;
        }

        await ImportPathAsync(picks[0].Path.LocalPath);
    }

    internal async Task<bool> ImportPathAsync(string path)
    {
        if (_busy)
        {
            return false;
        }

        if (_textDirty && _textFilePath.Length > 0)
        {
            ShowTextUnsavedDialog(() => _ = ImportPathAsync(path));
            return false;
        }

        _busy = true;
        UpdateBusyUi();
        try
        {
            SetStatus(L.T("Creator.ResourcePackStudio.Status.Importing", "正在导入资源包…"));
            Stopwatch stopwatch = Stopwatch.StartNew();
            ResourcePackProject imported = await ResourcePackMake.ImportAsync(path);
            stopwatch.Stop();
            imported.DraftId = string.Empty;
            imported.PackFormat = 34;
            imported.MinimumFormat = 0;
            imported.Resolution = 16;
            imported.Description = string.Empty;
            if (!ResourcePackMake.TryReadPackMeta(imported, out int format, out string description, out int? minimum))
            {
                imported.Description = imported.Name;
                WritePackMetaToProject(imported);
            }
            else
            {
                imported.PackFormat = format > 0 ? format : 34;
                imported.Description = description;
                imported.MinimumFormat = minimum ?? 0;
            }

            _project = imported;
            _draftId = await ResourcePackMake.SaveDraftSlotAsync(_project, null);
            _dirty = false;
            await ReloadDraftListAsync(_draftId);
            LoadProjectIntoUi();
            ResetEditorState();
            RefreshFileList();
            RefreshInspector();
            SetStatus(L.T("Creator.ResourcePackStudio.Status.Imported", "已导入资源包：{0}（{1} 个文件，{2} ms）", Path.GetFileName(path), _project.FileCount, stopwatch.ElapsedMilliseconds));
            Shell.Toast(L.T("Creator.ResourcePackStudio.Toast.Imported", "已导入资源包：{0} 个文件", _project.FileCount));
            Log("INFO", $"创作中心导入资源包：{path}（{_project.FileCount} 个文件）");
            return true;
        }
        catch (Exception ex)
        {
            SetStatus(L.T("Creator.ResourcePackStudio.Status.ImportFailed", "导入资源包失败：{0}", ex.Message));
            Shell.Toast(L.T("Creator.ResourcePackStudio.Toast.ImportFailed", "导入资源包失败：{0}", ex.Message));
            return false;
        }
        finally
        {
            _busy = false;
            UpdateBusyUi();
        }
    }

    private async Task ExportPickAsync()
    {
        if (_busy)
        {
            return;
        }

        TopLevel? topLevel = TopLevel.GetTopLevel(this);
        IStorageProvider? storage = topLevel?.StorageProvider;
        if (storage is null)
        {
            Shell.Toast(L.T("Creator.Common.NoStorage", "文件对话框不可用"));
            return;
        }

        string name = string.IsNullOrWhiteSpace(_project.Name) ? ResourcePackMake.DefaultPackName : _project.Name;
        IStorageFile? file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = L.T("Creator.ResourcePack.Export.Title", "导出资源包"),
            SuggestedFileName = SanitizeFileName(name) + ".zip",
            DefaultExtension = "zip",
            FileTypeChoices =
            [
                new FilePickerFileType(L.T("Creator.ResourcePack.Export.FileType", "Minecraft 资源包"))
                {
                    Patterns = ["*.zip"],
                },
            ],
        });

        if (file is null)
        {
            return;
        }

        await ExportToPathAsync(file.Path.LocalPath);
    }

    internal async Task<string?> ExportToPathAsync(string targetPath)
    {
        if (_busy)
        {
            return null;
        }

        if (!FlushPendingTextEdits())
        {
            return null;
        }

        _busy = true;
        UpdateBusyUi();
        _exportProgress.IsVisible = true;
        _exportProgress.Value = 0;
        Stopwatch stopwatch = Stopwatch.StartNew();
        string? exportStatus = null;
        try
        {
            UpdateMetaPreview();
            RefreshInspector();
            _exportProgress.Value = 10;
            var reporter = new Progress<string>(phase => Dispatcher.UIThread.Post(() =>
            {
                SetStatus(L.T("Creator.ResourcePackStudio.Status.Exporting", "正在打包资源包：{0}", phase));
                _exportProgress.Value = Math.Min(95, _exportProgress.Value + 10);
            }));

            string written = await ResourcePackMake.ExportAsync(_project, targetPath, reporter);
            stopwatch.Stop();
            _exportProgress.Value = 100;
            long size = File.Exists(written) ? new FileInfo(written).Length : 0;
            _lastExportText.IsVisible = true;
            _lastExportText.Text = L.T("Creator.ResourcePackStudio.Export.Last", "上次导出：{0}（{1}）", written, FormatSize(size));
            exportStatus = L.T("Creator.ResourcePackStudio.Status.Exported", "已导出资源包：{0}（{1} 个文件，{2}，{3} ms）", written, _project.FileCount, FormatSize(size), stopwatch.ElapsedMilliseconds);
            SetStatus(exportStatus);
            Shell.Toast(L.T("Creator.ResourcePackStudio.Toast.Exported", "已导出资源包：{0}", Path.GetFileName(written)));
            Log("INFO", $"创作中心导出资源包：{written}（{_project.FileCount} 个文件，{size} 字节）");
            return written;
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            SetStatus(L.T("Creator.ResourcePackStudio.Status.ExportFailed", "导出资源包失败：{0}", ex.Message));
            Shell.Toast(L.T("Creator.ResourcePackStudio.Toast.ExportFailed", "导出资源包失败：{0}", ex.Message));
            Log("ERROR", "创作中心导出资源包失败：" + ex.Message);
            return null;
        }
        finally
        {
            _busy = false;
            _exportProgress.IsVisible = false;
            UpdateBusyUi();
            if (_dirty && _initialized)
            {
                // 导出前写入项目的文本改动在导出结束时直接落盘，不再依赖自动保存计时器。
                // 这样即使窗口立刻关闭或页面被回收，导出成功也意味着草稿已经与导出的内容一致。
                _autoSaveTimer.Stop();
                await SaveCurrentDraftAsync(false);
                if (!_dirty && exportStatus is not null)
                {
                    SetStatus(exportStatus);
                }
                else if (_dirty && _initialized && !_autoSaveTimer.IsEnabled)
                {
                    // 保存失败时让自动保存稍后重试；失败原因已由 SaveCurrentDraftAsync 显示在状态栏。
                    _autoSaveTimer.Stop();
                    _autoSaveTimer.Start();
                }
            }
        }
    }

    // ---------------- 包设置 ----------------

    private Control BuildSettingsTab()
    {
        _nameBox = new TextBox
        {
            Height = 34,
            FontSize = 12.5,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            PlaceholderText = L.T("Creator.ResourcePack.NamePlaceholder", "例如 MofuPack"),
        };
        _descBox = new TextBox
        {
            FontSize = 12.5,
            MinHeight = 64,
            MaxHeight = 110,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalContentAlignment = VerticalAlignment.Top,
            Padding = new Thickness(10, 8),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            PlaceholderText = L.T("Creator.ResourcePack.DescHint", "会写进 pack.mcmeta 的 description"),
        };
        _versionCombo = new ComboBox
        {
            Height = 34,
            FontSize = 12.5,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        _resolutionCombo = new ComboBox
        {
            Height = 34,
            FontSize = 12.5,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[] { "16x", "32x", "64x", "128x" },
            SelectedIndex = 0,
        };

        _nameBox.TextChanged += (_, _) =>
        {
            if (_suppressUi)
            {
                return;
            }

            // TextBox 的 TextChanged 是经 Dispatcher 异步派发的：加载项目后要按当前值比对，
            // 否则会凭空把刚打开的草稿标记成「有未保存改动」。
            string nextName = (_nameBox.Text ?? string.Empty).Trim();
            if (string.Equals(nextName, _project.Name, StringComparison.Ordinal))
            {
                return;
            }

            _project.Name = nextName;
            WritePackMetaToProject();
            UpdateMetaPreview();
            RefreshInspector();
            MarkDirty();
        };
        _descBox.TextChanged += (_, _) =>
        {
            if (_suppressUi)
            {
                return;
            }

            string nextDescription = (_descBox.Text ?? string.Empty).Trim();
            if (string.Equals(nextDescription, _project.Description, StringComparison.Ordinal))
            {
                return;
            }

            _project.Description = nextDescription;
            WritePackMetaToProject();
            UpdateMetaPreview();
            RefreshInspector();
            MarkDirty();
        };
        _versionCombo.SelectionChanged += (_, _) =>
        {
            if (_suppressUi)
            {
                return;
            }

            int index = _versionCombo.SelectedIndex;
            if (index < 0 || index >= _versionFormats.Length)
            {
                return;
            }

            int format = _versionFormats[index];
            if (format == _project.PackFormat)
            {
                return;
            }

            _project.PackFormat = format;
            WritePackMetaToProject();
            UpdateMetaPreview();
            RefreshInspector();
            MarkDirty();
        };
        _resolutionCombo.SelectionChanged += (_, _) =>
        {
            if (_suppressUi)
            {
                return;
            }

            int index = Math.Clamp(_resolutionCombo.SelectedIndex, 0, ResolutionValues.Length - 1);
            int resolution = ResolutionValues[index];
            if (resolution == _project.Resolution)
            {
                return;
            }

            _project.Resolution = resolution;
            MarkDirty();
            SetStatus(L.T("Creator.ResourcePackStudio.Status.Resolution", "新贴图默认尺寸已设为 {0}×{0}", resolution));
        };

        var settings = new StackPanel { Spacing = 12, Margin = new Thickness(14, 8, 14, 14) };
        settings.Children.Add(Block(L.T("Creator.ResourcePack.Name", "资源包名称"), _nameBox));
        settings.Children.Add(Block(L.T("Creator.ResourcePack.Desc", "描述"), _descBox));

        var twoColumn = new Grid { ColumnDefinitions = new ColumnDefinitions("*,12,*") };
        twoColumn.Children.Add(Block(L.T("Creator.ResourcePack.Version", "对应游戏版本"), _versionCombo));
        Control resolutionBlock = Block(L.T("Creator.ResourcePack.Resolution", "贴图分辨率"), _resolutionCombo);
        Grid.SetColumn(resolutionBlock, 2);
        twoColumn.Children.Add(resolutionBlock);
        settings.Children.Add(twoColumn);

        // 图标设置
        _iconPreviewHost = new Border
        {
            Width = 72,
            Height = 72,
            CornerRadius = new CornerRadius(8),
            Background = ThemeTokens.Brush("NekoFieldSoftBrush"),
            BorderBrush = ThemeTokens.Brush("NekoBorderBrush"),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
        };
        var iconGrid = new Grid();
        _iconImage = new Image { Stretch = Stretch.Uniform, Margin = new Thickness(4) };
        RenderOptions.SetBitmapInterpolationMode(_iconImage, BitmapInterpolationMode.None);
        _iconEmptyText = new TextBlock
        {
            Text = L.T("Creator.ResourcePackStudio.Settings.NoIcon", "无图标"),
            FontSize = 11,
            Foreground = ThemeTokens.Brush("NekoDimBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        iconGrid.Children.Add(_iconImage);
        iconGrid.Children.Add(_iconEmptyText);
        _iconPreviewHost.Child = iconGrid;

        var iconButtons = new StackPanel
        {
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Width = 168,
        };
        Button generateIcon = MakeSmallButton(L.T("Creator.ResourcePackStudio.Settings.GenerateIcon", "生成默认图标"), GenerateDefaultIcon);
        Button pickIcon = MakeSmallButton(L.T("Creator.ResourcePackStudio.Settings.PickIcon", "选择 PNG…"), async () => await PickIconAsync());
        Button canvasIcon = MakeSmallButton(L.T("Creator.ResourcePackStudio.Settings.CanvasIcon", "用当前画布作图标"), UseCanvasAsIcon);
        iconButtons.Children.Add(generateIcon);
        iconButtons.Children.Add(pickIcon);
        iconButtons.Children.Add(canvasIcon);

        var iconRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,12,*"), ColumnSpacing = 0 };
        iconRow.Children.Add(_iconPreviewHost);
        Grid.SetColumn(iconButtons, 2);
        iconRow.Children.Add(iconButtons);
        settings.Children.Add(Block(L.T("Creator.ResourcePackStudio.Settings.IconLabel", "资源包图标（pack.png）"), iconRow));

        // pack.mcmeta 预览
        _metaPreview = new SelectableTextBlock
        {
            Text = string.Empty,
            FontFamily = ThemeTokens.MonoFont,
            FontSize = 11.5,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
            TextWrapping = TextWrapping.Wrap,
        };
        var metaBorder = new Border
        {
            Classes = { "card-soft" },
            Padding = new Thickness(12, 10),
            Child = _metaPreview,
        };
        settings.Children.Add(Block("pack.mcmeta", metaBorder));

        var scroll = new ScrollViewer
        {
            Content = settings,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        var host = new Grid();
        host.Children.Add(scroll);
        return host;
    }

    private int[] _versionFormats = [34];

    private void LoadVersionChoices(int format)
    {
        List<(string Label, int Format)> entries = PackFormats
            .Select(item => ($"{item.Version} · pack_format {item.Format}", item.Format))
            .ToList();
        if (!entries.Any(item => item.Format == format))
        {
            entries.Insert(0, (L.T("Creator.ResourcePackStudio.CustomVersion", "自定义版本") + $" · pack_format {format}", format));
        }

        _versionFormats = entries.Select(item => item.Format).ToArray();
        _versionCombo.ItemsSource = entries.Select(item => item.Label).ToList();
        int index = Array.IndexOf(_versionFormats, format);
        _versionCombo.SelectedIndex = index >= 0 ? index : 0;
    }

    private void UpdateMetaPreview()
    {
        if (_metaPreview is null)
        {
            return;
        }

        int format = _project.PackFormat <= 0 ? 34 : _project.PackFormat;
        string name = string.IsNullOrWhiteSpace(_project.Name) ? ResourcePackMake.DefaultPackName : _project.Name;
        string description = string.IsNullOrWhiteSpace(_project.Description) ? name : _project.Description;
        int? minimum = _project.MinimumFormat > 0 && _project.MinimumFormat != format
            ? _project.MinimumFormat
            : null;
        _metaPreview.Text = ResourcePackMake.CreatePackMetaJson(format, description, minimum);
    }

    private void GenerateDefaultIcon()
    {
        if (_busy)
        {
            return;
        }

        try
        {
            Color accent = ThemeTokens.Color("NekoAccentBrush");
            uint rgb = ((uint)accent.R << 16) | ((uint)accent.G << 8) | accent.B;
            ResourcePackMake.GenerateIcon(_project, 128, rgb);
            AfterIconChanged(L.T("Creator.ResourcePackStudio.Status.IconGenerated", "已生成默认 pack.png 图标"));
        }
        catch (Exception ex)
        {
            SetStatus(L.T("Creator.ResourcePackStudio.Status.IconFailed", "生成图标失败：{0}", ex.Message));
            Shell.Toast(L.T("Creator.ResourcePackStudio.Toast.IconFailed", "生成图标失败：{0}", ex.Message));
        }
    }

    private async Task PickIconAsync()
    {
        if (_busy)
        {
            return;
        }

        TopLevel? topLevel = TopLevel.GetTopLevel(this);
        IStorageProvider? storage = topLevel?.StorageProvider;
        if (storage is null)
        {
            Shell.Toast(L.T("Creator.Common.NoStorage", "文件对话框不可用"));
            return;
        }

        IReadOnlyList<IStorageFile> picks = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L.T("Creator.ResourcePackStudio.Settings.PickIconTitle", "选择 pack.png 图标"),
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("PNG")
                {
                    Patterns = ["*.png"],
                },
            ],
        });

        if (picks.Count == 0)
        {
            return;
        }

        try
        {
            byte[] bytes = await File.ReadAllBytesAsync(picks[0].Path.LocalPath);
            ResourcePackMake.SetIcon(_project, bytes);
            AfterIconChanged(L.T("Creator.ResourcePackStudio.Status.IconSet", "已设置 pack.png 图标：{0}", picks[0].Name));
        }
        catch (Exception ex)
        {
            SetStatus(L.T("Creator.ResourcePackStudio.Status.IconFailed", "生成图标失败：{0}", ex.Message));
            Shell.Toast(L.T("Creator.ResourcePackStudio.Toast.IconFailed", "生成图标失败：{0}", ex.Message));
        }
    }

    private void UseCanvasAsIcon()
    {
        if (_busy)
        {
            return;
        }

        try
        {
            ResourcePackMake.SetIcon(_project, _pixelCanvas.EncodePng());
            AfterIconChanged(L.T("Creator.ResourcePackStudio.Status.IconFromCanvas", "已把当前画布保存为 pack.png"));
        }
        catch (Exception ex)
        {
            SetStatus(L.T("Creator.ResourcePackStudio.Status.IconFailed", "生成图标失败：{0}", ex.Message));
            Shell.Toast(L.T("Creator.ResourcePackStudio.Toast.IconFailed", "生成图标失败：{0}", ex.Message));
        }
    }

    private void AfterIconChanged(string message)
    {
        RefreshIconPreview();
        RefreshFileList(selectPath: ResourcePackMake.PackIconName);
        RefreshInspector();
        MarkDirty();
        SetStatus(message);
        Shell.Toast(message);
    }

    private void RefreshIconPreview()
    {
        if (_iconImage is null)
        {
            return;
        }

        _iconBitmap?.Dispose();
        _iconBitmap = null;
        try
        {
            ResourcePackFile? icon = ResourcePackMake.GetFile(_project, ResourcePackMake.PackIconName);
            if (icon is not null)
            {
                byte[] bytes = ResourcePackMake.ReadFileBytes(_project, icon.Path);
                using MemoryStream stream = new(bytes);
                _iconBitmap = new Bitmap(stream);
            }
        }
        catch (Exception)
        {
            _iconBitmap = null;
        }

        _iconImage.Source = _iconBitmap;
        _iconImage.IsVisible = _iconBitmap is not null;
        _iconEmptyText.IsVisible = _iconBitmap is null;
    }

    // ---------------- 辅助 ----------------

    private Bitmap? _iconBitmap;

    private static int ResolutionSize(int resolution) => resolution switch
    {
        32 => 32,
        64 => 64,
        128 => 128,
        _ => 16,
    };

    internal static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.0} KB",
        _ => $"{bytes / 1024.0 / 1024.0:0.0} MB",
    };

    private static void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
            Shell.Toast(L.T("Creator.Common.FolderOpened", "已打开目录：{0}", path));
        }
        catch (Exception ex)
        {
            Shell.Toast(L.T("Creator.Common.FolderFailed", "打开目录失败：{0}", ex.Message));
        }
    }

    private static string SanitizeFileName(string name)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        StringBuilder builder = new(name.Length);
        foreach (char c in name)
        {
            builder.Append(invalid.Contains(c) ? '_' : c);
        }

        string result = builder.ToString().Trim();
        return result.Length == 0 ? "resourcepack" : result;
    }

    private static void Log(string type, string message)
    {
        try
        {
            LogWrite.AddLogAsync(type, message);
        }
        catch (Exception)
        {
        }
    }
}
