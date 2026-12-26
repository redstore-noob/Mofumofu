using System.Text.Json;
using System.Text.Json.Nodes;
using MofuCore.Download.Minecraft;

namespace MofuCore.Download.ModpackFormats;

/// <summary>安装加载器所需的全部上下文；<see cref="GameRoot"/> 是包含 <c>versions/</c> 的 Minecraft 目录。</summary>
public sealed record ModpackLoaderInstallRequest(
    string GameRoot,
    string InstanceName,
    string MinecraftVersion,
    string LoaderName,
    string LoaderVersion,
    string JavaExecutable,
    IProgress<string>? Progress);

/// <summary>可注入的加载器安装处理器：返回实际写入的实例 ID。测试可替换它来避免真实网络。</summary>
public delegate Task<string> ModpackLoaderInstallHandler(
    ModpackLoaderInstallRequest request,
    CancellationToken cancellationToken);

/// <summary>整合包导入共用的加载器名称映射与默认安装实现（复用 <see cref="ModLoaderInstaller"/>）。</summary>
public static class ModpackLoaderInstall
{
    public const string Vanilla = "Vanilla";
    public const string Fabric = "Fabric";
    public const string Quilt = "Quilt";
    public const string Forge = "Forge";
    public const string NeoForge = "NeoForge";

    /// <summary>默认处理器：真实安装加载器（Fabric/Quilt/Forge/NeoForge）或复制原版为独立实例。</summary>
    public static ModpackLoaderInstallHandler Default { get; } = InstallDefaultAsync;

    /// <summary>把清单里各种写法的加载器名归一化为统一显示名；未知名称原样（Trim）返回。</summary>
    public static string NormalizeName(string? loaderName)
    {
        string raw = (loaderName ?? string.Empty).Trim();
        return raw.ToLowerInvariant() switch
        {
            "" or "vanilla" or "none" or "minecraft" => Vanilla,
            "fabric" or "fabric-loader" or "net.fabricmc.fabric-loader" => Fabric,
            "quilt" or "quilt-loader" or "org.quiltmc.quilt-loader" => Quilt,
            "forge" or "net.minecraftforge" or "net.minecraftforge.forge" => Forge,
            "neoforge" or "neo-forge" or "net.neoforged" or "net.neoforged.neoforge" => NeoForge,
            _ => raw,
        };
    }

    /// <summary>MCBBS <c>addons</c> 里的组件 patch id（game / fabric / quilt / forge / neoforge）。</summary>
    public static string? PatchId(string? loaderName) => NormalizeName(loaderName) switch
    {
        Vanilla => "game",
        Fabric => "fabric",
        Quilt => "quilt",
        Forge => "forge",
        NeoForge => "neoforge",
        _ => null,
    };

    /// <summary>CurseForge manifest 的 modLoader id 前缀（forge / neoforge / fabric；Quilt 等不支持）。</summary>
    public static string? CurseForgeLoaderId(string? loaderName) => NormalizeName(loaderName) switch
    {
        Fabric => "fabric",
        Forge => "forge",
        NeoForge => "neoforge",
        _ => null,
    };

    public static bool TryGetKind(string? loaderName, out ModLoaderKind kind)
    {
        switch (NormalizeName(loaderName))
        {
            case Vanilla: kind = ModLoaderKind.Vanilla; return true;
            case Fabric: kind = ModLoaderKind.Fabric; return true;
            case Quilt: kind = ModLoaderKind.Quilt; return true;
            case Forge: kind = ModLoaderKind.Forge; return true;
            case NeoForge: kind = ModLoaderKind.NeoForge; return true;
            default: kind = ModLoaderKind.Vanilla; return false;
        }
    }

    public static bool IsSupported(string? loaderName) => TryGetKind(loaderName, out _);

