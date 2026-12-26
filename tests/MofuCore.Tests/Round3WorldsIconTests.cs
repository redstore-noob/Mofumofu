using System;
using System.IO;
using MofuCore.Worlds;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// Round3：世界图标 API（MofuCore.Worlds.WorldIcon / WorldMetadata.ReadIcon / SetIcon / RemoveIcon）。
/// </summary>
public sealed class Round3WorldsIconTests : IDisposable
{
    private readonly string _root;
    private readonly string _world;

    public Round3WorldsIconTests()
    {
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "round3-world-icon-" + Guid.NewGuid().ToString("N"));
        _world = Round3TestSupport.CreateWorld(_root, "IconWorld");
    }

    public void Dispose()
    {
        try
        {
            Round3TestSupport.DeleteTree(_root);
        }
        catch (Exception)
        {
        }
    }

    [Fact]
    public void Png_parser_validates_signature_ihdr_dimensions_and_crc()
    {
        Assert.True(WorldIcon.TryParsePng(Round3TestSupport.MinimalPng(64, 64), out int width, out int height));
        Assert.Equal(64, width);
        Assert.Equal(64, height);

        Assert.True(WorldIcon.TryParsePng(Round3TestSupport.MinimalPng(1, 1024), out width, out height));
        Assert.Equal(1, width);
        Assert.Equal(1024, height);

        Assert.False(WorldIcon.TryParsePng(Round3TestSupport.MinimalPng(64, 64, corruptCrc: true), out _, out _));
        Assert.False(WorldIcon.TryParsePng(Round3TestSupport.MinimalPng(0, 64), out _, out _));
        Assert.False(WorldIcon.TryParsePng([0x89, 0x50, 0x4E, 0x47], out _, out _));
        Assert.False(WorldIcon.TryParsePng(null, out _, out _));
        byte[] notPng = new byte[64];
        Assert.False(WorldIcon.TryParsePng(notPng, out _, out _));
    }

    [Fact]
    public void Write_Read_Remove_roundtrip_through_WorldIcon_and_WorldMetadata()
    {
        WorldMetadata metadata = WorldMetadata.Load(_world);
        Assert.False(metadata.HasIcon);
        Assert.Null(metadata.IconPath);
        Assert.Null(WorldIcon.Read(_world));
        Assert.Null(metadata.ReadIcon());

        byte[] first = Round3TestSupport.MinimalPng(64, 64);
        metadata.SetIcon(first);
        Assert.True(metadata.HasIcon);
        Assert.Equal(Path.Combine(_world, "icon.png"), metadata.IconPath);
        Assert.Equal(first, metadata.ReadIcon());

        WorldIcon.Write(_world, Round3TestSupport.MinimalPng(128, 64));
        byte[]? reread = WorldIcon.Read(_world);
        Assert.NotNull(reread);
        Assert.True(WorldIcon.TryParsePng(reread, out int width, out int height));
        Assert.Equal(128, width);
        Assert.Equal(64, height);
        Assert.DoesNotContain(Directory.GetFiles(_world), file => file.Contains(".mofu-tmp-"));

        Assert.True(metadata.RemoveIcon());
        Assert.False(metadata.RemoveIcon());
        Assert.False(metadata.HasIcon);
        Assert.Null(metadata.ReadIcon());
        Assert.False(File.Exists(Path.Combine(_world, "icon.png")));

        // 新增图标后重新加载元数据可见。
        WorldIcon.Write(_world, first);
        Assert.True(WorldMetadata.Load(_world).HasIcon);
    }

    [Fact]
    public void Write_rejects_invalid_png_oversized_and_out_of_range_icons_without_touching_existing_icon()
    {
        byte[] original = Round3TestSupport.MinimalPng(64, 64);
        WorldIcon.Write(_world, original);
        string iconPath = Path.Combine(_world, "icon.png");

        Assert.Throws<ArgumentException>(() => WorldIcon.Write(_world, Round3TestSupport.MinimalPng(64, 64, corruptCrc: true)));
        Assert.Throws<ArgumentException>(() => WorldIcon.Write(_world, [1, 2, 3]));
        Assert.Throws<ArgumentException>(() => WorldIcon.Write(_world, []));
        Assert.Throws<ArgumentNullException>(() => WorldIcon.Write(_world, null!));
        Assert.Throws<ArgumentException>(() => WorldIcon.Write(_world, Round3TestSupport.MinimalPng(2048, 64)));
        Assert.Throws<ArgumentException>(() => WorldIcon.Write(_world, new byte[WorldIcon.MaxBytes + 1]));
        Assert.Equal(original, File.ReadAllBytes(iconPath));

        // 存档目录不存在。
        Assert.Throws<DirectoryNotFoundException>(() => WorldIcon.Write(Path.Combine(_root, "missing"), original));
        Assert.Throws<ArgumentException>(() => WorldIcon.Write(" ", original));
        Assert.Null(WorldIcon.Read(Path.Combine(_root, "missing")));
        Assert.False(WorldIcon.Remove(Path.Combine(_root, "missing")));

        // 已存在的 icon.png 过大时 Read 明确报错而不是把巨大文件读进内存。
        File.WriteAllBytes(iconPath, new byte[WorldIcon.MaxBytes + 1]);
        Assert.Throws<WorldEditException>(() => WorldIcon.Read(_world));
        Assert.Throws<WorldEditException>(() => WorldMetadata.Load(_world).ReadIcon());
    }

    [Fact]
    public void Icon_writes_refuse_when_world_is_locked_by_game()
    {
        byte[] original = Round3TestSupport.MinimalPng(64, 64);
        WorldIcon.Write(_world, original);

        if (!OperatingSystem.IsWindows())
        {
            // 非 Windows 无法在单测进程内模拟另一进程的 fcntl 锁。
            Assert.Equal(original, WorldIcon.Read(_world));
            return;
        }

        string lockPath = Path.Combine(_world, "session.lock");
        using FileStream external = new(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        external.Lock(0, 1);
        try
        {
            WorldMetadata metadata = WorldMetadata.Load(_world);
            Assert.Equal(original, metadata.ReadIcon());
            Assert.Throws<WorldLockedException>(() => metadata.SetIcon(Round3TestSupport.MinimalPng(32, 32)));
            Assert.Throws<WorldLockedException>(() => metadata.RemoveIcon());
            Assert.Throws<WorldLockedException>(() => WorldIcon.Write(_world, Round3TestSupport.MinimalPng(32, 32)));
            Assert.Throws<WorldLockedException>(() => WorldIcon.Remove(_world));
            Assert.Equal(original, File.ReadAllBytes(Path.Combine(_world, "icon.png")));
        }
        finally
        {
            external.Unlock(0, 1);
        }

        // 释放后可以正常写入。
        WorldIcon.Write(_world, Round3TestSupport.MinimalPng(32, 32));
        Assert.True(WorldIcon.Remove(_world));
    }
}
