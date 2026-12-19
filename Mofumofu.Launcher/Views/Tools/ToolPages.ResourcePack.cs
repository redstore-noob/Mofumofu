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
    private static readonly (string Version, int Format)[] PackFormats =
    {
        ("1.21.4", 46), ("1.21.1", 34), ("1.20.6", 32), ("1.20.4", 22), ("1.20.1", 15),
        ("1.19.4", 13), ("1.18.2", 9), ("1.16.5", 6), ("1.12.2", 3),
    };

    private static void BuildResourcePackPage(Panel content)
    {
        var nameBox = ToolUi.Input("my-resource-pack", L.T("Creator.ResourcePack.NamePlaceholder", "例如 MofuPack"));
        nameBox.Width = 260;
        var descBox = ToolUi.Input(L.T("Creator.ResourcePack.DescDefault", "Mofumofu 风格的原版增强材质"), L.T("Creator.ResourcePack.DescHint", "会写进 pack.mcmeta 的 description"));
        descBox.Width = 260;
        var resolution = ToolUi.Choice(L.T("Creator.ResourcePack.Res16", "16x（原版）"), "32x", "64x", "128x");
        resolution.Width = 200;
        var version = ToolUi.Choice(PackFormats.Select(item => item.Version).ToArray());
        version.Width = 200;
        var metaCode = ToolUi.Code(string.Empty);
        var status = ToolUi.Caption(L.T("Creator.ResourcePack.Status.Init", "填写名称与版本后，右侧会实时生成 pack.mcmeta。"));

        void RefreshMeta()
        {
            var format = PackFormats[Math.Clamp(version.SelectedIndex, 0, PackFormats.Length - 1)].Format;
            var name = (nameBox.Text ?? string.Empty).Trim();
            var description = string.IsNullOrWhiteSpace(descBox.Text) ? name : descBox.Text!.Trim();

            metaCode.Text = "{\n" +
                            "  \"pack\": {\n" +
                            $"    \"pack_format\": {format},\n" +
                            $"    \"description\": {JsonSerializer.Serialize(description ?? string.Empty)}\n" +
                            "  }\n" +
                            "}";
        }

        nameBox.TextChanged += (_, _) => RefreshMeta();
        descBox.TextChanged += (_, _) => RefreshMeta();
        version.SelectionChanged += (_, _) => RefreshMeta();
        RefreshMeta();

        var form = ToolUi.Group("IconFluentImage",
            L.T("Creator.ResourcePack.Card.Title", "资源包信息"),
            L.T("Creator.ResourcePack.Card.Hint", "决定 pack.mcmeta 与目录结构"),
            ToolUi.Row(L.T("Creator.ResourcePack.Name", "资源包名称"), nameBox),
            ToolUi.Row(L.T("Creator.ResourcePack.Desc", "描述"),
                L.T("Creator.ResourcePack.DescHint", "会写进 pack.mcmeta 的 description"), descBox),
            ToolUi.Row(L.T("Creator.ResourcePack.Resolution", "贴图分辨率"), resolution),
            ToolUi.Row(L.T("Creator.ResourcePack.Version", "对应游戏版本"), version));

        var files = new StackPanel { Spacing = 5 };
        foreach (var (glyph, name, info) in new[]
                 {
                     ("IconFolder", "assets/minecraft/textures/block", L.T("Creator.ResourcePack.File.Textures", "12 张贴图")),
                     ("IconFolder", "assets/minecraft/models/item", L.T("Creator.ResourcePack.File.Models", "6 个模型")),
                     ("IconFolder", "assets/minecraft/lang", "zh_cn.json · en_us.json"),
                     ("IconFluentImage", "pack.png", L.T("Creator.ResourcePack.File.Icon", "64 × 64 图标")),
                     ("IconFluentDocument", "pack.mcmeta", L.T("Creator.ResourcePack.File.Mcmeta", "自动生成")),
                 })
        {
            files.Children.Add(ToolUi.FileRow(glyph, name, info));
        }

        var metaCard = ToolUi.FullWidth(ToolUi.Group("IconFluentDocument", "pack.mcmeta",
            null,
            ToolUi.SoftBlock(metaCode)));

        var filesCard = ToolUi.Group("IconFolder",
            L.T("Creator.ResourcePack.Files.Title", "目录结构"),
            L.T("Creator.ResourcePack.Files.Hint", "生成草稿时写入的示例文件"),
            ToolUi.SoftBlock(files));

        var actionRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
        };

        var createButton = ToolUi.PrimaryButton(L.T("Creator.ResourcePack.Create", "生成资源包草稿"));
        var importButton = ToolUi.GhostButton(L.T("Creator.ResourcePack.Import", "导入资源包"));
        var openButton = ToolUi.GhostButton(L.T("Creator.ResourcePack.OpenFolder", "打开草稿目录"));
        var exportButton = ToolUi.GhostButton(L.T("Creator.ResourcePack.Export", "导出 .zip"));

        actionRow.Children.Add(openButton);
        actionRow.Children.Add(importButton);
        actionRow.Children.Add(exportButton);
        actionRow.Children.Add(createButton);

        ResourcePackProject? importedProject = null;

        nameBox.TextChanged += (_, _) => importedProject = null;
        descBox.TextChanged += (_, _) => importedProject = null;
        version.SelectionChanged += (_, _) => importedProject = null;
        resolution.SelectionChanged += (_, _) => importedProject = null;

        string CurrentName() => (nameBox.Text ?? string.Empty).Trim();
        string CurrentDescription(string name) =>
            string.IsNullOrWhiteSpace(descBox.Text) ? name : descBox.Text!.Trim();

        ResourcePackProject BuildCurrentProject(string name)
        {
            var accent = ThemeTokens.Color("NekoAccentBrush");
            return BuildResourcePackProject(
                name,
                CurrentDescription(name),
                CurrentPackFormat(version),
                PackTextureSize(resolution),
                accent);
        }

        createButton.Click += async (_, _) =>
        {
            var name = CurrentName();
            if (name.Length == 0)
            {
                Shell.Toast(L.T("Creator.ResourcePack.Toast.NeedName", "请先填写资源包名称"));
                return;
            }

            try
            {
                createButton.IsEnabled = false;
                var stopwatch = Stopwatch.StartNew();
                var project = importedProject ?? BuildCurrentProject(name);
                await ResourcePackMake.SaveDraftAsync(project);
                stopwatch.Stop();

                importedProject = null;
                status.Text = L.T("Creator.ResourcePack.Status.Drafted",
                    "草稿已保存：{0}（{1} 个文件，{2} ms）",
                    ResourcePackMake.DraftFilePath, project.FileCount, stopwatch.ElapsedMilliseconds);
                Shell.Toast(L.T("Creator.ResourcePack.Toast.Drafted",
                    "资源包草稿已保存：{0}", ResourcePackMake.DraftFilePath));
            }
            catch (Exception ex)
            {
                status.Text = L.T("Creator.ResourcePack.Status.Failed", "生成资源包失败：{0}", ex.Message);
                Shell.Toast(L.T("Creator.ResourcePack.Toast.Failed", "生成资源包失败：{0}", ex.Message));
            }
            finally
            {
                createButton.IsEnabled = true;
            }
        };

        openButton.Click += (_, _) => OpenFolder(ResourcePackMake.DraftDirectory);
        importButton.Click += async (_, _) =>
        {
            var storage = TopLevel.GetTopLevel(importButton)?.StorageProvider;
            if (storage is null)
            {
                Shell.Toast(L.T("Creator.Common.NoStorage", "文件对话框不可用"));
                return;
            }

            var picks = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = L.T("Creator.ResourcePack.Import.Title", "选择资源包 .zip"),
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType(L.T("Creator.ResourcePack.Export.FileType", "Minecraft 资源包"))
                    {
                        Patterns = new[] { "*.zip" },
                    },
                },
            });

            if (picks.Count == 0) return;

            try
            {
                importButton.IsEnabled = false;
                var stopwatch = Stopwatch.StartNew();
                var project = await ResourcePackMake.ImportAsync(picks[0].Path.LocalPath);
                await ResourcePackMake.SaveDraftAsync(project);
                stopwatch.Stop();

                if (!string.IsNullOrWhiteSpace(project.Name)) nameBox.Text = project.Name;
                importedProject = project;
                status.Text = L.T("Creator.ResourcePack.Status.Imported",
                    "已导入资源包：{0}（{1} 个文件，{2} ms），可直接导出或点「生成资源包草稿」保存",
                    picks[0].Name, project.FileCount, stopwatch.ElapsedMilliseconds);
                Shell.Toast(L.T("Creator.ResourcePack.Toast.Imported",
                    "已导入资源包：{0}（{1} 个文件）", picks[0].Name, project.FileCount));
                AppLog("INFO", $"创作中心导入资源包：{picks[0].Path.LocalPath}（{project.FileCount} 个文件）");
            }
            catch (Exception ex)
            {
                status.Text = L.T("Creator.ResourcePack.Status.ImportFailed", "导入资源包失败：{0}", ex.Message);
                Shell.Toast(status.Text);
            }
            finally
            {
                importButton.IsEnabled = true;
            }
        };

        exportButton.Click += async (_, _) =>
        {
            var name = CurrentName();
            if (name.Length == 0)
            {
                Shell.Toast(L.T("Creator.ResourcePack.Toast.NeedName", "请先填写资源包名称"));
                return;
            }

            var storage = TopLevel.GetTopLevel(exportButton)?.StorageProvider;
            if (storage is null)
            {
                Shell.Toast(L.T("Creator.Common.NoStorage", "文件对话框不可用"));
                return;
            }

            var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = L.T("Creator.ResourcePack.Export.Title", "导出资源包"),
                SuggestedFileName = $"{SanitizeFileName(name)}.zip",
                DefaultExtension = "zip",
                FileTypeChoices = new[]
                {
                    new FilePickerFileType(L.T("Creator.ResourcePack.Export.FileType", "Minecraft 资源包"))
                    {
                        Patterns = new[] { "*.zip" },
                    },
                },
            });

            if (file is null) return;

            try
            {
                exportButton.IsEnabled = false;
                var stopwatch = Stopwatch.StartNew();
                var target = file.Path.LocalPath;
                var project = importedProject ?? BuildCurrentProject(name);
                var reporter = new Progress<string>(phase =>
                    Dispatcher.UIThread.Post(() =>
                        status.Text = L.T("Creator.ResourcePack.Status.Exporting", "正在写入资源包：{0}", phase)));

                var outputPath = await ResourcePackMake.ExportAsync(project, target, reporter);
                stopwatch.Stop();

                importedProject = null;
                var size = File.Exists(outputPath) ? new FileInfo(outputPath).Length : 0;
                status.Text = L.T("Creator.ResourcePack.Status.Exported",
                    "已导出资源包：{0}（{1} 个文件，{2}，{3} ms）",
                    outputPath, project.FileCount, FormatSize(size), stopwatch.ElapsedMilliseconds);
                Shell.Toast(L.T("Creator.ResourcePack.Toast.Exported", "已导出资源包：{0}", outputPath));
                AppLog("INFO", $"创作中心导出资源包：{outputPath}（{project.FileCount} 个文件）");
            }
            catch (Exception ex)
            {
                status.Text = L.T("Creator.ResourcePack.Status.ExportFailed", "导出资源包失败：{0}", ex.Message);
                Shell.Toast(L.T("Creator.ResourcePack.Toast.ExportFailed", "导出资源包失败：{0}", ex.Message));
            }
            finally
            {
                exportButton.IsEnabled = true;
            }
        };

        var actionGroup = ToolUi.FullWidth(ToolUi.Group("IconFluentBox",
            L.T("Creator.ResourcePack.Actions.Title", "生成与导出"),
            null,
            actionRow,
            status));

        // 半宽卡片相邻摆放才能凑成一行；整行的代码块与操作区放到后面
        content.Children.Add(form);
        content.Children.Add(filesCard);
        content.Children.Add(metaCard);
        content.Children.Add(actionGroup);
    }
    private static int CurrentPackFormat(ComboBox version) =>
        PackFormats[Math.Clamp(version.SelectedIndex, 0, PackFormats.Length - 1)].Format;

    private static int PackTextureSize(ComboBox resolution) => Math.Clamp(resolution.SelectedIndex, 0, 3) switch
    {
        1 => 32,
        2 => 64,
        3 => 128,
        _ => 16,
    };

    private static string PackSampleModelJson(int textureSize) =>
        "{\n" +
        "  \"parent\": \"minecraft:item/generated\",\n" +
        "  \"textures\": {\n" +
        $"    \"layer0\": \"minecraft:block/mofumofu_sample_{textureSize}x\"\n" +
        "  }\n" +
        "}";

    private static string PackLangJson(string name, string description) =>
        "{\n" +
        $"  \"pack.mofumofu.name\": {JsonSerializer.Serialize(name)},\n" +
        $"  \"pack.mofumofu.description\": {JsonSerializer.Serialize(description)}\n" +
        "}";

    private static byte[] PngBytes(WriteableBitmap bitmap)
    {
        using var stream = new MemoryStream();
        bitmap.Save(stream, PngBitmapEncoderOptions.Default);
        return stream.ToArray();
    }

    private static ResourcePackProject BuildResourcePackProject(
        string name, string description, int packFormat, int textureSize, Color accent)
    {
        var project = ResourcePackMake.CreateDraft(name);
        ResourcePackMake.WritePackMeta(project, packFormat, description);

        using (var icon = CreatePackIconBitmap(accent, 128))
        {
            ResourcePackMake.SetIcon(project, PngBytes(icon));
        }

        var textureKey = $"assets/minecraft/textures/block/mofumofu_sample_{textureSize}x.png";
        using (var texture = CreateCheckerTexture(accent, textureSize))
        {
            ResourcePackMake.AddTexture(project, textureKey, PngBytes(texture));
        }

        ResourcePackMake.AddModelJson(
            project,
            $"assets/minecraft/models/item/mofumofu_sample_{textureSize}x.json",
            PackSampleModelJson(textureSize));
        ResourcePackMake.AddTextFile(project, "assets/minecraft/lang/zh_cn.json", PackLangJson(name, description));
        ResourcePackMake.AddTextFile(project, "assets/minecraft/lang/en_us.json", PackLangJson(name, description));

        return project;
    }

    private static void AddZipText(ZipArchive archive, string entry, string text, Encoding encoding)
    {
        var handle = archive.CreateEntry(entry, CompressionLevel.Optimal);
        using var stream = handle.Open();
        using var writer = new StreamWriter(stream, encoding);
        writer.Write(text);
    }

    private static void AddZipBytes(ZipArchive archive, string entry, byte[] bytes)
    {
        var handle = archive.CreateEntry(entry, CompressionLevel.Optimal);
        using var stream = handle.Open();
        stream.Write(bytes, 0, bytes.Length);
    }

    private static WriteableBitmap CreatePackIconBitmap(Color accent, int size)
    {
        var bitmap = new WriteableBitmap(new PixelSize(size, size), new Vector(96, 96));
        var dark = ThemeTokens.Blend(accent, Colors.Black, 0.55);
        var light = ThemeTokens.Blend(accent, Colors.White, 0.35);
        using var buffer = bitmap.Lock();
        var row = new byte[size * 4];

        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var t = (x + y) / (double)Math.Max(1, size * 2 - 2);
                var color = ThemeTokens.Blend(light, dark, t);
                var border = x < 3 || y < 3 || x >= size - 3 || y >= size - 3;
                var diamond = Math.Abs(x - size / 2.0) + Math.Abs(y - size / 2.0) < size * 0.22;

                if (border) color = Colors.White;
                else if (diamond) color = light;

                var offset = x * 4;
                row[offset + 0] = color.B;
                row[offset + 1] = color.G;
                row[offset + 2] = color.R;
                row[offset + 3] = 0xFF;
            }

            Marshal.Copy(row, 0, buffer.Address + y * buffer.RowBytes, row.Length);
        }

        return bitmap;
    }

    private static WriteableBitmap CreateCheckerTexture(Color accent, int size)
    {
        var bitmap = new WriteableBitmap(new PixelSize(size, size), new Vector(96, 96));
        var c1 = ThemeTokens.Blend(accent, Colors.White, 0.3);
        var c2 = ThemeTokens.Blend(accent, Colors.Black, 0.3);
        var cell = Math.Max(2, size / 8);
        using var buffer = bitmap.Lock();
        var row = new byte[size * 4];

        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var color = ((x / cell) + (y / cell)) % 2 == 0 ? c1 : c2;
                var offset = x * 4;
                row[offset + 0] = color.B;
                row[offset + 1] = color.G;
                row[offset + 2] = color.R;
                row[offset + 3] = 0xFF;
            }

            Marshal.Copy(row, 0, buffer.Address + y * buffer.RowBytes, row.Length);
        }

        return bitmap;
    }
}
