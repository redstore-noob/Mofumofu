using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using Mofumofu.Launcher.Services;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 整合包导出 ↔ Rust 安装器的格式契约。安装侧是 Installer/src-shell/src/solo.rs，
/// 它对清单 fail-closed（必填字段缺失、标识符含非法字符、缺少主启动器一律拒绝安装），
/// 所以 C# 侧写出的字段名与 zip 布局必须钉住。格式说明见 docs/SOLO_FORMAT.md。
/// </summary>
public sealed class SoloPackageContractTests
{
    /// <summary>solo.rs SoloManifest::parse 里 required_text 的字段，缺一个就装不上。</summary>
    private static readonly string[] RequiredFields = { "packId", "packName", "packVersion", "mcVersion", "versionId" };

    [Fact]
    public void Manifest_carries_every_field_the_installer_requires()
    {
        Dictionary<string, object?> manifest = SoloPackageBuilder.CreateManifest(
            "demo-pack", "示例整合包", "1.0.0", "tester", "描述", "1.21.1", "Fabric", "demo-1.21.1",
            silent: false, hasJava: true);

        foreach (string field in RequiredFields)
        {
            Assert.True(manifest.TryGetValue(field, out object? value), $"缺少安装器必填字段 {field}");
            Assert.False(string.IsNullOrWhiteSpace(value as string), $"{field} 不能为空");
        }

        Assert.Equal(2, manifest["format"]);
        Assert.Equal("icon.png", manifest["iconPath"]);
        Assert.Equal(true, manifest["hasJava"]);
        Assert.Equal(false, manifest["silent"]);
        // 安装器按 camelCase 主名查找；这些键一旦改名，包会被静默判成缺字段
        Assert.Equal("demo-1.21.1", manifest["versionId"]);
    }

    [Fact]
    public void Manifest_identifiers_stay_inside_installer_validation_rules()
    {
        // solo.rs validate_identifier：拒绝 / \ 控制字符与 .. 片段，长度上限 256
        Dictionary<string, object?> manifest = SoloPackageBuilder.CreateManifest(
            "demo-pack", "示例整合包", "1.0.0", "tester", "描述", "1.21.1", "Fabric", "demo-1.21.1",
            silent: false, hasJava: false);

        foreach (string field in new[] { "packId", "packName", "packVersion", "mcVersion", "versionId", "loaderName" })
        {
            string value = Assert.IsType<string>(manifest[field]);
            Assert.DoesNotContain("/", value);
            Assert.DoesNotContain("\\", value);
            Assert.DoesNotContain("..", value);
            Assert.True(value.Length <= 256, $"{field} 超过安装器长度上限");
        }
    }

    [Fact]
    public void Manifest_carries_the_switches_the_installer_consumes()
    {
        // silent → 安装器无窗口安装并带 --solo-autostart 拉起启动器；
        // simpleMode → 安装器收起可改项；updateLink → 安装完成页的浏览器入口
        Dictionary<string, object?> manifest = SoloPackageBuilder.CreateManifest(
            "demo-pack", "示例整合包", "1.0.0", "tester", "描述", "1.21.1", "Fabric", "demo-1.21.1",
            silent: true, hasJava: false, simpleMode: true, updateLink: "  https://example.com/pack  ");

        Assert.Equal(true, manifest["silent"]);
        Assert.Equal(true, manifest["simpleMode"]);
        Assert.Equal("https://example.com/pack", manifest["updateLink"]);
    }

    [Fact]
    public void Manifest_switches_default_to_off()
    {
        Dictionary<string, object?> manifest = SoloPackageBuilder.CreateManifest(
            "demo-pack", "示例整合包", "1.0.0", "tester", "描述", "1.21.1", "Fabric", "demo-1.21.1",
            silent: false, hasJava: false);

        Assert.Equal(false, manifest["simpleMode"]);
        Assert.Equal(string.Empty, manifest["updateLink"]);
    }

    [Theory]
    [InlineData("""{"Silent":true}""", true)]
    [InlineData("""{"Silent":false}""", false)]
    [InlineData("""{"Silent":"true"}""", false)]
    [InlineData("""{"Silent":1}""", false)]
    [InlineData("""{}""", false)]
    public void Launcher_only_accepts_a_real_boolean_silent_flag(string json, bool expected)
    {
        // 安装器写进 solo.json 的是 PascalCase 布尔；字符串或数字都不该触发自动进游戏
        using JsonDocument document = JsonDocument.Parse(json);
        Assert.Equal(expected, SoloInstallation.ReadSilentFlag(document.RootElement));
    }

    [Fact]
    public void Package_layout_matches_what_the_installer_extracts()
    {
        // 载荷放在测试输出目录里：系统临时目录在部分沙箱里不可写（与 AgentWorkspaceToolsTests 同一约定）
        string root = Path.Combine(AppContext.BaseDirectory, "solo-contract-tests", Guid.NewGuid().ToString("N"));
        try
        {
            string appDirectory = Path.Combine(root, "app");
            string gameDirectory = Path.Combine(root, "game");
            string versionDirectory = Path.Combine(gameDirectory, "versions", "demo-1.21.1");
            Directory.CreateDirectory(appDirectory);
            Directory.CreateDirectory(versionDirectory);
            File.WriteAllText(Path.Combine(versionDirectory, "demo-1.21.1.json"), """{"id":"demo-1.21.1"}""");
            string launcher = Path.Combine(appDirectory, "Mofumofu.Launcher.exe");
            File.WriteAllBytes(launcher, new byte[] { 0x4D, 0x5A });
            string output = Path.Combine(root, "pack.zip");

            string manifestJson = JsonSerializer.Serialize(SoloPackageBuilder.CreateManifest(
                "demo-pack", "示例整合包", "1.0.0", "tester", "描述", "1.21.1", "Fabric", "demo-1.21.1",
                silent: false, hasJava: false));

            (int files, long size) = SoloPackageBuilder.Build(output, launcher, gameDirectory, "demo-1.21.1",
                manifestJson, new byte[] { 0x89, 0x50 }, javaHome: null);

            Assert.True(files > 0 && size > 0);
            using ZipArchive archive = ZipFile.OpenRead(output);
            // solo.rs 的落地规则：files/ → 安装目录，minecraft/ → .minecraft/，jre/ → .minecraft/runtime/jre/
            Assert.NotNull(archive.GetEntry("manifest.json"));
            Assert.NotNull(archive.GetEntry("icon.png"));
            Assert.NotNull(archive.GetEntry("files/Mofumofu.Launcher.exe"));
            Assert.NotNull(archive.GetEntry("minecraft/versions/demo-1.21.1/demo-1.21.1.json"));

            using JsonDocument document = JsonDocument.Parse(archive.GetEntry("manifest.json")!.Open());
            foreach (string field in RequiredFields)
                Assert.True(document.RootElement.TryGetProperty(field, out JsonElement value)
                    && value.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(value.GetString()), $"包内清单缺少 {field}");
            Assert.Equal(2, document.RootElement.GetProperty("format").GetInt32());
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
