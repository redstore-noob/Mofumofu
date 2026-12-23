using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using MofuCore.Config;
using Mofumofu.Launcher.Services;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 更新中心的状态流转、已下载包的落盘与恢复、取消下载、错误分类。
/// 这里全部用假实现替换网络与下载，只验证流程本身。
/// 下载流程会经过下载任务服务（内部向 UI 线程投递通知），所以测试体跑在无头 UI 线程上。
/// </summary>
[Collection("AgentSettings")]
public sealed class UpdateCenterTests : IDisposable
{
    private readonly string _root;
    private readonly string _oldDataRoot;
    private readonly bool _oldSuppress;
    private readonly string? _oldSkipped;
    private readonly string _oldChannel;
    private readonly string? _oldLastCheck;

    public UpdateCenterTests()
    {
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "update-center-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _oldDataRoot = YamlRead.DataRoot;
        _oldSuppress = LocalSettings.SuppressPersistence;
        _oldSkipped = LocalSettings.Current.SkippedUpdateTag;
        _oldChannel = LocalSettings.Current.UpdateChannel;
        _oldLastCheck = LocalSettings.Current.LastUpdateCheckAt;

        YamlRead.DataRoot = _root;
        LocalSettings.SuppressPersistence = true;
        LocalSettings.Current.UpdateChannel = "stable";
        LocalSettings.Current.SkippedUpdateTag = null;
        LocalSettings.Current.LastUpdateCheckAt = null;
        UpdateCenter.ResetForTests();
    }

