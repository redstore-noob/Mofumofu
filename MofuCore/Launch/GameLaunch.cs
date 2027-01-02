using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MofuCore.Account;
using MofuCore.Config;
using MofuCore.Java;
using MofuCore.Log;
using LibraryResolver = MofuCore.Download.Minecraft.LibraryResolver;
using MinecraftDownload = MofuCore.Download.Minecraft.MinecraftDownload;
using ResolvedLibraries = MofuCore.Download.Minecraft.ResolvedLibraries;

namespace MofuCore.Launch;

public class GameLaunch
{
    public static GameLaunch Shared { get; } = new();

    private static readonly Regex OfflineUsernamePattern = new(@"^[A-Za-z0-9_]{1,16}$", RegexOptions.Compiled);

    // JVM 会自动读取这些环境变量并追加参数，可绕过 JVM 参数白名单注入 agent（如 -javaagent:）
    private static readonly HashSet<string> ForbiddenEnvironmentVariableNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "JAVA_TOOL_OPTIONS", "_JAVA_OPTIONS", "JDK_JAVA_OPTIONS", "JAVA_OPTIONS", "IBM_JAVA_OPTIONS",
    };

    private readonly object _gate = new();
    private readonly VersionLoader _profileLoader = new();
    private readonly LibraryResolver _libraryResolver = new();
    private readonly MinecraftArgumentBuilder _argumentBuilder = new();
    private readonly JavaRuntimeLocator _javaLocator = new();

    private MinecraftLaunchResult? _current;

    // 原子启动闸门：同一时刻只允许一个 LaunchAsync 进入"拉起 Java 进程"的临界区，
    // 避免两个并发启动都通过 IsGameRunning 检查后各拉起一个进程、后者覆盖 _current。
    private int _launchInProgress;

    public MinecraftLaunchResult? Current
    {
        get
        {
            lock (_gate)
            {
                return _current is { IsRunning: true } ? _current : null;
            }
        }
    }

    public bool IsGameRunning => Current is not null;

    public async Task<MinecraftLaunchResult> LaunchAsync(
        MinecraftLaunchOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.VersionId = VersionLoader.ValidateVersionId(options.VersionId);
        if (IsGameRunning)
        {
            throw new MinecraftLaunchException("游戏已经在运行。");
        }

        string minecraftDirectory = NormalizeDirectory(options.MinecraftDirectory,
            "Minecraft 目录不存在：");
        string gameDirectory = string.IsNullOrWhiteSpace(options.GameDirectory)
            ? ResolveDefaultGameDirectory(minecraftDirectory, options.VersionId)
            : NormalizeDirectory(options.GameDirectory, "实例游戏目录不存在：");

        SemaphoreSlim instanceLock = MofuCore.Download.Minecraft.InstanceUpdate.GetInstanceLock(
            minecraftDirectory, options.VersionId);
        if (!await instanceLock.WaitAsync(TimeSpan.Zero, cancellationToken).ConfigureAwait(false))
        {
            throw new MinecraftLaunchException("该实例正在更新，请等待更新完成后再启动。");
        }

        FileStream? processLock = null;
        bool gateAcquired = false;
        try
        {
            if (Interlocked.CompareExchange(ref _launchInProgress, 1, 0) != 0)
            {
                throw new MinecraftLaunchException("游戏已经在运行或正在启动中。");
            }
            gateAcquired = true;

            string lockPath = MofuCore.Download.Minecraft.InstanceUpdate.GetCrossProcessLockPath(
                minecraftDirectory, "instance:" + options.VersionId.Trim());
            processLock = await MofuCore.Download.Minecraft.InstanceUpdate.AcquireCrossProcessLockAsync(
                lockPath, false, cancellationToken).ConfigureAwait(false);
            if (processLock is null)
            {
                throw new MinecraftLaunchException("该实例正在另一个启动器进程中运行或更新。");
            }

            await Task.Yield();

            if (options.Account is null)
            {
                // 账号由调用方解析（正版 / 皮肤站 / 离线）；缺账号时给可读报错，
                // 否则参数装配处会抛一个毫无指向性的 NullReferenceException
                throw new MinecraftLaunchException("未选择账号：请先在启动器的「账户」页登录或添加账号。");
            }

            if (options.Account is MicrosoftLaunchAccount microsoft && microsoft.IsExpired)
            {
                throw new MinecraftLaunchException("正版账号的访问令牌已过期，请先通过认证器刷新或重新登录。");
            }

            if (options.MinimumMemoryMb <= 0 || options.MaximumMemoryMb < options.MinimumMemoryMb)
            {
                throw new MinecraftLaunchException("内存设置无效：最大内存必须大于等于最小内存。");
            }

            // 损坏的模组 JAR 会让 Fabric/Forge 在加载阶段直接崩在加载屏（例如占位文件 "demo mod placeholder"）。
            // 启动前只读校验 ZIP 结构，把无法读取的文件原样重命名为 .disabled 保留，避免用户卡在加载失败。
            MofuCore.Mods.CorruptModQuarantine.Quarantine(gameDirectory, options.LogCallback);

            options.LogCallback?.Invoke("正在解析版本、依赖库与 Java 运行时。");
            MinecraftDownload? launchDownload = null;
            if (YamlRead.VerifyFilesBeforeLaunch)
            {
                launchDownload = new MinecraftDownload(minecraftDirectory);
                // 本地版本 JSON 被写坏 / 篡改（占位下载地址、全零 SHA-1、损坏 JSON）时先自愈：
                // 只从官方清单 / Fabric·Quilt Meta 重建，绝不信任本地文件里的任意下载主机。
                // 必须在继承链补全与 VersionLoader 读取之前完成，否则启动会卡在补全阶段的允许列表校验上。
                VersionMetadataRepairResult metadataRepair = await VersionMetadataRepair.RepairAsync(
                    minecraftDirectory, options.VersionId, options.LogCallback, cancellationToken).ConfigureAwait(false);
                if (metadataRepair.Repaired)
                {
                    options.LogCallback?.Invoke(metadataRepair.Summary);
                }
                // 继承链上的父版本 JSON 缺失时，必须在 VersionLoader 读取之前补回；
                // 否则连补全阶段都无法进入。
                int restoredConfigs = await launchDownload.EnsureVersionChainJsonAsync(
                    options.VersionId, new LogProgress(options.LogCallback), cancellationToken).ConfigureAwait(false);
                if (restoredConfigs > 0)
                {
                    options.LogCallback?.Invoke($"启动前已补全 {restoredConfigs} 个缺失的版本配置。");
                }
            }

            LaunchProfile profile = await _profileLoader
                .LoadAsync(minecraftDirectory, options.VersionId, cancellationToken).ConfigureAwait(false);
            // has_custom_resolution 必须按真实游戏版本判断：1.6/13w25a 之前没有 --width/--height，
            // 不能只看窗口尺寸（HMCL DefaultLauncher.getFeatures 同款条件）。
            Dictionary<string, bool> features = MinecraftRuleEvaluator.CreateDefaultFeatures(
                options.WindowWidth > 0 && options.WindowHeight > 0 &&
                MinecraftVersionRules.SupportsCustomResolution(MinecraftVersionRules.ResolveGameVersion(profile)));

            // 库去重 / 旧坐标淘汰 / tweaker 修复 / log4j-patch 清理（HMCL LaunchManifestNormalizer）。
            // 必须在下载器补全与 LibraryResolver 之前完成，后续按规范化后的库清单解析 classpath。
            profile = LaunchManifestNormalizer.RepairForLaunch(profile, features);

            // Forge + OptiFine 的 transformer discovery service 与 HMCL 一样内置；规范化清单已包含库坐标，
            // 必须在 LibraryResolver 校验 classpath 前写到 libraries，否则新装环境会报缺少该依赖。
            await LaunchTransformerDiscoveryService.EnsureExtractedAsync(profile, options.LogCallback, cancellationToken)
                .ConfigureAwait(false);

            if (launchDownload is not null)
            {
                int repaired = await launchDownload.RepairMissingLaunchFilesAsync(
                    options.VersionId,
                    profile.ClientJarVersionId,
                    features,
                    new LogProgress(options.LogCallback),
                    cancellationToken).ConfigureAwait(false);
                if (repaired > 0)
                {
                    options.LogCallback?.Invoke($"启动前已补全 {repaired} 个缺失的依赖文件。");
                }
            }

            // 1.10 及更早的索引带 virtual / map_to_resources：启动前把已下载的对象按资源名铺到
            // assets/virtual/<id>/ 和（map_to_resources 时）游戏目录/resources/（HMCL reconstructAssets）。
            string gameAssetsDirectory = LegacyAssets.Resolve(
                Path.Combine(minecraftDirectory, "assets"), profile.AssetsId, gameDirectory, options.LogCallback);

            ResolvedLibraries resolved = await _libraryResolver
                .ResolveAsync(profile, minecraftDirectory, features, cancellationToken).ConfigureAwait(false);
            // 少数清单把 java.library.path 指向 natives_directory 下的子目录，原生库要解压到同一位置。
            string? nativeExtractionSubdirectory = LegacyNativePath.GetNativeExtractionSubdirectory(profile);
            string nativeDirectory = await _libraryResolver
                .ExtractNativesAsync(profile.Id, resolved.Natives, minecraftDirectory, cancellationToken,
                    nativeExtractionSubdirectory)
                .ConfigureAwait(false);
            // LWJGL 3.4（26.3 等新清单）会把原生库解压到 natives_directory/lwjgl 或游戏目录 .lwjgl，
            // 复用已存在文件前会检查可写性；在受限 ACL / 非交互令牌下该检查为 false，导致第二次启动
            // 找不到 lwjgl.dll。每次启动前清掉这两处纯缓存目录，让 LWJGL 重新解压即可稳定启动。
            ResetLwjglExtractionCaches(nativeDirectory, gameDirectory, minecraftDirectory, profile.Id, options.LogCallback);

            try
            {
                int? requiredJavaMajorVersion = JavaCompatibility.GetMinimumJavaMajor(profile)
                    ?? profile.RequiredJavaMajorVersion;
                int? maximumJavaMajorVersion = JavaCompatibility.GetMaximumJavaMajor(profile);
                string javaExecutable = await ResolveJavaExecutableAsync(
                    options, minecraftDirectory, requiredJavaMajorVersion, maximumJavaMajorVersion,
                    cancellationToken).ConfigureAwait(false);

                // 实际选中的 Java 的版本/位数/物理内存用于分档 JVM 调优；探测失败不阻塞启动。
                LaunchJvmRuntimeInfo jvmRuntime = await LaunchJvmRuntimeInfo.DetectAsync(
                    javaExecutable, requiredJavaMajorVersion, cancellationToken).ConfigureAwait(false);
                // 自动内存按实际选中的 JVM 收口：32 位运行时的地址空间容不下桌面默认的 4 GiB 堆。
                // 手动值保持不变，且必须在下面的参数装配和分档 JVM 调优之前应用。
                MemoryAllocation.ApplyRuntimeLimits(options, jvmRuntime);

                // 1.7+ 使用启动器内嵌的 log4j2 配置（写到实例目录），不再信任版本 JSON 里的
                // logging.client.argument，同时保留 4 个安全 -D 属性兜底。
                string? log4jConfigurationPath = LaunchLog4jConfig.EnsureConfigurationFile(
                    profile, gameDirectory, options.LogCallback);

                IReadOnlyList<string> additionalJvmArguments = await PrepareAccountJvmArgumentsAsync(
                    options, minecraftDirectory, cancellationToken).ConfigureAwait(false);

                // 1.19 前的 LWJGL 在 Linux/macOS 上无法可靠加载含非 ASCII 字符的原生库路径：
                // 本次启动先规划 /tmp 下的 ASCII 符号链接别名，让清单里的原生库占位符同时带上别名；
                // Build/校验通过后才创建链接，失败或退出时只删除链接本身（真实 natives 缓存继续复用）。
                string? nativeAliasPath = LegacyNativePath.NeedsAsciiAlias(
                    MinecraftVersionRules.ResolveGameVersion(profile), nativeDirectory)
                    ? LegacyNativePath.CreateAliasPath()
                    : null;
                string nativePlaceholderValue = LegacyNativePath.BuildPlaceholderValue(nativeDirectory, nativeAliasPath);
                IReadOnlyList<string> arguments = _argumentBuilder.Build(
                    profile, options, options.Account!, nativeDirectory, resolved.Classpath, profile.MainClass,
                    additionalJvmArguments, gameDirectory, gameAssetsDirectory,
                    jvmRuntime, log4jConfigurationPath, nativePlaceholderValue);
                ValidateFinalArguments(arguments);
                cancellationToken.ThrowIfCancellationRequested();
                options.LogCallback?.Invoke("启动命令：" + CrashDiagnosis.DescribeCommandLine(javaExecutable, arguments));
                if (nativeAliasPath is not null)
                {
                    LegacyNativePath.CreateAlias(nativeAliasPath, nativeDirectory);
                }

                MinecraftLaunchResult result;
                try
                {
                    result = StartProcess(options, profile, gameDirectory, javaExecutable,
                        nativeDirectory, arguments, requiredJavaMajorVersion, nativeAliasPath);
                }
                catch
                {
                    // 启动进程前的任何失败都不能遗留本次 /tmp 别名。
                    LegacyNativePath.TryDeleteAlias(nativeAliasPath);
                    throw;
                }
                result.HoldInstanceUpdateLock(processLock);
                processLock = null;
                lock (_gate)
                {
                    _current = result;
                }

                return result;
            }
            catch
            {
                // natives 现在是按指纹缓存的目录，启动失败时保留，下次直接复用。
                throw;
            }
        }
        finally
        {
            processLock?.Dispose();
            instanceLock.Release();
            // 只有成功占用闸门的启动才归还，避免被拒绝的启动误清掉正在进行的启动的标志。
            if (gateAcquired)
            {
                Interlocked.Exchange(ref _launchInProgress, 0);
            }
        }
    }

    /// <summary>
    /// 先在本机挑选同时满足最低/最高版本约束的 Java（对齐 HMCL 的 Java 兼容性判断）；
    /// 本机没有兼容运行时时再自动下载最低版本要求的 Mojang 运行时。
    /// LaunchWrapper 版本上限为 Java 8，绝不回退到更高版本。
    /// </summary>
    private async Task<string> ResolveJavaExecutableAsync(
        MinecraftLaunchOptions options,
        string minecraftDirectory,
        int? requiredMajorVersion,
        int? maximumMajorVersion,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _javaLocator.FindJavaExecutableAsync(
                options.JavaExecutable, requiredMajorVersion, options.JavaRuntimeDirectory,
                options.LogCallback, cancellationToken, maximumMajorVersion).ConfigureAwait(false);
        }
        catch (MinecraftLaunchException locatorError) when (requiredMajorVersion is int required)
        {
            // 本机没有同时满足上下限的 Java：再尝试自动下载（下载结果仍需通过上限校验）。
            options.LogCallback?.Invoke(
                $"未检测到兼容的 Java（{JavaRuntimeLocator.DescribeRequirement(required, maximumMajorVersion)}），正在自动下载所需运行时…");
            try
            {
                var progress = new JavaInstallProgressReporter(options);
                InstalledJavaRuntime? installed = await JavaDownload.InstallForMajorVersionAsync(
                    required, minecraftDirectory, progress, cancellationToken).ConfigureAwait(false);
                if (installed?.JavaExecutablePath is { Length: > 0 } installedPath)
                {
                    int? installedMajor = await JavaRuntimeLocator
                        .TryGetJavaMajorVersionAsync(installedPath, cancellationToken).ConfigureAwait(false);
                    if (JavaCompatibility.IsCompatible(installedMajor ?? required, required, maximumMajorVersion))
                    {
                        options.LogCallback?.Invoke($"Java {required} 已安装：{installedPath}");
                        return installedPath;
                    }

                    options.LogCallback?.Invoke(
                        $"自动下载的 Java {installedMajor?.ToString() ?? "?"} 不满足该版本要求（{JavaRuntimeLocator.DescribeRequirement(required, maximumMajorVersion)}）。");
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception error)
            {
                options.LogCallback?.Invoke(
                    $"自动下载 Java {required} 失败（可能是网络无法连接下载源）：{error.Message}。");
            }

            // Mojang 官方运行时没有覆盖当前平台/架构（典型如 Linux ARM64）或官方源不可达时，
            // 回退到带 SHA-256 校验的 Zulu / Temurin 厂商 JDK；安装结果同样必须满足版本上下限。
            try
            {
                options.LogCallback?.Invoke(
                    $"正在尝试从 Zulu / Temurin 获取兼容的 Java {required} 运行时…");
                var vendorProgress = new VendorInstallProgressReporter(options);
                VendorJavaRuntime? vendorRuntime = await VendorJavaInstaller
                    .TryInstallWithVendorFallbackAsync(required, minecraftDirectory, vendorProgress, cancellationToken)
                    .ConfigureAwait(false);
                if (vendorRuntime is { JavaExecutablePath.Length: > 0 })
                {
                    string vendorJava = vendorRuntime.JavaExecutablePath;
                    int? vendorMajor = await JavaRuntimeLocator
                        .TryGetJavaMajorVersionAsync(vendorJava, cancellationToken).ConfigureAwait(false);
                    if (JavaCompatibility.IsCompatible(vendorMajor ?? required, required, maximumMajorVersion))
                    {
                        options.LogCallback?.Invoke($"Java {vendorMajor ?? required} 已安装：{vendorJava}");
                        return vendorJava;
                    }

                    options.LogCallback?.Invoke(
                        $"厂商 JDK 版本（Java {vendorMajor?.ToString() ?? "?"}）不满足该版本上限（{JavaRuntimeLocator.DescribeRequirement(required, maximumMajorVersion)}）。");
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception vendorError)
            {
                options.LogCallback?.Invoke($"厂商 JDK 自动下载也失败：{vendorError.Message}");
            }

            // 保留本机探测的详细错误（已列出检测到的 Java 版本与处理建议）。
            options.LogCallback?.Invoke(locatorError.Message);
            throw;
        }
    }

    public bool TryStopGame()
    {
        MinecraftLaunchResult? result = Current;
        if (result is null)
        {
            return false;
        }

        result.Kill();
        return true;
    }

    private static async Task<IReadOnlyList<string>> PrepareAccountJvmArgumentsAsync(
        MinecraftLaunchOptions options,
        string minecraftDirectory,
        CancellationToken cancellationToken)
    {
        // 只收集启动器内部注入的可信参数；用户配置参数由 Build 单独读取并走白名单
        List<string> arguments = [];
        if (options.Account is AuthlibLaunchAccount authlib)
        {
            // 皮肤站账号：把游戏会话服务重定向到皮肤站，需要注入器 jar 在本地就绪
            options.LogCallback?.Invoke("正在准备 authlib-injector 注入器。");
            string injectorPath = await AuthlibInjector.EnsureAsync(
                minecraftDirectory, options.LogCallback, cancellationToken).ConfigureAwait(false);
            arguments.AddRange(BuildAuthlibJvmArguments(injectorPath, authlib.ApiRoot, authlib.YggdrasilMetadata));
            options.LogCallback?.Invoke($"已启用外置登录：{authlib.ApiRoot}");
        }

        return arguments;
    }

    /// <summary>与 HMCL 一致：声明 client 侧，并把原始元数据以 UTF-8 Base64 预取给注入器。</summary>
    internal static IReadOnlyList<string> BuildAuthlibJvmArguments(string injectorPath, string apiRoot, string? yggdrasilMetadata)
    {
        List<string> arguments = [$"-javaagent:{injectorPath}={apiRoot}", "-Dauthlibinjector.side=client"];
        if (!string.IsNullOrWhiteSpace(yggdrasilMetadata))
        {
            arguments.Add("-Dauthlibinjector.yggdrasil.prefetched=" +
                Convert.ToBase64String(Encoding.UTF8.GetBytes(yggdrasilMetadata)));
        }

        return arguments;
    }

    /// <summary>仅当实例 options.txt 尚无 lang 键时按系统语言写入；失败只记日志，不阻断启动。</summary>
    public static bool SyncInstanceLanguage(string gameDirectory, Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            return false;
        }

        string code = MinecraftLanguage.SystemLanguageCode();
        if (code.Length == 0)
        {
            log?.Invoke("无法识别系统语言，游戏语言保持默认。");
            return false;
        }

        string optionsPath = Path.Combine(gameDirectory, "options.txt");
        string content;
        try
        {
            content = File.Exists(optionsPath) ? File.ReadAllText(optionsPath, Encoding.UTF8) : string.Empty;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"读取 options.txt 失败，游戏语言保持默认：{e.Message}");
            return false;
        }

        if (MinecraftLanguage.HasOptionsKey(content, "lang"))
        {
            return false;
        }

        try
        {
            File.WriteAllText(optionsPath, MinecraftLanguage.UpsertOptionsKey(content, "lang", code),
                new UTF8Encoding(false));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"写入游戏语言失败：{e.Message}");
            return false;
        }

        log?.Invoke($"新实例：已将游戏语言设置为 {code}（跟随系统语言）。");
        return true;
    }

    private MinecraftLaunchResult StartProcess(
        MinecraftLaunchOptions options,
        LaunchProfile profile,
        string gameDirectory,
        string javaExecutable,
        string nativeDirectory,
        IReadOnlyList<string> arguments,
        int? requiredJavaMajorVersion,
        string? nativeTemporaryAlias = null)
    {
        (string program, IReadOnlyList<string> programArguments, bool usedWrapper) = BuildProcessCommand(
            javaExecutable, arguments, options.WrapperCommand, options.LogCallback);

        ProcessStartInfo startInfo = new(program)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = gameDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (string argument in programArguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        // 这些变量能让 JVM 在启动器白名单之外自行追加参数，无论是否来自用户配置都先剔除继承值
        foreach (string dangerous in ForbiddenEnvironmentVariableNames)
        {
            startInfo.Environment.Remove(dangerous);
        }

        foreach ((string name, string value) in options.EnvironmentVariables)
        {
            if (!string.IsNullOrWhiteSpace(name) && ForbiddenEnvironmentVariableNames.Contains(name.Trim()))
            {
                options.LogCallback?.Invoke("已忽略危险环境变量：" + name);
                continue;
            }

            startInfo.Environment[name] = value;
        }

        Process process;
        try
        {
            process = Process.Start(startInfo) ?? throw new MinecraftLaunchException("Java 进程未能启动。");
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            LegacyNativePath.TryDeleteAlias(nativeTemporaryAlias);
            throw new MinecraftLaunchException("Java 进程未能启动：" + e.Message, e);
        }

        MinecraftLaunchResult result = new(process, profile.Id, options.Account!.Username, requiredJavaMajorVersion,
            nativeDirectory, nativeTemporaryAlias);
        // 先接上输出管道与退出监视，再去识别真实游戏进程：包装命令下的假 Java/极快失败进程可能在识别期间就退出，
        // 若等识别完再挂事件就会丢输出。
        result.AttachOutput(options.GameOutputCallback);
        result.StartExitMonitor();

        // 通过包装命令或系统 javapath stub 启动时，直接子进程只负责转发；真正承载游戏窗口的是
        // 进程树里的后代进程。解析出真实游戏进程，避免窗口检测/外部探针盯着 MainWindowHandle 恒为 0 的 stub。
        Process gameProcess = GameProcessResolver.ResolveGameProcess(
            process, program, usedWrapper, options.LogCallback);
        result.SetGameProcess(gameProcess);
        ProcessPriority.Apply(gameProcess, options.ProcessPriority, options.LogCallback);
        options.LogCallback?.Invoke(gameProcess.Id == process.Id
            ? $"Java 进程已启动，进程 ID：{process.Id}。"
            : $"Java 进程已启动，包装进程 ID：{process.Id}；实际游戏进程 ID：{gameProcess.Id}。");
        return result;
    }

    private static (string Program, IReadOnlyList<string> Arguments, bool UsedWrapper) BuildProcessCommand(
        string javaExecutable,
        IReadOnlyList<string> arguments,
        string wrapperCommand,
        Action<string>? log)
    {
        List<string> wrapper = TokenizeWrapperCommand(wrapperCommand ?? string.Empty, log);
        if (wrapper.Count == 0)
        {
            return (javaExecutable, arguments, false);
        }

        int placeholders = wrapper.Count(part => string.Equals(part, "%command%", StringComparison.Ordinal));
        if (placeholders > 1)
        {
            throw new MinecraftLaunchException("包装命令里只能出现一个 %command% 占位。");
        }

        if (placeholders == 0)
        {
            log?.Invoke("包装命令缺少 %command% 占位，已忽略该设置。");
            return (javaExecutable, arguments, false);
        }

        List<string> expanded = [];
        foreach (string part in wrapper)
        {
            if (part == "%command%")
            {
                expanded.Add(javaExecutable);
                expanded.AddRange(arguments);
                continue;
            }

            expanded.Add(part);
        }

        string program = expanded[0];
        ValidateWrapperProgram(program);
        return (program, expanded.Skip(1).ToList(), true);
    }

    private static List<string> TokenizeWrapperCommand(string command, Action<string>? log)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return [];
        }

        try
        {
            return CommandLineTokenizer.Split(command);
        }
        catch (FormatException exception)
        {
            log?.Invoke($"包装命令无法解析（{exception.Message}），已忽略该设置。");
            return [];
        }
    }

    private static void ValidateWrapperProgram(string program)
    {
        if (string.IsNullOrWhiteSpace(program) || program.Any(c => char.IsControl(c)))
        {
            throw new MinecraftLaunchException("包装命令解析出的程序名不合法。");
        }
    }

    private static void ValidateFinalArguments(IReadOnlyList<string> arguments)
    {
        const int maxArguments = 4096;
        const int maxArgumentLength = 1_048_576;
        if (arguments.Count > maxArguments)
        {
            throw new MinecraftLaunchException($"最终 Java 命令参数过多（{arguments.Count} 项）。");
        }

        for (int index = 0; index < arguments.Count; index++)
        {
            string argument = arguments[index];
            if (argument.Length == 0)
            {
                throw new MinecraftLaunchException($"最终 Java 命令出现空参数（下标 {index}）。");
            }

            if (argument.Length > maxArgumentLength)
            {
                throw new MinecraftLaunchException($"最终 Java 命令在下标 {index} 处参数过长。");
            }

            if (argument.Contains('\0'))
            {
                throw new MinecraftLaunchException($"最终 Java 命令在下标 {index} 处包含非法字符 \\0。");
            }
        }

        // Windows CreateProcess 的命令行上限约 32767 字符；超长时 Process.Start 只会抛
        // Win32Exception，错误信息毫无指向性，这里提前给出可读的报错。
        const int maxCommandLineLength = 32_000;
        int estimated = 0;
        foreach (string argument in arguments)
        {
            estimated += argument.Length + 3;
            if (estimated > maxCommandLineLength)
            {
                throw new MinecraftLaunchException(
                    $"最终 Java 命令行过长（约 {estimated} 字符，Windows 上限约 32000 字符）。请减少游戏目录层级、缩短版本名或精简 JVM 参数。");
            }
        }
    }

    /// <summary>
    /// 清除 LWJGL 3.4 的运行时解压缓存（natives 目录下的 lwjgl 子目录与游戏目录的 .lwjgl）。
    /// 这些目录完全由 LWJGL 从 classpath 里的 natives jar 重新生成，删除不会丢失用户数据；
    /// 之所以每次启动都清，是因为旧缓存文件在受限 ACL 下对 Java 25 呈现为不可写，
    /// LWJGL 会跳过它们并最终报 Failed to locate library: lwjgl.dll（26.3 第二次启动复现）。
    /// </summary>
    private static void ResetLwjglExtractionCaches(
        string nativeDirectory,
        string gameDirectory,
        string minecraftDirectory,
        string versionId,
        Action<string>? log)
    {
        foreach (string directory in new[]
                 {
                     Path.Combine(nativeDirectory, "lwjgl"),
                     Path.Combine(gameDirectory, ".lwjgl"),
                     Path.Combine(minecraftDirectory, "versions", versionId, ".lwjgl"),
                 }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (Directory.Exists(directory)) Directory.Delete(directory, true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log?.Invoke("清理 LWJGL 解压缓存失败（将继续尝试其它候选目录）：" + e.Message);
            }
        }
    }

    private static string NormalizeDirectory(string path, string errorPrefix)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            throw new MinecraftLaunchException(errorPrefix + path);
        }

        return Path.GetFullPath(path);
    }

    /// <summary>版本隔离开启时使用 versions/{versionId}（不存在则创建），关闭时用共享根目录。</summary>
    internal static string ResolveDefaultGameDirectory(string minecraftDirectory, string versionId)
        => VersionIsolation.ResolveGameDirectory(
            minecraftDirectory, versionId, Config.YamlRead.DefaultVersionIsolation);

    public static IReadOnlyList<string> BuildServerArguments(string serverHost, int serverPort = 25565)
        => BuildServerArguments(serverHost, serverPort, null);

    /// <summary>
    /// 生成"加入服务器"的启动参数（HMCL DefaultLauncher.java:369-404 语义）：
    /// 1.20+（含 23w14a 起快照）只传 --quickPlayMultiplayer &lt;地址&gt;（带端口则 host:port，IPv6 加中括号）；
    /// 更早版本没有 quick-play 开关（传了会被当成未知参数并拒绝启动），改用 --server host --port port。
    /// </summary>
    public static IReadOnlyList<string> BuildServerArguments(string serverHost, int serverPort, string? gameVersion)
    {
        if (string.IsNullOrWhiteSpace(serverHost))
        {
            return [];
        }

        string rawHost = serverHost.Trim();
        // ParseAddress 会去掉 IPv6 的方括号；直接调用方也可能传入 "[::1]"。统一去掉外层括号，
        // 再按"地址里需要括号、--server 用裸主机"组装。
        string bareHost = rawHost.Length >= 2 && rawHost[0] == '[' && rawHost[^1] == ']'
            ? rawHost[1..^1]
            : rawHost;

        // IPv6 地址在“主机:端口”里必须用中括号包起来，否则服务端地址解析会失败。
        string addressHost = bareHost.Contains(':') ? "[" + bareHost + "]" : bareHost;
        string address = serverPort == 25565
            ? addressHost
            : addressHost + ":" + serverPort.ToString(CultureInfo.InvariantCulture);

        if (MinecraftVersionRules.SupportsQuickPlay(gameVersion))
        {
            return ["--quickPlayMultiplayer", address];
        }

        return
        [
            "--server", bareHost,
            "--port", serverPort.ToString(CultureInfo.InvariantCulture),
        ];
    }

    public static IReadOnlyList<string> BuildWorldArguments(string worldName)
        => BuildWorldArguments(worldName, null);

    /// <summary>
    /// 生成"直接进入存档"的启动参数：原版 1.20（23w14a）起开关叫 --quickPlaySingleplayer；
    /// 旧版本只认 --server/--quickPlayMultiplayer 等，不能传这个开关，否则客户端启动参数解析失败。
    /// </summary>
    public static IReadOnlyList<string> BuildWorldArguments(string worldName, string? gameVersion)
    {
        if (string.IsNullOrWhiteSpace(worldName) || !MinecraftVersionRules.SupportsQuickPlay(gameVersion))
        {
            return [];
        }

        return ["--quickPlaySingleplayer", worldName.Trim()];
    }

    public static bool IsValidOfflineUsername(string username)
    {
        return OfflineUsernamePattern.IsMatch((username ?? string.Empty).Trim());
    }

    public static string CompactUuid(string uuid)
    {
        return (uuid ?? string.Empty).Trim().Replace("-", string.Empty, StringComparison.Ordinal);
    }

    private sealed class LogProgress(Action<string>? callback) : IProgress<string>
    {
        public void Report(string value) => callback?.Invoke(value);
    }

    private sealed class JavaInstallProgressReporter(MinecraftLaunchOptions options) : IProgress<JavaRuntimeInstallProgress>
    {
        private readonly HashSet<string> _phases = new(StringComparer.Ordinal);
        public void Report(JavaRuntimeInstallProgress value)
        {
            if (_phases.Add(value.Phase)) options.LogCallback?.Invoke("下载 Java：" + value.Phase);
            options.JavaInstallProgressCallback?.Invoke(value);
        }
    }

    private sealed class VendorInstallProgressReporter(MinecraftLaunchOptions options) : IProgress<VendorJavaProgress>
    {
        private readonly HashSet<string> _phases = new(StringComparer.Ordinal);
        public void Report(VendorJavaProgress value)
        {
            if (_phases.Add(value.Phase)) options.LogCallback?.Invoke("下载 Java：" + value.Phase);
            options.JavaInstallProgressCallback?.Invoke(new JavaRuntimeInstallProgress
            {
                Phase = value.Phase,
                CompletedBytes = value.CompletedBytes,
                TotalBytes = value.TotalBytes,
                BytesPerSecond = (long)value.BytesPerSecond,
            });
        }
    }
}

