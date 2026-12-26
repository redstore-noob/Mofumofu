using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace MofuCore.Launch;

/// <summary>
/// 进程树解析时使用的进程快照条目：只保留选择所需的最小字段，避免持有未选中的 Process 对象。
/// WorkingSetBytes 为 0 表示未知（非 Windows 或查询失败）。
/// </summary>
internal readonly record struct GameProcessCandidate(int Pid, int ParentPid, string Name, long WorkingSetBytes = 0);

/// <summary>
/// 从启动器已拉起的根进程树中解析真正承载游戏窗口的进程，供 <see cref="MinecraftLaunchResult"/> 记录实际游戏进程。
/// <para>
/// 背景：Windows 上 <c>C:\Program Files\Common Files\Oracle\Java\javapath\java.exe</c> 只是转发用的 stub，
/// 用户配置的 wrapper command（cmd/PowerShell 脚本、gamemoderun 等）同样会多出一层或几层包装进程。
/// 直接 Process.Start 得到的是包装进程：工作集很小、MainWindowHandle 恒为 0，真正承载游戏窗口的 JVM 是它的后代。
/// </para>
/// <para>
/// 启发式（与 HMCL 等启动器“找进程树里的 java 子进程”的思路一致）：
/// 1. 有名字为 java/javaw 的后代（去 .exe、忽略大小写）时，优先选最深的 Java 类后代：根 stub 也叫 java.exe，
///    但真正的 JVM 是它的子进程；同深度时工作集更大的更像游戏 JVM，再按 PID 较小者优先，保证结果确定。
/// 2. 轮询期间一旦选中 Java 类后代就提前结束；唯一的例外是该 java 进程的映像路径本身仍在 javapath 目录下
///    （wrapper 把 javapath stub 也包进了进程树，此时选中的只是 stub），这种情况继续等它的子进程出现。
/// 3. 超时仍没有真正的 Java 类后代时，回退选最深的后代（同深度再按工作集、PID）；例如包装脚本本身。
///    控制台宿主等辅助进程（conhost.exe、OpenConsole.exe）不参与候选；若唯一 Java 类后代仍是 javapath stub，
///    也不把它当作实际游戏进程。没有可用后代时回退根进程本身。
/// </para>
/// <para>
/// 平台限制：Windows 用 Toolhelp32Snapshot 取全量进程表（不依赖 wmic）；Linux 读 /proc/&lt;pid&gt;/status；
/// macOS 调系统自带的 <c>ps -axo pid=,ppid=,comm=</c>；其它平台不做猜测，直接回退根进程。
/// 所有失败（权限不足、进程中途退出、系统调用异常）都会被吞掉并安全回退，不向调用方抛异常。
/// </para>
/// </summary>
internal static class GameProcessResolver
{
    /// <summary>轮询间隔：足够轻量，又能让 cmd/PowerShell 包装层在超时前把 JVM 拉起来。</summary>
    private const int PollIntervalMs = 50;

    private const uint SnapshotProcessesFlag = 0x00000002;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int MaxImagePathLength = 1024;

    private static readonly IntPtr InvalidHandleValue = new(-1);

