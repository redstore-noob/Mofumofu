using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using MofuCore.Tools;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// Round3 回归：资源包工作台的编码与路径边界——
/// 带 UTF-8 BOM 的 pack.mcmeta / 模型 JSON 必须能正常读取与合并；
/// 亚字节灰度 PNG 的 tRNS 透明色必须生效；导出时必须拒绝包内路径穿越。
/// </summary>
public sealed class Round3ToolsResourcePackTests : IDisposable
{
    private readonly string _root;

    public Round3ToolsResourcePackTests()
    {
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "round3-resourcepack-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private string WriteZip(string fileName, params (string Name, byte[] Content)[] entries)
    {
        string path = Path.Combine(_root, fileName);
        using (FileStream stream = File.Create(path))
        using (ZipArchive archive = new(stream, ZipArchiveMode.Create))
        {
            foreach ((string name, byte[] content) in entries)
            {
                ZipArchiveEntry entry = archive.CreateEntry(name);
                using Stream entryStream = entry.Open();
                entryStream.Write(content, 0, content.Length);
            }
        }

        return path;
    }

    private static byte[] Utf8WithBom(string text)
    {
        byte[] body = Encoding.UTF8.GetBytes(text);
        byte[] result = new byte[body.Length + 3];
        result[0] = 0xEF;
        result[1] = 0xBB;
        result[2] = 0xBF;
        body.CopyTo(result, 3);
        return result;
    }

    [Fact]
    public async Task Imported_pack_meta_with_utf8_bom_is_readable_and_keeps_custom_fields_on_write()
    {
        const string metaJson = "{\"pack\":{\"pack_format\":34,\"description\":\"BOM pack\",\"overlays\":{\"entries\":[{\"formats\":[1],\"directory\":\"ov\"}]}}}";
        string zip = WriteZip(
            "bom-pack.zip",
            ("pack.mcmeta", Utf8WithBom(metaJson)),
            ("assets/example/readme.txt", Encoding.UTF8.GetBytes("hello")));

        ResourcePackProject project = await ResourcePackMake.ImportAsync(zip);

        Assert.True(ResourcePackMake.TryReadPackMeta(project, out int format, out string description, out int? minimum));
        Assert.Equal(34, format);
        Assert.Equal("BOM pack", description);
        Assert.Null(minimum);

        ResourcePackMake.WritePackMeta(project, 46, string.Empty);
        ResourcePackFile meta = ResourcePackMake.GetFile(project, ResourcePackMake.PackMetaName)!;
        Assert.Contains("overlays", meta.Text);
        Assert.Contains("\"pack_format\": 46", meta.Text);
        Assert.Contains("assets/example/readme.txt", string.Join(",", project.Files.Select(file => file.Path)));
    }

    [Fact]
    public void AddModelJson_accepts_text_with_leading_utf8_bom()
    {
        ResourcePackProject project = ResourcePackMake.CreateDraft();
        string json = "\uFEFF{\"parent\":\"item/generated\"}";

        ResourcePackFile file = ResourcePackMake.AddModelJson(project, "assets/mine/models/item/bom.json", json);

        Assert.Equal(json, file.Text);
        Assert.Equal("text", file.Kind);
    }

    [Fact]
    public async Task Export_rejects_archive_path_traversal_in_project_files()
    {
        ResourcePackProject project = ResourcePackMake.CreateDraft();
        project.Files.Add(new ResourcePackFile { Path = "../outside.txt", Kind = "text", Text = "oops" });
        string target = Path.Combine(_root, "evil.zip");

        await Assert.ThrowsAsync<InvalidOperationException>(() => ResourcePackMake.ExportAsync(project, target));
        Assert.False(File.Exists(target));
        Assert.Empty(Directory.GetFiles(_root, "evil.zip*"));
    }

    private static byte[] FourBitGrayPngWithTransparentSample2()
    {
        using MemoryStream png = new();
        png.Write(ResourcePackMake.PngMagic);
        byte[] header = new byte[13];
        ResourcePackMake.WriteBigEndian(header, 0, 2); // width
        ResourcePackMake.WriteBigEndian(header, 4, 1); // height
        header[8] = 4; // bit depth
        header[9] = 0; // grayscale
        ResourcePackMake.WriteChunk(png, "IHDR", header);
        ResourcePackMake.WriteChunk(png, "tRNS", [0, 2]); // 灰度值 2 为透明色

        byte[] raw = [0, 0x2F]; // filter=None；像素样本 2、15
        using MemoryStream compressed = new();
        using (ZLibStream zlib = new(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(raw, 0, raw.Length);
        }

        ResourcePackMake.WriteChunk(png, "IDAT", compressed.ToArray());
        ResourcePackMake.WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    [Fact]
    public void Decode_applies_transparency_to_sub_byte_grayscale_png()
    {
        ResourcePackImage image = ResourcePackPng.Decode(FourBitGrayPngWithTransparentSample2());

        Assert.Equal(2, image.Width);
        Assert.Equal(1, image.Height);
        Assert.Equal(new byte[] { 34, 34, 34, 0, 255, 255, 255, 255 }, image.Rgba);
    }
}
