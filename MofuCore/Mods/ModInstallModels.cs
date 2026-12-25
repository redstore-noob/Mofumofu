using System.Collections.Generic;
using System.Linq;

namespace MofuCore.Mods;

/// <summary>候选依赖的类型，与 Modrinth version.dependencies[].dependency_type 对齐。</summary>
public enum ModDependencyKind
{
    /// <summary>必需前置：缺失时报告 Error，并进入 MissingRequiredDependencies。</summary>
    Required = 0,
    /// <summary>可选 / 推荐前置：缺失时只报告 Info。</summary>
    Optional = 1,
    /// <summary>不兼容声明：与已安装或同批安装的模组匹配时报告 Error。</summary>
    Incompatible = 2,
    /// <summary>已内嵌在候选文件里：不检查缺失、不需要安装。</summary>
    Embedded = 3,
}

/// <summary>
/// 候选模组声明的一条依赖（通常由 Modrinth 版本元数据转换而来）。
/// ProjectId / VersionId 用于自动安装；ModId / Slug / Title / FileName 用于在已安装模组或同批候选里识别它（都是可选的补充线索）。
/// </summary>
public sealed record ModInstallDependency
{
    public string ProjectId { get; init; } = "";
    public string VersionId { get; init; } = "";
    public ModDependencyKind Kind { get; init; } = ModDependencyKind.Required;
    /// <summary>依赖的模组 ID（jar 内声明的 id，如 fabric-api）；已知时填写，可显著提高已安装匹配准确度。</summary>
    public string ModId { get; init; } = "";
    /// <summary>依赖项目的 Modrinth slug（如 fabric-api），用于与已安装模组 ID 匹配。</summary>
    public string Slug { get; init; } = "";
    /// <summary>依赖项目的展示名（如 Fabric API），用于与已安装模组的显示名匹配。</summary>
    public string Title { get; init; } = "";
    /// <summary>依赖版本的文件名（Modrinth dependency.file_name），与已安装 jar 文件名精确匹配。</summary>
    public string FileName { get; init; } = "";
    /// <summary>可选：调用方已知的版本要求（如 ">=0.90.0" 或 "[1.0,2.0)"）；为空表示不限制。</summary>
    public string VersionRange { get; init; } = "";
    public bool IsRequired => Kind == ModDependencyKind.Required;
}

/// <summary>
/// 待安装的候选模组。ProjectId / Slug / Title / VersionId / VersionName / GameVersions / Loaders / Dependencies
/// 对应 Modrinth 项目与版本信息；LocalJarPath 可选，提供后会额外解析 jar 内真实元数据（依赖、breaks/conflicts、真实 mod id）。
/// </summary>
public sealed record ModInstallCandidate
{
    public string ProjectId { get; init; } = "";
    public string Slug { get; init; } = "";
    public string Title { get; init; } = "";
    public string VersionId { get; init; } = "";
    public string VersionName { get; init; } = "";
    public IReadOnlyList<string> GameVersions { get; init; } = [];
    public IReadOnlyList<string> Loaders { get; init; } = [];
    public IReadOnlyList<ModInstallDependency> Dependencies { get; init; } = [];
    /// <summary>已下载到本地的候选 jar 路径（可选）。只读解析，不执行代码。</summary>
    public string? LocalJarPath { get; init; }
    /// <summary>可选：调用方已知的模组 ID（jar 内声明的 id）。不填时回退到 LocalJarPath 解析结果与 Slug。</summary>
    public string ModId { get; init; } = "";
    /// <summary>可选：候选下载后的目标文件名（用于与已安装文件 / 依赖的 file_name 匹配）。</summary>
    public string FileName { get; init; } = "";
}

/// <summary>冲突 / 提示的严重级别。</summary>
public enum ModConflictSeverity
{
    /// <summary>阻断性问题：加载器 / 游戏版本不匹配、硬冲突、模组 ID 冲突、缺少必需前置等。</summary>
    Error = 0,
    /// <summary>需要用户确认的问题：已安装 / 重复模组、无法解析的已安装 jar、候选本地文件不可读等。</summary>
    Warning = 1,
    /// <summary>仅提示：缺少可选 / 推荐前置。</summary>
    Info = 2,
}

