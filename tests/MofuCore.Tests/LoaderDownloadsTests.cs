using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MofuCore.Config;
using MofuCore.Download.Cache;
using MofuCore.Download.Minecraft;
using MofuCore.Download.Modrinth;
using MofuCore.Launch;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 新增加载器家族（LiteLoader / Cleanroom / Legacy Fabric）与 Modrinth API 附加包（Fabric API / Quilt API / Legacy Fabric API）
/// 的版本列表、profile 生成与离线安装回归。全部用可注入的 HttpMessageHandler + 本地临时目录，不访问真实网络。
/// </summary>
[Collection("MinecraftDownloadSharedState")]
public sealed class LoaderDownloadsTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "test-data", "loader-dl-" + Guid.NewGuid().ToString("N"));
    private readonly DownloadSource _previousActive = DownloadSourceProvider.Active;
    private readonly DownloadSource? _previousFallback = DownloadSourceProvider.Fallback;
    private readonly string _previousMetadataDir = DownloadSettings.MetadataCacheDirectory;
    private readonly bool _previousCasEnabled = DownloadSettings.ContentAddressedCacheEnabled;
    private readonly HttpClient _client;
    private Func<HttpRequestMessage, HttpResponseMessage> _responder;

    public LoaderDownloadsTests()
    {
        Directory.CreateDirectory(_root);
        _responder = _ => new HttpResponseMessage(HttpStatusCode.NotFound);
        _client = new HttpClient(new DelegateHandler(request => _responder(request)));
        DownloadSettings.MetadataCacheDirectory = string.Empty;
        DownloadSettings.ContentAddressedCacheEnabled = false;
        DownloadSourceProvider.SetHttpForTests(_client);
        ModrinthApiClient.SetHttpForTests(_client);
        ModrinthApiClient.SetEndpoints(ModrinthApiClient.OfficialApiRoot, null);
        DownloadSourceProvider.SetActive(DownloadSources.Official);
        DownloadSourceProvider.SetFallback(null);
    }

    public void Dispose()
    {
        DownloadSourceProvider.SetHttpForTests(null);
        ModrinthApiClient.SetHttpForTests(null);
        ModrinthApiClient.ResetEndpoints();
        DownloadSourceProvider.SetActive(_previousActive);
        DownloadSourceProvider.SetFallback(_previousFallback);
        DownloadSettings.MetadataCacheDirectory = _previousMetadataDir;
        DownloadSettings.ContentAddressedCacheEnabled = _previousCasEnabled;
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void New_loader_kinds_are_appended_and_keep_existing_values()
    {
        Assert.Equal(0, (int)ModLoaderKind.Vanilla);
        Assert.Equal(1, (int)ModLoaderKind.Fabric);
        Assert.Equal(2, (int)ModLoaderKind.Quilt);
        Assert.Equal(3, (int)ModLoaderKind.Forge);
        Assert.Equal(4, (int)ModLoaderKind.NeoForge);
        Assert.Equal(5, (int)ModLoaderKind.OptiFine);
        Assert.Equal(6, (int)ModLoaderKind.LiteLoader);
        Assert.Equal(7, (int)ModLoaderKind.Cleanroom);
        Assert.Equal(8, (int)ModLoaderKind.LegacyFabric);
        Assert.Equal(9, (int)ModLoaderKind.FabricApi);
        Assert.Equal(10, (int)ModLoaderKind.QuiltApi);
        Assert.Equal(11, (int)ModLoaderKind.LegacyFabricApi);

        Assert.Equal("LiteLoader", ModLoaderInstaller.DisplayName(ModLoaderKind.LiteLoader));
        Assert.Equal("Cleanroom", ModLoaderInstaller.DisplayName(ModLoaderKind.Cleanroom));
        Assert.Equal("Legacy Fabric", ModLoaderInstaller.DisplayName(ModLoaderKind.LegacyFabric));
        Assert.Equal("Fabric API", ModLoaderInstaller.DisplayName(ModLoaderKind.FabricApi));
        Assert.Equal("Quilt API", ModLoaderInstaller.DisplayName(ModLoaderKind.QuiltApi));
        Assert.Equal("Legacy Fabric API", ModLoaderInstaller.DisplayName(ModLoaderKind.LegacyFabricApi));
    }

    [Theory]
    [InlineData(ModLoaderKind.Fabric, false, false)]
    [InlineData(ModLoaderKind.Quilt, false, false)]
    [InlineData(ModLoaderKind.Forge, true, false)]
    [InlineData(ModLoaderKind.NeoForge, true, false)]
    [InlineData(ModLoaderKind.OptiFine, true, false)]
    [InlineData(ModLoaderKind.LiteLoader, false, false)]
    [InlineData(ModLoaderKind.Cleanroom, true, false)]
    [InlineData(ModLoaderKind.LegacyFabric, false, false)]
    [InlineData(ModLoaderKind.FabricApi, false, true)]
    [InlineData(ModLoaderKind.QuiltApi, false, true)]
    [InlineData(ModLoaderKind.LegacyFabricApi, false, true)]
    public void RequiresInstaller_and_addon_kind_matrix(ModLoaderKind kind, bool requiresInstaller, bool isAddon)
    {
        ModLoaderVersionInfo info = new(kind, "1.20.1", "1.0.0", "test", true, "https://example.invalid/x");
        Assert.Equal(requiresInstaller, info.RequiresInstaller);
        Assert.Equal(isAddon, LoaderAddonDownload.IsAddonKind(kind));
    }

    [Fact]
    public void Default_instance_names_cover_new_families()
    {
        Assert.Equal("liteloader-20171128.144431-4-1.12.2",
            ModLoaderInstaller.DefaultInstanceName(ModLoaderKind.LiteLoader, "1.12.2", "20171128.144431-4"));
        Assert.Equal("liteloader-1.8.9", ModLoaderInstaller.DefaultInstanceName(ModLoaderKind.LiteLoader, "1.8.9", ""));
        Assert.Equal("cleanroom-0.6.13-alpha", ModLoaderInstaller.DefaultInstanceName(ModLoaderKind.Cleanroom, "1.12.2", "0.6.13-alpha"));
        Assert.Equal("cleanroom-1.12.2", ModLoaderInstaller.DefaultInstanceName(ModLoaderKind.Cleanroom, "1.12.2", ""));
        Assert.Equal("legacy-fabric-0.20.1-1.12.2", ModLoaderInstaller.DefaultInstanceName(ModLoaderKind.LegacyFabric, "1.12.2", "0.20.1"));
        Assert.Equal("fabric-api-1.21.1", ModLoaderInstaller.DefaultInstanceName(ModLoaderKind.FabricApi, "1.21.1", "0.116.0+1.21.1"));
        Assert.Equal("quilt-api-1.20.1", ModLoaderInstaller.DefaultInstanceName(ModLoaderKind.QuiltApi, "1.20.1", "7.7.0-beta.1"));
        Assert.Equal("legacy-fabric-api-1.12.2", ModLoaderInstaller.DefaultInstanceName(ModLoaderKind.LegacyFabricApi, "1.12.2", "0.6.0+1.12.2"));
    }

    [Fact]
    public void CreateVersion_builds_metadata_for_new_families_and_rejects_unsupported_cleanroom()
    {
        ModLoaderVersionInfo lite = ModLoaderInstaller.CreateVersion(ModLoaderKind.LiteLoader, "1.12.2", "20171128.144431-4");
        Assert.Equal(ModLoaderKind.LiteLoader, lite.Kind);
        Assert.Equal("LiteLoader 20171128.144431-4", lite.DisplayName);
        Assert.False(lite.IsStable);
        Assert.False(lite.RequiresInstaller);
        Assert.EndsWith("liteloader-1.12.2-20171128.144431-4-release.jar", lite.InstallSource);

        ModLoaderVersionInfo old = ModLoaderInstaller.CreateVersion(ModLoaderKind.LiteLoader, "1.7.10", "1.7.10_04");
        Assert.True(old.IsStable);
        Assert.Equal("LiteLoader 1.7.10_04", old.DisplayName);

        ModLoaderVersionInfo clean = ModLoaderInstaller.CreateVersion(ModLoaderKind.Cleanroom, "1.12.2", "0.6.13-alpha");
        Assert.Equal(ModLoaderKind.Cleanroom, clean.Kind);
        Assert.Equal("Cleanroom 0.6.13-alpha", clean.DisplayName);
        Assert.Equal("https://hmcl.glavo.site/metadata/cleanroom/files/cleanroom-0.6.13-alpha-installer.jar", clean.InstallSource);
        Assert.True(clean.RequiresInstaller);
        Assert.False(clean.IsStable);

        ModLoaderVersionInfo legacy = ModLoaderInstaller.CreateVersion(ModLoaderKind.LegacyFabric, "1.12.2", "0.20.1");
        Assert.Equal("Legacy Fabric Loader 0.20.1", legacy.DisplayName);
        Assert.False(legacy.RequiresInstaller);
        Assert.Equal("https://meta.legacyfabric.net/v2/versions/loader/1.12.2/0.20.1/profile/json", legacy.InstallSource);

        Assert.Throws<InvalidOperationException>(() => ModLoaderInstaller.CreateVersion(ModLoaderKind.LiteLoader, "1.12.2", "not-a-version"));
        Assert.Throws<InvalidOperationException>(() => ModLoaderInstaller.CreateVersion(ModLoaderKind.LiteLoader, "1.21.1", "1.21.1"));
        Assert.Throws<InvalidOperationException>(() => ModLoaderInstaller.CreateVersion(ModLoaderKind.Cleanroom, "1.12.2", "0.7.0-alpha"));
        Assert.Throws<InvalidOperationException>(() => ModLoaderInstaller.CreateVersion(ModLoaderKind.Cleanroom, "1.20.1", "0.6.13-alpha"));
    }

    [Fact]
    public void LiteLoader_table_matches_hmcl_catalog()
    {
        IReadOnlyList<string> supported = LiteLoaderDownload.GetSupportedMinecraftVersions();
        Assert.Equal(16, supported.Count);
        Assert.Contains("1.5.2", supported);
        Assert.Contains("1.8.9", supported);
        Assert.Contains("1.12.2", supported);

        ModLoaderVersionInfo only = Assert.Single(LiteLoaderDownload.GetVersions("1.12.2"));
        Assert.Equal(ModLoaderKind.LiteLoader, only.Kind);
        Assert.Equal("20171128.144431-4", only.LoaderVersion);
        Assert.Equal("LiteLoader 20171128.144431-4", only.DisplayName);
        Assert.False(only.IsStable);
        Assert.Equal(
            "https://repo.mumfrey.com/content/repositories/snapshots/com/mumfrey/liteloader/1.12.2-SNAPSHOT/liteloader-1.12.2-20171128.144431-4-release.jar",
            only.InstallSource);

        IReadOnlyList<ModLoaderVersionInfo> v1710 = LiteLoaderDownload.GetVersions("1.7.10");
        Assert.Equal(5, v1710.Count);
        Assert.Equal("1.7.10_04", v1710[0].LoaderVersion);
        Assert.True(v1710[0].IsStable);
        Assert.Equal("liteloader-1.7.10_04-1.7.10",
            ModLoaderInstaller.DefaultInstanceName(ModLoaderKind.LiteLoader, "1.7.10", "1.7.10_04"));

        ModLoaderVersionInfo snapshot = Assert.Single(LiteLoaderDownload.GetVersions("1.8.9"));
        Assert.Equal("20260727.184607-11", snapshot.LoaderVersion);
        Assert.False(snapshot.IsStable);

        ModLoaderVersionInfo stable18 = Assert.Single(LiteLoaderDownload.GetVersions("1.8"));
        Assert.Equal("1.8", stable18.LoaderVersion);
        Assert.True(stable18.IsStable);

        Assert.Empty(LiteLoaderDownload.GetVersions("1.21.1"));
    }

    [Fact]
    public async Task LiteLoader_install_writes_launchwrapper_profile_and_flattens()
    {
        PrepareVanilla("1.12.2");
        ModLoaderVersionInfo version = ModLoaderInstaller.CreateVersion(ModLoaderKind.LiteLoader, "1.12.2", "20171128.144431-4");

        string id = await ModLoaderInstaller.InstallAsync(version, _root, instanceName: null);

        Assert.Equal("liteloader-20171128.144431-4-1.12.2", id);
        string jsonPath = Path.Combine(_root, "versions", id, id + ".json");
        Assert.True(File.Exists(jsonPath));
        using JsonDocument document = JsonDocument.Parse(await File.ReadAllTextAsync(jsonPath));
        JsonElement root = document.RootElement.Clone();
        Assert.Equal(id, root.GetProperty("id").GetString());
        Assert.Equal("net.minecraft.launchwrapper.Launch", root.GetProperty("mainClass").GetString());
        Assert.False(root.TryGetProperty("inheritsFrom", out _));
        string gameArgs = root.GetProperty("arguments").GetProperty("game").GetRawText();
        Assert.Contains("--tweakClass", gameArgs, StringComparison.Ordinal);
        Assert.Contains(LiteLoaderDownload.TweakClass, gameArgs, StringComparison.Ordinal);

        JsonElement liteloader = root.GetProperty("libraries").EnumerateArray()
            .Single(library => (library.GetProperty("name").GetString() ?? string.Empty).StartsWith("com.mumfrey:liteloader:", StringComparison.Ordinal));
        Assert.Equal("com.mumfrey:liteloader:20171128.144431-4", liteloader.GetProperty("name").GetString());
        Assert.EndsWith(
            "liteloader-1.12.2-20171128.144431-4-release.jar",
            liteloader.GetProperty("downloads").GetProperty("artifact").GetProperty("url").GetString(),
            StringComparison.Ordinal);
        Assert.Contains("net.minecraft:launchwrapper", root.GetProperty("libraries").GetRawText(), StringComparison.Ordinal);

        Assert.Equal(ModLoaderKind.LiteLoader, InstanceUpdate.DetectCurrentLoader(root));
        Assert.True(File.Exists(Path.Combine(_root, "versions", id, id + ".jar")));
    }

    [Fact]
    public async Task LegacyFabric_versions_come_from_legacy_meta_and_install_flattens()
    {
        PrepareVanilla("1.12.2");
        const string listJson = """
        [
          {"loader":{"version":"0.20.1","stable":false},"intermediary":{"version":"1.12.2"}},
          {"loader":{"version":"0.20.0","stable":true},"intermediary":{"version":"1.12.2"}},
          {"loader":{"version":"0.21.0-beta.1","stable":false},"intermediary":{"version":"1.12.2"}}
        ]
        """;
        const string profileJson = """
        {"id":"legacy-fabric-0.20.1-1.12.2","inheritsFrom":"1.12.2","type":"release","mainClass":"net.fabricmc.loader.impl.launch.knot.KnotClient","arguments":{"game":[],"jvm":["-DFabricMcEmu= net.minecraft.client.main.Main "]},"libraries":[{"name":"net.fabricmc:fabric-loader:0.16.0"},{"name":"net.legacyfabric:intermediary:1.12.2"}]}
        """;
        List<string> requested = [];
        _responder = request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            requested.Add(url);
            if (url == "https://meta.legacyfabric.net/v2/versions/loader/1.12.2") return Json(listJson);
            if (url == "https://meta.legacyfabric.net/v2/versions/loader/1.12.2/0.20.1/profile/json") return Json(profileJson);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        IReadOnlyList<ModLoaderVersionInfo> versions = await ModLoaderInstaller.GetVersionsAsync(ModLoaderKind.LegacyFabric, "1.12.2");
        Assert.Equal(3, versions.Count);
        Assert.All(versions, item => Assert.Equal(ModLoaderKind.LegacyFabric, item.Kind));
        Assert.Equal("0.20.0", versions[0].LoaderVersion);
        Assert.True(versions[0].IsStable);
        ModLoaderVersionInfo target = versions.Single(item => item.LoaderVersion == "0.20.1");
        Assert.Equal("Legacy Fabric Loader 0.20.1", target.DisplayName);
        Assert.False(target.IsStable);
        Assert.False(target.RequiresInstaller);
        Assert.Equal("https://meta.legacyfabric.net/v2/versions/loader/1.12.2/0.20.1/profile/json", target.InstallSource);
        Assert.False(versions.Single(item => item.LoaderVersion == "0.21.0-beta.1").IsStable);

        string id = await ModLoaderInstaller.InstallAsync(target, _root, instanceName: null);

        Assert.Equal("legacy-fabric-0.20.1-1.12.2", id);
        Assert.Contains("https://meta.legacyfabric.net/v2/versions/loader/1.12.2/0.20.1/profile/json", requested);
        string jsonPath = Path.Combine(_root, "versions", id, id + ".json");
        Assert.True(File.Exists(jsonPath));
        using JsonDocument document = JsonDocument.Parse(await File.ReadAllTextAsync(jsonPath));
        JsonElement root = document.RootElement.Clone();
        Assert.Equal(id, root.GetProperty("id").GetString());
        Assert.Equal("net.fabricmc.loader.impl.launch.knot.KnotClient", root.GetProperty("mainClass").GetString());
        string libraries = root.GetProperty("libraries").GetRawText();
        Assert.Contains("net.legacyfabric:intermediary:1.12.2", libraries, StringComparison.Ordinal);
        Assert.Contains("net.fabricmc:fabric-loader:0.16.0", libraries, StringComparison.Ordinal);
        Assert.Equal(ModLoaderKind.LegacyFabric, InstanceUpdate.DetectCurrentLoader(root));
        Assert.True(File.Exists(Path.Combine(_root, "versions", id, id + ".jar")));
    }

    [Fact]
    public async Task Cleanroom_index_filters_unsupported_versions_and_builds_installer_links()
    {
        const string indexJson = """
        [
          {"name":"0.6.13-alpha","created_at":"2026-01-03T00:00:00Z"},
          {"name":"0.6.12-alpha","created_at":"2026-01-02T00:00:00Z"},
          {"name":"0.7.0-alpha","created_at":"2026-01-04T00:00:00Z"},
          {"name":"0.6.14-beta","created_at":"2026-01-01T00:00:00Z"},
          {"name":"garbage"},
          {"name":"0.6.13-alpha","created_at":"2026-01-03T00:00:00Z"}
        ]
        """;
        int requests = 0;
        _responder = request =>
        {
            requests++;
            return request.RequestUri!.AbsoluteUri == CleanroomDownload.IndexUrl
                ? Json(indexJson)
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        Assert.Empty(await ModLoaderInstaller.GetVersionsAsync(ModLoaderKind.Cleanroom, "1.20.1"));
        Assert.Equal(0, requests);

        IReadOnlyList<ModLoaderVersionInfo> versions = await ModLoaderInstaller.GetVersionsAsync(ModLoaderKind.Cleanroom, "1.12.2");
        Assert.Equal(["0.6.13-alpha", "0.6.12-alpha", "0.6.14-beta"], versions.Select(item => item.LoaderVersion).ToArray());
        Assert.All(versions, item =>
        {
            Assert.Equal(ModLoaderKind.Cleanroom, item.Kind);
            Assert.Equal("1.12.2", item.MinecraftVersion);
            Assert.True(item.RequiresInstaller);
            Assert.False(item.IsStable);
        });
        Assert.Equal("Cleanroom 0.6.13-alpha", versions[0].DisplayName);
        Assert.Equal(
            "https://hmcl.glavo.site/metadata/cleanroom/files/cleanroom-0.6.13-alpha-installer.jar",
            versions[0].InstallSource);
        Assert.Equal(CleanroomDownload.InstallerUrl("0.6.12-alpha"), versions[1].InstallSource);
        Assert.Throws<InvalidOperationException>(() => CleanroomDownload.InstallerUrl(" "));
        Assert.True(CleanroomDownload.IsSupportedIndexVersion("0.6.14-beta"));
        Assert.False(CleanroomDownload.IsSupportedIndexVersion("0.7.0-alpha"));
        Assert.False(CleanroomDownload.IsSupportedIndexVersion("1.0.0"));
    }

    [Fact]
    public async Task FabricApi_install_downloads_validated_jar_into_instance_mods()
    {
        const string instance = "fabric-test";
        string instanceDir = Path.Combine(_root, "versions", instance);
        Directory.CreateDirectory(instanceDir);
        await File.WriteAllTextAsync(
            Path.Combine(instanceDir, instance + ".json"),
            """{"id":"fabric-test","inheritsFrom":"1.21.1","mainClass":"net.fabricmc.loader.impl.launch.knot.KnotClient","libraries":[{"name":"net.fabricmc:fabric-loader:0.16.0"}]}""",
            new UTF8Encoding(false));

        byte[] payload = Encoding.UTF8.GetBytes("mofu-fabric-api-payload-0123456789");
        const string fileUrl = "https://cdn.modrinth.com/data/fabric-api/versions/abc/fabric-api-0.116.0.jar";
        string modrinth = ModrinthJson(
            ("0.116.0+1.21.1", "release", "2025-06-10T00:00:00Z", fileUrl, "fabric-api-0.116.0.jar", payload),
            ("0.115.0+1.21.1", "beta", "2025-05-01T00:00:00Z", "https://cdn.modrinth.com/data/fabric-api/versions/old/fabric-api-0.115.0.jar", "fabric-api-0.115.0.jar", payload));
        _responder = request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            if (url.StartsWith("https://api.modrinth.com/v2/project/fabric-api/version?", StringComparison.Ordinal)) return Json(modrinth);
            if (url == fileUrl) return Bytes(payload);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        IReadOnlyList<ModLoaderVersionInfo> versions = await ModLoaderInstaller.GetVersionsAsync(ModLoaderKind.FabricApi, "1.21.1");
        Assert.Equal(2, versions.Count);
        Assert.Equal("0.116.0+1.21.1", versions[0].LoaderVersion);
        Assert.True(versions[0].IsStable);
        Assert.Equal("Fabric API 0.116.0+1.21.1", versions[0].DisplayName);
        Assert.Equal(fileUrl, versions[0].InstallSource);
        Assert.False(versions[1].IsStable);
        Assert.False(versions[0].RequiresInstaller);

        string id = await ModLoaderInstaller.InstallAsync(versions[0], _root, instanceName: instance);
        Assert.Equal(instance, id);
        string modsDir = VersionIsolation.ResolveContentDirectory(_root, instance, "mods", YamlRead.DefaultVersionIsolation);
        string target = Path.Combine(modsDir, "fabric-api-0.116.0+1.21.1.jar");
        Assert.True(File.Exists(target));
        Assert.Equal(payload, await File.ReadAllBytesAsync(target));
        Assert.Empty(Directory.EnumerateFiles(modsDir, "*.mofu-download"));
        Assert.DoesNotContain(Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories), path => path.EndsWith(".mofu-download", StringComparison.Ordinal));

        // 已存在且哈希一致时幂等跳过下载覆盖，仍回报完成。
        RecordingProgress progress = new();
        string again = await ModLoaderInstaller.InstallAsync(versions[0], _root, instanceName: instance, progress: progress);
        Assert.Equal(instance, again);
        Assert.Equal(payload, await File.ReadAllBytesAsync(target));
        Assert.Contains(progress.Reports, item =>
            item.Percentage >= 100 &&
            item.Detail.Contains("fabric-api-0.116.0+1.21.1.jar", StringComparison.Ordinal));

        // 附加包必须显式指定目标实例。
        InvalidOperationException missing = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ModLoaderInstaller.InstallAsync(versions[0], _root, instanceName: null));
        Assert.Contains("目标实例名称", missing.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Addon_install_supports_quilt_and_legacy_fabric_targets()
    {
        string quiltDir = Path.Combine(_root, "versions", "quilt-test");
        Directory.CreateDirectory(quiltDir);
        await File.WriteAllTextAsync(
            Path.Combine(quiltDir, "quilt-test.json"),
            """{"id":"quilt-test","inheritsFrom":"1.20.1","mainClass":"org.quiltmc.loader.impl.launch.knot.KnotClient","libraries":[{"name":"org.quiltmc:quilt-loader:0.26.0"}]}""",
            new UTF8Encoding(false));
        string legacyDir = Path.Combine(_root, "versions", "legacy-fabric-test");
        Directory.CreateDirectory(legacyDir);
        await File.WriteAllTextAsync(
            Path.Combine(legacyDir, "legacy-fabric-test.json"),
            """{"id":"legacy-fabric-test","mainClass":"net.fabricmc.loader.impl.launch.knot.KnotClient","libraries":[{"name":"net.legacyfabric:intermediary:1.12.2"},{"name":"net.fabricmc:fabric-loader:0.16.0"}]}""",
            new UTF8Encoding(false));

        byte[] quiltPayload = Encoding.UTF8.GetBytes("mofu-quilt-api-payload");
        byte[] legacyPayload = Encoding.UTF8.GetBytes("mofu-legacy-fabric-api-payload");
        const string quiltUrl = "https://cdn.modrinth.com/data/qsl/versions/q1/qfapi-7.7.0-beta.1.jar";
        const string legacyUrl = "https://cdn.modrinth.com/data/legacy-fabric-api/versions/l1/legacy-fabric-api-0.6.0.jar";
        _responder = request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            if (url.StartsWith("https://api.modrinth.com/v2/project/qsl/version?", StringComparison.Ordinal))
            {
                return Json(ModrinthJson(("7.7.0-beta.1", "beta", "2025-04-01T00:00:00Z", quiltUrl, "qfapi-7.7.0-beta.1.jar", quiltPayload)));
            }
            if (url.StartsWith("https://api.modrinth.com/v2/project/legacy-fabric-api/version?", StringComparison.Ordinal))
            {
                return Json(ModrinthJson(("0.6.0+1.12.2", "release", "2025-03-01T00:00:00Z", legacyUrl, "legacy-fabric-api-0.6.0+1.12.2.jar", legacyPayload)));
            }
            if (url == quiltUrl) return Bytes(quiltPayload);
            if (url == legacyUrl) return Bytes(legacyPayload);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        ModLoaderVersionInfo quilt = Assert.Single(await ModLoaderInstaller.GetVersionsAsync(ModLoaderKind.QuiltApi, "1.20.1"));
        Assert.Equal("Quilt API 7.7.0-beta.1", quilt.DisplayName);
        Assert.False(quilt.IsStable);
        Assert.Equal(ModLoaderKind.QuiltApi, quilt.Kind);
        string quiltId = await ModLoaderInstaller.InstallAsync(quilt, _root, instanceName: "quilt-test");
        Assert.Equal("quilt-test", quiltId);
        string quiltMods = VersionIsolation.ResolveContentDirectory(_root, "quilt-test", "mods", YamlRead.DefaultVersionIsolation);
        string quiltTarget = Path.Combine(quiltMods, "quilt-api-7.7.0-beta.1.jar");
        Assert.True(File.Exists(quiltTarget));
        Assert.Equal(quiltPayload, await File.ReadAllBytesAsync(quiltTarget));

        ModLoaderVersionInfo legacy = Assert.Single(await ModLoaderInstaller.GetVersionsAsync(ModLoaderKind.LegacyFabricApi, "1.12.2"));
        Assert.Equal("Legacy Fabric API 0.6.0+1.12.2", legacy.DisplayName);
        Assert.True(legacy.IsStable);
        Assert.Equal(ModLoaderKind.LegacyFabricApi, legacy.Kind);
        string legacyId = await ModLoaderInstaller.InstallAsync(legacy, _root, instanceName: "legacy-fabric-test");
        Assert.Equal("legacy-fabric-test", legacyId);
        string legacyMods = VersionIsolation.ResolveContentDirectory(_root, "legacy-fabric-test", "mods", YamlRead.DefaultVersionIsolation);
        string legacyTarget = Path.Combine(legacyMods, "legacy-fabric-api-0.6.0+1.12.2.jar");
        Assert.True(File.Exists(legacyTarget));
        Assert.Equal(legacyPayload, await File.ReadAllBytesAsync(legacyTarget));
    }

    [Fact]
    public async Task Addon_install_requires_matching_loader_instance_and_rejects_tampered_payload()
    {
        string plainDir = Path.Combine(_root, "versions", "plain");
        Directory.CreateDirectory(plainDir);
        await File.WriteAllTextAsync(
            Path.Combine(plainDir, "plain.json"),
            """{"id":"plain","mainClass":"net.minecraft.client.main.Main","libraries":[]}""",
            new UTF8Encoding(false));
        ModLoaderVersionInfo api = ModLoaderInstaller.CreateVersion(ModLoaderKind.FabricApi, "1.21.1", "0.116.0+1.21.1");

        InvalidOperationException wrongTarget = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ModLoaderInstaller.InstallAsync(api, _root, instanceName: "plain"));
        Assert.Contains("不是 Fabric API 对应的加载器实例", wrongTarget.Message, StringComparison.Ordinal);

        InvalidOperationException missingTarget = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ModLoaderInstaller.InstallAsync(api, _root, instanceName: "no-such-instance"));
        Assert.Contains("不存在", missingTarget.Message, StringComparison.Ordinal);

        const string badInstance = "fabric-bad";
        string badDir = Path.Combine(_root, "versions", badInstance);
        Directory.CreateDirectory(badDir);
        await File.WriteAllTextAsync(
            Path.Combine(badDir, badInstance + ".json"),
            """{"id":"fabric-bad","inheritsFrom":"1.21.1","mainClass":"net.fabricmc.loader.impl.launch.knot.KnotClient","libraries":[{"name":"net.fabricmc:fabric-loader:0.16.0"}]}""",
            new UTF8Encoding(false));

        byte[] declared = Encoding.UTF8.GetBytes("expected-fabric-api-bytes");
        byte[] served = Encoding.UTF8.GetBytes("tampered-fabric-api-bytes");
        const string fileUrl = "https://cdn.modrinth.com/data/fabric-api/versions/bad/fabric-api-0.116.0.jar";
        string modrinth = ModrinthJson(("0.116.0+1.21.1", "release", "2025-06-10T00:00:00Z", fileUrl, "fabric-api-0.116.0.jar", declared));
        _responder = request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            if (url.StartsWith("https://api.modrinth.com/v2/project/fabric-api/version?", StringComparison.Ordinal)) return Json(modrinth);
            if (url == fileUrl) return Bytes(served);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        InvalidOperationException tampered = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ModLoaderInstaller.InstallAsync(api, _root, instanceName: badInstance));
        Assert.Contains("Fabric API 文件 SHA-1 校验失败", tampered.Message, StringComparison.Ordinal);

        string modsDir = VersionIsolation.ResolveContentDirectory(_root, badInstance, "mods", YamlRead.DefaultVersionIsolation);
        Assert.False(Directory.Exists(modsDir) && Directory.EnumerateFiles(modsDir).Any());
        Assert.DoesNotContain(Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories), path => path.EndsWith(".mofu-download", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Addon_metadata_recovers_from_official_broken_json_via_mirror_and_file_falls_back_after_mirror_503()
    {
        const string instance = "fabric-mirror-recovery";
        PrepareFabricInstance(instance);
        ModrinthApiClient.SetEndpoints(ModrinthApiClient.OfficialApiRoot, "https://mirror.test/v2");
        byte[] payload = Encoding.UTF8.GetBytes("verified-fabric-api-from-official");
        const string fileUrl = "https://cdn.modrinth.com/data/fabric-api/versions/abc/fabric-api-0.116.0.jar";
        const string mirrorFileUrl = "https://mirror.test/data/fabric-api/versions/abc/fabric-api-0.116.0.jar";
        string versionJson = ModrinthJson(("0.116.0+1.21.1", "release", "2025-06-10T00:00:00Z", fileUrl, "fabric-api-0.116.0.jar", payload));
        List<string> requests = [];
        _responder = request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            requests.Add(url);
            if (url.StartsWith("https://api.modrinth.com/v2/project/fabric-api/version?", StringComparison.Ordinal)) return Json("{broken");
            if (url.StartsWith("https://mirror.test/v2/project/fabric-api/version?", StringComparison.Ordinal)) return Json(versionJson);
            if (url == mirrorFileUrl) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            if (url == fileUrl) return Bytes(payload);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        IReadOnlyList<ModLoaderVersionInfo> versions = await ModLoaderInstaller.GetVersionsAsync(ModLoaderKind.FabricApi, "1.21.1");
        ModLoaderVersionInfo version = Assert.Single(versions);
        Assert.Equal("0.116.0+1.21.1", version.LoaderVersion);
        string id = await ModLoaderInstaller.InstallAsync(version, _root, instanceName: instance);
        Assert.Equal(instance, id);
        string target = Path.Combine(
            VersionIsolation.ResolveContentDirectory(_root, instance, "mods", YamlRead.DefaultVersionIsolation),
            "fabric-api-0.116.0+1.21.1.jar");
        Assert.Equal(payload, await File.ReadAllBytesAsync(target));
        Assert.Equal(
            [
                "https://api.modrinth.com/v2/project/fabric-api/version?game_versions=%5B%221.21.1%22%5D",
                "https://mirror.test/v2/project/fabric-api/version?game_versions=%5B%221.21.1%22%5D",
                "https://mirror.test/v2/project/fabric-api/version?game_versions=%5B%221.21.1%22%5D",
                mirrorFileUrl,
                fileUrl,
            ],
            requests);
        Assert.DoesNotContain(Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories), path => path.EndsWith(".mofu-download", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Addon_file_rejects_tampered_mirror_payload_and_installs_the_verified_official_copy()
    {
        const string instance = "fabric-mirror-tampered";
        PrepareFabricInstance(instance);
        ModrinthApiClient.SetEndpoints(ModrinthApiClient.OfficialApiRoot, "https://mirror.test/v2");
        ModrinthApiClient.SetMirrorPolicy(allowMirror: true, preferMirror: true);
        byte[] payload = Encoding.UTF8.GetBytes("verified-fabric-api-expected-payload");
        byte[] tampered = (byte[])payload.Clone();
        tampered[0] ^= 0x20;
        const string fileUrl = "https://cdn.modrinth.com/data/fabric-api/versions/tampered/fabric-api-0.116.0.jar";
        const string mirrorFileUrl = "https://mirror.test/data/fabric-api/versions/tampered/fabric-api-0.116.0.jar";
        string versionJson = ModrinthJson(("0.116.0+1.21.1", "release", "2025-06-10T00:00:00Z", fileUrl, "fabric-api-0.116.0.jar", payload));
        List<string> requests = [];
        _responder = request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            requests.Add(url);
            if (url.StartsWith("https://mirror.test/v2/project/fabric-api/version?", StringComparison.Ordinal)) return Json(versionJson);
            if (url == mirrorFileUrl) return Bytes(tampered);
            if (url == fileUrl) return Bytes(payload);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        ModLoaderVersionInfo version = ModLoaderInstaller.CreateVersion(ModLoaderKind.FabricApi, "1.21.1", "0.116.0+1.21.1");
        string id = await ModLoaderInstaller.InstallAsync(version, _root, instanceName: instance);
        Assert.Equal(instance, id);
        string modsDir = VersionIsolation.ResolveContentDirectory(_root, instance, "mods", YamlRead.DefaultVersionIsolation);
        string target = Path.Combine(modsDir, "fabric-api-0.116.0+1.21.1.jar");
        Assert.Equal(payload, await File.ReadAllBytesAsync(target));
        Assert.Equal([mirrorFileUrl, fileUrl], requests.Skip(1));
        Assert.StartsWith("https://mirror.test/v2/project/fabric-api/version?", requests[0], StringComparison.Ordinal);
        Assert.Single(Directory.EnumerateFiles(modsDir));
        Assert.DoesNotContain(Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories), path => path.EndsWith(".mofu-download", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Addon_file_reports_all_failed_sources_and_writes_nothing_when_mirror_and_official_are_tampered()
    {
        const string instance = "fabric-all-bad";
        PrepareFabricInstance(instance);
        ModrinthApiClient.SetEndpoints(ModrinthApiClient.OfficialApiRoot, "https://mirror.test/v2");
        ModrinthApiClient.SetMirrorPolicy(allowMirror: true, preferMirror: true);
        byte[] declared = Encoding.UTF8.GetBytes("expected-fabric-api-bytes");
        byte[] served = Encoding.UTF8.GetBytes("tampered-fabric-api-bytes");
        Assert.Equal(declared.Length, served.Length);
        const string fileUrl = "https://cdn.modrinth.com/data/fabric-api/versions/allbad/fabric-api-0.116.0.jar";
        const string mirrorFileUrl = "https://mirror.test/data/fabric-api/versions/allbad/fabric-api-0.116.0.jar";
        string versionJson = ModrinthJson(("0.116.0+1.21.1", "release", "2025-06-10T00:00:00Z", fileUrl, "fabric-api-0.116.0.jar", declared));
        List<string> requests = [];
        _responder = request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            requests.Add(url);
            if (url.StartsWith("https://mirror.test/v2/project/fabric-api/version?", StringComparison.Ordinal)) return Json(versionJson);
            if (url == mirrorFileUrl || url == fileUrl) return Bytes(served);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        ModLoaderVersionInfo version = ModLoaderInstaller.CreateVersion(ModLoaderKind.FabricApi, "1.21.1", "0.116.0+1.21.1");
        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ModLoaderInstaller.InstallAsync(version, _root, instanceName: instance));
        Assert.Contains("所有下载源均无法提供校验通过的 Fabric API 文件（共尝试 2 个地址）", error.Message, StringComparison.Ordinal);
        Assert.Contains("Fabric API 文件 SHA-1 校验失败", error.Message, StringComparison.Ordinal);
        Assert.Equal([mirrorFileUrl, fileUrl], requests.Skip(1));
        Assert.IsType<AggregateException>(error.InnerException);
        string modsDir = VersionIsolation.ResolveContentDirectory(_root, instance, "mods", YamlRead.DefaultVersionIsolation);
        Assert.False(Directory.Exists(modsDir) && Directory.EnumerateFiles(modsDir).Any());
        Assert.DoesNotContain(Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories), path => path.EndsWith(".mofu-download", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Addon_metadata_rejects_both_corrupt_sources_without_returning_an_empty_version_list_or_caching_failure()
    {
        ModrinthApiClient.SetEndpoints(ModrinthApiClient.OfficialApiRoot, "https://mirror.test/v2");
        List<string> requests = [];
        _responder = request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            requests.Add(url);
            if (url.StartsWith("https://api.modrinth.com/v2/project/fabric-api/version?", StringComparison.Ordinal)) return Json("not-json-official");
            if (url.StartsWith("https://mirror.test/v2/project/fabric-api/version?", StringComparison.Ordinal)) return Json("not-json-mirror");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        for (int round = 0; round < 2; round++)
        {
            InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => ModLoaderInstaller.GetVersionsAsync(ModLoaderKind.FabricApi, "1.21.1"));
            Assert.Contains("官方（api.modrinth.com）与国内镜像（mirror.test）均未返回数据", error.Message, StringComparison.Ordinal);
            Assert.Contains("解析 Modrinth API 附加包版本列表失败", error.Message, StringComparison.Ordinal);
        }
        Assert.Equal(6, requests.Count);
        Assert.StartsWith("https://api.modrinth.com/v2/project/fabric-api/version?", requests[0], StringComparison.Ordinal);
        Assert.StartsWith("https://mirror.test/v2/project/fabric-api/version?", requests[1], StringComparison.Ordinal);
        Assert.StartsWith("https://api.modrinth.com/v2/project/fabric-api/version?", requests[2], StringComparison.Ordinal);
        Assert.StartsWith("https://api.modrinth.com/v2/project/fabric-api/version?", requests[3], StringComparison.Ordinal);
    }

    private void PrepareFabricInstance(string instanceName)
    {
        string directory = Path.Combine(_root, "versions", instanceName);
        Directory.CreateDirectory(directory);
        File.WriteAllText(
            Path.Combine(directory, instanceName + ".json"),
            """{"id":"__ID__","inheritsFrom":"1.21.1","mainClass":"net.fabricmc.loader.impl.launch.knot.KnotClient","libraries":[{"name":"net.fabricmc:fabric-loader:0.16.0"}]}"""
                .Replace("__ID__", instanceName, StringComparison.Ordinal),
            new UTF8Encoding(false));
    }

    private void PrepareVanilla(string minecraftVersion)
    {
        string directory = Path.Combine(_root, "versions", minecraftVersion);
        Directory.CreateDirectory(directory);
        File.WriteAllText(
            Path.Combine(directory, minecraftVersion + ".json"),
            """{"id":"__MC__","type":"release","mainClass":"net.minecraft.client.main.Main","downloads":{"client":{"url":"https://example.invalid/client.jar","sha1":"0000000000000000000000000000000000000000","size":3}},"libraries":[]}"""
                .Replace("__MC__", minecraftVersion, StringComparison.Ordinal),
            new UTF8Encoding(false));
        File.WriteAllBytes(Path.Combine(directory, minecraftVersion + ".jar"), [1, 2, 3]);
    }

    private static string ModrinthJson(
        params (string VersionNumber, string VersionType, string Published, string Url, string FileName, byte[] Payload)[] items)
    {
        var array = items.Select((item, index) => new
        {
            id = "ver-" + index,
            project_id = "test-project",
            version_number = item.VersionNumber,
            version_type = item.VersionType,
            date_published = item.Published,
            game_versions = new[] { "1.21.1" },
            loaders = new[] { "fabric" },
            files = new[]
            {
                new
                {
                    url = item.Url,
                    filename = item.FileName,
                    primary = true,
                    size = item.Payload.LongLength,
                    hashes = new Dictionary<string, string>
                    {
                        ["sha1"] = Convert.ToHexStringLower(SHA1.HashData(item.Payload)),
                        ["sha512"] = Convert.ToHexStringLower(SHA512.HashData(item.Payload)),
                    },
                },
            },
        }).ToArray();
        return JsonSerializer.Serialize(array);
    }

    private static HttpResponseMessage Json(string json)
        => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [Fact]
    public void LiteLoader_official_urls_are_trusted_and_have_bmcl_maven_candidates()
    {
        DownloadSourceProvider.SetActive(DownloadSources.Official);
        DownloadSourceProvider.SetFallback(DownloadSources.Official);
        const string url = "https://dl.liteloader.com/repo/com/mumfrey/liteloader/1.10.2/liteloader-1.10.2.jar";

        DownloadSourceProvider.EnsureAllowedUrl(url);
        DownloadSourceProvider.EnsureAllowedUrl("https://repo.mumfrey.com/content/repositories/snapshots/com/mumfrey/liteloader/1.12.2-SNAPSHOT/test.jar");

        IReadOnlyList<string> candidates = DownloadSourceProvider.GetCandidateUrls(url);
        Assert.Contains("https://bmclapi2.bangbang93.com/maven/com/mumfrey/liteloader/1.10.2/liteloader-1.10.2.jar", candidates);
    }

    [Fact]
    public void Cleanroom_repository_urls_include_official_alternate_root_candidate()
    {
        DownloadSourceProvider.SetActive(DownloadSources.Official);
        DownloadSourceProvider.SetFallback(DownloadSources.Official);
        const string url = "https://repo.cleanroommc.com/releases/com/cleanroommc/lwjglxx/1.1.22/lwjglxx-1.1.22.jar";

        IReadOnlyList<string> candidates = DownloadSourceProvider.GetCandidateUrls(url);

        Assert.Contains("https://maven.cleanroommc.com/com/cleanroommc/lwjglxx/1.1.22/lwjglxx-1.1.22.jar", candidates);
    }

    [Fact]
    public void Cleanroom_declared_repository_hosts_are_trusted_without_wildcards()
    {
        DownloadSourceProvider.EnsureAllowedUrl("https://repo.cleanroommc.com/releases/com/cleanroommc/cleanmix/0.7.2/cleanmix-0.7.2.jar");
        DownloadSourceProvider.EnsureAllowedUrl("https://maven.cleanroommc.com/com/cleanroommc/lwjglxx/1.1.22/lwjglxx-1.1.22.jar");
        DownloadSourceProvider.EnsureAllowedUrl("https://maven.arcseekers.com/releases/de/oceanlabs/mcp/mcp_config/1.12.2/mcp_config-1.12.2.zip");

        Assert.Throws<InvalidOperationException>(() => DownloadSourceProvider.EnsureAllowedUrl(
            "https://repo.cleanroommc.com.evil.example/releases/fake.jar"));
        Assert.Throws<InvalidOperationException>(() => DownloadSourceProvider.EnsureAllowedUrl(
            "http://maven.cleanroommc.com/com/cleanroommc/fake.jar"));
    }

    private static HttpResponseMessage Bytes(byte[] payload)
        => new(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };

    private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    private sealed class RecordingProgress : IProgress<ModLoaderInstallProgress>
    {
        public List<ModLoaderInstallProgress> Reports { get; } = [];

        public void Report(ModLoaderInstallProgress value) => Reports.Add(value);
    }
}
