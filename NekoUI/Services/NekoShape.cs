using System;
using Avalonia;

namespace NekoUI.Services;

/// <summary>
/// NekoUI 形状常量。
///
/// 与 <c>NekoUI/Styles/SharedResources.axaml</c> 一一对应：
/// XAML 侧用 <c>{DynamicResource ShapeButton}</c> 之类的资源键，
/// C# 侧用这里的静态成员，两边的数值必须保持一致。
///
/// 通用圆角阶梯只保留 0 / 4 / 8 三档（full 9999 仅用于圆形或轨道类部件）；
/// 标签页激活块专用的 6dp 内嵌圆角由 <see cref="TabTrigger"/> 单独承载，不参与 <see cref="Scale"/> 吸附。
/// 修改形状阶梯时，两处一起改，否则样式与代码会分叉。
/// </summary>
public static class NekoShape
{
    // ===== 形状阶梯（统一紧凑圆角） =====

    /// <summary>无圆角。</summary>
    public static readonly CornerRadius None = new(0);

    /// <summary>内嵌小圆角 4dp：文本框、菜单、列表行、芯片、文字提示。</summary>
    public static readonly CornerRadius ExtraSmall = new(4);

    /// <summary>统一圆角 8dp：按钮、卡片、面板、对话框。</summary>
    public static readonly CornerRadius Small = new(8);

    /// <summary>统一圆角 8dp（旧 MD3 medium 名称保留为别名）。</summary>
    public static readonly CornerRadius Medium = Small;

    /// <summary>统一圆角 8dp（旧 MD3 large 名称保留为别名）。</summary>
    public static readonly CornerRadius Large = Small;

    /// <summary>统一圆角 8dp（旧 MD3 extra large 名称保留为别名）。</summary>
    public static readonly CornerRadius ExtraLarge = Small;

    /// <summary>圆形/胶囊圆角：徽标、开关、进度条、滑块、滚动条、指示条。</summary>
    public static readonly CornerRadius Full = new(9999);

    // ===== 组件形状 =====

    /// <summary>按钮：与容器统一的 8dp 圆角。</summary>
    public static readonly CornerRadius Button = Small;

    /// <summary>图标按钮：与普通按钮同圆角。</summary>
    public static readonly CornerRadius IconButton = Small;

    /// <summary>卡片与设置分组。</summary>
    public static readonly CornerRadius Card = Small;

    /// <summary>侧栏、抽屉一类的分区面板。</summary>
    public static readonly CornerRadius Panel = Small;

    /// <summary>对话框与向导窗口。</summary>
    public static readonly CornerRadius Dialog = Small;

    /// <summary>菜单、下拉、浮层。</summary>
    public static readonly CornerRadius Menu = ExtraSmall;

    /// <summary>菜单面板（菜单家族专用，不影响下拉 / Flyout）。</summary>
    public static readonly CornerRadius MenuPanel = Small;

    /// <summary>菜单条目高亮：内嵌小圆角。</summary>
    public static readonly CornerRadius MenuItem = ExtraSmall;

    /// <summary>文本框。</summary>
    public static readonly CornerRadius TextField = ExtraSmall;

    /// <summary>芯片、标签。</summary>
    public static readonly CornerRadius Chip = ExtraSmall;

    /// <summary>计数徽标。</summary>
    public static readonly CornerRadius Badge = Full;

    /// <summary>方形图标容器。</summary>
    public static readonly CornerRadius IconContainer = Small;

    /// <summary>封面、缩略图。</summary>
    public static readonly CornerRadius Thumbnail = Small;

    /// <summary>浮动操作按钮。</summary>
    public static readonly CornerRadius Fab = Small;

    /// <summary>列表行。</summary>
    public static readonly CornerRadius ListItem = ExtraSmall;

    /// <summary>标签页。</summary>
    public static readonly CornerRadius Tab = ExtraSmall;

    /// <summary>标签页底轨：shadcn Tabs 的外层 8dp 圆角。</summary>
    public static readonly CornerRadius TabList = Small;

    /// <summary>标签页激活滑块：嵌在 8dp 底轨内的 6dp 圆角（shadcn rounded-md）。</summary>
    public static readonly CornerRadius TabTrigger = new(6);

    /// <summary>开关。</summary>
    public static readonly CornerRadius Switch = Full;

    /// <summary>进度指示器。</summary>
    public static readonly CornerRadius Progress = Full;

    /// <summary>滑块把手与轨道。</summary>
    public static readonly CornerRadius Slider = Full;

    /// <summary>文字提示。</summary>
    public static readonly CornerRadius Tooltip = ExtraSmall;

    /// <summary>通知条。</summary>
    public static readonly CornerRadius Snackbar = ExtraSmall;

    /// <summary>滚动条滑块。</summary>
    public static readonly CornerRadius Scrollbar = Full;

    /// <summary>选中指示条。</summary>
    public static readonly CornerRadius Indicator = Full;

    /// <summary>通用形状阶梯：把任意半径吸附到 0 / 4 / 8。</summary>
    private static readonly double[] ScaleSteps = { 0, 4, 8 };

    /// <summary>
    /// 把随尺寸变化的圆角吸附到统一圆角阶梯上（就近取整），
    /// 用于图标底座这类尺寸不固定的元素，避免出现阶梯之外的数值。
    /// </summary>
    public static double Scale(double value)
    {
        if (value <= 0) return 0;

        var best = ScaleSteps[0];
        var bestDistance = double.MaxValue;
        foreach (var step in ScaleSteps)
        {
            var distance = Math.Abs(step - value);
            if (distance >= bestDistance) continue;
            bestDistance = distance;
            best = step;
        }

        return best;
    }

    // ===== 单边圆角 =====

    /// <summary>仅上方两角带小圆角。</summary>
    public static readonly CornerRadius TopSmall = new(4, 4, 0, 0);

    /// <summary>仅下方两角带小圆角。</summary>
    public static readonly CornerRadius BottomSmall = new(0, 0, 4, 4);

    /// <summary>仅上方两角带统一圆角。</summary>
    public static readonly CornerRadius TopMedium = new(8, 8, 0, 0);

    /// <summary>仅右下角带小圆角。</summary>
    public static readonly CornerRadius BottomRightSmall = new(0, 0, 4, 0);

    /// <summary>仅下方两角带统一圆角。</summary>
    public static readonly CornerRadius BottomMedium = new(0, 0, 8, 8);

    /// <summary>仅右侧两角带统一圆角。</summary>
    public static readonly CornerRadius LeftMedium = new(0, 8, 8, 0);
}
