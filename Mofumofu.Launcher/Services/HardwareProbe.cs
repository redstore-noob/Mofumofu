using System;
using System.Runtime.InteropServices;
using System.Text;

namespace Mofumofu.Launcher.Services;

/// <summary>本机硬件快照。探测不到的部分留默认值，不抛异常。</summary>
/// <param name="GpuName">显卡型号；探测失败时为空串。</param>
/// <param name="VideoMemoryBytes">显存字节数；驱动没报告时为 0。</param>
/// <param name="SystemMemoryBytes">物理内存字节数；探测失败时为 0。</param>
/// <param name="LogicalCores">逻辑处理器线程数。</param>
/// <param name="GpuDetected">显卡是否探测成功。</param>
public sealed record HardwareProfile(
    string GpuName,
    long VideoMemoryBytes,
    long SystemMemoryBytes,
    int LogicalCores,
    bool GpuDetected);

/// <summary>视觉特效档位。</summary>
public enum VisualTier
{
    /// <summary>低：毛玻璃与控件辉光都关。</summary>
    Low,

    /// <summary>中：只开毛玻璃。</summary>
    Medium,

    /// <summary>高：两个都开。</summary>
    High,
}

/// <summary>按硬件档位给出的特效预设。</summary>
public sealed record VisualRecommendation(VisualTier Tier, bool PanelBlur, bool ControlGlow);

/// <summary>
/// 探测本机配置并给出毛玻璃 / 控件辉光的推荐值。
///
/// 只读静态硬件参数，不跑分：首次运行在 OOBE 里预设一次，之后不再改写用户的选择。
/// Windows 上显卡信息从显示适配器注册表项读取（不需要额外的 NuGet 依赖），
/// 内存走 GlobalMemoryStatusEx；非 Windows 平台拿不到显卡型号，一律按高档处理。
/// </summary>
public static class HardwareProbe
{
    private const long Gigabyte = 1024L * 1024 * 1024;

    public static HardwareProfile Probe()
    {
        string gpu = string.Empty;
        long videoMemory = 0;
        long systemMemory = 0;
        bool gpuDetected = false;

        if (OperatingSystem.IsWindows())
        {
            try
            {
                (gpu, videoMemory) = ReadDisplayAdapters();
                gpuDetected = gpu.Length > 0;
            }
            catch (Exception)
            {
                // 注册表读不到就当作没有显卡信息，不影响启动
            }

            try
            {
                systemMemory = ReadPhysicalMemory();
            }
            catch (Exception)
            {
                // 内存探测失败时按 0 处理，推荐逻辑会跳过内存判据
            }
        }
        else
        {
            try
            {
                systemMemory = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            }
            catch (Exception)
            {
                // 同上
            }
        }

        return new HardwareProfile(gpu, videoMemory, systemMemory, Environment.ProcessorCount, gpuDetected);
    }

    /// <summary>
    /// 依据硬件档位给出推荐值。判据都是「够不够跑得动」，不是「跑得多快」：
    /// 核显 + 小内存 / 少线程直接关掉全部特效；核显或单项偏弱只保留毛玻璃；其余全开。
    /// </summary>
    public static VisualRecommendation Recommend(HardwareProfile profile)
    {
        // 探测不到显卡时不擅自降级：宁可开满，让用户自己在设置里关
        if (!profile.GpuDetected) return new VisualRecommendation(VisualTier.High, true, true);

        bool basicDisplay = IsBasicDisplayAdapter(profile.GpuName);
        bool integrated = IsIntegratedGraphics(profile.GpuName);
        bool veryLowMemory = profile.SystemMemoryBytes > 0 && profile.SystemMemoryBytes < 4 * Gigabyte;
        bool lowMemory = profile.SystemMemoryBytes > 0 && profile.SystemMemoryBytes < 8 * Gigabyte;
        bool weakCpu = profile.LogicalCores > 0 && profile.LogicalCores < 4;
        bool lowVideoMemory = profile.VideoMemoryBytes > 0 && profile.VideoMemoryBytes < 4 * Gigabyte;

        if (basicDisplay || veryLowMemory)
            return new VisualRecommendation(VisualTier.Low, false, false);

        if (integrated && (lowMemory || weakCpu))
            return new VisualRecommendation(VisualTier.Low, false, false);

        if (integrated || lowVideoMemory || lowMemory || weakCpu)
            return new VisualRecommendation(VisualTier.Medium, true, false);

        return new VisualRecommendation(VisualTier.High, true, true);
    }

    /// <summary>没有真实显卡驱动（未装驱动 / 远程桌面虚拟显卡），两个特效都不值得开。</summary>
    private static bool IsBasicDisplayAdapter(string name) =>
        name.Contains("Basic Display", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Standard VGA", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Remote Display", StringComparison.OrdinalIgnoreCase);

    private static readonly string[] DiscreteMarkers =
    [
        "RTX", "GTX", "Quadro", "Arc", "FirePro", "Radeon Pro", "Radeon RX", "GeForce",
    ];

    private static readonly string[] IntegratedMarkers =
    [
        "Intel(R) UHD", "Intel(R) HD", "Intel(R) Iris", "Intel(R) Graphics",
        "Intel UHD", "Intel HD", "Iris",
        "Radeon(TM) Graphics", "Radeon Graphics", "Radeon Vega", "Vega",
    ];

