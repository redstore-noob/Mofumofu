using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using Mofumofu.Launcher.Services;
using Xunit;

namespace Mofumofu.Launcher.Tests;

[Collection("AgentSettings")]
[Trait("Category", "UI")]
public sealed class StartBarAccountPreloadTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Uses_ready_snapshot_or_updates_after_the_window_is_constructed(bool ready)
    {
        HeadlessUi.Run(() =>
        {
            var settings = LocalSettings.Current;
            string priorAccount = settings.SelectedAccountName;
            string priorClose = settings.CloseAction;
            bool priorSuppression = LocalSettings.SuppressPersistence;
            bool suspended = UiAnimations.Suspended;
            bool windowActive = UiAnimations.WindowActive;
            UiAnimations.Suspended = false;
            bool animations = UiAnimations.Enabled;
            MainWindow? window = null;
            try
            {
                LocalSettings.SuppressPersistence = true;
                settings.CloseAction = "exit";
                if (!GameState.HasSelectedAccount) settings.SelectedAccountName = "PreloadTestAccount";
                string selected = GameState.SelectedAccount;
                var preload = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (ready) preload.SetResult([selected]);

                window = new MainWindow(preload.Task);
                var chip = window.FindControl<TextBlock>("AccountChipName")!;
                if (!ready)
                {
                    Assert.False(preload.Task.IsCompleted);
                    Assert.NotEqual(selected, chip.Text);
                    preload.SetResult([selected]);
                    var elapsed = Stopwatch.StartNew();
                    while (chip.Text != selected && elapsed.Elapsed < TimeSpan.FromSeconds(5))
                    {
                        Dispatcher.UIThread.RunJobs();
                        if (chip.Text != selected) Thread.Sleep(10);
                    }
                }
                Assert.Equal(selected, chip.Text);
            }
            finally
            {
                window?.Close();
                settings.SelectedAccountName = priorAccount;
                settings.CloseAction = priorClose;
                LocalSettings.SuppressPersistence = priorSuppression;
                UiAnimations.WindowActive = windowActive;
                UiAnimations.Enabled = animations;
                UiAnimations.Suspended = suspended;
            }
        });
    }
}
