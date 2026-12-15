using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.SeedMap;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

/// <summary>
/// Chunkbase 风格的种子地图工具页：输入种子后在画布上查看生物群系、结构与史莱姆区块，
/// 支持版本/维度切换、坐标跳转、最近结构查找、图层过滤与传送指令复制。
/// </summary>
public sealed class SeedMapPage : UserControl
{
    private const string DefaultSeed = "123456789";

    private readonly SeedMapCanvas _canvas = new();

    private readonly TextBox _seedInput = ToolUi.Input(DefaultSeed, L.T("Creator.SeedMap.Seed.Placeholder", "数字种子或任意文字种子"));
    private readonly ComboBox _versionChoice = ToolUi.Choice();
    private readonly ComboBox _dimensionChoice = ToolUi.Choice();
    private readonly TextBlock _seedStatus = StatusText();
    private readonly TextBlock _structureStatus = StatusText();
    private readonly TextBlock _cursorStatus = StatusText();
    private readonly TextBlock _viewStatus = StatusText();
    private readonly TextBlock _actionStatus = StatusText();

    private readonly CheckBox _structuresCheck = new()
    {
        Content = L.T("Creator.SeedMap.Layer.Structures", "结构"),
        IsChecked = true,
        Margin = new Thickness(0, 0, 16, 0),
    };

    private readonly CheckBox _slimeCheck = new()
    {
        Content = L.T("Creator.SeedMap.Layer.Slime", "史莱姆区块"),
        IsChecked = false,
        Margin = new Thickness(0, 0, 16, 0),
    };

    private readonly CheckBox _gridCheck = new()
    {
        Content = L.T("Creator.SeedMap.Layer.Grid", "区块网格"),
        IsChecked = true,
        Margin = new Thickness(0, 0, 16, 0),
    };

    private readonly WrapPanel _legendHost = new() { Orientation = Orientation.Horizontal };
    private readonly Dictionary<int, CheckBox> _structureBoxes = new();
    private readonly ComboBox _nearestChoice = ToolUi.Choice();
    private readonly TextBox _jumpX = ToolUi.Input("0");
    private readonly TextBox _jumpZ = ToolUi.Input("0");

    private IReadOnlyList<SeedMapStructureDef> _structureDefs = [];
    private bool _initializing = true;
    private bool _nearestBusy;

    public SeedMapPage()
    {
        _versionChoice.ItemsSource = SeedMapVersions.All.Select(version => version.Label).ToList();
        _versionChoice.SelectedIndex = 0;
        _versionChoice.Width = 150;

        _dimensionChoice.ItemsSource = new List<string>
        {
            L.T("Creator.SeedMap.Dimension.Overworld", "主世界"),
            L.T("Creator.SeedMap.Dimension.Nether", "下界"),
            L.T("Creator.SeedMap.Dimension.End", "末地"),
        };
        _dimensionChoice.SelectedIndex = 0;
        _dimensionChoice.Width = 120;

        _seedInput.Width = 230;
        _jumpX.Width = 110;
        _jumpZ.Width = 110;
        _nearestChoice.Width = 240;

        _canvas.StructureNamer = StructureName;
        _canvas.SpawnLabel = L.T("Creator.SeedMap.Marker.Spawn", "出生点（估算）");
        _canvas.LoadingLabel = L.T("Creator.SeedMap.Map.Loading", "正在加载地图…");
        _canvas.ErrorLabel = L.T("Creator.SeedMap.Map.Error", "地图加载失败");
        _canvas.CursorMoved += OnCursorMoved;
        _canvas.ViewChanged += OnViewChanged;
        _canvas.MapClicked += OnMapClicked;
        _canvas.StructureClicked += OnStructureClicked;
        _canvas.StructuresUpdated += (_, _) => UpdateStructureStatus();

        Content = BuildLayout();

        _seedInput.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            ApplySeed(resetView: true, resetZoom: true);
            e.Handled = true;
        };
        _versionChoice.SelectionChanged += (_, _) =>
        {
            if (!_initializing) ApplySeed(resetView: false, resetZoom: false);
        };
        _dimensionChoice.SelectionChanged += (_, _) =>
        {
            if (!_initializing) ApplySeed(resetView: true, resetZoom: true);
        };

