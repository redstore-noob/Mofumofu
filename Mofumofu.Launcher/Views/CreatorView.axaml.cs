using NekoUI.Controls;
using Mofumofu.Launcher.Controls;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using MofuCore.Log;
using MofuCore.Download.Modrinth;
using MofuCore.Tools;
using L = Mofumofu.Launcher.Localization.Localization;

using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Web;
using NekoUI.Services;

namespace Mofumofu.Launcher.Views;

/// <summary>
/// 创作中心外壳：标准 <see cref="NekoSideView"/>（工具侧栏 + 工具页宿主）。
/// 工具元数据来自 <see cref="CreatorToolCatalog"/>，各工具页面在 CreatorView.*.cs 里按 id 构建；
/// 插件注册的工具自带页面工厂。页面在首次选中时才构建并缓存。
/// </summary>
public partial class CreatorView : UserControl, IRetainedPage
{
    private const int MaxErrorMessages = 3;

    /// <summary>工具 id 停手多久之后才落盘：连点导航项不该每次都写一次配置文件。</summary>
    private static readonly TimeSpan PersistDelay = TimeSpan.FromMilliseconds(600);

    private readonly Dictionary<string, Control> _toolPages = new();
    private readonly Dictionary<string, NekoSideViewItem> _toolNavItems = new();
    private string? _currentToolId;

    /// <summary>侧栏正在重建：期间的 SelectionChanged 是清空 / 重填引起的，不算用户切换。</summary>
    private bool _rebuilding;

    /// <summary>正在把选中项摆到目标工具上：期间的 SelectionChanged 是自己引起的，不再回灌。</summary>
    private bool _selecting;

    private bool _pageActive;
    private bool _prewarming;

    /// <summary>还没落盘的工具 id；null 表示没有待写盘的改动。</summary>
    private string? _pendingToolId;
    private DispatcherTimer? _persistTimer;

    // 创作页没有跟着视觉树生命周期走的计时器 / 订阅：工具页构建一次后一直缓存，
    // 所以停用只是「看不见」，不需要重新挂树。这样切回来不用重跑样式与模板。
    void IRetainedPage.ActivatePage()
    {
        if (_pageActive) return;
        _pageActive = true;
        StartPrewarm();
    }

    void IRetainedPage.DeactivatePage()
    {
        if (!_pageActive) return;
        _pageActive = false;
        StopPrewarm();
        FlushToolId();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ((IRetainedPage)this).ActivatePage();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ((IRetainedPage)this).DeactivatePage();
        base.OnDetachedFromVisualTree(e);
    }

    public CreatorView()
    {
        InitializeComponent();

        BuildToolNav();

        // 恢复上次打开的工具；工具已经不在了就回到第一个
        CreatorTool tool = CreatorToolCatalog.Find(LocalSettings.Current.CreatorToolId)
                           ?? CreatorToolCatalog.Tools[0];
        SelectTool(tool);

        // 插件运行期注册 / 撤销工具：侧栏跟着重建（页面由启动器缓存，订阅跟随控件生命周期）
        CreatorToolCatalog.Changed += OnToolCatalogChanged;
    }

    private void OnToolCatalogChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            BuildToolNav();
            if (_currentToolId is null || CreatorToolCatalog.Find(_currentToolId) is null)
            {
                SelectTool(CreatorToolCatalog.Tools[0]);
            }
            else
            {
                // 当前工具还在：把选中项接回去，页面沿用缓存
                SelectTool(CreatorToolCatalog.Find(_currentToolId)!);
            }

