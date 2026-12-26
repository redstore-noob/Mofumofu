using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Services;
using NekoUI.Services;

namespace Mofumofu.Launcher.Controls;

/// <summary>弹窗操作按钮左侧图标的语义：确认对勾、取消/关闭叉、危险警示，以及复制/上传下载/导航等动作。</summary>
public enum DialogIcon
{
    Auto,
    Check,
    Close,
    Warning,
    ArrowLeft,
    ArrowRight,
    Copy,
    Folder,
    Upload,
    Download,
    Refresh,
    Clock,
    Logout,
    Login,
    Add,
    Play,
    Minimize,
}

public static class MofuDialog
{
    public const double FormWidth = 360;

    public static StackPanel Stack(double width = FormWidth, double spacing = 14)
    {
        var panel = new StackPanel { Spacing = spacing };
        if (width > 0) panel.Width = width;
        return panel;
    }

    public static TextBlock Message(string text) =>
        new()
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            LineHeight = 21,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
        };

    public static TextBlock Label(string text)
    {
        var label = new TextBlock
        {
            Text = text,
            // 显式给前景：弹窗内容的继承链不一定能拿到主题文字色，缺省会退回黑色
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
        };
        label.Classes.Add("field-label");
        return label;
    }

    public static StackPanel Field(string label, Control field) =>
        new() { Spacing = 6, Children = { Label(label), field } };

    public static TextBox Input(string? text = null, string? hint = null)
    {
        var box = new TextBox
        {
            Text = text ?? string.Empty,
            PlaceholderText = hint,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        box.Classes.Add("field");
        return box;
    }

    public static StackPanel Footer(params Control[] buttons)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 6, 0, 0),
        };

        foreach (var button in buttons) row.Children.Add(button);
        return row;
    }

    public static Button Primary(string text, Action onClick, DialogIcon icon = DialogIcon.Check) =>
        ActionButton(text, "primary", icon, onClick);

    public static Button Secondary(string text, Action onClick, DialogIcon icon = DialogIcon.Close) =>
        ActionButton(text, "dialog-secondary", icon, onClick);

    /// <summary>确认：绿色对勾图标 + 文字。</summary>
    public static Button Confirm(string text, Action onClick, DialogIcon icon = DialogIcon.Check) =>
        ActionButton(text, "dialog-confirm", icon, onClick);

    /// <summary>取消 / 关闭：红色叉图标 + 文字。</summary>
    public static Button Cancel(string text, Action onClick, DialogIcon icon = DialogIcon.Close) =>
        ActionButton(text, "dialog-cancel", icon, onClick);

    /// <summary>
    /// 标题栏右上角的紧凑关闭按钮：沿用红底圆形纯图标，说明文字放进 ToolTip。
    /// 它不属于「右下角操作按钮」，不参与 dialog-action 的图标+文字排版；内容不是纯文字，宿主的兜底装饰也会跳过它。
    /// </summary>
    public static Button TitleBarClose(string tooltip, Action onClick)
    {
        var icon = new Path
        {
            Data = StreamGeometry.Parse(GlyphPath(DialogIcon.Close)),
            Stroke = ThemeTokens.Brush("NekoDangerOnBrush"),
            StrokeThickness = 2,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            Width = 18,
            Height = 18,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        // dialog-round 让各主题的圆角覆盖规则继续命中这个圆形图标按钮；实际样式由 dialog-title-close 定义。
        var button = new Button { Content = icon, Classes = { "dialog-title-close", "dialog-round" } };
        ToolTip.SetTip(button, tooltip);
        button.Click += (_, _) => onClick();
        return button;
    }

    /// <summary>破坏性确认（删除 / 解除配对 / 清日志）：红色警示图标 + 文字。</summary>
    public static Button Danger(string text, Action onClick, DialogIcon icon = DialogIcon.Warning) =>
        ActionButton(text, "dialog-danger", icon, onClick);

    private static Button ActionButton(string text, string kind, DialogIcon icon, Action onClick)
    {
        var button = new Button { Content = text, Classes = { kind, "dialog-action" } };
        ApplyIcon(button, icon);
        button.Click += (_, _) => onClick();
        return button;
    }

    /// <summary>
    /// 给手动创建的弹窗按钮补上「图标在左、文字在右」的内容，并纳入 dialog-action 样式体系。
    /// 只处理 Content 仍是纯文字的按钮；已经带图标或自定义内容（如快照行、列表磁贴）的保持原样，重复调用安全。
    /// 图标用矢量路径直接描：IconParkIcon 走全局调色板，拿不到按钮自己的前景色。
    /// </summary>
    public static Button WithIcon(this Button button, DialogIcon icon = DialogIcon.Auto)
    {
        if (button.Content is not string) return button;
        string kind = ResolveKind(button);
        if (!button.Classes.Contains("dialog-action")) button.Classes.Add("dialog-action");
        ApplyIcon(button, icon == DialogIcon.Auto ? DefaultIconFor(kind) : icon);
        return button;
    }

    /// <summary>
    /// 宿主兜底：居中弹窗展示前，把卡片里仍以纯文字 + 弹窗按钮 class 呈现的手写按钮统一补成「图标 + 文字」。
    /// 这样其他协作者独占的文件（启动日志弹窗、实例页内部弹窗等）里手写的 dialog-action 按钮无需改动也能统一；
    /// 已经是图标+文字、自定义内容（快照行 / 列表磁贴）或非弹窗按钮保持不变，重复调用安全。
    /// </summary>
    public static void DecorateActionButtons(Control root)
    {
        foreach (Button button in root.GetLogicalDescendants().OfType<Button>())
        {
            if (button.Content is not string) continue;
            if (!IsDialogActionButton(button)) continue;
            button.WithIcon();
        }
    }

    private static bool IsDialogActionButton(Button button) =>
        button.Classes.Contains("dialog-action")
        || button.Classes.Contains("dialog-secondary")
        || button.Classes.Contains("dialog-confirm")
        || button.Classes.Contains("dialog-cancel")
        || button.Classes.Contains("dialog-danger")
        || button.Classes.Contains("dialog-round");

    /// <summary>按钮是否已经带上了统一的「图标 + 文字」内容。</summary>
    public static bool HasIcon(Button button) => button.Content is DialogButtonContent;

    /// <summary>弹窗按钮显示的文字：图标+文字按钮和普通纯文字按钮都能取到。</summary>
    public static string? GetText(Button button) => button.Content switch
    {
        DialogButtonContent content => content.Text,
        string text => text,
        _ => null,
    };

    /// <summary>修改弹窗按钮的文字并保留左侧图标（如「复制」→「已复制 ✓」）。</summary>
    public static void SetText(Button button, string text)
    {
        if (button.Content is DialogButtonContent content) content.Text = text;
        else button.Content = text;
    }

    private static void ApplyIcon(Button button, DialogIcon icon)
    {
        if (button.Content is not string text) return;
        string kind = ResolveKind(button);
        button.Content = new DialogButtonContent(BuildIcon(icon, ForegroundKeyFor(kind)), text);
    }

    private static string ResolveKind(Button button)
    {
        foreach (string kind in new[] { "dialog-danger", "dialog-confirm", "dialog-cancel", "dialog-secondary", "primary" })
        {
            if (button.Classes.Contains(kind)) return kind;
        }

        return "dialog-secondary";
    }

    private static DialogIcon DefaultIconFor(string kind) => kind switch
    {
        "dialog-confirm" or "primary" => DialogIcon.Check,
        "dialog-danger" => DialogIcon.Warning,
        _ => DialogIcon.Close,
    };

    private static string ForegroundKeyFor(string kind) => kind switch
    {
        "primary" => "NekoAccentOnBrush",
        "dialog-confirm" => "NekoSuccessOnBrush",
        "dialog-cancel" or "dialog-danger" => "NekoDangerOnBrush",
        _ => "NekoTextBrush",
    };

    /// <summary>15×15 的图标：路径按 18×18 视口绘制后整体缩放，描边颜色取按钮自身的前景令牌。</summary>
    private static Control BuildIcon(DialogIcon icon, string foregroundKey)
    {
        var path = new Path
        {
            Data = StreamGeometry.Parse(GlyphPath(icon)),
            Stroke = ThemeTokens.Brush(foregroundKey),
            StrokeThickness = 2,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
        };
        var canvas = new Canvas { Width = 18, Height = 18 };
        canvas.Children.Add(path);
        return new Viewbox
        {
            Width = 15,
            Height = 15,
            Stretch = Stretch.Uniform,
            Child = canvas,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
    }

    /// <summary>18×18 视口里的矢量图标路径（对勾 / 叉 / 警示 / 箭头 / 复制 / 文件夹 / 上传下载 / 刷新 / 时钟 / 登录退出 / 加号 / 播放 / 最小化）。</summary>
    private static string GlyphPath(DialogIcon icon) => icon switch
    {
        DialogIcon.Check => "M4.5,9.6 L7.8,12.9 L13.6,5.8",
        DialogIcon.Close => "M5.2,5.2 L12.8,12.8 M12.8,5.2 L5.2,12.8",
        DialogIcon.Warning => "M9,3.2 L15.4,14.4 L2.6,14.4 Z M9,7.6 L9,10.8 M9,12.6 L9,12.9",
        DialogIcon.ArrowLeft => "M14.5,9 L3.6,9 M8,4.6 L3.6,9 L8,13.4",
        DialogIcon.ArrowRight => "M3.5,9 L14.4,9 M10,4.6 L14.4,9 L10,13.4",
        DialogIcon.Copy => "M6.6,6.4 L6.6,3.4 L14.6,3.4 L14.6,11.4 L11.6,11.4 M3.4,6.4 L11.6,6.4 L11.6,14.6 L3.4,14.6 Z",
        DialogIcon.Folder => "M2.8,5.2 L7,5.2 L8.6,6.8 L15.2,6.8 L15.2,14.2 L2.8,14.2 Z",
        DialogIcon.Upload => "M9,12.2 L9,3.4 M4.8,7.4 L9,3.2 L13.2,7.4 M3.2,14.6 L14.8,14.6",
        DialogIcon.Download => "M9,3.2 L9,11.8 M4.8,7.6 L9,11.8 L13.2,7.6 M3.2,14.6 L14.8,14.6",
        DialogIcon.Refresh => "M14.6,6.4 A5.9,5.9 0 1 0 14.9,9.6 M14.8,3.2 L14.8,6.6 L11.4,6.6",
        DialogIcon.Clock => "M9,2.9 A6.1,6.1 0 1 0 9,15.1 A6.1,6.1 0 1 0 9,2.9 M9,5.5 L9,9.1 L11.7,10.7",
        DialogIcon.Logout => "M7.4,3.2 L3.6,3.2 L3.6,14.8 L7.4,14.8 M7.8,9 L15,9 M11.8,5.8 L15,9 L11.8,12.2",
        DialogIcon.Login => "M10.6,3.2 L14.4,3.2 L14.4,14.8 L10.6,14.8 M3,9 L10.2,9 M7,5.8 L10.2,9 L7,12.2",
        DialogIcon.Add => "M9,3.4 L9,14.6 M3.4,9 L14.6,9",
        DialogIcon.Play => "M5.8,3.6 L14.2,9 L5.8,14.4 Z",
        DialogIcon.Minimize => "M3.6,14.4 L14.4,14.4 M9,3.4 L9,11.6 M5,7.8 L9,11.8 L13,7.8",
        _ => "M4.5,9.6 L7.8,12.9 L13.6,5.8",
    };

    public static void Close(Control source) =>
        source.FindAncestorOfType<MofuDialogHost>(true)?.Manager?.DismissDialog();

    public static void SubmitOnEnter(TextBox box, Action submit)
    {
        box.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Enter) submit();
        };
    }

    public static Border Notice(string text, string tone = "NekoDanger")
    {
        return new Border
        {
            Background = ThemeTokens.Brush(tone + "SoftBrush"),
            BorderBrush = ThemeTokens.Brush(tone + "Brush"),
            BorderThickness = new Thickness(1),
            CornerRadius = UiShapes.Card,
            Padding = new Thickness(12, 10),
            Child = new TextBlock
            {
                Text = text,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12.5,
                LineHeight = 20,
                Foreground = ThemeTokens.Brush(tone + "Brush"),
            },
        };
    }
}

/// <summary>
/// 弹窗操作按钮的统一内容：左侧矢量图标 + 右侧文字。
/// 所有 MofuDialog 工厂方法产出的按钮，以及经 <see cref="MofuDialog.WithIcon"/> 处理的手动弹窗按钮，Content 都是它。
/// </summary>
public sealed class DialogButtonContent : StackPanel
{
    public DialogButtonContent(Control icon, string text)
    {
        Orientation = Orientation.Horizontal;
        Spacing = 6;
        VerticalAlignment = VerticalAlignment.Center;
        HorizontalAlignment = HorizontalAlignment.Center;
        Icon = icon;
        Label = new TextBlock
        {
            Text = text,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,
        };
        Children.Add(icon);
        Children.Add(Label);
    }

    /// <summary>左侧图标（Viewbox 包着 18×18 矢量 Path）。</summary>
    public Control Icon { get; }

    /// <summary>右侧文字。</summary>
    public TextBlock Label { get; }

    public string Text
    {
        get => Label.Text ?? string.Empty;
        set => Label.Text = value;
    }
}
