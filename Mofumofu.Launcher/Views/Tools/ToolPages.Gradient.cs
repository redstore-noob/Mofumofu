using NekoUI.Controls;
using Mofumofu.Launcher.Controls;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using MofuCore.Log;
using MofuCore.Download.Modrinth;
using MofuCore.Tools;
using L = Mofumofu.Launcher.Localization.Localization;

using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Web;
using NekoUI.Services;

namespace Mofumofu.Launcher.Views;

internal static partial class ToolPages
{
    private static void BuildGradientPage(Panel content)
    {
        string[] formatLabels =
        {
            L.T("Creator.Gradient.Format.Legacy", "原版 · &#RRGGBB"), L.T("Creator.Gradient.Format.Section", "标准十六进制 · §x§R…"), L.T("Creator.Gradient.Format.Amp", "& 变体 · &x&R&R…"), "MiniMessage · <#RRGGBB>",
        };
        string[] formatValues = { "legacy", "section", "amp", "minimessage" };
        string[] controlLabels = { L.T("Creator.Gradient.Control.Amp", "& （插件常用）"), L.T("Creator.Gradient.Control.Section", "§ （原版标准）") };

        var textBox = ToolUi.Input("Mofumofu", L.T("Creator.Gradient.TextPlaceholder", "输入要着色的文字（支持中文）"));
        textBox.Width = 280;
        var formatCombo = ToolUi.Choice(formatLabels);
        formatCombo.Width = 230;
        var controlCombo = ToolUi.Choice(controlLabels);
        controlCombo.Width = 230;
        var stops = new List<string> { "#38BDF8", "#A855F7", "#F472B6" };
        var stopsHost = new StackPanel { Spacing = 7 };
        var preview = new TextBlock
        {
            Text = "Mofumofu",
            FontSize = 26,
            FontWeight = FontWeight.Bold,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 6),
        };
        var output = ToolUi.Code(string.Empty);
        var status = ToolUi.Caption(L.T("Creator.Gradient.Status.Init", "逐字着色：空白字符不参与渐变推进，颜色码会重置样式。"));

        var boldCheck = ToolUi.Switch();
        var italicCheck = ToolUi.Switch();
        var underlineCheck = ToolUi.Switch();
        var strikeCheck = ToolUi.Switch();
        var obfuscatedCheck = ToolUi.Switch();

        var stopsPanel = new StackPanel { Spacing = 8 };
        stopsPanel.Children.Add(stopsHost);

        // 正在拖拽的色标下标；-1 表示没有在拖
        var dragIndex = -1;

        // 每次重建色标行就 +1：旧行的 TextChanged 是异步派发的，重建后它再触发会写到已经不存在
        // 的下标上（删色标 / 拖拽排序后必现），用代数把过期回调挡掉。
        var generation = 0;

        // 按指针位置算出应该插入的下标：落在哪一行中线之上就插到那一行之前
        int IndexAt(double y)
        {
            for (var index = 0; index < stopsHost.Children.Count; index++)
            {
                Rect bounds = stopsHost.Children[index].Bounds;
                if (y < bounds.Y + bounds.Height / 2) return index;
            }

            return stops.Count - 1;
        }

        // 把第 from 个色标挪到第 to 个位置；拖拽与调试入口共用这一条路径
        void MoveStop(int from, int to)
        {
            if (from < 0 || from >= stops.Count) return;
            to = Math.Clamp(to, 0, stops.Count - 1);
            if (from == to) return;

            string moved = stops[from];
            stops.RemoveAt(from);
            stops.Insert(to, moved);
            RebuildStops();
            Refresh();
        }

