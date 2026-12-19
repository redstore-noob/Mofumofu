using System;
using System.IO;
using MofuCore.Config;
using System.Linq;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using NekoUI.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

[Collection("AgentSettings")]
[Trait("Category", "UI")]
public sealed class SettingsViewLazyTabTests
{
    [Fact]
    public void Restores_only_selected_tab_then_builds_once_in_navigation_order_and_searches_all()
    {
        HeadlessUi.Run(() =>
        {
            var root = Path.Combine(AppContext.BaseDirectory, "test-data", Guid.NewGuid().ToString("N"));
            var previousRoot = YamlRead.DataRoot;
            var previous = LocalSettings.Current.SettingsActiveTab;
            int parallel = LocalSettings.Current.ParallelDownloads;
            bool singleInstance = LocalSettings.Current.SingleInstance;
            var suppress = LocalSettings.SuppressPersistence;
            var animations = UiAnimations.Enabled;
            var window = new Window { Width = 1200, Height = 800 };
            try
            {
                Directory.CreateDirectory(root);
                YamlRead.DataRoot = root;
                LocalSettings.SuppressPersistence = true;
                LocalSettings.Current.SettingsActiveTab = 1;
                UiAnimations.Enabled = false;
                var before = LocalSettings.SerializeToYaml(LocalSettings.Current);
                var view = new SettingsView();
                var host = view.FindControl<StackPanel>("TabsHost")!;
                var tabs = view.FindControl<NekoSideView>("SideTabs")!;
                var search = view.FindControl<TextBox>("SearchBox")!;
                StackPanel[] Panels() => host.Children.Skip(1).Cast<StackPanel>().ToArray();
                var general = Assert.Single(Panels());
                Assert.Equal("GeneralPanel", general.Name);
                window.Content = view;
                window.Show();
                Dispatcher.UIThread.RunJobs();
                Assert.Same(general, Assert.Single(Panels()));
                search.Text = "  ";
                Dispatcher.UIThread.RunJobs();
                Assert.Same(general, Assert.Single(Panels()));
                Assert.Equal(before, LocalSettings.SerializeToYaml(LocalSettings.Current));
                var toggle = general.FindControl<ToggleSwitch>("SingleInstanceToggle")!;
                Assert.Equal(singleInstance, toggle.IsChecked);
                toggle.IsChecked = !singleInstance;
                Assert.Equal(!singleInstance, LocalSettings.Current.SingleInstance);
                view.ShowAboutTab();
                Assert.Equal("AboutPanel", Assert.Single(Panels(), p => p.IsVisible).Name);
                Assert.Equal(5, LocalSettings.Current.SettingsActiveTab);
                tabs.SelectedIndex = 0;
                Assert.Equal("GamePanel", Assert.Single(Panels(), p => p.IsVisible).Name);
                view.ShowGeneralTab();
                Assert.Same(general, Assert.Single(Panels(), p => p.IsVisible));
                Assert.Equal(3, Panels().Length);
                Assert.Equal(!singleInstance, toggle.IsChecked);

                // 其他入口可能在设置页打开后、网络分栏首次构建前更新配置。
                LocalSettings.Current.ParallelDownloads = parallel == 17 ? 18 : 17;
                var beforeSearch = LocalSettings.SerializeToYaml(LocalSettings.Current);
                search.Text = "curseforge";
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(new[] { "GamePanel", "GeneralPanel", "AppearancePanel", "NetworkPanel", "AgentPanel", "AboutPanel" },
                    Panels().Select(p => p.Name));
                Assert.True(Panels()[3].IsVisible);
                Assert.Equal(LocalSettings.Current.ParallelDownloads, Panels()[3].FindControl<Slider>("ParallelSlider")!.Value);
                Assert.Equal(beforeSearch, LocalSettings.SerializeToYaml(LocalSettings.Current));
                search.Text = string.Empty;
                Dispatcher.UIThread.RunJobs();
                Assert.Same(general, Assert.Single(Panels(), p => p.IsVisible));
                view.ShowAgentTab();
                Assert.True(Panels()[4].IsVisible);
                Assert.Single(view.GetLogicalDescendants().OfType<AgentSettingsPanel>());
                view.DeactivatePage();
                view.DeactivatePage();
                view.ActivatePage();
                view.ActivatePage();
                Assert.Equal(6, Panels().Length);
            }
            finally
            {
                window.Close();
                LocalSettings.Current.SettingsActiveTab = previous;
                LocalSettings.Current.SingleInstance = singleInstance;
                LocalSettings.Current.ParallelDownloads = parallel;
                LocalSettings.SuppressPersistence = suppress;
                UiAnimations.Enabled = animations;
                YamlRead.DataRoot = previousRoot;
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        });
    }

    [Fact]
    public void Opening_appearance_tab_does_not_reset_wallpaper_sliders_to_zero()
    {
        HeadlessUi.Run(() =>
        {
            var root = Path.Combine(AppContext.BaseDirectory, "test-data", Guid.NewGuid().ToString("N"));
            var previousRoot = YamlRead.DataRoot;
            int previousTab = LocalSettings.Current.SettingsActiveTab;
            var suppress = LocalSettings.SuppressPersistence;
            var animations = UiAnimations.Enabled;
            var wallpaper = Mofumofu.Launcher.Services.Wallpaper.WallpaperService.Instance.Settings;
            int blur = wallpaper.BlurPercent;
            int dim = wallpaper.DimPercent;
            int interval = wallpaper.IntervalSeconds;
            var window = new Window { Width = 1200, Height = 800 };
            try
            {
                Directory.CreateDirectory(root);
                YamlRead.DataRoot = root;
                LocalSettings.SuppressPersistence = true;
                UiAnimations.Enabled = false;
                LocalSettings.Current.SettingsActiveTab = 2;
                wallpaper.BlurPercent = 37;
                wallpaper.DimPercent = 42;
                wallpaper.IntervalSeconds = 47;

                var view = new SettingsView();
                window.Content = view;
                window.Show();
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(37, wallpaper.BlurPercent);
                Assert.Equal(42, wallpaper.DimPercent);
                Assert.Equal(47, wallpaper.IntervalSeconds);
            }
            finally
            {
                window.Close();
                wallpaper.BlurPercent = blur;
                wallpaper.DimPercent = dim;
                wallpaper.IntervalSeconds = interval;
                LocalSettings.Current.SettingsActiveTab = previousTab;
                LocalSettings.SuppressPersistence = suppress;
                UiAnimations.Enabled = animations;
                YamlRead.DataRoot = previousRoot;
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        });
    }

    [Fact]
    public void Appearance_tab_shows_normalized_home_grid_when_settings_contain_zero()
    {
        HeadlessUi.Run(() =>
        {
            var root = Path.Combine(AppContext.BaseDirectory, "test-data", Guid.NewGuid().ToString("N"));
            var previousRoot = YamlRead.DataRoot;
            int previousTab = LocalSettings.Current.SettingsActiveTab;
            int previousColumns = LocalSettings.Current.HomeGridColumns;
            int previousRows = LocalSettings.Current.HomeGridRows;
            bool previousFreeScroll = LocalSettings.Current.HomeFreeScroll;
            var suppress = LocalSettings.SuppressPersistence;
            var animations = UiAnimations.Enabled;
            var window = new Window { Width = 1200, Height = 800 };
            try
            {
                Directory.CreateDirectory(root);
                YamlRead.DataRoot = root;
                LocalSettings.SuppressPersistence = true;
                UiAnimations.Enabled = false;
                LocalSettings.Current.SettingsActiveTab = 2;
                LocalSettings.Current.HomeGridColumns = 0;
                LocalSettings.Current.HomeGridRows = 0;
                LocalSettings.Current.HomeFreeScroll = false;

                var view = new SettingsView();
                var host = view.FindControl<StackPanel>("TabsHost")!;
                var panel = host.Children.Skip(1).Cast<StackPanel>().Single(p => p.IsVisible);
                Assert.Equal("AppearancePanel", panel.Name);
                Assert.Equal("20", panel.FindControl<TextBlock>("HomeGridColumnsValue")!.Text);
                Assert.Equal("9", panel.FindControl<TextBlock>("HomeGridRowsValue")!.Text);
                Assert.Equal(20, panel.FindControl<Slider>("HomeGridColumnsSlider")!.Value);
                Assert.Equal(9, panel.FindControl<Slider>("HomeGridRowsSlider")!.Value);
                Assert.Equal(LocalSettings.DefaultHomeGridColumns, LocalSettings.Current.HomeGridColumns);
                Assert.Equal(LocalSettings.DefaultHomeGridRows, LocalSettings.Current.HomeGridRows);
            }
            finally
            {
                window.Close();
                LocalSettings.Current.SettingsActiveTab = previousTab;
                LocalSettings.Current.HomeGridColumns = previousColumns;
                LocalSettings.Current.HomeGridRows = previousRows;
                LocalSettings.Current.HomeFreeScroll = previousFreeScroll;
                LocalSettings.SuppressPersistence = suppress;
                UiAnimations.Enabled = animations;
                YamlRead.DataRoot = previousRoot;
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        });
    }
}
