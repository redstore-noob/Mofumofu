using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MofuCore.Tools;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 投影文件库（资源包 + 光影）的扫描、筛选与路径安全：
/// 只有 .zip 会被当成投影文件，其它后缀一律忽略；路径越界一律拒绝。
/// </summary>
public sealed class ContentPackLibraryTests : IDisposable
{
    private readonly string _root;

    public ContentPackLibraryTests()
    {
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private GameContentRoot CreateRoot(string id, string folder, GameContentRootKind kind = GameContentRootKind.Instance)
    {
        string directory = Path.Combine(_root, folder);
        Directory.CreateDirectory(directory);
        return new GameContentRoot(id, id, directory, kind);
    }

    private static string WriteFile(string directory, string name, string content = "data")
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, name);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void IsPackFile_only_accepts_zip()
    {
        Assert.True(ContentPackLibrary.IsPackFile("pack.zip"));
        Assert.True(ContentPackLibrary.IsPackFile("PACK.ZIP"));
        Assert.False(ContentPackLibrary.IsPackFile("mod.jar"));
        Assert.False(ContentPackLibrary.IsPackFile("clip.mp4"));
        Assert.False(ContentPackLibrary.IsPackFile("song.mp3"));
        Assert.False(ContentPackLibrary.IsPackFile("notes.txt"));
        Assert.False(ContentPackLibrary.IsPackFile(null));
    }

    [Fact]
    public void FolderName_maps_kind_to_folder()
    {
        Assert.Equal("resourcepacks", ContentPackLibrary.FolderName(ContentPackKind.ResourcePack));
        Assert.Equal("shaderpacks", ContentPackLibrary.FolderName(ContentPackKind.ShaderPack));
    }

    [Fact]
    public void Scan_finds_resourcepacks_and_shaderpacks()
    {
        GameContentRoot root = CreateRoot("root", "versions/root");
        WriteFile(Path.Combine(root.Directory, ContentPackLibrary.ResourcePackFolderName), "nice.zip", "rp");
        WriteFile(Path.Combine(root.Directory, ContentPackLibrary.ShaderPackFolderName), "glow.zip", "sp");

        IReadOnlyList<ContentPackEntry> entries = ContentPackLibrary.Scan(new[] { root });

        Assert.Equal(2, entries.Count);
        Assert.Single(entries, entry => entry.Kind == ContentPackKind.ResourcePack);
        Assert.Single(entries, entry => entry.Kind == ContentPackKind.ShaderPack);
        Assert.Contains(entries, entry =>
            entry.Kind == ContentPackKind.ResourcePack && Path.GetFileName(entry.FullPath) == "nice.zip");
        Assert.Contains(entries, entry =>
            entry.Kind == ContentPackKind.ShaderPack && Path.GetFileName(entry.FullPath) == "glow.zip");
    }

    [Fact]
    public void Scan_finds_resourcepacks_in_shared_game_directory()
    {
        GameContentRoot shared = CreateRoot("shared", "game", GameContentRootKind.Shared);
        WriteFile(Path.Combine(shared.Directory, ContentPackLibrary.ResourcePackFolderName), "shared.zip");

        IReadOnlyList<ContentPackEntry> entries = ContentPackLibrary.Scan(new[] { shared });

        Assert.Single(entries);
        Assert.True(entries[0].IsShared);
        Assert.Equal(ContentPackKind.ResourcePack, entries[0].Kind);
    }

    [Fact]
    public void Scan_ignores_non_zip_files()
    {
        GameContentRoot root = CreateRoot("root", "versions/root");
        string packs = Path.Combine(root.Directory, ContentPackLibrary.ResourcePackFolderName);
        WriteFile(packs, "good.zip");
        WriteFile(packs, "mod.jar");
        WriteFile(packs, "clip.mp4");
        WriteFile(packs, "song.mp3");
        WriteFile(packs, "notes.txt");

        IReadOnlyList<ContentPackEntry> entries = ContentPackLibrary.Scan(new[] { root });

        Assert.Single(entries);
        Assert.Equal("good.zip", Path.GetFileName(entries[0].FullPath));
    }

    [Fact]
    public void Scan_returns_empty_when_folder_is_missing()
    {
        GameContentRoot root = CreateRoot("root", "versions/root");

        Assert.Empty(ContentPackLibrary.Scan(new[] { root }));
        Assert.Empty(ContentPackLibrary.Scan(null));
    }

