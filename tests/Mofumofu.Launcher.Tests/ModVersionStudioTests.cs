using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using MofuCore.Tools;
using Mofumofu.Launcher.Views;
using Xunit;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Tests;

public class ModVersionStudioTests
{
    private const string KeyPrefix = "Creator.ModVersionStudio.";
    private const string FabricJson = """{"schemaVersion":1,"id":"modversion_test","version":"1.0.0","depends":{"minecraft":">=1.20.1","fabricloader":">=0.15.0"}}""";
    private const string NoMinecraftJson = """{"schemaVersion":1,"id":"modversion_test","version":"1.0.0","depends":{"fabricloader":">=0.15.0"}}""";

    [Fact]
    public void StudioReadsMetadataValidatesRangeAndGeneratesPatchedJar()
    {
        HeadlessUi.Run(() =>
        {
            string oldRoot = YamlRead.DataRoot;
            string root = Path.Combine(AppContext.BaseDirectory, "test-data", "modversion-studio-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            YamlRead.DataRoot = root;
            L.Initialize();
            L.SetLanguage("zh-CN");

            var page = new ModVersionStudioPage();
            Window window = ViewSmokeTests.Host(page);
            try
            {
                ViewSmokeTests.Relayout(window);
                string jar = CreateJar(root, "demo.jar", FabricJson);
                string patchedPath = Path.Combine(root, "demo-patched.jar");

                var pathBox = Named<TextBox>(page, "ModVersionJarPathBox");
                var versionBox = Named<TextBox>(page, "ModVersionVersionBox");
                var outputBox = Named<TextBox>(page, "ModVersionOutputBox");
                var generate = Named<Button>(page, "ModVersionGenerateButton");
                var validation = Named<TextBlock>(page, "ModVersionValidationText");
                var status = Named<TextBlock>(page, "ModVersionStatusText");
                var outputWarning = Named<TextBlock>(page, "ModVersionOutputWarning");
                var fileState = Named<TextBlock>(page, "ModVersionFileStateText");
                var placeholder = Named<TextBlock>(page, "ModVersionMetaPlaceholder");
                var metaDetails = Named<StackPanel>(page, "ModVersionMetaDetails");
                var kind = Named<TextBlock>(page, "ModVersionMetaKindText");
                var entry = Named<TextBlock>(page, "ModVersionMetaEntryText");
                var current = Named<TextBlock>(page, "ModVersionMetaCurrentText");
                var others = Named<TextBlock>(page, "ModVersionMetaOthersText");
                var previewOld = Named<TextBlock>(page, "ModVersionPreviewOldText");
                var previewNew = Named<TextBlock>(page, "ModVersionPreviewNewText");
                var previewEntry = Named<TextBlock>(page, "ModVersionPreviewEntryText");
                var previewKind = Named<TextBlock>(page, "ModVersionPreviewKindText");

                Assert.False(generate.IsEnabled);
                Assert.Equal(L.T(KeyPrefix + "NeedFile", "先选择模组，再填写目标版本范围。"), validation.Text);
                Assert.Contains(ModVersionPatcher.Disclaimer, UiText.Of(page));
                Assert.True(placeholder.IsVisible);
                Assert.False(metaDetails.IsVisible);

                page.LoadJar(jar);
                ViewSmokeTests.Relayout(window);
                Shot(window, "modversion-loaded-1400x900");

                Assert.Equal(jar, pathBox.Text);
                Assert.Equal(">=1.20.1", versionBox.Text);
                Assert.Equal(patchedPath, outputBox.Text);
                Assert.Equal("Fabric", kind.Text);
                Assert.Equal("fabric.mod.json", entry.Text);
                Assert.Equal(">=1.20.1", current.Text);
                Assert.Contains("fabricloader = >=0.15.0", others.Text);
                Assert.Contains("已读取 Fabric 元数据", fileState.Text);
                Assert.True(metaDetails.IsVisible);
                Assert.False(placeholder.IsVisible);
                Assert.Equal(">=1.20.1", previewOld.Text);
                Assert.Equal(">=1.20.1", previewNew.Text);
                Assert.Equal("fabric.mod.json", previewEntry.Text);
                Assert.Equal("Fabric", previewKind.Text);
                Assert.Equal(L.T(KeyPrefix + "ValidationSame", "与当前范围相同，不需要改写。"), validation.Text);
                Assert.False(generate.IsEnabled);

                Button rangePreset = page.GetVisualDescendants().OfType<Button>()
                    .Single(button => (ToolTip.GetTip(button) as string) == ">=1.21- <1.21.6-");
                rangePreset.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                ViewSmokeTests.Relayout(window);
                Assert.Equal(">=1.21- <1.21.6-", versionBox.Text);
                Assert.True(generate.IsEnabled);
                Assert.Equal(L.T(KeyPrefix + "ValidationOk", "写法可用，生成后按新范围写入元数据。"), validation.Text);
                Assert.Equal(L.T(KeyPrefix + "PreviewReady", "将按上面的新范围改写。"), Named<TextBlock>(page, "ModVersionPreviewHintText").Text);

                versionBox.Text = ">=1.21 \"bad\"";
                ViewSmokeTests.Relayout(window);
                Assert.False(generate.IsEnabled);
                Assert.Equal(ModVersionPatcher.ValidateVersion(versionBox.Text), validation.Text);

                versionBox.Text = ">=1.21 <1.22";
                ViewSmokeTests.Relayout(window);
                Assert.True(generate.IsEnabled);

                outputBox.Text = jar;
                ViewSmokeTests.Relayout(window);
                Assert.False(generate.IsEnabled);
                Assert.True(outputWarning.IsVisible);
                Assert.Equal(L.T(KeyPrefix + "OutputSame", "输出路径不能与原始 jar 相同。"), outputWarning.Text);

                outputBox.Text = patchedPath;
                ViewSmokeTests.Relayout(window);
                Assert.True(generate.IsEnabled);
                Assert.False(outputWarning.IsVisible);

                generate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                PumpUntil(
                    () => File.Exists(patchedPath) && generate.IsEnabled &&
                          (status.Text ?? string.Empty).StartsWith("已生成：", StringComparison.Ordinal),
                    "应该生成 demo-patched.jar 并在状态栏报告成功；实际状态：" + status.Text);

                ModVersionInfo patched = ModVersionPatcher.Inspect(patchedPath)!;
                Assert.Equal(">=1.21 <1.22", patched.MinecraftVersion);
                Assert.Contains("fabricloader = >=0.15.0", patched.OtherDependencies);
                Assert.Equal(">=1.20.1", ModVersionPatcher.Inspect(jar)!.MinecraftVersion);
                Assert.Equal("keep", ReadEntry(patchedPath, "assets/sample.txt"));
                Assert.Equal(ModMetadataKind.Fabric, patched.Kind);
                Assert.True(Named<Button>(page, "ModVersionOpenFolderButton").IsEnabled);
                Shot(window, "modversion-generated-1400x900");

                window.Width = 980;
                window.Height = 760;
                window.Measure(new Size(980, 760));
                window.Arrange(new Rect(0, 0, 980, 760));
                Dispatcher.UIThread.RunJobs();
                var mainGrid = Named<Grid>(page, "ModVersionMainGrid");
                Assert.Equal(216, mainGrid.ColumnDefinitions[0].Width.Value);
                Assert.Equal(300, mainGrid.ColumnDefinitions[2].Width.Value);
                Assert.Equal(GridUnitType.Star, mainGrid.ColumnDefinitions[1].Width.GridUnitType);
                Assert.True(Named<Border>(page, "ModVersionTargetCard").Bounds.Width > 300);
                Shot(window, "modversion-generated-980x760");

                Named<Button>(page, "ModVersionClearButton")
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                ViewSmokeTests.Relayout(window);
                Assert.Equal(string.Empty, pathBox.Text);
                Assert.Equal(string.Empty, versionBox.Text);
                Assert.False(generate.IsEnabled);
                Assert.Equal(L.T(KeyPrefix + "NeedFile", "先选择模组，再填写目标版本范围。"), validation.Text);
            }
            finally
            {
                window.Close();
                YamlRead.DataRoot = oldRoot;
                TryDelete(root);
            }
        });
    }

    [Fact]
    public void StudioExplainsMissingMissingMetadataAndNoMinecraftDependencyJars()
    {
        HeadlessUi.Run(() =>
        {
            string oldRoot = YamlRead.DataRoot;
            string root = Path.Combine(AppContext.BaseDirectory, "test-data", "modversion-studio-errors-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            YamlRead.DataRoot = root;
            L.Initialize();
            L.SetLanguage("zh-CN");

            var page = new ModVersionStudioPage();
            Window window = ViewSmokeTests.Host(page);
            try
            {
                ViewSmokeTests.Relayout(window);
                string junk = CreateJar(root, "junk.jar", null);
                string noMinecraft = CreateJar(root, "nomc.jar", NoMinecraftJson);
                string missing = Path.Combine(root, "missing.jar");
                var generate = Named<Button>(page, "ModVersionGenerateButton");
                var validation = Named<TextBlock>(page, "ModVersionValidationText");
                var fileState = Named<TextBlock>(page, "ModVersionFileStateText");
                var placeholder = Named<TextBlock>(page, "ModVersionMetaPlaceholder");

                page.LoadJar(missing);
                ViewSmokeTests.Relayout(window);
                Assert.Contains("找不到文件：", fileState.Text);
                Assert.Contains(missing, fileState.Text);
                Assert.False(generate.IsEnabled);
                Assert.Equal(L.T(KeyPrefix + "NeedFile", "先选择模组，再填写目标版本范围。"), validation.Text);
                Assert.True(placeholder.IsVisible);

                page.LoadJar(junk);
                ViewSmokeTests.Relayout(window);
                Assert.Equal(L.T(KeyPrefix + "FileNoMetadata", "没有可修改的元数据。"), fileState.Text);
                Assert.Contains("没有找到可修改的元数据", placeholder.Text);
                Assert.False(generate.IsEnabled);
                Assert.True(placeholder.IsVisible);

                page.LoadJar(noMinecraft);
                ViewSmokeTests.Relayout(window);
                Assert.Contains("已读取 Fabric 元数据", fileState.Text);
                Assert.Equal(string.Empty, Named<TextBox>(page, "ModVersionVersionBox").Text);
                Assert.Equal(L.T(KeyPrefix + "ValidationNoDependency",
                    "这个模组没有声明 minecraft 依赖，无法只靠字符串修改新增依赖。"), validation.Text);
                Assert.False(generate.IsEnabled);
                Assert.False(placeholder.IsVisible);
            }
            finally
            {
                window.Close();
                YamlRead.DataRoot = oldRoot;
                TryDelete(root);
            }
        });
    }

    [Fact]
    public void StudioStringsExistInEveryLocaleWithMatchingPlaceholders()
    {
        string repoRoot = FindRepoRoot();
        string localizationRoot = Path.Combine(repoRoot, "Mofumofu.Launcher", "Localization");
        string[] locales = Directory.GetDirectories(localizationRoot)
            .Select(Path.GetFileName)
            .Where(name => !string.IsNullOrEmpty(name))
            .Select(name => name!)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(7, locales.Length);

        Dictionary<string, string> chinese = ReadStrings(Path.Combine(localizationRoot, "zh-CN", "Creator.json"));
        string[] required = chinese.Keys
            .Where(key => key.StartsWith(KeyPrefix, StringComparison.Ordinal))
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToArray();
        // 副标题与 6 条分步提示已从页面和 7 个语言包移除，其余 67 条界面文案保持齐全。
        Assert.Equal(67, required.Length);

        foreach (string locale in locales)
        {
            Dictionary<string, string> strings = ReadStrings(Path.Combine(localizationRoot, locale, "Creator.json"));
            string[] missing = required.Where(key => !strings.ContainsKey(key)).ToArray();
            Assert.True(missing.Length == 0, locale + " 的 Creator.json 缺少 ModVersionStudio 文案：" + string.Join(", ", missing));

            foreach (string key in required)
            {
                Assert.False(string.IsNullOrWhiteSpace(strings[key]), locale + " 的文案为空：" + key);
                Assert.Equal(PlaceholderCount(chinese[key]), PlaceholderCount(strings[key]));
            }
        }
    }

    private static string CreateJar(string root, string name, string? fabricJson)
    {
        string path = Path.Combine(root, name);
        using FileStream file = File.Create(path);
        using var zip = new ZipArchive(file, ZipArchiveMode.Create);
        if (fabricJson is not null) WriteEntry(zip, "fabric.mod.json", fabricJson);
        WriteEntry(zip, "assets/sample.txt", "keep");
        return path;
    }

    private static void WriteEntry(ZipArchive zip, string name, string text)
    {
        ZipArchiveEntry entry = zip.CreateEntry(name);
        using Stream stream = entry.Open();
        using var writer = new StreamWriter(stream);
        writer.Write(text);
    }

    private static string ReadEntry(string jarPath, string entryName)
    {
        using ZipArchive zip = ZipFile.OpenRead(jarPath);
        ZipArchiveEntry? entry = zip.GetEntry(entryName);
        Assert.NotNull(entry);
        using Stream stream = entry!.Open();
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static T Named<T>(Visual root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().First(control => control.Name == name);

    private static void Shot(Window window, string name)
    {
        string? directory = Environment.GetEnvironmentVariable("MOFU_MODVERSION_SHOTS");
        if (string.IsNullOrWhiteSpace(directory)) return;
        Directory.CreateDirectory(directory);
        Dispatcher.UIThread.RunJobs();
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        frame!.Save(Path.Combine(directory, name + ".png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
    }

    private static void PumpUntil(Func<bool> condition, string message, int timeoutMs = 15000)
    {
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeoutMs)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return;
            Thread.Sleep(10);
        }

        Dispatcher.UIThread.RunJobs();
        Assert.True(condition(), message);
    }

    private static void TryDelete(string directory)
    {
        try { Directory.Delete(directory, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string FindRepoRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Mofumofu.slnx"))) return directory.FullName;
        }

        throw new DirectoryNotFoundException("找不到仓库根目录（Mofumofu.slnx）。");
    }

    private static Dictionary<string, string> ReadStrings(string path)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        var strings = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (JsonProperty property in document.RootElement.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String)
            {
                strings[property.Name] = property.Value.GetString() ?? string.Empty;
            }
        }

        return strings;
    }

    private static int PlaceholderCount(string text) => Regex.Matches(text, "\\{0\\}").Count;
}
