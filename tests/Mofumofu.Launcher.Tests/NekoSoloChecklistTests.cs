using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using Xunit;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// NekoSolo 页的打包内容清单：左侧不再内联铺开所有行，而是用一个带项数的按钮打开弹层查看；
/// 外加弹层内容随内嵌 Java 设置变化、无实例时禁用按钮，以及七种语言的新文案完整性。
/// </summary>
[Collection("AgentSettings")]
[Trait("Category", "UI")]
public class NekoSoloChecklistTests
{
    private const string VersionId = "fabric-loader-0.16.10-1.21.4";

    private static string CreateFixture()
    {
        string root = Path.Combine(AppContext.BaseDirectory, "test-data", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        YamlRead.DataRoot = root;
        L.Initialize();
        L.SetLanguage("zh-CN");

        string game = Path.Combine(root, ".minecraft");
        string parentDir = Path.Combine(game, "versions", "1.21.4");
        Directory.CreateDirectory(parentDir);
        File.WriteAllText(
            Path.Combine(parentDir, "1.21.4.json"),
            "{\"id\":\"1.21.4\",\"jar\":\"1.21.4\",\"type\":\"release\",\"mainClass\":\"net.minecraft.client.main.Main\"}");
        string versionDir = Path.Combine(game, "versions", VersionId);
        Directory.CreateDirectory(Path.Combine(versionDir, "mods"));
        Directory.CreateDirectory(Path.Combine(versionDir, "config"));
        Directory.CreateDirectory(Path.Combine(versionDir, "saves", "World"));
        File.WriteAllText(
            Path.Combine(versionDir, VersionId + ".json"),
            "{\"id\":\"" + VersionId + "\",\"inheritsFrom\":\"1.21.4\",\"type\":\"release\"}");
        File.WriteAllText(Path.Combine(versionDir, "mods", "a.jar"), "mod-a");
        File.WriteAllText(Path.Combine(versionDir, "mods", "b.jar"), "mod-b");
        File.WriteAllText(Path.Combine(versionDir, "mods", "off.jar.disabled"), "mod-off");
        File.WriteAllText(Path.Combine(versionDir, "config", "server.toml"), "cfg");
        File.WriteAllText(Path.Combine(versionDir, "options.txt"), "lang:zh_cn");
        File.WriteAllText(Path.Combine(versionDir, "saves", "World", "level.dat"), "world");
        return root;
    }

    [Trait("Gate", "Smoke")]
    [Fact]
    public void SoloPageReplacesInlineListWithButtonOpenedChecklistDialog()
    {
        HeadlessUi.Run(() =>
        {
            string previousRoot = YamlRead.DataRoot;
            string root = CreateFixture();
            Window? window = null;
            Window? dialogWindow = null;
            Action<string, object, Control?>? handler = null;
            try
            {
                Control page = ToolPages.Create("solo") ?? throw new InvalidOperationException("NekoSolo 页未创建");
                window = ViewSmokeTests.Host(page);
                ViewSmokeTests.Relayout(window);

                // 夹具含原版 1.21.4 与 Fabric 实例：明确选中带 mods/config/saves 的 Fabric 实例。
                ComboBox instanceCombo = page.GetVisualDescendants().OfType<ComboBox>()
                    .First(combo => combo.ItemsSource is IEnumerable<string> names && names.Contains(VersionId));
                var instanceNames = ((IEnumerable<string>)instanceCombo.ItemsSource!).ToList();
                instanceCombo.SelectedIndex = instanceNames.IndexOf(VersionId);
                Assert.True(instanceCombo.SelectedIndex >= 0);
                ViewSmokeTests.Relayout(window);
                Shot(window, "solo-page");

                Button checklistButton = Named<Button>(page, "SoloChecklistButton");
                Assert.True(checklistButton.IsVisible);
                Assert.True(checklistButton.IsEnabled);
                // 旧夹具：实例目录 + 继承的 1.21.4 元数据 + 文件三类固定项 + jre 状态行；
                // 游戏根目录没有 libraries/assets/共享 mods/config/saves，清单不再虚报这些行。
                Assert.Equal("查看打包内容清单（6 项）", checklistButton.Content as string);
                TextBlock hint = Named<TextBlock>(page, "SoloChecklistHint");
                Assert.Equal("按当前实例与设置生成；点击查看将写入 NekoSolo 包的条目。", hint.Text);

                // 旧的内联清单行不再出现在页面里（整段 manifest 文本还会提到这些名字，不能直接查全文）。
                List<TextBlock> pageTexts = page.GetVisualDescendants().OfType<TextBlock>().ToList();
                Assert.DoesNotContain(pageTexts, block => block.Text == "manifest.json");
                Assert.DoesNotContain(pageTexts, block => block.Text == "icon.png");
                Assert.DoesNotContain(pageTexts, block => block.Text == "files/");
                Assert.DoesNotContain(pageTexts, block => block.Text == "jre/");
                Assert.DoesNotContain(pageTexts, block => block.Text == "minecraft/versions/" + VersionId + "/");

                string? capturedTitle = null;
                object? capturedContent = null;
                Control? capturedAnchor = null;
                handler = (title, content, anchor) =>
                {
                    capturedTitle = title;
                    capturedContent = content;
                    capturedAnchor = anchor;
                };
                Shell.DialogRequested += handler;
                checklistButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                Assert.Equal("打包内容清单", capturedTitle);
                Assert.Same(checklistButton, capturedAnchor);
                StackPanel dialog = Assert.IsType<StackPanel>(capturedContent);
                Assert.Equal("SoloChecklistDialog", dialog.Name);
                Assert.Equal(600, dialog.Width);

                dialogWindow = ViewSmokeTests.Host(dialog);
                ViewSmokeTests.Relayout(dialogWindow);
                Shot(dialogWindow, "solo-checklist-dialog");
                string dialogText = UiText.Of(dialog);
                Assert.Contains("当前实例「" + VersionId + "」将写入以下 6 项内容：", dialogText);
                Assert.Contains("manifest.json", dialogText);
                Assert.Contains("icon.png", dialogText);
                Assert.Contains("files/", dialogText);
                Assert.Contains("minecraft/versions/" + VersionId + "/", dialogText);
                Assert.Contains("minecraft/versions/1.21.4/", dialogText);
                Assert.Contains("jre/", dialogText);
                Assert.Contains("内嵌 Java 运行时（写入包内）", dialogText);
                Assert.Contains("整合包标识、版本、加载器与安装开关", dialogText);
                // 该夹具实例的 mods/config/saves 只在实例目录内，会随实例目录整体写入；
                // 游戏根目录没有 libraries/assets/共享目录，清单不得声称会写这些路径。
                Assert.DoesNotContain("minecraft/libraries/", dialogText);
                Assert.DoesNotContain("minecraft/assets/", dialogText);
                Assert.DoesNotContain("minecraft/mods/", dialogText);
                Assert.DoesNotContain("minecraft/config/", dialogText);
                Assert.DoesNotContain("minecraft/saves/", dialogText);

                StackPanel rows = Named<StackPanel>(dialog, "SoloChecklistRows");
                Assert.Equal(6, rows.Children.Count);
                ScrollViewer scroll = Named<ScrollViewer>(dialog, "SoloChecklistScroll");
                Assert.Equal(380, scroll.MaxHeight);
                Assert.Same(rows, scroll.Content);

                dialogWindow.Close();
                dialogWindow = null;

                // 关闭「内嵌 Java 运行时」后重新打开弹层：行数不变，jre/ 的说明变为未内嵌。
                List<ToggleSwitch> toggles = page.GetVisualDescendants().OfType<ToggleSwitch>().ToList();
                ToggleSwitch includeJava = Assert.Single(toggles, toggle => toggle.IsChecked == true);
                includeJava.IsChecked = false;
                includeJava.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                ViewSmokeTests.Relayout(window);
                Assert.Equal("查看打包内容清单（6 项）", checklistButton.Content as string);

                capturedTitle = null;
                capturedContent = null;
                capturedAnchor = null;
                checklistButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal("打包内容清单", capturedTitle);
                Assert.Same(checklistButton, capturedAnchor);
                StackPanel dialogAfterToggle = Assert.IsType<StackPanel>(capturedContent);
                dialogWindow = ViewSmokeTests.Host(dialogAfterToggle);
                ViewSmokeTests.Relayout(dialogWindow);
                Shot(dialogWindow, "solo-checklist-dialog-no-java");
                string toggledText = UiText.Of(dialogAfterToggle);
                Assert.Contains("当前实例「" + VersionId + "」将写入以下 6 项内容：", toggledText);
                Assert.Contains("未内嵌，安装器将使用本机 Java", toggledText);
                Assert.DoesNotContain("内嵌 Java 运行时（写入包内）", toggledText);
                Assert.Equal(6, Named<StackPanel>(dialogAfterToggle, "SoloChecklistRows").Children.Count);
            }
            finally
            {
                if (handler is not null) Shell.DialogRequested -= handler;
                dialogWindow?.Close();
                window?.Close();
                YamlRead.DataRoot = previousRoot;
                try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        });
    }

    [Fact]
    public void SoloPageDisablesChecklistButtonWhenThereAreNoInstances()
    {
        HeadlessUi.Run(() =>
        {
            string previousRoot = YamlRead.DataRoot;
            string root = Path.Combine(AppContext.BaseDirectory, "test-data", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            YamlRead.DataRoot = root;
            L.Initialize();
            L.SetLanguage("zh-CN");
            Window? window = null;
            Action<string, object, Control?> handler = (_, _, _) => throw new InvalidOperationException("没有实例时不应打开清单弹层");
            try
            {
                Control page = ToolPages.Create("solo") ?? throw new InvalidOperationException("NekoSolo 页未创建");
                window = ViewSmokeTests.Host(page);
                ViewSmokeTests.Relayout(window);

                Button checklistButton = Named<Button>(page, "SoloChecklistButton");
                Assert.False(checklistButton.IsEnabled);
                Assert.Equal("查看打包内容清单（0 项）", checklistButton.Content as string);
                Assert.Equal("本机还没有 Minecraft 实例。", Named<TextBlock>(page, "SoloChecklistHint").Text);
                Assert.Contains("本机还没有 Minecraft 实例。", UiText.Of(page));

                Shell.DialogRequested += handler;
                checklistButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            finally
            {
                Shell.DialogRequested -= handler;
                window?.Close();
                YamlRead.DataRoot = previousRoot;
                try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        });
    }

    [Fact]
    public void SoloChecklistStringsExistInEveryLocaleAndKeepPlaceholders()
    {
        string root = RepoRoot();
        string localizationRoot = Path.Combine(root, "Mofumofu.Launcher", "Localization");
        string[] required =
        [
            "Creator.Solo.Checklist.OpenCount",
            "Creator.Solo.Checklist.Hint",
            "Creator.Solo.Checklist.Title",
            "Creator.Solo.Checklist.Summary",
            "Creator.Solo.Payload.Manifest",
            "Creator.Solo.Payload.Icon",
            "Creator.Solo.Payload.Files",
            "Creator.Solo.Payload.Instance",
            "Creator.Solo.Payload.Parent",
            "Creator.Solo.Payload.Libraries",
            "Creator.Solo.Payload.Assets",
            "Creator.Solo.Payload.FolderBoth",
            "Creator.Solo.Payload.FolderGame",
            "Creator.Solo.Payload.FolderInstance",
            "Creator.Solo.Payload.GameFile",
            "Creator.Solo.Payload.JavaOn",
            "Creator.Solo.Payload.JavaOff",
        ];

        string zhPath = Path.Combine(localizationRoot, "zh-CN", "Creator.json");
        Dictionary<string, string> zh = ReadStrings(zhPath);
        Assert.Equal(required.Length, required.Count(key => zh.ContainsKey(key)));

        string[] locales = [.. Directory.GetDirectories(localizationRoot).Select(Path.GetFileName)!];
        Assert.Equal(7, locales.Length);
        foreach (string locale in locales)
        {
            string path = Path.Combine(localizationRoot, locale!, "Creator.json");
            Assert.True(File.Exists(path), "找不到 " + locale + "/Creator.json");
            Dictionary<string, string> strings = ReadStrings(path);
            foreach (string key in required)
            {
                Assert.True(strings.TryGetValue(key, out string? value), locale + "/Creator.json 缺少 " + key);
                Assert.False(string.IsNullOrWhiteSpace(value), locale + "/Creator.json 的 " + key + " 为空");
                Assert.Equal(Placeholders(zh[key]), Placeholders(value!));
            }
        }
    }

    private static string Placeholders(string text) =>
        string.Join(",", Regex.Matches(text, @"\{[0-9]+\}").Select(match => match.Value).OrderBy(value => value, StringComparer.Ordinal));

    private static Dictionary<string, string> ReadStrings(string path)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (JsonProperty property in document.RootElement.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String)
                result[property.Name] = property.Value.GetString() ?? string.Empty;
        }
        return result;
    }

    private static string RepoRoot()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Mofumofu.slnx")))
            root = root.Parent;
        Assert.NotNull(root);
        return root!.FullName;
    }

    private static T Named<T>(Visual root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().First(control => control.Name == name);

    private static void Shot(Window window, string name)
    {
        string? directory = Environment.GetEnvironmentVariable("MOFU_NEKOSOLO_SHOTS");
        if (string.IsNullOrWhiteSpace(directory)) return;
        Directory.CreateDirectory(directory);
        Dispatcher.UIThread.RunJobs();
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        frame!.Save(Path.Combine(directory, name + ".png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
    }
}
