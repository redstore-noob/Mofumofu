using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using MofuCore.Config;
using Mofumofu.Launcher.Services;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 下载任务接线回归：未完成任务落盘 / 完成与取消后从待恢复清单移除；意外退出后恢复占位卡并由处理者接续；
/// 暂停中的任务被取消时能唤醒下载线程并执行登记的文件清理；测试复位后恢复闸门要能再次工作。
/// 全部跑在无头 UI 线程上（任务服务会同步/异步派发通知）。
/// </summary>
[Collection("AgentSettings")]
public sealed class DownloadTaskWiringTests : IDisposable
{
    private readonly string _root;
    private readonly string _previousDataRoot;
    private readonly bool _previousSuppress;

    public DownloadTaskWiringTests()
    {
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "download-wiring-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _previousDataRoot = YamlRead.DataRoot;
        _previousSuppress = LocalSettings.SuppressPersistence;
        YamlRead.DataRoot = _root;
        LocalSettings.SuppressPersistence = true;
        DownloadTaskService.ResetForTests();
    }

    public void Dispose()
    {
        DownloadTaskService.ResetForTests();
        LocalSettings.SuppressPersistence = _previousSuppress;
        YamlRead.DataRoot = _previousDataRoot;
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void Pump() => Dispatcher.UIThread.RunJobs();

    private static void WaitFor(Func<bool> condition, int timeoutMs = 6000)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline) Assert.Fail("等待下载任务状态变化超时");
            Pump();
            Thread.Sleep(10);
        }
    }

    [Fact]
    public void Unfinished_resumable_task_is_persisted_and_removed_from_the_store_on_completion()
    {
        HeadlessUi.Run(() =>
        {
            DownloadTaskService.ResetForTests();
            var added = new List<DownloadTaskSnapshot>();
            DownloadTaskService.Added += snapshot => added.Add(snapshot);

            DownloadTaskHandle resumeTask = DownloadTaskService.Start("Install MC", "准备下载", canPause: true,
                new DownloadTaskResume("minecraft-install", "{\"VersionId\":\"1.21.4\"}"));
            Assert.Single(added);
            Assert.Equal("Install MC", added[0].Title);

            PersistedDownloadTask persisted = Assert.Single(DownloadTaskStore.Load());
            Assert.Equal("Install MC", persisted.Title);
            Assert.Equal("minecraft-install", persisted.ResumeKind);
            Assert.Equal("{\"VersionId\":\"1.21.4\"}", persisted.ResumePayload);

            // 没有续传描述的任务（例如拖入整合包）不进入「上次退出未完成」清单。
            DownloadTaskHandle ephemeral = DownloadTaskService.Start("No Resume", "即时安装");
            Assert.Single(DownloadTaskStore.Load());
            ephemeral.Complete("done");
            Assert.Single(DownloadTaskStore.Load());

            resumeTask.Complete("done");
            Assert.Empty(DownloadTaskStore.Load());
            Assert.Equal(DownloadTaskState.Done,
                DownloadTaskService.Snapshots.Single(snapshot => snapshot.Id == resumeTask.Id).State);
        });
    }

    [Fact]
    public void Cancelling_a_task_removes_its_persisted_record_and_ignores_late_progress()
    {
        HeadlessUi.Run(() =>
        {
            DownloadTaskService.ResetForTests();
            string kind = "test-cancel-" + Guid.NewGuid().ToString("N");
            DownloadTaskHandle task = DownloadTaskService.Start("Cancel Me", "准备下载", canPause: true,
                new DownloadTaskResume(kind, "payload"));
            Assert.Single(DownloadTaskStore.Load());

            Assert.True(DownloadTaskService.TryCancel(task.Id));
            task.Report(99, "迟到的进度");

            DownloadTaskSnapshot snapshot = Assert.Single(DownloadTaskService.Snapshots);
            Assert.Equal(DownloadTaskState.Cancelled, snapshot.State);
            Assert.NotEqual(99, snapshot.Percent);
            Assert.Empty(DownloadTaskStore.Load());
        });
    }

    [Fact]
    public void Restored_placeholder_resumes_through_the_registered_handler_and_is_removed()
    {
        HeadlessUi.Run(() =>
        {
            DownloadTaskService.ResetForTests();
            string kind = "test-resume-" + Guid.NewGuid().ToString("N");
            DownloadTaskService.Start("Resume Me", "detail", canPause: true, new DownloadTaskResume(kind, "payload-42"));

            // 模拟进程意外退出：内存任务清空，但落盘的未完成记录仍在。
            DownloadTaskService.ResetForTests();
            Assert.Single(DownloadTaskStore.Load());

            string? received = null;
            DownloadTaskService.RegisterResumeHandler(kind, payload =>
            {
                received = payload;
                return Task.CompletedTask;
            });

            Assert.Equal(1, DownloadTaskService.Restore());
            Assert.Equal(0, DownloadTaskService.Restore());

            DownloadTaskSnapshot restored = Assert.Single(DownloadTaskService.Snapshots);
            Assert.True(restored.IsRestored);
            Assert.Equal(DownloadTaskState.Paused, restored.State);
            Assert.True(restored.CanPause);
            Assert.Equal("Resume Me", restored.Title);

            Assert.True(DownloadTaskService.TrySetPaused(restored.Id, paused: false));
            WaitFor(() => received == "payload-42");
            WaitFor(() => DownloadTaskService.Snapshots.Count == 0);
            Assert.Empty(DownloadTaskStore.Load());
        });
    }

    [Fact]
    public void Resume_failure_before_task_creation_remains_visible()
    {
        HeadlessUi.Run(() =>
        {
            string kind = "test-resume-failure-" + Guid.NewGuid().ToString("N");
            DownloadTaskService.Start("Resume Failure", "detail", true, new DownloadTaskResume(kind, "payload"));
            DownloadTaskService.ResetForTests();
            DownloadTaskService.RegisterResumeHandler(kind, _ => throw new InvalidOperationException("network unavailable"));
            Assert.Equal(1, DownloadTaskService.Restore());
            var restored = Assert.Single(DownloadTaskService.Snapshots);
            Assert.True(DownloadTaskService.TrySetPaused(restored.Id, false));
            WaitFor(() => DownloadTaskService.Snapshots.Any(item => item.Detail.Contains("network unavailable")));
            Assert.Contains(DownloadTaskService.Snapshots, item => item.State == DownloadTaskState.Paused && item.CanPause && item.Detail.Contains("network unavailable"));
            Assert.Single(DownloadTaskStore.Load());
        });
    }

    [Fact]
    public void Resume_hands_off_persistence_to_the_new_task()
    {
        HeadlessUi.Run(() =>
        {
            string kind = "test-handoff-" + Guid.NewGuid().ToString("N");
            DownloadTaskService.Start("Original", "detail", true, new DownloadTaskResume(kind, "payload"));
            DownloadTaskService.ResetForTests();
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            DownloadTaskService.RegisterResumeHandler(kind, async _ =>
            {
                var next = DownloadTaskService.Start("Replacement", "detail", true, new DownloadTaskResume(kind, "payload"));
                await finish.Task;
                next.Complete();
            });
            Assert.Equal(1, DownloadTaskService.Restore());
            var restored = Assert.Single(DownloadTaskService.Snapshots);
            Assert.True(DownloadTaskService.TrySetPaused(restored.Id, false));
            WaitFor(() => DownloadTaskService.Snapshots.Any(item => item.Title == "Replacement"));
            Assert.Equal("Replacement", Assert.Single(DownloadTaskStore.Load()).Title);
            finish.SetResult();
            WaitFor(() => DownloadTaskService.Snapshots.Any(item => item.Title == "Replacement" && item.State == DownloadTaskState.Done));
        });
    }

    [Fact]
    public void ResetForTests_clears_the_restore_gate_so_the_store_can_be_restored_again()
    {
        HeadlessUi.Run(() =>
        {
            DownloadTaskService.ResetForTests();
            string kind = "test-restore-again-" + Guid.NewGuid().ToString("N");
            DownloadTaskService.RegisterResumeHandler(kind, _ => Task.CompletedTask);
            DownloadTaskService.Start("Restore Again", "detail", canPause: true, new DownloadTaskResume(kind, "payload"));
            DownloadTaskService.ResetForTests(); // 模拟进程重启：只保留落盘记录

            Assert.Equal(1, DownloadTaskService.Restore());
            Assert.Equal(0, DownloadTaskService.Restore());

            // 复位后（模拟下一次重启）同一进程内必须还能从同一份落盘记录恢复出占位卡。
            DownloadTaskService.ResetForTests();
            Assert.Equal(1, DownloadTaskService.Restore());

            DownloadTaskSnapshot restored = Assert.Single(DownloadTaskService.Snapshots);
            Assert.True(restored.IsRestored);
            Assert.True(DownloadTaskService.TryCancel(restored.Id));
            Assert.Empty(DownloadTaskStore.Load());
        });
    }

    [Fact]
    public void Cancelling_a_paused_task_wakes_the_paused_downloader_and_cleans_registered_paths()
    {
        HeadlessUi.Run(() =>
        {
            DownloadTaskService.ResetForTests();
            string directory = Path.Combine(_root, "cleanup-target");
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "partial.bin"), "partial");

            string kind = "test-paused-cancel-" + Guid.NewGuid().ToString("N");
            DownloadTaskHandle task = DownloadTaskService.Start("Paused Cancel", "准备下载", canPause: true,
                new DownloadTaskResume(kind, "payload"));
            task.RegisterCleanup(directory);

            Assert.True(DownloadTaskService.TrySetPaused(task.Id, paused: true));
            Assert.Equal(DownloadTaskState.Paused,
                DownloadTaskService.Snapshots.Single(snapshot => snapshot.Id == task.Id).State);

            // 下载线程此刻正阻塞在暂停闸门上。
            Task gateWait = task.Gate.WaitAsync(task.Token);
            Assert.False(gateWait.IsCompleted);

            Assert.True(DownloadTaskService.TryCancel(task.Id));
            bool gateCompleted;
            try
            {
                gateCompleted = gateWait.Wait(TimeSpan.FromSeconds(3));
            }
            catch (AggregateException)
            {
                // 取消令牌让等待以 TaskCanceledException 结束，也算正常退出等待。
                gateCompleted = true;
            }
            Assert.True(gateCompleted, "取消暂停中的任务后，暂停闸门必须恢复并让下载线程退出等待");
            if (gateWait.IsFaulted) Assert.IsAssignableFrom<OperationCanceledException>(gateWait.Exception!.InnerException);
            Assert.Equal(DownloadTaskState.Cancelled,
                DownloadTaskService.Snapshots.Single(snapshot => snapshot.Id == task.Id).State);

            // 下载循环在取消异常里确认退出 → 立即清理已登记的文件，不必等 1.5s 兜底。
            task.MarkCancelled();
            WaitFor(() => !Directory.Exists(directory));
            Assert.Empty(DownloadTaskStore.Load());
        });
    }

    [Fact]
    public void Cancelling_a_paused_task_still_cleans_up_via_the_fallback_when_the_downloader_never_confirms()
    {
        HeadlessUi.Run(() =>
        {
            DownloadTaskService.ResetForTests();
            string directory = Path.Combine(_root, "cleanup-fallback");
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "partial.bin"), "partial");

            string kind = "test-fallback-cleanup-" + Guid.NewGuid().ToString("N");
            DownloadTaskHandle task = DownloadTaskService.Start("Fallback Cleanup", "准备下载", canPause: true,
                new DownloadTaskResume(kind, "payload"));
            task.RegisterCleanup(directory);
            Assert.True(DownloadTaskService.TrySetPaused(task.Id, paused: true));
            Assert.True(DownloadTaskService.TryCancel(task.Id));

            WaitFor(() => !Directory.Exists(directory), 6000);
            Assert.Equal(DownloadTaskState.Cancelled,
                DownloadTaskService.Snapshots.Single(snapshot => snapshot.Id == task.Id).State);
        });
    }
}
