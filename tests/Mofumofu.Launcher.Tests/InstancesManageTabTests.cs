using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using Xunit;
using static Mofumofu.Launcher.Tests.InstancesPageFixture;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 实例详情「管理」标签页的排版回归：五个操作排成固定三列的操作格（图标 + 名称 + 一句说明），
/// 危险操作压成「说明在左、删除在右」的一行。
/// </summary>
[Collection("AgentSettings")]
[Trait("Category", "UI")]
public sealed class InstancesManageTabTests
{
    [Fact]
    public void ManageTabShowsTiledActionsWithHintsAndAOneRowDangerZone()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            using var folders = new MinecraftFolders();

            // 关掉标签切换的透视荡入：断言比较的是排好的格子，而不是动画中间帧
            bool previousAnimations = UiAnimations.Enabled;
            UiAnimations.Enabled = false;

            var view = new InstancesView();
            var window = new Window { Width = 1400, Height = 900, Content = view };
            try
            {
                Show(window);
                PumpUntilReady(view);

                view.FindControl<TabControl>("DetailTabs")!.SelectedIndex = 5;
                Dispatcher.UIThread.RunJobs();

                StackPanel panel = view.FindControl<StackPanel>("ManagePanel")!;
                Assert.True(panel.IsVisible);

                // 五个操作各占一格，每格都是「名称 + 一句说明」两行文字
                Button[] tiles = panel.GetVisualDescendants().OfType<Button>()
                    .Where(button => button.Classes.Contains("manage-tile")).ToArray();
                Assert.Equal(5, tiles.Length);
                foreach (Button tile in tiles)
                {
                    string[] texts = tile.GetVisualDescendants().OfType<TextBlock>()
                        .Select(block => block.Text ?? string.Empty).ToArray();
                    Assert.Equal(2, texts.Length);
                    Assert.All(texts, text => Assert.False(string.IsNullOrWhiteSpace(text)));
                }

                // 固定三列：第一行三格等宽，第二行两格，格子之间留 8 的间距
                Rect[] bounds = tiles.Select(tile => BoundsIn(tile, window)).ToArray();
                Assert.Equal(3, bounds.Count(rect => Math.Abs(rect.Top - bounds[0].Top) < 0.5));
                Assert.Equal(2, bounds.Count(rect => Math.Abs(rect.Top - bounds[3].Top) < 0.5));
                Assert.True(bounds.All(rect => Math.Abs(rect.Width - bounds[0].Width) < 0.5), "操作格应等宽铺满整行");
                Assert.True(bounds[1].Left - bounds[0].Right is > 6 and < 10, "操作格之间应留 8 的间距");
                Assert.True(bounds[0].Width > bounds[0].Height, "操作格应是横向的卡片");

                // 危险操作：说明在左、删除按钮在右，同一行；按钮不再单独占一行
                TextBlock dangerTitle = panel.GetVisualDescendants().OfType<TextBlock>().First(block => block.Text == "危险操作");
                TextBlock dangerHint = panel.GetVisualDescendants().OfType<TextBlock>()
                    .First(block => block.Text!.StartsWith("删除实例会移除", StringComparison.Ordinal));
                Button delete = panel.GetVisualDescendants().OfType<Button>().First(button => button.Classes.Contains("danger"));
                Rect title = BoundsIn(dangerTitle, window);
                Rect hint = BoundsIn(dangerHint, window);
                Rect button = BoundsIn(delete, window);
                Assert.True(button.Left >= Math.Max(title.Right, hint.Right), "删除按钮应在说明右侧");
                Assert.True(button.Top >= title.Top - 0.5 && button.Bottom <= hint.Bottom + 0.5, "删除按钮应与说明同一行");

                // 危险区整块只有「说明 + 内边距」高：以前标题 / 说明 / 按钮三层叠放有 120 多
                Rect dangerCard = BoundsIn(panel.Children.OfType<Border>().ElementAt(1), window);
                Assert.True(dangerCard.Height < 84, $"危险操作区应收成一行，实际高 {dangerCard.Height}");
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
                UiAnimations.Enabled = previousAnimations;
            }
        });
    }
}
