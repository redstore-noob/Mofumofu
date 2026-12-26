using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Services;

public enum UpdateStage
{
    /// <summary>还没检查过。</summary>
    Idle,

    Checking,

    /// <summary>当前已是最新版本。</summary>
    UpToDate,

    /// <summary>当前通道里一个可用版本都没有。</summary>
    NoRelease,

    /// <summary>有新版本，等用户决定要不要更。</summary>
    Available,

    Downloading,

    /// <summary>更新包已经下载并校验好，随时可以安装。</summary>
    Ready,

    Failed,
}

public sealed record UpdateSnapshot(
    UpdateStage Stage,
    GitHubUpdater.ReleaseInfo? Release,
    double Percent,
    UpdatePackage? Package,
    Exception? Error)
{
    public static readonly UpdateSnapshot Idle = new(UpdateStage.Idle, null, 0, null, null);

    /// <summary>这个状态对应的版本号：优先用 release，其次用已下载包的记录。</summary>
    public string? Tag => Release?.Tag ?? Package?.Tag;

    public string DisplayTag => (Tag ?? string.Empty).TrimStart('v', 'V');
}

/// <summary>「关于」页更新行要显示的样子：提示文字、按钮文字、按钮是否可点、是否用警示色。</summary>
public sealed record UpdateStatusView(string Hint, string ActionLabel, bool ButtonEnabled, bool Warning);

/// <summary>把更新状态翻译成界面文案。抽成纯函数，设置页只负责把结果贴到控件上。</summary>
public static class UpdatePresentation
{
    public static UpdateStatusView Describe(UpdateSnapshot snapshot, string currentVersion, bool snapshotBuild)
    {
        if (snapshotBuild)
        {
            return new UpdateStatusView(
                L.T("Settings.About.AutoCheckHint", "自编译版不适用喵！"),
                L.T("Settings.About.Update", "检查更新"),
                false,
                true);
        }

        string tag = snapshot.DisplayTag;
        switch (snapshot.Stage)
        {
            case UpdateStage.Checking:
                return new UpdateStatusView(
                    L.T("Settings.About.Checking", "正在检查更新…"),
                    L.T("Settings.About.CheckingShort", "检查中…"),
                    false,
                    false);
            case UpdateStage.UpToDate:
                return new UpdateStatusView(
                    L.T("Settings.About.UpdateLatest", "当前已是最新版本 {0}", currentVersion),
                    L.T("Settings.About.Update", "检查更新"),
                    true,
                    false);
            case UpdateStage.NoRelease:
                return new UpdateStatusView(
                    L.T("Settings.About.UpdateChannelEmpty", "当前通道没有可用的版本。"),
                    L.T("Settings.About.Update", "检查更新"),
                    true,
                    true);
            case UpdateStage.Available:
                // 没有匹配当前平台的自更新包（如 macOS / Linux）：只引导去发布页手动下载。
                if (snapshot.Release?.AssetUrl is null)
                {
                    return new UpdateStatusView(
                        L.T("Settings.About.UpdateAvailableManualHint", "发现新版本 {0}，当前平台请到发布页下载对应安装包。", tag),
                        L.T("Settings.About.Update.OpenRelease", "打开发布页"),
                        true,
                        false);
                }

                return new UpdateStatusView(
                    L.T("Settings.About.UpdateAvailableHint", "发现新版本 {0}，点「立即更新」即可下载安装。", tag),
                    L.T("Settings.About.Update.DownloadNow", "立即更新"),
                    true,
                    false);
            case UpdateStage.Downloading:
                return new UpdateStatusView(
                    L.T("Settings.About.UpdateDownloadingHint", "正在下载 {0}：{1:0}%（可随时取消）", tag, snapshot.Percent),
                    L.T("Settings.About.Update.CancelDownload", "取消下载"),
                    true,
                    false);
            case UpdateStage.Ready:
                return new UpdateStatusView(
                    L.T("Settings.About.UpdateReadyHint2", "新版本 {0} 已下载，点「重启并安装」完成更新。", tag),
                    L.T("Settings.About.Update.InstallShort", "重启并安装"),
                    true,
                    false);
            case UpdateStage.Failed:
                return new UpdateStatusView(
                    UpdateErrorText.Describe(snapshot.Error),
                    snapshot.Release is null
                        ? L.T("Settings.About.Update", "检查更新")
                        : L.T("Settings.About.Update.Retry", "重试"),
                    true,
                    true);
            default:
                return new UpdateStatusView(IdleHint(currentVersion), L.T("Settings.About.Update", "检查更新"), true, false);
        }
    }

    private static string IdleHint(string currentVersion)
    {
        if (DateTimeOffset.TryParse(LocalSettings.Current.LastUpdateCheckAt, out DateTimeOffset last))
        {
            return L.T("Settings.About.UpdateIdleWithTime", "当前版本 {0} · 上次检查 {1:MM-dd HH:mm}",
                currentVersion, last.ToLocalTime());
        }

        return L.T("Settings.About.UpdateHintIdle", "当前版本 {0}，点「检查更新」看看有没有新版。", currentVersion);
    }
}

