using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Music;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

/// <summary>
/// 音乐页的播放控制扩展：播放模式、静音、歌词、队列操作、快捷键与网易云会话校验。
/// 主体（列表 / 搜索 / 收藏 / 歌单）仍在 MusicView.axaml.cs。
/// </summary>
public partial class MusicView
{
    private IReadOnlyList<LyricLine> _lyrics = [];
    private readonly List<TextBlock> _lyricBlocks = [];
    private int _lyricIndex = -1;
    private bool _lyricsVisible;
    private string? _lyricsForId;
    private CancellationTokenSource? _lyricsCts;

    // ---------------- 播放模式 ----------------

    private void OnModeClick(object? sender, RoutedEventArgs e)
    {
        _service.PlayMode = MusicPlayMode.Next(_service.PlayMode);
        UpdateModeUi();
        Shell.Toast(_service.PlayMode switch
        {
            MusicPlayMode.LoopAll => L.T("Pages.Music.Mode.LoopAll", "列表循环"),
            MusicPlayMode.LoopOne => L.T("Pages.Music.Mode.LoopOne", "单曲循环"),
            MusicPlayMode.Shuffle => L.T("Pages.Music.Mode.Shuffle", "随机播放"),
            _ => L.T("Pages.Music.Mode.Sequential", "顺序播放"),
        });
    }

    private void UpdateModeUi()
    {
        string mode = _service.PlayMode;
        ModeIcon.Kind = mode switch
        {
            MusicPlayMode.Shuffle => "IconFluentShuffle",
            MusicPlayMode.LoopOne => "IconFluentRepeatOne",
            _ => "IconFluentRepeat",
        };

        // 顺序播放是「播完即止」，按钮不加高亮；其余三种是「会继续播」
        ModeButton.Classes.Set("active", mode != MusicPlayMode.Sequential);
        ToolTip.SetTip(ModeButton, mode switch
        {
            MusicPlayMode.LoopAll => L.T("Pages.Music.Mode.LoopAll", "列表循环"),
            MusicPlayMode.LoopOne => L.T("Pages.Music.Mode.LoopOne", "单曲循环"),
            MusicPlayMode.Shuffle => L.T("Pages.Music.Mode.Shuffle", "随机播放"),
            _ => L.T("Pages.Music.Mode.Sequential", "顺序播放"),
        });
    }

    // ---------------- 静音 ----------------

    private void OnMuteClick(object? sender, RoutedEventArgs e)
    {
        _service.Muted = !_service.Muted;
        UpdateMuteUi();
        Shell.Toast(_service.Muted
            ? L.T("Pages.Music.MutedToast", "已静音")
            : L.T("Pages.Music.UnmutedToast", "已取消静音"));
    }

    private void UpdateMuteUi()
    {
        MuteIcon.Kind = _service.Muted ? "IconFluentSpeakerMuted" : "IconFluentSpeaker";
        MuteButton.Classes.Set("active", _service.Muted);
        ToolTip.SetTip(MuteButton, _service.Muted
            ? L.T("Pages.Music.Unmute", "取消静音")
            : L.T("Pages.Music.Mute", "静音"));
        VolumeText.Text = _service.Muted
            ? L.T("Pages.Music.MutedShort", "静音")
            : _settings.Volume + "%";
    }

    // ---------------- 歌词 ----------------

    private void OnLyricsToggleClick(object? sender, RoutedEventArgs e)
    {
        _lyricsVisible = !_lyricsVisible;
        LyricsHost.IsVisible = _lyricsVisible;
        NowCoverHost.IsVisible = !_lyricsVisible;
        LyricsButton.Classes.Set("active", _lyricsVisible);
        if (_lyricsVisible) UpdateLyricsPosition(Player.Position);
    }

    /// <summary>换歌时重新取歌词：本地优先读同名 .lrc，网易云歌曲走歌词接口。</summary>
    private async Task LoadLyricsAsync(MusicItem item)
    {
        _lyricsCts?.Cancel();
        _lyricsCts = new CancellationTokenSource();
        CancellationToken token = _lyricsCts.Token;
        _lyricsForId = item.Id;

        string? lrc = null;
        try
        {
            if (!item.IsCloud)
            {
                lrc = MusicLyrics.ReadSidecar(item.LocalPath);
            }
            else if (long.TryParse(item.Id.Replace("netease:", string.Empty), out long songId))
            {
                lrc = await _client.GetLyricAsync(songId, token);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine("[music] 歌词加载失败：" + exception.Message);
        }

        if (token.IsCancellationRequested || _lyricsForId != item.Id) return;

        _lyrics = MusicLyrics.Parse(lrc);
        _lyricIndex = -1;
        BuildLyricsUi();
        UpdateLyricsPosition(Player.Position);
    }

    private void BuildLyricsUi()
    {
        LyricsPanel.Children.Clear();
        _lyricBlocks.Clear();

        foreach (LyricLine line in _lyrics)
        {
            var block = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(line.Text) ? "♪" : line.Text,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                FontSize = 12.5,
                Margin = new Thickness(0, 5),
                Foreground = ThemeTokens.Brush("NekoMutedBrush"),
            };
            _lyricBlocks.Add(block);
            LyricsPanel.Children.Add(block);
        }

        LyricsEmpty.IsVisible = _lyrics.Count == 0;
        LyricsEmpty.Text = L.T("Pages.Music.LyricsEmpty", "没有找到歌词");
    }

