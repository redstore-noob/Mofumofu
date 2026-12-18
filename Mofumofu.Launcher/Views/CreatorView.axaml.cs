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
using Avalonia.Automation;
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
/// 创作中心外壳：工具列表页 + 每个工具自己的独立页面（页面内导航）。
/// 工具元数据来自 <see cref="CreatorToolCatalog"/>，列表卡片点击后进入对应工具页；
/// 各工具页面在 CreatorView.*.cs 里按 id 构建，插件注册的工具自带页面工厂。
/// 页面首次打开或空闲时构建并缓存；工具页左上角返回按钮回到工具列表。
/// </summary>
public partial class CreatorView : UserControl, IRetainedPage
{
    private const int MaxErrorMessages = 3;

    /// <summary>工具 id 停手多久之后才落盘：连续打开不同工具不该每次都写一次配置文件。</summary>
    private static readonly TimeSpan PersistDelay = TimeSpan.FromMilliseconds(600);

    private readonly Dictionary<string, Control> _toolPages = new();
    private string? _currentToolId;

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

        // 离开创作中心时回到工具列表：下次从导航栏或开始菜单的「打开工具页」进来都看到列表。
        ShowToolList(animate: false);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        // 插件运行期注册 / 撤销工具：列表跟着重建；订阅跟随视觉树生命周期，释放页面时断开。
        CreatorToolCatalog.Changed -= OnToolCatalogChanged;
        CreatorToolCatalog.Changed += OnToolCatalogChanged;
        BuildToolCards();

