using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.SeedMap;

namespace Mofumofu.Launcher.Controls;

/// <summary>种子地图视图参数变化事件。</summary>
public sealed class SeedMapViewEventArgs : EventArgs
{
    public required double CenterX { get; init; }

    public required double CenterZ { get; init; }

    public required double BlocksPerPixel { get; init; }
}

/// <summary>鼠标在种子地图上的坐标与生物群系信息。</summary>
public sealed class SeedMapCursorEventArgs : EventArgs
{
    public required double X { get; init; }

    public required double Z { get; init; }

    public required SeedMapBiomeInfo Biome { get; init; }

    public SeedMapStructure? Structure { get; init; }
}

/// <summary>点击种子地图空白处得到的世界坐标。</summary>
public sealed class SeedMapClickEventArgs : EventArgs
{
    public required double X { get; init; }

    public required double Z { get; init; }
}

/// <summary>点击种子地图上的结构标记。</summary>
public sealed class SeedMapStructureEventArgs : EventArgs
{
    public required SeedMapStructure Structure { get; init; }
}

/// <summary>
/// Chunkbase 风格的种子地图画布：绘制生物群系底图、结构标记、史莱姆区块与坐标网格，
/// 支持拖动平移、滚轮缩放和结构点选。底图与结构由后端查询，画布只负责绘制与交互。</summary>
public sealed class SeedMapCanvas : Control
{
    public const double DefaultBlocksPerPixel = 2.5;
    public const double MinBlocksPerPixel = 0.05;
    public const double MaxBlocksPerPixel = 16;
    public const double WorldLimit = 30_000_000;

    private const double StructureHitRadius = 14;
    private const double StructureQueryPadding = 32;
    private const int TerrainDebounceMilliseconds = 70;
    private const int StructureDebounceMilliseconds = 110;

    private SeedMapEngine? _engine;
    private WriteableBitmap? _terrainBitmap;
    private TerrainCapture? _terrainCapture;
    private TerrainRequestKey? _terrainRequestKey;
    private TerrainRequestKey? _terrainFailedKey;
    private CancellationTokenSource? _terrainCancellation;
    private bool _terrainLoading;

    private SeedMapPoint _spawn = new(0, 0);
    private bool _spawnReady;
    private SeedMapEngine? _spawnEngine;
    private Task<SeedMapPoint>? _spawnTask;
    private CancellationTokenSource? _spawnCancellation;

    private IReadOnlyList<SeedMapStructure> _fetchedStructures = [];
    private IReadOnlyList<SeedMapStructure> _visibleStructures = [];
    private readonly HashSet<int> _hiddenStructureTypes = [];
    private StructureRequestKey? _structuresRequestKey;
    private StructureRequestKey? _structuresFailedKey;
    private CancellationTokenSource? _structuresCancellation;
    private bool _structureQueryLimited;
    private bool _strongholdWaitStarted;

    private bool _dragging;
    private bool _dragMoved;
    private Point _dragStartPoint;
    private double _dragStartCenterX;
    private double _dragStartCenterZ;

    private SeedMapStructure? _hoverStructure;
    private SeedMapStructure? _selectedStructure;
    private Point _pointerPosition;
    private bool _hasPointer;

