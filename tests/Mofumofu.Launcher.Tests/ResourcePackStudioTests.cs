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
using Avalonia.Input;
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

    private static ListBox FileListOf(ResourcePackStudioPage page) =>
        page.GetVisualDescendants().OfType<ListBox>()
            .Single(list => list.ItemsSource is IEnumerable<ResourcePackFile>);

    private static List<ResourcePackFile> FilesOf(ListBox list) =>
        list.ItemsSource?.Cast<ResourcePackFile>().ToList() ?? [];

    private static int FileIndexOf(ListBox list, string path) =>
        FilesOf(list).FindIndex(file => file.Path == path);

    private static CodeEditor TextEditorOf(ResourcePackStudioPage page) =>
        page.GetVisualDescendants().OfType<CodeEditor>().Single();

    private static bool HasTextBlock(Visual root, string text) =>
        root.GetVisualDescendants().OfType<TextBlock>().Any(block => block.Text == text);

    private static void OpenTextTab(ResourcePackStudioPage page, Window window)
    {
        Click(page.GetVisualDescendants().OfType<Button>().First(button => (button.Content as string) == "文本"));
        Dispatcher.UIThread.RunJobs();
        Relayout(window, 1400, 900);
    }

    private static void SelectFile(ListBox list, Window window, int index)
    {
        list.SelectedIndex = index;
        Dispatcher.UIThread.RunJobs();
        Relayout(window, 1400, 900);
    }

    private static void PressCtrlS(CodeEditor editor)
    {
        var args = new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.S,
            KeyModifiers = KeyModifiers.Control,
        };
        editor.Editor.TextArea.RaiseEvent(args);
        Dispatcher.UIThread.RunJobs();
    }

    [Fact]
    public void Text_tab_opens_pack_meta_with_json_highlighting_and_saves_with_ctrl_s()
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
                OpenTextTab(page, window);

                CodeEditor editor = TextEditorOf(page);
                ListBox fileList = FileListOf(page);
                Assert.True(editor.IsReadOnly);

                int metaIndex = FileIndexOf(fileList, "pack.mcmeta");
                Assert.True(metaIndex >= 0, "文件列表应包含 pack.mcmeta");
                SelectFile(fileList, window, metaIndex);
                string original = editor.Text;

                Assert.Equal("pack.mcmeta", editor.FilePath);
                Assert.Equal(CodeLanguage.Json, editor.Language);
                Assert.Equal("Json", editor.SyntaxDisplayName);
                Assert.False(editor.IsReadOnly);
                Assert.Contains("\"pack_format\": 34", original);
                string text = UiText.Of(page);
                Assert.Contains("语法：Json", text);
                Assert.Contains("已保存", text);
                Assert.Contains("已打开文本文件：pack.mcmeta", text);

                string updated = original.Replace("\"pack_format\": 34", "\"pack_format\": 35", StringComparison.Ordinal);
                Assert.NotEqual(original, updated);
                editor.Text = updated;
                Dispatcher.UIThread.RunJobs();
                Relayout(window, 1400, 900);
                Assert.True(HasTextBlock(page, "● 未保存（Ctrl+S 保存）"), "修改后应显示未保存状态");

                PressCtrlS(editor);
                Relayout(window, 1400, 900);
                Assert.False(HasTextBlock(page, "● 未保存（Ctrl+S 保存）"), "Ctrl+S 后不应仍显示未保存状态");
                Assert.True(HasTextBlock(page, "已保存"), "Ctrl+S 后应显示已保存状态");
                Assert.Contains("已保存文本文件：pack.mcmeta", UiText.Of(page));

                string savedText = FilesOf(fileList).Single(file => file.Path == "pack.mcmeta").Text;
                Assert.Equal(updated, savedText);
                using JsonDocument saved = JsonDocument.Parse(savedText);
                Assert.Equal(35, saved.RootElement.GetProperty("pack").GetProperty("pack_format").GetInt32());
                Assert.False(editor.IsReadOnly);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void Text_tab_reports_invalid_json_position_and_keeps_unsaved_text()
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
                OpenTextTab(page, window);

                CodeEditor editor = TextEditorOf(page);
                ListBox fileList = FileListOf(page);
                int metaIndex = FileIndexOf(fileList, "pack.mcmeta");
                Assert.True(metaIndex >= 0, "文件列表应包含 pack.mcmeta");
                SelectFile(fileList, window, metaIndex);
                string original = editor.Text;

                const string invalid = "{\n  \"pack\": {\n    \"pack_format\": 34,\n    bad\n  }\n}";
                editor.Text = invalid;
                Dispatcher.UIThread.RunJobs();
                Relayout(window, 1400, 900);
                Click(FindButton(page, "保存文本"));
                Dispatcher.UIThread.RunJobs();
                Relayout(window, 1400, 900);

                Assert.Equal(4, editor.Editor.TextArea.Caret.Line);
                Assert.Equal(5, editor.Editor.TextArea.Caret.Column);
                Assert.Contains("JSON 格式不合法（第 4 行，第 5 列）", UiText.Of(page));
                Assert.Equal(invalid, editor.Text);
                Assert.True(HasTextBlock(page, "● 未保存（Ctrl+S 保存）"), "非法 JSON 保存失败后仍应是未保存状态");
                Assert.Equal(original, FilesOf(fileList).Single(file => file.Path == "pack.mcmeta").Text);

                const string fixedJson = "{\n  \"pack\": {\n    \"pack_format\": 36,\n    \"description\": \"修复后\"\n  }\n}";
                editor.Text = fixedJson;
                Dispatcher.UIThread.RunJobs();
                Click(FindButton(page, "保存文本"));
                Dispatcher.UIThread.RunJobs();
                Relayout(window, 1400, 900);

                Assert.Equal(fixedJson, FilesOf(fileList).Single(file => file.Path == "pack.mcmeta").Text);
                Assert.Contains("已保存文本文件：pack.mcmeta", UiText.Of(page));
                Assert.False(HasTextBlock(page, "● 未保存（Ctrl+S 保存）"));
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void Text_tab_guards_unsaved_edits_and_discard_switches_text_file()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            const string secondPath = "assets/minecraft/lang/zh_cn.json";
            const string secondText = "{\"key\":\"值\"}";
            ResourcePackProject draft = ResourcePackMake.CreateDraft("文本编辑测试");
            ResourcePackMake.WritePackMeta(draft, 34, "文本编辑测试描述");
            ResourcePackMake.AddTextFile(draft, secondPath, secondText);
            Await(ResourcePackMake.SaveDraftSlotAsync(draft), "草稿写入超时");

            var page = new ResourcePackStudioPage();
            Window window = Host(page);
            string? dialogTitle = null;
            object? dialogContent = null;
            void OnDialog(string title, object content, Control? anchor)
            {
                dialogTitle = title;
                dialogContent = content;
            }

            Shell.DialogRequested += OnDialog;
            try
            {
                AwaitVoid(page.InitializationTask, "工作台初始化超时");
                Relayout(window, 1400, 900);
                OpenTextTab(page, window);

                CodeEditor editor = TextEditorOf(page);
                ListBox fileList = FileListOf(page);
                Assert.Equal(2, FilesOf(fileList).Count);
                int metaIndex = FileIndexOf(fileList, "pack.mcmeta");
                int secondIndex = FileIndexOf(fileList, secondPath);
                Assert.True(metaIndex >= 0, "文件列表应包含 pack.mcmeta");
                Assert.True(secondIndex >= 0, "文件列表应包含第二个 JSON 文本文件");

                SelectFile(fileList, window, metaIndex);
                string originalMeta = editor.Text;
                string edited = originalMeta.Replace("\"pack_format\": 34", "\"pack_format\": 35", StringComparison.Ordinal);
                Assert.NotEqual(originalMeta, edited);
                editor.Text = edited;
                Dispatcher.UIThread.RunJobs();
                Relayout(window, 1400, 900);
                Assert.True(HasTextBlock(page, "● 未保存（Ctrl+S 保存）"), "修改后应显示未保存状态");

                SelectFile(fileList, window, secondIndex);
                Assert.Equal("未保存的更改", dialogTitle);
                StackPanel dialog = Assert.IsType<StackPanel>(dialogContent);
                Assert.Contains("「pack.mcmeta」还有未保存的更改，继续会丢失。", UiText.Of(dialog));
                Assert.Equal(metaIndex, fileList.SelectedIndex);
                Assert.Equal("pack.mcmeta", editor.FilePath);
                Assert.Equal(edited, editor.Text);

                Button cancel = dialog.GetVisualDescendants().OfType<Button>()
                    .Single(button => button.Classes.Contains("dialog-cancel"));
                Click(cancel);
                Dispatcher.UIThread.RunJobs();
                Relayout(window, 1400, 900);
                Assert.Equal(metaIndex, fileList.SelectedIndex);
                Assert.Equal("pack.mcmeta", editor.FilePath);
                Assert.Equal(edited, editor.Text);
                Assert.True(HasTextBlock(page, "● 未保存（Ctrl+S 保存）"), "取消弹窗后应保留未保存状态");

                dialogTitle = null;
                dialogContent = null;
                SelectFile(fileList, window, secondIndex);
                Assert.Equal("未保存的更改", dialogTitle);
                StackPanel secondDialog = Assert.IsType<StackPanel>(dialogContent);
                Button discard = secondDialog.GetVisualDescendants().OfType<Button>()
                    .Single(button => (button.Content as string) == "不保存");
                Click(discard);
                Dispatcher.UIThread.RunJobs();
                Relayout(window, 1400, 900);

                Assert.Equal(secondIndex, fileList.SelectedIndex);
                Assert.Equal(secondPath, editor.FilePath);
                Assert.Equal(secondText, editor.Text);
                Assert.Equal(CodeLanguage.Json, editor.Language);
                Assert.Equal("Json", editor.SyntaxDisplayName);
                Assert.False(HasTextBlock(page, "● 未保存（Ctrl+S 保存）"));
                Assert.True(HasTextBlock(page, "已保存"), "切换后应显示新文件的已保存状态");
                Assert.Equal(originalMeta, FilesOf(fileList).Single(file => file.Path == "pack.mcmeta").Text);

                dialogTitle = null;
                SelectFile(fileList, window, metaIndex);
                Assert.Null(dialogTitle);
                Assert.Equal("pack.mcmeta", editor.FilePath);
                Assert.Equal(originalMeta, editor.Text);
            }
            finally
            {
                Shell.DialogRequested -= OnDialog;
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }
    [Fact]
    public void Text_tab_discard_restores_saved_text_and_clears_editor_when_selecting_png()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            const string texturePath = "assets/minecraft/textures/test.png";
            ResourcePackProject draft = ResourcePackMake.CreateDraft("丢弃文本测试");
            ResourcePackMake.WritePackMeta(draft, 34, "丢弃文本测试描述");
            ResourcePackMake.AddTexture(draft, texturePath, ResourcePackPng.Encode(1, 1, [10, 20, 30, 255]));
            Await(ResourcePackMake.SaveDraftSlotAsync(draft), "草稿写入超时");

            var page = new ResourcePackStudioPage();
            Window window = Host(page);
            string? dialogTitle = null;
            object? dialogContent = null;
            void OnDialog(string title, object content, Control? anchor)
            {
                dialogTitle = title;
                dialogContent = content;
            }

            Shell.DialogRequested += OnDialog;
            try
            {
                AwaitVoid(page.InitializationTask, "工作台初始化超时");
                Relayout(window, 1400, 900);
                OpenTextTab(page, window);

                CodeEditor editor = TextEditorOf(page);
                ListBox fileList = FileListOf(page);
                int metaIndex = FileIndexOf(fileList, "pack.mcmeta");
                int pngIndex = FileIndexOf(fileList, texturePath);
                Assert.True(metaIndex >= 0 && pngIndex >= 0, "文件列表应包含 pack.mcmeta 与贴图");
                SelectFile(fileList, window, metaIndex);
                string original = editor.Text;
                string edited = original.Replace("\"pack_format\": 34", "\"pack_format\": 35", StringComparison.Ordinal);
                Assert.NotEqual(original, edited);
                editor.Text = edited;
                Dispatcher.UIThread.RunJobs();
                Relayout(window, 1400, 900);
                Assert.True(HasTextBlock(page, "● 未保存（Ctrl+S 保存）"), "修改后应显示未保存状态");

                SelectFile(fileList, window, pngIndex);
                Assert.Equal("未保存的更改", dialogTitle);
                StackPanel dialog = Assert.IsType<StackPanel>(dialogContent);
                Button discard = dialog.GetVisualDescendants().OfType<Button>().Single(button => (button.Content as string) == "不保存");
                Click(discard);
                Dispatcher.UIThread.RunJobs();
                Relayout(window, 1400, 900);

                Assert.Equal(pngIndex, fileList.SelectedIndex);
                Assert.True(editor.IsReadOnly);
                Assert.Equal(string.Empty, editor.Text);
                Assert.Null(editor.FilePath);
                Assert.Equal(CodeLanguage.Plain, editor.Language);
                Assert.False(HasTextBlock(page, "● 未保存（Ctrl+S 保存）"));

                PressCtrlS(editor);
                Assert.Equal(original, FilesOf(fileList).Single(file => file.Path == "pack.mcmeta").Text);
                Assert.Equal(string.Empty, editor.Text);
            }
            finally
            {
                Shell.DialogRequested -= OnDialog;
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void Text_tab_guards_dirty_text_when_reelecting_same_file_after_filtering()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            const string secondPath = "assets/minecraft/lang/zh_cn.json";
            ResourcePackProject draft = ResourcePackMake.CreateDraft("同文件重选测试");
            ResourcePackMake.WritePackMeta(draft, 34, "同文件重选测试描述");
            ResourcePackMake.AddTextFile(draft, secondPath, "{\"key\":\"值\"}");
            Await(ResourcePackMake.SaveDraftSlotAsync(draft), "草稿写入超时");

            var page = new ResourcePackStudioPage();
            Window window = Host(page);
            string? dialogTitle = null;
            object? dialogContent = null;
            void OnDialog(string title, object content, Control? anchor)
            {
                dialogTitle = title;
                dialogContent = content;
            }

            Shell.DialogRequested += OnDialog;
            try
            {
                AwaitVoid(page.InitializationTask, "工作台初始化超时");
                Relayout(window, 1400, 900);
                OpenTextTab(page, window);

                CodeEditor editor = TextEditorOf(page);
                ListBox fileList = FileListOf(page);
                Assert.Equal(2, FilesOf(fileList).Count);
                int metaIndex = FileIndexOf(fileList, "pack.mcmeta");
                Assert.True(metaIndex >= 0, "文件列表应包含 pack.mcmeta");
                SelectFile(fileList, window, metaIndex);
                string original = editor.Text;
                string edited = original.Replace("\"pack_format\": 34", "\"pack_format\": 35", StringComparison.Ordinal);
                Assert.NotEqual(original, edited);
                editor.Text = edited;
                Dispatcher.UIThread.RunJobs();
                Relayout(window, 1400, 900);

                TextBox search = page.GetVisualDescendants().OfType<TextBox>()
                    .Single(box => box.PlaceholderText == "搜索文件路径…");
                search.Text = "zh_cn";
                Dispatcher.UIThread.RunJobs();
                Relayout(window, 1400, 900);
                Assert.Equal(1, FilesOf(fileList).Count);
                Assert.Equal(-1, fileList.SelectedIndex);
                search.Text = string.Empty;
                Dispatcher.UIThread.RunJobs();
                Relayout(window, 1400, 900);
                Assert.Equal(2, FilesOf(fileList).Count);
                Assert.Equal(-1, fileList.SelectedIndex);

                dialogTitle = null;
                dialogContent = null;
                fileList.SelectedIndex = metaIndex;
                Dispatcher.UIThread.RunJobs();
                Relayout(window, 1400, 900);
                Assert.Equal("未保存的更改", dialogTitle);
                StackPanel dialog = Assert.IsType<StackPanel>(dialogContent);
                Button cancel = dialog.GetVisualDescendants().OfType<Button>().Single(button => button.Classes.Contains("dialog-cancel"));
                Click(cancel);
                Dispatcher.UIThread.RunJobs();
                Relayout(window, 1400, 900);
                Assert.Equal(metaIndex, fileList.SelectedIndex);
                Assert.Equal(edited, editor.Text);
                Assert.True(HasTextBlock(page, "● 未保存（Ctrl+S 保存）"), "取消后应保留未保存状态");

                fileList.SelectedIndex = -1;
                Dispatcher.UIThread.RunJobs();
                dialogTitle = null;
                dialogContent = null;
                fileList.SelectedIndex = metaIndex;
                Dispatcher.UIThread.RunJobs();
                Relayout(window, 1400, 900);
                Assert.Equal("未保存的更改", dialogTitle);
                StackPanel secondDialog = Assert.IsType<StackPanel>(dialogContent);
                Button discard = secondDialog.GetVisualDescendants().OfType<Button>().Single(button => (button.Content as string) == "不保存");
                Click(discard);
                Dispatcher.UIThread.RunJobs();
                Relayout(window, 1400, 900);

                Assert.Equal(metaIndex, fileList.SelectedIndex);
                Assert.Equal("pack.mcmeta", editor.FilePath);
                Assert.Equal(original, editor.Text);
                Assert.False(HasTextBlock(page, "● 未保存（Ctrl+S 保存）"));
                Assert.Equal(original, FilesOf(fileList).Single(file => file.Path == "pack.mcmeta").Text);
            }
            finally
            {
                Shell.DialogRequested -= OnDialog;
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void Draft_switch_after_save_stays_on_target_in_combo()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            const string nameA = "草稿甲";
            const string nameB = "草稿乙";
            ResourcePackProject draftA = ResourcePackMake.CreateDraft(nameA);
            ResourcePackMake.WritePackMeta(draftA, 34, "草稿甲描述");
            ResourcePackMake.AddTextFile(draftA, "a.txt", "alpha");
            Await(ResourcePackMake.SaveDraftSlotAsync(draftA), "草稿甲写入超时");
            Thread.Sleep(30);
            ResourcePackProject draftB = ResourcePackMake.CreateDraft(nameB);
            ResourcePackMake.WritePackMeta(draftB, 34, "草稿乙描述");
            ResourcePackMake.AddTextFile(draftB, "b.txt", "beta");
            Await(ResourcePackMake.SaveDraftSlotAsync(draftB), "草稿乙写入超时");

            var page = new ResourcePackStudioPage();
            Window window = Host(page);
            string? dialogTitle = null;
            object? dialogContent = null;
            void OnDialog(string title, object content, Control? anchor)
            {
                dialogTitle = title;
                dialogContent = content;
            }

            Shell.DialogRequested += OnDialog;
            try
            {
                AwaitVoid(page.InitializationTask, "工作台初始化超时");
                Relayout(window, 1400, 900);
                ComboBox draftCombo = page.GetVisualDescendants().OfType<ComboBox>().Single(combo =>
                    combo.ItemsSource is System.Collections.IEnumerable items &&
                    items.Cast<object>().Any(item => (item.ToString() ?? string.Empty).StartsWith(nameA, StringComparison.Ordinal)));
                Assert.Equal(2, draftCombo.ItemCount);
                string initialName = draftCombo.SelectedItem?.ToString()?.StartsWith(nameA, StringComparison.Ordinal) == true ? nameA : nameB;
                string targetName = initialName == nameA ? nameB : nameA;

                OpenTextTab(page, window);
                CodeEditor editor = TextEditorOf(page);
                ListBox fileList = FileListOf(page);
                int metaIndex = FileIndexOf(fileList, "pack.mcmeta");
                Assert.True(metaIndex >= 0, "文件列表应包含 pack.mcmeta");
                SelectFile(fileList, window, metaIndex);
                string original = editor.Text;
                string edited = original.Replace("\"pack_format\": 34", "\"pack_format\": 35", StringComparison.Ordinal);
                Assert.NotEqual(original, edited);
                editor.Text = edited;
                Dispatcher.UIThread.RunJobs();
                Relayout(window, 1400, 900);

                List<string> labels = draftCombo.ItemsSource!.Cast<object>().Select(item => item.ToString() ?? string.Empty).ToList();
                int targetIndex = labels.FindIndex(label => label.StartsWith(targetName, StringComparison.Ordinal));
                Assert.True(targetIndex >= 0, "下拉列表应包含目标草稿");
                dialogTitle = null;
                dialogContent = null;
                draftCombo.SelectedIndex = targetIndex;
                Dispatcher.UIThread.RunJobs();
                Relayout(window, 1400, 900);
                Assert.Equal("未保存的更改", dialogTitle);

                StackPanel dialog = Assert.IsType<StackPanel>(dialogContent);
                Button save = dialog.GetVisualDescendants().OfType<Button>().Single(button => (button.Content as string) == "保存并继续");
                Click(save);
                Dispatcher.UIThread.RunJobs();
                PumpUntil(() =>
                    draftCombo.SelectedItem?.ToString()?.StartsWith(targetName, StringComparison.Ordinal) == true
                    && UiText.Of(page).Contains("已切换到草稿：" + targetName), "保存并继续后应停在目标草稿");
                Assert.False(HasTextBlock(page, "● 未保存（Ctrl+S 保存）"));
            }
            finally
            {
                Shell.DialogRequested -= OnDialog;
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void Text_tab_delete_draft_dialog_does_not_offer_save_and_continue()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            ResourcePackProject draft = ResourcePackMake.CreateDraft("删除确认测试");
            ResourcePackMake.WritePackMeta(draft, 34, "删除确认测试描述");
            ResourcePackMake.AddTextFile(draft, "assets/minecraft/lang/zh_cn.json", "{\"key\":\"值\"}");
            Await(ResourcePackMake.SaveDraftSlotAsync(draft), "草稿写入超时");

            var page = new ResourcePackStudioPage();
            Window window = Host(page);
            string? dialogTitle = null;
            object? dialogContent = null;
            void OnDialog(string title, object content, Control? anchor)
            {
                dialogTitle = title;
                dialogContent = content;
            }

            Shell.DialogRequested += OnDialog;
            try
            {
                AwaitVoid(page.InitializationTask, "工作台初始化超时");
                Relayout(window, 1400, 900);
                OpenTextTab(page, window);
                CodeEditor editor = TextEditorOf(page);
                ListBox fileList = FileListOf(page);
                int metaIndex = FileIndexOf(fileList, "pack.mcmeta");
                SelectFile(fileList, window, metaIndex);
                string original = editor.Text;
                editor.Text = original.Replace("\"pack_format\": 34", "\"pack_format\": 35", StringComparison.Ordinal);
                Dispatcher.UIThread.RunJobs();
                Relayout(window, 1400, 900);
                Assert.True(HasTextBlock(page, "● 未保存（Ctrl+S 保存）"));

                Button delete = page.GetVisualDescendants().OfType<Button>().Single(button => (button.Content as string) == "删除");
                Click(delete);
                Dispatcher.UIThread.RunJobs();
                Relayout(window, 1400, 900);
                Assert.Equal("再点一次删除", delete.Content as string);
                Click(delete);
                Dispatcher.UIThread.RunJobs();
                Relayout(window, 1400, 900);
                Assert.Equal("未保存的更改", dialogTitle);

                StackPanel dialog = Assert.IsType<StackPanel>(dialogContent);
                Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<Button>(), button => UiText.Of(button).Contains("保存并继续", StringComparison.Ordinal));
                Button discard = dialog.GetVisualDescendants().OfType<Button>().Single(button => (button.Content as string) == "不保存");
                Click(discard);
                Dispatcher.UIThread.RunJobs();
                PumpUntil(() => UiText.Of(page).Contains("已删除草稿：删除确认测试", StringComparison.Ordinal), "删除草稿后应完成刷新");
                Assert.False(HasTextBlock(page, "● 未保存（Ctrl+S 保存）"));
                Assert.Equal(string.Empty, editor.Text);
                Assert.Null(editor.FilePath);
            }
            finally
            {
                Shell.DialogRequested -= OnDialog;
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void Text_tab_reports_json_error_column_in_utf16_characters_for_non_ascii_text()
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
                OpenTextTab(page, window);
                CodeEditor editor = TextEditorOf(page);
                ListBox fileList = FileListOf(page);
                int metaIndex = FileIndexOf(fileList, "pack.mcmeta");
                SelectFile(fileList, window, metaIndex);

                const string invalid = "{\n  \"描述\": \"中文\", \"x\": tru\n}";
                JsonException? parseError = null;
                try
                {
                    using JsonDocument ignored = JsonDocument.Parse(invalid);
                }
                catch (JsonException ex)
                {
                    parseError = ex;
                }

                Assert.NotNull(parseError);
                int zeroBasedLine = (int)(parseError!.LineNumber ?? 0);
                int expectedLine = zeroBasedLine + 1;
                string lineText = invalid.Split('\n')[zeroBasedLine];
                int byteOffset = (int)(parseError.BytePositionInLine ?? 0);
                int expectedColumn = Encoding.UTF8.GetCharCount(Encoding.UTF8.GetBytes(lineText), 0, byteOffset) + 1;
                Assert.True(expectedColumn < byteOffset + 1, "测试 JSON 的错误列必须在多字节字符之后");

                editor.Text = invalid;
                Dispatcher.UIThread.RunJobs();
                Click(FindButton(page, "保存文本"));
                Dispatcher.UIThread.RunJobs();
                Relayout(window, 1400, 900);
                Assert.Equal(expectedLine, editor.Editor.TextArea.Caret.Line);
                Assert.Equal(expectedColumn, editor.Editor.TextArea.Caret.Column);
                Assert.Contains($"第 {expectedLine} 行，第 {expectedColumn} 列", UiText.Of(page));
                Assert.Equal(invalid, editor.Text);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    private static string ReadSavedPackMeta(string draftId)
    {
        ResourcePackDraft draft = ResourcePackMake.LoadDraftSlotAsync(draftId).GetAwaiter().GetResult();
        return draft.Files?.FirstOrDefault(file => file.Path == "pack.mcmeta")?.Text ?? string.Empty;
    }

    private static string SingleDraftId() =>
        Path.GetFileNameWithoutExtension(Directory.GetFiles(ResourcePackMake.DraftsDirectory, "*.json").Single());

    /// <summary>
    /// 自动保存由 DispatcherTimer 驱动；PumpUntil 只排空已有作业，不会让计时器到期。
    /// 这里短暂进入 Dispatcher 主循环，等自动保存的回调真正执行。
    /// </summary>
    private static void WaitForTimerDrivenCondition(Func<bool> condition, string message, int timeoutMs = 15000)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(timeoutMs));
        var poll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
        poll.Tick += (_, _) =>
        {
            if (condition())
            {
                timeout.Cancel();
            }
        };
        poll.Start();
        try
        {
            Dispatcher.UIThread.MainLoop(timeout.Token);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            poll.Stop();
        }

        Assert.True(condition(), message);
    }

    [Fact]
    public void Text_tab_preserves_structured_pack_meta_fields_through_autosave_and_export()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            const string meta = """
                {
                  "pack": {
                    "pack_format": 34,
                    "description": { "text": "金色描述", "color": "gold" },
                    "supported_formats": [ 34, 40 ],
                    "overlays": [ { "formats": 34, "directory": "overlay" } ],
                    "filter": { "block": [ { "namespace": "minecraft", "path": "block" } ] }
                  },
                  "custom": { "keep": true }
                }
                """;
            ResourcePackProject draft = ResourcePackMake.CreateDraft("结构化元数据测试");
            ResourcePackMake.AddTextFile(draft, "pack.mcmeta", meta);
            Await(ResourcePackMake.SaveDraftSlotAsync(draft), "草稿写入超时");
            string draftId = draft.DraftId;

            var page = new ResourcePackStudioPage();
            Window window = Host(page);
            try
            {
                AwaitVoid(page.InitializationTask, "工作台初始化超时");
                Relayout(window, 1400, 900);
                OpenTextTab(page, window);
                CodeEditor editor = TextEditorOf(page);
                ListBox fileList = FileListOf(page);
                int metaIndex = FileIndexOf(fileList, "pack.mcmeta");
                Assert.True(metaIndex >= 0, "文件列表应包含 pack.mcmeta");
                SelectFile(fileList, window, metaIndex);
                string original = editor.Text;
                Assert.Contains("\"color\": \"gold\"", original);
                Assert.Contains("\"overlays\"", original);

                string updated = original.Replace("\"pack_format\": 34", "\"pack_format\": 35", StringComparison.Ordinal);
                Assert.NotEqual(original, updated);
                editor.Text = updated;
                Dispatcher.UIThread.RunJobs();
                PressCtrlS(editor);
                Assert.Equal(updated, FilesOf(fileList).Single(file => file.Path == "pack.mcmeta").Text);

                WaitForTimerDrivenCondition(() => ReadSavedPackMeta(draftId) == updated,
                    "自动保存不应以最小元数据改写 pack.mcmeta");

                string saved = ReadSavedPackMeta(draftId);
                using (JsonDocument document = JsonDocument.Parse(saved))
                {
                    JsonElement pack = document.RootElement.GetProperty("pack");
                    Assert.Equal(35, pack.GetProperty("pack_format").GetInt32());
                    Assert.Equal("金色描述", pack.GetProperty("description").GetProperty("text").GetString());
                    Assert.Equal("gold", pack.GetProperty("description").GetProperty("color").GetString());
                    Assert.Equal(2, pack.GetProperty("supported_formats").GetArrayLength());
                    Assert.Equal("overlay", pack.GetProperty("overlays")[0].GetProperty("directory").GetString());
                    Assert.True(pack.TryGetProperty("filter", out _));
                    Assert.True(document.RootElement.GetProperty("custom").GetProperty("keep").GetBoolean());
                }

                string zip = Path.Combine(env.Root, "structured.zip");
                Assert.Equal(zip, Await(page.ExportToPathAsync(zip), "导出超时"));
                using ZipArchive archive = ZipFile.OpenRead(zip);
                using StreamReader reader = new(Assert.Single(archive.Entries, entry => entry.FullName == "pack.mcmeta").Open());
                Assert.Equal(saved, reader.ReadToEnd());
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void Top_save_and_export_flush_dirty_text_editor()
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
                OpenTextTab(page, window);
                CodeEditor editor = TextEditorOf(page);
                ListBox fileList = FileListOf(page);
                int metaIndex = FileIndexOf(fileList, "pack.mcmeta");
                Assert.True(metaIndex >= 0, "文件列表应包含 pack.mcmeta");
                SelectFile(fileList, window, metaIndex);

                string original = editor.Text;
                string edited = original.Replace("\"pack_format\": 34", "\"pack_format\": 35", StringComparison.Ordinal);
                Assert.NotEqual(original, edited);
                editor.Text = edited;
                Dispatcher.UIThread.RunJobs();
                Relayout(window, 1400, 900);
                Assert.True(HasTextBlock(page, "● 未保存（Ctrl+S 保存）"), "修改后应显示未保存状态");

                Button save = page.GetVisualDescendants().OfType<Button>().First(button => (button.Content as string) == "保存");
                Click(save);
                Dispatcher.UIThread.RunJobs();
                PumpUntil(() => UiText.Of(page).Contains("草稿已保存", StringComparison.Ordinal), "顶部保存应完成");
                Dispatcher.UIThread.RunJobs();
                string draftId = SingleDraftId();
                Assert.Equal(edited, ReadSavedPackMeta(draftId));
                Assert.False(HasTextBlock(page, "● 未保存（Ctrl+S 保存）"));

                string second = edited.Replace("\"pack_format\": 35", "\"pack_format\": 36", StringComparison.Ordinal);
                Assert.NotEqual(edited, second);
                editor.Text = second;
                Dispatcher.UIThread.RunJobs();
                Relayout(window, 1400, 900);
                Assert.True(HasTextBlock(page, "● 未保存（Ctrl+S 保存）"), "再次修改后应显示未保存状态");

                string zip = Path.Combine(env.Root, "flush-export.zip");
                Assert.Equal(zip, Await(page.ExportToPathAsync(zip), "导出超时"));
                using ZipArchive archive = ZipFile.OpenRead(zip);
                using StreamReader reader = new(Assert.Single(archive.Entries, entry => entry.FullName == "pack.mcmeta").Open());
                string exported = reader.ReadToEnd();
                Assert.Equal(second, exported);
                using JsonDocument document = JsonDocument.Parse(exported);
                Assert.Equal(36, document.RootElement.GetProperty("pack").GetProperty("pack_format").GetInt32());
                WaitForTimerDrivenCondition(() => ReadSavedPackMeta(draftId) == second, "导出后应把文本写回草稿", 15000);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void Detaching_dirty_text_editor_flushes_text_to_draft()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new Env();
            var page = new ResourcePackStudioPage();
            Window window = Host(page);
            bool closed = false;
            try
            {
                AwaitVoid(page.InitializationTask, "工作台初始化超时");
                Relayout(window, 1400, 900);
                OpenTextTab(page, window);
                CodeEditor editor = TextEditorOf(page);
                ListBox fileList = FileListOf(page);
                int metaIndex = FileIndexOf(fileList, "pack.mcmeta");
                Assert.True(metaIndex >= 0, "文件列表应包含 pack.mcmeta");
                SelectFile(fileList, window, metaIndex);
                string original = editor.Text;
                string edited = original.Replace("\"pack_format\": 34", "\"pack_format\": 35", StringComparison.Ordinal);
                Assert.NotEqual(original, edited);
                editor.Text = edited;
                Dispatcher.UIThread.RunJobs();
                Relayout(window, 1400, 900);
                Assert.True(HasTextBlock(page, "● 未保存（Ctrl+S 保存）"), "修改后应显示未保存状态");

                string draftId = SingleDraftId();
                Assert.NotEqual(edited, ReadSavedPackMeta(draftId));

                window.Close();
                closed = true;
                Dispatcher.UIThread.RunJobs();
                PumpUntil(() => ReadSavedPackMeta(draftId) == edited &&
                                UiText.Of(page).Contains("自动保存草稿", StringComparison.Ordinal),
                    "离开页面时应先把未保存文本写回草稿");
                Assert.Equal(edited, ReadSavedPackMeta(draftId));
            }
            finally
            {
                if (!closed)
                {
                    window.Close();
                }

                Dispatcher.UIThread.RunJobs();
            }
        });
    }
}
