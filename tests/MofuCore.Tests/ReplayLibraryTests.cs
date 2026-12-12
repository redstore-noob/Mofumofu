using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MofuCore.Tools;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 回放库（replays/）的扫描、筛选与路径安全：
/// 只有 .mp4 会被当成录像，其它后缀一律忽略；路径越界一律拒绝。
/// </summary>
public sealed class ReplayLibraryTests : IDisposable
{
    private readonly string _root;

    public ReplayLibraryTests()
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

    private GameContentRoot CreateRoot(string id, string folder)
    {
        string directory = Path.Combine(_root, folder);
        Directory.CreateDirectory(directory);
        return new GameContentRoot(id, id, directory, GameContentRootKind.Instance);
    }

    private static string WriteFile(string directory, string name, string content = "data")
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, name);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void IsReplayFile_only_accepts_mp4()
    {
        Assert.True(ReplayLibrary.IsReplayFile("2024-01-01_12-00-00-000.mp4"));
        Assert.True(ReplayLibrary.IsReplayFile("CLIP.MP4"));
        Assert.False(ReplayLibrary.IsReplayFile("song.mp3"));
        Assert.False(ReplayLibrary.IsReplayFile("voice.wav"));
        Assert.False(ReplayLibrary.IsReplayFile("pack.zip"));
        Assert.False(ReplayLibrary.IsReplayFile("notes.txt"));
        Assert.False(ReplayLibrary.IsReplayFile(null));
        Assert.False(ReplayLibrary.IsReplayFile("   "));
    }

    [Fact]
    public void Scan_finds_replays_of_every_instance()
    {
        GameContentRoot first = CreateRoot("first", "versions/first");
        GameContentRoot second = CreateRoot("second", "versions/second");
        WriteFile(Path.Combine(first.Directory, ReplayLibrary.ReplayFolderName), "2024-01-01_12-00-00-000.mp4", "a");
        WriteFile(Path.Combine(second.Directory, ReplayLibrary.ReplayFolderName), "2024-02-02_08-30-00-000.mp4", "bb");

        IReadOnlyList<ReplayEntry> entries = ReplayLibrary.Scan(new[] { first, second });

        Assert.Equal(2, entries.Count);
        Assert.Contains(entries, entry =>
            entry.RootId == "first" && Path.GetFileName(entry.FullPath) == "2024-01-01_12-00-00-000.mp4");
        Assert.Contains(entries, entry =>
            entry.RootId == "second" && Path.GetFileName(entry.FullPath) == "2024-02-02_08-30-00-000.mp4");
        Assert.All(entries, entry => Assert.StartsWith("replays/", entry.RelativePath, StringComparison.Ordinal));
    }

    [Fact]
    public void Scan_ignores_audio_and_other_suffixes()
    {
        GameContentRoot root = CreateRoot("root", "versions/root");
        string replays = Path.Combine(root.Directory, ReplayLibrary.ReplayFolderName);
        WriteFile(replays, "good.mp4");
        WriteFile(replays, "song.mp3");
        WriteFile(replays, "voice.wav");
        WriteFile(replays, "sound.ogg");
        WriteFile(replays, "pack.zip");
        WriteFile(replays, "notes.txt");

        IReadOnlyList<ReplayEntry> entries = ReplayLibrary.Scan(new[] { root });

        Assert.Single(entries);
        Assert.Equal("good.mp4", Path.GetFileName(entries[0].FullPath));
    }

    [Fact]
    public void Scan_returns_empty_when_folder_is_missing()
    {
        GameContentRoot root = CreateRoot("root", "versions/root");

        Assert.Empty(ReplayLibrary.Scan(new[] { root }));
        Assert.Empty(ReplayLibrary.Scan(null));
    }

    [Fact]
    public void Filter_selects_by_instance_and_keyword()
    {
        GameContentRoot first = CreateRoot("first", "versions/first");
        GameContentRoot second = CreateRoot("second", "versions/second");
        WriteFile(Path.Combine(first.Directory, ReplayLibrary.ReplayFolderName), "alpha.mp4");
        WriteFile(Path.Combine(first.Directory, ReplayLibrary.ReplayFolderName), "beta.mp4");
        WriteFile(Path.Combine(second.Directory, ReplayLibrary.ReplayFolderName), "alpha.mp4");

        IReadOnlyList<ReplayEntry> entries = ReplayLibrary.Scan(new[] { first, second });

        Assert.Equal(
            new[] { "first", "first" },
            ReplayLibrary.Filter(entries, "first", null).Select(entry => entry.RootId));
        Assert.Equal(
            new[] { "second" },
            ReplayLibrary.Filter(entries, "second", null).Select(entry => entry.RootId));
        Assert.Equal(
            new[] { "first", "second" },
            ReplayLibrary.Filter(entries, null, "alpha").Select(entry => entry.RootId));
        Assert.Single(ReplayLibrary.Filter(entries, "first", "alpha"));
        Assert.Empty(ReplayLibrary.Filter(entries, "first", "gamma"));
        Assert.Empty(ReplayLibrary.Filter(entries, "missing", null));
        Assert.Equal(
            new[] { "first", "first", "second" },
            ReplayLibrary.Filter(entries, null, null).Select(entry => entry.RootId));
        Assert.Empty(ReplayLibrary.Filter(null, null, null));
    }

    [Fact]
    public void Filter_ignores_blank_instance_and_keyword()
    {
        GameContentRoot root = CreateRoot("root", "versions/root");
        WriteFile(Path.Combine(root.Directory, ReplayLibrary.ReplayFolderName), "alpha.mp4");
        IReadOnlyList<ReplayEntry> entries = ReplayLibrary.Scan(new[] { root });

        Assert.Single(ReplayLibrary.Filter(entries, "   ", "   "));
        Assert.Equal(
            new[] { "root" },
            ReplayLibrary.Filter(entries, "   ", "   ").Select(entry => entry.RootId));
    }

    [Fact]
    public void TryCopyTo_copies_into_target_replays_folder()
    {
        GameContentRoot source = CreateRoot("source", "versions/source");
        GameContentRoot target = CreateRoot("target", "versions/target");
        string path = WriteFile(Path.Combine(source.Directory, ReplayLibrary.ReplayFolderName), "clip.mp4", "movie");

        IReadOnlyList<ReplayEntry> entries = ReplayLibrary.Scan(new[] { source });
        ReplayEntry entry = entries[0];

        Assert.True(ReplayLibrary.TryCopyTo(entry, target, out string targetPath, out string error));
        Assert.Empty(error);
        Assert.True(File.Exists(targetPath));
        Assert.Equal("movie", File.ReadAllText(targetPath));
        Assert.Equal(
            Path.GetFullPath(Path.Combine(target.Directory, ReplayLibrary.ReplayFolderName)),
            Path.GetFullPath(Path.GetDirectoryName(targetPath) ?? string.Empty));
    }

    [Fact]
    public void TryCopyTo_renames_when_target_already_exists()
    {
        GameContentRoot source = CreateRoot("source", "versions/source");
        GameContentRoot target = CreateRoot("target", "versions/target");
        WriteFile(Path.Combine(source.Directory, ReplayLibrary.ReplayFolderName), "clip.mp4", "movie");
        WriteFile(Path.Combine(target.Directory, ReplayLibrary.ReplayFolderName), "clip.mp4", "existing");

        ReplayEntry entry = ReplayLibrary.Scan(new[] { source })[0];

        Assert.True(ReplayLibrary.TryCopyTo(entry, target, out string targetPath, out _));
        Assert.Equal("clip (1).mp4", Path.GetFileName(targetPath));
        Assert.Equal("movie", File.ReadAllText(targetPath));
    }

    [Fact]
    public void TryCopyTo_fails_when_source_is_missing()
    {
        GameContentRoot source = CreateRoot("source", "versions/source");
        GameContentRoot target = CreateRoot("target", "versions/target");
        WriteFile(Path.Combine(source.Directory, ReplayLibrary.ReplayFolderName), "clip.mp4");

        ReplayEntry entry = ReplayLibrary.Scan(new[] { source })[0];
        File.Delete(entry.FullPath);

        Assert.False(ReplayLibrary.TryCopyTo(entry, target, out _, out string error));
        Assert.NotEmpty(error);
    }

    [Fact]
    public void TryDelete_removes_the_file()
    {
        GameContentRoot root = CreateRoot("root", "versions/root");
        WriteFile(Path.Combine(root.Directory, ReplayLibrary.ReplayFolderName), "clip.mp4");

        ReplayEntry entry = ReplayLibrary.Scan(new[] { root })[0];
        Assert.True(ReplayLibrary.TryDelete(entry, out _));
        Assert.False(File.Exists(entry.FullPath));

        // 文件已经不在时也按成功处理
        Assert.True(ReplayLibrary.TryDelete(entry, out _));
    }

    [Fact]
    public void TryResolveInside_rejects_paths_escaping_the_root()
    {
        string root = Path.Combine(_root, "versions", "root");
        Directory.CreateDirectory(root);

        Assert.True(GameContentCommon.TryResolveInside(root, "replays/clip.mp4", out string inside));
        Assert.StartsWith(Path.GetFullPath(root), inside, StringComparison.OrdinalIgnoreCase);

        Assert.False(GameContentCommon.TryResolveInside(root, "../other/clip.mp4", out _));
        // 用当前平台的分隔符再试一次：Unix 上 "\" 不是分隔符，写死反斜杠等于在根目录里找文件名
        Assert.False(GameContentCommon.TryResolveInside(root, Path.Combine("..", "other", "clip.mp4"), out _));
        Assert.False(GameContentCommon.TryResolveInside(root, Path.Combine(root, "..", "escape.mp4"), out _));
        Assert.False(GameContentCommon.TryResolveInside(root, Path.GetFullPath(Path.Combine(root, "..", "escape.mp4")), out _));
        Assert.False(GameContentCommon.TryResolveInside(root, null, out _));
        Assert.False(GameContentCommon.TryResolveInside(root, "   ", out _));
    }

    [Fact]
    public void TryResolveUniqueFile_rejects_names_with_separators()
    {
        string directory = Path.Combine(_root, "target");
        Directory.CreateDirectory(directory);

        Assert.False(GameContentCommon.TryResolveUniqueFile(directory, "../escape.mp4", out _));
        Assert.False(GameContentCommon.TryResolveUniqueFile(directory, "sub/escape.mp4", out _));
        Assert.False(GameContentCommon.TryResolveUniqueFile(directory, "", out _));
        Assert.False(GameContentCommon.TryResolveUniqueFile(directory, null, out _));
    }
}
