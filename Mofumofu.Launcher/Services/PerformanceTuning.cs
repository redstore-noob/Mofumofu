using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using MofuCore.Log;

namespace Mofumofu.Launcher.Services;

/// <summary>
/// 向操作系统申请“高性能”待遇，而不是伪造 CPU 占用：
/// Windows 提升进程优先级、关闭 EcoQoS 执行节流和定时器分辨率节流；
/// macOS 提升到 USER_INTERACTIVE QoS；Linux 尝试提高 nice（无权限时保持默认）。
/// 所有失败都只记录日志，不影响启动。
/// </summary>
public static class PerformanceTuning
{
    public static string Status { get; private set; } = "未启用";

    private static bool _applied;

    public static void Apply()
    {
        if (!LocalSettings.Current.PerformanceMode)
        {
            Disable(force: false);
            Status = "已关闭";
            return;
        }

        var notes = new List<string>();
        try
        {
            if (OperatingSystem.IsWindows())
                ApplyWindows(notes);
            else if (OperatingSystem.IsMacOS())
                ApplyMacOs(notes);
            else if (OperatingSystem.IsLinux())
                ApplyLinux(notes);
            else
                notes.Add("当前系统无需额外设置");
        }
        catch (Exception error)
        {
            notes.Add("应用失败：" + error.Message);
        }

        Status = notes.Count == 0 ? "已申请高性能调度" : string.Join(" · ", notes);
        _applied = true;
        // 每次启动都会走到这里，成功路径不写日志；只有申请失败才值得留痕
        if (Status.Contains("应用失败", StringComparison.Ordinal))
        {
            LogWrite.Write("WARN", "性能模式申请失败：" + Status);
        }
    }

    public static void Disable(bool force = true)
    {
        if (!_applied && !force) return;
        _applied = false;

        try
        {
            if (OperatingSystem.IsWindows())
                DisableWindows();
            else if (OperatingSystem.IsMacOS())
                _ = pthread_set_qos_class_self_np(QosClassDefault, 0);
            else if (OperatingSystem.IsLinux())
                _ = setpriority(PrioProcess, 0, 0);
        }
        catch
        {
            // 恢复失败不影响退出 / 关闭性能模式。
        }

        Status = "已关闭";
    }

    // ------------------------------------------------------------ Windows

    private const uint HighPriorityClass = 0x00000080;
    private const uint NormalPriorityClass = 0x00000020;
    private const int ProcessMemoryPriority = 0;
    private const int ProcessPowerThrottling = 4;
    private const uint ThrottlingCurrentVersion = 1;
    private const uint ThrottlingExecutionSpeed = 0x1;
    private const uint ThrottlingIgnoreTimerResolution = 0x4;
    private const uint MemoryPriorityNormal = 5;

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessPowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryPriorityInformation
    {
        public uint MemoryPriority;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetPriorityClass(IntPtr process, uint priorityClass);

    [DllImport("kernel32.dll", EntryPoint = "SetProcessInformation", SetLastError = true)]
    private static extern bool SetProcessPowerThrottling(
        IntPtr process, int informationClass, ref ProcessPowerThrottlingState information, int size);

    [DllImport("kernel32.dll", EntryPoint = "SetProcessInformation", SetLastError = true)]
    private static extern bool SetProcessMemoryPriority(
        IntPtr process, int informationClass, ref MemoryPriorityInformation information, int size);

    private static void ApplyWindows(List<string> notes)
    {
        IntPtr process = GetCurrentProcess();

        if (SetPriorityClass(process, HighPriorityClass))
            notes.Add("High 优先级");
        else
            notes.Add("优先级设置失败");

        var throttling = new ProcessPowerThrottlingState
        {
            Version = ThrottlingCurrentVersion,
            ControlMask = ThrottlingExecutionSpeed | ThrottlingIgnoreTimerResolution,
            StateMask = 0,
        };
        if (SetProcessPowerThrottling(process, ProcessPowerThrottling, ref throttling,
                Marshal.SizeOf<ProcessPowerThrottlingState>()))
        {
            notes.Add("EcoQoS 节流已关闭");
        }
        else
        {
            notes.Add("EcoQoS 设置失败");
        }

        var memory = new MemoryPriorityInformation { MemoryPriority = MemoryPriorityNormal };
        if (SetProcessMemoryPriority(process, ProcessMemoryPriority, ref memory,
                Marshal.SizeOf<MemoryPriorityInformation>()))
        {
            notes.Add("内存优先级 Normal");
        }
        else
        {
            notes.Add("内存优先级设置失败");
        }
    }

    private static void DisableWindows()
    {
        IntPtr process = GetCurrentProcess();
        _ = SetPriorityClass(process, NormalPriorityClass);

        var throttling = new ProcessPowerThrottlingState
        {
            Version = ThrottlingCurrentVersion,
            ControlMask = ThrottlingExecutionSpeed | ThrottlingIgnoreTimerResolution,
            StateMask = ThrottlingExecutionSpeed | ThrottlingIgnoreTimerResolution,
        };
        _ = SetProcessPowerThrottling(process, ProcessPowerThrottling, ref throttling,
            Marshal.SizeOf<ProcessPowerThrottlingState>());
    }

    // ------------------------------------------------------------ macOS

    private const int QosClassUserInteractive = 0x21;
    private const int QosClassDefault = 0x15;

    [DllImport("/usr/lib/libSystem.B.dylib")]
    private static extern int pthread_set_qos_class_self_np(int qosClass, int relativePriority);

    private static void ApplyMacOs(List<string> notes)
    {
        int result = pthread_set_qos_class_self_np(QosClassUserInteractive, 0);
        notes.Add(result == 0 ? "QoS USER_INTERACTIVE" : "QoS 设置失败");
    }

    // ------------------------------------------------------------ Linux

    private const int PrioProcess = 0;

    [DllImport("libc", SetLastError = true)]
    private static extern int setpriority(int which, int who, int priority);

    private static void ApplyLinux(List<string> notes)
    {
        // nice -10 需要 CAP_SYS_NICE；普通用户失败时保持默认优先级，不影响运行。
        int result = setpriority(PrioProcess, 0, -10);
        notes.Add(result == 0 ? "nice -10" : "nice 需要额外权限，保持默认");
    }
}
