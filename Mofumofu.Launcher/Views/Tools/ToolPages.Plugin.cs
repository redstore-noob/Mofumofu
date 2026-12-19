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

namespace Mofumofu.Launcher.Views;

internal static partial class ToolPages
{
    private static void BuildPluginPage(Panel content)
    {
        TextBox idBox = ToolUi.Input("my-plugin", "my-plugin");
        idBox.Width = 220;
        TextBox nameBox = ToolUi.Input(L.T("Creator.Plugin.NameDefault", "我的插件"), L.T("Creator.Plugin.NamePlaceholder", "显示名称"));
        nameBox.Width = 220;
        TextBox versionBox = ToolUi.Input("1.0.0");
        versionBox.Width = 160;
        TextBox apiBox = ToolUi.Input("1");
        apiBox.Width = 160;
        TextBox authorBox = ToolUi.Input("Mofumofu");
        authorBox.Width = 220;
        TextBox descBox = ToolUi.Input(L.T("Creator.Plugin.DescDefault", "在桌面加一个小组件"), L.T("Creator.Plugin.DescPlaceholder", "一句话简介"));
        descBox.Width = 280;
        TextBox entryBox = ToolUi.Input("index.js");
        entryBox.Width = 220;
        TextBox iconBox = ToolUi.Input("icon.png");
        iconBox.Width = 220;
        TextBox stylesBox = ToolUi.Input("theme.css", L.T("Creator.Plugin.StylesPlaceholder", "逗号分隔，可留空"));
        stylesBox.Width = 280;
        TextBlock idError = ToolUi.Caption(string.Empty);
        (string Key, string Label, ToggleSwitch Box)[] permissions = new (string, string, ToggleSwitch)[5]
        {
            ("network", L.T("Creator.Plugin.Perm.Network", "网络访问（下载 / 请求 API）"), ToolUi.Switch()),
            ("filesystem", L.T("Creator.Plugin.Perm.FileSystem", "文件读写（配置 / 日志）"), ToolUi.Switch()),
            ("notifications", L.T("Creator.Plugin.Perm.Notifications", "系统通知"), ToolUi.Switch()),
            ("commands", L.T("Creator.Plugin.Perm.Commands", "注册启动器命令"), ToolUi.Switch()),
            ("widgets", L.T("Creator.Plugin.Perm.Widgets", "注册桌面小组件"), ToolUi.Switch(isChecked: true))
        };
        SelectableTextBlock yaml = ToolUi.Code(string.Empty);
        TextBlock status = ToolUi.Caption(L.T("Creator.Plugin.Status.Init", "id 只允许字母、数字、连字符与下划线；创建后不可修改。"));
        TextBox[] array = new TextBox[9] { idBox, nameBox, versionBox, apiBox, authorBox, descBox, entryBox, iconBox, stylesBox };
        foreach (TextBox textBox in array)
        {
            textBox.TextChanged += (object? _, TextChangedEventArgs _) =>
            {
                Refresh();
            };
        }
        (string, string, ToggleSwitch)[] array2 = permissions;
        for (int num = 0; num < array2.Length; num++)
        {
            ToggleSwitch item = array2[num].Item3;
            item.Click += (object? _, RoutedEventArgs _) =>
            {
                Refresh();
            };
        }
        Refresh();
        Button create = ToolUi.PrimaryButton(L.T("Creator.Plugin.Create", "创建插件骨架"));
        Button package = ToolUi.GhostButton(L.T("Creator.Plugin.Package", "打包 .nekoex"));
        Button button = ToolUi.GhostButton(L.T("Creator.Plugin.Copy", "复制 plugin.yaml"));
        Button button2 = ToolUi.GhostButton(L.T("Creator.Plugin.OpenFolder", "打开插件目录"));
        string? createdPluginDirectory = null;
        button2.Click += (object? _, RoutedEventArgs _) =>
        {
            OpenFolder(createdPluginDirectory ?? PluginRoot);
        };
        create.Click += async (object? _, RoutedEventArgs _) =>
        {
            string id = (idBox.Text ?? string.Empty).Trim();
            if (ValidateId(id).Length > 0)
            {
                Shell.Toast(L.T("Creator.Plugin.Toast.FixId", "请先修正插件 id"));
            }
            else
            {
                IStorageProvider? storage = TopLevel.GetTopLevel(create)?.StorageProvider;
                if (storage == null)
                {
                    Shell.Toast(L.T("Creator.Common.NoStorage", "文件对话框不可用"));
                }
                else
                {
                    IReadOnlyList<IStorageFolder> folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
                    {
                        Title = L.T("Creator.Plugin.Create.Title", "选择插件创建位置"),
                        AllowMultiple = false
                    });
                    if (folders.Count != 0)
                    {
                        try
                        {
                            create.IsEnabled = false;
                            Stopwatch stopwatch = Stopwatch.StartNew();
                            string parent = folders[0].Path.LocalPath;
                            string target = Path.Combine(parent, id);
                            string entryName = (string.IsNullOrWhiteSpace(Value(entryBox)) ? "index.js" : Value(entryBox));
                            string iconName = (string.IsNullOrWhiteSpace(Value(iconBox)) ? "icon.png" : Value(iconBox));
                            string yamlText = yaml.Text ?? string.Empty;
                            List<string> styles = ParseStyleFiles(stylesBox);
                            string pluginName = Value(nameBox);
                            Color accent = ThemeTokens.Color("NekoAccentBrush");
                            int fileCount = await Task.Run(() => CreatePluginScaffold(target, yamlText, entryName, iconName, styles, pluginName, accent));
                            stopwatch.Stop();
                            createdPluginDirectory = target;
                            status.Text = L.T("Creator.Plugin.Status.Created", "已创建插件骨架：{0}（{1} 个文件，{2} ms）", target, fileCount, stopwatch.ElapsedMilliseconds);
                            Shell.Toast(L.T("Creator.Plugin.Toast.Created", "插件骨架已创建：{0}", target));
                            AppLog("INFO", $"创作中心创建插件骨架：{target}（{fileCount} 个文件）");
                        }
                        catch (Exception ex)
                        {
                            Exception ex2 = ex;
                            status.Text = L.T("Creator.Plugin.Status.CreateFailed", "创建插件骨架失败：{0}", ex2.Message);
                            Shell.Toast(status.Text);
                        }
                        finally
                        {
                            create.IsEnabled = true;
                        }
                    }
                }
            }
        };
        package.Click += async (object? _, RoutedEventArgs _) =>
        {
            if (createdPluginDirectory == null || !Directory.Exists(createdPluginDirectory))
            {
                Shell.Toast(L.T("Creator.Plugin.Toast.NeedScaffold", "请先创建插件骨架再打包"));
            }
            else
            {
                IStorageProvider? storage = TopLevel.GetTopLevel(package)?.StorageProvider;
                if (storage == null)
                {
                    Shell.Toast(L.T("Creator.Common.NoStorage", "文件对话框不可用"));
                }
                else
                {
                    string id = (idBox.Text ?? string.Empty).Trim();
                    string version = (string.IsNullOrWhiteSpace(Value(versionBox)) ? "1.0.0" : Value(versionBox));
                    IStorageFile? file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
                    {
                        Title = L.T("Creator.Plugin.Package.Title", "打包插件"),
                        SuggestedFileName = SanitizeFileName(id) + "-" + SanitizeFileName(version) + ".nekoex",
                        DefaultExtension = "nekoex",
                        FileTypeChoices = new FilePickerFileType[1]
                        {
                            new FilePickerFileType(L.T("Creator.Plugin.Package.FileType", "Mofumofu 插件包"))
                            {
                                Patterns = new string[1] { "*.nekoex" }
                            }
                        }
                    });
                    if (file != null)
                    {
                        try
                        {
                            package.IsEnabled = false;
                            Stopwatch stopwatch = Stopwatch.StartNew();
                            string target = file.Path.LocalPath;
                            var (fileCount, size) = await Task.Run(() => ZipDirectoryContents(createdPluginDirectory, target));
                            stopwatch.Stop();
                            status.Text = L.T("Creator.Plugin.Status.Packaged", "已打包：{0}（{1} 个文件，{2}，{3} ms）", target, fileCount, FormatSize(size), stopwatch.ElapsedMilliseconds);
                            Shell.Toast(L.T("Creator.Plugin.Toast.Packaged", "插件已打包：{0}", target));
                            AppLog("INFO", $"创作中心打包插件：{target}（{fileCount} 个文件）");
                        }
                        catch (Exception ex)
                        {
                            Exception ex2 = ex;
                            status.Text = L.T("Creator.Plugin.Status.PackageFailed", "打包插件失败：{0}", ex2.Message);
                            Shell.Toast(status.Text);
                        }
                        finally
                        {
                            package.IsEnabled = true;
                        }
                    }
                }
            }
        };
        button.Click += async (object? _, RoutedEventArgs _) =>
        {
            await CopyToClipboardAsync(yaml, yaml.Text ?? string.Empty);
            Shell.Toast(L.T("Creator.Plugin.Toast.Copied", "plugin.yaml 已复制到剪贴板"));
        };
        StackPanel stackPanel2 = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8.0,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        stackPanel2.Children.Add(button2);
        stackPanel2.Children.Add(package);
        stackPanel2.Children.Add(create);

        var fieldsGroup = ToolUi.Group("IconFluentPuzzle",
            L.T("Creator.Plugin.Card.Title", "清单字段"),
            L.T("Creator.Plugin.Card.Hint", "填写后会实时生成 plugin.yaml"),
            ToolUi.RowWithHintControl(L.T("Creator.Plugin.Id", "插件 id"), idError, idBox),
            ToolUi.Row(L.T("Creator.Plugin.Name", "名称"), nameBox),
            ToolUi.Row(L.T("Creator.Modpack.Version", "版本号"), versionBox),
            ToolUi.Row(L.T("Creator.Plugin.ApiVersion", "API 版本"), apiBox),
            ToolUi.Row(L.T("Creator.Plugin.Author", "作者"), authorBox),
            ToolUi.Row(L.T("Creator.Plugin.Desc", "简介"), descBox),
            ToolUi.Row(L.T("Creator.Plugin.Entry", "入口文件"), entryBox),
            ToolUi.Row(L.T("Creator.Plugin.Icon", "图标文件"), iconBox),
            ToolUi.Row(L.T("Creator.Plugin.Styles", "样式文件"),
                L.T("Creator.Plugin.StylesPlaceholder", "逗号分隔，可留空"), stylesBox));

        var permissionRows = new List<Control>();
        foreach (var (_, label, box) in permissions)
        {
            permissionRows.Add(ToolUi.Row(label, box));
        }
        var permissionsGroup = ToolUi.Group("IconFluentCheck",
            L.T("Creator.Plugin.Permissions", "权限声明"), null,
            permissionRows.ToArray());

        var yamlGroup = ToolUi.FullWidth(ToolUi.Group("IconFluentDocument", "plugin.yaml", null,
            ToolUi.SoftBlock(yaml),
            ToolUi.Actions(button)));

        var actionsGroup = ToolUi.FullWidth(ToolUi.Group("IconFluentBox",
            L.T("Creator.Plugin.Actions.Title", "创建与打包"), null,
            stackPanel2,
            status));

        // 字段与权限半宽并排，yaml 预览与操作区整行放后面
        content.Children.Add(fieldsGroup);
        content.Children.Add(permissionsGroup);
        content.Children.Add(yamlGroup);
        content.Children.Add(actionsGroup);
        void Refresh()
        {
            string text = (idBox.Text ?? string.Empty).Trim();
            string text2 = ValidateId(text);
            idError.Text = text2;
            idError.Foreground = ((text2.Length > 0) ? ThemeTokens.Brush("NekoDangerBrush") : ThemeTokens.Brush("NekoMutedBrush"));
            StringBuilder stringBuilder = new StringBuilder();
            stringBuilder.AppendLine("# Mofumofu 插件清单");
            StringBuilder stringBuilder2 = stringBuilder;
            StringBuilder stringBuilder3 = stringBuilder2;
            StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(4, 1, stringBuilder2);
            handler.AppendLiteral("id: ");
            handler.AppendFormatted(Quote((text.Length > 0) ? text : "my-plugin"));
            stringBuilder3.AppendLine(ref handler);
            stringBuilder2 = stringBuilder;
            StringBuilder stringBuilder4 = stringBuilder2;
            handler = new StringBuilder.AppendInterpolatedStringHandler(6, 1, stringBuilder2);
            handler.AppendLiteral("name: ");
            handler.AppendFormatted(Quote(Value(nameBox)));
            stringBuilder4.AppendLine(ref handler);
            stringBuilder2 = stringBuilder;
            StringBuilder stringBuilder5 = stringBuilder2;
            handler = new StringBuilder.AppendInterpolatedStringHandler(9, 1, stringBuilder2);
            handler.AppendLiteral("version: ");
            handler.AppendFormatted(Quote(Value(versionBox)));
            stringBuilder5.AppendLine(ref handler);
            stringBuilder2 = stringBuilder;
            StringBuilder stringBuilder6 = stringBuilder2;
            handler = new StringBuilder.AppendInterpolatedStringHandler(12, 1, stringBuilder2);
            handler.AppendLiteral("apiVersion: ");
            handler.AppendFormatted(Quote(Value(apiBox)));
            stringBuilder6.AppendLine(ref handler);
            stringBuilder2 = stringBuilder;
            StringBuilder stringBuilder7 = stringBuilder2;
            handler = new StringBuilder.AppendInterpolatedStringHandler(8, 1, stringBuilder2);
            handler.AppendLiteral("author: ");
            handler.AppendFormatted(Quote(Value(authorBox)));
            stringBuilder7.AppendLine(ref handler);
            stringBuilder2 = stringBuilder;
            StringBuilder stringBuilder8 = stringBuilder2;
            handler = new StringBuilder.AppendInterpolatedStringHandler(13, 1, stringBuilder2);
            handler.AppendLiteral("description: ");
            handler.AppendFormatted(Quote(Value(descBox)));
            stringBuilder8.AppendLine(ref handler);
            stringBuilder2 = stringBuilder;
            StringBuilder stringBuilder9 = stringBuilder2;
            handler = new StringBuilder.AppendInterpolatedStringHandler(7, 1, stringBuilder2);
            handler.AppendLiteral("entry: ");
            handler.AppendFormatted(Quote(Value(entryBox)));
            stringBuilder9.AppendLine(ref handler);
            stringBuilder2 = stringBuilder;
            StringBuilder stringBuilder10 = stringBuilder2;
            handler = new StringBuilder.AppendInterpolatedStringHandler(6, 1, stringBuilder2);
            handler.AppendLiteral("icon: ");
            handler.AppendFormatted(Quote(Value(iconBox)));
            stringBuilder10.AppendLine(ref handler);
            string[] array4 = (from text3 in (stylesBox.Text ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries)
                select text3.Trim() into text3
                where text3.Length > 0
                select text3).ToArray();
            if (array4.Length != 0)
            {
                stringBuilder.AppendLine("styles:");
                string[] array5 = array4;
                foreach (string value in array5)
                {
                    stringBuilder2 = stringBuilder;
                    StringBuilder stringBuilder11 = stringBuilder2;
                    handler = new StringBuilder.AppendInterpolatedStringHandler(4, 1, stringBuilder2);
                    handler.AppendLiteral("  - ");
                    handler.AppendFormatted(Quote(value));
                    stringBuilder11.AppendLine(ref handler);
                }
            }
            else
            {
                stringBuilder.AppendLine("styles: []");
            }
            stringBuilder.AppendLine("permissions:");
            (string, string, ToggleSwitch)[] array6 = permissions;
            for (int num4 = 0; num4 < array6.Length; num4++)
            {
                (string, string, ToggleSwitch) tuple2 = array6[num4];
                string item4 = tuple2.Item1;
                ToggleSwitch item5 = tuple2.Item3;
                stringBuilder2 = stringBuilder;
                StringBuilder stringBuilder12 = stringBuilder2;
                handler = new StringBuilder.AppendInterpolatedStringHandler(4, 2, stringBuilder2);
                handler.AppendLiteral("  ");
                handler.AppendFormatted(item4);
                handler.AppendLiteral(": ");
                handler.AppendFormatted(item5.IsChecked == true);
                stringBuilder12.AppendLine(ref handler);
            }
            yaml.Text = stringBuilder.ToString().TrimEnd();
        }
        static string ValidateId(string id)
        {
            if (id.Length == 0)
            {
                return string.Empty;
            }
            if (id.Length > 64)
            {
                return L.T("Creator.Plugin.Error.IdTooLong", "id 过长（上限 64 字符）");
            }
            if (!id.All((char ch) =>
            {
                bool flag = char.IsLetterOrDigit(ch);
                bool flag2 = flag;
                if (!flag2)
                {
                    bool flag3 = ((ch == '-' || ch == '_') ? true : false);
                    flag2 = flag3;
                }
                return flag2;
            }))
            {
                return L.T("Creator.Plugin.Error.IdChars", "只允许字母、数字、连字符与下划线");
            }
            return string.Empty;
        }
    }
}
