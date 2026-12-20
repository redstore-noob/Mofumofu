using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using MofuCore.Tools;
using Mofumofu.Launcher.Services;

namespace Mofumofu.Launcher.Controls;

/// <summary>像素画板工具。</summary>
public enum PixelTool
{
    Pencil,
    Eraser,
    Fill,
    Eyedropper,
}

/// <summary>
/// 像素贴图画板：棋盘透明底 + 最近邻放大渲染，支持画笔、橡皮、油漆桶、吸管、撤销重做与画布缩放。
/// 像素数据保持 RGBA 直通 alpha，保存时交给 MofuCore 的 PNG 编码器。
/// </summary>
public sealed class PixelCanvas : Control
{
    public const int MaximumUndo = 64;
    private const int MaximumBrushSize = 4;
    private const double CanvasPadding = 10;

    private sealed record HistoryState(int Width, int Height, byte[] Rgba);

    private readonly List<HistoryState> _undo = [];
    private readonly List<HistoryState> _redo = [];

    private int _width = 16;
    private int _height = 16;
    private byte[] _rgba = new byte[16 * 16 * 4];
    private WriteableBitmap? _bitmap;

    private PixelTool _tool = PixelTool.Pencil;
    private uint _primaryColor = 0xFFFFFFFFu;
    private int _brushSize = 1;
    private bool _showGrid = true;

    private HistoryState? _pending;
    private bool _pendingChanged;
    private bool _drawing;
    private int _lastX = -1;
    private int _lastY = -1;

    private int _hoverX = -1;
    private int _hoverY = -1;
    private bool _hasHover;

