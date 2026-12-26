using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using MofuCore.Config;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using NekoUI.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

[Collection("AgentSettings")]
[Trait("Category", "UI")]
public sealed class SettingsDesignTests
{
    private static readonly string[] TabNames =
        ["GamePanel", "GeneralPanel", "AppearancePanel", "NetworkPanel", "AgentPanel", "AboutPanel"];

    private sealed class Env : IDisposable
    {
        public readonly string Root = Path.Combine(AppContext.BaseDirectory, "test-data", "settings-design-" + Guid.NewGuid().ToString("N"));
        public readonly string OldRoot = YamlRead.DataRoot;
        public readonly LocalSettings Settings = LocalSettings.Current;
        public readonly string OriginalStyle;
        public readonly string OriginalTheme;
        public readonly int OriginalTab;
        public readonly bool OriginalSingleInstance;
        public readonly bool Suppress = LocalSettings.SuppressPersistence;
        public readonly bool Animations = UiAnimations.Enabled;
        public readonly Window Window = new() { Width = 1400, Height = 900 };

        public Env(string style)
        {
            OriginalStyle = Settings.UiStyle;
            OriginalTheme = Settings.Theme;
            OriginalTab = Settings.SettingsActiveTab;
            OriginalSingleInstance = Settings.SingleInstance;
            Directory.CreateDirectory(Root);
            YamlRead.DataRoot = Root;
            LocalSettings.SuppressPersistence = true;
            UiAnimations.Enabled = false;
            Settings.UiStyle = style;
            Settings.Theme = "dark";
            Settings.SettingsActiveTab = 0;
            ThemeManager.Apply("dark", Settings.AccentColor);
        }

