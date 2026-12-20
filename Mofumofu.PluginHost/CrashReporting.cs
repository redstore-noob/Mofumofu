using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Mofumofu.PluginHost;

/// <summary>
/// 工作进程面对「插件把进程搞崩」时的系统崩溃处理策略。
///
/// 插件代码跑在宿主划出的沙箱里，恶意插件完全可能把栈打爆（StackOverflowException）。
/// .NET 遇到这种没法捕获的崩溃会走 FailFast，把异常交给 Windows 错误报告（WER）。
/// WER 为了读崩溃进程的内存，会克隆一份该进程的映像并把它挂起 —— 那份克隆体：
/// <list type="bullet">
/// <item>杀不掉：taskkill /F 报「拒绝访问」，只有 TerminateProcess 才终止得了；</item>
/// <item>一直占着 Mofumofu.PluginHost.dll 的文件锁：dotnet build 复制不了工作进程产物
/// （MSB3021 / MSB3027），安装器也覆盖不掉旧文件，升级直接失败。</item>
/// </list>
///
/// 崩溃本身必须保留（宿主靠进程退出感知插件挂了），但没必要让系统来接管：
/// 工作进程启动时关掉系统的崩溃接管，进程该怎么死还是怎么死，只是不会留下那份杀不掉的克隆体。
/// </summary>
internal static class CrashReporting
{
    /// <summary>SEM_FAILCRITICALERRORS：出现严重错误（栈溢出等）时直接结束进程，不走系统错误处理那条路。</summary>
    public const uint SemFailCriticalErrors = 0x0001;

    /// <summary>SEM_NOGPFAULTERRBOX：不弹系统故障错误框，崩溃不再被转交给错误报告服务。</summary>
    public const uint SemNoGpFaultErrorBox = 0x0002;

    /// <summary>工作进程启动时设置的错误模式：崩溃既不弹错误框，也不交给 Windows 错误报告。</summary>
    public const uint DisabledFlags = SemFailCriticalErrors | SemNoGpFaultErrorBox;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SetErrorMode(uint newMode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetErrorMode();

    /// <summary>关掉本进程的故障错误框 / 错误报告接管（仅 Windows 有这套机制）。</summary>
    [SupportedOSPlatform("windows")]
    public static uint DisableSystemCrashHandler() => SetErrorMode(GetErrorMode() | DisabledFlags);

    /// <summary>当前进程的错误模式（诊断用）。</summary>
    [SupportedOSPlatform("windows")]
    public static uint CurrentErrorMode() => GetErrorMode();
}
