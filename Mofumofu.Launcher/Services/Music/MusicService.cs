using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Services.Music;

/// <summary>播放模式的取值与轮换顺序。</summary>
public static class MusicPlayMode
{
    public const string Sequential = "sequential";
    public const string LoopAll = "loopall";
    public const string LoopOne = "loopone";
    public const string Shuffle = "shuffle";

    private static readonly string[] Order = [Sequential, LoopAll, LoopOne, Shuffle];

    public static bool IsValid(string? mode) => mode is not null && Order.Contains(mode);

    /// <summary>点一下按钮时轮换到下一种模式。</summary>
    public static string Next(string? mode)
    {
        int index = mode is null ? -1 : Array.IndexOf(Order, mode);
        return Order[(index + 1) % Order.Length];
    }
}

public sealed class MusicService
{
    public static MusicService Instance { get; } = new();

    // 所有播放请求（连点 / 自动连播 / 页面点播）串行执行，避免并发覆盖播放器输出。
    private readonly SemaphoreSlim _playGate = new(1, 1);

    private readonly Random _random = new();

    private List<MusicItem> _queue = [];

    private MusicService()
    {
        Player = new MusicPlayer { Volume = Settings.Muted ? 0 : Settings.Volume };
        Player.Failed += message => Status?.Invoke(L.T("Pages.Music.PlayFailed", "播放失败：{0}", message));
        Player.PlaybackEnded += OnPlaybackEnded;

        Client = new NetEaseMusicClient(Settings.NetEaseCookie);
        if (!string.IsNullOrWhiteSpace(Settings.NetEaseNickname)) Client.Nickname = Settings.NetEaseNickname;
    }

    public MusicSettings Settings { get; } = MusicStore.Load();

    public MusicPlayer Player { get; }

    public NetEaseMusicClient Client { get; private set; }

    public MusicItem? Current { get; private set; }

    /// <summary>当前播放队列（可读视图）。增删走 <see cref="PlayNext"/> / <see cref="RemoveFromQueue"/> / <see cref="ClearQueue"/>。</summary>
    public IReadOnlyList<MusicItem> Queue => _queue;

    public bool IsPlaying => Player.IsPlaying;

    public bool HasTrack => Player.HasTrack;

    /// <summary>播放模式：顺序 / 列表循环 / 单曲循环 / 随机。</summary>
    public string PlayMode
    {
        get => Settings.PlayMode;
        set
        {
            string mode = MusicPlayMode.IsValid(value) ? value : MusicPlayMode.Sequential;
            if (Settings.PlayMode == mode) return;
            Settings.PlayMode = mode;
            Save();
            StateChanged?.Invoke();
        }
    }

    /// <summary>静音开关。静音时音量数值保留，取消静音后恢复。</summary>
    public bool Muted
    {
        get => Settings.Muted;
        set
        {
            if (Settings.Muted == value) return;
            Settings.Muted = value;
            ApplyVolume();
            Save();
            StateChanged?.Invoke();
        }
    }

    public event Action? StateChanged;

    /// <summary>队列内容变化（增删 / 清空 / 整表替换）。</summary>
    public event Action? QueueChanged;

    public event Action<string>? Status;

    public event Action<TimeSpan, TimeSpan>? PositionChanged
    {
        add => Player.PositionChanged += value;
        remove => Player.PositionChanged -= value;
    }

    public void SetClient(NetEaseMusicClient client)
    {
        Client = client;
        StateChanged?.Invoke();
    }

    public void SetQueue(IEnumerable<MusicItem> queue)
    {
        _queue = queue.ToList();
        QueueChanged?.Invoke();
    }

    /// <summary>把歌曲插到当前播放的下一首；队列里已有的同名歌曲先移走。</summary>
    public void PlayNext(MusicItem item)
    {
        _queue.RemoveAll(entry => entry.Id == item.Id);

        int index = Current is null ? -1 : _queue.FindIndex(entry => entry.Id == Current.Id);
        if (index < 0) _queue.Add(item);
        else _queue.Insert(index + 1, item);

        QueueChanged?.Invoke();
    }

    public void RemoveFromQueue(MusicItem item)
    {
        if (_queue.RemoveAll(entry => entry.Id == item.Id) > 0) QueueChanged?.Invoke();
    }

    public void ClearQueue()
    {
        if (_queue.Count == 0) return;
        _queue = [];
        QueueChanged?.Invoke();
    }

    public void Save() => MusicStore.Save(Settings);

    /// <summary>把设置里的音量 / 静音状态落到播放器上。</summary>
    public void ApplyVolume() => Player.Volume = Settings.Muted ? 0 : Settings.Volume;

