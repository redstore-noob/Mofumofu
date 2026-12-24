using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MofuCore.Download;
using MofuCore.Log;

namespace Mofumofu.Launcher.Services;

public static class GitHubUpdater
{
    public const string Repo = "redstore-noob/Mofumofu";

    /// <summary>本项目 Cloudflare Worker 代理基址（源码见仓库 deploy/worker，国内直连 GitHub 慢时走这里）。</summary>
    public const string ProxyBase = "https://update.project-mofumofu.online";

    /// <summary>GitHub 官方 API 基址（直连）。</summary>
    private const string GitHubBase = "https://api.github.com";

    /// <summary>代理域名：Worker 会把 Release 资产链接改写成这个域，下载校验必须放行。</summary>
    private static readonly string ProxyHost = new Uri(ProxyBase).Host;

    /// <summary>每页拉多少条 release（GitHub 上限 100）。</summary>
    private const int ReleasesPerPage = 100;

    /// <summary>
    /// 最多翻几页。release 按创建时间倒序返回，而我们要按 tag 版本号挑最高的，
    /// 两者顺序无关，所以必须翻完才敢说「已是最新」；页数封顶是为了不让一次检查
    /// 把未登录 API 的 60 次/小时配额吃光（3 页 = 300 条，每天一个 nightly 也够一年）。
    /// </summary>
    private const int MaxReleasePages = 3;

    /// <summary>
    /// 用列表接口而不是 /releases/latest：latest 只返回最新的非预发布 release，
    /// 预览版通道拿不到带 preview 后缀的版本。
    /// </summary>
    private static string ReleasesUrl(string apiBase, int page) =>
        $"{apiBase}/repos/{Repo}/releases?per_page={ReleasesPerPage}&page={page}";

    /// <summary>安装版更新用的单文件安装器资产名</summary>
    private const string InstallerAssetName = "Mofumofu-Setup-win-x64.exe";

    /// <summary>便携版更新用的单文件资产名</summary>
    private const string PortableAssetName = "Mofumofu-win-x64.exe";

    /// <summary>安装器装完会在安装目录写这个标记（见 Installer/src-shell/src/installer.rs）</summary>
    private const string InstallMarkerName = "mofumofu.install.json";

    private static readonly HttpClient ApiClient = CreateClient(TimeSpan.FromSeconds(30));