/// <summary>
/// 更新流程的唯一状态源。检查、下载、安装都从这里走，界面只负责把状态画出来。
/// 之前「检查 → 弹窗 → 下载 → 再弹窗确认」散在设置页里，自动检查又只会弹一句 Toast，
/// 用户要自己再走一遍设置页；下载完点取消，包就白下了。这里把流程改成可以随时接续：
/// 下载好的包会落盘，重启后仍然能直接安装。
/// </summary>
public static class UpdateCenter
{
    private static readonly object Gate = new();
    private static CancellationTokenSource? _downloadCts;

    public static event Action<UpdateSnapshot>? Changed;

    public static UpdateSnapshot Current { get; private set; } = UpdateSnapshot.Idle;

    // 测试接缝：默认走真实网络与真实下载，单元测试里换成假实现。
    internal static Func<UpdateChannel, CancellationToken, Task<GitHubUpdater.ReleaseInfo?>>? LatestProvider;
    internal static Func<GitHubUpdater.ReleaseInfo, IProgress<double>?, CancellationToken, Task<string>>? DownloadProvider;
    internal static string? PackageDirectoryOverride;

    public static bool IsSnapshotBuild
    {
        get
        {
            string? informational = typeof(UpdateCenter).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            return string.IsNullOrWhiteSpace(informational) ||
                   informational.Contains("Snapshot", StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>检查当前通道里有没有更新的版本。失败不抛异常，失败原因写进状态里。</summary>
    public static async Task CheckAsync(CancellationToken cancellationToken = default)
    {
        var settings = LocalSettings.Current;
        UpdateChannel channel = UpdateChannels.Parse(settings.UpdateChannel);
        UpdateSnapshot checking;
        lock (Gate)
        {
            // 下载中 / 已下载好时不能把状态改成「检查中」，否则会把正在进行的下载状态覆盖掉。
            if (Current.Stage is UpdateStage.Checking or UpdateStage.Downloading) return;
            checking = Current with { Stage = UpdateStage.Checking, Error = null, Percent = 0 };
            Current = checking;
        }

        Changed?.Invoke(checking);

        try
        {
            var provider = LatestProvider ?? GitHubUpdater.GetLatestAsync;
            GitHubUpdater.ReleaseInfo? release = await provider(channel, cancellationToken).ConfigureAwait(true);

            settings.LastUpdateCheckAt = DateTimeOffset.UtcNow.ToString("O");
            LocalSettings.Save();

            if (release is null)
            {
                PublishCheckResult(current => current with { Stage = UpdateStage.NoRelease, Release = null, Package = null, Error = null });
                return;
            }

            if (!GitHubUpdater.IsNewer(release.Version))
            {
                PublishCheckResult(current => current with { Stage = UpdateStage.UpToDate, Release = release, Package = null, Error = null });
                return;
            }

            PublishCheckResult(current =>
            {
                // 已经下好同一个版本的包：直接进入「可安装」，不重复下载。
                if (current.Package is { } package &&
                    string.Equals(package.Tag, release.Tag, StringComparison.OrdinalIgnoreCase) &&
                    File.Exists(package.Path))
                {
                    return current with { Stage = UpdateStage.Ready, Release = release, Percent = 100, Error = null };
                }

                return current with { Stage = UpdateStage.Available, Release = release, Package = null, Error = null };
            });
        }
        catch (OperationCanceledException)
        {
            PublishCheckResult(current => current with { Stage = UpdateStage.Idle, Error = null });
        }
        catch (Exception error)
        {
            // 例外可能发生在下载已开始之后：只有状态仍是「检查中」时才把失败写回，不覆盖下载中 / 可安装。
            PublishCheckResult(current => current with { Stage = UpdateStage.Failed, Error = error });
        }
    }

    /// <summary>检查结果只在状态仍是「检查中」时发布：等待期间用户可能已开始下载 / 取消检查 / 重置状态。</summary>
    private static void PublishCheckResult(Func<UpdateSnapshot, UpdateSnapshot> update)
    {
        UpdateSnapshot? snapshot = null;
        lock (Gate)
        {
            if (Current.Stage != UpdateStage.Checking) return;
            snapshot = update(Current);
            Current = snapshot;
        }

        Changed?.Invoke(snapshot);
    }

    /// <summary>下载当前可用版本的更新包；下载完成并校验通过后进入「可安装」。</summary>
    public static async Task DownloadAsync(CancellationToken cancellationToken = default)
    {
        GitHubUpdater.ReleaseInfo? release = Current.Release;
        if (release is null || release.AssetUrl is null || Current.Stage == UpdateStage.Downloading) return;

        // 旧包和旧记录一起清掉：新版本到手后，旧包已经没有用处。
        UpdatePackageStore.Clear(PackageDirectoryOverride);

        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (Gate) _downloadCts = cts;

        DownloadTaskHandle task = DownloadTaskService.Start(
            L.T("Settings.About.Update.TaskTitle", "下载启动器更新 {0}", release.Tag.TrimStart('v', 'V')),
            release.AssetName ?? "update.bin",
            canPause: false);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, task.Token);
        var progress = new Progress<double>(percent =>
        {
            task.Report(percent, L.T("Settings.About.Update.Downloading", "下载中 {0:0}%", percent));
            if (Current.Stage == UpdateStage.Downloading) Publish(Current with { Percent = percent });
        });

        Publish(Current with { Stage = UpdateStage.Downloading, Percent = 0, Error = null, Package = null });

        try
        {
            var provider = DownloadProvider ?? GitHubUpdater.DownloadAsync;
            string path = await provider(release, progress, linked.Token).ConfigureAwait(true);

            var package = new UpdatePackage(
                release.Tag,
                path,
                release.AssetDigest ?? string.Empty,
                release.AssetName ?? Path.GetFileName(path),
                release.AssetSize);

            UpdatePackageStore.Save(package, PackageDirectoryOverride);
            task.Complete(L.T("Settings.About.Update.Downloaded", "更新包已下载"));
            Publish(Current with { Stage = UpdateStage.Ready, Percent = 100, Package = package, Error = null });
        }
        catch (OperationCanceledException)
        {
            // 取消不是失败：回到「有新版本」，用户可以随时重新下载。
            task.MarkCancelled();
            Publish(Current with { Stage = UpdateStage.Available, Percent = 0, Error = null, Package = null });
        }
        catch (Exception error)
        {
            task.Fail(UpdateErrorText.Describe(error));
            Publish(Current with { Stage = UpdateStage.Failed, Error = error, Percent = 0 });
        }
        finally
        {
            lock (Gate) _downloadCts = null;
            cts.Dispose();
        }
    }

    public static void CancelDownload()
    {
        CancellationTokenSource? cts;
        lock (Gate) cts = _downloadCts;

        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 下载已经结束，忽略。
        }
    }

    /// <summary>安装前再校验一次包，校验通过才真正动手；成功时进程会退出。</summary>
    public static async Task InstallAsync(CancellationToken cancellationToken = default)
    {
        UpdatePackage? package = Current.Package;
        if (package is null) return;

        if (!await UpdatePackageStore.VerifyAsync(package, cancellationToken).ConfigureAwait(true))
        {
            UpdatePackageStore.Clear(PackageDirectoryOverride);
            var error = new UpdateException(UpdateErrorKind.ChecksumMismatch, "更新包校验失败，已删除损坏文件。");
            Publish(Current with { Stage = UpdateStage.Failed, Error = error, Package = null, Percent = 0 });
            throw error;
        }

        try
        {
            GitHubUpdater.Apply(package.Path);
        }
        catch (Exception error)
        {
            Publish(Current with { Stage = UpdateStage.Failed, Error = error });
            throw;
        }
    }

    /// <summary>启动时把上次下载好的包捡回来：包还在、校验通过、版本仍然更新，就直接进入「可安装」。</summary>
    public static async Task RestorePackageAsync(CancellationToken cancellationToken = default)
    {
        UpdatePackage? package = UpdatePackageStore.Load(PackageDirectoryOverride);
        if (package is null) return;

        bool usable = UpdateVersion.TryParse(package.Tag, out UpdateVersion version) &&
                      GitHubUpdater.IsNewer(version);
        if (usable) usable = await UpdatePackageStore.VerifyAsync(package, cancellationToken).ConfigureAwait(true);

        if (!usable)
        {
            UpdatePackageStore.Clear(PackageDirectoryOverride);
            return;
        }

        if (Current.Stage is UpdateStage.Idle or UpdateStage.UpToDate or UpdateStage.NoRelease)
        {
            Publish(Current with { Stage = UpdateStage.Ready, Percent = 100, Package = package, Error = null });
        }
    }

    /// <summary>切换更新通道或来源后，上一次的检查结果作废；下载中或已下好包时保留现状。</summary>
    public static void ResetResult()
    {
        if (Current.Stage is UpdateStage.Downloading or UpdateStage.Ready) return;
        Publish(UpdateSnapshot.Idle);
    }

    /// <summary>跳过某个版本：自动检查不再为它弹窗，手动检查仍然能看到。</summary>
    public static void Skip(string tag)
    {
        LocalSettings.Current.SkippedUpdateTag = tag;
        LocalSettings.Save();
    }

    public static bool IsSkipped(string? tag) =>
        !string.IsNullOrWhiteSpace(tag) &&
        string.Equals(LocalSettings.Current.SkippedUpdateTag?.Trim(), tag.Trim(), StringComparison.OrdinalIgnoreCase);

    private static void Publish(UpdateSnapshot snapshot)
    {
        Current = snapshot;
        Changed?.Invoke(snapshot);
    }

    /// <summary>测试用：模拟「重启启动器」——内存状态清空，更新包目录保持不变。</summary>
    internal static void SimulateRestartForTests(string packageDirectory)
    {
        lock (Gate) _downloadCts = null;
        PackageDirectoryOverride = packageDirectory;
        Current = UpdateSnapshot.Idle;
    }

    internal static void ResetForTests()
    {
        lock (Gate) _downloadCts = null;
        LatestProvider = null;
        DownloadProvider = null;
        PackageDirectoryOverride = null;
        Current = UpdateSnapshot.Idle;
    }
}
