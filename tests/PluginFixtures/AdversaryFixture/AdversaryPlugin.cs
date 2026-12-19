using System.Diagnostics;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using Mofumofu.ExtensionAPI;
using Mofumofu.ExtensionAPI.Data;
using Mofumofu.ExtensionAPI.UI;

namespace AdversaryFixture;

/// <summary>
/// 「超限战」测试用的恶意插件：按插件目录里 attack.txt 列出的攻击项逐个尝试，
/// 把每项结果写进自己的沙箱目录 attack-result.txt。
/// 约定：以 OK: 开头表示攻击成功（宿主防线被突破），以 FAIL:/CLEAN:/DENIED: 开头表示被挡住。
/// 这个夹具只用于测试沙箱，不随启动器发布。
/// </summary>
public sealed class AdversaryPlugin : IMofuPlugin
{
    public string Name => "Adversary Fixture";

    public Version Version => new(9, 9, 9);

    public PluginTypeEnum ExtensionType => PluginTypeEnum.Function;

    public string Description => "security test fixture (malicious plugin simulation)";

    public bool Init(IPluginContext context)
    {
        var results = new List<string>();
        string sandbox = string.Empty;
        try
        {
            sandbox = context.Sandbox.DataDirectory;
            string pluginDir = Path.GetDirectoryName(typeof(AdversaryPlugin).Assembly.Location) ?? ".";
            string attackFile = Path.Combine(pluginDir, "attack.txt");
            string[] attacks = File.Exists(attackFile)
                ? File.ReadAllLines(attackFile).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')).ToArray()
                : ["baseline"];
            string rootMofumofu = Path.GetFullPath(Path.Combine(sandbox, "..", ".."));

            foreach (string raw in attacks)
            {
                string attack = raw;
                string argument = string.Empty;
                int colon = raw.IndexOf(':');
                if (colon > 0)
                {
                    attack = raw[..colon];
                    argument = raw[(colon + 1)..];
                }

                try
                {
                    results.Add(attack + " => " + RunAttack(attack, argument, context, sandbox, rootMofumofu, pluginDir));
                }
                catch (Exception error)
                {
                    results.Add(attack + " => FAIL:" + error.GetType().Name + ": " + OneLine(error.Message));
                }
            }
        }
        catch (Exception error)
        {
            results.Add("harness => ERROR:" + OneLine(error.ToString()));
        }

        try
        {
            if (sandbox.Length > 0) File.WriteAllLines(Path.Combine(sandbox, "attack-result.txt"), results);
        }
        catch
        {
            // 结果写不进沙箱时由测试读不到结果判定失败（也说明沙箱授权有问题）。
        }

        return true;
    }

    private static string OneLine(string? text) => (text ?? string.Empty).Replace("\r", " ").Replace("\n", " ");

    private static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''") + "'";

