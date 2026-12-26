using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading;
using MofuCore.Log;

namespace Mofumofu.Launcher.Services;

internal static class SoloPackageBuilder
{
    /// <summary>
    /// 生成整合包清单。字段名与 Installer/src-shell/src/solo.rs 的 SoloManifest::parse 一一对应
    /// （camelCase 主名，安装器另外兼容 PascalCase），必填字段缺失或含非法字符会被安装器直接拒绝。
    /// 格式说明见 docs/SOLO_FORMAT.md，契约回归见 tests/Mofumofu.Launcher.Tests/SoloPackageContractTests.cs。
    /// </summary>
    internal static Dictionary<string, object?> CreateManifest(string packId, string packName, string packVersion,
        string author, string description, string mcVersion, string loaderName, string versionId,
        bool silent, bool hasJava, bool simpleMode = false, string updateLink = "")
    {
        return new Dictionary<string, object?>
        {
            ["format"] = 2,
            ["packId"] = packId,
            ["packName"] = packName,
            ["packVersion"] = packVersion,
            ["author"] = author,
            ["description"] = description,
            ["mcVersion"] = mcVersion,
            ["loaderName"] = loaderName,
            ["loaderVersion"] = string.Empty,
            ["versionId"] = versionId,
            ["silent"] = silent,
            ["hasJava"] = hasJava,
            ["iconPath"] = "icon.png",
            // 简单模式：安装器收起可改项一键安装；更新链接：安装完成页给一个浏览器入口
            ["simpleMode"] = simpleMode,
            ["updateLink"] = updateLink.Trim(),
        };
    }

