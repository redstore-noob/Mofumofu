namespace MofuCore.Download.ModpackFormats;

/// <summary>MCBBS 整合包 / MultiMC·Prism 实例包本地导入的结果摘要（与 Modrinth/CurseForge 的结果形状保持相近）。</summary>
public sealed class ModpackFormatInstallResult
{
    /// <summary>"mcbbs" 或 "multimc"。</summary>
    public string DetectedFormat { get; set; } = string.Empty;

    /// <summary>最终写入的实例目录名（<c>versions/&lt;InstanceName&gt;</c>）。</summary>
    public string InstanceName { get; set; } = string.Empty;

    public string MinecraftVersion { get; set; } = string.Empty;

    public string LoaderName { get; set; } = string.Empty;

    public string LoaderVersion { get; set; } = string.Empty;

    /// <summary>写入实例目录的覆盖内容文件数（含 <c>overrides</c> 与 <c>files</c>）。</summary>
    public int InstalledFiles { get; set; }

    /// <summary>通过下载器获取的 CurseForge 文件数。</summary>
    public int DownloadedFiles { get; set; }

    /// <summary>实例里已存在、无需重下的文件数。</summary>
    public int ReusedFiles { get; set; }

    /// <summary>按清单 force/校验策略跳过的文件数。</summary>
    public int SkippedFiles { get; set; }

    public List<string> Errors { get; } = [];

    public List<string> Warnings { get; } = [];

    public bool Success => Errors.Count == 0;
}
