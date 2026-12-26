using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using MofuCore.Config;
using Mofumofu.Launcher.Services;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 拖拽导入接线回归：普通文件夹要能按目录复制；未选账号时导入皮肤不能落到本地化占位名目录；
/// 全新整合包在事务开始前就失败时不能留下空壳版本目录（否则重试会误判实例已存在）。
/// </summary>
[Collection("AgentSettings")]
public sealed class DragImportWiringTests : IDisposable
{
    private readonly string _root;
    private readonly string _previousDataRoot;
    private readonly bool _previousSuppress;
    private readonly string _previousSelectedAccount;
    private readonly bool _previousHadAccount;
    private readonly string _previousGameAccount;
    private readonly string? _previousSkinRoot;

    public DragImportWiringTests()
    {
        // 有些用例会触碰 GameState / DownloadTaskService（内部走 Avalonia UI 派发）：先确保无头 UI 线程已建立，
        // 避免 Dispatcher.UIThread 在 xunit 线程上被抢先绑定。
        HeadlessUi.Run(() => { });
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "drag-wiring-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _previousDataRoot = YamlRead.DataRoot;
        _previousSuppress = LocalSettings.SuppressPersistence;
        _previousSelectedAccount = LocalSettings.Current.SelectedAccountName;
        _previousHadAccount = GameState.HasSelectedAccount;
        _previousGameAccount = _previousHadAccount ? GameState.SelectedAccount : string.Empty;
        _previousSkinRoot = SkinTextureService.RootDirectory;
        YamlRead.DataRoot = _root;
        LocalSettings.SuppressPersistence = true;
        DownloadTaskService.ResetForTests();
    }

    public void Dispose()
    {
        DownloadTaskService.ResetForTests();
        SkinTextureService.RootDirectory = _previousSkinRoot;
        LocalSettings.Current.SelectedAccountName = _previousSelectedAccount;
        LocalSettings.SuppressPersistence = _previousSuppress;
        if (_previousHadAccount) GameState.SetAccount(_previousGameAccount);
        else GameState.ClearAccount();
        YamlRead.DataRoot = _previousDataRoot;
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

    [Fact]
    public async Task Importing_a_plain_folder_copies_the_directory_instead_of_failing()
    {
        string folder = Path.Combine(_root, "incoming", "my-config");
        Directory.CreateDirectory(Path.Combine(folder, "sub"));
        File.WriteAllText(Path.Combine(folder, "settings.txt"), "root");
        File.WriteAllText(Path.Combine(folder, "sub", "nested.txt"), "nested");

        DropImportPlan plan = Assert.Single(DragImportService.Classify([folder]));
        Assert.Equal(DropImportKind.Unknown, plan.Kind);
        Assert.True(plan.IsDirectory);

        string? error = await DragImportService.ImportOneAsync(plan, null, string.Empty);

        Assert.Null(error);
        string gameDirectory = Path.Combine(_root, ".minecraft");
        Assert.Equal("root", File.ReadAllText(Path.Combine(gameDirectory, "my-config", "settings.txt")));
        Assert.Equal("nested", File.ReadAllText(Path.Combine(gameDirectory, "my-config", "sub", "nested.txt")));
    }

    [Fact]
    public async Task Importing_a_skin_without_a_selected_account_does_not_save_under_the_placeholder_name()
    {
        string skinRoot = Path.Combine(_root, "skins");
        SkinTextureService.RootDirectory = skinRoot;
        LocalSettings.Current.SelectedAccountName = string.Empty;
        GameState.ClearAccount();
        Assert.False(GameState.HasSelectedAccount);
        string placeholder = GameState.SelectedAccount;

        string source = Path.Combine(_root, "incoming", "skin.png");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        File.WriteAllBytes(source, [0x89, 0x50, 0x4E, 0x47]);
        var plan = new DropImportPlan(source, DropImportKind.Skin, "皮肤", string.Empty, DropImportScope.Global, false);

        string? error = await DragImportService.ImportOneAsync(plan, null, null);

        Assert.Null(error);
        Assert.True(File.Exists(SkinTextureService.CustomSkinPath("local")), "未选账号时皮肤应保存到 local 兜底位置");
        Assert.False(File.Exists(SkinTextureService.CustomSkinPath(placeholder)),
            "皮肤不能保存到「" + placeholder + "」这个本地化占位名下面");
    }

    [Fact]
    public async Task Malformed_mrpack_fails_without_leaving_an_empty_version_directory()
    {
        string mrpack = Path.Combine(_root, "incoming", "broken-pack.mrpack");
        Directory.CreateDirectory(Path.GetDirectoryName(mrpack)!);
        File.WriteAllText(mrpack, "not a zip archive");

        DropImportPlan plan = Assert.Single(DragImportService.Classify([mrpack]));
        Assert.Equal(DropImportKind.ModrinthModpack, plan.Kind);

        string? error = await DragImportService.ImportOneAsync(plan, null, null);

        Assert.NotNull(error);
        Assert.Contains("broken-pack", error);
        string versionsRoot = Path.Combine(_root, ".minecraft", "versions");
        Assert.True(!Directory.Exists(versionsRoot) || Directory.GetFileSystemEntries(versionsRoot).Length == 0,
            "失败的整合包导入不应留下 versions/broken-pack 空目录");
        Assert.Contains(DownloadTaskService.Snapshots, snapshot =>
            snapshot.Title == "broken-pack" && snapshot.State == DownloadTaskState.Failed);
    }
}