    [Fact]
    public void Filter_selects_by_kind_instance_and_keyword()
    {
        GameContentRoot first = CreateRoot("first", "versions/first");
        GameContentRoot second = CreateRoot("second", "versions/second");
        WriteFile(Path.Combine(first.Directory, ContentPackLibrary.ResourcePackFolderName), "alpha.zip");
        WriteFile(Path.Combine(first.Directory, ContentPackLibrary.ShaderPackFolderName), "alpha.zip");
        WriteFile(Path.Combine(second.Directory, ContentPackLibrary.ResourcePackFolderName), "beta.zip");

        IReadOnlyList<ContentPackEntry> entries = ContentPackLibrary.Scan(new[] { first, second });

        Assert.Equal(3, entries.Count);
        Assert.Equal(
            new[] { ContentPackKind.ResourcePack, ContentPackKind.ResourcePack },
            ContentPackLibrary.Filter(entries, null, null, ContentPackKind.ResourcePack).Select(entry => entry.Kind));
        Assert.Single(ContentPackLibrary.Filter(entries, null, null, ContentPackKind.ShaderPack));
        Assert.Equal(
            new[] { "first", "first" },
            ContentPackLibrary.Filter(entries, "first", null, null).Select(entry => entry.RootId));
        Assert.Single(ContentPackLibrary.Filter(entries, "second", null, null));
        Assert.Equal(
            new[] { "first", "first" },
            ContentPackLibrary.Filter(entries, null, "alpha", null).Select(entry => entry.RootId));
        Assert.Single(ContentPackLibrary.Filter(entries, "first", "alpha", ContentPackKind.ResourcePack));
        Assert.Empty(ContentPackLibrary.Filter(entries, "first", "gamma", null));
        Assert.Equal(
            new[] { "first", "first", "second" },
            ContentPackLibrary.Filter(entries, null, null, null).Select(entry => entry.RootId));
        Assert.Empty(ContentPackLibrary.Filter(null, null, null, null));
    }

    [Fact]
    public void TryCopyTo_copies_into_matching_folder_of_target()
    {
        GameContentRoot source = CreateRoot("source", "versions/source");
        GameContentRoot target = CreateRoot("target", "versions/target");
        WriteFile(Path.Combine(source.Directory, ContentPackLibrary.ShaderPackFolderName), "glow.zip", "shader");

        ContentPackEntry entry = ContentPackLibrary.Scan(new[] { source })[0];

        Assert.True(ContentPackLibrary.TryCopyTo(entry, target, out string targetPath, out string error));
        Assert.Empty(error);
        Assert.Equal(
            Path.GetFullPath(Path.Combine(target.Directory, ContentPackLibrary.ShaderPackFolderName)),
            Path.GetFullPath(Path.GetDirectoryName(targetPath) ?? string.Empty));
        Assert.Equal("shader", File.ReadAllText(targetPath));
    }

    [Fact]
    public void TryCopyTo_copies_resourcepack_into_resourcepacks_folder()
    {
        GameContentRoot source = CreateRoot("source", "versions/source");
        GameContentRoot target = CreateRoot("target", "versions/target");
        WriteFile(Path.Combine(source.Directory, ContentPackLibrary.ResourcePackFolderName), "nice.zip", "pack");

        ContentPackEntry entry = ContentPackLibrary.Scan(new[] { source })[0];

        Assert.True(ContentPackLibrary.TryCopyTo(entry, target, out string targetPath, out _));
        Assert.Equal(
            Path.GetFullPath(Path.Combine(target.Directory, ContentPackLibrary.ResourcePackFolderName)),
            Path.GetFullPath(Path.GetDirectoryName(targetPath) ?? string.Empty));
    }

    [Fact]
    public void TryCopyTo_renames_when_target_already_exists()
    {
        GameContentRoot source = CreateRoot("source", "versions/source");
        GameContentRoot target = CreateRoot("target", "versions/target");
        WriteFile(Path.Combine(source.Directory, ContentPackLibrary.ResourcePackFolderName), "nice.zip", "pack");
        WriteFile(Path.Combine(target.Directory, ContentPackLibrary.ResourcePackFolderName), "nice.zip", "existing");

        ContentPackEntry entry = ContentPackLibrary.Scan(new[] { source })[0];

        Assert.True(ContentPackLibrary.TryCopyTo(entry, target, out string targetPath, out _));
        Assert.Equal("nice (1).zip", Path.GetFileName(targetPath));
        Assert.Equal("pack", File.ReadAllText(targetPath));
    }

    [Fact]
    public void TryDelete_removes_the_file()
    {
        GameContentRoot root = CreateRoot("root", "versions/root");
        WriteFile(Path.Combine(root.Directory, ContentPackLibrary.ResourcePackFolderName), "nice.zip");

        ContentPackEntry entry = ContentPackLibrary.Scan(new[] { root })[0];
        Assert.True(ContentPackLibrary.TryDelete(entry, out _));
        Assert.False(File.Exists(entry.FullPath));
    }

    [Fact]
    public void Copy_to_target_rejects_paths_escaping_the_target_root()
    {
        string root = Path.Combine(_root, "versions", "root");
        Directory.CreateDirectory(root);

        // 目标目录必须落在根目录之内，越界的相对路径一律拒绝。
        // 用 Path.Combine 而不是写死 "..\\escaped\\replays"：Unix 上反斜杠不是分隔符，
        // 字面量会变成根目录里一个合法文件名，测试就变成在断言错误的东西。
        Assert.False(GameContentCommon.TryResolveInside(root, Path.Combine("..", "escaped", "replays"), out _));
        Assert.False(GameContentCommon.TryResolveInside(root, Path.Combine("..", "escaped", "resourcepacks"), out _));
        Assert.True(GameContentCommon.TryResolveInside(root, "replays", out _));
        Assert.True(GameContentCommon.TryResolveInside(root, "resourcepacks", out _));
        Assert.True(GameContentCommon.TryResolveInside(root, "shaderpacks", out _));
    }
}
