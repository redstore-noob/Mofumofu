using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using Mofumofu.Launcher.Views;
using Xunit;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 整合包制作页：真实实例内容树、三态勾选、搜索、格式切换与导出入口的无头冒烟，
/// 外加全部语言的 Creator.ModpackStudio.* 文案完整性校验。
/// </summary>
public class ModpackStudioTests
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

    private static string AllText(Control page) => UiText.Of(page);

    private static void Click(Control control) => control.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    [Trait("Category", "UI")]
    [Fact]
    public void ModpackStudioShowsInstanceContentAndHandlesCheckSearchAndFormats()
    {
        HeadlessUi.Run(() =>
        {
            string previousRoot = YamlRead.DataRoot;
            string root = CreateFixture();

            var page = new ModpackStudioPage();
            Window window = ViewSmokeTests.Host(page);
            try
            {
                ViewSmokeTests.Relayout(window);

                // 夹具同时含原版 1.21.4 与 Fabric 实例，明确选中 Fabric 实例
                ComboBox instanceCombo = page.GetVisualDescendants().OfType<ComboBox>().First();
                Assert.True(instanceCombo.IsEnabled);
                var instanceNames = Assert.IsAssignableFrom<IEnumerable<string>>(instanceCombo.ItemsSource);
                instanceCombo.SelectedIndex = instanceNames.ToList().IndexOf(VersionId);
                Assert.True(instanceCombo.SelectedIndex >= 0);
                ViewSmokeTests.Relayout(window);

                string text = AllText(page);
                Assert.Contains("打包内容", text);
                Assert.Contains("已选 4 / 6 项", text);
                Assert.Contains("已读取 6 个内容条目", text);
                Assert.Contains("根文件", text);
                Assert.Contains("配置", text);
                Assert.Contains("模组", text);
                Assert.Contains("存档", text);
                Assert.Contains("Modrinth（.mrpack）", text);
                Assert.Contains("MultiMC（.zip）", text);
                Assert.Contains("CurseForge（.zip）", text);
                Assert.Contains("Minecraft 1.21.4 + Fabric 0.16.10，来源实例：fabric-loader-0.16.10-1.21.4。", text);
                Assert.Contains("输出：fabric-loader-0-16-10-1-21-4-1.0.0.mrpack", text);

                // 模组分组 2/3 选中 -> 唯一的三态勾选框；点击后全选，再点全不选
                List<CheckBox> checks = [.. page.GetVisualDescendants().OfType<CheckBox>()];
                CheckBox partial = Assert.Single(checks, check => check.Content is null && check.IsChecked is null);
                Assert.True(partial.IsThreeState);
                Assert.Equal("group:mods", partial.Tag);
                Click(partial);
                ViewSmokeTests.Relayout(window);
                Assert.Contains("已选 5 / 6 项", AllText(page));
                Assert.DoesNotContain(page.GetVisualDescendants().OfType<CheckBox>(), check => check.Content is null && check.IsChecked is null);

                // 再点同一分组的勾选框 -> 全不选
                CheckBox modsGroup = page.GetVisualDescendants().OfType<CheckBox>().Single(check => (check.Tag as string) == "group:mods");
                Assert.Equal(true, modsGroup.IsChecked);
                Click(modsGroup);
                ViewSmokeTests.Relayout(window);
                Assert.Contains("已选 2 / 6 项", AllText(page));

                // 恢复默认
                Button reset = page.GetVisualDescendants().OfType<Button>().First(button => (button.Content as string) == "恢复默认");
                Click(reset);
                ViewSmokeTests.Relayout(window);
                Assert.Contains("已选 4 / 6 项", AllText(page));

                // 搜索过滤
                TextBox search = page.GetVisualDescendants().OfType<TextBox>().First(box => box.PlaceholderText == "搜索名称或路径…");
                search.Text = "zzz-no-such-entry";
                ViewSmokeTests.Relayout(window);
                Assert.Contains("没有匹配的内容条目", AllText(page));
                search.Text = "a.jar";
                ViewSmokeTests.Relayout(window);
                string filtered = AllText(page);
                Assert.Contains("a.jar", filtered);
                Assert.DoesNotContain("options.txt", filtered);
                Assert.DoesNotContain("server.toml", filtered);
                search.Text = string.Empty;
                ViewSmokeTests.Relayout(window);
                Assert.Contains("options.txt", AllText(page));

                // 格式切换：非 Modrinth 格式禁用直链偏好并更新输出扩展名
                CheckBox prefer = checks.Single(check => check.Content is string content && content.Contains("Modrinth"));
                Assert.True(prefer.IsEnabled);
                RadioButton multiMc = page.GetVisualDescendants().OfType<RadioButton>().First(radio => (radio.Content as string) == "MultiMC（.zip）");
                Click(multiMc);
                ViewSmokeTests.Relayout(window);
                Assert.False(prefer.IsEnabled);
                Assert.Contains("输出：fabric-loader-0-16-10-1-21-4-1.0.0.zip", AllText(page));

                RadioButton curseForge = page.GetVisualDescendants().OfType<RadioButton>().First(radio => (radio.Content as string) == "CurseForge（.zip）");
                Click(curseForge);
                ViewSmokeTests.Relayout(window);
                Assert.False(prefer.IsEnabled);

                RadioButton modrinth = page.GetVisualDescendants().OfType<RadioButton>().First(radio => (radio.Content as string) == "Modrinth（.mrpack）");
                Click(modrinth);
                ViewSmokeTests.Relayout(window);
                Assert.True(prefer.IsEnabled);
                Assert.Contains("输出：fabric-loader-0-16-10-1-21-4-1.0.0.mrpack", AllText(page));

                Button export = page.GetVisualDescendants().OfType<Button>().First(button => (button.Content as string) == "开始打包并保存…");
                Assert.True(export.IsEnabled);
            }
            finally
            {
                window.Close();
                YamlRead.DataRoot = previousRoot;
                try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        });
    }

    [Trait("Category", "UI")]
    [Trait("Gate", "Smoke")]
    [Fact]
    public void ModpackStudioExportsAllThreeFormats()
    {
        HeadlessUi.Run(() =>
        {
            string previousRoot = YamlRead.DataRoot;
            string root = CreateFixture();

            var page = new ModpackStudioPage();
            Window window = ViewSmokeTests.Host(page);
            try
            {
                ViewSmokeTests.Relayout(window);
                ComboBox instanceCombo = page.GetVisualDescendants().OfType<ComboBox>().First();
                var instanceNames = Assert.IsAssignableFrom<IEnumerable<string>>(instanceCombo.ItemsSource);
                instanceCombo.SelectedIndex = instanceNames.ToList().IndexOf(VersionId);
                Assert.True(instanceCombo.SelectedIndex >= 0);
                ViewSmokeTests.Relayout(window);

                List<TextBox> boxes = [.. page.GetVisualDescendants().OfType<TextBox>()];
                boxes.Single(box => box.Text == VersionId).Text = "Test Pack";
                boxes.Single(box => box.Text == "1.0.0").Text = "2.0.0";
                boxes.Single(box => box.PlaceholderText == "你的名字").Text = "Tester";
                boxes.Single(box => box.PlaceholderText == "https://…").Text = "https://example.com/modpack";
                boxes.Single(box => box.PlaceholderText == "介绍一下你的整合包…").Text = "Test description";

                // 关闭 Modrinth 直链解析，离线导出时模组直接进入 overrides
                CheckBox prefer = page.GetVisualDescendants().OfType<CheckBox>().Single(check => check.Content is string content && content.Contains("Modrinth"));
                prefer.IsChecked = false;
                Click(prefer);

                string outDir = Path.Combine(root, "out");
                Directory.CreateDirectory(outDir);

                // 1. Modrinth .mrpack
                string mrpack = Path.Combine(outDir, "pack.mrpack");
                AwaitExport(page.ExportToPathAsync(mrpack));
                ViewSmokeTests.Relayout(window);
                Assert.True(File.Exists(mrpack));
                Assert.Contains("已保存：", AllText(page));
                Assert.Contains(mrpack, AllText(page));
                using (ZipArchive archive = ZipFile.OpenRead(mrpack))
                {
                    string[] names = archive.Entries.Select(entry => entry.FullName).ToArray();
                    Assert.Contains("modrinth.index.json", names);
                    Assert.Contains("overrides/mods/a.jar", names);
                    Assert.Contains("overrides/mods/b.jar", names);
                    Assert.Contains("overrides/config/server.toml", names);
                    Assert.Contains("overrides/options.txt", names);
                    Assert.DoesNotContain("overrides/mods/off.jar.disabled", names);
                    Assert.DoesNotContain(names, name => name.StartsWith("overrides/saves/", StringComparison.Ordinal));
                    using JsonDocument index = ReadZipJson(archive, "modrinth.index.json");
                    JsonElement indexRoot = index.RootElement;
                    Assert.Equal(1, indexRoot.GetProperty("formatVersion").GetInt32());
                    Assert.Equal("minecraft", indexRoot.GetProperty("game").GetString());
                    Assert.Equal("2.0.0", indexRoot.GetProperty("versionId").GetString());
                    Assert.Equal("Test Pack", indexRoot.GetProperty("name").GetString());
                    Assert.Equal("Test description", indexRoot.GetProperty("summary").GetString());
                    Assert.Empty(indexRoot.GetProperty("files").EnumerateArray());
                    JsonElement dependencies = indexRoot.GetProperty("dependencies");
                    Assert.Equal("1.21.4", dependencies.GetProperty("minecraft").GetString());
                    Assert.Equal("0.16.10", dependencies.GetProperty("fabric-loader").GetString());
                }

                // 2. MultiMC / Prism .zip
                Click(page.GetVisualDescendants().OfType<RadioButton>().First(radio => (radio.Content as string) == "MultiMC（.zip）"));
                ViewSmokeTests.Relayout(window);
                string prismZip = Path.Combine(outDir, "pack-prism.zip");
                AwaitExport(page.ExportToPathAsync(prismZip));
                ViewSmokeTests.Relayout(window);
                Assert.True(File.Exists(prismZip));
                using (ZipArchive archive = ZipFile.OpenRead(prismZip))
                {
                    string[] names = archive.Entries.Select(entry => entry.FullName).ToArray();
                    Assert.Contains("mmc-pack.json", names);
                    Assert.Contains("instance.cfg", names);
                    Assert.Contains(".minecraft/mods/a.jar", names);
                    Assert.Contains(".minecraft/config/server.toml", names);
                    Assert.Contains(".minecraft/options.txt", names);
                    Assert.DoesNotContain(".minecraft/mods/off.jar.disabled", names);
                    using JsonDocument pack = ReadZipJson(archive, "mmc-pack.json");
                    JsonElement components = pack.RootElement.GetProperty("components");
                    Assert.Contains(components.EnumerateArray(), component =>
                        component.GetProperty("uid").GetString() == "net.minecraft" &&
                        component.GetProperty("version").GetString() == "1.21.4");
                    Assert.Contains(components.EnumerateArray(), component =>
                        component.GetProperty("uid").GetString() == "net.fabricmc.fabric-loader" &&
                        component.GetProperty("version").GetString() == "0.16.10");
                    Assert.Contains("name=Test Pack", ReadZipText(archive, "instance.cfg"));
                }

                // 3. CurseForge .zip
                Click(page.GetVisualDescendants().OfType<RadioButton>().First(radio => (radio.Content as string) == "CurseForge（.zip）"));
                ViewSmokeTests.Relayout(window);
                string curseZip = Path.Combine(outDir, "pack-curseforge.zip");
                AwaitExport(page.ExportToPathAsync(curseZip));
                ViewSmokeTests.Relayout(window);
                Assert.True(File.Exists(curseZip));
                using (ZipArchive archive = ZipFile.OpenRead(curseZip))
                {
                    string[] names = archive.Entries.Select(entry => entry.FullName).ToArray();
                    Assert.Contains("manifest.json", names);
                    Assert.Contains("overrides/mods/a.jar", names);
                    Assert.Contains("overrides/config/server.toml", names);
                    Assert.Contains("overrides/options.txt", names);
                    Assert.DoesNotContain("overrides/mods/off.jar.disabled", names);
                    using JsonDocument manifest = ReadZipJson(archive, "manifest.json");
                    JsonElement manifestRoot = manifest.RootElement;
                    Assert.Equal("minecraftModpack", manifestRoot.GetProperty("manifestType").GetString());
                    Assert.Equal("Test Pack", manifestRoot.GetProperty("name").GetString());
                    Assert.Equal("2.0.0", manifestRoot.GetProperty("version").GetString());
                    Assert.Equal("Tester", manifestRoot.GetProperty("author").GetString());
                    Assert.Equal("1.21.4", manifestRoot.GetProperty("minecraft").GetProperty("version").GetString());
                    JsonElement modLoader = manifestRoot.GetProperty("minecraft").GetProperty("modLoaders").EnumerateArray().Single();
                    Assert.Equal("fabric-0.16.10", modLoader.GetProperty("id").GetString());
                    Assert.True(modLoader.GetProperty("primary").GetBoolean());
                    Assert.Equal("overrides", manifestRoot.GetProperty("overrides").GetString());
                    Assert.Empty(manifestRoot.GetProperty("files").EnumerateArray());
                }
            }
            finally
            {
                window.Close();
                YamlRead.DataRoot = previousRoot;
                try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        });
    }

    private static void AwaitExport(Task<bool> task)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(60);
        while (!task.IsCompleted && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }

        Assert.True(task.IsCompleted, "导出任务超时");
        Assert.True(task.GetAwaiter().GetResult(), "导出返回失败");
    }

    private static JsonDocument ReadZipJson(ZipArchive archive, string entryName)
    {
        ZipArchiveEntry entry = Assert.Single(archive.Entries, item => item.FullName == entryName);
        using Stream stream = entry.Open();
        return JsonDocument.Parse(stream);
    }

    private static string ReadZipText(ZipArchive archive, string entryName)
    {
        ZipArchiveEntry entry = Assert.Single(archive.Entries, item => item.FullName == entryName);
        using Stream stream = entry.Open();
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    [Fact]
    public void ModpackStudioStringsExistInEveryLocale()
    {
        string root = RepoRoot();
        string zhPath = Path.Combine(root, "Mofumofu.Launcher", "Localization", "zh-CN", "Creator.json");
        Assert.True(File.Exists(zhPath), "找不到 zh-CN/Creator.json");

        HashSet<string> required = ReadKeys(zhPath)
            .Where(key => key.StartsWith("Creator.ModpackStudio.", StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);
        Assert.NotEmpty(required);

        foreach (string directory in Directory.GetDirectories(Path.Combine(root, "Mofumofu.Launcher", "Localization")))
        {
            string path = Path.Combine(directory, "Creator.json");
            if (!File.Exists(path)) continue;

            string locale = Path.GetFileName(directory);
            HashSet<string> present = ReadKeys(path);
            string[] missing = required.Where(key => !present.Contains(key)).OrderBy(key => key).ToArray();
            Assert.True(missing.Length == 0, $"{locale}/Creator.json 缺少整合包制作文案：{string.Join(", ", missing)}");
        }
    }

    private static string RepoRoot()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Mofumofu.slnx")))
        {
            root = root.Parent;
        }

        Assert.NotNull(root);
        return root!.FullName;
    }

    private static HashSet<string> ReadKeys(string path)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal);
    }
}
