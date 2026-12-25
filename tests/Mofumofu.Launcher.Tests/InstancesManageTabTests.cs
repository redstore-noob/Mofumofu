using System;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using Xunit;
using static Mofumofu.Launcher.Tests.InstancesPageFixture;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 实例详情「管理」标签页的排版回归：先是实例信息卡，再按「维护与更新」「复制与迁移」两组各三个操作格
/// （图标 + 名称 + 一句说明，固定三列等宽），最后是单独成卡、一行收起的危险操作区。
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

                // 四个分区卡片按「实例信息 → 维护与更新 → 复制与迁移 → 危险操作」纵向排列
                Border infoCard = view.FindControl<Border>("ManageInfoCard")!;
                Border maintainCard = view.FindControl<Border>("ManageMaintainCard")!;
                Border migrationCard = view.FindControl<Border>("ManageMigrationCard")!;
                Border dangerCard = view.FindControl<Border>("ManageDangerCard")!;
                Assert.Equal(new[] { infoCard, maintainCard, migrationCard, dangerCard },
                    panel.Children.OfType<Border>().ToArray());
                Rect infoRect = BoundsIn(infoCard, window);
                Rect maintainRect = BoundsIn(maintainCard, window);
                Rect migrationRect = BoundsIn(migrationCard, window);
                Rect dangerRect = BoundsIn(dangerCard, window);
                Assert.True(infoRect.Bottom <= maintainRect.Top + 0.5, "实例信息卡应排在维护与更新上方");
                Assert.True(maintainRect.Bottom <= migrationRect.Top + 0.5, "维护与更新应排在复制与迁移上方");
                Assert.True(migrationRect.Bottom <= dangerRect.Top + 0.5, "危险操作应单独排在最后，与常规操作拉开距离");

                // 实例信息卡显示当前实例的名称 / 版本与加载器 / 磁盘目录
                string overviewText = UiText.Of(infoCard);
                Assert.Contains("实例信息", overviewText);
                Assert.Equal("实例信息", view.FindControl<TextBlock>("ManageInfoTitle")!.Text);
                Assert.Equal("one", view.FindControl<TextBlock>("ManageInfoName")!.Text);
                Assert.False(string.IsNullOrWhiteSpace(view.FindControl<TextBlock>("ManageInfoVersion")!.Text));
                string instancePath = view.FindControl<TextBlock>("ManageInfoPath")!.Text!;
                Assert.EndsWith(Path.Combine("versions", "one"), instancePath);
                Assert.Equal(instancePath, ToolTip.GetTip(view.FindControl<TextBlock>("ManageInfoPath")!));
                Assert.Equal("实例名称", view.FindControl<TextBlock>("ManageInfoNameLabel")!.Text);
                Assert.Equal("版本与加载器", view.FindControl<TextBlock>("ManageInfoVersionLabel")!.Text);
                Assert.Equal("实例目录", view.FindControl<TextBlock>("ManageInfoPathLabel")!.Text);

                // 两组操作各有三个格子，每组都是「名称 + 一句说明」两行文字
                Button[] maintainTiles = maintainCard.GetVisualDescendants().OfType<Button>()
                    .Where(button => button.Classes.Contains("manage-tile")).ToArray();
                Button[] migrationTiles = migrationCard.GetVisualDescendants().OfType<Button>()
                    .Where(button => button.Classes.Contains("manage-tile")).ToArray();
                Assert.Equal(3, maintainTiles.Length);
                Assert.Equal(3, migrationTiles.Length);
                Button[] tiles = maintainTiles.Concat(migrationTiles).ToArray();
                Assert.Equal(6, tiles.Length);
                foreach (Button tile in tiles)
                {
                    string[] texts = tile.GetVisualDescendants().OfType<TextBlock>()
                        .Select(block => block.Text ?? string.Empty).ToArray();
                    Assert.Equal(2, texts.Length);
                    Assert.All(texts, text => Assert.False(string.IsNullOrWhiteSpace(text)));
                }

                Assert.Contains("维护与更新", UiText.Of(maintainCard));
                Assert.Contains("复制与迁移", UiText.Of(migrationCard));
                Assert.Contains("更新 Minecraft", UiText.Of(maintainCard));
                Assert.Contains("重命名实例", UiText.Of(maintainCard));
                Assert.Contains("安装加载器 API", UiText.Of(maintainCard));
                Assert.Contains("复制实例", UiText.Of(migrationCard));
                Assert.Contains("导出为整合包", UiText.Of(migrationCard));
                Assert.Contains("打开实例文件夹", UiText.Of(migrationCard));

                // 每组三个格子等宽铺满整行，格子之间留 8 的间距；两组卡片左对齐、等宽
                Rect[] bounds = tiles.Select(tile => BoundsIn(tile, window)).ToArray();
                Assert.Equal(3, bounds.Take(3).Count(rect => Math.Abs(rect.Top - bounds[0].Top) < 0.5));
                Assert.Equal(3, bounds.Skip(3).Count(rect => Math.Abs(rect.Top - bounds[3].Top) < 0.5));
                Assert.True(bounds.All(rect => Math.Abs(rect.Width - bounds[0].Width) < 0.5), "操作格应等宽铺满整行");
                Assert.True(bounds[1].Left - bounds[0].Right is > 6 and < 10, "操作格之间应留 8 的间距");
                Assert.True(bounds[4].Left - bounds[3].Right is > 6 and < 10, "第二组操作格之间也应留 8 的间距");
                Assert.True(bounds[0].Width > bounds[0].Height, "操作格应是横向的卡片");
                Assert.True(Math.Abs(maintainRect.Left - migrationRect.Left) <= 0.5 && Math.Abs(maintainRect.Width - migrationRect.Width) <= 0.5,
                    "两组操作卡片应左右对齐且等宽");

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
                Assert.True(title.Left >= dangerRect.Left && title.Right <= dangerRect.Right && title.Top >= dangerRect.Top && title.Bottom <= dangerRect.Bottom,
                    "危险操作标题应在危险卡片内");

                // 危险区整块只有「说明 + 内边距」高：以前标题 / 说明 / 按钮三层叠放有 120 多
                Assert.True(dangerRect.Height < 84, $"危险操作区应收成一行，实际高 {dangerRect.Height}");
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
