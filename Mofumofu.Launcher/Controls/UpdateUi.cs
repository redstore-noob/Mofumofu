using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Mofumofu.Launcher.Services;
using NekoUI.Services;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Controls;

/// <summary>
/// 更新流程的弹窗：发现新版本、下载进度、准备安装。自动检查与设置页手动检查共用同一套，
/// 保证两条入口看到的文案、按钮和结果完全一致。
/// </summary>
public static class UpdateUi
{
    /// <summary>发现新版本时的选择弹窗。手动检查时允许「跳过此版本」，自动检查时也允许。</summary>
    public static void Prompt(GitHubUpdater.ReleaseInfo release)
    {
        string tag = release.Tag.TrimStart('v', 'V');
        var content = MofuDialog.Stack(width: 440);

        content.Children.Add(new TextBlock
        {
            Text = L.T("Settings.About.Update.CurrentLine", "当前版本 {0} → 新版本 {1}",
                GitHubUpdater.CurrentVersion().ToString(), tag),
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
        });

        if (!string.IsNullOrWhiteSpace(release.Name) &&
            !string.Equals(release.Name.Trim(), release.Tag.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            content.Children.Add(new TextBlock
            {
                Text = release.Name.Trim(),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeTokens.Brush("NekoMutedBrush"),
            });
        }

        string notes = UpdateNotes.ToPlainText(release.Notes);
        if (notes.Length == 0)
        {
            notes = L.T("Settings.About.Update.NotesEmpty", "该版本没有附更新说明。");
        }

        content.Children.Add(new ScrollViewer
        {
            MaxHeight = 240,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new TextBlock
            {
                Text = notes,
                FontSize = 12.5,
                LineHeight = 20,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeTokens.Brush("NekoTextBrush"),
            },
        });

        var later = MofuDialog.Secondary(L.T("Settings.About.Update.Later", "稍后"), () =>
            MofuDialog.Close(content), DialogIcon.Clock);

        var skip = MofuDialog.Secondary(L.T("Settings.About.Update.SkipVersion", "跳过此版本"), () =>
        {
            UpdateCenter.Skip(release.Tag);
            MofuDialog.Close(content);
            Shell.Toast(L.T("Settings.About.Update.Skipped", "已跳过 {0}，之后手动检查仍会提示。", tag));
        }, DialogIcon.ArrowRight);

        string primaryText = release.AssetUrl is null
            ? L.T("Settings.About.Update.OpenRelease", "打开发布页")
            : L.T("Settings.About.Update.DownloadNow", "立即更新");

        var primary = MofuDialog.Primary(primaryText, () =>
        {
            MofuDialog.Close(content);
            if (release.AssetUrl is null)
            {
                string page = string.IsNullOrWhiteSpace(release.HtmlUrl)
                    ? $"https://github.com/{GitHubUpdater.Repo}/releases"
                    : release.HtmlUrl;
                if (!OpenLinkBrowser.TryOpen(page, out string error))
                {
                    Shell.Toast(L.T("Settings.About.HomeOpenFailed", "打开项目主页失败：{0}", error));
                }

                return;
            }

            // 旧弹窗的关闭动画约 160ms 后才真正收尾；等它收尾再开新弹窗，
            // 否则上一次的收尾计时器会把刚打开的新弹窗一起关掉。
            DispatcherTimer.RunOnce(() => _ = ShowDownloadAsync(), TimeSpan.FromMilliseconds(220));
        }, release.AssetUrl is null ? DialogIcon.ArrowRight : DialogIcon.Download);

        content.Children.Add(MofuDialog.Footer(later, skip, primary));
        Shell.Dialog(content, L.T("Settings.About.UpdateFound", "发现新版本 {0}", tag));
    }

    /// <summary>
    /// 下载进度弹窗：下载中可以关掉弹窗让它后台继续，也可以直接取消；下好后就地变成「准备安装」。
    /// 已经处于「可安装」时打开会直接显示安装确认，用于启动时捡回上次下好的包。
    /// </summary>
    public static async Task ShowDownloadAsync()
    {
        bool background = false;
        bool showing = true;
        var content = MofuDialog.Stack(width: 420, spacing: 12);
        var headline = new TextBlock
        {
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
        };
        var status = new TextBlock
        {
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
        };
        var bar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Height = 6,
            CornerRadius = UiShapes.Progress,
            Background = ThemeTokens.Brush("NekoFieldSoftBrush"),
            Foreground = ThemeTokens.Brush("NekoAccentBrush"),
        };
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 6, 0, 0),
        };
        content.Children.Add(headline);
        content.Children.Add(bar);
        content.Children.Add(status);
        content.Children.Add(actions);

        void Render(UpdateSnapshot snapshot)
        {
            string tag = snapshot.DisplayTag;
            actions.Children.Clear();
            bar.IsVisible = snapshot.Stage == UpdateStage.Downloading;

            switch (snapshot.Stage)
            {
                case UpdateStage.Downloading:
                    headline.Text = L.T("Settings.About.Update.DownloadingTitle", "正在下载新版本 {0}", tag);
                    bar.Value = snapshot.Percent;
                    status.Text = L.T("Settings.About.Update.DownloadingHint",
                        "已下载 {0:0}% · 可以关掉这个窗口让它后台继续，下载页里也能看到进度。", snapshot.Percent);
                    actions.Children.Add(MofuDialog.Secondary(L.T("Settings.About.Update.DownloadInBackground", "后台下载"), () =>
                    {
                        background = true;
                        showing = false;
                        MofuDialog.Close(content);
                    }, DialogIcon.Download));
                    actions.Children.Add(MofuDialog.Secondary(L.T("Settings.About.Update.CancelDownload", "取消下载"), () =>
                        UpdateCenter.CancelDownload()));
                    break;

                case UpdateStage.Ready:
                    headline.Text = L.T("Settings.About.Update.ReadyTitle", "新版本 {0} 已准备好安装", tag);
                    status.Text = L.T("Settings.About.Update.ReadyHint",
                        "更新包已下载并通过校验。重启启动器即可完成安装，选择「稍后」下次打开仍可直接安装。");
                    actions.Children.Add(MofuDialog.Secondary(L.T("Settings.About.Update.Later", "稍后"), () =>
                        MofuDialog.Close(content), DialogIcon.Clock));
                    actions.Children.Add(MofuDialog.Primary(L.T("Settings.About.Update.InstallNow", "重启并安装"), () =>
                    {
                        MofuDialog.Close(content);
                        _ = InstallAsync();
                    }, DialogIcon.Refresh));
                    break;

                case UpdateStage.Failed:
                    headline.Text = L.T("Settings.About.Update.FailedTitle", "更新没有完成");
                    bar.Value = 0;
                    status.Text = UpdateErrorText.Describe(snapshot.Error);
                    actions.Children.Add(MofuDialog.Secondary(L.T("Common.Close", "关闭"), () =>
                        MofuDialog.Close(content)));
                    if (snapshot.Release is not null)
                    {
                        actions.Children.Add(MofuDialog.Primary(L.T("Settings.About.Update.Retry", "重试"), () =>
                            _ = UpdateCenter.DownloadAsync(), DialogIcon.Refresh));
                    }
                    break;

                default:
                    // 取消下载后回到「有新版本」：关闭进度弹窗，不打扰用户。
                    showing = false;
                    MofuDialog.Close(content);
                    break;
            }
        }

        void OnChanged(UpdateSnapshot snapshot)
        {
            if (!showing) return;
            if (Dispatcher.UIThread.CheckAccess()) Render(snapshot);
            else Dispatcher.UIThread.Post(() =>
            {
                if (showing) Render(snapshot);
            });
        }

        UpdateCenter.Changed += OnChanged;
        try
        {
            Shell.Dialog(content, L.T("Settings.About.Update.InstallTitle", "更新启动器"));

            if (UpdateCenter.Current.Stage == UpdateStage.Available)
            {
                // DownloadAsync 会在第一次真正等待之前同步进入 Downloading 并发布状态；
                // 先启动再渲染，避免以 Available 渲染时走进「已回到可更新」分支把弹窗关掉。
                Task download = UpdateCenter.DownloadAsync();
                Render(UpdateCenter.Current);
                await download.ConfigureAwait(true);

                if (background && UpdateCenter.Current.Stage == UpdateStage.Ready)
                {
                    Shell.Toast(L.T("Settings.About.Update.ReadyTitle", "新版本 {0} 已准备好安装", UpdateCenter.Current.DisplayTag));
                }
            }
            else
            {
                Render(UpdateCenter.Current);
            }
        }
        finally
        {
            UpdateCenter.Changed -= OnChanged;
        }
    }

    /// <summary>二次确认后安装；校验失败或启动安装器失败都会以 Toast 告知，并保留当前版本。</summary>
    public static async Task InstallAsync()
    {
        UpdateSnapshot snapshot = UpdateCenter.Current;
        if (snapshot.Package is null) return;

        try
        {
            Shell.Toast(L.T("Settings.About.Update.Installing", "正在校验更新包并重启安装…"));
            await UpdateCenter.InstallAsync().ConfigureAwait(true);
        }
        catch (Exception error)
        {
            Shell.Toast(UpdateErrorText.Describe(error));
        }
    }
}