/// <summary>问题分类。严重级别与分类一一对应（见 <see cref="ModConflictChecker"/> 文档）。</summary>
public enum ModConflictCode
{
    /// <summary>Error：候选不支持目标实例的加载器（或目标实例是 Vanilla / 未安装加载器）。</summary>
    LoaderMismatch = 0,
    /// <summary>Error：候选支持的游戏版本列表不包含目标实例版本（或本地元数据声明的 minecraft 版本范围不匹配）。</summary>
    GameVersionMismatch = 1,
    /// <summary>Error：候选、已安装模组或同批候选之间存在显式不兼容声明（breaks / conflicts / incompatible）。</summary>
    IncompatibleMod = 2,
    /// <summary>Error：不同模组声明了相同的模组 ID。</summary>
    ModIdCollision = 3,
    /// <summary>Error：缺少必需前置；明细见 <see cref="ModConflictReport.MissingRequiredDependencies"/>。</summary>
    MissingRequiredDependency = 4,
    /// <summary>Error：前置已存在，但版本不满足元数据给出的版本范围（尽力而为）。</summary>
    DependencyVersionMismatch = 5,
    /// <summary>Warning：同一模组（相同项目 / 相同模组 ID）已经安装或同批重复；或者同模组两个版本并存。</summary>
    DuplicateMod = 6,
    /// <summary>Warning：候选的本地 jar 无法读取、不存在或元数据损坏，已退化按版本信息检查。</summary>
    CandidateJarUnreadable = 7,
    /// <summary>Warning：已安装的 jar 损坏或元数据非法，已忽略 / 退化处理。</summary>
    MalformedModFile = 8,
    /// <summary>Info：缺少可选 / 推荐前置，不影响安装。</summary>
    OptionalDependencyMissing = 9,
}

/// <summary>一条可展示的检测结论。Message 是完整的中文文案；其余字段是供 UI 做跳转 / 关联的结构化线索（可为空）。</summary>
public sealed record ModConflictIssue
{
    public ModConflictCode Code { get; init; }
    public ModConflictSeverity Severity { get; init; }
    /// <summary>完整中文说明，可直接展示。</summary>
    public string Message { get; init; } = "";
    /// <summary>问题所属 / 引发的待安装候选的项目 ID（主候选或同批依赖；已安装 jar 的警告为空）。</summary>
    public string CandidateProjectId { get; init; } = "";
    /// <summary>关联的另一个候选或缺失依赖的项目 ID（同批冲突、缺失前置、不兼容声明时填写）。</summary>
    public string RelatedProjectId { get; init; } = "";
    /// <summary>相关的已安装模组 ID（重复 / 冲突 / 模组 ID 冲突 / 缺失依赖的 mod id）。</summary>
    public string InstalledModId { get; init; } = "";
    /// <summary>相关的已安装 jar 文件名（顶层文件名）。</summary>
    public string InstalledFileName { get; init; } = "";
    /// <summary>涉及的已安装文件列表（可能有多个）。</summary>
    public IReadOnlyList<string> Files { get; init; } = [];
}

/// <summary>
/// 缺失的必需前置。UI 可用 ProjectId / VersionId 触发自动安装（例如重新调用 Modrinth 版本接口获取依赖版本），
/// 或加入下一次检查的 AdditionalCandidates。
/// </summary>
public sealed record MissingRequiredDependency
{
    public string ProjectId { get; init; } = "";
    public string VersionId { get; init; } = "";
    /// <summary>展示名；调用方没给 Title 时退回 Slug / ModId / ProjectId / VersionId。</summary>
    public string Title { get; init; } = "";
    public string Slug { get; init; } = "";
    public string ModId { get; init; } = "";
    /// <summary>要求版本范围（元数据或 ModInstallDependency.VersionRange 给出时）；空或 "*" 表示任意版本。</summary>
    public string VersionRange { get; init; } = "";
    /// <summary>依赖它的候选展示名（如 "Sodium Extra" / 同批依赖）。</summary>
    public IReadOnlyList<string> RequiredBy { get; init; } = [];
    /// <summary>依赖它的候选项目 ID。</summary>
    public IReadOnlyList<string> RequiredByProjectIds { get; init; } = [];
    /// <summary>有 ProjectId 或 VersionId 时可由启动器自动解析 / 下载安装。</summary>
    public bool AutoInstallable => ProjectId.Length > 0 || VersionId.Length > 0;
}