    private static async Task<string> InstallDefaultAsync(ModpackLoaderInstallRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        string loader = NormalizeName(request.LoaderName);
        IProgress<string>? progress = request.Progress;
        string gameRoot = Path.GetFullPath(request.GameRoot);
        string minecraftVersion = (request.MinecraftVersion ?? string.Empty).Trim();
        if (minecraftVersion.Length == 0) throw new InvalidOperationException("无法确定 Minecraft 版本，不能安装加载器。");

        if (loader == Vanilla)
        {
            progress?.Report($"未指定加载器，准备原版 Minecraft {minecraftVersion}…");
            await ModLoaderInstaller.EnsureVanillaAsync(gameRoot, minecraftVersion, null, cancellationToken)
                .ConfigureAwait(false);
            string vanillaDirectory = Path.Combine(gameRoot, "versions", minecraftVersion);
            string vanillaJsonPath = Path.Combine(vanillaDirectory, minecraftVersion + ".json");
            if (!File.Exists(vanillaJsonPath))
            {
                throw new InvalidOperationException($"原版 Minecraft {minecraftVersion} 的版本文件不存在：{vanillaJsonPath}");
            }

            string vanillaJson = await File.ReadAllTextAsync(vanillaJsonPath, cancellationToken).ConfigureAwait(false);
            // 原版版本 JSON 没有 clientVersion；自包含实例的目录名是实例名而非 Minecraft 版本号，
            // 补上 clientVersion 后实例列表/导出才能识别真实 MC 版本（加载器分支的扁平化产物同样带该字段）。
            vanillaJson = EnsureClientVersion(vanillaJson, minecraftVersion);
            await ModLoaderInstaller.WriteProfileVersionAsync(gameRoot, request.InstanceName, vanillaJson, null, cancellationToken)
                .ConfigureAwait(false);
            // 自包含实例需要自己的客户端 jar（原版版本 json 不携带 inheritsFrom）。
            string vanillaJarPath = Path.Combine(vanillaDirectory, minecraftVersion + ".jar");
            string instanceDirectory = Path.Combine(gameRoot, "versions", request.InstanceName);
            Directory.CreateDirectory(instanceDirectory);
            string targetJar = Path.Combine(instanceDirectory, request.InstanceName + ".jar");
            if (File.Exists(vanillaJarPath))
            {
                File.Copy(vanillaJarPath, targetJar, true);
            }
            else if (!File.Exists(targetJar))
            {
                throw new InvalidOperationException($"原版 Minecraft {minecraftVersion} 的客户端 jar 缺失，无法创建实例。");
            }
            progress?.Report($"原版实例 {request.InstanceName} 已就绪");
            return request.InstanceName;
        }

        if (!TryGetKind(loader, out ModLoaderKind kind))
        {
            throw new InvalidOperationException($"暂不支持自动安装加载器：{request.LoaderName}");
        }
        string loaderVersion = (request.LoaderVersion ?? string.Empty).Trim();
        if (loaderVersion.Length == 0)
        {
            throw new InvalidOperationException($"{loader} 加载器版本为空，无法自动安装。");
        }

        ModLoaderVersionInfo version = ModLoaderInstaller.CreateVersion(kind, minecraftVersion, loaderVersion);
        IProgress<ModLoaderInstallProgress>? mapped = progress is null
            ? null
            : new Progress<ModLoaderInstallProgress>(update =>
            {
                string detail = string.IsNullOrWhiteSpace(update.Detail)
                    ? update.StageName
                    : $"{update.StageName} · {update.Detail}";
                progress.Report(detail);
            });
        progress?.Report($"正在安装 {loader} {loaderVersion}（Minecraft {minecraftVersion}）…");
        string installedId = await ModLoaderInstaller
            .InstallAsync(version, gameRoot, request.InstanceName, mapped, cancellationToken)
            .ConfigureAwait(false);
        return installedId;
    }

    private static string EnsureClientVersion(string vanillaJson, string minecraftVersion)
    {
        try
        {
            if (JsonNode.Parse(vanillaJson) is JsonObject root && root["clientVersion"] is null)
            {
                root["clientVersion"] = minecraftVersion;
                return root.ToJsonString();
            }
        }
        catch (JsonException)
        {
            // 非标准 JSON 原样写入，由后续启动/解析报出具体问题。
        }

        return vanillaJson;
    }
}
