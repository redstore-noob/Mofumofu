using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Services;
using NekoUI.Services;

namespace Mofumofu.Launcher.Controls;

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

    public static Button Primary(string text, Action onClick) => ActionButton(text, "primary", onClick);

    public static Button Secondary(string text, Action onClick) => ActionButton(text, "dialog-secondary", onClick);

    /// <summary>确认：绿色圆形对勾，文字进 ToolTip。</summary>
    public static Button Confirm(string text, Action onClick) =>
        RoundButton(text, "dialog-confirm", Glyph.Check, onClick);

    /// <summary>取消 / 关闭：红色圆形叉，文字进 ToolTip。</summary>
    public static Button Cancel(string text, Action onClick) =>
        RoundButton(text, "dialog-cancel", Glyph.Cross, onClick);

    /// <summary>破坏性确认（删除 / 解除配对 / 清日志）：红色圆形警示，文字进 ToolTip。</summary>
    public static Button Danger(string text, Action onClick) =>
        RoundButton(text, "dialog-danger", Glyph.Warning, onClick);

    private static Button ActionButton(string text, string kind, Action onClick)
    {
        var button = new Button { Content = text, Classes = { kind, "dialog-action" } };
        button.Click += (_, _) => onClick();
        return button;
    }

    /// <summary>
    /// 圆形图标按钮：只画图标，文字挂 ToolTip（纯图标按钮没有可读文本，悬停提示不能省）。
    /// 图标用矢量路径直接描：IconParkIcon 走全局调色板，拿不到按钮自己的前景色。
    /// </summary>
    private static Button RoundButton(string text, string kind, string geometry, Action onClick)
    {
        var button = new Button
        {
            Content = new Path
            {
                Data = StreamGeometry.Parse(geometry),
                Stroke = ThemeTokens.Brush(kind == "dialog-confirm" ? "NekoSuccessOnBrush" : "NekoDangerOnBrush"),
                StrokeThickness = 2,
                StrokeLineCap = PenLineCap.Round,
                Width = 18,
                Height = 18,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
            Classes = { "dialog-round", kind },
        };
        ToolTip.SetTip(button, text);
        button.Click += (_, _) => onClick();
        return button;
    }

    /// <summary>18×18 视口里的图标路径（确认对勾 / 取消叉 / 危险警示）。</summary>
    private static class Glyph
    {
        public const string Check = "M4.5,9.6 L7.8,12.9 L13.6,5.8";
        public const string Cross = "M5.2,5.2 L12.8,12.8 M12.8,5.2 L5.2,12.8";
        public const string Warning = "M9,3.2 L15.4,14.4 L2.6,14.4 Z M9,7.6 L9,10.8 M9,12.6 L9,12.9";
    }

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
            CornerRadius = NekoShape.Card,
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
