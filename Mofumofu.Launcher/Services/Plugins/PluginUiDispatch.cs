using System;
using System.Threading.Tasks;
using Avalonia.Threading;

namespace Mofumofu.Launcher.Services.Plugins;

/// <summary>
/// 宿主 UI 线程调度的小封装：真实应用（以及无头界面测试）里有 Avalonia 应用与 UI 线程时走 Dispatcher；
/// 纯逻辑测试里没有 Avalonia 应用时直接内联执行，避免意外把 Dispatcher.UIThread 绑定到测试线程上。
/// </summary>
internal static class PluginUiDispatch
{
    public static bool HasApplication => Avalonia.Application.Current is not null;

    public static Task InvokeAsync(Action action)
    {
        if (!HasApplication)
        {
            action();
            return Task.CompletedTask;
        }
        return Dispatcher.UIThread.InvokeAsync(action).GetTask();
    }

    public static Task<T> InvokeAsync<T>(Func<T> func)
    {
        if (!HasApplication) return Task.FromResult(func());
        return Dispatcher.UIThread.InvokeAsync(func).GetTask();
    }

    public static void PostOrRun(Action action)
    {
        if (!HasApplication || Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
    }
}