/// <summary>
/// 按游戏版本号判断启动参数能力。集中放置，避免启动器各处再用字符串比较或只看窗口尺寸。
/// 版本判定对齐 HMCL 的 GameVersion.isAtLeast：发布版按 主.次.修订 比较；快照（如 23w14a）
/// 按 年/周 与快照阈值比较，不能把 "13w16a" 因为年份 13 &gt; 1 误判成比 1.6 新。
/// </summary>
public static class MinecraftVersionRules
{
    private static readonly Regex SnapshotPattern =
        new(@"^(\d{2})w(\d{2})([a-z])$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ReleasePattern =
        new(@"^(\d+)(?:\.(\d+))?(?:\.(\d+))?", RegexOptions.Compiled);

    // --quickPlaySingleplayer / --quickPlayMultiplayer 自 1.20 起（首个快照 23w14a）。
    private const int QuickPlayReleaseMajor = 1;
    private const int QuickPlayReleaseMinor = 20;
    private const int QuickPlaySnapshotYear = 23;
    private const int QuickPlaySnapshotWeek = 14;

    // --width / --height 自 1.6 起（首个快照 13w25a）。
    private const int CustomResolutionReleaseMajor = 1;
    private const int CustomResolutionReleaseMinor = 6;
    private const int CustomResolutionSnapshotYear = 13;
    private const int CustomResolutionSnapshotWeek = 25;

    /// <summary>该版本是否认识 --quickPlaySingleplayer / --quickPlayMultiplayer（1.20 / 23w14a 起）。</summary>
    public static bool SupportsQuickPlay(string? gameVersion)
        => IsAtLeast(gameVersion, QuickPlayReleaseMajor, QuickPlayReleaseMinor,
            QuickPlaySnapshotYear, QuickPlaySnapshotWeek);

    /// <summary>该版本是否认识 --width / --height（1.6 / 13w25a 起）。</summary>
    public static bool SupportsCustomResolution(string? gameVersion)
        => IsAtLeast(gameVersion, CustomResolutionReleaseMajor, CustomResolutionReleaseMinor,
            CustomResolutionSnapshotYear, CustomResolutionSnapshotWeek);

    /// <summary>
    /// 版本档案对应的真实 Minecraft 版本：优先 ClientVersion（NeoForge 等直接写），
    /// 其次继承的父版本（Forge/Fabric/Quilt 的 InheritsFrom），再次声明的来源 id，最后才是实例 id。
    /// </summary>
    public static string? ResolveGameVersion(LaunchProfile? profile)
    {
        if (profile is null)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(profile.ClientVersion))
        {
            return profile.ClientVersion.Trim();
        }

        if (!string.IsNullOrWhiteSpace(profile.InheritsFrom))
        {
            return profile.InheritsFrom.Trim();
        }

        if (!string.IsNullOrWhiteSpace(profile.SourceId))
        {
            return profile.SourceId.Trim();
        }

        return string.IsNullOrWhiteSpace(profile.Id) ? null : profile.Id.Trim();
    }