    public void Dispose()
    {
        UpdateCenter.ResetForTests();
        // 更新下载会往全局下载任务服务里塞任务：不清场的话，后面的用例会数到多出来的任务卡片。
        DownloadTaskService.ResetForTests();
        LocalSettings.Current.SkippedUpdateTag = _oldSkipped;
        LocalSettings.Current.UpdateChannel = _oldChannel;
        LocalSettings.Current.LastUpdateCheckAt = _oldLastCheck;
        LocalSettings.SuppressPersistence = _oldSuppress;
        YamlRead.DataRoot = _oldDataRoot;
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>在无头 UI 线程上执行异步测试体并泵送消息，直到任务结束。</summary>
    private static void RunOnUi(Func<Task> work)
    {
        HeadlessUi.Run(() =>
        {
            Task task = work();
            DateTime deadline = DateTime.UtcNow.AddSeconds(20);
            while (!task.IsCompleted)
            {
                if (DateTime.UtcNow > deadline) throw new TimeoutException("更新流程测试超时。");
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(5);
            }

            task.GetAwaiter().GetResult();
            Dispatcher.UIThread.RunJobs();
        });
    }

    private const string Payload = "mofumofu-update-payload";
    private static readonly string PayloadDigest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Payload))).ToLowerInvariant();

    private static GitHubUpdater.ReleaseInfo Release(string tag, string? digest = null, long size = -1)
    {
        Assert.True(UpdateVersion.TryParse(tag, out UpdateVersion version));
        return new(tag, "Release " + tag, "notes",
            "https://github.com/redstore-noob/Mofumofu/releases/download/" + tag + "/Mofumofu-win-x64.exe",
            "Mofumofu-win-x64.exe", size < 0 ? Encoding.UTF8.GetByteCount(Payload) : size)
        {
            AssetDigest = digest ?? "sha256:" + PayloadDigest,
            Version = version,
        };
    }

    private string Packages => Path.Combine(_root, "update");

    private static void UseFakeRelease(GitHubUpdater.ReleaseInfo? release)
    {
        UpdateCenter.LatestProvider = (_, _) => Task.FromResult(release);
    }

    private void UseFakeDownload(Func<GitHubUpdater.ReleaseInfo, IProgress<double>?, CancellationToken, Task<string>>? download = null)
    {
        UpdateCenter.PackageDirectoryOverride = Packages;
        UpdateCenter.DownloadProvider = download ?? ((release, progress, _) =>
        {
            Directory.CreateDirectory(Packages);
            string path = Path.Combine(Packages, release.AssetName!);
            File.WriteAllText(path, Payload);
            progress?.Report(50);
            progress?.Report(100);
            return Task.FromResult(path);
        });
    }

    [Fact]
    public void Available_without_platform_asset_offers_release_page_and_skips_download() => RunOnUi(async () =>
    {
        Assert.True(UpdateVersion.TryParse("v99.0.0", out UpdateVersion version));
        var manual = new GitHubUpdater.ReleaseInfo(
            "v99.0.0", "Release v99.0.0", "notes", null, null, 0)
        {
            Version = version,
            HtmlUrl = "https://github.com/redstore-noob/Mofumofu/releases/tag/v99.0.0",
        };
        UseFakeRelease(manual);
        bool downloadCalled = false;
        UpdateCenter.DownloadProvider = (_, _, _) =>
        {
            downloadCalled = true;
            return Task.FromResult(string.Empty);
        };

        await UpdateCenter.CheckAsync();

        Assert.Equal(UpdateStage.Available, UpdateCenter.Current.Stage);
        UpdateStatusView view = UpdatePresentation.Describe(UpdateCenter.Current, "1.0.0", snapshotBuild: false);
        Assert.True(view.ButtonEnabled);
        Assert.False(view.Warning);
        Assert.Equal(
            Localization.Localization.T("Settings.About.Update.OpenRelease", "打开发布页"),
            view.ActionLabel);

        await UpdateCenter.DownloadAsync();
        Assert.False(downloadCalled);
        Assert.Equal(UpdateStage.Available, UpdateCenter.Current.Stage);
    });

    [Fact]
    public void New_version_goes_available_then_ready_and_survives_restart() => RunOnUi(async () =>
    {
        UseFakeRelease(Release("v9.9.9"));
        UseFakeDownload();

        await UpdateCenter.CheckAsync();

        Assert.Equal(UpdateStage.Available, UpdateCenter.Current.Stage);
        Assert.Equal("9.9.9", UpdateCenter.Current.DisplayTag);

        await UpdateCenter.DownloadAsync();

        Assert.Equal(UpdateStage.Ready, UpdateCenter.Current.Stage);
        Assert.Equal(100, UpdateCenter.Current.Percent);
        Assert.NotNull(UpdateCenter.Current.Package);

        // 已下载的包与记录都落了盘：重启后能直接恢复成「可安装」，不需要重新检查、重新下载。
        Assert.NotNull(UpdatePackageStore.Load(Packages));

        UpdateCenter.SimulateRestartForTests(Packages);
        await UpdateCenter.RestorePackageAsync();

        Assert.Equal(UpdateStage.Ready, UpdateCenter.Current.Stage);
        Assert.Equal("v9.9.9", UpdateCenter.Current.Package!.Tag);
        Assert.True(await UpdatePackageStore.VerifyAsync(UpdateCenter.Current.Package));
    });

    [Fact]
    public void Checking_again_with_the_same_downloaded_version_stays_ready_without_re_downloading() => RunOnUi(async () =>
    {
        UseFakeRelease(Release("v9.9.9"));
        int downloads = 0;
        UseFakeDownload((release, _, _) =>
        {
            downloads++;
            Directory.CreateDirectory(Packages);
            string path = Path.Combine(Packages, release.AssetName!);
            File.WriteAllText(path, Payload);
            return Task.FromResult(path);
        });

        await UpdateCenter.CheckAsync();
        await UpdateCenter.DownloadAsync();
        await UpdateCenter.CheckAsync();

        Assert.Equal(UpdateStage.Ready, UpdateCenter.Current.Stage);
        Assert.Equal(1, downloads);
    });

    [Theory]
    [InlineData("0.0.0")]
    [InlineData("0.0.0-preview.1")]
    public void Same_or_older_version_is_up_to_date(string tag) => RunOnUi(async () =>
    {
        UseFakeRelease(Release(tag));

        await UpdateCenter.CheckAsync();

        Assert.Equal(UpdateStage.UpToDate, UpdateCenter.Current.Stage);
    });

    [Fact]
    public void Empty_channel_reports_no_release() => RunOnUi(async () =>
    {
        UseFakeRelease(null);

        await UpdateCenter.CheckAsync();

        Assert.Equal(UpdateStage.NoRelease, UpdateCenter.Current.Stage);
    });

    [Fact]
    public void Check_failure_keeps_a_classified_reason_instead_of_throwing() => RunOnUi(async () =>
    {
        UpdateCenter.LatestProvider = (_, _) => throw new UpdateException(
            UpdateErrorKind.RateLimited, "更新接口返回 403 Forbidden");

        await UpdateCenter.CheckAsync();

        Assert.Equal(UpdateStage.Failed, UpdateCenter.Current.Stage);
        Assert.Equal(UpdateErrorKind.RateLimited, UpdateErrorText.Classify(UpdateCenter.Current.Error));
        Assert.DoesNotContain("403", UpdateErrorText.Describe(UpdateCenter.Current.Error));
    });

    [Fact]
    public void Cancelling_a_download_returns_to_available_without_marking_failed() => RunOnUi(async () =>
    {
        UseFakeRelease(Release("v9.9.9"));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        UseFakeDownload(async (_, _, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return string.Empty;
        });

        await UpdateCenter.CheckAsync();
        Task download = UpdateCenter.DownloadAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(UpdateStage.Downloading, UpdateCenter.Current.Stage);

        UpdateCenter.CancelDownload();
        await download.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(UpdateStage.Available, UpdateCenter.Current.Stage);
        Assert.Null(UpdateCenter.Current.Error);
        Assert.Null(UpdatePackageStore.Load(Packages));
    });

    [Fact]
    public void Failed_download_records_the_error_and_keeps_no_package_record() => RunOnUi(async () =>
    {
        UseFakeRelease(Release("v9.9.9"));
        UseFakeDownload((_, _, _) => throw new UpdateException(UpdateErrorKind.ChecksumMismatch, "sha mismatch"));

        await UpdateCenter.CheckAsync();
        await UpdateCenter.DownloadAsync();

        Assert.Equal(UpdateStage.Failed, UpdateCenter.Current.Stage);
        Assert.Equal(UpdateErrorKind.ChecksumMismatch, UpdateErrorText.Classify(UpdateCenter.Current.Error));
        Assert.Null(UpdatePackageStore.Load(Packages));
    });

    [Fact]
    public void Restore_discards_a_package_that_was_modified_on_disk() => RunOnUi(async () =>
    {
        string record = UpdatePackageStore.ResolvePath(Packages);
        Directory.CreateDirectory(Packages);
        string file = Path.Combine(Packages, "Mofumofu-win-x64.exe");
        File.WriteAllText(file, "tampered");
        UpdatePackageStore.Save(new UpdatePackage("v9.9.9", file, "sha256:" + PayloadDigest, "Mofumofu-win-x64.exe", Payload.Length), Packages);

        UpdateCenter.SimulateRestartForTests(Packages);
        await UpdateCenter.RestorePackageAsync();

        Assert.Equal(UpdateStage.Idle, UpdateCenter.Current.Stage);
        Assert.False(File.Exists(file));
        Assert.False(File.Exists(record));
    });

    [Fact]
    public void Restore_ignores_a_package_that_is_no_longer_newer() => RunOnUi(async () =>
    {
        Directory.CreateDirectory(Packages);
        string file = Path.Combine(Packages, "Mofumofu-win-x64.exe");
        File.WriteAllText(file, Payload);
        UpdatePackageStore.Save(new UpdatePackage("v0.0.0", file, "sha256:" + PayloadDigest, "Mofumofu-win-x64.exe", Payload.Length), Packages);

        UpdateCenter.SimulateRestartForTests(Packages);
        await UpdateCenter.RestorePackageAsync();

        Assert.Equal(UpdateStage.Idle, UpdateCenter.Current.Stage);
        Assert.False(File.Exists(file));
    });

    [Fact]
    public void Skipped_version_is_remembered_by_exact_tag() => RunOnUi(() =>
    {
        UpdateCenter.Skip("v9.9.9");

        Assert.True(UpdateCenter.IsSkipped("v9.9.9"));
        Assert.True(UpdateCenter.IsSkipped(" V9.9.9 "));
        Assert.False(UpdateCenter.IsSkipped("v9.9.10"));
        Assert.False(UpdateCenter.IsSkipped(null));
        return Task.CompletedTask;
    });

    [Fact]
    public void Package_store_round_trips_and_clear_removes_file_and_record() => RunOnUi(() =>
    {
        Directory.CreateDirectory(Packages);
        string file = Path.Combine(Packages, "pkg.exe");
        File.WriteAllText(file, Payload);
        var package = new UpdatePackage("v1.2.3", file, "sha256:" + PayloadDigest, "pkg.exe", Payload.Length);

        UpdatePackageStore.Save(package, Packages);
        UpdatePackage loaded = UpdatePackageStore.Load(Packages)!;
        Assert.Equal(package.Tag, loaded.Tag);
        Assert.Equal(package.Digest, loaded.Digest);
        Assert.Equal(package.Path, loaded.Path);

        UpdatePackageStore.Clear(Packages);
        Assert.Null(UpdatePackageStore.Load(Packages));
        Assert.False(File.Exists(file));
        Assert.False(File.Exists(UpdatePackageStore.ResolvePath(Packages)));
        return Task.CompletedTask;
    });
}

