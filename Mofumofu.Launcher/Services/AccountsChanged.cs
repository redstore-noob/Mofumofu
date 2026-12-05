using System;
using Avalonia.Threading;

namespace Mofumofu.Launcher.Services;

/// <summary>
/// 凭据存储里账号集合发生变化（新增 / 删除 / 改默认）时的统一通知。
/// 账户页、开始栏账号芯片与添加账号面板都从这里得知变化并各自重读存储，
/// 不再依赖某个页面顺手刷新一次，避免「新增了账号但开始栏列表还是旧的」。
/// </summary>
public static class AccountsChanged
{
    public static event Action? Changed;

    public static void Notify()
    {
        var handler = Changed;
        if (handler is null) return;

        if (Dispatcher.UIThread.CheckAccess()) handler();
        else Dispatcher.UIThread.Post(handler);
    }
}
