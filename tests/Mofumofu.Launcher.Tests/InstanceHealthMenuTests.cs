using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using MofuCore.Config;
using MofuCore.Tools;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using Xunit;
using static Mofumofu.Launcher.Tests.InstancesPageFixture;

namespace Mofumofu.Launcher.Tests;

[Trait("Category", "UI")]
public sealed class InstanceHealthMenuTests
{
    [Fact]
    public void Clicking_health_passes_the_selected_instance_report_to_the_shell()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            using var folders = new MinecraftFolders();
            int previousTab = LocalSettings.Current.InstancesActiveTab;
            string previousSelection = LocalSettings.Current.SelectedInstanceId;
            LocalSettings.Current.InstancesActiveTab = 0;
            LocalSettings.Current.SelectedInstanceId = "one";
            var view = new InstancesView
            {
                HealthInspector = request => new InstanceHealthReport { Request = request }
            };
            var window = new Window { Width = 1100, Height = 720, Content = view };
            InstanceHealthDialogContent? result = null;
            Control? resultAnchor = null;
            string? failure = null;
            void RecordFailure(string message) => failure = message;
            void RecordResult(string title, object content, Control? anchor)
            {
                if (content is InstanceHealthDialogContent report)
                {
                    result = report;
                    resultAnchor = anchor;
                }
            }

            Shell.DialogRequested += RecordResult;
            Shell.ToastRequested += RecordFailure;
            try
            {
                Show(window);
                PumpUntil(() => view.CurrentInstanceId == "one", "实例列表未选中测试实例。");
                var button = view.FindControl<Button>("InstanceHealthButton")!;
                Assert.True(button.IsEnabled);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                PumpUntil(() => result is not null || failure is not null, "体检未向 Shell 交付报告。");
                Assert.True(result is not null, failure);
                Assert.Equal("one", result!.Report.Request.InstanceId);
                Assert.Same(button, resultAnchor);
                Assert.True(button.IsEnabled);
            }
            finally
            {
                Shell.DialogRequested -= RecordResult;
                Shell.ToastRequested -= RecordFailure;
                window.Close();
                Dispatcher.UIThread.RunJobs();
                LocalSettings.Current.InstancesActiveTab = previousTab;
                LocalSettings.Current.SelectedInstanceId = previousSelection;
            }
        });
    }
}
