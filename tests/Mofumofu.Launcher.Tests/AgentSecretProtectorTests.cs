using System;
using System.IO;
using MofuCore.Config;
using Mofumofu.Launcher.Services.Agent;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 主密钥目录解析与降级：首选目录不可用时按候选链回退、已有密钥优先复用；
/// 主密钥彻底不可用时凭据字段写空串（绝不落明文），其余设置照常保存。
/// </summary>
[Collection("AgentSettings")]
public sealed class AgentSecretProtectorTests : IDisposable
{
    private readonly string _root;
    private readonly string _previousDataRoot;

    public AgentSecretProtectorTests()
    {
        _previousDataRoot = YamlRead.DataRoot;
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "secret-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        YamlRead.DataRoot = _root;
    }

    public void Dispose()
    {
        // 必须在覆盖列表仍然生效时删密钥，绝不碰真实用户的主密钥目录。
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

    /// <summary>在一个已存在的文件下面建子目录：CreateDirectory 必然失败，等价于「目录不可用」。</summary>
    private string UnusableDirectory()
    {
        string blocker = Path.Combine(_root, "blocker-" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(blocker, "x");
        return Path.Combine(blocker, "keys");
    }

    [Fact]
    public void FallsBackToNextUsableDirectory()
    {
        string unusable = UnusableDirectory();
        string usable = Path.Combine(_root, "keys");

        AgentSecretProtector.OverrideKeyDirectories(new[] { unusable, usable });

        string protectedValue = AgentSecretProtector.Protect("sk-test-plaintext");

        Assert.StartsWith("aesgcm:v1:", protectedValue);
        Assert.Equal(usable, AgentSecretProtector.KeyDirectory);
        Assert.True(File.Exists(Path.Combine(usable, "secret.key")));
        Assert.Equal("sk-test-plaintext", AgentSecretProtector.Unprotect(protectedValue));
    }

    [Fact]
    public void ReusesExistingKeyInsteadOfCreatingAnother()
    {
        string first = Path.Combine(_root, "first");
        string second = Path.Combine(_root, "second");

        AgentSecretProtector.OverrideKeyDirectories(new[] { first });
        string protectedValue = AgentSecretProtector.Protect("sk-first");

        // 换一个候选顺序：已有密钥的目录必须优先于排在前面的空目录，否则旧凭据会变成死数据。
        AgentSecretProtector.OverrideKeyDirectories(new[] { second, first });

        // 先触发解析再断言目录（KeyDirectory 在解析前只返回首选候选）。
        Assert.Equal("sk-first", AgentSecretProtector.Unprotect(protectedValue));
        Assert.Equal(first, AgentSecretProtector.KeyDirectory);
        Assert.False(File.Exists(Path.Combine(second, "secret.key")));
    }

    [Fact]
    public void SaveKeepsSettingsAndNeverWritesPlaintextWhenKeyUnavailable()
    {
        AgentSecretProtector.OverrideKeyDirectories(new[] { UnusableDirectory() });

        var settings = new AgentSettings();
        settings.Providers.Add(new AgentProviderConfig
        {
            Id = "p1",
            Name = "DeepSeek",
            BaseUrl = "https://api.deepseek.com/v1",
            ApiKey = "sk-plaintext-must-not-hit-disk",
        });

        Assert.True(AgentSettingsStore.Save(settings));
        Assert.NotNull(AgentSettingsStore.LastError);
        Assert.Contains("主密钥", AgentSettingsStore.LastError);

        string json = File.ReadAllText(AgentSettingsStore.SettingsPath);
        Assert.DoesNotContain("sk-plaintext-must-not-hit-disk", json);
        Assert.Contains("DeepSeek", json);

        AgentSettings loaded = AgentSettingsStore.Load();
        Assert.Single(loaded.Providers);
        Assert.Equal("DeepSeek", loaded.Providers[0].Name);
        Assert.Equal(string.Empty, loaded.Providers[0].ApiKey);
    }

    [Fact]
    public void SavePreservesExistingCiphertextWhenKeyUnavailable()
    {
        AgentSecretProtector.OverrideKeyDirectories(new[] { UnusableDirectory() });

        const string cipher = "aesgcm:v1:QUJDREVGRw==";
        var settings = new AgentSettings();
        settings.Providers.Add(new AgentProviderConfig { Id = "p1", Name = "DeepSeek", ApiKey = cipher });

        Assert.True(AgentSettingsStore.Save(settings));

        string json = File.ReadAllText(AgentSettingsStore.SettingsPath);
        Assert.Contains(cipher, json);
    }
}
