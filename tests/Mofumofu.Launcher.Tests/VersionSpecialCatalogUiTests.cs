using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using MofuCore.Download.Minecraft;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using NekoUI.Controls;
using Xunit;
using L = Mofumofu.Launcher.Localization.Localization;
using static Mofumofu.Launcher.Tests.DownloadCatalogTestOps;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 愚人节与战斗更新测试 UI 收录、筛选、跨类型搜索与加载器门控回归。
/// </summary>
[Trait("Category", "UI")]
public sealed class VersionSpecialCatalogUiTests
{
    [Fact]
    public void CatalogIncludesAprilFoolsAndCombatTestsAndFiltersWork()
    {
        RunWithDownload((view, window, harness) =>
        {
            var all = Field<List<GameVersion>>(view, "_allVersions");
            Assert.Equal(12, all.Count(v => v.TypeKey == "combat_test"));
            int aprilCount = all.Count(v => v.TypeKey == "april_fools");
            string errText = view.FindControl<TextBlock>("VersionOfflineHint")!.Text ?? string.Empty;
            string firstIds = string.Join(",", all.Take(12).Select(v => v.Id + "/" + v.TypeKey));
            Assert.True(aprilCount == 8,
                $"april={aprilCount}, total={all.Count}, hits={harness.ManifestHits}, err={errText}, ids={firstIds}");
            Assert.Contains(all, v => v.Id == "1_14_combat-0" && v.Title == "Combat Test 2");

            var page = PageItems(view);
            Assert.Contains(page, v => v.Id == "1.21.4");
            Assert.Contains(page, v => v.Id == "20w14infinite");
            Assert.Contains(page, v => v.Id == "1_14_combat-212796");
            Assert.DoesNotContain(page, v => v.Id == "24w01a");

            view.FindControl<CheckBox>("ShowSnapshotCheck")!.IsChecked = true;
            Assert.Contains(PageItems(view), v => v.Id == "24w01a");

            // 取消全部勾选后：普通列表为空并出现简洁空态，但搜索「愚人节」「战斗更新测试」仍能跨类型命中。
            foreach (string name in new[] { "ShowReleaseCheck", "ShowSnapshotCheck", "ShowOldCheck", "ShowAprilFoolsCheck", "ShowCombatTestCheck" })
                view.FindControl<CheckBox>(name)!.IsChecked = false;
            Assert.Empty(PageItems(view));
            Assert.True(view.FindControl<StackPanel>("VersionEmptyState")!.IsVisible);

            var searchBox = view.FindControl<TextBox>("VersionSearchBox")!;

            searchBox.Text = "愚人节";
            PumpJobs();
            Relayout(window);
            Assert.Equal(8, PageItems(view).Count);
            Assert.False(view.FindControl<StackPanel>("VersionEmptyState")!.IsVisible);

            searchBox.Text = "战斗更新测试";
            PumpJobs();
            Relayout(window);
            Assert.Equal(12, PageItems(view).Count);

            searchBox.Text = "Combat Test 8c";
            PumpJobs();
            Relayout(window);
            var combat = Assert.Single(PageItems(view));
            Assert.Equal("1_16_combat-6", combat.Id);
            Assert.Equal("Combat Test 8c", combat.Title);

            // 战斗测试仅开放原版加载器；切回普通版本其他加载器恢复可用。
            view.DebugOpenInstallPanelForVersion(0, "1_16_combat-6");
            PumpJobs();
            var side = view.FindControl<NekoSideView>("MinecraftLoaderSide")!;
            var items = side.Items.OfType<NekoSideViewItem>().ToList();
            Assert.True(items.First(i => Equals(i.Tag, "Vanilla")).IsEnabled);
            foreach (var item in items.Where(i => !Equals(i.Tag, "Vanilla")))
            {
                Assert.False(item.IsEnabled);
                Assert.Contains("战斗更新测试", ToolTip.GetTip(item)?.ToString() ?? string.Empty);
            }
            Assert.True(view.FindControl<Button>("MinecraftInstallButton")!.IsEnabled);

            view.DebugOpenInstallPanelForVersion(0, "1.20.1");
            PumpJobs();
            Assert.True(side.Items.OfType<NekoSideViewItem>().First(i => Equals(i.Tag, "Fabric")).IsEnabled);
        });
    }
}
