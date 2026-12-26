using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Music;
using Mofumofu.Launcher.Views;
using NekoUI.Controls;
using Xunit;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 音乐播放器的响应式布局回归：
/// 1. 980×640 / 1100×720 / 1440×900 下，侧栏展开与收起时，正在播放与队列并排且互不重叠，
///    封面/歌词/标题/进度/播放控制/音量全部留在各自卡片和窗口内，队列行标题保有可读宽度；
/// 2. 真实主窗口最小尺寸对应的内容区 940×554 同样不挤爆；
/// 3. 极窄时队列收进覆盖抽屉：默认隐藏、可打开/关闭，且仍能筛选、点赞、收起；
/// 4. 最小宽度下模式、静音、歌词、队列点赞等既有交互仍能点到。
/// </summary>
[Trait("Category", "UI")]
public sealed class MusicViewLayoutTests : IDisposable
{
    private const int TrackCount = 3;

    private static readonly string[] TrackFiles =
    {
        "A Long Song Title That Used To Be Squeezed By Queue Actions.mp3",
        "Breeze Over the Blocky Ocean (Live at Dawn).flac",
        "Crystal Cavern Echoes.mp3",
    };

    private readonly string _root;
    private readonly string _musicDir;

    public MusicViewLayoutTests()
    {
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "music-layout-" + Guid.NewGuid().ToString("N"));
        _musicDir = Path.Combine(_root, "library");
        Directory.CreateDirectory(_musicDir);
        foreach (string name in TrackFiles)
            File.WriteAllText(Path.Combine(_musicDir, name), "qa");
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

    public static IEnumerable<object[]> TargetViewports()
    {
        yield return new object[] { 980d, 640d, true, "980x640-expanded" };
        yield return new object[] { 980d, 640d, false, "980x640-collapsed" };
        yield return new object[] { 1100d, 720d, true, "1100x720-expanded" };
        yield return new object[] { 1100d, 720d, false, "1100x720-collapsed" };
        yield return new object[] { 1440d, 900d, true, "1440x900-expanded" };
        yield return new object[] { 1440d, 900d, false, "1440x900-collapsed" };
        // 主窗口 980×640、底部开始栏 58px、PageHost 外边距 16/12 后音乐页实际拿到的内容区。
        yield return new object[] { 940d, 554d, true, "inapp-940x554-expanded" };
        yield return new object[] { 940d, 554d, false, "inapp-940x554-collapsed" };
    }

    public static IEnumerable<object[]> OverlayViewports()
    {
        yield return new object[] { 860d, 640d, true, "860x640-expanded" };
        yield return new object[] { 720d, 640d, false, "720x640-collapsed" };
    }

    // ---------------- 纯布局规则 ----------------

    [Fact]
    public void Plan_docks_queue_with_three_width_tiers_and_scales_cover()
    {
        // 980×640 展开侧栏：剩余 728 → 紧凑队列 304；收起侧栏：剩余 868 → 中等队列 332。
        MusicLayoutPlan compact = MusicLayout.Compute(980d, 596d, 252d);
        Assert.True(compact.IsQueueDocked);
        Assert.Equal(MusicLayout.CompactQueueWidth, compact.QueueWidth);
        Assert.InRange(compact.CoverSize, 280d, MusicLayout.MaxCover);
        Assert.Equal(compact.CoverSize, Math.Min(compact.CoverSize, MusicLayout.MaxCover));

        MusicLayoutPlan medium = MusicLayout.Compute(980d, 596d, 72d);
        Assert.True(medium.IsQueueDocked);
        Assert.Equal(MusicLayout.MediumQueueWidth, medium.QueueWidth);
        Assert.True(medium.CoverSize >= compact.CoverSize, "侧栏收起后可用宽度更大，封面不应反而更小");

        MusicLayoutPlan wide = MusicLayout.Compute(1440d, 856d, 252d);
        Assert.True(wide.IsQueueDocked);
        Assert.Equal(MusicLayout.WideQueueWidth, wide.QueueWidth);
        Assert.Equal(MusicLayout.MaxCover, wide.CoverSize);

        // 纵深不足时优先压缩封面而不是让内容溢出；真实主窗口最小内容区 940×554（舞台约 510 高）。
        MusicLayoutPlan inAppMin = MusicLayout.Compute(940d, 510d, 252d);
        Assert.True(inAppMin.IsQueueDocked);
        Assert.InRange(inAppMin.CoverSize, 240d, 300d);
        Assert.True(inAppMin.CoverSize < wide.CoverSize, "矮舞台下封面应缩小");
        Assert.True(inAppMin.PlayButtonSize < wide.PlayButtonSize, "矮舞台下播放按钮应同步收紧");
    }

    [Fact]
    public void Plan_switches_to_overlay_drawer_when_remaining_width_is_narrow()
    {
        MusicLayoutPlan justDocked = MusicLayout.Compute(912d, 596d, 252d); // 剩余正好 660
        Assert.True(justDocked.IsQueueDocked);
        Assert.Equal(MusicLayout.CompactQueueWidth, justDocked.QueueWidth);

        MusicLayoutPlan overlay = MusicLayout.Compute(900d, 596d, 252d); // 剩余 648
        Assert.True(overlay.IsQueueOverlay);
        Assert.Equal(MusicLayout.OverlayQueueMaxWidth, overlay.QueueWidth);

        // 收起侧栏后同样宽度可能重新回到停靠档。
        MusicLayoutPlan reopened = MusicLayout.Compute(900d, 596d, 72d); // 剩余 828 → 中等
        Assert.True(reopened.IsQueueDocked);
        Assert.Equal(MusicLayout.MediumQueueWidth, reopened.QueueWidth);

        // 极窄时抽屉不超过剩余宽度，也不会为负。
        MusicLayoutPlan tiny = MusicLayout.Compute(520d, 596d, 252d);
        Assert.True(tiny.IsQueueOverlay);
        Assert.True(tiny.QueueWidth > 0 && tiny.QueueWidth <= 520d - 252d);
    }

