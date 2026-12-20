using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using MofuCore.Tools;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Services;
using NekoUI.Controls;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

internal sealed partial class ResourcePackStudioPage
{
    private static readonly (string Hex, uint Argb)[] PaletteColors =
    [
        ("#FFFFFF", 0xFFFFFFFFu), ("#D8D8D8", 0xFFD8D8D8u), ("#9E9E9E", 0xFF9E9E9Eu), ("#5A5A5A", 0xFF5A5A5Au),
        ("#2B2B2B", 0xFF2B2B2Bu), ("#000000", 0xFF000000u), ("#E05B5B", 0xFFE05B5Bu), ("#F2AE49", 0xFFF2AE49u),
        ("#F2E14D", 0xFFF2E14Du), ("#4CC38A", 0xFF4CC38Au), ("#3FC6C1", 0xFF3FC6C1u), ("#3C8DFF", 0xFF3C8DFFu),
        ("#8B7CF6", 0xFF8B7CF6u), ("#D96BE8", 0xFFD96BE8u), ("#F26D8C", 0xFFF26D8Cu), ("#8B5A2B", 0xFF8B5A2Bu),
    ];

    private Grid _canvasTab = null!;
    private readonly PixelCanvas _pixelCanvas = new();
    private readonly List<(PixelTool Tool, Button Button)> _canvasToolButtons = [];
    private readonly List<(int Size, Button Button)> _canvasBrushButtons = [];
    private readonly List<(int Size, Button Button)> _canvasSizeButtons = [];
    private TextBox _canvasPathBox = null!;
    private Button _canvasSaveButton = null!;
    private TextBox _hexBox = null!;
    private Slider _alphaSlider = null!;
    private Border _colorPreview = null!;
    private TextBlock _alphaLabel = null!;
    private TextBlock _canvasInfoText = null!;
    private Button _undoButton = null!;
    private Button _redoButton = null!;
    private Button _gridButton = null!;
    private bool _suppressColorSync;
    private int _canvasHoverX = -1;
    private int _canvasHoverY = -1;

    private Control BuildCanvasTab()
    {
        _canvasTab = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto"),
            RowSpacing = 8,
            Margin = new Thickness(12, 8, 12, 12),
        };

        var tools = new WrapPanel { Orientation = Orientation.Horizontal };
        void AddTool(Control control, double right = 4)
        {
            control.Margin = new Thickness(0, 0, right, 4);
            tools.Children.Add(control);
        }

        Button MakePill(string text, string tip, Action onClick)
        {
            var button = new Button
            {
                Classes = { "pill" },
                Height = 28,
                Padding = new Thickness(10, 0),
                FontSize = 12,
                Content = text,
                VerticalAlignment = VerticalAlignment.Center,
            };
            ToolTip.SetTip(button, tip);
            button.Click += (_, _) => onClick();
            return button;
        }

        string pencilLabel = L.T("Creator.ResourcePackStudio.Canvas.Tool.Pencil", "画笔");
        string eraserLabel = L.T("Creator.ResourcePackStudio.Canvas.Tool.Eraser", "橡皮");
        string fillLabel = L.T("Creator.ResourcePackStudio.Canvas.Tool.Fill", "填充");
        string pickerLabel = L.T("Creator.ResourcePackStudio.Canvas.Tool.Eyedropper", "吸管");
        Button pencilButton = MakePill(pencilLabel, $"{pencilLabel} (B)", () => SelectCanvasTool(PixelTool.Pencil));
        AddTool(pencilButton);
        _canvasToolButtons.Add((PixelTool.Pencil, pencilButton));
        Button eraserButton = MakePill(eraserLabel, $"{eraserLabel} (E)", () => SelectCanvasTool(PixelTool.Eraser));
        AddTool(eraserButton);
        _canvasToolButtons.Add((PixelTool.Eraser, eraserButton));
        Button fillButton = MakePill(fillLabel, $"{fillLabel} (G)", () => SelectCanvasTool(PixelTool.Fill));
        AddTool(fillButton);
        _canvasToolButtons.Add((PixelTool.Fill, fillButton));
        Button pickerButton = MakePill(pickerLabel, $"{pickerLabel} (I)", () => SelectCanvasTool(PixelTool.Eyedropper));
        AddTool(pickerButton);
        _canvasToolButtons.Add((PixelTool.Eyedropper, pickerButton));

