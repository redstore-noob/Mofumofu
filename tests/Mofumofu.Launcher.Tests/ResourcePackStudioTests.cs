using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using MofuCore.Tools;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using Xunit;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 资源包编辑器：草稿槽恢复、包设置、像素画板保存贴图、物品库搜索提取、原版解包、
/// 打包导出 / 导入往返，以及全部语言文案完整性。
/// </summary>
[Collection("AgentSettings")]
[Trait("Category", "UI")]
public sealed class ResourcePackStudioTests
{
    private sealed class Env : IDisposable
    {
        public readonly string Root = Path.Combine(AppContext.BaseDirectory, "test-data", "rpstudio-" + Guid.NewGuid().ToString("N"));
        private readonly string _oldDataRoot = YamlRead.DataRoot;
        private readonly string _oldPackRoot = ResourcePackMake.DataRoot;
        private readonly bool _oldSuppress = LocalSettings.SuppressPersistence;
        private readonly string _oldTheme = LocalSettings.Current.Theme;
        private readonly bool _oldAnimations = UiAnimations.Enabled;

        public Env()
        {
            Directory.CreateDirectory(Root);
            YamlRead.DataRoot = Root;
            ResourcePackMake.DataRoot = Root;
            LocalSettings.SuppressPersistence = true;
            UiAnimations.Enabled = false;
            ThemeManager.Apply("dark", LocalSettings.Current.AccentColor);
            L.Initialize();
            L.SetLanguage("zh-CN");
            CreateGameFixture();
        }

        public string GameDirectory => Path.Combine(Root, ".minecraft");

        private void CreateGameFixture()
        {
            string versionDir = Path.Combine(GameDirectory, "versions", "1.20.1");
            Directory.CreateDirectory(versionDir);
            File.WriteAllText(Path.Combine(versionDir, "1.20.1.json"), "{\"id\":\"1.20.1\"}");

            byte[] texture = ResourcePackPng.Encode(2, 2,
            [
                255, 0, 0, 255, 0, 255, 0, 255,
                0, 0, 255, 255, 255, 255, 255, 255,
            ]);
            byte[] solid = ResourcePackPng.Encode(1, 1, [120, 120, 120, 255]);
            using FileStream stream = File.Create(Path.Combine(versionDir, "1.20.1.jar"));
            using ZipArchive archive = new(stream, ZipArchiveMode.Create);
            WriteEntry(archive, "assets/minecraft/textures/item/diamond_sword.png", texture);
            WriteEntry(archive, "assets/minecraft/models/item/diamond_sword.json",
                "{\"parent\":\"item/handheld\",\"textures\":{\"layer0\":\"minecraft:item/diamond_sword\"}}");
            WriteEntry(archive, "assets/minecraft/textures/item/stick.png", solid);
            WriteEntry(archive, "assets/minecraft/textures/block/stone.png", solid);
            WriteEntry(archive, "assets/minecraft/models/block/stone.json",
                "{\"parent\":\"block/cube_all\",\"textures\":{\"all\":\"minecraft:block/stone\"}}");
            WriteEntry(archive, "assets/minecraft/lang/zh_cn.json",
                "{\"item.minecraft.diamond_sword\":\"钻石剑\",\"block.minecraft.stone\":\"石头\"}");
            WriteEntry(archive, "assets/minecraft/lang/en_us.json",
                "{\"item.minecraft.diamond_sword\":\"Diamond Sword\",\"block.minecraft.stone\":\"Stone\"}");
        }

        private static void WriteEntry(ZipArchive archive, string path, byte[] data)
        {
            ZipArchiveEntry entry = archive.CreateEntry(path, CompressionLevel.NoCompression);
            using Stream stream = entry.Open();
            stream.Write(data, 0, data.Length);
        }

        private static void WriteEntry(ZipArchive archive, string path, string text) =>
            WriteEntry(archive, path, Encoding.UTF8.GetBytes(text));

        public void Dispose()
        {
            LocalSettings.SuppressPersistence = _oldSuppress;
            UiAnimations.Enabled = _oldAnimations;
            ThemeManager.Apply(_oldTheme, LocalSettings.Current.AccentColor);
            YamlRead.DataRoot = _oldDataRoot;
            ResourcePackMake.DataRoot = _oldPackRoot;
            try
            {
                if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static void PumpUntil(Func<bool> condition, string message, int timeoutMs = 15000)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeoutMs)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return;
            Thread.Sleep(10);
        }

        Dispatcher.UIThread.RunJobs();
        Assert.True(condition(), message);
    }