        public void Dispose()
        {
            Window.Close();
            Dispatcher.UIThread.RunJobs();
            Settings.UiStyle = OriginalStyle;
            Settings.Theme = OriginalTheme;
            Settings.SettingsActiveTab = OriginalTab;
            Settings.SingleInstance = OriginalSingleInstance;
            LocalSettings.SuppressPersistence = Suppress;
            UiAnimations.Enabled = Animations;
            ThemeManager.Apply(OriginalTheme, Settings.AccentColor);
            YamlRead.DataRoot = OldRoot;
            try { Directory.Delete(Root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Trait("Gate", "Smoke")]
    [Fact]
    public void Both_designs_build_all_six_tabs_with_same_named_controls_and_support_search()
    {
        HeadlessUi.Run(() =>
        {
            var namesByStyle = new Dictionary<string, Dictionary<string, List<string>>>();
            foreach (var style in new[] { "neko", "oreui" })
            {
                using var env = new Env(style);
                var view = new SettingsView();
                env.Window.Content = view;
                env.Window.Show();
                Dispatcher.UIThread.RunJobs();

                var nekoRoot = view.FindControl<Grid>("NekoDesignRoot")!;
                var oreRoot = view.FindControl<Grid>("OreDesignRoot")!;
                bool ore = style == "oreui";
                Assert.Equal(!ore, nekoRoot.IsVisible);
                Assert.Equal(ore, oreRoot.IsVisible);

                var host = view.FindControl<StackPanel>(ore ? "OreTabsHost" : "TabsHost")!;
                var otherHost = view.FindControl<StackPanel>(ore ? "TabsHost" : "OreTabsHost")!;
                var searchHeader = view.FindControl<StackPanel>(ore ? "OreSearchHeader" : "SearchHeader")!;
                var summary = view.FindControl<TextBlock>(ore ? "OreSearchSummary" : "SearchSummary")!;
                var search = view.FindControl<TextBox>("SearchBox")!;

                var initial = Assert.Single(host.Children.Skip(1).Cast<StackPanel>());
                Assert.Equal("GamePanel", initial.Name);
                Assert.Empty(otherHost.Children.Skip(1));

                // 搜索任意非空关键词会懒构建全部六个分栏，验证两套模板的控件名完全对称。
                search.Text = "a";
                Dispatcher.UIThread.RunJobs();
                Assert.True(searchHeader.IsVisible);
                Assert.False(string.IsNullOrWhiteSpace(summary.Text));
                var panels = host.Children.Skip(1).Cast<StackPanel>().ToArray();
                Assert.Equal(TabNames, panels.Select(p => p.Name));
                Assert.Empty(otherHost.Children.Skip(1));

                var byTab = new Dictionary<string, List<string>>();
                foreach (var panel in panels)
                {
                    var names = panel.GetLogicalDescendants().OfType<Control>()
                        .Where(c => !string.IsNullOrEmpty(c.Name))
                        .Select(c => c.Name!)
                        .OrderBy(n => n, StringComparer.Ordinal)
                        .ToList();
                    byTab[panel.Name!] = names;
                    Assert.NotEmpty(names);
                }
                namesByStyle[style] = byTab;

                var groups = panels.SelectMany(p => p.GetLogicalDescendants().OfType<Control>())
                    .Where(c => c.Classes.Contains("setting-group"))
                    .ToList();
                Assert.NotEmpty(groups);
                if (ore)
                {
                    // 子控件（壁纸选择器 / Agent 设置面板）内部仍可复用 NekoCard（OreUI 下由样式换皮），
                    // 但 Ore 设置模板自身生成的卡片与分组必须全部是 Ore 直角 Border。
                    var oreGroups = panels.SelectMany(p => p.GetLogicalDescendants().OfType<Control>())
                        .Where(c => c.Classes.Contains("ore-group"))
                        .ToList();
                    Assert.NotEmpty(oreGroups);
                    Assert.All(oreGroups, g => Assert.IsType<Border>(g));
                    Assert.DoesNotContain(panels.SelectMany(p => p.GetLogicalDescendants().OfType<NekoCard>()),
                        card => card.Classes.Contains("ore-card") || card.Classes.Contains("ore-group"));
                }
                else
                {
                    Assert.Contains(panels.SelectMany(p => p.GetLogicalDescendants()).OfType<NekoCard>(),
                        card => card.Classes.Contains("setting-group"));
                }

                search.Text = string.Empty;
                Dispatcher.UIThread.RunJobs();
                Assert.False(searchHeader.IsVisible);
            }

            foreach (var tab in TabNames)
            {
                Assert.Equal(namesByStyle["neko"][tab], namesByStyle["oreui"][tab]);
            }
        });
    }

    [Trait("Gate", "Smoke")]
    [Fact]
    public void Ore_design_switches_tabs_with_top_strip_and_updates_settings()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env("oreui");
            var view = new SettingsView();
            env.Window.Content = view;
            env.Window.Show();
            Dispatcher.UIThread.RunJobs();

            var host = view.FindControl<StackPanel>("OreTabsHost")!;
            var gameTab = view.FindControl<ToggleButton>("OreTabGame")!;
            var generalTab = view.FindControl<ToggleButton>("OreTabGeneral")!;
            var networkTab = view.FindControl<ToggleButton>("OreTabNetwork")!;
            var search = view.FindControl<TextBox>("SearchBox")!;

            Assert.True(gameTab.IsChecked);
            Assert.False(generalTab.IsChecked);

            generalTab.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.False(gameTab.IsChecked);
            Assert.True(generalTab.IsChecked);
            var general = Assert.Single(host.Children.Skip(1).Cast<StackPanel>(), p => p.IsVisible);
            Assert.Equal("GeneralPanel", general.Name);
            Assert.NotNull(general.FindControl<ToggleSwitch>("SingleInstanceToggle"));
            Assert.Empty(general.GetLogicalDescendants().OfType<NekoCard>());

            var toggle = general.FindControl<ToggleSwitch>("SingleInstanceToggle")!;
            toggle.IsChecked = !env.Settings.SingleInstance;
            Assert.Equal(toggle.IsChecked, env.Settings.SingleInstance);

            // 搜索：全部 Ore 模板都能构建，未命中的顶部标签进入 dim 态。
            search.Text = "curseforge";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(TabNames, host.Children.Skip(1).Cast<StackPanel>().Select(p => p.Name));
            Assert.DoesNotContain("dim", networkTab.Classes);
            Assert.Contains("dim", gameTab.Classes);
            Assert.Contains("dim", generalTab.Classes);
            Assert.True(host.Children.Skip(1).Cast<StackPanel>().Single(p => p.IsVisible).Name == "NetworkPanel");
            Assert.True(view.FindControl<StackPanel>("OreSearchHeader")!.IsVisible);

            search.Text = string.Empty;
            Dispatcher.UIThread.RunJobs();
            Assert.True(general.IsVisible);
            Assert.True(generalTab.IsChecked);
        });
    }

    [Theory]
    [InlineData("neko", true)]
    [InlineData("oreui", false)]
    public void Neko_only_window_effect_settings_are_hidden_in_ore_design(string style, bool expected)
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env(style);
            var view = new SettingsView();
            env.Window.Content = view;
            env.Window.Show();
            Dispatcher.UIThread.RunJobs();
            view.ShowAppearanceTab();
            Dispatcher.UIThread.RunJobs();

