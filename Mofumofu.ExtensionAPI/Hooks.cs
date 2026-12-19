namespace Mofumofu.ExtensionAPI;

/// <summary>
/// 启动钩子：插件入口类同时实现本接口即被宿主自动发现并调用（不需要注册）。
/// 钩子在工作进程里执行：LaunchingAsync 单个钩子 5 秒超时，抛异常 / 超时 / 进程断开一律按“放行”处理并记日志。
/// 所有成员都有默认空实现，只需重写关心的钩子。
/// </summary>
public interface ILaunchHook
{
    /// <summary>
    /// 启动前调用：返回 true 放行；返回 false 或调用 <see cref="ILaunchContext.Cancel"/> 拦截。
    /// 通过 <see cref="ILaunchContext.TryAddJvmArgument"/> 注入的 JVM 参数会经过白名单校验后被采用。
    /// </summary>
    Task<bool> LaunchingAsync(ILaunchContext launch) => Task.FromResult(true);

    /// <summary>游戏崩溃退出时调用（带诊断摘要）。</summary>
    void GameCrashed(string crashedLog) { }

    /// <summary>游戏正常退出或手动停止时调用；崩溃走 <see cref="GameCrashed"/>，不会到这里。</summary>
    void GameStopped(GameSession session) { }
}

/// <summary>一次启动的上下文：宿主在启动前装好递给钩子。</summary>
public interface ILaunchContext
{
    /// <summary>实例 id。</summary>
    string InstanceId { get; }

    /// <summary>游戏版本号。</summary>
    string VersionId { get; }

    /// <summary>游戏目录（只读事实）。</summary>
    string GameDirectory { get; }

    /// <summary>只读视图：即便强转成 IList&lt;string&gt;，宿主返回的守卫列表也会对写操作再做一次白名单校验。</summary>
    IReadOnlyList<string> JvmArguments { get; }

    /// <summary>
    /// 追加 JVM 参数的受控入口：按 <see cref="JvmArgumentPolicy"/> 白名单校验，
    /// 拒绝空白与控制字符注入，被拒绝时不改动列表并返回 false。
    /// </summary>
    bool TryAddJvmArgument(string argument)
    {
        if (!JvmArgumentPolicy.IsAllowed(argument))
        {
            return false;
        }
        if (JvmArguments is IList<string> writable)
        {
            writable.Add(argument);
            return true;
        }
        return false;
    }

    /// <summary>拦截本次启动；reason 会直接展示给玩家。</summary>
    void Cancel(string reason);
}

/// <summary>
/// JVM 参数白名单：采用“前缀白名单 + 高危子串黑名单”双重约束，默认拒绝一切未显式放行的参数。
/// </summary>
public static class JvmArgumentPolicy
{
    /// <summary>大小写敏感。标准 JVM 调优参数，不能改写 classpath / 挂载代理。</summary>
    private static readonly string[] AllowedPrefixes =
    {
        "-Xms", "-Xmx", "-Xss", "-Xmn",
        "-XX:",
        "-D",
        "-ea", "-da", "-esa", "-dsa",
        "-verbose:",
        "--add-opens=", "--add-exports=",
    };

    private static readonly string[] ForbiddenSubstrings =
    {
        "javaagent", "agentlib", "agentpath",
        "bootclasspath", "patch-module", "module-path", "class-path",
        "-cp", "-jar",
        "runjdwp", "Xdebug",
        "OnError", "OnOutOfMemoryError",
        "StartFlightRecording", "FlightRecorderOptions", "CompilerCommandFile",
        "java.system.class.loader", "com.sun.management",
        "java.rmi.server.codebase", "java.security.policy",
    };

    /// <summary>参数是否允许注入：必须是白名单前缀、且不含任何高危子串与空白 / 控制字符。</summary>
    public static bool IsAllowed(string? argument)
    {
        if (string.IsNullOrWhiteSpace(argument))
        {
            return false;
        }

        foreach (char c in argument)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                return false;
            }
        }

        foreach (string forbidden in ForbiddenSubstrings)
        {
            if (argument.Contains(forbidden, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        foreach (string prefix in AllowedPrefixes)
        {
            if (argument.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
