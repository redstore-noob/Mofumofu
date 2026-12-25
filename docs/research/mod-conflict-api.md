# 安装前模组冲突检测（MofuCore.Mods）接口契约

> 范围：在安装模组之前，静态检查候选模组与目标实例已安装模组 / 同批依赖之间的冲突、重复、缺失前置、加载器与游戏版本兼容性。
> 命名空间：`MofuCore.Mods`（加载器枚举复用 `MofuCore.Download.Minecraft.ModLoaderKind`）。
> 实现位置：`MofuCore/Mods/`（新增文件）与 `tests/MofuCore.Tests/ModConflict*.cs`。
> 本文档是 UI 对接契约；签名以源码为准。

## 0. 文件清单

| 文件 | 内容 |
|---|---|
| `MofuCore/Mods/ModMetadata.cs` | `ModDependency`、`InstalledMod`、`ModScanWarning`、`InstalledModScanResult`、`ModScannerLimits` |
| `MofuCore/Mods/ModJarReader.cs` | `internal` 只读 jar 解析器：fabric.mod.json / quilt.mod.json / mods.toml / neoforge.mods.toml / mcmod.info / MANIFEST / 内嵌 jar，带 zip 炸弹与大小限额 |
| `MofuCore/Mods/InstalledModScanner.cs` | `InstalledModScanner.Scan`：扫描 `mods/` 顶层 `*.jar`，忽略 `*.disabled` |
| `MofuCore/Mods/ModTargetContext.cs` | `ModTargetContext`、`ModLoaderNames`、`ModTargetContextResolver` |
| `MofuCore/Mods/ModInstallModels.cs` | `ModInstallCandidate`、`ModInstallDependency`、`ModConflictCheckRequest`、`ModConflictReport`、`ModConflictIssue`、`MissingRequiredDependency`、`ModConflictCode`、`ModConflictSeverity` |
| `MofuCore/Mods/ModConflictChecker.cs` | `ModConflictChecker.CheckAsync` / `Check`：全部检测逻辑（纯本地只读、确定性） |
| `tests/MofuCore.Tests/ModConflict*.cs` | 60 个 xUnit 测试（真实 zip 构造） |

设计约束：不联网、不执行 jar 内任何代码、不修改任何文件、不读取启动器配置；除 `request == null`（`ArgumentNullException`）与取消（`OperationCanceledException`）外不抛异常，坏 jar / 坏元数据只产生 Warning。

## 1. 快速接入

### 1.1 标准调用（推荐）

```csharp
using MofuCore.Download.Minecraft;
using MofuCore.Mods;

// 1) 解析目标实例：游戏版本、加载器、mods 目录。
//    modsDirectory 建议由启动器按自己的版本隔离开关算好后显式传入（与 VersionIsolation.ResolveContentDirectory 一致）。
ModTargetContext target = ModTargetContextResolver.Resolve(
    minecraftDirectory: gameDirectory,
    instanceId: instanceId,
    instanceName: instanceName,
    modsDirectory: modsDirectory);

// 2) 把 Modrinth 的版本信息映射为候选。
var candidate = new ModInstallCandidate
{
    ProjectId = project.ProjectId,
    Slug = project.Slug,
    Title = project.Title,
    VersionId = version.Id,
    VersionName = version.VersionNumber,          // 或 version.DisplayName
    GameVersions = version.GameVersions,          // List<string> 可直接赋给 IReadOnlyList<string>
    Loaders = version.Loaders,
    FileName = version.PrimaryFile()?.Filename ?? "",
    Dependencies = version.Dependencies.Select(dependency => new ModInstallDependency
    {
        ProjectId = dependency.ProjectId ?? "",
        VersionId = dependency.VersionId ?? "",
        Kind = dependency.DependencyType switch
        {
            "optional" => ModDependencyKind.Optional,
            "incompatible" => ModDependencyKind.Incompatible,
            "embedded" => ModDependencyKind.Embedded,
            _ => ModDependencyKind.Required,
        },
        FileName = dependency.FileName ?? "",
        // 以下是可选线索，能显著提高与已安装模组的匹配准确度（见 `4）：
        // Slug / Title / ModId / VersionRange
    }).ToList(),
    // 如果安装流程已经先把 jar 下到了临时位置，传进来可额外解析真实元数据（依赖、breaks、真实 mod id）：
    // LocalJarPath = downloadedJarPath,
};

// 3) 纯异步检测（内部 Task.Run 只读扫描，不阻塞 UI 线程；支持取消）。
ModConflictReport report = await ModConflictChecker.CheckAsync(
    new ModConflictCheckRequest { Target = target, Candidate = candidate },
    cancellationToken);

// 4) 按报告决定 UI 行为（详见 `2.7 判定表）。
if (report.RequiresConfirmation)
{
    // 弹窗列 report.Errors / report.Warnings / report.Infos / report.MissingRequiredDependencies。
    // 「仍然安装」：由产品决定是否允许覆盖 Error；Warning 不阻断，可仍然安装。
    // 「取消」：中止安装。
    // 「自动安装依赖」：对每个 AutoInstallable 的 MissingRequiredDependency 解析并下载，
    //   把解析出的候选作为 AdditionalCandidates 再 CheckAsync 一次（见 1.2）。
}
```

### 1.2 批量检查（候选 + 依赖一起安装）

```csharp
// 启动器已经把必需 / 可选依赖解析成候选（ProjectId / VersionId / Slug / Title / 目标文件名已知）：
var dependencies = new List<ModInstallCandidate>
{
    new()
    {
        ProjectId = "P7dR8mSH", Slug = "fabric-api", Title = "Fabric API",
        VersionId = "v-fapi", VersionName = "0.92.2+1.21.4",
        GameVersions = ["1.21.4"], Loaders = ["fabric"],
        // LocalJarPath 可选；有的话会检查它自己的依赖 / breaks
    },
};

ModConflictReport report = await ModConflictChecker.CheckAsync(new ModConflictCheckRequest
{
    Target = target,
    Candidate = candidate,
    AdditionalCandidates = dependencies,
}, cancellationToken);

