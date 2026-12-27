using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

namespace Mofumofu.Launcher.Services.Plugins;

/// <summary>
/// 把仓库里维护的 templates/plugin-source/ 多插件镜像源模板导出到本地目录。
/// 模板文件作为 EmbeddedResource 内嵌在程序集里，单文件/安装包发布时同样可用。
/// </summary>
public static class PluginSourceTemplateExporter
{
    private const string ResourcePrefix = "MofuPluginSourceTemplate/";

    public static IReadOnlyList<string> ListTemplatePaths()
    {
        return ReadTemplateResources().Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// 导出模板到指定空目录（或尚不存在的目录）。若目标里已存在镜像源仓库关键文件则拒绝覆盖。
    /// </summary>
    public static IReadOnlyList<string> ExportTo(string targetDirectory)
    {
        if (string.IsNullOrWhiteSpace(targetDirectory))
            throw new ArgumentException("导出目录不能为空。", nameof(targetDirectory));

        string fullRoot = Path.GetFullPath(targetDirectory.Trim());
        string[] guardFiles = ["mofumofu-plugins.json", "scripts/build_source.py", ".github/workflows/build-source.yml"];
        if (guardFiles.Any(rel => File.Exists(Path.Combine(fullRoot, rel))))
        {
            throw new InvalidOperationException("目标文件夹已经是镜像源仓库（检测到脚本或索引文件），请选择一个空文件夹。");
        }

        Dictionary<string, byte[]> files = ReadTemplateResources();
        Directory.CreateDirectory(fullRoot);
        foreach ((string relative, byte[] bytes) in files)
        {
            string destination = Path.Combine(fullRoot, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.WriteAllBytes(destination, bytes);
        }

        return files.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
    }

    private static Dictionary<string, byte[]> ReadTemplateResources()
    {
        Assembly assembly = typeof(PluginSourceTemplateExporter).Assembly;
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (string resourceName in assembly.GetManifestResourceNames())
        {
            string normalized = resourceName.Replace('\\', '/');
            if (!normalized.StartsWith(ResourcePrefix, StringComparison.Ordinal)) continue;
            string relative = normalized[ResourcePrefix.Length..];
            if (string.IsNullOrWhiteSpace(relative) || relative.Contains("..", StringComparison.Ordinal)) continue;

            using Stream? stream = assembly.GetManifestResourceStream(resourceName);
            if (stream is null) continue;
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            result[relative] = memory.ToArray();
        }

        return result;
    }
}