/// <summary>「关于」页更新行：每种状态对应什么按钮文字、是否可点、是否警示。</summary>
public sealed class UpdatePresentationStateTests : IDisposable
{
    private readonly bool _oldSuppress;
    private readonly string? _oldLastCheck;

    public UpdatePresentationStateTests()
    {
        _oldSuppress = LocalSettings.SuppressPersistence;
        _oldLastCheck = LocalSettings.Current.LastUpdateCheckAt;
        LocalSettings.SuppressPersistence = true;
        LocalSettings.Current.LastUpdateCheckAt = null;
    }

    public void Dispose()
    {
        LocalSettings.Current.LastUpdateCheckAt = _oldLastCheck;
        LocalSettings.SuppressPersistence = _oldSuppress;
    }

    private const string Current = "0.3.1";

    private static UpdateSnapshot Snapshot(UpdateStage stage, string? tag = null, double percent = 0, Exception? error = null)
    {
        GitHubUpdater.ReleaseInfo? release = null;
        if (tag is not null)
        {
            Assert.True(UpdateVersion.TryParse(tag, out UpdateVersion version));
            release = new GitHubUpdater.ReleaseInfo(
                tag, tag, string.Empty,
                "https://github.com/redstore-noob/Mofumofu/releases/download/" + tag + "/Mofumofu-win-x64.exe",
                "Mofumofu-win-x64.exe", 0) { Version = version };
        }

        return new UpdateSnapshot(stage, release, percent, null, error);
    }

