using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using MofuCore.Tools;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 资源包工作台的核心逻辑：PNG 编解码、多草稿槽、检查统计、导入导出往返，
/// 以及从 Minecraft 客户端 jar 目录搜索物品与按类别解包。
/// </summary>
public sealed class ResourcePackStudioTests : IDisposable
{
    private readonly string _root;
    private readonly string _oldDataRoot;

    public ResourcePackStudioTests()
    {
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "resourcepack-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _oldDataRoot = ResourcePackMake.DataRoot;
        ResourcePackMake.DataRoot = _root;
    }

    public void Dispose()
    {
        ResourcePackMake.DataRoot = _oldDataRoot;
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // ---------------- PNG ----------------

    [Fact]
    public void Png_roundtrip_keeps_pixels_and_alpha()
    {
        byte[] rgba =
        [
            255, 0, 0, 255, 0, 255, 0, 128,
            0, 0, 255, 64, 10, 20, 30, 0,
        ];

        byte[] png = ResourcePackPng.Encode(2, 2, rgba);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png[..8]);

        ResourcePackImage decoded = ResourcePackPng.Decode(png);
        Assert.Equal(2, decoded.Width);
        Assert.Equal(2, decoded.Height);
        Assert.Equal(rgba, decoded.Rgba);
    }

