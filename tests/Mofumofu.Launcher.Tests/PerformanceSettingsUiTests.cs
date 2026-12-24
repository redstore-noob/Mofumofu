using System;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using MofuCore.Config;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using NekoUI.Controls;
using Xunit;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 设置页的「性能策略」只提供三档，并且选中后立即套用到动效策略。
/// NekoUI / OreUI 两套模板各有一份下拉，必须同步修改。
/// </summary>
[Collection("AgentSettings")]
[Trait("Category", "UI")]
public sealed class PerformanceSettingsUiTests
{
    [Fact]
    public void Settings_offer_exactly_three_profiles_in_both_designs_and_apply_the_choice()
    {
        HeadlessUi.Run(() =>
        {
            string oldRoot = YamlRead.DataRoot;
            string oldStyle = LocalSettings.Current.UiStyle;
            string oldTheme = LocalSettings.Current.Theme;
            string oldLanguage = LocalSettings.Current.Language;
            string oldProfileSetting = LocalSettings.Current.PerformanceProfile;
            bool oldSuppress = LocalSettings.SuppressPersistence;
            bool oldUiAnimations = LocalSettings.Current.UiAnimations;
            bool oldWindowAnimations = LocalSettings.Current.WindowAnimations;
            int oldTab = LocalSettings.Current.SettingsActiveTab;
            PerformanceProfile oldProfile = PerformancePolicy.Profile;
            bool oldGlobalAnimations = NekoWindow.GlobalAnimationsEnabled;
            bool? oldMemoryOverride = PerformancePolicy.MemoryPressureOverride;
            int? oldPageOverride = PerformancePolicy.PageCacheBudgetOverride;
            bool oldSuspended = UiAnimations.Suspended;
            bool oldWindowActive = UiAnimations.WindowActive;

            // 有效开关受策略与挂起影响；先短暂放开再读回用户的原始开关，finally 里原样恢复。
            UiAnimations.Suspended = false;
            UiAnimations.WindowActive = true;
            PerformancePolicy.SetProfile(PerformanceProfile.Beautiful, persist: false);
            bool oldRawEnabled = UiAnimations.Enabled;
            PerformancePolicy.SetProfile(oldProfile, persist: false);
            UiAnimations.Suspended = oldSuspended;

            string root = Path.Combine(AppContext.BaseDirectory, "test-data", "perf-settings-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            YamlRead.DataRoot = root;
            try
            {
                LocalSettings.SuppressPersistence = true;
                PerformancePolicy.MemoryPressureOverride = false;
                PerformancePolicy.PageCacheBudgetOverride = null;
                UiAnimations.Suspended = false;
                UiAnimations.WindowActive = true;
                LocalSettings.Current.UiAnimations = true;
                LocalSettings.Current.WindowAnimations = true;
                UiAnimations.Enabled = true;
                L.SetLanguage("zh-CN");
                LocalSettings.Current.Language = "zh-CN";
                foreach (string style in new[] { "neko", "oreui" })
                {
                    LocalSettings.Current.UiStyle = style;
                    LocalSettings.Current.SettingsActiveTab = 0;
                    PerformancePolicy.SetProfile(PerformanceProfile.Beautiful, persist: false);
                    LocalSettings.Current.PerformanceProfile = "Beautiful";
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
                        var combo = Assert.Single(general.GetLogicalDescendants().OfType<ComboBox>(),
                            c => c.Name == "PerformanceProfileCombo");
                        Assert.Equal(3, combo.ItemCount);
                        Assert.Equal(0, combo.SelectedIndex);

                        combo.SelectedIndex = 1;
                        Dispatcher.UIThread.RunJobs();
                        Assert.Equal(PerformanceProfile.Off, PerformancePolicy.Profile);
                        Assert.False(PerformancePolicy.AnimationsAllowed);
                        Assert.False(UiAnimations.Enabled);
                        Assert.Equal("Off", LocalSettings.Current.PerformanceProfile);

                        combo.SelectedIndex = 2;
                        Dispatcher.UIThread.RunJobs();
                        Assert.Equal(PerformanceProfile.Dynamic, PerformancePolicy.Profile);
                        Assert.Equal("Dynamic", LocalSettings.Current.PerformanceProfile);
                        Assert.True(UiAnimations.Enabled);
                        PerformancePolicy.EnterGameSession();
                        Assert.False(UiAnimations.Enabled);
                        PerformancePolicy.LeaveGameSession();
                        Assert.True(UiAnimations.Enabled);

                        combo.SelectedIndex = 0;
                        Dispatcher.UIThread.RunJobs();
                        Assert.Equal(PerformanceProfile.Beautiful, PerformancePolicy.Profile);
                        Assert.Equal("Beautiful", LocalSettings.Current.PerformanceProfile);
                        Assert.True(UiAnimations.Enabled);
                    }
                    finally
                    {
                        if (PerformancePolicy.GameSessionActive) PerformancePolicy.LeaveGameSession();
                        window.Close();
                        Dispatcher.UIThread.RunJobs();
                    }
                }
            }
            finally
            {
                if (PerformancePolicy.GameSessionActive) PerformancePolicy.LeaveGameSession();
                PerformancePolicy.MemoryPressureOverride = oldMemoryOverride;
                PerformancePolicy.PageCacheBudgetOverride = oldPageOverride;
                UiAnimations.Suspended = false;
                PerformancePolicy.SetProfile(PerformanceProfile.Beautiful, persist: false);
                UiAnimations.Enabled = oldRawEnabled;
                UiAnimations.WindowActive = oldWindowActive;
                UiAnimations.Suspended = oldSuspended;
                LocalSettings.Current.UiAnimations = oldUiAnimations;
                LocalSettings.Current.WindowAnimations = oldWindowAnimations;
                PerformancePolicy.SetProfile(oldProfile, persist: false);
                LocalSettings.Current.PerformanceProfile = oldProfileSetting;
                NekoWindow.GlobalAnimationsEnabled = oldGlobalAnimations;
                L.SetLanguage(oldLanguage);
                LocalSettings.Current.Language = oldLanguage;
                LocalSettings.Current.UiStyle = oldStyle;
                LocalSettings.Current.Theme = oldTheme;
                LocalSettings.Current.SettingsActiveTab = oldTab;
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
