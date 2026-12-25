using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using MofuCore.Download.Minecraft;
using MofuCore.Mods;

namespace MofuCore.Tests;

/// <summary>冲突检测测试用临时工作区：真实 zip 构造、版本 JSON、目标上下文。</summary>
internal sealed class ModConflictTestWorkspace : IDisposable
{
    public string Root { get; }

    public ModConflictTestWorkspace()
    {
        Root = Path.Combine(AppContext.BaseDirectory, "test-data", "modconflict-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string NewMods(string name)
    {
        string dir = Path.Combine(Root, name, "mods");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public string NewDirectory(string name)
    {
        string dir = Path.Combine(Root, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    public string WriteJar(string directory, string fileName, params (string Name, string Content)[] entries)
    {
        var converted = new List<(string, byte[])>();
        foreach ((string name, string content) in entries) converted.Add((name, Encoding.UTF8.GetBytes(content)));
        return WriteJarBytes(directory, fileName, converted.ToArray());
    }

    public string WriteJarBytes(string directory, string fileName, params (string Name, byte[] Content)[] entries)
    {
        string path = Path.Combine(directory, fileName);
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(path, BuildJarBytes(entries));
        return path;
    }

    public string WriteRawFile(string directory, string fileName, byte[] bytes)
    {
        string path = Path.Combine(directory, fileName);
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    public static byte[] BuildJar(params (string Name, string Content)[] entries)
    {
        var converted = new List<(string, byte[])>();
        foreach ((string name, string content) in entries) converted.Add((name, Encoding.UTF8.GetBytes(content)));
        return BuildJarBytes(converted.ToArray());
    }

    public static byte[] BuildJarBytes(params (string Name, byte[] Content)[] entries)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string name, byte[] content) in entries)
            {
                ZipArchiveEntry entry = archive.CreateEntry(name, CompressionLevel.Optimal);
                using Stream entryStream = entry.Open();
                entryStream.Write(content, 0, content.Length);
            }
        }
        return stream.ToArray();
    }

    public static ModTargetContext Target(string modsDirectory, ModLoaderKind loader, string gameVersion = "1.21.4") => new()
    {
        MinecraftDirectory = Path.GetDirectoryName(modsDirectory) ?? modsDirectory,
        InstanceId = "test-instance",
        InstanceName = "Test Instance",
        ModsDirectory = modsDirectory,
        GameVersion = gameVersion,
        Loader = loader,
    };

    public void Dispose()
    {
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

/// <summary>测试用候选 / 依赖构造器。</summary>
internal static class ModConflictTestKit
{
    public static string FabricJson(
        string id,
        string version = "1.0.0",
        string? name = null,
        string? depends = null,
        string? breaks = null,
        string? conflicts = null,
        string? recommends = null,
        string? suggests = null,
        string? provides = null)
    {
        var parts = new List<string>
        {
            "\"schemaVersion\":1",
            "\"id\":" + JsonString(id),
            "\"name\":" + JsonString(name ?? id),
            "\"version\":" + JsonString(version),
        };
        if (depends is not null) parts.Add("\"depends\":" + depends);
        if (breaks is not null) parts.Add("\"breaks\":" + breaks);
        if (conflicts is not null) parts.Add("\"conflicts\":" + conflicts);
        if (recommends is not null) parts.Add("\"recommends\":" + recommends);
        if (suggests is not null) parts.Add("\"suggests\":" + suggests);
        if (provides is not null) parts.Add("\"provides\":" + provides);
        return "{" + string.Join(",", parts) + "}";
    }

    public static string QuiltJson(
        string id,
        string version = "1.0.0",
        string? name = null,
        string? depends = null,
        string? breaks = null,
        string? conflicts = null,
        string? provides = null)
    {
        var loader = new List<string>
        {
            "\"group\":\"com.example.test\"",
            "\"id\":" + JsonString(id),
            "\"version\":" + JsonString(version),
            "\"metadata\":{\"name\":" + JsonString(name ?? id) + "}",
        };
        if (depends is not null) loader.Add("\"depends\":" + depends);
        if (breaks is not null) loader.Add("\"breaks\":" + breaks);
        if (conflicts is not null) loader.Add("\"conflicts\":" + conflicts);
        if (provides is not null) loader.Add("\"provides\":" + provides);
        return "{\"schema_version\":1,\"quilt_loader\":{" + string.Join(",", loader) + "}}";
    }

    public static string JsonString(string value) => System.Text.Json.JsonSerializer.Serialize(value);

    public static ModInstallCandidate Fabric(
        string projectId = "proj-a",
        string slug = "mod-a",
        string title = "Mod A",
        string versionName = "1.0.0",
        string versionId = "",
        string? localJarPath = null,
        string modId = "",
        IReadOnlyList<ModInstallDependency>? dependencies = null,
        string[]? loaders = null,
        string[]? gameVersions = null,
        string fileName = "") => new()
        {
            ProjectId = projectId,
            Slug = slug,
            Title = title,
            VersionId = versionId,
            VersionName = versionName,
            LocalJarPath = localJarPath,
            ModId = modId,
            Dependencies = dependencies ?? [],
            Loaders = loaders ?? ["fabric"],
            GameVersions = gameVersions ?? ["1.21.4"],
            FileName = fileName,
        };

    public static ModInstallDependency Required(string projectId, string slug = "", string title = "", string versionId = "", string modId = "", string fileName = "", string versionRange = "") => new()
    {
        ProjectId = projectId,
        VersionId = versionId,
        Kind = ModDependencyKind.Required,
        Slug = slug,
        Title = title,
        ModId = modId,
        FileName = fileName,
        VersionRange = versionRange,
    };

    public static ModInstallDependency Optional(string projectId, string slug = "", string title = "", string versionId = "") => new()
    {
        ProjectId = projectId,
        VersionId = versionId,
        Kind = ModDependencyKind.Optional,
        Slug = slug,
        Title = title,
    };

    public static ModInstallDependency Incompatible(string projectId, string slug = "", string title = "", string modId = "", string versionId = "") => new()
    {
        ProjectId = projectId,
        VersionId = versionId,
        Kind = ModDependencyKind.Incompatible,
        Slug = slug,
        Title = title,
        ModId = modId,
    };
}
