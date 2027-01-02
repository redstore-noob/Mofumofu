using System.Diagnostics;
using MofuCore.Launch;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 验证游戏进程树的选择规则和系统进程快照。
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
    public void Plain_direct_launch_returns_same_root()
    {
        using Process root = Process.GetCurrentProcess();
        // 无 wrapper、非 javapath：快速路径，直接返回同一个 root 实例，不应等待 discoveryTimeoutMs。
        Process result = GameProcessResolver.ResolveGameProcess(
            root, @"C:\Program Files\Java\jdk-21\bin\java.exe", usedWrapper: false, discoveryTimeoutMs: 5000);

        Assert.Same(root, result);
    }

    [Fact]
    public void System_snapshot_includes_the_current_process()
    {
        var snapshot = GameProcessResolver.SnapshotProcesses();
        Assert.NotNull(snapshot);
        Assert.Contains(snapshot, candidate => candidate.Pid == Environment.ProcessId);
    }
}
