using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using NekoUI.Services;

namespace NekoUI.Controls;

/// <summary>
/// 取色器：色相环 + 饱和度圆盘 + 明度条，配 HEX / RGB 输入与「原色 / 新色」预览条（点预览条复制色值）。
/// 库内不做多语言：HEX 非法提示通过 <see cref="InvalidHexMessage"/> 传入，
/// 复制、按 Enter 确认等动作以事件交给宿主处理。
/// </summary>
public class NekoColorPicker : TemplatedControl
{
    private const string DefaultInvalidHexMessage = "Invalid color; use #RRGGBB";
    private static readonly FontFamily Mono = new("Consolas, Cascadia Mono, monospace");

    public static readonly StyledProperty<Color> ColorProperty =
        AvaloniaProperty.Register<NekoColorPicker, Color>(nameof(Color), Avalonia.Media.Colors.White);

    /// <summary>预览条左侧的「原色」，一般设为打开取色器时的颜色。</summary>
    public static readonly StyledProperty<Color> OriginalColorProperty =
        AvaloniaProperty.Register<NekoColorPicker, Color>(nameof(OriginalColor), Avalonia.Media.Colors.White);

    public static readonly StyledProperty<string> InvalidHexMessageProperty =
        AvaloniaProperty.Register<NekoColorPicker, string>(nameof(InvalidHexMessage), DefaultInvalidHexMessage);

    private readonly ColorWheel _wheel;
    private readonly TextBox _hexBox;
    private readonly TextBox _redBox;
    private readonly TextBox _greenBox;
    private readonly TextBox _blueBox;
    private readonly TextBlock _hexError;
    private readonly Border _originalSwatch;
    private readonly Border _previewBar;
    private readonly TextBlock _previewHex;
    private readonly SolidColorBrush _previewBrush;
    private readonly SolidColorBrush _previewTextBrush;
    private bool _syncing;
    private bool _editingHex;

    /// <summary>颜色变化：拖动、键盘微调、输入合法 HEX、外部设色都会连续触发。</summary>
    public event Action<Color>? ColorChanged;

    /// <summary>在任意输入框按 Enter：先提交输入框里的文本，再触发。</summary>
    public event Action<Color>? Confirmed;

    /// <summary>点击预览条且色值已写入剪贴板。</summary>
    public event Action<string>? HexCopied;

    /// <summary>点击预览条但剪贴板不可用。</summary>
    public event Action? HexCopyFailed;

    public Color Color
    {
        get => GetValue(ColorProperty);
        set => SetValue(ColorProperty, value);
    }

    public Color OriginalColor
    {
        get => GetValue(OriginalColorProperty);
        set => SetValue(OriginalColorProperty, value);
    }

    public string InvalidHexMessage
    {
        get => GetValue(InvalidHexMessageProperty);
        set => SetValue(InvalidHexMessageProperty, value);
    }

    /// <summary>当前颜色的 #RRGGBB 大写色值。</summary>
    public string Hex => ToHex(Color);

