using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using MofuCore.Download.Minecraft;
using MofuCore.Mods;
using Xunit;

namespace MofuCore.Tests;

/// <summary>已安装模组扫描器的健壮性：zip 炸弹 / 条目数 / 内嵌 jar 限额、嵌套解析、禁用文件、坏文件隔离、确定性排序。</summary>
public sealed class ModConflictScannerTests : IDisposable
{
    private readonly ModConflictTestWorkspace _ws = new();

    public void Dispose() => _ws.Dispose();

    [Fact]
    public void Scan_missing_or_empty_directory_returns_empty_without_warnings()
    {
        InstalledModScanResult missing = InstalledModScanner.Scan(Path.Combine(_ws.Root, "never-created", "mods"));
        Assert.Empty(missing.Mods);
        Assert.Empty(missing.DisabledFiles);
        Assert.Empty(missing.Warnings);

        string mods = _ws.NewMods("empty");
        InstalledModScanResult empty = InstalledModScanner.Scan(mods);
        Assert.Empty(empty.Mods);
        Assert.Empty(empty.Warnings);
        Assert.Equal(mods, empty.ModsDirectory);
    }

    [Fact]
    public void Scan_rejects_jar_with_too_many_entries_when_over_limit()
    {
        string mods = _ws.NewMods("too-many-entries");
        var entries = new List<(string, string)> { ("fabric.mod.json", ModConflictTestKit.FabricJson("evil", "1.0.0", "Evil")) };
        for (int i = 0; i < 5; i++) entries.Add(("assets/evil/file" + i + ".txt", "x"));
        _ws.WriteJar(mods, "evil-1.0.0.jar", entries.ToArray());

        InstalledModScanResult scan = InstalledModScanner.Scan(mods, new ModScannerLimits { MaxEntriesPerJar = 4 });

        Assert.Empty(scan.Mods);
        ModScanWarning warning = Assert.Single(scan.Warnings);
        Assert.Equal("too-many-entries", warning.Reason);
        Assert.Equal("evil-1.0.0.jar", warning.FileName);
        Assert.Contains("evil-1.0.0.jar", warning.Message);
        Assert.Contains("安全上限", warning.Message);
    }

    [Fact]
    public void Scan_rejects_oversized_metadata_entry_by_default_limit_and_falls_back_safely()
    {
        string mods = _ws.NewMods("zip-bomb-metadata");
        // 4 MiB 空白 + 正常 fabric.mod.json：压缩后很小，但解压后超过默认 MaxMetadataEntryBytes（4 MiB），必须被拒绝。
        string bomb = ModConflictTestKit.FabricJson("evil", "1.0.0", "Evil") + new string(' ', 4 * 1024 * 1024 + 16);
        _ws.WriteJar(mods, "evil-1.0.0.jar", ("fabric.mod.json", bomb));

        InstalledModScanResult scan = InstalledModScanner.Scan(mods);

        ModScanWarning warning = Assert.Single(scan.Warnings);
        Assert.Equal("metadata-too-large", warning.Reason);
        Assert.Contains("evil-1.0.0.jar", warning.Message);
        Assert.Contains("fabric.mod.json", warning.Message);
        // 元数据被拒绝后按文件名安全退化，不加载声明的 mod id（evil）。
        InstalledMod fallback = Assert.Single(scan.Mods);
        Assert.True(fallback.IsFallback);
        Assert.Equal("evil", fallback.ModId);
        Assert.Equal("1.0.0", fallback.Version);
    }

    [Fact]
    public void Scan_rejects_oversized_metadata_entry_with_custom_limit()
    {
        string mods = _ws.NewMods("oversized-metadata-custom");
        _ws.WriteJar(mods, "hello-1.0.0.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson("hello", "1.0.0", "Hello", depends: "{\"fabric-api\":\">=0.90.0\"}")));

        InstalledModScanResult scan = InstalledModScanner.Scan(mods, new ModScannerLimits { MaxMetadataEntryBytes = 64 });

