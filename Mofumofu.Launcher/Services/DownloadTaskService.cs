using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using MofuCore.Download;
using MofuCore.Download.Minecraft;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Services;

public enum DownloadTaskState
{
    Downloading,
    Paused,
    Done,
    Cancelled,
    Failed,
}

public sealed record DownloadTaskSnapshot(
    string Id,
    string ShortId,
    string Title,
    string Detail,
    double Percent,
    string SpeedText,
    string SizeText,
    DownloadTaskState State,
    bool CanPause,
    bool IsRestored);

/// <summary>任务被中断后用于重新发起下载的描述：kind 决定用哪个处理者，payload 是它的 JSON 参数。</summary>
public sealed record DownloadTaskResume(string Kind, string Payload);

public sealed class DownloadTaskHandle
{
    internal DownloadTaskHandle(DownloadTaskCore owner, string id, int shortId, CancellationToken token, PauseGate gate)
    {
        _owner = owner;
        Id = id;
        ShortId = shortId;
        Token = token;
        Gate = gate;
    }

    private readonly DownloadTaskCore _owner;

    public string Id { get; }

    public int ShortId { get; }

    public CancellationToken Token { get; }

    /// <summary>本任务自己的暂停闸门：暂停只停这个任务，不会连带停掉其它下载。</summary>
    public PauseGate Gate { get; }

    public void Report(double percent, string? detail = null, string? speed = null, string? size = null)
        => _owner.Report(Id, percent, detail, speed, size);

    public void Complete(string? detail = null) => _owner.Finish(Id, DownloadTaskState.Done, detail);

    public void Fail(string message) => _owner.Finish(Id, DownloadTaskState.Failed, message);

    /// <summary>下载流程观察到取消令牌后调用；若用户先点了取消，这里是幂等的。</summary>
    public void MarkCancelled() => _owner.Finish(Id, DownloadTaskState.Cancelled, null);

    public void Log(string message) => _owner.AppendLog(Id, message);

    public void RegisterCleanup(params string[] paths) => _owner.RegisterCleanup(Id, paths);
}

public static class DownloadTaskService
{
    private static readonly Dictionary<string, Func<string, Task>> ResumeHandlers =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly DownloadTaskCore Core = new();

    public static Action<DownloadTaskSnapshot>? Added;

    public static Action<DownloadTaskSnapshot>? Changed;

    /// <summary>任务卡片需要被摘掉（恢复出来的占位任务被接续时）。</summary>
    public static Action<string>? Removed;

    public static Action? FinishedCleared;

    public static DownloadTaskHandle Start(string title, string detail, bool canPause = false)
        => Core.Start(title, detail, canPause, null);

    public static DownloadTaskHandle Start(string title, string detail, bool canPause, DownloadTaskResume? resume)
        => Core.Start(title, detail, canPause, resume);

    public static bool TryCancel(string id) => Core.TryCancel(id);

    public static bool TrySetPaused(string id, bool paused) => Core.TrySetPaused(id, paused);

    public static void RemoveFinished()
    {
        Core.RemoveFinished();
        FinishedCleared?.Invoke();
    }

    public static IReadOnlyList<string> GetLog(string id) => Core.GetLog(id);

    public static IReadOnlyList<DownloadTaskSnapshot> Snapshots => Core.Snapshots();

    /// <summary>注册「按 kind 重新发起下载」的处理者，用于意外退出后的断点续传。</summary>
    public static void RegisterResumeHandler(string kind, Func<string, Task> handler)
    {
        if (string.IsNullOrWhiteSpace(kind) || handler is null) return;
        lock (ResumeHandlers) ResumeHandlers[kind] = handler;
    }

    internal static bool HasResumeHandler(string kind)
    {
        lock (ResumeHandlers) return ResumeHandlers.ContainsKey(kind);
    }

    internal static Func<string, Task>? FindResumeHandler(string kind)
    {
        lock (ResumeHandlers) return ResumeHandlers.TryGetValue(kind, out Func<string, Task>? handler) ? handler : null;
    }

    /// <summary>把上次退出时没下完的任务恢复成「可继续」的卡片；只会执行一次。</summary>
    public static int Restore() => Core.Restore();

    /// <summary>立即把未完成任务落盘（退出前调用）。</summary>
    public static void Flush() => Core.Persist();

