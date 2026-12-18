using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using NekoUI.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 下载内容独立页回归：点击版本 / 其他下载内容后隐藏下载首页，整页展示原布局，
/// 左上角返回按钮回到原下载界面。
/// </summary>
public sealed class DownloadDetailPageTests
{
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

                    // 点击 Minecraft 版本后进入独立安装页：下载首页隐藏，原安装布局保留。
                    view.DebugOpenInstallPanel(0);
                    Dispatcher.UIThread.RunJobs();
                    Assert.False(home.IsVisible);
                    Assert.True(detail.IsVisible);
                    Assert.True(back.IsVisible);
                    Assert.True(installPanel.IsVisible);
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

                    // Mod / 整合包 / 光影 / 资源包详情共用同一独立页与返回路径。
                    view.DebugOpenResourceDetailPage("测试资源");
                    Dispatcher.UIThread.RunJobs();
                    Assert.False(home.IsVisible);
                    Assert.True(detail.IsVisible);
                    Assert.True(back.IsVisible);
                    Assert.True(resourcePanel.IsVisible);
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