        ModScanWarning warning = Assert.Single(scan.Warnings);
        Assert.Equal("metadata-too-large", warning.Reason);
        InstalledMod fallback = Assert.Single(scan.Mods);
        Assert.True(fallback.IsFallback);
        Assert.Empty(fallback.Depends);
    }

    [Fact]
    public void Scan_enforces_nested_jar_count_and_size_limits()
    {
        string mods = _ws.NewMods("nested-limits");
        byte[] nestedA = ModConflictTestWorkspace.BuildJar(("fabric.mod.json", ModConflictTestKit.FabricJson("inner-a", "1.0.0", "Inner A")));
        byte[] nestedB = ModConflictTestWorkspace.BuildJar(("fabric.mod.json", ModConflictTestKit.FabricJson("inner-b", "1.0.0", "Inner B")));
        _ws.WriteJarBytes(mods, "outer-1.0.0.jar",
            ("fabric.mod.json", Encoding.UTF8.GetBytes(ModConflictTestKit.FabricJson("outer", "1.0.0", "Outer"))),
            ("META-INF/jars/a.jar", nestedA),
            ("META-INF/jars/b.jar", nestedB));

        InstalledModScanResult limited = InstalledModScanner.Scan(mods, new ModScannerLimits { MaxNestedJarsPerJar = 1 });
        Assert.Contains(limited.Warnings, warning => warning.Reason == "nested-limit" && warning.Message.Contains("outer-1.0.0.jar"));
        Assert.Equal("outer", Assert.Single(limited.Mods, mod => !mod.IsEmbedded).ModId);
        InstalledMod onlyEmbedded = Assert.Single(limited.Mods, mod => mod.IsEmbedded);
        Assert.Equal("inner-a", onlyEmbedded.ModId);

        InstalledModScanResult sizeLimited = InstalledModScanner.Scan(mods, new ModScannerLimits { MaxNestedJarBytes = 16 });
        Assert.Equal(2, sizeLimited.Warnings.Count(warning => warning.Reason == "nested-too-large"));
        Assert.DoesNotContain(sizeLimited.Mods, mod => mod.IsEmbedded);
        Assert.Equal("outer", Assert.Single(sizeLimited.Mods).ModId);

        InstalledModScanResult depthZero = InstalledModScanner.Scan(mods, new ModScannerLimits { MaxNestingDepth = 0 });
        Assert.DoesNotContain(depthZero.Mods, mod => mod.IsEmbedded);
        Assert.Empty(depthZero.Warnings);
        Assert.Equal("outer", Assert.Single(depthZero.Mods).ModId);
    }

    [Fact]
    public void Scan_skips_non_jar_and_disabled_files_sorts_deterministically_and_isolates_broken_jars()
    {
        string mods = _ws.NewMods("mixed");
        _ws.WriteRawFile(mods, "readme.txt", Encoding.UTF8.GetBytes("not a mod"));
        _ws.WriteRawFile(mods, "broken.jar", Encoding.UTF8.GetBytes("not a zip"));
        _ws.WriteJar(mods, "zeta-1.0.0.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson("zeta", "1.0.0", "Zeta")));
        _ws.WriteJar(mods, "Alpha-2.0.0.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson("alpha", "2.0.0", "Alpha")));
        _ws.WriteJar(mods, "middle.jar.disabled", ("fabric.mod.json", ModConflictTestKit.FabricJson("middle", "1.0.0", "Middle")));
        _ws.WriteRawFile(mods, "plain.disabled", Encoding.UTF8.GetBytes("disabled"));

        InstalledModScanResult scan = InstalledModScanner.Scan(mods);

        Assert.Equal(["alpha", "zeta"], scan.Mods.Select(mod => mod.ModId).ToArray());
        Assert.Equal(["middle.jar.disabled", "plain.disabled"], scan.DisabledFiles.ToArray());
        ModScanWarning warning = Assert.Single(scan.Warnings);
        Assert.Equal("unreadable-jar", warning.Reason);
        Assert.Equal("broken.jar", warning.FileName);
        Assert.Contains("broken.jar", warning.Message);
        Assert.Equal("Alpha-2.0.0.jar", scan.Mods[0].FileName);
        Assert.Equal("zeta-1.0.0.jar", scan.Mods[1].FileName);
        Assert.Equal(Path.Combine(mods, "Alpha-2.0.0.jar"), scan.Mods[0].FilePath);
    }

    [Fact]
    public async Task Scanner_warnings_surface_as_report_warnings()
    {
        string mods = _ws.NewMods("warnings-surface");
        _ws.WriteJar(mods, "bomb-1.0.0.jar", ("fabric.mod.json", ModConflictTestKit.FabricJson("bomb", "1.0.0", "Bomb") + new string(' ', 4 * 1024 * 1024 + 16)));

        ModConflictReport report = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
        {
            Target = ModConflictTestWorkspace.Target(mods, ModLoaderKind.Fabric, "1.21.4"),
            Candidate = ModConflictTestKit.Fabric(projectId: "P-s", slug: "sodium", title: "Sodium"),
        });

        Assert.Empty(report.Errors);
        ModConflictIssue warning = Assert.Single(report.Warnings);
        Assert.Equal(ModConflictCode.MalformedModFile, warning.Code);
        Assert.Equal(ModConflictSeverity.Warning, warning.Severity);
        Assert.Contains("bomb-1.0.0.jar", warning.Message);
        Assert.Equal(["bomb-1.0.0.jar"], warning.Files);
        Assert.True(report.CanInstall);
        Assert.True(report.RequiresConfirmation);
    }
}
