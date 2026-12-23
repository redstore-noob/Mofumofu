using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Avalonia.Media;
using Mofumofu.ExtensionAPI;
using Mofumofu.Launcher.Services.Plugins;

namespace Mofumofu.Launcher.Services.Creator;

public enum PluginStarterTemplate
{
    Widget,
    ToolPage,
    Minimal,
}

public sealed record PluginPermissionZoneInfo(
    string Zone,
    string Group,
    bool Sensitive);

public sealed record PluginManifestSpec
{
    public string Id { get; init; } = "my-plugin";
    public string Name { get; init; } = "我的插件";
    public string Version { get; init; } = "1.0.0";
    public string Author { get; init; } = "Mofumofu";
    public string Description { get; init; } = "在桌面加一个小组件";
    public string ApiVersion { get; init; } = PluginApi.VersionText;
    public IReadOnlyList<string> Permissions { get; init; } = ["widget"];
}

public sealed record PluginValidationIssue(string Field, string Code);

public sealed class PluginGeneratorException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

public sealed record PluginScaffoldResult(
    string ProjectDirectory,
    string CsprojPath,
    string SourcePath,
    string ManifestPath,
    int FileCount);

public sealed record PluginPackageResult(
    string PackagePath,
    int EntryCount,
    long SizeBytes,
    IReadOnlyList<string> Entries);

/// <summary>
/// 插件清单与发布工作台后端：对齐宿主 <see cref="PluginManifest"/>、
/// <see cref="PluginPermissions"/> 与 .nekoex 四件套规范（API 1.0）。
/// </summary>
public static class PluginManifestGenerator
{
    public const int MaxIdLength = 64;
    public const int MaxEntries = 256;

    private static readonly Regex VersionRegex = new(
        @"^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?$", RegexOptions.Compiled);

    private static readonly string[] WindowsReservedNames =
        ["CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
         "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"];

    public static IReadOnlyList<PluginPermissionZoneInfo> PermissionCatalog { get; } =
    [
        new(PluginPermissions.Notify, "ui", false),
        new(PluginPermissions.Widget, "ui", false),
        new(PluginPermissions.Storage, "ui", false),
        new(PluginPermissions.Readonly, "query", false),
        new(PluginPermissions.NetworkReadonly, "query", false),
        new(PluginPermissions.ServerStatus, "query", false),
        new(PluginPermissions.Network, "risk", true),
        new(PluginPermissions.InstanceWrite, "risk", true),
        new(PluginPermissions.Launch, "risk", true),
    ];

    public static List<PluginValidationIssue> Validate(PluginManifestSpec spec)
    {
        var issues = new List<PluginValidationIssue>();
        string id = SingleLine(spec.Id);
        if (id.Length == 0) issues.Add(new("id", "IdRequired"));
        else
        {
            if (!PluginManifest.IsValidPluginId(id)) issues.Add(new("id", "IdChars"));
            if (id.Length > MaxIdLength) issues.Add(new("id", "IdTooLong"));
            if (WindowsReservedNames.Contains(id.ToUpperInvariant())) issues.Add(new("id", "IdReserved"));
        }

        if (SingleLine(spec.Name).Length == 0) issues.Add(new("name", "NameRequired"));
        if (!VersionRegex.IsMatch(SingleLine(spec.Version))) issues.Add(new("version", "VersionInvalid"));

        string api = SingleLine(spec.ApiVersion);
        if (!PluginManager.IsApiVersionCompatible(api))
            issues.Add(new("apiVersion", "ApiVersionIncompatible"));

        if (SingleLine(spec.Author).Length > 80) issues.Add(new("author", "AuthorTooLong"));
        if (SingleLine(spec.Description).Length > 300) issues.Add(new("description", "DescriptionTooLong"));
        return issues;
    }

