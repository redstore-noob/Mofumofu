using Mofumofu.Launcher.Controls;
using NekoUI.Controls;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Plugins;
using Mofumofu.Launcher.Services.Rewind;
using NekoUI.Services;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

public partial class PluginsView : UserControl
{
    private string _selectedId = string.Empty;
    private string _search = string.Empty;

    public PluginsView()
    {
        InitializeComponent();

        // 恢复上次选中的插件；插件已经不在了就当没选过
        string remembered = LocalSettings.Current.PluginsSelectedId;
        _selectedId = remembered.Length > 0 && PluginManager.ById(remembered) is not null ? remembered : string.Empty;

        PluginManager.PluginsChanged += OnPluginsChanged;
        DetachedFromVisualTree += (_, _) => PluginManager.PluginsChanged -= OnPluginsChanged;

        RenderList();
        UpdateInfoPanel();

        AttachedToVisualTree += (_, _) =>
        {
            UiAnimations.Reset(PluginListCard);
            UiAnimations.FadeSlideIn(PluginListCard, 0.995, 8, 190);
        };
    }

    public static string PluginDirectory => PluginManager.PluginsRoot;

    private void OnPluginsChanged()
    {
        if (Dispatcher.UIThread.CheckAccess() == false)
        {
            Dispatcher.UIThread.Post(OnPluginsChanged);
            return;
        }

        RenderList();
        UpdateInfoPanel();
    }

    private void RenderList()
    {
        PluginList.Children.Clear();
        string query = _search.Trim();
        List<PluginRuntime> filtered = PluginManager.All
            .Where(runtime => query.Length == 0 ||
                              $"{runtime.Manifest.Name} {runtime.Manifest.Id} {runtime.Manifest.Author}"
                                  .Contains(query, StringComparison.OrdinalIgnoreCase))
            .ToList();

        PluginCountText.Text = L.T("Pages.Plugins.Count", "{0} 个插件", filtered.Count);
        EmptyText.IsVisible = filtered.Count == 0;
        EmptyText.Text = PluginManager.All.Count == 0
            ? L.T("Pages.Plugins.Empty", "插件目录里还没有插件。")
            : L.T("Pages.Plugins.EmptySearch", "没有匹配的插件。");

        var rows = new List<Control>();

        for (int index = 0; index < filtered.Count; index++)
        {
            if (index > 0)
            {
                PluginList.Children.Add(new Border
                {
                    Height = 1,
                    Margin = new Thickness(10, 2),
                    Background = ThemeTokens.Brush("NekoBorderBrush"),
                });
            }

            Control row = BuildRow(filtered[index]);
            PluginList.Children.Add(row);
            rows.Add(row);
        }

        UiAnimations.Stagger(rows, step: 35, milliseconds: 190);
    }

    private Control BuildRow(PluginRuntime runtime)
    {
        Control icon = BuildPluginIcon(runtime.Manifest, 38, 10);

        var nameRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        nameRow.Children.Add(new TextBlock
        {
            Text = runtime.Manifest.Name,
            FontSize = 13.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
        });
        nameRow.Children.Add(BuildStateBadge(runtime, fontSize: 10.5));

        string meta = string.Join(" · ", new[] { runtime.Manifest.Version, runtime.Manifest.Author }
            .Where(value => !string.IsNullOrWhiteSpace(value)));
        if (meta.Length > 0)
        {
            nameRow.Children.Add(new TextBlock
            {
                Text = meta,
                Classes = { "caption" },
                VerticalAlignment = VerticalAlignment.Center,
            });
        }

        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            Margin = new Thickness(12, 10),
        };
        row.Children.Add(icon);
        Grid.SetColumn(nameRow, 1);
        nameRow.Margin = new Thickness(12, 0, 12, 0);
        row.Children.Add(nameRow);

