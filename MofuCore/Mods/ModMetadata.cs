using System.Collections.Generic;

namespace MofuCore.Mods;

/// <summary>模组元数据里声明的一条依赖 / 建议 / 不兼容项。VersionRange 为原始版本区间文本（缺省为 "*"，表示任意版本）。</summary>
public sealed record ModDependency(string ModId, string VersionRange = "*");

/// <summary>
/// 从单个 jar（或 jar 内嵌的嵌套 jar）解析出的一个模组声明，只包含静态元数据，不执行任何模组代码。
/// 安装前冲突检测把它当作「已安装模组」或「待安装候选的本地元数据」使用。
/// </summary>
public sealed record InstalledMod
{
    /// <summary>外层 jar 的文件名（不含目录）。</summary>
    public string FileName { get; init; } = "";
    public string FilePath { get; init; } = "";
    /// <summary>模组 ID（fabric id / quilt id / Forge modId / mcmod.info modid；退化时为文件名推断值）。</summary>
    public string ModId { get; init; } = "";
    public string Name { get; init; } = "";
    public string Version { get; init; } = "";
    /// <summary>元数据格式对应的加载器键：fabric / quilt / forge / neoforge；文件名退化时为 ""。</summary>
    public string Loader { get; init; } = "";
    /// <summary>元数据来源：fabric.mod.json / quilt.mod.json / mods.toml / neoforge.mods.toml / mcmod.info / fallback。</summary>
    public string MetadataSource { get; init; } = "";
    /// <summary>没有可识别元数据，按文件名 / MANIFEST.MF 推断的占位条目。</summary>
    public bool IsFallback { get; init; }
    /// <summary>来自外层 jar 的 META-INF/jars 或 META-INF/jarjar 内嵌 jar。</summary>
    public bool IsEmbedded { get; init; }
    /// <summary>内嵌 jar 在外层 jar 内的路径（顶层模组为空串）。</summary>
    public string EntryPath { get; init; } = "";
    public IReadOnlyList<string> Provides { get; init; } = [];
    public IReadOnlyList<ModDependency> Depends { get; init; } = [];
    /// <summary>可选 / 推荐依赖（Fabric recommends/suggests、Forge mandatory=false/optional、mcmod 无）。</summary>
    public IReadOnlyList<ModDependency> Recommends { get; init; } = [];
    /// <summary>不兼容声明（Fabric breaks/conflicts、Quilt breaks/conflicts、Forge/NeoForge incompatible/discouraged）。</summary>
    public IReadOnlyList<ModDependency> Breaks { get; init; } = [];

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? ModId : Name;

    /// <summary>用于提示文案的位置：顶层就是文件名，内嵌条目为 外层文件 › 内嵌路径。</summary>
    public string Location => IsEmbedded && EntryPath.Length > 0 ? $"{FileName} › {EntryPath}" : FileName;
}

/// <summary>扫描 / 解析模组文件时产生的非致命警告（文件损坏、元数据非法、超出安全限额等）。</summary>
public sealed record ModScanWarning
{
    public string FileName { get; init; } = "";
    /// <summary>出问题的 zip 条目（如 fabric.mod.json 或内嵌 jar 路径）；目录级警告为空。</summary>
    public string EntryName { get; init; } = "";
    /// <summary>机器可读原因：unreadable-jar / invalid-metadata / metadata-too-large / too-many-entries / nested-limit 等。</summary>
    public string Reason { get; init; } = "";
    /// <summary>可直接展示的中文警告文案。</summary>
    public string Message { get; init; } = "";
}

/// <summary>一次 mods 目录扫描的完整结果。DisabledFiles 中的文件被忽略，不参与冲突检测。</summary>
public sealed record InstalledModScanResult
{
    public string ModsDirectory { get; init; } = "";
    public IReadOnlyList<InstalledMod> Mods { get; init; } = [];
    public IReadOnlyList<string> DisabledFiles { get; init; } = [];
    public IReadOnlyList<ModScanWarning> Warnings { get; init; } = [];
}

/// <summary>
/// jar 解析安全限额：防 zip 炸弹 / 超大元数据 / 过多条目 / 过深嵌套。默认值适用于正常模组；测试可传入更小的值验证拦截。
/// </summary>
public sealed record ModScannerLimits
{
    public static ModScannerLimits Default { get; } = new();

    /// <summary>单个 jar 最多允许的 zip 条目数，超出则整包忽略。</summary>
    public int MaxEntriesPerJar { get; init; } = 20_000;
    /// <summary>单个元数据条目（fabric.mod.json / quilt.mod.json / mods.toml / mcmod.info）解压后的字节上限。</summary>
    public long MaxMetadataEntryBytes { get; init; } = 4 * 1024 * 1024;
    /// <summary>META-INF/MANIFEST.MF 解压后的字节上限。</summary>
    public long MaxManifestBytes { get; init; } = 256 * 1024;
    /// <summary>单个 jar 内所有元数据条目合计的字节上限。</summary>
    public long MaxMetadataBytesPerJar { get; init; } = 16 * 1024 * 1024;
    /// <summary>单个 jar 最多扫描多少个内嵌 jar（META-INF/jars、META-INF/jarjar）。</summary>
    public int MaxNestedJarsPerJar { get; init; } = 32;
    /// <summary>单个内嵌 jar 的字节上限。</summary>
    public long MaxNestedJarBytes { get; init; } = 32 * 1024 * 1024;
    /// <summary>单个外层 jar 内嵌 jar 合计读取的字节上限。</summary>
    public long MaxTotalNestedBytesPerJar { get; init; } = 128 * 1024 * 1024;
    /// <summary>内嵌 jar 的最大递归深度（2 表示允许 内嵌 › 内嵌）。</summary>
    public int MaxNestingDepth { get; init; } = 2;
}
