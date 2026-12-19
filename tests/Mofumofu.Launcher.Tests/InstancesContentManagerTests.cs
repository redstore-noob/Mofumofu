using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using NekoUI.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 实例页接管 Replay 管理与投影文件管理：
/// 两张工具卡从创作中心列表移除，入口与子页放进实例页，返回按钮回到实例列表。
/// </summary>
[Trait("Category", "UI")]
public sealed class InstancesContentManagerTests
{
    [Fact]
    public void ReplayAndPacksMoveFromToolListIntoInstancesPage()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();

            var toolIds = CreatorToolCatalog.Tools.Select(tool => tool.Id).ToList();
            Assert.DoesNotContain("replay", toolIds);
            Assert.DoesNotContain("packs", toolIds);
            Assert.Equal(8, toolIds.Count);

            var view = new InstancesView();
            var window = new Window { Width = 1400, Height = 900, Content = view };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                window.Measure(new Size(1400, 900));
                window.Arrange(new Rect(0, 0, 1400, 900));
                Dispatcher.UIThread.RunJobs();

                Button replay = view.FindControl<Button>("ReplayManagerButton")!;
                Button packs = view.FindControl<Button>("PacksManagerButton")!;
                Grid home = view.FindControl<Grid>("InstancesHome")!;
                Grid page = view.FindControl<Grid>("ContentManagerPage")!;
                ContentControl body = view.FindControl<ContentControl>("ContentManagerBody")!;
                Button back = view.FindControl<Button>("ContentManagerBackButton")!;
                TextBlock title = view.FindControl<TextBlock>("ContentManagerTitle")!;

                Assert.True(replay.IsVisible);
                Assert.True(packs.IsVisible);
                Assert.Contains("page-back", back.Classes);
                Assert.True(home.IsVisible);
                Assert.False(page.IsVisible);

                replay.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.False(home.IsVisible);
                Assert.True(page.IsVisible);
                Assert.NotNull(body.Content);
                Assert.Equal(Localization.Localization.T("Creator.Tool.replay.Title", "Replay 管理"), title.Text);

                back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.True(home.IsVisible);
                Assert.False(page.IsVisible);
                Assert.Null(body.Content);

                packs.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.False(home.IsVisible);
                Assert.True(page.IsVisible);
                Assert.NotNull(body.Content);
                Assert.Equal(Localization.Localization.T("Creator.Tool.packs.Title", "投影文件管理"), title.Text);

                back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.True(home.IsVisible);
                Assert.False(page.IsVisible);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void InstanceListItemShowsDateOnFirstRowAndDetailsOnSecondRow()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            var view = new InstancesView();
            var template = Assert.IsAssignableFrom<IDataTemplate>(view.FindResource("InstanceItemTemplate"));
            var root = Assert.IsType<Grid>(template.Build(null));

            // 图标独占左边一列、不跨行：固定高度的元素跨两行会把第一行撑高，行高压不下来
            Border icon = root.Children.OfType<Border>().Single();
            Assert.Equal(0, Grid.GetColumn(icon));
            Assert.Equal(1, Grid.GetRowSpan(icon));

            // 右边是两行文字：名称 + 上次游玩占第一行，版本 / 加载器独占第二行
            var text = Assert.IsType<Grid>(root.Children.Single(child => child is Grid && !ReferenceEquals(child, root)));
            Assert.Equal(2, text.RowDefinitions.Count);
            Assert.Equal(2, text.ColumnDefinitions.Count);

            var children = text.Children;
            Assert.Equal(3, children.Count);
            var name = children.OfType<TextBlock>().Single(block => Grid.GetRow(block) == 0 && Grid.GetColumn(block) == 0);
            var date = children.OfType<TextBlock>().Single(block => Grid.GetRow(block) == 0 && Grid.GetColumn(block) == 1);
            var details = children.OfType<StackPanel>().Single(panel => Grid.GetRow(panel) == 1);
            Assert.Equal(2, Grid.GetColumnSpan(details));
            Assert.True(name.MaxLines == 1);
            Assert.True(date.MaxLines == 1);
        });
    }
}