        ((IRetainedPage)this).ActivatePage();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CreatorToolCatalog.Changed -= OnToolCatalogChanged;
        ((IRetainedPage)this).DeactivatePage();
        base.OnDetachedFromVisualTree(e);
    }

    public CreatorView()
    {
        InitializeComponent();

        BuildToolCards();
        ShowToolList(animate: false);
    }

    private void OnToolCatalogChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            BuildToolCards();

            // 已移除的工具不再保留缓存页面
            foreach (string id in _toolPages.Keys.ToArray())
            {
                if (CreatorToolCatalog.Find(id) is null) _toolPages.Remove(id);
            }

            if (_currentToolId is not null)
            {
                if (CreatorToolCatalog.Find(_currentToolId) is { } current)
                {
                    // 当前工具仍在：名称 / 图标可能被插件更新，页头跟着刷新，页面沿用缓存
                    UpdateToolHeader(current);
                }
                else
                {
                    // 当前工具被撤销：回到列表
                    ShowToolList(animate: _pageActive);
                }
            }

            // 新注册的内置工具也要预热，否则第一次点进去还是现建。
            StartPrewarm();
        });
    }

    /// <summary>按工具目录重建列表页卡片与数量提示。</summary>
    private void BuildToolCards()
    {
        var tools = CreatorToolCatalog.Tools;
        ToolGrid.Children.Clear();
        foreach (var tool in tools)
        {
            ToolGrid.Children.Add(BuildToolCard(tool));
        }

        ToolCountChip.Text = L.T("Creator.List.Chip.Tools", "{0} 个工具", tools.Count);
    }

    private Control BuildToolCard(CreatorTool tool)
    {
        string title = L.T($"Creator.Tool.{tool.Id}.Title", tool.Title);
        string desc = L.T($"Creator.Tool.{tool.Id}.Desc", tool.Description);

        var iconTile = new Border
        {
            Width = 42,
            Height = 42,
            CornerRadius = UiShapes.IconContainer,
            Background = ThemeTokens.Brush("NekoAccentSoftBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new IconParkIcon
            {
                Kind = tool.IconKey,
                Width = 20,
                Height = 20,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        Grid.SetColumn(iconTile, 0);

        var text = new StackPanel
        {
            Spacing = 3,
            Margin = new Thickness(11, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        text.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 13.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        text.Children.Add(new TextBlock
        {
            Text = desc,
            FontSize = 10.8,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        Grid.SetColumn(text, 1);

        var open = new Button
        {
            Content = L.T("Common.Open", "打开"),
            Classes = { "ghost" },
            Height = 28,
            Padding = new Thickness(11, 0),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(open, 2);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        grid.Children.Add(iconTile);
        grid.Children.Add(text);
        grid.Children.Add(open);

        var card = new NekoCard
        {
            Padding = new Thickness(14),
            Tag = tool.Id,
            Content = grid,
        };
        card.Classes.Add("tool-card");
        ToolTip.SetTip(card, desc);
        AutomationProperties.SetName(card, title);

        void Open() => ShowTool(tool);

        open.Click += (_, e) =>
        {
            e.Handled = true;
            Open();
        };
        card.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(card).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            Open();
        };

        return card;
    }

    /// <summary>开始菜单等入口：直接打开对应工具页；工具不存在时回到工具列表。</summary>
    public void OpenToolById(string toolId)
    {
        if (CreatorToolCatalog.Find(toolId) is { } tool)
        {
            ShowTool(tool);
        }
        else
        {
            ShowToolList();
        }
    }

    /// <summary>回到工具列表页。</summary>
    public void ShowToolList() => ShowToolList(animate: true);

    private void ShowToolList(bool animate)
    {
        _currentToolId = null;
        ToolView.IsVisible = false;
        ListView.IsVisible = true;
        // 列表页不保留隐藏的工具页：页面对象仍缓存在 _toolPages，重新进入时再挂回 ToolBody。
        ToolBody.Content = null;

        if (!animate) return;

        UiAnimations.Reset(ListView);
        UiAnimations.FadeSlideIn(ListView);
    }

    /// <summary>
    /// 打开独立工具页：列表隐藏、工具页显示；页面第一次打开才构建并缓存，之后直接复用。
    /// 空闲时会把内置工具页预热好，所以正常情况下进入任何一个界面都不需要现建整棵页面树。
    /// </summary>
    private void ShowTool(CreatorTool tool)
    {
        if (ToolView.IsVisible && string.Equals(_currentToolId, tool.Id, StringComparison.Ordinal))
        {
            return;
        }

        _currentToolId = tool.Id;
        PersistToolId(tool.Id);

        ListView.IsVisible = false;
        ToolView.IsVisible = true;
        UpdateToolHeader(tool);

        Control page = EnsureToolPage(tool);
        ResetScroll(page);
        ToolBody.Content = page;

        UiAnimations.Reset(ToolView);
        UiAnimations.FadeSlideIn(ToolView);
    }

    private void UpdateToolHeader(CreatorTool tool)
    {
        ToolTitle.Text = L.T($"Creator.Tool.{tool.Id}.Title", tool.Title);
        ToolSubtitle.Text = L.T($"Creator.Tool.{tool.Id}.Desc", tool.Description);
        ToolIcon.Kind = tool.IconKey;
    }

    /// <summary>取工具页：第一次构建并缓存，之后复用同一页面对象。</summary>
    private Control EnsureToolPage(CreatorTool tool)
    {
        if (_toolPages.TryGetValue(tool.Id, out var page)) return page;

        page = BuildToolPage(tool);
        _toolPages[tool.Id] = page;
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

        // 内存里的值立刻生效，写盘推迟到停手之后：连续打开不同工具不该把 UI 线程卡在文件 IO 上。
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
            if (CreatorToolCatalog.FindFactory(tool.Id) is not null) continue;

            try
            {
                EnsureToolPage(tool);
            }
            catch (Exception ex)
            {
                // 预热失败不影响当前页面：等真正打开时照常重试，错误仍然会暴露出来。
                AppLog("WARN", $"创作中心预热工具页失败（{tool.Id}）：{ex.Message}");
            }

            Dispatcher.UIThread.Post(PrewarmNext, DispatcherPriority.Background);
            return;
        }

        _prewarming = false;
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
            Margin = new Thickness(2, 13, 10, 24),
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

    private void OnToolBackClick(object? sender, RoutedEventArgs e) => ShowToolList();

    private void OnOpenWorkspaceClick(object? sender, RoutedEventArgs e) => OpenFolder(CreatorDataRoot);

    private void OnOpenInstancesClick(object? sender, RoutedEventArgs e) => Shell.Go("instances");

    private void OnOpenPluginsClick(object? sender, RoutedEventArgs e) => Shell.Go("plugins");
}
