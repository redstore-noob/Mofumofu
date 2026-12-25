using System;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using MofuCore.Config;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using Xunit;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 「省内存渲染」是 opt-in 设置：默认关闭（保持 ANGLE 的 GPU 渲染），
/// 打开后启动时只选 Software 后端；设置页两条模板都要能切换并写回 LocalSettings。
/// </summary>
[Collection("AgentSettings")]
public sealed class SoftwareRenderingSettingsTests
{
    [Fact]
    public void Software_rendering_defaults_to_false_and_survives_a_yaml_round_trip()
    {
        Assert.False(new LocalSettings().SoftwareRendering);
        Assert.False(LocalSettings.DeserializeFromYaml("Theme: light\nLanguage: en-US\n").SoftwareRendering);

        string yaml = LocalSettings.SerializeToYaml(new LocalSettings { SoftwareRendering = true });
        Assert.Contains("SoftwareRendering: true", yaml);
        Assert.True(LocalSettings.DeserializeFromYaml(yaml).SoftwareRendering);
    }

    [Fact]
    public void Rendering_modes_keep_angle_by_default_and_use_only_software_when_opted_in()
    {
        Assert.Equal(
            new[] { Win32RenderingMode.AngleEgl, Win32RenderingMode.Wgl, Win32RenderingMode.Software },
            Program.ResolveRenderingModes(softwareRendering: false));
        Assert.Equal(new[] { Win32RenderingMode.Software }, Program.ResolveRenderingModes(softwareRendering: true));
    }

    [Fact]
    [Trait("Category", "UI")]
    public void Software_rendering_toggle_writes_the_setting_in_both_designs()
    {
        HeadlessUi.Run(() =>
        {
            string oldRoot = YamlRead.DataRoot;
            string oldStyle = LocalSettings.Current.UiStyle;
            string oldTheme = LocalSettings.Current.Theme;
            string oldLanguage = LocalSettings.Current.Language;
            bool oldSuppress = LocalSettings.SuppressPersistence;
            bool oldSoftware = LocalSettings.Current.SoftwareRendering;
            int oldTab = LocalSettings.Current.SettingsActiveTab;

            string root = Path.Combine(AppContext.BaseDirectory, "test-data", "software-rendering-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            YamlRead.DataRoot = root;
            try
            {
                LocalSettings.SuppressPersistence = true;
                L.SetLanguage("zh-CN");
                LocalSettings.Current.Language = "zh-CN";
                foreach (string style in new[] { "neko", "oreui" })
                {
                    LocalSettings.Current.UiStyle = style;
                    LocalSettings.Current.SettingsActiveTab = 0;
                    LocalSettings.Current.SoftwareRendering = false;
                    ThemeManager.Apply("dark", LocalSettings.Current.AccentColor);

                    var window = new Window { Width = 1400, Height = 900 };
                    try
                    {
                        var view = new SettingsView();
                        window.Content = view;
                        window.Show();
                        Dispatcher.UIThread.RunJobs();
                        view.ShowGeneralTab();
                        Dispatcher.UIThread.RunJobs();

                        var host = view.FindControl<StackPanel>(style == "oreui" ? "OreTabsHost" : "TabsHost")!;
                        var general = Assert.Single(host.Children.Skip(1).Cast<StackPanel>(), p => p.Name == "GeneralPanel");
                        var toggle = Assert.Single(general.GetLogicalDescendants().OfType<ToggleSwitch>(),
                            t => t.Name == "SoftwareRenderingToggle");
                        Assert.False(toggle.IsChecked);

                        toggle.IsChecked = true;
                        Dispatcher.UIThread.RunJobs();
                        Assert.True(LocalSettings.Current.SoftwareRendering);

                        toggle.IsChecked = false;
                        Dispatcher.UIThread.RunJobs();
                        Assert.False(LocalSettings.Current.SoftwareRendering);
                    }
                    finally
                    {
                        window.Close();
                        Dispatcher.UIThread.RunJobs();
                    }
                }
            }
            finally
            {
                L.SetLanguage(oldLanguage);
                LocalSettings.Current.Language = oldLanguage;
                LocalSettings.Current.UiStyle = oldStyle;
                LocalSettings.Current.Theme = oldTheme;
                LocalSettings.Current.SettingsActiveTab = oldTab;
                LocalSettings.Current.SoftwareRendering = oldSoftware;
                LocalSettings.SuppressPersistence = oldSuppress;
                ThemeManager.Apply(oldTheme, LocalSettings.Current.AccentColor);
                YamlRead.DataRoot = oldRoot;
                try { Directory.Delete(root, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        });
    }
}
