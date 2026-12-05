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

namespace Mofumofu.Launcher.Views;

/// <summary>
/// 创作中心外壳：工具侧栏 + 工具页宿主。工具元数据来自 <see cref="CreatorToolCatalog"/>，
/// 各工具页面在 CreatorView.*.cs 里按 id 构建；插件注册的工具自带页面工厂。
/// </summary>
public partial class CreatorView : UserControl
{
    private const int MaxErrorMessages = 3;

    private readonly Dictionary<string, Control> _toolPages = new();
    private readonly Dictionary<string, Button> _toolNavButtons = new();
    private string? _currentToolId;

    public CreatorView()
    {
        InitializeComponent();

        BuildToolNav();
        SelectTool(CreatorToolCatalog.Tools[0], animate: false);

        // 插件运行期注册 / 撤销工具：侧栏跟着重建（页面由启动器缓存，订阅跟随控件生命周期）
        CreatorToolCatalog.Changed += OnToolCatalogChanged;
    }

    private void OnToolCatalogChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            BuildToolNav();
            if (_currentToolId is not null && CreatorToolCatalog.Find(_currentToolId) is null)
            {
                SelectTool(CreatorToolCatalog.Tools[0], animate: false);
            }
        });
    }

    private void BuildToolNav()
    {
        ToolNavPanel.Children.Clear();
        _toolNavButtons.Clear();

        foreach (var tool in CreatorToolCatalog.Tools)
        {
            var label = new TextBlock
            {
                Text = L.T($"Creator.Tool.{tool.Id}.Title", tool.Title),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Grid.SetColumn(label, 1);

            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
            row.Children.Add(new Border
            {
                Classes = { "side-nav-icon" },
                Child = new IconParkIcon
                {
                    Kind = tool.IconKey,
                    Width = 15,
                    Height = 15,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            });
            row.Children.Add(label);

            var button = new Button
            {
                Classes = { "side-nav" },
                Content = row,
                Tag = tool.Id,
            };
            ToolTip.SetTip(button, L.T($"Creator.Tool.{tool.Id}.Desc", tool.Description));
            button.Click += (_, _) => SelectTool(tool);

            _toolNavButtons[tool.Id] = button;
            ToolNavPanel.Children.Add(button);
        }
    }

    public void OpenToolById(string toolId)
    {
        var tool = CreatorToolCatalog.Find(toolId) ?? CreatorToolCatalog.Tools[0];
        SelectTool(tool, animate: false);
    }

    private void SelectTool(CreatorTool tool, bool animate = true)
    {
        var changed = !string.Equals(_currentToolId, tool.Id, StringComparison.Ordinal);
        _currentToolId = tool.Id;

        foreach (var pair in _toolNavButtons)
        {
            pair.Value.Classes.Set("active", string.Equals(pair.Key, tool.Id, StringComparison.Ordinal));
        }

        UpdateToolHeader(tool);

        if (!_toolPages.TryGetValue(tool.Id, out var page))
        {
            page = BuildToolPage(tool);
            _toolPages[tool.Id] = page;
        }

        ToolBody.Content = page;
        UiAnimations.Reset(ToolBody);

        if (animate && changed)
        {
            UiAnimations.FadeSlideIn(ToolBody);
        }
    }

    /// <summary>标题条跟着当前工具走：图标、名称与一句话说明。</summary>
    private void UpdateToolHeader(CreatorTool tool)
    {
        ToolHeaderIcon.Kind = tool.IconKey;
        ToolHeaderTitle.Text = L.T($"Creator.Tool.{tool.Id}.Title", tool.Title);
        ToolHeaderDesc.Text = L.T($"Creator.Tool.{tool.Id}.Desc", tool.Description);
        ToolHeaderDesc.IsVisible = !string.IsNullOrWhiteSpace(ToolHeaderDesc.Text);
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
            case "modpack":
                return BuildModpackPage(solo: false);
            case "solo":
                return BuildModpackPage(solo: true);
            case "plugin":
                BuildPluginPage(content);
                break;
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