    private static bool IsAtLeast(
        string? gameVersion,
        int releaseMajor,
        int releaseMinor,
        int snapshotYear,
        int snapshotWeek)
    {
        if (string.IsNullOrWhiteSpace(gameVersion))
        {
            // 未知版本按旧版处理：--server/--port 所有版本都认，quick-play 参数只有 1.20+ 认。
            return false;
        }

        string value = gameVersion.Trim();
        Match snapshot = SnapshotPattern.Match(value);
        if (snapshot.Success)
        {
            int year = int.Parse(snapshot.Groups[1].Value, CultureInfo.InvariantCulture);
            int week = int.Parse(snapshot.Groups[2].Value, CultureInfo.InvariantCulture);
            return year > snapshotYear || (year == snapshotYear && week >= snapshotWeek);
        }

        Match release = ReleasePattern.Match(value);
        if (!release.Success)
        {
            // 旧版 Alpha/Beta 标识（a1.2.6、b1.7.3 等）不支持这些新参数。
            return false;
        }

        int major = int.Parse(release.Groups[1].Value, CultureInfo.InvariantCulture);
        int minor = release.Groups[2].Success
            ? int.Parse(release.Groups[2].Value, CultureInfo.InvariantCulture)
            : 0;
        if (major != releaseMajor)
        {
            return major > releaseMajor;
        }

        if (minor != releaseMinor)
        {
            return minor > releaseMinor;
        }

        // 同 主.次：1.20 / 1.20.1 / 1.20-pre1 都算已包含；修订号本身不再决定（没有更低的 1.20.x）。
        return true;
    }
}

public interface IMinecraftAccount
{
    string Kind { get; }

    string Username { get; }
    string Uuid { get; }
    string AccessToken { get; }

    string UserType { get; }

    string XboxUserId { get; }

    string ClientId { get; }
}

public sealed class OfflineAccount : IMinecraftAccount
{
    private OfflineAccount(string username, string uuid)
    {
        Username = username;
        Uuid = uuid;
    }

    public string Kind => "offline";
    public string Username { get; }
    public string Uuid { get; }
    public string AccessToken => "0";
    public string UserType => "legacy";
    public string XboxUserId => string.Empty;
    public string ClientId => string.Empty;

    public static OfflineAccount Create(string username)
    {
        string normalized = (username ?? string.Empty).Trim();
        if (!GameLaunch.IsValidOfflineUsername(normalized))
        {
            throw new MinecraftLaunchException(
                $"离线用户名必须为 1–16 位，只能包含英文字母、数字和下划线。（输入：{username}）");
        }

        return new OfflineAccount(normalized, OfflineUuid(normalized));
    }

    private static string OfflineUuid(string username)
    {
        byte[] hash = System.Security.Cryptography.MD5.HashData(
            Encoding.UTF8.GetBytes("OfflinePlayer:" + username));
        hash[6] = (byte)((hash[6] & 0x0F) | 0x30);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return Convert.ToHexStringLower(hash);
    }
}

public sealed class MicrosoftLaunchAccount : IMinecraftAccount
{
    public string Username { get; set; } = string.Empty;
    public string Uuid { get; set; } = string.Empty;
    public string AccessToken { get; set; } = string.Empty;
    public string XboxUserId { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public DateTimeOffset ExpiresAt { get; set; }

    public string Kind => "microsoft";
    public string UserType => "msa";
    public bool IsExpired => ExpiresAt == default || DateTimeOffset.UtcNow > ExpiresAt.AddMinutes(-5);

    public static MicrosoftLaunchAccount From(MicrosoftAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return new MicrosoftLaunchAccount
        {
            Username = account.Username,
            Uuid = GameLaunch.CompactUuid(account.Uuid),
            AccessToken = account.AccessToken,
            XboxUserId = account.XboxUserId,
            ClientId = account.ClientId,
            ExpiresAt = account.ExpiresAt,
        };
    }
}

public sealed class AuthlibLaunchAccount : IMinecraftAccount
{
    public string ProfileName { get; set; } = string.Empty;
    public string ProfileUuid { get; set; } = string.Empty;
    public string AccessToken { get; set; } = string.Empty;

    public string ApiRoot { get; set; } = string.Empty;

    /// <summary>登录时缓存的原始 Yggdrasil 元数据；为空时注入器按 ApiRoot 在线获取。</summary>
    public string YggdrasilMetadata { get; set; } = string.Empty;

    public string Kind => "authlib";
    public string Username => ProfileName;
    public string Uuid => ProfileUuid;
    public string UserType => "msa";
    public string XboxUserId => string.Empty;
    public string ClientId => string.Empty;
}

public sealed class MinecraftLaunchException : Exception
{
    public MinecraftLaunchException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}

public sealed class MinecraftLaunchOptions
{
    public string MinecraftDirectory { get; set; } = string.Empty;

    public string GameDirectory { get; set; } = string.Empty;

    public string VersionId { get; set; } = string.Empty;

    public IMinecraftAccount? Account { get; set; }

    public string JavaExecutable { get; set; } = string.Empty;

    public string JavaRuntimeDirectory { get; set; } = string.Empty;

    public int MinimumMemoryMb { get; set; } = MemoryAllocation.MinimumMb;
    public int MaximumMemoryMb { get; set; } = 4096;
    /// <summary>上下限由 <see cref="MemoryAllocation"/> 自动计算；仅此模式会在探测到 32 位 JVM 时收口。</summary>
    public bool AutomaticMemory { get; set; }
    public int WindowWidth { get; set; }
    public int WindowHeight { get; set; }
    public string LauncherName { get; set; } = "Mofumofu";
    public string LauncherVersion { get; set; } = "Mofumofu/0.1.0";
    public IList<string> AdditionalJvmArguments { get; set; } = new List<string>();
    public IList<string> AdditionalGameArguments { get; set; } = new List<string>();

    public string ProcessPriority { get; set; } = string.Empty;

    public string WrapperCommand { get; set; } = string.Empty;

    /// <summary>游戏启动代理；默认跟随系统，设置页可改为直连 / HTTP / SOCKS5。</summary>
    public LaunchProxySettings Proxy { get; set; } = LaunchProxySettings.System;

    public IDictionary<string, string> EnvironmentVariables { get; set; } = new Dictionary<string, string>();

    public bool LaunchFullscreen { get; set; }

    public string JvmTuning { get; set; } = MinecraftArgumentBuilder.TuningDefault;

    public bool AllowUnsafeVersionJvmArguments { get; set; }

    public Action<string>? LogCallback { get; set; }

    public Action<JavaRuntimeInstallProgress>? JavaInstallProgressCallback { get; set; }

    public Action<string, bool>? GameOutputCallback { get; set; }

    public MinecraftLaunchOptions WithAccount(IMinecraftAccount account)
    {
        MinecraftLaunchOptions copy = (MinecraftLaunchOptions)MemberwiseClone();
        copy.Account = account;
        return copy;
    }
}

public sealed class MinecraftLaunchResult
{
    private const int MaxCapturedOutputLines = 200;
    private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _instanceUpdateLockSync = new();
    private readonly object _outputSync = new();
    private readonly Queue<string> _recentOutput = new();
    private readonly List<string> _exitSignalLines = [];
    private FileStream? _instanceUpdateLock;
    private bool _instanceUpdateLockReleased;

    internal void HoldInstanceUpdateLock(FileStream? stream)
    {
        if (stream is null) return;
        lock (_instanceUpdateLockSync)
        {
            if (_instanceUpdateLockReleased)
            {
                stream.Dispose();
            }
            else
            {
                _instanceUpdateLock = stream;
            }
        }
    }

    private void ReleaseInstanceUpdateLock()
    {
        lock (_instanceUpdateLockSync)
        {
            _instanceUpdateLockReleased = true;
            _instanceUpdateLock?.Dispose();
            _instanceUpdateLock = null;
        }
    }

    private readonly Process _rootProcess;
    private readonly string? _nativeTemporaryAlias;
    private volatile bool _stoppedManually;

    internal MinecraftLaunchResult(
        Process process,
        string versionId,
        string username,
        int? requiredJavaMajorVersion,
        string nativeDirectory,
        string? nativeTemporaryAlias = null)
        : this(process, process, versionId, username, requiredJavaMajorVersion, nativeDirectory, nativeTemporaryAlias)
    {
    }

    internal MinecraftLaunchResult(
        Process rootProcess,
        Process gameProcess,
        string versionId,
        string username,
        int? requiredJavaMajorVersion,
        string nativeDirectory,
        string? nativeTemporaryAlias = null)
    {
        _nativeTemporaryAlias = nativeTemporaryAlias;
        _rootProcess = rootProcess;
        Process = gameProcess;
        VersionId = versionId;
        Username = username;
        RequiredJavaMajorVersion = requiredJavaMajorVersion;
        NativeDirectory = nativeDirectory;
    }

    /// <summary>
    /// 真实游戏进程。直接启动时与 <see cref="RootProcess"/> 相同；通过系统 javapath stub 或包装命令启动时，
    /// 指向进程树中实际承载游戏窗口的 Java 进程（无法可靠识别时回退为启动器直接拉起的进程）。
    /// 窗口检测应读取它的 <see cref="System.Diagnostics.Process.MainWindowHandle"/>，而不是被包装 stub 的 0 句柄误导。
    /// </summary>
    public Process Process { get; private set; }