    public static string BuildYaml(PluginManifestSpec spec)
    {
        string id = SingleLine(spec.Id);
        string name = SingleLine(spec.Name);
        string version = SingleLine(spec.Version);
        string author = SingleLine(spec.Author);
        string description = SingleLine(spec.Description);
        string api = SingleLine(spec.ApiVersion);
        var permissions = (spec.Permissions ?? [])
            .Where(zone => !string.IsNullOrWhiteSpace(zone))
            .Select(zone => zone.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var sb = new StringBuilder();
        sb.AppendLine("# Mofumofu 插件清单（API 1.0）");
        sb.Append("id: ").AppendLine(YamlScalar(id));
        sb.Append("name: ").AppendLine(YamlScalar(name));
        sb.Append("version: ").AppendLine(YamlScalar(version));
        sb.Append("author: ").AppendLine(YamlScalar(author));
        sb.Append("description: ").AppendLine(YamlScalar(description));
        sb.Append("apiVersion: ").AppendLine(YamlScalar(api));
        sb.Append("permissions: ");
        sb.AppendLine(permissions.Count == 0
            ? "\"\""
            : string.Join(", ", permissions));
        return sb.ToString().TrimEnd();
    }

    /// <summary>解析本工具或常见手写 plugin.yaml（支持逗号分隔、行内列表与 - 缩进列表）。</summary>
    public static PluginManifestSpec ParseYaml(string yamlText)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var permissions = new List<string>();
        bool inPermissionsList = false;

        foreach (string rawLine in (yamlText ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            string trimmed = rawLine.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;

            if (inPermissionsList && trimmed.StartsWith("-", StringComparison.Ordinal))
            {
                string item = UnquoteScalar(trimmed[1..].Trim());
                foreach (string zone in SplitPermissionList(item))
                    if (!permissions.Contains(zone, StringComparer.OrdinalIgnoreCase)) permissions.Add(zone);
                continue;
            }

            inPermissionsList = false;
            int colon = rawLine.IndexOf(':');
            if (colon <= 0) continue;
            string key = rawLine[..colon].Trim();
            string rawValue = rawLine[(colon + 1)..].Trim();
            if (key.Equals("permissions", StringComparison.OrdinalIgnoreCase))
            {
                if (rawValue.Length == 0) { inPermissionsList = true; continue; }
                foreach (string zone in SplitPermissionList(UnquoteScalar(rawValue)))
                    if (!permissions.Contains(zone, StringComparer.OrdinalIgnoreCase)) permissions.Add(zone);
                continue;
            }

            values[key] = UnquoteScalar(rawValue);
        }

        string Get(string key, string fallback) =>
            values.TryGetValue(key, out string? value) && value.Length > 0 ? value : fallback;

        return new PluginManifestSpec
        {
            Id = Get("id", "my-plugin"),
            Name = Get("name", Get("id", "我的插件")),
            Version = Get("version", "1.0.0"),
            Author = Get("author", string.Empty),
            Description = Get("description", string.Empty),
            ApiVersion = Get("apiVersion", Get("api", PluginApi.VersionText)),
            Permissions = permissions,
        };
    }

    public static string BuildDescriptionMarkdown(PluginManifestSpec spec)
    {
        string name = SingleLine(spec.Name);
        string description = SingleLine(spec.Description);
        var permissions = (spec.Permissions ?? []).ToList();
        string permissionText = permissions.Count == 0
            ? "本插件不声明特殊权限。"
            : "本插件声明以下权限区：" + string.Join("、", permissions.Select(p => $"`{p}`")) + "。";

        return $"""
            # {EscapeMarkdownHeading(name)}

            {description}

            ## 信息

            - 版本：{SingleLine(spec.Version)}
            - 作者：{SingleLine(spec.Author)}
            - 插件 ID：`{SingleLine(spec.Id)}`
            - 所需插件 API：`{SingleLine(spec.ApiVersion)}`

            ## 权限说明

            {permissionText}

            玩家可在「插件」页面逐项审查并开关权限；未授权的 API 调用会被宿主拒绝。
            """.TrimEnd() + "\n";
    }

    public static string BuildAssemblyName(string id)
    {
        var words = (id ?? string.Empty).Split(['-', '_', '.', ' '], StringSplitOptions.RemoveEmptyEntries);
        var sb = new StringBuilder();
        foreach (string word in words)
        {
            var chars = word.Where(char.IsLetterOrDigit).ToArray();
            if (chars.Length == 0) continue;
            sb.Append(char.ToUpperInvariant(chars[0]));
            if (chars.Length > 1) sb.Append(chars.Skip(1).ToArray());
        }

        string result = sb.ToString();
        if (result.Length == 0) result = "MyPlugin";
        if (char.IsDigit(result[0])) result = "Plugin" + result;
        return result;
    }

    public static string BuildCsproj(string assemblyName, string extensionApiAssemblyPath)
    {
        string safeName = BuildAssemblyName(assemblyName);
        string apiPath = SecurityElement.Escape(extensionApiAssemblyPath ?? string.Empty) ?? string.Empty;
        return $$"""
            <Project Sdk="Microsoft.NET.Sdk">

              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
                <AssemblyName>{{safeName}}</AssemblyName>
                <RootNamespace>{{safeName}}</RootNamespace>
                <!-- 换电脑开发时可用 dotnet build -p:ExtensionApiPath=... 覆盖 -->
                <ExtensionApiPath Condition="'$(ExtensionApiPath)' == ''">{{apiPath}}</ExtensionApiPath>
              </PropertyGroup>

              <!-- API 1.0：只引用契约库，不引用 Avalonia / MofuCore，也不把契约 DLL 复制到插件目录 -->
              <ItemGroup>
                <Reference Include="Mofumofu.ExtensionAPI">
                  <HintPath>$(ExtensionApiPath)</HintPath>
                  <Private>false</Private>
                </Reference>
              </ItemGroup>

            </Project>
            """.TrimStart() + "\n";
    }

    public static string BuildPluginSource(
        PluginManifestSpec spec, PluginStarterTemplate template, string namespaceName)
    {
        string ns = BuildAssemblyName(namespaceName);
        string nameLiteral = CsString(SingleLine(spec.Name));
        string descLiteral = CsString(SingleLine(spec.Description));
        string versionNumbers = VersionTriple(SingleLine(spec.Version));
        var permissions = new HashSet<string>(spec.Permissions ?? [], StringComparer.Ordinal);
        string idSlug = Slug(spec.Id);

        var fields = new StringBuilder();
        var initLines = new StringBuilder();
        string contentBody;

        if (template == PluginStarterTemplate.Widget)
        {
            fields.Append("    private IDisposable? _widgetHandle;\n");
            if (permissions.Contains(PluginPermissions.Widget))
            {
                initLines.Append("        _widgetHandle = context.UI.Widgets.Add(\"main\", BuildWidget());\n");
                contentBody = "Ui.Stack(\n            Ui.Title(Name),\n            Ui.Text(Description, fontSize: 12, tone: UiTones.Muted, wrap: true))";
            }
            else
            {
                contentBody = "Ui.Muted(\"请在清单中声明 widget 权限以显示小组件\")";
            }
        }
        else if (template == PluginStarterTemplate.ToolPage)
        {
            fields.Append("    private IDisposable? _toolHandle;\n");
            if (permissions.Contains(PluginPermissions.Widget))
            {
                initLines.Append($"        _toolHandle = context.UI.Pages.RegisterTool(\"{CsEscape(idSlug)}-tool\", Name, Description, \"IconFluentPuzzle\", BuildContent);\n");
                contentBody = "Ui.Stack(\n            Ui.Title(Name),\n            Ui.Text(Description, wrap: true),\n            Ui.Divider(),\n            Ui.Muted(\"来自我的第一个 Mofumofu 工具页\"))";
            }
            else
            {
                contentBody = "Ui.Muted(\"请在清单中声明 widget 权限以注册页面与工具\")";
            }
        }
        else
        {
            contentBody = "Ui.Stack(Ui.Title(Name), Ui.Muted(Description))";
        }

        if (permissions.Contains(PluginPermissions.Notify))
            initLines.Append("        context.UI.Popup.Toast(Name + \" 已加载\");\n");
        if (permissions.Contains(PluginPermissions.Storage))
            initLines.Append("        context.Log(\"插件初始化完成\");\n");
        if (permissions.Contains(PluginPermissions.Readonly))
            initLines.Append("        _ = context.Host.LauncherVersion; // readonly 权限：可读取宿主概览与游戏状态\n");

        string contentMethod = template == PluginStarterTemplate.Widget
            ? $"    private static UiNode BuildWidget() =>\n        {contentBody};\n"
            : template == PluginStarterTemplate.ToolPage
                ? $"    private static UiNode BuildContent() =>\n        {contentBody};\n"
                : string.Empty;

        return $$"""
            using System;
            using Mofumofu.ExtensionAPI;

            namespace {{ns}};

            /// <summary>
            /// {{nameLiteral}} 入口：宿主在工作进程内调用 Init，界面使用声明式 UiNode。
            /// </summary>
            public sealed class PluginEntry : IMofuPlugin
            {
            {{fields.ToString().TrimEnd()}}
                public string Name => {{nameLiteral}};
                public Version Version => new({{versionNumbers}});
                public PluginType Kind => PluginType.Tool;
                public string Description => {{descLiteral}};

                public bool Init(IPluginContext context)
                {
            {{initLines.ToString().TrimEnd()}}
                    return true;
                }

            {{contentMethod.TrimEnd()}}
            }
            """.TrimStart() + "\n";
    }

    /// <summary>
    /// 纯像素生成渐变菱形 icon.png（不依赖 Avalonia Render 平台或 UI 线程，可在后台 Task 中安全调用）。
    /// </summary>
    public static byte[] CreateDefaultIconPng(string accentHex, int size = 128)
    {
        size = Math.Clamp(size, 16, 1024);
        Color accent = Color.TryParse(accentHex, out Color parsed) ? parsed : Color.Parse("#A855F7");
        Color light = Blend(accent, Colors.White, 0.42);
        Color dark = Blend(accent, Colors.Black, 0.58);
        Color ink = Colors.White;

        // 每行 1 字节 filter(0) + RGBA 像素
        var raw = new byte[size * (1 + size * 4)];
        double half = size / 2.0;
        for (int y = 0; y < size; y++)
        {
            int rowStart = y * (1 + size * 4);
            raw[rowStart] = 0;
            for (int x = 0; x < size; x++)
            {
                double t = (x + y) / (double)Math.Max(1, size * 2 - 2);
                Color color = Blend(light, dark, t);
                double diamond = Math.Abs(x - half) + Math.Abs(y - half);
                double inner = Math.Abs(x - half) + Math.Abs(y - half * 1.35);
                if (diamond < size * 0.27) color = Blend(dark, light, 0.18);
                if (diamond > size * 0.25 && diamond < size * 0.29) color = ink;
                if (inner < size * 0.11) color = light;

                int offset = rowStart + 1 + x * 4;
                raw[offset] = color.R;
                raw[offset + 1] = color.G;
                raw[offset + 2] = color.B;
                raw[offset + 3] = 0xFF;
            }
        }

        using var output = new MemoryStream();
        output.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        var ihdr = new byte[13];
        WriteBigEndian32(ihdr, 0, size);
        WriteBigEndian32(ihdr, 4, size);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // RGBA
        WritePngChunk(output, "IHDR", ihdr);

        using (var idat = new MemoryStream())
        {
            using (var zlib = new ZLibStream(idat, CompressionLevel.Optimal, leaveOpen: true))
            {
                zlib.Write(raw, 0, raw.Length);
            }
            WritePngChunk(output, "IDAT", idat.ToArray());
        }

        WritePngChunk(output, "IEND", Array.Empty<byte>());
        return output.ToArray();
    }

    private static void WriteBigEndian32(byte[] buffer, int offset, int value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }

    private static void WritePngChunk(Stream stream, string type, byte[] data)
    {
        var lengthBytes = new byte[4];
        WriteBigEndian32(lengthBytes, 0, data.Length);
        stream.Write(lengthBytes);
        byte[] typeBytes = Encoding.ASCII.GetBytes(type);
        stream.Write(typeBytes);
        stream.Write(data);

        uint crc = 0xFFFFFFFF;
        foreach (byte b in typeBytes.Concat(data))
        {
            crc ^= b;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }

        var crcBytes = new byte[4];
        WriteBigEndian32(crcBytes, 0, unchecked((int)(crc ^ 0xFFFFFFFF)));
        stream.Write(crcBytes);
    }

    public static PluginScaffoldResult CreateScaffold(
        string parentDirectory,
        PluginManifestSpec spec,
        PluginStarterTemplate template,
        string extensionApiAssemblyPath)
    {
        if (string.IsNullOrWhiteSpace(parentDirectory))
            throw new PluginGeneratorException("ParentMissing");
        var issues = Validate(spec);
        if (issues.Count > 0) throw new PluginGeneratorException(issues[0].Code);

        string target = Path.GetFullPath(Path.Combine(parentDirectory, SingleLine(spec.Id)));
        if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
            throw new PluginGeneratorException("TargetExists");

        Directory.CreateDirectory(target);
        UTF8Encoding utf8 = new(encoderShouldEmitUTF8Identifier: false);
        string assemblyName = BuildAssemblyName(spec.Id);
        string csprojPath = Path.Combine(target, assemblyName + ".csproj");
        string sourcePath = Path.Combine(target, "PluginEntry.cs");
        string manifestPath = Path.Combine(target, "plugin.yaml");

        File.WriteAllText(csprojPath, BuildCsproj(assemblyName, extensionApiAssemblyPath), utf8);
        File.WriteAllText(sourcePath, BuildPluginSource(spec, template, assemblyName), utf8);
        File.WriteAllText(manifestPath, BuildYaml(spec), utf8);
        File.WriteAllText(Path.Combine(target, "description.md"), BuildDescriptionMarkdown(spec), utf8);
        File.WriteAllBytes(Path.Combine(target, "icon.png"), CreateDefaultIconPng("#A855F7"));
        File.WriteAllText(Path.Combine(target, "README.md"), BuildReadme(spec, assemblyName), utf8);

        return new PluginScaffoldResult(
            target, csprojPath, sourcePath, manifestPath,
            Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).Count());
    }