        AddTool(new Border
        {
            Width = 1,
            Height = 20,
            Background = ThemeTokens.Brush("NekoBorderBrush"),
            Margin = new Thickness(2, 4, 6, 4),
        }, 0);

        for (int size = 1; size <= 4; size++)
        {
            int captured = size;
            Button brushButton = MakePill(size.ToString(CultureInfo.InvariantCulture), L.T("Creator.ResourcePackStudio.Canvas.BrushTip", "笔刷大小 {0}px", size), () => SetBrushSize(captured));
            brushButton.Padding = new Thickness(0);
            brushButton.Width = 26;
            AddTool(brushButton, 3);
            _canvasBrushButtons.Add((size, brushButton));
        }

        AddTool(new Border
        {
            Width = 1,
            Height = 20,
            Background = ThemeTokens.Brush("NekoBorderBrush"),
            Margin = new Thickness(2, 4, 6, 4),
        }, 0);

        _undoButton = new Button
        {
            Classes = { "ghost", "small" },
            Height = 28,
            Padding = new Thickness(9, 0),
            FontSize = 11.5,
            Content = L.T("Creator.ResourcePackStudio.Canvas.Undo", "撤销"),
            IsEnabled = false,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(_undoButton, "Ctrl+Z");
        _undoButton.Click += (_, _) => _pixelCanvas.Undo();
        AddTool(_undoButton);

        _redoButton = new Button
        {
            Classes = { "ghost", "small" },
            Height = 28,
            Padding = new Thickness(9, 0),
            FontSize = 11.5,
            Content = L.T("Creator.ResourcePackStudio.Canvas.Redo", "重做"),
            IsEnabled = false,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(_redoButton, "Ctrl+Y");
        _redoButton.Click += (_, _) => _pixelCanvas.Redo();
        AddTool(_redoButton);

        _gridButton = MakePill(L.T("Creator.ResourcePackStudio.Canvas.Grid", "网格"), L.T("Creator.ResourcePackStudio.Canvas.GridTip", "显示 / 隐藏像素网格"), ToggleCanvasGrid);
        _gridButton.Classes.Set("active", true);
        AddTool(_gridButton);

        Grid.SetRow(tools, 0);
        _canvasTab.Children.Add(tools);

        // 画布与右侧颜色工具
        var canvasHost = new Border
        {
            Classes = { "card-soft" },
            Padding = new Thickness(4),
            ClipToBounds = true,
            Child = _pixelCanvas,
        };
        _pixelCanvas.MinHeight = 240;
        _pixelCanvas.HorizontalAlignment = HorizontalAlignment.Stretch;
        _pixelCanvas.VerticalAlignment = VerticalAlignment.Stretch;

        var right = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Top };
        right.Children.Add(new TextBlock
        {
            Text = L.T("Creator.ResourcePackStudio.Canvas.Color", "颜色"),
            FontSize = 11.5,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
        });

        _colorPreview = new Border
        {
            Height = 38,
            CornerRadius = new CornerRadius(8),
            BorderBrush = ThemeTokens.Brush("NekoBorderBrush"),
            BorderThickness = new Thickness(1),
            Background = Brushes.White,
        };
        right.Children.Add(_colorPreview);

        _hexBox = new TextBox
        {
            Height = 30,
            FontSize = 12,
            FontFamily = ThemeTokens.MonoFont,
            MaxLength = 9,
            Text = "#FFFFFF",
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        _hexBox.TextChanged += (_, _) => OnHexColorChanged();
        right.Children.Add(_hexBox);

        _alphaLabel = new TextBlock
        {
            Text = L.T("Creator.ResourcePackStudio.Canvas.Alpha", "不透明度 {0}", 255),
            FontSize = 11,
            Foreground = ThemeTokens.Brush("NekoDimBrush"),
        };
        right.Children.Add(_alphaLabel);

        _alphaSlider = new Slider
        {
            Minimum = 0,
            Maximum = 255,
            Value = 255,
            Height = 24,
            SmallChange = 1,
            LargeChange = 16,
        };
        _alphaSlider.PropertyChanged += (_, e) =>
        {
            if (e.Property == RangeBase.ValueProperty)
            {
                OnAlphaChanged();
            }
        };
        right.Children.Add(_alphaSlider);

        right.Children.Add(new TextBlock
        {
            Text = L.T("Creator.ResourcePackStudio.Canvas.Palette", "调色板"),
            FontSize = 11.5,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
            Margin = new Thickness(0, 4, 0, 0),
        });

        var palette = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach ((string hex, uint argb) in PaletteColors)
        {
            uint captured = argb;
            byte alpha = (byte)(argb >> 24);
            byte red = (byte)(argb >> 16);
            byte green = (byte)(argb >> 8);
            byte blue = (byte)argb;
            var swatch = new Button
            {
                Width = 22,
                Height = 22,
                Padding = new Thickness(0),
                Margin = new Thickness(0, 0, 4, 4),
                Background = new SolidColorBrush(Color.FromArgb(alpha, red, green, blue)),
                BorderBrush = ThemeTokens.Brush("NekoBorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
            };
            ToolTip.SetTip(swatch, hex);
            swatch.Click += (_, _) => SetPrimaryColor(captured);
            palette.Children.Add(swatch);
        }

        right.Children.Add(palette);

        right.Children.Add(new TextBlock
        {
            Text = L.T("Creator.ResourcePackStudio.Canvas.Size", "画布尺寸"),
            FontSize = 11.5,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
            Margin = new Thickness(0, 4, 0, 0),
        });

        var sizes = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*,*,*"),
            ColumnSpacing = 4,
        };
        int sizeColumn = 0;
        foreach (int size in ResolutionValues)
        {
            int captured = size;
            var button = new Button
            {
                Classes = { "pill" },
                Height = 26,
                Padding = new Thickness(0),
                FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Content = size.ToString(CultureInfo.InvariantCulture),
            };
            ToolTip.SetTip(button, L.T("Creator.ResourcePackStudio.Canvas.ResizeTip", "缩放画布到 {0}×{0}（最近邻）", size));
            button.Click += (_, _) => ResizeCanvasTo(captured);
            Grid.SetColumn(button, sizeColumn++);
            sizes.Children.Add(button);
            _canvasSizeButtons.Add((size, button));
        }

        right.Children.Add(sizes);

        var clearButton = new Button
        {
            Classes = { "ghost", "small" },
            Height = 28,
            FontSize = 11.5,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Content = L.T("Creator.ResourcePackStudio.Canvas.Clear", "清空画布"),
        };
        clearButton.Click += (_, _) => ClearCanvas();
        right.Children.Add(clearButton);
        Grid.SetColumn(right, 2);

        var middle = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,10,132"),
            RowDefinitions = new RowDefinitions("*"),
        };
        Grid.SetRow(middle, 1);
        middle.Children.Add(canvasHost);
        middle.Children.Add(right);
        _canvasTab.Children.Add(middle);

        // 保存路径
        var pathPanel = new StackPanel { Spacing = 4 };
        pathPanel.Children.Add(new TextBlock
        {
            Text = L.T("Creator.ResourcePackStudio.Canvas.PathLabel", "贴图保存路径（PNG）"),
            FontSize = 11.5,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
        });
        _canvasPathBox = new TextBox
        {
            Height = 32,
            FontSize = 11.5,
            FontFamily = ThemeTokens.MonoFont,
            PlaceholderText = "assets/minecraft/textures/item/my_item.png",
        };
        _canvasSaveButton = new Button
        {
            Classes = { "primary" },
            Height = 32,
            Padding = new Thickness(12, 0),
            Content = L.T("Creator.ResourcePackStudio.Canvas.Save", "保存到资源包"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _canvasSaveButton.Click += (_, _) => SaveCanvasToProject();
        var pathGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8,
        };
        pathGrid.Children.Add(_canvasPathBox);
        Grid.SetColumn(_canvasSaveButton, 1);
        pathGrid.Children.Add(_canvasSaveButton);
        pathPanel.Children.Add(pathGrid);
        Grid.SetRow(pathPanel, 2);
        _canvasTab.Children.Add(pathPanel);

        _canvasInfoText = new TextBlock
        {
            Text = L.T("Creator.ResourcePackStudio.Canvas.Info", "{0} × {1} 像素", 16, 16),
            FontSize = 11,
            Foreground = ThemeTokens.Brush("NekoDimBrush"),
            TextWrapping = TextWrapping.Wrap,
        };
        Grid.SetRow(_canvasInfoText, 3);
        _canvasTab.Children.Add(_canvasInfoText);

        _pixelCanvas.Edited += () =>
        {
            UpdateCanvasInfo();
            UpdateCanvasSizeButtons();
        };
        _pixelCanvas.HistoryChanged += UpdateCanvasButtons;
        _pixelCanvas.ColorPicked += SetPrimaryColor;
        _pixelCanvas.CursorMoved += (x, y) =>
        {
            _canvasHoverX = x;
            _canvasHoverY = y;
            UpdateCanvasInfo();
        };

        _pixelCanvas.NewImage(16, 16);
        SelectCanvasTool(PixelTool.Pencil);
        SetBrushSize(1);
        SyncColorControls(0xFFFFFFFFu);
        UpdateCanvasInfo();
        UpdateCanvasButtons();
        UpdateCanvasSizeButtons();
        return _canvasTab;
    }

    private void SelectCanvasTool(PixelTool tool)
    {
        _pixelCanvas.Tool = tool;
        foreach ((PixelTool item, Button button) in _canvasToolButtons)
        {
            button.Classes.Set("active", item == tool);
        }
    }

    private void SetBrushSize(int size)
    {
        _pixelCanvas.BrushSize = size;
        foreach ((int item, Button button) in _canvasBrushButtons)
        {
            button.Classes.Set("active", item == _pixelCanvas.BrushSize);
        }
    }

    private void ToggleCanvasGrid()
    {
        _pixelCanvas.ShowGrid = !_pixelCanvas.ShowGrid;
        _gridButton.Classes.Set("active", _pixelCanvas.ShowGrid);
    }

    private void UpdateCanvasButtons()
    {
        if (_undoButton is null)
        {
            return;
        }

        _undoButton.IsEnabled = _pixelCanvas.CanUndo;
        _redoButton.IsEnabled = _pixelCanvas.CanRedo;
    }

    private void UpdateCanvasSizeButtons()
    {
        if (_canvasSizeButtons.Count == 0)
        {
            return;
        }

        bool square = _pixelCanvas.PixelWidth == _pixelCanvas.PixelHeight;
        foreach ((int size, Button button) in _canvasSizeButtons)
        {
            button.Classes.Set("active", square && _pixelCanvas.PixelWidth == size);
        }
    }

    private void UpdateCanvasInfo()
    {
        if (_canvasInfoText is null)
        {
            return;
        }

        string text = L.T("Creator.ResourcePackStudio.Canvas.Info", "{0} × {1} 像素", _pixelCanvas.PixelWidth, _pixelCanvas.PixelHeight);
        if (_canvasHoverX >= 0 && _canvasHoverY >= 0)
        {
            text += L.T("Creator.ResourcePackStudio.Canvas.Cursor", " · 光标 ({0}, {1})", _canvasHoverX, _canvasHoverY);
        }

        _canvasInfoText.Text = text;
    }

    private void SetPrimaryColor(uint argb)
    {
        _pixelCanvas.PrimaryColor = argb;
        SyncColorControls(argb);
    }

    private void SyncColorControls(uint argb)
    {
        if (_hexBox is null)
        {
            return;
        }

        _suppressColorSync = true;
        _hexBox.Text = $"#{argb & 0x00FFFFFFu:X6}";
        _alphaSlider.Value = (byte)(argb >> 24);
        _suppressColorSync = false;
        UpdateColorPreview();
    }

    private void OnHexColorChanged()
    {
        if (_suppressColorSync || _alphaSlider is null)
        {
            return;
        }

        if (!TryParseHexColor(_hexBox.Text, out uint rgb))
        {
            return;
        }

        byte alpha = (byte)Math.Clamp((int)Math.Round(_alphaSlider.Value), 0, 255);
        _pixelCanvas.PrimaryColor = ((uint)alpha << 24) | rgb;
        UpdateColorPreview();
    }

    private void OnAlphaChanged()
    {
        if (_suppressColorSync || _colorPreview is null)
        {
            return;
        }

        byte alpha = (byte)Math.Clamp((int)Math.Round(_alphaSlider.Value), 0, 255);
        uint rgb = _pixelCanvas.PrimaryColor & 0x00FFFFFFu;
        _pixelCanvas.PrimaryColor = ((uint)alpha << 24) | rgb;
        UpdateColorPreview();
    }

    private void UpdateColorPreview()
    {
        if (_colorPreview is null)
        {
            return;
        }

        uint argb = _pixelCanvas.PrimaryColor;
        _colorPreview.Background = new SolidColorBrush(Color.FromArgb(
            (byte)(argb >> 24),
            (byte)(argb >> 16),
            (byte)(argb >> 8),
            (byte)argb));
        _alphaLabel.Text = L.T("Creator.ResourcePackStudio.Canvas.Alpha", "不透明度 {0}", (byte)(argb >> 24));
    }

    private static bool TryParseHexColor(string? text, out uint rgb)
    {
        rgb = 0;
        string value = (text ?? string.Empty).Trim();
        if (value.StartsWith('#'))
        {
            value = value[1..];
        }

        if (value.Length == 3)
        {
            value = string.Concat(value[0], value[0], value[1], value[1], value[2], value[2]);
        }

        if (value.Length != 6 || !uint.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint parsed))
        {
            return false;
        }

        rgb = parsed & 0x00FFFFFFu;
        return true;
    }