    [Fact]
    public void Snapshot_build_disables_the_button_and_warns()
    {
        UpdateStatusView view = UpdatePresentation.Describe(Snapshot(UpdateStage.Idle), Current, snapshotBuild: true);

        Assert.False(view.ButtonEnabled);
        Assert.True(view.Warning);
        Assert.Contains("自编译", view.Hint);
    }

    [Fact]
    public void Idle_shows_the_current_version_without_claiming_it_is_up_to_date()
    {
        UpdateStatusView view = UpdatePresentation.Describe(Snapshot(UpdateStage.Idle), Current, snapshotBuild: false);

        Assert.Contains(Current, view.Hint);
        Assert.DoesNotContain("已是最新", view.Hint);
        Assert.True(view.ButtonEnabled);
        Assert.False(view.Warning);
        Assert.Equal("检查更新", view.ActionLabel);
    }

    [Fact]
    public void Idle_mentions_the_last_check_time_when_available()
    {
        LocalSettings.Current.LastUpdateCheckAt = new DateTimeOffset(2026, 12, 19, 8, 30, 0, TimeSpan.Zero).ToString("O");

        UpdateStatusView view = UpdatePresentation.Describe(Snapshot(UpdateStage.Idle), Current, snapshotBuild: false);

        Assert.Contains("12-19", view.Hint);
        Assert.Contains("上次检查", view.Hint);
    }