/// <summary>一次安装前冲突检测的完整报告（不可变快照）。</summary>
public sealed record ModConflictReport
{
    public ModTargetContext Target { get; init; } = new();
    /// <summary>主候选（与请求中的 Candidate 相同）。</summary>
    public ModInstallCandidate Candidate { get; init; } = new();
    /// <summary>实际参与检测的批次：主候选 + 去重后的 AdditionalCandidates（顺序一致）。</summary>
    public IReadOnlyList<ModInstallCandidate> Batch { get; init; } = [];
    public IReadOnlyList<ModConflictIssue> Errors { get; init; } = [];
    public IReadOnlyList<ModConflictIssue> Warnings { get; init; } = [];
    public IReadOnlyList<ModConflictIssue> Infos { get; init; } = [];
    /// <summary>缺失的必需前置（同时会在 Errors 里各有一条 MissingRequiredDependency 问题）。</summary>
    public IReadOnlyList<MissingRequiredDependency> MissingRequiredDependencies { get; init; } = [];
    /// <summary>扫描到的已安装模组快照（含内嵌模组；已禁用的 *.disabled 不在其中；损坏无法解析的 jar 也不在其中）。</summary>
    public IReadOnlyList<InstalledMod> InstalledMods { get; init; } = [];

    public bool HasErrors => Errors.Count > 0;
    public bool HasWarnings => Warnings.Count > 0;
    public bool HasMissingRequiredDependencies => MissingRequiredDependencies.Count > 0;

    /// <summary>
    /// 没有 Error 级问题，可以直接安装（可能仍有 Warning / Info）。
    /// Warning 只表示「需要用户确认」，不阻断安装；有 Error 时为 false。
    /// </summary>
    public bool CanInstall => Errors.Count == 0;

    /// <summary>
    /// 存在任何 Error 或 Warning，UI 应弹窗让用户选择「仍然安装 / 取消 / 自动安装依赖」。
    /// 只有 Info 或完全干净时为 false（可直接安装）。对照表见 docs/research/mod-conflict-api.md。
    /// </summary>
    public bool RequiresConfirmation => Errors.Count > 0 || Warnings.Count > 0;

    /// <summary>完全没有 Error 与 Warning（只可能有 Info）。</summary>
    public bool IsClean => Errors.Count == 0 && Warnings.Count == 0;

    /// <summary>是否存在可自动安装（已知 ProjectId 或 VersionId）的缺失必需前置。</summary>
    public bool CanAutoInstallMissingDependencies => MissingRequiredDependencies.Any(dependency => dependency.AutoInstallable);
}

/// <summary>一次安装前冲突检测的请求。只包含纯数据；所有 IO 都是本地只读。</summary>
public sealed record ModConflictCheckRequest
{
    /// <summary>目标实例上下文（mods 目录、游戏版本、加载器）。</summary>
    public ModTargetContext Target { get; init; } = new();
    /// <summary>主候选模组。</summary>
    public ModInstallCandidate Candidate { get; init; } = new();
    /// <summary>
    /// 同一批次一起安装的其它候选（通常是从主候选的必需 / 可选依赖解析出来的版本）。
    /// 会参与缺失依赖满足、批次内重复 / ID 冲突 / 不兼容检测；与主候选或彼此完全相同的条目会被自动去重。
    /// </summary>
    public IReadOnlyList<ModInstallCandidate> AdditionalCandidates { get; init; } = [];
}