    public NekoColorPicker()
    {
        _wheel = new ColorWheel
        {
            Height = 300,
            MinWidth = 320,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        _hexBox = new TextBox
        {
            Width = 128,
            Height = 34,
            MaxLength = 9,
            VerticalAlignment = VerticalAlignment.Center,
            FontFamily = Mono,
        };
        _redBox = ChannelBox();
        _greenBox = ChannelBox();
        _blueBox = ChannelBox();

        _hexError = new TextBlock
        {
            Text = DefaultInvalidHexMessage,
            FontSize = 11,
            Foreground = NekoTokens.Brush("NekoDangerBrush"),
            IsVisible = false,
            TextWrapping = TextWrapping.Wrap,
        };

        _originalSwatch = new Border
        {
            Width = 22,
            Height = 22,
            CornerRadius = NekoShape.Full,
            BorderThickness = new Thickness(1),
            BorderBrush = NekoTokens.Brush("NekoBorderBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _previewBrush = new SolidColorBrush(Avalonia.Media.Colors.White);
        _previewTextBrush = new SolidColorBrush(Avalonia.Media.Colors.White);
        _previewHex = new TextBlock
        {
            FontFamily = Mono,
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Foreground = _previewTextBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _previewBar = new Border
        {
            Height = 36,
            CornerRadius = NekoShape.Full,
            Background = _previewBrush,
            Child = _previewHex,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        var previewRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 8,
            Children = { _originalSwatch, _previewBar },
        };
        Grid.SetColumn(_previewBar, 1);

        var fields = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children =
            {
                Field("HEX", _hexBox, null),
                Field("R", _redBox, NekoTokens.Brush("NekoDangerBrush")),
                Field("G", _greenBox, NekoTokens.Brush("NekoSuccessBrush")),
                Field("B", _blueBox, NekoTokens.Brush("NekoInfoBrush")),
            },
        };

        Template = new FuncControlTemplate<NekoColorPicker>((_, _) => new StackPanel
        {
            Spacing = 12,
            Children = { _wheel, fields, _hexError, previewRow },
        });

        _wheel.ColorChanged += color => SetCurrentValue(ColorProperty, color);

        _hexBox.TextChanged += (_, _) =>
        {
            if (_syncing) return;

            var text = _hexBox.Text?.Trim() ?? string.Empty;
            if (TryParseHex(text) is not { } parsed)
            {
                _hexError.IsVisible = text.Length > 0;
                return;
            }

            // 输入过程中不改写 HEX 框本身，免得打断输入
            _editingHex = true;
            try
            {
                SetCurrentValue(ColorProperty, Opaque(parsed));
                _hexError.IsVisible = false;
            }
            finally
            {
                _editingHex = false;
            }
        };
        _hexBox.LostFocus += (_, _) => CommitFields();
        _hexBox.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;

            e.Handled = true;
            CommitFields();
            Confirmed?.Invoke(Color);
        };

        foreach (var box in new[] { _redBox, _greenBox, _blueBox })
        {
            box.LostFocus += (_, _) => CommitFields();
            box.KeyDown += OnChannelKeyDown;
        }

        _previewBar.PointerPressed += async (_, e) =>
        {
            e.Handled = true;
            var hex = Hex;
            if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
            {
                HexCopyFailed?.Invoke();
                return;
            }

            await clipboard.SetTextAsync(hex);
            HexCopied?.Invoke(hex);
        };

        _originalSwatch.Background = new SolidColorBrush(OriginalColor);
        SyncFields(Color);
        UpdatePreview(Color);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == ColorProperty)
        {
            if (_syncing || change.NewValue is not Color color) return;

            SyncFields(color, keepHex: _editingHex);
            UpdatePreview(color);
            ColorChanged?.Invoke(color);
        }
        else if (change.Property == OriginalColorProperty && change.NewValue is Color original)
        {
            _originalSwatch.Background = new SolidColorBrush(original);
        }
        else if (change.Property == InvalidHexMessageProperty && change.NewValue is string message)
        {
            _hexError.Text = message;
        }
    }

    /// <summary>
    /// 把输入框里尚未提交的文本规整成合法色值：HEX 补全成 #RRGGBB（非法则回退到当前色），
    /// RGB 钳到 0-255。读 <see cref="Color"/> 之前调用可拿到输入框里的最新值。
    /// </summary>
    public void CommitFields()
    {
        var color = Color;

        // HEX 与当前色一致（或非法）时不采纳，免得盖住 RGB 输入框里还没提交的值
        if (TryParseHex(_hexBox.Text) is { } parsed
            && !string.Equals(ToHex(parsed), ToHex(color), StringComparison.OrdinalIgnoreCase))
        {
            color = Opaque(parsed);
            SyncFields(color);
        }

        var fromRgb = Color.FromArgb(255,
            ClampChannel(_redBox.Text, color.R),
            ClampChannel(_greenBox.Text, color.G),
            ClampChannel(_blueBox.Text, color.B));

        if (fromRgb != Color) SetCurrentValue(ColorProperty, fromRgb);
        // 没变化时也要把文本规整成 #RRGGBB
        SyncFields(fromRgb);
    }

    private void OnChannelKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Up or Key.Down)
        {
            // 方向键微调，Shift 一次 10
            var box = (TextBox)sender!;
            var step = (e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 10 : 1) * (e.Key == Key.Down ? -1 : 1);
            box.Text = Math.Clamp(ClampChannel(box.Text, 0) + step, 0, 255).ToString();
            CommitFields();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitFields();
            Confirmed?.Invoke(Color);
        }
    }

    private void SyncFields(Color color, bool keepHex = false)
    {
        _syncing = true;
        try
        {
            if (_wheel.Color != color) _wheel.Color = color;
            if (!keepHex) _hexBox.Text = ToHex(color);
            _redBox.Text = color.R.ToString();
            _greenBox.Text = color.G.ToString();
            _blueBox.Text = color.B.ToString();
            _hexError.IsVisible = false;
        }
        finally
        {
            _syncing = false;
        }
    }

    private void UpdatePreview(Color color)
    {
        _previewBrush.Color = color;
        _previewHex.Text = ToHex(color);
        // 浅色底换深色字，保证色值可读
        _previewTextBrush.Color = color.R * 0.299 + color.G * 0.587 + color.B * 0.114 > 140
            ? Color.Parse("#06121A")
            : Avalonia.Media.Colors.White;
    }

    private static TextBox ChannelBox() => new()
    {
        Width = 58,
        Height = 34,
        MaxLength = 3,
        TextAlignment = TextAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private static Control Field(string label, Control box, IBrush? labelBrush)
    {
        var caption = new TextBlock
        {
            Text = label,
            FontSize = 11,
            Foreground = labelBrush ?? NekoTokens.Brush("NekoDimBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
        };

        var stack = new StackPanel { Spacing = 4 };
        stack.Children.Add(caption);
        stack.Children.Add(box);
        return stack;
    }

    private static Color Opaque(Color color) => Color.FromArgb(255, color.R, color.G, color.B);

    private static byte ClampChannel(string? text, byte fallback) =>
        int.TryParse((text ?? string.Empty).Trim(), out var value)
            ? (byte)Math.Clamp(value, 0, 255)
            : fallback;

    public static string ToHex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    /// <summary>接受 #RGB / #RRGGBB / #RRGGBBAA，有没有 # 都行。</summary>
    public static Color? TryParseHex(string? text)
    {
        var s = (text ?? string.Empty).Trim().TrimStart('#');
        if (s.Length == 3)
        {
            s = string.Concat(s[0], s[0], s[1], s[1], s[2], s[2]);
        }

        if (s.Length != 6 && s.Length != 8) return null;
        if (!uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value)) return null;

        var alpha = s.Length == 8 ? (byte)(value >> 24) : (byte)255;
        return Color.FromArgb(alpha, (byte)(value >> 16), (byte)(value >> 8), (byte)value);
    }
}