    public async Task<bool> PlayAsync(MusicItem item)
    {
        await _playGate.WaitAsync();
        try
        {
            if (item.IsCloud && string.IsNullOrWhiteSpace(item.RemoteUrl))
            {
                if (!long.TryParse(item.Id.Replace("netease:", string.Empty), out long songId))
                {
                    Status?.Invoke(L.T("Pages.Music.PlayFailed", "播放失败：{0}", "歌曲 ID 无效"));
                    return false;
                }

                Status?.Invoke(L.T("Pages.Music.Resolving", "正在获取「{0}」的播放地址…", item.Title));
                string? url = await Client.GetSongUrlAsync(songId).ConfigureAwait(false);
                // 外部音频地址必须落在已知网易云 CDN 域并强制 HTTPS，http 统一升级；
                // 非法 / 内网 / 任意外站地址一律拒绝，避免把请求打到不受控目标。
                if (!MusicUrlPolicy.TryNormalize(url, out string safeUrl))
                {
                    Status?.Invoke(L.T("Pages.Music.NoUrl",
                        "「{0}」没有可用的播放地址（可能需要 VIP 或已下架）", item.Title));
                    return false;
                }

                item.RemoteUrl = safeUrl;
            }

            string source = item.IsCloud ? item.RemoteUrl : item.LocalPath;
            if (string.IsNullOrWhiteSpace(source))
            {
                Status?.Invoke(L.T("Pages.Music.PlayFailed", "播放失败：{0}", "没有音频地址"));
                return false;
            }

            bool played = await Player.PlayAsync(source, item.IsCloud).ConfigureAwait(false);
            if (!played) return false;

            Current = item;

            if (item.Duration <= TimeSpan.Zero && Player.Duration > TimeSpan.Zero)
            {
                item.Duration = Player.Duration;
                if (item.IsFavorite) UpsertFavoriteDetail(item);
            }

            if (item.IsCloud && long.TryParse(item.Id.Replace("netease:", string.Empty), out long playedSongId))
            {
                Settings.LastNetEaseSongId = playedSongId;
                Save();
            }

            StateChanged?.Invoke();
            return true;
        }
        catch (Exception exception)
        {
            Status?.Invoke(L.T("Pages.Music.PlayFailed", "播放失败：{0}", exception.Message));
            return false;
        }
        finally
        {
            _playGate.Release();
        }
    }

    public void Toggle()
    {
        if (!HasTrack) return;
        Player.Toggle();
        StateChanged?.Invoke();
    }

    public void Next() => Skip(1);

    public void Previous() => Skip(-1);

    /// <summary>按播放模式挑下一首：随机模式随机挑一首（不重复当前），顺序模式播到头就停。</summary>
    private void Skip(int delta)
    {
        if (_queue.Count == 0) return;

        if (Settings.PlayMode == MusicPlayMode.Shuffle && _queue.Count > 1)
        {
            int pick = _random.Next(_queue.Count - 1);
            int currentIndex = Current is null ? -1 : _queue.FindIndex(entry => entry.Id == Current.Id);
            if (currentIndex >= 0 && pick >= currentIndex) pick++;
            Start(_queue[pick]);
            return;
        }

        int index = Current is null ? -1 : _queue.FindIndex(entry => entry.Id == Current.Id);
        int next = index < 0 ? 0 : index + delta;

        if (next < 0)
        {
            // 顺序模式不回头；循环模式绕到队尾
            if (Settings.PlayMode == MusicPlayMode.Sequential) return;
            next = _queue.Count - 1;
        }
        else if (next >= _queue.Count)
        {
            if (Settings.PlayMode == MusicPlayMode.Sequential)
            {
                Status?.Invoke(L.T("Pages.Music.QueueFinished", "队列已播完"));
                StateChanged?.Invoke();
                return;
            }

            next = 0;
        }

        Start(_queue[next]);
    }

    private void Start(MusicItem item)
    {
        // 即发即忘但观察异常：PlayAsync 内部已兜底，这里再挂一个 continuation 读取 Exception，
        // 避免任何漏出的异常变成未观察异常。
        _ = PlayAsync(item).ContinueWith(
            static t => { _ = t.Exception; }, TaskScheduler.Default);
    }

    private void OnPlaybackEnded()
    {
        if (Settings.PlayMode == MusicPlayMode.LoopOne && Current is not null)
        {
            Player.Seek(TimeSpan.Zero);
            Player.Resume();
            return;
        }

        Skip(1);
    }

    private void UpsertFavoriteDetail(MusicItem item)
    {
        Settings.FavoriteDetails.RemoveAll(detail => detail.Id == item.Id);
        Settings.FavoriteDetails.Add(MusicFavoriteEntry.From(item));
        Save();
    }
}