// 批次成员一起参与：满足缺失前置、批次内重复 / 模组 ID 冲突 / 不兼容、以及每个成员自己的必需前置。
// 与主候选或彼此完全相同的条目会自动去重；report.Batch 是实际参与检测的列表（主候选在前）。
```

### 1.3 当前启动器适配层（`Mofumofu.Launcher/Views/DownloadResourceConflict.cs`）的对接状态

- `CoreInstallConflictChecker` 已在用：`ModTargetContextResolver.Resolve(...)`、`ModInstallCandidate`、`ModInstallDependency`、`ModDependencyKind`、`ModConflictChecker.CheckAsync`、`ModConflictReport.Errors/Warnings/Infos/MissingRequiredDependencies`、`ModConflictIssue.Code/Message/RelatedProjectId`、`MissingRequiredDependency.*`、`ModConflictCode.*`；与本契约完全一致。
- 该适配层当前 `BuildCandidate` 只给依赖传 `ProjectId / VersionId / Kind / FileName`，且不传 `AdditionalCandidates`。本库为此做了文件名推断兜底（`4.2），常见依赖（fabric-api、sodium、lithium、iris、modmenu、cloth-config、architectury、jei 等）可只凭 `FileName` 命中已安装 mod；但**显式不兼容声明（incompatible）若 Modrinth 没给 `file_name`，仅凭 ProjectId 无法匹配已安装 jar**。建议后续给 `ModInstallDependency` 补 `Slug` / `Title` / `ModId`（可从依赖星图 / 项目详情取），批次场景传 `AdditionalCandidates`。
- 该适配层把 `MapLoaderKind(request.Loader)` 的结果作为 `loader:` 传给 `Resolve`，未知 / `vanilla` 会传成 `ModLoaderKind.Vanilla`；`Resolve` 对显式 Vanilla 的特例（见 §2.3 第 5 步）保证即使实例 ID 自命名、版本 JSON 里才有 Fabric / Forge / NeoForge / Quilt 线索，也能正确识别而不是误报 `LoaderMismatch`。
- 该适配层在 `TargetInstanceId` 为空（目标是共享游戏根目录）时用候选自身的加载器 / 版本调用 `Resolve(gameDir, "", modsDirectory: ..., gameVersion: fallbackVersion, loader: fallbackLoader)`：`Resolve` 支持空 `instanceId` 与显式覆盖，`modsDirectory` 优先，不会因空 ID 出错。

## 2. 公共类型（命名空间 `MofuCore.Mods`）

### 2.1 `ModInstallCandidate`（public sealed record）

| 属性 | 类型 | 默认 | 说明 |
|---|---|---|---|
| `ProjectId` | `string` | `""` | Modrinth / CurseForge 项目 ID（批内按项目判重、按 ProjectId 满足依赖） |
| `Slug` | `string` | `""` | 项目 slug；同时作为「模组 ID 别名」参与重复 / 冲突匹配 |
| `Title` | `string` | `""` | 展示名；也用于和已安装模组 `Name` 匹配（忽略大小写与标点） |
| `VersionId` | `string` | `""` | 版本 ID（依赖固定版本时用于批次匹配） |
| `VersionName` | `string` | `""` | 版本展示号；没有本地 jar 时也作为版本范围比较的版本 |
| `GameVersions` | `IReadOnlyList<string>` | `[]` | 候选支持的游戏版本；空表示未知（跳过版本比较）；支持 `1.21.x` / `1.21.*` / `*` 通配 |
| `Loaders` | `IReadOnlyList<string>` | `[]` | 候选支持的加载器（fabric / quilt / forge / neoforge / …）；空表示未知（若本地 jar 也无线索则跳过加载器检查） |
| `Dependencies` | `IReadOnlyList<ModInstallDependency>` | `[]` | 依赖声明（见 2.2） |
| `LocalJarPath` | `string?` | `null` | 可选：已下载到本地的候选 jar；只读解析真实元数据（依赖 / breaks / 真实 mod id / 元数据加载器） |
| `ModId` | `string` | `""` | 可选：调用方已知的 jar 内 mod id（不知道就留空，由 LocalJarPath / Slug / FileName 推断） |
| `FileName` | `string` | `""` | 可选：候选目标文件名（如 sodium-fabric-0.6.1+mc1.21.4.jar）；用于重复 / 冲突匹配与依赖文件名推断 |

### 2.2 `ModInstallDependency` 与 `ModDependencyKind`

```csharp
public enum ModDependencyKind { Required = 0, Optional = 1, Incompatible = 2, Embedded = 3 }

public sealed record ModInstallDependency
{
    public string ProjectId { get; init; } = "";
    public string VersionId { get; init; } = "";
    public ModDependencyKind Kind { get; init; } = ModDependencyKind.Required;
    public string ModId { get; init; } = "";          // 可选：jar 内声明的依赖 mod id（如 fabric-api）
    public string Slug { get; init; } = "";           // 可选：依赖项目 slug
    public string Title { get; init; } = "";          // 可选：依赖项目展示名
    public string FileName { get; init; } = "";       // 可选：依赖版本文件名（Modrinth dependency.file_name）
    public string VersionRange { get; init; } = "";   // 可选：版本要求（如 ">=0.90.0" / "[1.0,2.0)"）；空 = 不限制
    public bool IsRequired => Kind == ModDependencyKind.Required;
}
```

| Kind | 语义 |
|---|---|
| `Required` | 必需前置：未安装且不在批次中 → Error `MissingRequiredDependency` + 进入 `MissingRequiredDependencies`；已存在但版本范围不满足 → Error `DependencyVersionMismatch` |
| `Optional` | 可选 / 推荐前置：未安装且不在批次中 → 仅 Info `OptionalDependencyMissing`；不检查版本范围 |
| `Incompatible` | 候选声明与某项目不兼容：命中已安装 / 同批候选 → Error `IncompatibleMod` |
| `Embedded` | 已内嵌在候选里：忽略（不报缺失、不检查） |