    private static T Await<T>(Task<T> task, string message = "异步任务超时")
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!task.IsCompleted && watch.ElapsedMilliseconds < 30000)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }

        Assert.True(task.IsCompleted, message);
        return task.GetAwaiter().GetResult();
    }

    private static void AwaitVoid(Task task, string message = "异步任务超时")
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!task.IsCompleted && watch.ElapsedMilliseconds < 30000)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }

        Assert.True(task.IsCompleted, message);
        task.GetAwaiter().GetResult();
    }

    private static void Click(Control control) => control.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static string ButtonText(Button button) => UiText.Of(button);

    private static Button FindButton(Visual root, string text) =>
        root.GetVisualDescendants().OfType<Button>().First(button => ButtonText(button).Contains(text, StringComparison.Ordinal));

    private static void Relayout(Window window, double width, double height)
    {
        window.Width = width;
        window.Height = height;
        window.Measure(new Size(width, height));
        window.Arrange(new Rect(0, 0, width, height));
        Dispatcher.UIThread.RunJobs();
    }

    private static Window Host(ResourcePackStudioPage page, double width = 1400, double height = 900)
    {
        var window = new Window { Width = width, Height = height, Content = page };
        window.Show();
        Relayout(window, width, height);
        return window;
    }

    [Fact]
    public void Strings_exist_in_every_locale()
    {
        string root = RepoRoot();
        string zhPath = Path.Combine(root, "Mofumofu.Launcher", "Localization", "zh-CN", "Creator.json");
        Assert.True(File.Exists(zhPath), "找不到 zh-CN/Creator.json");

        HashSet<string> required = ReadKeys(zhPath)
            .Where(key => key.StartsWith("Creator.ResourcePackStudio.", StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);
        Assert.True(required.Count >= 180, "资源包编辑器文案数量异常");

        foreach (string directory in Directory.GetDirectories(Path.Combine(root, "Mofumofu.Launcher", "Localization")))
        {
            string path = Path.Combine(directory, "Creator.json");
            if (!File.Exists(path)) continue;

            string locale = Path.GetFileName(directory);
            HashSet<string> present = ReadKeys(path);
            string[] missing = required.Where(key => !present.Contains(key)).OrderBy(key => key).ToArray();
            Assert.True(missing.Length == 0, $"{locale}/Creator.json 缺少资源包编辑器文案：{string.Join(", ", missing)}");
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

    [Trait("Gate", "Smoke")]
    [Fact]
    public void Blank_page_initializes_with_meta_icon_and_inspector_warnings()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            var page = new ResourcePackStudioPage();
            Window window = Host(page);
            try
            {
                AwaitVoid(page.InitializationTask, "工作台初始化超时");
                Relayout(window, 1400, 900);

                string text = UiText.Of(page);
                Assert.Contains("资源包编辑器", text);
                Assert.Contains("草稿与文件", text);
                Assert.Contains("项目检查", text);
                Assert.Contains("2 个文件", text);
                Assert.Contains("pack.mcmeta", text);
                Assert.Contains("pack.png", text);
                Assert.Contains("还没有贴图，可在画板绘制或从物品库提取", text);
                Assert.DoesNotContain("检查通过，可以导出", text);
                Assert.DoesNotContain("有未保存改动", text);
                Assert.Contains("草稿已保存", text);
                Assert.Contains("34", text);

                // 两条内置标签页按钮：画板 / 文本 / 物品库 / 原版解包 / 包设置
                foreach (string tab in new[] { "画板", "文本", "物品库", "原版解包", "包设置" })
                {
                    Assert.Contains(page.GetVisualDescendants().OfType<Button>(), button => (button.Content as string) == tab);
                }

                Assert.Single(Directory.GetFiles(ResourcePackMake.DraftsDirectory, "*.json"));
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void Existing_draft_slot_is_restored_on_open()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            ResourcePackProject draft = ResourcePackMake.CreateDraft("持久草稿");
            draft.Description = "持久草稿描述";
            ResourcePackMake.WritePackMeta(draft, 44, "持久草稿描述");
            ResourcePackMake.AddTextFile(draft, "assets/minecraft/lang/keep.txt", "persist");
            Await(ResourcePackMake.SaveDraftSlotAsync(draft), "草稿写入超时");

            var page = new ResourcePackStudioPage();
            Window window = Host(page);
            try
            {
                AwaitVoid(page.InitializationTask, "工作台初始化超时");
                Relayout(window, 1400, 900);
                string text = UiText.Of(page);
                Assert.Contains("持久草稿", text);
                Assert.Contains("pack.mcmeta", text);
                Assert.Contains("2 个文件", text);
                Assert.Single(Directory.GetFiles(ResourcePackMake.DraftsDirectory, "*.json"));
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Trait("Gate", "Smoke")]
    [Fact]
    public void Canvas_paints_saves_texture_and_exports_zip()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            var page = new ResourcePackStudioPage();
            Window window = Host(page);
            try
            {
                AwaitVoid(page.InitializationTask, "工作台初始化超时");
                Relayout(window, 1400, 900);

                PixelCanvas canvas = page.GetVisualDescendants().OfType<PixelCanvas>().Single();
                Assert.Equal(16, canvas.PixelWidth);
                Assert.Equal(16, canvas.PixelHeight);
                Assert.True(canvas.IsEmpty());

                // 鼠标点击画布中央落笔
                Point center = canvas.TranslatePoint(new Point(canvas.Bounds.Width / 2, canvas.Bounds.Height / 2), window)!.Value;
                window.MouseDown(center, Avalonia.Input.MouseButton.Left);
                window.MouseUp(center, Avalonia.Input.MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Assert.False(canvas.IsEmpty(), "鼠标点击后画布应有像素");
                Assert.True(canvas.CanUndo);

                canvas.Undo();
                Assert.True(canvas.IsEmpty(), "撤销后画布应恢复透明");
                canvas.Redo();
                Assert.False(canvas.IsEmpty(), "重做后画布应恢复笔迹");
                canvas.ResizeNearest(32, 32);
                Assert.Equal(32, canvas.PixelWidth);

                TextBox pathBox = page.GetVisualDescendants().OfType<TextBox>()
                    .First(box => (box.PlaceholderText ?? string.Empty).StartsWith("assets/minecraft/textures/item/my_item.png", StringComparison.Ordinal));
                pathBox.Text = "assets/minecraft/textures/item/painted.png";
                Button save = FindButton(page, "保存到资源包");
                Click(save);
                Dispatcher.UIThread.RunJobs();

                string text = UiText.Of(page);
                Assert.Contains("3 个文件", text);
                Assert.Contains("assets/minecraft/textures/item/painted.png", text);
                Assert.Contains("检查通过，可以导出", text);

                // 手动保存草稿
                Click(page.GetVisualDescendants().OfType<Button>().First(button => (button.Content as string) == "保存"));
                PumpUntil(() => UiText.Of(page).Contains("草稿已保存", StringComparison.Ordinal), "草稿未能保存");

                // 导出 zip
                string zip = Path.Combine(env.Root, "export.zip");
                string? written = Await(page.ExportToPathAsync(zip), "导出超时");
                Assert.Equal(zip, written);
                Assert.True(File.Exists(zip));
                using (ZipArchive archive = ZipFile.OpenRead(zip))
                {
                    string[] names = archive.Entries.Select(entry => entry.FullName).ToArray();
                    Assert.Contains("pack.mcmeta", names);
                    Assert.Contains("pack.png", names);
                    Assert.Contains("assets/minecraft/textures/item/painted.png", names);
                    using StreamReader reader = new(Assert.Single(archive.Entries, entry => entry.FullName == "pack.mcmeta").Open());
                    string meta = reader.ReadToEnd();
                    Assert.Contains("pack_format", meta);
                }

                Relayout(window, 1400, 900);
                Assert.Contains("上次导出：", UiText.Of(page));

                // 导入刚导出的 zip 会生成新的草稿槽
                bool imported = Await(page.ImportPathAsync(zip), "导入超时");
                Assert.True(imported);
                Assert.Equal(2, Directory.GetFiles(ResourcePackMake.DraftsDirectory, "*.json").Length);
                Relayout(window, 1400, 900);
                Assert.Contains("painted.png", UiText.Of(page));
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Trait("Gate", "Smoke")]
    [Fact]
    public void Item_library_searches_extracts_and_unpacks_from_version_jar()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            var page = new ResourcePackStudioPage();
            Window window = Host(page);
            try
            {
                AwaitVoid(page.InitializationTask, "工作台初始化超时");
                Relayout(window, 1400, 900);

                // 切到物品库，等待版本 jar 目录加载完成
                Click(page.GetVisualDescendants().OfType<Button>().First(button => (button.Content as string) == "物品库"));
                PumpUntil(() => page.Catalog is not null, "物品库未能加载原版 jar 目录");
                Relayout(window, 1400, 900);
                Assert.Contains("找到 3 个条目", UiText.Of(page));

                TextBox search = page.GetVisualDescendants().OfType<TextBox>()
                    .First(box => (box.PlaceholderText ?? string.Empty).StartsWith("按物品 ID 或名称搜索", StringComparison.Ordinal));
                search.Text = "钻石";
                Dispatcher.UIThread.RunJobs();
                Assert.Contains("找到 1 个条目", UiText.Of(page));

                ListBox itemList = page.GetVisualDescendants().OfType<ListBox>()
                    .First(list => list.ItemsSource is IEnumerable<VanillaAssetEntry>);
                itemList.SelectedIndex = 0;
                Dispatcher.UIThread.RunJobs();
                Relayout(window, 1400, 900);
                string preview = UiText.Of(page);
                Assert.Contains("钻石剑", preview);
                Assert.Contains("物品 · diamond_sword", preview);

                Click(FindButton(page, "提取到资源包"));
                Dispatcher.UIThread.RunJobs();
                Assert.Contains("已提取 diamond_sword：写入 2 个文件", UiText.Of(page));
                Assert.Contains("4 个文件", UiText.Of(page));

                // 用画板编辑会把原版贴图载入画布并切回画板标签页
                Click(FindButton(page, "用画板编辑"));
                Dispatcher.UIThread.RunJobs();
                Relayout(window, 1400, 900);
                PixelCanvas canvas = page.GetVisualDescendants().OfType<PixelCanvas>().Single();
                Assert.Equal(2, canvas.PixelWidth);
                Assert.False(canvas.IsEmpty());
                Assert.Contains("已在画板打开：diamond_sword（2 × 2）", UiText.Of(page));

                // 原版解包：默认勾选物品贴图与物品模型
                Click(page.GetVisualDescendants().OfType<Button>().First(button => (button.Content as string) == "原版解包"));
                Dispatcher.UIThread.RunJobs();
                Relayout(window, 1400, 900);
                string unpackText = UiText.Of(page);
                Assert.Contains("从游戏本体解包", unpackText);
                Assert.Contains("物品贴图（2 张）", unpackText);
                Assert.Contains("物品模型（1 个）", unpackText);
                Assert.Contains("方块贴图（1 张）", unpackText);
                Assert.Contains("语言文件（2 个）", unpackText);

                Click(FindButton(page, "解包到当前资源包"));
                PumpUntil(() => UiText.Of(page).Contains("已写入", StringComparison.Ordinal) && !UiText.Of(page).Contains("正在解包…", StringComparison.Ordinal), "原版解包未完成");
                Relayout(window, 1400, 900);
                string done = UiText.Of(page);
                Assert.Contains("已写入 3 个文件（贴图 2，模型 1，语言 0）", done);
                Assert.Contains("5 个文件", done);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void Package_settings_update_pack_meta_and_icon_preview()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            var page = new ResourcePackStudioPage();
            Window window = Host(page);
            try
            {
                AwaitVoid(page.InitializationTask, "工作台初始化超时");
                Relayout(window, 1400, 900);

                Click(page.GetVisualDescendants().OfType<Button>().First(button => (button.Content as string) == "包设置"));
                Dispatcher.UIThread.RunJobs();
                Relayout(window, 1400, 900);

                TextBox nameBox = page.GetVisualDescendants().OfType<TextBox>()
                    .First(box => (box.PlaceholderText ?? string.Empty) == "例如 MofuPack");
                TextBox descBox = page.GetVisualDescendants().OfType<TextBox>()
                    .First(box => box.AcceptsReturn && (box.PlaceholderText ?? string.Empty).Contains("pack.mcmeta", StringComparison.Ordinal));
                nameBox.Text = "Mofu Studio Pack";
                descBox.Text = "由工作台维护的描述";
                Dispatcher.UIThread.RunJobs();
                Relayout(window, 1400, 900);

                Assert.Equal("Mofu Studio Pack", nameBox.Text);
                Assert.Equal("由工作台维护的描述", descBox.Text);

                // 导出后检查 pack.mcmeta 与描述已同步
                string zip = Path.Combine(env.Root, "settings.zip");
                string? written = Await(page.ExportToPathAsync(zip), "导出超时");
                Assert.NotNull(written);
                using ZipArchive archive = ZipFile.OpenRead(written!);
                using StreamReader reader = new(Assert.Single(archive.Entries, entry => entry.FullName == "pack.mcmeta").Open());
                using JsonDocument meta = JsonDocument.Parse(reader.ReadToEnd());
                JsonElement pack = meta.RootElement.GetProperty("pack");
                Assert.Equal(34, pack.GetProperty("pack_format").GetInt32());
                Assert.Equal("由工作台维护的描述", pack.GetProperty("description").GetString());
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void Page_survives_narrow_layout_without_throwing()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            var page = new ResourcePackStudioPage();
            Window window = Host(page, 983, 700);
            try
            {
                AwaitVoid(page.InitializationTask, "工作台初始化超时");
                Relayout(window, 983, 700);
                string text = UiText.Of(page);
                Assert.Contains("资源包编辑器", text);
                Assert.Contains("项目检查", text);

                Relayout(window, 780, 620);
                Assert.Contains("资源包编辑器", UiText.Of(page));
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }
}