    [Fact]
    public void Png_decode_rejects_non_png_and_bad_dimensions()
    {
        Assert.Throws<InvalidOperationException>(() => ResourcePackPng.Decode(new byte[] { 1, 2, 3, 4 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => ResourcePackPng.Encode(0, 4, []));
        Assert.Throws<ArgumentException>(() => ResourcePackPng.Encode(2, 2, new byte[3]));
    }

    [Fact]
    public void Png_resize_nearest_replicates_pixels()
    {
        byte[] rgba =
        [
            1, 2, 3, 255, 4, 5, 6, 255,
            7, 8, 9, 255, 10, 11, 12, 255,
        ];
        ResourcePackImage resized = ResourcePackPng.ResizeNearest(new ResourcePackImage(2, 2, rgba), 4, 4);
        Assert.Equal(4, resized.Width);
        Assert.Equal(4, resized.Height);
        // 左上角 2x2 都来自源像素 (0,0)
        Assert.Equal(new byte[] { 1, 2, 3, 255 }, resized.Rgba[..4]);
        Assert.Equal(new byte[] { 1, 2, 3, 255 }, resized.Rgba[((1 * 4 + 1) * 4)..(((1 * 4 + 1) * 4) + 4)]);
        // 右下角来自源像素 (1,1)
        Assert.Equal(new byte[] { 10, 11, 12, 255 }, resized.Rgba[((3 * 4 + 3) * 4)..(((3 * 4 + 3) * 4) + 4)]);
    }

    [Fact]
    public void Png_create_solid_and_generated_icon_decode()
    {
        ResourcePackImage solid = ResourcePackPng.CreateSolid(3, 2, 0x80112233);
        Assert.Equal(3, solid.Width);
        Assert.Equal(2, solid.Height);
        Assert.Equal(new byte[] { 0x11, 0x22, 0x33, 0x80 }, solid.Rgba[..4]);

        ResourcePackProject project = ResourcePackMake.CreateDraft("图标测试");
        ResourcePackFile iconFile = ResourcePackMake.GenerateIcon(project, 64, 0x3FC6C1);
        byte[] icon = ResourcePackMake.ReadFileBytes(project, iconFile.Path);
        ResourcePackImage decoded = ResourcePackPng.Decode(icon);
        Assert.Equal(64, decoded.Width);
        Assert.Equal(64, decoded.Height);
    }

    // ---------------- 草稿 ----------------

    [Fact]
    public async Task Draft_slots_roundtrip_all_project_fields()
    {
        ResourcePackProject project = ResourcePackMake.CreateDraft("测试资源包");
        project.Description = "含 alpha 的贴图与模型";
        project.PackFormat = 46;
        project.MinimumFormat = 34;
        project.Resolution = 32;
        byte[] png = ResourcePackPng.Encode(1, 1, [9, 8, 7, 255]);
        ResourcePackMake.AddTexture(project, "assets/test/textures/item/x.png", png);
        ResourcePackMake.AddModelJson(project, "assets/test/models/item/x.json", "{\"parent\":\"item/generated\"}");
        ResourcePackMake.AddTextFile(project, "assets/test/lang/zh_cn.json", "{\"item.test.x\":\"测试\"}");

        string id = await ResourcePackMake.SaveDraftSlotAsync(project);
        Assert.Equal(id, project.DraftId);
        Assert.True(File.Exists(ResourcePackMake.DraftSlotPath(id)));

        IReadOnlyList<ResourcePackDraftInfo> slots = await ResourcePackMake.ListDraftSlotsAsync();
        ResourcePackDraftInfo info = Assert.Single(slots);
        Assert.Equal(id, info.Id);
        Assert.Equal("测试资源包", info.Name);
        Assert.Equal(3, info.FileCount);
        Assert.Equal(46, info.PackFormat);
        Assert.Equal(32, info.Resolution);

        ResourcePackDraft draft = await ResourcePackMake.LoadDraftSlotAsync(id);
        Assert.True(draft.Found);
        ResourcePackProject restored = ResourcePackMake.ProjectFromDraft(draft);
        Assert.Equal("测试资源包", restored.Name);
        Assert.Equal("含 alpha 的贴图与模型", restored.Description);
        Assert.Equal(46, restored.PackFormat);
        Assert.Equal(34, restored.MinimumFormat);
        Assert.Equal(32, restored.Resolution);
        Assert.Equal(3, restored.Files.Count);
        Assert.Equal(png, ResourcePackMake.ReadFileBytes(restored, "assets/test/textures/item/x.png"));

        await ResourcePackMake.DeleteDraftSlotAsync(id);
        Assert.False(File.Exists(ResourcePackMake.DraftSlotPath(id)));
        Assert.Empty(await ResourcePackMake.ListDraftSlotsAsync());
    }

    [Fact]
    public async Task Draft_slots_keep_multiple_entries_and_reject_unsafe_ids()
    {
        ResourcePackProject first = ResourcePackMake.CreateDraft("第一个");
        first.Description = "a";
        ResourcePackProject second = ResourcePackMake.CreateDraft("第二个");
        second.Description = "b";
        string id1 = await ResourcePackMake.SaveDraftSlotAsync(first);
        string id2 = await ResourcePackMake.SaveDraftSlotAsync(second);
        Assert.NotEqual(id1, id2);

        IReadOnlyList<ResourcePackDraftInfo> slots = await ResourcePackMake.ListDraftSlotsAsync();
        Assert.Equal(2, slots.Count);
        Assert.Contains(slots, item => item.Id == id1 && item.Name == "第一个");
        Assert.Contains(slots, item => item.Id == id2 && item.Name == "第二个");

        Assert.Throws<InvalidOperationException>(() => ResourcePackMake.NormalizeDraftId("../escape"));
        Assert.Throws<InvalidOperationException>(() => ResourcePackMake.NormalizeDraftId("a/b"));
        Assert.Equal("ok-1_A", ResourcePackMake.NormalizeDraftId("ok-1_A"));
    }

    [Fact]
    public async Task Inspect_counts_files_and_reads_pack_meta()
    {
        ResourcePackProject project = ResourcePackMake.CreateDraft("检查");
        project.Description = "检查用描述";
        ResourcePackMake.WritePackMeta(project, 34, "检查用描述", 26);
        ResourcePackMake.AddTexture(project, "assets/minecraft/textures/item/a.png", ResourcePackPng.Encode(1, 1, [1, 2, 3, 4]));
        ResourcePackMake.AddModelJson(project, "assets/minecraft/models/item/a.json", "{\"parent\":\"item/generated\"}");
        ResourcePackMake.AddTextFile(project, "assets/minecraft/lang/zh_cn.json", "{}");
        ResourcePackMake.AddBinaryFile(project, "assets/minecraft/other.bin", [1, 2, 3]);

        ResourcePackStats stats = ResourcePackMake.Inspect(project);
        Assert.Equal(5, stats.FileCount);
        Assert.Equal(1, stats.TextureCount);
        Assert.Equal(1, stats.ModelCount);
        Assert.Equal(1, stats.TextCount);
        Assert.Equal(1, stats.BinaryCount);
        Assert.True(stats.HasPackMeta);
        Assert.False(stats.HasIcon);
        Assert.True(stats.TotalBytes > 0);

        Assert.True(ResourcePackMake.TryReadPackMeta(project, out int format, out string description, out int? minimum));
        Assert.Equal(34, format);
        Assert.Equal("检查用描述", description);
        Assert.Equal(26, minimum);
    }

    [Fact]
    public async Task Export_and_import_roundtrip_keeps_files()
    {
        ResourcePackProject project = ResourcePackMake.CreateDraft("往返包");
        ResourcePackMake.WritePackMeta(project, 34, "往返描述");
        byte[] png = ResourcePackPng.Encode(2, 2, [1, 2, 3, 255, 4, 5, 6, 255, 7, 8, 9, 255, 10, 11, 12, 255]);
        ResourcePackMake.AddTexture(project, "assets/minecraft/textures/item/a.png", png);
        ResourcePackMake.AddTextFile(project, "assets/minecraft/lang/zh_cn.json", "{\"a\":\"b\"}");

        string zip = Path.Combine(_root, "out.zip");
        string written = await ResourcePackMake.ExportAsync(project, zip);
        Assert.Equal(zip, written);
        Assert.True(File.Exists(zip));

        ResourcePackProject imported = await ResourcePackMake.ImportAsync(zip);
        Assert.Equal(3, imported.Files.Count);
        Assert.Equal(png, ResourcePackMake.ReadFileBytes(imported, "assets/minecraft/textures/item/a.png"));
        Assert.Contains(imported.Files, file => file.Path == "pack.mcmeta");
    }

    // ---------------- 原版 jar ----------------

    private string BuildJar()
    {
        byte[] texture = ResourcePackPng.Encode(2, 2,
        [
            255, 0, 0, 255, 0, 255, 0, 255,
            0, 0, 255, 255, 255, 255, 255, 255,
        ]);
        byte[] solid = ResourcePackPng.Encode(1, 1, [120, 120, 120, 255]);
        string jar = Path.Combine(_root, "client.jar");
        using (FileStream stream = File.Create(jar))
        using (ZipArchive archive = new(stream, ZipArchiveMode.Create))
        {
            WriteEntry(archive, "assets/minecraft/textures/item/diamond_sword.png", texture);
            WriteEntry(archive, "assets/minecraft/models/item/diamond_sword.json", "{\"parent\":\"item/handheld\",\"textures\":{\"layer0\":\"minecraft:item/diamond_sword\"}}");
            WriteEntry(archive, "assets/minecraft/textures/item/stick.png", solid);
            WriteEntry(archive, "assets/minecraft/textures/block/stone.png", solid);
            WriteEntry(archive, "assets/minecraft/models/block/stone.json", "{\"parent\":\"block/cube_all\",\"textures\":{\"all\":\"minecraft:block/stone\"}}");
            WriteEntry(archive, "assets/minecraft/models/block/orphan.json", "{\"parent\":\"block/cube_all\",\"textures\":{\"all\":\"minecraft:block/not_there\"}}");
            WriteEntry(archive, "assets/minecraft/lang/zh_cn.json", "{\"item.minecraft.diamond_sword\":\"钻石剑\",\"block.minecraft.stone\":\"石头\"}");
            WriteEntry(archive, "assets/minecraft/lang/en_us.json", "{\"item.minecraft.diamond_sword\":\"Diamond Sword\",\"block.minecraft.stone\":\"Stone\"}");
        }

        return jar;
    }

    private static void WriteEntry(ZipArchive archive, string path, byte[] data)
    {
        ZipArchiveEntry entry = archive.CreateEntry(path, CompressionLevel.NoCompression);
        using Stream stream = entry.Open();
        stream.Write(data, 0, data.Length);
    }

    private static void WriteEntry(ZipArchive archive, string path, string text) =>
        WriteEntry(archive, path, Encoding.UTF8.GetBytes(text));

    [Fact]
    public void Catalog_scans_entries_and_searches_by_id_and_localized_name()
    {
        using VanillaCatalog catalog = VanillaCatalog.Open(BuildJar());
        Assert.Equal(2, catalog.ItemTextureCount);
        Assert.Equal(1, catalog.BlockTextureCount);
        Assert.Equal(1, catalog.ItemModelCount);
        Assert.Equal(2, catalog.BlockModelCount);
        Assert.True(catalog.HasAssets);
        Assert.True(catalog.HasLanguage("zh_cn"));
        Assert.False(catalog.HasLanguage("ru_ru"));
        Assert.Equal(2, catalog.CountFor(VanillaAssetKind.Language));
        Assert.Equal(2, catalog.CountFor(VanillaAssetKind.ItemTexture));
        Assert.Equal(2, catalog.CountFor(VanillaAssetKind.BlockModel));

        VanillaAssetEntry sword = catalog.Entries.Single(entry => entry.Id == "diamond_sword");
        Assert.True(sword.IsItem);
        Assert.Equal("钻石剑", sword.DisplayName);
        Assert.True(sword.HasTexture);
        Assert.True(sword.HasModel);

        VanillaAssetEntry orphan = catalog.Entries.Single(entry => entry.Id == "orphan");
        Assert.False(orphan.IsItem);
        Assert.False(orphan.HasTexture);
        Assert.True(orphan.HasModel);

        Assert.Equal("diamond_sword", catalog.Search("diamond_sword")[0].Id);
        Assert.Equal("diamond_sword", catalog.Search("钻石")[0].Id);
        Assert.Equal("stone", catalog.Search("石头")[0].Id);
        Assert.DoesNotContain(catalog.Search("", includeItems: false, includeBlocks: true), entry => entry.IsItem);
        Assert.DoesNotContain(catalog.Search("", includeItems: true, includeBlocks: false), entry => !entry.IsItem);
        Assert.Single(catalog.Search("", limit: 1));
        Assert.Empty(catalog.Search("no_such_entry"));

        ResourcePackImage image = catalog.ReadImage("assets/minecraft/textures/item/diamond_sword.png");
        Assert.Equal(2, image.Width);
        Assert.Equal(new byte[] { 255, 0, 0, 255 }, image.Rgba[..4]);
    }

    [Fact]
    public void Catalog_extract_entry_copies_model_and_referenced_texture()
    {
        using VanillaCatalog catalog = VanillaCatalog.Open(BuildJar());
        ResourcePackProject project = ResourcePackMake.CreateDraft("提取");
        VanillaAssetEntry sword = catalog.Entries.Single(entry => entry.Id == "diamond_sword");

        VanillaExtractResult result = catalog.ExtractEntry(project, sword, includeTexture: true, includeModel: true);
        Assert.Equal(2, result.Added);
        Assert.Equal(1, result.Textures);
        Assert.Equal(1, result.Models);
        Assert.Equal(0, result.Skipped);
        Assert.NotNull(ResourcePackMake.GetFile(project, "assets/minecraft/textures/item/diamond_sword.png"));
        Assert.NotNull(ResourcePackMake.GetFile(project, "assets/minecraft/models/item/diamond_sword.json"));

        ResourcePackProject texturesOnly = ResourcePackMake.CreateDraft("只要贴图");
        VanillaExtractResult single = catalog.ExtractEntry(texturesOnly, sword, includeTexture: true, includeModel: false);
        Assert.Equal(1, single.Added);
        Assert.Null(ResourcePackMake.GetFile(texturesOnly, "assets/minecraft/models/item/diamond_sword.json"));
    }

    [Fact]
    public void Catalog_extract_by_categories_respects_selection_and_limit()
    {
        using VanillaCatalog catalog = VanillaCatalog.Open(BuildJar());
        ResourcePackProject project = ResourcePackMake.CreateDraft("分类解包");
        List<int> progress = [];
        VanillaExtractResult result = catalog.ExtractByCategories(
            project,
            VanillaAssetKind.Language | VanillaAssetKind.ItemTexture | VanillaAssetKind.BlockModel,
            maxFiles: 100,
            includeReferencedTextures: false,
            progress: new SyncProgress(progress.Add));

        Assert.False(result.Truncated);
        Assert.Equal(2, result.LanguageFiles);
        Assert.Contains(project.Files, file => file.Path == "assets/minecraft/lang/zh_cn.json");
        Assert.Contains(project.Files, file => file.Path == "assets/minecraft/lang/en_us.json");
        Assert.Contains(project.Files, file => file.Path == "assets/minecraft/textures/item/diamond_sword.png");
        Assert.Contains(project.Files, file => file.Path == "assets/minecraft/textures/item/stick.png");
        Assert.Contains(project.Files, file => file.Path == "assets/minecraft/models/block/stone.json");
        Assert.Contains(project.Files, file => file.Path == "assets/minecraft/models/block/orphan.json");
        Assert.DoesNotContain(project.Files, file => file.Path == "assets/minecraft/textures/block/stone.png");
        Assert.DoesNotContain(project.Files, file => file.Path == "assets/minecraft/models/item/diamond_sword.json");
        Assert.NotEmpty(progress);

        ResourcePackProject referenced = ResourcePackMake.CreateDraft("补齐引用");
        catalog.ExtractByCategories(referenced, VanillaAssetKind.BlockModel, maxFiles: 100, includeReferencedTextures: true);
        Assert.Contains(referenced.Files, file => file.Path == "assets/minecraft/textures/block/stone.png");

        ResourcePackProject limited = ResourcePackMake.CreateDraft("上限");
        VanillaExtractResult truncated = catalog.ExtractByCategories(limited, VanillaAssetKind.ItemTexture, maxFiles: 1);
        Assert.True(truncated.Truncated);
        Assert.Equal(1, truncated.Added);
        Assert.Single(limited.Files);
    }

    [Fact]
    public void Find_version_jars_follows_inherits_from()
    {
        string game = Path.Combine(_root, "game");
        string parentDir = Path.Combine(game, "versions", "1.20");
        string childDir = Path.Combine(game, "versions", "my-modpack");
        Directory.CreateDirectory(parentDir);
        Directory.CreateDirectory(childDir);
        string parentJar = Path.Combine(parentDir, "1.20.jar");
        File.WriteAllBytes(parentJar, [1, 2, 3]);
        File.WriteAllText(Path.Combine(parentDir, "1.20.json"), "{\"id\":\"1.20\"}");
        File.WriteAllText(Path.Combine(childDir, "my-modpack.json"), "{\"id\":\"my-modpack\",\"inheritsFrom\":\"1.20\"}");

        IReadOnlyList<VanillaVersionJar> jars = VanillaCatalog.FindVersionJars(game);
        Assert.Equal(2, jars.Count);
        VanillaVersionJar child = jars.Single(jar => jar.Id == "my-modpack");
        Assert.Equal(parentJar, child.JarPath);
        Assert.Equal("1.20", child.InheritedFrom);
        Assert.Equal(3, child.Size);
        Assert.Empty(VanillaCatalog.FindVersionJars(Path.Combine(_root, "missing")));
        Assert.Empty(VanillaCatalog.FindVersionJars(null));
    }

    [Fact]
    public void Catalog_open_rejects_missing_or_invalid_jar()
    {
        Assert.Throws<InvalidOperationException>(() => VanillaCatalog.Open(Path.Combine(_root, "nope.jar")));
        string junk = Path.Combine(_root, "junk.jar");
        File.WriteAllText(junk, "not a zip");
        Assert.Throws<InvalidOperationException>(() => VanillaCatalog.Open(junk));
    }

    private sealed class SyncProgress(Action<int> onReport) : IProgress<int>
    {
        public void Report(int value) => onReport(value);
    }
}
