using System.Threading.Tasks;
using Avalonia.Threading;
using Mofumofu.Launcher.Services;
using Xunit;

namespace Mofumofu.Launcher.Tests;

[Collection("AgentSettings")]
[Trait("Category", "UI")]
[Trait("Gate", "Smoke")]
public sealed class LaunchBarThreadingTests
{
    [Fact]
    public void Background_refresh_is_dispatched_to_the_window_thread()
    {
        HeadlessUi.Run(() =>
        {
            bool suspended = UiAnimations.Suspended;
            bool windowActive = UiAnimations.WindowActive;
            UiAnimations.Suspended = false;
            bool animations = UiAnimations.Enabled;
            string closeAction = LocalSettings.Current.CloseAction;
            var window = new MainWindow();
            try
            {
                LocalSettings.Current.CloseAction = "exit";
                window.Show();
                Dispatcher.UIThread.RunJobs();
                Task.Run(LaunchBarRefresh.Request).GetAwaiter().GetResult();
                Dispatcher.UIThread.RunJobs();
            }
            finally
            {
                window.Close();
                LocalSettings.Current.CloseAction = closeAction;
                UiAnimations.WindowActive = windowActive;
                UiAnimations.Enabled = animations;
                UiAnimations.Suspended = suspended;
            }
        });
    }
}
