using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MofuCore.Config;
using MofuCore.Log;
using Mofumofu.Launcher;
using Mofumofu.Launcher.Services;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// Linux / 跨平台桌面兼容回归：系统包只读程序目录自动切换用户数据根、便携目录保持原位、
/// $BROWSER 引号/参数/%s 解析、xdg-open 非零退出码回退下一候选、远程管服损坏文件不被覆写清空。
/// </summary>
[Collection("AgentSettings")]
public sealed class LinuxDesktopCompatibilityTests : IDisposable
{
    private readonly string _root;
    private readonly string _oldDataRoot;
    private readonly string _oldLogRoot;

    public LinuxDesktopCompatibilityTests()
    {
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "linux-desktop-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _oldDataRoot = YamlRead.DataRoot;
        _oldLogRoot = LogWrite.DataRoot;
        YamlRead.DataRoot = _root;
        LogWrite.DataRoot = _root;
    }

    public void Dispose()
    {
        OpenLinkBrowser.LinuxBrowserRunnerForTests = null;
        YamlRead.DataRoot = _oldDataRoot;
        LogWrite.DataRoot = _oldLogRoot;
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string Norm(string path) => path.Replace('\\', '/');

    [Fact]
    public void Linux_system_package_uses_xdg_data_home_while_portable_stays_beside_binary()
    {
        string readOnlyInstall = Path.Combine(_root, "usr-lib-mofumofu");
        string xdgHome = Path.Combine(_root, "home-alice", ".local", "share");

        string systemResolved = YamlRead.ResolveDefaultDataRoot(
            readOnlyInstall, isWindows: false, isMacOS: false, isLinux: true,
            envDataRoot: null, localApplicationData: xdgHome, roamingApplicationData: null,
            canWriteDirectory: _ => false);
        Assert.Equal(Norm(Path.Combine(xdgHome, "Mofumofu")), Norm(systemResolved));

        string portableDir = Path.Combine(_root, "portable");
        Directory.CreateDirectory(portableDir);
        string portableResolved = YamlRead.ResolveDefaultDataRoot(
            portableDir, isWindows: false, isMacOS: false, isLinux: true,
            envDataRoot: null, localApplicationData: xdgHome, roamingApplicationData: null,
            canWriteDirectory: _ => true);
        Assert.Equal(Norm(portableDir), Norm(portableResolved));

        // macOS 一律进 Application Support，不往 .app/Contents/MacOS 里写配置
        string macAppSupport = Path.Combine(_root, "Library", "Application Support");
        string macResolved = YamlRead.ResolveDefaultDataRoot(
            Path.Combine(_root, "Mofumofu.app", "Contents", "MacOS"),
            isWindows: false, isMacOS: true, isLinux: false,
            envDataRoot: null, localApplicationData: null, roamingApplicationData: macAppSupport,
            canWriteDirectory: _ => true);
        Assert.Equal(Norm(Path.Combine(macAppSupport, "Mofumofu")), Norm(macResolved));

        // Windows 保持原位便携行为
        string winResolved = YamlRead.ResolveDefaultDataRoot(
            portableDir, isWindows: true, isMacOS: false, isLinux: false,
            envDataRoot: null, localApplicationData: null, roamingApplicationData: null,
            canWriteDirectory: _ => false);
        Assert.Equal(Norm(portableDir), Norm(winResolved));

        // solo.json 绑定目录优先保留原位
        Directory.CreateDirectory(readOnlyInstall);
        File.WriteAllText(Path.Combine(readOnlyInstall, "solo.json"), "{}");
        string soloResolved = YamlRead.ResolveDefaultDataRoot(
            readOnlyInstall, isWindows: false, isMacOS: false, isLinux: true,
            envDataRoot: null, localApplicationData: xdgHome, roamingApplicationData: null,
            canWriteDirectory: _ => false);
        Assert.Equal(Norm(readOnlyInstall), Norm(soloResolved));

        // 显式 MOFUMOFU_DATA_ROOT 环境变量优先级最高
        string explicitDir = Path.Combine(_root, "explicit-data");
        string envResolved = YamlRead.ResolveDefaultDataRoot(
            portableDir, isWindows: true, isMacOS: false, isLinux: false,
            envDataRoot: explicitDir, localApplicationData: null, roamingApplicationData: null,
            canWriteDirectory: _ => false);
        Assert.Equal(Norm(explicitDir), Norm(envResolved));
    }

    [Fact]
    public void DataRoot_change_moves_default_log_root_along_with_it()
    {
        YamlRead.DataRoot = Path.Combine(_root, "first");
        LogWrite.DataRoot = Path.Combine(_root, "first");
        string second = Path.Combine(_root, "second");

        YamlRead.DataRoot = second;

        Assert.Equal(second, YamlRead.DataRoot);
        Assert.Equal(second, LogWrite.DataRoot);
    }

    [Fact]
    public void Linux_BROWSER_parsing_preserves_flags_quotes_and_percent_s()
    {
        const string url = "https://login.microsoftonline.com/common/oauth2/v2.0/authorize?client_id=abc";

        (string file1, string[] args1) = OpenLinkBrowser.BuildLinuxBrowserCommand("firefox -P work", url);
        Assert.Equal("firefox", file1);
        Assert.Equal(["-P", "work", url], args1);

        (string file2, string[] args2) = OpenLinkBrowser.BuildLinuxBrowserCommand("chromium --incognito", url);
        Assert.Equal("chromium", file2);
        Assert.Equal(["--incognito", url], args2);

        (string _, string[] args3) = OpenLinkBrowser.BuildLinuxBrowserCommand("firefox --new-window %s", url);
        Assert.Equal(["--new-window", url], args3);
        Assert.DoesNotContain(args3, a => a.Contains("%s", StringComparison.Ordinal));

        (string file4, string[] args4) = OpenLinkBrowser.BuildLinuxBrowserCommand("\"/opt/My Browser/firefox\" -P 'work p'", url);
        Assert.Equal("/opt/My Browser/firefox", file4);
        Assert.Equal(["-P", "work p", url], args4);

        // BROWSER 冒号分隔多个候选时，每个候选都保留自己的参数
        string? oldBrowser = Environment.GetEnvironmentVariable("BROWSER");
        try
        {
            Environment.SetEnvironmentVariable("BROWSER", "firefox -P work:chromium --incognito");
            var list = OpenLinkBrowser.EnumerateLinuxLaunchers(url).Take(4).ToList();
            Assert.Equal(4, list.Count);
            Assert.Equal("firefox", list[0].File);
            Assert.Equal(["-P", "work", url], list[0].Args);
            Assert.Equal("chromium", list[1].File);
            Assert.Equal(["--incognito", url], list[1].Args);
            Assert.Equal("xdg-open", list[2].File);
        }
        finally
        {
            Environment.SetEnvironmentVariable("BROWSER", oldBrowser);
        }
    }

    [Fact]
    public void Linux_browser_runner_falls_back_when_xdg_open_exits_nonzero()
    {
        var attempted = new List<string>();
        OpenLinkBrowser.LinuxBrowserRunnerForTests = (file, _) =>
        {
            attempted.Add(file);
            // 模拟 Process.Start 成功拉起 xdg-open 但 xdg-open 因无默认浏览器以 exit 3 退出
            if (file == "xdg-open") return (false, "exit code 3");
            return (true, string.Empty);
        };

        bool ok = OpenLinkBrowser.TryLinux("https://example.com", out string error);
        Assert.True(ok);
        Assert.Equal(string.Empty, error);
        Assert.Contains("xdg-open", attempted);
        Assert.True(attempted.Count >= 2, "xdg-open 失败时必须继续尝试 gio/sensible-browser 等后续候选");

        OpenLinkBrowser.LinuxBrowserRunnerForTests = (_, _) => (false, "exit code 1");
        bool failed = OpenLinkBrowser.TryLinux("https://example.com", out string failureError);
        Assert.False(failed);
        Assert.Contains("exit code 1", failureError);
    }

    [Fact]
    public async System.Threading.Tasks.Task WebRegionHost_non_windows_guard_keeps_host_inactive()
    {
        if (OperatingSystem.IsWindows()) return;

        HeadlessUi.Run(() =>
        {
            var anchor = new Avalonia.Controls.Border();
            using var host = new Mofumofu.Launcher.Web.WebRegionHost(anchor, "skin/index.html", "test-linux");
            // 非 Windows 分支同步快速返回，不会进入 Win32 创建逻辑
            host.AttachAsync().GetAwaiter().GetResult();
            Assert.False(host.IsReady);
        });
        await System.Threading.Tasks.Task.CompletedTask;
    }

    [Fact]
    public void LocalSettings_save_reports_false_when_config_directory_cannot_be_created()
    {
        string blockerFile = Path.Combine(_root, "not-a-directory");
        File.WriteAllText(blockerFile, "file blocking directory creation");
        string previous = YamlRead.DataRoot;
        try
        {
            YamlRead.DataRoot = blockerFile;
            Assert.False(LocalSettings.Save());
        }
        finally
        {
            YamlRead.DataRoot = previous;
        }

        Assert.True(LocalSettings.Save());
    }

    [Fact]
    public void Remote_server_store_corrupt_file_is_never_overwritten_by_save_or_delete()
    {
        Directory.CreateDirectory(YamlRead.ConfigDirectory);
        string storePath = Path.Combine(YamlRead.ConfigDirectory, "remote-servers.json");
        const string corrupt = "{ broken json, not a list";
        File.WriteAllText(storePath, corrupt);

        Assert.Empty(Services.Servers.RemoteServerStore.List());
        Record.Exception(() => Services.Servers.RemoteServerStore.Save(new Services.Servers.RemoteServerConnection
        {
            InstanceId = "new-inst",
            Name = "new",
            BaseUrl = "https://example.com",
        }));
        Assert.Equal(corrupt, File.ReadAllText(storePath));

        Services.Servers.RemoteServerStore.Delete("new-inst");
        Assert.Equal(corrupt, File.ReadAllText(storePath));
    }
}
