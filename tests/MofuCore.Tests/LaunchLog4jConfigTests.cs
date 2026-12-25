using MofuCore.Launch;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 内嵌 log4j2 配置（对照 HMCL DefaultLauncher.getLog4jConfigurationFile / extractLog4jConfigurationFile）：
/// 1.7+ 每次启动把对应版本的配置写到实例目录 log4j2.xml；1.12+ 使用 %msg{nolookups} 版本；
/// 1.7 之前与 13w37a 之前快照不写；资源必须真实嵌入程序集。
/// </summary>
public sealed class LaunchLog4jConfigTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "test-data", "launch-log4j-" + Guid.NewGuid().ToString("N"));

    public LaunchLog4jConfigTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void Embedded_configurations_are_real_resources_and_differ_between_1_7_and_1_12()
    {
        string? old = LaunchLog4jConfig.ReadEmbeddedConfiguration("1.7.10");
        string? modern = LaunchLog4jConfig.ReadEmbeddedConfiguration("1.20.1");

        Assert.False(string.IsNullOrWhiteSpace(old));
        Assert.False(string.IsNullOrWhiteSpace(modern));
        Assert.Contains("Configuration", old);
        Assert.Contains("Configuration", modern);
        Assert.NotEqual(old, modern);
        Assert.Equal(LaunchLog4jConfig.OldConfigurationResource, LaunchLog4jConfig.GetResourceName("1.7.10"));
        Assert.Equal(LaunchLog4jConfig.ModernConfigurationResource, LaunchLog4jConfig.GetResourceName("1.12"));
    }

    [Fact]
    public void EnsureConfigurationFile_writes_embedded_modern_config_into_instance_directory()
    {
        string gameDirectory = Path.Combine(_root, "versions", "1.20.1");
        Directory.CreateDirectory(gameDirectory);
        LaunchProfile profile = new()
        {
            Id = "1.20.1",
            ClientVersion = "1.20.1",
            ClientJarVersionId = "1.20.1",
        };

        string? path = LaunchLog4jConfig.EnsureConfigurationFile(profile, gameDirectory);

        Assert.Equal(Path.Combine(Path.GetFullPath(gameDirectory), "log4j2.xml"), path);
        Assert.True(File.Exists(path));
        Assert.Equal(LaunchLog4jConfig.ReadEmbeddedConfiguration("1.20.1"), File.ReadAllText(path!));
    }

    [Fact]
    public void EnsureConfigurationFile_overwrites_a_tampered_existing_file_every_launch()
    {
        string gameDirectory = Path.Combine(_root, "versions", "1.7.10");
        Directory.CreateDirectory(gameDirectory);
        string path = Path.Combine(gameDirectory, "log4j2.xml");
        File.WriteAllText(path, "<Configuration>tampered</Configuration>");

        string? written = LaunchLog4jConfig.EnsureConfigurationFileForVersion("1.7.10", gameDirectory);

        Assert.Equal(Path.GetFullPath(path), written);
        Assert.Equal(LaunchLog4jConfig.ReadEmbeddedConfiguration("1.7.10"), File.ReadAllText(path));
    }

    [Fact]
    public void EnsureConfigurationFile_uses_the_real_game_version_from_inheritance_chain()
    {
        // 实例 id 是自定义整合包名，真实版本来自 ClientVersion / InheritsFrom。
        LaunchProfile modernProfile = new()
        {
            Id = "my-modpack",
            ClientVersion = "",
            InheritsFrom = "1.20.1",
            ClientJarVersionId = "1.20.1",
        };
        Assert.Equal("1.20.1", MinecraftVersionRules.ResolveGameVersion(modernProfile));
        string modernDir = Path.Combine(_root, "modern");
        Directory.CreateDirectory(modernDir);
        string? modernPath = LaunchLog4jConfig.EnsureConfigurationFile(modernProfile, modernDir);
        Assert.NotNull(modernPath);
        Assert.Equal(LaunchLog4jConfig.ReadEmbeddedConfiguration("1.20.1"), File.ReadAllText(modernPath!));

        LaunchProfile oldProfile = new()
        {
            Id = "legacy-modpack",
            ClientVersion = "1.7.10",
            InheritsFrom = "1.7.10",
            ClientJarVersionId = "1.7.10",
        };
        string oldDir = Path.Combine(_root, "old");
        Directory.CreateDirectory(oldDir);
        string? oldPath = LaunchLog4jConfig.EnsureConfigurationFile(oldProfile, oldDir);
        Assert.NotNull(oldPath);
        Assert.Equal(LaunchLog4jConfig.ReadEmbeddedConfiguration("1.7.10"), File.ReadAllText(oldPath!));
        Assert.NotEqual(File.ReadAllText(modernPath!), File.ReadAllText(oldPath!));
    }

    [Fact]
    public void Unrecognized_instance_name_without_any_version_falls_back_to_modern_config()
    {
        string gameDirectory = Path.Combine(_root, "custom");
        Directory.CreateDirectory(gameDirectory);
        LaunchProfile profile = new() { Id = "custom-instance", ClientJarVersionId = "custom-instance" };

        string? path = LaunchLog4jConfig.EnsureConfigurationFile(profile, gameDirectory);

        Assert.NotNull(path);
        Assert.Equal(LaunchLog4jConfig.ModernConfigurationResource, LaunchLog4jConfig.GetResourceName("custom-instance"));
        Assert.Equal(LaunchLog4jConfig.ReadEmbeddedConfiguration("1.20.1"), File.ReadAllText(path!));
    }

    [Fact]
    public void Pre_1_7_versions_do_not_write_or_return_a_config()
    {
        foreach (string version in new[] { "1.6.4", "1.5.2", "1.0", "13w16a", "13w36a", "b1.7.3", "a1.2.6" })
        {
            string gameDirectory = Path.Combine(_root, "pre-" + version);
            Directory.CreateDirectory(gameDirectory);
            string? path = LaunchLog4jConfig.EnsureConfigurationFileForVersion(version, gameDirectory);
            Assert.Null(path);
            Assert.False(File.Exists(Path.Combine(gameDirectory, "log4j2.xml")));
            Assert.False(LaunchLog4jConfig.IsUsingLog4j(version));
        }
    }

    [Theory]
    [InlineData("13w37a", true, false)]
    [InlineData("13w38a", true, false)]
    [InlineData("17w05a", true, false)]
    [InlineData("17w06a", true, true)]
    [InlineData("17w10a", true, true)]
    [InlineData("18w01a", true, true)]
    [InlineData("1.7.2", true, false)]
    [InlineData("1.8.9", true, false)]
    [InlineData("1.11.2", true, false)]
    [InlineData("1.12", true, true)]
    [InlineData("1.12.2", true, true)]
    [InlineData("1.21.9", true, true)]
    [InlineData("26.2", true, true)]
    public void Log4j_usage_and_config_generation_follow_version_boundaries(string version, bool usesLog4j, bool modern)
    {
        Assert.Equal(usesLog4j, LaunchLog4jConfig.IsUsingLog4j(version));
        Assert.Equal(modern, LaunchLog4jConfig.UsesModernConfiguration(version));
        Assert.Equal(modern, LaunchLog4jConfig.GetResourceName(version) == LaunchLog4jConfig.ModernConfigurationResource);
    }
}
