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

    private readonly Dictionary<string, Control> _toolPages = new();
    private readonly Dictionary<string, NekoSideViewItem> _toolNavItems = new();
    private string? _currentToolId;

    /// <summary>侧栏正在重建：期间的 SelectionChanged 是清空 / 重填引起的，不算用户切换。</summary>
    private bool _rebuilding;

    // 创作页没有跟着视觉树生命周期走的计时器 / 订阅：工具页构建一次后一直缓存，
    // 所以停用只是「看不见」，不需要重新挂树。这样切回来不用重跑样式与模板。
    void IRetainedPage.ActivatePage()
    {
    }

    void IRetainedPage.DeactivatePage()
    {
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
        });
    }

    private void BuildToolNav()
    {
        _rebuilding = true;
        try
        {
            ToolSide.Items.Clear();
            _toolNavItems.Clear();

            foreach (var tool in CreatorToolCatalog.Tools)
            {
                var item = new NekoSideViewItem
                {
                    Header = L.T($"Creator.Tool.{tool.Id}.Title", tool.Title),
                    IconKind = tool.IconKey,
                    Tag = tool.Id,
                };
                ToolTip.SetTip(item, L.T($"Creator.Tool.{tool.Id}.Desc", tool.Description));

                _toolNavItems[tool.Id] = item;
                ToolSide.Items.Add(item);
            }
        }
        finally
        {
            _rebuilding = false;
        }
    }

    public void OpenToolById(string toolId)
    {
        var tool = CreatorToolCatalog.Find(toolId) ?? CreatorToolCatalog.Tools[0];
        SelectTool(tool);
    }

    private void OnToolSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_rebuilding) return;
        if (ToolSide.SelectedItem is not NekoSideViewItem { Tag: string id }) return;
        if (CreatorToolCatalog.Find(id) is not { } tool) return;
        SelectTool(tool);
    }

    /// <summary>
    /// 选中工具：页面首次选中时才构建并缓存，之后直接复用。
    /// 页面挂到导航项的 Content 上，NekoSideView 负责把内容漂移进来。
    /// </summary>
    private void SelectTool(CreatorTool tool)
    {
        _currentToolId = tool.Id;
        PersistToolId(tool.Id);

        if (!_toolNavItems.TryGetValue(tool.Id, out var item)) return;

        if (!_toolPages.TryGetValue(tool.Id, out var page))
        {
            page = BuildToolPage(tool);
            _toolPages[tool.Id] = page;
            item.Content = BuildToolShell(tool, page);
        }

        if (!ReferenceEquals(ToolSide.SelectedItem, item))
        {
            ToolSide.SelectedItem = item;
        }
    }

    /// <summary>记住当前打开的工具，下次启动回到同一个工具。</summary>
    private static void PersistToolId(string toolId)
    {
        if (string.Equals(LocalSettings.Current.CreatorToolId, toolId, StringComparison.Ordinal)) return;
        LocalSettings.Current.CreatorToolId = toolId;
        LocalSettings.Save();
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
            CornerRadius = NekoShape.IconContainer,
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