        void RebuildStops()
        {
            stopsHost.Children.Clear();
            dragIndex = -1;
            generation++;

            for (var index = 0; index < stops.Count; index++)
            {
                var i = index;
                var rowGeneration = generation;
                var colorBox = ToolUi.Input(stops[i]);
                colorBox.Width = 110;
                colorBox.FontSize = 12;
                colorBox.Height = 30;

                var swatch = new Border
                {
                    Width = 26,
                    Height = 26,
                    CornerRadius = UiShapes.IconContainer,
                    BorderThickness = new Thickness(1),
                    BorderBrush = ThemeTokens.Brush("NekoBorderBrush"),
                    Background = TryColorBrush(stops[i]),
                };

                colorBox.TextChanged += (_, _) =>
                {
                    // 过期回调：这一行已经被重建过，下标不再对应当前色标
                    if (rowGeneration != generation || i >= stops.Count) return;

                    var normalized = NormalizeHex(colorBox.Text ?? string.Empty);
                    if (normalized.Length == 0) return;

                    stops[i] = normalized;
                    swatch.Background = TryColorBrush(normalized);
                    Refresh();
                };

                var remove = new Button
                {
                    Content = L.T("Common.Remove", "移除"),
                    Classes = { "ghost" },
                    Height = 28,
                    FontSize = 11,
                    Padding = new Thickness(10, 0),
                    // 只剩一个色标时不能再删：单个颜色就是纯色输出
                    IsEnabled = stops.Count > 1,
                };
                remove.Click += (_, _) =>
                {
                    if (stops.Count <= 1) return;
                    stops.RemoveAt(i);
                    RebuildStops();
                    Refresh();
                };

                // 拖拽把手：按住上下拖动即可调整色标顺序
                var grip = new Border
                {
                    Width = 22,
                    Height = 30,
                    CornerRadius = UiShapes.IconContainer,
                    Background = Brushes.Transparent,
                    Cursor = new Cursor(StandardCursorType.SizeNorthSouth),
                    Child = new IconParkIcon
                    {
                        Kind = "IconFluentList",
                        Width = 13,
                        Height = 13,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                };
                ToolTip.SetTip(grip, L.T("Creator.Gradient.StopDrag", "按住上下拖动调整顺序"));

                var editor = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Left,
                };
                editor.Children.Add(grip);
                editor.Children.Add(colorBox);
                editor.Children.Add(swatch);
                editor.Children.Add(remove);

                var row = ToolUi.Row(L.T("Creator.Gradient.StopLabel", "色标 {0}", i + 1), editor);

                grip.PointerPressed += (_, args) =>
                {
                    if (!args.GetCurrentPoint(grip).Properties.IsLeftButtonPressed) return;

                    dragIndex = i;
                    args.Pointer.Capture(grip);
                    row.Opacity = 0.55;
                    args.Handled = true;
                };

                grip.PointerReleased += (_, args) =>
                {
                    if (dragIndex != i) return;

                    args.Pointer.Capture(null);
                    row.Opacity = 1;
                    args.Handled = true;

                    int target = Math.Clamp(IndexAt(args.GetPosition(stopsHost).Y), 0, stops.Count - 1);
                    dragIndex = -1;
                    MoveStop(i, target);
                };

                // 指针被系统抢走（切窗口等）时把拖拽状态收干净，别留下半透明的一行
                grip.PointerCaptureLost += (_, _) =>
                {
                    if (dragIndex != i) return;

                    dragIndex = -1;
                    row.Opacity = 1;
                };

                stopsHost.Children.Add(row);
            }
        }

        void Refresh()
        {
            var text = string.IsNullOrEmpty(textBox.Text) ? "Mofumofu" : textBox.Text!;
            var format = formatValues[Math.Clamp(formatCombo.SelectedIndex, 0, formatValues.Length - 1)];
            var control = controlCombo.SelectedIndex == 1 ? '§' : '&';

            preview.Text = text;
            preview.Foreground = BuildGradientBrush(stops);

            output.Text = BuildGradientOutput(
                text,
                stops,
                format,
                control,
                boldCheck.IsChecked == true,
                italicCheck.IsChecked == true,
                underlineCheck.IsChecked == true,
                strikeCheck.IsChecked == true,
                obfuscatedCheck.IsChecked == true);

            status.Text = stops.Count == 1
                ? L.T("Creator.Gradient.Status.Single", "单色输出 · 输出格式：{0}",
                    formatLabels[Math.Clamp(formatCombo.SelectedIndex, 0, formatLabels.Length - 1)])
                : L.T("Creator.Gradient.Status.Summary", "共 {0} 个色标 · 输出格式：{1}", stops.Count,
                    formatLabels[Math.Clamp(formatCombo.SelectedIndex, 0, formatLabels.Length - 1)]);
        }

