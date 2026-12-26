using System.Diagnostics;
using MofuCore.Launch;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 游戏进程树解析回归测试：
/// 1) 纯选择逻辑（<see cref="GameProcessResolver.SelectBestGameProcessPid"/>）覆盖 javapath、wrapper 多层包装、
///    非 Java 后代回退、无后代回退与根进程排除等规则；
/// 2) Windows 上真实拉起 cmd -> ping / cmd -> java.exe（ping 副本）进程树，验证返回的是子进程而非包装根。
/// 真实进程测试在非 Windows 上直接返回（跳过），纯逻辑测试跨平台可跑。
/// </summary>
public sealed class GameProcessResolverTests
{
    // ------------------------------------------------------------------
    // 进程名 / javapath 识别
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("java", true)]
    [InlineData("java.exe", true)]
    [InlineData("JAVA.EXE", true)]
    [InlineData("javaw", true)]
    [InlineData("javaw.exe", true)]
    [InlineData("Javaw.EXE", true)]
    [InlineData(@"C:\Program Files\Java\jdk-21\bin\java.exe", true)]
    [InlineData("/usr/lib/jvm/java-21/bin/java", true)]
    [InlineData("javac.exe", false)]
    [InlineData("javafx.exe", false)]
    [InlineData("java16.exe", false)]
    [InlineData("myjava", false)]
    [InlineData("java.exe.bak", false)]
    [InlineData("cmd.exe", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(null, false)]
    public void Only_java_and_javaw_names_are_java_like(string? processName, bool expected)
    {
        Assert.Equal(expected, GameProcessResolver.IsJavaLikeProcessName(processName));
    }

    [Theory]
    [InlineData(@"C:\Program Files\Common Files\Oracle\Java\javapath\java.exe", true)]
    [InlineData(@"C:\Program Files\Common Files\Oracle\Java\javapath\javaw.exe", true)]
    [InlineData(@"C:\Program Files\Common Files\Oracle\Java\javapath_target_123\java.exe", true)]
    [InlineData("C:/Program Files/Common Files/Oracle/Java/javapath/java.exe", true)]
    [InlineData("\"C:\\Program Files\\Common Files\\Oracle\\Java\\javapath\\java.exe\"", true)]
    [InlineData(@"C:\Program Files\Java\jdk-21\bin\java.exe", false)]
    [InlineData("/usr/lib/jvm/java-21-openjdk/bin/java", false)]
    [InlineData("java", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Javapath_launcher_detection_matches_oracle_stub_paths(string? program, bool expected)
    {
        Assert.Equal(expected, GameProcessResolver.IsJavapathLauncher(program));
    }

    [Theory]
    [InlineData("conhost.exe", true)]
    [InlineData("CONHOST.EXE", true)]
    [InlineData("C:\\Windows\\System32\\conhost.exe", true)]
    [InlineData("OpenConsole.exe", true)]
    [InlineData("openconsole", true)]
    [InlineData("java.exe", false)]
    [InlineData("cmd.exe", false)]
    [InlineData("windows-terminal.exe", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Console_host_processes_are_recognized_as_auxiliary(string? processName, bool expected)
    {
        Assert.Equal(expected, GameProcessResolver.IsAuxiliaryProcessName(processName));
    }

    // ------------------------------------------------------------------
    // 纯选择逻辑
    // ------------------------------------------------------------------

    [Fact]
    public void Javapath_root_selects_its_java_child()
    {
        const int rootPid = 1000;
        GameProcessCandidate[] processes =
        [
            new(rootPid, 500, "java.exe"),      // javapath stub（根）
            new(1001, rootPid, "java.exe"),     // stub 拉起的真正 JVM
        ];

        Assert.True(GameProcessResolver.IsJavapathLauncher(@"C:\Program Files\Common Files\Oracle\Java\javapath\java.exe"));
        Assert.Equal(1001, GameProcessResolver.SelectBestGameProcessPid(rootPid, processes));
        GameProcessCandidate? best = GameProcessResolver.SelectBestGameProcess(rootPid, processes);
        Assert.NotNull(best);
        Assert.Equal(1001, best!.Value.Pid);
        Assert.Equal(rootPid, best.Value.ParentPid);
    }

    [Fact]
    public void Wrapper_shell_java_chain_selects_deepest_java()
    {
        const int rootPid = 2000;
        GameProcessCandidate[] processes =
        [
            new(rootPid, 1, "cmd.exe"),           // 包装命令（根）
            new(2100, rootPid, "powershell.exe"), // 包装脚本
            new(2200, 2100, "java.exe"),          // 真正 JVM
            new(2300, 2200, "conhost.exe"),       // JVM 的辅助子进程：不是 Java，不能因为更深而选它
        ];

        Assert.Equal(2200, GameProcessResolver.SelectBestGameProcessPid(rootPid, processes));
    }

    [Fact]
    public void Wrapper_javapath_stub_chain_selects_deeper_real_java_even_if_stub_reports_more_memory()
    {
        const int rootPid = 2500;
        GameProcessCandidate[] processes =
        [
            new(rootPid, 1, "cmd.exe"),
            new(2510, rootPid, "java.exe", 512L * 1024 * 1024), // 被 wrapper 包了一层的 javapath stub
            new(2520, 2510, "javaw.exe", 8L * 1024 * 1024),      // 真正的游戏 JVM（javaw 也属 Java 类），深度优先于工作集
        ];

        // 深度优先：即使浅层 stub 当前工作集更大，也要选更深的真正 JVM。
        Assert.Equal(2520, GameProcessResolver.SelectBestGameProcessPid(rootPid, processes));
    }

    [Fact]
    public void Without_java_descendant_selects_deepest_descendant()
    {
        const int rootPid = 3000;
        GameProcessCandidate[] processes =
        [
            new(rootPid, 1, "cmd.exe"),
            new(3100, rootPid, "powershell.exe"),
            new(3200, 3100, "wrapper-helper.exe"),
            new(3300, rootPid, "conhost.exe"), // 与 3100 同深度，但不是最深
        ];

        Assert.Equal(3200, GameProcessResolver.SelectBestGameProcessPid(rootPid, processes));
    }

    [Fact]
    public void Console_host_helpers_are_never_selected_even_when_deeper_than_real_work()
    {
        const int rootPid = 3500;
        // cmd -> conhost / OpenConsole 是控制台程序附带的辅助进程；即使没有 Java 后代，也不能把 conhost 交给调用方当游戏进程。
        GameProcessCandidate[] onlyHelpers =
        [
            new(rootPid, 1, "cmd.exe"),
            new(3510, rootPid, "conhost.exe", 12L * 1024 * 1024),
            new(3520, 3510, "OpenConsole.exe", 20L * 1024 * 1024),
        ];
        Assert.Null(GameProcessResolver.SelectBestGameProcess(rootPid, onlyHelpers));
        Assert.Equal(rootPid, GameProcessResolver.SelectBestGameProcessPid(rootPid, onlyHelpers));

        // 有更深层的 conhost，也有非辅助的真实包装进程时，选真实包装进程，而不是更深的 conhost。
        GameProcessCandidate[] helperDeeperThanWrapper =
        [
            new(rootPid, 1, "cmd.exe"),
            new(3530, rootPid, "wrapper-helper.exe"),
            new(3540, 3530, "conhost.exe", 30L * 1024 * 1024),
        ];
        Assert.Equal(3530, GameProcessResolver.SelectBestGameProcessPid(rootPid, helperDeeperThanWrapper));

        // 有 Java 类后代时仍选 Java，不受辅助进程过滤影响。
        GameProcessCandidate[] javaWithHelpers =
        [
            new(rootPid, 1, "cmd.exe"),
            new(3550, rootPid, "java.exe", 128L * 1024 * 1024),
            new(3560, 3550, "conhost.exe", 8L * 1024 * 1024),
        ];
        Assert.Equal(3550, GameProcessResolver.SelectBestGameProcessPid(rootPid, javaWithHelpers));
    }

    [Fact]
    public void Same_depth_java_candidates_prefer_larger_working_set_then_smaller_pid()
    {
        const int rootPid = 4000;
        const long mb = 1024L * 1024;
        GameProcessCandidate[] byWorkingSet =
        [
            new(rootPid, 1, "cmd.exe"),
            new(4100, rootPid, "java.exe", 64 * mb),
            new(4101, rootPid, "java.exe", 256 * mb),
        ];
        Assert.Equal(4101, GameProcessResolver.SelectBestGameProcessPid(rootPid, byWorkingSet));

        GameProcessCandidate[] sameWorkingSet =
        [
            new(rootPid, 1, "cmd.exe"),
            new(4205, rootPid, "java.exe", 128 * mb),
            new(4202, rootPid, "java.exe", 128 * mb),
        ];
        Assert.Equal(4202, GameProcessResolver.SelectBestGameProcessPid(rootPid, sameWorkingSet));
    }

    [Fact]
    public void Same_depth_non_java_fallback_prefers_larger_working_set_then_smaller_pid()
    {
        const int rootPid = 4500;
        const long mb = 1024L * 1024;
        GameProcessCandidate[] byWorkingSet =
        [
            new(rootPid, 1, "cmd.exe"),
            new(4501, rootPid, "wrapper-a.exe", 32 * mb),
            new(4502, rootPid, "wrapper-b.exe", 96 * mb),
        ];
        Assert.Equal(4502, GameProcessResolver.SelectBestGameProcessPid(rootPid, byWorkingSet));

        GameProcessCandidate[] sameWorkingSet =
        [
            new(rootPid, 1, "cmd.exe"),
            new(4605, rootPid, "wrapper.exe", 48 * mb),
            new(4602, rootPid, "wrapper.exe", 48 * mb),
        ];
        Assert.Equal(4602, GameProcessResolver.SelectBestGameProcessPid(rootPid, sameWorkingSet));
    }

    [Fact]
    public void No_descendant_falls_back_to_root_pid()
    {
        const int rootPid = 5000;
        Assert.Equal(rootPid, GameProcessResolver.SelectBestGameProcessPid(rootPid, []));
        Assert.Null(GameProcessResolver.SelectBestGameProcess(rootPid, []));

        // 只有根自己、以及一些与根不连通的无关进程：都不可达，回退 root。
        GameProcessCandidate[] onlySelfAndUnrelated =
        [
            new(rootPid, 1, "java.exe"),
            new(5100, 42, "java.exe"),
            new(5200, 5100, "java.exe"),
            new(5300, rootPid + 999, "cmd.exe"),
        ];
        Assert.Equal(rootPid, GameProcessResolver.SelectBestGameProcessPid(rootPid, onlySelfAndUnrelated));
        Assert.Null(GameProcessResolver.SelectBestGameProcess(rootPid, onlySelfAndUnrelated));
        Assert.Empty(GameProcessResolver.EnumerateDescendants(rootPid, onlySelfAndUnrelated));
    }

    [Fact]
    public void Root_is_never_selected_as_a_descendant()
    {
        const int rootPid = 6000;
        // 根的进程名也是 java.exe（真实 javapath stub 就是这样），快照里还混入“根当自己子进程”的脏数据（PID 复用/自环）。
        GameProcessCandidate[] withRealChild =
        [
            new(rootPid, 1, "java.exe"),
            new(rootPid, rootPid, "java.exe"),
            new(6100, rootPid, "cmd.exe"),
            new(6200, 6100, "ping.exe"),
        ];

        // 根即便叫 java.exe 也不能被当成 Java 后代；没有 Java 后代时选最深的真实后代。
        Assert.Equal(6200, GameProcessResolver.SelectBestGameProcessPid(rootPid, withRealChild));
        Assert.DoesNotContain(GameProcessResolver.EnumerateDescendants(rootPid, withRealChild), p => p.Pid == rootPid);

        // 只有根自己的脏数据：没有后代，回退 root；SelectBestGameProcess 必须返回 null，而不是把根当后代。
        GameProcessCandidate[] onlyRootItself =
        [
            new(rootPid, 1, "java.exe"),
            new(rootPid, rootPid, "java.exe"),
        ];
        Assert.Null(GameProcessResolver.SelectBestGameProcess(rootPid, onlyRootItself));
        Assert.Equal(rootPid, GameProcessResolver.SelectBestGameProcessPid(rootPid, onlyRootItself));
        Assert.Empty(GameProcessResolver.EnumerateDescendants(rootPid, onlyRootItself));
    }

    [Fact]
    public void Cyclic_parent_links_do_not_hang_or_promote_root_or_unrelated_java()
    {
        const int rootPid = 7000;
        // root -> 7100 -> 7200(java) -> 7100 成环：每个 PID 只算一次。
        // 6001 <-> 6002 是另一对互相指认的 java 进程，但与 root 不连通：不可达，不能选。
        GameProcessCandidate[] processes =
        [
            new(rootPid, 1, "cmd.exe"),
            new(7100, rootPid, "shell.exe"),
            new(7200, 7100, "java.exe"),
            new(7100, 7200, "shell.exe"),
            new(6001, 6002, "java.exe"),
            new(6002, 6001, "java.exe"),
        ];

        Assert.Equal(new[] { 7100, 7200 }, GameProcessResolver.EnumerateDescendants(rootPid, processes).Select(p => p.Pid).ToArray());
        Assert.Equal(7200, GameProcessResolver.SelectBestGameProcessPid(rootPid, processes));
    }

    [Fact]
    public void Plain_direct_launch_returns_same_root_without_waiting()
    {
        using Process root = Process.GetCurrentProcess();
        Stopwatch stopwatch = Stopwatch.StartNew();
        // 无 wrapper、非 javapath：快速路径，直接返回同一个 root 实例，不应等待 discoveryTimeoutMs。
        Process result = GameProcessResolver.ResolveGameProcess(
            root, @"C:\Program Files\Java\jdk-21\bin\java.exe", usedWrapper: false, discoveryTimeoutMs: 5000);
        stopwatch.Stop();

        Assert.Same(root, result);
        Assert.True(stopwatch.ElapsedMilliseconds < 1000, $"直接启动不应等待进程树轮询，实际耗时 {stopwatch.ElapsedMilliseconds} ms。");
    }

    // ------------------------------------------------------------------
    // Windows 真实子进程
    // ------------------------------------------------------------------

    [Fact]
    public void Real_process_tree_on_windows_returns_child_instead_of_wrapper_root()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // 真实进程树只在 Windows 上验证；纯逻辑测试跨平台覆盖选择规则。
        }

        string cmdPath = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        ProcessStartInfo startInfo = new(cmdPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add("/d");
        startInfo.ArgumentList.Add("/c");
        // 两层 cmd：root cmd 派生内层 cmd 和 conhost.exe，内层 cmd 再派生 ping.exe（最深的后代，约运行 30 秒）。
        // Windows 上控制台程序会附带 conhost.exe 子进程，所以用两层包装让“最深后代”唯一确定是 ping。
        startInfo.ArgumentList.Add("cmd /d /c ping -n 30 127.0.0.1 >nul");

        using Process root = Process.Start(startInfo) ?? throw new InvalidOperationException("cmd.exe 启动失败。");
        Process? resolved = null;
        try
        {
            // 先等 cmd 把 ping 子进程真正拉起来，再让解析器在短超时内工作：不依赖机器启动 cmd 的快慢。
            List<GameProcessCandidate> children = WaitForDescendants(root.Id, p => p.Name.Contains("ping", StringComparison.OrdinalIgnoreCase));
            Assert.NotEmpty(children);
            GameProcessCandidate pingChild = children.First(p => p.Name.Contains("ping", StringComparison.OrdinalIgnoreCase));

            List<string> logs = [];
            // wrapper 场景强制走进程树发现；cmd -> cmd -> ping 没有 Java 类后代，轮询到超时后回退到最深后代 ping。
            const int timeoutMs = 300;
            resolved = GameProcessResolver.ResolveGameProcess(root, cmdPath, usedWrapper: true, logs.Add, timeoutMs);

            // 必须返回后代子进程（ping）而不是包装根（cmd）。
            Assert.NotEqual(root.Id, resolved.Id);
            Assert.Equal(pingChild.Pid, resolved.Id);
            Assert.Equal("ping", resolved.ProcessName, ignoreCase: true);
            Assert.False(resolved.HasExited);

            // 在最新进程树里复核：返回的 PID 是 root 的孙进程（root -> 内层 cmd -> ping），确实是后代而不是根。
            List<GameProcessCandidate> latest = GameProcessResolver.EnumerateDescendants(
                root.Id, GameProcessResolver.SnapshotProcesses() ?? []);
            GameProcessCandidate selected = latest.Single(p => p.Pid == resolved.Id);
            Assert.NotEqual(root.Id, selected.ParentPid);
            Assert.Equal(root.Id, latest.Single(p => p.Pid == selected.ParentPid).ParentPid);

            // 没有 Java 类后代：日志应体现“超时后回退候选后代”，并按约定格式记录最终识别结果。
            Assert.Contains(logs, line => line.Contains("回退到候选后代", StringComparison.Ordinal));
            Assert.Contains(logs, line => line.Contains($"识别到实际游戏进程：{selected.Name}（PID {resolved.Id}，父进程 {selected.ParentPid}）", StringComparison.Ordinal));
        }
        finally
        {
            CleanupProcess(resolved);
            CleanupProcess(root);
            resolved?.Dispose();
        }
    }

    [Fact]
    public void Real_process_without_descendants_on_windows_falls_back_to_root()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string wscriptPath = Path.Combine(Environment.SystemDirectory, "wscript.exe");
        if (!File.Exists(wscriptPath))
        {
            return; // 极少数精简系统没有 Windows Script Host：跳过此测试（纯逻辑的无后代回退测试已覆盖）。
        }

        // Windows 上 ping/cmd 这类控制台程序会额外附带 conhost.exe 子进程，并不是真正的叶子进程；
        // 这里用 wscript 静默睡眠一个 VBScript 作为“活着但没有后代”的根进程（//B 批处理模式不显示窗口）。
        string tempDirectory = Path.Combine(AppContext.BaseDirectory, "GameProcessResolverTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);
        string scriptPath = Path.Combine(tempDirectory, "sleep.vbs");
        File.WriteAllText(scriptPath, "WScript.Sleep 30000");

        Process? root = null;
        try
        {
            ProcessStartInfo startInfo = new(wscriptPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = tempDirectory,
            };
            startInfo.ArgumentList.Add("//nologo");
            startInfo.ArgumentList.Add("//B");
            startInfo.ArgumentList.Add(scriptPath);

            root = Process.Start(startInfo) ?? throw new InvalidOperationException("wscript.exe 启动失败。");
            Thread.Sleep(100); // 给 wscript 一点启动时间；脚本会睡眠 30 秒。
            Assert.False(root.HasExited, "wscript 测试根进程提前退出了。");

            // wrapper 场景：没有后代，轮询到超时后必须回退到同一个 root 实例（不是新 Process，也不是 conhost 之类）。
            List<string> wrapperLogs = [];
            Process viaWrapper = GameProcessResolver.ResolveGameProcess(root, wscriptPath, usedWrapper: true, wrapperLogs.Add, discoveryTimeoutMs: 150);
            Assert.Same(root, viaWrapper);
            Assert.Contains(wrapperLogs, line => line.Contains("没有发现后代进程", StringComparison.Ordinal));

            // javapath 场景（无 wrapper）：同样在超时后回退同一个 root 实例。
            List<string> javapathLogs = [];
            Process viaJavapath = GameProcessResolver.ResolveGameProcess(
                root, @"C:\Program Files\Common Files\Oracle\Java\javapath\java.exe", usedWrapper: false, javapathLogs.Add, discoveryTimeoutMs: 150);
            Assert.Same(root, viaJavapath);
            Assert.Contains(javapathLogs, line => line.Contains("没有发现后代进程", StringComparison.Ordinal));
        }
        finally
        {
            CleanupProcess(root);
            root?.Dispose();
            for (int attempt = 0; attempt < 10; attempt++)
            {
                try
                {
                    if (Directory.Exists(tempDirectory))
                    {
                        Directory.Delete(tempDirectory, recursive: true);
                    }

                    break;
                }
                catch (Exception)
                {
                    // wscript 刚退出时脚本文件可能被短暂占用：稍等重试删除临时目录。
                    Thread.Sleep(50);
                }
            }
        }
    }

    [Fact]
    public void Real_java_named_child_on_windows_is_selected_and_ends_wait_early()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // 用系统 ping.exe 的副本改名为 java.exe 来模拟“java 类后代”，不依赖机器上是否装了 Java：
        // 这里只验证进程名识别、提前结束等待，不验证 JVM 行为。
        // 临时目录放在测试输出目录下（工作区内），避免受限环境无法写系统 TEMP；测试结束即清理。
        string tempDirectory = Path.Combine(AppContext.BaseDirectory, "GameProcessResolverTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);
        string fakeJavaPath = Path.Combine(tempDirectory, "java.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), fakeJavaPath);

        ProcessStartInfo startInfo = new(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = tempDirectory,
        };
        startInfo.ArgumentList.Add("/d");
        startInfo.ArgumentList.Add("/c");
        // 显式用当前目录下的 .\java.exe：不依赖 PATH，也不会撞上系统 javapath stub。
        startInfo.ArgumentList.Add(".\\java.exe -n 30 127.0.0.1 >nul");

        Process? root = null;
        Process? resolved = null;
        try
        {
            root = Process.Start(startInfo) ?? throw new InvalidOperationException("cmd.exe 启动失败。");
            List<GameProcessCandidate> children = WaitForDescendants(root.Id, p => p.Name.Equals("java.exe", StringComparison.OrdinalIgnoreCase));
            Assert.NotEmpty(children);

            List<string> logs = [];
            const int timeoutMs = 3000; // 只作上界：识别到 java 类后代必须提前返回，而不是等满超时
            Stopwatch stopwatch = Stopwatch.StartNew();
            resolved = GameProcessResolver.ResolveGameProcess(root, fakeJavaPath, usedWrapper: true, logs.Add, timeoutMs);
            stopwatch.Stop();

            GameProcessCandidate fakeJavaChild = children.Single(p => p.Name.Equals("java.exe", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(root.Id, fakeJavaChild.ParentPid);
            Assert.NotEqual(root.Id, resolved.Id);
            Assert.Equal(fakeJavaChild.Pid, resolved.Id);
            Assert.Equal("java", resolved.ProcessName, ignoreCase: true);
            Assert.True(stopwatch.ElapsedMilliseconds < 1500,
                $"识别到 java 类后代后应提前结束等待，实际耗时 {stopwatch.ElapsedMilliseconds} ms（超时 {timeoutMs} ms）。");
            Assert.Contains(logs, line => line.Contains("识别到实际游戏进程：java.exe", StringComparison.Ordinal));
            Assert.DoesNotContain(logs, line => line.Contains("回退到候选后代", StringComparison.Ordinal));
            Assert.DoesNotContain(logs, line => line.Contains("继续等待真正的游戏进程", StringComparison.Ordinal));
        }
        finally
        {
            CleanupProcess(resolved);
            CleanupProcess(root);
            resolved?.Dispose();
            root?.Dispose();
            for (int attempt = 0; attempt < 10; attempt++)
            {
                try
                {
                    if (Directory.Exists(tempDirectory))
                    {
                        Directory.Delete(tempDirectory, recursive: true);
                    }

                    break;
                }
                catch (Exception)
                {
                    // 刚被杀掉的 java.exe 可能还被系统短暂占用：稍等重试删除临时目录。
                    Thread.Sleep(50);
                }
            }
        }
    }

    [Fact]
    public void Real_only_javapath_stub_descendant_is_not_adopted_and_falls_back_to_root()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // javapath 识别依赖 Windows 进程映像路径；纯选择规则已在其它测试覆盖。
        }

        // 构造 wrapper(cmd) -> javapath\java.exe（用 ping.exe 副本模拟仍在转发中的 stub，本身永远不会出现游戏窗口）。
        // 解析器等待超时后不应把 stub 当成 result.Process，必须回退根进程并写清楚原因。
        string tempDirectory = Path.Combine(AppContext.BaseDirectory, "GameProcessResolverTests-" + Guid.NewGuid().ToString("N"));
        string stubDirectory = Path.Combine(tempDirectory, "javapath");
        Directory.CreateDirectory(stubDirectory);
        string stubPath = Path.Combine(stubDirectory, "java.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), stubPath);

        ProcessStartInfo startInfo = new(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = tempDirectory,
        };
        startInfo.ArgumentList.Add("/d");
        startInfo.ArgumentList.Add("/c");
        // 相对路径避免 ArgumentList 对引号的转义与 cmd /c 规则冲突；工作目录已经指向 tempDirectory。
        startInfo.ArgumentList.Add(@".\javapath\java.exe -n 30 127.0.0.1 >nul");

        Process? root = null;
        Process? resolved = null;
        try
        {
            root = Process.Start(startInfo) ?? throw new InvalidOperationException("cmd.exe 启动失败。");
            List<GameProcessCandidate> children = WaitForDescendants(root.Id, p => p.Name.Equals("java.exe", StringComparison.OrdinalIgnoreCase));
            Assert.NotEmpty(children);
            GameProcessCandidate stub = children.First(p => p.Name.Equals("java.exe", StringComparison.OrdinalIgnoreCase));
            Assert.True(GameProcessResolver.IsJavapathLauncher(stubPath));

            List<string> logs = [];
            const int timeoutMs = 350;
            resolved = GameProcessResolver.ResolveGameProcess(root, stubPath, usedWrapper: true, logs.Add, timeoutMs);

            // 仅发现 javapath stub：不采用 stub PID，回退到同一个根进程实例。
            Assert.NotEqual(stub.Pid, resolved.Id);
            Assert.Same(root, resolved);
            Assert.Contains(logs, line => line.Contains("继续等待真正的游戏进程", StringComparison.Ordinal));
            Assert.Contains(logs, line => line.Contains("仅发现 javapath 转发进程", StringComparison.Ordinal));
            Assert.DoesNotContain(logs, line => line.Contains("回退到候选后代", StringComparison.Ordinal));
            Assert.DoesNotContain(logs, line => line.Contains("识别到实际游戏进程", StringComparison.Ordinal));
        }
        finally
        {
            CleanupProcess(resolved);
            CleanupProcess(root);
            resolved?.Dispose();
            root?.Dispose();
            for (int attempt = 0; attempt < 10; attempt++)
            {
                try
                {
                    if (Directory.Exists(tempDirectory))
                    {
                        Directory.Delete(tempDirectory, recursive: true);
                    }

                    break;
                }
                catch (Exception)
                {
                    Thread.Sleep(50);
                }
            }
        }
    }

    // ------------------------------------------------------------------
    // 辅助
    // ------------------------------------------------------------------

    /// <summary>真实进程测试辅助：轮询等待根进程的后代满足条件（最多 timeoutMs），避免依赖固定的启动延迟。</summary>
    private static List<GameProcessCandidate> WaitForDescendants(int rootPid, Func<GameProcessCandidate, bool> predicate, int timeoutMs = 4000)
    {
        Stopwatch stopwatch = Stopwatch.StartNew();
        while (true)
        {
            List<GameProcessCandidate>? snapshot = GameProcessResolver.SnapshotProcesses();
            if (snapshot is not null)
            {
                List<GameProcessCandidate> descendants = GameProcessResolver.EnumerateDescendants(rootPid, snapshot);
                if (descendants.Any(predicate))
                {
                    return descendants;
                }
            }

            if (stopwatch.ElapsedMilliseconds >= timeoutMs)
            {
                return [];
            }

            Thread.Sleep(25);
        }
    }

    /// <summary>清理真实进程测试拉起的进程树：尽力杀掉并等待退出，任何异常都不影响测试结果。</summary>
    private static void CleanupProcess(Process? process)
    {
        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception)
        {
            // 清理尽力而为：进程可能已经退出。
        }

        try
        {
            process.WaitForExit(3000);
        }
        catch (Exception)
        {
        }
    }
}
