using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using MofuCore.Tools;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 实例静态体检：用真实 jar 覆盖 Fabric / Quilt / Forge / NeoForge 元数据解析、依赖缺失与版本区间、
/// 加载器匹配、重复 ID、不兼容声明、MC 版本链与损坏输入的降级处理。
/// </summary>
public sealed class InstanceHealthInspectorTests : IDisposable
{
    private readonly string _root;

    public InstanceHealthInspectorTests()
    {
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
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

    [Fact]
    public void Clean_fabric_instance_passes_with_no_findings()
    {
        string mods = NewMods("clean");
        AddFabric(mods, "alpha.jar", "alpha", "1.0.0",
            "{\"minecraft\":\">=1.20.1\",\"fabricloader\":\">=0.15.0\",\"beta\":\">=1.0.0\"}");
        AddFabric(mods, "beta.jar", "beta", "1.2.0", "{\"minecraft\":\">=1.20.1\"}");

        InstanceHealthReport report = InstanceHealthInspector.Inspect(Request(mods));

        Assert.Empty(report.Findings);
        Assert.True(report.Passed);
        Assert.Equal(2, report.ModFileCount);
        Assert.Equal(2, report.RecognizedModCount);
        Assert.Equal(0, report.ErrorCount);
    }

    [Fact]
    public void Missing_dependency_is_an_error_with_args_and_fixed_version_range()
    {
        string mods = NewMods("missing");
        AddFabric(mods, "alpha.jar", "alpha", "1.0.0",
            "{\"libx\":\">=1.0.0 <2.0.0\"}");

        InstanceHealthReport report = InstanceHealthInspector.Inspect(Request(mods));

        InstanceHealthFinding finding = Assert.Single(report.Findings);
        Assert.Equal("missing-dependency", finding.Code);
        Assert.Equal(InstanceHealthSeverity.Error, finding.Severity);
        Assert.Equal("libx", finding.Args[0]);
        Assert.Equal("1", finding.Args[1]);
        Assert.Equal(">=1.0.0 <2.0.0", finding.Args[3]);
        Assert.Contains("alpha.jar", finding.Files);
        Assert.Contains("libx", finding.Detail);
        Assert.Equal(1, report.ErrorCount);
        Assert.False(report.Passed);
    }

    [Fact]
    public void Installed_dependency_outside_the_required_range_is_reported()
    {
        string mods = NewMods("version");
        AddFabric(mods, "alpha.jar", "alpha", "1.0.0", "{\"libx\":\">=2.0.0\"}");
        AddFabric(mods, "libx.jar", "libx", "1.5.0");

        InstanceHealthReport report = InstanceHealthInspector.Inspect(Request(mods));

        InstanceHealthFinding finding = Assert.Single(report.Findings);
        Assert.Equal("dependency-version", finding.Code);
        Assert.Equal("alpha mod", finding.Args[0]);
        Assert.Equal("libx", finding.Args[1]);
        Assert.Equal(">=2.0.0", finding.Args[2]);
        Assert.Equal("1.5.0", finding.Args[3]);
        Assert.Contains("alpha.jar", finding.Files);
        Assert.Contains("libx.jar", finding.Files);
        Assert.Equal(1, report.ErrorCount);
    }

    [Fact]
    public void Fabric_version_ranges_allow_alternatives()
    {
        string mods = NewMods("alternatives");
        AddFabric(mods, "alpha.jar", "alpha", "1.0.0",
            "{\"libx\":[\">=2.0.0\",\"~1.4.0\"]}");
        AddFabric(mods, "libx.jar", "libx", "1.4.2");

        InstanceHealthReport report = InstanceHealthInspector.Inspect(Request(mods));

        Assert.Empty(report.Findings);
        Assert.True(report.Passed);
    }

    [Fact]
    public void Minecraft_version_mismatch_is_an_error()
    {
        string mods = NewMods("mcversion");
        AddFabric(mods, "alpha.jar", "alpha", "1.0.0", "{\"minecraft\":\">=1.21\"}");

        InstanceHealthReport report = InstanceHealthInspector.Inspect(Request(mods, mc: "1.20.1"));

        InstanceHealthFinding finding = Assert.Single(report.Findings);
        Assert.Equal("minecraft-version", finding.Code);
        Assert.Equal(InstanceHealthSeverity.Error, finding.Severity);
        Assert.Equal("1.20.1", finding.Args[2]);
        Assert.Contains("1.20.1", finding.Detail);
    }

    [Fact]
    public void Fabric_jar_in_a_forge_instance_is_a_loader_mismatch()
    {
        string mods = NewMods("mismatch");
        AddFabric(mods, "alpha.jar", "alpha", "1.0.0");

        InstanceHealthReport report = InstanceHealthInspector.Inspect(Request(mods, loader: "Forge"));

        InstanceHealthFinding finding = Assert.Single(report.Findings);
        Assert.Equal("loader-mismatch", finding.Code);
        Assert.Equal(InstanceHealthSeverity.Error, finding.Severity);
        Assert.Equal("alpha.jar", finding.Args[0]);
        Assert.Equal("Fabric", finding.Args[1]);
        Assert.Equal("Forge", finding.Args[2]);
        Assert.Equal(1, report.RecognizedModCount);
    }

    [Fact]
    public void Duplicate_mod_ids_across_jar_files_are_reported_once()
    {
        string mods = NewMods("duplicate");
        AddFabric(mods, "dupe-old.jar", "dupe", "1.0.0");
        AddFabric(mods, "dupe-new.jar", "dupe", "1.0.0");

        InstanceHealthReport report = InstanceHealthInspector.Inspect(Request(mods));

        InstanceHealthFinding finding = Assert.Single(report.Findings);
        Assert.Equal("duplicate-mod-id", finding.Code);
        Assert.Equal(InstanceHealthSeverity.Error, finding.Severity);
        Assert.Equal("dupe", finding.Args[0]);
        Assert.Equal("2", finding.Args[1]);
        Assert.Equal(new[] { "dupe-new.jar", "dupe-old.jar" }, finding.Files);
        Assert.Equal(2, report.RecognizedModCount);
    }

    [Fact]
    public void Declared_incompatibility_is_reported_as_one_warning()
    {
        string mods = NewMods("incompatible");
        AddFabric(mods, "alpha.jar", "alpha", "1.0.0", breaksJson: "{\"beta\":\"*\"}");
        AddFabric(mods, "beta.jar", "beta", "1.0.0", breaksJson: "{\"alpha\":\"*\"}");

        InstanceHealthReport report = InstanceHealthInspector.Inspect(Request(mods));

        InstanceHealthFinding finding = Assert.Single(report.Findings);
        Assert.Equal("incompatible", finding.Code);
        Assert.Equal(InstanceHealthSeverity.Warning, finding.Severity);
        Assert.Equal(0, report.ErrorCount);
        Assert.Equal(1, report.WarningCount);
        Assert.False(report.Passed);
        Assert.Contains("alpha mod", finding.Args);
        Assert.Contains("beta mod", finding.Args);
        Assert.Equal(2, finding.Files.Count);
    }

    [Fact]
    public void Vanilla_instance_without_jars_passes_but_one_with_jars_warns()
    {
        string empty = NewMods("vanilla-empty");
        InstanceHealthReport clean = InstanceHealthInspector.Inspect(Request(empty, loader: "Vanilla"));
        Assert.Empty(clean.Findings);
        Assert.True(clean.Passed);
        Assert.Equal(0, clean.ModFileCount);

        string mods = NewMods("vanilla-jars");
        AddFabric(mods, "alpha.jar", "alpha", "1.0.0");
        InstanceHealthReport report = InstanceHealthInspector.Inspect(Request(mods, loader: "Vanilla"));

        InstanceHealthFinding finding = Assert.Single(report.Findings);
        Assert.Equal("mods-without-loader", finding.Code);
        Assert.Equal(InstanceHealthSeverity.Warning, finding.Severity);
        Assert.Equal("1", finding.Args[0]);
        Assert.Equal(0, report.RecognizedModCount);
        Assert.Equal(1, report.ModFileCount);
    }

    [Fact]
    public void Jars_without_metadata_are_info_only_and_do_not_fail_the_report()
    {
        string mods = NewMods("unknown");
        CreateJar(mods, "readme.jar", new Dictionary<string, string> { ["readme.txt"] = "hello" });

        InstanceHealthReport report = InstanceHealthInspector.Inspect(Request(mods));

        InstanceHealthFinding finding = Assert.Single(report.Findings);
        Assert.Equal("unknown-mod", finding.Code);
        Assert.Equal(InstanceHealthSeverity.Info, finding.Severity);
        Assert.Equal("readme.jar", finding.Args[0]);
        Assert.True(report.Passed);
        Assert.Equal(1, report.InfoCount);
    }

    [Fact]
    public void Unreadable_jar_is_a_warning_without_throwing()
    {
        string mods = NewMods("unreadable");
        File.WriteAllText(Path.Combine(mods, "broken.jar"), "this is not a zip file");

        InstanceHealthReport report = InstanceHealthInspector.Inspect(Request(mods));

        InstanceHealthFinding finding = Assert.Single(report.Findings);
        Assert.Equal("unreadable-jar", finding.Code);
        Assert.Equal(InstanceHealthSeverity.Warning, finding.Severity);
        Assert.Equal("broken.jar", finding.Args[0]);
        Assert.Contains("broken.jar", finding.Files);
        Assert.False(report.Passed);
    }

    [Fact]
    public void Invalid_metadata_is_reported_as_metadata_invalid()
    {
        string mods = NewMods("invalidmeta");
        CreateJar(mods, "brokenmeta.jar", new Dictionary<string, string>
        {
            ["fabric.mod.json"] = "{ not valid json",
        });

        InstanceHealthReport report = InstanceHealthInspector.Inspect(Request(mods));

        InstanceHealthFinding finding = Assert.Single(report.Findings);
        Assert.Equal("metadata-invalid", finding.Code);
        Assert.Equal(InstanceHealthSeverity.Warning, finding.Severity);
        Assert.Equal("brokenmeta.jar", finding.Args[0]);
        Assert.Equal("fabric.mod.json", finding.Args[1]);
    }

    [Fact]
    public void Nested_jar_metadata_satisfies_a_dependency()
    {
        string mods = NewMods("nested");
        byte[] nested = BuildJar(new Dictionary<string, string>
        {
            ["fabric.mod.json"] = FabricJson("fabric-api", "0.92.0"),
        });
        string outer = FabricJson("outer", "1.0.0", "{\"fabric-api\":\">=0.90.0\"}");
        CreateJar(mods, "outer.jar", new Dictionary<string, string> { ["fabric.mod.json"] = outer },
            new Dictionary<string, byte[]> { ["META-INF/jars/fabric-api.jar"] = nested });

        InstanceHealthReport report = InstanceHealthInspector.Inspect(Request(mods));

        Assert.Empty(report.Findings);
        Assert.True(report.Passed);
        Assert.Equal(1, report.ModFileCount);
        Assert.Equal(1, report.RecognizedModCount);
    }

    [Fact]
    public void Quilt_loader_accepts_quilt_and_fabric_metadata()
    {
        string mods = NewMods("quilt");
        string quilt = "{\"quilt_loader\":{\"id\":\"qmod\",\"name\":\"Q Mod\",\"version\":\"1.0.0\"," +
            "\"depends\":[{\"id\":\"minecraft\",\"versions\":[\">=1.20.1 <1.21\"]},{\"id\":\"quilt_loader\",\"versions\":[\"*\"]}]}}";
        CreateJar(mods, "qmod.jar", new Dictionary<string, string> { ["quilt.mod.json"] = quilt });
        AddFabric(mods, "fmod.jar", "fmod", "1.0.0");

        InstanceHealthReport report = InstanceHealthInspector.Inspect(Request(mods, loader: "quilt"));

        Assert.Empty(report.Findings);
        Assert.Equal(2, report.RecognizedModCount);
    }

    [Fact]
    public void Neoforge_accepts_forge_toml_and_skips_optional_and_server_dependencies()
    {
        string mods = NewMods("neoforge-toml");
        string toml = string.Join("\n", new[]
        {
            "modLoader=\"javafml\"",
            "loaderVersion=\"[1,)\"",
            "license=\"MIT\"",
            "",
            "[[mods]]",
            "modId=\"alpha\"",
            "displayName=\"Alpha Mod\"",
            "version=\"1.0.0\"",
            "",
            "[[dependencies.alpha]]",
            "modId=\"missingrequired\"",
            "mandatory=true",
            "versionRange=\"[1.0,2.0)\"",
            "ordering=\"NONE\"",
            "side=\"BOTH\"",
            "type=\"required\"",
            "",
            "[[dependencies.alpha]]",
            "modId=\"missingoptional\"",
            "mandatory=false",
            "versionRange=\"*\"",
            "side=\"BOTH\"",
            "type=\"optional\"",
            "",
            "[[dependencies.alpha]]",
            "modId=\"serveronly\"",
            "mandatory=true",
            "versionRange=\"*\"",
            "side=\"SERVER\"",
            "type=\"required\"",
            "",
            "[[dependencies.alpha]]",
            "modId=\"minecraft\"",
            "mandatory=true",
            "versionRange=\"[1.20.1,1.21)\"",
            "side=\"BOTH\"",
            "type=\"required\"",
        });
        CreateJar(mods, "alpha.jar", new Dictionary<string, string> { ["META-INF/mods.toml"] = toml });

        InstanceHealthReport report = InstanceHealthInspector.Inspect(Request(mods, loader: "neoforge", mc: "1.20.1"));

        InstanceHealthFinding finding = Assert.Single(report.Findings);
        Assert.Equal("missing-dependency", finding.Code);
        Assert.Equal("missingrequired", finding.Args[0]);
    }

    [Fact]
    public void Neoforge_native_toml_reports_incompatible_dependency()
    {
        string mods = NewMods("neoforge-native");
        string alpha = string.Join("\n", new[]
        {
            "[[mods]]",
            "modId=\"alpha\"",
            "displayName=\"Alpha Mod\"",
            "version=\"1.0.0\"",
        });
        string beta = string.Join("\n", new[]
        {
            "[[mods]]",
            "modId=\"beta\"",
            "displayName=\"Beta Mod\"",
            "version=\"1.0.0\"",
            "",
            "[[dependencies.beta]]",
            "modId=\"alpha\"",
            "mandatory=true",
            "versionRange=\"*\"",
            "side=\"BOTH\"",
            "type=\"incompatible\"",
        });
        CreateJar(mods, "alpha.jar", new Dictionary<string, string> { ["META-INF/mods.toml"] = alpha });
        CreateJar(mods, "beta.jar", new Dictionary<string, string> { ["META-INF/neoforge.mods.toml"] = beta });

        InstanceHealthReport report = InstanceHealthInspector.Inspect(Request(mods, loader: "NeoForge"));

        InstanceHealthFinding finding = Assert.Single(report.Findings);
        Assert.Equal("incompatible", finding.Code);
        Assert.Equal(InstanceHealthSeverity.Warning, finding.Severity);
        Assert.Equal("Alpha Mod", finding.Args[1]);
    }

    [Theory]
    [InlineData(">=1.20.1", "1.20.1", "match")]
    [InlineData(">=1.20.1", "1.20", "mismatch")]
    [InlineData("^1.20.1", "1.20.9", "match")]
    [InlineData("^1.20.1", "1.21.0", "match")]
    [InlineData("^1.20.1", "1.20.0", "mismatch")]
    [InlineData("^1.20.1", "2.0.0", "mismatch")]
    [InlineData("^0.2.3", "0.2.9", "match")]
    [InlineData("^0.2.3", "0.3.0", "mismatch")]
    [InlineData("^0", "0.5.0", "match")]
    [InlineData("^0", "1.0.0", "mismatch")]
    [InlineData("^0.0.3", "0.0.3", "match")]
    [InlineData("^0.0.3", "0.0.4", "mismatch")]
    [InlineData("~1.4.0", "1.4.2", "match")]
    [InlineData("~1.4.0", "1.5.0", "mismatch")]
    [InlineData("1.20.x", "1.20.4", "match")]
    [InlineData("1.20.x", "1.21.0", "mismatch")]
    [InlineData("1.20.*", "1.20.1", "match")]
    [InlineData(">=1.20 <1.21 || >=1.21.2", "1.21.1", "mismatch")]
    [InlineData(">=1.20 <1.21 || >=1.21.2", "1.21.3", "match")]
    [InlineData("[1.20.1,1.21)", "1.20.1", "match")]
    [InlineData("[1.20.1,1.21)", "1.21", "mismatch")]
    [InlineData("(1.20.1,1.21]", "1.20.1", "mismatch")]
    [InlineData("(1.20.1,1.21]", "1.21", "match")]
    [InlineData("[1.20.1]", "1.20.1", "match")]
    [InlineData("[1.20.1]", "1.20.2", "mismatch")]
    [InlineData("[1.20.1,)", "1.21.1", "match")]
    [InlineData("(,1.20.1]", "1.20.1", "match")]
    [InlineData(">=1.0.0", "1.0.0-beta.1", "mismatch")]
    [InlineData("1.0.0-beta.1", "1.0.0-beta.1", "match")]
    [InlineData(">=1.2.0", "v1.2.3", "match")]
    [InlineData("*", "${file.jarVersion}", "match")]
    [InlineData(">=1.0.0", "mc1.20.1-1.0.0", "unknown")]
    [InlineData(">=1.0.0", "1.20.1-1.20.4", "unknown")]
    [InlineData(">=1.0.0", "${file.jarVersion}", "unknown")]
    [InlineData(">=${file.jarVersion}", "1.0.0", "unknown")]
    [InlineData("[${file.jarVersion},2.0.0)", "1.5.0", "unknown")]
    public void Version_predicates_handle_semver_wildcards_maven_ranges_and_unknown_versions(
        string range, string version, string expected)
    {
        bool resolvable = ModVersionRange.TryMatch(range, version, out bool matched);

        if (expected == "unknown")
        {
            Assert.False(resolvable, range + " vs " + version + " must be treated as unknowable");
            return;
        }

        Assert.True(resolvable, range + " vs " + version + " must be resolvable");
        Assert.Equal(expected == "match", matched);
    }

    [Fact]
    public void Manifest_file_jar_version_placeholder_is_resolved_before_version_checks()
    {
        string mods = NewMods("jar-version");
        CreateJar(mods, "libx.jar", new Dictionary<string, string>
        {
            ["fabric.mod.json"] = FabricJson("libx", "${file.jarVersion}"),
            ["META-INF/MANIFEST.MF"] = "Manifest-Version: 1.0\nImplementation-Version: 2.0.\n 0\n",
        });
        AddFabric(mods, "alpha.jar", "alpha", "1.0.0", "{\"libx\":\">=1.5.0 <3.0.0\"}");
        AddFabric(mods, "beta.jar", "beta", "2.0.0", "{\"libx\":\">=3.0.0\"}");

        InstanceHealthReport report = InstanceHealthInspector.Inspect(Request(mods));

        InstanceHealthFinding finding = Assert.Single(report.Findings);
        Assert.Equal("dependency-version", finding.Code);
        Assert.Equal("libx", finding.Args[1]);
        Assert.Equal(">=3.0.0", finding.Args[2]);
        Assert.Equal("2.0.0", finding.Args[3]);
    }

    [Fact]
    public void Manifest_placeholder_also_resolves_inside_a_dependency_range()
    {
        string mods = NewMods("jar-version-range");
        CreateJar(mods, "alpha.jar", new Dictionary<string, string>
        {
            ["fabric.mod.json"] = FabricJson("alpha", "1.0.0", "{\"libx\":\">=${file.jarVersion}\"}"),
            ["META-INF/MANIFEST.MF"] = "Manifest-Version: 1.0\nImplementation-Version: 3.0.0\n",
        });
        AddFabric(mods, "libx.jar", "libx", "2.0.0");

        InstanceHealthReport report = InstanceHealthInspector.Inspect(Request(mods));

        InstanceHealthFinding finding = Assert.Single(report.Findings);
        Assert.Equal("dependency-version", finding.Code);
        Assert.Equal(">=3.0.0", finding.Args[2]);
        Assert.Equal("2.0.0", finding.Args[3]);
    }

    [Fact]
    public void Unresolvable_versions_do_not_produce_dependency_version_false_positives()
    {
        (string Name, string Version, string Range)[] cases =
        [
            ("hyphen-range", "1.20.1-1.20.4", ">=1.0.0"),
            ("hyphen-tag", "mc1.20.1-1.0.0", ">=1.0.0"),
            ("placeholder", "${file.jarVersion}", ">=1.0.0"),
            ("named", "latest", ">=1.0.0"),
        ];

        foreach ((string name, string version, string range) in cases)
        {
            string mods = NewMods("unresolvable-" + name);
            AddFabric(mods, "libx.jar", "libx", version);
            AddFabric(mods, "alpha.jar", "alpha", "1.0.0", "{\"libx\":\"" + range + "\"}");

            InstanceHealthReport report = InstanceHealthInspector.Inspect(Request(mods));

            Assert.DoesNotContain(report.Findings, f => f.Code == "dependency-version");
        }
    }

    [Fact]
    public void ResolveMinecraftVersion_reads_client_version_and_inherits_chain()
    {
        string mc = Path.Combine(_root, "mc");
        WriteVersionJson(mc, "base", "{\"id\":\"base\",\"clientVersion\":\"1.20.1\"}");
        WriteVersionJson(mc, "child", "{\"id\":\"child\",\"inheritsFrom\":\"base\"}");
        WriteVersionJson(mc, "direct", "{\"id\":\"direct\",\"clientVersion\":\"1.21.4\"}");
        WriteVersionJson(mc, "a", "{\"id\":\"a\",\"inheritsFrom\":\"b\"}");
        WriteVersionJson(mc, "b", "{\"id\":\"b\",\"inheritsFrom\":\"a\"}");

        Assert.Equal("1.20.1", InstanceHealthInspector.ResolveMinecraftVersion(mc, "child"));
        Assert.Equal("1.21.4", InstanceHealthInspector.ResolveMinecraftVersion(mc, "direct"));
        Assert.Equal("", InstanceHealthInspector.ResolveMinecraftVersion(mc, "missing"));
        Assert.Equal("", InstanceHealthInspector.ResolveMinecraftVersion(mc, "a"));
        Assert.Equal("", InstanceHealthInspector.ResolveMinecraftVersion(mc, ""));
    }

    [Fact]
    public void Inspect_does_not_throw_for_missing_mods_directory()
    {
        string mods = Path.Combine(_root, "never-created", "mods");
        InstanceHealthReport report = InstanceHealthInspector.Inspect(Request(mods));

        Assert.Empty(report.Findings);
        Assert.True(report.Passed);
        Assert.Equal(0, report.ModFileCount);
    }

    private static InstanceHealthRequest Request(string modsDirectory, string loader = "fabric", string mc = "1.20.1") =>
        new()
        {
            InstanceId = "test",
            InstanceDirectory = Path.GetDirectoryName(modsDirectory) ?? modsDirectory,
            ModsDirectory = modsDirectory,
            Loader = loader,
            MinecraftVersion = mc,
        };

    private string NewMods(string name)
    {
        string dir = Path.Combine(_root, name, "mods");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private void AddFabric(string mods, string fileName, string id, string version = "1.0.0",
        string dependsJson = "{}", string? breaksJson = null)
    {
        CreateJar(mods, fileName, new Dictionary<string, string>
        {
            ["fabric.mod.json"] = FabricJson(id, version, dependsJson, breaksJson),
        });
    }

    private static string FabricJson(string id, string version = "1.0.0", string dependsJson = "{}", string? breaksJson = null)
    {
        var builder = new StringBuilder();
        builder.Append("{\"schemaVersion\":1,\"id\":\"").Append(id).Append("\",\"name\":\"").Append(id)
            .Append(" mod\",\"version\":\"").Append(version).Append("\",\"depends\":").Append(dependsJson);
        if (breaksJson is not null) builder.Append(",\"breaks\":").Append(breaksJson);
        builder.Append('}');
        return builder.ToString();
    }

    private string CreateJar(string modsDirectory, string fileName, Dictionary<string, string> entries,
        Dictionary<string, byte[]>? binaryEntries = null)
    {
        string path = Path.Combine(modsDirectory, fileName);
        File.WriteAllBytes(path, BuildJar(entries, binaryEntries));
        return path;
    }

    private static byte[] BuildJar(Dictionary<string, string> entries, Dictionary<string, byte[]>? binaryEntries = null)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (KeyValuePair<string, string> pair in entries)
            {
                ZipArchiveEntry entry = archive.CreateEntry(pair.Key);
                using var writer = new StreamWriter(entry.Open());
                writer.Write(pair.Value);
            }

            if (binaryEntries is not null)
            {
                foreach (KeyValuePair<string, byte[]> pair in binaryEntries)
                {
                    ZipArchiveEntry entry = archive.CreateEntry(pair.Key);
                    using Stream entryStream = entry.Open();
                    entryStream.Write(pair.Value, 0, pair.Value.Length);
                }
            }
        }

        return stream.ToArray();
    }

    private static void WriteVersionJson(string root, string id, string json)
    {
        string dir = Path.Combine(root, "versions", id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, id + ".json"), json);
    }
}