    public SeedMapCanvas()
    {
        Focusable = true;
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Hand);
    }

    public long Seed { get; private set; }

    public SeedMapVersion Version { get; private set; } = SeedMapVersions.Default;

    public SeedMapDimension Dimension { get; private set; }

    public SeedMapEngine? Engine => _engine;

    public double CenterX { get; private set; }

    public double CenterZ { get; private set; }

    public double BlocksPerPixel { get; private set; } = DefaultBlocksPerPixel;

    public bool ShowStructures { get; set; } = true;

    public bool ShowSlimeChunks { get; set; }

    public bool ShowGrid { get; set; } = true;

    public string SpawnLabel { get; set; } = "Spawn";

    public string LoadingLabel { get; set; } = "Loading...";

    public string ErrorLabel { get; set; } = "Map unavailable";

    /// <summary>比例尺单位文案（由页面按当前语言注入）。</summary>
    public string ScaleUnit { get; set; } = "blocks";

    /// <summary>结构名称解析器，用于悬停提示；为空时显示结构关键字。</summary>
    public Func<SeedMapStructureDef, string>? StructureNamer { get; set; }

    public SeedMapStructure? SelectedStructure => _selectedStructure;

    public SeedMapPoint Spawn => _spawn;

    public bool TerrainReady => _terrainBitmap is not null;

    public bool TerrainLoading => _terrainLoading;

    public bool TerrainFailed => _terrainFailedKey is not null && _terrainFailedKey == _terrainRequestKey;

    public bool SpawnReady => _spawnReady;

    public int StructureCount => _visibleStructures.Count;

    public bool StructuresLoadFailed => _structuresFailedKey is not null && _structuresFailedKey == _structuresRequestKey;

    public bool StructureQueryLimited => _structureQueryLimited;

    public bool IsStructureTypeHidden(int type) => _hiddenStructureTypes.Contains(type);

    /// <summary>结构查询完成、失败或结果被截断后触发，供页面同步提示文案。</summary>
    public event EventHandler? StructuresUpdated;

    public event EventHandler<SeedMapViewEventArgs>? ViewChanged;

    public event EventHandler<SeedMapCursorEventArgs>? CursorMoved;

    public event EventHandler<SeedMapClickEventArgs>? MapClicked;

    public event EventHandler<SeedMapStructureEventArgs>? StructureClicked;

    public void SetWorld(long seed, SeedMapVersion version, SeedMapDimension dimension, double centerX = 0, double centerZ = 0)
    {
        CancelBackgroundWork();
        _engine?.Dispose();
        _engine = new SeedMapEngine(seed, version, dimension);
        Seed = seed;
        Version = version;
        Dimension = dimension;
        CenterX = Math.Clamp(centerX, -WorldLimit, WorldLimit);
        CenterZ = Math.Clamp(centerZ, -WorldLimit, WorldLimit);
        _selectedStructure = null;
        _hoverStructure = null;
        _spawn = new SeedMapPoint(0, 0);
        _spawnReady = dimension != SeedMapDimension.Overworld;
        _terrainBitmap?.Dispose();
        _terrainBitmap = null;
        _terrainCapture = null;
        _terrainRequestKey = null;
        _terrainFailedKey = null;
        _fetchedStructures = [];
        _visibleStructures = [];
        _structuresRequestKey = null;
        _structuresFailedKey = null;
        _structureQueryLimited = false;
        _strongholdWaitStarted = false;
        InvalidateVisual();
        RaiseViewChanged();
        if (dimension == SeedMapDimension.Overworld)
        {
            _ = EnsureSpawnAsync();
        }
    }

    public void SetView(double centerX, double centerZ, double blocksPerPixel)
    {
        CenterX = Math.Clamp(centerX, -WorldLimit, WorldLimit);
        CenterZ = Math.Clamp(centerZ, -WorldLimit, WorldLimit);
        BlocksPerPixel = Math.Clamp(blocksPerPixel, MinBlocksPerPixel, MaxBlocksPerPixel);
        InvalidateVisual();
        RaiseViewChanged();
    }

    public void ResetView()
    {
        SetView(0, 0, DefaultBlocksPerPixel);
    }

    public void ZoomBy(double factor)
    {
        SetView(CenterX, CenterZ, BlocksPerPixel / factor);
    }

    public void CenterOn(double x, double z)
    {
        SetView(x, z, BlocksPerPixel);
    }

    public void SelectStructure(SeedMapStructure? structure)
    {
        _selectedStructure = structure;
        InvalidateVisual();
    }

    /// <summary>按结构类型批量隐藏/显示地图标记；隐藏的类型不参与命中测试。</summary>
    public void SetStructureTypeHidden(int type, bool hidden)
    {
        bool changed = hidden ? _hiddenStructureTypes.Add(type) : _hiddenStructureTypes.Remove(type);
        if (!changed)
        {
            return;
        }

        if (hidden && _selectedStructure?.Def.Type == type)
        {
            _selectedStructure = null;
        }

        if (hidden && _hoverStructure?.Def.Type == type)
        {
            _hoverStructure = null;
        }

        UpdateVisibleStructures();
        InvalidateVisual();
    }

    public async Task<SeedMapPoint> EnsureSpawnAsync(CancellationToken cancellationToken = default)
    {
        SeedMapEngine? engine = _engine;
        if (engine is null || engine.Dimension != SeedMapDimension.Overworld)
        {
            return _spawn;
        }

        if (_spawnReady)
        {
            return _spawn;
        }

        if (_spawnTask is null || !ReferenceEquals(_spawnEngine, engine))
        {
            _spawnCancellation?.Cancel();
            _spawnCancellation?.Dispose();
            _spawnCancellation = new CancellationTokenSource();
            _spawnEngine = engine;
            _spawnTask = LoadSpawnAsync(engine, _spawnCancellation.Token);
        }

        try
        {
            return await _spawnTask.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return _spawn;
        }
        catch (ObjectDisposedException)
        {
            return _spawn;
        }
    }

    /// <summary>屏幕坐标（相对控件左上角）转为世界坐标。</summary>
    public (double X, double Z) ScreenToWorld(Point point)
    {
        double halfWidth = Bounds.Width / 2;
        double halfHeight = Bounds.Height / 2;
        return (CenterX + (point.X - halfWidth) * BlocksPerPixel,
            CenterZ + (point.Y - halfHeight) * BlocksPerPixel);
    }

    public Point WorldToScreen(double x, double z)
    {
        double halfWidth = Bounds.Width / 2;
        double halfHeight = Bounds.Height / 2;
        return new Point(halfWidth + (x - CenterX) / BlocksPerPixel,
            halfHeight + (z - CenterZ) / BlocksPerPixel);
    }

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
        if (_engine is null)
        {
            return;
        }

        RequestTerrainRefresh();
        RequestStructuresRefresh();

        using (context.PushClip(new Rect(0, 0, width, height)))
        {
            DrawTerrain(context);
            double minWorldX = CenterX - width / 2 * BlocksPerPixel;
            double maxWorldX = CenterX + width / 2 * BlocksPerPixel;
            double minWorldZ = CenterZ - height / 2 * BlocksPerPixel;
            double maxWorldZ = CenterZ + height / 2 * BlocksPerPixel;

            if (ShowGrid)
            {
                DrawGrid(context, minWorldX, maxWorldX, minWorldZ, maxWorldZ, width, height);
            }

            if (ShowSlimeChunks && Dimension == SeedMapDimension.Overworld)
            {
                DrawSlimeChunks(context, minWorldX, maxWorldX, minWorldZ, maxWorldZ);
            }

            if (ShowStructures)
            {
                DrawStructures(context, width, height);
            }

            DrawOriginMarker(context, width, height);
            DrawSpawnMarker(context, width, height);
            DrawVignette(context, width, height);
            DrawScaleBar(context, width, height);
            DrawHoverTooltip(context, width, height);
            DrawLoadingBadge(context);
        }
    }

    private void RequestTerrainRefresh()
    {
        if (_engine is null || Bounds.Width < 1 || Bounds.Height < 1)
        {
            return;
        }

        var key = new TerrainRequestKey(
            Math.Max(1, (int)Math.Floor(Bounds.Width)),
            Math.Max(1, (int)Math.Floor(Bounds.Height)),
            CenterX,
            CenterZ,
            BlocksPerPixel,
            Seed,
            Version.Key,
            Dimension);
        if (_terrainRequestKey == key || _terrainFailedKey == key)
        {
            return;
        }

        _terrainRequestKey = key;
        _terrainCancellation?.Cancel();
        _terrainCancellation?.Dispose();
        _terrainCancellation = new CancellationTokenSource();
        SeedMapEngine engine = _engine;
        _terrainLoading = true;
        _ = LoadTerrainAsync(engine, key, _terrainCancellation.Token);
    }

    private async Task LoadTerrainAsync(SeedMapEngine engine, TerrainRequestKey key, CancellationToken token)
    {
        try
        {
            if (_terrainBitmap is not null)
            {
                await Task.Delay(TerrainDebounceMilliseconds, token);
            }

            SeedMapTerrainImage image = await engine.RenderTerrainAsync(
                key.CenterX,
                key.CenterZ,
                key.BlocksPerPixel,
                key.PixelWidth,
                key.PixelHeight,
                token);
            if (token.IsCancellationRequested)
            {
                return;
            }

            Dispatcher.UIThread.Post(() => ApplyTerrain(engine, key, image));
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception)
        {
            Dispatcher.UIThread.Post(() => MarkTerrainFailed(engine, key));
        }
    }

    private void ApplyTerrain(SeedMapEngine engine, TerrainRequestKey key, SeedMapTerrainImage image)
    {
        if (!ReferenceEquals(_engine, engine) || _terrainRequestKey != key)
        {
            return;
        }

        WriteableBitmap bitmap = new(
            new PixelSize(image.Width, image.Height),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Premul);
        using (ILockedFramebuffer buffer = bitmap.Lock())
        {
            int sourceStride = image.Width * 4;
            for (int y = 0; y < image.Height; y++)
            {
                Marshal.Copy(image.Pixels, y * sourceStride, buffer.Address + y * buffer.RowBytes, sourceStride);
            }
        }

        _terrainBitmap?.Dispose();
        _terrainBitmap = bitmap;
        _terrainCapture = new TerrainCapture(key.CenterX, key.CenterZ, key.BlocksPerPixel,
            key.PixelWidth, key.PixelHeight, image.Step);
        _terrainLoading = false;
        _terrainFailedKey = null;
        InvalidateVisual();
    }

    private void MarkTerrainFailed(SeedMapEngine engine, TerrainRequestKey key)
    {
        if (!ReferenceEquals(_engine, engine) || _terrainRequestKey != key)
        {
            return;
        }

        _terrainFailedKey = key;
        _terrainLoading = false;
        InvalidateVisual();
    }

    private void RequestStructuresRefresh()
    {
        if (_engine is null || !ShowStructures || Bounds.Width < 1 || Bounds.Height < 1)
        {
            return;
        }

        double minX = CenterX - Bounds.Width / 2 * BlocksPerPixel - StructureQueryPadding;
        double maxX = CenterX + Bounds.Width / 2 * BlocksPerPixel + StructureQueryPadding;
        double minZ = CenterZ - Bounds.Height / 2 * BlocksPerPixel - StructureQueryPadding;
        double maxZ = CenterZ + Bounds.Height / 2 * BlocksPerPixel + StructureQueryPadding;
        var key = new StructureRequestKey(
            Seed,
            Version.Key,
            Dimension,
            (int)Math.Floor(Math.Clamp(minX, -WorldLimit, WorldLimit)),
            (int)Math.Floor(Math.Clamp(minZ, -WorldLimit, WorldLimit)),
            (int)Math.Ceiling(Math.Clamp(maxX, -WorldLimit, WorldLimit)),
            (int)Math.Ceiling(Math.Clamp(maxZ, -WorldLimit, WorldLimit)));
        if (_structuresRequestKey == key || _structuresFailedKey == key)
        {
            return;
        }

        _structuresRequestKey = key;
        _structuresCancellation?.Cancel();
        _structuresCancellation?.Dispose();
        _structuresCancellation = new CancellationTokenSource();
        SeedMapEngine engine = _engine;
        _ = LoadStructuresAsync(engine, key, _structuresCancellation.Token);
    }

    private async Task LoadStructuresAsync(SeedMapEngine engine, StructureRequestKey key, CancellationToken token)
    {
        try
        {
            await Task.Delay(StructureDebounceMilliseconds, token);
            SeedMapStructuresResult result = await engine.GetStructuresInAreaAsync(
                key.MinX,
                key.MinZ,
                key.MaxX,
                key.MaxZ,
                token);
            if (token.IsCancellationRequested)
            {
                return;
            }

            Dispatcher.UIThread.Post(() => ApplyStructures(engine, key, result));
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception)
        {
            Dispatcher.UIThread.Post(() => MarkStructuresFailed(engine, key));
        }
    }

    private void ApplyStructures(SeedMapEngine engine, StructureRequestKey key, SeedMapStructuresResult result)
    {
        if (!ReferenceEquals(_engine, engine) || _structuresRequestKey != key)
        {
            return;
        }

        _fetchedStructures = result.Structures;
        _structureQueryLimited = result.Limited;
        _structuresFailedKey = null;
        UpdateVisibleStructures();
        InvalidateVisual();
        StructuresUpdated?.Invoke(this, EventArgs.Empty);
        if (result.StrongholdsPending)
        {
            _ = WarmStrongholdsAsync(engine);
        }
    }

    private void MarkStructuresFailed(SeedMapEngine engine, StructureRequestKey key)
    {
        if (!ReferenceEquals(_engine, engine) || _structuresRequestKey != key)
        {
            return;
        }

        _structuresFailedKey = key;
        UpdateVisibleStructures();
        InvalidateVisual();
        StructuresUpdated?.Invoke(this, EventArgs.Empty);
    }

    private async Task WarmStrongholdsAsync(SeedMapEngine engine)
    {
        if (_strongholdWaitStarted)
        {
            return;
        }

        _strongholdWaitStarted = true;
        try
        {
            await engine.GetStrongholdsAsync();
            if (!ReferenceEquals(_engine, engine))
            {
                return;
            }

            _structuresRequestKey = null;
            _structuresFailedKey = null;
            InvalidateVisual();
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception)
        {
        }
        finally
        {
            _strongholdWaitStarted = false;
        }
    }

    private async Task<SeedMapPoint> LoadSpawnAsync(SeedMapEngine engine, CancellationToken token)
    {
        try
        {
            SeedMapPoint point = await engine.FindSpawnAsync(token);
            if (ReferenceEquals(_engine, engine) && engine.Dimension == SeedMapDimension.Overworld)
            {
                _spawn = point;
                _spawnReady = true;
                Dispatcher.UIThread.Post(InvalidateVisual);
            }

            return point;
        }
        catch (OperationCanceledException)
        {
            return _spawn;
        }
        catch (ObjectDisposedException)
        {
            return _spawn;
        }
        catch (Exception)
        {
            return _spawn;
        }
    }

    private void UpdateVisibleStructures()
    {
        if (_hiddenStructureTypes.Count == 0)
        {
            _visibleStructures = _fetchedStructures;
            return;
        }

        var visible = new List<SeedMapStructure>(_fetchedStructures.Count);
        foreach (SeedMapStructure structure in _fetchedStructures)
        {
            if (!_hiddenStructureTypes.Contains(structure.Def.Type))
            {
                visible.Add(structure);
            }
        }

        _visibleStructures = visible;
    }

    private void DrawTerrain(DrawingContext context)
    {
        if (_terrainBitmap is null || _terrainCapture is not { } capture)
        {
            return;
        }

        double minX = capture.CenterX - capture.PixelWidth / 2.0 * capture.BlocksPerPixel;
        double minZ = capture.CenterZ - capture.PixelHeight / 2.0 * capture.BlocksPerPixel;
        double maxX = capture.CenterX + capture.PixelWidth / 2.0 * capture.BlocksPerPixel;
        double maxZ = capture.CenterZ + capture.PixelHeight / 2.0 * capture.BlocksPerPixel;
        Point topLeft = WorldToScreen(minX, minZ);
        Point bottomRight = WorldToScreen(maxX, maxZ);
        context.DrawImage(_terrainBitmap, new Rect(topLeft.X, topLeft.Y,
            bottomRight.X - topLeft.X, bottomRight.Y - topLeft.Y));
    }

    private void DrawLoadingBadge(DrawingContext context)
    {
        string? label = null;
        if (_terrainBitmap is null)
        {
            label = _terrainLoading ? LoadingLabel
                : _terrainFailedKey is not null && _terrainFailedKey == _terrainRequestKey ? ErrorLabel
                : LoadingLabel;
        }

        if (string.IsNullOrEmpty(label))
        {
            return;
        }

        var text = new FormattedText(
            label,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Medium),
            12,
            ThemeTokens.Brush("NekoTextBrush"));
        var box = new Rect(10, 10, text.Width + 18, text.Height + 12);
        context.DrawRectangle(ThemeTokens.WithAlpha("NekoCardBrush", 0.92),
            new Pen(ThemeTokens.Brush("NekoBorderBrush"), 1), box, 7, 7);
        context.DrawText(text, new Point(box.X + 9, box.Y + 6));
    }

    private void DrawGrid(DrawingContext context, double minX, double maxX, double minZ, double maxZ,
        double width, double height)
    {
        double chunkPixels = 16 / BlocksPerPixel;
        if (chunkPixels >= 8)
        {
            IBrush chunkColor = ThemeTokens.WithAlpha("NekoTextBrush", 0.06);
            var pen = new Pen(chunkColor, 1);
            double firstX = Math.Floor(minX / 16) * 16;
            for (double x = firstX; x <= maxX; x += 16)
            {
                double sx = WorldToScreen(x, 0).X;
                context.DrawLine(pen, new Point(sx, 0), new Point(sx, height));
            }

            double firstZ = Math.Floor(minZ / 16) * 16;
            for (double z = firstZ; z <= maxZ; z += 16)
            {
                double sz = WorldToScreen(0, z).Y;
                context.DrawLine(pen, new Point(0, sz), new Point(width, sz));
            }
        }

        double regionPixels = 512 / BlocksPerPixel;
        if (regionPixels >= 40)
        {
            IBrush regionColor = ThemeTokens.WithAlpha("NekoTextBrush", 0.14);
            var pen = new Pen(regionColor, 1) { DashStyle = new DashStyle([6, 4], 0) };
            double firstX = Math.Floor(minX / 512) * 512;
            for (double x = firstX; x <= maxX; x += 512)
            {
                double sx = WorldToScreen(x, 0).X;
                context.DrawLine(pen, new Point(sx, 0), new Point(sx, height));
            }

            double firstZ = Math.Floor(minZ / 512) * 512;
            for (double z = firstZ; z <= maxZ; z += 512)
            {
                double sz = WorldToScreen(0, z).Y;
                context.DrawLine(pen, new Point(0, sz), new Point(width, sz));
            }
        }

        DrawGridLabels(context, minX, maxX, minZ, maxZ, width, height);
    }

    private void DrawGridLabels(DrawingContext context, double minX, double maxX, double minZ, double maxZ,
        double width, double height)
    {
        double step = SelectLabelStep(BlocksPerPixel);
        if (step / BlocksPerPixel < 88)
        {
            return;
        }

        var typeface = new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Medium);
        IBrush textBrush = ThemeTokens.WithAlpha("NekoTextBrush", 0.78);
        IBrush chipBrush = ThemeTokens.WithAlpha("NekoCardBrush", 0.68);

        double firstX = Math.Floor(minX / step) * step;
        for (double x = firstX; x <= maxX; x += step)
        {
            double sx = WorldToScreen(x, 0).X;
            if (sx < 8 || sx > width - 44)
            {
                continue;
            }

            var text = new FormattedText(
                FormatAxisValue(x),
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                typeface,
                10,
                textBrush);
            var box = new Rect(sx + 4, 8, text.Width + 8, text.Height + 4);
            context.DrawRectangle(chipBrush, null, box, 4, 4);
            context.DrawText(text, new Point(box.X + 4, box.Y + 2));
        }

        double firstZ = Math.Floor(minZ / step) * step;
        for (double z = firstZ; z <= maxZ; z += step)
        {
            double sz = WorldToScreen(0, z).Y;
            if (sz < 34 || sz > height - 44)
            {
                continue;
            }

            var text = new FormattedText(
                FormatAxisValue(z),
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                typeface,
                10,
                textBrush);
            var box = new Rect(8, sz + 4, text.Width + 8, text.Height + 4);
            context.DrawRectangle(chipBrush, null, box, 4, 4);
            context.DrawText(text, new Point(box.X + 4, box.Y + 2));
        }
    }

    private static double SelectLabelStep(double blocksPerPixel)
    {
        foreach (double candidate in new[] { 512.0, 1024.0, 2048.0, 4096.0, 8192.0, 16384.0, 32768.0 })
        {
            if (candidate / blocksPerPixel >= 88)
            {
                return candidate;
            }
        }

        return 65536;
    }

    private static string FormatAxisValue(double value) =>
        value.ToString("0", CultureInfo.InvariantCulture);

    private void DrawScaleBar(DrawingContext context, double width, double height)
    {
        if (width < 200 || height < 130)
        {
            return;
        }

        double maxPixels = Math.Clamp(width * 0.20, 64, 150);
        double targetBlocks = maxPixels * BlocksPerPixel;
        double chosen = 16;
        foreach (double candidate in new[]
                 {
                     16.0, 32.0, 64.0, 128.0, 256.0, 512.0, 1024.0, 2048.0, 4096.0, 8192.0, 16384.0, 32768.0,
                 })
        {
            if (candidate > targetBlocks)
            {
                break;
            }

            chosen = candidate;
        }

        double barPixels = Math.Max(20, chosen / BlocksPerPixel);
        string label = $"{chosen.ToString("0", CultureInfo.InvariantCulture)} {ScaleUnit}".Trim();
        var text = new FormattedText(
            label,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold),
            10.5,
            ThemeTokens.Brush("NekoTextBrush"));
        double boxWidth = Math.Max(barPixels, text.Width) + 20;
        double boxHeight = text.Height + 25;
        var box = new Rect(width - boxWidth - 12, height - boxHeight - 12, boxWidth, boxHeight);
        context.DrawRectangle(
            ThemeTokens.WithAlpha("NekoCardBrush", 0.88),
            new Pen(ThemeTokens.Brush("NekoBorderBrush"), 1),
            box,
            7,
            7);
        double barX = box.X + 10;
        double barY = box.Y + box.Height - 10;
        var pen = new Pen(ThemeTokens.Brush("NekoTextBrush"), 1.6);
        context.DrawLine(pen, new Point(barX, barY), new Point(barX + barPixels, barY));
        context.DrawLine(pen, new Point(barX, barY - 4), new Point(barX, barY + 1));
        context.DrawLine(pen, new Point(barX + barPixels, barY - 4), new Point(barX + barPixels, barY + 1));
        context.DrawText(text, new Point(box.X + 10, box.Y + 5));
    }

    private static void DrawVignette(DrawingContext context, double width, double height)
    {
        double depth = Math.Min(30, Math.Min(width, height) * 0.12);
        if (depth < 6)
        {
            return;
        }

        var edge = Color.FromArgb(38, 0, 0, 0);
        var clear = Color.FromArgb(0, 0, 0, 0);
        context.FillRectangle(VignetteBrush(edge, clear, horizontal: false, reverse: false),
            new Rect(0, 0, width, depth));
        context.FillRectangle(VignetteBrush(edge, clear, horizontal: false, reverse: true),
            new Rect(0, height - depth, width, depth));
        context.FillRectangle(VignetteBrush(edge, clear, horizontal: true, reverse: false),
            new Rect(0, 0, depth, height));
        context.FillRectangle(VignetteBrush(edge, clear, horizontal: true, reverse: true),
            new Rect(width - depth, 0, depth, height));
    }

    private static LinearGradientBrush VignetteBrush(Color edge, Color clear, bool horizontal, bool reverse)
    {
        var start = horizontal
            ? new RelativePoint(reverse ? 1 : 0, 0, RelativeUnit.Relative)
            : new RelativePoint(0, reverse ? 1 : 0, RelativeUnit.Relative);
        var end = horizontal
            ? new RelativePoint(reverse ? 0 : 1, 0, RelativeUnit.Relative)
            : new RelativePoint(0, reverse ? 0 : 1, RelativeUnit.Relative);
        var brush = new LinearGradientBrush { StartPoint = start, EndPoint = end };
        brush.GradientStops.Add(new GradientStop(edge, 0));
        brush.GradientStops.Add(new GradientStop(clear, 1));
        return brush;
    }

    private void DrawSlimeChunks(DrawingContext context, double minX, double maxX, double minZ, double maxZ)
    {
        if (_engine is null)
        {
            return;
        }

        double chunkPixels = 16 / BlocksPerPixel;
        if (chunkPixels < 4)
        {
            return;
        }

        int minChunkX = (int)Math.Floor(minX / 16) - 1;
        int maxChunkX = (int)Math.Floor(maxX / 16) + 1;
        int minChunkZ = (int)Math.Floor(minZ / 16) - 1;
        int maxChunkZ = (int)Math.Floor(maxZ / 16) + 1;
        long chunkCount = (long)(maxChunkX - minChunkX + 1) * (maxChunkZ - minChunkZ + 1);
        if (chunkCount <= 0 || chunkCount > 6000)
        {
            return;
        }

        var fill = new SolidColorBrush(Color.FromArgb(64, 124, 252, 0));
        var border = new Pen(new SolidColorBrush(Color.FromArgb(104, 140, 255, 96)), 1);
        for (int chunkZ = minChunkZ; chunkZ <= maxChunkZ; chunkZ++)
        {
            for (int chunkX = minChunkX; chunkX <= maxChunkX; chunkX++)
            {
                if (!_engine.IsSlimeChunk(chunkX, chunkZ))
                {
                    continue;
                }

                Point topLeft = WorldToScreen(chunkX * 16, chunkZ * 16);
                var cell = new Rect(topLeft.X, topLeft.Y, chunkPixels, chunkPixels);
                context.FillRectangle(fill, cell);
                context.DrawRectangle(null, border, cell);
            }
        }
    }

    private void DrawStructures(DrawingContext context, double width, double height)
    {
        var iconTypeface = new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Bold);
        foreach (SeedMapStructure structure in _visibleStructures)
        {
            Point center = WorldToScreen(structure.X, structure.Z);
            if (center.X < -20 || center.Y < -20 || center.X > width + 20 || center.Y > height + 20)
            {
                continue;
            }

            bool selected = _selectedStructure is not null && SelectedMatches(_selectedStructure, structure);
            double radius = selected ? 12 : 10;
            Color color = Color.FromRgb(
                (byte)(structure.Def.Rgb >> 16),
                (byte)(structure.Def.Rgb >> 8),
                (byte)structure.Def.Rgb);

            context.DrawEllipse(new SolidColorBrush(Color.FromArgb(90, 0, 0, 0)), null,
                new Point(center.X, center.Y + 1.5), radius + 1.5, radius + 1.5);
            if (selected)
            {
                context.DrawEllipse(null, new Pen(Brushes.White, 2.5), center, radius + 4, radius + 4);
                context.DrawEllipse(null, new Pen(ThemeTokens.Brush("NekoAccentBrush"), 2), center,
                    radius + 6.5, radius + 6.5);
            }

            context.DrawEllipse(new SolidColorBrush(color), new Pen(Brushes.White, 1.3), center, radius, radius);
            var icon = new FormattedText(
                structure.Def.Icon,
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                iconTypeface,
                10.5,
                Brushes.White);
            context.DrawText(icon, new Point(center.X - icon.Width / 2, center.Y - icon.Height / 2));
        }
    }

    private static bool SelectedMatches(SeedMapStructure a, SeedMapStructure b) =>
        a.Def.Type == b.Def.Type && a.ChunkX == b.ChunkX && a.ChunkZ == b.ChunkZ;

    private void DrawOriginMarker(DrawingContext context, double width, double height)
    {
        Point origin = WorldToScreen(0, 0);
        if (origin.X < 0 || origin.Y < 0 || origin.X > width || origin.Y > height)
        {
            return;
        }

        var pen = new Pen(ThemeTokens.Brush("NekoTextBrush"), 1.2);
        context.DrawLine(pen, new Point(origin.X - 7, origin.Y), new Point(origin.X + 7, origin.Y));
        context.DrawLine(pen, new Point(origin.X, origin.Y - 7), new Point(origin.X, origin.Y + 7));
        context.DrawEllipse(null, pen, origin, 3.5, 3.5);
    }

    private void DrawSpawnMarker(DrawingContext context, double width, double height)
    {
        if (Dimension != SeedMapDimension.Overworld || !_spawnReady)
        {
            return;
        }

        Point spawn = WorldToScreen(_spawn.X, _spawn.Z);
        if (spawn.X < -10 || spawn.Y < -10 || spawn.X > width + 10 || spawn.Y > height + 10)
        {
            return;
        }

        IBrush accent = ThemeTokens.Brush("NekoAccentBrush");
        context.DrawEllipse(Brushes.White, new Pen(accent, 2), spawn, 5.5, 5.5);
        context.DrawEllipse(accent, null, spawn, 2.2, 2.2);

        if (BlocksPerPixel <= 6 && !string.IsNullOrEmpty(SpawnLabel))
        {
            var text = new FormattedText(
                SpawnLabel,
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold),
                11,
                ThemeTokens.Brush("NekoTextBrush"));
            var box = new Rect(spawn.X + 9, spawn.Y - text.Height / 2 - 3, text.Width + 10, text.Height + 6);
            context.DrawRectangle(ThemeTokens.WithAlpha("NekoCardBrush", 0.88), null, box, 5, 5);
            context.DrawText(text, new Point(box.X + 5, box.Y + 3));
        }
    }

    private void DrawHoverTooltip(DrawingContext context, double width, double height)
    {
        if (!_hasPointer || _dragging || _hoverStructure is null)
        {
            return;
        }

        string name = StructureNamer?.Invoke(_hoverStructure.Def) ?? _hoverStructure.Def.Key;
        var text = new FormattedText(
            $"{name}  ({_hoverStructure.X:0}, {_hoverStructure.Z:0})",
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold),
            11.5,
            ThemeTokens.Brush("NekoTextBrush"));

        double x = _pointerPosition.X + 14;
        double y = _pointerPosition.Y + 14;
        double boxWidth = text.Width + 14;
        double boxHeight = text.Height + 10;
        if (x + boxWidth > width - 4)
        {
            x = _pointerPosition.X - boxWidth - 10;
        }

        if (y + boxHeight > height - 4)
        {
            y = _pointerPosition.Y - boxHeight - 10;
        }

        x = Math.Max(4, x);
        y = Math.Max(4, y);

        var box = new Rect(x, y, boxWidth, boxHeight);
        context.DrawRectangle(ThemeTokens.Brush("NekoCardBrush"), new Pen(ThemeTokens.Brush("NekoBorderBrush"), 1),
            box, 6, 6);
        context.DrawText(text, new Point(x + 7, y + 5));
    }

    private void RaiseViewChanged()
    {
        ViewChanged?.Invoke(this, new SeedMapViewEventArgs
        {
            CenterX = CenterX,
            CenterZ = CenterZ,
            BlocksPerPixel = BlocksPerPixel,
        });
    }

    private void RaiseCursor(double worldX, double worldZ, SeedMapBiomeInfo biome, SeedMapStructure? structure)
    {
        CursorMoved?.Invoke(this, new SeedMapCursorEventArgs
        {
            X = worldX,
            Z = worldZ,
            Biome = biome,
            Structure = structure,
        });
    }

    private SeedMapStructure? HitTestStructure(Point point)
    {
        SeedMapStructure? best = null;
        double bestDistance = StructureHitRadius;
        foreach (SeedMapStructure structure in _visibleStructures)
        {
            Point center = WorldToScreen(structure.X, structure.Z);
            double dx = center.X - point.X;
            double dy = center.Y - point.Y;
            double distance = Math.Sqrt(dx * dx + dy * dy);
            if (distance <= bestDistance)
            {
                best = structure;
                bestDistance = distance;
            }
        }

        return best;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        PointerPoint point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        Focus();
        _dragging = true;
        _dragMoved = false;
        _dragStartPoint = point.Position;
        _dragStartCenterX = CenterX;
        _dragStartCenterZ = CenterZ;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        Point position = e.GetPosition(this);
        _pointerPosition = position;
        _hasPointer = true;

        if (_dragging)
        {
            double dx = position.X - _dragStartPoint.X;
            double dy = position.Y - _dragStartPoint.Y;
            if (Math.Abs(dx) > 3 || Math.Abs(dy) > 3)
            {
                _dragMoved = true;
            }

            if (_dragMoved)
            {
                CenterX = Math.Clamp(_dragStartCenterX - dx * BlocksPerPixel, -WorldLimit, WorldLimit);
                CenterZ = Math.Clamp(_dragStartCenterZ - dy * BlocksPerPixel, -WorldLimit, WorldLimit);
                InvalidateVisual();
                RaiseViewChanged();
            }

            return;
        }

        if (_engine is null)
        {
            return;
        }

        (double worldX, double worldZ) = ScreenToWorld(position);
        SeedMapBiomeInfo biome = _engine.GetBiomeAt(worldX, worldZ);
        SeedMapStructure? hit = ShowStructures ? HitTestStructure(position) : null;
        bool hoverChanged = !SameStructure(_hoverStructure, hit);
        _hoverStructure = hit;
        if (hoverChanged || hit is not null)
        {
            // 提示框跟随指针移动；仅当结构未变化时也要重绘位置。
            InvalidateVisual();
        }

        RaiseCursor(worldX, worldZ, biome, hit);
    }

    private static bool SameStructure(SeedMapStructure? a, SeedMapStructure? b)
    {
        if (a is null || b is null)
        {
            return a is null && b is null;
        }

        return SelectedMatches(a, b);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_dragging)
        {
            return;
        }

        _dragging = false;
        e.Pointer.Capture(null);
        if (_dragMoved)
        {
            _dragMoved = false;
            return;
        }

        Point position = e.GetPosition(this);
        SeedMapStructure? hit = ShowStructures ? HitTestStructure(position) : null;
        if (hit is not null)
        {
            _selectedStructure = hit;
            InvalidateVisual();
            StructureClicked?.Invoke(this, new SeedMapStructureEventArgs { Structure = hit });
            e.Handled = true;
            return;
        }

        (double worldX, double worldZ) = ScreenToWorld(position);
        MapClicked?.Invoke(this, new SeedMapClickEventArgs { X = worldX, Z = worldZ });
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (Math.Abs(e.Delta.Y) < 0.001)
        {
            return;
        }

        Point position = e.GetPosition(this);
        (double anchorX, double anchorZ) = ScreenToWorld(position);
        double factor = Math.Pow(1.2, e.Delta.Y);
        double next = Math.Clamp(BlocksPerPixel / factor, MinBlocksPerPixel, MaxBlocksPerPixel);
        if (Math.Abs(next - BlocksPerPixel) < 0.000001)
        {
            return;
        }

        double halfWidth = Bounds.Width / 2;
        double halfHeight = Bounds.Height / 2;
        BlocksPerPixel = next;
        CenterX = Math.Clamp(anchorX - (position.X - halfWidth) * BlocksPerPixel, -WorldLimit, WorldLimit);
        CenterZ = Math.Clamp(anchorZ - (position.Y - halfHeight) * BlocksPerPixel, -WorldLimit, WorldLimit);
        InvalidateVisual();
        RaiseViewChanged();
        e.Handled = true;
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hasPointer = false;
        if (_hoverStructure is not null)
        {
            _hoverStructure = null;
            InvalidateVisual();
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = double.IsInfinity(availableSize.Width) ? 640 : availableSize.Width;
        double height = double.IsInfinity(availableSize.Height) ? 420 : availableSize.Height;
        return new Size(width, height);
    }

    private void CancelBackgroundWork()
    {
        _terrainCancellation?.Cancel();
        _terrainCancellation?.Dispose();
        _terrainCancellation = null;
        _structuresCancellation?.Cancel();
        _structuresCancellation?.Dispose();
        _structuresCancellation = null;
        _spawnCancellation?.Cancel();
        _spawnCancellation?.Dispose();
        _spawnCancellation = null;
        _spawnTask = null;
        _spawnEngine = null;
    }

    private readonly record struct TerrainRequestKey(
        int PixelWidth,
        int PixelHeight,
        double CenterX,
        double CenterZ,
        double BlocksPerPixel,
        long Seed,
        string VersionKey,
        SeedMapDimension Dimension);

    private readonly record struct TerrainCapture(
        double CenterX,
        double CenterZ,
        double BlocksPerPixel,
        int PixelWidth,
        int PixelHeight,
        int Step);

    private readonly record struct StructureRequestKey(
        long Seed,
        string VersionKey,
        SeedMapDimension Dimension,
        int MinX,
        int MinZ,
        int MaxX,
        int MaxZ);
}
