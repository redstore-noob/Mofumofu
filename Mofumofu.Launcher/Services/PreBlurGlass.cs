using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Services.Wallpaper;
using MofuCore.Log;
using NekoUI.Controls;

namespace Mofumofu.Launcher.Services;

/// <summary>
/// 「预模糊底图」毛玻璃：把窗口背景（壁纸 + 渐变 + 光斑）预渲染成一张已经模糊好的位图，
/// 卡片按自己在窗口里的位置去采样这张图，替代 Avalonia 的 <c>BackdropEffect</c>——
/// 后者每一帧都要把卡片背后的区域重新截一张、再重算高斯模糊。
///
/// 为什么值得：设置页两张卡加起来 1.27M 设备像素的 backdrop，滚动时每帧要多花约 10 ms CPU，
/// 帧时间被顶到 25 ms（≈36 fps）；换成预模糊底图后，同一滚动位置的抓帧与原版逐像素一致，
/// 帧时间回到 16.7 ms，CPU 每帧从 19.6 ms 降到 8~10 ms。
///
/// 只在「快照与原生 backdrop 完全等价」时才启用，任何一条不满足就保持原生毛玻璃：
/// - 背景在一次运行内不变：图片、启动轮换、关闭壁纸都行；真正的轮播与视频壁纸不行；
/// - 卡片必须在 <c>PageHost</c> 的页面里，且从卡片到宿主之间没有任何半透明 / 不透明底色、
///   特效或嵌套卡片——否则 backdrop 不只是壁纸，采样快照就不是同一个画面；
/// - 预模糊贴图已经构建完成（构建永远在渲染之后的后台优先级里做，不挡输入）。
///
/// 采样用位图笔刷的 <see cref="ImageBrush.DestinationRect"/> 平移，不改布局：滚动时每帧只写一次
/// 笔刷矩形，实测与「完全关掉毛玻璃」的帧时间持平。
/// </summary>
public static class PreBlurGlass
{
    /// <summary>快照与窗口 / 设置对不上时的重建代次。壁纸、主题、透明度变化都会推它。</summary>
    private static int _revision;

    private static readonly ConditionalWeakTable<Window, Snapshot> Snapshots = new();
    private static readonly HashSet<Window> SnapshotWindows = [];
    private static readonly List<CardGlass> Cards = [];

    // 普通 Border 做的玻璃面（Border.card / card-soft / stat-card / ComboBox 字段模糊层等）：
    // 它们没有 NekoCard 模板里的玻璃层，改用「预模糊位图 + 原底色」合成的 DrawingBrush 直接替换 Background，
    // 准入条件与 NekoCard 相同（只有 backdrop 就是壁纸时才启用）。
    private static readonly List<BorderGlass> GlassBorders = [];
    private static readonly List<WeakReference<Border>> BorderCandidates = [];
    private static readonly ConditionalWeakTable<Border, object> WatchedBorders = new();

    // 见过但还没启用的卡片：快照构建完成之后要回头重新求值，否则它们会一直停在原生毛玻璃上。
    private static readonly List<WeakReference<NekoCard>> Candidates = [];
    private static readonly HashSet<Window> Building = [];

    private static bool _offsetUpdateQueued;
    private static bool _updateAllOffsets;
    private static readonly HashSet<ScrollViewer> PendingScrolls = [];
    private static bool _hooked;

    // 开场动画（NekoWindow 210 ms 缩放淡入）期间暂缓构建：一次快照是 UI 线程同步 60–100 ms 的
    // 渲染 + 模糊，和开场动画抢同一段帧；延后到动画结束、卡片先继续用原生毛玻璃（画面等价）。
    private static bool _holdBuilds;
    private static long _deferBuildUntilTicks;
    private static bool _drainScheduled;
    private static readonly List<WeakReference<Window>> DeferredBuildWindows = [];

    // 尺寸 / DPI 变了，快照的采样坐标就全错了，必须重建。
    private static readonly HashSet<Window> SizedWindows = [];

    /// <summary>
    /// 预模糊贴图只对「一次运行内不会变的背景」成立。
    /// 图片 / 启动轮换都是一张固定的图；只有真正的轮播（多张 + 定时器）会让快照过期。
    /// </summary>
    public static bool IsStaticWallpaper()
    {
        WallpaperService service = WallpaperService.Instance;
        if (!service.IsEnabled) return true;

        // 视频壁纸画在独立窗口里，主窗口采样不到；就算能采样，背景也一直在动。
        if (!service.UsesInAppSurface) return false;

        if (service.Settings.Mode != WallpaperModes.Slideshow) return true;
        return service.Images.Count <= 1;
    }

    /// <summary>
    /// 首帧之后提前把快照做出来：构建是同步渲染 + 模糊（实测 ~87 ms），
    /// 放在真正打开设置页那一下会吃掉一帧；放到启动后的空闲里就看不见。
    /// </summary>
    public static void Prewarm(Window window)
    {
        // OreUI / 游戏会话 / 关闭毛玻璃时没必要在启动空闲时渲染并模糊一张底图。
        if (ThemeManager.IsOreUI) return;
        if (!IsStaticWallpaper()) return;
        if (!GlassEffects.BlurActive) return;
        RequestBuild(window);
    }