    /// <summary>
    /// 测试用：把全局下载任务状态清空（任务列表 + 订阅者），回到「刚启动」的样子。
    /// 下载任务是进程级单例：一个用例留下的已完成任务会让下一个用例数到多出来的进度条，
    /// 所以用例之间必须显式清场，不能靠执行顺序。
    /// </summary>
    internal static void ResetForTests()
    {
        Core.Reset();
        Added = null;
        Changed = null;
        Removed = null;
        FinishedCleared = null;
    }
}

internal sealed class DownloadTaskCore
{
    private const int LogCapacity = 400;
    private const long PersistIntervalMs = 2000;
    // 用户取消后，下载线程可能还在从 await 中退出；给清理留一个宽限期，避免边删边写。
    private const int CancelCleanupFallbackMs = 1500;

    private sealed class Entry
    {
        public string Id = string.Empty;
        public int ShortId;
        public string Title = string.Empty;
        public bool CanPause;
        public string Detail = string.Empty;
        public double Percent;
        public string SpeedText = "—";
        public string SizeText = "—";
        public DownloadTaskState State = DownloadTaskState.Downloading;
        public CancellationTokenSource? Cancellation;
        public List<string> Log = new();
        public string LastDetail = string.Empty;
        public List<string> CleanupPaths = new();
        public bool CleanupStarted;
        public PauseGate Gate = new();
        public string ResumeKind = string.Empty;
        public string ResumePayload = string.Empty;
        public bool Restored;
        public bool Restoring;

        public string ShortIdText => ShortId.ToString("0000");

        public DownloadTaskSnapshot Snapshot() =>
            new(Id, ShortIdText, Title, Detail, Percent, SpeedText, SizeText, State, CanPause, Restored);
    }

    private readonly object _sync = new();
    // Persist 的快照和落盘必须串行，否则早拿快照的调用可能晚落盘，把新任务记录覆盖掉。
    private readonly object _persistSync = new();
    private readonly List<Entry> _tasks = [];
    private readonly AsyncLocal<Entry?> _resumeHandoff = new();
    private int _sequence;
    private int _nextShortId = 1;
    private bool _restored;
    private long _lastPersistTicks;

    public DownloadTaskHandle Start(string title, string detail, bool canPause, DownloadTaskResume? resume)
    {
        Entry entry = new()
        {
            Id = "task-" + Interlocked.Increment(ref _sequence),
            Title = title,
            Detail = detail,
            CanPause = canPause,
            Cancellation = new CancellationTokenSource(),
            LastDetail = detail,
            ResumeKind = resume?.Kind ?? string.Empty,
            ResumePayload = resume?.Payload ?? string.Empty,
        };

        DownloadTaskSnapshot addedSnapshot;
        Entry? replaced = _resumeHandoff.Value;
        lock (_sync)
        {
            if (replaced is not null && (!_tasks.Contains(replaced) || replaced.State == DownloadTaskState.Cancelled))
                throw new OperationCanceledException("恢复任务已取消。");
            entry.ShortId = AllocateShortId();
            _tasks.Add(entry);
            if (replaced is not null && _tasks.Remove(replaced)) _resumeHandoff.Value = null;
            else replaced = null;
            AddLine(entry, L.T("Download.Log.Start", "任务开始"));
            if (detail.Length > 0) AddLine(entry, detail);
            addedSnapshot = entry.Snapshot();
        }

        if (replaced is not null) Post(() => DownloadTaskService.Removed?.Invoke(replaced.Id));
        Post(() => DownloadTaskService.Added?.Invoke(addedSnapshot));
        Persist();
        return new DownloadTaskHandle(this, entry.Id, entry.ShortId, entry.Cancellation?.Token ?? CancellationToken.None, entry.Gate);
    }

    private int AllocateShortId()
    {
        var used = _tasks.Select(item => item.ShortId).ToHashSet();
        for (var i = 0; i < 9999; i++)
        {
            int candidate = _nextShortId;
            _nextShortId = _nextShortId >= 9999 ? 1 : _nextShortId + 1;
            if (used.Add(candidate)) return candidate;
        }

        return _nextShortId;
    }

