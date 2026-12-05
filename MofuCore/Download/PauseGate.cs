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

    public event Action? StateChanged;

    public bool IsPaused => _paused;

    public void Pause()
    {
        if (_paused) return;
        _paused = true;
        StateChanged?.Invoke();
    }

    public void Resume()
    {
        if (!_paused) return;
        _paused = false;
        TaskCompletionSource resumed;
        lock (_gate)
        {
            resumed = _resume;
            _resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        resumed.TrySetResult();
        StateChanged?.Invoke();
    }

    public async Task WaitAsync(CancellationToken cancellationToken = default)
    {
        while (_paused)
        {
            Task signal;
            lock (_gate) signal = _resume.Task;
            await signal.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
