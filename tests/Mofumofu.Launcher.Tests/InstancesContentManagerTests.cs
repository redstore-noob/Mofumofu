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
/// 实例列表条目的排版回归；Replay 与资源包/光影已迁到实例详情标签页，见 InstanceContentTabsTests。
/// </summary>
[Trait("Category", "UI")]
public sealed class InstancesContentManagerTests
{
    [Fact]
    public void InstanceListItemGivesNameTheFullFirstRowAndPairsDetailsWithDate()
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

            // 名称横跨两列，版本 / 加载器和相对时间分列第二行。
            var text = Assert.IsType<Grid>(root.Children.Single(child => child is Grid && !ReferenceEquals(child, root)));
            Assert.Equal(2, text.RowDefinitions.Count);
            Assert.Equal(2, text.ColumnDefinitions.Count);

            var children = text.Children;
            Assert.Equal(3, children.Count);
            var name = children.OfType<TextBlock>().Single(block => Grid.GetRow(block) == 0 && Grid.GetColumn(block) == 0);
            var date = children.OfType<TextBlock>().Single(block => Grid.GetRow(block) == 1 && Grid.GetColumn(block) == 1);
            var details = children.OfType<DockPanel>().Single(panel => Grid.GetRow(panel) == 1);
            Assert.Equal(2, Grid.GetColumnSpan(name));
            Assert.Equal(0, Grid.GetColumn(details));
            Assert.Equal(1, Grid.GetColumnSpan(details));
            Assert.True(name.MaxLines == 1);
            Assert.True(date.MaxLines == 1);
        });
    }
}