    private static HttpClient CreateClient(TimeSpan timeout)
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            // 下载大文件时不允许连接级超时杀掉慢速网络
            ConnectTimeout = TimeSpan.FromSeconds(20),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        })
        {
            Timeout = timeout,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mofumofu-Launcher-Updater");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    public sealed record ReleaseInfo(
        string Tag,
        string Name,
        string Notes,
        string? AssetUrl,
        string? AssetName,
        long AssetSize)
    {
        public string? AssetDigest { get; init; }
        public UpdateVersion Version { get; init; }
        public string? HtmlUrl { get; init; }
    }

    /// <summary>
    /// 取指定通道里版本号最高的已发布 release；通道里一个都没有时返回 null。
    /// 通道归属只看 tag 的版本号形态（纯数字=正式版，带 preview.x=预览版），不依赖 GitHub 的 prerelease 标记。
    /// Order 通道只收正式版；Rise 通道两者都收、取版本号最高者，因此预览用户也能收到更新的正式版。
    /// 线路按「设置 → 关于 → 更新来源」选择：默认走 Cloudflare 代理，代理不可用时回退 GitHub 直连；
    /// 明确选 GitHub 直连时不经过代理。
    /// </summary>
    public static async Task<ReleaseInfo?> GetLatestAsync(
        UpdateChannel channel,
        CancellationToken cancellationToken = default)
    {
        if (UpdateSources.Parse(LocalSettings.Current.UpdateSource) == UpdateSource.GitHub)
        {
            return await GetLatestFromAsync(GitHubBase, channel, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            return await GetLatestFromAsync(ProxyBase, channel, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or UpdateException)
        {
            // 代理线路被墙 / 边缘异常 / 返回了非预期内容：回退直连，别让一次更新检查整体失败。
            // 两路都失败时下面的调用会把异常抛给调用方。
            LogWrite.Write("WARN", "[Updater] 代理线路不可用，回退 GitHub 直连：" + ex.Message);
            return await GetLatestFromAsync(GitHubBase, channel, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 从指定基址翻页拉取（最多 MaxReleasePages 页）。接口按创建时间排序、与 tag 版本号顺序无关，
    /// 只看第一页可能把目标通道的新版本漏在后面几页里。
    /// </summary>
    private static async Task<ReleaseInfo?> GetLatestFromAsync(
        string apiBase,
        UpdateChannel channel,
        CancellationToken cancellationToken)
    {
        bool installed = IsInstalled();
        ReleaseInfo? best = null;

        for (int page = 1; page <= MaxReleasePages; page++)
        {
            using var response = await ApiClient.GetAsync(ReleasesUrl(apiBase, page), cancellationToken).ConfigureAwait(false);
            // 任何一页失败都直接抛出：宁可让「检查更新」报错，也不能只看前几页就告诉用户「已是最新」。
            EnsureOk(response);
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);

            if (json.RootElement.ValueKind != JsonValueKind.Array) break;

            int count = 0;
            foreach (var element in json.RootElement.EnumerateArray())
            {
                count++;
                if (element.TryGetProperty("draft", out var draftEl) && draftEl.ValueKind == JsonValueKind.True) continue;

                string candidateTag = element.TryGetProperty("tag_name", out var tagEl)
                    ? tagEl.GetString() ?? string.Empty
                    : string.Empty;
                if (!UpdateVersion.TryParse(candidateTag, out UpdateVersion candidate)) continue;
                if (!UpdateChannels.Matches(candidate, channel)) continue;
                if (best is not null && candidate <= best.Version) continue;

                best = ToReleaseInfo(element, candidate, installed);
            }

            // 不满一页说明已经是最后一页，再翻只会拿到空数组。
            if (count < ReleasesPerPage) break;
        }

        return best;
    }

    private static ReleaseInfo ToReleaseInfo(JsonElement root, UpdateVersion version, bool installed)
    {
        string tag = root.GetProperty("tag_name").GetString() ?? string.Empty;
        string name = root.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? string.Empty : string.Empty;
        string notes = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() ?? string.Empty : string.Empty;
        string? htmlUrl = root.TryGetProperty("html_url", out var htmlEl) ? htmlEl.GetString() : null;

        (string? url, string? assetName, long size, string? digest) = PickWindowsAsset(root, installed);
        return new ReleaseInfo(tag, name, notes, url, assetName, size)
        {
            AssetDigest = digest,
            Version = version,
            HtmlUrl = htmlUrl,
        };
    }

    /// <summary>
    /// 是否由安装器装出来的：安装器会在安装目录写一个标记文件，
    /// 便携版（单文件 exe 丢在任意目录）没有这个标记。
    /// </summary>
    public static bool IsInstalled() =>
        File.Exists(Path.Combine(AppContext.BaseDirectory, InstallMarkerName));

    public static bool IsNewer(UpdateVersion candidate) => candidate > CurrentVersion();

    public static UpdateVersion CurrentVersion()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (UpdateVersion.TryParse(informational, out var version)) return version;

        // 自编译快照版的 informational 版本不是版本号，退回程序集版本（本地构建为 0.0.0）。
        Version? assemblyVersion = assembly.GetName().Version;
        return assemblyVersion is null ? default : new UpdateVersion(assemblyVersion, null);
    }

    private static (string? Url, string? Name, long Size, string? Digest) PickWindowsAsset(JsonElement root, bool installed)
    {
        // 自动下载/替换只实现了 Windows exe（便携覆盖 + cmd 脚本 / NSIS 安装器）。
        // macOS / Linux 只挑 release 信息，AssetUrl 留空，由界面引导去发布页手动下载。
        if (!OperatingSystem.IsWindows()) return (null, null, 0, null);

        if (!root.TryGetProperty("assets", out var assets) || assets.GetArrayLength() == 0)
        {
            return (null, null, 0, null);
        }

        // 按资产名精确匹配：安装版只认安装器、便携版只认便携包。
        // 旧逻辑按「win + zip 优先」打分挑资产，两个 exe 同时存在时可能把安装器
        // 当成启动器覆盖掉，所以不再打分。
        string wanted = installed ? InstallerAssetName : PortableAssetName;
        foreach (var asset in assets.EnumerateArray())
        {
            string assetName = asset.GetProperty("name").GetString() ?? string.Empty;
            if (!string.Equals(assetName, wanted, StringComparison.OrdinalIgnoreCase)) continue;
            // 远端资产名先过白名单：拒绝路径分隔符、.. 及 cmd 元字符，避免越界写文件与命令注入
            if (!IsSafeAssetName(assetName)) continue;

            string? url = asset.TryGetProperty("browser_download_url", out var urlEl) ? urlEl.GetString() : null;
            if (string.IsNullOrEmpty(url)) continue;
            long size = asset.TryGetProperty("size", out var sizeEl) ? sizeEl.GetInt64() : 0;
            string? digest = asset.TryGetProperty("digest", out var digestEl) ? digestEl.GetString() : null;
            return (url, assetName, size, digest);
        }

        return (null, null, 0, null);
    }

    /// <summary>把 HTTP 失败翻译成带分类的更新错误：状态码决定给用户看「限流」还是「服务器出错」。</summary>
    private static void EnsureOk(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;

        throw new UpdateException(
            UpdateErrorText.FromStatus(response.StatusCode),
            $"更新接口返回 {(int)response.StatusCode} {response.ReasonPhrase}");
    }

    private static bool IsSafeAssetName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 255) return false;
        if (name is "." or "..") return false;
        foreach (char c in name)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '.' && c != '-' && c != '_') return false;
        }
        return true;
    }

    /// <summary>代理域名（update.…）：走代理时资产链接指向这里，必须与 GitHub 自有域同等信任。</summary>
    private static bool IsProxyHost(string host) =>
        host.Equals(ProxyHost, StringComparison.OrdinalIgnoreCase);

    private static bool IsGitHubHost(string host)
    {
        return host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase)
            || host.Equals("githubusercontent.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    public static string? NormalizeSha256(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest)) return null;
        string value = digest.Trim();
        const string prefix = "sha256:";
        if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            value = value[prefix.Length..];
        }
        if (value.Length != 64) return null;
        foreach (char c in value)
        {
            if (!char.IsAsciiHexDigit(c)) return null;
        }
        return value;
    }

    /// <summary>
    /// fail-closed 校验将拼进 cmd 脚本的路径：拒绝所有 cmd 元字符与控制字符，
    /// 并去掉尾部反斜杠（否则 "dir\" 会转义收尾引号）。
    /// </summary>
    private static string ValidateCmdPath(string path, string description)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new UpdateException(UpdateErrorKind.InstallFailed, $"{description} 为空，已中止更新。");
        }
        foreach (char c in path)
        {
            if (c is '"' or '%' or '!' or '^' or '&' or '|' or '<' or '>' or '(' or ')' or '\r' or '\n'
                || char.IsControl(c))
            {
                throw new UpdateException(UpdateErrorKind.InstallFailed,
                    $"{description} 包含不允许的字符（U+{(int)c:X4}），已中止更新以避免命令注入。");
            }
        }
        return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    public static async Task<string> DownloadAsync(
        ReleaseInfo release,
        IProgress<double>? progress,
        CancellationToken cancellationToken = default)
    {
        if (release.AssetUrl is null)
        {
            throw new UpdateException(UpdateErrorKind.NoAsset, "该 release 没有可下载的更新包。");
        }

        // 下载地址必须 https 且落在 GitHub 自有域或本项目代理域：防止 release JSON 被篡改后把更新包指向外站
        if (!Uri.TryCreate(release.AssetUrl, UriKind.Absolute, out Uri? assetUri) ||
            assetUri.Scheme != Uri.UriSchemeHttps ||
            (!IsGitHubHost(assetUri.Host) && !IsProxyHost(assetUri.Host)))
        {
            throw new UpdateException(UpdateErrorKind.UnsafeAsset, "更新包下载地址非法（非 GitHub HTTPS 源），已中止下载。");
        }

        string assetName = release.AssetName ?? "update.bin";
        if (!IsSafeAssetName(assetName))
        {
            throw new UpdateException(UpdateErrorKind.UnsafeAsset, "更新包文件名包含非法字符，已中止下载。");
        }

        // fail-closed：GitHub Release API 的 assets 现已提供 digest。摘要缺失或格式非法一律中止，
        // 绝不让未经 SHA256 校验的包进入后续覆盖安装的流程。
        string? expectedDigest = NormalizeSha256(release.AssetDigest);
        if (expectedDigest is null)
        {
            throw new UpdateException(UpdateErrorKind.MissingDigest, "release 未提供合法的 SHA256 摘要，已中止更新以确保安装包完整性。");
        }

        string directory = UpdateDirectory();
        Directory.CreateDirectory(directory);
        // 上一次更新留下的安装包/脚本已经没用了（安装器跑完就退出，删不掉自己），下载前清掉。
        // 已下载包的记录文件（update.json）由 UpdatePackageStore 自己管，这里不能顺手删掉。
        foreach (string stale in Directory.GetFiles(directory))
        {
            if (string.Equals(Path.GetFileName(stale), UpdatePackageStore.FileName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                File.Delete(stale);
            }
            catch
            {
                // 还被占用就跳过，不影响本次下载
            }
        }

        string targetPath = Path.Combine(directory, assetName);
        long expectedSize = release.AssetSize > 0 ? release.AssetSize : 0;
        long receivedBytes = 0;
        try
        {
            // 统一交给高速下载器：分段/Range 续传/重试，并按 release 大小与 SHA256 摘要强校验。
            // 初始地址白名单与 digest fail-closed 预检仍保留在上方。
            await FastDownloader.DownloadFileAsync(
                new FastDownloadItem(
                    release.AssetUrl,
                    targetPath,
                    expectedSize,
                    Sha256: expectedDigest),
                4,
                delta =>
                {
                    if (progress is null || expectedSize <= 0) return;
                    long received = Interlocked.Add(ref receivedBytes, delta);
                    progress.Report(Math.Clamp(received * 100.0 / expectedSize, 0, 100));
                },
                cancellationToken).ConfigureAwait(false);
            return targetPath;
        }
        catch (InvalidOperationException ex)
        {
            DeleteDownloadArtifacts(targetPath);
            throw TranslateDownloadFailure(ex);
        }
        catch
        {
            // 取消/异常也不把半成品留在更新目录（与旧行为一致）。
            DeleteDownloadArtifacts(targetPath);
            throw;
        }
    }

    /// <summary>把 FastDownloader 的校验/网络失败还原为更新流程可分类的 <see cref="UpdateException"/>。</summary>
    private static UpdateException TranslateDownloadFailure(InvalidOperationException error)
    {
        string details = error.ToString();
        if (details.Contains("SHA-256 校验失败", StringComparison.Ordinal) ||
            details.Contains("SHA-512 校验失败", StringComparison.Ordinal))
        {
            return new UpdateException(UpdateErrorKind.ChecksumMismatch, "更新包 SHA256 校验失败，已中止下载。", error);
        }
        if (details.Contains("大小不匹配", StringComparison.Ordinal))
        {
            return new UpdateException(UpdateErrorKind.SizeMismatch, "更新包大小与 release 记录不一致，已中止下载。", error);
        }
        for (Exception? current = error; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException http)
            {
                return new UpdateException(UpdateErrorText.FromStatus(http.StatusCode), error.Message, error);
            }
            if (current is OperationCanceledException or TimeoutException)
            {
                return new UpdateException(UpdateErrorKind.Network, "更新包下载超时。", error);
            }
        }
        return new UpdateException(UpdateErrorKind.Unknown, error.Message, error);
    }

    private static void DeleteDownloadArtifacts(string targetPath)
    {
        try
        {
            if (File.Exists(targetPath)) File.Delete(targetPath);
        }
        catch
        {
        }
        for (int part = 0; part < 8; part++)
        {
            try
            {
                string partPath = targetPath + ".part" + part;
                if (File.Exists(partPath)) File.Delete(partPath);
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// 应用更新：安装版交给下载好的单文件安装器静默升级，便携版沿用「覆盖自身 exe」。
    /// </summary>
    public static void Apply(string downloadedPath)
    {
        if (IsInstalled())
        {
            ApplyInstalled(downloadedPath);
            return;
        }

        ApplyPortable(downloadedPath);
    }

    /// <summary>
    /// 安装版更新：把下载好的单文件安装器跑起来，由它静默覆盖当前安装目录。
    /// 安装器会先等本进程退出再写文件，装完按 --launch 重新拉起启动器；
    /// 安装目录当前用户写不进去（例如装在 Program Files）时由安装器自己提权重跑。
    /// </summary>
    private static void ApplyInstalled(string installerPath)
    {
        if (!File.Exists(installerPath))
        {
            throw new UpdateException(UpdateErrorKind.InstallFailed, "更新包不存在，已中止更新，当前版本保持不变。");
        }

        var startInfo = new ProcessStartInfo(installerPath)
        {
            UseShellExecute = false,
        };
        // 用 ArgumentList 而不是拼命令行字符串：安装目录可能带空格，交给运行时转义
        startInfo.ArgumentList.Add("--silent");
        startInfo.ArgumentList.Add("--dir");
        startInfo.ArgumentList.Add(AppContext.BaseDirectory.TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        startInfo.ArgumentList.Add("--wait-pid");
        startInfo.ArgumentList.Add(Environment.ProcessId.ToString());
        startInfo.ArgumentList.Add("--launch");

        Process? process;
        try
        {
            process = Process.Start(startInfo);
        }
        catch (Exception ex)
        {
            throw new UpdateException(UpdateErrorKind.InstallFailed, "无法启动安装器，已中止更新，当前版本保持不变。", ex);
        }
        if (process is null)
        {
            throw new InvalidOperationException("无法启动安装器，已中止更新，当前版本保持不变。");
        }
        process.Dispose(); // 安装器要等本进程退出后才覆盖文件，这里只校验启动成功并释放句柄

        Environment.Exit(0);
    }

    /// <summary>
    /// 便携版更新：写一个 cmd 脚本，等本进程退出后用下载好的 exe 覆盖自身，失败则回滚。
    /// </summary>
    private static void ApplyPortable(string downloadedPath)
    {
        // 所有将进入 cmd 脚本的路径先过 fail-closed 白名单校验并规范化（含去掉尾反斜杠）
        string? appExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(appExe))
        {
            throw new UpdateException(UpdateErrorKind.InstallFailed, "无法定位当前启动器可执行文件。");
        }
        appExe = ValidateCmdPath(appExe, "启动器可执行文件");

        string updateDir = UpdateDirectory();
        Directory.CreateDirectory(updateDir);
        string script = ValidateCmdPath(Path.Combine(updateDir, "update.cmd"), "更新脚本");
        string backup = ValidateCmdPath(appExe + ".old", "备份文件");
        string safeDownloaded = ValidateCmdPath(downloadedPath, "更新包");

        // 路径只出现在顶部的 set 行（值已校验），命令体一律用 %VAR% 引用，避免尾反斜杠转义引号
        string lines = string.Join(Environment.NewLine,
            "@echo off",
            "setlocal",
            "timeout /t 2 /nobreak >nul",
            $"set \"MFM_APP={appExe}\"",
            $"set \"MFM_BACKUP={backup}\"",
            $"set \"MFM_DOWNLOAD={safeDownloaded}\"",
            "if not exist \"%MFM_APP%\" goto :fail",
            "copy /y \"%MFM_APP%\" \"%MFM_BACKUP%\" >nul",
            "if errorlevel 1 goto :fail",
            "copy /y \"%MFM_DOWNLOAD%\" \"%MFM_APP%\" >nul",
            "if errorlevel 1 goto :rollback",
            "if not exist \"%MFM_APP%\" goto :rollback",
            "if exist \"%MFM_DOWNLOAD%\" del /f /q \"%MFM_DOWNLOAD%\"",
            "start \"\" \"%MFM_APP%\"",
            "del \"%~f0\" & exit /b 0",
            ":rollback",
            "copy /y \"%MFM_BACKUP%\" \"%MFM_APP%\" >nul",
            "start \"\" \"%MFM_APP%\"",
            "echo Mofumofu update failed; rolled back to the previous version.",
            "del \"%~f0\" & exit /b 1",
            ":fail",
            "echo Mofumofu update aborted; the current version is unchanged.",
            "del \"%~f0\" & exit /b 1");
        File.WriteAllText(script, lines);

        if (!File.Exists(script))
        {
            throw new UpdateException(UpdateErrorKind.InstallFailed, "更新脚本写入失败，已中止更新，当前版本保持不变。");
        }

        Process? process;
        try
        {
            process = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c \"{script}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            });
        }
        catch (Exception ex)
        {
            throw new UpdateException(UpdateErrorKind.InstallFailed, "无法启动更新脚本，已中止更新，当前版本保持不变。", ex);
        }
        if (process is null)
        {
            throw new InvalidOperationException("无法启动更新脚本，已中止更新，当前版本保持不变。");
        }
        process.Dispose(); // 脚本要等本进程退出后才替换文件，这里只校验启动成功并释放句柄

        Environment.Exit(0);
    }

    public static string UpdateDirectory() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Mofumofu.Launcher", "update");
}