        textBox.TextChanged += (_, _) => Refresh();
        formatCombo.SelectionChanged += (_, _) => Refresh();
        controlCombo.SelectionChanged += (_, _) => Refresh();
        foreach (var check in new[] { boldCheck, italicCheck, underlineCheck, strikeCheck, obfuscatedCheck })
        {
            check.Click += (_, _) => Refresh();
        }

        var addStop = ToolUi.GhostButton(L.T("Creator.Gradient.AddStop", "添加色标"));
        addStop.Click += (_, _) =>
        {
            if (stops.Count >= 6)
            {
                Shell.Toast(L.T("Creator.Gradient.Toast.MaxStops", "最多 6 个色标"));
                return;
            }

            stops.Add("#F2AE49");
            RebuildStops();
            Refresh();
        };

        var copy = ToolUi.PrimaryButton(L.T("Creator.Gradient.Copy", "复制颜色码"));
        copy.Click += async (_, _) =>
        {
            await CopyToClipboardAsync(output, output.Text ?? string.Empty);
            Shell.Toast(L.T("Creator.Gradient.Toast.Copied", "渐变颜色码已复制到剪贴板"));
        };

        RebuildStops();

        var textGroup = ToolUi.Group("IconFluentFont",
            L.T("Creator.Gradient.Card.Title", "渐变设置"), null,
            ToolUi.Row(L.T("Creator.Gradient.Text", "文字内容"), textBox),
            ToolUi.Row(L.T("Creator.Gradient.Format", "输出格式"), formatCombo),
            ToolUi.Row(L.T("Creator.Gradient.Control", "控制符"), controlCombo));

        var stopsGroup = ToolUi.Group("IconFluentPaint",
            L.T("Creator.Gradient.Stops.Title", "渐变色标"),
            L.T("Creator.Gradient.Card.Hint", "最多 6 个色标，按顺序插值；按住左侧把手可上下拖动排序，只留 1 个即纯色"),
            stopsPanel,
            ToolUi.Actions(addStop));

        var styleGroup = ToolUi.Group("IconFluentFont",
            L.T("Creator.Gradient.Styles", "文字样式"), null,
            ToolUi.Row(L.T("Creator.Gradient.Style.Bold", "粗体"), boldCheck),
            ToolUi.Row(L.T("Creator.Gradient.Style.Italic", "斜体"), italicCheck),
            ToolUi.Row(L.T("Creator.Gradient.Style.Underline", "下划线"), underlineCheck),
            ToolUi.Row(L.T("Creator.Gradient.Style.Strike", "删除线"), strikeCheck),
            ToolUi.Row(L.T("Creator.Gradient.Style.Obfuscated", "乱码"), obfuscatedCheck));

        var previewBlock = ToolUi.SoftBlock(preview);
        previewBlock.Margin = new Thickness(0, 0, 0, 8);

        var previewGroup = ToolUi.FullWidth(ToolUi.Group("IconFluentImage",
            L.T("Creator.Gradient.Preview", "预览与输出"), null,
            previewBlock,
            ToolUi.SoftBlock(output),
            ToolUi.Actions(copy),
            status));

