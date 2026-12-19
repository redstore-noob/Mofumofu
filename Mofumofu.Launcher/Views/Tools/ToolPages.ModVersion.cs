using NekoUI.Controls;
using Mofumofu.Launcher.Controls;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using MofuCore.Tools;
using Mofumofu.Launcher.Services;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

internal static partial class ToolPages
{
    /// <summary>
    /// 「模组版本修改」工具页：把模组 jar 里声明的 Minecraft 版本范围改掉，其余内容原样保留。
    /// 做法出自 MC 百科教程 https://www.mcmod.cn/post/5173.html —— 改 fabric.mod.json 的 depends.minecraft。
    /// 只改字符串，不动代码，所以页面上必须挂着免责说明。
    /// </summary>
    private static void BuildModVersionPage(Panel content)
    {
        var pathBox = ToolUi.Input(string.Empty, L.T("Creator.ModVersion.PathPlaceholder", "选择一个 .jar 模组文件"));
        pathBox.Width = 420;
        pathBox.IsReadOnly = true;

        var infoText = ToolUi.Caption(L.T("Creator.ModVersion.Info.Empty", "还没有选择模组文件。"));

        var versionBox = ToolUi.Input(string.Empty, L.T("Creator.ModVersion.VersionPlaceholder", "例如 >=1.21- <1.21.6-"));
        versionBox.Width = 320;

        var outputBox = ToolUi.Input(string.Empty, L.T("Creator.ModVersion.OutputPlaceholder", "输出到新文件，不会改动原 jar"));
        outputBox.Width = 420;

        var status = ToolUi.Status(L.T("Creator.ModVersion.Status.Idle", "选择模组文件后填写目标版本范围，再点「生成修改后的 jar」。"));

        var pickButton = ToolUi.GhostButton(L.T("Creator.ModVersion.Pick", "选择 jar…"));
        var generateButton = ToolUi.PrimaryButton(L.T("Creator.ModVersion.Generate", "生成修改后的 jar"));
        generateButton.IsEnabled = false;

        // 常用写法：直接填进输入框，用户可以再改
        var presets = new (string Label, string Value)[]
        {
            (L.T("Creator.ModVersion.Preset.Any", "任意版本"), "*"),
            (L.T("Creator.ModVersion.Preset.Exact", "精确到小版本"), "=1.21.*"),
            (L.T("Creator.ModVersion.Preset.Range", "版本区间"), ">=1.21- <1.21.6-"),
        };
        var presetRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var (label, value) in presets)
        {
            var button = ToolUi.GhostButton(label);
            ToolTip.SetTip(button, value);
            button.Click += (_, _) => versionBox.Text = value;
            presetRow.Children.Add(button);
        }

        void RefreshInfo()
        {
            string path = pathBox.Text ?? string.Empty;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                infoText.Text = L.T("Creator.ModVersion.Info.Empty", "还没有选择模组文件。");
                generateButton.IsEnabled = false;
                return;
            }