依赖匹配线索：`ProjectId`（批内精确）、`VersionId`（批内精确）、`ModId` / `Slug`（对已安装的 ModId 与 Provides、对批内候选的冲突目标 ID 集合）、`Title`（与已安装 Name / 批内候选名称比对）、`FileName`（精确等于已安装 / 批内文件名，或按 `4.2 从文件名推断 ID 再比对）。全部可空；只有 `ProjectId` 时也能识别「批次内含同项目候选」并支持自动安装，但无法匹配已安装 jar。

### 2.3 目标上下文 `ModTargetContext`、`ModLoaderNames`、`ModTargetContextResolver`

```csharp
public sealed record ModTargetContext
{
    public string MinecraftDirectory { get; init; } = "";
    public string InstanceId { get; init; } = "";
    public string InstanceName { get; init; } = "";
    public string ModsDirectory { get; init; } = "";   // 实际扫描的目录
    public string GameVersion { get; init; } = "";     // 如 1.21.4；空 = 未知（跳过版本比较）
    public ModLoaderKind Loader { get; init; } = ModLoaderKind.Vanilla;
    public string LoaderDisplayName { get; }           // Fabric / Quilt / Forge / NeoForge / Vanilla / …
}

public static class ModTargetContextResolver
{
    public static ModTargetContext Resolve(
        string minecraftDirectory,
        string instanceId,
        string? instanceName = null,
        string? modsDirectory = null,
        string? gameVersion = null,
        ModLoaderKind? loader = null);

    public static ModTargetContext ResolveFromInstanceDirectory(
        string instanceDirectory,
        string? minecraftDirectory = null,
        string? instanceName = null,
        string? modsDirectory = null,
        string? gameVersion = null,
        ModLoaderKind? loader = null);
}

public static class ModLoaderNames
{
    public static string DisplayName(ModLoaderKind loader);
    public static string Key(ModLoaderKind loader);
    public static IReadOnlyList<string> CompatibleModLoaderKeys(ModLoaderKind target);
    public static string NormalizeKey(string? loader);
    public static string DisplayKey(string? key);
    public static bool IsLoaderCompatible(ModLoaderKind target, string? candidateLoaderKey);
}
```

`Resolve` 解析顺序（全部 try/catch，不抛异常）：

1. 读 `<minecraftDirectory>/versions/<instanceId>/<instanceId>.json`，沿 `inheritsFrom` 向上最多 16 层，遇到环 / 缺失 / 损坏即停。
2. 游戏版本：链上第一个 `clientVersion` → 否则根版本 `id` 里的 `1.x[.y]` → 否则实例 ID / 名称里的 `1.x[.y]`（如 `1.21.4-fabric`、`1.20.1-forge`；`fabric-loader-0.16.0-1.20.1` 取 `1.20.1`，不误取加载器版本）。都找不到返回空串。
3. 加载器：先看链上所有版本 JSON 原始文本：LegacyFabric / Cleanroom / LiteLoader / Quilt（org.quiltmc、quilt-loader…）/ Fabric（net.fabricmc、fabric-loader…）/ NeoForge（net.neoforged、neoforge）/ Forge（net.minecraftforge、minecraftforge）/ OptiFine；JSON 没有任何加载器线索时，再看实例 ID、实例名称里的提示词（neoforge / neo-forge、forge、quilt、fabric、legacy-fabric、liteloader、cleanroom、optifine）；都没有 → `ModLoaderKind.Vanilla`。
4. `modsDirectory`：显式传入优先；否则 `versions/<id>/mods` 存在用它 → 否则 `<mc>/mods` 存在用它 → 否则 `versions/<id>` 存在按隔离路径推断 → 否则 `<mc>/mods`。**注意**：启动器关闭版本隔离时实际 mods 目录是共享 `<mc>/mods`，但若隔离目录也存在旧文件，自动推断会优先隔离目录；所以启动器应始终显式传 `modsDirectory`（当前 `CoreInstallConflictChecker` 已经这样做）。
5. 显式 `gameVersion` / `loader` 覆盖自动解析结果（空 / null 表示不覆盖）。**`loader = ModLoaderKind.Vanilla` 的特例**：它常被调用方用来表示「按实例 ID / 名称没识别出加载器」（现有启动器适配层正是如此）；此时若版本 JSON 里明确含加载器线索（`net.fabricmc`、`net.minecraftforge`、`net.neoforged`、`org.quiltmc` 等），以版本 JSON 为准，不把它误判为原版；版本 JSON 也没有线索时才按 Vanilla 处理，且不再采用 ID / 名称提示（所以显式 Vanilla 仍能压过 `1.21.4-fabric` 这类纯 ID 提示与带 fabric 字样的实例名）。非 Vanilla 的显式值始终优先于版本 JSON。若确需把带加载器线索的实例强制当原版，请直接构造 `ModTargetContext`。

`ResolveFromInstanceDirectory`：`instanceDirectory` 形如 `<mc>/versions/<id>` 时自动推出 `MinecraftDirectory = <mc>`、`InstanceId = <id>`；其它独立目录则把该目录当作游戏根并取目录名为实例 ID；目录下存在 `mods/` 时默认用它。

### 2.4 已安装模组模型与扫描器

```csharp
public sealed record ModDependency(string ModId, string VersionRange = "*");

public sealed record InstalledMod
{
    public string FileName { get; init; } = "";       // 外层 jar 文件名
    public string FilePath { get; init; } = "";
    public string ModId { get; init; } = "";
    public string Name { get; init; } = "";
    public string Version { get; init; } = "";
    public string Loader { get; init; } = "";         // fabric / quilt / forge / neoforge / ""（文件名退化）
    public string MetadataSource { get; init; } = ""; // fabric.mod.json / quilt.mod.json / mods.toml / neoforge.mods.toml / mcmod.info / fallback
    public bool IsFallback { get; init; }             // 无元数据，按文件名 / MANIFEST 推断
    public bool IsEmbedded { get; init; }             // 来自 META-INF/jars 或 META-INF/jarjar 的内嵌 jar
    public string EntryPath { get; init; } = "";      // 内嵌路径（顶层为空）
    public IReadOnlyList<string> Provides { get; init; } = [];
    public IReadOnlyList<ModDependency> Depends { get; init; } = [];     // 必需依赖
    public IReadOnlyList<ModDependency> Recommends { get; init; } = [];  // 可选 / 推荐
    public IReadOnlyList<ModDependency> Breaks { get; init; } = [];      // breaks / conflicts / incompatible / discouraged
    public string DisplayName { get; }                // Name 为空则 ModId
    public string Location { get; }                   // 文件名；内嵌条目为 "外层.jar › 内嵌路径"
}