    [Fact]
    public void Up_to_date_and_no_release_states_keep_the_check_button()
    {
        UpdateStatusView latest = UpdatePresentation.Describe(Snapshot(UpdateStage.UpToDate, "v0.3.1"), Current, snapshotBuild: false);
        UpdateStatusView empty = UpdatePresentation.Describe(Snapshot(UpdateStage.NoRelease), Current, snapshotBuild: false);

        Assert.Contains("已是最新", latest.Hint);
        Assert.Equal("检查更新", latest.ActionLabel);
        Assert.True(latest.ButtonEnabled);
        Assert.False(latest.Warning);

        Assert.Equal("检查更新", empty.ActionLabel);
        Assert.True(empty.Warning);
    }

    [Fact]
    public void Checking_disables_the_button()
    {
        UpdateStatusView view = UpdatePresentation.Describe(Snapshot(UpdateStage.Checking), Current, snapshotBuild: false);

        Assert.False(view.ButtonEnabled);
        Assert.Contains("正在检查", view.Hint);
    }

    [Fact]
    public void Available_offers_update_now_and_shows_the_clean_version()
    {
        UpdateStatusView view = UpdatePresentation.Describe(Snapshot(UpdateStage.Available, "v0.4.0"), Current, snapshotBuild: false);

        Assert.Equal("立即更新", view.ActionLabel);
        Assert.True(view.ButtonEnabled);
        Assert.Contains("0.4.0", view.Hint);
        Assert.DoesNotContain("v0.4.0", view.Hint);
    }

    [Fact]
    public void Available_without_platform_asset_offers_manual_release_page()
    {
        var release = new GitHubUpdater.ReleaseInfo("v0.4.0", "v0.4.0", string.Empty, null, null, 0);
        var snapshot = new UpdateSnapshot(UpdateStage.Available, release, 0, null, null);

        UpdateStatusView view = UpdatePresentation.Describe(snapshot, Current, snapshotBuild: false);

        Assert.Equal(
            Localization.Localization.T("Settings.About.Update.OpenRelease", "打开发布页"),
            view.ActionLabel);
        Assert.DoesNotContain("立即更新", view.Hint);
        Assert.True(view.ButtonEnabled);
        Assert.False(view.Warning);
    }

    [Fact]
    public void Downloading_offers_cancel_and_shows_percent()
    {
        UpdateStatusView view = UpdatePresentation.Describe(Snapshot(UpdateStage.Downloading, "v0.4.0", 42.6), Current, snapshotBuild: false);

        Assert.Equal("取消下载", view.ActionLabel);
        Assert.True(view.ButtonEnabled);
        Assert.Contains("0.4.0", view.Hint);
        Assert.Contains("43%", view.Hint);
    }

    [Fact]
    public void Ready_offers_restart_and_install()
    {
        UpdateStatusView view = UpdatePresentation.Describe(Snapshot(UpdateStage.Ready, "v0.4.0"), Current, snapshotBuild: false);

        Assert.Equal("重启并安装", view.ActionLabel);
        Assert.True(view.ButtonEnabled);
        Assert.Contains("0.4.0", view.Hint);
        Assert.False(view.Warning);
    }

    [Fact]
    public void Failed_shows_a_readable_reason_and_retry_when_a_release_is_known()
    {
        var error = new UpdateException(UpdateErrorKind.Network, "Response status code does not indicate success: 403");
        UpdateStatusView withRelease = UpdatePresentation.Describe(Snapshot(UpdateStage.Failed, "v0.4.0", error: error), Current, snapshotBuild: false);
        UpdateStatusView withoutRelease = UpdatePresentation.Describe(Snapshot(UpdateStage.Failed, error: error), Current, snapshotBuild: false);

        Assert.True(withRelease.Warning);
        Assert.True(withRelease.ButtonEnabled);
        Assert.Equal("重试", withRelease.ActionLabel);
        Assert.DoesNotContain("403", withRelease.Hint);
        Assert.DoesNotContain("Response status code", withRelease.Hint);

        Assert.Equal("检查更新", withoutRelease.ActionLabel);
        Assert.True(withoutRelease.Warning);
    }
}

