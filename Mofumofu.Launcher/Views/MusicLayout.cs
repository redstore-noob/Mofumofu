using System;

namespace Mofumofu.Launcher.Views;

/// <summary>播放队列在音乐页里的摆放方式：宽/中屏停靠在右侧，极窄时收进覆盖抽屉。</summary>
public enum MusicQueuePlacement
{
    /// <summary>停靠在第三列，与正在播放并排。</summary>
    Docked,

    /// <summary>默认隐藏，由「播放队列」按钮以浮层抽屉呼出，避免把正在播放挤到不可用。</summary>
    Overlay,
}

/// <summary>
/// 音乐页一次布局计算的全部输出：队列列宽、正在播放卡片的内边距、封面/歌词尺寸、
/// 字号与各段间距。纯值对象，方便无头测试与直接断言。
/// </summary>
public readonly record struct MusicLayoutPlan(
    MusicQueuePlacement QueuePlacement,
    double QueueWidth,
    double QueueGap,
    double NowPaddingX,
    double NowPaddingY,
    double CoverSize,
    double TitleFontSize,
    double MetaFontSize,
    double PlayButtonSize,
    double TransportButtonSize,
    double TopActionSize,
    double TransportSpacing,
    double HeroMarginTop,
    double HeroMarginBottom,
    double ProgressMarginTop,
    double TransportMarginTop,
    double VolumeMarginTop,
    double LyricsPadding)
{
    public bool IsQueueDocked => QueuePlacement == MusicQueuePlacement.Docked;

    public bool IsQueueOverlay => QueuePlacement == MusicQueuePlacement.Overlay;
}

/// <summary>
/// 音乐播放器的响应式布局规则。核心取舍：
/// 1. 队列始终按剩余宽度取 304 / 332 / 360 三档，而不是固定 332；
/// 2. 剩余宽度不足 <see cref="MinDockedRemaining"/> 时改为覆盖抽屉，正在播放独占整行；
/// 3. 正在播放卡片内部所有尺寸/间距按栏宽与舞台高度分档，封面与歌词同步缩放，
///    高度不足时先压间距与控件尺寸，保证进度条与音量条始终留在卡片内。
/// 所有常量都在这里，视图只负责应用，测试可以直接断言计算结果。
/// </summary>
public static class MusicLayout
{
    /// <summary>正在播放与队列之间的横向间隔（也是停靠时队列的左外边距）。</summary>
    public const double QueueGap = 12d;

    /// <summary>剩余宽度（扣掉侧栏后）低于该值时，三栏不再并排，队列改为抽屉。</summary>
    public const double MinDockedRemaining = 660d;

    public const double WideRemaining = 1040d;
    public const double MediumRemaining = 820d;
    public const double WideQueueWidth = 360d;
    public const double MediumQueueWidth = 332d;
    public const double CompactQueueWidth = 304d;
    public const double OverlayQueueMinWidth = 280d;
    public const double OverlayQueueMaxWidth = 360d;
    public const double MaxCover = 328d;

    /// <summary>舞台高度分档：足够高时使用舒展间距，偏矮时收紧间距与按钮。</summary>
    public const double RoomyStageHeight = 700d;
    public const double CompactStageHeight = 570d;

    /// <summary>默认设计尺寸下的计划（未布局前的兜底，和旧版尺寸保持接近）。</summary>
    public static MusicLayoutPlan Default { get; } = Compute(1400d, 820d, 252d);

    /// <param name="stageWidth">音乐页内容区（MusicStage）的实际宽度，含音乐页自己的侧栏。</param>
    /// <param name="stageHeight">MusicStage 的实际高度，不含页头。</param>
    /// <param name="navExtent">音乐页侧栏占用宽度：展开 236 / 收起 56 再加 16 右边距。</param>
    public static MusicLayoutPlan Compute(double stageWidth, double stageHeight, double navExtent)
    {
        double width = double.IsFinite(stageWidth) && stageWidth > 0 ? stageWidth : 0d;
        double height = double.IsFinite(stageHeight) && stageHeight > 0 ? stageHeight : 0d;
        double nav = double.IsFinite(navExtent) && navExtent > 0 ? navExtent : 0d;
        double remaining = Math.Max(0d, width - nav);

        bool overlay = remaining < MinDockedRemaining;
        double queueWidth;
        if (overlay)
        {
            queueWidth = Math.Clamp(remaining - 32d, OverlayQueueMinWidth, OverlayQueueMaxWidth);
            queueWidth = Math.Min(queueWidth, remaining);
        }
        else if (remaining >= WideRemaining)
        {
            queueWidth = WideQueueWidth;
        }
        else if (remaining >= MediumRemaining)
        {
            queueWidth = MediumQueueWidth;
        }
        else
        {
            queueWidth = CompactQueueWidth;
        }

        double nowWidth = overlay ? remaining : Math.Max(0d, remaining - queueWidth - QueueGap);
        double padX = nowWidth >= 640d ? 32d : nowWidth >= 430d ? 28d : nowWidth >= 320d ? 22d : 16d;
        double innerWidth = Math.Max(0d, nowWidth - 2d * padX);

        double padY;
        double title;
        double meta;
        double play;
        double transport;
        double top;
        double transportSpacing;
        double heroTop;
        double heroBottom;
        double progressTop;
        double transportTop;
        double volumeTop;
        double titleBlock;
        double sliderHeight;
        const double volumeHeight = 32d;
        double safety;

        if (height >= RoomyStageHeight)
        {
            padY = 22d;
            title = 26d;
            meta = 13d;
            play = 58d;
            transport = 38d;
            top = 36d;
            transportSpacing = 10d;
            heroTop = 10d;
            heroBottom = 14d;
            progressTop = 14d;
            transportTop = 10d;
            volumeTop = 10d;
            titleBlock = 58d;
            sliderHeight = 28d;
            safety = 10d;
        }
        else if (height >= CompactStageHeight)
        {
            padY = 18d;
            title = 24d;
            meta = 12.5d;
            play = 52d;
            transport = 36d;
            top = 34d;
            transportSpacing = 8d;
            heroTop = 8d;
            heroBottom = 10d;
            progressTop = 10d;
            transportTop = 8d;
            volumeTop = 8d;
            titleBlock = 54d;
            sliderHeight = 26d;
            safety = 8d;
        }
        else
        {
            padY = 12d;
            title = 22d;
            meta = 12d;
            play = 46d;
            transport = 32d;
            top = 32d;
            transportSpacing = 6d;
            heroTop = 6d;
            heroBottom = 8d;
            progressTop = 8d;
            transportTop = 6d;
            volumeTop = 6d;
            titleBlock = 50d;
            sliderHeight = 24d;
            safety = 6d;
        }

        // 封面/歌词是正方形：横向不超过卡片内容宽，纵向不超过扣除所有文字行与间距后的剩余高度。
        double reserve = 2d * padY + top + heroTop + heroBottom + titleBlock + progressTop + sliderHeight
                         + transportTop + play + volumeTop + volumeHeight + safety;
        double heightLimited = Math.Max(0d, height - reserve);
        double cover = Math.Clamp(Math.Min(innerWidth, heightLimited), 0d, MaxCover);

        return new MusicLayoutPlan(
            overlay ? MusicQueuePlacement.Overlay : MusicQueuePlacement.Docked,
            queueWidth,
            QueueGap,
            padX,
            padY,
            cover,
            title,
            meta,
            play,
            transport,
            top,
            transportSpacing,
            heroTop,
            heroBottom,
            progressTop,
            transportTop,
            volumeTop,
            cover >= 260d ? 14d : 10d);
    }
}
