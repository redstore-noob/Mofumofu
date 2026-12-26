using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace Mofumofu.Launcher.Services.Plugins;

/// <summary>
/// 插件工作进程的 Windows 沙箱（受限令牌 + 自定义限制 SID + Job 对象）。
///
/// 目标：即便插件在自己的进程里执行任意 .NET 代码，也碰不到启动器的隐私数据（账号令牌、配置、其他插件）。
/// <list type="bullet">
/// <item>受限令牌：用 CreateRestrictedToken 以当前用户令牌为蓝本，把限制 SID 列表设为
/// 「本插件专属 SID + BUILTIN\Users」。Windows 对受限令牌做两次访问检查，必须两次都通过：
/// 于是只有显式给「本插件 SID」授权过的目录（工作进程目录只读、自己的插件目录只读、自己的沙箱目录可写）
/// 才能访问；启动器配置目录、其它插件目录、用户主目录、临时目录全部拒绝。</item>
/// <item>每个插件一个独立的限制 SID（由插件 id 派生）：插件之间互相读不到对方的沙箱与插件目录。</item>
/// <item>拿不到宿主进程句柄：启动器进程的 DACL 没有本插件 SID，受限令牌的第二次检查通不过，
/// 读内存 / 结束宿主进程都会被系统拒绝。</item>
/// <item>进程放进 Job 对象：限制进程数与内存上限，关掉 Job 即连子孙进程一起终止，插件无法脱离 Job。</item>
/// <item>命名管道 DACL 只对当前用户、SYSTEM 与该插件的限制 SID 开放。</item>
/// </list>
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class SandboxedPluginProcess : IPluginWorkerProcess
{
    /// <summary>BUILTIN\Users（受限检查里保留，用于读取系统公共目录里的 .NET 运行时与框架程序集）。</summary>
    private const string BuiltinUsersSid = "S-1-5-32-545";

    /// <summary>标准受限检查保留的公共 SID：Users / Everyone / Authenticated Users / Interactive。</summary>
    private static readonly string[] StandardRestrictedSids =
    {
        BuiltinUsersSid, "S-1-1-0", "S-1-5-11", "S-1-5-4",
    };

    private readonly List<(string Path, bool IsDirectory, bool Inherit)> _denyEntries;
    private readonly string _restrictedSid;
    private readonly NamedPipeServerStream _pipe;
    private IntPtr _job;
    private bool _disposed;

    /// <summary>测试用：是否对真实用户目录（%APPDATA%\Mofumofu、%LOCALAPPDATA%\Mofumofu*）加 DENY ACE；测试改为临时数据根时关闭，避免改动真实用户目录。</summary>
    internal static bool ProtectUserProfileDirectories { get; set; } = true;

    public Process Process { get; }
    public string Isolation { get; }
    public string RestrictedSid { get; }
    public Stream PipeStream => _pipe;

    private SandboxedPluginProcess(Process process, IntPtr job, string sid, NamedPipeServerStream pipeStream, string isolation,
        List<(string Path, bool IsDirectory, bool Inherit)> denyEntries)
    {
        Process = process;
        _job = job;
        RestrictedSid = sid;
        _restrictedSid = sid;
        _pipe = pipeStream;
        Isolation = isolation;
        _denyEntries = denyEntries;
    }

    /// <summary>等待工作进程连上命名管道（等连接建立后宿主才能安全地启动读取循环）。</summary>
    public Task EnsureConnectedAsync(CancellationToken cancellationToken) => _pipe.WaitForConnectionAsync(cancellationToken);

    /// <summary>
    /// 启动一个受限令牌下的插件工作进程。失败时抛出异常（调用方按 fail-closed 处理，不加载插件）。
    /// </summary>
    public static SandboxedPluginProcess Start(
        string pluginId, string pluginDirectory, string sandboxDirectory, string workerDirectory, string pipeName)
    {
        Directory.CreateDirectory(sandboxDirectory);
        string tempDirectory = Path.Combine(sandboxDirectory, "temp");
        Directory.CreateDirectory(tempDirectory);

        string sid = DeriveRestrictedSid(pluginId);
        bool compat = !StandardRestrictedWorks.Value;

        GrantReadExecute(workerDirectory, sid);
        GrantReadExecute(pluginDirectory, sid);
        GrantFullControl(sandboxDirectory, sid);

        // 兼容模式（极少数受限环境必须把 SYSTEM 放进限制 SID 列表才能启动子进程）：
        // 额外对启动器的隐私目录、其它插件目录加显式 DENY ACE（DENY 优先于允许）。
        var denyEntries = new List<(string Path, bool IsDirectory, bool Inherit)>();
        if (compat)
        {
            ApplyPrivacyDenyList(sid, pluginDirectory, sandboxDirectory, denyEntries);
            DenyCurrentProcessAccess(sid);
        }

        NamedPipeServerStream pipeStream = CreatePipeStream(pipeName, sid);
        try
        {
            IntPtr job = CreateJob();
            try
            {
                string exe = ResolveWorkerExecutable(workerDirectory);
                Process process = CreateRestrictedProcess(
                    exe, workerDirectory, sid, pluginId, pipeName, sandboxDirectory, tempDirectory, job, compat);
                string isolation = compat ? "RestrictedToken+DenyList+Job" : "RestrictedToken+Job";
                return new SandboxedPluginProcess(process, job, sid, pipeStream, isolation, denyEntries);
            }
            catch
            {
                CloseHandle(job);
                throw;
            }
        }
        catch
        {
            RemovePrivacyDenyList(sid, denyEntries);
            pipeStream.Dispose();
            throw;
        }
    }

    public static string ResolveWorkerExecutable(string workerDirectory)
    {
        string exe = Path.Combine(workerDirectory, "Mofumofu.PluginHost.exe");
        if (File.Exists(exe)) return exe;
        throw new FileNotFoundException("找不到插件工作进程可执行文件：" + exe + "（请确认发布产物里包含 PluginHost 目录）");
    }

    /// <summary>立刻终止工作进程及其全部子孙进程。</summary>
    public void Terminate()
    {
        if (_job != IntPtr.Zero)
        {
            TerminateJobObject(_job, 1);
        }
        else
        {
            try { Process.Kill(entireProcessTree: true); } catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        Terminate();
        try { PipeStream.Dispose(); } catch { }
        if (_job != IntPtr.Zero)
        {
            // TerminateJobObject 是异步完成的：等 Job 变为已信号（活动进程数为 0）再关闭句柄，
            // 确保工作进程及其子孙 / 残留的崩溃报告克隆体真正退出、释放对工作进程产物的文件锁后才返回。
            // 超时仍然兜底关闭，不无限阻塞卸载 / 测试清理。
            try { WaitForSingleObject(_job, 5000); } catch { }
            CloseHandle(_job);
            _job = IntPtr.Zero;
        }

        try { Process.WaitForExit(5000); } catch { }
        try { Process.Dispose(); } catch { }

        if (_denyEntries.Count > 0) RemovePrivacyDenyList(_restrictedSid, _denyEntries);
    }

    // ------------------------------------------------------------------
    // 身份：每个插件一个固定的限制 SID（由插件 id 派生，跨次启动不变）
    // ------------------------------------------------------------------

    internal static string DeriveRestrictedSid(string pluginId)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes("mofumofu-plugin-sandbox:" + pluginId.ToLowerInvariant()));
        uint a = BitConverter.ToUInt32(hash, 0) & 0x7FFFFFFF;
        uint b = BitConverter.ToUInt32(hash, 4) & 0x7FFFFFFF;
        uint c = BitConverter.ToUInt32(hash, 8) & 0x7FFFFFFF;
        uint d = 1000u + (BitConverter.ToUInt32(hash, 12) % 1_000_000u);
        return $"S-1-5-21-{a}-{b}-{c}-{d}";
    }

    internal static string DescribeForTests(string pluginId) => DeriveRestrictedSid(pluginId);

    // ------------------------------------------------------------------
    // 目录授权（用 Windows ACL API 给限制 SID 加 ACE，递归应用到目录与文件）
    // ------------------------------------------------------------------

    private static void GrantReadExecute(string directory, string sid) =>
        GrantDirectory(directory, sid, FileSystemRights.ReadAndExecute);

    private static void GrantFullControl(string directory, string sid) =>
        GrantDirectory(directory, sid, FileSystemRights.FullControl);

    private static void GrantDirectory(string directory, string sid, FileSystemRights rights)
    {
        try
        {
            string root = Path.GetFullPath(directory);
            var identity = new SecurityIdentifier(sid);
            if (Directory.Exists(root) == false) return;

            ApplyDirectoryRule(new DirectoryInfo(root), identity, rights, inherit: true);
            foreach (string entry in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories))
            {
                if (Directory.Exists(entry)) ApplyDirectoryRule(new DirectoryInfo(entry), identity, rights, inherit: true);
                else ApplyFileRule(new FileInfo(entry), identity, rights);
            }
        }
        catch (Exception error)
        {
            PluginLog.Host("向沙箱目录授予限制 SID 访问权失败：" + directory + " → " + error.Message);
        }
    }

    private static void ApplyDirectoryRule(DirectoryInfo info, SecurityIdentifier identity, FileSystemRights rights, bool inherit)
    {
        DirectorySecurity security = info.GetAccessControl(AccessControlSections.Access);
        security.AddAccessRule(new FileSystemAccessRule(
            identity,
            rights,
            inherit ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit : InheritanceFlags.None,
            PropagationFlags.None,
            AccessControlType.Allow));
        info.SetAccessControl(security);
    }

    private static void ApplyFileRule(FileInfo info, SecurityIdentifier identity, FileSystemRights rights)
    {
        FileSecurity security = info.GetAccessControl(AccessControlSections.Access);
        security.AddAccessRule(new FileSystemAccessRule(
            identity, rights, InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));
        info.SetAccessControl(security);
    }

    // ------------------------------------------------------------------
    // 标准受限令牌探测 + 兼容模式（受限环境）的隐私 DENY 列表
    // ------------------------------------------------------------------

    /// <summary>
    /// 在极少数受限环境里（例如带额外系统级钩子的沙箱），不含 SYSTEM 的受限令牌启动的子进程会在初始化阶段失败；
    /// 这时改用「限制 SID 追加 SYSTEM + 对启动器隐私目录与其它插件目录加显式 DENY ACE」的兼容模式（DENY 优先于允许）。
    /// 普通 Windows 环境走标准模式：不加 SYSTEM，用户目录与启动器数据天然被受限检查拒绝。
    /// </summary>
    private static readonly Lazy<bool> StandardRestrictedWorks = new(ProbeStandardRestrictedToken);

    private static bool ProbeStandardRestrictedToken()
    {
        IntPtr ownToken = IntPtr.Zero, restricted = IntPtr.Zero, array = IntPtr.Zero, cmd = IntPtr.Zero;
        var sids = new List<IntPtr>();
        try
        {
            string probe = Path.Combine(Environment.SystemDirectory, "whoami.exe");
            if (!File.Exists(probe)) return true;
            if (!OpenProcessToken(GetCurrentProcess(), TOKEN_DUPLICATE | TOKEN_QUERY | TOKEN_ASSIGN_PRIMARY, out ownToken)) return true;

            int entrySize = Marshal.SizeOf<SID_AND_ATTRIBUTES>();
            array = Marshal.AllocHGlobal(entrySize * StandardRestrictedSids.Length);
            for (int i = 0; i < StandardRestrictedSids.Length; i++)
            {
                if (!ConvertStringSidToSidW(StandardRestrictedSids[i], out IntPtr sid)) return true;
                sids.Add(sid);
                Marshal.StructureToPtr(new SID_AND_ATTRIBUTES { Sid = sid }, IntPtr.Add(array, entrySize * i), false);
            }

            if (!CreateRestrictedToken(ownToken, DISABLE_MAX_PRIVILEGE, 0, IntPtr.Zero, 0, IntPtr.Zero,
                    (uint)StandardRestrictedSids.Length, array, out restricted)) return true;

            var startup = new STARTUPINFOW { cb = Marshal.SizeOf<STARTUPINFOW>() };
            cmd = Marshal.StringToHGlobalUni("\"" + probe + "\"");
            if (!CreateProcessAsUserW(restricted, probe, cmd, IntPtr.Zero, IntPtr.Zero, false,
                    CREATE_UNICODE_ENVIRONMENT | CREATE_NO_WINDOW, IntPtr.Zero, null, ref startup, out PROCESS_INFORMATION info))
            {
                return true;
            }

            try
            {
                WaitForSingleObject(info.hProcess, 5000);
                return GetExitCodeProcess(info.hProcess, out uint code) && code == 0;
            }
            finally
            {
                CloseHandle(info.hThread);
                CloseHandle(info.hProcess);
            }
        }
        catch
        {
            return true;
        }
        finally
        {
            if (cmd != IntPtr.Zero) Marshal.FreeHGlobal(cmd);
            if (array != IntPtr.Zero) Marshal.FreeHGlobal(array);
            foreach (IntPtr sid in sids)
            {
                if (sid != IntPtr.Zero) LocalFree(sid);
            }
            if (restricted != IntPtr.Zero) CloseHandle(restricted);
            if (ownToken != IntPtr.Zero) CloseHandle(ownToken);
        }
    }

    private static void ApplyPrivacyDenyList(string sid, string pluginDirectory, string sandboxDirectory,
        List<(string Path, bool IsDirectory, bool Inherit)> applied)
    {
        var identity = new SecurityIdentifier(sid);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string ownPlugin = TrimPath(pluginDirectory);
        string ownSandbox = TrimPath(sandboxDirectory);

        void DenyFile(string file)
        {
            string full;
            try { full = Path.GetFullPath(file); } catch { return; }
            if (!seen.Add("F:" + full) || !File.Exists(full)) return;
            try
            {
                var info = new FileInfo(full);
                FileSecurity security = info.GetAccessControl(AccessControlSections.Access);
                security.AddAccessRule(new FileSystemAccessRule(identity, FileSystemRights.FullControl,
                    InheritanceFlags.None, PropagationFlags.None, AccessControlType.Deny));
                info.SetAccessControl(security);
                applied.Add((full, false, false));
            }
            catch (Exception error)
            {
                PluginLog.Host("添加隐私文件 DENY ACE 失败：" + full + " → " + error.Message);
            }
        }

        void DenyDir(string directory, bool recursive)
        {
            string full;
            try { full = TrimPath(directory); } catch { return; }
            if (!seen.Add("D:" + full) || !Directory.Exists(full)) return;
            try
            {
                var info = new DirectoryInfo(full);
                DirectorySecurity security = info.GetAccessControl(AccessControlSections.Access);
                security.AddAccessRule(new FileSystemAccessRule(identity, FileSystemRights.FullControl,
                    recursive ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit : InheritanceFlags.None,
                    PropagationFlags.None, AccessControlType.Deny));
                info.SetAccessControl(security);
                applied.Add((full, true, recursive));
            }
            catch (Exception error)
            {
                PluginLog.Host("添加隐私目录 DENY ACE 失败：" + full + " → " + error.Message);
            }

            if (!recursive) return;
            try
            {
                foreach (string entry in Directory.EnumerateFileSystemEntries(full, "*", SearchOption.AllDirectories))
                {
                    if (Directory.Exists(entry)) DenyDir(entry, true);
                    else DenyFile(entry);
                }
            }
            catch
            {
                // 枚举失败（权限/占用）时已对目录本身加了 DENY。
            }
        }

        void DenyRootWithSiblings(string root, string ownDirectory)
        {
            string fullRoot = TrimPath(root);
            if (!Directory.Exists(fullRoot)) return;
            DenyDir(fullRoot, false);
            foreach (string entry in Directory.EnumerateFileSystemEntries(fullRoot))
            {
                string full = Path.GetFullPath(entry);
                if (string.Equals(TrimPath(full), ownDirectory, StringComparison.OrdinalIgnoreCase)) continue;
                if (Directory.Exists(full)) DenyDir(full, true);
                else DenyFile(full);
            }
        }

        try
        {
            string dataRoot = MofuCore.Config.YamlRead.DataRoot;
            string mofuDir = Path.GetFullPath(Path.Combine(dataRoot, MofuCore.Config.YamlRead.DataDirectoryName));
            string pluginsRoot = Path.Combine(mofuDir, "plugins");
            string sandboxRoot = Path.Combine(mofuDir, "plugin");

            // 数据根与 Mofumofu 目录：只拦目录本身（不继承），阻止枚举；
            DenyDir(dataRoot, false);
            if (Directory.Exists(mofuDir))
            {
                DenyDir(mofuDir, false);
                // Mofumofu 下除 plugins / plugin（另行处理）以外的全部内容（config、logs、账号文件等）递归拦截。
                foreach (string entry in Directory.EnumerateFileSystemEntries(mofuDir))
                {
                    string full = Path.GetFullPath(entry);
                    string trimmed = TrimPath(full);
                    if (string.Equals(trimmed, TrimPath(pluginsRoot), StringComparison.OrdinalIgnoreCase)
                        || string.Equals(trimmed, TrimPath(sandboxRoot), StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (Directory.Exists(full)) DenyDir(full, true);
                    else DenyFile(full);
                }
            }

            DenyRootWithSiblings(pluginsRoot, ownPlugin);
            DenyRootWithSiblings(sandboxRoot, ownSandbox);
        }
        catch (Exception error)
        {
            PluginLog.Host("构建隐私 DENY 列表失败：" + error.Message);
        }

        if (ProtectUserProfileDirectories)
        {
            try
            {
                // 登录账号（%APPDATA%\Mofumofu）与 WebView2 登录浏览器数据 / 更新器目录（%LOCALAPPDATA%\Mofumofu*）。
                string roaming = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Mofumofu");
                if (Directory.Exists(roaming)) DenyDir(roaming, true);
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                foreach (string name in new[] { "Mofumofu", "Mofumofu.Launcher" })
                {
                    string candidate = Path.Combine(local, name);
                    if (Directory.Exists(candidate)) DenyDir(candidate, true);
                }
            }
            catch
            {
            }
        }
    }

    private static void RemovePrivacyDenyList(string sid, List<(string Path, bool IsDirectory, bool Inherit)> entries)
    {
        SecurityIdentifier identity;
        try { identity = new SecurityIdentifier(sid); } catch { return; }

        foreach (var entry in entries)
        {
            try
            {
                InheritanceFlags inheritance = entry.IsDirectory && entry.Inherit
                    ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit
                    : InheritanceFlags.None;
                var rule = new FileSystemAccessRule(identity, FileSystemRights.FullControl,
                    inheritance, PropagationFlags.None, AccessControlType.Deny);
                if (entry.IsDirectory)
                {
                    if (!Directory.Exists(entry.Path)) continue;
                    var info = new DirectoryInfo(entry.Path);
                    DirectorySecurity security = info.GetAccessControl(AccessControlSections.Access);
                    security.RemoveAccessRuleSpecific(rule);
                    info.SetAccessControl(security);
                }
                else
                {
                    if (!File.Exists(entry.Path)) continue;
                    var info = new FileInfo(entry.Path);
                    FileSecurity security = info.GetAccessControl(AccessControlSections.Access);
                    security.RemoveAccessRuleSpecific(rule);
                    info.SetAccessControl(security);
                }
            }
            catch
            {
                // 清理失败不影响功能：DENY ACE 只对已派生的随机插件 SID 生效。
            }
        }
    }

    /// <summary>
    /// 兼容模式下限制 SID 里含了 SYSTEM，子进程可能凭 SYSTEM 信任打开系统进程句柄；
    /// 这里给启动器自己的进程对象加一条针对本插件限制 SID 的 DENY ACE，堵死「读宿主内存 / 结束宿主进程」。
    /// </summary>
    private static void DenyCurrentProcessAccess(string sid)
    {
        IntPtr process = IntPtr.Zero, descriptor = IntPtr.Zero, newAcl = IntPtr.Zero, sidPtr = IntPtr.Zero, entries = IntPtr.Zero;
        try
        {
            const uint PROCESS_WRITE_DAC = 0x00040000;
            const uint READ_CONTROL = 0x00020000;
            process = OpenProcess(PROCESS_WRITE_DAC | READ_CONTROL, false, Environment.ProcessId);
            if (process == IntPtr.Zero)
            {
                PluginLog.Host("给宿主进程加 DENY ACE 失败：OpenProcess 错误 " + Marshal.GetLastWin32Error());
                return;
            }
            if (!ConvertStringSidToSidW(sid, out sidPtr)) return;
            if (GetSecurityInfo(process, SeKernelObject, DaclSecurityInformation, out _, out _, out IntPtr dacl, out _, out descriptor) != 0)
            {
                PluginLog.Host("给宿主进程加 DENY ACE 失败：GetSecurityInfo 错误 " + Marshal.GetLastWin32Error());
                return;
            }

            entries = Marshal.AllocHGlobal(Marshal.SizeOf<EXPLICIT_ACCESSW>());
            var entry = new EXPLICIT_ACCESSW
            {
                grfAccessPermissions = 0x001FFFFF,
                grfAccessMode = DenyAccess,
                grfInheritance = 0,
                Trustee = new TRUSTEEW { TrusteeForm = 0, TrusteeType = 0, ptstrName = sidPtr },
            };
            Marshal.StructureToPtr(entry, entries, false);
            uint result = SetEntriesInAclW(1, entries, dacl, out newAcl);
            if (result != 0)
            {
                PluginLog.Host("给宿主进程加 DENY ACE 失败：SetEntriesInAcl 错误 " + result);
                return;
            }
            if (SetSecurityInfo(process, SeKernelObject, DaclSecurityInformation, IntPtr.Zero, IntPtr.Zero, newAcl, IntPtr.Zero) != 0)
            {
                PluginLog.Host("给宿主进程加 DENY ACE 失败：SetSecurityInfo 错误 " + Marshal.GetLastWin32Error());
            }
        }
        catch (Exception error)
        {
            PluginLog.Host("给宿主进程加 DENY ACE 异常：" + error.Message);
        }
        finally
        {
            if (newAcl != IntPtr.Zero) LocalFree(newAcl);
            if (entries != IntPtr.Zero) Marshal.FreeHGlobal(entries);
            if (sidPtr != IntPtr.Zero) LocalFree(sidPtr);
            if (descriptor != IntPtr.Zero) LocalFree(descriptor);
            if (process != IntPtr.Zero) CloseHandle(process);
        }
    }

    private const int SeKernelObject = 6;
    private const uint DaclSecurityInformation = 0x00000004;
    private const int DenyAccess = 3;

    /// <summary>替身进程对象：宿主进程 DENY 列表的清理（进程退出即消失，无需恢复）。</summary>

    private static string TrimPath(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    // ------------------------------------------------------------------
    // 命名管道（仅当前用户 / SYSTEM / 该插件的限制 SID 可访问）
    // ------------------------------------------------------------------

    private static NamedPipeServerStream CreatePipeStream(string pipeName, string restrictedSid)
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!,
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(restrictedSid),
            PipeAccessRights.ReadWrite, AccessControlType.Allow));

        return NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 64 * 1024, 64 * 1024, security);
    }

    // ------------------------------------------------------------------
    // Job 对象：进程数 / 内存上限，随宿主关闭一起终止
    // ------------------------------------------------------------------

    private static IntPtr CreateJob()
    {
        IntPtr job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero)
        {
            throw new InvalidOperationException("创建 Job 对象失败：" + new Win32Exception(Marshal.GetLastWin32Error()).Message);
        }

        var limits = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        limits.BasicLimitInformation.LimitFlags =
            JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            | JOB_OBJECT_LIMIT_DIE_ON_UNHANDLED_EXCEPTION
            | JOB_OBJECT_LIMIT_ACTIVE_PROCESS
            | JOB_OBJECT_LIMIT_JOB_MEMORY;
        limits.BasicLimitInformation.ActiveProcessLimit = 16;
        limits.JobMemoryLimit = (UIntPtr)(1024UL * 1024 * 1024); // 单插件沙箱进程树内存上限 1 GiB

        int size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(limits, buffer, false);
            if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, buffer, (uint)size))
            {
                throw new InvalidOperationException("配置 Job 对象失败：" + new Win32Exception(Marshal.GetLastWin32Error()).Message);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return job;
    }

    // ------------------------------------------------------------------
    // 受限令牌 + CreateProcessAsUserW（挂起启动 → 放进 Job → 恢复运行）
    // ------------------------------------------------------------------

    private static Process CreateRestrictedProcess(
        string executable, string workerDirectory, string restrictedSid, string pluginId,
        string pipeName, string sandboxDirectory, string tempDirectory, IntPtr job, bool compat)
    {
        IntPtr ownToken = IntPtr.Zero;
        IntPtr restrictedToken = IntPtr.Zero;
        IntPtr sidBuffer = IntPtr.Zero;
        IntPtr restrictedSidArray = IntPtr.Zero;
        var storedSids = new List<IntPtr>();
        IntPtr environment = IntPtr.Zero;
        IntPtr commandLineBuffer = IntPtr.Zero;

        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TOKEN_DUPLICATE | TOKEN_QUERY | TOKEN_ASSIGN_PRIMARY, out ownToken))
            {
                throw new InvalidOperationException("打开当前进程令牌失败：" + new Win32Exception(Marshal.GetLastWin32Error()).Message);
            }

            var pluginSidBytes = new SecurityIdentifier(restrictedSid);
            byte[] binary = new byte[pluginSidBytes.BinaryLength];
            pluginSidBytes.GetBinaryForm(binary, 0);
            sidBuffer = Marshal.AllocHGlobal(binary.Length);
            Marshal.Copy(binary, 0, sidBuffer, binary.Length);

            // 限制 SID 列表：本插件专属 SID（被授权目录的唯一通行证）+ 公共只读 SID（读系统目录里的 .NET 运行时）；
            // 兼容模式再追加 SYSTEM（见 StandardRestrictedWorks 的说明，隐私目录靠显式 DENY 列表兜住）。
            var sidStrings = new List<string> { restrictedSid };
            sidStrings.AddRange(StandardRestrictedSids);
            if (compat) sidStrings.Add("S-1-5-18");

            int entrySize = Marshal.SizeOf<SID_AND_ATTRIBUTES>();
            int extraCount = sidStrings.Count - 1;
            restrictedSidArray = Marshal.AllocHGlobal(entrySize * sidStrings.Count);
            Marshal.StructureToPtr(new SID_AND_ATTRIBUTES { Sid = sidBuffer, Attributes = 0 }, restrictedSidArray, false);
            int index = 1;
            foreach (string extra in sidStrings.Skip(1))
            {
                if (!ConvertStringSidToSidW(extra, out IntPtr extraSid))
                {
                    throw new InvalidOperationException("解析限制 SID 失败：" + extra);
                }
                Marshal.StructureToPtr(new SID_AND_ATTRIBUTES { Sid = extraSid, Attributes = 0 },
                    IntPtr.Add(restrictedSidArray, entrySize * index), false);
                storedSids.Add(extraSid);
                index++;
            }

            // DISABLE_MAX_PRIVILEGE：移除全部特权（保留穿越检查权限）。
            if (!CreateRestrictedToken(ownToken, DISABLE_MAX_PRIVILEGE, 0, IntPtr.Zero, 0, IntPtr.Zero,
                    (uint)sidStrings.Count, restrictedSidArray, out restrictedToken))
            {
                throw new InvalidOperationException("创建受限令牌失败：" + new Win32Exception(Marshal.GetLastWin32Error()).Message);
            }

            string workerLog = Path.Combine(sandboxDirectory, "worker.log");
            string commandLine = $"\"{executable}\" --pipe \"{pipeName}\" --log \"{workerLog}\"";
            commandLineBuffer = Marshal.StringToHGlobalUni(commandLine);

            environment = BuildEnvironmentBlock(new Dictionary<string, string>
            {
                ["TEMP"] = tempDirectory,
                ["TMP"] = tempDirectory,
                ["LOCALAPPDATA"] = sandboxDirectory,
                ["APPDATA"] = sandboxDirectory,
                ["USERPROFILE"] = sandboxDirectory,
                ["HOME"] = sandboxDirectory,
            });

            var startup = new STARTUPINFOW { cb = Marshal.SizeOf<STARTUPINFOW>() };
            const uint flags = CREATE_UNICODE_ENVIRONMENT | CREATE_NO_WINDOW | CREATE_SUSPENDED;
            if (!CreateProcessAsUserW(restrictedToken, executable, commandLineBuffer, IntPtr.Zero, IntPtr.Zero,
                    false, flags, environment, workerDirectory, ref startup, out PROCESS_INFORMATION info))
            {
                throw new InvalidOperationException("启动插件沙箱进程失败：" + new Win32Exception(Marshal.GetLastWin32Error()).Message);
            }

            try
            {
                if (!AssignProcessToJobObject(job, info.hProcess))
                {
                    throw new InvalidOperationException("将插件进程加入 Job 失败：" + new Win32Exception(Marshal.GetLastWin32Error()).Message);
                }

                ResumeThread(info.hThread);
                return Process.GetProcessById(info.dwProcessId);
            }
            catch
            {
                try { TerminateProcess(info.hProcess, 1); } catch { }
                throw;
            }
            finally
            {
                CloseHandle(info.hThread);
                CloseHandle(info.hProcess);
            }
        }
        finally
        {
            if (environment != IntPtr.Zero) Marshal.FreeHGlobal(environment);
            if (commandLineBuffer != IntPtr.Zero) Marshal.FreeHGlobal(commandLineBuffer);
            if (restrictedSidArray != IntPtr.Zero) Marshal.FreeHGlobal(restrictedSidArray);
            foreach (IntPtr extraSid in storedSids)
            {
                if (extraSid != IntPtr.Zero) LocalFree(extraSid);
            }
            if (sidBuffer != IntPtr.Zero) Marshal.FreeHGlobal(sidBuffer);
            if (restrictedToken != IntPtr.Zero) CloseHandle(restrictedToken);
            if (ownToken != IntPtr.Zero) CloseHandle(ownToken);
        }
    }

    /// <summary>构造 UTF-16 环境块：只带白名单里的系统变量（宿主环境里的令牌类变量绝不传给插件），按变量名排序，KEY=VALUE\0…\0\0。</summary>
    private static IntPtr BuildEnvironmentBlock(Dictionary<string, string> overrides)
    {
        var variables = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            string? key = entry.Key as string;
            if (string.IsNullOrEmpty(key)) continue;
            if (WorkerEnvironmentPolicy.IsAllowedWindowsVariable(key) == false) continue;
            variables[key] = entry.Value as string ?? string.Empty;
        }

        foreach (var pair in overrides) variables[pair.Key] = pair.Value;

        var builder = new StringBuilder();
        foreach (var pair in variables)
        {
            builder.Append(pair.Key).Append('=').Append(pair.Value).Append('\0');
        }
        builder.Append('\0');

        byte[] bytes = Encoding.Unicode.GetBytes(builder.ToString());
        IntPtr block = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, block, bytes.Length);
        return block;
    }

    // ------------------------------------------------------------------
    // P/Invoke
    // ------------------------------------------------------------------

    private const uint TOKEN_ASSIGN_PRIMARY = 0x0001;
    private const uint TOKEN_DUPLICATE = 0x0002;
    private const uint TOKEN_QUERY = 0x0008;
    private const uint DISABLE_MAX_PRIVILEGE = 0x1;

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_ACTIVE_PROCESS = 0x00000008;
    private const uint JOB_OBJECT_LIMIT_JOB_MEMORY = 0x00000200;
    private const uint JOB_OBJECT_LIMIT_DIE_ON_UNHANDLED_EXCEPTION = 0x00000400;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;

    private const uint PIPE_ACCESS_DUPLEX = 0x00000003;
    private const uint FILE_FLAG_OVERLAPPED = 0x40000000;
    private const uint FILE_FLAG_FIRST_PIPE_INSTANCE = 0x00080000;
    private const uint PIPE_TYPE_BYTE = 0x00000000;
    private const uint PIPE_READMODE_BYTE = 0x00000000;
    private const uint PIPE_WAIT = 0x00000000;
    private const uint PIPE_REJECT_REMOTE_CLIENTS = 0x00000008;

    private const uint CREATE_SUSPENDED = 0x00000004;
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private const uint CREATE_NO_WINDOW = 0x08000000;

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)] public bool bInheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SID_AND_ATTRIBUTES
    {
        public IntPtr Sid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOW
    {
        public int cb;
        public IntPtr lpReserved;
        public IntPtr lpDesktop;
        public IntPtr lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint desiredAccess, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CreateRestrictedToken(
        IntPtr existingToken, uint flags,
        uint disableSidCount, IntPtr sidsToDisable,
        uint deletePrivilegeCount, IntPtr privilegesToDelete,
        uint restrictSidCount, IntPtr sidsToRestrict,
        out IntPtr newToken);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessAsUserW(
        IntPtr token, string? applicationName, IntPtr commandLine,
        IntPtr processAttributes, IntPtr threadAttributes,
        bool inheritHandles, uint creationFlags, IntPtr environment, string? currentDirectory,
        ref STARTUPINFOW startupInfo, out PROCESS_INFORMATION processInformation);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSidToSidW(string stringSid, out IntPtr sid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern int GetSecurityInfo(IntPtr handle, int objectType, uint securityInfo,
        out IntPtr sidOwner, out IntPtr sidGroup, out IntPtr dacl, out IntPtr sacl, out IntPtr securityDescriptor);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint SetEntriesInAclW(uint count, IntPtr explicitEntries, IntPtr oldAcl, out IntPtr newAcl);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern int SetSecurityInfo(IntPtr handle, int objectType, uint securityInfo,
        IntPtr sidOwner, IntPtr sidGroup, IntPtr dacl, IntPtr sacl);

    [StructLayout(LayoutKind.Sequential)]
    private struct TRUSTEEW
    {
        public IntPtr pMultipleTrustee;
        public int MultipleTrusteeOperation;
        public int TrusteeForm;
        public int TrusteeType;
        public IntPtr ptstrName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EXPLICIT_ACCESSW
    {
        public uint grfAccessPermissions;
        public int grfAccessMode;
        public uint grfInheritance;
        public TRUSTEEW Trustee;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSecurityDescriptor, uint stringSDRevision, out IntPtr securityDescriptor, out uint securityDescriptorSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateNamedPipeW(
        string pipeName, uint openMode, uint pipeMode, uint maxInstances,
        uint outBufferSize, uint inBufferSize, uint defaultTimeout, ref SECURITY_ATTRIBUTES securityAttributes);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr jobAttributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint infoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateJobObject(IntPtr job, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(IntPtr thread);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);
}
