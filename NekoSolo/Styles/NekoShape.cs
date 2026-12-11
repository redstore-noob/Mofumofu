using System.Windows;

namespace NekoSolo;

/// <summary>
/// Material Design 3 形状常量（WPF 版）。
///
/// 与 <c>Styles/NekoShapeTokens.xaml</c> 一一对应：XAML 侧用 <c>{StaticResource ShapeButton}</c>
/// 之类的资源键，代码侧用这里的静态成员，两边数值必须保持一致。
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

    /// <summary>大圆角 16dp：分区面板。</summary>
    public static readonly CornerRadius Large = new(16);

    /// <summary>极大圆角 28dp：对话框。</summary>
    public static readonly CornerRadius ExtraLarge = new(28);

    /// <summary>胶囊圆角：按钮、徽标、开关、进度条。</summary>
    public static readonly CornerRadius Full = new(9999);

    // ===== 组件形状（MD3 component shape） =====

    /// <summary>按钮：MD3 按钮一律是胶囊。</summary>
    public static readonly CornerRadius Button = Full;

    /// <summary>卡片与设置分组。</summary>
    public static readonly CornerRadius Card = Medium;

    /// <summary>对话框。</summary>
    public static readonly CornerRadius Dialog = ExtraLarge;

    /// <summary>菜单、下拉、浮层。</summary>
    public static readonly CornerRadius Menu = ExtraSmall;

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

    /// <summary>列表行。</summary>
    public static readonly CornerRadius ListItem = Small;

    /// <summary>标签页。</summary>
    public static readonly CornerRadius Tab = Full;

    /// <summary>开关。</summary>
    public static readonly CornerRadius Switch = Full;

    /// <summary>进度指示器。</summary>
    public static readonly CornerRadius Progress = Full;

    /// <summary>文字提示。</summary>
    public static readonly CornerRadius Tooltip = ExtraSmall;

    /// <summary>通知条。</summary>
    public static readonly CornerRadius Snackbar = ExtraSmall;

    /// <summary>选中指示条。</summary>
    public static readonly CornerRadius Indicator = Full;
}