        _initializing = false;
        ApplySeed(resetView: true, resetZoom: true);
    }

    private Control BuildLayout()
    {
        var toolbar = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        AddToolbarChild(toolbar, _seedInput);
        Button generateButton = ToolUi.PrimaryButton(L.T("Creator.SeedMap.Action.Generate", "生成地图"));
        generateButton.Click += (_, _) => ApplySeed(resetView: true, resetZoom: true);
        AddToolbarChild(toolbar, generateButton);
        AddToolbarChild(toolbar, MakeButton(L.T("Creator.SeedMap.Action.Random", "随机种子"), () =>
        {
            _seedInput.Text = Random.Shared.NextInt64(0, long.MaxValue).ToString(CultureInfo.InvariantCulture);
            ApplySeed(resetView: true, resetZoom: true);
        }));
        AddToolbarChild(toolbar, MakeButton(L.T("Creator.SeedMap.Action.CopySeed", "复制种子"), () =>
        {
            _ = CopyAsync(_seedInput.Text ?? string.Empty, L.T("Creator.SeedMap.Copy.SeedDone", "已复制种子。"));
        }));
        AddToolbarChild(toolbar, _versionChoice);
        AddToolbarChild(toolbar, _dimensionChoice);

        var mapLayer = new Grid { Height = 520, ClipToBounds = true };
        mapLayer.Children.Add(_canvas);

        var hint = new Border
        {
            Background = ThemeTokens.WithAlpha("NekoCardBrush", 0.86),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 6),
            Margin = new Thickness(10),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            IsHitTestVisible = false,
            Child = new TextBlock
            {
                Text = L.T("Creator.SeedMap.Map.Hint", "拖动平移 · 滚轮缩放 · 点击结构查看坐标"),
                FontSize = 11,
                Foreground = ThemeTokens.Brush("NekoMutedBrush"),
            },
        };
        mapLayer.Children.Add(hint);

        var mapBorder = new Border
        {
            CornerRadius = new CornerRadius(10),
            ClipToBounds = true,
            BorderBrush = ThemeTokens.Brush("NekoBorderBrush"),
            BorderThickness = new Thickness(1),
            Child = mapLayer,
        };

        var zoomIn = MakeButton("＋", () => _canvas.ZoomBy(1.5));
        zoomIn.Margin = new Thickness(0, 4, 6, 0);
        var zoomOut = MakeButton("－", () => _canvas.ZoomBy(1 / 1.5));
        zoomOut.Margin = new Thickness(0, 4, 6, 0);
        var resetView = MakeButton(L.T("Creator.SeedMap.Action.ResetView", "重置视野"), () => _canvas.ResetView());
        resetView.Margin = new Thickness(0, 4, 6, 0);
        var goSpawn = MakeButton(L.T("Creator.SeedMap.Action.GoSpawn", "出生点"), GoToSpawn);
        goSpawn.Margin = new Thickness(0, 4, 0, 0);

        var statusGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(0, 10, 0, 0),
        };
        var statusText = new StackPanel { Spacing = 2 };
        statusText.Children.Add(_cursorStatus);
        statusText.Children.Add(_viewStatus);
        Grid.SetColumn(statusText, 0);
        statusGrid.Children.Add(statusText);

        var viewButtons = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
        viewButtons.Children.Add(zoomIn);
        viewButtons.Children.Add(zoomOut);
        viewButtons.Children.Add(resetView);
        viewButtons.Children.Add(goSpawn);
        Grid.SetColumn(viewButtons, 1);
        statusGrid.Children.Add(viewButtons);

        var mapGroup = ToolUi.FullWidth(ToolUi.Group(
            "IconFluentGlobe",
            L.T("Creator.SeedMap.Group.Map", "种子地图"),
            L.T("Creator.SeedMap.Group.MapHint", "Java 版：生物群系、结构、出生点估算、史莱姆区块"),
            toolbar,
            mapBorder,
            statusGrid,
            _seedStatus,
            _structureStatus));

        var layerChecks = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        layerChecks.Children.Add(_structuresCheck);
        layerChecks.Children.Add(_slimeCheck);
        layerChecks.Children.Add(_gridCheck);
        _structuresCheck.Click += (_, _) =>
        {
            _canvas.ShowStructures = _structuresCheck.IsChecked == true;
            _canvas.InvalidateVisual();
        };
        _slimeCheck.Click += (_, _) =>
        {
            _canvas.ShowSlimeChunks = _slimeCheck.IsChecked == true;
            _canvas.InvalidateVisual();
        };
        _gridCheck.Click += (_, _) =>
        {
            _canvas.ShowGrid = _gridCheck.IsChecked == true;
            _canvas.InvalidateVisual();
        };

        var layersGroup = ToolUi.Group(
            "IconFluentLayers",
            L.T("Creator.SeedMap.Group.Layers", "图层"),
            L.T("Creator.SeedMap.Group.LayersHint", "勾选要在地图上显示的结构标记"),
            layerChecks,
            _legendHost);

        var jumpPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        jumpPanel.Children.Add(new TextBlock
        {
            Text = "X",
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
        });
        jumpPanel.Children.Add(_jumpX);
        jumpPanel.Children.Add(new TextBlock
        {
            Text = "Z",
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
        });
        jumpPanel.Children.Add(_jumpZ);
        jumpPanel.Children.Add(MakeButton(L.T("Creator.SeedMap.Action.Jump", "跳转"), JumpToInput));

        var nearestPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        nearestPanel.Children.Add(_nearestChoice);
        nearestPanel.Children.Add(MakeButton(L.T("Creator.SeedMap.Action.Nearest", "查找最近"), FindNearest));

        var copyPanel = new WrapPanel { Orientation = Orientation.Horizontal };
        copyPanel.Children.Add(MakeButton(L.T("Creator.SeedMap.Action.CopyTp", "复制传送指令"), CopyTeleportCommand));
        copyPanel.Children.Add(MakeButton(L.T("Creator.SeedMap.Action.CopyCoords", "复制坐标"), CopyCoordinates));

        var coordinateGroup = ToolUi.Group(
            "IconFluentLocation",
            L.T("Creator.SeedMap.Group.Coordinates", "坐标工具"),
            L.T("Creator.SeedMap.Group.CoordinatesHint", "跳转视野、寻找最近结构、复制传送指令"),
            ToolUi.Row(L.T("Creator.SeedMap.Row.Jump", "跳转到坐标"), L.T("Creator.SeedMap.Row.JumpHint", "X / Z 为世界坐标（格）"), jumpPanel),
            ToolUi.Row(L.T("Creator.SeedMap.Row.Nearest", "最近结构"), L.T("Creator.SeedMap.Row.NearestHint", "以当前视野中心为起点"), nearestPanel),
            ToolUi.Row(L.T("Creator.SeedMap.Row.Copy", "复制"), copyPanel),
            _actionStatus);

        return ToolUi.Page(
            mapGroup,
            layersGroup,
            coordinateGroup);
    }

    private static void AddToolbarChild(WrapPanel panel, Control child)
    {
        if (child is TextBox or ComboBox)
        {
            child.Margin = new Thickness(0, 0, 8, 0);
        }
        else if (child is Button button)
        {
            button.Margin = new Thickness(0, 0, 8, 0);
        }

        panel.Children.Add(child);
    }

    private static Button MakeButton(string text, Action onClick)
    {
        Button button = ToolUi.GhostButton(text);
        button.Height = 32;
        button.Padding = new Thickness(12, 0);
        button.Margin = new Thickness(0, 0, 6, 0);
        button.Click += (_, _) => onClick();
        return button;
    }

    private static TextBlock StatusText() => new()
    {
        FontSize = 11.5,
        Foreground = ThemeTokens.Brush("NekoMutedBrush"),
        TextWrapping = TextWrapping.Wrap,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private SeedMapVersion SelectedVersion =>
        SeedMapVersions.All[Math.Clamp(_versionChoice.SelectedIndex, 0, SeedMapVersions.All.Count - 1)];

    private SeedMapDimension SelectedDimension =>
        (SeedMapDimension)Math.Clamp(_dimensionChoice.SelectedIndex, 0, 2);

    private void ApplySeed(bool resetView, bool resetZoom)
    {
        if (!MinecraftSeed.TryParse(_seedInput.Text, out long seed))
        {
            _seedStatus.Foreground = ThemeTokens.Brush("NekoDangerBrush");
            _seedStatus.Text = L.T("Creator.SeedMap.Seed.Invalid", "种子无效：请输入整数或任意文字种子。");
            return;
        }

        SeedMapVersion version = SelectedVersion;
        SeedMapDimension dimension = SelectedDimension;
        double centerX = resetView ? 0 : _canvas.CenterX;
        double centerZ = resetView ? 0 : _canvas.CenterZ;
        try
        {
            _canvas.SetWorld(seed, version, dimension, centerX, centerZ);
            if (resetZoom)
            {
                _canvas.SetView(centerX, centerZ, SeedMapCanvas.DefaultBlocksPerPixel);
            }
        }
        catch (Exception ex)
        {
            _seedStatus.Foreground = ThemeTokens.Brush("NekoDangerBrush");
            _seedStatus.Text = L.T("Creator.SeedMap.Seed.BackendError", "种子地图后端加载失败：{0}", ex.Message);
            return;
        }

        _seedStatus.Foreground = ThemeTokens.Brush("NekoMutedBrush");
        _seedStatus.Text = L.T("Creator.SeedMap.Seed.Applied", "种子已生成：{0}（{1}）", _seedInput.Text?.Trim() ?? string.Empty, version.Label);
        _actionStatus.Text = string.Empty;
        _cursorStatus.Text = string.Empty;
        RebuildStructureList();
        UpdateStructureStatus();
        UpdateViewStatus(_canvas.CenterX, _canvas.CenterZ, _canvas.BlocksPerPixel);
    }

    private void UpdateStructureStatus()
    {
        if (_canvas.StructuresLoadFailed)
        {
            _structureStatus.Foreground = ThemeTokens.Brush("NekoDangerBrush");
            _structureStatus.Text = L.T("Creator.SeedMap.Structures.Failed", "结构查询失败，地图上可能缺少结构标记。");
        }
        else if (_canvas.StructureQueryLimited)
        {
            _structureStatus.Foreground = ThemeTokens.Brush("NekoDangerBrush");
            _structureStatus.Text = L.T("Creator.SeedMap.Structures.Limited", "当前视野过大，结构结果可能不完整，请放大查看。");
        }
        else
        {
            _structureStatus.Text = string.Empty;
        }
    }

    private void RebuildStructureList()
    {
        _structureDefs = _canvas.Engine?.Structures.ToList() ?? [];
        _legendHost.Children.Clear();
        _structureBoxes.Clear();

        foreach (SeedMapStructureDef def in _structureDefs)
        {
            var dot = new Border
            {
                Width = 10,
                Height = 10,
                CornerRadius = new CornerRadius(3),
                Background = new SolidColorBrush(Color.FromRgb(
                    (byte)(def.Rgb >> 16),
                    (byte)(def.Rgb >> 8),
                    (byte)def.Rgb)),
                VerticalAlignment = VerticalAlignment.Center,
            };

            var check = new CheckBox
            {
                Content = StructureName(def),
                IsChecked = !_canvas.IsStructureTypeHidden(def.Type),
                Margin = new Thickness(4, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };

            int type = def.Type;
            check.Click += (_, _) =>
            {
                _canvas.SetStructureTypeHidden(type, check.IsChecked != true);
                if (check.IsChecked != true && _canvas.SelectedStructure?.Def.Type == type)
                {
                    _actionStatus.Text = L.T("Creator.SeedMap.Layer.HiddenSelection", "该结构图层已隐藏，当前选中的标记已取消。");
                }
            };

            var item = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 3, 16, 3),
                VerticalAlignment = VerticalAlignment.Center,
            };
            item.Children.Add(dot);
            item.Children.Add(check);
            _legendHost.Children.Add(item);
            _structureBoxes[type] = check;
        }

        _nearestChoice.ItemsSource = _structureDefs.Select(StructureName).ToList();
        _nearestChoice.SelectedIndex = _structureDefs.Count > 0 ? 0 : -1;
    }

    private void OnViewChanged(object? sender, SeedMapViewEventArgs e) =>
        UpdateViewStatus(e.CenterX, e.CenterZ, e.BlocksPerPixel);

    private void UpdateViewStatus(double centerX, double centerZ, double blocksPerPixel)
    {
        _viewStatus.Text = L.T(
            "Creator.SeedMap.Status.View",
            "中心  X {0}  Z {1} · 每像素 {2} 格",
            FormatCoord(centerX),
            FormatCoord(centerZ),
            blocksPerPixel.ToString("0.###", CultureInfo.InvariantCulture));
    }

    private void OnCursorMoved(object? sender, SeedMapCursorEventArgs e)
    {
        SeedMapBiomeInfo info = e.Biome;
        string biomeName = L.T(info.NameKey, info.ChineseName);
        string text = L.T(
            "Creator.SeedMap.Status.Cursor",
            "指针  X {0}  Z {1} · {2}",
            FormatCoord(e.X),
            FormatCoord(e.Z),
            biomeName);
        if (e.Structure is { } structure)
        {
            text += " · " + L.T(
                "Creator.SeedMap.Status.CursorStructure",
                "{0} ({1}, {2})",
                StructureName(structure.Def),
                FormatCoord(structure.X),
                FormatCoord(structure.Z));
        }

        _cursorStatus.Text = text;
    }

    private void OnMapClicked(object? sender, SeedMapClickEventArgs e)
    {
        _canvas.SelectStructure(null);
        _jumpX.Text = FormatCoord(e.X);
        _jumpZ.Text = FormatCoord(e.Z);
        _actionStatus.Text = L.T("Creator.SeedMap.Action.CoordsFilled", "已在地图上选取坐标 X {0} Z {1}。", _jumpX.Text, _jumpZ.Text);
    }

    private void OnStructureClicked(object? sender, SeedMapStructureEventArgs e) =>
        ShowStructure(e.Structure, center: false, fromX: 0, fromZ: 0, nearest: false);

    private void ShowStructure(SeedMapStructure structure, bool center, double fromX, double fromZ, bool nearest)
    {
        if (!_canvas.ShowStructures)
        {
            _structuresCheck.IsChecked = true;
            _canvas.ShowStructures = true;
            _canvas.InvalidateVisual();
        }

        if (_structureBoxes.TryGetValue(structure.Def.Type, out CheckBox? box) && box.IsChecked != true)
        {
            box.IsChecked = true;
            _canvas.SetStructureTypeHidden(structure.Def.Type, false);
        }

        if (center) _canvas.CenterOn(structure.X, structure.Z);
        _canvas.SelectStructure(structure);
        _jumpX.Text = FormatCoord(structure.X);
        _jumpZ.Text = FormatCoord(structure.Z);

        double distance = Math.Sqrt(
            (structure.X - fromX) * (structure.X - fromX) +
            (structure.Z - fromZ) * (structure.Z - fromZ));
        _actionStatus.Text = nearest
            ? L.T(
                "Creator.SeedMap.Nearest.Found",
                "最近结构：{0}  X {1}  Z {2} · 距搜索中心 {3} 格",
                StructureName(structure.Def),
                FormatCoord(structure.X),
                FormatCoord(structure.Z),
                distance.ToString("0", CultureInfo.InvariantCulture))
            : L.T(
                "Creator.SeedMap.Structure.Selected",
                "已选中：{0}  X {1}  Z {2} · 距原点 {3} 格",
                StructureName(structure.Def),
                FormatCoord(structure.X),
                FormatCoord(structure.Z),
                distance.ToString("0", CultureInfo.InvariantCulture));
    }

    private void JumpToInput()
    {
        if (!TryParseCoordinate(_jumpX.Text, out double x) || !TryParseCoordinate(_jumpZ.Text, out double z))
        {
            _actionStatus.Text = L.T("Creator.SeedMap.Coords.Invalid", "坐标无效：X 与 Z 都需要是数字。");
            return;
        }

        _canvas.CenterOn(x, z);
        _actionStatus.Text = L.T("Creator.SeedMap.Action.Jumped", "已跳转到 X {0} Z {1}。", FormatCoord(x), FormatCoord(z));
    }

    private async void FindNearest()
    {
        if (_nearestBusy || _canvas.Engine is null || _nearestChoice.SelectedIndex < 0 ||
            _nearestChoice.SelectedIndex >= _structureDefs.Count)
        {
            return;
        }

        SeedMapEngine engine = _canvas.Engine;
        SeedMapStructureDef def = _structureDefs[_nearestChoice.SelectedIndex];
        double fromX = _canvas.CenterX;
        double fromZ = _canvas.CenterZ;
        _nearestBusy = true;
        _actionStatus.Text = L.T("Creator.SeedMap.Nearest.Searching", "正在查找最近的{0}…", StructureName(def));
        try
        {
            SeedMapStructure? found = await engine.FindNearestAsync(def, fromX, fromZ);
            if (!ReferenceEquals(_canvas.Engine, engine))
            {
                return;
            }

            if (found is null)
            {
                _actionStatus.Text = L.T("Creator.SeedMap.Nearest.None", "在当前搜索范围内没有找到该结构。");
                return;
            }

            ShowStructure(found, center: true, fromX, fromZ, nearest: true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_canvas.Engine, engine))
            {
                _actionStatus.Text = L.T("Creator.SeedMap.Nearest.Failed", "查找最近结构失败：{0}", ex.Message);
            }
        }
        finally
        {
            _nearestBusy = false;
        }
    }

    private async void GoToSpawn()
    {
        if (_canvas.Dimension != SeedMapDimension.Overworld)
        {
            _actionStatus.Text = L.T("Creator.SeedMap.Action.SpawnOverworldOnly", "只有主世界有出生点。");
            return;
        }

        SeedMapEngine? engine = _canvas.Engine;
        if (engine is null)
        {
            return;
        }

        _actionStatus.Text = L.T("Creator.SeedMap.Action.SpawnCalculating", "正在估算出生点…");
        SeedMapPoint spawn = await _canvas.EnsureSpawnAsync();
        if (!ReferenceEquals(_canvas.Engine, engine) || _canvas.Dimension != SeedMapDimension.Overworld)
        {
            return;
        }

        _canvas.CenterOn(spawn.X, spawn.Z);
        _actionStatus.Text = L.T("Creator.SeedMap.Action.WentSpawn", "已跳转到出生点估算位置 X {0} Z {1}。", FormatCoord(spawn.X), FormatCoord(spawn.Z));
    }

    private void CopyTeleportCommand()
    {
        SeedMapPoint point = CurrentTargetPoint();
        string dimension = _canvas.Dimension switch
        {
            SeedMapDimension.Nether => "minecraft:the_nether",
            SeedMapDimension.End => "minecraft:the_end",
            _ => "minecraft:overworld",
        };
        string command = $"/execute in {dimension} run tp @s {FormatCoord(point.X)} 100 {FormatCoord(point.Z)}";
        _ = CopyAsync(command, L.T("Creator.SeedMap.Copy.TpDone", "已复制传送指令：{0}", command));
    }

    private void CopyCoordinates()
    {
        SeedMapPoint point = CurrentTargetPoint();
        string text = $"{FormatCoord(point.X)}, {FormatCoord(point.Z)}";
        _ = CopyAsync(text, L.T("Creator.SeedMap.Copy.CoordsDone", "已复制坐标：{0}", text));
    }

    private SeedMapPoint CurrentTargetPoint()
    {
        if (TryParseCoordinate(_jumpX.Text, out double x) && TryParseCoordinate(_jumpZ.Text, out double z))
        {
            return new SeedMapPoint(x, z);
        }

        if (_canvas.SelectedStructure is { } selected)
        {
            return new SeedMapPoint(selected.X, selected.Z);
        }

        return new SeedMapPoint(_canvas.CenterX, _canvas.CenterZ);
    }

    private async Task CopyAsync(string text, string successMessage)
    {
        IClipboard? clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
        {
            _actionStatus.Text = L.T("Creator.SeedMap.Copy.NoClipboard", "无法访问剪贴板。");
            return;
        }

        try
        {
            await clipboard.SetTextAsync(text);
            _actionStatus.Text = successMessage;
        }
        catch (Exception ex)
        {
            _actionStatus.Text = L.T("Creator.SeedMap.Copy.Failed", "复制失败：{0}", ex.Message);
        }
    }

    private static string StructureName(SeedMapStructureDef def) =>
        L.T(def.NameKey, def.ChineseName);

    private static bool TryParseCoordinate(string? text, out double value)
    {
        string trimmed = text?.Trim() ?? string.Empty;
        return double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out value) ||
               double.TryParse(trimmed, NumberStyles.Float, CultureInfo.CurrentCulture, out value);
    }

    private static string FormatCoord(double value) =>
        value.ToString("0", CultureInfo.InvariantCulture);
}