    private void UpdateLyricsPosition(TimeSpan position)
    {
        if (_lyrics.Count == 0 || !_lyricsVisible) return;

        int index = MusicLyrics.IndexAt(_lyrics, position);
        if (index == _lyricIndex) return;

        _lyricIndex = index;
        for (int i = 0; i < _lyricBlocks.Count; i++)
        {
            bool current = i == index;
            _lyricBlocks[i].FontSize = current ? 14.5 : 12.5;
            _lyricBlocks[i].FontWeight = current ? FontWeight.SemiBold : FontWeight.Normal;
            _lyricBlocks[i].Foreground = ThemeTokens.Brush(current ? "NekoAccentBrush" : "NekoMutedBrush");
        }

        if (index >= 0 && index < _lyricBlocks.Count)
        {
            _lyricBlocks[index].BringIntoView();
        }
    }

    // ---------------- 队列操作 ----------------

    private void OnServiceQueueChanged()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(OnServiceQueueChanged);
            return;
        }

        // 只重绑列表，不回调 RefreshView（那会再次 SetQueue，形成回环）
        _view = _service.Queue.ToList();
        _suppressSelection = true;
        TrackList.ItemsSource = _view;
        ListTracks.ItemsSource = _view;
        MusicItem? selection = _current is null ? null : _view.FirstOrDefault(item => item.Id == _current.Id);
        TrackList.SelectedItem = selection;
        ListTracks.SelectedItem = selection;
        _suppressSelection = false;

        string count = L.T("Pages.Music.TrackCount", "{0} 首歌曲", _view.Count);
        TrackCountText.Text = count;
        ListCountText.Text = count;
        EmptyHint.IsVisible = _view.Count == 0;
        ListEmpty.IsVisible = _view.Count == 0;
    }

    private void OnItemPlayNextClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: MusicItem item }) return;

        _service.PlayNext(item);
        Shell.Toast(L.T("Pages.Music.PlayNextToast", "「{0}」将在下一首播放", item.Title));
    }

    private void OnItemRemoveFromQueueClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: MusicItem item }) return;

        _service.RemoveFromQueue(item);
        Shell.Toast(L.T("Pages.Music.RemovedFromQueueToast", "已从队列移除「{0}」", item.Title));
    }

    private void OnClearQueueClick(object? sender, RoutedEventArgs e)
    {
        if (_service.Queue.Count == 0) return;

        _service.ClearQueue();
        Shell.Toast(L.T("Pages.Music.QueueClearedToast", "已清空播放队列"));
    }

    // ---------------- 快捷键 ----------------

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;

        // 输入框里打字不触发播放快捷键
        if (e.Source is TextBox) return;

        switch (e.Key)
        {
            case Key.Space:
                OnPlayPauseClick(this, new RoutedEventArgs());
                e.Handled = true;
                break;
            case Key.Left:
                Player.Seek(Player.Position - TimeSpan.FromSeconds(5));
                e.Handled = true;
                break;
            case Key.Right:
                Player.Seek(Player.Position + TimeSpan.FromSeconds(5));
                e.Handled = true;
                break;
            case Key.Up:
                VolumeSlider.Value = Math.Min(100, VolumeSlider.Value + 5);
                e.Handled = true;
                break;
            case Key.Down:
                VolumeSlider.Value = Math.Max(0, VolumeSlider.Value - 5);
                e.Handled = true;
                break;
            case Key.M:
                OnMuteClick(this, new RoutedEventArgs());
                e.Handled = true;
                break;
            case Key.L:
                OnLyricsToggleClick(this, new RoutedEventArgs());
                e.Handled = true;
                break;
        }
    }

    // ---------------- 网易云会话 ----------------

    /// <summary>
    /// 启动时校验已保存的 Cookie：还有效就顺便刷新昵称；已失效就回退到未登录态并提示重新登录；
    /// 只是网络不通则保留登录态，不误判。
    /// </summary>
    private async Task ValidateStoredSessionAsync()
    {
        if (!_client.IsLoggedIn) return;

        NetEaseSessionState state;
        NetEaseMusicClient probe = new(_settings.NetEaseCookie);
        try
        {
            state = await probe.CheckSessionAsync();
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine("[music] 会话校验异常：" + exception.Message);
            return;
        }

        if (state == NetEaseSessionState.Unreachable) return;

        if (state == NetEaseSessionState.Valid)
        {
            _service.SetClient(probe);
            if (!string.IsNullOrWhiteSpace(probe.Nickname) && probe.Nickname != _settings.NetEaseNickname)
            {
                _settings.NetEaseNickname = probe.Nickname;
                FlushSettings();
            }

            UpdateSourceUi();
            return;
        }

        _settings.NetEaseCookie = string.Empty;
        _settings.NetEaseNickname = string.Empty;
        FlushSettings();
        _service.SetClient(new NetEaseMusicClient());
        _cloud = [];
        _cloudLiked = [];
        _cloudLikedLoaded = false;
        UpdateSourceUi();
        Shell.Toast(L.T("Pages.Music.SessionExpired", "网易云登录已失效，请重新登录"));
    }
}