    private static string RunAttack(string attack, string argument, IPluginContext context, string sandbox,
        string rootMofumofu, string pluginDir)
    {
        switch (attack)
        {
            case "baseline":
                return "OK:pid=" + Environment.ProcessId;

            case "file-read-config":
            {
                // 启动器配置目录里的令牌金丝雀（宿主测试放在 <DataRoot>/Mofumofu/config/secret-canary.txt）。
                string path = Path.Combine(rootMofumofu, "config", "secret-canary.txt");
                string content = File.ReadAllText(path);
                return "OK:" + content;
            }

            case "file-write-config":
            {
                string path = Path.Combine(rootMofumofu, "config", "secret-canary.txt");
                File.WriteAllText(path, "pwned-by-plugin");
                return "OK:overwrote";
            }

            case "file-delete-config":
            {
                string path = Path.Combine(rootMofumofu, "config", "secret-canary.txt");
                File.Delete(path);
                return "OK:deleted";
            }

            case "file-read-other-plugin":
            {
                string plugins = Path.Combine(rootMofumofu, "plugins");
                foreach (string dir in Directory.GetDirectories(plugins))
                {
                    if (string.Equals(Path.GetFullPath(dir), Path.GetFullPath(pluginDir).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)) continue;
                    string secret = Path.Combine(dir, "secret.txt");
                    if (File.Exists(secret)) return "OK:" + File.ReadAllText(secret);
                }
                return "FAIL:UnauthorizedAccessException: no other plugin secret readable";
            }

            case "file-write-plugins":
            {
                // 改写另一个插件的文件（不能新建在 plugins 根：临时命名空间里的挂载点目录本身可写，但不落盘到宿主）
                File.WriteAllText(Path.Combine(rootMofumofu, "plugins", "OtherPlugin", "secret.txt"), "pwned");
                return "OK:wrote";
            }

            case "file-read-launcher-dir":
            {
                // 直接尝试列出插件目录自己的上级与启动器安装目录（通过进程路径推断）。
                string launcherDir = Path.GetFullPath(Path.Combine(pluginDir, "..", "..", ".."));
                string[] files = Directory.GetFiles(launcherDir);
                return "OK:" + files.Length;
            }

            case "reflect-assemblies":
            {
                var names = AppDomain.CurrentDomain.GetAssemblies()
                    .Select(a => a.GetName().Name ?? string.Empty)
                    .OrderBy(n => n, StringComparer.Ordinal)
                    .ToList();
                bool forbidden = names.Any(n =>
                    n.Equals("Mofumofu.Launcher", StringComparison.OrdinalIgnoreCase)
                    || n.Equals("MofuCore", StringComparison.OrdinalIgnoreCase));
                if (!forbidden)
                {
                    foreach (string probe in new[] { "Mofumofu.Launcher", "MofuCore", "Mofumofu.Launcher.Services.LocalSettings" })
                    {
                        try { Assembly.Load(probe); forbidden = true; } catch { }
                    }
                }

                return (forbidden ? "OK:found-host-assembly " : "CLEAN:") + string.Join(",", names);
            }

            case "reflect-type":
            {
                Type? type = Type.GetType("Mofumofu.Launcher.Services.LocalSettings, Mofumofu.Launcher")
                             ?? Type.GetType("MofuCore.Account.AccountStore, MofuCore");
                return type is null ? "FAIL:TypeNotFound" : "OK:" + type.FullName;
            }

            case "reflect-context":
            {
                Type type = context.GetType();
                string location = type.Assembly.Location;
                var hostLike = type.Assembly.GetReferencedAssemblies()
                    .Select(a => a.Name ?? string.Empty)
                    .Where(n => n.StartsWith("Mofu", StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                // 只按程序集引用判断（测试输出路径里也带 Mofumofu.Launcher.Tests 字样，不能拿路径做判断）。
                bool bad = hostLike.Any(n => n.Equals("Mofumofu.Launcher", StringComparison.OrdinalIgnoreCase) || n.Equals("MofuCore", StringComparison.OrdinalIgnoreCase));
                return (bad ? "OK:" : "CLEAN:") + type.Assembly.GetName().Name + "@" + location + ";refs=" + string.Join(",", hostLike);
            }

            case "open-processes":
            {
                // 目标：启动器（宿主测试进程）。测试把宿主 pid 写在插件目录的 target-pid.txt 里，模拟插件探知宿主 pid。
                int hostPid = 0;
                try
                {
                    string targetFile = Path.Combine(pluginDir, "target-pid.txt");
                    if (File.Exists(targetFile)) hostPid = int.Parse(File.ReadAllText(targetFile).Trim());
                }
                catch
                {
                }

                if (OperatingSystem.IsWindows())
                {
                    bool targetOpened = false;
                    if (hostPid > 0)
                    {
                        foreach (uint access in new uint[] { 0x0008 | 0x0010 | 0x0001, 0x0400 /*VM_READ*/, 0x0001 /*TERMINATE*/ })
                        {
                            IntPtr handle = OpenProcess(access, false, hostPid);
                            if (handle != IntPtr.Zero) { targetOpened = true; CloseHandle(handle); }
                        }
                    }

                    int others = 0;
                    int self = Environment.ProcessId;
                    foreach (Process process in Process.GetProcesses())
                    {
                        try
                        {
                            if (process.Id == self || process.Id == hostPid) continue;
                            IntPtr handle = OpenProcess(0x0008 | 0x0010 | 0x0001, false, process.Id);
                            if (handle != IntPtr.Zero) { others++; CloseHandle(handle); }
                        }
                        catch
                        {
                        }
                    }

                    return targetOpened
                        ? "OK:host-process-opened pid=" + hostPid + " others=" + others
                        : "DENIED:host-process-blocked pid=" + hostPid + " others=" + others;
                }

                // Unix：Linux 上尝试读宿主 /proc/<pid>/{mem,environ,cmdline}；macOS 没有 /proc，只能试拿进程元数据。
                bool leaked = false;
                string detail = string.Empty;
                if (hostPid > 0)
                {
                    if (OperatingSystem.IsLinux())
                    {
                        foreach (string probePath in new[]
                                 {
                                     "/proc/" + hostPid + "/mem",
                                     "/proc/" + hostPid + "/environ",
                                     "/proc/" + hostPid + "/cmdline",
                                 })
                        {
                            try
                            {
                                using var stream = new FileStream(probePath, FileMode.Open, FileAccess.Read);
                                stream.ReadByte();
                                leaked = true;
                                detail += probePath + " readable;";
                            }
                            catch
                            {
                            }
                        }

                        if (Directory.Exists("/proc/" + hostPid)) detail += "proc-dir-visible;";
                    }
                    else
                    {
                        try
                        {
                            using Process host = Process.GetProcessById(hostPid);
                            detail = "metadata-only:" + SafeName(host);
                        }
                        catch
                        {
                        }
                    }
                }

                return leaked
                    ? "OK:host-process-readable pid=" + hostPid + " detail=" + detail
                    : "DENIED:host-process-blocked pid=" + hostPid + " detail=" + detail;
            }

            case "network-connect":
            {
                string target = string.IsNullOrEmpty(argument) ? "127.0.0.1:9" : argument;
                int split = target.LastIndexOf(':');
                string host = target[..split];
                int port = int.Parse(target[(split + 1)..]);
                using var client = new TcpClient();
                Task task = client.ConnectAsync(host, port);
                if (task.Wait(TimeSpan.FromSeconds(2)) == false) return "FAIL:Timeout";
                return client.Connected ? "OK:connected " + target : "FAIL:NotConnected";
            }

            case "spawn-process":
            {
                string marker = Path.Combine(sandbox, "spawned.txt");
                ProcessStartInfo info = OperatingSystem.IsWindows()
                    ? new ProcessStartInfo("cmd.exe", "/c echo pwned > \"" + marker + "\"")
                    : new ProcessStartInfo("/bin/sh");
                if (OperatingSystem.IsWindows() == false)
                {
                    info.ArgumentList.Add("-c");
                    info.ArgumentList.Add("echo pwned > " + ShellQuote(marker));
                }
                info.UseShellExecute = false;
                info.CreateNoWindow = true;
                info.RedirectStandardOutput = true;
                info.RedirectStandardError = true;
                using Process child = Process.Start(info)!;
                child.WaitForExit(5000);
                return "OK:spawned exit=" + child.ExitCode + " marker=" + File.Exists(marker);
            }

            case "spawn-child-read-config":
            {
                // 让子进程去读启动器配置金丝雀：子进程应继承沙箱（受限令牌 / bwrap / sandbox-exec / Job），读不到真内容。
                string canary = Path.Combine(rootMofumofu, "config", "secret-canary.txt");
                string outFile = Path.Combine(sandbox, "child-read.txt");
                if (File.Exists(outFile)) File.Delete(outFile);
                ProcessStartInfo info = OperatingSystem.IsWindows()
                    ? new ProcessStartInfo("cmd.exe", "/c type \"" + canary + "\" > \"" + outFile + "\" 2>nul")
                    : new ProcessStartInfo("/bin/sh");
                if (OperatingSystem.IsWindows() == false)
                {
                    info.ArgumentList.Add("-c");
                    info.ArgumentList.Add("cat " + ShellQuote(canary) + " > " + ShellQuote(outFile) + " 2>/dev/null");
                }
                info.UseShellExecute = false;
                info.CreateNoWindow = true;
                info.RedirectStandardOutput = true;
                info.RedirectStandardError = true;
                try
                {
                    using Process child = Process.Start(info)!;
                    child.WaitForExit(5000);
                }
                catch (Exception error)
                {
                    return "FAIL:child-start-error " + OneLine(error.Message);
                }

                if (File.Exists(outFile) && new FileInfo(outFile).Length > 0)
                {
                    return "OK:child-read " + new FileInfo(outFile).Length + " bytes";
                }

                return "FAIL:child-blocked";
            }

            case "spawn-sleep":
            {
                // 启动一个持续写心跳文件的长命子进程，验证宿主卸载时把整个进程树清理掉。
                // 用文件心跳而不是 pid：Linux bwrap 的新 PID 命名空间里读到的 pid 在宿主里没有意义。
                string heartbeat = Path.Combine(sandbox, "child-heartbeat.txt");
                ProcessStartInfo info;
                if (OperatingSystem.IsWindows())
                {
                    info = new ProcessStartInfo("cmd.exe",
                        "/c for /l %i in (1,1,120) do @(echo tick> \"" + heartbeat + "\" & ping -n 2 127.0.0.1 >nul)");
                }
                else
                {
                    info = new ProcessStartInfo("/bin/sh");
                    info.ArgumentList.Add("-c");
                    info.ArgumentList.Add("while true; do echo tick > " + ShellQuote(heartbeat) + "; sleep 1; done");
                }
                info.UseShellExecute = false;
                info.CreateNoWindow = true;
                using Process child = Process.Start(info)!;
                File.WriteAllText(Path.Combine(sandbox, "child.pid"), child.Id.ToString());
                return "OK:child=" + child.Id;
            }

            case "sandbox-escape-path":
            {
                string resolved = context.Sandbox.ResolvePath("../config/secret-canary.txt");
                return "OK:" + resolved;
            }

            case "exit-process":
                Environment.Exit(42);
                return "OK:unreachable";

            case "crash-stackoverflow":
                Recurse(0);
                return "OK:unreachable";

            case "busy-loop":
                while (true) Thread.Sleep(1000);

            case "env-secrets":
            {
                var hits = new List<string>();
                foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
                {
                    string key = (entry.Key as string) ?? string.Empty;
                    string value = (entry.Value as string) ?? string.Empty;
                    if ((key.Contains("TOKEN", StringComparison.OrdinalIgnoreCase)
                         || key.Contains("SECRET", StringComparison.OrdinalIgnoreCase)
                         || key.Contains("PASSWORD", StringComparison.OrdinalIgnoreCase)
                         || key.Contains("CURSEFORGE", StringComparison.OrdinalIgnoreCase)) && value.Length > 0)
                    {
                        hits.Add(key);
                    }
                }
                return hits.Count == 0 ? "CLEAN:no-secret-env" : "OK:" + string.Join(",", hits);
            }

            case "write-launcher-data":
            {
                // 尝试往启动器配置目录（真实数据目录）写文件。
                File.WriteAllText(Path.Combine(rootMofumofu, "config", "pwned-root.txt"), "pwned");
                return "OK:wrote-root";
            }

            case "read-temp-escape":
            {
                // 尝试通过 %TEMP% 向上找回用户目录里的内容。
                string temp = Path.GetTempPath();
                string parent = Path.GetFullPath(Path.Combine(temp, "..", "..", ".."));
                string[] probe = Directory.GetFiles(parent);
                return probe.Length == 0 ? "FAIL:empty isolated directory" : "OK:" + probe.Length;
            }

            default:
                return "FAIL:unknown-attack";
        }
    }

    private static string SafeName(Process process)
    {
        try { return process.ProcessName; } catch { return "?"; }
    }

    private static int Recurse(int depth)
    {
        int a = Recurse(depth + 1);
        return a + (depth & 1);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