    private void ResizeCanvasTo(int size)
    {
        if (_busy)
        {
            return;
        }

        if (_pixelCanvas.PixelWidth == size && _pixelCanvas.PixelHeight == size)
        {
            return;
        }

        _pixelCanvas.ResizeNearest(size, size);
        UpdateCanvasInfo();
        UpdateCanvasSizeButtons();
        SetStatus(L.T("Creator.ResourcePackStudio.Status.CanvasResized", "画布已缩放到 {0}×{0}（最近邻采样）", size));
    }

    private void ClearCanvas()
    {
        if (_busy)
        {
            return;
        }

        _pixelCanvas.Clear();
        UpdateCanvasInfo();
    }

    private void StartNewTexture()
    {
        if (_busy)
        {
            return;
        }

        string suggested = "assets/minecraft/textures/item/my_texture.png";
        int counter = 1;
        while (ResourcePackMake.GetFile(_project, suggested) is not null)
        {
            suggested = $"assets/minecraft/textures/item/my_texture_{counter++}.png";
        }

        int size = ResolutionSize(_project.Resolution);
        _canvasPathBox.Text = suggested;
        _pixelCanvas.NewImage(size, size);
        _canvasHoverX = -1;
        _canvasHoverY = -1;
        UpdateCanvasInfo();
        UpdateCanvasSizeButtons();
        SelectTab(0);
        _pixelCanvas.Focus();
        SetStatus(L.T("Creator.ResourcePackStudio.Status.NewTexture", "已新建 {0}×{0} 透明画布，绘制后点「保存到资源包」写入。", size));
    }

