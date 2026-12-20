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
using MofuCore.Download.Prism;
using MofuCore.Tools;
using L = Mofumofu.Launcher.Localization.Localization;

using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Web;

namespace Mofumofu.Launcher.Views;

internal static partial class ToolPages
{
    private static Control BuildModpackPage(bool solo)
    {
        List<InstanceInfo> instances = RealInstances();
        string[] items = instances.Select((InstanceInfo instance) => instance.Name).ToArray();
        ComboBox instanceCombo = ToolUi.Choice(items);
        instanceCombo.Width = 240;
        TextBox versionBox = ToolUi.Input("1.0.0", L.T("Creator.Modpack.VersionPlaceholder", "整合包版本号"));
        versionBox.Width = 160;
        ComboBox field = ToolUi.Choice(L.T("Creator.Modpack.Format.Mrpack", ".mrpack（Modrinth）"), L.T("Creator.Modpack.Format.MultiMc", ".zip（MultiMC / Prism）"));
        field.Width = 240;
        ToggleSwitch includeConfig = ToolUi.Switch(isChecked: true);
        ToggleSwitch includeMods = ToolUi.Switch(isChecked: true);
        ToggleSwitch includeJava = ToolUi.Switch(isChecked: true);
        ToggleSwitch silent = ToolUi.Switch();
        ToggleSwitch simpleMode = ToolUi.Switch();
        TextBox updateLinkBox = ToolUi.Input(string.Empty, L.T("Creator.Solo.UpdateLinkPlaceholder", "https://…（可选，安装完成页的更新入口）"));
        updateLinkBox.Width = 300;
        TextBox outputBox = ToolUi.Input(solo ? SoloOutputRoot : ModpackOutputRoot);
        outputBox.Width = 300;
        ProgressBar progress = new ProgressBar
        {
            Minimum = 0.0,
            Maximum = 100.0,
            Height = 6.0
        };
        TextBlock status = ToolUi.Caption(solo ? L.T("Creator.Solo.Status.Init", "生成含 manifest.json、icon.png 与 files/、minecraft/、jre/ 的 NekoSolo 载荷 zip（不含安装器 exe）。") : L.T("Creator.Modpack.Status.Init", "导出后可分享给朋友或上传到整合包平台。"));
        SelectableTextBlock manifest = ToolUi.Code(string.Empty);
        ScrollViewer manifestScroll = new()
        {
            Content = manifest,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        var payloadPanel = new StackPanel { Spacing = 2, Margin = new Thickness(10, 0, 10, 12) };
        var payloadCount = new TextBlock
        {
            FontSize = 13.5,
            FontWeight = FontWeight.Bold,
            Foreground = ThemeTokens.Brush("NekoAccentBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var outputNameText = new TextBlock
        {
            FontSize = 11.5,
            Foreground = ThemeTokens.Brush("NekoDimBrush"),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(10, 0, 0, 0),
        };
        instanceCombo.SelectionChanged += (object? _, SelectionChangedEventArgs _) =>
        {
            RefreshManifest();
        };
        versionBox.TextChanged += (object? _, TextChangedEventArgs _) =>
        {
            RefreshManifest();
        };
        includeConfig.Click += (object? _, RoutedEventArgs _) =>
        {
            RefreshManifest();
        };
        field.SelectionChanged += (object? _, SelectionChangedEventArgs _) =>
        {
            RefreshManifest();
        };
        includeMods.Click += (object? _, RoutedEventArgs _) =>
        {
            RefreshManifest();
        };
        includeJava.Click += (object? _, RoutedEventArgs _) =>
        {
            RefreshManifest();
        };
        silent.Click += (object? _, RoutedEventArgs _) =>
        {
            RefreshManifest();
        };
        simpleMode.Click += (object? _, RoutedEventArgs _) =>
        {
            RefreshManifest();
        };
        updateLinkBox.TextChanged += (object? _, TextChangedEventArgs _) =>
        {
            RefreshManifest();
        };
        Button button = ToolUi.GhostButton(L.T("Creator.Modpack.Browse", "选择目录"));
        button.Click += async (object? _, RoutedEventArgs _) =>
        {
            IStorageProvider? storage = TopLevel.GetTopLevel(button)?.StorageProvider;
            if (storage != null)
            {
                IReadOnlyList<IStorageFolder> folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
                {
                    Title = L.T("Creator.Modpack.OutputPick.Title", "选择输出目录"),
                    AllowMultiple = false
                });
                if (folders.Count > 0)
                {
                    outputBox.Text = folders[0].Path.LocalPath;
                    Shell.Toast(L.T("Creator.Modpack.Toast.OutputPicked", "已选择输出目录"));
                }
            }
        };
        Button startButton = ToolUi.PrimaryButton(solo ? L.T("Creator.Solo.Start", "开始打包") : L.T("Creator.Modpack.Start", "导出整合包"));
        Button installButton = ToolUi.GhostButton(L.T("Creator.Modpack.Install", "安装 .mrpack"));
        bool busy = false;
        startButton.Click += async (object? _, RoutedEventArgs _) =>
        {
            if (!busy)
            {
                busy = true;
                startButton.IsEnabled = false;
                installButton.IsEnabled = false;
                progress.Value = 0.0;
                status.Text = (solo ? L.T("Creator.Solo.Status.Busy", "正在收集实例文件并写入 NekoSolo 包…") : L.T("Creator.Modpack.Status.Busy", "正在准备整合包导出…"));
                if (instances.Count != 0)
                {
                    int index = Math.Clamp(instanceCombo.SelectedIndex, 0, instances.Count - 1);
                    InstanceInfo instance = instances[index];
                    string version = (string.IsNullOrWhiteSpace(versionBox.Text) ? "1.0.0" : versionBox.Text.Trim());
                    Stopwatch stopwatch = Stopwatch.StartNew();
                    try
                    {
                        if (solo)
                        {
                            IStorageProvider? storage = TopLevel.GetTopLevel(startButton)?.StorageProvider;
                            if (storage == null)
                            {
                                status.Text = L.T("Creator.Common.NoStorage", "文件对话框不可用");
                                Shell.Toast(status.Text);
                            }
                            else
                            {
                                IStorageFile? file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
                                {
                                    Title = L.T("Creator.Solo.Export.Title", "生成 NekoSolo 包"),
                                    SuggestedFileName = SanitizeFileName(instance.Name) + "-solo-" + version + ".zip",
                                    DefaultExtension = "zip",
                                    FileTypeChoices = new FilePickerFileType[1]
                                    {
                                        new FilePickerFileType(L.T("Creator.Solo.Export.FileType", "NekoSolo 整合包"))
                                        {
                                            Patterns = new string[1] { "*.zip" }
                                        }
                                    }
                                });
                                if (file == null)
                                {
                                    status.Text = L.T("Creator.Common.Cancelled", "已取消");
                                }
                                else
                                {
                                    (bool Ok, string Path, int Files, long Size, string Message) result = await CreateSoloPackageAsync(
                                        instance, version, file.Path.LocalPath, includeJava.IsChecked == true, silent.IsChecked == true,
                                        simpleMode.IsChecked == true, updateLinkBox.Text ?? string.Empty, progress, status);
                                    stopwatch.Stop();
                                    if (!result.Ok)
                                    {
                                        status.Text = result.Message;
                                        Shell.Toast(result.Message);
                                    }
                                    else
                                    {
                                        progress.Value = 100.0;
                                        status.Text = L.T("Creator.Solo.Status.Done", "已生成 NekoSolo 包：{0}（{1} 个文件，{2}，{3} ms）", result.Path, result.Files, FormatSize(result.Size), stopwatch.ElapsedMilliseconds);
                                        Shell.Toast(L.T("Creator.Solo.Toast.Done", "NekoSolo 包已生成：{0}", result.Path));
                                        AppLog("INFO", $"创作中心生成 NekoSolo 包：{result.Path}（{result.Files} 个文件）");
                                    }
                                }
                            }
                        }
                        else
                        {
                            (bool Ok, string OutputPath, string Message) outcome = await TryExportModpackWithCoreAsync(
                                instance, version, outputBox.Text,
                                includeConfig.IsChecked == true, includeMods.IsChecked == true,
                                field.SelectedIndex == 1, progress, status);
                            stopwatch.Stop();
                            if (!outcome.Ok)
                            {
                                status.Text = L.T("Creator.Modpack.Status.Failed", "导出失败：{0}", outcome.Message);
                                Shell.Toast(status.Text);
                            }
                            else
                            {
                                progress.Value = 100.0;
                                long size = (File.Exists(outcome.OutputPath) ? new FileInfo(outcome.OutputPath).Length : 0);
                                status.Text = L.T("Creator.Modpack.Status.Done", "已导出整合包：{0}（{1}，{2} ms）", outcome.OutputPath, FormatSize(size), stopwatch.ElapsedMilliseconds);
                                Shell.Toast(L.T("Creator.Modpack.Toast.Done", "已导出整合包：{0}", outcome.OutputPath));
                            }
                        }
                        return;
                    }
                    catch (Exception ex)
                    {
                        Exception ex2 = ex;
                        status.Text = L.T("Creator.Common.OperationFailed", "操作失败：{0}", ex2.Message);
                        Shell.Toast(status.Text);
                        AppLog("ERROR", "创作中心操作失败：" + ex2.Message);
                        return;
                    }
                    finally
                    {
                        busy = false;
                        startButton.IsEnabled = true;
                        installButton.IsEnabled = true;
                    }
                }
                status.Text = L.T("Creator.Modpack.NoInstances", "本机还没有 Minecraft 实例。");
                busy = false;
                startButton.IsEnabled = true;
                installButton.IsEnabled = true;
            }
        };
        installButton.Click += async (object? _, RoutedEventArgs _) =>
        {
            if (!busy)
            {
                IStorageProvider? storage = TopLevel.GetTopLevel(installButton)?.StorageProvider;
                if (storage == null)
                {
                    Shell.Toast(L.T("Creator.Common.NoStorage", "文件对话框不可用"));
                }
                else
                {
                    IReadOnlyList<IStorageFile> picks = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
                    {
                        Title = L.T("Creator.Modpack.Install.Title", "选择 .mrpack 整合包"),
                        AllowMultiple = false,
                        FileTypeFilter = new FilePickerFileType[1]
                        {
                            new FilePickerFileType(L.T("Creator.Modpack.Install.FileType", "Modrinth 整合包"))
                            {
                                Patterns = new string[1] { "*.mrpack" }
                            }
                        }
                    });
                    if (picks.Count != 0)
                    {
                        string mrpackPath = picks[0].Path.LocalPath;
                        busy = true;
                        startButton.IsEnabled = false;
                        installButton.IsEnabled = false;
                        progress.Value = 0.0;
                        Stopwatch stopwatch = Stopwatch.StartNew();
                        status.Text = L.T("Creator.Modpack.Install.Running", "正在安装 .mrpack…");
                        DownloadTaskHandle task = DownloadTaskService.Start(L.T("Creator.Modpack.Install.TaskTitle", "整合包导入 · {0}", Path.GetFileName(mrpackPath)), L.T("Creator.Modpack.Install.Running", "正在安装 .mrpack…"));
                        try
                        {
                            string gameRoot = YamlRead.EnsureGameDirectory();
                            if (string.IsNullOrWhiteSpace(gameRoot))
                            {
                                task.Fail(L.T("Creator.Modpack.Install.NoGameDir", "尚未配置 .minecraft 目录，请先在「设置 → 游戏」选择游戏目录"));
                                status.Text = L.T("Creator.Modpack.Install.NoGameDir", "尚未配置 .minecraft 目录，请先在「设置 → 游戏」选择游戏目录");
                                Shell.Toast(status.Text);
                            }
                            else
                            {
                                // 装成新实例（versions/<包名>），与拖拽导入、下载页保持一致；
                                // 之前直接装进 .minecraft 根目录，mods 会落到所有实例共享的目录里。
                                string instanceName = SanitizeFileName(Path.GetFileNameWithoutExtension(mrpackPath));
                                string instanceDirectory = Path.Combine(gameRoot, "versions", instanceName);
                                bool instanceExisted = Directory.Exists(instanceDirectory);
                                Directory.CreateDirectory(instanceDirectory);
                                if (!instanceExisted) task.RegisterCleanup(instanceDirectory);

                                ModpackRequirements? requirements = await ModrinthBundleInstall.ReadRequirementsAsync(mrpackPath);
                                if (requirements != null)
                                {
                                    status.Text = L.T("Creator.Modpack.Install.Requirements", "检测到 {0} {1} / Minecraft {2}，开始安装…", requirements.LoaderName, requirements.LoaderVersion, requirements.MinecraftVersion);
                                }
                                Progress<ModpackInstallProgress> reporter = new Progress<ModpackInstallProgress>((ModpackInstallProgress report) =>
                                {
                                    task.Report(Math.Clamp(report.Percentage, 0.0, 100.0), (report.TotalFiles > 0) ? L.T("Creator.Modpack.Install.Progress2", "{0}（{1}/{2} 个文件）", report.Phase, report.CompletedFiles, report.TotalFiles) : report.Phase);
                                    Dispatcher.UIThread.Post(() =>
                                    {
                                        progress.Value = Math.Clamp(report.Percentage, 0.0, 100.0);
                                        status.Text = ((report.TotalFiles > 0) ? L.T("Creator.Modpack.Install.Progress2", "{0}（{1}/{2} 个文件）", report.Phase, report.CompletedFiles, report.TotalFiles) : report.Phase);
                                    });
                                });
                                ModpackInstallOptions options = new ModpackInstallOptions
                                {
                                    InstallLoader = true,
                                    ParallelDownloads = 4,
                                    JavaExecutable = YamlRead.JavaExecutable
                                };
                                ModpackInstallResult result = await ModrinthBundleInstall.InstallAsync(mrpackPath, instanceDirectory, options, reporter);
                                stopwatch.Stop();
                                if (!result.Success)
                                {
                                    progress.Value = 0.0;
                                    string errors = string.Join("； ", result.Errors.Take(MaxErrorMessages));
                                    task.Fail(errors);
                                    status.Text = L.T("Creator.Modpack.Install.FailedDetail", "安装失败：{0}", errors);
                                    Shell.Toast(status.Text);
                                    AppLog("ERROR", "创作中心安装 .mrpack 失败：" + errors);
                                }
                                else
                                {
                                    task.Complete();
                                    progress.Value = 100.0;
                                    string warnings = ((result.Warnings.Count > 0) ? L.T("Creator.Modpack.Install.Warnings", "（{0} 条提示）", result.Warnings.Count) : string.Empty);
                                    status.Text = L.T("Creator.Modpack.Install.Done", "已安装到 {0}：写入 {1} 个、下载 {2} 个、复用 {3} 个（{4} ms）{5}", instanceDirectory, result.InstalledFiles, result.DownloadedFiles, result.ReusedFiles, stopwatch.ElapsedMilliseconds, warnings);
                                    Shell.Toast(L.T("Creator.Modpack.Install.Toast", "整合包已安装到 {0}（{1} 个文件）", instanceName, result.InstalledFiles));
                                    AppLog("INFO", $"创作中心安装 .mrpack：{mrpackPath} → {instanceDirectory}（写入 {result.InstalledFiles}、下载 {result.DownloadedFiles}、复用 {result.ReusedFiles}）");
                                    LaunchBarRefresh.Request();
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            Exception ex2 = ex;
                            task.Fail(ex2.Message);
                            status.Text = L.T("Creator.Modpack.Install.Failed", "安装 .mrpack 失败：{0}", ex2.Message);
                            Shell.Toast(status.Text);
                            AppLog("ERROR", "创作中心安装 .mrpack 失败：" + ex2.Message);
                        }
                        finally
                        {
                            busy = false;
                            startButton.IsEnabled = true;
                            installButton.IsEnabled = true;
                        }
                    }
                }
            }
        };
        var outputRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        outputRow.Children.Add(outputBox);
        outputRow.Children.Add(button);

        // 工具栏：返回 + 实例选择 + 重新读取（与整合包导出页同款内联返回按钮）。
        var toolbar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Margin = new Thickness(0, 12, 0, 12),
        };
        toolbar.Children.Add(ToolUi.BackButton());
        instanceCombo.Width = 280;
        instanceCombo.Height = 36;
        instanceCombo.FontSize = 13;
        instanceCombo.HorizontalAlignment = HorizontalAlignment.Left;
        instanceCombo.VerticalAlignment = VerticalAlignment.Center;
        toolbar.Children.Add(instanceCombo);
        Button reloadButton = ToolUi.GhostButton(L.T("Creator.ModpackStudio.Reload", "重新读取内容"));
        reloadButton.Height = 34;
        reloadButton.VerticalAlignment = VerticalAlignment.Center;
        reloadButton.Click += (object? _, RoutedEventArgs _) => ReloadInstances();
        toolbar.Children.Add(reloadButton);

        // 左栏：打包内容清单（上，自适应占满）与打包清单预览（下）。
        var contentHeader = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(16, 14, 16, 10),
        };
        var contentTitle = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        contentTitle.Children.Add(new TextBlock
        {
            Text = L.T("Creator.ModpackStudio.ContentTitle", "打包内容 · "),
            FontSize = 13.5,
            FontWeight = FontWeight.Bold,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        contentTitle.Children.Add(payloadCount);
        contentHeader.Children.Add(contentTitle);
        var payloadKind = new TextBlock
        {
            Text = "NekoSolo",
            FontSize = 11.5,
            Foreground = ThemeTokens.Brush("NekoDimBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(payloadKind, 1);
        contentHeader.Children.Add(payloadKind);

        var contentScroll = new ScrollViewer
        {
            Content = payloadPanel,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        var contentGrid = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        contentGrid.Children.Add(contentHeader);
        Grid.SetRow(contentScroll, 1);
        contentGrid.Children.Add(contentScroll);
        var contentCard = new Border
        {
            Classes = { "card" },
            Padding = new Thickness(0),
            ClipToBounds = true,
            Child = contentGrid,
        };

        var manifestHeader = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(16, 14, 16, 10),
        };
        var manifestTitle = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        manifestTitle.Children.Add(new TextBlock
        {
            Text = solo ? L.T("Creator.Solo.Manifest", "打包清单") : "modrinth.index.json",
            FontSize = 13.5,
            FontWeight = FontWeight.Bold,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        manifestTitle.Children.Add(new TextBlock
        {
            Text = L.T("Creator.Modpack.Manifest", "导出前预览生成内容"),
            FontSize = 11.5,
            Foreground = ThemeTokens.Brush("NekoDimBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
        });
        manifestHeader.Children.Add(manifestTitle);
        manifestScroll.MinHeight = 110;
        manifestScroll.MaxHeight = 180;
        var manifestBody = new Border
        {
            Classes = { "card-soft" },
            Padding = new Thickness(12, 10),
            Margin = new Thickness(10, 0, 10, 12),
            Child = manifestScroll,
        };
        var manifestGrid = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        manifestGrid.Children.Add(manifestHeader);
        Grid.SetRow(manifestBody, 1);
        manifestGrid.Children.Add(manifestBody);
        var manifestCard = new Border
        {
            Classes = { "card" },
            Padding = new Thickness(0),
            ClipToBounds = true,
            Child = manifestGrid,
        };

        var leftColumn = new Grid { RowDefinitions = new RowDefinitions("*,12,Auto") };
        leftColumn.Children.Add(contentCard);
        Grid.SetRow(manifestCard, 2);
        leftColumn.Children.Add(manifestCard);

        // 右栏：NekoSolo 设置、开关与打包入口。
        StackPanel FieldBlock(string label, Control control) => new()
        {
            Spacing = 6,
            Children =
            {
                new TextBlock
                {
                    Text = label,
                    FontSize = 12,
                    Foreground = ThemeTokens.Brush("NekoMutedBrush"),
                    TextWrapping = TextWrapping.Wrap,
                },
                control,
            },
        };
        Control SwitchRow(string label, ToggleSwitch toggle)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            row.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 12.5,
                Foreground = ThemeTokens.Brush("NekoTextBrush"),
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0),
            });
            toggle.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetColumn(toggle, 1);
            row.Children.Add(toggle);
            return row;
        }

        versionBox.Width = double.NaN;
        versionBox.HorizontalAlignment = HorizontalAlignment.Stretch;
        updateLinkBox.Width = double.NaN;
        updateLinkBox.HorizontalAlignment = HorizontalAlignment.Stretch;

        var settings = new StackPanel { Spacing = 12, Margin = new Thickness(16, 16, 18, 18) };
        settings.Children.Add(new StackPanel
        {
            Spacing = 2,
            Children =
            {
                new TextBlock
                {
                    Text = solo ? L.T("Creator.Solo.Card.Title", "NekoSolo 设置") : L.T("Creator.Modpack.Card.Title", "整合包设置"),
                    FontSize = 13.5,
                    FontWeight = FontWeight.Bold,
                    Foreground = ThemeTokens.Brush("NekoTextBrush"),
                },
                new TextBlock
                {
                    Text = L.T("Creator.Modpack.Card.Hint", "按实例导出，可勾选包含内容"),
                    FontSize = 11.5,
                    Foreground = ThemeTokens.Brush("NekoDimBrush"),
                    TextWrapping = TextWrapping.Wrap,
                },
            },
        });
        if (!solo)
        {
            field.Width = double.NaN;
            field.HorizontalAlignment = HorizontalAlignment.Stretch;
            settings.Children.Add(FieldBlock(L.T("Creator.Modpack.Format", "格式"), field));
        }
        settings.Children.Add(FieldBlock(L.T("Creator.Modpack.Version", "版本号"), versionBox));
        if (!solo)
        {
            settings.Children.Add(FieldBlock(L.T("Creator.Modpack.Output", "输出目录"), outputRow));
            settings.Children.Add(SwitchRow(L.T("Creator.Modpack.IncludeConfig", "包含 config 与 options 覆盖文件"), includeConfig));
            settings.Children.Add(SwitchRow(L.T("Creator.Modpack.IncludeMods", "包含模组清单"), includeMods));
        }
        else
        {
            settings.Children.Add(SwitchRow(L.T("Creator.Solo.IncludeJava", "内嵌 Java 运行时"), includeJava));
            settings.Children.Add(SwitchRow(L.T("Creator.Solo.Silent", "静默安装：装完不进安装器界面，直接启动游戏"), silent));
            settings.Children.Add(SwitchRow(L.T("Creator.Solo.SimpleMode", "简单模式：安装器收起可改项，一键安装"), simpleMode));
            settings.Children.Add(FieldBlock(L.T("Creator.Solo.UpdateLink", "更新链接"), updateLinkBox));
        }
        settings.Children.Add(new Border
        {
            Classes = { "card-soft" },
            Padding = new Thickness(10, 12),
            Child = new TextBlock
            {
                Text = solo
                    ? L.T("Creator.Solo.Status.Init", "生成含 manifest.json、icon.png 与 files/、minecraft/、jre/ 的 NekoSolo 载荷 zip（不含安装器 exe）。") + "\n" +
                      L.T("Creator.Solo.Install.Hint", "安装：打开 Mofumofu 安装器，在「整合包文件」里选择这个 zip；命令行也可用 --solo-package 指定。")
                    : L.T("Creator.Modpack.Install.Hint", "安装 .mrpack：选择本地整合包，会在 versions/ 下新建一个同名实例并解压进去。"),
                FontSize = 11.5,
                Foreground = ThemeTokens.Brush("NekoMutedBrush"),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 18,
            },
        });

        var actionRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 4, 0, 0),
        };
        actionRow.Children.Add(startButton);
        if (!solo) actionRow.Children.Add(installButton);
        progress.Margin = new Thickness(0, 6, 0, 0);
        settings.Children.Add(progress);
        settings.Children.Add(actionRow);

        var settingsCard = new Border
        {
            Classes = { "card" },
            Padding = new Thickness(0),
            ClipToBounds = true,
            Child = new ScrollViewer
            {
                Content = settings,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            },
        };

        var mainGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,392"),
            ColumnSpacing = 14,
        };
        mainGrid.Children.Add(leftColumn);
        Grid.SetColumn(settingsCard, 1);
        mainGrid.Children.Add(settingsCard);
        double rightWidth = 392;
        mainGrid.SizeChanged += (object? _, SizeChangedEventArgs e) =>
        {
            double target = e.NewSize.Width >= 1180 ? 392 : e.NewSize.Width >= 980 ? 340 : 300;
            if (Math.Abs(target - rightWidth) < 0.5) return;
            rightWidth = target;
            if (mainGrid.ColumnDefinitions.Count > 1)
                mainGrid.ColumnDefinitions[1].Width = new GridLength(target);
        };

        var statusBar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(0, 10, 0, 0),
        };
        statusBar.Children.Add(status);
        Grid.SetColumn(outputNameText, 1);
        statusBar.Children.Add(outputNameText);

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            Margin = new Thickness(2, 0, 10, 10),
        };
        root.Children.Add(toolbar);
        Grid.SetRow(mainGrid, 1);
        root.Children.Add(mainGrid);
        Grid.SetRow(statusBar, 2);
        root.Children.Add(statusBar);

        RefreshManifest();
        return root;
        void RefreshManifest()
        {
            if (instances.Count == 0)
            {
                manifest.Text = L.T("Creator.Modpack.NoInstances", "本机还没有 Minecraft 实例。");
            }
            else
            {
                int index = Math.Clamp(instanceCombo.SelectedIndex, 0, instances.Count - 1);
                InstanceInfo instanceInfo = instances[index];
                string text = (string.IsNullOrWhiteSpace(versionBox.Text) ? "1.0.0" : versionBox.Text.Trim());
                if (solo)
                {
                    // 预览要和导出写进包里的内容一致：versionId 用真实版本目录名，不是实例显示名
                    Dictionary<string, object?> preview = BuildSoloManifest(instanceInfo, text, silent.IsChecked == true,
                        includeJava.IsChecked == true, simpleMode.IsChecked == true, updateLinkBox.Text ?? string.Empty);
                    string? previewDirectory = FindInstanceContentDirectory(instanceInfo);
                    if (previewDirectory is not null)
                        preview["versionId"] = Path.GetFileName(Path.TrimEndingDirectorySeparator(previewDirectory));
                    string text2 = JsonSerializer.Serialize(preview, new JsonSerializerOptions
                    {
                        WriteIndented = true
                    });
                    manifest.Text = "# NekoSolo payload layout\n#   manifest.json\n#   icon.png\n#   files/<launcher>\n#   minecraft/versions/<versionId>/<instance files>\n#   jre/<optional Java runtime>\n\n" + text2;
                }
                else
                {
                    // 预览走打包器自己的生成逻辑，和导出写进包里的内容一致
                    string? contentDirectory = FindInstanceContentDirectory(instanceInfo);
                    if (contentDirectory is null)
                    {
                        manifest.Text = L.T("Creator.Modpack.Reason.NoInstanceDir", "本机没有对应的 .minecraft/versions 目录");
                        return;
                    }

                    ModpackExportOptions options = BuildExportOptions(
                        instanceInfo, text, contentDirectory,
                        includeConfig.IsChecked == true, includeMods.IsChecked == true);

                    manifest.Text = field.SelectedIndex == 1
                        ? PrismBundleMake.BuildPreviewJson(options)
                        : ModrinthBundleMake.BuildPreviewJson(options, contentDirectory);
                }
            }

            RefreshPayload();
            UpdateOutputName();
        }

        void UpdateOutputName()
        {
            if (instances.Count == 0)
            {
                outputNameText.Text = string.Empty;
                return;
            }

            int index = Math.Clamp(instanceCombo.SelectedIndex, 0, instances.Count - 1);
            InstanceInfo info = instances[index];
            string version = string.IsNullOrWhiteSpace(versionBox.Text) ? "1.0.0" : versionBox.Text.Trim();
            string fileName = solo
                ? SanitizeFileName(info.Name) + "-solo-" + version + ".zip"
                : SanitizeFileName(info.Name) + "-" + version + (field.SelectedIndex == 1 ? ".zip" : ".mrpack");
            outputNameText.Text = L.T("Creator.ModpackStudio.OutputName", "输出：{0}", fileName);
        }

        void RefreshPayload()
        {
            payloadPanel.Children.Clear();
            if (instances.Count == 0)
            {
                payloadCount.Text = "—";
                payloadPanel.Children.Add(new TextBlock
                {
                    Text = L.T("Creator.Modpack.NoInstances", "本机还没有 Minecraft 实例。"),
                    FontSize = 12,
                    Foreground = ThemeTokens.Brush("NekoDimBrush"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(8, 18, 8, 18),
                });
                return;
            }

            int index = Math.Clamp(instanceCombo.SelectedIndex, 0, instances.Count - 1);
            InstanceInfo info = instances[index];
            payloadCount.Text = info.Name;

            string instanceDirectory = FindInstanceContentDirectory(info) ?? string.Empty;
            string versionId = instanceDirectory.Length > 0
                ? Path.GetFileName(Path.TrimEndingDirectorySeparator(instanceDirectory))
                : info.Name;
            void AddRow(string icon, string title, string detail) =>
                payloadPanel.Children.Add(PayloadRow(icon, title, detail));

            AddRow("IconFluentDocument", "manifest.json", L.T("Creator.Solo.Payload.Manifest", "整合包标识、版本、加载器与安装开关"));
            AddRow("IconFluentImage", "icon.png", L.T("Creator.Solo.Payload.Icon", "NekoSolo 图标"));
            AddRow("IconFluentBox", "files/", L.T("Creator.Solo.Payload.Files", "Mofumofu 启动器与运行库"));
            AddRow("IconFluentBox", "minecraft/versions/" + versionId + "/", L.T("Creator.Solo.Payload.Instance", "实例目录（mods、config、saves 等）"));

            string gameDirectory = YamlRead.GameDirectory;
            if (!string.IsNullOrWhiteSpace(gameDirectory))
            {
                string parent = (info.Version ?? string.Empty).Trim();
                if (parent.Length > 0 && !string.Equals(parent, versionId, StringComparison.OrdinalIgnoreCase))
                {
                    AddRow("IconFluentBox", "minecraft/versions/" + parent + "/", L.T("Creator.Solo.Payload.Parent", "继承版本（仅元数据与客户端 jar）"));
                }

                AddRow("IconFluentBox", "minecraft/libraries/", L.T("Creator.Solo.Payload.Libraries", "游戏依赖库"));
                AddRow("IconFluentBox", "minecraft/assets/", L.T("Creator.Solo.Payload.Assets", "游戏资源文件"));

                foreach (string folder in new[] { "mods", "config", "defaultconfigs", "resourcepacks", "shaderpacks", "saves", "kubejs", "scripts" })
                {
                    bool shared = Directory.Exists(Path.Combine(gameDirectory, folder));
                    bool inInstance = instanceDirectory.Length > 0 && Directory.Exists(Path.Combine(instanceDirectory, folder));
                    if (!shared && !inInstance) continue;
                    string detail = shared && inInstance
                        ? L.T("Creator.Solo.Payload.FolderBoth", "游戏根目录共享目录与实例目录")
                        : shared
                            ? L.T("Creator.Solo.Payload.FolderGame", "游戏根目录共享目录")
                            : L.T("Creator.Solo.Payload.FolderInstance", "仅实例目录");
                    AddRow("IconFluentBox", "minecraft/" + folder + "/", detail);
                }

                foreach (string fileName in new[] { "options.txt", "servers.dat" })
                {
                    if (File.Exists(Path.Combine(gameDirectory, fileName)))
                        AddRow("IconFluentDocument", "minecraft/" + fileName, L.T("Creator.Solo.Payload.GameFile", "游戏根目录文件"));
                }
            }

            bool embedJava = includeJava.IsChecked == true;
            AddRow("IconFluentCode", "jre/", embedJava
                ? L.T("Creator.Solo.Payload.JavaOn", "内嵌 Java 运行时（写入包内）")
                : L.T("Creator.Solo.Payload.JavaOff", "未内嵌，安装器将使用本机 Java"));
        }

        void ReloadInstances()
        {
            int previous = instanceCombo.SelectedIndex;
            instances = RealInstances();
            instanceCombo.ItemsSource = instances.Select((InstanceInfo instance) => instance.Name).ToList();
            instanceCombo.SelectedIndex = instances.Count == 0 ? -1 : Math.Clamp(previous, 0, instances.Count - 1);
            RefreshManifest();
        }

        static Control PayloadRow(string iconKind, string title, string detail)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
            row.Children.Add(new Border
            {
                Width = 28,
                Height = 28,
                CornerRadius = UiShapes.IconContainer,
                Background = ThemeTokens.Brush("NekoAccentSoftBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new IconParkIcon
                {
                    Kind = iconKind,
                    Width = 14,
                    Height = 14,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            });

            var text = new StackPanel
            {
                Spacing = 1,
                Margin = new Thickness(10, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            text.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 12.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = ThemeTokens.Brush("NekoTextBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            text.Children.Add(new TextBlock
            {
                Text = detail,
                FontSize = 11,
                Foreground = ThemeTokens.Brush("NekoDimBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
            Grid.SetColumn(text, 1);
            row.Children.Add(text);

            return new Border
            {
                Child = row,
                Padding = new Thickness(8, 7),
                CornerRadius = UiShapes.Button,
                Background = Brushes.Transparent,
            };
        }
    }

    /// <summary>
    /// 导出整合包：按勾选内容与格式真正生成 .mrpack 或 MultiMC/Prism 实例包。
    /// 勾选项来自 <see cref="ModrinthBundleMake.CollectContent"/>，不再传空清单（那样打包器会直接拒绝）。
    /// </summary>
    private static async Task<(bool Ok, string OutputPath, string Message)> TryExportModpackWithCoreAsync(
        InstanceInfo instance, string version, string? outputDirectory,
        bool includeConfig, bool includeMods, bool prismFormat,
        ProgressBar progressBar, TextBlock status)
    {
        try
        {
            string? contentDirectory = FindInstanceContentDirectory(instance);
            if (contentDirectory == null)
            {
                return (Ok: false, OutputPath: string.Empty, Message: L.T("Creator.Modpack.Reason.NoInstanceDir", "本机没有对应的 .minecraft/versions 目录"));
            }

            string target = (outputDirectory ?? string.Empty).Trim();
            if (target.Length == 0)
            {
                return (Ok: false, OutputPath: string.Empty, Message: L.T("Creator.Modpack.Reason.NoOutputDir", "输出目录为空"));
            }

            Directory.CreateDirectory(target);

            var options = BuildExportOptions(instance, version, contentDirectory, includeConfig, includeMods);
            if (options.IncludedPaths.Count == 0)
            {
                return (Ok: false, OutputPath: string.Empty,
                    Message: L.T("Creator.Modpack.Reason.NothingSelected", "这个实例里没有可打包的内容（勾选项对应的目录都是空的）"));
            }

            string extension = prismFormat ? ".zip" : ".mrpack";
            string outputPath = Path.Combine(target, SanitizeFileName(instance.Name) + "-" + version + extension);
            var reporter = new Progress<ModpackExportProgress>(report => Dispatcher.UIThread.Post(() =>
            {
                progressBar.Value = report.Total > 0
                    ? Math.Clamp((double)report.Current * 100.0 / report.Total, 0.0, 100.0)
                    : 0.0;
                status.Text = L.T("Creator.Modpack.Status.Progress", "{0}（{1}/{2}）", report.Phase, report.Current, report.Total);
            }));

            string written = prismFormat
                ? (await PrismBundleMake.ExportAsync(options, contentDirectory, outputPath, reporter)).OutputPath
                : (await ModrinthBundleMake.ExportAsync(options, contentDirectory, outputPath, reporter)).OutputPath;

            if (string.IsNullOrWhiteSpace(written))
            {
                return (Ok: false, OutputPath: string.Empty, Message: L.T("Creator.Modpack.Reason.NoOutputFile", "打包器没有返回输出文件"));
            }

            AppLog("INFO", "创作中心导出整合包：" + written);
            return (Ok: true, OutputPath: written, Message: string.Empty);
        }
        catch (Exception ex)
        {
            AppLog("WARN", "创作中心导出整合包失败：" + ex.Message);
            return (Ok: false, OutputPath: string.Empty, Message: ex.Message);
        }
    }

    /// <summary>导出选项：勾选项映射到实例内容分类，并带上真实的加载器版本。</summary>
    private static ModpackExportOptions BuildExportOptions(
        InstanceInfo instance, string version, string contentDirectory, bool includeConfig, bool includeMods)
    {
        var options = new ModpackExportOptions
        {
            PackName = instance.Name,
            PackVersion = version,
            MinecraftVersion = instance.Version,
            LoaderName = instance.Loader,
            LoaderVersion = ResolveLoaderVersion(instance),
            Description = L.T("Creator.Modpack.Description", "{0} · 由 Mofumofu 创作中心导出", instance.Name),
            ResolveModrinthLinks = true,
        };

        foreach (ModpackContentItem item in ModrinthBundleMake.CollectContent(contentDirectory))
        {
            bool isMod = item.Category == ModrinthBundleMake.CategoryMods;
            bool isConfig = item.Category is ModrinthBundleMake.CategoryConfig or ModrinthBundleMake.CategoryRoot;
            if (isMod && !includeMods) continue;
            if (isConfig && !includeConfig) continue;

            options.IncludedPaths.Add(item.RelativePath);
        }

        return options;
    }

    /// <summary>
    /// 从实例版本 id 里读出加载器版本：Fabric/Quilt 形如 <c>fabric-loader-0.16.10-1.21.4</c>，
    /// Forge 形如 <c>forge-1.21.4-54.0.0</c>，NeoForge 形如 <c>neoforge-21.8.54</c>。
    /// 读不出来就留空——索引里不写加载器依赖，安装方会提示需要手动装加载器。
    /// </summary>
    internal static string ResolveLoaderVersion(InstanceInfo instance)
    {
        foreach (string candidate in new[] { instance.Name, instance.Version })
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;

            string id = candidate.Trim().ToLowerInvariant();
            string? version = id switch
            {
                _ when id.StartsWith("fabric-loader-", StringComparison.Ordinal) => Between(id, "fabric-loader-", "-"),
                _ when id.StartsWith("quilt-loader-", StringComparison.Ordinal) => Between(id, "quilt-loader-", "-"),
                _ when id.StartsWith("neoforge-", StringComparison.Ordinal) => id["neoforge-".Length..],
                _ when id.StartsWith("forge-", StringComparison.Ordinal) => id["forge-".Length..],
                _ => null,
            };

            if (string.IsNullOrWhiteSpace(version)) continue;

            // forge-1.21.4-54.0.0：去掉前缀的 Minecraft 版本段
            if (version.StartsWith(instance.Version.ToLowerInvariant() + "-", StringComparison.Ordinal))
            {
                version = version[(instance.Version.Length + 1)..];
            }

            if (!string.IsNullOrWhiteSpace(version)) return version;
        }

        return string.Empty;

        static string? Between(string value, string prefix, string separator)
        {
            string rest = value[prefix.Length..];
            int index = rest.LastIndexOf(separator, StringComparison.Ordinal);
            return index > 0 ? rest[..index] : rest;
        }
    }

    private static Dictionary<string, object?> BuildSoloManifest(InstanceInfo instance, string version, bool silent,
        bool hasJava, bool simpleMode, string updateLink)
    {
        string selectedAccountName = LocalSettings.Current.SelectedAccountName;
        // 清单字段由打包器统一生成，保证预览、导出与安装器解析的是同一份契约
        return SoloPackageBuilder.CreateManifest(
            SlugOf(instance.Name), instance.Name, version,
            string.IsNullOrWhiteSpace(selectedAccountName) ? "Mofumofu" : selectedAccountName,
            L.T("Creator.Solo.PackDescription", "{0} · NekoSolo 整合包", instance.Name),
            instance.Version, instance.Loader, instance.Name, silent, hasJava, simpleMode, updateLink);
    }

    private static string SlugOf(string value)
    {
        StringBuilder stringBuilder = new StringBuilder(value.Length);
        string text = value.ToLowerInvariant();
        foreach (char c in text)
        {
            if (c < '\u0080' && char.IsLetterOrDigit(c))
            {
                stringBuilder.Append(c);
            }
            else if ((c == ' ' || c == '-' || c == '_') ? true : false)
            {
                stringBuilder.Append('-');
            }
        }
        string text2 = stringBuilder.ToString().Trim('-');
        while (text2.Contains("--", StringComparison.Ordinal))
        {
            text2 = text2.Replace("--", "-", StringComparison.Ordinal);
        }
        return (text2.Length == 0) ? "mofumofu-pack" : text2;
    }

    private static async Task<(bool Ok, string Path, int Files, long Size, string Message)> CreateSoloPackageAsync(
        InstanceInfo instance, string version, string targetZipPath, bool hasJava, bool silent,
        bool simpleMode, string updateLink, ProgressBar progressBar, TextBlock status)
    {
        string? contentDirectory = FindInstanceContentDirectory(instance);
        if (contentDirectory is null)
            return (false, string.Empty, 0, 0, L.T("Creator.Solo.Status.NoInstanceDir", "找不到实例目录，无法生成 NekoSolo 包"));
        // 安装器只把 http/https 当成更新入口，别的写法写进包里也不会有按钮，不如当场拦下
        string link = updateLink.Trim();
        if (link.Length > 0 && !link.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !link.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return (false, string.Empty, 0, 0, L.T("Creator.Solo.Status.BadUpdateLink", "更新链接必须以 http:// 或 https:// 开头"));
        try
        {
            if (!OperatingSystem.IsWindows()) throw new InvalidOperationException("NekoSolo 安装包需要在 Windows 启动器中导出。");
            string versionId = Path.GetFileName(Path.TrimEndingDirectorySeparator(contentDirectory));
            var profile = new MofuCore.Launch.VersionLoader().Load(YamlRead.GameDirectory, versionId);
            string? javaHome = null;
            if (hasJava)
            {
                string? java = await MofuCore.Java.JavaPathSearch.FindJavaExecutableAsync(
                    string.IsNullOrWhiteSpace(instance.JavaPath) ? YamlRead.JavaExecutable : instance.JavaPath,
                    requiredMajorVersion: profile.RequiredJavaMajorVersion,
                    runtimeDirectory: MofuCore.Java.JavaDownload.GetRuntimeDirectory(YamlRead.GameDirectory));
                if (java is null) throw new InvalidOperationException("未找到可内嵌的 Java，请先安装 Java 或取消内嵌选项。");
                javaHome = Path.GetDirectoryName(Path.GetDirectoryName(java));
            }
            var manifest = BuildSoloManifest(instance, version, silent, javaHome is not null, simpleMode, link);
            manifest["versionId"] = versionId;
            string manifestJson = JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true });
            byte[] icon;
            using (WriteableBitmap bitmap = CreatePackIconBitmap(ThemeTokens.Color("NekoAccentBrush"), 64))
            using (var memory = new MemoryStream())
            {
                bitmap.Save(memory, PngBitmapEncoderOptions.Default);
                icon = memory.ToArray();
            }
            IProgress<(int Done, int Total)> reporter = new Progress<(int Done, int Total)>(value =>
            {
                progressBar.Value = value.Done * 100.0 / value.Total;
                status.Text = L.T("Creator.Solo.Status.Writing", "正在写入 NekoSolo 包…{0}/{1}", value.Done, value.Total);
            });
            string launcher = Environment.ProcessPath ?? throw new InvalidOperationException("找不到当前启动器。");
            string gameDirectory = YamlRead.GameDirectory;
            var result = await Task.Run(() => SoloPackageBuilder.Build(targetZipPath, launcher, gameDirectory,
                versionId, manifestJson, icon, javaHome, reporter));
            return (true, targetZipPath, result.Files, result.Size, string.Empty);
        }
        catch (Exception ex)
        {
            AppLog("ERROR", "创作中心生成 NekoSolo 包失败：" + ex.Message);
            return (false, string.Empty, 0, 0, L.T("Creator.Solo.Status.Failed", "生成 NekoSolo 包失败：{0}", ex.Message));
        }
    }

    private static List<string> ParseStyleFiles(TextBox stylesBox)
    {
        List<string> list = new List<string>();
        string[] array = (stylesBox.Text ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries);
        foreach (string text in array)
        {
            string text2 = SanitizeFileName(text.Trim());
            if (text2.Length != 0)
            {
                if (!text2.EndsWith(".css", StringComparison.OrdinalIgnoreCase))
                {
                    text2 += ".css";
                }
                list.Add(text2);
            }
        }
        return list;
    }

    private static string PluginEntryTemplate(string pluginName)
    {
        string text = (string.IsNullOrWhiteSpace(pluginName) ? "My plugin" : pluginName);
        return "// Mofumofu plugin entry: the launcher calls the default export when the plugin loads.\n// Plugin: " + text + "\nexport default function activate(api) {\n  const { registerWidget, log } = api;\n\n  registerWidget({\n    id: \"hello\",\n    title: \"" + (string.IsNullOrWhiteSpace(pluginName) ? "Hello" : pluginName.Replace("\"", "'")) + "\",\n    description: \"My first Mofumofu widget\",\n    render: () => null,\n  });\n\n  log(\"plugin activated\");\n}\n";
    }

    private static int CreatePluginScaffold(string directory, string yamlText, string entryName, string iconName, IReadOnlyList<string> styleFiles, string pluginName, Color accent)
    {
        Directory.CreateDirectory(directory);
        string text = Path.Combine(directory, "assets");
        Directory.CreateDirectory(text);
        UTF8Encoding encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        File.WriteAllText(Path.Combine(directory, "plugin.yaml"), yamlText, encoding);
        File.WriteAllText(Path.Combine(directory, entryName), PluginEntryTemplate(pluginName), encoding);
        File.WriteAllText(Path.Combine(text, "README.txt"), "Put static assets used by this plugin here (images, css, ...).\n", encoding);
        if (!string.IsNullOrWhiteSpace(iconName) && iconName.IndexOfAny(Path.GetInvalidFileNameChars()) < 0)
        {
            using WriteableBitmap writeableBitmap = CreatePackIconBitmap(accent, 64);
            using FileStream stream = File.Create(Path.Combine(directory, iconName));
            writeableBitmap.Save(stream, PngBitmapEncoderOptions.Default);
        }
        foreach (string styleFile in styleFiles)
        {
            File.WriteAllText(Path.Combine(directory, styleFile), "/* Custom styles injected globally by the launcher. */\n", encoding);
        }
        return Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Count();
    }

    private static (int Files, long Size) ZipDirectoryContents(string sourceDirectory, string zipPath)
    {
        string? directoryName = Path.GetDirectoryName(zipPath);
        if (!string.IsNullOrWhiteSpace(directoryName))
        {
            Directory.CreateDirectory(directoryName);
        }
        if (File.Exists(zipPath))
        {
            File.Delete(zipPath);
        }
        int num = 0;
        using (ZipArchive zipArchive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            foreach (string item in Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories))
            {
                string entryName = Path.GetRelativePath(sourceDirectory, item).Replace('\\', '/');
                ZipArchiveEntry zipArchiveEntry = zipArchive.CreateEntry(entryName, CompressionLevel.Optimal);
                using FileStream fileStream = File.OpenRead(item);
                using Stream destination = zipArchiveEntry.Open();
                fileStream.CopyTo(destination);
                num++;
            }
        }
        return (Files: num, Size: new FileInfo(zipPath).Length);
    }

    internal static string? FindInstanceContentDirectory(InstanceInfo instance)
    {
        try
        {
            string gameDirectory = YamlRead.GameDirectory;
            if (string.IsNullOrWhiteSpace(gameDirectory))
            {
                return null;
            }
            string[] source = new string[2]
            {
                Path.Combine(gameDirectory, "versions", instance.Name),
                Path.Combine(gameDirectory, "versions", instance.Version)
            };
            return source.FirstOrDefault(Directory.Exists);
        }
        catch
        {
            return null;
        }
    }

    internal static List<InstanceInfo> RealInstances()
    {
        List<InstanceInfo> list = new List<InstanceInfo>();
        try
        {
            string text = (YamlRead.GameDirectory ?? string.Empty).Trim();
            if (text.Length == 0 || !Directory.Exists(text))
            {
                return list;
            }
            string path = Path.Combine(text, "versions");
            if (!Directory.Exists(path))
            {
                return list;
            }
            int maximumMemoryMb = YamlRead.LoadGlobalLaunchSettings().MaximumMemoryMb;
            HashSet<string> hiddenBaseIds = InstanceCatalog.GetHiddenBaseVersionIds(text);
            string[] directories = Directory.GetDirectories(path);
            foreach (string text2 in directories)
            {
                string fileName = Path.GetFileName(text2);
                if (string.IsNullOrWhiteSpace(fileName) || hiddenBaseIds.Contains(fileName))
                {
                    continue;
                }
                string path2 = Path.Combine(text2, fileName + ".json");
                if (File.Exists(path2))
                {
                    try
                    {
                        MofuCore.Launch.LaunchProfile launchProfile = new MofuCore.Launch.VersionLoader().Load(text, fileName);
                        string text3 = (launchProfile.InheritsFrom + " " + launchProfile.MainClass + " " + launchProfile.SourceId + " " + fileName).ToLowerInvariant();
                        string loader;
                        if (text3.Contains("neoforge"))
                        {
                            loader = "NeoForge";
                        }
                        else if (text3.Contains("quilt"))
                        {
                            loader = "Quilt";
                        }
                        else if (text3.Contains("fabric"))
                        {
                            loader = "Fabric";
                        }
                        else
                        {
                            loader = (text3.Contains("forge") ? "Forge" : "Vanilla");
                        }
                        string version = !string.IsNullOrWhiteSpace(launchProfile.InheritsFrom)
                            ? launchProfile.InheritsFrom
                            : !string.IsNullOrWhiteSpace(launchProfile.ClientVersion) ? launchProfile.ClientVersion : fileName;
                        int count = realModNames(text2).Count;
                        list.Add(new InstanceInfo(fileName, fileName, version, loader, InstanceIcons.AssetPath("vanilla"), File.GetLastWriteTime(path2).ToString("yyyy-MM-dd HH:mm"), string.Empty, YamlRead.JavaExecutable, maximumMemoryMb, count, 0));
                    }
                    catch (Exception)
                    {
                    }
                }
            }
        }
        catch (Exception)
        {
        }
        return list;
        static List<string> realModNames(string directory)
        {
            try
            {
                string path3 = Path.Combine(directory, "mods");
                if (!Directory.Exists(path3))
                {
                    string path4 = (YamlRead.GameDirectory ?? string.Empty).Trim();
                    path3 = Path.Combine(path4, "mods");
                }
                return Directory.Exists(path3) ? (from name in Directory.GetFiles(path3, "*.jar").Select(Path.GetFileName)
                    where name != null
                    select (name)).ToList() : new List<string>();
            }
            catch (Exception)
            {
                return new List<string>();
            }
        }
    }

}
