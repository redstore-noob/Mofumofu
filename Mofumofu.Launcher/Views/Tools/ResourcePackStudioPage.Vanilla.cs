using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MofuCore.Config;
using MofuCore.Tools;
using Mofumofu.Launcher.Services;
using NekoUI.Assists;
using NekoUI.Controls;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

internal sealed partial class ResourcePackStudioPage
{
    private Grid _itemsTab = null!;
    private Grid _unpackTab = null!;

    private ComboBox _jarCombo = null!;
    private ComboBox _unpackJarCombo = null!;
    private Button _jarPickButton = null!;
    private Button _unpackJarPickButton = null!;
    private Button _jarRefreshButton = null!;

    private TextBox _itemSearchBox = null!;
    private ComboBox _itemKindCombo = null!;
    private TextBlock _itemCountText = null!;
    private ListBox _itemList = null!;
    private Image _itemPreviewImage = null!;
    private TextBlock _itemPreviewEmpty = null!;
    private TextBlock _itemPreviewName = null!;
    private TextBlock _itemPreviewId = null!;
    private TextBlock _itemPreviewKind = null!;
    private Button _itemExtractBothButton = null!;
    private Button _itemExtractTextureButton = null!;
    private Button _itemEditButton = null!;

    private CheckBox _unpackItemTextures = null!;
    private CheckBox _unpackItemModels = null!;
    private CheckBox _unpackBlockTextures = null!;
    private CheckBox _unpackBlockModels = null!;
    private CheckBox _unpackLang = null!;
    private CheckBox _unpackReferenced = null!;
    private ComboBox _unpackLimitCombo = null!;
    private Button _unpackButton = null!;
    private TextBlock _unpackStatus = null!;
    private ProgressBar _unpackProgress = null!;

    private readonly int[] _unpackLimits = [200, 500, 1000, 2000];
    private List<VanillaVersionJar> _versionJars = [];
    private VanillaCatalog? _catalog;
    private string _catalogJarPath = string.Empty;
    private CancellationTokenSource? _catalogCts;
    private List<VanillaAssetEntry> _filteredItems = [];
    private VanillaAssetEntry? _selectedItem;
    private readonly Dictionary<string, Bitmap?> _thumbCache = new(StringComparer.OrdinalIgnoreCase);
    private bool _suppressJarSync;
    private bool _suppressItemSelection;

    internal VanillaCatalog? Catalog => _catalog;

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _autoSaveTimer.Stop();
        _deleteConfirmTimer.Stop();
        if (!_busy && _textDirty && _textFilePath.Length > 0)
        {
            // LRU 淘汰/离开页面不会再给用户确认机会：先把编辑器里的未保存文本写回项目，
            // 再走下面的草稿保存，避免随页面销毁直接丢失。
            SaveTextFile();
        }

        if (_dirty && !_busy)
        {
            _ = SaveCurrentDraftAsync(false);
        }

