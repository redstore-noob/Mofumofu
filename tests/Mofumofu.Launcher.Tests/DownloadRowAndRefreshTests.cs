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
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using MofuCore.Download.Minecraft;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Plugins;
using Mofumofu.Launcher.Views;
using NekoUI.Controls;
using Xunit;
using L = Mofumofu.Launcher.Localization.Localization;
using static Mofumofu.Launcher.Tests.DownloadCatalogTestOps;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 下载页单按钮行整行可点击、刷新按钮位置、真实图标旋转与骨架呼吸动画、无刷新 Toast 回归。
/// </summary>
[Trait("Category", "UI")]
public sealed class DownloadRowAndRefreshTests
{
    [Fact]
    public void ExtensionRowOpensDetailsWithASeparateInstallAction()
    {
        RunWithDownload((view, window, _) =>
        {
            var entry = new PluginStoreEntry("https://example.invalid/owner/demo", "owner/demo",
                "Demo Extension", "1.0", "Release notes", "https://example.invalid/demo.zip", "demo.zip", 250);
            var factory = typeof(DownloadView).GetMethod("BuildExtensionListRow", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var row = Assert.IsType<Grid>(factory.Invoke(view, [entry]));
            view.DeactivatePage();
            view.FindControl<NekoSideView>("SideTabs")!.SelectedItem =
                view.FindControl<NekoSideViewItem>("TabExtension")!;
            view.FindControl<StackPanel>("ExtensionEntryList")!.Children.Add(row);
            Relayout(window);

            var buttons = row.GetVisualDescendants().OfType<Button>().ToArray();
            Assert.Equal(2, buttons.Length);
            var details = Assert.Single(buttons, button => button.Classes.Contains("download-row"));
            var install = Assert.Single(buttons, button => button.Classes.Contains("primary"));
            Assert.Empty(details.GetVisualDescendants().OfType<Button>());
            Point installCenter = install.TranslatePoint(new Point(install.Bounds.Width / 2, install.Bounds.Height / 2), window)!.Value;
            window.MouseMove(installCenter);
            Assert.True(install.IsPointerOver, $"安装按钮位于 {installCenter}，尺寸为 {install.Bounds.Size}");

            Point rowStart = details.TranslatePoint(new Point(6, details.Bounds.Height / 2), window)!.Value;
            window.MouseDown(rowStart, MouseButton.Left);
            window.MouseUp(rowStart, MouseButton.Left);
            PumpJobs();
            Assert.Equal(entry.Name, view.FindControl<TextBlock>("ExtensionDetailTitleText")!.Text);
        });
    }

    [Fact]
    public void Background_manifest_refresh_reuses_unchanged_rows_and_updates_changed_install_state()
    {
        RunWithDownload((view, window, _) =>
        {
            var list = view.FindControl<ItemsControl>("VersionList")!;
            var scroll = view.FindControl<ScrollViewer>("VersionListScroll")!;
            var versions = Enumerable.Range(0, 40)
                .Select(i => new GameVersion($"test-{i}", "正式版", "2026-01-01", false, "vanilla"))
                .ToList();
            SetField(view, "_allVersions", versions);
            InvokePrivate(view, "RefreshVersions", false);
            Relayout(window);
            scroll.Offset = new Vector(0, scroll.Extent.Height);
            Relayout(window);
            Assert.True(scroll.Offset.Y > 0);
            Assert.Contains(list.GetVisualDescendants().OfType<Button>(), row => Equals(row.Tag, "test-39"));
            var offset = scroll.Offset;
            var original = list.ItemsSource;

            var fresh = versions.Select(version => version with { }).ToList();
            SetField(view, "_allVersions", fresh);
            InvokePrivate(view, "RefreshVersions", true);
            PumpJobs();
            Assert.Same(original, list.ItemsSource);
            Assert.Equal(offset, scroll.Offset);

            fresh[0] = fresh[0] with { Installed = true };
            InvokePrivate(view, "RefreshVersions", true);
            Assert.True(PageItems(view)[0].Installed);
        });
    }

    [Fact]
    public void VersionRowWholeRowIsSingleButtonAndRefreshUsesButtonAnimationSkeletonAndNoToast()
    {
        RunWithDownload((view, window, harness) =>
        {
            // 行模板整行就是一个 Button，内部不再嵌套子按钮。
            view.FindControl<TextBox>("VersionSearchBox")!.Text = "1.21.4";
            Relayout(window);
            var row = Assert.IsType<Button>(view.FindControl<ItemsControl>("VersionList")!
                .GetVisualDescendants().OfType<Button>().FirstOrDefault(b => Equals(b.Tag, "1.21.4")));
            Assert.Contains("download-row", row.Classes);
            Assert.Empty(row.GetVisualDescendants().OfType<Button>());

            row.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpJobs();
            Assert.True(view.FindControl<Control>("MinecraftInstallPanel")!.IsVisible);
            InvokePrivate(view, "OnCloseMinecraftInstallClick", null, new RoutedEventArgs());
            PumpJobs();

            // 刷新按钮位于搜索框右侧紧邻列，且为图标 + 文字形式。
            var search = view.FindControl<TextBox>("VersionSearchBox")!;
            var refresh = view.FindControl<Button>("VersionRefreshButton")!;
            Assert.Same(search.Parent, refresh.Parent);
            Assert.Equal(Grid.GetColumn(search) + 1, Grid.GetColumn(refresh));
            Assert.Equal(Grid.GetRow(search), Grid.GetRow(refresh));
            Assert.NotNull(refresh.GetLogicalDescendants().OfType<IconParkIcon>().FirstOrDefault());
            Assert.NotEmpty(refresh.GetLogicalDescendants().OfType<TextBlock>());

            Assert.False(L.Has("Download.Toast.Refreshing"));
            var toasts = new List<string>();
            Action<string> onToast = msg => toasts.Add(msg);
            Shell.ToastRequested += onToast;
            try
            {
                harness.BlockNextRefresh();
                refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                PumpJobs();

                var loadingOverlay = view.FindControl<Border>("VersionLoadingOverlay")!;
                var skeleton = view.FindControl<StackPanel>("VersionSkeletonPanel")!;
                Assert.True(loadingOverlay.IsVisible, "手动刷新应立即显示骨架页面覆盖层");
                Assert.Equal(7, skeleton.Children.Count);
                Assert.Contains("refreshing", refresh.Classes);

                // 推进真实动画 tick：图标 RotateTransform 角度前进，骨架行错峰呼吸。
                var icon = refresh.GetLogicalDescendants().OfType<IconParkIcon>().First();
                SetField(view, "_refreshLastTick", Environment.TickCount64 - 60);
                InvokePrivate(view, "TickRefreshAnimation");
                double angle1 = Assert.IsType<RotateTransform>(icon.RenderTransform).Angle;
                SetField(view, "_refreshLastTick", Environment.TickCount64 - 60);
                InvokePrivate(view, "TickRefreshAnimation");
                double angle2 = Assert.IsType<RotateTransform>(icon.RenderTransform).Angle;
                Assert.True(angle1 > 0 && angle2 > angle1, $"刷新图标应持续旋转，实际 {angle1} -> {angle2}");

                var rowOpacities = skeleton.Children.OfType<Control>().Take(3).Select(c => c.Opacity).ToList();
                Assert.True(rowOpacities.Distinct().Count() > 1, "骨架行应按相位呼吸而不是静止色块");
                Assert.Empty(toasts);

                harness.ReleaseRefresh();
                PumpUntil(() => !refresh.Classes.Contains("refreshing") && !loadingOverlay.IsVisible, 15000);
                Assert.Equal(0d, Assert.IsType<RotateTransform>(icon.RenderTransform).Angle);
                Assert.NotEmpty(PageItems(view));
                Assert.True(harness.ManifestHits >= 2, $"手动刷新必须真的重新请求版本清单，实际请求 {harness.ManifestHits} 次");
                Assert.Empty(toasts);
            }
            finally
            {
                Shell.ToastRequested -= onToast;
                harness.ReleaseRefresh();
            }
        });
    }
}