    // ---------------- 目标窗口尺寸：停靠三栏 ----------------

    [Theory]
    [MemberData(nameof(TargetViewports))]
    public void Player_and_queue_fit_viewport_without_overlap(double width, double height, bool sidebarOpen, string label)
    {
        HeadlessUi.Run(() => OpenAt(width, height, sidebarOpen, label, (view, window, plan) =>
        {
            var stage = Named<Grid>(view, "MusicStage");
            var nav = Named<NekoSideView>(view, "MusicNav");
            var now = Named<NekoCard>(view, "NowPane");
            var queue = Named<NekoCard>(view, "QueuePane");
            var cover = Named<Border>(view, "NowCoverHost");
            var lyrics = Named<Border>(view, "LyricsHost");
            var title = Named<TextBlock>(view, "NowTitle");
            var meta = Named<TextBlock>(view, "NowMeta");
            var progress = Named<Slider>(view, "ProgressSlider");
            var volume = Named<Slider>(view, "VolumeSlider");
            var play = Named<Button>(view, "PlayButton");
            var prev = Named<Button>(view, "PrevButton");
            var next = Named<Button>(view, "NextButton");
            var rewind = Named<Button>(view, "RewindButton");
            var forward = Named<Button>(view, "ForwardButton");
            var mute = Named<Button>(view, "MuteButton");
            var fav = Named<Button>(view, "FavButton");
            var mode = Named<Button>(view, "ModeButton");
            var lyricsButton = Named<Button>(view, "LyricsButton");
            var stop = Named<Button>(view, "StopButton");
            var elapsed = Named<TextBlock>(view, "ElapsedText");
            var total = Named<TextBlock>(view, "TotalText");
            var volumeText = Named<TextBlock>(view, "VolumeText");
            var search = Named<TextBox>(view, "SearchBox");
            var sort = Named<ComboBox>(view, "SortCombo");
            var toggle = Named<Button>(view, "QueueToggleButton");
            var closeQueue = Named<Button>(view, "QueueCloseButton");
            var scrim = Named<Border>(view, "QueueScrim");
            var trackCount = Named<TextBlock>(view, "TrackCountText");
            var trackList = Named<ListBox>(view, "TrackList");

            var windowRect = new Rect(0, 0, width, height);
            var stageRect = RectIn(stage, window);
            var navRect = RectIn(nav, window);
            var nowRect = RectIn(now, window);
            var queueRect = RectIn(queue, window);

            // 布局形态：目标尺寸都应停靠三栏，不出现抽屉按钮/遮罩。
            Assert.True(now.IsVisible, label + ": 正在播放应可见");
            Assert.True(queue.IsVisible, label + ": 目标尺寸下队列应停靠可见");
            Assert.False(toggle.IsVisible, label + ": 停靠模式不应显示抽屉开关");
            Assert.False(closeQueue.IsVisible, label + ": 停靠模式不应显示抽屉收起按钮");
            Assert.False(scrim.IsVisible, label + ": 停靠模式不应出现遮罩");
            Assert.True(plan.IsQueueDocked, label + ": 应命中停靠档");

            // 外框：三块区域都在窗口内，侧栏 < 正在播放 < 队列，彼此不重叠。
            AssertInside(stageRect, windowRect, label + " MusicStage");
            AssertInside(navRect, windowRect, label + " 侧栏");
            AssertInside(nowRect, windowRect, label + " 正在播放卡");
            AssertInside(queueRect, windowRect, label + " 队列卡");
            Assert.True(navRect.Right <= nowRect.Left + 0.75,
                $"{label}: 侧栏右缘 {navRect.Right:F1} 压到正在播放左缘 {nowRect.Left:F1}");
            Assert.True(nowRect.Right <= queueRect.Left + 0.75,
                $"{label}: 正在播放右缘 {nowRect.Right:F1} 压到队列左缘 {queueRect.Left:F1}");
            Assert.Equal(plan.QueueWidth, queueRect.Width, 1);
            Assert.True(queueRect.Width >= MusicLayout.CompactQueueWidth - 1,
                $"{label}: 队列宽 {queueRect.Width:F1} 小于紧凑档 {MusicLayout.CompactQueueWidth}");
            Assert.True(queueRect.Top >= stageRect.Top - 0.75 && queueRect.Bottom <= stageRect.Bottom + 0.75,
                $"{label}: 队列纵向超出舞台 {stageRect}，队列 {queueRect}");

            // 正在播放内部：所有命名控件都留在卡片内。
            var nowChildren = new (string Name, Control Control)[]
            {
                ("正在播放标题", title), ("正在播放副标题", meta), ("封面", cover),
                ("进度条", progress), ("已播时间", elapsed), ("总时长", total),
                ("上一首", prev), ("后退10秒", rewind), ("播放键", play), ("前进10秒", forward), ("下一首", next),
                ("静音键", mute), ("音量条", volume), ("音量数值", volumeText),
                ("收藏键", fav), ("模式键", mode), ("歌词键", lyricsButton), ("停止键", stop),
            };
            foreach ((string name, Control control) in nowChildren)
            {
                Assert.True(control.IsEffectivelyVisible, $"{label}: {name} 应可见");
                AssertInside(RectIn(control, window), nowRect, $"{label} {name}");
                Assert.True(control.Bounds.Width > 0 && control.Bounds.Height > 0, $"{label}: {name} 尺寸为 0");
            }

            var favRect = RectIn(fav, window);
            var modeRect = RectIn(mode, window);
            var lyricsRect = RectIn(lyricsButton, window);
            var stopRect = RectIn(stop, window);
            var coverRect = RectIn(cover, window);
            var titleRect = RectIn(title, window);
            var metaRect = RectIn(meta, window);
            var progressRect = RectIn(progress, window);
            var elapsedRect = RectIn(elapsed, window);
            var totalRect = RectIn(total, window);
            var prevRect = RectIn(prev, window);
            var rewindRect = RectIn(rewind, window);
            var playRect = RectIn(play, window);
            var forwardRect = RectIn(forward, window);
            var nextRect = RectIn(next, window);
            var muteRect = RectIn(mute, window);
            var volumeRect = RectIn(volume, window);
            var volumeTextRect = RectIn(volumeText, window);

            // 封面/歌词插槽按计划缩放：正方形、不过小、不超过上限，且在卡片水平居中。
            Assert.Equal(plan.CoverSize, coverRect.Width, 1);
            Assert.Equal(coverRect.Width, coverRect.Height, 1);
            Assert.InRange(coverRect.Width, 250d, MusicLayout.MaxCover + 0.75);
            Assert.Equal(plan.CoverSize, lyrics.Width, 1);
            Assert.Equal(lyrics.Width, lyrics.Height, 1);
            Assert.Equal(0d, coverRect.Left - nowRect.Left - (nowRect.Right - coverRect.Right), 1);

            // 纵向节奏：顶部操作 → 封面 → 标题 → 副标题 → 进度 → 播放控制 → 音量，逐段不重叠。
            Assert.True(coverRect.Top >= Math.Max(favRect.Bottom, stopRect.Bottom) - 0.75,
                $"{label}: 封面顶部 {coverRect.Top:F1} 压到顶部操作键（收藏底 {favRect.Bottom:F1} / 停止底 {stopRect.Bottom:F1}）");
            Assert.True(coverRect.Bottom <= titleRect.Top + 0.75,
                $"{label}: 封面底部 {coverRect.Bottom:F1} 压到标题顶部 {titleRect.Top:F1}");
            Assert.True(titleRect.Bottom <= metaRect.Top + 0.75,
                $"{label}: 标题底部 {titleRect.Bottom:F1} 压到副标题顶部 {metaRect.Top:F1}");
            Assert.True(metaRect.Bottom <= progressRect.Top + 0.75,
                $"{label}: 副标题底部 {metaRect.Bottom:F1} 压到进度条顶部 {progressRect.Top:F1}");
            Assert.True(progressRect.Bottom <= playRect.Top + 0.75,
                $"{label}: 进度条底部 {progressRect.Bottom:F1} 压到播放键顶部 {playRect.Top:F1}");
            Assert.True(playRect.Bottom <= volumeRect.Top + 0.75,
                $"{label}: 播放键底部 {playRect.Bottom:F1} 压到音量条顶部 {volumeRect.Top:F1}");
            Assert.True(volumeRect.Bottom <= nowRect.Bottom + 0.75,
                $"{label}: 音量条底部 {volumeRect.Bottom:F1} 超出卡片底部 {nowRect.Bottom:F1}");
            Assert.True(nowRect.Bottom - Math.Max(muteRect.Bottom, volumeRect.Bottom) >= 4,
                $"{label}: 音量行离卡片底部太近，底边距 {nowRect.Bottom - Math.Max(muteRect.Bottom, volumeRect.Bottom):F1}px");

            // 顶部操作键横向不重叠。
            Assert.True(favRect.Right <= modeRect.Left + 0.75 && modeRect.Right <= lyricsRect.Left + 0.75 && lyricsRect.Right <= stopRect.Left + 0.75,
                $"{label}: 顶部操作键横向重叠");

            // 播放控制：三组横向不重叠；播放键尺寸符合计划；两侧按钮都留在卡内。
            Assert.True(prevRect.Right <= rewindRect.Left + 0.75,
                $"{label}: 上一首右缘 {prevRect.Right:F1} 压到后退10秒左缘 {rewindRect.Left:F1}");
            Assert.True(forwardRect.Right <= nextRect.Left + 0.75,
                $"{label}: 前进10秒右缘 {forwardRect.Right:F1} 压到下一首左缘 {nextRect.Left:F1}");
            Assert.True(rewindRect.Right <= playRect.Left + 0.75 && playRect.Right <= forwardRect.Left + 0.75,
                $"{label}: 播放键与快退/快进键重叠");
            Assert.Equal(plan.PlayButtonSize, playRect.Width, 1);
            Assert.Equal(plan.PlayButtonSize, playRect.Height, 1);
            Assert.True(playRect.Width >= 44, $"{label}: 播放键缩得过小（{playRect.Width:F1}px）");
            Assert.True(prevRect.Width >= 30 && nextRect.Width >= 30, $"{label}: 切歌键点击区过小");

            // 进度与音量：时间列不压到滑条，滑条保有可用长度。
            Assert.True(elapsedRect.Right <= progressRect.Left + 0.75,
                $"{label}: 已播时间右缘 {elapsedRect.Right:F1} 压到进度条左缘 {progressRect.Left:F1}");
            Assert.True(progressRect.Right <= totalRect.Left + 0.75,
                $"{label}: 进度条右缘 {progressRect.Right:F1} 压到总时长左缘 {totalRect.Left:F1}");
            Assert.True(progressRect.Width >= 160, $"{label}: 进度条仅 {progressRect.Width:F1}px，不可用");
            Assert.True(progressRect.Height >= 12, $"{label}: 进度条高度仅 {progressRect.Height:F1}px");
            Assert.True(muteRect.Right <= volumeRect.Left + 0.75,
                $"{label}: 静音键右缘 {muteRect.Right:F1} 压到音量条左缘 {volumeRect.Left:F1}");
            Assert.True(volumeRect.Right <= volumeTextRect.Left + 0.75,
                $"{label}: 音量条右缘 {volumeRect.Right:F1} 压到音量数值左缘 {volumeTextRect.Left:F1}");
            Assert.True(volumeRect.Width >= 120, $"{label}: 音量条仅 {volumeRect.Width:F1}px，不可用");
            Assert.True(volumeRect.Height >= 12, $"{label}: 音量条高度仅 {volumeRect.Height:F1}px");

            // 标题/副标题保持在卡片内边距之内，字号随档位调整。
            Assert.True(titleRect.Left >= nowRect.Left + plan.NowPaddingX - 0.75,
                $"{label}: 标题左缘 {titleRect.Left:F1} 越过卡片内边距");
            Assert.True(titleRect.Right <= nowRect.Right - plan.NowPaddingX + 0.75,
                $"{label}: 标题右缘 {titleRect.Right:F1} 越过卡片内边距");
            Assert.Equal(plan.TitleFontSize, title.FontSize, 1);
            Assert.True(title.FontSize >= 22, $"{label}: 标题字号被压得过小");
            Assert.True(titleRect.Width >= 240, $"{label}: 标题可用宽度仅 {titleRect.Width:F1}px");
            Assert.NotEqual(TextTrimming.None, title.TextTrimming);

            // 队列：搜索/排序/标题栏都在卡内；队列行标题有可读宽度，操作按钮完整落在行内。
            AssertInside(RectIn(search, window), queueRect, label + " 队列搜索框");
            AssertInside(RectIn(sort, window), queueRect, label + " 队列排序框");
            AssertInside(RectIn(trackCount, window), queueRect, label + " 队列计数");
            Assert.True(search.Bounds.Width >= 120, $"{label}: 队列搜索框仅 {search.Bounds.Width:F1}px");
            var queueHeaderTips = new HashSet<string?>
            {
                L.T("Pages.Music.ClearQueue", "清空队列"),
                L.T("Pages.Music.Rescan", "重新扫描"),
                L.T("Pages.Music.PickFolder", "选择文件夹"),
            };
            var queueHeaderButtons = queue.GetVisualDescendants().OfType<Button>()
                .Where(b => b.IsEffectivelyVisible && queueHeaderTips.Contains(ToolTip.GetTip(b) as string)).ToList();
            Assert.Equal(3, queueHeaderButtons.Count);
            foreach (Button b in queueHeaderButtons)
            {
                AssertInside(RectIn(b, window), queueRect, $"{label} 队列标题栏按钮");
                Assert.True(b.Bounds.Width >= 28 && b.Bounds.Height >= 28,
                    $"{label}: 队列标题栏按钮过小（{ToolTip.GetTip(b)} {b.Bounds.Width:F1}×{b.Bounds.Height:F1}）");
            }

            var listRect = RectIn(trackList, window);
            AssertInside(listRect, queueRect, label + " TrackList");
            var items = trackList.GetVisualDescendants().OfType<ListBoxItem>().Where(i => i.IsEffectivelyVisible).ToList();
            Assert.Equal(TrackCount, items.Count);
            double minTitleWidth = double.MaxValue;
            foreach (ListBoxItem item in items)
            {
                Rect itemRect = RectIn(item, window);
                AssertInside(itemRect, listRect, $"{label} 队列行");
                TextBlock? queueTitle = item.GetVisualDescendants().OfType<TextBlock>()
                    .FirstOrDefault(t => t.Classes.Contains("queue-title"));
                Assert.NotNull(queueTitle);
                Rect queueTitleRect = RectIn(queueTitle!, window);
                minTitleWidth = Math.Min(minTitleWidth, queueTitleRect.Width);
                Assert.True(queueTitleRect.Width >= 150,
                    $"{label}: 队列行标题可用宽度仅 {queueTitleRect.Width:F1}px（应 >= 150px，旧布局约 100px）");
                AssertInside(queueTitleRect, itemRect, $"{label} 队列行标题");
                Assert.NotEqual(TextTrimming.None, queueTitle!.TextTrimming);

                var actions = item.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToList();
                Assert.Equal(4, actions.Count);
                Assert.Single(actions.OfType<ToggleButton>());
                foreach (Button action in actions)
                {
                    Rect r = RectIn(action, window);
                    AssertInside(r, itemRect, $"{label} 队列行操作");
                    Assert.True(r.Width >= 24 && r.Height >= 24, $"{label}: 队列行按钮点击区过小（{r.Width:F1}×{r.Height:F1}）");
                    Assert.False(string.IsNullOrWhiteSpace(ToolTip.GetTip(action) as string), $"{label}: 队列行按钮缺少提示");
                }
                Assert.Contains(actions.OfType<ToggleButton>(), b => (ToolTip.GetTip(b) as string) == L.T("Pages.Music.Favorite", "收藏"));
                Assert.Contains(actions, b => b is not ToggleButton && (ToolTip.GetTip(b) as string) == L.T("Pages.Music.PlayNext", "下一首播放"));
                Assert.Contains(actions, b => b is not ToggleButton && (ToolTip.GetTip(b) as string) == L.T("Pages.Music.RemoveFromQueue", "移出队列"));
                Assert.Contains(actions, b => b is not ToggleButton && (ToolTip.GetTip(b) as string) == L.T("Pages.Music.Playlists.Add", "加入歌单"));
            }
            Assert.True(minTitleWidth >= 150, label + $": 队列标题最小宽度 {minTitleWidth:F1}px");

            // 截图（仅当显式设置 MOFU_MUSIC_SHOTS 时；默认不写文件）。
            Shot(window, "music-" + label);
        }));
    }