    public PixelCanvas()
    {
        Focusable = true;
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Cross);
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.None);
    }

    public event Action? Edited;

    public event Action? HistoryChanged;

    public event Action<uint>? ColorPicked;

    public event Action<int, int>? CursorMoved;

    public int PixelWidth => _width;

    public int PixelHeight => _height;

    public bool CanUndo => _undo.Count > 0;

    public bool CanRedo => _redo.Count > 0;

    public PixelTool Tool
    {
        get => _tool;
        set
        {
            if (_tool == value)
            {
                return;
            }

            _tool = value;
            InvalidateVisual();
        }
    }

    public uint PrimaryColor
    {
        get => _primaryColor;
        set
        {
            if (_primaryColor == value)
            {
                return;
            }

            _primaryColor = value;
            InvalidateVisual();
        }
    }

    public int BrushSize
    {
        get => _brushSize;
        set
        {
            int clamped = Math.Clamp(value, 1, MaximumBrushSize);
            if (_brushSize == clamped)
            {
                return;
            }

            _brushSize = clamped;
            InvalidateVisual();
        }
    }

    public bool ShowGrid
    {
        get => _showGrid;
        set
        {
            if (_showGrid == value)
            {
                return;
            }

            _showGrid = value;
            InvalidateVisual();
        }
    }

    public void SetImage(ResourcePackImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        _width = image.Width;
        _height = image.Height;
        _rgba = (byte[])image.Rgba.Clone();
        ResetHistory();
        RebuildBitmap();
        InvalidateVisual();
        Edited?.Invoke();
    }

    public void SetImage(int width, int height, byte[] rgba)
    {
        SetImage(new ResourcePackImage(width, height, (byte[])rgba.Clone()));
    }

    public void NewImage(int width, int height, uint fill = 0)
    {
        ResourcePackImage image = fill == 0
            ? new ResourcePackImage(Math.Clamp(width, 1, 512), Math.Clamp(height, 1, 512),
                new byte[Math.Clamp(width, 1, 512) * Math.Clamp(height, 1, 512) * 4])
            : ResourcePackPng.CreateSolid(Math.Clamp(width, 1, 512), Math.Clamp(height, 1, 512), fill);
        SetImage(image);
    }

    public byte[] GetRgbaCopy() => (byte[])_rgba.Clone();

    public byte[] EncodePng() => ResourcePackPng.Encode(_width, _height, _rgba);

    public bool IsEmpty()
    {
        for (int index = 0; index < _rgba.Length; index++)
        {
            if (_rgba[index] != 0)
            {
                return false;
            }
        }

        return true;
    }

    public void Undo()
    {
        if (_undo.Count == 0)
        {
            return;
        }

        _redo.Add(CaptureState());
        HistoryState state = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        RestoreState(state);
        Edited?.Invoke();
    }

    public void Redo()
    {
        if (_redo.Count == 0)
        {
            return;
        }

        _undo.Add(CaptureState());
        HistoryState state = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        RestoreState(state);
        Edited?.Invoke();
    }

    public void Clear()
    {
        BeginEdit();
        Array.Clear(_rgba, 0, _rgba.Length);
        _pendingChanged = !IsEmptyBefore(_pending);
        if (CommitEdit())
        {
            RebuildBitmap();
            InvalidateVisual();
            Edited?.Invoke();
        }
    }

    public void ResizeNearest(int width, int height)
    {
        int targetWidth = Math.Clamp(width, 1, 512);
        int targetHeight = Math.Clamp(height, 1, 512);
        if (targetWidth == _width && targetHeight == _height)
        {
            return;
        }

        BeginEdit();
        ResourcePackImage resized = ResourcePackPng.ResizeNearest(
            new ResourcePackImage(_width, _height, _rgba),
            targetWidth,
            targetHeight);
        _width = targetWidth;
        _height = targetHeight;
        _rgba = resized.Rgba;
        _pendingChanged = true;
        CommitEdit();
        RebuildBitmap();
        InvalidateVisual();
        Edited?.Invoke();
    }

    public void PickColor(int x, int y)
    {
        if (x < 0 || y < 0 || x >= _width || y >= _height)
        {
            return;
        }

        ColorPicked?.Invoke(ReadArgb(x, y));
    }

    // ---------------- 渲染 ----------------

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        double width = Bounds.Width;
        double height = Bounds.Height;
        if (width < 1 || height < 1)
        {
            return;
        }

        context.FillRectangle(ThemeTokens.Brush("NekoFieldSoftBrush"), new Rect(0, 0, width, height));
        if (!TryGetCanvasMetrics(out Rect canvasRect, out double scale))
        {
            return;
        }

        using (context.PushClip(canvasRect))
        {
            IBrush light = ThemeTokens.WithAlpha("NekoTextBrush", 0.10);
            IBrush dark = ThemeTokens.WithAlpha("NekoTextBrush", 0.04);
            context.FillRectangle(dark, canvasRect);
            const double CheckerSize = 8;
            int columns = (int)Math.Ceiling(canvasRect.Width / CheckerSize);
            int rows = (int)Math.Ceiling(canvasRect.Height / CheckerSize);
            for (int row = 0; row < rows; row++)
            {
                for (int column = 0; column < columns; column++)
                {
                    if (((row + column) & 1) == 0)
                    {
                        double x = canvasRect.X + column * CheckerSize;
                        double y = canvasRect.Y + row * CheckerSize;
                        context.FillRectangle(
                            light,
                            new Rect(
                                x,
                                y,
                                Math.Min(CheckerSize, canvasRect.Right - x),
                                Math.Min(CheckerSize, canvasRect.Bottom - y)));
                    }
                }
            }

            if (_bitmap is not null)
            {
                context.DrawImage(
                    _bitmap,
                    new Rect(0, 0, _width, _height),
                    canvasRect);
            }

            if (_showGrid && scale >= 5)
            {
                IBrush gridBrush = ThemeTokens.WithAlpha("NekoTextBrush", 0.16);
                var gridPen = new Pen(gridBrush, 1);
                for (int x = 1; x < _width; x++)
                {
                    double px = canvasRect.X + x * scale;
                    context.DrawLine(gridPen, new Point(px, canvasRect.Y), new Point(px, canvasRect.Bottom));
                }

                for (int y = 1; y < _height; y++)
                {
                    double py = canvasRect.Y + y * scale;
                    context.DrawLine(gridPen, new Point(canvasRect.X, py), new Point(canvasRect.Right, py));
                }
            }

            if (_hasHover && _hoverX >= 0 && _hoverY >= 0 && _hoverX < _width && _hoverY < _height)
            {
                int size = _tool is PixelTool.Pencil or PixelTool.Eraser ? _brushSize : 1;
                int start = -(size / 2);
                int left = Math.Clamp(_hoverX + start, 0, _width - 1);
                int top = Math.Clamp(_hoverY + start, 0, _height - 1);
                int right = Math.Clamp(_hoverX + start + size, 1, _width);
                int bottom = Math.Clamp(_hoverY + start + size, 1, _height);
                var hoverRect = new Rect(
                    canvasRect.X + left * scale,
                    canvasRect.Y + top * scale,
                    Math.Max(1, right - left) * scale,
                    Math.Max(1, bottom - top) * scale);
                context.DrawRectangle(
                    ThemeTokens.WithAlpha("NekoAccentBrush", 0.12),
                    new Pen(ThemeTokens.Brush("NekoAccentBrush"), 1.5),
                    hoverRect);
            }
        }

        context.DrawRectangle(null, new Pen(ThemeTokens.Brush("NekoBorderBrush"), 1), canvasRect);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = double.IsInfinity(availableSize.Width) ? 360 : availableSize.Width;
        double height = double.IsInfinity(availableSize.Height) ? 360 : availableSize.Height;
        return new Size(width, height);
    }

    // ---------------- 输入 ----------------

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        PointerPoint point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (!TryMapToPixel(point.Position, out int px, out int py))
        {
            return;
        }

        e.Handled = true;
        if (_tool == PixelTool.Eyedropper)
        {
            ColorPicked?.Invoke(ReadArgb(px, py));
            return;
        }

        BeginEdit();
        if (_tool == PixelTool.Fill)
        {
            FillAt(px, py);
            if (CommitEdit())
            {
                RebuildBitmap();
                InvalidateVisual();
                Edited?.Invoke();
            }
            else
            {
                _pending = null;
            }

            return;
        }

        _drawing = true;
        _lastX = px;
        _lastY = py;
        e.Pointer.Capture(this);
        PaintBrushAt(px, py);
        RebuildBitmap();
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        Point position = e.GetPosition(this);
        if (TryMapToPixel(position, out int px, out int py))
        {
            if (!_hasHover || _hoverX != px || _hoverY != py)
            {
                _hoverX = px;
                _hoverY = py;
                _hasHover = true;
                CursorMoved?.Invoke(px, py);
                if (!_drawing)
                {
                    InvalidateVisual();
                }
            }

            if (_drawing)
            {
                PaintLine(_lastX, _lastY, px, py);
                _lastX = px;
                _lastY = py;
                RebuildBitmap();
                InvalidateVisual();
            }
        }
        else if (_hasHover && !_drawing)
        {
            _hasHover = false;
            _hoverX = -1;
            _hoverY = -1;
            CursorMoved?.Invoke(-1, -1);
            InvalidateVisual();
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_drawing)
        {
            return;
        }

        _drawing = false;
        e.Pointer.Capture(null);
        _lastX = -1;
        _lastY = -1;
        bool changed = CommitEdit();
        if (changed)
        {
            Edited?.Invoke();
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_drawing)
        {
            return;
        }

        if (_hasHover)
        {
            _hasHover = false;
            _hoverX = -1;
            _hoverY = -1;
            CursorMoved?.Invoke(-1, -1);
            InvalidateVisual();
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        bool control = (e.KeyModifiers & KeyModifiers.Control) != 0 ||
                       (e.KeyModifiers & KeyModifiers.Meta) != 0;
        if (control && e.Key == Key.Z)
        {
            Undo();
            e.Handled = true;
            return;
        }

        if (control && e.Key == Key.Y)
        {
            Redo();
            e.Handled = true;
            return;
        }

        switch (e.Key)
        {
            case Key.B:
                Tool = PixelTool.Pencil;
                e.Handled = true;
                break;
            case Key.E:
                Tool = PixelTool.Eraser;
                e.Handled = true;
                break;
            case Key.G:
                Tool = PixelTool.Fill;
                e.Handled = true;
                break;
            case Key.I:
                Tool = PixelTool.Eyedropper;
                e.Handled = true;
                break;
        }
    }

    // ---------------- 绘制实现 ----------------

    private bool TryGetCanvasMetrics(out Rect canvasRect, out double scale)
    {
        canvasRect = default;
        scale = 1;
        double available = Math.Min(Bounds.Width, Bounds.Height) - CanvasPadding * 2;
        if (available <= 0)
        {
            return false;
        }

        int maximumDimension = Math.Max(_width, _height);
        double integerScale = Math.Floor(available / maximumDimension);
        scale = integerScale >= 1 ? integerScale : available / maximumDimension;
        if (scale <= 0)
        {
            return false;
        }

        double pixelWidth = _width * scale;
        double pixelHeight = _height * scale;
        canvasRect = new Rect(
            (Bounds.Width - pixelWidth) / 2,
            (Bounds.Height - pixelHeight) / 2,
            pixelWidth,
            pixelHeight);
        return true;
    }

    private bool TryMapToPixel(Point point, out int x, out int y)
    {
        x = -1;
        y = -1;
        if (!TryGetCanvasMetrics(out Rect rect, out double scale))
        {
            return false;
        }

        if (point.X < rect.X || point.Y < rect.Y || point.X >= rect.Right || point.Y >= rect.Bottom)
        {
            return false;
        }

        x = Math.Clamp((int)((point.X - rect.X) / scale), 0, _width - 1);
        y = Math.Clamp((int)((point.Y - rect.Y) / scale), 0, _height - 1);
        return true;
    }

    private void PaintLine(int x0, int y0, int x1, int y1)
    {
        int steps = Math.Max(Math.Abs(x1 - x0), Math.Abs(y1 - y0));
        if (steps == 0)
        {
            PaintBrushAt(x1, y1);
            return;
        }

        for (int step = 0; step <= steps; step++)
        {
            int x = x0 + (x1 - x0) * step / steps;
            int y = y0 + (y1 - y0) * step / steps;
            PaintBrushAt(x, y);
        }
    }

    private void PaintBrushAt(int centerX, int centerY)
    {
        bool erase = _tool == PixelTool.Eraser;
        uint color = erase ? 0u : _primaryColor;
        int size = _brushSize;
        int start = -(size / 2);
        for (int offsetY = 0; offsetY < size; offsetY++)
        {
            for (int offsetX = 0; offsetX < size; offsetX++)
            {
                if (SetPixelRaw(centerX + start + offsetX, centerY + start + offsetY, color))
                {
                    _pendingChanged = true;
                }
            }
        }
    }

    private void FillAt(int startX, int startY)
    {
        uint replacement = _primaryColor;
        uint target = ReadArgb(startX, startY);
        if (target == replacement)
        {
            return;
        }

        Stack<(int X, int Y)> pending = new();
        pending.Push((startX, startY));
        while (pending.Count > 0)
        {
            (int x, int y) = pending.Pop();
            if (x < 0 || y < 0 || x >= _width || y >= _height)
            {
                continue;
            }

            if (ReadArgb(x, y) != target)
            {
                continue;
            }

            if (SetPixelRaw(x, y, replacement))
            {
                _pendingChanged = true;
            }

            pending.Push((x + 1, y));
            pending.Push((x - 1, y));
            pending.Push((x, y + 1));
            pending.Push((x, y - 1));
        }
    }

    private bool SetPixelRaw(int x, int y, uint argb)
    {
        if (x < 0 || y < 0 || x >= _width || y >= _height)
        {
            return false;
        }

        int index = (y * _width + x) * 4;
        byte r = (byte)(argb >> 16);
        byte g = (byte)(argb >> 8);
        byte b = (byte)argb;
        byte a = (byte)(argb >> 24);
        if (_rgba[index] == r && _rgba[index + 1] == g && _rgba[index + 2] == b && _rgba[index + 3] == a)
        {
            return false;
        }

        _rgba[index] = r;
        _rgba[index + 1] = g;
        _rgba[index + 2] = b;
        _rgba[index + 3] = a;
        return true;
    }

    private uint ReadArgb(int x, int y)
    {
        if (x < 0 || y < 0 || x >= _width || y >= _height)
        {
            return 0;
        }

        int index = (y * _width + x) * 4;
        return ((uint)_rgba[index + 3] << 24) |
               ((uint)_rgba[index] << 16) |
               ((uint)_rgba[index + 1] << 8) |
               _rgba[index + 2];
    }

    // ---------------- 历史记录 ----------------

    private void BeginEdit()
    {
        _pending = CaptureState();
        _pendingChanged = false;
    }

    private bool CommitEdit()
    {
        HistoryState? state = _pending;
        _pending = null;
        if (!_pendingChanged || state is null)
        {
            _pendingChanged = false;
            return false;
        }

        _pendingChanged = false;
        _undo.Add(state);
        if (_undo.Count > MaximumUndo)
        {
            _undo.RemoveAt(0);
        }

        _redo.Clear();
        HistoryChanged?.Invoke();
        return true;
    }

    private HistoryState CaptureState() => new(_width, _height, (byte[])_rgba.Clone());

    private void RestoreState(HistoryState state)
    {
        _width = state.Width;
        _height = state.Height;
        _rgba = (byte[])state.Rgba.Clone();
        RebuildBitmap();
        InvalidateVisual();
        HistoryChanged?.Invoke();
    }

    private static bool IsEmptyBefore(HistoryState? state)
    {
        if (state is null)
        {
            return true;
        }

        foreach (byte value in state.Rgba)
        {
            if (value != 0)
            {
                return false;
            }
        }

        return true;
    }

    private void ResetHistory()
    {
        _undo.Clear();
        _redo.Clear();
        _pending = null;
        _pendingChanged = false;
        _drawing = false;
        HistoryChanged?.Invoke();
    }

    // ---------------- 位图上传 ----------------

    private void RebuildBitmap()
    {
        if (_bitmap is null ||
            _bitmap.PixelSize.Width != _width ||
            _bitmap.PixelSize.Height != _height)
        {
            _bitmap?.Dispose();
            _bitmap = new WriteableBitmap(new PixelSize(_width, _height), new Vector(96, 96));
        }

        using var buffer = _bitmap.Lock();
        byte[] row = new byte[_width * 4];
        for (int y = 0; y < _height; y++)
        {
            int sourceRow = y * _width * 4;
            for (int x = 0; x < _width; x++)
            {
                int source = sourceRow + x * 4;
                byte alpha = _rgba[source + 3];
                int target = x * 4;
                row[target] = (byte)(_rgba[source + 2] * alpha / 255);
                row[target + 1] = (byte)(_rgba[source + 1] * alpha / 255);
                row[target + 2] = (byte)(_rgba[source] * alpha / 255);
                row[target + 3] = alpha;
            }

            Marshal.Copy(row, 0, buffer.Address + y * buffer.RowBytes, row.Length);
        }
    }
}
