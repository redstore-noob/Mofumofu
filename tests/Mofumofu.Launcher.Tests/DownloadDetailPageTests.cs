using System;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Download.Modrinth;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using NekoUI.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 下载内容独立页回归：点击版本 / 其他下载内容后隐藏下载首页，整页展示原布局，
/// 左上角返回按钮回到原下载界面。
/// </summary>
[Trait("Category", "UI")]
public sealed class DownloadDetailPageTests
{
    [Trait("Gate", "Smoke")]
    [Fact]
    public void DownloadContentOpensStandalonePageWithPageBackExit()
    {
        HeadlessUi.Run(() =>
        {
            var settings = LocalSettings.Current;
            string originalTab = settings.DownloadActiveTab;
            string originalStyle = settings.UiStyle;
            string originalTheme = settings.Theme;
            DownloadView? view = null;
            try
            {
                Localization.Localization.Initialize();
                Localization.Localization.SetLanguage("zh-CN");
                settings.DownloadActiveTab = "minecraft";
                settings.UiStyle = "oreui";
                settings.Theme = "dark";
                ThemeManager.Apply("dark", "klein");

                view = new DownloadView();
                var window = new Window { Width = 1400, Height = 900, Content = view };
                window.Show();
                try
                {
                    Dispatcher.UIThread.RunJobs();
                    window.Measure(new Size(1400, 900));
                    window.Arrange(new Rect(0, 0, 1400, 900));
                    Dispatcher.UIThread.RunJobs();

                    Grid home = view.FindControl<Grid>("DownloadHome")!;
                    Grid detail = view.FindControl<Grid>("DownloadDetailPage")!;
                    Grid host = view.FindControl<Grid>("DetailPanelHost")!;
                    Assert.Empty(host.Children);
                    Button back = view.FindControl<Button>("DetailPageBackButton")!;
                    TextBlock pageTitle = view.FindControl<TextBlock>("DetailPageTitle")!;
                    NekoCard installPanel = view.FindControl<NekoCard>("MinecraftInstallPanel")!;
                    NekoCard resourcePanel = view.FindControl<NekoCard>("ResourceDetailPanel")!;
                    NekoCardResourceControls(view, installPanel);

                    Assert.Contains("page-back", back.Classes);
                    Assert.True(home.IsVisible);
                    Assert.False(detail.IsVisible);
                    Assert.False(installPanel.IsVisible);
                    Assert.False(resourcePanel.IsVisible);

                    // 走真实入口（版本行的「下载」按钮）进入独立安装页：下载首页隐藏，原安装布局保留。
                    MethodInfo downloadVersion = typeof(DownloadView).GetMethod(
                        "OnDownloadVersionClick", BindingFlags.NonPublic | BindingFlags.Instance)!;
                    downloadVersion.Invoke(view, new object[] { new Button { Tag = "1.21.4" }, new RoutedEventArgs() });
                    Dispatcher.UIThread.RunJobs();
                    Assert.False(home.IsVisible);
                    Assert.True(detail.IsVisible);
                    Assert.True(back.IsVisible);
                    Assert.True(installPanel.IsVisible);
                    Assert.Same(installPanel, Assert.Single(host.Children));
                    Assert.False(resourcePanel.IsVisible);
                    Assert.NotNull(view.FindControl<NekoImageSideView>("MinecraftLoaderSide"));
                    Assert.NotNull(view.FindControl<TextBox>("MinecraftInstanceNameBox"));
                    Assert.NotNull(view.FindControl<Button>("MinecraftInstallButton"));
                    Assert.Equal(
                        Localization.Localization.T("Download.Minecraft.PageTitle", "安装 Minecraft {0}", "1.21.4"),
                        pageTitle.Text);

                    back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Dispatcher.UIThread.RunJobs();
                    Assert.True(home.IsVisible);
                    Assert.False(detail.IsVisible);
                    Assert.False(installPanel.IsVisible);
                    Assert.True(view.FindControl<NekoSideView>("SideTabs")!.ShowContent);

                    // Mod / 整合包 / 光影 / 资源包详情共用同一独立页与返回路径：走资源行的真实「详情」按钮入口。
                    var project = new ModrinthProject
                    {
                        ProjectId = string.Empty,
                        Slug = "scratch-resource",
                        Title = "测试资源",
                        Description = "desc",
                        ProjectType = "mod",
                    };
                    var item = new ResourceItem("测试资源", "作者", "描述", "1", "1", "mod", "IconFluentBox");
                    var sourceType = typeof(DownloadView).GetNestedType("ResourceSource", BindingFlags.NonPublic)!;
                    object source = Activator.CreateInstance(
                        sourceType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                        null, new object[] { project, "mod" }, null)!;
                    object table = typeof(DownloadView).GetField(
                        "_resourceSources", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(view)!;
                    table.GetType().GetMethod("Add")!.Invoke(table, new object[] { item, source });
                    MethodInfo openDetail = typeof(DownloadView).GetMethod(
                        "OnOpenResourceDetailClick", BindingFlags.NonPublic | BindingFlags.Instance)!;
                    openDetail.Invoke(view, new object[] { new Button { Tag = item }, new RoutedEventArgs() });
                    Dispatcher.UIThread.RunJobs();
                    Assert.False(home.IsVisible);
                    Assert.True(detail.IsVisible);
                    Assert.True(back.IsVisible);
                    Assert.True(resourcePanel.IsVisible);
                    Assert.Same(host, resourcePanel.Parent);
                    Assert.Same(host, installPanel.Parent);
                    Assert.Equal(2, host.Children.Count);
                    Assert.False(installPanel.IsVisible);
                    Assert.Equal("测试资源", pageTitle.Text);

                    back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Dispatcher.UIThread.RunJobs();
                    Assert.True(home.IsVisible);
                    Assert.False(detail.IsVisible);
                    Assert.False(resourcePanel.IsVisible);
                }
                finally
                {
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            }
            finally
            {
                view?.DeactivatePage();
                settings.DownloadActiveTab = originalTab;
                settings.UiStyle = originalStyle;
                settings.Theme = originalTheme;
                ThemeManager.Apply(originalTheme, settings.AccentColor);
            }
        });
    }

    private static void NekoCardResourceControls(DownloadView view, NekoCard installPanel)
    {
        // 独立页现在承载整块下载内容；原来的面板内返回箭头不再出现在卡片里。
        Assert.DoesNotContain(
            installPanel.GetVisualDescendants(),
            visual => visual is Button && ((Control)visual).Classes.Contains("page-back"));
    }
}
