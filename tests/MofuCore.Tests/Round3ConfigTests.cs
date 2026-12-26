using System;
using System.IO;
using System.Linq;
using MofuCore.Config;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// Round3 回归：YamlRead 登记 / 切换 / 移除 Minecraft 文件夹时的路径规范化。
/// 带尾部分隔符的目录（文件夹选择器或用户手输常见）必须与不带分隔符的写法视为同一目录，
/// 否则会重复登记、无法移除，主目录也可能带着尾部分隔符参与比较。
/// </summary>
[Collection("Round2SharedState")]
public sealed class Round3ConfigTests : IDisposable
{
    private readonly string _root;
    private readonly string _previousDataRoot;

    public Round3ConfigTests()
    {
        _previousDataRoot = YamlRead.DataRoot;
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "round3-config-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        YamlRead.DataRoot = _root;
        YamlRead.Initialize();
    }

    public void Dispose()
    {
        YamlRead.DataRoot = _previousDataRoot;
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void Game_directory_paths_with_trailing_separator_are_normalized_deduplicated_and_unregisterable()
    {
        string primary = Path.Combine(_root, "mc-a");
        string secondary = Path.Combine(_root, "mc-b");
        Directory.CreateDirectory(primary);
        Directory.CreateDirectory(secondary);
        string separator = Path.DirectorySeparatorChar.ToString();
        string altSeparator = Path.AltDirectorySeparatorChar.ToString();

        Assert.True(YamlRead.SaveGameDirectory(primary + separator));
        Assert.Equal(primary, YamlRead.GameDirectory);

        Assert.True(YamlRead.RegisterGameDirectory(primary));
        Assert.False(YamlRead.RegisterGameDirectory(primary + separator));
        Assert.False(YamlRead.RegisterGameDirectory(primary + altSeparator));
        Assert.True(YamlRead.RegisterGameDirectory(secondary));
        Assert.False(YamlRead.RegisterGameDirectory(secondary + separator));
        Assert.False(YamlRead.RegisterGameDirectory(secondary + altSeparator));
        Assert.Equal(new[] { primary, secondary }, YamlRead.GameDirectories.ToArray());

        Assert.True(YamlRead.SetPrimaryGameDirectory(secondary + separator));
        Assert.Equal(secondary, YamlRead.GameDirectory);
        Assert.False(YamlRead.UnregisterGameDirectory(secondary + separator));
        Assert.True(YamlRead.UnregisterGameDirectory(primary + separator));
        Assert.Equal(new[] { secondary }, YamlRead.GameDirectories.ToArray());
    }
}