/// <summary>更新说明的 Markdown → 纯文本与错误分类。</summary>
public sealed class UpdatePresentationTests
{
    [Fact]
    public void Markdown_notes_are_flattened_to_readable_text()
    {
        string markdown = string.Join("\n",
            "## 新功能",
            "",
            "- **实例更新**：支持 [换版本](https://example.com)",
            "- 修复 ~~旧~~ 问题",
            "<!-- 注释 -->",
            "```",
            "code line",
            "```",
            "### 结尾");

        string text = UpdateNotes.ToPlainText(markdown);

        Assert.DoesNotContain("##", text);
        Assert.DoesNotContain("**", text);
        Assert.DoesNotContain("](", text);
        Assert.DoesNotContain("<!--", text);
        Assert.DoesNotContain("```", text);
        Assert.Contains("新功能", text);
        Assert.Contains("· 实例更新：支持 换版本", text);
        Assert.Contains("code line", text);
        Assert.DoesNotContain("\n\n\n", text);
    }

    [Fact]
    public void Empty_notes_become_an_empty_string()
    {
        Assert.Equal(string.Empty, UpdateNotes.ToPlainText(null));
        Assert.Equal(string.Empty, UpdateNotes.ToPlainText("   \n  "));
    }

    [Fact]
    public void Long_notes_are_truncated_on_a_line_boundary()
    {
        string markdown = string.Join("\n", Enumerable.Range(0, 60).Select(i => "- 第 " + i + " 条更新说明，用来撑长文本"));
        string text = UpdateNotes.ToPlainText(markdown, maxChars: 120);

        Assert.True(text.Length <= 121);
        Assert.EndsWith("…", text);
        Assert.DoesNotContain("\n…", text);
    }

    [Fact]
    public void Short_notes_are_not_truncated()
    {
        Assert.Equal("只有一条更新", UpdateNotes.ToPlainText("只有一条更新", maxChars: 120));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, UpdateErrorKind.RateLimited)]
    [InlineData(HttpStatusCode.TooManyRequests, UpdateErrorKind.RateLimited)]
    [InlineData(HttpStatusCode.InternalServerError, UpdateErrorKind.ServerError)]
    [InlineData(HttpStatusCode.BadGateway, UpdateErrorKind.ServerError)]
    [InlineData(HttpStatusCode.NotFound, UpdateErrorKind.Network)]
    [InlineData(null, UpdateErrorKind.Network)]
    public void Http_failures_are_classified_by_status_code(HttpStatusCode? status, UpdateErrorKind expected)
    {
        Assert.Equal(expected, UpdateErrorText.FromStatus(status));
        Assert.Equal(expected, UpdateErrorText.Classify(new HttpRequestException("resp", null, status)));
    }

    [Fact]
    public void Timeout_is_a_network_error_while_user_cancel_is_cancelled()
    {
        Assert.Equal(UpdateErrorKind.Network, UpdateErrorText.Classify(new TaskCanceledException("timeout")));
        Assert.Equal(UpdateErrorKind.Cancelled, UpdateErrorText.Classify(new OperationCanceledException()));
    }

    [Fact]
    public void Classified_errors_describe_themselves_without_leaking_raw_exception_text()
    {
        var error = new UpdateException(UpdateErrorKind.ChecksumMismatch, "SHA256 mismatch raw detail");
        var network = new UpdateException(UpdateErrorKind.Network, "raw");

        string description = UpdateErrorText.Describe(error);

        Assert.NotEmpty(description);
        Assert.DoesNotContain("SHA256 mismatch raw detail", description);
        Assert.NotEqual(UpdateErrorText.Describe(network), description);
    }
}
