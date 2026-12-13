using System;

namespace Mofumofu.Launcher.Services;

public static class LaunchBarRefresh
{
    public static event Action? Requested;

    public static void Request()
    {
        // 请求刷新的场景都是实例被增删 / 改名 / 导入之后：共享快照必须跟着失效，
        // 否则开始栏会一直展示旧列表。
        InstanceCatalog.Invalidate();
        Requested?.Invoke();
    }
}