    /// <summary>启动器直接拉起的根进程：可能是包装器或 javapath stub，负责持有标准输出管道与退出等待。</summary>
    public Process RootProcess => _rootProcess;

    /// <summary>在真实游戏进程识别完成后更新 <see cref="Process"/>（由 <see cref="GameLaunch"/> 调用）。</summary>
    internal void SetGameProcess(Process gameProcess)
    {
        ArgumentNullException.ThrowIfNull(gameProcess);
        Process = gameProcess;
    }

    public string VersionId { get; }

    public string Username { get; }

    public int? RequiredJavaMajorVersion { get; }

    public string NativeDirectory { get; }

    /// <summary>是否由用户主动停止（停止游戏 / 取消启动）；为 true 时退出类型固定为 <see cref="LaunchExitKind.Normal"/>，不再按崩溃处理。</summary>
    public bool StoppedManually
    {
        get => _stoppedManually;
        set => _stoppedManually = value;
    }

    public int ExitCode { get; private set; } = int.MinValue;

    /// <summary>
    /// 退出类型：在 <see cref="WaitForExitAsync"/> 完成前根据退出码与进程输出计算。
    /// 即使退出码为 0，只要日志出现崩溃标记也会被判为 <see cref="LaunchExitKind.ApplicationError"/>；
    /// 但 <see cref="StoppedManually"/> 为 true 时始终为 <see cref="LaunchExitKind.Normal"/>。
    /// </summary>
    public LaunchExitKind ExitKind { get; private set; } = LaunchExitKind.Normal;

    /// <summary>最近捕获的进程输出（stdout/stderr 合并）；只保留有限行数，避免长时间运行无限占用内存。</summary>
    public string CapturedOutput
    {
        get
        {
            lock (_outputSync)
            {
                return string.Join(Environment.NewLine, _recentOutput);
            }
        }
    }

    public bool HasExited => _exit.Task.IsCompleted;

    public bool IsRunning => !HasExited && !_rootProcess.HasExited;

    public int Pid => Process.Id;

    public Task<int> WaitForExitAsync() => _exit.Task;

    /// <summary>手动停止游戏（同时结束包装器/子进程整棵树）；退出会被归类为主动停止而不是应用崩溃。</summary>
    public void Kill()
    {
        StoppedManually = true;
        // 正常情况根进程仍在运行，按根进程树杀可以覆盖包装器与真实游戏进程；
        // 若包装器已先行退出（真实游戏进程被托孤），则改为直接结束已解析出的游戏进程树。
        Process target = _rootProcess;
        try
        {
            if (!ReferenceEquals(Process, _rootProcess) && _rootProcess.HasExited)
            {
                target = Process;
            }
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            target = Process;
        }

        ProcessPriority.ForceKillTree(target);
    }

    internal void AttachOutput(Action<string, bool>? callback)
    {
        // 没有回调也要持续排空管道并捕获退出信号，避免子进程写满缓冲区阻塞；
        // 回调为空只是不向 UI 转发。
        _rootProcess.OutputDataReceived += (_, e) => HandleOutputLine(e.Data, false, callback);
        _rootProcess.ErrorDataReceived += (_, e) => HandleOutputLine(e.Data, true, callback);

        _rootProcess.BeginOutputReadLine();
        _rootProcess.BeginErrorReadLine();
    }

    private void HandleOutputLine(string? line, bool isError, Action<string, bool>? callback)
    {
        if (line is null)
        {
            return;
        }

        bool isExitSignal = LaunchExitClassifier.HasJvmErrorMarker(line) ||
                            LaunchExitClassifier.HasApplicationErrorMarker(line);
        lock (_outputSync)
        {
            // 关键标记单独保留：即使早期输出被循环队列挤出，退出分类仍能看到。
            if (isExitSignal)
            {
                _exitSignalLines.Add(line);
            }

            _recentOutput.Enqueue(line);
            while (_recentOutput.Count > MaxCapturedOutputLines)
            {
                _recentOutput.Dequeue();
            }
        }

        callback?.Invoke(line, isError);
    }

    internal void StartExitMonitor()
    {
        Task monitor = Task.Run(async () =>
        {
            int exitCode = -1;
            try
            {
                // 始终等待启动器直接拉起的根进程：包装器/javapath stub 会等待真实游戏进程结束后再返回，
                // 标准输出管道与退出码也绑定在根进程上；Process 仅用于窗口/游戏进程识别。
                await _rootProcess.WaitForExitAsync().ConfigureAwait(false);
                // 等待异步输出事件处理完成，否则崩溃标记可能还没进入捕获队列。
                try
                {
                    _rootProcess.WaitForExit();
                }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                }
                exitCode = _rootProcess.ExitCode;
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                exitCode = -1;
            }
            catch (Exception)
            {
                // 兜底观察：任何未预期的异常都不得让退出信号永久挂起。
                exitCode = -1;
            }
            finally
            {
                // 只清理本次启动的 /tmp ASCII 别名；真实 native 缓存继续复用。
                LegacyNativePath.TryDeleteAlias(_nativeTemporaryAlias);
                // native 目录是跨启动复用的缓存（见 LibraryResolver.ExtractNativesAsync），
                // 退出时不再删除，否则每次启动都要重解压一遍。
                try
                {
                    ReleaseInstanceUpdateLock();
                }
                catch (Exception)
                {
                }
                string output;
                lock (_outputSync)
                {
                    // 最近输出 + 全部退出信号行；分类只做子串匹配，顺序无关。
                    output = string.Join('\n', _exitSignalLines.Concat(_recentOutput));
                }
                ExitKind = LaunchExitClassifier.Classify(exitCode, output, stoppedManually: StoppedManually);
                ExitCode = exitCode;
                _exit.TrySetResult(exitCode);
            }
        });

        _ = monitor.ContinueWith(
            static completed => { _ = completed.Exception; },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}

public sealed class MinecraftArgumentBuilder
{
    private static readonly Regex PlaceholderPattern = new(@"\$\{([^}]+)\}", RegexOptions.Compiled);

    // 允许解析为空串的占位符：解析为空时连同前面的标志一起省略
    private static readonly HashSet<string> NullablePlaceholders = new(StringComparer.Ordinal)
    {
        "clientid", "auth_xuid", "user_type",
    };

    // 版本 JSON 的 arguments.jvm 来自磁盘上的外部文件，可能被整合包篡改。
    // 严格白名单：仅放行不能加载/执行外部代码的选项；命中可执行/代理类参数或
    // 不在白名单内的选项一律拒绝启动（fail-closed）。
    private static readonly string[] ForbiddenJvmArgumentPrefixes =
    [
        "-javaagent:", "-agentlib:", "-agentpath:", "-Xrunjdwp", "-Xdebug",
        "-XX:OnError", "-XX:OnOutOfMemoryError", "-XX:StartFlightRecording",
        "-XX:FlightRecorderOptions", "-XX:CompilerCommandFile",
        "-Djava.system.class.loader", "-Dcom.sun.management",
        "-Djava.rmi.server.codebase", "-Djava.security.policy=",
    ];

    private static readonly string[] AllowedJvmArgumentPrefixes =
    [
        "-D", "-Xms", "-Xmx", "-Xmn", "-Xss", "-Xint", "-Xcomp", "-Xmixed", "-Xbatch",
        "-Xshare:", "-Xverify:", "-Xlog:", "-Xloggc:", "-XshowSettings:", "-XX:",
        // macOS/LWJGL3 必需：GLFW 主线程事件循环。1.16.5–1.21.11 的原版 JSON 在 os.name=osx 规则下自带该参数，
        // 不在白名单里会被 fail-closed 拒绝，导致 macOS 上 AWT/GLFW 初始化失败（HMCL 直接放行 -X 参数）。
        "-XstartOnFirstThread",
        "-cp", "-classpath", "-p", "--add-opens", "--add-exports", "--add-reads", "--add-modules",
        "--upgrade-module-path", "--module-path", "--patch-module", "--enable-preview",
        "--enable-native-access", "--enable-native-access=", "--illegal-access=",
        // 真实 Mojang 26.1–26.2 清单在顶层直接写 --sun-misc-unsafe-memory-access=allow（Java 24/25 的 JDK 迁移开关，非代码执行参数）。
        // 不在白名单里会让版本自带的 JVM 参数被 fail-closed 拒绝，26.1/26.2 直接无法启动。
        "--sun-misc-unsafe-memory-access",
        "-verbose:", "-ea", "-da", "-esa", "-dsa",
        "-client", "-server", "-d64", "-showversion", "-version",
    ];