        // 设置 / 色标 / 样式三块半宽相邻，预览与输出独占整行放最后
        content.Children.Add(textGroup);
        content.Children.Add(styleGroup);
        content.Children.Add(stopsGroup);
        content.Children.Add(previewGroup);
        Refresh();
    }
    private static string NormalizeHex(string value)
    {
        var raw = value.Trim().TrimStart('#');
        if (raw.Length == 6 && raw.All(Uri.IsHexDigit)) return $"#{raw.ToUpperInvariant()}";
        if (raw.Length == 3 && raw.All(Uri.IsHexDigit))
        {
            return $"#{raw[0]}{raw[0]}{raw[1]}{raw[1]}{raw[2]}{raw[2]}".ToUpperInvariant();
        }

        return string.Empty;
    }

    private static (int R, int G, int B) HexToRgb(string hex)
    {
        var raw = hex.TrimStart('#');
        if (raw.Length < 6) return (255, 255, 255);

        return (Convert.ToInt32(raw[..2], 16), Convert.ToInt32(raw.Substring(2, 2), 16),
            Convert.ToInt32(raw.Substring(4, 2), 16));
    }

    private static string RgbToHex(double r, double g, double b)
    {
        static string Channel(double value) =>
            ((int)Math.Clamp(Math.Round(value), 0, 255)).ToString("X2");

        return $"#{Channel(r)}{Channel(g)}{Channel(b)}";
    }

    private static string SampleGradient(IReadOnlyList<string> stops, double t)
    {
        if (stops.Count == 0) return "#FFFFFF";
        if (stops.Count == 1) return stops[0];

        var scaled = Math.Clamp(t, 0, 1) * (stops.Count - 1);
        var index = Math.Min(stops.Count - 2, (int)Math.Floor(scaled));
        var fraction = scaled - index;
        var from = HexToRgb(stops[index]);
        var to = HexToRgb(stops[index + 1]);

        return RgbToHex(
            from.R + (to.R - from.R) * fraction,
            from.G + (to.G - from.G) * fraction,
            from.B + (to.B - from.B) * fraction);
    }

    private static List<string?> ComputeCharColors(string text, IReadOnlyList<string> stops)
    {
        var colorable = new List<int>();
        for (var index = 0; index < text.Length; index++)
        {
            if (!char.IsWhiteSpace(text[index])) colorable.Add(index);
        }

        var result = new List<string?>(new string?[text.Length]);
        var total = colorable.Count;
        for (var order = 0; order < colorable.Count; order++)
        {
            var t = total <= 1 ? 0 : (double)order / (total - 1);
            result[colorable[order]] = SampleGradient(stops, t);
        }

        return result;
    }

    private static string ColorCode(string format, string hex, char control)
    {
        var raw = hex.TrimStart('#').ToUpperInvariant();
        switch (format)
        {
            case "section":
                return "§x" + string.Concat(raw.Select(ch => $"§{ch}"));
            case "amp":
                return "&x" + string.Concat(raw.Select(ch => $"&{ch}"));
            case "minimessage":
                return $"<#{raw}>";
            default:
                return $"{control}#{raw}";
        }
    }

    private static string FormatCodes(
        string format, char control,
        bool bold, bool italic, bool underline, bool strikethrough, bool obfuscated)
    {
        if (format == "minimessage")
        {
            var builder = new StringBuilder();
            if (obfuscated) builder.Append("<obfuscated>");
            if (bold) builder.Append("<bold>");
            if (strikethrough) builder.Append("<strikethrough>");
            if (underline) builder.Append("<underlined>");
            if (italic) builder.Append("<italic>");

            return builder.ToString();
        }

        var code = format == "section" ? '§' : control;
        var legacy = new StringBuilder();
        if (obfuscated) legacy.Append(code).Append('k');
        if (bold) legacy.Append(code).Append('l');
        if (strikethrough) legacy.Append(code).Append('m');
        if (underline) legacy.Append(code).Append('n');
        if (italic) legacy.Append(code).Append('o');

        return legacy.ToString();
    }

    private static string BuildGradientOutput(
        string text, IReadOnlyList<string> stops, string format, char control,
        bool bold, bool italic, bool underline, bool strikethrough, bool obfuscated)
    {
        var colors = ComputeCharColors(text, stops);
        var styles = FormatCodes(format, control, bold, italic, underline, strikethrough, obfuscated);
        var builder = new StringBuilder();

        for (var index = 0; index < text.Length; index++)
        {
            var color = colors[index];
            if (color is not null) builder.Append(ColorCode(format, color, control)).Append(styles);
            builder.Append(text[index]);
        }

        return builder.ToString();
    }

    private static IBrush BuildGradientBrush(IReadOnlyList<string> stops)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
        };

        if (stops.Count == 0)
        {
            brush.GradientStops.Add(new GradientStop(Colors.White, 0));
            return brush;
        }

        for (var index = 0; index < stops.Count; index++)
        {
            var offset = stops.Count == 1 ? 0 : (double)index / (stops.Count - 1);
            brush.GradientStops.Add(new GradientStop(Color.Parse(stops[index]), offset));
        }

        return brush;
    }
}
