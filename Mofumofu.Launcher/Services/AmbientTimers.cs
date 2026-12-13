using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Avalonia.Threading;

namespace Mofumofu.Launcher.Services;

/// <summary>
/// 启动器自己创建的 <see cref="DispatcherTimer"/> 统一从这里创建，便于调试页回答
/// 「现在有多少个计时器在跑」——空闲 CPU 异常时第一件要确认的就是有没有计时器忘了停。
///
/// 用 <see cref="ConditionalWeakTable{TKey,TValue}"/> 登记：插入是 O(1)，计时器被回收时条目
/// 自动消失，不需要任何定期清理（早期用 List + RemoveAll 的实现会在动画密集的场景里退化成平方级）。
/// 统计范围仅限启动器程序集，NekoUI / Skin3D 内部创建的计时器不在其中。
/// </summary>
public static class AmbientTimers
{
    private static readonly ConditionalWeakTable<DispatcherTimer, object> Registry = new();
    private static readonly object Marker = new();

    /// <summary>创建一个参与诊断统计的计时器（不会自动 Start）。</summary>
    public static DispatcherTimer Create(TimeSpan interval) => Track(new DispatcherTimer { Interval = interval });

    public static DispatcherTimer Create(TimeSpan interval, DispatcherPriority priority) =>
        Track(new DispatcherTimer(priority) { Interval = interval });

    private static DispatcherTimer Track(DispatcherTimer timer)
    {
        Registry.AddOrUpdate(timer, Marker);
        return timer;
    }

    /// <summary>当前处于 Start 状态的启动器计时器数量（只在诊断面板打开时读取）。</summary>
    public static int ActiveCount
    {
        get
        {
            int active = 0;
            foreach (KeyValuePair<DispatcherTimer, object> entry in Registry)
            {
                if (entry.Key.IsEnabled) active++;
            }

            return active;
        }
    }

    /// <summary>登记过的计时器数量（含已停止但还没被回收的）。</summary>
    public static int TrackedCount
    {
        get
        {
            int count = 0;
            foreach (KeyValuePair<DispatcherTimer, object> entry in Registry)
            {
                _ = entry;
                count++;
            }

            return count;
        }
    }
}
