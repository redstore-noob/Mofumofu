using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Services.Wallpaper;
using NekoUI.Controls;

namespace Mofumofu.Launcher.Services;

public static class GlassEffects
{
    /// <summary>
    /// 全局毛玻璃强度（backdrop blur 半径）。设计规范默认 50，卡片 / 弹层 / 对话框遮罩统一用这一档。
    /// </summary>
    public const double BlurRadius = NekoGlass.DefaultBlurRadius;

    private const string GlassSurfaceClass = "neko-glass-surface";

    /// <summary>
    /// 这些背景令牌代表“面板级表面”。可视树里没套 NekoCard 的普通 Border
    /// （下载页卡片、设置分组、侧栏、弹层）也按同一套全局开关补上 backdrop blur。
    /// </summary>
    private static readonly string[] SurfaceBrushKeys =
    [
        "NekoCardBrush",
        "NekoCardSoftBrush",
        "NekoGlassBrush",
        "NekoDialogBrush",
        "NekoDrawerBrush",
        "NekoTitleBarBrush",
        "NekoStartBarBrush",
    ];

    public static bool Enabled { get; private set; } = true;

    /// <summary>
    /// 游戏会话期间临时挂起毛玻璃：不改写用户的 `PanelBlur` 设置，
    /// 游戏退出后 `Refresh` 会按当前设置恢复。所有判定都走 <see cref="IsActive"/>，避免设置页 / 主题切换把它重新打开。
    /// </summary>
    public static bool SessionSuspended { get; private set; }

    // 同一轮 UI 更新里可能有多处请求刷新（页面创建、Loaded、弹层打开）。
    // 合并成一次，避免为同一棵新子树连续做两遍全量扫描。
    private static bool _refreshQueued;

    /// <summary>上一次全树刷新时玻璃是否处于开启状态；用来在 OreUI 下跳过重复的全窗口清玻璃扫描。</summary>
    private static bool _lastAppliedActive = true;

    /// <summary>当前环境是否值得开背景模糊（壁纸可采样 + 用户开关打开）。</summary>
    public static bool BlurActive => IsActive();

    public static void SetEnabled(bool enabled)
    {
        Enabled = enabled;
        // OreUI / 游戏会话下保持 NekoGlass 关闭：Refresh 在玻璃已清干净后会跳过整树扫描，这里不能再把它打开。
        ApplyNekoGlassEnabled();
        NekoGlass.BlurRadius = BlurRadius;
        Refresh();
    }

    /// <summary>
    /// 进入 / 退出游戏会话：只挂起或恢复生效状态，不覆盖用户保存的 `PanelBlur`。
    /// 挂起期间所有窗口的毛玻璃都会被清掉（包括预模糊底图接管过的表面）。
    /// </summary>
    public static void SetSessionSuspended(bool suspended)
    {
        if (SessionSuspended == suspended) return;
        SessionSuspended = suspended;
        ApplyNekoGlassEnabled();
        NekoGlass.BlurRadius = BlurRadius;
        Refresh();
    }

    private static void ApplyNekoGlassEnabled()
    {
        NekoGlass.Enabled = Enabled && !ThemeManager.IsOreUI && !SessionSuspended;
    }