            var host = view.FindControl<StackPanel>(style == "oreui" ? "OreTabsHost" : "TabsHost")!;
            var panel = Assert.Single(host.Children.Skip(1).Cast<StackPanel>(), p => p.Name == "AppearancePanel");
            Assert.Equal(expected, panel.FindControl<ToggleSwitch>("PanelBlurToggle")!.IsEffectivelyVisible);
            Assert.Equal(expected, panel.FindControl<Slider>("PanelOpacitySlider")!.IsEffectivelyVisible);
            Assert.Equal(expected, panel.FindControl<Slider>("BackgroundOpacitySlider")!.IsEffectivelyVisible);
        });
    }

    [Fact]
    public void Game_proxy_card_builds_in_both_designs_and_toggles_details()
    {
        HeadlessUi.Run(() =>
        {
            foreach (var style in new[] { "neko", "oreui" })
            {
                using var env = new Env(style);
                LocalSettings settings = env.Settings;
                string oldMode = settings.GameProxyMode;
                string oldHost = settings.GameProxyHost;
                int oldPort = settings.GameProxyPort;
                string oldUser = settings.GameProxyUsername;
                string oldPassword = settings.GameProxyPassword;
                try
                {
                    settings.GameProxyMode = "system";
                    settings.GameProxyHost = string.Empty;
                    settings.GameProxyPort = 0;
                    settings.GameProxyUsername = string.Empty;
                    settings.GameProxyPassword = string.Empty;

                    var view = new SettingsView();
                    env.Window.Content = view;
                    env.Window.Show();
                    Dispatcher.UIThread.RunJobs();

                    view.FindControl<TextBox>("SearchBox")!.Text = "proxy";
                    Dispatcher.UIThread.RunJobs();

                    var host = view.FindControl<StackPanel>(style == "oreui" ? "OreTabsHost" : "TabsHost")!;
                    var panel = Assert.Single(host.Children.Skip(1).Cast<StackPanel>(), p => p.Name == "NetworkPanel");
                    var mode = panel.FindControl<ComboBox>("GameProxyModeCombo")!;
                    var details = panel.FindControl<StackPanel>("GameProxyDetailsPanel")!;
                    var hostBox = panel.FindControl<TextBox>("GameProxyHostBox")!;
                    var portBox = panel.FindControl<TextBox>("GameProxyPortBox")!;
                    var userBox = panel.FindControl<TextBox>("GameProxyUsernameBox")!;
                    var passwordBox = panel.FindControl<TextBox>("GameProxyPasswordBox")!;
                    var error = panel.FindControl<TextBlock>("GameProxyErrorText")!;

                    Assert.Equal(0, mode.SelectedIndex);
                    Assert.False(details.IsVisible);
                    Assert.False(error.IsVisible);

                    mode.SelectedIndex = 2;
                    Dispatcher.UIThread.RunJobs();
                    Assert.True(details.IsVisible);
                    Assert.Equal("http", settings.GameProxyMode);
                    Assert.True(error.IsVisible);

                    hostBox.Text = "127.0.0.1";
                    portBox.Text = "7890";
                    userBox.Text = "alice";
                    passwordBox.Text = "secret";
                    portBox.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Input.InputElement.LostFocusEvent));
                    Dispatcher.UIThread.RunJobs();
                    Assert.Equal("127.0.0.1", settings.GameProxyHost);
                    Assert.Equal(7890, settings.GameProxyPort);
                    Assert.Equal("alice", settings.GameProxyUsername);
                    Assert.Equal("secret", settings.GameProxyPassword);
                    Assert.False(error.IsVisible);

                    portBox.Text = "not-a-port";
                    portBox.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Input.InputElement.LostFocusEvent));
                    Dispatcher.UIThread.RunJobs();
                    Assert.Equal(0, settings.GameProxyPort);
                    Assert.True(error.IsVisible);

                    mode.SelectedIndex = 3;
                    Dispatcher.UIThread.RunJobs();
                    Assert.Equal("socks5", settings.GameProxyMode);
                    Assert.True(details.IsVisible);

                    mode.SelectedIndex = 1;
                    Dispatcher.UIThread.RunJobs();
                    Assert.Equal("direct", settings.GameProxyMode);
                    Assert.False(details.IsVisible);
                }
                finally
                {
                    settings.GameProxyMode = oldMode;
                    settings.GameProxyHost = oldHost;
                    settings.GameProxyPort = oldPort;
                    settings.GameProxyUsername = oldUser;
                    settings.GameProxyPassword = oldPassword;
                }
            }
        });
    }

    [Theory]
    [InlineData("neko")]
    [InlineData("oreui")]
    public void Fullscreen_backdrop_mask_toggle_is_wired_in_both_designs(string style)
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env(style);
            bool original = env.Settings.StartMenuFullscreenMask;
            try
            {
                var view = new SettingsView();
                env.Window.Content = view;
                env.Window.Show();
                Dispatcher.UIThread.RunJobs();
                view.ShowAppearanceTab();
                Dispatcher.UIThread.RunJobs();

                var host = view.FindControl<StackPanel>(style == "oreui" ? "OreTabsHost" : "TabsHost")!;
                var panel = Assert.Single(host.Children.Skip(1).Cast<StackPanel>(), p => p.Name == "AppearancePanel");
                var toggle = panel.FindControl<ToggleSwitch>("StartMenuFullscreenMaskToggle")!;

                Assert.Equal(original, toggle.IsChecked);
                toggle.IsChecked = !original;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(!original, env.Settings.StartMenuFullscreenMask);

                toggle.IsChecked = original;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(original, env.Settings.StartMenuFullscreenMask);
            }
            finally
            {
                env.Settings.StartMenuFullscreenMask = original;
            }
        });
    }
}