        _catalogCts?.Cancel();
        _catalogCts?.Dispose();
        _catalogCts = null;
        ResetCatalogResources();
    }

    // ---------------- 物品库 ----------------

    private Control BuildItemsTab()
    {
        _itemsTab = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*"),
            RowSpacing = 10,
            Margin = new Thickness(12, 8, 12, 12),
        };

        var top = new StackPanel { Spacing = 8 };

        _jarCombo = new ComboBox
        {
            Height = 32,
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        _jarCombo.SelectionChanged += async (_, _) => await OnItemJarChangedAsync();
        _jarPickButton = new Button
        {
            Classes = { "ghost", "small" },
            Height = 32,
            Padding = new Thickness(10, 0),
            FontSize = 11.5,
            Content = L.T("Creator.ResourcePackStudio.Items.PickJar", "选择 jar…"),
        };
        _jarPickButton.Click += async (_, _) => await PickJarFileAsync();
        _jarRefreshButton = new Button
        {
            Classes = { "ghost", "small" },
            Height = 32,
            Width = 32,
            Padding = new Thickness(0),
            Content = new IconParkIcon { Kind = "IconRefresh", Width = 13, Height = 13 },
        };
        ToolTip.SetTip(_jarRefreshButton, L.T("Creator.ResourcePackStudio.Items.RefreshJars", "重新扫描本机版本"));
        _jarRefreshButton.Click += async (_, _) => await RefreshVersionJarsAsync(true);

        var jarRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
            ColumnSpacing = 6,
        };
        jarRow.Children.Add(_jarCombo);
        Grid.SetColumn(_jarPickButton, 1);
        jarRow.Children.Add(_jarPickButton);
        Grid.SetColumn(_jarRefreshButton, 2);
        jarRow.Children.Add(_jarRefreshButton);
        top.Children.Add(jarRow);

        _itemSearchBox = new TextBox
        {
            Height = 32,
            FontSize = 12.5,
            PlaceholderText = L.T("Creator.ResourcePackStudio.Items.SearchPlaceholder", "按物品 ID 或名称搜索，例如 diamond_sword…"),
        };
        _itemSearchBox.TextChanged += (_, _) => ApplyItemFilter();
        _itemKindCombo = new ComboBox
        {
            Height = 32,
            Width = 86,
            FontSize = 12,
            ItemsSource = new[]
            {
                L.T("Creator.ResourcePackStudio.Items.KindAll", "全部"),
                L.T("Creator.ResourcePackStudio.Items.KindItem", "物品"),
                L.T("Creator.ResourcePackStudio.Items.KindBlock", "方块"),
            },
        };
        _itemKindCombo.SelectedIndex = 0;
        _itemKindCombo.SelectionChanged += (_, _) => ApplyItemFilter();

        var searchRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8,
        };
        searchRow.Children.Add(_itemSearchBox);
        Grid.SetColumn(_itemKindCombo, 1);
        searchRow.Children.Add(_itemKindCombo);
        top.Children.Add(searchRow);

        _itemCountText = new TextBlock
        {
            Text = string.Empty,
            FontSize = 11.5,
            Foreground = ThemeTokens.Brush("NekoDimBrush"),
            TextWrapping = TextWrapping.Wrap,
        };
        top.Children.Add(_itemCountText);

        Grid.SetRow(top, 0);
        _itemsTab.Children.Add(top);

        // 列表与右侧预览
        _itemList = MakeListBox();
        _itemList.ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel());
        _itemList.ItemTemplate = new FuncDataTemplate<VanillaAssetEntry>((entry, _) =>
            entry is null ? new Control() : BuildItemRow(entry), supportsRecycling: true);
        _itemList.SelectionChanged += (_, _) => OnItemSelectionChanged();
        var listHost = new Border
        {
            Classes = { "card-soft" },
            Padding = new Thickness(0),
            ClipToBounds = true,
            Child = _itemList,
        };

        var previewPanel = new StackPanel { Spacing = 6 };
        previewPanel.Children.Add(new TextBlock
        {
            Text = L.T("Creator.ResourcePackStudio.Items.Preview", "预览"),
            FontSize = 11.5,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
        });

        _itemPreviewImage = new Image
        {
            Stretch = Stretch.Uniform,
            Width = 88,
            Height = 88,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false,
        };
        RenderOptions.SetBitmapInterpolationMode(_itemPreviewImage, BitmapInterpolationMode.None);
        _itemPreviewEmpty = new TextBlock
        {
            Text = L.T("Creator.ResourcePackStudio.Items.PreviewEmpty", "选择物品查看预览"),
            FontSize = 11,
            Foreground = ThemeTokens.Brush("NekoDimBrush"),
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var previewGrid = new Grid();
        previewGrid.Children.Add(_itemPreviewImage);
        previewGrid.Children.Add(_itemPreviewEmpty);
        previewPanel.Children.Add(new Border
        {
            Height = 104,
            CornerRadius = new CornerRadius(8),
            Background = ThemeTokens.Brush("NekoFieldSoftBrush"),
            BorderBrush = ThemeTokens.Brush("NekoBorderBrush"),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Child = previewGrid,
        });

        _itemPreviewName = new TextBlock
        {
            Text = L.T("Creator.ResourcePackStudio.Items.PreviewNoSelection", "未选择物品"),
            FontSize = 12.5,
            FontWeight = FontWeight.Bold,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
            TextWrapping = TextWrapping.Wrap,
        };
        previewPanel.Children.Add(_itemPreviewName);
        _itemPreviewId = new TextBlock
        {
            Text = string.Empty,
            FontSize = 11,
            FontFamily = ThemeTokens.MonoFont,
            Foreground = ThemeTokens.Brush("NekoAccentBrush"),
            TextWrapping = TextWrapping.Wrap,
        };
        previewPanel.Children.Add(_itemPreviewId);
        _itemPreviewKind = new TextBlock
        {
            Text = string.Empty,
            FontSize = 11,
            Foreground = ThemeTokens.Brush("NekoDimBrush"),
            TextWrapping = TextWrapping.Wrap,
        };
        previewPanel.Children.Add(_itemPreviewKind);

        _itemExtractBothButton = new Button
        {
            Classes = { "primary", "small" },
            Height = 28,
            FontSize = 11.5,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Content = L.T("Creator.ResourcePackStudio.Items.ExtractBoth", "提取到资源包"),
            IsEnabled = false,
        };
        _itemExtractBothButton.Click += (_, _) => ExtractSelectedItem(includeModel: true);
        previewPanel.Children.Add(_itemExtractBothButton);

        _itemExtractTextureButton = new Button
        {
            Classes = { "ghost", "small" },
            Height = 28,
            FontSize = 11.5,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Content = L.T("Creator.ResourcePackStudio.Items.ExtractTexture", "仅提取贴图"),
            IsEnabled = false,
        };
        _itemExtractTextureButton.Click += (_, _) => ExtractSelectedItem(includeModel: false);
        previewPanel.Children.Add(_itemExtractTextureButton);

        _itemEditButton = new Button
        {
            Classes = { "ghost", "small" },
            Height = 28,
            FontSize = 11.5,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Content = L.T("Creator.ResourcePackStudio.Items.EditInCanvas", "用画板编辑"),
            IsEnabled = false,
        };
        _itemEditButton.Click += (_, _) => EditSelectedItemInCanvas();
        previewPanel.Children.Add(_itemEditButton);

        var previewBorder = new Border
        {
            Classes = { "card-soft" },
            Padding = new Thickness(10, 10),
            Child = previewPanel,
        };

        var content = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,10,156"),
            RowDefinitions = new RowDefinitions("*"),
            MinHeight = 220,
        };
        content.Children.Add(listHost);
        Grid.SetColumn(previewBorder, 2);
        content.Children.Add(previewBorder);
        Grid.SetRow(content, 1);
        _itemsTab.Children.Add(content);

        ClearItemPreview();
        _itemCountText.Text = L.T("Creator.ResourcePackStudio.Items.NoJarHint", "未找到版本 client jar；可点「选择 jar…」手动指定。");
        return _itemsTab;
    }

    private Control BuildItemRow(VanillaAssetEntry entry)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 8,
            Margin = new Thickness(2, 1),
        };

        var iconHost = new Border
        {
            Width = 22,
            Height = 22,
            CornerRadius = new CornerRadius(4),
            Background = ThemeTokens.Brush("NekoFieldSoftBrush"),
            ClipToBounds = true,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Bitmap? thumb = GetThumbnail(entry);
        if (thumb is not null)
        {
            var image = new Image
            {
                Source = thumb,
                Stretch = Stretch.Uniform,
                Margin = new Thickness(1),
            };
            RenderOptions.SetBitmapInterpolationMode(image, BitmapInterpolationMode.None);
            iconHost.Child = image;
        }
        else
        {
            iconHost.Child = new IconParkIcon
            {
                Kind = entry.IsItem ? "IconFluentCube" : "IconFluentBox",
                Width = 12,
                Height = 12,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
        }

        grid.Children.Add(iconHost);
        var text = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock
        {
            Text = entry.Id,
            FontSize = 12.5,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        if (entry.DisplayName.Length > 0)
        {
            text.Children.Add(new TextBlock
            {
                Text = entry.DisplayName,
                FontSize = 10.5,
                Foreground = ThemeTokens.Brush("NekoDimBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }

        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        return grid;
    }

    private Bitmap? GetThumbnail(VanillaAssetEntry entry)
    {
        if (_catalog is null || !entry.HasTexture)
        {
            return null;
        }

        if (_thumbCache.TryGetValue(entry.TexturePath, out Bitmap? cached))
        {
            return cached;
        }

        Bitmap? bitmap = null;
        try
        {
            byte[] png = _catalog.ReadAsset(entry.TexturePath);
            using MemoryStream stream = new(png);
            bitmap = new Bitmap(stream);
        }
        catch (Exception)
        {
            bitmap = null;
        }

        _thumbCache[entry.TexturePath] = bitmap;
        return bitmap;
    }

    private void ClearThumbCache()
    {
        foreach (Bitmap? bitmap in _thumbCache.Values)
        {
            bitmap?.Dispose();
        }

        _thumbCache.Clear();
    }

    private void ResetCatalogResources()
    {
        _catalog?.Dispose();
        _catalog = null;
        _catalogJarPath = string.Empty;
        ClearThumbCache();
        _selectedItem = null;
    }

    private async Task LoadVersionJarsAsync(bool loadCatalog = false)
    {
        string gameDirectory = YamlRead.GameDirectory;
        List<VanillaVersionJar> jars;
        try
        {
            jars = (await Task.Run(() => VanillaCatalog.FindVersionJars(gameDirectory))).ToList();
        }
        catch (Exception)
        {
            jars = [];
        }

        _versionJars = jars;
        _suppressJarSync = true;
        List<string> names = _versionJars.Select(item => item.ToString()).ToList();
        _jarCombo.ItemsSource = names;
        _unpackJarCombo.ItemsSource = names.ToList();
        int index = _versionJars.Count > 0 ? 0 : -1;
        _jarCombo.SelectedIndex = index;
        _unpackJarCombo.SelectedIndex = index;
        _jarCombo.IsEnabled = !_busy && _versionJars.Count > 0;
        _unpackJarCombo.IsEnabled = !_busy && _versionJars.Count > 0;
        string placeholder = _versionJars.Count > 0
            ? string.Empty
            : L.T("Creator.ResourcePackStudio.Items.NoJar", "未找到版本 client jar，可手动选择 .jar");
        _jarCombo.PlaceholderText = placeholder;
        _unpackJarCombo.PlaceholderText = placeholder;
        _suppressJarSync = false;
        UpdateUnpackCounts();
        if (index >= 0)
        {
            if (loadCatalog || _activeTab is 2 or 3)
            {
                await EnsureCatalogForPathAsync(_versionJars[index].JarPath);
            }
        }
        else
        {
            ResetCatalogResources();
            ApplyItemFilter();
            UpdateUnpackCounts();
        }
    }

    private async Task RefreshVersionJarsAsync(bool loadCatalog)
    {
        if (_busy)
        {
            return;
        }

        await LoadVersionJarsAsync(loadCatalog);
        SetStatus(L.T("Creator.ResourcePackStudio.Status.JarsScanned", "已扫描本机版本：找到 {0} 个可用 client jar", _versionJars.Count));
    }

    private async Task OnItemJarChangedAsync()
    {
        if (_suppressJarSync || _busy)
        {
            return;
        }

        int index = _jarCombo.SelectedIndex;
        if (index < 0 || index >= _versionJars.Count)
        {
            return;
        }

        _suppressJarSync = true;
        _unpackJarCombo.SelectedIndex = index;
        _suppressJarSync = false;
        await EnsureCatalogForPathAsync(_versionJars[index].JarPath);
    }

    private async Task OnUnpackJarChangedAsync()
    {
        if (_suppressJarSync || _busy)
        {
            return;
        }

        int index = _unpackJarCombo.SelectedIndex;
        if (index < 0 || index >= _versionJars.Count)
        {
            return;
        }

        _suppressJarSync = true;
        _jarCombo.SelectedIndex = index;
        _suppressJarSync = false;
        await EnsureCatalogForPathAsync(_versionJars[index].JarPath);
    }

    private async Task EnsureActiveCatalogAsync()
    {
        if (_catalog is not null)
        {
            return;
        }

        int index = _jarCombo.SelectedIndex;
        if (index >= 0 && index < _versionJars.Count)
        {
            await EnsureCatalogForPathAsync(_versionJars[index].JarPath);
        }
    }

    private async Task PickJarFileAsync()
    {
        if (_busy)
        {
            return;
        }

        TopLevel? topLevel = TopLevel.GetTopLevel(this);
        IStorageProvider? storage = topLevel?.StorageProvider;
        if (storage is null)
        {
            Shell.Toast(L.T("Creator.Common.NoStorage", "文件对话框不可用"));
            return;
        }

        IReadOnlyList<IStorageFile> picks = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L.T("Creator.ResourcePackStudio.Items.PickJarTitle", "选择 Minecraft client jar"),
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("JAR")
                {
                    Patterns = ["*.jar"],
                },
            ],
        });

        if (picks.Count == 0)
        {
            return;
        }

        string path = picks[0].Path.LocalPath;
        VanillaVersionJar jar = new()
        {
            Id = Path.GetFileNameWithoutExtension(path),
            Name = Path.GetFileName(path),
            JarPath = path,
            Size = File.Exists(path) ? new FileInfo(path).Length : 0,
        };
        AddJarAndSelect(jar);
        await EnsureCatalogForPathAsync(path);
    }

    private void AddJarAndSelect(VanillaVersionJar jar)
    {
        int existing = _versionJars.FindIndex(item =>
            string.Equals(item.JarPath, jar.JarPath, StringComparison.OrdinalIgnoreCase));
        if (existing < 0)
        {
            _versionJars.Add(jar);
            existing = _versionJars.Count - 1;
        }

        _suppressJarSync = true;
        List<string> names = _versionJars.Select(item => item.ToString()).ToList();
        _jarCombo.ItemsSource = names;
        _unpackJarCombo.ItemsSource = names.ToList();
        _jarCombo.SelectedIndex = existing;
        _unpackJarCombo.SelectedIndex = existing;
        _jarCombo.IsEnabled = !_busy;
        _unpackJarCombo.IsEnabled = !_busy;
        _suppressJarSync = false;
        UpdateUnpackCounts();
    }

    private async Task EnsureCatalogForPathAsync(string path)
    {
        if (string.Equals(_catalogJarPath, path, StringComparison.OrdinalIgnoreCase) && _catalog is not null)
        {
            return;
        }

        _catalogCts?.Cancel();
        _catalogCts?.Dispose();
        _catalogCts = new CancellationTokenSource();
        CancellationTokenSource cts = _catalogCts;

        _suppressItemSelection = true;
        _itemList.ItemsSource = null;
        _suppressItemSelection = false;
        ClearItemPreview();
        ResetCatalogResources();
        _filteredItems = [];
        _itemCountText.Text = L.T("Creator.ResourcePackStudio.Items.Loading", "正在读取原版目录…");
        UpdateUnpackCounts();

        try
        {
            VanillaCatalog catalog = await Task.Run(() => VanillaCatalog.Open(path, cts.Token), cts.Token);
            if (cts.IsCancellationRequested || !ReferenceEquals(_catalogCts, cts))
            {
                catalog.Dispose();
                return;
            }

            _catalog = catalog;
            _catalogJarPath = path;
            ApplyItemFilter();
            UpdateUnpackCounts();
            SetStatus(L.T("Creator.ResourcePackStudio.Status.CatalogLoaded", "已读取原版目录：{0}（物品 {1}，方块 {2}）", Path.GetFileName(path), catalog.ItemCount, catalog.BlockCount));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_catalogCts, cts))
            {
                _catalog = null;
                _catalogJarPath = string.Empty;
                _itemCountText.Text = L.T("Creator.ResourcePackStudio.Items.LoadFailed", "读取原版 jar 失败：{0}", ex.Message);
                SetStatus(_itemCountText.Text);
                ApplyItemFilter();
                UpdateUnpackCounts();
            }
        }
    }

    private void ApplyItemFilter()
    {
        if (_catalog is null)
        {
            _filteredItems = [];
            _suppressItemSelection = true;
            _itemList.ItemsSource = null;
            _suppressItemSelection = false;
            _itemCountText.Text = _versionJars.Count == 0
                ? L.T("Creator.ResourcePackStudio.Items.NoJarHint", "未找到版本 client jar；可点「选择 jar…」手动指定。")
                : L.T("Creator.ResourcePackStudio.Items.NoCatalog", "选择版本 jar 后开始搜索物品。");
            _selectedItem = null;
            UpdateItemPreview();
            UpdateItemActionState();
            return;
        }

        bool includeItems = _itemKindCombo.SelectedIndex != 2;
        bool includeBlocks = _itemKindCombo.SelectedIndex != 1;
        string query = _itemSearchBox.Text ?? string.Empty;
        List<VanillaAssetEntry> results = _catalog.Search(query, includeItems, includeBlocks, 400).ToList();
        _filteredItems = results;
        _suppressItemSelection = true;
        _itemList.ItemsSource = results;
        _itemList.SelectedIndex = -1;
        _suppressItemSelection = false;
        _selectedItem = null;
        _itemCountText.Text = results.Count >= 400
            ? L.T("Creator.ResourcePackStudio.Items.ShownLimited", "显示前 {0} 项（共 {1} 个条目，输入关键词缩小范围）", results.Count, _catalog.Entries.Count)
            : L.T("Creator.ResourcePackStudio.Items.Shown", "找到 {0} 个条目", results.Count);
        UpdateItemPreview();
        UpdateItemActionState();
    }

    private void OnItemSelectionChanged()
    {
        if (_suppressItemSelection)
        {
            return;
        }

        _selectedItem = _itemList.SelectedItem as VanillaAssetEntry;
        UpdateItemPreview();
        UpdateItemActionState();
    }

    private void UpdateItemPreview()
    {
        if (_itemPreviewImage is null)
        {
            return;
        }

        if (_selectedItem is null || _catalog is null)
        {
            _itemPreviewImage.Source = null;
            _itemPreviewImage.IsVisible = false;
            _itemPreviewEmpty.IsVisible = true;
            _itemPreviewEmpty.Text = L.T("Creator.ResourcePackStudio.Items.PreviewEmpty", "选择物品查看预览");
            _itemPreviewName.Text = L.T("Creator.ResourcePackStudio.Items.PreviewNoSelection", "未选择物品");
            _itemPreviewId.Text = string.Empty;
            _itemPreviewKind.Text = string.Empty;
            return;
        }

        VanillaAssetEntry entry = _selectedItem;
        string kindLabel = entry.IsItem
            ? L.T("Creator.ResourcePackStudio.Items.KindItem", "物品")
            : L.T("Creator.ResourcePackStudio.Items.KindBlock", "方块");
        _itemPreviewName.Text = string.IsNullOrWhiteSpace(entry.DisplayName) ? entry.Id : entry.DisplayName;
        _itemPreviewId.Text = $"{kindLabel} · {entry.Id}";
        List<string> parts = [];
        if (entry.HasTexture)
        {
            parts.Add(L.T("Creator.ResourcePackStudio.Items.HasTexture", "贴图"));
        }

        if (entry.HasModel)
        {
            parts.Add(L.T("Creator.ResourcePackStudio.Items.HasModel", "模型"));
        }

        _itemPreviewKind.Text = parts.Count > 0
            ? string.Join(" · ", parts)
            : L.T("Creator.ResourcePackStudio.Items.NoParts", "仅目录条目");

        Bitmap? thumb = GetThumbnail(entry);
        _itemPreviewImage.Source = thumb;
        _itemPreviewImage.IsVisible = thumb is not null;
        _itemPreviewEmpty.IsVisible = thumb is null;
        _itemPreviewEmpty.Text = entry.HasTexture
            ? L.T("Creator.ResourcePackStudio.Items.PreviewFailed", "贴图无法预览")
            : L.T("Creator.ResourcePackStudio.Items.NoTexture", "这个条目没有独立贴图");
    }

    private void ClearItemPreview()
    {
        _selectedItem = null;
        if (_itemPreviewImage is null)
        {
            return;
        }

        UpdateItemPreview();
    }

    private void UpdateItemActionState()
    {
        if (_itemExtractBothButton is null)
        {
            return;
        }

        bool has = !_busy && _catalog is not null && _selectedItem is not null;
        _itemExtractBothButton.IsEnabled = has && (_selectedItem!.HasTexture || _selectedItem.HasModel);
        _itemExtractTextureButton.IsEnabled = has && _selectedItem!.HasTexture;
        _itemEditButton.IsEnabled = has && _selectedItem!.HasTexture;
    }

    private void ExtractSelectedItem(bool includeModel)
    {
        if (_busy || _catalog is null || _selectedItem is null)
        {
            return;
        }

        VanillaAssetEntry entry = _selectedItem;
        try
        {
            VanillaExtractResult result = _catalog.ExtractEntry(
                _project,
                entry,
                includeTexture: true,
                includeModel: includeModel,
                includeReferencedTextures: true);
            if (result.Added <= 0)
            {
                SetStatus(L.T("Creator.ResourcePackStudio.Status.NothingExtracted", "没有可提取的内容：{0}", entry.Id));
                return;
            }

            RefreshFileList();
            RefreshInspector();
            RefreshIconPreview();
            MarkDirty();
            string message = L.T("Creator.ResourcePackStudio.Status.ItemExtracted", "已提取 {0}：写入 {1} 个文件", entry.Id, result.Added);
            SetStatus(message);
            Shell.Toast(L.T("Creator.ResourcePackStudio.Toast.ItemExtracted", "已提取 {0}（{1} 个文件）", entry.Id, result.Added));
        }
        catch (Exception ex)
        {
            string message = L.T("Creator.ResourcePackStudio.Status.ExtractFailed", "提取失败：{0}", ex.Message);
            SetStatus(message);
            Shell.Toast(message);
        }
    }

    private void EditSelectedItemInCanvas()
    {
        if (_busy || _catalog is null || _selectedItem is null || !_selectedItem.HasTexture)
        {
            return;
        }

        VanillaAssetEntry entry = _selectedItem;
        try
        {
            ResourcePackImage image = _catalog.ReadImage(entry.TexturePath);
            _pixelCanvas.SetImage(image);
            _canvasPathBox.Text = entry.TexturePath;
            UpdateCanvasInfo();
            UpdateCanvasSizeButtons();
            SelectTab(0);
            SetStatus(L.T("Creator.ResourcePackStudio.Status.ItemOpenedCanvas", "已在画板打开：{0}（{1} × {2}）", entry.Id, image.Width, image.Height));
        }
        catch (Exception ex)
        {
            string message = L.T("Creator.ResourcePackStudio.Status.TextureOpenFailed", "无法打开贴图 {0}：{1}", entry.Id, ex.Message);
            SetStatus(message);
            Shell.Toast(message);
        }
    }

    // ---------------- 原版解包 ----------------

    private Control BuildUnpackTab()
    {
        var panel = new StackPanel { Spacing = 10, Margin = new Thickness(14, 8, 14, 14) };

        var header = new StackPanel { Spacing = 2 };
        header.Children.Add(new TextBlock
        {
            Text = L.T("Creator.ResourcePackStudio.Unpack.Title", "从游戏本体解包"),
            FontSize = 13,
            FontWeight = FontWeight.Bold,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
        });
        header.Children.Add(new TextBlock
        {
            Text = L.T("Creator.ResourcePackStudio.Unpack.Hint", "直接从所选版本的 client jar 读取原版贴图、模型与语言文件，写入当前资源包。"),
            FontSize = 11.5,
            Foreground = ThemeTokens.Brush("NekoDimBrush"),
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(header);

        _unpackJarCombo = new ComboBox
        {
            Height = 32,
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        _unpackJarCombo.SelectionChanged += async (_, _) => await OnUnpackJarChangedAsync();
        _unpackJarPickButton = new Button
        {
            Classes = { "ghost", "small" },
            Height = 32,
            Padding = new Thickness(10, 0),
            FontSize = 11.5,
            Content = L.T("Creator.ResourcePackStudio.Items.PickJar", "选择 jar…"),
        };
        _unpackJarPickButton.Click += async (_, _) => await PickJarFileAsync();
        var jarRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8,
        };
        jarRow.Children.Add(_unpackJarCombo);
        Grid.SetColumn(_unpackJarPickButton, 1);
        jarRow.Children.Add(_unpackJarPickButton);
        panel.Children.Add(jarRow);

        var options = new StackPanel { Spacing = 6 };
        _unpackItemTextures = MakeOptionCheck(L.T("Creator.ResourcePackStudio.Unpack.ItemTexturesPlain", "物品贴图"), true);
        _unpackItemModels = MakeOptionCheck(L.T("Creator.ResourcePackStudio.Unpack.ItemModelsPlain", "物品模型"), true);
        _unpackBlockTextures = MakeOptionCheck(L.T("Creator.ResourcePackStudio.Unpack.BlockTexturesPlain", "方块贴图"), false);
        _unpackBlockModels = MakeOptionCheck(L.T("Creator.ResourcePackStudio.Unpack.BlockModelsPlain", "方块模型"), false);
        _unpackLang = MakeOptionCheck(L.T("Creator.ResourcePackStudio.Unpack.LanguagePlain", "语言文件（zh_cn、en_us）"), false);
        _unpackReferenced = MakeOptionCheck(L.T("Creator.ResourcePackStudio.Unpack.IncludeReferenced", "同时补齐模型引用的贴图"), true);
        options.Children.Add(_unpackItemTextures);
        options.Children.Add(_unpackItemModels);
        options.Children.Add(_unpackBlockTextures);
        options.Children.Add(_unpackBlockModels);
        options.Children.Add(_unpackLang);
        options.Children.Add(_unpackReferenced);
        panel.Children.Add(new Border
        {
            Classes = { "card-soft" },
            Padding = new Thickness(12, 10),
            Child = options,
        });

        _unpackLimitCombo = new ComboBox
        {
            Height = 32,
            Width = 104,
            FontSize = 12,
            ItemsSource = new[] { "200", "500", "1000", "2000" },
            SelectedIndex = 2,
        };
        var limitRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*"),
            ColumnSpacing = 8,
        };
        limitRow.Children.Add(new TextBlock
        {
            Text = L.T("Creator.ResourcePackStudio.Unpack.Limit", "单次提取上限"),
            FontSize = 12,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        Grid.SetColumn(_unpackLimitCombo, 1);
        limitRow.Children.Add(_unpackLimitCombo);
        limitRow.Children.Add(new TextBlock
        {
            Text = L.T("Creator.ResourcePackStudio.Unpack.LimitHint", "超出上限时只写入前 N 个文件"),
            FontSize = 11,
            Foreground = ThemeTokens.Brush("NekoDimBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        });
        Grid.SetColumn(limitRow.Children[2], 2);
        panel.Children.Add(limitRow);

        _unpackButton = new Button
        {
            Classes = { "primary" },
            Height = 34,
            Padding = new Thickness(16, 0),
            Content = MakeIconText("IconDownload", L.T("Creator.ResourcePackStudio.Unpack.Run", "解包到当前资源包")),
            HorizontalAlignment = HorizontalAlignment.Left,
            IsEnabled = false,
        };
        _unpackButton.Click += async (_, _) => await RunUnpackAsync();

        _unpackProgress = new ProgressBar
        {
            Height = 4,
            Minimum = 0,
            Maximum = 1000,
            Value = 0,
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false,
        };
        var actionRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,10,*"),
        };
        actionRow.Children.Add(_unpackButton);
        Grid.SetColumn(_unpackProgress, 2);
        actionRow.Children.Add(_unpackProgress);
        panel.Children.Add(actionRow);

        _unpackStatus = new TextBlock
        {
            Text = L.T("Creator.ResourcePackStudio.Unpack.Ready", "选择要解包的内容后点击「解包到当前资源包」。"),
            FontSize = 11.5,
            Foreground = ThemeTokens.Brush("NekoDimBrush"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17,
        };
        panel.Children.Add(_unpackStatus);

        _unpackTab = new Grid();
        _unpackTab.Children.Add(new ScrollViewer
        {
            Content = panel,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        });
        UpdateUnpackCounts();
        return _unpackTab;
    }

    private CheckBox MakeOptionCheck(string text, bool isChecked)
    {
        var check = new CheckBox
        {
            Content = text,
            IsChecked = isChecked,
            FontSize = 12.5,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
            Padding = new Thickness(0),
            MinHeight = 0,
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        SelectionControlAssist.SetSize(check, 16);
        check.Click += (_, _) => UpdateUnpackActionState();
        return check;
    }

    private VanillaAssetKind SelectedUnpackCategories()
    {
        VanillaAssetKind categories = VanillaAssetKind.None;
        if (_unpackItemTextures?.IsChecked == true)
        {
            categories |= VanillaAssetKind.ItemTexture;
        }

        if (_unpackItemModels?.IsChecked == true)
        {
            categories |= VanillaAssetKind.ItemModel;
        }

        if (_unpackBlockTextures?.IsChecked == true)
        {
            categories |= VanillaAssetKind.BlockTexture;
        }

        if (_unpackBlockModels?.IsChecked == true)
        {
            categories |= VanillaAssetKind.BlockModel;
        }

        if (_unpackLang?.IsChecked == true)
        {
            categories |= VanillaAssetKind.Language;
        }

        return categories;
    }

    private static bool HasSelectedContent(VanillaCatalog catalog, VanillaAssetKind categories)
    {
        if ((categories & VanillaAssetKind.ItemTexture) != 0 && catalog.ItemTextureCount > 0)
        {
            return true;
        }

        if ((categories & VanillaAssetKind.ItemModel) != 0 && catalog.ItemModelCount > 0)
        {
            return true;
        }

        if ((categories & VanillaAssetKind.BlockTexture) != 0 && catalog.BlockTextureCount > 0)
        {
            return true;
        }

        if ((categories & VanillaAssetKind.BlockModel) != 0 && catalog.BlockModelCount > 0)
        {
            return true;
        }

        return (categories & VanillaAssetKind.Language) != 0 && catalog.CountFor(VanillaAssetKind.Language) > 0;
    }

    private void UpdateUnpackCounts()
    {
        if (_unpackItemTextures is null)
        {
            return;
        }

        if (_catalog is null)
        {
            _unpackItemTextures.Content = L.T("Creator.ResourcePackStudio.Unpack.ItemTexturesPlain", "物品贴图");
            _unpackItemModels.Content = L.T("Creator.ResourcePackStudio.Unpack.ItemModelsPlain", "物品模型");
            _unpackBlockTextures.Content = L.T("Creator.ResourcePackStudio.Unpack.BlockTexturesPlain", "方块贴图");
            _unpackBlockModels.Content = L.T("Creator.ResourcePackStudio.Unpack.BlockModelsPlain", "方块模型");
            _unpackLang.Content = L.T("Creator.ResourcePackStudio.Unpack.LanguagePlain", "语言文件（zh_cn、en_us）");
        }
        else
        {
            _unpackItemTextures.Content = L.T("Creator.ResourcePackStudio.Unpack.ItemTextures", "物品贴图（{0} 张）", _catalog.ItemTextureCount);
            _unpackItemModels.Content = L.T("Creator.ResourcePackStudio.Unpack.ItemModels", "物品模型（{0} 个）", _catalog.ItemModelCount);
            _unpackBlockTextures.Content = L.T("Creator.ResourcePackStudio.Unpack.BlockTextures", "方块贴图（{0} 张）", _catalog.BlockTextureCount);
            _unpackBlockModels.Content = L.T("Creator.ResourcePackStudio.Unpack.BlockModels", "方块模型（{0} 个）", _catalog.BlockModelCount);
            _unpackLang.Content = L.T("Creator.ResourcePackStudio.Unpack.Language", "语言文件（{0} 个）", _catalog.CountFor(VanillaAssetKind.Language));
        }

        UpdateUnpackActionState();
    }

    private void UpdateUnpackActionState()
    {
        if (_unpackButton is null)
        {
            return;
        }

        bool hasCatalog = _catalog is not null;
        bool available = !_busy && hasCatalog;
        _unpackItemTextures.IsEnabled = available;
        _unpackItemModels.IsEnabled = available;
        _unpackBlockTextures.IsEnabled = available;
        _unpackBlockModels.IsEnabled = available;
        _unpackLang.IsEnabled = available && _catalog!.CountFor(VanillaAssetKind.Language) > 0;
        _unpackReferenced.IsEnabled = available;
        _unpackLimitCombo.IsEnabled = available;
        VanillaAssetKind categories = SelectedUnpackCategories();
        _unpackButton.IsEnabled = available && categories != VanillaAssetKind.None && HasSelectedContent(_catalog!, categories);
    }

    private async Task RunUnpackAsync()
    {
        if (_busy || _catalog is null)
        {
            return;
        }

        VanillaAssetKind categories = SelectedUnpackCategories();
        if (categories == VanillaAssetKind.None)
        {
            string need = L.T("Creator.ResourcePackStudio.Unpack.NeedCategory", "请至少勾选一类要解包的内容");
            _unpackStatus.Text = need;
            SetStatus(need);
            return;
        }

        int limit = _unpackLimits[Math.Clamp(_unpackLimitCombo.SelectedIndex, 0, _unpackLimits.Length - 1)];
        bool includeReferenced = _unpackReferenced.IsChecked == true;
        VanillaCatalog catalog = _catalog;
        ResourcePackProject project = _project;
        _busy = true;
        UpdateBusyUi();
        _unpackProgress.IsVisible = true;
        _unpackProgress.Maximum = limit;
        _unpackProgress.Value = 0;
        _unpackStatus.Text = L.T("Creator.ResourcePackStudio.Unpack.Running", "正在解包…");
        SetStatus(L.T("Creator.ResourcePackStudio.Unpack.Running", "正在解包…"));
        var progress = new Progress<int>(value => Dispatcher.UIThread.Post(() =>
        {
            _unpackProgress.Value = Math.Min(value, limit);
            _unpackStatus.Text = L.T("Creator.ResourcePackStudio.Unpack.Progress", "已写入 {0} 个文件…", value);
        }));

        try
        {
            VanillaExtractResult result = await Task.Run(() =>
                catalog.ExtractByCategories(project, categories, limit, includeReferenced, progress));
            RefreshFileList();
            RefreshInspector();
            RefreshIconPreview();
            MarkDirty();
            string summary = L.T(
                "Creator.ResourcePackStudio.Unpack.Done",
                "已写入 {0} 个文件（贴图 {1}，模型 {2}，语言 {3}）",
                result.Added,
                result.Textures,
                result.Models,
                result.LanguageFiles);
            if (result.Skipped > 0)
            {
                summary += L.T("Creator.ResourcePackStudio.Unpack.Skipped", "，跳过 {0} 个", result.Skipped);
            }

            if (result.Truncated)
            {
                summary += L.T("Creator.ResourcePackStudio.Unpack.Truncated", "（达到提取上限，已截断）");
            }

            _unpackStatus.Text = summary;
            SetStatus(summary);
            Shell.Toast(L.T("Creator.ResourcePackStudio.Toast.Unpacked", "解包完成：写入 {0} 个文件", result.Added));
            Log("INFO", $"创作中心解包原版资源：{catalog.JarPath}（写入 {result.Added} 个文件）");
        }
        catch (Exception ex)
        {
            string message = L.T("Creator.ResourcePackStudio.Unpack.Failed", "解包失败：{0}", ex.Message);
            _unpackStatus.Text = message;
            SetStatus(message);
            Shell.Toast(message);
            Log("ERROR", "创作中心解包原版资源失败：" + ex.Message);
        }
        finally
        {
            _busy = false;
            _unpackProgress.IsVisible = false;
            UpdateBusyUi();
            UpdateUnpackActionState();
        }
    }
}
