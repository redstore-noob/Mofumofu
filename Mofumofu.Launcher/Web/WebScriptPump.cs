using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Mofumofu.Launcher.Web;

/// <summary>
/// WebView2 脚本执行队列：所有待执行脚本按入队顺序串行交给宿主，避免并发调用
/// <c>ExecuteScriptAsync</c> 时脚本乱序或互相覆盖。显式抽出以便用假执行器验证线程亲和。
/// </summary>
internal sealed class WebScriptPump
{
    private readonly object _gate = new();
    private readonly Queue<string> _pending = new();
    private readonly Func<bool> _canRun;
    private readonly Func<string, Task> _execute;
    private readonly SynchronizationContext? _context;
    private bool _running;

    public WebScriptPump(Func<bool> canRun, Func<string, Task> execute)
    {
        _canRun = canRun ?? throw new ArgumentNullException(nameof(canRun));
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        // 构造时机就是宿主所在的 UI 上下文：后续异步脚本完成后的续体必须回到这里，
        // 否则 WebView2 的 COM 对象在别的线程上被继续调用。
        _context = SynchronizationContext.Current;
    }

    public void Enqueue(string script)
    {
        if (string.IsNullOrWhiteSpace(script)) return;
        lock (_gate)
        {
            _pending.Enqueue(script);
        }

        Drain();
    }

    public void Drain()
    {
        if (!_canRun()) return;
        lock (_gate)
        {
            if (_running || _pending.Count == 0) return;
            _running = true;
        }

        RunNext();
    }

    public void Clear()
    {
        lock (_gate)
        {
            _pending.Clear();
        }
    }

    private void RunNext()
    {
        string? script = null;
        lock (_gate)
        {
            while (_pending.Count > 0)
            {
                if (!_canRun())
                {
                    _running = false;
                    return;
                }

                script = _pending.Dequeue();
                break;
            }

            if (script is null)
            {
                _running = false;
                return;
            }
        }

        Task task;
        try
        {
            task = _execute(script) ?? Task.CompletedTask;
        }
        catch
        {
            task = Task.CompletedTask;
        }

        if (task.IsCompleted)
        {
            Continue();
            return;
        }

        task.ContinueWith(
            _ => Post(Continue),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void Post(Action action)
    {
        if (_context is not null && !ReferenceEquals(SynchronizationContext.Current, _context))
        {
            _context.Post(_ => action(), null);
        }
        else
        {
            action();
        }
    }

    private void Continue()
    {
        lock (_gate)
        {
            if (!_canRun() || _pending.Count == 0)
            {
                _running = false;
                return;
            }
        }

        RunNext();
    }
}