    /// <summary>
    /// 开场动画期间暂缓构建：<paramref name="duration"/> 内被要求构建的窗口先登记下来，
    /// 到点后自动补建一次。期间卡片保持原生毛玻璃，画面与预模糊底图等价，不会缺玻璃。
    /// </summary>
    /// <summary>首帧还没渲染出来前先扣住构建（没有到期时间），由 <see cref="DeferBuildFor"/> 在首帧后放行并计时。</summary>
    public static void HoldBuilds() => _holdBuilds = true;

    public static void DeferBuildFor(TimeSpan duration)
    {
        _holdBuilds = false;
        if (duration <= TimeSpan.Zero) return;
        long until = Stopwatch.GetTimestamp() + (long)(duration.TotalSeconds * Stopwatch.Frequency);
        bool extend = until > _deferBuildUntilTicks;
        if (extend) _deferBuildUntilTicks = until;
        ScheduleDrain();
    }

    // 排空计时器只有一把：计时器可能比 Stopwatch 到点早一两毫秒（系统计时器粒度），
    // 回调若直接 return 就再也没人唤醒登记过的窗口，快照会永远缺一张。到点前醒来时按剩余时间续上一次。
    private static void ScheduleDrain()
    {
        if (_drainScheduled) return;

        long remainingTicks = _deferBuildUntilTicks - Stopwatch.GetTimestamp();
        if (remainingTicks <= 0)
        {
            DrainDeferred();
            return;
        }

        _drainScheduled = true;
        TimeSpan wait = TimeSpan.FromSeconds((double)remainingTicks / Stopwatch.Frequency);
        DispatcherTimer.RunOnce(() =>
        {
            _drainScheduled = false;
            if (_holdBuilds) return;
            if (Stopwatch.GetTimestamp() < _deferBuildUntilTicks)
            {
                ScheduleDrain();
                return;
            }

            DrainDeferred();
        }, wait);
    }

    private static void DrainDeferred()
    {
        List<Window> windows = [];
        foreach (WeakReference<Window> reference in DeferredBuildWindows)
        {
            if (reference.TryGetTarget(out Window? window) && !windows.Contains(window)) windows.Add(window);
        }

        DeferredBuildWindows.Clear();
        foreach (Window window in windows) RequestBuild(window);
    }

    /// <summary>壁纸 / 主题 / 透明度变了：作废所有快照，下次求值时重建。</summary>
    public static void Invalidate()
    {
        _revision++;
        ReevaluateAll();
    }

    /// <summary>
    /// 窗口尺寸 / DPI 变了：准入条件没有变化，只需要换一张新快照。
    /// 已接管的玻璃面先退回原生 backdrop，再为已知窗口排一次重建；重建完成后统一重新求值。
    /// 不遍历停用页与结构性被拒的候选表，避免拖拽缩放时每来一次 SizeChanged 就重走一遍全部求值。
    /// </summary>
    private static void InvalidateForSize()
    {
        _revision++;

        for (int i = Cards.Count - 1; i >= 0; i--)
        {
            Disable(Cards[i].Card);
        }

        for (int i = GlassBorders.Count - 1; i >= 0; i--)
        {
            DisableBorder(GlassBorders[i], restoreNative: true);
        }

        List<Window> windows = [];
        foreach (Window window in SizedWindows)
        {
            if (!windows.Contains(window)) windows.Add(window);
        }

        foreach (Window window in windows) RequestBuild(window);
    }

    /// <summary>当前持有预模糊快照的窗口数（测试用于确认游戏会话挂起后位图已释放）。</summary>
    internal static int SnapshotCount => SnapshotWindows.Count;

    /// <summary>
    /// 游戏会话开始：立刻把所有已接管的玻璃面退回原背景（不重建快照），再释放预模糊位图占用的内存。
    /// 候选表保留；会话结束、毛玻璃恢复后由 `EvaluateTree` 重新求值并按需重建。
    /// </summary>
    public static void Suspend()
    {
        for (int i = Cards.Count - 1; i >= 0; i--)
        {
            Disable(Cards[i].Card);
        }

        for (int i = GlassBorders.Count - 1; i >= 0; i--)
        {
            DisableBorder(GlassBorders[i], restoreNative: false);
        }

        ReleaseSnapshots();
    }

    private static void ReleaseSnapshots()
    {
        foreach (Window window in SnapshotWindows)
        {
            if (Snapshots.TryGetValue(window, out Snapshot? snapshot)) snapshot?.Dispose();
            Snapshots.Remove(window);
        }

        SnapshotWindows.Clear();
    }

    /// <summary>
    /// 对一棵子树里所有卡片重新求值：能走预模糊底图就走，不能就走回原生 backdrop。
    /// 由 <see cref="GlassEffects"/> 在套完毛玻璃之后调用，保证两边不会互相覆盖。
    /// </summary>
    public static void EvaluateTree(Visual root)
    {
        Hook();

        if (root is NekoCard rootCard) Evaluate(rootCard);
        if (root is Border rootBorder) EvaluateBorder(rootBorder);

        try
        {
            foreach (Visual visual in root.GetVisualDescendants())
            {
                if (visual is NekoCard card) Evaluate(card);
                else if (visual is Border border) EvaluateBorder(border);
            }
        }
        catch
        {
            // 遍历期间视觉树被改（页面正在销毁）时直接跳过，下次挂载会重新求值。
        }
    }