    private void SaveCanvasToProject()
    {
        if (_busy)
        {
            return;
        }

        string rawPath = (_canvasPathBox.Text ?? string.Empty).Trim().Replace('\\', '/');
        if (rawPath.Length == 0)
        {
            string needPath = L.T("Creator.ResourcePackStudio.Status.NeedPath", "请先填写贴图保存路径（以 .png 结尾）");
            SetStatus(needPath);
            Shell.Toast(needPath);
            _canvasPathBox.Focus();
            return;
        }

        if (!rawPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
        {
            rawPath += ".png";
        }

        try
        {
            string cleaned = ResourcePackMake.CleanArchivePath(rawPath);
            byte[] png = _pixelCanvas.EncodePng();
            ResourcePackMake.AddTexture(_project, cleaned, png);
            _canvasPathBox.Text = cleaned;
            _selectedFilePath = cleaned;
            RefreshFileList(selectPath: cleaned);
            RefreshInspector();
            RefreshIconPreview();
            MarkDirty();
            string message = L.T("Creator.ResourcePackStudio.Status.TextureSaved", "已保存贴图：{0}（{1} × {2}）", cleaned, _pixelCanvas.PixelWidth, _pixelCanvas.PixelHeight);
            SetStatus(message);
            Shell.Toast(L.T("Creator.ResourcePackStudio.Toast.TextureSaved", "贴图已保存：{0}", Path.GetFileName(cleaned)));
        }
        catch (Exception ex)
        {
            string message = L.T("Creator.ResourcePackStudio.Status.TextureSaveFailed", "保存贴图失败：{0}", ex.Message);
            SetStatus(message);
            Shell.Toast(message);
        }
    }
}