    // ---------------- 极窄：覆盖抽屉 ----------------

    [Theory]
    [MemberData(nameof(OverlayViewports))]
    public void Narrow_viewport_moves_queue_into_an_overlay_drawer(double width, double height, bool sidebarOpen, string label)
    {
        HeadlessUi.Run(() => OpenAt(width, height, sidebarOpen, label, (view, window, plan) =>
        {
            var now = Named<NekoCard>(view, "NowPane");
            var queue = Named<NekoCard>(view, "QueuePane");
            var cover = Named<Border>(view, "NowCoverHost");
            var play = Named<Button>(view, "PlayButton");
            var progress = Named<Slider>(view, "ProgressSlider");
            var volume = Named<Slider>(view, "VolumeSlider");
            var toggle = Named<Button>(view, "QueueToggleButton");
            var closeQueue = Named<Button>(view, "QueueCloseButton");
            var scrim = Named<Border>(view, "QueueScrim");
            var trackList = Named<ListBox>(view, "TrackList");

            var windowRect = new Rect(0, 0, width, height);
            Assert.True(plan.IsQueueOverlay, label + ": 应命中覆盖抽屉档");
            Assert.True(now.IsVisible);
            Assert.False(queue.IsVisible, label + ": 抽屉默认应收起");
            Assert.True(toggle.IsVisible, label + ": 应显示队列开关");
            Assert.False(scrim.IsVisible, label + ": 遮罩默认不可见");
            Assert.Equal(L.T("Pages.Music.Queue.Show", "打开播放队列"), ToolTip.GetTip(toggle));

            // 抽屉收起时，正在播放独占其余宽度，封面仍按高度缩放并完整落在卡内。
            Rect nowRect = RectIn(now, window);
            AssertInside(nowRect, windowRect, label + " 正在播放卡");
            Rect coverRect = RectIn(cover, window);
            AssertInside(coverRect, nowRect, label + " 封面");
            Assert.Equal(plan.CoverSize, coverRect.Width, 1);
            Assert.True(coverRect.Width >= 220, $"{label}: 抽屉模式封面仅 {coverRect.Width:F1}px");
            AssertInside(RectIn(play, window), nowRect, label + " 播放键");
            AssertInside(RectIn(progress, window), nowRect, label + " 进度条");
            AssertInside(RectIn(volume, window), nowRect, label + " 音量条");
            Assert.True(progress.Bounds.Width >= 160, $"{label}: 进度条仅 {progress.Bounds.Width:F1}px");
            Shot(window, "music-" + label + "-drawer-closed");

            // 点开关打开：出现遮罩与队列抽屉，抽屉贴右缘、整体在窗口内，行标题仍有可读宽度。
            Click(window, toggle);
            Assert.True(queue.IsVisible, label + ": 点开后队列应可见");
            Assert.True(scrim.IsVisible, label + ": 点开后遮罩应可见");
            Assert.True(closeQueue.IsVisible, label + ": 抽屉内应显示收起按钮");
            Assert.Equal(L.T("Pages.Music.Queue.Hide", "收起播放队列"), ToolTip.GetTip(toggle));
            Assert.Equal(L.T("Pages.Music.Queue.Hide", "收起播放队列"), ToolTip.GetTip(closeQueue));

            Rect queueRect = RectIn(queue, window);
            AssertInside(queueRect, windowRect, label + " 抽屉");
            Assert.Equal(plan.QueueWidth, queueRect.Width, 1);
            Assert.Equal(windowRect.Right, queueRect.Right, 1);
            Assert.True(queueRect.Left < nowRect.Right, label + ": 抽屉应覆盖在正在播放上方");
            var items = trackList.GetVisualDescendants().OfType<ListBoxItem>().Where(i => i.IsEffectivelyVisible).ToList();
            Assert.Equal(TrackCount, items.Count);
            foreach (ListBoxItem item in items)
            {
                TextBlock queueTitle = item.GetVisualDescendants().OfType<TextBlock>()
                    .First(t => t.Classes.Contains("queue-title"));
                Assert.True(queueTitle.Bounds.Width >= 150,
                    $"{label}: 抽屉内队列标题仅 {queueTitle.Bounds.Width:F1}px");
                AssertInside(RectIn(queueTitle, window), queueRect, label + " 抽屉队列标题");
            }
            Shot(window, "music-" + label + "-drawer-open");

            // 点抽屉里的收起按钮：抽屉与遮罩消失，开关保留，正在播放恢复完整可见。
            Click(window, closeQueue);
            Assert.False(queue.IsVisible, label + ": 收起后队列应隐藏");
            Assert.False(scrim.IsVisible, label + ": 收起后遮罩应隐藏");
            Assert.True(now.IsVisible);
            Assert.Equal(L.T("Pages.Music.Queue.Show", "打开播放队列"), ToolTip.GetTip(toggle));

            // 再次打开后点击左侧遮罩空白处也能关闭。
            Click(window, toggle);
            Assert.True(queue.IsVisible);
            Assert.True(scrim.IsVisible);
            var scrimRect = RectIn(scrim, window);
            Point outside = new(scrimRect.Left + 24, scrimRect.Top + scrimRect.Height / 2);
            window.MouseDown(outside, MouseButton.Left);
            window.MouseUp(outside, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.False(queue.IsVisible, label + ": 点遮罩空白处应收起队列");
            Assert.False(scrim.IsVisible);
            Assert.Equal(L.T("Pages.Music.Queue.Show", "打开播放队列"), ToolTip.GetTip(toggle));
        }));
    }

    [Fact]
    public void Toggling_sidebar_re_docks_queue_and_clears_stale_drawer_state()
    {
        HeadlessUi.Run(() => OpenAt(900d, 640d, true, "900x640-nav-toggle", (view, window, plan) =>
        {
            var nav = Named<NekoSideView>(view, "MusicNav");
            var now = Named<NekoCard>(view, "NowPane");
            var queue = Named<NekoCard>(view, "QueuePane");
            var toggle = Named<Button>(view, "QueueToggleButton");
            var closeQueue = Named<Button>(view, "QueueCloseButton");
            var scrim = Named<Border>(view, "QueueScrim");
            var cover = Named<Border>(view, "NowCoverHost");
            var windowRect = new Rect(0, 0, 900d, 640d);

            // 初始：900 - 252 = 648 < 660 → 抽屉模式；先打开抽屉。
            Assert.True(plan.IsQueueOverlay, "初始应为抽屉模式");
            Assert.False(queue.IsVisible);
            Click(window, toggle);
            Assert.True(queue.IsVisible);
            Assert.True(scrim.IsVisible);

            // 收起侧栏：900 - 72 = 828 → 重新停靠（中等队列 332），抽屉遮罩/开关必须全部收起。
            nav.IsPaneOpen = false;
            for (int i = 0; i < 3; i++) Arrange(window, 900d, 640d);
            Assert.True(queue.IsVisible, "侧栏收起后队列应重新停靠可见");
            Assert.False(toggle.IsVisible, "停靠后不应残留抽屉开关");
            Assert.False(closeQueue.IsVisible, "停靠后不应残留抽屉收起按钮");
            Assert.False(scrim.IsVisible, "停靠后不应残留遮罩");
            Rect nowRect = RectIn(now, window);
            Rect queueRect = RectIn(queue, window);
            AssertInside(nowRect, windowRect, "重新停靠后的正在播放卡");
            AssertInside(queueRect, windowRect, "重新停靠后的队列卡");
            Assert.True(nowRect.Right <= queueRect.Left + 0.75,
                $"重新停靠后两栏重叠：正在播放右缘 {nowRect.Right:F1} / 队列左缘 {queueRect.Left:F1}");
            Assert.Equal(332d, queueRect.Width, 1);
            Rect coverRect = RectIn(cover, window);
            AssertInside(coverRect, nowRect, "重新停靠后的封面");
            Assert.True(coverRect.Width >= 280, $"重新停靠后封面仅 {coverRect.Width:F1}px");

            // 再次展开侧栏：回到抽屉模式，队列默认收起（不沿用刚才的停靠可见状态），开关重新出现。
            nav.IsPaneOpen = true;
            for (int i = 0; i < 3; i++) Arrange(window, 900d, 640d);
            Assert.False(queue.IsVisible, "回到抽屉模式后队列应默认收起");
            Assert.True(toggle.IsVisible, "回到抽屉模式后应重新显示队列开关");
            Assert.False(scrim.IsVisible);
            Assert.Equal(L.T("Pages.Music.Queue.Show", "打开播放队列"), ToolTip.GetTip(toggle));
            nowRect = RectIn(now, window);
            AssertInside(nowRect, windowRect, "回到抽屉模式后的正在播放卡");
            Assert.True(nowRect.Width >= 640, $"抽屉模式下正在播放应独占宽度，实际 {nowRect.Width:F1}px");
            coverRect = RectIn(cover, window);
            AssertInside(coverRect, nowRect, "回到抽屉模式后的封面");

            // 再次打开仍可用。
            Click(window, toggle);
            Assert.True(queue.IsVisible);
            Assert.True(scrim.IsVisible);
            AssertInside(RectIn(queue, window), windowRect, "再次打开的抽屉");
        }));
    }

    // ---------------- 行为保持 ----------------

    [Fact]
    public void Minimum_size_keeps_controls_clickable_and_lyrics_slot_aligned()
    {
        HeadlessUi.Run(() => OpenAt(980d, 640d, true, "980x640-expanded-actions", (view, window, plan) =>
        {
            var now = Named<NekoCard>(view, "NowPane");
            var cover = Named<Border>(view, "NowCoverHost");
            var lyrics = Named<Border>(view, "LyricsHost");
            var lyricsButton = Named<Button>(view, "LyricsButton");
            var mode = Named<Button>(view, "ModeButton");
            var mute = Named<Button>(view, "MuteButton");
            var trackList = Named<ListBox>(view, "TrackList");
            var settings = MusicService.Instance.Settings;
            Rect nowRect = RectIn(now, window);

            // 歌词：与封面共用插槽尺寸；点歌词键切换后仍完整落在卡片内。
            Rect coverRect = RectIn(cover, window);
            Click(window, lyricsButton);
            Assert.True(lyrics.IsVisible, "点歌词键后歌词面板应可见");
            Assert.False(cover.IsVisible, "歌词显示时封面应隐藏");
            Rect lyricsRect = RectIn(lyrics, window);
            Assert.Equal(coverRect.Width, lyricsRect.Width, 1);
            Assert.Equal(coverRect.Height, lyricsRect.Height, 1);
            Assert.Equal(coverRect.X, lyricsRect.X, 1);
            Assert.Equal(coverRect.Y, lyricsRect.Y, 1);
            AssertInside(lyricsRect, nowRect, "歌词面板");
            Click(window, lyricsButton);
            Assert.True(cover.IsVisible, "再点歌词键应回到封面");
            Assert.False(lyrics.IsVisible);

            // 模式键与静音键在最小尺寸下仍可点击（若被遮挡，点击会落到别的控件上）。
            string oldMode = settings.PlayMode;
            Click(window, mode);
            Assert.NotEqual(oldMode, settings.PlayMode);
            Assert.Equal(MusicPlayMode.Next(oldMode), settings.PlayMode);
            settings.PlayMode = oldMode;
            bool oldMuted = settings.Muted;
            Click(window, mute);
            Assert.NotEqual(oldMuted, settings.Muted);
            // 恢复静音设置（只验证一次点击可达；连续点击同一带 ToolTip 的按钮在无头环境里会被悬浮提示层挡住）。
            settings.Muted = oldMuted;

            // 队列行：点赞心形按钮可点，状态写回 MusicItem 与收藏列表。
            ListBoxItem first = trackList.GetVisualDescendants().OfType<ListBoxItem>()
                .First(i => i.IsEffectivelyVisible);
            MusicItem firstItem = Assert.IsType<MusicItem>(first.DataContext);
            ToggleButton heart = first.GetVisualDescendants().OfType<ToggleButton>().First();
            bool wasFavorite = firstItem.IsFavorite;
            Click(window, heart);
            Assert.NotEqual(wasFavorite, firstItem.IsFavorite);
            Assert.Equal(firstItem.IsFavorite, settings.Favorites.Contains(firstItem.Id));
            firstItem.IsFavorite = wasFavorite;

            // 队列搜索在最小宽度下仍可用：过滤后列表与计数同步。
            var search = Named<TextBox>(view, "SearchBox");
            var count = Named<TextBlock>(view, "TrackCountText");
            search.Text = "Breeze";
            Dispatcher.UIThread.RunJobs();
            WaitFor(() => trackList.ItemCount == 1, 2500);
            Assert.Equal(1, trackList.ItemCount);
            Assert.Equal("1 首歌曲", count.Text);
            search.Text = string.Empty;
            Dispatcher.UIThread.RunJobs();
            WaitFor(() => trackList.ItemCount == TrackCount, 2500);
            Assert.Equal(TrackCount, trackList.ItemCount);
        }));
    }

    [Fact]
    public void Search_rail_opens_the_drawer_when_queue_is_collapsed()
    {
        HeadlessUi.Run(() => OpenAt(860d, 640d, true, "860x640-expanded-search", (view, window, plan) =>
        {
            Assert.True(plan.IsQueueOverlay);
            var queue = Named<NekoCard>(view, "QueuePane");
            var search = Named<TextBox>(view, "SearchBox");
            var nav = Named<NekoSideView>(view, "MusicNav");
            Assert.False(queue.IsVisible);

            NekoSideViewItem railSearch = Named<NekoSideViewItem>(view, "RailSearch");
            nav.SelectedItem = railSearch;
            Dispatcher.UIThread.RunJobs();

            Assert.True(queue.IsVisible, "点侧栏搜索后应打开队列抽屉，搜索框才对用户可见");
            Assert.True(Named<Border>(view, "QueueScrim").IsVisible);
            Assert.Equal(L.T("Pages.Music.Queue.Hide", "收起播放队列"), ToolTip.GetTip(Named<Button>(view, "QueueToggleButton")));
            Assert.NotNull(search.PlaceholderText);
        }));
    }

    // ---------------- 基础设施 ----------------

    /// <summary>在无头 UI 线程上打开音乐页、切到本地来源并等待曲库扫描完成，再校验布局。</summary>
    private void OpenAt(double width, double height, bool sidebarOpen, string label, Action<MusicView, Window, MusicLayoutPlan> verify)
    {
        ViewSmokeTests.Prepare();
        var service = MusicService.Instance;
        var settings = service.Settings;
        var local = LocalSettings.Current;

        var savedSettings = (
            Folders: settings.Folders.ToList(),
            Favorites: settings.Favorites.ToList(),
            FavoriteDetails: settings.FavoriteDetails.ToList(),
            Playlists: settings.Playlists.ToList(),
            Volume: settings.Volume,
            Muted: settings.Muted,
            PlayMode: settings.PlayMode,
            Cookie: settings.NetEaseCookie,
            Nickname: settings.NetEaseNickname);
        var savedLocal = (
            local.MusicSource,
            local.MusicSortOrder,
            local.MusicActivePlaylistId,
            local.LastMusicTrackId,
            local.LastMusicTrackTitle,
            local.LastMusicTrackArtist,
            local.LastMusicPositionSeconds);
        var savedQueue = service.Queue.ToList();
        bool savedAnimations = UiAnimations.Enabled;
        UiAnimations.Enabled = false;
        try
        {
            settings.Folders = new List<string> { _musicDir };
            settings.Favorites = new List<string>();
            settings.FavoriteDetails = new List<MusicFavoriteEntry>();
            settings.Playlists = new List<MusicPlaylist>();
            settings.Volume = 55;
            settings.Muted = false;
            settings.PlayMode = MusicPlayMode.Sequential;
            settings.NetEaseCookie = string.Empty;
            settings.NetEaseNickname = string.Empty;
            local.MusicSource = "local";
            local.MusicSortOrder = "title";
            local.MusicActivePlaylistId = string.Empty;
            local.LastMusicTrackId = string.Empty;
            local.LastMusicTrackTitle = string.Empty;
            local.LastMusicTrackArtist = string.Empty;
            local.LastMusicPositionSeconds = 0;

            var view = new MusicView();
            var window = new Window { Width = width, Height = height, Content = view };
            window.Show();
            var nav = view.FindControl<NekoSideView>("MusicNav")!;
            nav.IsPaneOpen = sidebarOpen;
            Dispatcher.UIThread.RunJobs();
            Arrange(window, width, height);

            var trackList = view.FindControl<ListBox>("TrackList")!;
            WaitFor(() => trackList.ItemCount == TrackCount, 8000);
            nav.IsPaneOpen = sidebarOpen;
            for (int i = 0; i < 3; i++) Arrange(window, width, height);

            var stage = view.FindControl<Grid>("MusicStage")!;
            double navExtent = (nav.IsPaneOpen ? nav.ExpandedWidth : nav.CollapsedWidth) + nav.Margin.Left + nav.Margin.Right;
            MusicLayoutPlan plan = MusicLayout.Compute(stage.Bounds.Width, stage.Bounds.Height, navExtent);
            Assert.True(stage.Bounds.Width > 0 && stage.Bounds.Height > 0, label + ": MusicStage 尚未完成布局");
            verify(view, window, plan);
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
        finally
        {
            UiAnimations.Enabled = savedAnimations;
            settings.Folders = savedSettings.Folders;
            settings.Favorites = savedSettings.Favorites;
            settings.FavoriteDetails = savedSettings.FavoriteDetails;
            settings.Playlists = savedSettings.Playlists;
            settings.Volume = savedSettings.Volume;
            settings.Muted = savedSettings.Muted;
            settings.PlayMode = savedSettings.PlayMode;
            settings.NetEaseCookie = savedSettings.Cookie;
            settings.NetEaseNickname = savedSettings.Nickname;
            local.MusicSource = savedLocal.MusicSource;
            local.MusicSortOrder = savedLocal.MusicSortOrder;
            local.MusicActivePlaylistId = savedLocal.MusicActivePlaylistId;
            local.LastMusicTrackId = savedLocal.LastMusicTrackId;
            local.LastMusicTrackTitle = savedLocal.LastMusicTrackTitle;
            local.LastMusicTrackArtist = savedLocal.LastMusicTrackArtist;
            local.LastMusicPositionSeconds = savedLocal.LastMusicPositionSeconds;
            service.SetQueue(savedQueue);
        }
    }

    private static void Arrange(Window window, double width, double height)
    {
        Dispatcher.UIThread.RunJobs();
        window.Measure(new Size(width, height));
        window.Arrange(new Rect(0, 0, width, height));
        Dispatcher.UIThread.RunJobs();
    }

    private static void WaitFor(Func<bool> condition, int timeoutMs)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Dispatcher.UIThread.RunJobs();
            if (watch.ElapsedMilliseconds > timeoutMs) break;
            Thread.Sleep(15);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(condition(), $"等待条件超时（{timeoutMs}ms）");
    }

    private static T Named<T>(Control root, string name) where T : Control
    {
        T? found = root.FindControl<T>(name);
        if (found is null)
            found = root.GetVisualDescendants().OfType<T>().FirstOrDefault(c => c.Name == name);
        Assert.NotNull(found);
        return found!;
    }

    private static Rect RectIn(Visual control, Visual root)
    {
        Point? origin = control.TranslatePoint(new Point(0, 0), root);
        Assert.NotNull(origin);
        return new Rect(origin!.Value, new Size(control.Bounds.Width, control.Bounds.Height));
    }

    private static void AssertInside(Rect inner, Rect outer, string label, double tolerance = 0.75)
    {
        Assert.True(inner.Width >= 0 && inner.Height >= 0, $"{label}: 尺寸非法 {inner}");
        Assert.True(inner.Left >= outer.Left - tolerance,
            $"{label}: 左缘 {inner.Left:F1} 越出容器左缘 {outer.Left:F1}（{inner} / {outer}）");
        Assert.True(inner.Right <= outer.Right + tolerance,
            $"{label}: 右缘 {inner.Right:F1} 越出容器右缘 {outer.Right:F1}（{inner} / {outer}）");
        Assert.True(inner.Top >= outer.Top - tolerance,
            $"{label}: 上缘 {inner.Top:F1} 越出容器上缘 {outer.Top:F1}（{inner} / {outer}）");
        Assert.True(inner.Bottom <= outer.Bottom + tolerance,
            $"{label}: 下缘 {inner.Bottom:F1} 越出容器下缘 {outer.Bottom:F1}（{inner} / {outer}）");
    }

    private static void Click(Window window, Control control)
    {
        Point? center = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window);
        Assert.NotNull(center);
        window.MouseDown(center!.Value, MouseButton.Left);
        window.MouseUp(center.Value, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private static void Shot(Window window, string name)
    {
        string? directory = Environment.GetEnvironmentVariable("MOFU_MUSIC_SHOTS");
        if (string.IsNullOrWhiteSpace(directory)) return;
        Directory.CreateDirectory(directory);
        Dispatcher.UIThread.RunJobs();
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        frame!.Save(Path.Combine(directory, name + ".png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
    }
}
