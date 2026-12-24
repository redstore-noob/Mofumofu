using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace Mofumofu.Launcher.Services;

/// <summary>
/// 闲置回收：把已经不需要的托管垃圾清掉，再把进程工作集交还系统。
/// 只应在一段用户无操作的空闲窗口结束后调用，不要放进导航 / 渲染热路径。
/// 有界缓存、页面 LRU 与毛玻璃快照仍然照常生效；这里只是让 Windows 把
/// 还能翻回来的工作集页先落盘 / 转入待命，下一次访问时按需缺页加载。
/// </summary>
internal static class MemoryReclaimer
{
    private static int _collectCount;
    private static int _workingSetTrimCount;

    /// <summary>已完成的后台托管回收次数（性能探针用）。</summary>
    public static int CollectCount => Volatile.Read(ref _collectCount);

    /// <summary>已成功触发的工作集回收次数（性能探针用）。</summary>
    public static int WorkingSetTrimCount => Volatile.Read(ref _workingSetTrimCount);

    /// <summary>
    /// 在后台线程完成一次紧凑的完整托管回收。
    /// 先阻塞收集一次，再等终结器，最后再收集一次把终结器新释放的对象也收掉。
    /// </summary>
    public static void CollectManagedGarbage()
    {
        Interlocked.Increment(ref _collectCount);
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    /// <summary>
    /// 把当前进程的工作集页交给系统（Windows EmptyWorkingSet）。
    /// 进程还能继续使用这些内存，只是暂时不在工作集里；再次访问由缺页按需调回。
    /// </summary>
    public static bool TrimWorkingSet()
    {
        if (!OperatingSystem.IsWindows()) return false;

        try
        {
            if (!EmptyWorkingSet(GetCurrentProcess())) return false;
            Interlocked.Increment(ref _workingSetTrimCount);
            return true;
        }
        catch (Exception)
        {
            // 工作集回收失败不影响功能：下一次闲置或内存压力时还会再试。
            return false;
        }
    }

    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyWorkingSet(IntPtr process);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();
}
