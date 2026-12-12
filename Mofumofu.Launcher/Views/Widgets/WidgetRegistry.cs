using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views.Widgets;

public sealed class WidgetDefinition
{
    private readonly string _titleFallback;
    private readonly string _descriptionFallback;

    public WidgetDefinition(
        string id,
        string titleFallback,
        string descriptionFallback,
        string iconKey,
        int defaultW,
        int defaultH,
        int minW,
        int minH,
        Func<Control> build,
        Func<WidgetSizeContext, Control>? buildResponsive = null)
    {
        Id = id;
        _titleFallback = titleFallback;
        _descriptionFallback = descriptionFallback;
        IconKey = iconKey;
        DefaultW = defaultW;
        DefaultH = defaultH;
        MinW = minW;
        MinH = minH;
        Build = build;
        BuildResponsive = buildResponsive;
    }

    public string Id { get; }

    public string Title => L.T($"Widgets.{Id}.Title", _titleFallback);

    public string Description => L.T($"Widgets.{Id}.Desc", _descriptionFallback);

    public string IconKey { get; }

    public int DefaultW { get; }

    public int DefaultH { get; }

    public int MinW { get; }

    public int MinH { get; }

    /// <summary>固定布局的构建入口：只构建一次，与尺寸无关。</summary>
    public Func<Control> Build { get; }

    /// <summary>
    /// 响应式构建入口：按当前尺寸重建内容。
    /// 为 null 表示该小组件没有做断点布局，桌面尺寸变化时沿用 <see cref="Build"/> 的结果。
    /// </summary>
    public Func<WidgetSizeContext, Control>? BuildResponsive { get; }

    /// <summary>是否支持按尺寸重建。</summary>
    public bool SupportsResponsiveLayout => BuildResponsive is not null;

    /// <summary>按给定尺寸构建内容：优先走响应式工厂，否则回退到固定布局。</summary>
    public Control BuildFor(WidgetSizeContext size) =>
        BuildResponsive is not null ? BuildResponsive(size) : Build();
}

public sealed record DefaultPlacement(string Id, int X, int Y, int W, int H);

public static class WidgetRegistry
{
    private static readonly List<WidgetDefinition> BuiltIn = Build();

    private static readonly Dictionary<string, DynamicWidget> Dynamic = new(StringComparer.Ordinal);

    public static event Action? Changed;

    public static IReadOnlyList<WidgetDefinition> All
    {
        get
        {
            List<WidgetDefinition> all = [.. BuiltIn];
            foreach (DynamicWidget widget in Dynamic.Values)
            {
                all.Add(widget.ToDefinition());
            }

            return all;
        }
    }

    public static IReadOnlyList<string> DynamicIds => [.. Dynamic.Keys];

    /// <summary>
    /// 注册（或替换）一个插件小组件，返回撤销句柄。id 会被打上插件前缀，无需调用方去重。
    /// </summary>
    public static IDisposable RegisterDynamic(
        string id, string title, string description, Func<Control> build, int defaultW, int defaultH)
    {
        Dynamic[id] = new DynamicWidget(id, title, description, build, defaultW, defaultH);
        Changed?.Invoke();
        return new DynamicWidgetToken(id);
    }

    /// <summary>
    /// 注册一个响应式的插件小组件：玩家调整尺寸时宿主会按新的断点重新构建内容，
    /// 而不是把上一套布局硬拉伸。
    /// </summary>
    public static IDisposable RegisterDynamicResponsive(
        string id, string title, string description, Func<WidgetSizeContext, Control> build, int defaultW, int defaultH)
    {
        Dynamic[id] = new DynamicWidget(id, title, description, () => build(WidgetSizeContext.Default), defaultW, defaultH, build);
        Changed?.Invoke();
        return new DynamicWidgetToken(id);
    }

    public static void EditDynamicTitle(string id, string newTitle)
    {
        if (Dynamic.TryGetValue(id, out DynamicWidget? widget) == false) return;
        Dynamic[id] = widget with { Title = newTitle };
        Changed?.Invoke();
    }

    public static void EditDynamicContent(string id, Func<Control> newBuild)
    {
        if (Dynamic.TryGetValue(id, out DynamicWidget? widget) == false) return;
        Dynamic[id] = widget with { Build = newBuild };
        Changed?.Invoke();
    }

    private static void UnregisterDynamic(string id)
    {
        if (Dynamic.Remove(id)) Changed?.Invoke();
    }

    private sealed record DynamicWidget(
        string Id,
        string Title,
        string Description,
        Func<Control> Build,
        int DefaultW,
        int DefaultH,
        Func<WidgetSizeContext, Control>? BuildResponsive = null)
    {
        public WidgetDefinition ToDefinition() => new(
            Id, Title, Description, "IconPlugin", DefaultW, DefaultH, 2, 2, Build, BuildResponsive);
    }

    private sealed class DynamicWidgetToken(string id) : IDisposable
    {
        public void Dispose() => UnregisterDynamic(id);
    }

    public static IReadOnlyList<DefaultPlacement> DefaultLayout { get; } = new[]
    {
        new DefaultPlacement("clock", 16, 0, 4, 2),
        new DefaultPlacement("calendar", 11, 0, 5, 4),
        new DefaultPlacement("countdown", 1, 4, 4, 3),
        new DefaultPlacement("luck", 16, 3, 4, 3),
    };

    public static WidgetDefinition? ById(string id) =>
        All.FirstOrDefault(widget => string.Equals(widget.Id, id, StringComparison.Ordinal));