    /// <summary>卡片每次挂进视觉树都求值一次：新分栏、动态小组件不需要各自的页面来通知。</summary>
    private static void Hook()
    {
        if (_hooked) return;
        _hooked = true;

        NekoGlass.CardAttached += Evaluate;
        NekoGlass.CardDetached += OnCardDetached;
        WallpaperService.Instance.Changed += Invalidate;
        // 深浅主题切换会改窗口背景（渐变底 / 泛光）的实际像素；快照必须作废重建，否则卡片背后还是旧主题的画面。
        ThemeManager.ThemeChanged += Invalidate;
    }

    private static void Evaluate(NekoCard card)
    {
        // 玻璃本来就没开（OreUI / 用户关闭毛玻璃 / 采样不到背景）：不记进候选表，也不去扫窗口树，
        // 免得 OreUI 下每次深浅切换都把所有卡片重新定位一遍。
        if (!GlassEffects.BlurActive)
        {
            Disable(card);
            return;
        }

        Remember(card);

        Window? window = TopLevel.GetTopLevel(card) as Window;
        if (window is null)
        {
            Disable(card);
            return;
        }

        // 沿卡片自身祖先链找 PageHost（O(深度)），而不是对每张卡都遍历整棵窗口视觉树（O(全窗口节点数)）。
        // IsEligible 本就要求 PageHost 是卡片的祖先，语义一致但复杂度从平方级降为线性。
        Panel? host = FindPageHostForVisual(card);
        if (host is null)
        {
            Disable(card);
            return;
        }

        if (IsEligible(card, host) is { } reason)
        {
            NoteReject(reason);
            Disable(card);
            return;
        }

        if (!TryGetSnapshot(window, out Snapshot snapshot))
        {
            Disable(card);
            return;
        }

        if (card.GlassBackdropLayer is not { } layer) return;

        CardGlass? link = Find(card);
        if (link is null)
        {
            link = new CardGlass(card);
            Cards.Add(link);
        }

        link.Snapshot = snapshot;
        layer.Background = link.Brush;
        layer.IsVisible = true;

        // 原生 backdrop 必须摘掉，否则同一块玻璃会算两遍。
        if (card.BackgroundEffect is not null) card.BackgroundEffect = null;

        link.AttachScroll();
        WatchSize(window);
        RequestOffsetUpdate();
    }

    /// <summary>
    /// 普通 Border 玻璃面求值：只在「它本来就是 GlassEffects 套上的毛玻璃面，且 backdrop 只含壁纸」时接管。
    /// 不符合任何一条就保持原生毛玻璃，不改变 GlassEffects 已经做好的状态。
    /// </summary>
    private static void EvaluateBorder(Border border)
    {
        // NekoCard 模板自己的两层由卡片属性管理。
        if (border.Name is "PART_BorderCard" or "PART_GlassBackdrop") return;

        BorderGlass? link = FindBorder(border);
        if (!GlassEffects.BlurActive)
        {
            if (link is not null) DisableBorder(link, restoreNative: false);
            RemoveBorderCandidate(border);
            return;
        }

        // 已接管的 Border 也继续跟踪：即使这次因祖先底色 / 动态壁纸被拒，之后条件恢复还能重新接管。
        bool hasNativeGlass = border.BackdropEffect is not null || link is not null;
        if (!hasNativeGlass) return;

        Window? window = TopLevel.GetTopLevel(border) as Window;
        if (window is null)
        {
            if (link is not null) DisableBorder(link, restoreNative: false);
            RemoveBorderCandidate(border);
            return;
        }

        Panel? host = FindPageHostForVisual(border);
        List<IBrush> ancestorTints = [];
        string? reject = host is null
            ? "不在 PageHost 页面里"
            : IsEligibleBorder(border, host, out ancestorTints);
        if (reject is not null)
        {
            // 嵌套玻璃 / 祖先有底色 / 不在页面里：交回原生 backdrop。
            // 带原生玻璃的 Border 仍然记进候选表：外层玻璃先接管后，内层会在这里重新求值并通过；
            // 页面离树时由 DetachedFromVisualTree 移出。
            if (hasNativeGlass)
            {
                WatchBorder(border);
                RememberBorder(border);
            }
            else
            {
                RemoveBorderCandidate(border);
            }

            if (link is not null) DisableBorder(link, restoreNative: true);
            return;
        }

        if (!TryGetSnapshot(window, out Snapshot snapshot))
        {
            // 快照还没好：先保持原生毛玻璃，等快照构建完成后回头求值。
            if (link is not null) DisableBorder(link, restoreNative: true);
            WatchBorder(border);
            RememberBorder(border);
            return;
        }

        ApplyBorder(border, window, snapshot, ancestorTints);
    }

    private static void ApplyBorder(Border border, Window window, Snapshot snapshot, List<IBrush> ancestorTints)
    {
        BorderGlass? link = FindBorder(border);
        if (link is null)
        {
            link = new BorderGlass(border) { OriginalBackground = border.Background };
            GlassBorders.Add(link);
            WatchBorder(border);
        }

        // 已接管的 Border 留在候选表里：主题 / 壁纸 / 尺寸变化（Invalidate）时重新求值。
        RememberBorder(border);

        bool changed = !ReferenceEquals(link.Snapshot, snapshot) || !SameBrushes(link.AncestorTints, ancestorTints);
        link.Snapshot = snapshot;
        if (changed)
        {
            link.LastSource = null;

            // 玻璃层顺序（从下到上）：预模糊壁纸 → 外层预模糊玻璃的底色（嵌套时）→ 自己的底色。
            var rect = new Rect(0, 0, snapshot.Width, snapshot.Height);
            var geometry = new RectangleGeometry(rect);
            link.ImageDrawing.ImageSource = snapshot.Image;
            link.ImageDrawing.Rect = rect;
            link.TintDrawing.Brush = link.OriginalBackground;
            link.TintDrawing.Geometry = geometry;

            link.Group.Children.Clear();
            link.Group.Children.Add(link.ImageDrawing);
            foreach (IBrush tint in ancestorTints)
            {
                link.Group.Children.Add(new GeometryDrawing { Brush = tint, Geometry = geometry });
            }

            link.Group.Children.Add(link.TintDrawing);

            link.AncestorTints.Clear();
            link.AncestorTints.AddRange(ancestorTints);
        }

        link.Applied = true;

        // 原生 backdrop 必须摘掉，否则同一块玻璃会算两遍。
        if (border.BackdropEffect is not null) border.BackdropEffect = null;
        if (!ReferenceEquals(border.Background, link.Brush)) border.Background = link.Brush;

        link.AttachScroll();
        WatchSize(window);
        RequestOffsetUpdate();
    }

