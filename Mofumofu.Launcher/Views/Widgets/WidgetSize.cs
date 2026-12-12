using System;

namespace Mofumofu.Launcher.Views.Widgets;

/// <summary>
/// 小组件尺寸断点：按小组件在桌面上占用的网格列数划分。
/// 阈值：列数 &lt; 4 为 <see cref="WidgetBreakpoint.Small"/>，4 - 5 为 <see cref="WidgetBreakpoint.Medium"/>，
/// 6 及以上为 <see cref="WidgetBreakpoint.Large"/>。
/// </summary>
public enum WidgetBreakpoint
{
    /// <summary>窄：只保留标题与核心数值。</summary>
    Small = 0,

    /// <summary>中：追加副标题、图表等次要信息。</summary>
    Medium = 1,

    /// <summary>宽：完整布局，可放按钮行与更多条目。</summary>
    Large = 2,
}

/// <summary>
/// 小组件当前的尺寸上下文（单位：桌面网格的格数）。
/// 桌面在小组件被拖拽 / 缩放后按新尺寸重建内容，小组件据此挑选对应断点的布局，
/// 而不是把上一套布局硬拉伸。
/// </summary>
public readonly record struct WidgetSizeContext(int Columns, int Rows)
{
    /// <summary>没有尺寸信息时的兜底上下文。</summary>
    public static WidgetSizeContext Default => new(6, 4);

    /// <summary>当前尺寸对应的断点。</summary>
    public WidgetBreakpoint Breakpoint => Columns switch
    {
        < 4 => WidgetBreakpoint.Small,
        < 6 => WidgetBreakpoint.Medium,
        _ => WidgetBreakpoint.Large,
    };

    public bool IsSmall => Breakpoint == WidgetBreakpoint.Small;

    public bool IsMedium => Breakpoint == WidgetBreakpoint.Medium;

    public bool IsLarge => Breakpoint == WidgetBreakpoint.Large;
}