    public IReadOnlyList<string> Build(
        LaunchProfile profile,
        MinecraftLaunchOptions options,
        IMinecraftAccount account,
        string nativeDirectory,
        IReadOnlyList<string> classpath,
        string mainClass,
        IReadOnlyList<string>? additionalJvmArguments = null,
        string? gameDirectory = null,
        string? gameAssetsDirectory = null,
        LaunchJvmRuntimeInfo? jvmRuntime = null,
        string? log4jConfigurationPath = null,
        string? nativeDirectoryArgument = null)
    {
        string minecraftDirectory = Path.GetFullPath(options.MinecraftDirectory);
        string nativePlaceholderValue = string.IsNullOrEmpty(nativeDirectoryArgument)
            ? nativeDirectory
            : nativeDirectoryArgument;
        // 与 LaunchAsync 同一套默认目录：版本隔离开启时是 versions/<id>，不是共享根目录。
        // 以前直接 Build 时 game_directory 会落到根目录，与 LaunchAsync 实际使用的目录不一致。
        string resolvedGameDirectory = !string.IsNullOrWhiteSpace(gameDirectory)
            ? Path.GetFullPath(gameDirectory)
            : !string.IsNullOrWhiteSpace(options.GameDirectory)
                ? Path.GetFullPath(options.GameDirectory)
                : GameLaunch.ResolveDefaultGameDirectory(minecraftDirectory, profile.Id);
        string assetsDirectory = Path.Combine(minecraftDirectory, "assets");
        string librariesDirectory = Path.Combine(minecraftDirectory, "libraries");
        string resolvedGameAssetsDirectory = !string.IsNullOrWhiteSpace(gameAssetsDirectory)
            ? Path.GetFullPath(gameAssetsDirectory)
            : LegacyAssets.Resolve(assetsDirectory, profile.AssetsId, resolvedGameDirectory, options.LogCallback);
        string classpathValue = string.Join(Path.PathSeparator, classpath);

        string? gameVersion = MinecraftVersionRules.ResolveGameVersion(profile);
        bool supportsCustomResolution = MinecraftVersionRules.SupportsCustomResolution(gameVersion);
        // 1.7+ 一律由启动器内嵌的 log4j2 配置接管原版 logging.client.argument（与 HMCL 一致）：
        // 旧版原版配置不兼容新版 log4j / 带 lookup 风险，这里写到实例目录并显式指定；
        // 1.7 之前没有 log4j，仍按版本 JSON 的 logging 配置走（若存在）。
        bool usesLog4j = LaunchLog4jConfig.IsUsingLog4j(gameVersion ?? profile.Id);
        string logConfigPath = usesLog4j
            ? (!string.IsNullOrWhiteSpace(log4jConfigurationPath)
                ? Path.GetFullPath(log4jConfigurationPath)
                : LaunchLog4jConfig.GetConfigurationPath(resolvedGameDirectory))
            : string.IsNullOrWhiteSpace(profile.LoggingFileId)
                ? string.Empty
                : Path.Combine(assetsDirectory, "log_configs", profile.LoggingFileId);

        // HMCL DefaultLauncher.getConfigurations：
        // ${version_name} = 启动的版本/实例 id（manifest.id），以前误用了基底版本 ClientJarVersionId；
        // ${primary_jar} = 实例主 jar 绝对路径；${primary_jar_name} = 主 jar 文件名。
        string versionName = profile.Id;
        if (string.IsNullOrWhiteSpace(versionName))
        {
            versionName = profile.ClientJarVersionId;
        }

        if (string.IsNullOrWhiteSpace(versionName))
        {
            versionName = profile.SourceId;
        }

        string primaryJarName = (string.IsNullOrWhiteSpace(profile.ClientJarVersionId)
            ? versionName
            : profile.ClientJarVersionId) + ".jar";
        // profile.ClientJarPath 依赖 profile.MinecraftDirectory；手工构造的档案可能没带目录，
        // 此时回退到 options 的 MinecraftDirectory（与启动时实际使用的目录一致），不要把空路径交给 GetFullPath。
        string primaryJarPath = string.IsNullOrWhiteSpace(profile.ClientJarVersionId) ||
                                string.IsNullOrWhiteSpace(profile.ClientJarPath)
            ? string.Empty
            : Path.GetFullPath(profile.ClientJarPath);
        if (string.IsNullOrWhiteSpace(primaryJarPath))
        {
            primaryJarPath = Path.Combine(minecraftDirectory, "versions", versionName, primaryJarName);
        }

        (string authPlayerName, string authUuid, string authAccessToken, string authSession, string clientId,
            string authXuid, string userType) = ResolveAccountArguments(account);

        Dictionary<string, string> placeholders = new(StringComparer.Ordinal)
        {
            ["auth_player_name"] = authPlayerName,
            ["version_name"] = versionName,
            ["profile_name"] = string.IsNullOrWhiteSpace(options.LauncherName) ? "Minecraft" : options.LauncherName,
            ["game_directory"] = resolvedGameDirectory,
            ["assets_root"] = resolvedGameAssetsDirectory,
            ["assets_index_name"] = profile.AssetsId,
            ["auth_uuid"] = authUuid,
            ["auth_access_token"] = authAccessToken,
            ["auth_session"] = authSession,
            ["clientid"] = clientId,
            ["auth_xuid"] = authXuid,
            ["user_type"] = userType,
            ["version_type"] = profile.VersionType,
            ["user_properties"] = "{}",
            ["profile_properties"] = "{}",
            ["game_assets"] = resolvedGameAssetsDirectory,
            ["natives_directory"] = nativePlaceholderValue,
            ["launcher_name"] = options.LauncherName,
            ["launcher_version"] = options.LauncherVersion,
            ["classpath"] = classpathValue,
            ["classpath_separator"] = Path.PathSeparator.ToString(),
            ["library_directory"] = librariesDirectory,
            ["libraries_directory"] = librariesDirectory,
            ["file_separator"] = Path.DirectorySeparatorChar.ToString(),
            ["resolution_width"] = options.WindowWidth.ToString(CultureInfo.InvariantCulture),
            ["resolution_height"] = options.WindowHeight.ToString(CultureInfo.InvariantCulture),
            ["path"] = logConfigPath,
            ["primary_jar"] = primaryJarPath,
            ["primary_jar_name"] = primaryJarName,
            ["language"] = MinecraftLanguage.SystemLanguageTag,
        };

        Dictionary<string, bool> features = MinecraftRuleEvaluator.CreateDefaultFeatures(
            options.WindowWidth > 0 && options.WindowHeight > 0 && supportsCustomResolution);
        // 用户配置参数始终单独读取：与版本 JSON 的 JVM 参数走同一套白名单策略。
        // 校验必须看整段参数（而不是逐个 token），才能分清"这是选项"还是"这是上一个选项的取值"。
        List<string> userJvmArguments = options.AdditionalJvmArguments.ToList();
        ValidateJvmArguments(userJvmArguments, "用户配置");
        bool userSpecifiesXms = ContainsMemoryArgument(userJvmArguments, "-Xms");
        bool userSpecifiesXmx = ContainsMemoryArgument(userJvmArguments, "-Xmx");
        // 调优分档要跟着"真正生效的堆大小"走：用户自己写了 -Xmx 时，实例内存设置就不是最终值
        int tuningMemoryMb = userSpecifiesXmx
            ? ParseMemoryMegabytes(userJvmArguments) ?? options.MaximumMemoryMb
            : options.MaximumMemoryMb;

        List<string> result = [];

        // 版本 JSON 的 arguments.jvm 纯字符串值（分档调优需要据此判断用户/整合包是否已选 GC、-Xss 等）。
        IReadOnlyList<string> profileJvmArguments = EnumerateVersionJvmArguments(profile.JvmArguments);

        // 日志配置（HMCL DefaultLauncher）：
        // 1.7+ 使用内嵌的 log4j2 配置，写到实例目录后以 -Dlog4j.configurationFile 显式指定；
        // 只有用户配置显式指定同名属性时才尊重用户。版本 JSON 来自外部整合包，不能把
        // log4j 配置重定向到任意文件，否则旧版 log4j（不支持 formatMsgNoLookups）可被重开 JNDI 注入。
        if (usesLog4j)
        {
            if (!HasJvmProperty(userJvmArguments, "log4j.configurationFile") &&
                logConfigPath.Length > 0)
            {
                result.Add("-Dlog4j.configurationFile=" + logConfigPath);
            }
        }
        else if (!string.IsNullOrWhiteSpace(profile.LoggingArgument) &&
            (logConfigPath.Length == 0 || File.Exists(logConfigPath)))
        {
            string resolved = ReplacePlaceholders(profile.LoggingArgument, placeholders);
            if (resolved.Length > 0)
            {
                result.Add(resolved);
            }
        }

        if (!userSpecifiesXms)
        {
            result.Add($"-Xms{options.MinimumMemoryMb}M");
        }

        if (!userSpecifiesXmx)
        {
            result.Add($"-Xmx{options.MaximumMemoryMb}M");
        }

        // 子进程输出按 UTF-8 解码，JVM 侧也要用 UTF-8 输出，否则中文 mod 日志是乱码
        AppendEncodingArguments(result, userJvmArguments);

        // 游戏启动代理（对齐 HMCL DefaultLauncher 的 ProxyOption）：用户或版本 JSON 已显式写代理参数时
        // 由用户参数覆盖，不再追加默认值；放在用户参数之前，后出现的同名 -D 仍然生效。
        LaunchProxySettings proxySettings = options.Proxy ?? LaunchProxySettings.System;
        if (proxySettings.IsValid)
        {
            result.AddRange(proxySettings.BuildJvmArguments(userJvmArguments.Concat(profileJvmArguments)));
        }

        // 分档调优：按实际 Java 主版本 / 32·64 位 / 物理内存 / 用户 GC 选择，Java 8 以下不加 G1。
        result.AddRange(LaunchJvmTuning.Build(options.JvmTuning, tuningMemoryMb, jvmRuntime,
            userJvmArguments, profileJvmArguments));

        // 安全默认属性：所有版本（旧版/新版/Forge/NeoForge/Fabric）都加，用户显式配置了同名
        // -D 属性时尊重用户（HMCL CommandBuilder.addDefault 语义）。这里放在用户参数之前，
        // 用户后出现的同名属性仍然是最终生效值；版本 JSON 同名属性在 AppendVersionArgument
        // 里被剥离，保证整合包无法关闭这些缓解或重定向 log4j 配置。
        AppendSecurityDefaultJvmArguments(result, userJvmArguments, primaryJarPath);

        // Java 16 --illegal-access=permit / Java 24-25 --sun-misc-unsafe-memory-access=allow /
        // Forge 忽略证书与补丁差异：与调优档位无关，HMCL 在优化参数块之外无条件 addDefault。
        result.AddRange(LaunchJvmTuning.BuildCompatibilityArguments(jvmRuntime, userJvmArguments, profileJvmArguments));

        bool legacyDefaults = profile.JvmArguments.Count == 0;
        if (legacyDefaults)
        {
            // 旧版（没有 arguments.jvm）等价于 HMCL Arguments.DEFAULT_JVM_ARGUMENTS；
            // 以前只加了 java.library.path，缺 Windows 转储路径 / Windows 10 兼容属性 / 启动器品牌。
            // 必须放在用户参数前面：-D 同名属性后者生效，不能反过来覆盖用户显式设置。
            AppendLegacyDefaultJvmArguments(result, userJvmArguments, nativePlaceholderValue, options);
        }

        result.AddRange(userJvmArguments);

        // additionalJvmArguments 是启动器内部注入的可信参数（authlib-injector 的 -javaagent:）：
        // 按来源与用户/版本参数区分，不套白名单，保证外置登录继续可用
        if (additionalJvmArguments is not null)
        {
            result.AddRange(additionalJvmArguments);
        }

        bool classpathDeclaredByProfile = false;
        if (profile.JvmArguments.Count > 0)
        {
            int profileArgumentStart = result.Count;
            classpathDeclaredByProfile = AppendModernArguments(
                result, profile.JvmArguments, features, placeholders, options, jvmWhitelist: true);
            // 旧版 BootstrapLauncher 按子串匹配 ignoreList；清单参数展开后再按本次真实类路径改成精确路径。
            // 只处理版本清单产生的参数，不擅自改动用户显式写的 JVM 属性。
            if (LaunchManifestNormalizer.GetLegacyBootstrapVersion(mainClass, profile.Libraries) is not null)
            {
                RewriteLegacyBootstrapIgnoreList(result, profileArgumentStart, classpath, primaryJarPath);
            }
        }

        // NeoForge / Forge 的 FML 要求 system property libraryDirectory 指向 libraries
        if (!result.Any(argument => argument.StartsWith("-DlibraryDirectory=", StringComparison.Ordinal)))
        {
            result.Add("-DlibraryDirectory=" + librariesDirectory);
        }

        // 只有版本档案"确实消费了 ${classpath}"才认为它自带类路径。仅仅出现一个 -cp
        // （后面接别的 jar）不能作为跳过注入的依据，否则会静默丢掉真正的 classpath。
        if (!classpathDeclaredByProfile)
        {
            result.Add("-cp");
            result.Add(classpathValue);
        }

        result.Add(mainClass);

        bool hasModernGameArguments = profile.GameArguments.Count > 0;
        bool hasLegacyGameArguments = !string.IsNullOrWhiteSpace(profile.LegacyGameArguments);
        if (!hasModernGameArguments && !hasLegacyGameArguments)
        {
            throw new MinecraftLaunchException("版本配置没有可用的游戏启动参数。");
        }

        // HMCL 同时追加 legacy minecraftArguments 与现代 arguments.game（旧版在前、现代在后）。
        // 以前是二选一：同时带两者的整合包会静默丢掉其中一组游戏参数。
        if (hasLegacyGameArguments)
        {
            foreach (string argument in TokenizeLegacyArguments(profile.LegacyGameArguments!))
            {
                AppendResolvedArgument(result, argument, ReplacePlaceholders(argument, placeholders));
            }
        }

        if (hasModernGameArguments)
        {
            AppendModernArguments(result, profile.GameArguments, features, placeholders);
        }

        // HMCL Arguments.DEFAULT_GAME_ARGUMENTS：宽高都 > 0 且版本支持（1.6 / 13w25a 起）时补
        // --width/--height。旧版 JSON 没有这两个参数，界面设置的窗口大小一直不生效；
        // 现代 JSON 自带该规则时上面已展开过，这里按结果去重，不重复添加。
        if (options.WindowWidth > 0 && options.WindowHeight > 0 && supportsCustomResolution)
        {
            if (!result.Any(argument => string.Equals(argument, "--width", StringComparison.Ordinal) ||
                                        argument.StartsWith("--width=", StringComparison.Ordinal)))
            {
                result.Add("--width");
                result.Add(options.WindowWidth.ToString(CultureInfo.InvariantCulture));
            }

            if (!result.Any(argument => string.Equals(argument, "--height", StringComparison.Ordinal) ||
                                        argument.StartsWith("--height=", StringComparison.Ordinal)))
            {
                result.Add("--height");
                result.Add(options.WindowHeight.ToString(CultureInfo.InvariantCulture));
            }
        }

        foreach (string argument in options.AdditionalGameArguments)
        {
            AppendResolvedArgument(result, argument, ReplacePlaceholders(argument, placeholders));
        }

        // --fullscreen 是原版客户端的游戏参数。旧版只把开关存进 options 却没人消费，
        // 界面上的"全屏"因此永远不生效。
        if (options.LaunchFullscreen &&
            !result.Any(argument => string.Equals(argument, "--fullscreen", StringComparison.Ordinal)))
        {
            result.Add("--fullscreen");
        }

        // SOCKS5 代理同时通过 Minecraft 的 --proxyHost/--proxyPort（及可选鉴权）传给游戏；
        // HTTP 代理只作用于 JVM。用户或整合包已自带 --proxyHost 时不重复添加。
        if (proxySettings.IsValid &&
            proxySettings.Mode == LaunchProxyMode.Socks5 &&
            !result.Any(argument => string.Equals(argument, "--proxyHost", StringComparison.Ordinal) ||
                                    argument.StartsWith("--proxyHost=", StringComparison.Ordinal)))
        {
            result.AddRange(proxySettings.BuildGameArguments());
        }

        return result;
    }

    /// <summary>
    /// Log4Shell / JNDI 缓解与客户端 jar 定位属性。对 1.7–1.18 等仍可能带 log4j-core 的版本都有效；
    /// log4j 2.15+ / 2.17+ 对未知属性无副作用。用户显式写了同名 -D 属性时不再追加。
    /// </summary>
    private static void AppendSecurityDefaultJvmArguments(
        List<string> target,
        IReadOnlyList<string> userArguments,
        string primaryJarPath)
    {
        AddDefaultJvmProperty(target, userArguments, "java.rmi.server.useCodebaseOnly", "true");
        AddDefaultJvmProperty(target, userArguments, "com.sun.jndi.rmi.object.trustURLCodebase", "false");
        AddDefaultJvmProperty(target, userArguments, "com.sun.jndi.cosnaming.object.trustURLCodebase", "false");
        AddDefaultJvmProperty(target, userArguments, "log4j2.formatMsgNoLookups", "true");
        if (!string.IsNullOrWhiteSpace(primaryJarPath))
        {
            AddDefaultJvmProperty(target, userArguments, "minecraft.client.jar", primaryJarPath);
        }
    }

    /// <summary>旧版版本 JSON（无 arguments.jvm）的默认 JVM 参数，对齐 HMCL Arguments.DEFAULT_JVM_ARGUMENTS。</summary>
    private static void AppendLegacyDefaultJvmArguments(
        List<string> target,
        IReadOnlyList<string> userArguments,
        string nativeDirectory,
        MinecraftLaunchOptions options)
    {
        if (OperatingSystem.IsWindows())
        {
            if (!userArguments.Any(argument =>
                    argument.StartsWith("-XX:HeapDumpPath", StringComparison.OrdinalIgnoreCase)))
            {
                target.Add("-XX:HeapDumpPath=MojangTricksIntelDriversForPerformance_javaw.exe_minecraft.exe.heapdump");
            }

            if (Environment.OSVersion.Version.Major >= 10)
            {
                // 旧版启动器按 Windows 10 上报，避免旧版 LWJGL/Forge 误判系统；用户显式覆盖时不加。
                AddDefaultJvmProperty(target, userArguments, "os.name", "Windows 10");
                AddDefaultJvmProperty(target, userArguments, "os.version", "10.0");
            }
        }

        AddDefaultJvmProperty(target, userArguments, "java.library.path", nativeDirectory);
        AddDefaultJvmProperty(target, userArguments, "minecraft.launcher.brand", options.LauncherName);
        AddDefaultJvmProperty(target, userArguments, "minecraft.launcher.version", options.LauncherVersion);
    }

    /// <summary>addDefault：仅当用户参数里没有同名 -D 属性（前缀 -Dname=）时才追加。</summary>
    private static void AddDefaultJvmProperty(
        List<string> target,
        IReadOnlyList<string> userArguments,
        string property,
        string value)
    {
        string prefix = "-D" + property + "=";
        if (userArguments.Any(argument => argument.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        target.Add(prefix + value);
    }

    private static (string PlayerName, string Uuid, string AccessToken, string Session, string ClientId, string Xuid,
        string UserType) ResolveAccountArguments(IMinecraftAccount account)
    {
        string uuid = GameLaunch.CompactUuid(account.Uuid);
        return account.Kind switch
        {
            "offline" => (account.Username, uuid, "0", "token:0:" + uuid, string.Empty, string.Empty, "legacy"),
            "microsoft" => (account.Username, uuid, account.AccessToken,
                $"token:{account.AccessToken}:{uuid}", account.ClientId, account.XboxUserId, "msa"),
            "authlib" => (account.Username, uuid, account.AccessToken,
                $"token:{account.AccessToken}:{uuid}", string.Empty, string.Empty, account.UserType),
            _ => throw new MinecraftLaunchException($"不支持的账号类型：{account.Kind}"),
        };
    }

    public const string TuningDefault = "default";

    public const string TuningOff = "off";

    public const string TuningAggressive = "aggressive";

    public static string NormalizeTuningMode(string? value) => LaunchJvmTuning.NormalizeTuningMode(value);

    private static bool HasJvmProperty(IEnumerable<string> arguments, string propertyName)
    {
        string prefix = "-D" + propertyName + "=";
        return arguments.Any(argument => argument.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 收集版本 JSON arguments.jvm 中的纯字符串参数（含带 rules 的 value 展开结果）。
    /// 仅用于分档调优判断用户/整合包是否已显式指定 GC、-Xss 等；不参与实际参数拼装。
    /// </summary>
    private static IReadOnlyList<string> EnumerateVersionJvmArguments(IReadOnlyList<JsonElement> arguments)
    {
        List<string> result = [];
        foreach (JsonElement element in arguments)
        {
            if (element.ValueKind == JsonValueKind.String)
            {
                string? text = element.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    result.Add(text);
                }

                continue;
            }

            if (element.ValueKind != JsonValueKind.Object ||
                !element.TryGetProperty("value", out JsonElement value))
            {
                continue;
            }

            if (value.ValueKind == JsonValueKind.String)
            {
                string? text = value.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    result.Add(text);
                }
            }
            else if (value.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in value.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        string? text = item.GetString();
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            result.Add(text);
                        }
                    }
                }
            }
        }

        return result;
    }