            try
            {
                ModVersionInfo? info = ModVersionPatcher.Inspect(path);
                if (info is null)
                {
                    infoText.Text = L.T("Creator.ModVersion.Info.NoMetadata",
                        "这个 jar 里没有 fabric.mod.json / quilt.mod.json / META-INF/mods.toml / META-INF/neoforge.mods.toml。");
                    generateButton.IsEnabled = false;
                    return;
                }

                string current = info.MinecraftVersion ?? L.T("Creator.ModVersion.Info.None", "（没有写 minecraft 依赖）");
                var lines = new List<string>
                {
                    L.T("Creator.ModVersion.Info.Kind", "元数据：{0}（{1}）", info.Kind, info.EntryName),
                    L.T("Creator.ModVersion.Info.Current", "当前 Minecraft 版本范围：{0}", current),
                };
                if (info.OtherDependencies.Count > 0)
                {
                    lines.Add(L.T("Creator.ModVersion.Info.Others", "其它依赖（不会改动）：{0}",
                        string.Join("；", info.OtherDependencies)));
                }

                infoText.Text = string.Join(Environment.NewLine, lines);
                generateButton.IsEnabled = info.MinecraftVersion is not null;
            }
            catch (Exception ex)
            {
                infoText.Text = L.T("Creator.ModVersion.Info.Failed", "读取失败：{0}", ex.Message);
                generateButton.IsEnabled = false;
            }
        }

        async void OnPickClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        {
            IStorageProvider? storage = TopLevel.GetTopLevel(sender as Control ?? pathBox)?.StorageProvider;
            if (storage is null)
            {
                Shell.Toast(L.T("Creator.Common.NoStorage", "文件对话框不可用"));
                return;
            }

            IReadOnlyList<IStorageFile> files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = L.T("Creator.ModVersion.PickTitle", "选择模组 jar"),
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType(L.T("Creator.ModVersion.FileType", "Minecraft 模组"))
                    {
                        Patterns = new[] { "*.jar" },
                    },
                },
            });

            if (files.Count == 0) return;

            string path = files[0].Path.LocalPath;
            pathBox.Text = path;
            outputBox.Text = SuggestOutputPath(path);
            status.Text = L.T("Creator.ModVersion.Status.Picked", "已选择：{0}", path);
            RefreshInfo();
        }

        async void OnGenerateClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        {
            string path = pathBox.Text ?? string.Empty;
            string version = (versionBox.Text ?? string.Empty).Trim();
            string output = outputBox.Text ?? string.Empty;

            if (string.IsNullOrWhiteSpace(output))
            {
                output = SuggestOutputPath(path);
                outputBox.Text = output;
            }

            try
            {
                ModVersionPatchResult result = await Task.Run(() => ModVersionPatcher.Patch(path, output, version));
                status.Text = result.Message;
                if (result.Success)
                {
                    Shell.Toast(L.T("Creator.ModVersion.Toast.Done", "已生成修改后的 jar"));
                    AppLog("modversion", result.Message);
                }
                else
                {
                    Shell.Toast(result.Message);
                }
            }
            catch (Exception ex)
            {
                status.Text = L.T("Creator.ModVersion.Status.Failed", "生成失败：{0}", ex.Message);
                Shell.Toast(status.Text);
                AppLog("modversion", status.Text);
            }
        }

        pickButton.Click += OnPickClick;
        generateButton.Click += OnGenerateClick;

        // 免责说明：整行置顶，任何操作之前就能看到
        var disclaimer = ToolUi.FullWidth(new NekoInfoBar
        {
            Severity = NekoInfoBarSeverity.Warning,
            Content = new TextBlock
            {
                Text = ModVersionPatcher.Disclaimer,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12.5,
            },
        });

        var fileGroup = ToolUi.Group("IconFluentBox",
            L.T("Creator.ModVersion.Group.File", "模组文件"),
            L.T("Creator.ModVersion.Group.FileHint", "支持 Fabric / Quilt / Forge / NeoForge 的 jar"),
            ToolUi.Row(L.T("Creator.ModVersion.Row.File", "jar 文件"), pathBox),
            ToolUi.Row(L.T("Creator.ModVersion.Row.Info", "当前依赖"), infoText),
            ToolUi.Actions(pickButton));

        var versionGroup = ToolUi.Group("IconFluentCode",
            L.T("Creator.ModVersion.Group.Version", "目标 Minecraft 版本"),
            L.T("Creator.ModVersion.Group.VersionHint", "只改写元数据里的版本范围字符串"),
            ToolUi.Row(L.T("Creator.ModVersion.Row.Version", "版本范围"), versionBox),
            ToolUi.Row(L.T("Creator.ModVersion.Row.Preset", "常用写法"), presetRow),
            ToolUi.SoftBlock(new TextBlock
            {
                Text = L.T("Creator.ModVersion.Syntax",
                    "写法说明：>、>=、<、<=、= 表示比较；多个条件用空格分开；* 可以代替任意数字；- 表示「及以上」。JSON 里的 > < = 也可能写成 \u003e \u003c \u003d 这种 Unicode 转义，意思相同。"),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 11.5,
                Classes = { "caption" },
            }));

        var outputGroup = ToolUi.Group("IconFluentDocument",
            L.T("Creator.ModVersion.Group.Output", "输出"),
            L.T("Creator.ModVersion.Group.OutputHint", "另存为新 jar，原文件不会被改动"),
            ToolUi.Row(L.T("Creator.ModVersion.Row.Output", "输出路径"), outputBox),
            ToolUi.Actions(generateButton),
            status);

        content.Children.Add(disclaimer);
        content.Children.Add(fileGroup);
        content.Children.Add(versionGroup);
        content.Children.Add(outputGroup);
    }

    /// <summary>默认输出名：原文件名后面加 -patched，避免覆盖原模组。</summary>
    private static string SuggestOutputPath(string jarPath)
    {
        if (string.IsNullOrWhiteSpace(jarPath)) return string.Empty;
        string directory = Path.GetDirectoryName(jarPath) ?? string.Empty;
        string name = Path.GetFileNameWithoutExtension(jarPath);
        return Path.Combine(directory, name + "-patched.jar");
    }
}
