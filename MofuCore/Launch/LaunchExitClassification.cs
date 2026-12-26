namespace MofuCore.Launch;

/// <summary>游戏进程退出类型，语义对齐 HMCL <c>ProcessListener.ExitType</c>。</summary>
public enum LaunchExitKind
{
    /// <summary>正常退出（退出码 0，且日志没有崩溃标记）；用户手动停止也归入此类，由 <c>StoppedManually</c> 保留原因。</summary>
    Normal,

    /// <summary>应用层异常退出：非零退出码，或退出码为 0 但日志出现崩溃标记（LaunchWrapper 会吞掉异常后正常退出）。</summary>
    ApplicationError,

    /// <summary>JVM 在游戏主类启动前就失败：Java 版本不兼容、内存参数非法、JVM 参数冲突等。</summary>
    JvmError,

    /// <summary>Unix 下被 SIGKILL（退出码 137）强制终止，常见于 OOM Killer 或用户/系统查杀。</summary>
    Killed,
}

/// <summary>
/// 仅依据退出码与进程输出对退出做第一层分类。规则逐条对照 HMCL <c>ExitWaiter.java:43-62</c>：
/// JVM 初始化错误优先（且要求非零退出码），随后是应用错误/崩溃标记，最后是 Unix SIGKILL。
/// </summary>
public static class LaunchExitClassifier
{
    /// <summary>HMCL 在 LaunchWrapper 等场景下识别的 JVM 初始化错误（仅在退出码非零时生效）。</summary>
    public static readonly IReadOnlyList<string> JvmErrorMarkers =
    [
        "Could not create the Java Virtual Machine.",
        "Error occurred during initialization of VM",
        "A fatal exception has occurred. Program will exit.",
    ];

    /// <summary>
    /// 出现即视为应用层崩溃的标记；即使退出码为 0 也要诊断（LaunchWrapper 捕获异常后会正常退出）。
    /// </summary>
    public static readonly IReadOnlyList<string> ApplicationErrorMarkers =
    [
        "Crash report saved to",
        "Could not save crash report to",
        "This crash report has been saved to:",
        "Unable to launch",
        "An exception was thrown, the game will display an error screen and halt.",
    ];

    /// <summary>
    /// 分类进程退出。
    /// </summary>
    /// <param name="exitCode">游戏进程退出码。</param>
    /// <param name="logText">进程输出（可包含本监听器缓存的最近若干行）。</param>
    /// <param name="unixLike">是否类 Unix 平台；null 时按当前系统判断（Windows 上 137 不当作 SIGKILL）。</param>
    /// <param name="stoppedManually">
    /// 是否是用户主动停止（强制结束进程树）。手动停止会留下非零退出码，部分启动器还会打印崩溃/中断标记，
    /// 但它不是应用崩溃：优先判为 <see cref="LaunchExitKind.Normal"/>，不触发崩溃诊断弹窗。
    /// </param>
    public static LaunchExitKind Classify(int exitCode, string? logText, bool? unixLike = null, bool stoppedManually = false)
    {
        if (stoppedManually)
        {
            return LaunchExitKind.Normal;
        }

        bool isUnixLike = unixLike ?? !OperatingSystem.IsWindows();

        if (exitCode != 0 && ContainsAny(logText, JvmErrorMarkers))
        {
            return LaunchExitKind.JvmError;
        }

        if (exitCode != 0 || ContainsAny(logText, ApplicationErrorMarkers))
        {
            return exitCode == 137 && isUnixLike
                ? LaunchExitKind.Killed
                : LaunchExitKind.ApplicationError;
        }

        return LaunchExitKind.Normal;
    }

    /// <summary>按行分类；空行与 null 会被忽略。</summary>
    public static LaunchExitKind Classify(int exitCode, IEnumerable<string?>? lines, bool? unixLike = null,
        bool stoppedManually = false)
    {
        string text = lines is null
            ? string.Empty
            : string.Join('\n', lines.Where(line => !string.IsNullOrEmpty(line)));
        return Classify(exitCode, text, unixLike, stoppedManually);
    }

    /// <summary>退出类型是否意味着启动流程不应报告“正常退出”。</summary>
    public static bool IsAbnormal(LaunchExitKind kind) => kind != LaunchExitKind.Normal;

    /// <summary>日志中是否出现 JVM 初始化错误标记。</summary>
    public static bool HasJvmErrorMarker(string? logText) => ContainsAny(logText, JvmErrorMarkers);

    /// <summary>日志中是否出现应用层崩溃标记。</summary>
    public static bool HasApplicationErrorMarker(string? logText) => ContainsAny(logText, ApplicationErrorMarkers);

    private static bool ContainsAny(string? text, IReadOnlyList<string> markers)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        foreach (string marker in markers)
        {
            if (text.Contains(marker, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