    private static List<WidgetDefinition> Build() => new List<WidgetDefinition>
    {
        new("worlds", "最近存档", "按上次游玩时间列出存档，可直接接着玩",
            "IconFluentGlobe", 6, 4, 3, 2,
            () => WidgetCards.RecentWorlds(WidgetSizeContext.Default),
            WidgetCards.RecentWorlds),
        new("hosted-server", "托管服务器", "本机托管的服务器：选择查看状态，可直接启停",
            "IconFluentServer", 5, 3, 3, 3, WidgetCards.HostedServer),
        new("quick-servers", "收藏服务器", "收藏多台外部服务器：实时人数、彩色 MOTD、服务器图标，点击直接进服",
            "IconFluentServer", 6, 5, 3, 3, WidgetCards.QuickServers),
        new("log", "运行日志", "实时输出，退出后推测可能的原因",
            "IconFluentDocument", 7, 3, 3, 2, WidgetCards.LaunchLog),
        new("memory", "内存监控", "启动器与 JVM 内存占用、Java 进程数",
            "IconFluentDesktop", 4, 3, 3, 2, WidgetCards.Memory),
        new("rss", "RSS 订阅", "订阅任意 RSS / Atom 源，点击条目打开原文",
            "IconFluentRss", 6, 4, 3, 2, WidgetCards.RssFeed),
        new("performance", "性能监控", "CPU / GPU / 内存占用折线图，任务管理器同款",
            "IconFluentTarget", 7, 4, 4, 3,
            () => WidgetCards.Performance(WidgetSizeContext.Default),
            WidgetCards.Performance),
        new("luck", "今日运气", "日期 + 设备码决定的每日运势，每天 0 点重摇",
            "IconFluentSparkle", 4, 3, 3, 2, WidgetCards.DailyLuck),
        new("music", "音乐控制", "当前播放曲目与快捷播放控制",
            "IconFluentMusic", 5, 3, 3, 2, WidgetCards.Music),
        new("skin", "皮肤展示", "当前账号的 3D 皮肤预览（双层皮肤 / 披风）",
            "IconFluentPerson", 4, 4, 3, 3, WidgetCards.Skin),
        new("download", "下载任务", "主页查看 Minecraft/实例下载进度、速度与暂停控制",
            "IconFluentDownload", 6, 3, 3, 2, WidgetCards.Download),
        new("java", "Java 环境", "已检测的 Java 版本一览，一键前往 Java 下载页",
            "IconFluentCoffee", 5, 3, 3, 2, WidgetCards.Java),
        new("disk", "磁盘空间", "监控 .minecraft 所在硬盘的剩余空间，快满时变红提醒",
            "IconFluentBox", 4, 3, 3, 2,
            () => WidgetCards.Disk(WidgetSizeContext.Default),
            WidgetCards.Disk),
        new("network", "网络状态", "BMCLAPI / 官方源延迟与可用性，点进下载设置",
            "IconFluentGlobe", 4, 3, 3, 2, WidgetCards.Network),
        new("hitokoto", "一言", "Hitokoto 每日一言，可刷新换一条",
            "IconFluentChat", 5, 3, 3, 2, WidgetCards.Hitokoto),
        new("countdown", "假期倒计时", "距离周末还有几天，以及最近几个假期",
            "IconFluentCalendar", 4, 3, 3, 2, WidgetCards.Countdown),
        new("exams", "考试倒计时", "高考自动按 6 月 7 日倒数，中考起始日可自定义",
            "IconFluentCalendar", 5, 3, 4, 3, WidgetCards.Exams),
        new("pomodoro", "番茄钟", "25 分钟专注与 5 分钟休息自动轮换，支持暂停、重置与跳过",
            "IconFluentTimer", 4, 3, 3, 2, WidgetCards.Pomodoro),
        new("daily-seed", "每日种子", "按本地日期生成当天固定的 Minecraft 种子，一键复制",
            "IconFluentCube", 5, 3, 3, 2, WidgetCards.DailySeed),
        new("clock", "时钟", "数字时钟与日期星期，秒级跳动",
            "IconFluentClock", 4, 2, 3, 2, WidgetCards.Clock),
        new("calendar", "日历", "月历视图，节假日红字标记",
            "IconFluentCalendar", 5, 4, 4, 3, WidgetCards.Calendar),
        new("favorites", "常用实例", "手动置顶的实例快捷启动，可收藏当前实例",
            "IconFluentStar", 6, 3, 3, 2,
            () => WidgetCards.Favorites(WidgetSizeContext.Default),
            WidgetCards.Favorites),
        new("goal", "成就目标", "自定义游玩时长目标（累计/本周），进度条跟进",
            "IconFluentTarget", 5, 3, 3, 2, WidgetCards.Goal),
        new("rewind", "时光回溯", "快照总数、存储占用与最近快照时间线，直达实例页管理",
            "IconFluentHistory", 4, 3, 3, 2, WidgetCards.Rewind),
        new("screenshots", "截图墙", "轮播当前实例的截图，点击可打开",
            "IconFluentImage", 6, 4, 3, 2, WidgetCards.Screenshots),
        new("save-gallery", "存档缩略图", "最近玩的存档缩略图，点击直接进入对应世界",
            "IconFluentFolder", 6, 4, 3, 2,
            () => WidgetCards.SaveGallery(WidgetSizeContext.Default),
            WidgetCards.SaveGallery),
    }.Where(widget => widget.Id is not ("playtime" or "rss" or "network" or "goal")).ToList();
}