    /// <summary>
    /// 解析实际承载游戏的进程。调用方保证 <paramref name="rootProcess"/> 是启动器刚 Process.Start 出来的根进程。
    /// 返回的进程可能是 rootProcess 本身（无需解析或解析失败时），也可能是新取得的子进程 Process（由调用方负责释放）；
    /// 未选中的候选进程对象都在方法内部释放，不会泄漏。
    /// </summary>
    /// <param name="rootProcess">启动器直接拉起的根进程，根自身永远不会作为“后代”返回。</param>
    /// <param name="launchedProgram">实际传给 Process.Start 的程序（无 wrapper 时即 java 可执行文件路径）。</param>
    /// <param name="usedWrapper">是否通过用户配置的 wrapper command 启动。</param>
    /// <param name="log">可选的启动日志回调，用于记录识别结果或调试信息。</param>
    /// <param name="discoveryTimeoutMs">等待包装进程拉起真正游戏进程的最长时间（毫秒）；&lt;= 0 时只立即检查一次。</param>
    internal static Process ResolveGameProcess(
        Process rootProcess,
        string launchedProgram,
        bool usedWrapper,
        Action<string>? log = null,
        int discoveryTimeoutMs = 1500)
    {
        ArgumentNullException.ThrowIfNull(rootProcess);

        // 快速路径：没有 wrapper 且程序不在 javapath 目录下，根进程就是真正的 JVM，直接返回，不等待也不枚举。
        if (!usedWrapper && !IsJavapathLauncher(launchedProgram))
        {
            return rootProcess;
        }

        int rootPid;
        try
        {
            rootPid = rootProcess.Id;
        }
        catch (Exception e)
        {
            log?.Invoke($"读取根进程 ID 失败，回退到根进程：{e.Message}");
            return rootProcess;
        }

        int timeoutMs = Math.Max(0, discoveryTimeoutMs);
        log?.Invoke($"根进程为 {DescribeRootProcess(rootProcess, launchedProgram)}，正在进程树中识别实际游戏进程（最多等待 {timeoutMs} ms）…");

        try
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            GameProcessCandidate? latestBest = null;
            GameProcessCandidate? timedOutStub = null;
            int lastReportedStubPid = -1;

            while (true)
            {
                List<GameProcessCandidate>? snapshot = SnapshotProcesses();
                if (snapshot is null)
                {
                    // 不支持的平台或系统调用失败：不猜，安全回退根进程。
                    log?.Invoke("当前平台无法枚举进程树，回退到根进程。");
                    return rootProcess;
                }

                // 只给根进程的后代补充工作集，避免给整张进程表逐个打开进程。
                List<GameProcessCandidate> descendants = AttachWorkingSets(EnumerateDescendants(rootPid, snapshot));
                GameProcessCandidate? best = SelectBestGameProcess(rootPid, descendants);

                if (best is { } candidate && IsJavaLikeProcessName(candidate.Name))
                {
                    if (IsJavapathStubProcess(candidate))
                    {
                        // 选中的 java 仍是 javapath 转发 stub（wrapper 把它也包进了进程树）：真正的 JVM 是它的子进程，继续等。
                        // 不把 stub 记为超时回退目标：拿它当 result.Process 仍然没有游戏窗口，回退根进程更诚实。
                        timedOutStub = candidate;
                        latestBest = null;
                        if (lastReportedStubPid != candidate.Pid)
                        {
                            lastReportedStubPid = candidate.Pid;
                            log?.Invoke($"发现 Java 包装进程：{candidate.Name}（PID {candidate.Pid}，父进程 {candidate.ParentPid}），继续等待真正的游戏进程…");
                        }
                    }
                    else
                    {
                        return AdoptChildProcess(rootPid, candidate, log) ?? rootProcess;
                    }
                }
                else
                {
                    // 非 Java 后代只作为超时回退；一旦重新选出 Java 类候选就以新结果为准。
                    latestBest = best;
                    timedOutStub = null;
                }

                long elapsed = stopwatch.ElapsedMilliseconds;
                if (elapsed >= timeoutMs)
                {
                    break;
                }

                // 睡到下一个轮询点，但不睡过超时边界；保证超时后至少完成过一次检查。
                int sleepMs = (int)Math.Min(PollIntervalMs, timeoutMs - elapsed);
                if (sleepMs > 0)
                {
                    Thread.Sleep(sleepMs);
                }
            }

            if (latestBest is { } fallback)
            {
                log?.Invoke($"等待 {timeoutMs} ms 后仍未确认到 Java 游戏进程，回退到候选后代：{fallback.Name}（PID {fallback.Pid}，父进程 {fallback.ParentPid}）。");
                return AdoptChildProcess(rootPid, fallback, log) ?? rootProcess;
            }

            if (timedOutStub is { } stub)
            {
                log?.Invoke($"等待 {timeoutMs} ms 后仅发现 javapath 转发进程：{stub.Name}（PID {stub.Pid}，父进程 {stub.ParentPid}），未确认到实际游戏进程，回退到根进程。");
                return rootProcess;
            }

            log?.Invoke("根进程下没有发现后代进程，回退到根进程。");
            return rootProcess;
        }
        catch (Exception e)
        {
            // 解析只是增强信息：任何意外都不能影响游戏启动，最差回退根进程。
            log?.Invoke($"识别实际游戏进程失败，回退到根进程：{e.Message}");
            return rootProcess;
        }
    }

    /// <summary>
    /// 纯选择函数（不访问系统）：从进程快照里选出最可能的游戏进程；没有任何后代时返回 null。
    /// 规则：Java 类后代优先于任何非 Java 后代（即使非 Java 更深）；同类中深度优先，其次工作集大者，再其次 PID 小者。
    /// 根进程永远不会作为结果返回。
    /// </summary>
    internal static GameProcessCandidate? SelectBestGameProcess(int rootPid, IReadOnlyList<GameProcessCandidate> processes)
    {
        List<(GameProcessCandidate Process, int Depth)> descendants = TraverseDescendants(rootPid, processes);
        if (descendants.Count == 0)
        {
            return null;
        }

        GameProcessCandidate? bestJava = null;
        int bestJavaDepth = -1;
        GameProcessCandidate? bestAny = null;
        int bestAnyDepth = -1;
        foreach ((GameProcessCandidate candidate, int depth) in descendants)
        {
            // conhost/OpenConsole 是 Windows 控制台宿主，不是游戏进程：即使没有 Java 类后代也不能选中它们。
            if (!IsAuxiliaryProcessName(candidate.Name) && IsBetterCandidate(candidate, depth, bestAny, bestAnyDepth))
            {
                bestAny = candidate;
                bestAnyDepth = depth;
            }

            if (IsJavaLikeProcessName(candidate.Name) && IsBetterCandidate(candidate, depth, bestJava, bestJavaDepth))
            {
                bestJava = candidate;
                bestJavaDepth = depth;
            }
        }

        return bestJava ?? bestAny;
    }

    /// <summary>纯选择函数的 PID 版本：没有后代（或没有可用后代）时返回 rootPid 表示回退根进程。</summary>
    internal static int SelectBestGameProcessPid(int rootPid, IReadOnlyList<GameProcessCandidate> processes)
        => SelectBestGameProcess(rootPid, processes)?.Pid ?? rootPid;

    /// <summary>进程名归一化：去空白与引号、只保留文件名、去掉 .exe 后缀（忽略大小写）。</summary>
    internal static string NormalizeProcessName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return string.Empty;
        }

        string name = processName.Trim().Trim('"');
        int separator = name.LastIndexOfAny(['/', '\\']);
        if (separator >= 0)
        {
            name = name[(separator + 1)..];
        }

        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }

        return name;
    }

    /// <summary>Java 类进程名：java / javaw（可带 .exe 或目录、忽略大小写）；javac、javafx、java16 等都不算。</summary>
    internal static bool IsJavaLikeProcessName(string? processName)
    {
        string name = NormalizeProcessName(processName);
        return string.Equals(name, "java", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "javaw", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 控制台辅助进程：Windows 的控制台宿主 conhost.exe / OpenConsole.exe 常作为 cmd、PowerShell、Java 的子进程出现。
    /// 它们永远不是游戏进程，不能作为无 Java 后代时的回退候选。
    /// </summary>
    internal static bool IsAuxiliaryProcessName(string? processName)
    {
        string name = NormalizeProcessName(processName);
        return string.Equals(name, "conhost", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "OpenConsole", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 判断启动程序是否是 Oracle javapath 风格 stub：完整路径或目录名含 javapath（忽略大小写）。
    /// 这类程序即使没有 wrapper 也需要向下找真正的 JVM。裸命令名 java 无法判断，按非 stub 处理。
    /// </summary>
    internal static bool IsJavapathLauncher(string? launchedProgram)
    {
        if (string.IsNullOrWhiteSpace(launchedProgram))
        {
            return false;
        }

        string path = launchedProgram.Trim().Trim('"');
        return path.Contains("javapath", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 取当前整张进程表的轻量快照（仅 PID、父 PID、进程名；工作集为 0，后续只为后代补充）。
    /// 不支持的平台或快照失败返回 null，由调用方安全回退根进程。
    /// </summary>
    internal static List<GameProcessCandidate>? SnapshotProcesses()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return SnapshotWindowsProcesses();
            }

            if (OperatingSystem.IsLinux())
            {
                return SnapshotLinuxProcesses();
            }

            if (OperatingSystem.IsMacOS())
            {
                return SnapshotMacOsProcesses();
            }

            return null;
        }
        catch (Exception)
        {
            // 枚举只是启发式增强：任何平台异常都按“拿不到快照”处理。
            return null;
        }
    }

    /// <summary>
    /// 计算 rootPid 的所有后代（不含根自身），按广度优先顺序返回。快照可以包含整张进程表，也可以只含部分条目；
    /// 不可达的进程与根自身都会被忽略；遇到重复 PID 或父子成环时以先访问到的为准，不会死循环。
    /// </summary>
    internal static List<GameProcessCandidate> EnumerateDescendants(int rootPid, IReadOnlyList<GameProcessCandidate> processes)
    {
        List<(GameProcessCandidate Process, int Depth)> descendants = TraverseDescendants(rootPid, processes);
        List<GameProcessCandidate> result = new(descendants.Count);
        foreach ((GameProcessCandidate process, _) in descendants)
        {
            result.Add(process);
        }

        return result;
    }

    private static List<(GameProcessCandidate Process, int Depth)> TraverseDescendants(int rootPid, IReadOnlyList<GameProcessCandidate> processes)
    {
        List<(GameProcessCandidate Process, int Depth)> descendants = [];
        if (processes is null || processes.Count == 0)
        {
            return descendants;
        }

        Dictionary<int, List<GameProcessCandidate>> childrenByParent = new();
        foreach (GameProcessCandidate process in processes)
        {
            // 根自身永远不算后代：即使调用方的快照把根塞了进来，或父子关系因 PID 复用出现自环。
            if (process.Pid == rootPid)
            {
                continue;
            }

            if (!childrenByParent.TryGetValue(process.ParentPid, out List<GameProcessCandidate>? siblings))
            {
                siblings = [];
                childrenByParent[process.ParentPid] = siblings;
            }

            siblings.Add(process);
        }

        HashSet<int> visited = [rootPid];
        Queue<(int Pid, int Depth)> queue = new();
        queue.Enqueue((rootPid, 0));
        while (queue.Count > 0)
        {
            (int parentPid, int parentDepth) = queue.Dequeue();
            if (!childrenByParent.TryGetValue(parentPid, out List<GameProcessCandidate>? children))
            {
                continue;
            }

            foreach (GameProcessCandidate child in children)
            {
                if (!visited.Add(child.Pid))
                {
                    continue;
                }

                int depth = parentDepth + 1;
                descendants.Add((child, depth));
                queue.Enqueue((child.Pid, depth));
            }
        }

        return descendants;
    }

    private static bool IsBetterCandidate(GameProcessCandidate candidate, int depth, GameProcessCandidate? current, int currentDepth)
    {
        if (current is null)
        {
            return true;
        }

        if (depth != currentDepth)
        {
            return depth > currentDepth;
        }

        long workingSet = Math.Max(0, candidate.WorkingSetBytes);
        long currentWorkingSet = Math.Max(0, current.Value.WorkingSetBytes);
        if (workingSet != currentWorkingSet)
        {
            return workingSet > currentWorkingSet;
        }

        // 深度与工作集都一样时取 PID 较小者（通常创建更早），保证结果稳定、可测试。
        return candidate.Pid < current.Value.Pid;
    }

    /// <summary>
    /// 给候选后代补充工作集大小（同深度排序用）。用 Process.GetProcessById 拿到的临时 Process 一律释放；
    /// 进程已退出或无权访问的候选直接剔除；能拿到 Process 但读不到工作集时记 0（只影响同深度排序）。
    /// </summary>
    private static List<GameProcessCandidate> AttachWorkingSets(List<GameProcessCandidate> descendants)
    {
        List<GameProcessCandidate> result = new(descendants.Count);
        foreach (GameProcessCandidate candidate in descendants)
        {
            Process? process = null;
            try
            {
                process = Process.GetProcessById(candidate.Pid);
                long workingSet;
                try
                {
                    workingSet = process.WorkingSet64;
                }
                catch (Exception)
                {
                    workingSet = 0;
                }

                result.Add(candidate with { WorkingSetBytes = Math.Max(0, workingSet) });
            }
            catch (Exception)
            {
                // 快照与查询之间进程已退出（或无权访问）：不再作为候选，避免选中一个已经拿不到的 PID。
            }
            finally
            {
                process?.Dispose();
            }
        }

        return result;
    }

    /// <summary>
    /// 用 Process.GetProcessById 取回选中子进程的新 Process 对象；失败（刚好退出/无权限）返回 null，由调用方回退根进程。
    /// 根 PID 永远不会在这里被返回。
    /// </summary>
    private static Process? AdoptChildProcess(int rootPid, GameProcessCandidate candidate, Action<string>? log)
    {
        if (candidate.Pid == rootPid)
        {
            return null;
        }

        try
        {
            Process child = Process.GetProcessById(candidate.Pid);
            log?.Invoke($"识别到实际游戏进程：{candidate.Name}（PID {candidate.Pid}，父进程 {candidate.ParentPid}）");
            return child;
        }
        catch (Exception e)
        {
            log?.Invoke($"无法取得实际游戏进程 {candidate.Name}（PID {candidate.Pid}）：{e.Message}，回退到根进程。");
            return null;
        }
    }

    private static string DescribeRootProcess(Process rootProcess, string launchedProgram)
    {
        try
        {
            return $"{rootProcess.ProcessName}（PID {rootProcess.Id}，启动程序：{launchedProgram}）";
        }
        catch (Exception)
        {
            return $"PID {rootProcess.Id}（启动程序：{launchedProgram}）";
        }
    }

    /// <summary>
    /// 当前选中的 java 后代是否仍只是 javapath 转发 stub：只看 Windows 进程映像路径（QueryFullProcessImageName）。
    /// 查询不到时保守地当作真正 JVM，避免因权限或平台差异白等满超时；非 Windows 没有 javapath 概念。
    /// </summary>
    private static bool IsJavapathStubProcess(GameProcessCandidate candidate)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        string? imagePath = TryGetProcessImagePath(candidate.Pid);
        return imagePath is not null && IsJavapathLauncher(imagePath);
    }

    private static string? TryGetProcessImagePath(int pid)
    {
        IntPtr handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            StringBuilder buffer = new(MaxImagePathLength);
            uint length = (uint)buffer.Capacity;
            if (!QueryFullProcessImageNameW(handle, 0, buffer, ref length))
            {
                return null;
            }

            return buffer.ToString();
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            _ = CloseHandle(handle);
        }
    }

    // ------------------------------------------------------------------
    // Windows：Toolhelp32Snapshot 全量进程快照（PID、父 PID、exe 名），不依赖 wmic。
    // ------------------------------------------------------------------

    private static List<GameProcessCandidate>? SnapshotWindowsProcesses()
    {
        IntPtr snapshot = CreateToolhelp32Snapshot(SnapshotProcessesFlag, 0);
        if (snapshot == IntPtr.Zero || snapshot == InvalidHandleValue)
        {
            return null;
        }

        try
        {
            uint entrySize = (uint)Marshal.SizeOf<ProcessEntry32>();
            ProcessEntry32 entry = new() { DwSize = entrySize };
            List<GameProcessCandidate> processes = [];
            if (Process32FirstW(snapshot, ref entry))
            {
                do
                {
                    processes.Add(new GameProcessCandidate(
                        (int)entry.Th32ProcessID,
                        (int)entry.Th32ParentProcessID,
                        entry.SzExeFile ?? string.Empty));
                    entry.DwSize = entrySize;
                }
                while (Process32NextW(snapshot, ref entry));
            }

            return processes;
        }
        finally
        {
            _ = CloseHandle(snapshot);
        }
    }

    // ------------------------------------------------------------------
    // Linux：遍历 /proc/<pid>/status，取 Name 与 PPid；读不到的进程（已退出/受限）直接跳过。
    // ------------------------------------------------------------------

    private static List<GameProcessCandidate>? SnapshotLinuxProcesses()
    {
        string[] directories;
        try
        {
            directories = Directory.GetDirectories("/proc");
        }
        catch (Exception)
        {
            return null;
        }

        List<GameProcessCandidate> processes = [];
        foreach (string directory in directories)
        {
            if (!int.TryParse(Path.GetFileName(directory), NumberStyles.None, CultureInfo.InvariantCulture, out int pid) || pid <= 0)
            {
                continue;
            }

            try
            {
                string? processName = null;
                int parentPid = -1;
                foreach (string line in File.ReadLines(Path.Combine(directory, "status")))
                {
                    if (line.StartsWith("Name:", StringComparison.Ordinal))
                    {
                        processName = line["Name:".Length..].Trim();
                    }
                    else if (line.StartsWith("PPid:", StringComparison.Ordinal)
                        && int.TryParse(line["PPid:".Length..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedParent))
                    {
                        parentPid = parsedParent;
                    }

                    if (processName is not null && parentPid >= 0)
                    {
                        break;
                    }
                }

                if (processName is not null && parentPid >= 0)
                {
                    processes.Add(new GameProcessCandidate(pid, parentPid, processName));
                }
            }
            catch (Exception)
            {
                // 进程在读取期间退出，或无权读取其 status：跳过这一项。
            }
        }

        return processes;
    }

    // ------------------------------------------------------------------
    // macOS：调用系统自带 ps 取 pid/ppid/comm。comm 可能是完整路径（也可能含空格），只切前两列。
    // 工作集不在这里取（后续 Process.WorkingSet64 拿不到就记 0），排序退化为深度 + PID。
    // ------------------------------------------------------------------

    private static List<GameProcessCandidate>? SnapshotMacOsProcesses()
    {
        try
        {
            ProcessStartInfo startInfo = new("ps")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            startInfo.ArgumentList.Add("-axo");
            startInfo.ArgumentList.Add("pid=,ppid=,comm=");

            using Process? ps = Process.Start(startInfo);
            if (ps is null)
            {
                return null;
            }

            string output = ps.StandardOutput.ReadToEnd();
            _ = ps.StandardError.ReadToEnd();
            if (!ps.WaitForExit(1500))
            {
                try
                {
                    ps.Kill(entireProcessTree: true);
                }
                catch (Exception)
                {
                }

                return null;
            }

            if (ps.ExitCode != 0)
            {
                return null;
            }

            List<GameProcessCandidate> processes = [];
            foreach (string rawLine in output.Split('\n'))
            {
                string line = rawLine.Trim();
                if (line.Length == 0)
                {
                    continue;
                }

                // 最多切三列：pid、ppid、comm（comm 内部可能还有空格，原样保留）。
                string[] parts = line.Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2
                    || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid)
                    || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parentPid))
                {
                    continue;
                }

                string command = parts.Length >= 3 ? parts[2] : string.Empty;
                processes.Add(new GameProcessCandidate(pid, parentPid, command));
            }

            return processes;
        }
        catch (Exception)
        {
            // ps 不存在、被安全策略拦截或输出异常：按“拿不到快照”处理，回退根进程。
            return null;
        }
    }

    // ------------------------------------------------------------------
    // Windows P/Invoke 声明。
    // ------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint DwSize;
        public uint CntUsage;
        public uint Th32ProcessID;
        public IntPtr Th32DefaultHeapID;
        public uint Th32ModuleID;
        public uint CntThreads;
        public uint Th32ParentProcessID;
        public int PcPriClassBase;
        public uint DwFlags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string SzExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32FirstW(IntPtr hSnapshot, ref ProcessEntry32 lppe);

    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32NextW(IntPtr hSnapshot, ref ProcessEntry32 lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