    public void Report(string id, double percent, string? detail, string? speed, string? size)
    {
        DownloadTaskSnapshot snapshot;
        lock (_sync)
        {
            var entry = _tasks.FirstOrDefault(item => item.Id == id);
            if (entry is null || entry.State is not (DownloadTaskState.Downloading or DownloadTaskState.Paused))
            {
                return;
            }

            entry.Percent = Math.Clamp(percent, 0, 100);
            if (detail is not null) entry.Detail = detail;
            if (speed is not null) entry.SpeedText = speed;
            if (size is not null) entry.SizeText = size;

            if (detail is not null && detail != entry.LastDetail)
            {
                entry.LastDetail = detail;
                AddLine(entry, detail);
            }

            snapshot = entry.Snapshot();
        }

        NotifyProgress(snapshot);
        MaybePersist();
    }

    /// <summary>进度通知的最小间隔：下载按块回调时同一窗口内只投递最后一次，避免 Dispatcher 队列被刷爆。</summary>
    private const int NotifyCoalesceMs = 100;

    private readonly object _notifySync = new();
    private DownloadTaskSnapshot? _pendingNotify;
    private long _lastNotifyTick;
    private bool _notifyScheduled;

    /// <summary>合并高频进度通知；<see cref="Finish"/> 等终态永远立即投递，不会丢。</summary>
    private void NotifyProgress(DownloadTaskSnapshot snapshot)
    {
        long now = Environment.TickCount64;
        lock (_notifySync)
        {
            long elapsed = _lastNotifyTick == 0 ? NotifyCoalesceMs : now - _lastNotifyTick;
            if (elapsed >= NotifyCoalesceMs)
            {
                _lastNotifyTick = now;
                _pendingNotify = null;
            }
            else
            {
                _pendingNotify = snapshot;
                if (_notifyScheduled) return;

                _notifyScheduled = true;
                Avalonia.Threading.DispatcherTimer.RunOnce(FlushPendingNotify,
                    TimeSpan.FromMilliseconds(Math.Max(1, NotifyCoalesceMs - elapsed)));
                return;
            }
        }

        Post(() => DownloadTaskService.Changed?.Invoke(snapshot));
    }

    private void FlushPendingNotify()
    {
        DownloadTaskSnapshot? pending;
        lock (_notifySync)
        {
            pending = _pendingNotify;
            _pendingNotify = null;
            _notifyScheduled = false;
            _lastNotifyTick = Environment.TickCount64;
        }

        if (pending is not null) Post(() => DownloadTaskService.Changed?.Invoke(pending));
    }

    /// <summary>终态投递前丢掉还没发出去的中间进度，避免旧快照盖住新状态。</summary>
    private void DropPendingNotify()
    {
        lock (_notifySync)
        {
            _pendingNotify = null;
            _lastNotifyTick = Environment.TickCount64;
        }
    }

    public void Finish(string id, DownloadTaskState state, string? detail)
    {
        // 用户先点了取消、下载线程随后在 catch 中调用 MarkCancelled：这一步说明
        // 取消已经传到下载循环且调用已退出，不必再等 TryCancel 的清理宽限期。
        if (state == DownloadTaskState.Cancelled && TryCompleteCancelledCleanup(id)) return;

        Entry? entry;
        DownloadTaskSnapshot snapshot;
        lock (_sync)
        {
            entry = _tasks.FirstOrDefault(item => item.Id == id);
            if (entry is null || entry.State is DownloadTaskState.Done or DownloadTaskState.Cancelled
                or DownloadTaskState.Failed)
            {
                return;
            }

            entry.State = state;
            if (state == DownloadTaskState.Done) entry.Percent = 100;
            if (detail is not null) entry.Detail = detail;
            entry.SpeedText = "—";
            entry.Cancellation = null;
            entry.Gate.Resume();

            switch (state)
            {
                case DownloadTaskState.Done:
                    AddLine(entry, L.T("Download.Log.Done", "下载完成"));
                    break;
                case DownloadTaskState.Failed:
                    AddLine(entry, detail is null
                        ? L.T("Download.Log.Failed", "下载失败")
                        : L.T("Download.Log.FailedReason", "下载失败：{0}", detail));
                    break;
                case DownloadTaskState.Cancelled:
                    AddLine(entry, L.T("Download.Log.Cancelled", "已取消下载"));
                    break;
            }

            snapshot = entry.Snapshot();
        }

        if (state == DownloadTaskState.Cancelled) RunCleanup(entry);
        Persist();
        DropPendingNotify();
        Post(() => DownloadTaskService.Changed?.Invoke(snapshot));
    }