    /// <summary>Windows 上 JVM 默认跟随系统代码页，中文 mod 日志会乱码；Java 8 认 file.encoding，Java 18+ 认 stdout/stderr.encoding。</summary>
    private static void AppendEncodingArguments(List<string> target, IReadOnlyList<string> userJvmArguments)
    {
        (string Name, string Value)[] encodings =
        [
            ("file.encoding", "UTF-8"),
            ("sun.stdout.encoding", "UTF-8"),
            ("sun.stderr.encoding", "UTF-8"),
            ("stdout.encoding", "UTF-8"),
            ("stderr.encoding", "UTF-8"),
        ];

        foreach ((string name, string value) in encodings)
        {
            string property = "-D" + name + "=";
            bool overridden = userJvmArguments.Any(argument =>
                argument.StartsWith(property, StringComparison.OrdinalIgnoreCase));
            if (!overridden)
            {
                target.Add(property + value);
            }
        }
    }

    private static bool ContainsMemoryArgument(IEnumerable<string> arguments, string prefix)
    {
        return arguments.Any(argument =>
            argument.Length >= prefix.Length &&
            string.Equals(argument[..prefix.Length], prefix, StringComparison.OrdinalIgnoreCase));
    }

    private static int? ParseMemoryMegabytes(IEnumerable<string> arguments)
    {
        foreach (string argument in arguments)
        {
            if (!argument.StartsWith("-Xmx", StringComparison.OrdinalIgnoreCase) || argument.Length <= 4)
            {
                continue;
            }

            string value = argument[4..].Trim();
            if (value.Length == 0)
            {
                continue;
            }

            char unit = char.ToLowerInvariant(value[^1]);
            string number = char.IsLetter(unit) ? value[..^1] : value;
            if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out double amount) ||
                amount <= 0)
            {
                continue;
            }

            double megabytes = unit switch
            {
                'g' => amount * 1024,
                'm' => amount,
                'k' => amount / 1024,
                't' => amount * 1024 * 1024,
                // 不带单位时 JVM 按字节解释
                _ => amount / (1024 * 1024),
            };
            return (int)Math.Clamp(Math.Round(megabytes), 1, 1_048_576);
        }

        return null;
    }

    /// <summary>
    /// 对齐 HMCL DefaultLauncher.rewriteIgnoreList：BootstrapLauncher &lt; 0.1.17 的短词改为本次类路径中的精确文件。
    /// 一级 jar 始终保留；匹配的库使用最终绝对路径（Mofu 此处占位符已经展开，不能再输出未展开的 ${...}）。
    /// 不在本次类路径内的旧词会被移除，因此不会误伤路径碰巧含该词的无关 jar。
    /// </summary>
    internal static void RewriteLegacyBootstrapIgnoreList(
        List<string> arguments,
        int startIndex,
        IReadOnlyList<string> classpath,
        string primaryJarPath)
    {
        string? primary = TryGetFullPath(primaryJarPath);
        if (primary is null) return;
        for (int index = Math.Max(0, startIndex); index < arguments.Count; index++)
        {
            string value = arguments[index];
            const string prefix = "-DignoreList=";
            if (!value.StartsWith(prefix, StringComparison.Ordinal)) continue;
            string[] ignored = value[prefix.Length..].Split(',');
            List<string> exact = [primary];
            HashSet<string> seen = new(PathComparer);
            foreach (string entry in classpath)
            {
                string? full = TryGetFullPath(entry);
                if (full is null || PathComparer.Equals(full, primary)) continue;
                string fileName = Path.GetFileName(full);
                if (!ignored.Any(token => token.Length > 0 && fileName.Contains(token, StringComparison.Ordinal))) continue;
                // 逗号是 BootstrapLauncher ignoreList 的分隔符，与 HMCL substringBefore 一致。
                int comma = full.IndexOf(',');
                string exactEntry = comma >= 0 ? full[..comma] : full;
                if (exactEntry.Length > 0 && seen.Add(exactEntry)) exact.Add(exactEntry);
            }

            arguments[index] = prefix + string.Join(',', exact);
        }
    }

    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private static string? TryGetFullPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static bool AppendModernArguments(
        List<string> target,
        IReadOnlyList<JsonElement> elements,
        IReadOnlyDictionary<string, bool> features,
        IReadOnlyDictionary<string, string> placeholders,
        MinecraftLaunchOptions? options = null,
        bool jvmWhitelist = false)
    {
        bool classpathDeclared = false;
        foreach (JsonElement element in elements)
        {
            if (element.ValueKind == JsonValueKind.String)
            {
                string text = element.GetString() ?? string.Empty;
                classpathDeclared |= AppendVersionArgument(target, text, placeholders, options, jvmWhitelist);
                continue;
            }

            if (element.ValueKind != JsonValueKind.Object || !MinecraftRuleEvaluator.IsAllowed(element, features))
            {
                continue;
            }

            if (!element.TryGetProperty("value", out JsonElement value))
            {
                continue;
            }

            if (value.ValueKind == JsonValueKind.String)
            {
                string text = value.GetString() ?? string.Empty;
                classpathDeclared |= AppendVersionArgument(target, text, placeholders, options, jvmWhitelist);
                continue;
            }

            if (value.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (JsonElement item in value.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    string text = item.GetString() ?? string.Empty;
                    classpathDeclared |= AppendVersionArgument(target, text, placeholders, options, jvmWhitelist);
                }
            }
        }

        return classpathDeclared;
    }

    private static void AppendResolvedArgument(List<string> target, string source, string resolved)
    {
        if (resolved.Length > 0 || !IsNullablePlaceholder(source))
        {
            target.Add(resolved);
            return;
        }

        if (target.Count > 0 && IsFlagArgument(target[^1]))
        {
            target.RemoveAt(target.Count - 1);
        }
    }

    // 安全 / 日志相关系统属性：在最终命令行里必须由启动器（或用户显式配置）决定，
    // 版本 JSON 来自下载的整合包，不允许在后置参数里覆盖这些属性。
    private static readonly string[] ProtectedJvmPropertyNames =
    [
        "java.rmi.server.useCodebaseOnly",
        "com.sun.jndi.rmi.object.trustURLCodebase",
        "com.sun.jndi.cosnaming.object.trustURLCodebase",
        "log4j2.formatMsgNoLookups",
        "minecraft.client.jar",
        "log4j.configurationFile",
    ];

    private static bool IsProtectedJvmProperty(string argument)
    {
        foreach (string name in ProtectedJvmPropertyNames)
        {
            string prefix = "-D" + name;
            if (argument.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
                argument.StartsWith(prefix + "=", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool AppendVersionArgument(List<string> target, string text,
        IReadOnlyDictionary<string, string> placeholders, MinecraftLaunchOptions? options, bool jvmWhitelist)
    {
        string resolved = ReplacePlaceholders(text, placeholders);
        bool declaresClasspath = string.Equals(text.Trim(), "${classpath}", StringComparison.Ordinal);
        if (jvmWhitelist)
        {
            if (IsProtectedJvmProperty(resolved))
            {
                // 与 -Xmx 同理：后出现的 -D 会覆盖启动器（或用户）的设置，版本配置里的一律剥离。
                options?.LogCallback?.Invoke($"版本自带的 {resolved} 已忽略，安全相关属性不能由版本配置覆盖。");
                return declaresClasspath;
            }

            // 版本 JSON 来自磁盘，可能被整合包改写：默认过白名单；
            // 用户明确信任该来源时（AllowUnsafeVersionJvmArguments）才放行其余参数。
            if (resolved.StartsWith("-Xms", StringComparison.OrdinalIgnoreCase) ||
                resolved.StartsWith("-Xmx", StringComparison.OrdinalIgnoreCase))
            {
                // 启动器装配的内存参数排在前面，JVM 以后出现的为准：整合包自带的 -Xmx
                // 会悄悄覆盖用户在界面里设的值，所以这里直接剥掉并说明原因。
                options?.LogCallback?.Invoke($"版本自带的 {resolved} 已忽略，按实例内存设置启动。");
                return declaresClasspath;
            }

            if (options?.AllowUnsafeVersionJvmArguments != true)
            {
                EnsureAllowedJvmArgument(resolved, "版本配置");
            }
        }

        AppendResolvedArgument(target, text, resolved);
        return declaresClasspath;
    }

    private static void ValidateJvmArguments(IReadOnlyList<string> arguments, string source)
    {
        for (int index = 0; index < arguments.Count; index++)
        {
            string argument = arguments[index];
            if (argument.Length == 0)
            {
                throw new MinecraftLaunchException(source + "包含空的 JVM 参数。");
            }

            if (argument[0] != '-')
            {
                // 只有紧跟在选项后面的取值（classpath、模块名、路径）才合法。
                // 孤立的裸 token 会被 java 当成主类，顶掉真正的 mainClass。
                bool followsOption = index > 0 &&
                                     arguments[index - 1].Length > 0 &&
                                     arguments[index - 1][0] == '-';
                if (followsOption)
                {
                    continue;
                }

                throw new MinecraftLaunchException(
                    source + "包含无法识别的裸参数：" + TruncateArgument(argument) +
                    "（Java 会把它当成主类，已拒绝启动）。");
            }

            EnsureAllowedJvmArgument(argument, source);
        }
    }

    internal static void EnsureAllowedJvmArgument(string argument, string source)
    {
        // @argfile 会被 Java 启动器展开成任意 JVM 参数（包括 -javaagent:），逐项白名单校验不到里面。
        // 用户参数不会以 @ 开头进入这里（ValidateJvmArguments 只放行 '-' 开头的参数，裸 @file 会被拒绝），
        // 所以这里拦到的是版本 JSON 自带的 @ 参数：默认拒绝，只有用户明确信任版本 JVM 参数时才放行。
        if (argument.StartsWith("@", StringComparison.Ordinal))
        {
            throw new MinecraftLaunchException(
                source + "包含 @argfile 参数：" + TruncateArgument(argument) +
                "（Java 会展开其中的任意 JVM 参数，无法校验；已拒绝启动。确认版本来源可信可打开「信任版本自带的 JVM 参数」）。");
        }

        // 不以 '-' 开头的是前面选项的取值（classpath、模块名、路径等），无可执行语义。
        if (argument.Length == 0 || argument[0] != '-')
        {
            return;
        }

        foreach (string prefix in ForbiddenJvmArgumentPrefixes)
        {
            if (argument.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                throw new MinecraftLaunchException(
                    source + "包含被禁止的 JVM 参数：" + TruncateArgument(argument) +
                    "（该参数可以加载或执行外部代码，已拒绝启动）。");
            }
        }

        foreach (string prefix in AllowedJvmArgumentPrefixes)
        {
            if (argument.StartsWith(prefix, StringComparison.Ordinal))
            {
                return;
            }
        }

        throw new MinecraftLaunchException(
            source + "包含不在白名单内的 JVM 参数：" + TruncateArgument(argument) +
            "（默认拒绝 -javaagent 之类的参数；确认版本来源可信可打开「信任版本自带的 JVM 参数」）。");
    }

    private static string TruncateArgument(string argument) =>
        argument.Length <= 80 ? argument : argument[..80] + "…";

    private static bool IsNullablePlaceholder(string source)
    {
        MatchCollection matches = PlaceholderPattern.Matches(source);
        return matches.Count == 1 &&
               source.Trim() == matches[0].Value &&
               NullablePlaceholders.Contains(matches[0].Groups[1].Value);
    }

    private static bool IsFlagArgument(string argument)
    {
        return argument.Length > 1 && argument[0] == '-';
    }

    private static string ReplacePlaceholders(string value, IReadOnlyDictionary<string, string> placeholders)
    {
        string? failure = null;
        string result = PlaceholderPattern.Replace(value, match =>
        {
            string name = match.Groups[1].Value;
            if (placeholders.TryGetValue(name, out string? replacement))
            {
                return replacement;
            }

            failure ??= name;
            return match.Value;
        });

        return failure is null
            ? result
            : throw new MinecraftLaunchException($"版本参数包含暂不支持的占位符：{failure}");
    }

    private static IReadOnlyList<string> TokenizeLegacyArguments(string commandLine)
    {
        try
        {
            return CommandLineTokenizer.Split(commandLine);
        }
        catch (FormatException exception)
        {
            throw new MinecraftLaunchException("旧版启动参数无法解析：" + exception.Message);
        }
    }
}

public sealed class JavaRuntimeLocator
{
    private static readonly Regex JavaVersionPattern =
        new("version\\s+\"?(\\d+)(?:\\.(\\d+))?", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public async Task<string> FindJavaExecutableAsync(
        string configuredPath,
        int? requiredMajorVersion,
        string runtimeDirectory,
        Action<string>? log = null,
        CancellationToken cancellationToken = default,
        int? maximumMajorVersion = null)
    {
        bool hasBounds = requiredMajorVersion is not null || maximumMajorVersion is not null;
        List<(string Path, bool Preferred)> candidates = BuildCandidates(configuredPath, runtimeDirectory);
        List<(string Path, int MajorVersion, int Index, bool Preferred)> probed = [];
        StringComparer pathComparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        HashSet<string> visitedPaths = new(pathComparer);

        for (int index = 0; index < candidates.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (string path, bool preferred) = candidates[index];
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            string? resolved = ResolveJavaCandidatePath(path);
            if (resolved is null || !visitedPaths.Add(resolved))
            {
                continue;
            }

            string fullPath = resolved;
            if (!hasBounds)
            {
                return fullPath;
            }

            int? majorVersion = await TryGetJavaMajorVersionAsync(fullPath, cancellationToken).ConfigureAwait(false);
            if (majorVersion is not null)
            {
                probed.Add((fullPath, majorVersion.Value, index, preferred));
            }
        }

        string javaName = JavaPathSearch.JavaExecutableName;
        if (!hasBounds)
        {
            throw new MinecraftLaunchException(
                "未找到可用的 Java 运行时。请打开启动器「设置 → Java 运行时」，点「自动检索」扫描本机，或「添加」选择 " + javaName + "。" +
                "（高级：也可配置 JAVA_HOME / MOFUCORE_JAVA 环境变量）");
        }

        string requirement = DescribeRequirement(requiredMajorVersion, maximumMajorVersion);
        List<JavaSelectionCandidate> selectionCandidates = probed
            .Select(item => new JavaSelectionCandidate(item.Path, item.MajorVersion, item.Preferred, item.Index))
            .ToList();
        string? selected = JavaCompatibility.SelectExecutable(
            selectionCandidates, requiredMajorVersion, maximumMajorVersion);
        if (selected is not null)
        {
            return selected;
        }

        if (probed.Count == 0)
        {
            throw new MinecraftLaunchException(
                $"启动该版本需要兼容的 Java 运行时（{requirement}），但本机没有检测到任何 Java。" +
                $"请打开启动器「设置 → Java 运行时」，点「自动检索」或「添加」选择 {javaName}；" +
                "保持联网时启动器也会在启动前自动下载所需运行时。（高级：也可配置 JAVA_HOME / MOFUCORE_JAVA）");
        }

        string detected = string.Join("、", probed.Select(item => item.MajorVersion).Distinct().OrderBy(value => value));
        string message = $"启动该版本需要兼容的 Java 运行时（{requirement}），但本机只检测到：Java {detected}。" +
                         $"请打开启动器「设置 → Java 运行时」添加一个符合要求的 Java（{requirement}）；" +
                         "若本机确实没有，检查网络后重新启动，启动器会尝试自动下载所需运行时。" +
                         "（高级：也可配置 JAVA_HOME / MOFUCORE_JAVA）";
        log?.Invoke(message);
        throw new MinecraftLaunchException(message);
    }

    /// <summary>把 Java 版本上下限描述成可读文案，供启动日志与错误提示复用。</summary>
    internal static string DescribeRequirement(int? minimumMajor, int? maximumMajor)
    {
        if (minimumMajor is int minimum && maximumMajor is int maximum)
        {
            if (minimum == maximum) return $"Java {minimum}";
            if (minimum > maximum) return $"Java {minimum}（但该版本最高仅支持 Java {maximum}）";
            return $"Java {minimum}–{maximum}（优先 Java {minimum}）";
        }

        if (minimumMajor is int minimumOnly) return $"Java {minimumOnly} 或更高版本";
        if (maximumMajor is int maximumOnly) return $"不高于 Java {maximumOnly}（推荐 Java {maximumOnly}）";
        return "任意 Java 运行时";
    }

    public static Task<int?> TryGetJavaMajorVersionAsync(string javaExecutable,
        CancellationToken cancellationToken = default)
    {
        return ProbeVersionAsync(javaExecutable, cancellationToken);
    }

    private static async Task<int?> ProbeVersionAsync(string javaExecutable, CancellationToken cancellationToken)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        Process? process = null;
        try
        {
            ProcessStartInfo startInfo = new(javaExecutable, "-version")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            process = Process.Start(startInfo) ?? throw new System.ComponentModel.Win32Exception();
            Task<string> stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            Task<string> stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            string output = await stdout.ConfigureAwait(false) + await stderr.ConfigureAwait(false);
            return ParseJavaMajorVersion(output);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            KillProbeProcess(process);
            throw;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            // 探测超时：必须终止整棵进程树，否则 java 进程会常驻不退出
            KillProbeProcess(process);
            return null;
        }
        catch
        {
            KillProbeProcess(process);
            return null;
        }
        finally
        {
            process?.Dispose();
        }
    }

    internal static int? ParseJavaMajorVersion(string output)
    {
        Match match = JavaVersionPattern.Match(output);
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out int major)) return null;
        return major == 1 && int.TryParse(match.Groups[2].Value, out int minor) ? minor : major;
    }

    private static void KillProbeProcess(Process? process)
    {
        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception)
        {
        }
    }

    private static List<(string Path, bool Preferred)> BuildCandidates(string configuredPath, string runtimeDirectory)
    {
        List<(string Path, bool Preferred)> candidates = [];
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            candidates.Add((configuredPath, true));
        }

        string? environmentJava = Environment.GetEnvironmentVariable("MOFUCORE_JAVA");
        if (!string.IsNullOrWhiteSpace(environmentJava))
        {
            candidates.Add((environmentJava!, true));
        }

        string[] names = OperatingSystem.IsWindows() ? ["java.exe", "javaw.exe"] : ["java"];
        string configuredRuntime = string.IsNullOrWhiteSpace(runtimeDirectory)
            ? Environment.GetEnvironmentVariable("MOFUCORE_JAVA_RUNTIME") ?? string.Empty
            : runtimeDirectory;
        if (!string.IsNullOrWhiteSpace(configuredRuntime) && Directory.Exists(configuredRuntime))
        {
            foreach (string name in names)
            {
                try
                {
                    foreach (string path in Directory.EnumerateFiles(configuredRuntime, name,
                                 SearchOption.AllDirectories))
                    {
                        candidates.Add((path, false));
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }
        }

        string? javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
        if (!string.IsNullOrWhiteSpace(javaHome))
        {
            foreach (string name in names)
            {
                candidates.Add((Path.Combine(javaHome!, "bin", name), false));
            }
        }

        string? pathValue = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathValue))
        {
            foreach (string directory in pathValue!.Split(Path.PathSeparator))
            {
                string trimmed = directory.Trim().Trim('"');
                if (trimmed.Length == 0)
                {
                    continue;
                }

                foreach (string name in names)
                {
                    candidates.Add((Path.Combine(trimmed, name), false));
                }
            }
        }

        // 复用 JavaPathSearch 的补充来源：设置页登记的 javaPath 列表、MOFUMOFU_JAVA、JDK_HOME、
        // Linux 的 /usr/lib/jvm、~/.jdks、~/.sdkman 等常见目录（原先启动侧只查 JAVA_HOME 与 PATH，
        // 出现“设置页能扫到，启动时找不到”的割裂）。
        candidates.AddRange(JavaPathSearch.CollectCandidates(configuredPath, runtimeDirectory)
            .Select(candidate => (candidate, false)));

        return candidates;
    }

    private static string? ResolveJavaCandidatePath(string rawPath)
    {
        string expanded = Environment.ExpandEnvironmentVariables(rawPath.Trim().Trim('"'));
        if (!OperatingSystem.IsWindows())
        {
            if (expanded == "~" || expanded.StartsWith("~/", StringComparison.Ordinal))
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (home.Length > 0) expanded = home + expanded[1..];
            }

            expanded = Regex.Replace(expanded, @"\$(?:\{(?<b>\w+)\}|(?<p>\w+))", match =>
                Environment.GetEnvironmentVariable(match.Groups["b"].Success
                    ? match.Groups["b"].Value
                    : match.Groups["p"].Value) ?? string.Empty);
        }

        if (expanded.Length == 0 || expanded.IndexOf('\0') >= 0) return null;
        try
        {
            if (Directory.Exists(expanded))
            {
                string inBin = Path.Combine(expanded, "bin", JavaPathSearch.JavaExecutableName);
                if (JavaPathSearch.IsExecutableOnPlatform(inBin)) return Path.GetFullPath(inBin);

                string macHome = Path.Combine(expanded, "Contents", "Home", "bin", JavaPathSearch.JavaExecutableName);
                if (JavaPathSearch.IsExecutableOnPlatform(macHome)) return Path.GetFullPath(macHome);
                return null;
            }

            return JavaPathSearch.IsExecutableOnPlatform(expanded) ? Path.GetFullPath(expanded) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}