        bool selected = string.Equals(runtime.Manifest.Id, _selectedId, StringComparison.OrdinalIgnoreCase);
        var border = new Border
        {
            CornerRadius = UiShapes.ListItem,
            Background = selected ? ThemeTokens.Brush("NekoFieldSoftBrush") : Brushes.Transparent,
            Child = row,
        };
        border.Cursor = new Cursor(StandardCursorType.Hand);
        border.Tapped += (_, _) => SelectPlugin(runtime.Manifest.Id);
        return border;
    }

    private Control BuildPluginIcon(PluginManifest manifest, double size, double radius)
    {
        Border host = new()
        {
            Width = size,
            Height = size,
            CornerRadius = UiShapes.IconContainer,
            Background = ThemeTokens.Brush("NekoFieldSoftBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };

        if (manifest.HasIcon && LoadIconBitmap(manifest.IconPath) is { } bitmap)
        {
            host.Child = new Image
            {
                Source = bitmap,
                Stretch = Stretch.UniformToFill,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
        }
        else
        {
            host.Child = new IconParkIcon
            {
                Kind = "IconFluentPuzzle",
                Width = size * 0.47,
                Height = size * 0.47,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
        }

        return host;
    }

    private Bitmap? LoadIconBitmap(string path)
    {
        try
        {
            return new Bitmap(path);
        }
        catch
        {
            return null;
        }
    }

    private Control BuildStateBadge(PluginRuntime runtime, double fontSize)
    {
        (string key, string fallback, string brush) = runtime.State switch
        {
            PluginRuntimeState.Loaded => ("Stat.Enabled", "已启用", "NekoSuccessBrush"),
            PluginRuntimeState.Disabled => ("Stat.Disabled", "已停用", "NekoMutedBrush"),
            PluginRuntimeState.Refused => ("Stat.Refused", "拒绝加载", "NekoWarningBrush"),
            PluginRuntimeState.Error => ("Stat.Error", "异常", "NekoDangerBrush"),
            PluginRuntimeState.Incompatible => ("Stat.Incompatible", "不兼容", "NekoWarningBrush"),
            PluginRuntimeState.PendingConsent => ("Stat.PendingConsent", "待授权", "NekoWarningBrush"),
            PluginRuntimeState.Loading => ("Stat.Loading", "加载中", "NekoInfoBrush"),
            _ => ("Stat.Broken", "无法加载", "NekoDangerBrush"),
        };

        return new Border
        {
            CornerRadius = UiShapes.Chip,
            Padding = new Thickness(6, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Background = ThemeTokens.Brush(brush),
            Child = new TextBlock
            {
                Text = L.T($"Pages.Plugins.{key}", fallback),
                FontSize = fontSize,
                Foreground = ThemeTokens.Brush("NekoTextBrush"),
            },
        };
    }

    private void SelectPlugin(string pluginId)
    {
        _selectedId = pluginId;
        PersistSelectedPlugin();
        RenderList();
        UpdateInfoPanel();
        UiAnimations.Reset(PluginInfoCard);
        UiAnimations.FadeSlideIn(PluginInfoCard, 0.995, 6, 160);
    }

    /// <summary>记住当前选中的插件，下次启动回到同一个插件。</summary>
    private void PersistSelectedPlugin()
    {
        if (string.Equals(LocalSettings.Current.PluginsSelectedId, _selectedId, StringComparison.Ordinal)) return;
        LocalSettings.Current.PluginsSelectedId = _selectedId;
        LocalSettings.Save();
    }

    private void UpdateInfoPanel()
    {
        PluginRuntime? runtime = PluginManager.ById(_selectedId);
        InfoEmpty.IsVisible = runtime is null;
        InfoDetail.IsVisible = runtime is not null;
        if (runtime is null) return;

        PluginManifest manifest = runtime.Manifest;
        InfoName.Text = manifest.Name;

        string meta = string.Join(" · ", new[] { manifest.Version, manifest.Author }
            .Where(value => !string.IsNullOrWhiteSpace(value)));
        InfoMeta.Text = meta.Length > 0 ? meta : "—";

        string markdown = manifest.ReadDescriptionMarkdown();
        InfoDescription.Text = markdown.Length > 0
            ? StripMarkdown(markdown)
            : string.IsNullOrWhiteSpace(manifest.Description)
                ? L.T("Pages.Plugins.Info.NoDescription", "这个插件没有提供简介。")
                : manifest.Description;

        InfoId.Text = manifest.Id;
        InfoVersion.Text = manifest.Version.Length > 0 ? manifest.Version : "—";
        InfoAuthor.Text = manifest.Author.Length > 0 ? manifest.Author : "—";
        InfoDirectory.Text = manifest.Directory;
        ToolTip.SetTip(InfoDirectory, manifest.Directory);
        InfoState.Text = StateText(runtime);
        InfoType.Text = string.IsNullOrEmpty(runtime.ExtensionType) ? "—" : runtime.ExtensionType;

        InfoIconHost.Child = manifest.HasIcon && LoadIconBitmap(manifest.IconPath) is { } bitmap
            ? new Image { Source = bitmap, Stretch = Stretch.UniformToFill }
            : new IconParkIcon
            {
                Kind = "IconFluentPuzzle",
                Width = 24,
                Height = 24,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };

        bool loaded = runtime.State == PluginRuntimeState.Loaded;
        InfoEnableButton.Content = runtime.State == PluginRuntimeState.PendingConsent
            ? L.T("Pages.Plugins.Button.Review", "审查并授权")
            : loaded
                ? L.T("Pages.Plugins.Button.Disable", "停用插件")
                : L.T("Pages.Plugins.Button.Enable", "启用插件");

        RenderPermissions(manifest);
    }

    private static string StateText(PluginRuntime runtime) => runtime.State switch
    {
        PluginRuntimeState.Loaded => L.T("Pages.Plugins.Stat.Enabled", "已启用"),
        PluginRuntimeState.Disabled => L.T("Pages.Plugins.Stat.Disabled", "已停用"),
        PluginRuntimeState.Refused => L.T("Pages.Plugins.Stat.Refused", "拒绝加载"),
        PluginRuntimeState.Error => L.T("Pages.Plugins.Stat.Error", "异常") + (runtime.Error.Length > 0 ? "：" + runtime.Error : ""),
        PluginRuntimeState.Incompatible => L.T("Pages.Plugins.Stat.Incompatible", "不兼容"),
        PluginRuntimeState.PendingConsent => L.T("Pages.Plugins.Stat.PendingConsent", "待授权") + "：" + ConsentReasonText(runtime),
        PluginRuntimeState.Loading => L.T("Pages.Plugins.Stat.Loading", "正在加载插件…"),
        _ => L.T("Pages.Plugins.Stat.Broken", "无法加载") + (runtime.Error.Length > 0 ? "：" + runtime.Error : ""),
    };

    private static string ConsentReasonText(PluginRuntime runtime) =>
        PluginConsent.Evaluate(runtime.Manifest, out _) switch
        {
            PluginConsentState.Changed => L.T("Pages.Plugins.Consent.Reason.Changed", "插件文件已更新（指纹变化），需要重新确认。"),
            PluginConsentState.NewPermissions => L.T("Pages.Plugins.Consent.Reason.NewPermissions", "插件新增了权限声明，需要重新确认。"),
            _ => L.T("Pages.Plugins.Consent.Reason.Pending", "这是新安装的插件，需要你同意后才会加载。"),
        };

    private static string StripMarkdown(string markdown) => markdown
        .Replace("```", string.Empty)
        .Replace("**", string.Empty)
        .Replace("*", string.Empty)
        .Replace("`", string.Empty)
        .Replace("#", string.Empty)
        .Replace(">", string.Empty)
        .Trim();

    private void RenderPermissions(PluginManifest manifest)
    {
        InfoPermissionList.Children.Clear();
        if (manifest.Permissions.Count == 0)
        {
            InfoPermissionList.Children.Add(new TextBlock
            {
                Text = L.T("Pages.Plugins.Perm.None", "该插件没有声明任何权限。"),
                Classes = { "caption" },
            });
            return;
        }

        foreach (string permission in manifest.Permissions)
        {
            var toggle = new ToggleSwitch
            {
                IsChecked = PluginPermissions.IsAllowedByUser(manifest.Id, permission),
                Padding = new Thickness(6, 2),
            };
            toggle.Content = new TextBlock { Text = PermissionLabel(permission), FontSize = 12.5 };
            string zone = permission;
            toggle.IsCheckedChanged += (_, _) =>
                PluginPermissions.SetAllowed(manifest.Id, zone, toggle.IsChecked == true);
            InfoPermissionList.Children.Add(toggle);
        }
    }

    /// <summary>权限区展示名：已知权限走语言包，未知权限标注 API 不兼容。</summary>
    private static string PermissionLabel(string permission) =>
        PluginPermissions.IsKnown(permission)
            ? L.T($"Pages.Plugins.Perm.{permission}", permission)
            : L.T("Pages.Plugins.Perm.Unknown", "未知权限（API 不兼容）") + $"（{permission}）";

    public static void ShowConsentDialog(PluginRuntime runtime)
    {
        PluginManifest manifest = runtime.Manifest;
        PluginConsentState consentState = PluginConsent.Evaluate(manifest, out string dllHash);

        var content = new StackPanel { Spacing = 12, Width = 440 };

        // 横向 StackPanel 会按无限宽度测量子元素导致换行失效、文字溢出卡片；改用 Auto,* 两列 Grid 约束文本宽度。
        var warningText = new TextBlock
        {
            Text = L.T("Pages.Plugins.Consent.Warning",
                "插件与启动器拥有相同系统权限，可以读取你的账号数据（含 Microsoft 登录凭据）、修改启动器配置。请确认你信任该插件的作者与来源。"),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeTokens.Brush("NekoDangerBrush"),
            VerticalAlignment = VerticalAlignment.Top,
        };
        var warningIcon = new IconParkIcon
        {
            Kind = "IconWarning",
            Width = 17,
            Height = 17,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 1, 0, 0),
        };
        var warningRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 9 };
        warningRow.Children.Add(warningIcon);
        Grid.SetColumn(warningText, 1);
        warningRow.Children.Add(warningText);

        content.Children.Add(new Border
        {
            CornerRadius = UiShapes.Card,
            Padding = new Thickness(12, 10),
            Background = ThemeTokens.Brush("NekoDangerSoftBrush"),
            BorderBrush = ThemeTokens.Brush("NekoDangerBrush"),
            BorderThickness = new Thickness(1),
            Child = warningRow,
        });

        var nameText = new TextBlock
        {
            Text = manifest.Name,
            FontSize = 15,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var nameRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        nameRow.Children.Add(nameText);
        string meta = string.Join(" · ", new[] { manifest.Version, manifest.Author }
            .Where(value => !string.IsNullOrWhiteSpace(value)));
        if (meta.Length > 0)
        {
            var metaText = new TextBlock
            {
                Text = meta,
                Classes = { "caption" },
                VerticalAlignment = VerticalAlignment.Center,
                MaxWidth = 200,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
            };
            Grid.SetColumn(metaText, 1);
            nameRow.Children.Add(metaText);
        }
        content.Children.Add(nameRow);

        // 重谈原因（更新 / 新增权限时提示为什么又弹窗）
        if (consentState != PluginConsentState.Pending)
        {
            content.Children.Add(new TextBlock
            {
                Text = ConsentReasonText(runtime),
                FontSize = 12,
                Foreground = ThemeTokens.Brush("NekoWarningBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
        }

        content.Children.Add(new TextBlock
        {
            Text = L.T("Pages.Plugins.Consent.Hash", "extension.dll 指纹（SHA256）"),
            Classes = { "caption" },
        });
        content.Children.Add(new TextBlock
        {
            Text = dllHash.Length > 0 ? FormatFingerprint(dllHash) : "—",
            FontFamily = ThemeTokens.MonoFont,
            FontSize = 11.5,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
            TextWrapping = TextWrapping.Wrap,
        });

        content.Children.Add(new TextBlock
        {
            Text = L.T("Pages.Plugins.Consent.Permissions", "该插件声明的权限"),
            Classes = { "caption" },
            Margin = new Thickness(0, 4, 0, 0),
        });
        if (manifest.Permissions.Count == 0)
        {
            content.Children.Add(new TextBlock
            {
                Text = L.T("Pages.Plugins.Perm.None", "该插件没有声明任何权限。"),
                FontSize = 12,
                Foreground = ThemeTokens.Brush("NekoMutedBrush"),
            });
        }
        else
        {
            var permList = new StackPanel { Spacing = 3 };
            foreach (string permission in manifest.Permissions)
            {
                var permIcon = new IconParkIcon
                {
                    Kind = "IconFluentInfo",
                    Width = 13,
                    Height = 13,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                var permText = new TextBlock
                {
                    Text = PermissionLabel(permission),
                    FontSize = 12,
                    Foreground = ThemeTokens.Brush("NekoTextBrush"),
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 7 };
                row.Children.Add(permIcon);
                Grid.SetColumn(permText, 1);
                row.Children.Add(permText);
                permList.Children.Add(row);
            }
            content.Children.Add(permList);
        }

        content.Children.Add(new TextBlock
        {
            Text = L.T("Pages.Plugins.Consent.PermNote",
                "首次同意即一次性授权以上权限；之后可以在「权限」标签页里逐项关闭。"),
            Classes = { "caption" },
            TextWrapping = TextWrapping.Wrap,
        });

        var decline = MofuDialog.Cancel(L.T("Pages.Plugins.Consent.Decline", "拒绝"), () =>
        {
            MofuDialog.Close(content);
            Shell.Toast(L.T("Pages.Plugins.Consent.Declined", "已拒绝授权，{0} 不会被加载", manifest.Name));
        });
        var agree = MofuDialog.Confirm(L.T("Pages.Plugins.Consent.Agree", "同意并启用"), () =>
        {
            MofuDialog.Close(content);
            PluginConsent.Grant(manifest, dllHash);
            PluginManager.SetEnabled(manifest.Id, true);
            Shell.Toast(L.T("Pages.Plugins.Consent.Granted", "{0} 已授权并启用", manifest.Name));
        });
        content.Children.Add(MofuDialog.Footer(decline, agree));

        Shell.Dialog(content, L.T("Pages.Plugins.Consent.Title", "插件授权确认"));
    }

    private static string FormatFingerprint(string hash) => string.Join(" ",
        Enumerable.Range(0, (hash.Length + 7) / 8)
            .Select(index => hash.Substring(index * 8, Math.Min(8, hash.Length - index * 8))));

    private async void OnInstallPluginClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var provider = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (provider is null) return;

            var files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = L.T("Pages.Plugins.Install.PickTitle", "选择 .nekoex 插件包"),
                AllowMultiple = false,
                FileTypeFilter = new List<FilePickerFileType>
                {
                    new("NekoEX 插件包") { Patterns = new[] { "*.nekoex" } },
                },
            });
            if (files.Count == 0) return;

            string id = await NekoexInstaller.InstallAsync(files[0].TryGetLocalPath() ?? files[0].Path.AbsolutePath);
            _selectedId = id;
            UpdateInfoPanel();

            // 首次安装：直接弹一次同意确认窗，同意后自动授权并启用加载
            if (PluginManager.ById(id) is { State: PluginRuntimeState.PendingConsent } pending)
            {
                ShowConsentDialog(pending);
            }
            else
            {
                Shell.Toast(L.T("Pages.Plugins.Install.Done", "已安装插件 {0}", id));
            }
        }
        catch (Exception error)
        {
            Shell.Toast(L.T("Pages.Plugins.Install.Failed", "安装失败：{0}", error.Message));
        }
    }

    private void OnInfoEnableClick(object? sender, RoutedEventArgs e)
    {
        if (PluginManager.ById(_selectedId) is not { } runtime) return;

        if (runtime.State == PluginRuntimeState.PendingConsent)
        {
            ShowConsentDialog(runtime);
            return;
        }

        bool enable = runtime.State != PluginRuntimeState.Loaded;
        PluginManager.SetEnabled(runtime.Manifest.Id, enable);
        Shell.Toast(enable
            ? L.T("Pages.Plugins.Toast.Enabled", "{0} 已启用", runtime.Manifest.Name)
            : L.T("Pages.Plugins.Toast.Disabled", "{0} 已停用", runtime.Manifest.Name));
    }

    private async void OnCheckUpdateClick(object? sender, RoutedEventArgs e)
    {
        if (PluginManager.ById(_selectedId) is not { } runtime) return;
        string pluginId = runtime.Manifest.Id;

        foreach (string repo in LocalSettings.Current.PluginRepos)
        {
            try
            {
                PluginSourceResult source = await PluginStore.FetchSourceAsync(repo);
                PluginStoreEntry? entry = source.Entries.FirstOrDefault(e =>
                    string.Equals(PluginStore.RepoId(e), pluginId, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(PluginStore.NormalizeRepo(repo)?.Split('/')[^1], pluginId, StringComparison.OrdinalIgnoreCase));
                if (entry is null) continue;

                if (PluginStore.IsUpToDate(entry))
                {
                    Shell.Toast(L.T("Pages.Plugins.Update.Latest", "已是最新版本 {0}", runtime.Manifest.Version));
                }
                else
                {
                    Shell.Toast(L.T("Pages.Plugins.Update.Available",
                        "有新版本 {0}，到 下载 → 插件 标签页更新", entry.Version));
                }
            }
            catch (Exception error)
            {
                Shell.Toast(L.T("Pages.Plugins.Update.Failed", "检查更新失败：{0}", error.Message));
            }

            return;
        }

        Shell.Toast(L.T("Pages.Plugins.Update.NoRepo", "没有找到托管该插件的插件源，先在 下载 → 插件 添加它的仓库。"));
    }

    private void OnUninstallClick(object? sender, RoutedEventArgs e)
    {
        if (PluginManager.ById(_selectedId) is not { } runtime) return;

        var content = MofuDialog.Stack();
        content.Children.Add(MofuDialog.Message(
            L.T("Pages.Plugins.Uninstall.Confirm", "确定卸载「{0}」吗？插件文件会从磁盘上删除。", runtime.Manifest.Name)));

        var cancel = MofuDialog.Cancel(L.T("Common.Cancel", "取消"), () => MofuDialog.Close(content));
        var confirm = MofuDialog.Danger(L.T("Common.Ok", "确定"), () =>
        {
            MofuDialog.Close(content);
            if (NekoexInstaller.Uninstall(runtime.Manifest.Id))
            {
                _selectedId = string.Empty;
                PersistSelectedPlugin();
                PluginManager.Rescan();
                Shell.Toast(L.T("Pages.Plugins.Toast.Uninstalled", "已卸载 {0}", runtime.Manifest.Name));
            }
            else
            {
                Shell.Toast(L.T("Pages.Plugins.Toast.UninstallFailed", "卸载失败，详见插件日志"));
            }
        });

        content.Children.Add(MofuDialog.Footer(cancel, confirm));
        Shell.Dialog(content, L.T("Pages.Plugins.Uninstall.Title", "卸载插件"), sender as Control);
    }

    private static void DismissDialog(Control control) =>
        control.FindAncestorOfType<MofuDialogHost>(true)?.Manager?.DismissDialog();

    private void OpenPath(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            }
            else
            {
                Directory.CreateDirectory(path);
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            Shell.Toast(L.T("Pages.Plugins.OpenFailed", "打开插件目录失败：{0}", ex.Message));
        }
    }

    private void OnInfoOpenFolderClick(object? sender, RoutedEventArgs e)
    {
        if (PluginManager.ById(_selectedId) is { } runtime) OpenPath(runtime.Manifest.Directory);
    }

    private void OnOpenPluginFolderClick(object? sender, RoutedEventArgs e) => OpenPath(PluginDirectory);

    private void OnOpenStoreClick(object? sender, RoutedEventArgs e)
    {
        Shell.Go("download");
        DownloadView.OpenExtensionTab();
    }

    /// <summary>回滚启动器：把设置、插件状态与已装插件恢复成快照时的样子（装插件炸了就能退回去）。</summary>
    private void OnRollbackLauncherClick(object? sender, RoutedEventArgs e)
    {
        IReadOnlyList<LauncherRewindSnapshot> snapshots = LauncherRewindService.ListSnapshots();
        if (snapshots.Count == 0)
        {
            Shell.Toast(L.T("Pages.Plugins.Rollback.Empty", "还没有可回滚的快照。"));
            return;
        }

        var panel = MofuDialog.Stack(520, 10);
        panel.Children.Add(MofuDialog.Message(L.T(
            "Pages.Plugins.Rollback.Hint",
            "回滚会把设置、插件状态与已装插件恢复成快照时的样子。当前状态会先自动存一份。")));

        foreach (LauncherRewindSnapshot snapshot in snapshots)
        {
            Button item = new()
            {
                Content = BuildSnapshotRow(snapshot),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Classes = { "dialog-secondary" },
            };
            item.Click += (_, _) => ConfirmRollback(snapshot);
            panel.Children.Add(item);
        }

        Button close = MofuDialog.Secondary(L.T("Common.Close", "关闭"), () => { });
        close.Click += (_, _) => MofuDialog.Close(close);
        panel.Children.Add(MofuDialog.Footer(close));

        Shell.Dialog(panel, L.T("Pages.Plugins.Rollback.Title", "回滚启动器"));
    }

    private static Control BuildSnapshotRow(LauncherRewindSnapshot snapshot)
    {
        var row = new StackPanel { Spacing = 2, HorizontalAlignment = HorizontalAlignment.Left };
        row.Children.Add(new TextBlock
        {
            Text = snapshot.CreatedAt.ToString("yyyy-MM-dd HH:mm:ss"),
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
        });
        row.Children.Add(new TextBlock
        {
            Text = DescribeReason(snapshot.Reason) + " · " + snapshot.FileCount + " 个文件",
            FontSize = 11,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
        });
        return row;
    }

    private static string DescribeReason(string reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return L.T("Pages.Plugins.Rollback.Snapshot", "手动快照");
        if (reason.StartsWith("plugin-install:", StringComparison.Ordinal))
        {
            return L.T("Pages.Plugins.Rollback.AutoInstall", "安装插件前自动快照") + "（" + reason["plugin-install:".Length..] + "）";
        }

        if (reason == "before-rollback") return L.T("Pages.Plugins.Rollback.Before", "回滚前自动快照");
        return reason;
    }

    private void ConfirmRollback(LauncherRewindSnapshot snapshot)
    {
        string stamp = snapshot.CreatedAt.ToString("yyyy-MM-dd HH:mm:ss");

        var content = MofuDialog.Stack(420, 12);
        content.Children.Add(MofuDialog.Message(
            L.T("Pages.Plugins.Rollback.Confirm", "回滚到 {0} 的快照？", stamp)));

        Button cancel = MofuDialog.Secondary(L.T("Common.Cancel", "取消"), () => { });
        cancel.Click += (_, _) => MofuDialog.Close(cancel);

        Button confirm = MofuDialog.Primary(L.T("Pages.Plugins.Rollback.Action", "回滚"), () => { }, DialogIcon.Refresh);
        confirm.Click += (_, _) =>
        {
            MofuDialog.Close(confirm);

            bool succeeded = LauncherRewindService.Rollback(snapshot.Id, out string error);
            if (succeeded)
            {
                Shell.Toast(L.T("Pages.Plugins.Rollback.Done", "已回滚到 {0}。", stamp));
                PluginManager.Rescan();
            }
            else
            {
                Shell.Toast(L.T("Pages.Plugins.Rollback.Failed", "回滚失败：{0}", error));
            }
        };

        content.Children.Add(MofuDialog.Footer(cancel, confirm));
        Shell.Dialog(content, L.T("Pages.Plugins.Rollback.Title", "回滚启动器"));
    }

    private void OnReloadPluginsClick(object? sender, RoutedEventArgs e)
    {
        PluginManager.Rescan();
        UiAnimations.Reset(PluginListCard);
        UiAnimations.FadeSlideIn(PluginListCard, 0.995, 5, 150);
        Shell.Toast(L.T("Pages.Plugins.ReloadToast", "已重新扫描插件目录"));
    }

    private void OnPluginSearchChanged(object? sender, TextChangedEventArgs e)
    {
        _search = PluginSearch.Text ?? string.Empty;
        RenderList();
    }
}