    /// <summary>
    /// 下载调用方确认取消（MarkCancelled）时，如果任务此前已被 TryCancel 置为取消态，
    /// 就用这个确认信号提前触发清理；返回 true 表示不需要再做常规的 Finish 状态迁移。
    /// </summary>
    private bool TryCompleteCancelledCleanup(string id)
    {
        Entry? entry;
        lock (_sync)
        {
            entry = _tasks.FirstOrDefault(item => item.Id == id);
            if (entry is null || entry.State != DownloadTaskState.Cancelled) return false;
            if (entry.Restored || entry.CleanupStarted) return true;
        }

        RunCleanup(entry);
        return true;
    }

    public bool TryCancel(string id)
    {
        CancellationTokenSource? cts;
        Entry? entry;
        DownloadTaskSnapshot snapshot;
        lock (_sync)
        {
            entry = _tasks.FirstOrDefault(item => item.Id == id);
            if (entry is null) return false;
            if (entry.State is DownloadTaskState.Done or DownloadTaskState.Cancelled
                or DownloadTaskState.Failed)
            {
                return true;
            }

            entry.State = DownloadTaskState.Cancelled;
            entry.SpeedText = "—";
            entry.Gate.Resume();
            cts = entry.Cancellation;
            entry.Cancellation = null;
            AddLine(entry, L.T("Download.Log.UserCancel", "用户取消了下载"));
            snapshot = entry.Snapshot();
        }

        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        // 恢复出来的占位任务没有真实下载在跑，取消时不需要清理文件
        if (!entry.Restored) ScheduleCancelledCleanup(entry);
        Persist();
        Post(() => DownloadTaskService.Changed?.Invoke(snapshot));
        return true;
    }

