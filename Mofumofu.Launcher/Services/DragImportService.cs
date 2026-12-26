using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using MofuCore.Config;
using MofuCore.Download.CurseForge;
using MofuCore.Download.Mcbbs;
using MofuCore.Download.Modrinth;
using MofuCore.Download.ModpackFormats;
using MofuCore.Download.MultiMc;
using MofuCore.Server;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Services.Music;
using Mofumofu.Launcher.Services.Plugins;
using Mofumofu.Launcher.Services.Wallpaper;
using Mofumofu.Launcher.Views;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Services;

public enum DropImportKind
{
    ModrinthModpack,
    CurseForgeModpack,
    McbbsModpack,
    PrismModpack,
    Mod,
    ModBundle,
    ResourcePack,
    ShaderPack,
    World,
    Plugin,
    ServerPack,
    Skin,
    Wallpaper,
    Music,
    InstanceDirectory,
    WorldDirectory,
    ResourcePackDirectory,
    Unknown,
}

public enum DropImportScope
{
    NewInstance,
    InstanceContent,
    Global,
}

public sealed record DropImportPlan(
    string SourcePath,
    DropImportKind Kind,
    string KindLabel,
    string Folder,
    DropImportScope Scope,
    bool IsDirectory)
{
    public string FileName => Path.GetFileName(SourcePath.TrimEnd(
        Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
}

public sealed record DropInstanceChoice(string Id, string Name);

public sealed record DropImportContext(
    string PageId,
    string? InstanceId,
    IReadOnlyList<DropInstanceChoice> Instances,
    Control? Anchor);

/// <summary>
/// 全局拖拽导入：把「文件」翻译成「该去哪儿」，确认后执行。
/// <para>
/// 识别纯靠扩展名 + zip 内的特征文件（modrinth.index.json / manifest.json / level.dat /
/// pack.mcmeta / shaders/ / *.jar …），不猜文件名，也不联网。执行层复用 MofuCore 已有的
/// 整合包安装管线与启动器现有的存储位置，避免再造一套导入逻辑。
/// </para>
/// </summary>
public static class DragImportService
{
    public static event Action? Imported;

    /// <summary>测试钩子：替换整合包导入时的加载器安装处理器；为空时走真实的下载/安装实现。</summary>
    internal static ModpackLoaderInstallHandler? LoaderInstallerOverride { get; set; }

    private static readonly string[] ImageExtensions =
        [".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif"];

    private static readonly string[] AudioExtensions =
        [".mp3", ".wav", ".flac", ".ogg", ".m4a", ".aac", ".wma"];

    public static readonly (string Folder, string Label)[] OverrideFolders =
    [
        ("mods", "模组 · mods/"),
        ("resourcepacks", "资源包 · resourcepacks/"),
        ("shaderpacks", "光影包 · shaderpacks/"),
        ("saves", "存档 · saves/"),
        ("", "实例根目录"),
    ];

    /// <summary>Avalonia 12 的强类型 DataTransfer：取所有能落到本地磁盘的文件/文件夹路径。</summary>
    public static IReadOnlyList<string> ExtractPaths(DragEventArgs e)
    {
        var paths = new List<string>();
        try
        {
            if (!e.DataTransfer.Formats.Contains(DataFormat.File)) return paths;

            foreach (IDataTransferItem item in e.DataTransfer.Items)
            {
                try
                {
                    if (item.TryGetRaw(DataFormat.File) is not IStorageItem storage) continue;
                    string? path = storage.TryGetLocalPath();
                    if (string.IsNullOrWhiteSpace(path)) continue;
                    if (File.Exists(path) || Directory.Exists(path)) paths.Add(path);
                }
                catch
                {
                }
            }
        }
        catch
        {
        }

        return paths;
    }

    public static IReadOnlyList<DropImportPlan> Classify(IReadOnlyList<string> paths)
        => paths.Select(ClassifyOne).ToList();

    private static DropImportPlan ClassifyOne(string raw)
    {
        string path = Path.GetFullPath(raw);
        bool directory = Directory.Exists(path);
        string extension = Path.GetExtension(path).ToLowerInvariant();

        if (directory) return ClassifyDirectory(path);

        if (extension == ".mrpack")
            return Plan(path, DropImportKind.ModrinthModpack, L.T("Drop.Kind.ModrinthModpack", "Modrinth 整合包"), "", DropImportScope.NewInstance);

        if (extension == ".nekoex")
            return Plan(path, DropImportKind.Plugin, L.T("Drop.Kind.Plugin", "插件包"), "", DropImportScope.Global);

        if (extension == ".mofuser")
            return Plan(path, DropImportKind.ServerPack, L.T("Drop.Kind.ServerPack", "服务器整包"), "", DropImportScope.Global);

        if (extension is ".jar" or ".litemod")
            return Plan(path, DropImportKind.Mod, L.T("Drop.Kind.Mod", "模组"), "mods", DropImportScope.InstanceContent);

        if (extension == ".zip") return InspectZip(path);

        if (ImageExtensions.Contains(extension))
        {
            return SkinTextureService.TryValidateSkinFile(path, out _)
                ? Plan(path, DropImportKind.Skin, L.T("Drop.Kind.Skin", "皮肤"), "", DropImportScope.Global)
                : Plan(path, DropImportKind.Wallpaper, L.T("Drop.Kind.Wallpaper", "壁纸图片"), "", DropImportScope.Global);
        }

        if (AudioExtensions.Contains(extension))
            return Plan(path, DropImportKind.Music, L.T("Drop.Kind.Music", "本地音乐"), "", DropImportScope.Global);

        return Plan(path, DropImportKind.Unknown, L.T("Drop.Kind.Unknown", "未识别文件"), "mods", DropImportScope.InstanceContent);
    }

    private static DropImportPlan ClassifyDirectory(string path)
    {
        string name = Path.GetFileName(path);
        if (File.Exists(Path.Combine(path, "level.dat")))
            return Plan(path, DropImportKind.WorldDirectory, L.T("Drop.Kind.WorldDirectory", "存档文件夹"), "saves", DropImportScope.InstanceContent, true);

        if (File.Exists(Path.Combine(path, "pack.mcmeta")))
            return Plan(path, DropImportKind.ResourcePackDirectory, L.T("Drop.Kind.ResourcePackDirectory", "资源包文件夹"), "resourcepacks",
                DropImportScope.InstanceContent, true);

        if (name.Equals(".minecraft", StringComparison.OrdinalIgnoreCase) ||
            Directory.Exists(Path.Combine(path, "versions")) ||
            Directory.Exists(Path.Combine(path, ".minecraft", "versions")))
            return Plan(path, DropImportKind.InstanceDirectory, L.T("Drop.Kind.InstanceDirectory", "实例目录"), "", DropImportScope.NewInstance, true);

        return Plan(path, DropImportKind.Unknown, L.T("Drop.Kind.Directory", "文件夹"), "", DropImportScope.InstanceContent, true);
    }

    private static DropImportPlan InspectZip(string path)
    {
        try
        {
            using ZipArchive archive = ZipFile.OpenRead(path);
            var names = archive.Entries
                .Select(entry => entry.FullName.Replace('\\', '/'))
                .ToList();

            bool HasRoot(string file) => names.Any(name =>
                name.Equals(file, StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith("/" + file, StringComparison.OrdinalIgnoreCase));
            bool HasRootFolder(string folder) => names.Any(name =>
                name.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase));
            bool HasShaderSources() => names.Any(name =>
                name.Contains("/shaders/", StringComparison.OrdinalIgnoreCase) &&
                (name.EndsWith(".fsh", StringComparison.OrdinalIgnoreCase) ||
                 name.EndsWith(".vsh", StringComparison.OrdinalIgnoreCase) ||
                 name.EndsWith(".glsl", StringComparison.OrdinalIgnoreCase)));

            if (HasRoot("modrinth.index.json"))
                return Plan(path, DropImportKind.ModrinthModpack, L.T("Drop.Kind.ModrinthModpack", "Modrinth 整合包"), "", DropImportScope.NewInstance);
            if (HasRoot("mcbbs.packmeta") || IsMcbbsManifest(archive, names))
                return Plan(path, DropImportKind.McbbsModpack, L.T("Drop.Kind.McbbsModpack", "MCBBS 整合包"), "", DropImportScope.NewInstance);
            if (HasRoot("manifest.json"))
                return Plan(path, DropImportKind.CurseForgeModpack, L.T("Drop.Kind.CurseForgeModpack", "CurseForge 整合包"), "", DropImportScope.NewInstance);
            if (HasRoot("mmc-pack.json") || HasRoot("instance.cfg"))
                return Plan(path, DropImportKind.PrismModpack, L.T("Drop.Kind.PrismModpack", "Prism / MultiMC 实例包"), "", DropImportScope.NewInstance);
            if (HasRoot("server.json"))
                return Plan(path, DropImportKind.ServerPack, L.T("Drop.Kind.ServerPack", "服务器整包"), "", DropImportScope.Global);
            if (HasRoot("info.yaml") || HasRoot("plugin.yaml"))
                return Plan(path, DropImportKind.Plugin, L.T("Drop.Kind.Plugin", "插件包"), "", DropImportScope.Global);
            if (HasRoot("level.dat"))
                return Plan(path, DropImportKind.World, L.T("Drop.Kind.World", "存档"), "saves", DropImportScope.InstanceContent);
            if (HasRootFolder("shaders") || HasShaderSources())
                return Plan(path, DropImportKind.ShaderPack, L.T("Drop.Kind.ShaderPack", "光影包"), "shaderpacks", DropImportScope.InstanceContent);
            if (HasRoot("pack.mcmeta"))
                return Plan(path, DropImportKind.ResourcePack, L.T("Drop.Kind.ResourcePack", "资源包"), "resourcepacks", DropImportScope.InstanceContent);
            if (names.Any(name => name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)))
                return Plan(path, DropImportKind.ModBundle, L.T("Drop.Kind.ModBundle", "模组合集"), "mods", DropImportScope.InstanceContent);
        }
        catch
        {
        }

        return Plan(path, DropImportKind.Unknown, L.T("Drop.Kind.UnknownZip", "未识别压缩包"), "mods", DropImportScope.InstanceContent);
    }

    /// <summary>
    /// 只有 <c>manifest.json</c>、没有 <c>mcbbs.packmeta</c> 的旧版 MCBBS 整合包：
    /// HMCL 把带 <c>addons</c> 数组的 manifest.json 当 MCBBS 清单解析，而不是 CurseForge 清单。
    /// </summary>
    private static bool IsMcbbsManifest(ZipArchive archive, List<string> names)
    {
        string? manifestName = names.FirstOrDefault(name =>
                                  name.Equals("manifest.json", StringComparison.OrdinalIgnoreCase)) ??
                              names.FirstOrDefault(name =>
                                  name.EndsWith("/manifest.json", StringComparison.OrdinalIgnoreCase));
        if (manifestName is null) return false;
        try
        {
            ZipArchiveEntry? entry = archive.Entries.FirstOrDefault(candidate =>
                string.Equals(candidate.FullName.Replace('\\', '/'), manifestName, StringComparison.OrdinalIgnoreCase));
            if (entry is null) return false;
            using Stream stream = entry.Open();
            using JsonDocument document = JsonDocument.Parse(stream);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty("addons", out JsonElement addons) &&
                   addons.ValueKind == JsonValueKind.Array;
        }
        catch
        {
            return false;
        }
    }

    private static DropImportPlan Plan(string path, DropImportKind kind, string label,
        string folder, DropImportScope scope, bool directory = false)
        => new(path, kind, label, folder, scope, directory);

    public static string Describe(IReadOnlyList<DropImportPlan> plans)
        => string.Join(" · ", plans
            .GroupBy(plan => plan.KindLabel)
            .Select(group => group.Count() == 1
                ? group.Key
                : L.T("Drop.Count", "{0} 个{1}", group.Count(), group.Key)));

    public static void ConfirmAndImport(IReadOnlyList<DropImportPlan> plans, DropImportContext context)
    {
        if (plans.Count == 0) return;

        if (plans.All(plan => plan.Scope == DropImportScope.NewInstance))
        {
            _ = ExecuteAsync(plans, context, null, null);
            return;
        }

        bool needsInstance = plans.Any(plan =>
            plan.Scope == DropImportScope.InstanceContent || plan.Kind == DropImportKind.Unknown);
        if (needsInstance && context.Instances.Count == 0)
        {
            var globals = plans.Where(plan => plan.Scope == DropImportScope.Global).ToList();
            if (globals.Count > 0) _ = ExecuteAsync(globals, context, null, null);
            Shell.Toast(L.T("Drop.NoInstance", "还没有可用实例，请先在「实例」里创建一个实例"));
            return;
        }

        var panel = MofuDialog.Stack(420, 12);

        string summary = L.T("Drop.Summary", "检测到 {0} 个文件：{1}",
            plans.Count, Describe(plans));
        var folders = plans
            .Where(plan => plan.Scope == DropImportScope.InstanceContent &&
                           !string.IsNullOrEmpty(plan.Folder))
            .Select(plan => plan.Folder)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (folders.Length > 0)
        {
            summary += "\n" + L.T("Drop.TargetFolders", "内容目录：{0}", string.Join(" / ", folders));
        }

        panel.Children.Add(MofuDialog.Message(summary));

        string fileList = string.Join("\n", plans.Take(6).Select(plan => "· " + plan.FileName));
        if (plans.Count > 6) fileList += "\n…";
        panel.Children.Add(new TextBlock
        {
            Text = fileList,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            LineHeight = 19,
            Foreground = ThemeTokens.Brush("NekoMutedBrush"),
        });

        ComboBox? instanceBox = null;
        if (needsInstance)
        {
            instanceBox = new ComboBox { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
            int selected = 0;
            for (int i = 0; i < context.Instances.Count; i++)
            {
                var choice = context.Instances[i];
                instanceBox.Items.Add(new ComboBoxItem { Content = choice.Name, Tag = choice.Id });
                if (!string.IsNullOrWhiteSpace(context.InstanceId) &&
                    string.Equals(choice.Id, context.InstanceId, StringComparison.OrdinalIgnoreCase)) selected = i;
            }

            instanceBox.SelectedIndex = selected;
            panel.Children.Add(MofuDialog.Field(
                L.T("Drop.TargetInstance", "安装到实例"), instanceBox));
        }

        ComboBox? folderBox = null;
        if (plans.Any(plan => plan.Kind == DropImportKind.Unknown))
        {
            folderBox = new ComboBox { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
            foreach (var (folder, label) in OverrideFolders)
            {
                folderBox.Items.Add(new ComboBoxItem { Content = label, Tag = folder });
            }

            bool looksLikeMod = plans
                .Where(plan => plan.Kind == DropImportKind.Unknown)
                .Any(plan => Path.GetExtension(plan.SourcePath).ToLowerInvariant() is ".jar" or ".zip" or ".litemod");
            folderBox.SelectedIndex = looksLikeMod ? 0 : OverrideFolders.Length - 1;
            panel.Children.Add(MofuDialog.Field(
                L.T("Drop.UnknownTarget", "未识别的文件放到"), folderBox));
        }

        if (plans.Any(plan => plan.Kind is DropImportKind.ModrinthModpack or DropImportKind.CurseForgeModpack))
        {
            panel.Children.Add(MofuDialog.Notice(
                L.T("Drop.ModpackNotice", "整合包会作为新实例安装到 versions/ 下，安装过程需要下载模组与加载器。"),
                "NekoAccent"));
        }

        if (plans.Any(plan => plan.Kind is DropImportKind.McbbsModpack or DropImportKind.PrismModpack))
        {
            panel.Children.Add(MofuDialog.Notice(
                L.T("Drop.FormatPackNotice", "整合包会作为新实例安装到 versions/ 下，必要时会补齐缺失文件并安装加载器。"),
                "NekoAccent"));
        }

        var cancel = MofuDialog.Cancel(L.T("Common.Cancel", "取消"),
            () => MofuDialog.Close(panel));
        var confirm = MofuDialog.Confirm(L.T("Drop.Confirm", "导入"), () =>
        {
            MofuDialog.Close(panel);

            string? instanceId = null;
            if (instanceBox?.SelectedItem is ComboBoxItem item)
            {
                instanceId = item.Tag as string ?? item.Content?.ToString();
            }

            string? overrideFolder = folderBox?.SelectedItem is ComboBoxItem folderItem
                ? folderItem.Tag as string ?? "mods"
                : null;

            _ = ExecuteAsync(plans, context, instanceId, overrideFolder);
        });
        panel.Children.Add(MofuDialog.Footer(cancel, confirm));

        Shell.Dialog(panel, L.T("Drop.Title", "导入拖入的文件"), context.Anchor);
    }

    private static async Task ExecuteAsync(IReadOnlyList<DropImportPlan> plans,
        DropImportContext context, string? instanceId, string? overrideFolder)
    {
        int done = 0;
        var failures = new List<string>();

        foreach (DropImportPlan plan in plans)
        {
            try
            {
                string? error = await ImportOneAsync(plan, instanceId, overrideFolder);
                if (error is null)
                {
                    done++;
                }
                else
                {
                    failures.Add($"{plan.FileName}：{error}");
                }
            }
            catch (Exception error)
            {
                failures.Add($"{plan.FileName}：{error.Message}");
            }
        }

        try
        {
            Imported?.Invoke();
            LaunchBarRefresh.Request();
        }
        catch
        {
        }

        if (failures.Count > 0)
        {
            Shell.Toast(L.T("Drop.PartialFailed", "已完成 {0} 个，失败 {1} 个：{2}",
                done, failures.Count, failures[0]));
        }
        else if (done > 0)
        {
            Shell.Toast(L.T("Drop.Done", "已导入 {0} 个文件", done));
        }
    }

    /// <summary>执行单个导入；返回 null 表示成功，返回错误文本表示失败（由 <see cref="ExecuteAsync"/> 汇总提示）。</summary>
    internal static async Task<string?> ImportOneAsync(DropImportPlan plan, string? instanceId, string? overrideFolder)
    {
        switch (plan.Kind)
        {
            case DropImportKind.ModrinthModpack:
                return await InstallModrinthModpackAsync(plan.SourcePath);
            case DropImportKind.CurseForgeModpack:
                return await InstallCurseForgeModpackAsync(plan.SourcePath);
            case DropImportKind.McbbsModpack:
                return await InstallMcbbsModpackAsync(plan.SourcePath);
            case DropImportKind.PrismModpack:
                return await InstallMultiMcModpackAsync(plan.SourcePath);
            case DropImportKind.Plugin:
                await NekoexInstaller.InstallAsync(plan.SourcePath);
                return null;
            case DropImportKind.ServerPack:
                await ServerPackage.ImportAsync(plan.SourcePath);
                return null;
            case DropImportKind.Skin:
                SaveSkin(plan.SourcePath);
                return null;
            case DropImportKind.Wallpaper:
                AddWallpaper(plan.SourcePath);
                return null;
            case DropImportKind.Music:
                AddMusic(plan.SourcePath);
                return null;
            default:
                // 复制 / 解压都放到线程池，大文件不卡 UI
                await Task.Run(() => ImportFileSync(plan, instanceId, overrideFolder));
                return null;
        }
    }

    private static string ResolveContentDirectory(string gameDirectory, string? instanceId, string folder)
    {
        string root = gameDirectory;
        if (!string.IsNullOrWhiteSpace(instanceId) && YamlRead.DefaultVersionIsolation)
        {
            root = Path.Combine(gameDirectory, "versions", instanceId);
        }

        string directory = folder.Length == 0 ? root : Path.Combine(root, folder);
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static void ImportFileSync(DropImportPlan plan, string? instanceId, string? overrideFolder)
    {
        string gameDirectory = YamlRead.EnsureGameDirectory();
        string folder = plan.Kind == DropImportKind.Unknown
            ? overrideFolder ?? "mods"
            : plan.Folder;

        switch (plan.Kind)
        {
            case DropImportKind.InstanceDirectory:
                ImportInstanceDirectory(plan.SourcePath, gameDirectory);
                return;
        }

        string targetRoot = ResolveContentDirectory(gameDirectory, instanceId, folder);

        switch (plan.Kind)
        {
            case DropImportKind.World:
                ImportWorldZip(plan.SourcePath, targetRoot);
                break;
            case DropImportKind.ModBundle:
                ExtractJarEntries(plan.SourcePath, targetRoot);
                break;
            case DropImportKind.WorldDirectory:
            case DropImportKind.ResourcePackDirectory:
                CopyDirectory(plan.SourcePath,
                    UniqueDirectory(Path.Combine(targetRoot, SafeName(plan.FileName))));
                break;
            default:
                if (plan.IsDirectory || Directory.Exists(plan.SourcePath))
                {
                    // 未识别的普通文件夹（ClassifyDirectory 的兜底）：必须按目录整体复制。
                    // 以前一律走 File.Copy，对目录直接抛 UnauthorizedAccessException，拖任何普通文件夹都导入失败。
                    CopyDirectory(plan.SourcePath, UniqueDirectory(Path.Combine(targetRoot, SafeName(plan.FileName))));
                }
                else
                {
                    string target = UniqueFile(Path.Combine(targetRoot, SafeName(plan.FileName)));
                    File.Copy(plan.SourcePath, target, overwrite: false);
                }
                break;
        }
    }

    /// <summary>
    /// 全新整合包实例安装失败 / 取消后清掉预建的空壳版本目录：MofuCore 事务回滚通常会把它删掉，
    /// 但压缩包或清单在事务开始前就校验失败时，目录是我们预建的，空目录留存会让下次重试误判「实例已存在」。
    /// 只删空目录，绝不动已有内容。
    /// </summary>
    private static void RemoveEmptyInstanceDirectory(string instanceDirectory, bool existed)
    {
        if (existed) return;
        try
        {
            if (Directory.Exists(instanceDirectory) && !Directory.EnumerateFileSystemEntries(instanceDirectory).Any())
                Directory.Delete(instanceDirectory);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void ImportWorldZip(string zipPath, string savesRoot)
    {
        string temporary = Path.Combine(Path.GetTempPath(), "mofumofu-drop-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(temporary);
            ZipFile.ExtractToDirectory(zipPath, temporary, overwriteFiles: false);

            string worldRoot;
            string worldName;
            if (File.Exists(Path.Combine(temporary, "level.dat")))
            {
                worldRoot = temporary;
                worldName = Path.GetFileNameWithoutExtension(zipPath);
            }
            else
            {
                string? candidate = Directory.GetDirectories(temporary)
                    .FirstOrDefault(directory => File.Exists(Path.Combine(directory, "level.dat")));
                if (candidate is null)
                {
                    throw new InvalidOperationException(
                        L.T("Drop.WorldNoLevel", "压缩包里找不到 level.dat"));
                }

                worldRoot = candidate;
                worldName = Path.GetFileName(candidate);
            }

            CopyDirectory(worldRoot, UniqueDirectory(Path.Combine(savesRoot, SafeName(worldName))));
        }
        finally
        {
            try { Directory.Delete(temporary, true); } catch {  }
        }
    }

    private static void ExtractJarEntries(string zipPath, string modsRoot)
    {
        using ZipArchive archive = ZipFile.OpenRead(zipPath);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;
            if (!entry.Name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) &&
                !entry.Name.EndsWith(".litemod", StringComparison.OrdinalIgnoreCase)) continue;

            // 只取文件名，避免压缩包里的 ../ 路径穿越
            string target = UniqueFile(Path.Combine(modsRoot, SafeName(entry.Name)));
            entry.ExtractToFile(target, overwrite: false);
        }
    }

    private static void ImportInstanceDirectory(string source, string gameDirectory)
    {
        string? versionsRoot = Directory.Exists(Path.Combine(source, "versions"))
            ? Path.Combine(source, "versions")
            : Directory.Exists(Path.Combine(source, ".minecraft", "versions"))
                ? Path.Combine(source, ".minecraft", "versions")
                : null;

        string targetRoot = Path.Combine(gameDirectory, "versions");
        Directory.CreateDirectory(targetRoot);

        if (versionsRoot is not null)
        {
            foreach (string directory in Directory.GetDirectories(versionsRoot))
            {
                string id = Path.GetFileName(directory);
                if (!File.Exists(Path.Combine(directory, id + ".json"))) continue;
                string destination = Path.Combine(targetRoot, id);
                if (Directory.Exists(destination)) continue;
                CopyDirectory(directory, destination);
            }
        }
        else
        {
            string id = SafeName(Path.GetFileName(source));
            CopyDirectory(source, UniqueDirectory(Path.Combine(targetRoot, id)));
        }
    }

    private static void SaveSkin(string path)
    {
        // 未选账号时 GameState.SelectedAccount 返回的是本地化占位文案（「未选择账号」），
        // 不能拿它当账号名：否则皮肤文件落在占位名目录下（还随语言变化），真实账号永远读不到。
        string account = GameState.HasSelectedAccount ? GameState.SelectedAccount.Trim() : string.Empty;
        if (account.Length == 0) account = "local";
        SkinTextureService.SaveCustomSkin(path, account);
    }

    private static void AddWallpaper(string path)
    {
        // 导入 = 复制进壁纸库 + 加入播放列表；关闭状态下会自动打开。
        WallpaperService.Instance.Import([path]);
    }

    private static void AddMusic(string path)
    {
        string directory = Path.Combine(YamlRead.DataRoot, YamlRead.DataDirectoryName, "music");
        Directory.CreateDirectory(directory);
        File.Copy(path, UniqueFile(Path.Combine(directory, SafeName(Path.GetFileName(path)))), overwrite: false);

        var settings = MusicStore.Load();
        if (!settings.Folders.Contains(directory, StringComparer.OrdinalIgnoreCase))
        {
            settings.Folders.Add(directory);
            MusicStore.Save(settings);
        }
    }

    private static string JoinErrors(IReadOnlyList<string> errors)
        => string.Join("；", errors.Take(3)) + (errors.Count > 3 ? "…" : string.Empty);

    private static string PartialFailureMessage(string displayName, IReadOnlyList<string> errors)
        => L.T("Download.Modpack.Drop.PartialFailed", "安装「{0}」未完成：{1} 个文件失败（{2}）",
            displayName, errors.Count, errors.Count > 0 ? errors[0] : string.Empty);

    private static async Task<string?> InstallModrinthModpackAsync(string packagePath)
    {
        string displayName = SafeName(Path.GetFileNameWithoutExtension(packagePath));
        string gameDirectory = YamlRead.EnsureGameDirectory();
        var task = DownloadTaskService.Start(displayName,
            L.T("Download.Version.Preparing", "准备下载"));

        string instanceDirectory = Path.Combine(gameDirectory, "versions", displayName);
        bool existed = Directory.Exists(instanceDirectory);
        try
        {
            // 自包含实例：把真正的游戏根目录交给核心并把实例 ID 显式传入，
            // 覆盖文件/下载/加载器版本目录由核心统一落到 versions/<displayName> 内，不再预先建出半成品目录。
            var progress = new Progress<ModpackInstallProgress>(value => task.Report(
                value.TotalFiles > 0 ? Math.Clamp(value.CompletedFiles * 100.0 / value.TotalFiles, 0, 100) : 0,
                value.Phase));

            ModpackInstallResult result = await ModrinthBundleInstall.InstallAsync(
                packagePath,
                gameDirectory,
                new ModpackInstallOptions
                {
                    InstallLoader = true,
                    JavaExecutable = YamlRead.JavaExecutable,
                    InstanceId = displayName,
                    LoaderInstaller = LoaderInstallerOverride,
                },
                progress,
                task.Token);

            if (result.Errors.Count > 0)
            {
                // 事务可能已经回滚；有错误时绝不能对用户报「安装成功」。
                string message = JoinErrors(result.Errors);
                task.Fail(message);
                RemoveEmptyInstanceDirectory(instanceDirectory, existed);
                return PartialFailureMessage(displayName, result.Errors);
            }

            task.Complete();
            LaunchBarRefresh.Request();
            Shell.Toast(L.T("Download.Resource.InstallDone", "已安装「{0}」", displayName));
            return null;
        }
        catch (OperationCanceledException)
        {
            task.MarkCancelled();
            RemoveEmptyInstanceDirectory(instanceDirectory, existed);
            return L.T("Download.Resource.InstallCancelled", "已取消安装「{0}」", displayName);
        }
        catch (Exception error)
        {
            task.Fail(error.Message);
            RemoveEmptyInstanceDirectory(instanceDirectory, existed);
            return L.T("Download.Resource.InstallFailed", "安装「{0}」失败：{1}", displayName, error.Message);
        }
    }

    private static async Task<string?> InstallCurseForgeModpackAsync(string packagePath)
    {
        string apiKey = LocalSettings.Current.CurseForgeApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            Shell.Toast(L.T("Download.Modpack.Drop.CurseForgeNoKey",
                "CurseForge 整合包需要 API Key，请先到「设置 → 下载」填写"));
            return L.T("Download.Modpack.Drop.CurseForgeNoKey",
                "CurseForge 整合包需要 API Key，请先到「设置 → 下载」填写");
        }

        string displayName = SafeName(Path.GetFileNameWithoutExtension(packagePath));
        string gameDirectory = YamlRead.EnsureGameDirectory();
        var task = DownloadTaskService.Start(displayName,
            L.T("Download.Version.Preparing", "准备下载"));

        string instanceDirectory = Path.Combine(gameDirectory, "versions", displayName);
        bool existed = Directory.Exists(instanceDirectory);
        try
        {
            // 自包含实例：把真正的游戏根目录交给核心并把实例 ID 显式传入，
            // overrides、下载文件、manifest 与加载器版本目录统一落到 versions/<displayName> 内。
            var progress = new Progress<ModpackInstallProgress>(value => task.Report(
                value.TotalFiles > 0
                    ? Math.Clamp(value.CompletedFiles * 100.0 / value.TotalFiles, 0, 100)
                    : 0,
                value.Phase));

            ModpackInstallResult result = await CurseForgeBundleInstall.InstallAsync(
                packagePath,
                gameDirectory,
                apiKey,
                new ModpackInstallOptions
                {
                    InstallLoader = true,
                    JavaExecutable = YamlRead.JavaExecutable,
                    InstanceId = displayName,
                    LoaderInstaller = LoaderInstallerOverride,
                },
                progress,
                task.Token);

            if (result.Errors.Count > 0)
            {
                // 事务可能已经回滚；有错误时绝不能对用户报「安装成功」。
                string message = JoinErrors(result.Errors);
                task.Fail(message);
                RemoveEmptyInstanceDirectory(instanceDirectory, existed);
                return PartialFailureMessage(displayName, result.Errors);
            }

            task.Complete();
            LaunchBarRefresh.Request();
            Shell.Toast(result.Warnings.Count > 0
                ? L.T("Download.Modpack.Drop.CurseForgePartial",
                    "已安装「{0}」，但有 {1} 个文件未装上（作者可能关闭了第三方下载）",
                    displayName, result.Warnings.Count)
                : L.T("Download.Resource.InstallDone", "已安装「{0}」", displayName));
            return null;
        }
        catch (OperationCanceledException)
        {
            task.MarkCancelled();
            RemoveEmptyInstanceDirectory(instanceDirectory, existed);
            return L.T("Download.Resource.InstallCancelled", "已取消安装「{0}」", displayName);
        }
        catch (Exception error)
        {
            task.Fail(error.Message);
            RemoveEmptyInstanceDirectory(instanceDirectory, existed);
            return L.T("Download.Resource.InstallFailed", "安装「{0}」失败：{1}", displayName, error.Message);
        }
    }

    private static async Task<string?> InstallMcbbsModpackAsync(string packagePath)
    {
        string displayName = SafeName(Path.GetFileNameWithoutExtension(packagePath));
        string gameDirectory = YamlRead.EnsureGameDirectory();
        var task = DownloadTaskService.Start(displayName,
            L.T("Download.Version.Preparing", "准备下载"));

        try
        {
            var progress = new Progress<ModpackInstallProgress>(value => task.Report(
                value.TotalFiles > 0
                    ? Math.Clamp(value.CompletedFiles * 100.0 / value.TotalFiles, 0, 100)
                    : 0,
                value.Phase));

            ModpackFormatInstallResult result = await McbbsModpackInstall.InstallAsync(
                packagePath,
                gameDirectory,
                new McbbsInstallOptions
                {
                    InstallLoader = true,
                    JavaExecutable = YamlRead.JavaExecutable,
                    LoaderInstaller = LoaderInstallerOverride ?? ModpackLoaderInstall.Default,
                },
                progress,
                task.Token);

            string instanceName = string.IsNullOrWhiteSpace(result.InstanceName) ? displayName : result.InstanceName;
            if (result.Errors.Count > 0)
            {
                task.Fail(JoinErrors(result.Errors));
                return PartialFailureMessage(instanceName, result.Errors);
            }

            task.Complete();
            LaunchBarRefresh.Request();
            Shell.Toast(result.Warnings.Count > 0
                ? L.T("Download.Modpack.Drop.InstalledWithWarnings",
                    "已安装「{0}」，有 {1} 条提示（例如：{2}）",
                    instanceName, result.Warnings.Count, result.Warnings[0])
                : L.T("Download.Resource.InstallDone", "已安装「{0}」", instanceName));
            return null;
        }
        catch (OperationCanceledException)
        {
            task.MarkCancelled();
            return L.T("Download.Resource.InstallCancelled", "已取消安装「{0}」", displayName);
        }
        catch (Exception error)
        {
            task.Fail(error.Message);
            return L.T("Download.Resource.InstallFailed", "安装「{0}」失败：{1}", displayName, error.Message);
        }
    }

    private static async Task<string?> InstallMultiMcModpackAsync(string packagePath)
    {
        string displayName = SafeName(Path.GetFileNameWithoutExtension(packagePath));
        string gameDirectory = YamlRead.EnsureGameDirectory();
        var task = DownloadTaskService.Start(displayName,
            L.T("Download.Version.Preparing", "准备下载"));

        try
        {
            var progress = new Progress<ModpackInstallProgress>(value => task.Report(
                value.TotalFiles > 0
                    ? Math.Clamp(value.CompletedFiles * 100.0 / value.TotalFiles, 0, 100)
                    : 0,
                value.Phase));

            ModpackFormatInstallResult result = await MultiMcModpackInstall.InstallAsync(
                packagePath,
                gameDirectory,
                new MultiMcInstallOptions
                {
                    InstallLoader = true,
                    JavaExecutable = YamlRead.JavaExecutable,
                    LoaderInstaller = LoaderInstallerOverride ?? ModpackLoaderInstall.Default,
                },
                progress,
                task.Token);

            string instanceName = string.IsNullOrWhiteSpace(result.InstanceName) ? displayName : result.InstanceName;
            if (result.Errors.Count > 0)
            {
                task.Fail(JoinErrors(result.Errors));
                return PartialFailureMessage(instanceName, result.Errors);
            }

            task.Complete();
            LaunchBarRefresh.Request();
            Shell.Toast(result.Warnings.Count > 0
                ? L.T("Download.Modpack.Drop.InstalledWithWarnings",
                    "已安装「{0}」，有 {1} 条提示（例如：{2}）",
                    instanceName, result.Warnings.Count, result.Warnings[0])
                : L.T("Download.Resource.InstallDone", "已安装「{0}」", instanceName));
            return null;
        }
        catch (OperationCanceledException)
        {
            task.MarkCancelled();
            return L.T("Download.Resource.InstallCancelled", "已取消安装「{0}」", displayName);
        }
        catch (Exception error)
        {
            task.Fail(error.Message);
            return L.T("Download.Resource.InstallFailed", "安装「{0}」失败：{1}", displayName, error.Message);
        }
    }

    private static string SafeName(string name)
    {
        foreach (char invalid in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(invalid, '_');
        }

        name = name.Trim().Trim('.');
        return name.Length == 0 ? "import" : name;
    }

    private static string UniqueFile(string path)
    {
        string directory = Path.GetDirectoryName(path)!;
        string name = Path.GetFileNameWithoutExtension(path);
        string extension = Path.GetExtension(path);
        string candidate = path;
        for (int suffix = 2; File.Exists(candidate); suffix++)
        {
            candidate = Path.Combine(directory, $"{name} ({suffix}){extension}");
        }

        return candidate;
    }

    private static string UniqueDirectory(string path)
    {
        string candidate = path;
        for (int suffix = 2; Directory.Exists(candidate); suffix++)
        {
            candidate = $"{path} ({suffix})";
        }

        return candidate;
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(source, file);
            string destination = Path.Combine(target, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, true);
        }
    }
}