    private static void DisableBorder(BorderGlass link, bool restoreNative)
    {
        Border border = link.Border;
        link.DetachScroll();
        GlassBorders.Remove(link);
        link.Applied = false;
        link.Snapshot = null;
        link.LastSource = null;

        if (ReferenceEquals(border.Background, link.Brush))
        {
            border.Background = link.OriginalBackground;
        }

        if (!GlassEffects.BlurActive)
        {
            if (border.BackdropEffect is not null) border.BackdropEffect = null;
            return;
        }

        if (restoreNative) GlassEffects.RestoreNativeBlur(border);
    }

    private static void WatchBorder(Border border)
    {
        WatchedBorders.GetValue(border, static watched =>
        {
            watched.AttachedToVisualTree += (_, _) => EvaluateBorder(watched);
            watched.DetachedFromVisualTree += (_, _) =>
            {
                RemoveBorderCandidate(watched);
                if (FindBorder(watched) is { } link) DisableBorder(link, restoreNative: true);
            };
            return new object();
        });
    }

    private static BorderGlass? FindBorder(Border border)
    {
        foreach (BorderGlass link in GlassBorders)
        {
            if (ReferenceEquals(link.Border, border)) return link;
        }

        return null;
    }

    private static void RememberBorder(Border border)
    {
        for (int i = BorderCandidates.Count - 1; i >= 0; i--)
        {
            if (!BorderCandidates[i].TryGetTarget(out Border? known))
            {
                BorderCandidates.RemoveAt(i);
                continue;
            }

            if (ReferenceEquals(known, border)) return;
        }

        BorderCandidates.Add(new WeakReference<Border>(border));
    }

    private static void RemoveBorderCandidate(Border border)
    {
        for (int i = BorderCandidates.Count - 1; i >= 0; i--)
        {
            if (!BorderCandidates[i].TryGetTarget(out Border? known) || ReferenceEquals(known, border))
            {
                BorderCandidates.RemoveAt(i);
            }
        }
    }

    private static void Disable(NekoCard card)
    {
        CardGlass? link = Find(card);
        if (link is null) return;

        link.DetachScroll();
        Cards.Remove(link);

        if (card.GlassBackdropLayer is { } layer)
        {
            layer.Background = null;
            layer.IsVisible = false;
        }

        // 交回原生毛玻璃：半径与 <see cref="GlassEffects"/> 保持一致。
        if (GlassEffects.BlurActive && card.BlurRadius > 0 &&
            (card.BackgroundEffect is not BlurEffect blur || Math.Abs(blur.Radius - card.BlurRadius) > 0.01))
        {
            card.BackgroundEffect = new BlurEffect { Radius = card.BlurRadius };
        }
    }

    private static void WatchSize(Window window)
    {
        if (!SizedWindows.Add(window)) return;

        window.SizeChanged += (_, _) => InvalidateForSize();
        window.ScalingChanged += (_, _) => InvalidateForSize();
        window.Closed += (_, _) =>
        {
            if (Snapshots.TryGetValue(window, out Snapshot? snapshot)) snapshot?.Dispose();
            Snapshots.Remove(window);
            SnapshotWindows.Remove(window);
            SizedWindows.Remove(window);
        };
    }

    private static void OnCardDetached(NekoCard card)
    {
        // 离树（含窗口关闭）时同步移出候选表：重新挂上会走 CardAttached -> Evaluate 重新登记，
        // 避免候选表在长时间运行里堆积大量已关闭窗口的卡片。
        for (int i = Candidates.Count - 1; i >= 0; i--)
        {
            if (!Candidates[i].TryGetTarget(out NekoCard? target) || ReferenceEquals(target, card))
            {
                Candidates.RemoveAt(i);
            }
        }

        if (Find(card) is not { } link) return;

        link.DetachScroll();
        Cards.Remove(link);

        // 卡片离树时把玻璃层收干净：重新挂上会走一次求值，不该留着上次的笔刷。
        if (card.GlassBackdropLayer is { } layer)
        {
            layer.Background = null;
            layer.IsVisible = false;
        }
    }

    private static CardGlass? Find(NekoCard card)
    {
        foreach (CardGlass link in Cards)
        {
            if (ReferenceEquals(link.Card, card)) return link;
        }

        return null;
    }