    public static void Refresh()
    {
        // OreUI 的玻璃已经清干净（或本来就关着）时，壁纸 / 明暗变化不需要再把整棵树扫一遍：
        // 半透明面底色是共享画刷，原地改色即可；OreUI 风格本身完全没有模糊特效可清。
        if (!IsActive() && !_lastAppliedActive) return;
        if (_refreshQueued) return;
        _refreshQueued = true;

        // 让导航属性、Loaded 和模板应用先完成，再统一扫描；同一轮的重复请求直接合并。
        Dispatcher.UIThread.Post(() =>
        {
            _refreshQueued = false;
            if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
                return;

            // 覆盖所有打开的 NekoWindow：主窗口、首次启动向导、登录浏览窗口、NekoWindow 示例等。
            foreach (Window window in desktop.Windows)
                ApplyToTree(window, IsActive());

            // Loaded 之后模板和动态卡片才齐全，补一遍只处理尚未套用的表面。
            Dispatcher.UIThread.Post(() =>
            {
                if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime current)
                    return;
                foreach (Window window in current.Windows)
                    ApplyToTree(window, IsActive());
            }, DispatcherPriority.Loaded);
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// 新页面只需要给自己套毛玻璃，不应把主窗口其它缓存页面和侧栏全部重扫一遍。
    /// 两阶段都限定在这棵子树内，视觉结果与全窗口刷新一致。
    /// </summary>
    public static void ApplyToPage(Control page)
    {
        var active = IsActive();
        ApplyToTree(page, active);
        Dispatcher.UIThread.Post(() => ApplyToTree(page, active), DispatcherPriority.Loaded);
    }

    private static bool IsActive()
    {
        // OreUI 界面风格是硬边实色平面（深浅色都是），官方没有毛玻璃，全部关掉。
        if (ThemeManager.IsOreUI) return false;

        // 游戏会话期间临时挂起：不改用户的 PanelBlur 设置，退出后按当前设置恢复。
        if (SessionSuspended) return false;

        // 视频壁纸走独立窗口，主窗口内容采样不到，开玻璃只是白耗性能
        var hasBackdrop = !WallpaperService.Instance.IsEnabled
                          || WallpaperService.Instance.UsesInAppSurface;
        return Enabled && hasBackdrop;
    }

    /// <summary>
    /// 单张卡片套用当前毛玻璃状态。动态新建的卡片（如主页小组件）要在 Loaded 后调用。
    /// 底色写在卡片上，毛玻璃交给模板里的背景 Border，才能跟随圆角裁剪。
    /// </summary>
    public static void ApplyToCard(NekoCard card) => ApplyToCard(card, IsActive());

    private static void ApplyToCard(NekoCard card, bool active)
    {
        if (ThemeManager.IsOreUI)
        {
            // OreUI 卡片的外观由 OreCustomControls 的 ControlTheme / Ore 样式接管（OrePanelBrush + 2px 硬描边）；
            // 这里必须清掉 Neko 毛玻璃写进卡片本地的底色 / 描边 / 特效，否则会盖住 Ore 外观（热切换残留）。
            card.ClearValue(Border.BackgroundProperty);
            card.ClearValue(Border.BorderBrushProperty);
            if (card.BackgroundEffect is not null)
                card.SetCurrentValue(NekoCard.BackgroundEffectProperty, null);
            return;
        }

        card.SetCurrentValue(Border.BackgroundProperty,
            ThemeTokens.Brush(active ? "NekoCardBrush" : "NekoCardSolidBrush"));
        card.SetCurrentValue(Border.BorderBrushProperty, ThemeTokens.Brush("NekoBorderBrush"));
        card.SetCurrentValue(NekoCard.BackgroundEffectProperty, CreateCardEffect(card, active));
    }

    private static BlurEffect? CreateCardEffect(NekoCard card, bool active)
    {
        if (!active || card.BlurRadius <= 0) return null;

        // 设计规范：卡片默认用 50 强度的原生 backdrop blur。
        return card.BackgroundEffect is BlurEffect existing && Math.Abs(existing.Radius - card.BlurRadius) < 0.01
            ? existing
            : new BlurEffect { Radius = card.BlurRadius };
    }

    /// <summary>
    /// 给一张已有的半透明表面补上 backdrop blur，不改变它的底色。
    /// 用于普通 Border 卡片、开始菜单 / 拖放浮层、主页抽屉等非 NekoCard 面板。
    /// </summary>
    public static void ApplyToCardSurface(Border surface) => SetBlur(surface, IsActive());

    /// <summary>
    /// 弹层类表面：模糊开启时换成更透的玻璃底，关闭时回到实色卡片底，
    /// 避免关掉模糊后 72% 透明底直接露出壁纸、文字看不清。
    /// </summary>
    public static void ApplyToGlassSurface(Border surface)
    {
        // 记下“这张表面需要在玻璃底 / 实色底之间切换”，全局刷新时才能一起翻转，
        // 不会因为只清了 BackdropEffect 却留下 72% 透明底而露壁纸。
        if (!surface.Classes.Contains(GlassSurfaceClass))
            surface.Classes.Add(GlassSurfaceClass);
        var active = IsActive();
        SetBlur(surface, active);
        surface.Background = ThemeTokens.Brush(active ? "NekoGlassBrush" : "NekoCardSolidBrush");
    }

    private static void ApplyToTree(Visual root, bool active)
    {
        _lastAppliedActive = active;
        NekoGlass.Enabled = active;
        NekoGlass.BlurRadius = BlurRadius;

        // 一次遍历同时收集卡片和普通 Border。卡片必须先处理，Border 的底色识别才看得到套过玻璃的底色。
        List<NekoCard> cards = [];
        List<Border> borders = [];
        foreach (Visual visual in root.GetVisualDescendants())
        {
            if (visual is NekoCard card) cards.Add(card);
            if (visual is Border border) borders.Add(border);
        }

        // 页面根节点自身也可能是 NekoCard / Border。
        if (root is NekoCard rootCard) cards.Add(rootCard);
        if (root is Border rootBorder) borders.Add(rootBorder);

        foreach (NekoCard card in cards) ApplyToCard(card, active);

        // 面板底色令牌在一次刷新里是固定的：提到循环外，避免每个 Border 都走 7 次资源树查找。
        var surfaceBrushes = new object?[SurfaceBrushKeys.Length];
        for (int i = 0; i < SurfaceBrushKeys.Length; i++) surfaceBrushes[i] = ThemeTokens.Find(SurfaceBrushKeys[i]);

        IBrush glassBrush = ThemeTokens.Brush(active ? "NekoGlassBrush" : "NekoCardSolidBrush");

        // ComboBox / TextBox 的字段模糊层 + 已打开的下拉毛玻璃层，全部跟全局开关走。
        // 关掉的下拉不在视觉树里，由 ComboBoxAssist 在弹层打开时再套一次。
        foreach (Border border in borders)
        {
            if (border.Name is "PART_NekoBlur" or "PART_NekoDropBlur")
            {
                SetBlur(border, active);
                if (border.Name == "PART_NekoDropBlur")
                {
                    // 关玻璃时换实色卡片底，别让 72% 透明底直接露壁纸
                    border.Background = glassBrush;
                }
                continue;
            }

            // NekoCard 模板自己的背景 / 玻璃层由卡片属性管理，不能重复覆盖。
            if (border.Name is "PART_BorderCard" or "PART_GlassBackdrop") continue;

            // 标记过的玻璃浮层：模糊开关同时切换底色，避免留半透明底。
            if (border.Classes.Contains(GlassSurfaceClass))
            {
                SetBlur(border, active);
                border.Background = glassBrush;
                continue;
            }

            // 普通 Border 做的面板：按背景令牌识别，自动补齐毛玻璃。
            // 这些 Border 原来完全没接 NekoUI 的 blur，是本次修复的主要目标。
            if (IsCardSurface(border, surfaceBrushes)) SetBlur(border, active);
        }

        // 最后统一决定「哪些卡片改用预模糊底图」：它要覆盖上面刚套好的原生 backdrop，
        // 所以必须排在套毛玻璃之后，两边才不会互相打架。
        PreBlurGlass.EvaluateTree(root);
    }

    /// <summary>
    /// 窗口外壳上常驻的毛玻璃表面：标题栏、底栏、主页页签胶囊。它们面积大、背后的内容几乎不动，
    /// 用 Retained 会让 Avalonia 常驻整块背景快照；改用 Volatile 只在重绘时采样。
    /// 卡片与弹层内容变化频繁，仍用 <see cref="NekoGlass.RetainedCache"/>。
    /// </summary>
    private static readonly BackdropEffectCache VolatileCache = BackdropEffectCache.Parse("Volatile")!;

    private static bool IsChromeSurface(Border border) =>
        border.Name is "PART_TitleBar" or "StartBar" or "WidgetPageCapsule";

    /// <summary>半径没变就不重新赋值：换一个新实例会让整张表面白白重绘一次。</summary>
    private static void SetBlur(Border border, bool active)
    {
        if (!active)
        {
            if (border.BackdropEffect is not null) border.BackdropEffect = null;
            return;
        }

        ApplyNativeBlur(border);
    }

    private static void ApplyNativeBlur(Border border)
    {
        border.BackdropEffectCache = IsChromeSurface(border) ? VolatileCache : NekoGlass.RetainedCache;
        if (border.BackdropEffect is BlurEffect existing && Math.Abs(existing.Radius - BlurRadius) < 0.01) return;
        border.BackdropEffect = new BlurEffect { Radius = BlurRadius };
    }

    /// <summary>
    /// <see cref="PreBlurGlass"/> 的预模糊底图退回原生毛玻璃时调用：缓存策略与半径和统一套用时一致。
    /// </summary>
    internal static void RestoreNativeBlur(Border border)
    {
        if (!BlurActive)
        {
            if (border.BackdropEffect is not null) border.BackdropEffect = null;
            return;
        }

        ApplyNativeBlur(border);
    }

    private static bool IsCardSurface(Border border, object?[] surfaceBrushes)
    {
        IBrush? background = border.Background;
        if (background is null) return false;

        foreach (object? brush in surfaceBrushes)
        {
            if (brush is not null && ReferenceEquals(background, brush)) return true;
        }

        return false;
    }
}
