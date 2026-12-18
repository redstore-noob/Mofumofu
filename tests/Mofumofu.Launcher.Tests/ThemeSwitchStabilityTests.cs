using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Wallpaper;
using Mofumofu.Launcher.Views;
using NekoUI.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 界面风格热切换回归：NekoUI ↔ OreUI 切换会换掉自定义控件的 ControlTheme 并重建模板，
/// 内容容器里的控件（如工具页里的 ToggleSwitch）不能在模板重建的空窗期丢掉隐式主题，
/// 否则 Avalonia 会套上缺少 PART_MovingKnobs 的兜底模板，下一次测量直接抛 KeyNotFoundException。
/// </summary>
public class ThemeSwitchStabilityTests
{
    private static void WithSettings(Action<string> run)
    {
        var settings = LocalSettings.Current;
        string originalStyle = settings.UiStyle;
        string originalTheme = settings.Theme;
        string oldRoot = YamlRead.DataRoot;
        string root = Path.Combine(AppContext.BaseDirectory, "test-data", "theme-switch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            YamlRead.DataRoot = root;
            YamlRead.SetPrimaryGameDirectory(Directory.CreateDirectory(Path.Combine(root, "game")).FullName);
            run(root);
        }
        finally
        {
            settings.UiStyle = originalStyle;
            settings.Theme = originalTheme;
            ThemeManager.Apply(originalTheme, settings.AccentColor);
            YamlRead.DataRoot = oldRoot;
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void RoundTripThemeSwitchInsideNekoSideViewKeepsToggleSwitchAlive()
    {
        HeadlessUi.Run(() => WithSettings(_ =>
        {
            var settings = LocalSettings.Current;
            settings.Theme = "dark";
            settings.UiStyle = "neko";
            ThemeManager.Apply("dark", "klein");

            var host = new Grid();
            host.Children.Add(new ToggleSwitch { IsChecked = true });
            var side = new NekoSideView();
            side.Items.Add(new NekoSideViewItem { Header = "t", Content = host });
            side.SelectedIndex = 0;
            var window = new Window { Width = 500, Height = 400, Content = side };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            ToggleSwitch Toggle() => window.GetVisualDescendants().OfType<ToggleSwitch>().Single();
            string Names() => string.Join(",", Toggle().GetVisualDescendants().OfType<Control>()
                .Where(c => !string.IsNullOrEmpty(c.Name)).Select(c => c.Name));
            void Pump()
            {
                Dispatcher.UIThread.RunJobs();
                window.Measure(new Size(500, 400));
                window.Arrange(new Rect(0, 0, 500, 400));
                Dispatcher.UIThread.RunJobs();
            }

            Assert.Contains("PART_MovingKnobs", Names());

            settings.UiStyle = "oreui";
            ThemeManager.Apply("dark", "klein");
            Pump();
            Assert.Contains("PART_MovingKnobs", Names());

            settings.UiStyle = "neko";
            ThemeManager.Apply("dark", "klein");
            Pump();
            Assert.Contains("PART_MovingKnobs", Names());

            window.Close();
        }));
    }

    [Fact]
    public void RoundTripThemeSwitchInsideNekoTabControlKeepsToggleSwitchAlive()
    {
        HeadlessUi.Run(() => WithSettings(_ =>
        {
            var settings = LocalSettings.Current;
            settings.Theme = "dark";
            settings.UiStyle = "neko";
            ThemeManager.Apply("dark", "klein");

            var host = new Grid();
            host.Children.Add(new ToggleSwitch { IsChecked = true });
            var tabs = new NekoTabControl();
            tabs.Items.Add(new TabItem { Header = "t", Content = host });
            tabs.SelectedIndex = 0;
            var window = new Window { Width = 500, Height = 400, Content = tabs };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            ToggleSwitch Toggle() => window.GetVisualDescendants().OfType<ToggleSwitch>().Single();
            string Names() => string.Join(",", Toggle().GetVisualDescendants().OfType<Control>()
                .Where(c => !string.IsNullOrEmpty(c.Name)).Select(c => c.Name));
            void Pump()
            {
                Dispatcher.UIThread.RunJobs();
                window.Measure(new Size(500, 400));
                window.Arrange(new Rect(0, 0, 500, 400));
                Dispatcher.UIThread.RunJobs();
            }

            Assert.Contains("PART_MovingKnobs", Names());

            settings.UiStyle = "oreui";
            ThemeManager.Apply("dark", "klein");
            Pump();
            Assert.Contains("PART_MovingKnobs", Names());

            settings.UiStyle = "neko";
            ThemeManager.Apply("dark", "klein");
            Pump();
            Assert.Contains("PART_MovingKnobs", Names());

            window.Close();
        }));
    }

    [Fact]
    public void SwitchingUiStyleWithToolPageOpenDoesNotCrash()
    {
        HeadlessUi.Run(() => WithSettings(_ =>
        {
            var settings = LocalSettings.Current;
            string originalClose = settings.CloseAction;
            string originalTool = settings.CreatorToolId;
            bool suspended = UiAnimations.Suspended;
            bool windowActive = UiAnimations.WindowActive;
            bool animations = UiAnimations.Enabled;
            WallpaperSettings wp = WallpaperService.Instance.Settings;
            bool wEnabled = wp.Enabled;
            string wMode = wp.Mode;
            MainWindow? window = null;
            try
            {
                UiAnimations.Suspended = false;
                wp.Enabled = false;
                wp.Mode = WallpaperModes.None;
                settings.CloseAction = "exit";
                settings.Theme = "dark";
                settings.UiStyle = "neko";
                settings.CreatorToolId = "gradient";
                ThemeManager.Apply("dark", "klein");

                window = new MainWindow { AnimationsEnabled = false, Width = 1400, Height = 900 };
                window.Show();
                Dispatcher.UIThread.RunJobs();
                window.Navigate("creator");
                Dispatcher.UIThread.RunJobs();
                for (int i = 0; i < 30; i++) Dispatcher.UIThread.RunJobs();

                void Pump()
                {
                    for (int i = 0; i < 3; i++) Dispatcher.UIThread.RunJobs();
                    window!.Measure(new Size(1400, 900));
                    window.Arrange(new Rect(0, 0, 1400, 900));
                    for (int i = 0; i < 3; i++) Dispatcher.UIThread.RunJobs();
                }

                void OpenGradientAndAssertToggles()
                {
                    Pump();

                    var pages = (Dictionary<string, Control>)typeof(MainWindow)
                        .GetField("_pageCache", BindingFlags.NonPublic | BindingFlags.Instance)!
                        .GetValue(window)!;
                    var creator = Assert.IsType<CreatorView>(pages["creator"]);
                    // 风格切换会释放并重建内置页面，重建后先回到工具列表页，再打开独立工具页
                    Assert.True(creator.FindControl<Grid>("ListView")!.IsVisible);
                    creator.OpenToolById("gradient");
                    Pump();

                    var toggles = window.GetVisualDescendants().OfType<ToggleSwitch>().ToList();
                    Assert.NotEmpty(toggles);
                    Assert.All(toggles, t =>
                        Assert.Contains(t.GetVisualDescendants().OfType<Control>(), c => c.Name == "PART_MovingKnobs"));
                }

                OpenGradientAndAssertToggles();

                settings.UiStyle = "oreui";
                ThemeManager.Apply("dark", "klein");
                OpenGradientAndAssertToggles();

                settings.UiStyle = "neko";
                ThemeManager.Apply("dark", "klein");
                OpenGradientAndAssertToggles();
            }
            finally
            {
                window?.Close();
                Dispatcher.UIThread.RunJobs();
                UiAnimations.WindowActive = windowActive;
                UiAnimations.Enabled = animations;
                UiAnimations.Suspended = suspended;
                wp.Enabled = wEnabled;
                wp.Mode = wMode;
                settings.CloseAction = originalClose;
                settings.CreatorToolId = originalTool;
            }
        }));
    }
}
