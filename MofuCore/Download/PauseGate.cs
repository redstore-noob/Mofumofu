using System;
using System.Threading;
using System.Threading.Tasks;

namespace MofuCore.Download;

/// <summary>
/// 可按任务实例化的暂停闸门：暂停后下载循环在下一个数据块边界停住，恢复后从断点继续。
/// 之前只有全局 <c>DownloadPauseGate</c>，暂停一个任务会把所有任务一起停掉。
/// </summary>
public sealed class PauseGate
{
    private readonly object _gate = new();
    private TaskCompletionSource _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _paused;

    /// <summary>当前真正挂在本次暂停信号上的等待者数量（诊断 / 测试可观察量；计数在 _gate 内增加、await 结束后减少）。</summary>
    private int _parkedWaiters;

    internal int ParkedWaiters => Volatile.Read(ref _parkedWaiters);

    public event Action? StateChanged;

    public bool IsPaused => _paused;

    public void Pause()
    {
        lock (_gate)
        {
            if (_paused) return;
            _paused = true;
        }

        StateChanged?.Invoke();
    }

    public void Resume()
    {
        TaskCompletionSource resumed;
        lock (_gate)
        {
            if (!_paused) return;
            // 必须在同一把锁里清除暂停标记并替换信号源：等待方在同一把锁下读取「是否暂停 + 当前信号源」，
            // 否则等待方可能在读到旧标记后拿到新的（尚未完成的）信号源，永久丢失这次唤醒。
            _paused = false;
            resumed = _resume;
            _resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        resumed.TrySetResult();
        StateChanged?.Invoke();
    }

    public async Task WaitAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Task signal;
            lock (_gate)
            {
                if (!_paused) return;
                signal = _resume.Task;
                Interlocked.Increment(ref _parkedWaiters);
            }

            try
            {
                await signal.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _parkedWaiters);
            }
        }
    }
}