public static class ProcessPriority
{
    private const int ProcessSetInformation = 0x0200;

    private const int IdlePriorityClass = 0x00000040;
    private const int BelowNormalPriorityClass = 0x00004000;
    private const int AboveNormalPriorityClass = 0x00008000;
    private const int HighPriorityClass = 0x00000080;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(int desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetPriorityClass(IntPtr processHandle, int priorityClass);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    public static void Apply(Process process, string? priority, Action<string>? log)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(priority))
        {
            return;
        }

        int? priorityClass = priority.Trim().ToLowerInvariant() switch
        {
            "low" => IdlePriorityClass,
            "belownormal" => BelowNormalPriorityClass,
            "abovenormal" => AboveNormalPriorityClass,
            "high" => HighPriorityClass,
            _ => null,
        };
        if (priorityClass is null)
        {
            return;
        }

        IntPtr handle = OpenProcess(ProcessSetInformation, false, process.Id);
        if (handle == IntPtr.Zero)
        {
            log?.Invoke("设置进程优先级失败（无法打开进程句柄）。");
            return;
        }

        try
        {
            if (!SetPriorityClass(handle, priorityClass.Value))
            {
                log?.Invoke($"设置进程优先级失败（Win32 错误 {Marshal.GetLastWin32Error()}）。");
                return;
            }

            log?.Invoke($"已设置游戏进程优先级：{priority}。");
        }
        finally
        {
            _ = CloseHandle(handle);
        }
    }

    public static void ForceKillTree(Process process)
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                ProcessStartInfo startInfo = new("taskkill.exe")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                };
                startInfo.ArgumentList.Add("/PID");
                startInfo.ArgumentList.Add(process.Id.ToString(CultureInfo.InvariantCulture));
                startInfo.ArgumentList.Add("/T");
                startInfo.ArgumentList.Add("/F");
                using Process? killer = Process.Start(startInfo);
                killer?.WaitForExit(5000);
                return;
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
            }
        }

        try
        {
            process.Kill(true);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }
}

public static class MinecraftLanguage
{
    private static readonly HashSet<string> KnownCodes = new(StringComparer.Ordinal)
    {
        "ar_sa", "az_az", "bg_bg", "ca_es", "cs_cz", "da_dk", "de_at", "de_ch", "de_de", "el_gr",
        "en_au", "en_ca", "en_gb", "en_nz", "en_us", "es_ar", "es_cl", "es_ec", "es_es", "es_mx",
        "es_uy", "es_ve", "fi_fi", "fr_ca", "fr_fr", "he_il", "hi_in", "hr_hr", "hu_hu", "id_id",
        "is_is", "it_it", "ja_jp", "ko_kr", "nl_nl", "nn_no", "no_no", "pl_pl", "pt_br", "pt_pt",
        "ro_ro", "ru_ru", "sk_sk", "sl_si", "sr_sp", "sv_se", "th_th", "tr_tr", "uk_ua", "vi_vn",
        "zh_cn", "zh_hk", "zh_tw",
    };

    private static readonly Dictionary<string, string> DefaultRegions = new(StringComparer.Ordinal)
    {
        ["ar"] = "sa", ["az"] = "az", ["bg"] = "bg", ["ca"] = "es", ["cs"] = "cz", ["da"] = "dk",
        ["de"] = "de", ["el"] = "gr", ["en"] = "us", ["es"] = "es", ["fi"] = "fi", ["fr"] = "fr",
        ["he"] = "il", ["hi"] = "in", ["hr"] = "hr", ["hu"] = "hu", ["id"] = "id", ["is"] = "is",
        ["it"] = "it", ["ja"] = "jp", ["ko"] = "kr", ["nl"] = "nl", ["no"] = "no", ["nn"] = "no",
        ["pl"] = "pl", ["pt"] = "br", ["ro"] = "ro", ["ru"] = "ru", ["sk"] = "sk", ["sl"] = "si",
        ["sr"] = "sp", ["sv"] = "se", ["th"] = "th", ["tr"] = "tr", ["uk"] = "ua", ["vi"] = "vn",
        ["zh"] = "cn",
    };

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetUserDefaultLocaleName(char[] localeName, int localeNameLength);

    public static string ReadSystemLocale()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                char[] buffer = new char[85]; // LOCALE_NAME_MAX_LENGTH
                int length = GetUserDefaultLocaleName(buffer, buffer.Length);
                if (length > 0)
                {
                    return new string(buffer, 0, length - 1).Trim();
                }
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
            {
            }
        }

        string name = CultureInfo.CurrentUICulture.Name;
        return name.Length > 0 ? name : string.Empty;
    }

    public static string SystemLanguageCode()
    {
        return CodeForLocale(ReadSystemLocale());
    }

    /// <summary>
    /// HMCL ${language} 占位符：系统区域设置转 BCP-47 语言标签（如 zh-CN、en-US），
    /// 供 Forge/NeoForge/Fabric 的 -Duser.language / -Duser.country 等参数使用。
    /// </summary>
    public static string SystemLanguageTag
    {
        get
        {
            string locale = ReadSystemLocale();
            if (locale.Length > 0)
            {
                return locale.Replace('_', '-');
            }

            string name = CultureInfo.CurrentUICulture.Name;
            return name.Length > 0 ? name : "en-US";
        }
    }

    public static string CodeForLocale(string locale)
    {
        string normalized = (locale ?? string.Empty).Trim().ToLowerInvariant().Replace('_', '-');
        if (normalized.Length == 0)
        {
            return string.Empty;
        }

        (string lang, string script, string region) = ParseBcp47(normalized);
        if (lang.Length == 0)
        {
            return string.Empty;
        }

        // 中文按文字体系区分：简体 zh_cn，繁体 zh_tw（含 zh-hant，无区域时），港澳使用 zh_hk
        if (lang == "zh")
        {
            if (region is "hk" or "mo")
            {
                return "zh_hk";
            }

            return script == "hant" || region == "tw" ? "zh_tw" : "zh_cn";
        }

        if (region.Length == 0)
        {
            if (!DefaultRegions.TryGetValue(lang, out string? defaultRegion))
            {
                return string.Empty;
            }

            region = defaultRegion;
        }

        string code = lang + "_" + region;
        if (!KnownCodes.Contains(code))
        {
            code = lang + "_" + DefaultRegions.GetValueOrDefault(lang, string.Empty);
            if (!KnownCodes.Contains(code))
            {
                return string.Empty;
            }
        }

        return code;
    }

    private static (string Lang, string Script, string Region) ParseBcp47(string locale)
    {
        string lang = string.Empty;
        string script = string.Empty;
        string region = string.Empty;
        foreach (string part in locale.Split('-'))
        {
            if (part.Length == 0)
            {
                continue;
            }

            if (part.Length == 4 && script.Length == 0)
            {
                script = part;
            }
            else if (part.Length == 2 && region.Length == 0 && lang.Length > 0)
            {
                region = part;
            }
            else if (lang.Length == 0)
            {
                lang = part;
            }
        }

        return (lang, script, region);
    }

    public static bool HasOptionsKey(string content, string key)
    {
        string prefix = key + ":";
        return content.Split('\n').Any(line => line.Trim().StartsWith(prefix, StringComparison.Ordinal));
    }

    public static string UpsertOptionsKey(string content, string key, string value)
    {
        string entry = key + ":" + value;
        string[] lines = content.Split('\n');
        for (int index = 0; index < lines.Length; index++)
        {
            if (lines[index].Trim().StartsWith(key + ":", StringComparison.Ordinal))
            {
                lines[index] = entry;
                return string.Join("\n", lines);
            }
        }

        if (content.Length > 0 && !content.EndsWith('\n'))
        {
            content += "\n";
        }

        return content + entry + "\n";
    }
}

public sealed class CrashDiagnosis
{
    private const int MaxCrashEvidenceLines = 8;

    // 崩溃日志/证据里可能回显启动参数，令牌必须在进入诊断与对外展示前脱敏。
    private static readonly Regex SensitiveArgumentPattern = new(
        @"(?i)(--accessToken|auth_access_token|auth_session|access_token|refresh_token|accessToken|refreshToken|clientSecret|apiKey|Bearer|token:|proxyPassword|proxyPass|socks\.password)([\s:=]+)(\S+)",
        RegexOptions.Compiled);

    // 会话串形如 token:<accessToken>:<uuid>（--session ${auth_session}）：token: 后面没有分隔符，
    // 上面的「键 + 分隔符 + 值」规则匹配不到，必须按紧凑形式整体抹掉，否则 access token 会随日志泄露。
    private static readonly Regex CompactSessionTokenPattern = new(
        @"(?i)(?<![A-Za-z0-9_])token:\S+",
        RegexOptions.Compiled);

    public static string RedactSecrets(string? text)
    {
        if (text is null)
        {
            return string.Empty;
        }

        string sanitized = CompactSessionTokenPattern.Replace(text, "token:[REDACTED]");
        return SensitiveArgumentPattern.Replace(sanitized,
            match => match.Groups[1].Value + match.Groups[2].Value + "[REDACTED]");
    }

