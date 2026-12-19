using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using Mofumofu.Launcher.Services;
using Xunit;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 账号删除彻底性的开始栏回归：凭据库里已经没有的账号，
/// 绝不能因为「游戏状态还记着它」就被重新加回芯片 / 选择列表（幽灵账号）。
/// </summary>
[Collection("AgentSettings")]
[Trait("Category", "UI")]
[Trait("Gate", "Smoke")]
public sealed class StartBarDeletedAccountTests
{
    [Fact]
    public void Deleted_selected_account_falls_back_to_existing_one()
    {
        RunWithMainWindow(
            snapshot: new[] { "SurvivorAccount" },
            assert: (chip, window) =>
            {
                Assert.Equal("SurvivorAccount", chip.Text);
                Assert.Equal("SurvivorAccount", GameState.SelectedAccount);
            });
    }

    [Fact]
    public void Deleted_last_account_clears_chip_and_state()
    {
        RunWithMainWindow(
            snapshot: Array.Empty<string>(),
            assert: (chip, window) =>
            {
                Assert.Equal(L.T("Shell.StartBar.NoAccount", "未选择账号"), chip.Text);
                Assert.False(GameState.HasSelectedAccount);
            });
    }

    private static void RunWithMainWindow(IReadOnlyList<string> snapshot, Action<TextBlock, MainWindow> assert)
    {
        HeadlessUi.Run(() =>
        {
            var settings = LocalSettings.Current;
            string priorAccount = settings.SelectedAccountName;
            string priorClose = settings.CloseAction;
            bool priorSuppression = LocalSettings.SuppressPersistence;
            bool priorHadAccount = GameState.HasSelectedAccount;
            string priorSelected = GameState.SelectedAccount;
            bool suspended = UiAnimations.Suspended;
            bool windowActive = UiAnimations.WindowActive;
            UiAnimations.Suspended = false;
            bool animations = UiAnimations.Enabled;
            MainWindow? window = null;
            try
            {
                LocalSettings.SuppressPersistence = true;
                settings.CloseAction = "exit";

                // 模拟「账号已被删除，但游戏状态还记着它」：
                // 本地设置已清空（删除流程会清），GameState 却残留着已删账号名；
                // 快照（凭据库）里只有别的账号 / 空无一物。
                settings.SelectedAccountName = string.Empty;
                GameState.SetAccount("DeletedAccount");

                window = new MainWindow(Task.FromResult(snapshot));
                var chip = window.FindControl<TextBlock>("AccountChipName")!;

                var elapsed = Stopwatch.StartNew();
                while (chip.Text == "DeletedAccount" && elapsed.Elapsed < TimeSpan.FromSeconds(5))
                {
                    Dispatcher.UIThread.RunJobs();
                    if (chip.Text == "DeletedAccount") Thread.Sleep(10);
                }

                Assert.NotEqual("DeletedAccount", chip.Text);
                assert(chip, window);
            }
            finally
            {
                window?.Close();
                settings.SelectedAccountName = priorAccount;
                settings.CloseAction = priorClose;
                LocalSettings.SuppressPersistence = priorSuppression;
                if (priorHadAccount) GameState.SetAccount(priorSelected);
                else GameState.ClearAccount();
                UiAnimations.WindowActive = windowActive;
                UiAnimations.Enabled = animations;
                UiAnimations.Suspended = suspended;
            }
        });
    }
}