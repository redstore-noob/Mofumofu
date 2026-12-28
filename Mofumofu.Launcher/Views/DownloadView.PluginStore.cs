using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using MofuCore.Tools;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Plugins;
using NekoUI.Controls;
using NekoUI.Ripple;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

public partial class DownloadView
{
    private const string ExtensionDocsUrl =
        "https://github.com/redstore-noob/Mofumofu/blob/main/docs/Extension_Guide/5.%E5%9F%BA%E4%BA%8EGithub%E4%BB%93%E5%BA%93%E7%9A%84%E9%95%9C%E5%83%8F.md";

    private CancellationTokenSource? _extensionCts;
    private readonly List<PluginSourceResult> _extensionSources = new();
    private readonly Dictionary<string, string> _extensionSourceErrors = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string?> _extensionFilterValues = new();
    private bool _extensionFilterUpdating;
    private bool _extensionLoading;
    private PluginStoreEntry? _extensionDetailEntry;

    private sealed class ExtensionInstallState
    {
        public bool Running;
        public double Percent;
        public readonly List<ProgressBar> Bars = new();
    }

    private readonly Dictionary<string, ExtensionInstallState> _extensionInstallStates = new(StringComparer.OrdinalIgnoreCase);

    private void InitializeExtensionPanel()
    {
        ExtensionInstallTabItem.Header = L.T("Download.Extension.TabInstall", "安装");
        ExtensionSourceSettingsTabItem.Header = L.T("Download.Extension.TabSources", "插件镜像源");
        ExtensionHeaderTitle.Text = L.T("Download.Extension.SourceSettingsTitle", "插件镜像源设置");
        ExtensionHeaderSubtitle.Text = L.T("Download.Extension.SourceSettingsSubtitle",
            "一个仓库就是一个插件源：添加仓库地址（或索引 JSON 直链）后即可搜索并安装其中的多个插件。每个源都可以单独设置展示图片与简介。");
        ExtensionHelpButtonText.Text = L.T("Download.Extension.HelpLink", "建源 / CI 说明");
        ExtensionExportTemplateText.Text = L.T("Download.Extension.ExportTemplate", "导出仓库模板");
        ExtensionRefreshButtonText.Text = L.T("Download.Extension.RefreshSources", "刷新源");
        ExtensionSearchBox.PlaceholderText = L.T("Download.Extension.SearchPlaceholder", "搜索插件名称、ID、作者或标签…");
        ExtensionSourceFilterLabel.Text = L.T("Download.Extension.SourceFilterLabel", "插件源：");
        ExtensionOnlyUpdatesBox.Content = L.T("Download.Extension.OnlyUpdates", "只看可更新");
        ExtensionSourcesLabel.Text = L.T("Download.Extension.SourcesLabel", "已添加的插件源");
        ExtensionDetailOpenRepoText.Text = L.T("Download.Extension.OpenSourceRepo", "查看来源仓库");
        ExtensionDetailAboutTitle.Text = L.T("Download.Extension.AboutTitle", "插件简介");
        ExtensionDetailNotesTitle.Text = L.T("Download.Extension.NotesTitle", "更新日志 / 说明");
        ExtensionDetailFactsTitle.Text = L.T("Download.Extension.FactsTitle", "插件信息");
        ExtensionDetailSourceTitle.Text = L.T("Download.Extension.SourceCardTitle", "来源插件源");
        ExtensionDetailAuthorLabel.Text = L.T("Download.Extension.FactAuthor", "作者");
        ExtensionDetailVersionLabel.Text = L.T("Download.Extension.FactVersion", "版本");
        ExtensionDetailSizeLabel.Text = L.T("Download.Extension.FactSize", "大小");
        ExtensionDetailProgressBar.IsVisible = false;
        RebuildExtensionFilterItems();
    }

    private void OnExtensionSubTabChanged(object? sender, SelectionChangedEventArgs e)
    {
        // NekoTabControl 在 InitializeComponent 填充时即触发 SelectionChanged，此时命名字段可能尚未赋值。
        if (ExtensionInstallView is null || ExtensionSourcesView is null) return;
        bool install = ExtensionSubTabs.SelectedIndex <= 0;
        ExtensionInstallView.IsVisible = install;
        ExtensionSourcesView.IsVisible = !install;
        if (!install) RenderExtensionRepos();
    }

    // ── 插件源自定义展示（显示名称 / 图片 / 简介）────────────────────────────

    private static string NormalizeSourceKey(string url) => (url ?? string.Empty).Trim().TrimEnd('/');

    private static PluginSourceCustomEntry? GetSourceCustom(string sourceUrl)
    {
        string key = NormalizeSourceKey(sourceUrl);
        return LocalSettings.Current.PluginSourceCustoms?.FirstOrDefault(c =>
            string.Equals(NormalizeSourceKey(c.Url), key, StringComparison.OrdinalIgnoreCase));
    }

    internal void ApplySourceCustomization(string sourceUrl, string displayName, string iconUrl, string description)
    {
        LocalSettings.Current.PluginSourceCustoms ??= new List<PluginSourceCustomEntry>();
        var list = LocalSettings.Current.PluginSourceCustoms;
        string key = NormalizeSourceKey(sourceUrl);
        var existing = GetSourceCustom(sourceUrl);

        bool empty = string.IsNullOrWhiteSpace(displayName) &&
                     string.IsNullOrWhiteSpace(iconUrl) &&
                     string.IsNullOrWhiteSpace(description);
        if (empty)
        {
            if (existing is not null) list.Remove(existing);
        }
        else if (existing is not null)
        {
            existing.DisplayName = displayName.Trim();
            existing.IconUrl = iconUrl.Trim();
            existing.Description = description.Trim();
        }
        else
        {
            list.Add(new PluginSourceCustomEntry
            {
                Url = sourceUrl,
                DisplayName = displayName.Trim(),
                IconUrl = iconUrl.Trim(),
                Description = description.Trim(),
            });
        }

        LocalSettings.Save();
        RenderExtensionRepos();
        RebuildExtensionFilterItems();
        RenderExtensionEntries();
        if (_extensionDetailEntry is not null && ExtensionDetailPanel.IsVisible)
            PopulateExtensionDetailSource(_extensionDetailEntry);
    }