    public static string DescribeCommandLine(string javaExecutable, IReadOnlyList<string> arguments)
    {
        return RedactSecrets(CommandLineTokenizer.Join(
            new[] { javaExecutable }.Concat(arguments)));
    }



    public string ReportPath { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public string Exception { get; set; } = string.Empty;

    public IReadOnlyList<string> Suspected { get; set; } = [];

    public IReadOnlyList<string> Suggestions { get; set; } = [];

    public string Summary { get; set; } = string.Empty;

    public IReadOnlyList<string> Details { get; set; } = [];

    public static CrashDiagnosis Diagnose(CrashDiagnosisInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        LogAnalysisResult analysis = LogAnalysis.Analyze(new LogAnalysisInput
        {
            LogText = RedactSecrets(input.LogText),
            CrashReportsDirectory = input.CrashReportsDirectory,
            MinecraftVersion = input.MinecraftVersion,
            JavaVersion = input.JavaVersion,
            MemoryMb = input.MemoryMb,
        });

        List<string> details = analysis.Findings
            .SelectMany(finding => finding.Evidence)
            .Where(line => line.Length > 0)
            .Select(line => RedactSecrets(line))
            .Distinct(StringComparer.Ordinal)
            .Take(MaxCrashEvidenceLines)
            .ToList();

        CrashDiagnosis diagnosis = new()
        {
            ReportPath = analysis.CrashReportPath,
            Description = RedactSecrets(analysis.CrashDescription),
            Exception = RedactSecrets(analysis.CrashException),
            Suspected = analysis.Findings
                .Select(finding => RedactSecrets(finding.Title))
                .ToList(),
            Suggestions = analysis.Findings
                .Select(finding => RedactSecrets(string.Join("；", finding.Decisions)))
                .ToList(),
            Details = details,
        };
        diagnosis.Summary = RedactSecrets(analysis.Summary);
        return diagnosis;
    }
}

public sealed class CrashDiagnosisInput
{
    public string CrashReportsDirectory { get; set; } = string.Empty;

    public string LogText { get; set; } = string.Empty;

    public string MinecraftVersion { get; set; } = string.Empty;

    public string JavaVersion { get; set; } = string.Empty;

    public int MemoryMb { get; set; }
}

public sealed class VersionFlattenResult
{
    public bool Flattened { get; set; }
    public IReadOnlyList<string> ConsumedParentIds { get; set; } = [];
    public string ClientJarProviderId { get; set; } = string.Empty;
}

/// <summary>把 inheritsFrom 链合并为自包含版本 JSON，并把依赖客户端 JAR 复制为 {实例id}.jar；合并语义与 <see cref="VersionLoader"/> 一致。</summary>
public sealed class MinecraftVersionJsonFlattener
{
    private static readonly string[] ScalarProperties =
    [
        "time", "releaseTime", "type", "mainClass",
        "assets", "minecraftArguments", "clientVersion", "minecraftVersion", "gameVersion",
    ];

    private static readonly string[] ObjectProperties = ["assetIndex", "javaVersion", "logging"];

    public async Task<VersionFlattenResult> FlattenAsync(
        string minecraftDirectory,
        string versionId,
        CancellationToken cancellationToken = default)
    {
        string checkedVersionId = VersionLoader.ValidateVersionId(versionId);
        List<(string Id, JsonObject Root)> chain = await LoadChainAsync(
            minecraftDirectory, checkedVersionId, cancellationToken).ConfigureAwait(false);
        if (chain.Count <= 1)
        {
            return new VersionFlattenResult();
        }

        string jarProviderId = ResolveClientJarProviderId(chain);
        JsonObject merged = MergeChain(checkedVersionId, chain);
        JsonObject? jarProvider = chain.Find(entry => string.Equals(entry.Id, jarProviderId, StringComparison.Ordinal)).Root;
        if (jarProvider is null && jarProviderId.Length > 0)
        {
            string providerPath = VersionLoader.VersionJsonPath(minecraftDirectory, jarProviderId);
            if (File.Exists(providerPath))
            {
                await using FileStream providerStream = File.OpenRead(providerPath);
                jarProvider = await JsonNode.ParseAsync(providerStream, cancellationToken: cancellationToken)
                    .ConfigureAwait(false) as JsonObject;
            }
        }
        if (jarProvider is not null && DownloadsClientNode(jarProvider) is { } client)
        {
            merged["downloads"] = new JsonObject { ["client"] = client.DeepClone() };
        }
        else
        {
            merged["jar"] = checkedVersionId;
        }

        string versionDirectory = Path.Combine(minecraftDirectory, "versions", checkedVersionId);
        string targetJar = Path.Combine(versionDirectory, checkedVersionId + ".jar");
        if (!File.Exists(targetJar))
        {
            if (jarProviderId.Length == 0)
            {
                throw new MinecraftLaunchException($"无法扁平化 {checkedVersionId}：继承链中没有任何版本声明客户端 JAR。");
            }

            string sourceJar = Path.Combine(minecraftDirectory, "versions", jarProviderId, jarProviderId + ".jar");
            if (!File.Exists(sourceJar))
            {
                throw new MinecraftLaunchException(
                    $"无法扁平化 {checkedVersionId}：依赖版本 {jarProviderId} 的客户端 JAR 缺失（{sourceJar}）。" +
                    "请先启动或修复该实例后重试。");
            }

            Directory.CreateDirectory(versionDirectory);
            File.Copy(sourceJar, targetJar);
        }

        if (!merged.ContainsKey("clientVersion"))
        {
            // 依赖结构消失后，详情页/导出功能无法再靠 inheritsFrom 推断基础 MC 版本
            string declaredId = TryGetNodeString(chain[0].Root, "id") ?? chain[0].Id;
            merged["clientVersion"] = declaredId;
        }

        string jsonPath = Path.Combine(versionDirectory, checkedVersionId + ".json");
        // 唯一临时名与备份名，避免并发扁平化互相覆盖；覆盖前先备份原文件以便失败回滚
        string temporaryPath = jsonPath + ".mofu-flatten-tmp-" + Guid.NewGuid().ToString("N");
        string backupPath = jsonPath + ".mofu-flatten-backup-" + Guid.NewGuid().ToString("N");
        bool hasOriginal = File.Exists(jsonPath);
        bool backupKept = false;
        try
        {
            if (hasOriginal)
            {
                File.Copy(jsonPath, backupPath);
            }

            await File.WriteAllTextAsync(temporaryPath, merged.ToJsonString(), new UTF8Encoding(false),
                cancellationToken).ConfigureAwait(false);
            File.Move(temporaryPath, jsonPath, true);
        }
        catch
        {
            // 失败回滚：有原文件则用备份还原，原本无文件则删掉刚写出的目标
            try
            {
                if (hasOriginal)
                {
                    File.Copy(backupPath, jsonPath, true);
                }
                else if (File.Exists(jsonPath))
                {
                    File.Delete(jsonPath);
                }
            }
            catch (Exception)
            {
                backupKept = hasOriginal;
            }

            throw;
        }
        finally
        {
            TryDeleteQuietly(temporaryPath);
            if (!backupKept)
            {
                TryDeleteQuietly(backupPath);
            }
        }

        return new VersionFlattenResult
        {
            Flattened = true,
            ClientJarProviderId = jarProviderId,
            ConsumedParentIds = chain.Take(chain.Count - 1).Select(entry => entry.Id).ToList(),
        };
    }

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception)
        {
        }
    }

    public bool IsVersionReferenced(string minecraftDirectory, string versionId)
    {
        string versionsDirectory = Path.Combine(minecraftDirectory, "versions");
        if (!Directory.Exists(versionsDirectory))
        {
            return false;
        }

        try
        {
            foreach (string directory in Directory.EnumerateDirectories(versionsDirectory))
            {
                string id = Path.GetFileName(directory);
                if (id.Length == 0 || string.Equals(id, versionId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string jsonPath = Path.Combine(directory, id + ".json");
                if (!File.Exists(jsonPath))
                {
                    continue;
                }

                JsonObject? root;
                try
                {
                    root = JsonNode.Parse(File.ReadAllText(jsonPath, Encoding.UTF8)) as JsonObject;
                }
                catch (JsonException)
                {
                    return true;
                }
                catch (IOException)
                {
                    // 读取失败的版本无法证明引用关系，保守视为可能引用
                    return true;
                }

                if (root is not null &&
                    (string.Equals(TryGetNodeString(root, "inheritsFrom"), versionId,
                         StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(TryGetNodeString(root, "jar"), versionId,
                         StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return true;
        }

        return false;
    }

    private static async Task<List<(string Id, JsonObject Root)>> LoadChainAsync(
        string minecraftDirectory,
        string versionId,
        CancellationToken cancellationToken)
    {
        List<(string Id, JsonObject Root)> chain = [];
        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);
        string currentId = versionId;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!visited.Add(currentId))
            {
                throw new MinecraftLaunchException("版本继承出现循环：" + currentId);
            }

            if (chain.Count >= VersionLoader.MaximumInheritanceDepth)
            {
                throw new MinecraftLaunchException("版本继承层级过深。");
            }

            string jsonPath = VersionLoader.VersionJsonPath(minecraftDirectory, currentId);
            if (!File.Exists(jsonPath))
            {
                throw new MinecraftLaunchException("找不到版本配置：" + jsonPath);
            }

            JsonObject root;
            try
            {
                root = JsonNode.Parse(await File.ReadAllTextAsync(jsonPath, cancellationToken).ConfigureAwait(false))
                           as JsonObject
                       ?? throw new MinecraftLaunchException("版本配置不是有效 JSON：" + jsonPath);
            }
            catch (JsonException e)
            {
                throw new MinecraftLaunchException("版本配置不是有效 JSON：" + jsonPath, e);
            }

            chain.Add((currentId, root));
            string? parentId = TryGetNodeString(root, "inheritsFrom");
            if (string.IsNullOrWhiteSpace(parentId))
            {
                break;
            }

            currentId = VersionLoader.ValidateVersionId(parentId);
        }

        // 自最顶层依赖（原版）向实例方向合并
        chain.Reverse();
        return chain;
    }

    private static JsonObject MergeChain(string requestedVersionId, List<(string Id, JsonObject Root)> chain)
    {
        JsonObject merged = new();
        foreach (string propertyName in ScalarProperties)
        {
            if (LastChainValue(chain, propertyName) is JsonNode value)
            {
                merged[propertyName] = value.DeepClone();
            }
        }

        // 声明 id：链末（实例自身）声明的 id 优先，请求的目录名兜底
        string declaredId = requestedVersionId;
        foreach ((string _, JsonObject root) in chain)
        {
            string? value = TryGetNodeString(root, "id");
            if (!string.IsNullOrWhiteSpace(value))
            {
                declaredId = value;
            }
        }

        merged["id"] = declaredId;

        // logging 必须保留：log4j 配置声明只在原版 JSON 里
        foreach (string propertyName in ObjectProperties)
        {
            if (LastChainValue(chain, propertyName) is JsonNode value)
            {
                merged[propertyName] = value.DeepClone();
            }
        }

        // arguments：jvm / game 数组按父→子顺序拼接
        List<JsonNode> jvmArguments = [];
        List<JsonNode> gameArguments = [];
        bool hasArguments = false;
        foreach ((string _, JsonObject root) in chain)
        {
            if (root["arguments"] is not JsonObject arguments)
            {
                continue;
            }

            hasArguments = true;
            AppendArray(jvmArguments, arguments["jvm"]);
            AppendArray(gameArguments, arguments["game"]);
        }

        if (hasArguments)
        {
            JsonObject arguments = new();
            if (jvmArguments.Count > 0)
            {
                arguments["jvm"] = new JsonArray(jvmArguments.Select(node => (JsonNode?)node).ToArray());
            }

            if (gameArguments.Count > 0)
            {
                arguments["game"] = new JsonArray(gameArguments.Select(node => (JsonNode?)node).ToArray());
            }

            merged["arguments"] = arguments;
        }

        // libraries：按坐标键去重，子级覆盖，保持首次出现顺序
        Dictionary<string, int> libraryIndexes = new(StringComparer.Ordinal);
        List<JsonObject> libraries = [];
        foreach ((string _, JsonObject root) in chain)
        {
            if (root["libraries"] is not JsonArray chainLibraries)
            {
                continue;
            }

            foreach (JsonNode? library in chainLibraries)
            {
                if (library is not JsonObject libraryObject)
                {
                    continue;
                }

                string key = LibraryCoordinateKey(libraryObject);
                if (libraryIndexes.TryGetValue(key, out int existingIndex))
                {
                    libraries[existingIndex] = (JsonObject)libraryObject.DeepClone();
                }
                else
                {
                    libraryIndexes[key] = libraries.Count;
                    libraries.Add((JsonObject)libraryObject.DeepClone());
                }
            }
        }

        merged["libraries"] = new JsonArray(
            libraries.Select(library => (JsonNode?)library.DeepClone()).ToArray());
        return merged;
    }

    private static void AppendArray(List<JsonNode> target, JsonNode? source)
    {
        if (source is not JsonArray array)
        {
            return;
        }

        foreach (JsonNode? element in array)
        {
            if (element is not null)
            {
                target.Add(element.DeepClone());
            }
        }
    }

    private static JsonNode? LastChainValue(List<(string Id, JsonObject Root)> chain, string propertyName)
    {
        JsonNode? last = null;
        foreach ((string _, JsonObject root) in chain)
        {
            if (root[propertyName] is JsonNode value)
            {
                last = value.DeepClone();
            }
        }

        return last;
    }

    private static JsonObject? DownloadsClientNode(JsonObject root)
    {
        return root["downloads"] is JsonObject downloads && downloads["client"] is JsonObject client
            ? client
            : null;
    }

    private static string ResolveClientJarProviderId(List<(string Id, JsonObject Root)> chain)
    {
        string providerId = string.Empty;
        foreach ((string id, JsonObject root) in chain)
        {
            if (DownloadsClientNode(root) is not null)
            {
                providerId = id;
            }

            string? jarVersion = TryGetNodeString(root, "jar");
            if (!string.IsNullOrWhiteSpace(jarVersion))
            {
                providerId = VersionLoader.ValidateVersionId(jarVersion);
            }
        }

        return providerId;
    }

    private static string LibraryCoordinateKey(JsonObject library)
    {
        string? name = TryGetNodeString(library, "name");
        if (string.IsNullOrWhiteSpace(name))
        {
            return Guid.NewGuid().ToString("N");
        }

        string extension = string.Empty;
        string coordinate = name;
        int atIndex = name.IndexOf('@');
        if (atIndex >= 0)
        {
            extension = name[atIndex..];
            coordinate = name[..atIndex];
        }

        string[] parts = coordinate.Split(':');
        if (parts.Length < 3)
        {
            return name;
        }

        string classifier = parts.Length >= 4 ? parts[3] : string.Empty;
        string rules = library["rules"]?.ToJsonString() ?? string.Empty;
        return parts[0] + ":" + parts[1] + ":" + classifier + extension + "|" + rules;
    }

    private static string? TryGetNodeString(JsonObject parent, string name)
    {
        return parent[name] is JsonValue value && value.TryGetValue(out string? text) ? text : null;
    }
}