public sealed record ModScanWarning { string FileName; string EntryName; string Reason; string Message; }
public sealed record InstalledModScanResult
{
    public string ModsDirectory { get; init; } = "";
    public IReadOnlyList<InstalledMod> Mods { get; init; } = [];       // 顶层 + 内嵌
    public IReadOnlyList<string> DisabledFiles { get; init; } = [];    // *.disabled（已忽略）
    public IReadOnlyList<ModScanWarning> Warnings { get; init; } = [];
}

public static class InstalledModScanner
{
    public static InstalledModScanResult Scan(string modsDirectory, ModScannerLimits? limits = null, CancellationToken cancellationToken = default);
}
```

**扫描规则**

- 只读 `modsDirectory` 顶层（不递归子目录）；以 `.disabled` 结尾的文件（如 `foo.jar.disabled`、`foo.disabled`）记入 `DisabledFiles` 并忽略；其它非 `.jar` 文件忽略。读不到的目录只产生 `mods-directory-unreadable` 警告；不存在的目录返回空结果且无警告。
- 文件按名称（忽略大小写）再按序数排序，结果确定。
- 单个 jar 解析顺序：`fabric.mod.json` → `quilt.mod.json` → `META-INF/neoforge.mods.toml` → `META-INF/mods.toml` → `mcmod.info`（一个 jar 可同时含多种格式，例如多加载器 jar；检测时只把与目标加载器兼容的条目当作生效）。`META-INF/MANIFEST.MF` 提供 `Implementation-Title` / `Implementation-Version`（`${file.jarVersion}` 占位符会用 manifest / 文件名版本替换）。
- 元数据缺失或全部非法：按文件名（`sodium-fabric-0.5.8+mc1.20.1.jar` → id `sodium-fabric`、版本 `0.5.8+mc1.20.1`）与 manifest（Title / Version 优先）生成 `IsFallback = true` 的占位条目；元数据非法 / 过大时额外产生 Warning。
- 内嵌 jar：`META-INF/jars/*.jar`（Fabric）、`META-INF/jarjar/*.jar`（Forge/NeoForge），最多 2 层；内嵌模组进入 `Mods`（`IsEmbedded = true`），参与依赖满足、重复 / 冲突匹配。
- 坏 jar（非 zip / 截断 / 被占用）：产生 `unreadable-jar` 警告并忽略该文件，不影响其它 jar。

**解析的元数据字段**

| 格式 | 提取 |
|---|---|
| `fabric.mod.json` | `id`、`name`、`version`、`depends`、`recommends`、`suggests`、`breaks`、`conflicts`、`provides`；区间支持字符串 / 字符串数组 / 数字 |
| `quilt.mod.json` | `quilt_loader.id`、`metadata.name`（或 `name`）、`version`、`depends`、`breaks`、`conflicts`、`recommends`、`provides`；数组项支持字符串 / `{id, versions, version, optional}` 对象，也宽容 map 写法 |
| `META-INF/mods.toml` / `neoforge.mods.toml` | `[[mods]]` 的 `modId`、`displayName`、`version`；`[[dependencies.<owner>]]` 的 `modId`、`mandatory`、`versionRange`、`side`、`type`。`side = SERVER` 的声明忽略（客户端安装）；`type = incompatible/discouraged` → Breaks；`type = optional` 或 `mandatory = false` → Recommends；其余 → Depends |
| `mcmod.info` | 数组或 `{modList:[...]}`：`modid`、`name`、`version`、`dependencies` / `requiredMods`（支持 `modid@range` 语法）→ Loader = forge，Source = mcmod.info |
| 文件名 / MANIFEST | 见上（fallback） |

**安全限额（`ModScannerLimits`，`Default` 如下；`Scan` 可传自定义用于测试）**

| 属性 | 默认 | 说明 |
|---|---|---|
| `MaxEntriesPerJar` | 20000 | zip 条目数超过即整包忽略（`too-many-entries`） |
| `MaxMetadataEntryBytes` | 4 MiB | 单个元数据条目解压后上限（`metadata-too-large`） |
| `MaxManifestBytes` | 256 KiB | MANIFEST 解压后上限（`manifest-too-large`） |
| `MaxMetadataBytesPerJar` | 16 MiB | 单 jar 元数据合计上限（`metadata-budget-exceeded`） |
| `MaxNestedJarsPerJar` | 32 | 单 jar 内嵌 jar 数量上限（`nested-limit`） |
| `MaxNestedJarBytes` | 32 MiB | 单个内嵌 jar 字节上限（`nested-too-large`） |
| `MaxTotalNestedBytesPerJar` | 128 MiB | 单 jar 内嵌 jar 合计字节上限（`nested-budget-exceeded`） |
| `MaxNestingDepth` | 2 | 内嵌递归深度 |

所有读取都是「先看 central directory 声明的长度，再用有界读取实际计数」：元数据 / 嵌套流最多读到上限 +1 字节即中止，不信任 zip 头，不会被压缩炸弹拖垮。`ModScanWarning.Reason` 取值：`unreadable-jar`、`too-many-entries`、`metadata-too-large`、`manifest-too-large`、`metadata-budget-exceeded`、`metadata-read-failed`、`invalid-metadata`、`nested-limit`、`nested-too-large`、`nested-budget-exceeded`、`nested-unreadable`、`mods-directory-unreadable`。

### 2.5 `ModConflictCheckRequest`

```csharp
public sealed record ModConflictCheckRequest
{
    public ModTargetContext Target { get; init; } = new();
    public ModInstallCandidate Candidate { get; init; } = new();
    public IReadOnlyList<ModInstallCandidate> AdditionalCandidates { get; init; } = [];
}
```

- `Candidate` 是主候选（始终参与检测，即使字段为空）。
- `AdditionalCandidates` 是同批一起安装的其它候选（通常为依赖）。空候选条目被忽略；与主候选 / 先前条目「同一项目且同一 VersionId」（或同一本地文件 / 同 slug+版本）的条目自动去重。
- `Target.ModsDirectory` 为空 / 不存在：视为没有已安装模组（仍会做候选自身检查）。
- `Target.GameVersion` 为空：跳过游戏版本检查；`Target.Loader == Vanilla`：任何候选都会报 `LoaderMismatch`（原版不能装模组）。

### 2.6 `ModConflictIssue`、`ModConflictCode`、`MissingRequiredDependency`

```csharp
public enum ModConflictSeverity { Error = 0, Warning = 1, Info = 2 }

public enum ModConflictCode
{
    LoaderMismatch = 0,            // Error
    GameVersionMismatch = 1,       // Error
    IncompatibleMod = 2,           // Error
    ModIdCollision = 3,            // Error
    MissingRequiredDependency = 4, // Error
    DependencyVersionMismatch = 5, // Error
    DuplicateMod = 6,              // Warning
    CandidateJarUnreadable = 7,    // Warning
    MalformedModFile = 8,          // Warning
    OptionalDependencyMissing = 9, // Info
}

public sealed record ModConflictIssue
{
    public ModConflictCode Code { get; init; }
    public ModConflictSeverity Severity { get; init; }
    public string Message { get; init; } = "";             // 完整中文文案，可直接展示
    public string CandidateProjectId { get; init; } = "";  // 所属 / 引发的待安装候选（主候选或同批依赖）
    public string RelatedProjectId { get; init; } = "";    // 另一个候选 / 不兼容依赖 / 缺失前置的项目 ID
    public string InstalledModId { get; init; } = "";      // 相关已安装 / 缺失模组的 mod id
    public string InstalledFileName { get; init; } = "";   // 相关已安装 jar 文件名
    public IReadOnlyList<string> Files { get; init; } = [];// 涉及的已安装文件列表
}

public sealed record MissingRequiredDependency
{
    public string ProjectId { get; init; } = "";
    public string VersionId { get; init; } = "";
    public string Title { get; init; } = "";       // 展示名；完全未知时退回文件名 / Slug / ModId / ProjectId / VersionId
    public string Slug { get; init; } = "";
    public string ModId { get; init; } = "";
    public string VersionRange { get; init; } = ""; // 空串或用「；」连接的多条要求
    public IReadOnlyList<string> RequiredBy { get; init; } = [];            // 依赖它的候选展示名
    public IReadOnlyList<string> RequiredByProjectIds { get; init; } = [];
    public bool AutoInstallable { get; }           // ProjectId 或 VersionId 至少一个非空
}
```

`Code ↔ Severity` 固定对应（上表注释）。`Message` 是给用户看的完整中文句子（如 `缺少必需的前置模组「Fabric API」（要求版本：>=0.90.0）（项目 P7dR8mSH，版本 v-fapi），安装「Sodium Extra」前需要先安装它；可在安装时自动下载安装。`）；`ModConflictIssue` 其余字段是给 UI 做跳转 / 关联的结构化线索，可为空。

**各 Code 的语义与严重级别**

| Code | 级别 | 何时产生 | 处理建议 |
|---|---|---|---|
| `LoaderMismatch` | Error | 候选 `Loaders` 没有任何一个被目标加载器接受；或候选本地 jar 元数据只适配其它加载器；或目标为 Vanilla（原版不能装模组）。候选完全无加载器线索时跳过，不误报 | 换适配加载器的版本 / 实例 |
| `GameVersionMismatch` | Error | 候选 `GameVersions` 非空且不包含目标版本（支持 `1.21.x`、`1.21.*`、`*`）；或列表为空但本地元数据 `minecraft` 依赖的版本范围明确不匹配 | 换适配游戏版本的模组 |
| `IncompatibleMod` | Error | 双向：① 已安装 / 同批候选的 `Breaks`（Fabric breaks/conflicts、Quilt breaks/conflicts、Forge incompatible/discouraged）命中待安装候选（按 mod id / slug / provides / 内嵌 id / 文件名推断 id，并尽量比较版本范围）；② 待安装候选的本地 `Breaks` 命中已安装 / 同批候选（比较双方版本范围）；③ 候选 `Dependencies` 中 `Kind = Incompatible` 命中已安装 / 同批候选。同一对模组只报一条（去重）。范围 / 版本无法判断时保守地按可能冲突处理 | 二选一，或换兼容版本 |
| `ModIdCollision` | Error | 不同模组声明同一个 mod id：已安装模组 id ∈ 候选的（显式 / 本地声明的 id、slug、文件名推断 id），但既不是 slug 同名、也不是名称相同（即不是同一个模组）；或同批两个不同项目声明同一 id | 不能同时安装；需替换 / 移除 |
| `MissingRequiredDependency` | Error | 候选（或同批候选）的必需依赖（`Dependencies` Kind=Required，或本地元数据 Depends，排除 `minecraft` / `java` / 各加载器自身 id / 自身声明 id）既不在生效的已安装模组（含内嵌 / Provides）里，也不在批次里（候选自身内嵌 / Provides 可满足自己） | 进入 `MissingRequiredDependencies`；可自动安装的按 ProjectId/VersionId 解析并安装后重查 / 作为 `AdditionalCandidates` 重查 |
| `DependencyVersionMismatch` | Error | 必需依赖已存在（已安装或同批），但元数据给出的版本范围（本地 Depends 或 `ModInstallDependency.VersionRange`）明确不满足现有版本；因版本 / 区间无法解析而不确定时不报 | 升级 / 降级前置或换模组版本 |
| `DuplicateMod` | Warning | 同一个模组已安装（同 mod id 且 slug 同名 / 名称相同 / 文件名推断同名）：同版本给出「已安装相同版本，无需重复安装」，不同版本提示两个版本并存的重复 ID 风险；同批同项目多版本、或同批不同项目但同 slug / 同名 / 同文件名推断重复，也归此类 | 弹窗确认：仍然安装 / 取消；可提示先移除旧版本 |
| `CandidateJarUnreadable` | Warning | 候选本地 jar 不存在、非 zip、元数据非法 / 过大；已退化按版本信息检查 | 确认文件后仍可继续 |
| `MalformedModFile` | Warning | 已安装的 jar 损坏 / 元数据非法 / 超出安全限额（扫描 Warning 透传）；其余 jar 继续检测 | 提示用户修复，不阻断候选安装 |
| `OptionalDependencyMissing` | Info | 候选的可选 / 推荐依赖（`Dependencies` Kind=Optional，或本地元数据 Recommends / suggests / Forge mandatory=false / optional）未安装且不在批次中 | 仅提示，不影响安装 |

### 2.7 `ModConflictReport` 与判定

```csharp
public sealed record ModConflictReport
{
    public ModTargetContext Target { get; init; } = new();
    public ModInstallCandidate Candidate { get; init; } = new();                   // 请求里的主候选
    public IReadOnlyList<ModInstallCandidate> Batch { get; init; } = [];           // 主候选 + 去重后的 AdditionalCandidates
    public IReadOnlyList<ModConflictIssue> Errors { get; init; } = [];             // 按 (Code, Message) 排序，确定
    public IReadOnlyList<ModConflictIssue> Warnings { get; init; } = [];
    public IReadOnlyList<ModConflictIssue> Infos { get; init; } = [];
    public IReadOnlyList<MissingRequiredDependency> MissingRequiredDependencies { get; init; } = []; // 按 (Title, ProjectId) 排序
    public IReadOnlyList<InstalledMod> InstalledMods { get; init; } = [];          // 扫描快照：顶层 + 内嵌，不含 *.disabled / 坏到无法读取的 jar

    public bool HasErrors { get; }                    // Errors.Count > 0
    public bool HasWarnings { get; }                  // Warnings.Count > 0
    public bool HasMissingRequiredDependencies { get; } // MissingRequiredDependencies.Count > 0

    public bool CanInstall { get; }                   // Errors.Count == 0
    public bool RequiresConfirmation { get; }         // Errors.Count > 0 || Warnings.Count > 0
    public bool IsClean { get; }                      // Errors.Count == 0 && Warnings.Count == 0（允许有 Info）
    public bool CanAutoInstallMissingDependencies { get; } // 存在 AutoInstallable 的缺失必需前置
}
```

**便捷标志判定表**

| 报告内容 | Errors | Warnings | Infos | Missing | `CanInstall` | `RequiresConfirmation` | `IsClean` | 建议 UI |
|---|---|---|---|---|---|---|---|---|
| 完全干净 | 0 | 0 | 0 | 0 | true | false | true | 直接安装 |
| 仅可选前置提示 | 0 | 0 | >0 | 0 | true | false | true | 直接安装（可顺带展示 Info） |
| 仅警告（已安装重复 / 坏 jar 等） | 0 | >0 | 任意 | 0 | true | **true** | false | 弹窗：「仍然安装 / 取消」 |
| 有 Error（缺失前置、冲突、不匹配…） | >0 | 任意 | 任意 | 任意 | **false** | **true** | false | 弹窗列出错误；默认不安装。若 `MissingRequiredDependencies` 全部 `AutoInstallable` 且没有其它 Error，可提供「自动安装依赖」；若产品允许强制覆盖 Error，可仍提供「仍然安装」作为显式覆盖 |

`RequiresConfirmation` 表示「需要用户看到并拍板」（Warning 或 Error）；`CanInstall` 表示「没有阻断性 Error，可以安装（Warning 只是需要确认）」。当前启动器适配层不使用这两个标志，而是直接按 `Errors/Warnings/Infos/MissingDependencies` 渲染；两种方式等价：`needsOverlay = HasErrors || HasWarnings || HasMissingRequiredDependencies`。

**「仍然安装 / 取消 / 自动安装依赖」实现提示**

- 仍然安装：Warning 可直接继续；Error 是否允许覆盖由产品决定（`CanInstall == false` 即存在 Error）。本库不做硬性「不可覆盖」开关，只给级别与文案。
- 取消：中止下载 / 安装。
- 自动安装依赖：遍历 `report.MissingRequiredDependencies.Where(d => d.AutoInstallable)`，用 `ProjectId` / `VersionId` 通过 Modrinth 接口解析具体版本（`VersionId` 已知可直接取版本；只有 `ProjectId` 时选目标 `GameVersion` + `Loader` 兼容的最新版），下载后二选一：① 装完再重查；② 作为 `AdditionalCandidates` 再调用一次 `CheckAsync`，确认干净（`CanInstall` 且无缺失）后再真正安装。本库不联网，不负责解析 / 下载。
- 若缺失前置不可自动安装（`AutoInstallable == false`，例如本地元数据只给了 mod id）：提示用户手动安装后重试。
## 3. 检测流程（`ModConflictChecker.Check`）

1. 归一化批次：主候选 + 去重的 `AdditionalCandidates`；若候选有 `LocalJarPath`，只读解析其 jar（真实 mod id、依赖、breaks、元数据加载器、版本；内嵌模块视为自身可提供）。本地文件缺失 / 损坏 → Warning `CandidateJarUnreadable`，继续。
2. 扫描 `Target.ModsDirectory`；扫描 Warning 透传为 `MalformedModFile` Warning。`InstalledMods` 保存完整快照。
3. 选择「生效的已安装模组」参与冲突 / 重复 / 依赖判断：目标加载器为 Fabric / Quilt / Forge / NeoForge 时，只取 `Loader` 为空的退化条目或与目标兼容的条目（Fabric → fabric；Quilt → quilt + fabric；Forge → forge；NeoForge → neoforge；Forge 模组在 NeoForge 实例上不生效，反之亦然）；目标为 Vanilla 等其它加载器时不过滤（便于给出完整的重复 / 冲突提示，候选仍会先报 LoaderMismatch）。
4. 每个候选：加载器检查、游戏版本检查（见 2.6）。
5. 候选 × 生效已安装：`DuplicateMod` / `ModIdCollision`。
6. 批次内两两：同项目多版本 → `DuplicateMod` Warning；不同项目共享 id → 按 slug / 名称 / 文件名推断判断「同模组重复」Warning 或 `ModIdCollision` Error。
7. 不兼容双向检查（已安装 / 同批 → 候选；候选 → 已安装 / 同批），按无序模组对去重。
8. 依赖检查（必需 / 可选 / 版本范围），缺失聚合见下。
9. 汇总排序输出。确定性：相同输入结果逐字段一致（测试覆盖）；扫描 / 收集顺序固定（jar 文件名排序、候选按批次顺序、依赖按声明顺序），最终 Errors / Warnings / Infos 按 `(Code, Message)` 排序，`MissingRequiredDependencies` 按 `(Title, ProjectId)` 排序。

**缺失前置聚合**：同一个缺失依赖可能同时来自 Modrinth 依赖列表（ProjectId/VersionId/Title）和候选本地元数据（ModId + 版本范围）；按共享 token（ProjectId、VersionId、规范化 ModId/Slug、规范化 Title、文件名推断 id）合并成一条 `MissingRequiredDependency`，`RequiredBy` 收集所有依赖它的候选，`VersionRange` 用「；」连接多条要求；`ProjectId` / `VersionId` / `Title` 取任一来源提供的非空值（真实 `Title` 优先于 ID 兜底）。`Errors` 中对应每个缺失前置各一条 `MissingRequiredDependency` 问题（`RelatedProjectId = ProjectId`）。

**版本范围（best effort）**：复用 `MofuCore.Tools.ModVersion` / `ModVersionRange`（与「实例体检」同一套实现）：支持 Fabric/Quilt 谓词（`>=`、`~`、`^`、`x/*`、空格 AND、`||` OR）与 Forge/NeoForge Maven 区间（`[1.20,1.21)`、`[1.0]`、并集）；同时宽容 `mc1.20.1-0.5.8`、`v0.5.8+mc1.20.1` 这类混写版本号（取尾部数字版本）。区间或版本无法解析时：依赖版本检查按「满足」处理（不误报）；不兼容声明的版本范围按「可能冲突」保守处理。

**`CheckAsync`**：`ArgumentNullException.ThrowIfNull(request)` 同步校验后 `Task.Run(() => Check(request, token), token)`；已取消的 token 返回取消任务（`await` 抛 `OperationCanceledException`）；扫描与候选解析期间会响应取消。`Check` 为同步等价入口（测试 / 已在后台线程时可用）。

## 4. 匹配启发式与已知限制

### 4.1 模组身份（归一化：小写、仅保留字母数字；`fabric-api`、`fabric_api`、`Fabric API` 归一后相同）

- **候选的 ID 集合**：`ModId`（显式）+ 本地 jar 顶层模组声明的 id + `Slug`（别名）+ 从 `FileName` 推断的 id（别名）；本地 jar 内嵌模块 id 与各模组 `Provides` 作为「自身已提供」。
- **候选展示名集合**：`Title` + 本地 jar 模组 `Name`。
- **已安装模组身份**：`ModId` + `Provides`（依赖满足 / 被 breaks 命中用）；重复 / 冲突只看 `ModId`。
- **已安装 jar 没有 Modrinth ProjectId**：标准 jar 元数据不携带项目 ID，扫描结果也没有 `ProjectId`。因此：
  - 重复 / 冲突：候选 `Slug` / `ModId` / 本地 mod id / 文件名推断 id ↔ 已安装 `ModId`；同模组判定还看 `Slug` 与已安装 id 同名、`Title` / 本地 Name 与已安装 `Name` 同名（归一化）、或文件名推断 id 命中已安装 id。否则同一 id 视为不同模组 → `ModIdCollision` Error。
  - 依赖 / 不兼容声明：`ModInstallDependency` 的 `ProjectId` 只能匹配**批次内**同项目候选（以及 `VersionId` 精确匹配）；匹配已安装模组必须靠 `ModId` / `Slug` / `Title` / `FileName`（或本地元数据的 `Breaks`）。
  - **建议**：调用方构建 `ModInstallDependency` 时尽量补 `Slug` / `Title` / `ModId`；候选已下载则传 `LocalJarPath`；批量预解析依赖时传 `AdditionalCandidates`（带 `ProjectId` / `Slug` / `Title` / `VersionName` / `GameVersions` / `Loaders`）。只给 `ProjectId` 的依赖对已安装 jar 无法判定 → 会保守地当作缺失（可自动安装）；只给 `ProjectId` 的 incompatible 声明对已安装 jar 不会被识别。

### 4.2 从文件名推断 ID（`DeriveIdsFromFileName`，仅作匹配线索）

`sodium-fabric-0.6.1+mc1.21.4.jar` → `sodium-fabric`、`sodium`；`fabric-api-0.92.2+1.21.4.jar` → `fabric-api`；`jei-1.21.1-forge-19.21.0.247.jar` → `jei`；`cloth-config-15.0.140+fabric.jar` → `cloth-config`；`architectury-13.0.8-fabric.jar` → `architectury`；`mc1.20.1-sodium-0.5.8.jar` → `mc1.20.1-sodium`、`sodium`。用于：依赖 `FileName` 匹配已安装 / 批内候选、候选 `FileName` 的重复 / 冲突匹配、缺失前置的 `Title` 兜底（如未给 Title/Slug 时 `fabric-api-0.92.2+1.21.4.jar` → Title `fabric-api`）。它不会替代 jar 元数据里的真实 ID；构造不规范的第三方文件名可能推不出正确 id（此时请显式传 `ModId` / `Slug` / `Title` 或 `LocalJarPath`）。

### 4.3 其它约定 / 限制

- 已安装模组之间的既有冲突、已安装模组自己的缺失前置不在本检测范围（那是「实例体检」`InstanceHealthInspector` 的职责）；本检测只报与待安装候选（主候选或同批依赖）相关的问题。
- Forge/NeoForge `side = SERVER` 的依赖 / 不兼容声明被忽略（按客户端安装处理）；`discouraged` 与 `incompatible` 同样进入 `Breaks`。
- 候选游戏版本列表优先于本地元数据 `minecraft` 区间：列表非空时只用列表判断；列表为空才回退元数据区间（避免两个来源矛盾时重复报错）。
- 加载器：Quilt 目标接受 `quilt`、`fabric` 候选；其它加载器只接受同名生态（Fabric / Forge / NeoForge 互不通用）；候选完全无加载器线索（`Loaders` 空且无本地元数据）时跳过加载器检查，而不是误报。
- 非 `mods/*.jar` 的模组加载位置（如 Forge 旧版 `mods/1.12.2/` 子目录、版本隔离关闭时的共享目录）不会被递归扫描；调用方负责传入实际加载的 mods 目录。
- `LocalJarPath` 的扫描沿用默认 `ModScannerLimits`；单测可通过 `InstalledModScanner.Scan(mods, limits)` 传自定义限额验证拦截。
- 不解析 jar 内字节码 / mixin / 访问转换器；不做启发式「已知不兼容列表」；不联网查询 Modrinth 的 `incompatible` 关系（只使用调用方传入的依赖 / 候选元数据）。
- 性能：单次检测只扫描 `mods/` 顶层 jar 的元数据条目（不读类文件）；内嵌 jar 最多读配置上限字节。典型实例（<100 个 jar）毫秒级；测试中 60 个用例约 2–6 秒（含真实 zip 构造）。

## 5. 测试与验证

```bash
dotnet build MofuCore/MofuCore.csproj -c Debug --no-restore
dotnet test tests/MofuCore.Tests/MofuCore.Tests.csproj -c Debug --no-restore --filter "FullyQualifiedName~ModConflict"
```

| 测试文件 | 覆盖 |
|---|---|
| `ModConflictCheckerTests.cs` | 干净安装；同版本 / 不同版本重复（Warning + `CanInstall`/`RequiresConfirmation` 真值表）；不同模组同 id 冲突（Error）；候选 breaks 已安装（含范围不匹配不报）；已安装 breaks 候选（含范围不匹配不报）；Modrinth `incompatible` 依赖指向已安装；缺失必需前置聚合（本地元数据 + Modrinth 依赖合并、AutoInstallable、仅 mod id 不可自动安装）；批次满足缺失；批次传递依赖；批次内本地 breaks / Modrinth incompatible；批次同项目多版本 Warning、跨项目同 id Error、相同条目去重；可选 / 推荐缺失仅 Info、已安装 / 批次满足可选不报 |
| `ModConflictMetadataTests.cs` | Fabric→Forge / Forge→Fabric / Quilt→Fabric 加载器不匹配、Vanilla、无线索跳过、本地 jar 元数据不匹配、Quilt 接受 Fabric；游戏版本列表不匹配 / 通配符 / 元数据 minecraft 区间；已安装 / 批次 / Modrinth 依赖范围不匹配；Forge mods.toml（incompatible、required、optional、mandatory=false、side=SERVER、forge/minecraft 跳过）；NeoForge neoforge.mods.toml；Quilt quilt.mod.json；legacy mcmod.info；文件名 / MANIFEST 退化；内嵌 jar（候选自满足、已安装内嵌满足依赖）；UI 风格仅 ProjectId/VersionId/Kind/FileName 依赖匹配；坏 jar / 坏元数据 / 缺失本地候选文件仅 Warning；`*.disabled` 忽略；`CheckAsync` 确定性、取消、null 参数 |
| `ModConflictScannerTests.cs` | 缺失 / 空目录；条目数超限（自定义限额）；默认 4 MiB 元数据超限拦截（4 MiB+ 空白 + 正常 JSON → 拒绝并退化）；自定义元数据上限；内嵌 jar 数量 / 大小 / 深度限额；非 jar 与 `*.disabled` 忽略、确定性排序、坏 jar 隔离；扫描 Warning 透传到报告 |
| `ModConflictTargetContextTests.cs` | Fabric / Forge / NeoForge / Quilt 版本 JSON 与 `inheritsFrom` 链；隔离 / 共享 mods 目录推断与显式 `modsDirectory` 优先；实例 ID / 名称提示回退；无加载器线索的 JSON 回退到提示；显式覆盖（含 Vanilla 覆盖不遮蔽版本 JSON 加载器线索的特例）；损坏 / 成环 / 缺父版本 JSON 容忍；`ResolveFromInstanceDirectory`；解析结果直接喂给 `CheckAsync` |

本次实现时实测（2026-12-26，Windows / .NET SDK 11 / net10.0）：

- `dotnet build MofuCore/MofuCore.csproj -c Debug --no-restore`：成功，0 警告 0 错误。
- `--filter "FullyQualifiedName~ModConflict"`：**60 通过 / 0 失败 / 0 跳过**。
- 全量 `MofuCore.Tests`：**745 通过 / 0 失败 / 0 跳过**（最终一次运行时的总计；含本目录 60 个与其它队友并行新增的测试；较早一次全量运行时其它队友的 `DependencyGraphTests` 有 2 个临时目录相关失败，随后由对应负责人修复，最终全量已通过）。
- `dotnet build Mofumofu.Launcher/Mofumofu.Launcher.csproj -c Debug --no-restore`：**成功，0 警告 0 错误**；现有适配层 `CoreInstallConflictChecker` / `ModConflictReportMapper` 与本契约的类型 / 成员一致，整包可编译。

## 6. 后续可选增强

- 已安装模组 ProjectId 映射：若未来在 mods 目录旁维护 Modrinth 项目 ID 侧表，可传给候选依赖直接按 ProjectId 匹配已安装模组，替代文件名 / 标题启发式。
- 版本区间语义目前限于 `ModVersionRange`（Fabric 谓词 + Maven 区间）；如需支持更多 Modrinth 语义（如 `1.20.1 - 1.20.4` 空格区间、预发布标签细节），在共享的 `MofuCore.Tools` 实现中扩展并补测试即可，本库自动受益。
- 安装器若下载到临时文件，把 `LocalJarPath` 传入预检，可用 jar 内真实 `depends` / `breaks` 做最终校验（当前 UI 适配层未传）。