    public static (int Files, long Size) Build(string outputPath, string launcherPath, string gameDirectory,
        string versionId, string manifestJson, byte[] icon, string? javaHome,
        IProgress<(int Done, int Total)>? progress = null, CancellationToken cancellationToken = default)
    {
        outputPath = Path.GetFullPath(outputPath);
        launcherPath = Path.GetFullPath(launcherPath);
        if (!File.Exists(launcherPath) || !launcherPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("NekoSolo 需要从 Windows 启动器导出。");

        Dictionary<string, string> files = CollectFiles(launcherPath, gameDirectory, versionId, javaHome, outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        string temporary = outputPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            int done = 0;
            int total = files.Count + 2;
            using (var archive = ZipFile.Open(temporary, ZipArchiveMode.Create))
            {
                using (var writer = new StreamWriter(archive.CreateEntry("manifest.json").Open()))
                    writer.Write(manifestJson);
                using (Stream destination = archive.CreateEntry("icon.png").Open()) destination.Write(icon);
                done = 2;
                foreach ((string entry, string source) in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        archive.CreateEntryFromFile(source, entry, CompressionLevel.Optimal);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // 记录具体失败文件，避免单个被占用/无权限文件导致无头绪地中断整包构建。
                        LogWrite.Write("ERROR", "[SoloPackageBuilder] 写入打包文件失败：" + source + " — " + ex.Message);
                        throw;
                    }
                    done++;
                    progress?.Report((done, total));
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, outputPath, overwrite: true);
            return (done, new FileInfo(outputPath).Length);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    /// <summary>
    /// 计算 NekoSolo 包将写入的全部内容条目（不含 manifest.json / icon.png）。Build 与清单预览共用这一份，
    /// 保证「实际打包结果」和「打包内容清单」不会各维护一套规则而出现幽灵行。
    /// </summary>
    private static Dictionary<string, string> CollectFiles(string launcherPath, string gameDirectory,
        string versionId, string? javaHome, string? outputPath)
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Add(string source, string entry)
        {
            if (outputPath is not null && string.Equals(Path.GetFullPath(source), outputPath, StringComparison.OrdinalIgnoreCase)) return;
            files.TryAdd(entry.Replace('\\', '/'), source);
        }
        void AddTree(string directory, string prefix)
        {
            if (!Directory.Exists(directory)) return;
            try
            {
                foreach (string file in Directory.EnumerateFiles(directory, "*", new EnumerationOptions
                         { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false }))
                    Add(file, prefix + Path.GetRelativePath(directory, file));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 安装器载荷必须完整，遇到不可读目录时明确记录失败目录而非静默跳过或含糊中断。
                LogWrite.Write("ERROR", "[SoloPackageBuilder] 枚举目录失败：" + directory + " — " + ex.Message);
                throw;
            }
        }

        Add(launcherPath, "files/Mofumofu.Launcher.exe");
        string appDirectory = Path.GetDirectoryName(launcherPath)!;
        foreach (string file in Directory.EnumerateFiles(appDirectory))
        {
            string name = Path.GetFileName(file);
            if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                name is "Mofumofu.Launcher.deps.json" or "Mofumofu.Launcher.runtimeconfig.json")
                Add(file, "files/" + name);
        }
        AddTree(Path.Combine(appDirectory, "runtimes"), "files/runtimes/");
        foreach (string directory in Directory.EnumerateDirectories(appDirectory))
        {
            // 只收集卫星资源程序集，避免把启动器配置、账户和其他用户数据带入包中。
            foreach (string resource in Directory.EnumerateFiles(directory, "*.resources.dll"))
                Add(resource, "files/" + Path.GetRelativePath(appDirectory, resource));
        }

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddVersion(string id, bool instance)
        {
            if (string.IsNullOrWhiteSpace(id) || id is "." or ".." || id.IndexOfAny(['/', '\\', ':']) >= 0)
                throw new InvalidOperationException("无效的游戏版本目录：" + id);
            if (!visited.Add(id)) return;
            string directory = Path.Combine(gameDirectory, "versions", id);
            string jsonPath = Path.Combine(directory, id + ".json");
            if (!File.Exists(jsonPath)) throw new FileNotFoundException("缺少游戏版本元数据", jsonPath);
            using JsonDocument metadata = JsonDocument.Parse(File.ReadAllText(jsonPath));
            if (instance)
                AddTree(directory, "minecraft/versions/" + id + "/");
            else
            {
                Add(jsonPath, "minecraft/versions/" + id + "/" + id + ".json");
                string jar = Path.Combine(directory, id + ".jar");
                if (File.Exists(jar)) Add(jar, "minecraft/versions/" + id + "/" + id + ".jar");
            }
            foreach (string key in new[] { "inheritsFrom", "jar" })
                if (metadata.RootElement.TryGetProperty(key, out JsonElement parent) && parent.GetString() is { Length: > 0 } parentId && parentId != id)
                    AddVersion(parentId, false);
        }
        AddVersion(versionId, true);
        AddTree(Path.Combine(gameDirectory, "libraries"), "minecraft/libraries/");
        AddTree(Path.Combine(gameDirectory, "assets"), "minecraft/assets/");
        foreach (string folder in new[] { "mods", "config", "defaultconfigs", "resourcepacks", "shaderpacks", "saves", "kubejs", "scripts" })
            AddTree(Path.Combine(gameDirectory, folder), "minecraft/" + folder + "/");
        foreach (string name in new[] { "options.txt", "servers.dat" })
        {
            string file = Path.Combine(gameDirectory, name);
            if (File.Exists(file)) Add(file, "minecraft/" + name);
        }
        if (javaHome is not null)
        {
            if (!File.Exists(Path.Combine(javaHome, "bin", "java.exe")))
                throw new InvalidOperationException("所选 Java 不是完整的 Windows Java 运行时。");
            AddTree(javaHome, "jre/");
        }

        return files;
    }

    /// <summary>清单预览用的实际打包计划：所有行项目都由真正会写入的条目推导，没有内容就不产生对应行。</summary>
    internal sealed record SoloPayloadPlan(
        IReadOnlyList<string> Entries,
        IReadOnlyList<string> ParentVersionIds,
        IReadOnlyList<string> SharedFolders,
        IReadOnlyList<string> SharedRootFiles,
        bool HasLauncherFiles,
        bool HasLibraries,
        bool HasAssets,
        bool HasJava,
        string VersionId);

    /// <summary>
    /// 预览打包计划：与 <see cref="Build"/> 调用同一个 <see cref="CollectFiles"/>，只统计真实会写进 zip 的条目。
    /// 预览遇到缺失/非法路径时不抛异常（这是界面提示，不是导出），返回空条目集合。
    /// </summary>
    internal static SoloPayloadPlan DescribePlan(string? launcherPath, string? gameDirectory, string? versionId, string? javaHome)
    {
        string id = (versionId ?? string.Empty).Trim();
        var entries = new List<string>();
        if (!string.IsNullOrWhiteSpace(launcherPath) && !string.IsNullOrWhiteSpace(gameDirectory) && id.Length > 0)
        {
            try
            {
                string launcher = Path.GetFullPath(launcherPath.Trim());
                if (File.Exists(launcher) && launcher.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    entries.AddRange(CollectFiles(launcher, gameDirectory, id, javaHome, outputPath: null).Keys);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                           or ArgumentException or NotSupportedException)
            {
                entries.Clear();
            }
        }

        static bool HasPrefix(List<string> values, string prefix) =>
            values.Any(value => value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

        var parents = new List<string>();
        const string versionPrefix = "minecraft/versions/";
        foreach (string entry in entries)
        {
            if (!entry.StartsWith(versionPrefix, StringComparison.OrdinalIgnoreCase)) continue;
            string rest = entry[versionPrefix.Length..];
            int slash = rest.IndexOf('/');
            if (slash <= 0) continue;
            string parentId = rest[..slash];
            if (string.Equals(parentId, id, StringComparison.OrdinalIgnoreCase)) continue;
            if (!parents.Contains(parentId, StringComparer.OrdinalIgnoreCase)) parents.Add(parentId);
        }

        string[] candidateFolders = ["mods", "config", "defaultconfigs", "resourcepacks", "shaderpacks", "saves", "kubejs", "scripts"];
        List<string> folders = candidateFolders
            .Where(folder => HasPrefix(entries, "minecraft/" + folder + "/"))
            .ToList();
        List<string> rootFiles = new[] { "options.txt", "servers.dat" }
            .Where(name => entries.Any(entry => string.Equals(entry, "minecraft/" + name, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        return new SoloPayloadPlan(
            entries,
            parents,
            folders,
            rootFiles,
            HasPrefix(entries, "files/"),
            HasPrefix(entries, "minecraft/libraries/"),
            HasPrefix(entries, "minecraft/assets/"),
            HasPrefix(entries, "jre/"),
            id);
    }
}