            // 新注册的工具也要预热，否则第一次点进去还是现建。
            StartPrewarm();
        });
    }

    private void BuildToolNav()
    {
        var tools = CreatorToolCatalog.Tools;

        _rebuilding = true;
        try
        {
            // 工具集合与顺序都没变就只刷新文字：重建会让导航项全部换对象，
            // 已缓存的页面外壳得重挂一遍，选中项也会被清空一次。
            bool unchanged = _toolNavItems.Count == tools.Count && ToolSide.Items.Count == tools.Count;
            for (int i = 0; unchanged && i < tools.Count; i++)
            {
                unchanged = _toolNavItems.TryGetValue(tools[i].Id, out var existing)
                            && ReferenceEquals(ToolSide.Items[i], existing);
            }

            if (unchanged)
            {
                foreach (var tool in tools) ApplyToolLabels(_toolNavItems[tool.Id], tool);
                return;
            }

            var previous = new Dictionary<string, NekoSideViewItem>(_toolNavItems);
            ToolSide.Items.Clear();
            _toolNavItems.Clear();

            foreach (var tool in tools)
            {
                // 仍然存在的工具沿用原来的导航项：它身上已经挂着缓存好的页面外壳。
                if (!previous.TryGetValue(tool.Id, out var item))
                {
                    item = new NekoSideViewItem { Tag = tool.Id };
                }

                ApplyToolLabels(item, tool);
                _toolNavItems[tool.Id] = item;
                ToolSide.Items.Add(item);
            }
        }
        finally
        {
            _rebuilding = false;
        }
    }

    private static void ApplyToolLabels(NekoSideViewItem item, CreatorTool tool)
    {
        item.Header = L.T($"Creator.Tool.{tool.Id}.Title", tool.Title);
        item.IconKind = tool.IconKey;
        ToolTip.SetTip(item, L.T($"Creator.Tool.{tool.Id}.Desc", tool.Description));
    }

    public void OpenToolById(string toolId)
    {
        var tool = CreatorToolCatalog.Find(toolId) ?? CreatorToolCatalog.Tools[0];
        SelectTool(tool);
    }

    private void OnToolSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_rebuilding || _selecting) return;
        if (ToolSide.SelectedItem is not NekoSideViewItem { Tag: string id }) return;
        if (CreatorToolCatalog.Find(id) is not { } tool) return;
        SelectTool(tool);
    }

    /// <summary>
    /// 选中工具：页面第一次才构建并缓存，之后直接复用；空闲时会把内置工具页预热好，
    /// 所以正常情况下进入任何一个界面都不需要现建整棵页面树。
    /// 页面挂到导航项的 Content 上，NekoSideView 负责把内容推入进来。
    /// </summary>
    private void SelectTool(CreatorTool tool)
    {
        if (!_toolNavItems.TryGetValue(tool.Id, out var item)) return;

        // 已经停在这个工具上：什么都不用做（重复的选中事件不该再触发一次写盘与滚动复位）。
        if (ReferenceEquals(ToolSide.SelectedItem, item)
            && string.Equals(_currentToolId, tool.Id, StringComparison.Ordinal)
            && _toolPages.ContainsKey(tool.Id))
        {
            return;
        }

        _currentToolId = tool.Id;
        PersistToolId(tool.Id);

        Control page = EnsureToolPage(tool, item);
        ResetScroll(page);

        if (ReferenceEquals(ToolSide.SelectedItem, item)) return;

        _selecting = true;
        try
        {
            ToolSide.SelectedItem = item;
        }
        finally
        {
            _selecting = false;
        }
    }

    /// <summary>取工具页：第一次构建并缓存，同时把外壳挂到导航项的 Content 上。</summary>
    private Control EnsureToolPage(CreatorTool tool, NekoSideViewItem item)
    {
        if (_toolPages.TryGetValue(tool.Id, out var page)) return page;

        page = BuildToolPage(tool);
        _toolPages[tool.Id] = page;
        item.Content = BuildToolShell(tool, page);
        return page;
    }

    /// <summary>进入工具页时回到顶部：上一次停留的滚动位置不该带进这一次进入。</summary>
    private static void ResetScroll(Control page)
    {
        // 只动最外层那个滚动容器：页面内部的列表保留自己的位置。
        ScrollViewer? outer = page as ScrollViewer;
        if (outer is null)
        {
            foreach (var candidate in page.GetLogicalDescendants().OfType<ScrollViewer>())
            {
                outer = candidate;
                break;
            }
        }

        if (outer is not null) outer.Offset = default;
    }

    /// <summary>记住当前打开的工具，下次启动回到同一个工具。</summary>
    private void PersistToolId(string toolId)
    {
        if (string.Equals(LocalSettings.Current.CreatorToolId, toolId, StringComparison.Ordinal)) return;
        LocalSettings.Current.CreatorToolId = toolId;

        // 内存里的值立刻生效，写盘推迟到停手之后：连点导航项不该把 UI 线程卡在文件 IO 上。
        _pendingToolId = toolId;
        _persistTimer ??= CreatePersistTimer();
        _persistTimer.Stop();
        _persistTimer.Start();
    }

    private DispatcherTimer CreatePersistTimer()
    {
        var timer = new DispatcherTimer { Interval = PersistDelay };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            FlushToolId();
        };
        return timer;
    }

    private void FlushToolId()
    {
        if (_pendingToolId is null) return;
        _pendingToolId = null;
        LocalSettings.Save();
    }

    /// <summary>
    /// 空闲预热：进入创作中心后一次一页地把还没建过的内置工具页建好（Background 优先级，
    /// 每建完一页就把控制权还给渲染与输入）。之后进入任何一个工具界面都是即时切换，
    /// 不再在点击的那一刻同步建整棵页面树。插件注册的工具保持按需构建：页面工厂是插件自己的
    /// 契约，提前调用可能触发它没预期的副作用。
    /// </summary>
    private void StartPrewarm()
    {
        if (_prewarming || !_pageActive) return;
        _prewarming = true;
        Dispatcher.UIThread.Post(PrewarmNext, DispatcherPriority.Background);
    }

    private void StopPrewarm() => _prewarming = false;

    private void PrewarmNext()
    {
        if (!_prewarming || !_pageActive)
        {
            _prewarming = false;
            return;
        }

        foreach (var tool in CreatorToolCatalog.Tools)
        {
            if (_toolPages.ContainsKey(tool.Id)) continue;
            if (!_toolNavItems.TryGetValue(tool.Id, out var item)) continue;
            if (CreatorToolCatalog.FindFactory(tool.Id) is not null) continue;

            try
            {
                EnsureToolPage(tool, item);
            }
            catch (Exception ex)
            {
                // 预热失败不影响当前页面：等真正选中时照常重试，错误仍然会暴露出来。
                AppLog("WARN", $"创作中心预热工具页失败（{tool.Id}）：{ex.Message}");
            }

            Dispatcher.UIThread.Post(PrewarmNext, DispatcherPriority.Background);
            return;
        }

        _prewarming = false;
    }

    /// <summary>工具页外壳：标题条（图标 + 名称 + 一句话说明）+ 工具页本体。</summary>
    private static Control BuildToolShell(CreatorTool tool, Control page)
    {
        string title = L.T($"Creator.Tool.{tool.Id}.Title", tool.Title);
        string desc = L.T($"Creator.Tool.{tool.Id}.Desc", tool.Description);

        var headerText = new StackPanel
        {
            Spacing = 2,
            Margin = new Thickness(12, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        headerText.Children.Add(new TextBlock { Text = title, Classes = { "group-title" } });
        if (!string.IsNullOrWhiteSpace(desc))
        {
            headerText.Children.Add(new TextBlock { Text = desc, Classes = { "row-hint" } });
        }

        var headerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        headerGrid.Children.Add(new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = UiShapes.IconContainer,
            Background = ThemeTokens.Brush("NekoAccentSoftBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new IconParkIcon
            {
                Kind = tool.IconKey,
                Width = 17,
                Height = 17,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        });
        Grid.SetColumn(headerText, 1);
        headerGrid.Children.Add(headerText);

        var header = new Border
        {
            Classes = { "setting-group" },
            Padding = new Thickness(16, 12),
            Margin = new Thickness(0, 0, 10, 12),
            Child = headerGrid,
        };

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        root.Children.Add(header);
        Grid.SetRow(page, 1);
        root.Children.Add(page);
        return root;
    }

    private Control BuildToolPage(CreatorTool tool)
    {
        // 插件注册的工具自带页面工厂，直接用它建页
        if (CreatorToolCatalog.FindFactory(tool.Id) is { } factory) return factory();

        if (tool.Id == "command")
            return new CommandGeneratorPage();

        // 卡片网格由各工具页往里加组；宽内容（代码块 / 预览）用 ToolUi.FullWidth 标成独占整行
        var content = new ToolCardGrid
        {
            Margin = new Thickness(2, 4, 10, 24),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        switch (tool.Id)
        {
            case "resourcepack":
                BuildResourcePackPage(content);
                break;
            case "gradient":
                BuildGradientPage(content);
                break;
            case "modversion":
                BuildModVersionPage(content);
                break;
            case "modpack":
                return BuildModpackPage(solo: false);
            case "solo":
                return BuildModpackPage(solo: true);
            case "plugin":
                BuildPluginPage(content);
                break;
            case "replay":
                return BuildReplayPage();
            case "packs":
                return BuildPacksPage();
            case "seedmap":
                return new SeedMapPage();
            default:
                break;
        }

        return new ScrollViewer
        {
            Content = content,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
    }

    private void OnOpenWorkspaceClick(object? sender, RoutedEventArgs e) => OpenFolder(CreatorDataRoot);

    private void OnOpenInstancesClick(object? sender, RoutedEventArgs e) => Shell.Go("instances");

    private void OnOpenPluginsClick(object? sender, RoutedEventArgs e) => Shell.Go("plugins");
}