    /// <summary>在工程目录或编译输出目录中定位插件主 DLL（优先匹配 csproj AssemblyName）。</summary>
    public static string? FindMainDll(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return null;
        string rootFull = Path.GetFullPath(directory);
        string? assemblyName = null;
        string? csproj = Directory.EnumerateFiles(rootFull, "*.csproj", SearchOption.TopDirectoryOnly).FirstOrDefault();
        if (csproj is not null)
        {
            try
            {
                XDocument doc = XDocument.Load(csproj);
                string? declared = doc.Descendants("AssemblyName").Select(e => e.Value.Trim()).FirstOrDefault(v => v.Length > 0);
                assemblyName = declared ?? Path.GetFileNameWithoutExtension(csproj);
            }
            catch { /* 忽略损坏 csproj，走普通扫描 */ }
            assemblyName ??= Path.GetFileNameWithoutExtension(csproj);
        }

        var searchDirs = new List<string>();
        foreach (string relative in new[] { Path.Combine("bin", "Release", "net10.0"), Path.Combine("bin", "Debug", "net10.0") })
        {
            string candidate = Path.Combine(rootFull, relative);
            if (Directory.Exists(candidate)) searchDirs.Add(candidate);
        }
        searchDirs.Add(rootFull);

        foreach (string dir in searchDirs)
        {
            if (assemblyName is not null)
            {
                string preferred = Path.Combine(dir, assemblyName + ".dll");
                if (File.Exists(preferred)) return preferred;
            }

            string? fallback = Directory.EnumerateFiles(dir, "*.dll", SearchOption.TopDirectoryOnly)
                .Where(path => !IsSharedOrHostAssembly(Path.GetFileNameWithoutExtension(path)))
                .OrderBy(path => string.Equals(Path.GetFileName(path), "extension.dll", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            if (fallback is not null) return fallback;
        }

        return null;
    }

    public static string? FindIconPng(string directory) =>
        string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)
            ? null
            : new[] { Path.Combine(directory, "icon.png"), Path.Combine(directory, "pack.png") }.FirstOrDefault(File.Exists);

    public static PluginPackageResult PackageNekoex(
        string packagePath,
        PluginManifestSpec spec,
        string? descriptionMarkdown,
        string? mainDllPath,
        string? iconPngPath = null,
        byte[]? defaultIconPng = null,
        bool includeDependencyDlls = true)
    {
        var issues = Validate(spec);
        if (issues.Count > 0) throw new PluginGeneratorException(issues[0].Code);
        if (string.IsNullOrWhiteSpace(mainDllPath) || !File.Exists(mainDllPath))
            throw new PluginGeneratorException("DllMissing");

        string target = Path.GetFullPath(packagePath);
        string? parent = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

        byte[] iconBytes = iconPngPath is not null && File.Exists(iconPngPath) && IsPng(iconPngPath)
            ? File.ReadAllBytes(iconPngPath)
            : defaultIconPng ?? CreateDefaultIconPng("#A855F7");

        var entries = new List<string> { "info.yaml", "description.md", "extension.dll", "icon.png" };
        var dependencyPaths = new List<string>();
        if (includeDependencyDlls)
        {
            string? buildDir = Path.GetDirectoryName(Path.GetFullPath(mainDllPath));
            if (buildDir is not null && Directory.Exists(buildDir))
            {
                foreach (string candidate in Directory.EnumerateFiles(buildDir, "*.dll", SearchOption.TopDirectoryOnly)
                             .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
                {
                    string fileName = Path.GetFileName(candidate);
                    if (string.Equals(Path.GetFullPath(candidate), Path.GetFullPath(mainDllPath), StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (string.Equals(fileName, "extension.dll", StringComparison.OrdinalIgnoreCase)) continue;
                    if (IsSharedOrHostAssembly(Path.GetFileNameWithoutExtension(candidate))) continue;
                    dependencyPaths.Add(candidate);
                    entries.Add(fileName);
                }
            }
        }

        if (entries.Count > MaxEntries) throw new PluginGeneratorException("TooManyDependencies");

        UTF8Encoding utf8 = new(encoderShouldEmitUTF8Identifier: false);
        string yaml = BuildYaml(spec) + "\n";
        string markdown = string.IsNullOrWhiteSpace(descriptionMarkdown) ? BuildDescriptionMarkdown(spec) : descriptionMarkdown;

        using (var archive = ZipFile.Open(target, ZipArchiveMode.Create))
        {
            AddText(archive, "info.yaml", yaml, utf8);
            AddText(archive, "description.md", markdown, utf8);
            archive.CreateEntryFromFile(mainDllPath, "extension.dll", CompressionLevel.Optimal);
            AddBytes(archive, "icon.png", iconBytes);
            foreach (string dll in dependencyPaths)
                archive.CreateEntryFromFile(dll, Path.GetFileName(dll), CompressionLevel.Optimal);
        }

        return new PluginPackageResult(target, entries.Count, new FileInfo(target).Length, entries);
    }

    private static string BuildReadme(PluginManifestSpec spec, string assemblyName) =>
        $"""
        # {SingleLine(spec.Name)}（{SingleLine(spec.Id)}）

        基于 Mofumofu 插件 API {SingleLine(spec.ApiVersion)}（.NET 10，独立工作进程 + UiNode 声明式界面）。

        ## 编译

        ```bash
        dotnet build -c Release
        ```

        默认引用生成时宿主目录下的 `Mofumofu.ExtensionAPI.dll`（不会复制到输出目录）。
        如果移动了工程或换了电脑，可指定契约库路径：

        ```bash
        dotnet build -c Release -p:ExtensionApiPath=/path/to/Mofumofu.ExtensionAPI.dll
        ```

        编译产物位于 `bin/Release/net10.0/{assemblyName}.dll`。

        ## 调试与打包

        1. 开发调试：把 `{assemblyName}.dll` 复制到启动器的 `Mofumofu/plugins/{SingleLine(spec.Id)}/`，同时放入本工程的 `plugin.yaml`；在启动器「插件」页审查授权并重载。
        2. 发布：回到启动器「创作中心 → 插件清单生成」，选择编译目录并点击「打包 .nekoex」。工具会生成根目录四件套：
           `info.yaml`、`description.md`、`extension.dll`、`icon.png`（以及非宿主共享的依赖 DLL）。
        """;

    private static bool IsSharedOrHostAssembly(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        return name.StartsWith("System", StringComparison.OrdinalIgnoreCase)
               || name.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase)
               || name.StartsWith("Avalonia", StringComparison.OrdinalIgnoreCase)
               || name.StartsWith("MofuCore", StringComparison.OrdinalIgnoreCase)
               || name.StartsWith("Mofumofu.Launcher", StringComparison.OrdinalIgnoreCase)
               || name.StartsWith("NekoUI", StringComparison.OrdinalIgnoreCase)
               || name.StartsWith("OreUI", StringComparison.OrdinalIgnoreCase)
               || name is "Mofumofu.ExtensionAPI" or "Mofumofu.PluginProtocol" or "Mofumofu.PluginHost"
               or "netstandard" or "mscorlib";
    }

    private static void AddText(ZipArchive archive, string entry, string text, Encoding encoding)
    {
        ZipArchiveEntry handle = archive.CreateEntry(entry, CompressionLevel.Optimal);
        using Stream stream = handle.Open();
        using var writer = new StreamWriter(stream, encoding);
        writer.Write(text);
    }

    private static void AddBytes(ZipArchive archive, string entry, byte[] bytes)
    {
        ZipArchiveEntry handle = archive.CreateEntry(entry, CompressionLevel.Optimal);
        using Stream stream = handle.Open();
        stream.Write(bytes, 0, bytes.Length);
    }

    private static bool IsPng(string path)
    {
        try
        {
            Span<byte> header = stackalloc byte[8];
            using FileStream stream = File.OpenRead(path);
            return stream.Read(header) == 8 && header[0] == 0x89 && header[1] == (byte)'P'
                   && header[2] == (byte)'N' && header[3] == (byte)'G';
        }
        catch { return false; }
    }

    private static Color Blend(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return Color.FromArgb(
            0xFF,
            (byte)Math.Round(a.R + (b.R - a.R) * t),
            (byte)Math.Round(a.G + (b.G - a.G) * t),
            (byte)Math.Round(a.B + (b.B - a.B) * t));
    }

    private static IEnumerable<string> SplitPermissionList(string raw) =>
        raw.Trim().Trim('[', ']').Split([',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(item => item.Trim().Trim('"', '\''))
            .Where(item => item.Length > 0);

    private static string UnquoteScalar(string value)
    {
        string trimmed = value.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
        {
            string inner = trimmed[1..^1];
            return inner.Replace("\\\"", "\"").Replace("\\\\", "\\");
        }
        if (trimmed.Length >= 2 && trimmed[0] == '\'' && trimmed[^1] == '\'')
            return trimmed[1..^1].Replace("''", "'");
        return trimmed;
    }

    private static string YamlScalar(string value)
    {
        value = SingleLine(value);
        if (value.Length == 0) return "\"\"";
        bool plain = !value.StartsWith('#') && !value.StartsWith('-') && !value.StartsWith('?')
                     && !value.StartsWith(':') && !value.StartsWith('!') && !value.StartsWith('&')
                     && !value.StartsWith('*') && !value.StartsWith('[') && !value.StartsWith('{')
                     && !value.StartsWith('\'') && !value.StartsWith('"') && !value.StartsWith('%')
                     && !value.StartsWith('@') && !value.Contains(": ") && !value.Contains(" #")
                     && !value.Contains('\t') && !LooksLikeReservedWord(value);
        return plain ? value : "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }

    private static bool LooksLikeReservedWord(string value)
    {
        string lower = value.ToLowerInvariant();
        return lower is "null" or "true" or "false" or "yes" or "no" or "on" or "off" or "~"
               || Regex.IsMatch(value, @"^[-+]?\d+(\.\d+)?$");
    }

    private static string SingleLine(string? value) =>
        (value ?? string.Empty).Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Trim();

    private static string Slug(string id) => SingleLine(id).ToLowerInvariant();

    private static string VersionTriple(string version)
    {
        Match match = Regex.Match(version, @"^(\d+)\.(\d+)\.(\d+)");
        return match.Success ? $"{match.Groups[1].Value}, {match.Groups[2].Value}, {match.Groups[3].Value}" : "1, 0, 0";
    }

    private static string CsString(string value) => "\"" + CsEscape(value) + "\"";

    private static string CsEscape(string value) => value
        .Replace("\\", "\\\\")
        .Replace("\"", "\\\"")
        .Replace("\r", "\\r")
        .Replace("\n", "\\n")
        .Replace("\t", "\\t");

    private static string EscapeMarkdownHeading(string text) => text.Replace("#", string.Empty).Trim();
}