    private static void Remember(NekoCard card)
    {
        for (int i = Candidates.Count - 1; i >= 0; i--)
        {
            if (!Candidates[i].TryGetTarget(out NekoCard? known))
            {
                Candidates.RemoveAt(i);
                continue;
            }

            if (ReferenceEquals(known, card)) return;
        }

        Candidates.Add(new WeakReference<NekoCard>(card));
    }

    /// <summary>快照 / 壁纸变化之后回头求值：包括上次因为「还没有快照」而被拒的卡片与 Border。</summary>
    private static void ReevaluateAll()
    {
        for (int i = Candidates.Count - 1; i >= 0; i--)
        {
            if (!Candidates[i].TryGetTarget(out NekoCard? card))
            {
                Candidates.RemoveAt(i);
                continue;
            }

            Evaluate(card);
        }

        // 先把仍然存活的 Border 候选复制出来：EvaluateBorder 会增删候选表（启用后移除、离树移除）。
        List<Border> borders = [];
        for (int i = BorderCandidates.Count - 1; i >= 0; i--)
        {
            if (!BorderCandidates[i].TryGetTarget(out Border? border))
            {
                BorderCandidates.RemoveAt(i);
                continue;
            }

            if (!borders.Contains(border)) borders.Add(border);
        }

        // 两遍：内层玻璃依赖外层先接管（外层先接管后，内层才看得到它的预模糊底色链）。
        foreach (Border border in borders) EvaluateBorder(border);
        foreach (Border border in borders) EvaluateBorder(border);
    }

    /// <summary>
    /// 把采样矩形挪到各个玻璃面当前的位置：笔刷坐标是控件本地坐标，
    /// <c>all</c> 为 false 时只更新挂在本次滚动容器里的玻璃面——停用页（保留挂载）的卡片
    /// 不会跟着刷新，笔刷矩形没变时也不重复写，避免每帧白白作废停用页的渲染。
    /// </summary>
    private static void UpdateOffsets(bool all, HashSet<ScrollViewer>? scrolls)
    {
        for (int i = Cards.Count - 1; i >= 0; i--)
        {
            CardGlass link = Cards[i];
            NekoCard card = link.Card;
            if (card.GlassBackdropLayer is not { IsVisible: true } || link.Snapshot is not { } snapshot)
            {
                continue;
            }

            if (!all && (scrolls is null || !link.Touches(scrolls))) continue;

            if (TopLevel.GetTopLevel(card) is not Window window)
            {
                Disable(card);
                continue;
            }

            Point? position = card.TranslatePoint(default, window);
            if (position is null) continue;

            RelativeRect rect = CreateDestinationRect(position.Value, snapshot.Width, snapshot.Height);
            if (link.LastDestination is { } last && last.Unit == rect.Unit && last.Rect == rect.Rect) continue;
            link.LastDestination = rect;
            link.Brush.DestinationRect = rect;
        }

        for (int i = GlassBorders.Count - 1; i >= 0; i--)
        {
            BorderGlass link = GlassBorders[i];
            if (!link.Applied || link.Snapshot is not { } snapshot) continue;

            if (!all && (scrolls is null || !link.Touches(scrolls))) continue;

            if (TopLevel.GetTopLevel(link.Border) is not Window window)
            {
                DisableBorder(link, restoreNative: false);
                continue;
            }

            Point? position = link.Border.TranslatePoint(default, window);
            if (position is null) continue;

            double width = link.Border.Bounds.Width;
            double height = link.Border.Bounds.Height;
            if (width < 1 || height < 1) continue;

            var source = new RelativeRect(position.Value.X, position.Value.Y, width, height, RelativeUnit.Absolute);
            if (link.LastSource is { } last && last.Unit == source.Unit && last.Rect == source.Rect) continue;
            link.LastSource = source;
            link.Brush.SourceRect = source;
        }
    }

    /// <summary>
    /// 笔刷的采样矩形：卡片本地坐标里，把壁纸原点平移到 -卡片屏幕坐标，
    /// 卡片位置上的那一点采样到的就是它背后真正的壁纸像素。
    /// </summary>
    internal static RelativeRect CreateDestinationRect(Point cardPosition, double width, double height) =>
        new(-cardPosition.X, -cardPosition.Y, width, height, RelativeUnit.Absolute);

    /// <summary>同一轮里有多次滚动 / 布局变化时合并成一次，在渲染前写一次笔刷矩形。</summary>
    public static void RequestOffsetUpdate()
    {
        _updateAllOffsets = true;
        ScheduleOffsetUpdate();
    }

    private static void RequestOffsetUpdate(ScrollViewer source)
    {
        if (!_updateAllOffsets) PendingScrolls.Add(source);
        ScheduleOffsetUpdate();
    }