    private string GetSourceDisplayTitle(string sourceUrl, string fallback)
    {
        var custom = GetSourceCustom(sourceUrl);
        if (!string.IsNullOrWhiteSpace(custom?.DisplayName)) return custom.DisplayName.Trim();
        return string.IsNullOrWhiteSpace(fallback) ? sourceUrl : fallback;
    }

    private string? GetSourceEffectiveIcon(PluginSourceResult? loaded, string sourceUrl)
    {
        var custom = GetSourceCustom(sourceUrl);
        if (!string.IsNullOrWhiteSpace(custom?.IconUrl)) return custom.IconUrl.Trim();
        return loaded?.IconUrl;
    }

    private string GetSourceEffectiveDescription(PluginSourceResult? loaded, string sourceUrl)
    {
        var custom = GetSourceCustom(sourceUrl);
        if (!string.IsNullOrWhiteSpace(custom?.Description)) return custom.Description.Trim();
        return loaded?.Description ?? string.Empty;
    }

    private PluginSourceResult? FindLoadedSourceForEntry(PluginStoreEntry entry) =>
        _extensionSources.FirstOrDefault(s =>
            string.Equals(s.SourceUrl, entry.SourceUrl, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(s.SourceUrl, entry.RepoUrl, StringComparison.OrdinalIgnoreCase));

    private string GetEntrySourceDisplayTitle(PluginStoreEntry entry)
    {
        var loaded = FindLoadedSourceForEntry(entry);
        string sourceUrl = loaded?.SourceUrl ?? entry.SourceUrl;
        string fallback = !string.IsNullOrWhiteSpace(loaded?.Title) ? loaded!.Title : entry.SourceTitle;
        return GetSourceDisplayTitle(sourceUrl, fallback);
    }

    private string? GetEntrySourceIcon(PluginStoreEntry entry)
    {
        var loaded = FindLoadedSourceForEntry(entry);
        string sourceUrl = loaded?.SourceUrl ?? entry.SourceUrl;
        return GetSourceEffectiveIcon(loaded, sourceUrl);
    }

    // ── 镜像源列表（设置标签页）─────────────────────────────────────────────

    private void RenderExtensionRepos()
    {
        ExtensionRepoList.Children.Clear();
        int totalPlugins = _extensionSources.Sum(s => s.Entries.Count);
        ExtensionSourceSummaryText.Text = LocalSettings.Current.PluginRepos.Count == 0
            ? string.Empty
            : L.T("Download.Extension.SourceSummary", "{0} 个源 · 共 {1} 个插件",
                LocalSettings.Current.PluginRepos.Count, totalPlugins);

        foreach (string repo in LocalSettings.Current.PluginRepos)
        {
            ExtensionRepoList.Children.Add(BuildSourceRow(repo));
        }
    }

    private Control BuildSourceRow(string repo)
    {
        var reference = PluginStore.ParseRepo(repo);
        string slug = reference?.Slug ?? repo;
        string hostName = reference?.HostName ?? "GitHub";
        PluginSourceResult? loaded = _extensionSources.FirstOrDefault(s =>
            string.Equals(s.SourceUrl, repo, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(s.SourceUrl, reference?.HomeUrl, StringComparison.OrdinalIgnoreCase));
        bool failed = _extensionSourceErrors.TryGetValue(repo, out string? errorText);

        string title = GetSourceDisplayTitle(repo, loaded?.Title ?? slug);
        string description = GetSourceEffectiveDescription(loaded, repo);
        string statusText;
        string statusBrush = "NekoMutedBrush";
        if (failed)
        {
            statusText = L.T("Download.Extension.SourceFailedShort", "读取失败：{0}", errorText);
            statusBrush = "NekoDangerBrush";
        }
        else if (loaded is not null)
        {
            statusText = loaded.IsIndex
                ? L.T("Download.Extension.IndexModeStatus", "索引源 · {0} 个插件", loaded.Entries.Count)
                : L.T("Download.Extension.ReleaseModeStatus", "Release 源 · {0} 个安装包", loaded.Entries.Count);
        }
        else
        {
            statusText = L.T("Download.Extension.Loading", "正在读取插件源索引…");
        }

        var outer = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            ColumnSpacing = 12,
            Margin = new Thickness(0, 2),
        };

        var iconHost = new Border
        {
            Width = 44,
            Height = 44,
            CornerRadius = UiShapes.Chip,
            Background = ThemeTokens.Brush("NekoFieldBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            ClipToBounds = true,
        };
        var iconFallback = new IconParkIcon
        {
            Kind = "IconNetwork",
            Width = 20,
            Height = 20,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var iconImage = new Image { Width = 44, Height = 44, Stretch = Stretch.UniformToFill };
        var iconGrid = new Grid();
        iconGrid.Children.Add(iconFallback);
        iconGrid.Children.Add(iconImage);
        iconHost.Child = iconGrid;
        SetImageSourceAsync(GetSourceEffectiveIcon(loaded, repo), iconImage, iconFallback);
        outer.Children.Add(iconHost);

        var info = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        titleRow.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 13.5,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        titleRow.Children.Add(BuildChip(hostName, HostBrushOf(hostName), HostSoftBrushOf(hostName)));
        info.Children.Add(titleRow);

        // 仓库 slug 始终可见（便于识别源的真实地址，同时满足原审计用例断言）。
        info.Children.Add(new TextBlock
        {
            Text = description.Length > 0 ? $"{slug} · {description}" : slug,
            Classes = { "caption" },
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
        });
        info.Children.Add(new TextBlock
        {
            Text = statusText,
            FontSize = 11,
            Foreground = ThemeTokens.Brush(statusBrush),
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 1,
        });
        Grid.SetColumn(info, 1);
        outer.Children.Add(info);
        ToolTip.SetTip(outer, failed ? errorText : repo);

        string captured = repo;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        if (failed)
        {
            var retry = new Button
            {
                Content = L.T("Download.Extension.Retry", "重试"),
                Classes = { "ghost" },
                Height = 30,
                Padding = new Thickness(10, 0),
            };
            retry.Click += (_, _) => _ = RefreshExtensionEntriesAsync(forceRefresh: true);
            actions.Children.Add(retry);
        }

        var edit = new Button
        {
            Content = L.T("Download.Extension.EditSource", "编辑"),
            Classes = { "ghost" },
            Height = 30,
            Padding = new Thickness(12, 0),
        };
        edit.Click += (_, _) => OpenSourceEditDialog(captured);
        actions.Children.Add(edit);

        var remove = new Button
        {
            Content = L.T("Download.Extension.Remove", "移除"),
            Classes = { "ghost" },
            Height = 30,
            Padding = new Thickness(10, 0),
        };
        remove.Click += (_, _) =>
        {
            LocalSettings.Current.PluginRepos.Remove(captured);
            LocalSettings.Save();
            _extensionSources.RemoveAll(s =>
                string.Equals(s.SourceUrl, captured, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s.SourceUrl, reference?.HomeUrl, StringComparison.OrdinalIgnoreCase));
            _extensionSourceErrors.Remove(captured);
            _ = RefreshExtensionEntriesAsync();
        };
        actions.Children.Add(remove);
        Grid.SetColumn(actions, 2);
        outer.Children.Add(actions);

        return new Border
        {
            Classes = { "card-soft" },
            CornerRadius = UiShapes.Card,
            Padding = new Thickness(12, 10),
            Child = outer,
        };
    }

    private void OpenSourceEditDialog(string sourceUrl)
    {
        var loaded = _extensionSources.FirstOrDefault(s =>
            string.Equals(s.SourceUrl, sourceUrl, StringComparison.OrdinalIgnoreCase));
        var existing = GetSourceCustom(sourceUrl);

        string defaultIcon = loaded?.IconUrl ?? string.Empty;
        string defaultDesc = loaded?.Description ?? string.Empty;
        var content = MofuDialog.Stack(520);

        var nameBox = MofuDialog.Input(existing?.DisplayName ?? string.Empty,
            L.T("Download.Extension.EditNameHint", "留空则使用索引/仓库名称"));
        var iconBox = MofuDialog.Input(existing?.IconUrl ?? string.Empty,
            L.T("Download.Extension.EditIconHint", "图片 HTTPS 地址或本地图片路径，留空用源自带图标"));

        var previewBorder = new Border
        {
            Width = 56,
            Height = 56,
            CornerRadius = UiShapes.Chip,
            Background = ThemeTokens.Brush("NekoFieldBrush"),
            ClipToBounds = true,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var previewFallback = new IconParkIcon
        {
            Kind = "IconNetwork",
            Width = 24,
            Height = 24,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var previewImage = new Image { Width = 56, Height = 56, Stretch = Stretch.UniformToFill };
        var previewGrid = new Grid();
        previewGrid.Children.Add(previewFallback);
        previewGrid.Children.Add(previewImage);
        previewBorder.Child = previewGrid;

        void RefreshPreview() => SetImageSourceAsync(
            string.IsNullOrWhiteSpace(iconBox.Text) ? defaultIcon : iconBox.Text.Trim(),
            previewImage, previewFallback);

        iconBox.TextChanged += (_, _) => RefreshPreview();
        RefreshPreview();

        var pickButton = new Button
        {
            Content = L.T("Download.Extension.PickImage", "选择图片…"),
            Classes = { "ghost" },
            Height = 34,
            Padding = new Thickness(12, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        pickButton.Click += (_, _) => _ = PickSourceImageAsync(iconBox);

        var iconRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 10 };
        iconRow.Children.Add(previewBorder);
        Grid.SetColumn(iconBox, 1);
        iconBox.VerticalAlignment = VerticalAlignment.Center;
        iconRow.Children.Add(iconBox);
        Grid.SetColumn(pickButton, 2);
        iconRow.Children.Add(pickButton);

        var descBox = MofuDialog.Input(existing?.Description ?? string.Empty,
            L.T("Download.Extension.EditDescHint", "自定义这个插件源显示的简介（留空则使用索引简介）"));
        descBox.AcceptsReturn = true;
        descBox.TextWrapping = TextWrapping.Wrap;
        descBox.MinHeight = 84;

        content.Children.Add(MofuDialog.Label(L.T("Download.Extension.EditDialogHint", "自定义此插件源在列表中展示的名称、图片与简介。")));
        content.Children.Add(MofuDialog.Field(L.T("Download.Extension.EditNameLabel", "显示名称（备注名）"), nameBox));
        content.Children.Add(MofuDialog.Field(L.T("Download.Extension.EditIconLabel", "展示图片"), iconRow));
        content.Children.Add(MofuDialog.Field(L.T("Download.Extension.EditDescLabel", "源简介"), descBox));

        var resetButton = MofuDialog.Secondary(L.T("Download.Extension.ResetCustom", "恢复默认"), () =>
        {
            nameBox.Text = string.Empty;
            iconBox.Text = string.Empty;
            descBox.Text = string.Empty;
        });
        var cancelButton = MofuDialog.Cancel(L.T("Common.Cancel", "取消"), () => MofuDialog.Close(content));
        var saveButton = MofuDialog.Primary(L.T("Common.Save", "保存"), () =>
        {
            ApplySourceCustomization(sourceUrl, nameBox.Text ?? string.Empty, iconBox.Text ?? string.Empty, descBox.Text ?? string.Empty);
            MofuDialog.Close(content);
        });

        content.Children.Add(MofuDialog.Footer(resetButton, cancelButton, saveButton));
        Shell.Dialog(content, L.T("Download.Extension.EditDialogTitle", "设置插件源展示信息"), ExtensionRepoList);
    }

    private async Task PickSourceImageAsync(TextBox targetBox)
    {
        IStorageProvider? storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null) return;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L.T("Download.Extension.PickImageTitle", "选择插件源展示图片"),
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType(L.T("Download.Extension.ImageFiles", "图片文件 (*.png;*.jpg;*.jpeg;*.webp)"))
                {
                    Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp"],
                },
            ],
        });
        if (files.Count > 0) targetBox.Text = files[0].Path.LocalPath;
    }

    // ── 添加 / 刷新源 ───────────────────────────────────────────────────────

    private void OnExtensionRepoAddClick(object? sender, RoutedEventArgs e)
    {
        string raw = (ExtensionRepoBox.Text ?? string.Empty).Trim();
        string normalizedToSave;
        if (PluginStore.IsDirectIndexUrl(raw))
        {
            normalizedToSave = raw;
        }
        else
        {
            var reference = PluginStore.ParseRepo(raw);
            if (reference is null)
            {
                Shell.Toast(L.T("Download.Extension.BadRepo",
                    "无法识别的仓库地址，试试 github.com / gitee.com / gitcode.com 的仓库链接或索引 JSON 直链"));
                return;
            }
            normalizedToSave = reference.HomeUrl;
        }

        if (LocalSettings.Current.PluginRepos.Any(existing =>
                string.Equals(existing, normalizedToSave, StringComparison.OrdinalIgnoreCase) ||
                PluginStore.ParseRepo(existing)?.HomeUrl.Equals(normalizedToSave, StringComparison.OrdinalIgnoreCase) == true))
        {
            Shell.Toast(L.T("Download.Extension.Duplicate", "这个仓库已经添加过了"));
            return;
        }

        LocalSettings.Current.PluginRepos.Add(normalizedToSave);
        LocalSettings.Save();
        ExtensionRepoBox.Text = string.Empty;
        _ = RefreshExtensionEntriesAsync(forceRefresh: true);
    }

    private void OnExtensionHelpClick(object? sender, RoutedEventArgs e) =>
        OpenLinkBrowser.TryOpen(ExtensionDocsUrl, out _);

    internal IReadOnlyList<string> ExportMirrorTemplateTo(string directory) =>
        PluginSourceTemplateExporter.ExportTo(directory);

    private async void OnExtensionExportTemplateClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            IStorageProvider? storage = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (storage is null) return;
            var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = L.T("Download.Extension.ExportPickTitle", "选择导出插件源仓库模板的空文件夹"),
                AllowMultiple = false,
            });
            if (folders.Count == 0) return;
            string path = folders[0].Path.LocalPath;
            IReadOnlyList<string> written = ExportMirrorTemplateTo(path);
            Shell.Toast(L.T("Download.Extension.ExportDone", "已导出镜像源仓库模板（{0} 个文件）到：{1}", written.Count, path));
        }
        catch (Exception error)
        {
            Shell.Toast(L.T("Download.Extension.ExportFailed", "导出模板失败：{0}", error.Message));
        }
    }

    private void OnExtensionRefreshClick(object? sender, RoutedEventArgs e) =>
        _ = RefreshExtensionEntriesAsync(forceRefresh: true);

    private void OnExtensionSearchTextChanged(object? sender, TextChangedEventArgs e) => RenderExtensionEntries();

    private void OnExtensionSourceFilterChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_extensionFilterUpdating) return;
        RenderExtensionEntries();
    }

    private void OnExtensionOnlyUpdatesChanged(object? sender, RoutedEventArgs e) => RenderExtensionEntries();

    private void RebuildExtensionFilterItems()
    {
        string? previous = ExtensionSourceFilterBox.SelectedIndex >= 0 &&
                           ExtensionSourceFilterBox.SelectedIndex < _extensionFilterValues.Count
            ? _extensionFilterValues[ExtensionSourceFilterBox.SelectedIndex]
            : null;

        _extensionFilterUpdating = true;
        try
        {
            var labels = new List<string> { L.T("Download.Extension.AllSources", "全部插件源") };
            _extensionFilterValues.Clear();
            _extensionFilterValues.Add(null);
            foreach (var source in _extensionSources)
            {
                labels.Add(GetSourceDisplayTitle(source.SourceUrl, source.Title));
                _extensionFilterValues.Add(source.SourceUrl);
            }

            ExtensionSourceFilterBox.ItemsSource = labels;
            int selected = previous is null ? 0 : _extensionFilterValues.IndexOf(previous);
            ExtensionSourceFilterBox.SelectedIndex = selected >= 0 ? selected : 0;
        }
        finally
        {
            _extensionFilterUpdating = false;
        }
    }

    private async Task RefreshExtensionEntriesAsync(bool forceRefresh = false)
    {
        if (!_active) return;
        CancelCts(ref _extensionCts);
        _extensionCts = new CancellationTokenSource();
        var token = _extensionCts.Token;
        SetRefreshButtonBusy(ExtensionRefreshButton, true);

        try
        {
            var repos = LocalSettings.Current.PluginRepos.ToList();
            RenderExtensionRepos();
            if (repos.Count == 0)
            {
                _extensionSources.Clear();
                _extensionSourceErrors.Clear();
                _extensionLoading = false;
                RebuildExtensionFilterItems();
                RenderExtensionEntries();
                return;
            }

            _extensionLoading = true;
            if (forceRefresh || _extensionSources.Count == 0)
            {
                PopulateSkeletonPanel(ExtensionEntryList, 6, "skeleton");
            }

            var results = await Task.WhenAll(repos.Select(async repo =>
            {
                try
                {
                    PluginSourceResult result = await PluginStore.FetchSourceAsync(repo, forceRefresh, token);
                    return (Repo: repo, Result: result, Error: (string?)null);
                }
                catch (Exception error)
                {
                    return (Repo: repo, Result: (PluginSourceResult?)null, Error: error.Message);
                }
            }));

            if (token.IsCancellationRequested) return;

            _extensionLoading = false;
            _extensionSources.Clear();
            _extensionSourceErrors.Clear();
            foreach (string repo in repos)
            {
                var match = results.FirstOrDefault(r => string.Equals(r.Repo, repo, StringComparison.Ordinal));
                if (match.Result is not null) _extensionSources.Add(match.Result);
                else if (match.Error is not null) _extensionSourceErrors[repo] = match.Error;
            }

            RebuildExtensionFilterItems();
            RenderExtensionRepos();
            RenderExtensionEntries();
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                _extensionLoading = false;
                SetRefreshButtonBusy(ExtensionRefreshButton, false);
            }
        }
    }

    // ── 安装标签页：与资源下载一致的行列表（每个项展示来源）────────────────

    internal void SetExtensionSourcesForTests(IEnumerable<PluginSourceResult> sources)
    {
        _extensionSources.Clear();
        _extensionSources.AddRange(sources);
        _extensionSourceErrors.Clear();
        _extensionLoading = false;
        RebuildExtensionFilterItems();
        RenderExtensionRepos();
        RenderExtensionEntries();
    }

    private void RenderExtensionEntries()
    {
        ExtensionEntryList.Children.Clear();
        var repos = LocalSettings.Current.PluginRepos;
        if (repos.Count == 0)
        {
            ExtensionCountText.Text = string.Empty;
            ExtensionEntryList.Children.Add(new TextBlock
            {
                Text = L.T("Download.Extension.NoRepos", "先添加一个插件仓库（GitHub 仓库地址）。"),
                Classes = { "caption" },
                Margin = new Thickness(12, 16),
            });
            return;
        }

        string query = (ExtensionSearchBox.Text ?? string.Empty).Trim();
        int filterIndex = ExtensionSourceFilterBox.SelectedIndex;
        string? filterSource = filterIndex >= 0 && filterIndex < _extensionFilterValues.Count
            ? _extensionFilterValues[filterIndex]
            : null;
        bool onlyUpdates = ExtensionOnlyUpdatesBox.IsChecked == true;

        var matches = new List<PluginStoreEntry>();
        foreach (var source in _extensionSources)
        {
            if (filterSource is not null && string.Equals(source.SourceUrl, filterSource, StringComparison.OrdinalIgnoreCase) == false)
                continue;
            foreach (PluginStoreEntry entry in source.Entries)
            {
                if (matches.Any(existing => string.Equals(PluginStore.RepoId(existing), PluginStore.RepoId(entry), StringComparison.OrdinalIgnoreCase)))
                    continue;
                if (onlyUpdates && (PluginManager.ById(PluginStore.RepoId(entry)) is null || PluginStore.IsUpToDate(entry)))
                    continue;
                if (query.Length > 0 && !MatchesExtensionQuery(entry, query)) continue;
                matches.Add(entry);
            }
        }

        ExtensionCountText.Text = L.T("Download.Extension.CountLabel", "{0} 个插件", matches.Count);
        if (matches.Count == 0)
        {
            string emptyText;
            if (_extensionLoading && _extensionSources.Count == 0)
                emptyText = L.T("Download.Extension.Loading", "正在读取插件源索引…");
            else if (_extensionSources.Count == 0 && _extensionSourceErrors.Count > 0)
                emptyText = L.T("Download.Extension.AllSourcesFailed", "插件源暂时读取失败，请到「插件镜像源」标签页查看原因并重试。");
            else if (query.Length > 0 || filterSource is not null || onlyUpdates)
                emptyText = L.T("Download.Extension.NoMatches", "没有找到匹配的插件，换个关键词或调整筛选条件试试。");
            else
                emptyText = L.T("Download.Extension.EmptySource", "插件源里没有可显示的插件（请确认索引文件或 Release 中有 .nekoex）。");

            ExtensionEntryList.Children.Add(new TextBlock
            {
                Text = emptyText,
                Classes = { "caption" },
                Margin = new Thickness(12, 16),
                TextWrapping = TextWrapping.Wrap,
            });
            return;
        }

        foreach (PluginStoreEntry entry in matches)
        {
            ExtensionEntryList.Children.Add(BuildExtensionListRow(entry));
        }
    }

    private static bool MatchesExtensionQuery(PluginStoreEntry entry, string query)
    {
        string[] haystacks = [entry.Name, entry.PluginId, entry.Author, entry.Description, entry.RepoName, entry.SourceTitle];
        if (haystacks.Any(h => !string.IsNullOrWhiteSpace(h) && h.Contains(query, StringComparison.OrdinalIgnoreCase)))
            return true;
        return entry.Tags.Any(t => t.Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    private Control BuildExtensionListRow(PluginStoreEntry entry)
    {
        string id = PluginStore.RepoId(entry);
        bool installed = PluginManager.ById(id) is not null;
        bool upToDate = PluginStore.IsUpToDate(entry);
        bool canInstall = entry.AssetUrl is not null && (installed && upToDate) == false;
        _extensionInstallStates.TryGetValue(id, out ExtensionInstallState? installState);
        bool running = installState is { Running: true };

        string action = running
            ? L.T("Download.Extension.Downloading", "下载中…")
            : entry.AssetUrl is null
                ? L.T("Download.Extension.NoAsset", "无安装包")
                : installed && upToDate
                    ? L.T("Download.Extension.UpToDate", "已是最新")
                    : installed
                        ? L.T("Download.Extension.Update", "更新")
                        : L.T("Download.Extension.Install", "安装");

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 0 };
        var iconBorder = new Border
        {
            Width = 46,
            Height = 46,
            CornerRadius = UiShapes.Chip,
            Background = ThemeTokens.Brush("NekoFieldBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            ClipToBounds = true,
        };
        var iconFallback = new TextBlock
        {
            Text = entry.Name.Length > 0 ? entry.Name[..1].ToUpperInvariant() : "P",
            FontSize = 18,
            FontWeight = FontWeight.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
        };
        var iconImage = new Image { Width = 46, Height = 46, Stretch = Stretch.UniformToFill };
        var iconPanel = new Grid();
        iconPanel.Children.Add(iconFallback);
        iconPanel.Children.Add(iconImage);
        iconBorder.Child = iconPanel;
        SetImageSourceAsync(entry.IconUrl, iconImage, iconFallback);

        var info = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 10, 0) };
        var titleWrap = new WrapPanel { Orientation = Orientation.Horizontal };
        titleWrap.Children.Add(new TextBlock
        {
            Text = entry.Name,
            FontSize = 13.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
        });
        titleWrap.Children.Add(new TextBlock
        {
            Text = "v" + entry.Version,
            FontSize = 11,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
        });

        // 来源徽标：每个列表项都明确展示来自哪个插件源。
        var sourceChipText = new TextBlock
        {
            Text = GetEntrySourceDisplayTitle(entry),
            FontSize = 9.5,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeTokens.Brush("NekoAccentBrush"),
        };
        var sourceChip = new Border
        {
            Classes = { "resource-type-chip" },
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                Children =
                {
                    new IconParkIcon { Kind = "IconNetwork", Width = 11, Height = 11, VerticalAlignment = VerticalAlignment.Center },
                    sourceChipText,
                },
            },
        };
        ToolTip.SetTip(sourceChip, L.T("Download.Extension.SourceChipTip", "来源插件源：{0}", entry.SourceUrl));
        titleWrap.Children.Add(sourceChip);

        if (installed)
        {
            titleWrap.Children.Add(BuildChip(upToDate
                ? L.T("Download.Extension.InstalledChip", "已安装")
                : L.T("Download.Extension.InstalledOldChip", "已安装旧版"),
                "NekoSuccessBrush", "NekoSuccessSoftBrush"));
        }
        info.Children.Add(titleWrap);

        string summary = string.IsNullOrWhiteSpace(entry.Description) ? entry.Notes : entry.Description;
        info.Children.Add(new TextBlock
        {
            Text = summary.Replace("\r", " ").Replace("\n", " "),
            Classes = { "caption" },
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 2,
            LineHeight = 17,
        });

        string meta = string.IsNullOrWhiteSpace(entry.Author)
            ? entry.HostName
            : $"{entry.Author} · {entry.HostName}";
        if (entry.AssetSize > 0) meta += " · " + (entry.AssetSize / 1024.0 / 1024.0).ToString("0.0") + " MB";
        info.Children.Add(new TextBlock
        {
            Text = meta,
            FontSize = 10.5,
            Foreground = ThemeTokens.Brush("NekoDimBrush"),
        });
        Grid.SetColumn(info, 1);

        var rightStack = new StackPanel
        {
            Spacing = 5,
            Width = 118,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var buttonsRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
        var actionButton = new Button
        {
            Content = action,
            Classes = { canInstall && !running ? "primary" : "ghost" },
            Height = 30,
            MinWidth = 58,
            Padding = new Thickness(10, 0),
            IsEnabled = canInstall && !running,
        };
        actionButton.Click += (_, _) => _ = InstallExtensionEntryAsync(entry);
        buttonsRow.Children.Add(actionButton);

        var detailButton = new Button
        {
            Content = L.T("Download.Resource.Details", "详情"),
            Classes = { "ghost" },
            Height = 30,
            Padding = new Thickness(10, 0),
        };
        detailButton.Click += (_, _) => OpenExtensionDetail(entry);
        buttonsRow.Children.Add(detailButton);
        rightStack.Children.Add(buttonsRow);

        if (running && installState is not null)
        {
            var bar = new ProgressBar { Minimum = 0, Maximum = 100, Height = 3, Value = installState.Percent };
            installState.Bars.Add(bar);
            rightStack.Children.Add(bar);
        }
        Grid.SetColumn(rightStack, 2);

        grid.Children.Add(iconBorder);
        grid.Children.Add(info);
        grid.Children.Add(rightStack);

        var row = new RippleEffect
        {
            Classes = { "row" },
            Padding = new Thickness(10, 8),
            Margin = new Thickness(0, 1),
            Cursor = new Cursor(StandardCursorType.Hand),
            Content = grid,
        };
        row.AddHandler(InputElement.PointerPressedEvent, (_, args) =>
        {
            if (args.Source is Control control &&
                (control is Button || control.FindAncestorOfType<Button>() is not null)) return;
            OpenExtensionDetail(entry);
        }, RoutingStrategies.Bubble);
        return row;
    }

    // ── 插件详情页（复用 DownloadDetailPage）────────────────────────────────

    internal void OpenExtensionDetail(PluginStoreEntry entry)
    {
        _extensionDetailEntry = entry;
        ResourceDetailPanel.IsVisible = false;
        MinecraftInstallPanel.IsVisible = false;
        ExtensionDetailPanel.IsVisible = true;

        ExtensionDetailIcon.Source = null;
        ExtensionDetailIconFallback.Text = entry.Name.Length > 0 ? entry.Name[..1].ToUpperInvariant() : "P";
        SetImageSourceAsync(entry.IconUrl, ExtensionDetailIcon, ExtensionDetailIconFallback);
        ExtensionDetailTitleText.Text = entry.Name;
        ExtensionDetailVersionChip.Text = "v" + entry.Version;

        string meta = string.IsNullOrWhiteSpace(entry.Author) ? entry.HostName : $"{entry.Author} · {entry.HostName}";
        ExtensionDetailMetaText.Text = meta + (entry.AssetSize > 0 ? " · " + (entry.AssetSize / 1024.0 / 1024.0).ToString("0.0") + " MB" : "");
        ExtensionDetailSummaryLine.Text = string.IsNullOrWhiteSpace(entry.Description) ? string.Empty : entry.Description;
        ExtensionDetailOpenRepoButton.IsEnabled = !string.IsNullOrWhiteSpace(entry.RepoUrl);

        ExtensionDetailIdValue.Text = PluginStore.RepoId(entry);
        ExtensionDetailAuthorValue.Text = string.IsNullOrWhiteSpace(entry.Author) ? "—" : entry.Author;
        ExtensionDetailVersionValue.Text = entry.Version;
        ExtensionDetailApiValue.Text = string.IsNullOrWhiteSpace(entry.ApiVersion) ? "1.0.0" : entry.ApiVersion;
        ExtensionDetailSizeValue.Text = entry.AssetSize > 0 ? MemoryRead.FormatBytes(entry.AssetSize) : "—";
        string hash = entry.AssetDigest ?? string.Empty;
        if (hash.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) hash = hash[7..];
        ExtensionDetailHashValue.Text = hash.Length > 16 ? hash[..16] + "…" : (hash.Length > 0 ? hash : "—");
        if (hash.Length > 0) ToolTip.SetTip(ExtensionDetailHashValue, hash);

        string bodyText = string.IsNullOrWhiteSpace(entry.Body)
            ? (string.IsNullOrWhiteSpace(entry.Description) ? entry.Notes : entry.Description)
            : entry.Body;
        ExtensionDetailBodyHost.Content = string.IsNullOrWhiteSpace(bodyText)
            ? new TextBlock { Text = L.T("Download.Extension.NoDescription", "暂无详细简介。"), Classes = { "caption" } }
            : MofuMarkdown.Render(bodyText, document: true);

        bool hasNotes = string.IsNullOrWhiteSpace(entry.Notes) == false &&
                        !string.Equals(entry.Notes.Trim(), bodyText?.Trim(), StringComparison.Ordinal);
        ExtensionDetailNotesCard.IsVisible = hasNotes;
        ExtensionDetailNotesHost.Content = hasNotes ? MofuMarkdown.Render(entry.Notes, document: true) : null;

        PopulateExtensionDetailSource(entry);
        RefreshExtensionDetailInstallState();
        ShowDownloadDetailPage(entry.Name);
    }

    private void PopulateExtensionDetailSource(PluginStoreEntry entry)
    {
        ExtensionDetailSourceName.Text = GetEntrySourceDisplayTitle(entry);
        var loaded = FindLoadedSourceForEntry(entry);
        string desc = GetSourceEffectiveDescription(loaded, loaded?.SourceUrl ?? entry.SourceUrl);
        ExtensionDetailSourceDesc.Text = string.IsNullOrWhiteSpace(desc)
            ? entry.SourceUrl
            : desc;
        ToolTip.SetTip(ExtensionDetailSourceName, entry.SourceUrl);

        ExtensionDetailSourceIcon.Source = null;
        SetImageSourceAsync(GetEntrySourceIcon(entry), ExtensionDetailSourceIcon, null);

        ExtensionDetailTagsPanel.Children.Clear();
        foreach (string tag in entry.Tags)
        {
            ExtensionDetailTagsPanel.Children.Add(new Border
            {
                CornerRadius = UiShapes.Chip,
                Padding = new Thickness(7, 1),
                Margin = new Thickness(0, 2, 6, 2),
                Background = ThemeTokens.Brush("NekoFieldBrush"),
                Child = new TextBlock
                {
                    Text = tag,
                    FontSize = 10.5,
                    Foreground = ThemeTokens.Brush("NekoMutedBrush"),
                },
            });
        }
    }

    private void RefreshExtensionDetailInstallState()
    {
        if (_extensionDetailEntry is not { } entry) return;
        string id = PluginStore.RepoId(entry);
        bool installed = PluginManager.ById(id) is not null;
        bool upToDate = PluginStore.IsUpToDate(entry);
        bool running = _extensionInstallStates.TryGetValue(id, out ExtensionInstallState? state) && state.Running;

        ExtensionDetailInstallButton.Content = running
            ? L.T("Download.Extension.Downloading", "下载中…")
            : entry.AssetUrl is null
                ? L.T("Download.Extension.NoAsset", "无安装包")
                : installed && upToDate
                    ? L.T("Download.Extension.UpToDate", "已是最新")
                    : installed
                        ? L.T("Download.Extension.Update", "更新")
                        : L.T("Download.Extension.Install", "安装");
        ExtensionDetailInstallButton.IsEnabled = entry.AssetUrl is not null && !(installed && upToDate) && !running;
        ExtensionDetailInstallButton.Classes.Remove("primary");
        ExtensionDetailInstallButton.Classes.Remove("ghost");
        ExtensionDetailInstallButton.Classes.Add(entry.AssetUrl is not null && !(installed && upToDate) && !running ? "primary" : "ghost");

        ExtensionDetailProgressBar.IsVisible = running;
        if (running && state is not null)
        {
            ExtensionDetailProgressBar.Value = state.Percent;
            if (!state.Bars.Contains(ExtensionDetailProgressBar)) state.Bars.Add(ExtensionDetailProgressBar);
        }
        else if (ExtensionDetailProgressBar.IsVisible == false)
        {
            state?.Bars.Remove(ExtensionDetailProgressBar);
        }
    }

    private void OnExtensionDetailInstallClick(object? sender, RoutedEventArgs e)
    {
        if (_extensionDetailEntry is { } entry) _ = InstallExtensionEntryAsync(entry);
    }

    private void OnExtensionDetailOpenRepoClick(object? sender, RoutedEventArgs e)
    {
        if (_extensionDetailEntry is { } entry && !string.IsNullOrWhiteSpace(entry.RepoUrl))
            OpenLinkBrowser.TryOpen(entry.RepoUrl, out _);
    }

    // ── 安装（支持多个并行下载）────────────────────────────────────────────

    private async Task InstallExtensionEntryAsync(PluginStoreEntry entry)
    {
        string key = PluginStore.RepoId(entry);
        if (_extensionInstallStates.TryGetValue(key, out ExtensionInstallState? existing) && existing.Running)
            return;

        var state = new ExtensionInstallState { Running = true };
        _extensionInstallStates[key] = state;
        RenderExtensionEntries();
        if (_extensionDetailEntry is not null && PluginStore.RepoId(_extensionDetailEntry) == key)
            RefreshExtensionDetailInstallState();

        var task = DownloadTaskService.Start(
            L.T("Download.Extension.TaskTitle", "插件 {0} v{1}", entry.Name, entry.Version),
            L.T("Download.Version.Preparing", "准备下载"));
        try
        {
            var progress = new Progress<long>(bytes =>
            {
                double percent = entry.AssetSize > 0 ? Math.Clamp(bytes * 100.0 / entry.AssetSize, 0, 100) : 0;
                state.Percent = percent;
                foreach (var bar in state.Bars)
                    if (bar is not null) bar.Value = percent;
                task.Report(percent, null, null, MemoryRead.FormatBytes(bytes));
            });
            string id = await PluginStore.InstallAsync(entry, progress);
            task.Complete(L.T("Download.Extension.Installed", "已安装 {0}", id));
            if (PluginManager.ById(id) is { State: PluginRuntimeState.PendingConsent } pending)
            {
                // 安装插件后默认弹一次授权确认：同意后自动启用加载，无需用户再去插件页手动点。
                PluginsView.ShowConsentDialog(pending);
            }
            else
            {
                Shell.Toast(L.T("Pages.Plugins.Install.Done", "已安装插件 {0}", id));
            }
        }
        catch (Exception error)
        {
            task.Fail(error.Message);
            Shell.Toast(L.T("Pages.Plugins.Install.Failed", "安装失败：{0}", error.Message));
        }
        finally
        {
            state.Running = false;
            state.Bars.Clear();
            _extensionInstallStates.Remove(key);
            RenderExtensionEntries();
            if (_extensionDetailEntry is not null && PluginStore.RepoId(_extensionDetailEntry) == key)
                RefreshExtensionDetailInstallState();
        }
    }

    // ── 图标加载与通用小组件 ────────────────────────────────────────────────

    private static async void SetImageSourceAsync(string? source, Image target, Control? fallback)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            target.Source = null;
            if (fallback is not null) fallback.IsVisible = true;
            return;
        }

        Bitmap? bitmap = null;
        try
        {
            if (File.Exists(source))
                bitmap = new Bitmap(source);
            else
                bitmap = await ResourceIconCache.LoadAsync(source, source);
        }
        catch
        {
            bitmap = null;
        }

        if (bitmap is not null)
        {
            target.Source = bitmap;
            if (fallback is not null) fallback.IsVisible = false;
        }
        else
        {
            target.Source = null;
            if (fallback is not null) fallback.IsVisible = true;
        }
    }

    private static (string Brush, string SoftBrush) HostBrushes(string hostName) => hostName switch
    {
        "Gitee" => ("NekoDangerBrush", "NekoDangerSoftBrush"),
        "GitCode" => ("NekoWarningBrush", "NekoWarningSoftBrush"),
        _ => ("NekoInfoBrush", "NekoInfoSoftBrush"),
    };

    private static string HostBrushOf(string hostName) => HostBrushes(hostName).Brush;

    private static string HostSoftBrushOf(string hostName) => HostBrushes(hostName).SoftBrush;

    private static Border BuildChip(string text, string brush, string softBrush) => new()
    {
        CornerRadius = UiShapes.Chip,
        Padding = new Thickness(7, 1),
        VerticalAlignment = VerticalAlignment.Center,
        Background = ThemeTokens.Brush(softBrush),
        Child = new TextBlock
        {
            Text = text,
            FontSize = 10,
            Foreground = ThemeTokens.Brush(brush),
        },
    };
}
