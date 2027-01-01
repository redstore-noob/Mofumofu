using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Services;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher;

public partial class MainWindow
{
    private LauncherAnnouncement? _pendingAnnouncement;

    private async Task CheckAnnouncementAsync()
    {
        if (_navigationClosed) return;
        var announcement = await AnnouncementService.FetchAsync();
        if (_navigationClosed) return;

        _pendingAnnouncement = announcement;
        TryShowAnnouncement();
    }

    private void TryShowAnnouncement()
    {
        if (_pendingAnnouncement is not { } announcement || _navigationClosed ||
            _currentPage != "home" || !IsVisible || WindowState == WindowState.Minimized || DialogHost.IsVisible)
            return;

        _pendingAnnouncement = null;
        var settings = LocalSettings.Current;
        if (settings.ShownAnnouncementIds.Contains(announcement.Id)) return;

        var panel = MofuDialog.Stack(460);
        panel.Children.Add(new ScrollViewer
        {
            MaxHeight = 320,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = MofuDialog.Message(announcement.Body),
        });

        string confirm = L.T("Common.Ok", "确定");
        string? buttonText = string.IsNullOrWhiteSpace(announcement.ButtonText) ? null : announcement.ButtonText;
        if (announcement.Url is { } url)
        {
            var open = MofuDialog.Primary(buttonText ?? L.T("Launch.Flow.ShareOpenLink", "打开链接"),
                () => { }, DialogIcon.ArrowRight);
            ToolTip.SetTip(open, url.AbsoluteUri);
            open.Click += async (_, _) =>
            {
                open.IsEnabled = false;
                var (opened, error) = await Task.Run(() =>
                    (OpenLinkBrowser.TryOpen(url.AbsoluteUri, out string message), message));
                if (opened)
                {
                    MofuDialog.Close(panel);
                    return;
                }

                open.IsEnabled = true;
                if (!_navigationClosed) Shell.Toast(L.T("Launch.Flow.ShareOpenFailed", "无法打开链接：{0}", error));
            };
            panel.Children.Add(MofuDialog.Footer(MofuDialog.Secondary(confirm, () => MofuDialog.Close(panel),
                DialogIcon.Check), open));
        }
        else
        {
            panel.Children.Add(MofuDialog.Footer(MofuDialog.Confirm(buttonText ?? confirm, () => MofuDialog.Close(panel))));
        }

        DialogHost.Manager.CreateDialog()
            .WithTitle(announcement.Title)
            .WithContent(panel)
            .Dismiss()
            .ByClickingBackground()
            .TryShow();

        settings.ShownAnnouncementIds = [.. settings.ShownAnnouncementIds, announcement.Id];
        LocalSettings.Save();
    }
}