    private static void ScheduleOffsetUpdate()
    {
        if (_offsetUpdateQueued) return;
        _offsetUpdateQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _offsetUpdateQueued = false;
            bool all = _updateAllOffsets;
            _updateAllOffsets = false;
            HashSet<ScrollViewer>? pending = PendingScrolls.Count > 0 ? new HashSet<ScrollViewer>(PendingScrolls) : null;
            PendingScrolls.Clear();
            UpdateOffsets(all, pending);
        }, DispatcherPriority.Render);
    }

    private static Panel? FindPageHostForVisual(Visual visual)
    {
        try
        {
            foreach (Visual ancestor in visual.GetVisualAncestors())
            {
                if (ancestor is Panel { Name: "PageHost" } panel) return panel;
            }
        }
        catch
        {
        }

        return null;
    }

    private static Panel? FindPageHost(Window window)
    {
        try
        {
            foreach (Visual visual in window.GetVisualDescendants())
            {
                if (visual is Panel { Name: "PageHost" } panel) return panel;
            }
        }
        catch
        {
        }

        return null;
    }

    /// <summary>
    /// 这张卡的 backdrop 是不是「只有窗口背景」。
    /// 卡片自己那层 95% 底色在卡片本体上（玻璃层的上层），不算祖先；
    /// 祖先里只要有任何会画进 backdrop 的东西，就退回原生毛玻璃。
    /// </summary>
    private static string? IsEligible(NekoCard card, Panel host)
    {
        // 诊断开关：置 0 时全部退回原生毛玻璃，用来做「同一位置抓帧逐像素对照」。
        if (Environment.GetEnvironmentVariable("MOFU_PREBLUR") == "0") return "诊断开关关闭";

        if (card.BlurRadius <= 0) return "卡片没有模糊半径";
        if (!GlassEffects.BlurActive) return "全局毛玻璃关闭";
        if (!IsStaticWallpaper()) return "壁纸是动态的（轮播 / 视频）";

        bool insideHost = false;
        foreach (Visual ancestor in card.GetVisualAncestors())
        {
            if (ReferenceEquals(ancestor, host))
            {
                insideHost = true;
                break;
            }

            // 卡片里再套卡片：内层采样到的是父卡片的底色，不是壁纸。
            if (ancestor is NekoCard) return "卡片嵌在另一张卡片里";
            if (ancestor.Effect is not null) return "祖先有特效";
            // 祖先的 Opacity 不参与判断：它是整棵子树合成到背景上的比例，
            // 卡片背面的 backdrop 仍然是壁纸，快照照样对得上（停用页、转场淡入都会用到）。

            IBrush? background = ancestor switch
            {
                Border border => border.Background,
                Panel panel => panel.Background,
                TemplatedControl templated => templated.Background,
                _ => null,
            };

            if (background is not null && !IsFullyTransparent(background))
                return "祖先有不透明底色：" + ancestor.GetType().Name;
        }

        return insideHost ? null : "不在 PageHost 页面里";
    }

    /// <summary>
    /// 普通 Border 的准入判定：与卡片同一条原则——从自己到 PageHost 之间没有任何非透明底色、
    /// 特效或嵌套玻璃，否则 backdrop 里混着别的画面，采样快照就不等价。
    /// </summary>
    private static string? IsEligibleBorder(Border border, Panel host, out List<IBrush> ancestorTints)
    {
        ancestorTints = [];
        if (Environment.GetEnvironmentVariable("MOFU_PREBLUR") == "0") return "诊断开关关闭";
        if (!GlassEffects.BlurActive) return "全局毛玻璃关闭";
        if (!IsStaticWallpaper()) return "壁纸是动态的（轮播 / 视频）";

        bool insideHost = false;
        try
        {
            foreach (Visual ancestor in border.GetVisualAncestors())
            {
                if (ReferenceEquals(ancestor, host))
                {
                    insideHost = true;
                    break;
                }

                // 祖先本身也是已接管的预模糊玻璃面：它的底色会画在壁纸快照之上，
                // 子玻璃的 backdrop 就是这层复合画面（再套一层高斯模糊在近不透明的底色上几乎无差），
                // 所以把它的原底色记为额外一层，跟着快照一起采样，画面与原生 backdrop 等价。
                if (ancestor is Border glass && FindBorder(glass) is { Applied: true, OriginalBackground: { } tint })
                {
                    ancestorTints.Add(tint);
                    continue;
                }

                if (ancestor is NekoCard) return "嵌套在卡片里的玻璃面";
                if (ancestor.Effect is not null) return "祖先有特效";

                IBrush? background = ancestor switch
                {
                    Border surface => surface.Background,
                    Panel panel => panel.Background,
                    TemplatedControl templated => templated.Background,
                    _ => null,
                };

                if (background is not null && !IsFullyTransparent(background))
                {
                    string label = ancestor is Control control && control.Name is { Length: > 0 } name
                        ? ancestor.GetType().Name + "#" + name
                        : ancestor is Control styled && styled.Classes.Count > 0
                            ? ancestor.GetType().Name + "." + string.Join('.', styled.Classes)
                            : ancestor.GetType().Name;
                    return "祖先有不透明底色：" + label;
                }
            }
        }
        catch
        {
            return "祖先链不可用";
        }

        if (!insideHost) return "不在 PageHost 页面里";

        // 从最近祖先收集到最远祖先，绘制顺序要反过来（外层在下、内层在上）。
        ancestorTints.Reverse();
        return null;
    }

    private static bool SameBrushes(List<IBrush> left, List<IBrush> right)
    {
        if (left.Count != right.Count) return false;
        for (int i = 0; i < left.Count; i++)
        {
            if (!ReferenceEquals(left[i], right[i])) return false;
        }

        return true;
    }

    private static string _lastReject = string.Empty;

    /// <summary>准入条件的拒绝原因只记一次：同一类原因反复刷日志没有价值，但排查时需要看得到。</summary>
    private static void NoteReject(string reason)
    {
        if (string.Equals(reason, _lastReject, StringComparison.Ordinal)) return;
        _lastReject = reason;
        LogWrite.Write("INFO", "[PreBlurGlass] 保持原生毛玻璃：" + reason);
    }

    private static bool IsFullyTransparent(IBrush brush) =>
        brush is ISolidColorBrush { Color.A: 0 };

    private static bool IsFresh(Snapshot snapshot, Window window)
    {
        double width = window.Bounds.Width;
        double height = window.Bounds.Height;
        double scaling = window.RenderScaling;
        return snapshot.Revision == _revision &&
               Math.Abs(snapshot.Width - width) < 0.5 &&
               Math.Abs(snapshot.Height - height) < 0.5 &&
               Math.Abs(snapshot.Scaling - scaling) < 0.01;
    }

    private static bool TryGetSnapshot(Window window, out Snapshot snapshot)
    {
        if (Snapshots.TryGetValue(window, out Snapshot? existing) && IsFresh(existing, window))
        {
            snapshot = existing;
            return true;
        }

        snapshot = null!;
        if (window.IsVisible) RequestBuild(window);
        return false;
    }

    /// <summary>
    /// 构建放到渲染之后的后台优先级：它是同步渲染 + 模糊，放在输入路径上会看到卡顿。
    /// 构建完成之前卡片继续用原生毛玻璃，两者画面一致，切换没有跳变。
    /// </summary>
    private static void RequestBuild(Window window)
    {
        // 游戏会话挂起 / 关闭毛玻璃期间不构建快照，等恢复后重新求值再按需建。
        if (!GlassEffects.BlurActive) return;

        // 已有当前代次、当前尺寸的快照就不重复构建：按需构建和预热计时器可能先后到达。
        if (Snapshots.TryGetValue(window, out Snapshot? current) && IsFresh(current, window)) return;

        if (_holdBuilds || Stopwatch.GetTimestamp() < _deferBuildUntilTicks)
        {
            bool known = false;
            foreach (WeakReference<Window> reference in DeferredBuildWindows)
            {
                if (reference.TryGetTarget(out Window? pending) && ReferenceEquals(pending, window))
                {
                    known = true;
                    break;
                }
            }

            if (!known) DeferredBuildWindows.Add(new WeakReference<Window>(window));
            // 时间窗已设但排空计时器可能还没挂上（例如首帧前的 HoldBuilds 已被解除），补挂一次。
            if (!_holdBuilds) ScheduleDrain();
            return;
        }

        if (!Building.Add(window)) return;

        Dispatcher.UIThread.Post(() =>
        {
            Building.Remove(window);
            if (!GlassEffects.BlurActive) return;
            if (!window.IsVisible || window.Bounds.Width < 2 || window.Bounds.Height < 2) return;
            if (_holdBuilds || Stopwatch.GetTimestamp() < _deferBuildUntilTicks)
            {
                // 开场动画还没放完：登记到点补建，别在这里同步渲染 + 模糊 60–100 ms。
                DeferredBuildWindows.Add(new WeakReference<Window>(window));
                return;
            }

            Stopwatch watch = Stopwatch.StartNew();
            Snapshot? snapshot = Build(window);
            if (snapshot is null) return;

            if (Snapshots.TryGetValue(window, out Snapshot? previous)) previous.Dispose();
            Snapshots.Remove(window);
            Snapshots.Add(window, snapshot);
            SnapshotWindows.Add(window);

            LogWrite.Write("INFO",
                $"[PreBlurGlass] 预模糊底图 {snapshot.PixelSize.Width}x{snapshot.PixelSize.Height}，" +
                $"用时 {watch.Elapsed.TotalMilliseconds:0.0} ms");

            PerfTrace.Mark("preblur-snapshot");

            // 贴图就绪：把已经挂着原生毛玻璃的卡片换成采样这张图的玻璃层。
            ReevaluateAll();
            RequestOffsetUpdate();
        }, DispatcherPriority.Background);
    }

    private static Snapshot? Build(Window window)
    {
        double width = window.Bounds.Width;
        double height = window.Bounds.Height;
        double scaling = window.RenderScaling;
        if (width < 2 || height < 2 || scaling <= 0) return null;

        var pixelSize = new PixelSize(
            Math.Max(1, (int)Math.Ceiling(width * scaling)),
            Math.Max(1, (int)Math.Ceiling(height * scaling)));
        var dpi = new Vector(96 * scaling, 96 * scaling);

        // 只留窗口背景：把页面内容（包括卡片自己的玻璃层）临时藏起来，
        // 这样快照里的每个像素就是卡片背后真正会有的东西。
        List<Control> hidden = [];
        Panel? host = FindPageHost(window);
        if (host is not null)
        {
            foreach (Control child in host.Children)
            {
                if (child.Opacity <= 0) continue;
                hidden.Add(child);
                child.Opacity = 0;
            }
        }

        try
        {
            using var raw = new RenderTargetBitmap(pixelSize, dpi);
            raw.Render(window);

            var stage = new Border
            {
                Width = width,
                Height = height,
                Background = new ImageBrush(raw) { Stretch = Stretch.Fill },
                Effect = new BlurEffect { Radius = GlassEffects.BlurRadius },
            };
            stage.Measure(new Size(width, height));
            stage.Arrange(new Rect(0, 0, width, height));

            var blurred = new RenderTargetBitmap(pixelSize, dpi);
            blurred.Render(stage);

            return new Snapshot(blurred, pixelSize, scaling, width, height, _revision);
        }
        catch (Exception error)
        {
            LogWrite.Write("WARN", "[PreBlurGlass] 预模糊底图构建失败：" + error.Message);
            return null;
        }
        finally
        {
            foreach (Control child in hidden) child.Opacity = 1;
        }
    }

    private sealed class Snapshot : IDisposable
    {
        public Snapshot(RenderTargetBitmap image, PixelSize pixelSize, double scaling,
            double width, double height, int revision)
        {
            Image = image;
            PixelSize = pixelSize;
            Scaling = scaling;
            Width = width;
            Height = height;
            Revision = revision;
        }

        public RenderTargetBitmap Image { get; }

        public PixelSize PixelSize { get; }

        public double Scaling { get; }

        public double Width { get; }

        public double Height { get; }

        public int Revision { get; }

        public void Dispose() => Image.Dispose();
    }

    /// <summary>一张卡的玻璃层状态：笔刷 + 祖先滚动容器订阅。</summary>
    private sealed class CardGlass
    {
        private readonly List<ScrollViewer> _scrolls = [];

        public CardGlass(NekoCard card)
        {
            Card = card;
            Brush = new ImageBrush { Stretch = Stretch.Fill, TileMode = TileMode.None };
        }

        public NekoCard Card { get; }

        public ImageBrush Brush { get; }

        public Snapshot? Snapshot { get; set; }

        public RelativeRect? LastDestination { get; set; }

        public void AttachScroll()
        {
            List<ScrollViewer> scrolls = [];
            try
            {
                foreach (Visual ancestor in Card.GetVisualAncestors())
                {
                    if (ancestor is ScrollViewer viewer) scrolls.Add(viewer);
                }
            }
            catch
            {
            }

            if (SameScrolls(scrolls)) return;
            DetachScroll();
            foreach (ScrollViewer viewer in scrolls)
            {
                _scrolls.Add(viewer);
                viewer.ScrollChanged += OnScrollChanged;
            }
        }

        public void DetachScroll()
        {
            foreach (ScrollViewer viewer in _scrolls) viewer.ScrollChanged -= OnScrollChanged;
            _scrolls.Clear();
        }

        public bool Touches(HashSet<ScrollViewer> scrolls)
        {
            foreach (ScrollViewer viewer in _scrolls)
            {
                if (scrolls.Contains(viewer)) return true;
            }

            return false;
        }

        private bool SameScrolls(List<ScrollViewer> scrolls)
        {
            if (scrolls.Count != _scrolls.Count) return false;
            for (int i = 0; i < scrolls.Count; i++)
            {
                if (!ReferenceEquals(scrolls[i], _scrolls[i])) return false;
            }

            return true;
        }

        private void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
        {
            if (sender is ScrollViewer viewer) RequestOffsetUpdate(viewer);
        }
    }

    /// <summary>
    /// 普通 Border 玻璃面的状态：预模糊位图 + 原背景画刷合成 DrawingBrush 替换 Background。
    /// 采样用 DrawingBrush 的源矩形（Viewbox）平移到控件在窗口里的位置，效果与卡片位图笔刷一致。
    /// </summary>
    private sealed class BorderGlass
    {
        private readonly List<ScrollViewer> _scrolls = [];

        public BorderGlass(Border border)
        {
            Border = border;
            ImageDrawing = new ImageDrawing();
            TintDrawing = new GeometryDrawing();
            Group = new DrawingGroup();
            Group.Children.Add(ImageDrawing);
            Group.Children.Add(TintDrawing);
            Brush = new DrawingBrush
            {
                Drawing = Group,
                Stretch = Stretch.Fill,
                TileMode = TileMode.None,
            };
        }

        public Border Border { get; }

        public ImageDrawing ImageDrawing { get; }

        public GeometryDrawing TintDrawing { get; }

        public DrawingGroup Group { get; }

        public DrawingBrush Brush { get; }

        /// <summary>外层已接管玻璃面的底色（从外到内），嵌套玻璃按同一顺序叠加在壁纸快照上。</summary>
        public List<IBrush> AncestorTints { get; } = [];

        /// <summary>替换前的 Background（共享画刷，主题 / 面板不透明度切换会原地改色）。</summary>
        public IBrush? OriginalBackground { get; init; }

        public Snapshot? Snapshot { get; set; }

        public bool Applied { get; set; }

        public RelativeRect? LastSource { get; set; }

        public void AttachScroll()
        {
            List<ScrollViewer> scrolls = [];
            try
            {
                foreach (Visual ancestor in Border.GetVisualAncestors())
                {
                    if (ancestor is ScrollViewer viewer) scrolls.Add(viewer);
                }
            }
            catch
            {
            }

            if (SameScrolls(scrolls)) return;
            DetachScroll();
            foreach (ScrollViewer viewer in scrolls)
            {
                _scrolls.Add(viewer);
                viewer.ScrollChanged += OnScrollChanged;
            }
        }

        public void DetachScroll()
        {
            foreach (ScrollViewer viewer in _scrolls) viewer.ScrollChanged -= OnScrollChanged;
            _scrolls.Clear();
        }

        public bool Touches(HashSet<ScrollViewer> scrolls)
        {
            foreach (ScrollViewer viewer in _scrolls)
            {
                if (scrolls.Contains(viewer)) return true;
            }

            return false;
        }

        private bool SameScrolls(List<ScrollViewer> scrolls)
        {
            if (scrolls.Count != _scrolls.Count) return false;
            for (int i = 0; i < scrolls.Count; i++)
            {
                if (!ReferenceEquals(scrolls[i], _scrolls[i])) return false;
            }

            return true;
        }

        private void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
        {
            if (sender is ScrollViewer viewer) RequestOffsetUpdate(viewer);
        }
    }
}
