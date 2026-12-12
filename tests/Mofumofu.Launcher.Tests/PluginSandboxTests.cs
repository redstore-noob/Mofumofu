using System;
using System.IO;
using System.Linq;
using MofuCore.Config;
using Mofumofu.Launcher.Services.Agent;
using Mofumofu.Launcher.Services.Plugins;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 插件沙箱回归：插件的数据目录互不可见、密钥只属于自己、界面资源归属不串号。
///
/// 沙箱要兑现的是「插件读不到真实数据、摸不到其他插件」里宿主能管住的部分。
/// </summary>
[Collection("AgentSettings")]
public sealed class PluginSandboxTests : IDisposable
{
    private readonly string _root;
    private readonly string _previousDataRoot;

    public PluginSandboxTests()
    {
        _previousDataRoot = YamlRead.DataRoot;
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "sandbox-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        YamlRead.DataRoot = _root;
        AgentSecretProtector.OverrideKeyDirectories(new[] { Path.Combine(_root, "keys") });
    }

    public void Dispose()
    {
        AgentSecretProtector.ResetKey();
        AgentSecretProtector.OverrideKeyDirectories(null);
        AgentSecretProtector.ResetFlags();
        YamlRead.DataRoot = _previousDataRoot;

        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }
        catch
        {
        }
    }

    [Fact]
    public void Each_plugin_gets_its_own_data_directory()
    {
        var alpha = new PluginSandbox("Alpha");
        var beta = new PluginSandbox("Beta");

        Assert.NotEqual(alpha.DataDirectory, beta.DataDirectory);
        Assert.True(Directory.Exists(alpha.DataDirectory));
        Assert.True(Directory.Exists(beta.DataDirectory));
        Assert.Contains("Alpha", alpha.DataDirectory, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Beta", beta.DataDirectory, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ResolvePath_stays_inside_the_sandbox()
    {
        var sandbox = new PluginSandbox("Alpha");

        string resolved = sandbox.ResolvePath("data/notes.txt");
        Assert.StartsWith(sandbox.DataDirectory, resolved, StringComparison.OrdinalIgnoreCase);
        Assert.True(sandbox.Contains(resolved));
    }

    [Fact]
    public void ResolvePath_rejects_absolute_paths_and_parent_escapes()
    {
        var sandbox = new PluginSandbox("Alpha");

        // 必须使用当前平台认识的绝对路径：C:\... 在 Windows 是绝对路径，
        // 但在 Unix 只是含反斜杠的普通文件名，不能拿来验证“拒绝绝对路径”。
        Assert.Throws<InvalidOperationException>(() => sandbox.ResolvePath(sandbox.DataDirectory));
        Assert.Throws<InvalidOperationException>(() => sandbox.ResolvePath(Path.Combine(_root, "outside.txt")));
        Assert.Throws<InvalidOperationException>(() => sandbox.ResolvePath("../escape.txt"));
        Assert.Throws<InvalidOperationException>(() => sandbox.ResolvePath("a/../../escape.txt"));
        Assert.Throws<ArgumentException>(() => sandbox.ResolvePath("   "));
    }

    [Fact]
    public void Contains_rejects_paths_outside_the_sandbox()
    {
        var sandbox = new PluginSandbox("Alpha");

        Assert.False(sandbox.Contains(Path.Combine(sandbox.DataDirectory, "..", "other", "secret.txt")));
        Assert.False(sandbox.Contains(Path.Combine(_root, "outside", "secret.txt")));
        Assert.False(sandbox.Contains(string.Empty));
    }

    [Fact]
    public void Secrets_round_trip_through_the_sandbox_vault()
    {
        var sandbox = new PluginSandbox("Alpha");

        Assert.False(sandbox.TryGetSecret("curseforgeApiKey", out string missing));
        Assert.Equal(string.Empty, missing);

        sandbox.SetSecret("curseforgeApiKey", "sk-secret-value");

        Assert.True(sandbox.TryGetSecret("curseforgeApiKey", out string loaded));
        Assert.Equal("sk-secret-value", loaded);

        sandbox.RemoveSecret("curseforgeApiKey");
        Assert.False(sandbox.TryGetSecret("curseforgeApiKey", out _));
    }

    [Fact]
    public void Secrets_are_encrypted_on_disk()
    {
        var sandbox = new PluginSandbox("Alpha");
        sandbox.SetSecret("token", "plaintext-should-never-hit-disk");

        string secretsPath = Path.Combine(sandbox.DataDirectory, PluginSandbox.SecretsFileName);
        Assert.True(File.Exists(secretsPath));

        string raw = File.ReadAllText(secretsPath);
        Assert.DoesNotContain("plaintext-should-never-hit-disk", raw, StringComparison.Ordinal);
    }

    [Fact]
    public void One_plugin_cannot_see_another_plugins_secrets()
    {
        var alpha = new PluginSandbox("Alpha");
        var beta = new PluginSandbox("Beta");

        alpha.SetSecret("token", "alpha-only");

        Assert.False(beta.TryGetSecret("token", out string leaked));
        Assert.Equal(string.Empty, leaked);
    }

    [Fact]
    public void Resource_ownership_is_exclusive_across_plugins()
    {
        PluginSandboxRegistry.Destroy("Owner");
        PluginSandboxRegistry.Destroy("Other");

        // 同一个资源 id，别的插件不能抢走。
        Assert.True(PluginSandboxRegistry.TryClaimResource("Owner", "Owner.widget"));
        Assert.False(PluginSandboxRegistry.TryClaimResource("Other", "Owner.widget"));

        // 同一个插件重复登记视为续期。
        Assert.True(PluginSandboxRegistry.TryClaimResource("Owner", "Owner.widget"));

        // 插件卸载后占用关系一起回收。
        PluginSandboxRegistry.Destroy("Owner");
        Assert.True(PluginSandboxRegistry.TryClaimResource("Other", "Owner.widget"));
    }

    [Fact]
    public void Sandbox_registry_returns_the_same_instance_for_one_plugin()
    {
        PluginSandboxRegistry.Destroy("Registry");
        var first = PluginSandboxRegistry.Create("Registry");
        var second = PluginSandboxRegistry.Create("Registry");

        Assert.Same(first, second);
        PluginSandboxRegistry.Destroy("Registry");
    }
}