    /// <summary>核显型号里常带 "Graphics" 字样，先排除独显关键字再判断，避免把独显误判成核显。</summary>
    private static bool IsIntegratedGraphics(string name)
    {
        if (name.Length == 0) return false;

        foreach (string marker in DiscreteMarkers)
        {
            if (name.Contains(marker, StringComparison.OrdinalIgnoreCase)) return false;
        }

        foreach (string marker in IntegratedMarkers)
        {
            if (name.Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    // ------------------------------------------------------------ Windows

    private const string DisplayClassKey =
        @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    // 必须用 long 构造：new IntPtr(int) 会把 0x80000002 符号扩展成 0xFFFFFFFF80000002，句柄无效
    private static readonly IntPtr HkeyLocalMachine = new(0x80000002L);

    private const uint KeyRead = 0x20019;
    private const uint RegSz = 1;
    private const uint RegExpandSz = 2;
    private const uint RegBinary = 3;
    private const uint RegDword = 4;
    private const uint RegQword = 11;

    /// <summary>驱动写不下真实显存时写的占位值（约 2GB），不能当成真实显存。</summary>
    private const long VideoMemorySentinel = 0x7FFFF000L;

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RegOpenKeyExW(IntPtr hKey, string lpSubKey, uint ulOptions, uint samDesired,
        out IntPtr phkResult);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RegEnumKeyExW(IntPtr hKey, uint dwIndex, StringBuilder lpName, ref uint lpcchName,
        IntPtr lpReserved, IntPtr lpClass, IntPtr lpcchClass, IntPtr lpftLastWriteTime);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RegQueryValueExW(IntPtr hKey, string lpValueName, IntPtr lpReserved,
        out uint lpType, byte[]? lpData, ref uint lpcbData);

    [DllImport("advapi32.dll")]
    private static extern int RegCloseKey(IntPtr hKey);

    /// <summary>枚举显示适配器，取显存最大的那一块（多显卡机器上通常是独显）。</summary>
    private static (string Name, long VideoMemory) ReadDisplayAdapters()
    {
        if (RegOpenKeyExW(HkeyLocalMachine, DisplayClassKey, 0, KeyRead, out IntPtr classKey) != 0)
            return (string.Empty, 0);

        string bestName = string.Empty;
        long bestMemory = 0;

        try
        {
            for (uint index = 0; index < 32; index++)
            {
                var name = new StringBuilder(256);
                uint nameLength = 256;
                if (RegEnumKeyExW(classKey, index, name, ref nameLength, IntPtr.Zero, IntPtr.Zero,
                        IntPtr.Zero, IntPtr.Zero) != 0)
                {
                    break;
                }

                string subKey = name.ToString(0, (int)nameLength);
                if (subKey.Length == 0) continue;

                // Configuration / Properties 这类子项没有驱动描述，打开失败或读不到值都直接跳过
                if (RegOpenKeyExW(classKey, subKey, 0, KeyRead, out IntPtr adapterKey) != 0) continue;
                try
                {
                    string? description = ReadString(adapterKey, "DriverDesc");
                    if (string.IsNullOrWhiteSpace(description)) continue;

                    long memory = ReadVideoMemory(adapterKey);
                    if (bestName.Length == 0 || memory > bestMemory)
                    {
                        bestName = description;
                        bestMemory = memory;
                    }
                }
                finally
                {
                    _ = RegCloseKey(adapterKey);
                }
            }
        }
        finally
        {
            _ = RegCloseKey(classKey);
        }

        return (bestName, bestMemory);
    }

    /// <summary>
    /// 显存字节数，0 表示驱动没给可信的值。
    /// 优先用新驱动的 64 位 qwMemorySize；旧字段 MemorySize / AdapterRAM 常被截断，
    /// 读到占位值就当作未知，不参与档位判断。
    /// </summary>
    private static long ReadVideoMemory(IntPtr adapterKey)
    {
        long memory = ReadLong(adapterKey, "HardwareInformation.qwMemorySize");
        if (memory > 0 && memory < VideoMemorySentinel) return memory;

        memory = ReadLong(adapterKey, "HardwareInformation.MemorySize");
        if (memory <= 0) memory = ReadLong(adapterKey, "HardwareInformation.AdapterRAM");

        return memory is > 0 and < VideoMemorySentinel ? memory : 0;
    }

    private static string? ReadString(IntPtr key, string valueName)
    {
        uint type = 0;
        uint size = 0;
        if (RegQueryValueExW(key, valueName, IntPtr.Zero, out type, null, ref size) != 0 || size == 0)
            return null;
        if (type is not (RegSz or RegExpandSz)) return null;

        var buffer = new byte[size];
        if (RegQueryValueExW(key, valueName, IntPtr.Zero, out type, buffer, ref size) != 0) return null;
        return Encoding.Unicode.GetString(buffer, 0, (int)size).TrimEnd('\0');
    }

    private static long ReadLong(IntPtr key, string valueName)
    {
        uint type = 0;
        uint size = 0;
        if (RegQueryValueExW(key, valueName, IntPtr.Zero, out type, null, ref size) != 0) return 0;

        var buffer = new byte[size];
        if (RegQueryValueExW(key, valueName, IntPtr.Zero, out type, buffer, ref size) != 0) return 0;

        return type switch
        {
            RegDword when buffer.Length >= 4 => BitConverter.ToUInt32(buffer, 0),
            RegQword when buffer.Length >= 8 => BitConverter.ToInt64(buffer, 0),
            RegBinary when buffer.Length >= 8 => BitConverter.ToInt64(buffer, 0),
            RegBinary when buffer.Length >= 4 => BitConverter.ToUInt32(buffer, 0),
            _ => 0,
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    private static long ReadPhysicalMemory()
    {
        var status = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        return GlobalMemoryStatusEx(ref status) ? (long)status.ullTotalPhys : 0;
    }
}