    /// <summary>
    /// 取消令牌发出后，下载线程还需要一点时间从 await 中退出；立刻删目录会与仍在写的文件竞争。
    /// 先等一个宽限期再兜底清理；如果调用方在 catch 里补了 MarkCancelled，会提前触发清理。
    /// </summary>
    private void ScheduleCancelledCleanup(Entry entry)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(CancelCleanupFallbackMs).ConfigureAwait(false);
                RunCleanup(entry);
            }
            catch (Exception)
            {
                // 清理失败已在 RunCleanup 内写日志；这里只避免未观察的任务异常。
            }
        });
    }

    public bool TrySetPaused(string id, bool paused)
    {
        bool resumeRestored = false;
        DownloadTaskSnapshot? snapshot = null;
        lock (_sync)
        {
            var entry = _tasks.FirstOrDefault(item => item.Id == id);
            if (entry is null || !entry.CanPause) return false;

            if (paused && entry.State == DownloadTaskState.Downloading)
            {
                entry.State = DownloadTaskState.Paused;
                entry.Gate.Pause();
                AddLine(entry, L.T("Download.Log.Paused", "已暂停"));
            }
            else if (!paused && entry.State == DownloadTaskState.Paused)
            {
                if (entry.Restored)
                {
                    resumeRestored = true;
                }
                else
                {
                    entry.State = DownloadTaskState.Downloading;
                    entry.Gate.Resume();
                    AddLine(entry, L.T("Download.Log.Resumed", "继续下载"));
                }
            }
            else
            {
                return true;
            }

            if (!resumeRestored) snapshot = entry.Snapshot();
        }

        if (resumeRestored) return TryResume(id);

        Persist();
        if (snapshot is not null) Post(() => DownloadTaskService.Changed?.Invoke(snapshot));
        return true;
    }

    /// <summary>接续一个「上次退出时没下完」的占位任务：摘掉占位卡片，交给处理者重新发起下载。</summary>
    public bool TryResume(string id)
    {
        Entry? entry;
        Func<string, Task>? handler;
        lock (_sync)
        {
            entry = _tasks.FirstOrDefault(item => item.Id == id);
            if (entry is null || !entry.Restored || entry.Restoring) return false;

            handler = DownloadTaskService.FindResumeHandler(entry.ResumeKind);
            if (handler is null) return false;

            entry.Restoring = true;
            entry.CanPause = false;
            entry.Detail = "正在恢复下载…";
        }

        Post(() => DownloadTaskService.Changed?.Invoke(entry.Snapshot()));
        Persist();

        string payload = entry.ResumePayload;
        _ = Task.Run(async () =>
        {
            _resumeHandoff.Value = entry;
            try
            {
                await handler(payload).ConfigureAwait(false);
                bool removed;
                lock (_sync) removed = _tasks.Remove(entry);
                Persist();
                if (removed) Post(() => DownloadTaskService.Removed?.Invoke(id));
            }
            catch (Exception error)
            {
                bool handedOff;
                lock (_sync)
                {
                    handedOff = !_tasks.Contains(entry);
                    if (!handedOff && entry.State == DownloadTaskState.Cancelled) return;
                    entry.Restoring = false;
                    entry.CanPause = true;
                    entry.Detail = "恢复下载失败：" + error.Message;
                    AddLine(entry, entry.Detail);
                }
                if (handedOff)
                {
                    _resumeHandoff.Value = null;
                    DownloadTaskHandle failed = Start(entry.Title, "恢复下载失败", false, null);
                    failed.Fail(error.Message);
                    return;
                }
                Persist();
                Post(() => DownloadTaskService.Changed?.Invoke(entry.Snapshot()));
            }
            finally { _resumeHandoff.Value = null; }
        });

        return true;
    }

    public int Restore()
    {
        if (_restored) return 0;
        _restored = true;

        IReadOnlyList<PersistedDownloadTask> persisted = DownloadTaskStore.Load();
        if (persisted.Count == 0) return 0;

        List<DownloadTaskSnapshot> added = [];
        lock (_sync)
        {
            foreach (PersistedDownloadTask item in persisted)
            {
                if (item.ResumeKind.Length == 0 || !DownloadTaskService.HasResumeHandler(item.ResumeKind)) continue;

                Entry entry = new()
                {
                    Id = "task-" + Interlocked.Increment(ref _sequence),
                    Title = item.Title,
                    Detail = L.T("Download.Log.Restored", "上次退出时未完成"),
                    Percent = item.Percent,
                    SpeedText = "—",
                    SizeText = item.SizeText,
                    // 恢复出来的占位任务必须可点「继续」/「取消」，与原任务是否支持暂停无关
                    CanPause = true,
                    State = DownloadTaskState.Paused,
                    ResumeKind = item.ResumeKind,
                    ResumePayload = item.ResumePayload,
                    Restored = true,
                    LastDetail = item.Detail,
                };
                entry.ShortId = AllocateShortId();
                entry.Gate.Pause();
                _tasks.Add(entry);
                AddLine(entry, L.T("Download.Log.RestoredLine", "从上次中断处恢复"));
                added.Add(entry.Snapshot());
            }
        }

        foreach (DownloadTaskSnapshot snapshot in added) Post(() => DownloadTaskService.Added?.Invoke(snapshot));
        return added.Count;
    }

    public void RemoveFinished()
    {
        lock (_sync)
        {
            for (var index = _tasks.Count - 1; index >= 0; index--)
            {
                if (_tasks[index].State is DownloadTaskState.Done or DownloadTaskState.Cancelled
                    or DownloadTaskState.Failed)
                {
                    _tasks.RemoveAt(index);
                }
            }
        }

        Persist();
    }

    public IReadOnlyList<string> GetLog(string id)
    {
        lock (_sync)
        {
            return _tasks.FirstOrDefault(item => item.Id == id)?.Log.ToArray() ?? Array.Empty<string>();
        }
    }

    public IReadOnlyList<DownloadTaskSnapshot> Snapshots()
    {
        lock (_sync) return _tasks.Select(item => item.Snapshot()).ToArray();
    }

    public void AppendLog(string id, string message)
    {
        Entry? entry;
        lock (_sync)
        {
            entry = _tasks.FirstOrDefault(item => item.Id == id);
            if (entry is null) return;
            AddLine(entry, message);
        }
    }

    public void RegisterCleanup(string id, string[] paths)
    {
        lock (_sync)
        {
            var entry = _tasks.FirstOrDefault(item => item.Id == id);
            if (entry is null) return;

            foreach (string path in paths)
            {
                string trimmed = path.Trim();
                if (trimmed.Length == 0) continue;
                if (entry.CleanupPaths.Contains(trimmed, StringComparer.OrdinalIgnoreCase)) continue;
                entry.CleanupPaths.Add(trimmed);
            }
        }
    }

    /// <summary>测试用：清空任务列表，进行中的任务一并取消掉。</summary>
    public void Reset()
    {
        List<Entry> entries;
        lock (_sync)
        {
            entries = [.. _tasks];
            _tasks.Clear();
            // 回到「刚启动」：Restore 的单次闸门、任务序号与短 ID 分配都要复位，
            // 否则同一进程里的下一个用例既恢复不了任务，也可能拿到不稳定的短 ID。
            _restored = false;
            _sequence = 0;
            _nextShortId = 1;
            _lastPersistTicks = 0;
        }

        foreach (Entry entry in entries)
        {
            try { entry.Cancellation?.Cancel(); } catch { }
            try { entry.Cancellation?.Dispose(); } catch { }
            try { entry.Gate.Resume(); } catch { }
        }

        lock (_notifySync)
        {
            _pendingNotify = null;
            _notifyScheduled = false;
            _lastNotifyTick = 0;
        }
    }

    public void Persist()
    {
        lock (_persistSync)
        {
            List<PersistedDownloadTask> pending;
            lock (_sync)
            {
                pending = _tasks
                    .Where(item => item.ResumeKind.Length > 0 &&
                                   item.State is DownloadTaskState.Downloading or DownloadTaskState.Paused)
                    .Select(item => new PersistedDownloadTask(
                        item.Title, item.Detail, item.Percent, item.SpeedText, item.SizeText,
                        item.CanPause, item.ResumeKind, item.ResumePayload))
                    .ToList();
                _lastPersistTicks = Environment.TickCount64;
            }

            DownloadTaskStore.Save(pending);
        }
    }

    private void MaybePersist()
    {
        long now = Environment.TickCount64;
        long previous = Interlocked.Read(ref _lastPersistTicks);
        if (now - previous < PersistIntervalMs) return;
        if (Interlocked.CompareExchange(ref _lastPersistTicks, now, previous) != previous) return;

        Persist();
    }

    private void RunCleanup(Entry entry)
    {
        string[] paths;
        lock (_sync)
        {
            if (entry.CleanupStarted) return;
            entry.CleanupStarted = true;
            paths = [.. entry.CleanupPaths];
        }

        if (paths.Length == 0)
        {
            AppendLog(entry.Id, L.T("Download.Log.NoCleanup",
                "本次任务没有登记可清理的文件，已下载的部分会保留"));
            return;
        }

        AppendLog(entry.Id, L.T("Download.Log.Cleaning", "正在清理已下载的文件…"));

        _ = Task.Run(() =>
        {
            try
            {
                foreach (string path in paths)
                {
                    try
                    {
                        if (File.Exists(path))
                        {
                            File.Delete(path);
                            AppendLog(entry.Id, L.T("Download.Log.DeletedFile", "已删除文件 {0}", path));
                        }
                        else if (Directory.Exists(path))
                        {
                            Directory.Delete(path, recursive: true);
                            AppendLog(entry.Id, L.T("Download.Log.DeletedDirectory", "已删除目录 {0}", path));
                        }
                    }
                    catch (Exception ex)
                    {
                        AppendLog(entry.Id, L.T("Download.Log.CleanupFailed", "清理失败 {0}：{1}", path, ex.Message));
                    }
                }

                AppendLog(entry.Id, L.T("Download.Log.CleanupDone", "清理结束"));
            }
            catch (Exception ex)
            {
                // 兜底：任何漏出的异常都写日志，绝不成为未观察异常。
                AppendLog(entry.Id, L.T("Download.Log.CleanupFailed", "清理失败 {0}：{1}", "清理任务", ex.Message));
            }
        }).ContinueWith(static t => { _ = t.Exception; }, TaskScheduler.Default);
    }

    private static void AddLine(Entry entry, string message)
    {
        entry.Log.Add($"{DateTime.Now:HH:mm:ss}  {message}");
        if (entry.Log.Count > LogCapacity)
        {
            entry.Log.RemoveRange(0, entry.Log.Count - LogCapacity);
        }
    }

    private static void Post(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
    }
}
