using System;
using Avalonia;

namespace NekoUI.Services;

/// <summary>
/// Material Design 3 形状常量。
///
/// 与 <c>avares://NekoUI/Themes/NekoShapeTokens.axaml</c> 一一对应：
/// XAML 侧用 <c>{StaticResource ShapeButton}</c> 之类的资源键，
/// C# 侧用这里的静态成员，两边的数值必须保持一致。
///
/// 修改形状阶梯时，两处一起改，否则样式与代码会分叉。
/// </summary>
public static class NekoShape
{
    // ===== 形状阶梯（MD3 shape scale） =====

    /// <summary>无圆角。</summary>
    public static readonly CornerRadius None = new(0);

    /// <summary>极小圆角 4dp：文本框、菜单、文字提示。</summary>
    public static readonly CornerRadius ExtraSmall = new(4);

    /// <summary>小圆角 8dp：芯片、列表行。</summary>
    public static readonly CornerRadius Small = new(8);

    /// <summary>中圆角 12dp：卡片、图标容器、缩略图。</summary>
    public static readonly CornerRadius Medium = new(12);

    /// <summary>大圆角 16dp：分区面板、FAB。</summary>
    public static readonly CornerRadius Large = new(16);

    /// <summary>极大圆角 28dp：对话框。</summary>
    public static readonly CornerRadius ExtraLarge = new(28);

    /// <summary>胶囊圆角：按钮、图标按钮、徽标、开关、进度条。</summary>
    public static readonly CornerRadius Full = new(9999);

    // ===== 组件形状（MD3 component shape） =====

    /// <summary>按钮：MD3 按钮一律是胶囊。</summary>
    public static readonly CornerRadius Button = Full;

    /// <summary>图标按钮：圆形容器。</summary>
    public static readonly CornerRadius IconButton = Full;

    /// <summary>卡片与设置分组。</summary>
    public static readonly CornerRadius Card = Medium;

    /// <summary>侧栏、抽屉一类的分区面板。</summary>
    public static readonly CornerRadius Panel = Large;

    /// <summary>对话框与向导窗口。</summary>
    public static readonly CornerRadius Dialog = ExtraLarge;

    /// <summary>菜单、下拉、浮层。</summary>
    public static readonly CornerRadius Menu = ExtraSmall;

    /// <summary>菜单面板（菜单家族专用，不影响下拉 / Flyout）。</summary>
    public static readonly CornerRadius MenuPanel = Large;

    /// <summary>菜单条目高亮：胶囊。</summary>
    public static readonly CornerRadius MenuItem = Full;

    /// <summary>文本框。</summary>
    public static readonly CornerRadius TextField = ExtraSmall;

    /// <summary>芯片、标签。</summary>
    public static readonly CornerRadius Chip = Small;

    /// <summary>计数徽标。</summary>
    public static readonly CornerRadius Badge = Full;

    /// <summary>方形图标容器。</summary>
    public static readonly CornerRadius IconContainer = Medium;

    /// <summary>封面、缩略图。</summary>
    public static readonly CornerRadius Thumbnail = Medium;

    /// <summary>浮动操作按钮。</summary>
    public static readonly CornerRadius Fab = Large;

    /// <summary>列表行。</summary>
    public static readonly CornerRadius ListItem = Small;

    /// <summary>标签页。</summary>
    public static readonly CornerRadius Tab = Full;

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

    /// <summary>形状阶梯：把任意半径吸附到最近的 MD3 形状值。</summary>
    private static readonly double[] ScaleSteps = { 0, 4, 8, 12, 16, 28 };

    /// <summary>
    /// 把随尺寸变化的圆角吸附到 MD3 形状阶梯上（就近取整），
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

    /// <summary>仅上方两角带圆角（extra small）。</summary>
    public static readonly CornerRadius TopSmall = new(4, 4, 0, 0);

    /// <summary>仅下方两角带圆角（extra small）。</summary>
    public static readonly CornerRadius BottomSmall = new(0, 0, 4, 4);

    /// <summary>仅上方两角带圆角（medium）。</summary>
    public static readonly CornerRadius TopMedium = new(12, 12, 0, 0);

    /// <summary>仅右下角带圆角（extra small）。</summary>
    public static readonly CornerRadius BottomRightSmall = new(0, 0, 4, 0);

    /// <summary>仅下方两角带圆角（medium）。</summary>
    public static readonly CornerRadius BottomMedium = new(0, 0, 12, 12);

    /// <summary>仅左侧两角带圆角（medium）。</summary>
    public static readonly CornerRadius LeftMedium = new(0, 12, 12, 0);
}
