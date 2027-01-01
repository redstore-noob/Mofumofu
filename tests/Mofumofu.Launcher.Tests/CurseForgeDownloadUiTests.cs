using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using MofuCore.Download.CurseForge;
using MofuCore.Download.Modrinth;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using NekoUI.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// CurseForge 第二来源：来源筛选门槛、目录映射 / 排序 / 分页 / 离线错误、同一详情页（下载 / Mod信息 / 星图）、
/// 冲突检查映射、ResolveDownload 403 / 分发受限、原子下载 + SHA-1 校验与目标目录。
/// 全部通过注入的假 HTTP（真实 CurseForgeCatalog）与假文件抓取器完成，不访问真实网络。
/// </summary>
[Collection("AgentSettings")]
[Trait("Category", "UI")]
public sealed class CurseForgeDownloadUiTests
{
    private static readonly byte[] OnePixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private const string ModNewBytes = "curseforge-mod-new-content";
    private const string ModOldBytes = "curseforge-mod-old-content";
    private const string ShaderBytes = "curseforge-shader-payload";
    private const string ResourcePackBytes = "curseforge-resourcepack-payload";
    private const string FabricCoreBytes = "curseforge-fabric-core-dependency";
    private const string FabricApiBytes = "curseforge-fabric-api-dependency";
    private static readonly string ModNewSha1 = Sha1Hex(ModNewBytes);
    private static readonly string ModOldSha1 = Sha1Hex(ModOldBytes);
    private static readonly string ShaderSha1 = Sha1Hex(ShaderBytes);
    private static readonly string ResourcePackSha1 = Sha1Hex(ResourcePackBytes);
    private static readonly string FabricCoreSha1 = Sha1Hex(FabricCoreBytes);
    private static readonly string FabricApiSha1 = Sha1Hex(FabricApiBytes);

    private const string DescriptionHtml = "<h2>关于 JEI</h2><p>物品管理器 &amp; 配方查询 <b>工具</b>。</p><script>alert('xss')</script><ul><li>第一项</li><li>第二项</li></ul>";
    private const string NewChangelogHtml = "<p>新版更新：<b>修复了配方查询</b></p>";
    private const string OldChangelogHtml = "<p>旧版更新：<b>支持 1.21.1</b></p>";

    private static string Sha1Hex(string text) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    // ── 假 CurseForge HTTP 服务端（真实 CurseForgeCatalog 走这套 JSON） ──────────────

    private sealed class FakeCfServer
    {
        public string[] Screenshots { get; set; } = [];
        public int SearchTotalCount { get; set; } = 45;
        public List<Uri> Requests { get; } = new();

        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

        public static HttpResponseMessage Json(object payload) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json"),
        };

        public static HttpResponseMessage Status(HttpStatusCode code) => new(code)
        {
            Content = new StringContent("{\"error\":\"simulated\"}", Encoding.UTF8, "application/json"),
        };

        private static string QueryParam(Uri uri, string key)
        {
            foreach (string pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int equals = pair.IndexOf('=');
                if (equals <= 0) continue;
                if (string.Equals(pair[..equals], key, StringComparison.OrdinalIgnoreCase)) return Uri.UnescapeDataString(pair[(equals + 1)..]);
            }
            return string.Empty;
        }

        public HttpResponseMessage Respond(HttpRequestMessage request)
        {
            Uri uri = request.RequestUri!;
            Requests.Add(uri);
            string path = uri.AbsolutePath;
            return path switch
            {
                "/v1/mods/search" => Search(uri),
                "/v1/mods/238222" => Json(new { data = JeiProject() }),
                "/v1/mods/238222/description" => Json(new { data = DescriptionHtml }),
                "/v1/mods/238222/files" => Json(new { data = JeiFiles() }),
                "/v1/mods/238222/files/9002" => Json(new { data = JeiFileNew() }),
                "/v1/mods/238222/files/9001" => Json(new { data = JeiFileOld() }),
                "/v1/mods/238222/files/9002/changelog" => Json(new { data = NewChangelogHtml }),
                "/v1/mods/238222/files/9001/changelog" => Json(new { data = OldChangelogHtml }),
                "/v1/mods/238222/files/9002/download-url" => Json(new { data = "https://cdn.test/jei-1.21.4-15.3.0.jar" }),
                "/v1/mods/238222/files/9001/download-url" => Status(HttpStatusCode.Forbidden),
                "/v1/mods/306612/files" => Json(new { data = FabricApiFiles() }),
                "/v1/mods/306612/files/7002" => Json(new { data = FabricApiFile() }),
                "/v1/mods/112233/files" => Json(new { data = new[] { FabricCoreFile() } }),
                "/v1/mods/112233/files/8001" => Json(new { data = FabricCoreFile() }),
                "/v1/mods/4001" => Json(new { data = ShaderProject() }),
                "/v1/mods/4001/description" => Json(new { data = "<p>唯美光影</p>" }),
                "/v1/mods/4001/files" => Json(new { data = new[] { ShaderFile() } }),
                "/v1/mods/4001/files/9100" => Json(new { data = ShaderFile() }),
                "/v1/mods/4001/files/9100/changelog" => Json(new { data = "" }),
                "/v1/mods/4001/files/9100/download-url" => Json(new { data = "https://cdn.test/bliss-2.0.zip" }),
                "/v1/mods/4002" => Json(new { data = ResourcePackProject() }),
                "/v1/mods/4002/description" => Json(new { data = "" }),
                "/v1/mods/4002/files" => Json(new { data = new[] { ResourcePackFile() } }),
                "/v1/mods/4002/files/9200" => Json(new { data = ResourcePackFile() }),
                "/v1/mods/4002/files/9200/changelog" => Json(new { data = "" }),
                "/v1/mods/4002/files/9200/download-url" => Json(new { data = "https://cdn.test/fresh-pack-1.0.zip" }),
                _ => Status(HttpStatusCode.NotFound),
            };
        }

        private HttpResponseMessage Search(Uri uri)
        {
            int classId = int.TryParse(QueryParam(uri, "classId"), out int parsed) ? parsed : 0;
            object project = classId switch
            {
                CurseForgeClassIds.Shaders => ShaderProject(),
                CurseForgeClassIds.ResourcePacks => ResourcePackProject(),
                CurseForgeClassIds.Modpacks => ModpackProject(),
                _ => JeiProject(),
            };
            int index = int.TryParse(QueryParam(uri, "index"), out int parsedIndex) ? parsedIndex : 0;
            return Json(new
            {
                data = new[] { project },
                pagination = new { index, pageSize = 20, resultCount = 1, totalCount = SearchTotalCount },
            });
        }

        private object JeiProject() => new
        {
            id = 238222,
            gameId = 432,
            name = "Just Enough Items",
            slug = "jei",
            summary = "物品管理器与配方查询工具",
            links = new
            {
                websiteUrl = "https://www.curseforge.com/minecraft/mc-mods/jei",
                sourceUrl = "https://github.com/mezz/JustEnoughItems",
                issuesUrl = "",
                wikiUrl = "",
            },
            status = 4,
            downloadCount = 1234567,
            classId = 6,
            mainFileId = 9002,
            authors = new[] { new { id = 1, name = "mezz", url = "" } },
            categories = new[]
            {
                new { id = 1, name = "API and Library", slug = "api-and-library", url = "", classId = 6 },
                new { id = 2, name = "Optimization", slug = "optimization", url = "", classId = 6 },
            },
            logo = new { id = 1, modId = 238222, title = "logo", thumbnailUrl = "", url = "" },
            screenshots = Screenshots.Select((shot, order) => new
            {
                id = 20 + order,
                modId = 238222,
                title = order == 0 ? "物品列表" : "配方查询",
                description = order == 0 ? "第一张截图" : "第二张截图",
                thumbnailUrl = shot,
                url = shot,
                displayOrder = order + 1,
            }).ToArray(),
            latestFilesIndexes = new[]
            {
                new { gameVersion = "1.21.4", fileId = 9002, filename = "jei-1.21.4-15.3.0.jar", releaseType = 1, modLoader = 4 },
            },
            allowModDistribution = true,
            dateCreated = "2020-01-01T00:00:00Z",
            dateModified = "2026-01-02T10:00:00Z",
            dateReleased = "2020-01-01T00:00:00Z",
            latestFiles = Array.Empty<object>(),
        };

        private object JeiFileNew() => new
        {
            id = 9002,
            gameId = 432,
            modId = 238222,
            isAvailable = true,
            displayName = "JEI 15.3.0 for 1.21.4",
            fileName = "jei-1.21.4-15.3.0.jar",
            releaseType = 1,
            fileStatus = 4,
            fileDate = "2026-01-02T10:00:00Z",
            fileLength = 2097152,
            downloadCount = 1000,
            downloadUrl = "https://cdn.test/jei-1.21.4-15.3.0.jar",
            hashes = new[] { new { value = ModNewSha1, algo = 1 } },
            gameVersions = new[] { "1.21.4", "Fabric" },
            dependencies = new[]
            {
                new { modId = 306612, relationType = 3 },
                new { modId = 12345, relationType = 2 },
                new { modId = 55555, relationType = 5 },
            },
        };

        private object JeiFileOld() => new
        {
            id = 9001,
            gameId = 432,
            modId = 238222,
            isAvailable = true,
            displayName = "JEI 15.2.0 for 1.21.4",
            fileName = "jei-1.21.4-15.2.0.jar",
            releaseType = 2,
            fileStatus = 4,
            fileDate = "2025-12-01T10:00:00Z",
            fileLength = 1048576,
            downloadCount = 500,
            hashes = new[] { new { value = ModOldSha1, algo = 1 } },
            gameVersions = new[] { "1.21.4", "Fabric" },
            dependencies = Array.Empty<object>(),
        };

        private object[] JeiFiles() => [JeiFileNew(), JeiFileOld()];

        // 306612（Fabric API）作为 238222 声明的必需前置：列表里同时放不兼容游戏版本、较新的测试版和正式版，
        // 自动安装应过滤掉不兼容文件并优先选正式版；它还间接依赖 112233，用来验证多层递归。
        private object[] FabricApiFiles() => [FabricApiWrongGameFile(), FabricApiBetaFile(), FabricApiFile()];

        public static object FabricApiWrongGameFile() => new
        {
            id = 7001,
            gameId = 432,
            modId = 306612,
            isAvailable = true,
            displayName = "Fabric API 0.93.0 for 1.20.1",
            fileName = "fabric-api-0.93.0+1.20.1.jar",
            releaseType = 1,
            fileStatus = 4,
            fileDate = "2026-02-01T10:00:00Z",
            fileLength = 2048,
            downloadUrl = "https://cdn.test/fabric-api-0.93.0+1.20.1.jar",
            hashes = new[] { new { value = Sha1Hex("wrong-game"), algo = 1 } },
            gameVersions = new[] { "1.20.1", "Fabric" },
            dependencies = Array.Empty<object>(),
        };

        private static object FabricApiBetaFile() => new
        {
            id = 7003,
            gameId = 432,
            modId = 306612,
            isAvailable = true,
            displayName = "Fabric API 0.93.0-beta for 1.21.4",
            fileName = "fabric-api-0.93.0-beta+1.21.4.jar",
            releaseType = 2,
            fileStatus = 4,
            fileDate = "2026-01-20T10:00:00Z",
            fileLength = 2048,
            downloadUrl = "https://cdn.test/fabric-api-0.93.0-beta+1.21.4.jar",
            hashes = new[] { new { value = Sha1Hex("newer-beta"), algo = 1 } },
            gameVersions = new[] { "1.21.4", "Fabric" },
            dependencies = Array.Empty<object>(),
        };

        private static object FabricApiFile() => new
        {
            id = 7002,
            gameId = 432,
            modId = 306612,
            isAvailable = true,
            displayName = "Fabric API 0.92.0 for 1.21.4",
            fileName = "fabric-api-0.92.0+1.21.4.jar",
            releaseType = 1,
            fileStatus = 4,
            fileDate = "2026-01-05T10:00:00Z",
            fileLength = Encoding.UTF8.GetByteCount(FabricApiBytes),
            downloadCount = 4000,
            downloadUrl = "https://cdn.test/fabric-api-0.92.0+1.21.4.jar",
            hashes = new[] { new { value = FabricApiSha1, algo = 1 } },
            gameVersions = new[] { "1.21.4", "Fabric" },
            dependencies = new[]
            {
                new { modId = 112233, relationType = 3 },
                new { modId = 12345, relationType = 2 },
                new { modId = 55555, relationType = 5 },
            },
        };

        private static object FabricCoreFile() => new
        {
            id = 8001,
            gameId = 432,
            modId = 112233,
            isAvailable = true,
            displayName = "Fabric Core Library 1.0.0",
            fileName = "fabric-core-1.0.0.jar",
            releaseType = 1,
            fileStatus = 4,
            fileDate = "2025-12-20T10:00:00Z",
            fileLength = Encoding.UTF8.GetByteCount(FabricCoreBytes),
            downloadCount = 1200,
            downloadUrl = "https://cdn.test/fabric-core-1.0.0.jar",
            hashes = new[] { new { value = FabricCoreSha1, algo = 1 } },
            gameVersions = new[] { "1.21.4", "Fabric" },
            dependencies = Array.Empty<object>(),
        };

        private static object ShaderProject() => new
        {
            id = 4001,
            gameId = 432,
            name = "Bliss Shader",
            slug = "bliss-shader",
            summary = "唯美光影",
            links = new { websiteUrl = "https://www.curseforge.com/minecraft/shaders/bliss-shader", sourceUrl = "", issuesUrl = "", wikiUrl = "" },
            status = 4,
            downloadCount = 5432,
            classId = 6552,
            mainFileId = 9100,
            authors = new[] { new { id = 2, name = "X0nk", url = "" } },
            categories = new[] { new { id = 3, name = "Shaders", slug = "shaders", url = "", classId = 6552 } },
            logo = new { id = 2, modId = 4001, title = "logo", thumbnailUrl = "", url = "" },
            screenshots = Array.Empty<object>(),
            latestFilesIndexes = Array.Empty<object>(),
            allowModDistribution = true,
            dateCreated = "2024-01-01T00:00:00Z",
            dateModified = "2026-01-05T10:00:00Z",
            dateReleased = "2024-01-01T00:00:00Z",
            latestFiles = Array.Empty<object>(),
        };

        private static object ShaderFile() => new
        {
            id = 9100,
            gameId = 432,
            modId = 4001,
            isAvailable = true,
            displayName = "Bliss 2.0",
            fileName = "bliss-2.0.zip",
            releaseType = 1,
            fileStatus = 4,
            fileDate = "2026-01-05T10:00:00Z",
            fileLength = 1024,
            downloadCount = 100,
            downloadUrl = "https://cdn.test/bliss-2.0.zip",
            hashes = new[] { new { value = ShaderSha1, algo = 1 } },
            gameVersions = new[] { "1.21.4" },
            dependencies = Array.Empty<object>(),
        };

        private static object ResourcePackProject() => new
        {
            id = 4002,
            gameId = 432,
            name = "Fresh Pack",
            slug = "fresh-pack",
            summary = "清爽材质包",
            links = new { websiteUrl = "https://www.curseforge.com/minecraft/texture-packs/fresh-pack", sourceUrl = "", issuesUrl = "", wikiUrl = "" },
            status = 4,
            downloadCount = 987,
            classId = 12,
            mainFileId = 9200,
            authors = new[] { new { id = 3, name = "Pixel", url = "" } },
            categories = new[] { new { id = 4, name = "16x", slug = "16x", url = "", classId = 12 } },
            logo = new { id = 3, modId = 4002, title = "logo", thumbnailUrl = "", url = "" },
            screenshots = Array.Empty<object>(),
            latestFilesIndexes = Array.Empty<object>(),
            allowModDistribution = true,
            dateCreated = "2024-02-01T00:00:00Z",
            dateModified = "2026-01-06T10:00:00Z",
            dateReleased = "2024-02-01T00:00:00Z",
            latestFiles = Array.Empty<object>(),
        };

        private static object ResourcePackFile() => new
        {
            id = 9200,
            gameId = 432,
            modId = 4002,
            isAvailable = true,
            displayName = "Fresh Pack 1.0",
            fileName = "fresh-pack-1.0.zip",
            releaseType = 1,
            fileStatus = 4,
            fileDate = "2026-01-06T10:00:00Z",
            fileLength = 2048,
            downloadCount = 50,
            downloadUrl = "https://cdn.test/fresh-pack-1.0.zip",
            hashes = new[] { new { value = ResourcePackSha1, algo = 1 } },
            gameVersions = new[] { "1.21.4" },
            dependencies = Array.Empty<object>(),
        };

        private static object ModpackProject() => new
        {
            id = 5001,
            gameId = 432,
            name = "Sky Factory",
            slug = "sky-factory",
            summary = "空岛整合包",
            links = new { websiteUrl = "https://www.curseforge.com/minecraft/modpacks/sky-factory", sourceUrl = "", issuesUrl = "", wikiUrl = "" },
            status = 4,
            downloadCount = 50000,
            classId = 4471,
            mainFileId = 9300,
            authors = new[] { new { id = 4, name = "Team", url = "" } },
            categories = Array.Empty<object>(),
            logo = new { id = 4, modId = 5001, title = "logo", thumbnailUrl = "", url = "" },
            screenshots = Array.Empty<object>(),
            latestFilesIndexes = Array.Empty<object>(),
            allowModDistribution = true,
            dateCreated = "2024-03-01T00:00:00Z",
            dateModified = "2026-01-07T10:00:00Z",
            dateReleased = "2024-03-01T00:00:00Z",
            latestFiles = Array.Empty<object>(),
        };
    }

    private sealed class CfHandler(FakeCfServer server) : HttpMessageHandler
    {
        public FakeCfServer Server { get; } = server;
        public Func<HttpRequestMessage, HttpResponseMessage?>? Override { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpResponseMessage? overridden = Override?.Invoke(request);
            if (overridden is not null)
            {
                Server.Requests.Add(request.RequestUri!);
                return Task.FromResult(overridden);
            }
            return Task.FromResult(Server.Respond(request));
        }
    }

    private sealed class EmptyModrinthHandler : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"hits\":[],\"offset\":0,\"limit\":20,\"total_hits\":0}", Encoding.UTF8, "application/json"),
            });
        }
    }

    // ── 无头环境夹具 ──────────────────────────────────────────────────────────

    private sealed class TempAssets : IDisposable
    {
        private readonly string _directory;
        private readonly List<string> _files = new();

        public TempAssets()
        {
            _directory = Path.Combine(AppContext.BaseDirectory, "cf-ui-test-assets", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
            for (int i = 0; i < 3; i++)
            {
                string path = Path.Combine(_directory, "shot" + i + ".png");
                File.WriteAllBytes(path, OnePixelPng);
                _files.Add(path);
            }
        }

        public string Image(int index) => _files[Math.Abs(index) % _files.Count];

        public void Dispose()
        {
            try { Directory.Delete(_directory, true); } catch (Exception) { }
        }
    }

    private sealed class CfHarness : IDisposable
    {
        private readonly string _originalTab;
        private readonly string _originalStyle;
        private readonly string _originalTheme;
        private readonly string _originalKey;
        private readonly bool _originalAnimations;
        private readonly bool _originalMotion;
        private readonly string? _originalGameDir;
        private readonly bool _originalIsolation;
        private readonly bool _changedGameDir;

        public FakeCfServer Server { get; } = new();
        public CfHandler Handler { get; }
        public EmptyModrinthHandler Modrinth { get; } = new();
        public DownloadView View { get; }
        public Window Window { get; }
        public string TempGameDir { get; }
        public string InstanceId { get; } = "1.21.4-fabric";
        public List<string> FetcherCalls { get; } = new();
        public Func<string, string, long, string?, IProgress<long>?, CancellationToken, Task>? Fetcher { get; set; }

        public CfHarness(bool withKey = true, bool tempGame = false)
        {
            Handler = new CfHandler(Server);
            var settings = LocalSettings.Current;
            _originalTab = settings.DownloadActiveTab;
            _originalStyle = settings.UiStyle;
            _originalTheme = settings.Theme;
            _originalKey = settings.CurseForgeApiKey;
            _originalAnimations = UiAnimations.Enabled;
            _originalMotion = NekoUI.Services.NekoSwing.Enabled;
            _originalGameDir = null;
            _originalIsolation = YamlRead.DefaultVersionIsolation;
            settings.DownloadActiveTab = "tasks";
            settings.UiStyle = "oreui";
            settings.Theme = "dark";
            settings.CurseForgeApiKey = withKey ? "test-key" : string.Empty;
            ThemeManager.Apply("dark", "klein");
            UiAnimations.Enabled = false;
            NekoUI.Services.NekoSwing.Enabled = false;
            ModrinthApiClient.SetHttpForTests(new HttpClient(Modrinth));
            ModrinthResourceSearch.SetEndpoints("https://official.test/v2", null);

            TempGameDir = Path.Combine(AppContext.BaseDirectory, "cf-ui-test-gamedir", Guid.NewGuid().ToString("N"));
            if (tempGame)
            {
                _changedGameDir = true;
                _originalGameDir = YamlRead.GameDirectory;
                Directory.CreateDirectory(Path.Combine(TempGameDir, "versions", InstanceId));
                File.WriteAllText(Path.Combine(TempGameDir, "versions", InstanceId, InstanceId + ".json"), "{\"id\":\"" + InstanceId + "\",\"type\":\"release\"}");
                YamlRead.SaveDefaultVersionIsolation(true);
                YamlRead.SaveGameDirectory(TempGameDir);
            }

            View = new DownloadView();
            View.CurseForgeCatalogOverride = new CurseForgeCatalog("test-key", new HttpClient(Handler), "https://cf.test/v1");
            View.CurseForgeFileFetcher = async (url, tempPath, size, sha1, progress, token) =>
            {
                FetcherCalls.Add(url);
                if (Fetcher is not null)
                {
                    await Fetcher(url, tempPath, size, sha1, progress, token);
                    return;
                }
                throw new InvalidOperationException("测试未配置 CurseForgeFileFetcher");
            };
            Window = new Window { Width = 1400, Height = 900, Content = View };
            Window.Background = ThemeTokens.Brush("NekoBackgroundBrush");
            Window.Show();
            Relayout();
        }

        public void Relayout()
        {
            Dispatcher.UIThread.RunJobs();
            Window.Measure(new Size(Window.Width, Window.Height));
            Window.Arrange(new Rect(0, 0, Window.Width, Window.Height));
            Dispatcher.UIThread.RunJobs();
        }

        public void SelectTab(string name)
        {
            View.FindControl<NekoSideView>("SideTabs")!.SelectedItem = View.FindControl<NekoSideViewItem>("Tab" + name);
            Relayout();
        }

        public Control PanelRoot(string name) => Assert.Single(View.FindControl<Grid>(name + "Panel")!.Children);

        public void Dispose()
        {
            try
            {
                Window.Close();
                Dispatcher.UIThread.RunJobs();
            }
            catch (Exception) { }
            View.DeactivatePage();
            UiAnimations.Enabled = _originalAnimations;
            NekoUI.Services.NekoSwing.Enabled = _originalMotion;
            ModrinthApiClient.SetHttpForTests(null);
            ModrinthResourceSearch.ResetEndpoints();
            if (_changedGameDir)
            {
                YamlRead.SaveDefaultVersionIsolation(_originalIsolation);
                YamlRead.SaveGameDirectory(_originalGameDir!);
                try { Directory.Delete(TempGameDir, true); } catch (Exception) { }
            }
            var settings = LocalSettings.Current;
            settings.DownloadActiveTab = _originalTab;
            settings.UiStyle = _originalStyle;
            settings.Theme = _originalTheme;
            settings.CurseForgeApiKey = _originalKey;
            ThemeManager.Apply(_originalTheme, settings.AccentColor);
        }
    }

    // ── 小工具 ────────────────────────────────────────────────────────────────

    private static void Init()
    {
        Localization.Localization.Initialize();
        Localization.Localization.SetLanguage("zh-CN");
    }

    private static bool WaitFor(Func<bool> condition, int timeoutMs = 8000)
    {
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeoutMs)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return true;
            Thread.Sleep(20);
        }
        Dispatcher.UIThread.RunJobs();
        return condition();
    }

    private static void Click(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static void CollectInlines(Inline inline, List<string> parts)
    {
        switch (inline)
        {
            case Run run:
                if (!string.IsNullOrEmpty(run.Text)) parts.Add(run.Text);
                break;
            case Span span:
                foreach (Inline child in span.Inlines) CollectInlines(child, parts);
                break;
            case LineBreak:
                parts.Add("\n");
                break;
        }
    }

    private static string TextOf(Visual root)
    {
        var parts = new List<string>();
        foreach (Visual visual in root.GetVisualDescendants())
        {
            if (visual is not TextBlock text) continue;
            if (text.Inlines is { Count: > 0 } inlines)
            {
                // 富文本的一句话由多个 Run 组成，段内直接拼接、段间才换行；行内链接是独立控件，不重复计入文本。
                var runParts = new List<string>();
                foreach (Inline inline in inlines) CollectInlines(inline, runParts);
                string value = string.Concat(runParts);
                if (value.Length > 0) parts.Add(value);
            }
            else if (!string.IsNullOrEmpty(text.Text))
            {
                parts.Add(text.Text);
            }
        }
        return string.Join("\n", parts);
    }

    private static string QueryOf(Uri uri)
    {
        var decoded = new List<string>();
        foreach (string pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int equals = pair.IndexOf('=');
            decoded.Add(equals < 0 ? pair : pair[..equals] + "=" + Uri.UnescapeDataString(pair[(equals + 1)..]));
        }
        return "?" + string.Join("&", decoded);
    }

    private static string QueryParam(Uri uri, string key)
    {
        foreach (string pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int equals = pair.IndexOf('=');
            if (equals <= 0) continue;
            if (string.Equals(pair[..equals], key, StringComparison.OrdinalIgnoreCase)) return Uri.UnescapeDataString(pair[(equals + 1)..]);
        }
        return string.Empty;
    }

    private static string QueryParam(string query, string key)
    {
        foreach (string pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int equals = pair.IndexOf('=');
            if (equals <= 0) continue;
            if (string.Equals(pair[..equals], key, StringComparison.OrdinalIgnoreCase)) return pair[(equals + 1)..];
        }
        return string.Empty;
    }

    private static List<Uri> CfRequests(CfHarness env, string pathSuffix) =>
        env.Server.Requests.Where(uri => uri.AbsolutePath.EndsWith(pathSuffix, StringComparison.Ordinal)).ToList();

    private static List<Uri> CfSearches(CfHarness env) => CfRequests(env, "/mods/search");

    private static void SelectCurseForgeSource(CfHarness env, Control root)
    {
        ComboBox source = root.FindControl<ComboBox>("SourceFilter")!;
        source.SelectedItem = source.Items.Cast<object>().First(item => item!.ToString() == "CurseForge");
        env.Relayout();
    }

    private static ResourceDetailRequest CfDetail(string id, string slug, string title, string type, string description = "测试简介") =>
        new(ResourceDetailRequest.CurseForgeSource, id, slug, title, type, description, string.Empty);

    private static void OpenDetail(CfHarness env, ResourceDetailRequest request)
    {
        env.View.OpenResourceDetailForTests(request);
        env.Relayout();
    }

    private static Button VersionRow(CfHarness env, string nameFragment)
    {
        ItemsControl list = env.View.FindControl<ItemsControl>("DetailVersionList")!;
        return list.GetVisualDescendants().OfType<Button>()
            .First(button => button.Tag is object tag && tag.GetType().Name == "DetailVersionRow" &&
                             button.GetVisualDescendants().OfType<TextBlock>().Any(t => (t.Text ?? string.Empty).Contains(nameFragment, StringComparison.Ordinal)));
    }

    // ── ① 来源门槛 ────────────────────────────────────────────────────────────

    [Fact]
    public void Source_filter_stays_modrinth_only_and_hidden_without_curseforge_key()
    {
        HeadlessUi.Run(() =>
        {
            Init();
            using var env = new CfHarness(withKey: false);
            env.SelectTab("Mod");
            Control root = env.PanelRoot("Mod");
            ComboBox source = root.FindControl<ComboBox>("SourceFilter")!;
            Assert.Equal(1, source.ItemCount);
            Assert.Equal("Modrinth", source.SelectedItem!.ToString());
            Assert.False(root.FindControl<StackPanel>("SourceFilterGroup")!.IsVisible, "未配置 CurseForge API Key 时来源选择组保持隐藏");
            Assert.Empty(CfSearches(env));
        });
    }

    // ── ② CF 搜索：映射 / 排序 / 分页 / 行卡片 / 详情跳转返回 ─────────────────────

    [Fact]
    public void Curseforge_search_maps_facets_sort_pagination_and_rows_and_detail_back_returns_home()
    {
        HeadlessUi.Run(() =>
        {
            Init();
            using var env = new CfHarness();
            env.SelectTab("Mod");
            Control root = env.PanelRoot("Mod");
            ComboBox source = root.FindControl<ComboBox>("SourceFilter")!;
            ItemsControl list = root.FindControl<ItemsControl>("ResourceList")!;
            ComboBox gameVersion = root.FindControl<ComboBox>("GameVersionFilter")!;
            ComboBox loader = root.FindControl<ComboBox>("LoaderFilter")!;
            ComboBox sort = root.FindControl<ComboBox>("SortFilter")!;
            TextBox search = root.FindControl<TextBox>("Search")!;
            MofuPager pager = root.FindControl<MofuPager>("Pager")!;
            TextBlock count = root.FindControl<TextBlock>("Count")!;

            Assert.Equal(2, source.ItemCount);
            Assert.Equal(new[] { "Modrinth", "CurseForge" }, source.Items.Select(item => item!.ToString()).ToArray());
            Assert.True(root.FindControl<StackPanel>("SourceFilterGroup")!.IsVisible, "配置 Key 后显示来源选择组");
            Assert.True(WaitFor(() => list.ItemCount == 0 && env.Modrinth.Requests.Count >= 1), "默认来源仍走 Modrinth");

            SelectCurseForgeSource(env, root);
            Assert.True(WaitFor(() => CfSearches(env).Count >= 1 && list.ItemCount == 1), "切到 CurseForge 后应发出 CF 搜索并渲染卡片");
            Uri first = CfSearches(env)[0];
            string firstQuery = QueryOf(first);
            Assert.Equal("/v1/mods/search", first.AbsolutePath);
            Assert.Contains("gameId=432", firstQuery);
            Assert.Contains("classId=6", firstQuery);
            Assert.Contains("index=0", firstQuery);
            Assert.Contains("pageSize=20", firstQuery);
            Assert.Contains("sortField=6", firstQuery);
            Assert.Contains("sortOrder=desc", firstQuery);
            Assert.DoesNotContain("modLoaderType", firstQuery);
            Assert.DoesNotContain("searchFilter", firstQuery);
            Assert.Equal("共 45 项", count.Text);

            // 行卡片：标题 / 作者 / 描述 / 下载量 / 类型 / 分类中文化 / 加载器徽章 / 来源徽标。
            var rowTexts = list.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? string.Empty).ToList();
            Assert.Contains("JEI 物品管理器", rowTexts);
            Assert.Contains("mezz", rowTexts);
            Assert.Contains("物品管理器与配方查询工具", rowTexts);
            Assert.Contains("1.2M 下载", rowTexts);
            Assert.Contains("模组", rowTexts);
            Assert.Contains("优化", rowTexts);
            Assert.Contains("Fabric", rowTexts);
            Assert.Contains("CurseForge", rowTexts);
            Assert.DoesNotContain("详情", rowTexts);
            Assert.Equal(3, pager.PageCount);

            // 从列表打开 CF 详情 → 同一详情页；返回键回到下载首页，列表状态保留。
            Button row = list.GetVisualDescendants().OfType<Button>().First(button => button.Tag is ResourceItem && button.Classes.Contains("download-row"));
            Assert.Empty(row.GetVisualDescendants().OfType<Button>());
            Point rowEnd = row.TranslatePoint(new Point(row.Bounds.Width - 6, row.Bounds.Height / 2), env.Window)!.Value;
            env.Window.MouseDown(rowEnd, MouseButton.Left);
            env.Window.MouseUp(rowEnd, MouseButton.Left);
            env.Relayout();
            Assert.True(WaitFor(() =>
                    env.View.FindControl<TextBlock>("DetailTitleText")!.Text == "JEI 物品管理器" &&
                    env.View.FindControl<Grid>("DownloadDetailPage")!.IsVisible &&
                    !env.View.FindControl<Grid>("DownloadHome")!.IsVisible),
                "点击 CurseForge 行应打开 CF 详情并加载项目标题；实际标题=" + env.View.FindControl<TextBlock>("DetailTitleText")!.Text + "；详情可见=" + env.View.FindControl<Grid>("DownloadDetailPage")!.IsVisible + "；首页可见=" + env.View.FindControl<Grid>("DownloadHome")!.IsVisible + "；CF请求=" + string.Join(",", env.Server.Requests.Select(u => u.AbsolutePath)) + "；items=" + list.ItemCount);
            Assert.True(env.View.FindControl<Grid>("DownloadDetailPage")!.IsVisible, "打开的详情页应可见");
            Assert.False(env.View.FindControl<Grid>("DownloadHome")!.IsVisible);
            Assert.Equal("CurseForge", env.View.FindControl<TextBlock>("DetailTabHintText")!.Text);
            Click(env.View.FindControl<Button>("DetailPageBackButton")!);
            env.Relayout();
            Assert.True(env.View.FindControl<Grid>("DownloadHome")!.IsVisible, "CF 详情返回后回到下载首页");
            Assert.False(env.View.FindControl<Grid>("DownloadDetailPage")!.IsVisible);
            Assert.Equal(3, pager.PageCount);

            // 游戏版本筛选 → gameVersion；索引重置到 0。
            gameVersion.SelectedIndex = 1;
            env.Relayout();
            string gvKey = gameVersion.SelectedItem!.ToString()!;
            Assert.True(WaitFor(() => CfSearches(env).Count >= 2 && QueryParam(CfSearches(env)[^1], "gameVersion") == gvKey),
                "选择游戏版本后请求应带 gameVersion，实际：" + QueryOf(CfSearches(env)[^1]));
            Assert.DoesNotContain("modLoaderType", QueryOf(CfSearches(env)[^1]));

            // 加载器筛选：只有同时给了游戏版本才带 modLoaderType=4（Fabric）。
            loader.SelectedItem = loader.Items.Cast<object>().First(item => item!.ToString() == "Fabric");
            env.Relayout();
            Assert.True(WaitFor(() => CfSearches(env).Count >= 3 && QueryParam(CfSearches(env)[^1], "modLoaderType") == "4"),
                "选择 Fabric 后请求应带 modLoaderType=4，实际：" + QueryOf(CfSearches(env)[^1]));
            Assert.Equal(gvKey, QueryParam(CfSearches(env)[^1], "gameVersion"));
            Assert.Equal("0", QueryParam(CfSearches(env)[^1], "index"));

            // 分页：点第 2 页 → index = page * pageSize = 20；换排序后回到第 1 页。
            Button pageTwo = pager.GetVisualDescendants().OfType<Button>()
                .First(button => button.Content is TextBlock { Text: "2" });
            Click(pageTwo);
            env.Relayout();
            Assert.True(WaitFor(() => CfSearches(env).Count >= 4 && QueryParam(CfSearches(env)[^1], "index") == "20"),
                "翻到第 2 页后 index 应为 20，实际：" + QueryOf(CfSearches(env)[^1]));
            Assert.Equal("4", QueryParam(CfSearches(env)[^1], "modLoaderType"));

            sort.SelectedItem = sort.Items.Cast<object>().First(item => item!.ToString() == "最新发布");
            env.Relayout();
            Assert.True(WaitFor(() => CfSearches(env).Count >= 5 && QueryParam(CfSearches(env)[^1], "sortField") == "11"),
                "最新发布 → sortField=11，实际：" + QueryOf(CfSearches(env)[^1]));
            Assert.Equal("0", QueryParam(CfSearches(env)[^1], "index"));
            sort.SelectedItem = sort.Items.Cast<object>().First(item => item!.ToString() == "关注最多");
            env.Relayout();
            Assert.True(WaitFor(() => CfSearches(env).Count >= 6 && QueryParam(CfSearches(env)[^1], "sortField") == "2"),
                "关注最多 → Popularity(2)，实际：" + QueryOf(CfSearches(env)[^1]));
            sort.SelectedItem = sort.Items.Cast<object>().First(item => item!.ToString() == "最近更新");
            env.Relayout();
            Assert.True(WaitFor(() => CfSearches(env).Count >= 7 && QueryParam(CfSearches(env)[^1], "sortField") == "3"),
                "最近更新 → LastUpdated(3)，实际：" + QueryOf(CfSearches(env)[^1]));

            // 输入关键词：防抖后带 searchFilter；用户已手动选过排序，所以保持「最近更新」(LastUpdated=3) 不自动切回。
            search.Text = "sodium";
            Assert.True(WaitFor(() => CfSearches(env).Any(uri => QueryParam(uri, "searchFilter") == "sodium"), 6000),
                "输入关键词后应发出带 searchFilter 的 CF 请求");
            Uri keyword = CfSearches(env).Last(uri => QueryParam(uri, "searchFilter") == "sodium");
            Assert.Equal("3", QueryParam(keyword, "sortField"));
            Assert.Equal("0", QueryParam(keyword, "index"));
            Assert.Equal("4", QueryParam(keyword, "modLoaderType"));
            Assert.Equal("最近更新", sort.SelectedItem!.ToString());

            // 切回 Modrinth：恢复走 Modrinth（空结果），不再向 CF 发请求。
            int cfBefore = env.Server.Requests.Count;
            source.SelectedItem = source.Items.Cast<object>().First(item => item!.ToString() == "Modrinth");
            env.Relayout();
            Assert.True(WaitFor(() => env.Modrinth.Requests.Any(uri => Uri.UnescapeDataString(uri.Query).Contains("query=sodium"))),
                "切回 Modrinth 后搜索应走 Modrinth");
            Assert.Equal(cfBefore, env.Server.Requests.Count);
            Assert.Equal(0, list.ItemCount);
        });
    }

    [Fact]
    public void Curseforge_search_maps_shader_and_resourcepack_class_ids_and_ignores_loader_filter()
    {
        HeadlessUi.Run(() =>
        {
            Init();
            using var env = new CfHarness();
            env.SelectTab("Shader");
            Control root = env.PanelRoot("Shader");
            ItemsControl list = root.FindControl<ItemsControl>("ResourceList")!;
            ComboBox gameVersion = root.FindControl<ComboBox>("GameVersionFilter")!;
            ComboBox loader = root.FindControl<ComboBox>("LoaderFilter")!;
            SelectCurseForgeSource(env, root);
            Assert.True(WaitFor(() => CfSearches(env).Count >= 1 && list.ItemCount == 1), "光影标签应发出 CF 搜索");
            Assert.Equal("6552", QueryParam(CfSearches(env)[^1], "classId"));

            // 光影选中游戏版本 + Iris 加载器：CF 不支持光影加载器筛选 → 只带 gameVersion，不带 modLoaderType。
            gameVersion.SelectedIndex = 1;
            env.Relayout();
            string gvKey = gameVersion.SelectedItem!.ToString()!;
            Assert.True(WaitFor(() => CfSearches(env).Count >= 2 && QueryParam(CfSearches(env)[^1], "gameVersion") == gvKey));
            loader.SelectedItem = loader.Items.Cast<object>().First(item => item!.ToString() == "Iris");
            env.Relayout();
            Assert.True(WaitFor(() => CfSearches(env).Count >= 3 && QueryParam(CfSearches(env)[^1], "gameVersion") == gvKey));
            Assert.Equal("6552", QueryParam(CfSearches(env)[^1], "classId"));
            Assert.Equal(string.Empty, QueryParam(CfSearches(env)[^1], "modLoaderType"));

            // 资源包：classId=12，同样忽略 Minecraf 加载器筛选。
            env.SelectTab("ResourcePack");
            Control packRoot = env.PanelRoot("ResourcePack");
            SelectCurseForgeSource(env, packRoot);
            Assert.True(WaitFor(() => CfSearches(env).Count >= 4 && QueryParam(CfSearches(env)[^1], "classId") == "12"),
                "资源包标签应带 classId=12");
            ComboBox packLoader = packRoot.FindControl<ComboBox>("LoaderFilter")!;
            packLoader.SelectedItem = packLoader.Items.Cast<object>().First(item => item!.ToString() == "Minecraft");
            env.Relayout();
            Assert.True(WaitFor(() => CfSearches(env).Count >= 5));
            Assert.Equal(string.Empty, QueryParam(CfSearches(env)[^1], "modLoaderType"));
        });
    }

    [Fact]
    public void Curseforge_search_surfaces_readable_403_429_and_network_errors_and_retry_recovers()
    {
        HeadlessUi.Run(() =>
        {
            Init();
            using var env = new CfHarness();
            env.SelectTab("Mod");
            Control root = env.PanelRoot("Mod");
            ItemsControl list = root.FindControl<ItemsControl>("ResourceList")!;
            StackPanel offline = root.FindControl<StackPanel>("OfflineState")!;
            TextBlock offlineText = root.FindControl<TextBlock>("OfflineStateText")!;
            TextBlock offlineHint = root.FindControl<TextBlock>("OfflineStateHint")!;
            TextBlock hint = root.FindControl<TextBlock>("OfflineHint")!;
            Button retry = root.FindControl<Button>("RetryButton")!;
            ComboBox sort = root.FindControl<ComboBox>("SortFilter")!;

            // 403：明确的 API Key / 权限提示，离线态可见、可重试。
            env.Handler.Override = request => request.RequestUri!.AbsolutePath == "/v1/mods/search" ? FakeCfServer.Status(HttpStatusCode.Forbidden) : null;
            SelectCurseForgeSource(env, root);
            Assert.True(WaitFor(() => offline.IsVisible), "CF 搜索 403 应显示离线态");
            env.Relayout();
            Assert.Contains("Mod", offlineText.Text);
            Assert.Contains("403", offlineHint.Text);
            Assert.Contains("CurseForge", offlineHint.Text);
            Assert.Contains("API Key", offlineHint.Text);
            Assert.True(retry.IsVisible);
            Assert.False(root.FindControl<Border>("LoadingState")!.IsVisible);
            Assert.Equal(0, list.ItemCount);

            // 重试成功 → 列表恢复。
            env.Handler.Override = null;
            Click(retry);
            env.Relayout();
            Assert.True(WaitFor(() => list.ItemCount == 1 && !offline.IsVisible), "点击重试后应加载出 CF 列表");
            Assert.Equal("共 45 项", root.FindControl<TextBlock>("Count")!.Text);

            // 429：已有结果时保留旧列表，顶部提示条给出限流说明。
            env.Handler.Override = request => request.RequestUri!.AbsolutePath == "/v1/mods/search" ? FakeCfServer.Status((HttpStatusCode)429) : null;
            sort.SelectedItem = sort.Items.Cast<object>().First(item => item!.ToString() == "最新发布");
            env.Relayout();
            Assert.True(WaitFor(() => hint.IsVisible), "429 刷新失败时应显示顶部提示条");
            Assert.Contains("429", hint.Text);
            Assert.Contains("稍后重试", hint.Text);
            Assert.False(offline.IsVisible);
            Assert.Equal(1, list.ItemCount);

            // 网络异常：映射为可读中文提示（不吞成空列表）。
            env.Handler.Override = null;
            env.SelectTab("Modpack");
            Control packRoot = env.PanelRoot("Modpack");
            StackPanel packOffline = packRoot.FindControl<StackPanel>("OfflineState")!;
            env.Handler.Override = request =>
            {
                if (request.RequestUri!.AbsolutePath == "/v1/mods/search") throw new HttpRequestException("模拟断网");
                return null;
            };
            SelectCurseForgeSource(env, packRoot);
            Assert.True(WaitFor(() => packOffline.IsVisible), "网络异常应显示离线态");
            env.Relayout();
            string packHint = packRoot.FindControl<TextBlock>("OfflineStateHint")!.Text ?? string.Empty;
            Assert.Contains("模拟断网", packHint);
            Assert.Contains("请检查网络连接", packHint);
        });
    }

    // ── ③ CF 详情：三标签 / 图库 / 原生富文本描述 / 折叠日志 / 星图说明 / 重试 ──────────

    [Fact]
    public void Curseforge_detail_populates_tabs_gallery_description_changelog_and_starmap_notice()
    {
        HeadlessUi.Run(() =>
        {
            Init();
            using var assets = new TempAssets();
            using var env = new CfHarness();
            env.Server.Screenshots = [assets.Image(0), assets.Image(1)];
            DownloadView view = env.View;
            OpenDetail(env, CfDetail("238222", "jei", "Just Enough Items", "mod", "物品管理器与配方查询工具"));

            Assert.True(WaitFor(() => view.FindControl<TextBlock>("DetailTitleText")!.Text == "JEI 物品管理器" &&
                                       view.FindControl<ItemsControl>("DetailVersionList")!.ItemCount == 2),
                "CF 详情应加载标题与 2 个文件版本行");
            env.Relayout();

            // 头部：标题 / 类型 / meta / 描述 / 来源。
            Assert.Equal("JEI 物品管理器", view.FindControl<TextBlock>("DetailPageTitle")!.Text);
            Assert.Equal("模组", view.FindControl<TextBlock>("DetailTypeChipText")!.Text);
            string meta = view.FindControl<TextBlock>("DetailMetaText")!.Text ?? string.Empty;
            Assert.Contains("模组", meta);
            Assert.Contains("1.2M", meta);
            Assert.Contains("CurseForge", meta);
            Assert.DoesNotContain("⭐", meta);
            Assert.Equal("物品管理器与配方查询工具", view.FindControl<TextBlock>("DetailDescriptionText")!.Text);
            Assert.Equal("CurseForge", view.FindControl<TextBlock>("DetailTabHintText")!.Text);
            Assert.True(view.FindControl<Grid>("DownloadDetailPage")!.IsVisible);

            // 下载标签：CF 文件 → 版本行（名称 / 文件名 / 日期 / 发布类型 / 大小 / 版本与加载器）。
            ItemsControl versionList = view.FindControl<ItemsControl>("DetailVersionList")!;
            TextBlock versionCount = view.FindControl<TextBlock>("DetailVersionCountText")!;
            TextBlock status = view.FindControl<TextBlock>("DetailStatusText")!;
            Assert.Contains("2", versionCount.Text);
            var rowTexts = versionList.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? string.Empty).ToList();
            Assert.Contains("JEI 15.3.0 for 1.21.4", rowTexts);
            Assert.Contains("JEI 15.2.0 for 1.21.4", rowTexts);
            Assert.Contains("正式版", rowTexts);
            Assert.Contains("测试版", rowTexts);
            Assert.Contains("2.0 MB", rowTexts);
            Assert.Contains("1.0 MB", rowTexts);
            Assert.Contains(rowTexts, text => text.Contains("jei-1.21.4-15.3.0.jar") && text.Contains("2026-01-02") && text.Contains("1.21.4") && text.Contains("Fabric"));
            Assert.Contains(rowTexts, text => text.Contains("jei-1.21.4-15.2.0.jar") && text.Contains("2025-12-01") && text.Contains("1.21.4") && text.Contains("Fabric"));
            Assert.Contains("已选择", status.Text);
            Assert.Contains("JEI 15.3.0 for 1.21.4", status.Text);
            Assert.NotNull(view.FindControl<ComboBox>("DetailTargetCombo")!.SelectedItem);
            Assert.True(view.FindControl<Button>("DetailInstallButton")!.IsEnabled);

            // Mod信息：图库、原生渲染的 HTML 描述（脚本被忽略）、元数据、链接、折叠的更新日志。
            view.SelectDetailTabForTests("info");
            env.Relayout();
            Assert.True(WaitFor(() => view.FindControl<ItemsControl>("DetailGalleryList")!.ItemCount == 2), "CF 截图画廊应映射到图库");
            Assert.True(view.FindControl<StackPanel>("DetailGallerySection")!.IsVisible);
            Assert.False(view.FindControl<TextBlock>("DetailGalleryEmptyText")!.IsVisible);
            Assert.Contains("2", view.FindControl<TextBlock>("DetailGalleryCountText")!.Text);
            Assert.False(view.FindControl<Border>("DetailInfoError")!.IsVisible);
            Assert.Null(view.FindControl<TextBlock>("DetailInfoNotice"));
            Assert.Equal("1.2M", view.FindControl<TextBlock>("DetailDownloadsValue")!.Text);
            Assert.Equal("—", view.FindControl<TextBlock>("DetailFollowsValue")!.Text);
            Assert.False(view.FindControl<Grid>("DetailLicenseRow")!.IsVisible, "CF 不提供许可证字段，不显示空行");
            Assert.Equal("2020-01-01", view.FindControl<TextBlock>("DetailPublishedValue")!.Text);
            Assert.Equal("2026-01-02", view.FindControl<TextBlock>("DetailUpdatedValue")!.Text);
            List<string> categories = (view.FindControl<ItemsControl>("DetailCategoryList")!.ItemsSource as System.Collections.IEnumerable)?.Cast<object>().Select(item => item?.ToString() ?? string.Empty).ToList() ?? [];
            Assert.Contains("优化", categories);
            List<string> loaders = (view.FindControl<ItemsControl>("DetailLoaderList")!.ItemsSource as System.Collections.IEnumerable)?.Cast<object>().Select(item => item?.ToString() ?? string.Empty).ToList() ?? [];
            Assert.Contains("Fabric", loaders);
            List<string> gameVersions = (view.FindControl<ItemsControl>("DetailInfoVersionList")!.ItemsSource as System.Collections.IEnumerable)?.Cast<object>().Select(item => item?.ToString() ?? string.Empty).ToList() ?? [];
            Assert.Equal(new[] { "1.21.4" }, gameVersions.ToArray());
            Assert.Equal(2, view.FindControl<ItemsControl>("DetailLinkList")!.ItemCount);

            ContentControl bodyHost = view.FindControl<ContentControl>("DetailBodyHost")!;
            Assert.True(bodyHost.IsVisible);
            Assert.NotNull(bodyHost.Content);
            string bodyText = TextOf(bodyHost);
            Assert.Contains("物品管理器 & 配方查询 工具。", bodyText);
            Assert.Contains("第一项", bodyText);
            Assert.DoesNotContain("<script", bodyText);
            Assert.DoesNotContain("alert(", bodyText);
            Assert.DoesNotContain("<b>", bodyText);
            Assert.DoesNotContain("&amp;", bodyText);
            Assert.DoesNotContain("<", bodyText);
            // 富文本不是被剥成纯文本：标题有独立层级、段落保留粗体 Run、列表保留项目符号，危险脚本整体被忽略。
            List<TextBlock> bodyBlocks = bodyHost.GetVisualDescendants().OfType<TextBlock>().ToList();
            TextBlock heading = Assert.Single(bodyBlocks, block => block.Classes.Contains("md-doc-h2"));
            Assert.Equal("关于 JEI", string.Concat(heading.Inlines!.OfType<Run>().Select(run => run.Text ?? string.Empty)));
            Assert.Contains(bodyHost.GetVisualDescendants().OfType<Border>(), border => border.Classes.Contains("md-doc-h2-wrap"));
            Assert.Equal(2, bodyBlocks.Count(block => block.Classes.Contains("md-doc-marker")));
            Run boldTool = bodyBlocks.Where(block => block.Inlines is not null).SelectMany(block => block.Inlines!).OfType<Run>().Single(run => run.Text?.Trim() == "工具");
            Assert.Equal(FontWeight.SemiBold, boldTool.FontWeight);
            Assert.DoesNotContain(bodyBlocks, block => (block.Text ?? string.Empty).Contains("alert", StringComparison.Ordinal) || (block.Text ?? string.Empty).Contains("xss", StringComparison.Ordinal));
            var bodyRuns = bodyBlocks.Where(block => block.Inlines is not null).SelectMany(block => block.Inlines!).OfType<Run>().ToList();
            Assert.DoesNotContain(bodyRuns, run => (run.Text ?? string.Empty).Contains("alert", StringComparison.Ordinal) || (run.Text ?? string.Empty).Contains("xss", StringComparison.Ordinal));

            // 更新日志是项目级的：默认折叠，主文件（9002）的日志随详情返回，其余文件的日志懒加载汇总；展开后按富文本呈现。
            NekoExpander expander = view.FindControl<NekoExpander>("DetailChangelogExpander")!;
            TextBlock changelogVersion = view.FindControl<TextBlock>("DetailChangelogVersionText")!;
            ContentControl changelogHost = view.FindControl<ContentControl>("DetailChangelogHost")!;
            Assert.True(WaitFor(() => expander.IsVisible && changelogVersion.Text == "共 2 个版本"), "应汇总项目所有文件的更新日志并显示版本数量");
            Assert.False(expander.IsExpanded, "更新日志默认保持折叠");
            expander.IsExpanded = true;
            env.Relayout();
            Assert.True(WaitFor(() => TextOf(changelogHost).Contains("新版更新：修复了配方查询") && TextOf(changelogHost).Contains("旧版更新：支持 1.21.1")),
                "项目级更新日志应同时包含新文件和旧文件的日志");
            string changelogText = TextOf(changelogHost);
            Assert.Contains("JEI 15.3.0 for 1.21.4", changelogText);
            Assert.Contains("JEI 15.2.0 for 1.21.4", changelogText);
            Assert.DoesNotContain("<b>", changelogText);
            Run[] boldChangelog = changelogHost.GetVisualDescendants().OfType<TextBlock>().Where(block => block.Inlines is not null).SelectMany(block => block.Inlines!).OfType<Run>().Where(run => run.FontWeight == FontWeight.SemiBold).ToArray();
            Assert.Contains(boldChangelog, run => run.Text?.Trim() == "修复了配方查询");
            Assert.Contains(boldChangelog, run => run.Text?.Trim() == "支持 1.21.1");
            Assert.True(CfRequests(env, "/files/9001/changelog").Count >= 1, "旧文件的更新日志应被懒加载");

            // 切到旧文件：下载选择/安装目标切到旧文件，但更新日志仍是整个项目的两条，既不变内容也不重新折叠。
            Click(VersionRow(env, "JEI 15.2.0 for 1.21.4"));
            env.Relayout();
            Assert.Contains("JEI 15.2.0", status.Text);
            Assert.True(WaitFor(() => changelogVersion.Text == "共 2 个版本"));
            Assert.True(expander.IsVisible);
            Assert.True(expander.IsExpanded, "切换下载版本不应影响项目级更新日志的展开状态");
            Assert.Equal(changelogText, TextOf(changelogHost));
            Assert.Contains("新版更新：修复了配方查询", TextOf(changelogHost));
            Assert.Contains("旧版更新：支持 1.21.1", TextOf(changelogHost));

            // 星图：CF 没有依赖图接口 → 现有空状态 UI + 诚实说明，无重试按钮 / 加载态。
            view.SelectDetailTabForTests("starmap");
            env.Relayout();
            Assert.True(view.FindControl<Grid>("DetailStarMapTab")!.IsVisible);
            Border starEmpty = view.FindControl<Border>("DetailStarMapEmpty")!;
            Assert.True(starEmpty.IsVisible, "CF 星图应显示空状态");
            string emptyText = view.FindControl<TextBlock>("DetailStarMapEmptyText")!.Text ?? string.Empty;
            Assert.Contains("CurseForge 暂不支持依赖星图", emptyText);
            Assert.Contains("仅 Modrinth 提供", emptyText);
            Assert.Contains("CurseForge", view.FindControl<TextBlock>("DetailStarMapEmptyHint")!.Text);
            Assert.False(view.FindControl<Button>("DetailStarMapRetryButton")!.IsVisible, "CF 星图不支持重试没有意义");
            Assert.False(view.FindControl<Border>("DetailStarMapLoading")!.IsVisible);
            Assert.Null(view.FindControl<StarMapView>("DetailStarMap")!.Graph);
            Assert.Equal(string.Empty, view.FindControl<TextBlock>("DetailStarMapCountText")!.Text);

            // 返回 → 回到下载首页并清空详情状态。
            Click(view.FindControl<Button>("DetailPageBackButton")!);
            env.Relayout();
            Assert.True(view.FindControl<Grid>("DownloadHome")!.IsVisible);
            Assert.False(view.FindControl<Grid>("DownloadDetailPage")!.IsVisible);
            Assert.False(view.FindControl<NekoCard>("ResourceDetailPanel")!.IsVisible);
        });
    }

    [Fact]
    public void Curseforge_info_error_keeps_basic_info_and_retry_recovers()
    {
        HeadlessUi.Run(() =>
        {
            Init();
            using var env = new CfHarness();
            DownloadView view = env.View;
            env.Handler.Override = request => request.RequestUri!.AbsolutePath == "/v1/mods/238222" ? FakeCfServer.Status(HttpStatusCode.InternalServerError) : null;
            OpenDetail(env, CfDetail("238222", "jei", "Just Enough Items", "mod", "物品管理器与配方查询工具"));

            Border error = view.FindControl<Border>("DetailInfoError")!;
            Assert.True(WaitFor(() => error.IsVisible), "CF 项目详情失败应显示错误横幅");
            env.Relayout();
            string errorText = view.FindControl<TextBlock>("DetailInfoErrorText")!.Text ?? string.Empty;
            Assert.Contains("项目详情加载失败", errorText);
            Assert.Contains("500", errorText);
            Assert.Equal("JEI 物品管理器", view.FindControl<TextBlock>("DetailTitleText")!.Text);
            Assert.True(view.FindControl<ItemsControl>("DetailVersionList")!.ItemCount == 2, "详情失败不应影响文件列表加载");
            Assert.Equal("—", view.FindControl<TextBlock>("DetailDownloadsValue")!.Text);

            env.Handler.Override = null;
            Click(view.FindControl<Button>("DetailInfoRetryButton")!);
            env.Relayout();
            Assert.True(WaitFor(() => !error.IsVisible && view.FindControl<TextBlock>("DetailDownloadsValue")!.Text == "1.2M" && view.FindControl<NekoExpander>("DetailChangelogExpander")!.IsVisible),
                "点击重试后应重新加载 CF 详情并填充统计 / 更新日志");
            Assert.Equal("1.2M", view.FindControl<TextBlock>("DetailDownloadsValue")!.Text);
            Assert.Equal("—", view.FindControl<TextBlock>("DetailFollowsValue")!.Text);
            Assert.True(WaitFor(() => view.FindControl<TextBlock>("DetailChangelogVersionText")!.Text == "共 2 个版本"), "重试后项目级更新日志应重新汇总两个文件的日志");
            // 切到 Mod信息 标签并展开日志：能看到主文件的日志和懒加载回来的旧文件日志。
            view.SelectDetailTabForTests("info");
            env.Relayout();
            NekoExpander retryExpander = view.FindControl<NekoExpander>("DetailChangelogExpander")!;
            retryExpander.IsExpanded = true;
            env.Relayout();
            ContentControl retryChangelogHost = view.FindControl<ContentControl>("DetailChangelogHost")!;
            Assert.True(WaitFor(() => TextOf(retryChangelogHost).Contains("新版更新：修复了配方查询") && TextOf(retryChangelogHost).Contains("旧版更新：支持 1.21.1")),
                $"重试后展开更新日志应能看到主文件与懒加载文件的日志；实际=[{TextOf(retryChangelogHost)}]");
            Assert.Contains("新版更新：修复了配方查询", TextOf(retryChangelogHost));
            Assert.Contains("旧版更新：支持 1.21.1", TextOf(retryChangelogHost));
        });
    }

    // ── ④ CF 安装：冲突映射 / 真实冲突浮层 / 403 不下载 / 目录 / SHA-1 ─────────────

    private sealed class CapturingConflictChecker : IInstallConflictChecker
    {
        public List<InstallConflictRequest> Requests { get; } = new();
        public Func<InstallConflictRequest, InstallConflictReport> Handler { get; set; } = _ => InstallConflictReport.Clean;

        public Task<InstallConflictReport> CheckAsync(InstallConflictRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(Handler(request));
        }
    }

    [Fact]
    public void Curseforge_mod_install_maps_dependencies_to_conflict_checker_and_writes_file_to_instance_mods()
    {
        HeadlessUi.Run(() =>
        {
            Init();
            using var env = new CfHarness(tempGame: true);
            DownloadView view = env.View;
            var checker = new CapturingConflictChecker();
            view.ConflictChecker = checker;
            env.Fetcher = async (url, tempPath, size, sha1, progress, token) =>
            {
                await File.WriteAllBytesAsync(tempPath, Encoding.UTF8.GetBytes(ModNewBytes), token);
                progress?.Report(ModNewBytes.Length);
            };
            OpenDetail(env, CfDetail("238222", "jei", "Just Enough Items", "mod", "物品管理器与配方查询工具"));
            Assert.True(WaitFor(() => view.FindControl<ItemsControl>("DetailVersionList")!.ItemCount == 2 && view.FindControl<TextBlock>("DetailStatusText")!.Text!.Contains("JEI 15.3.0")),
                "CF 模组详情应就绪并默认选中最新文件");
            env.Relayout();

            Click(view.FindControl<Button>("DetailInstallButton")!);
            string expected = Path.Combine(env.TempGameDir, "versions", env.InstanceId, "mods", "jei-1.21.4-15.3.0.jar");
            Assert.True(WaitFor(() => File.Exists(expected)), "CF 模组应写入所选目标实例的 mods/ 目录，实际等待：" + expected);
            Assert.Equal(ModNewBytes, File.ReadAllText(expected));
            Assert.Equal(1, env.FetcherCalls.Count);
            Assert.Equal("https://cdn.test/jei-1.21.4-15.3.0.jar", env.FetcherCalls[0]);
            Assert.True(WaitFor(() => view.FindControl<TextBlock>("DetailStatusText")!.Text!.Contains("已安装")), "安装完成后状态文案应更新");
            Assert.False(Directory.EnumerateFiles(Path.GetDirectoryName(expected)!, "*.mofu-cf-*").Any(), "原子写入不应残留临时文件");

            // 冲突检查收到映射后的 CF 依赖与候选元数据。
            CapturingConflictChecker captured = checker;
            Assert.Single(captured.Requests);
            InstallConflictRequest request = captured.Requests[0];
            Assert.Equal(ResourceDetailRequest.CurseForgeSource, request.Source);
            Assert.Equal("238222", request.ProjectId);
            Assert.Equal("jei-1.21.4-15.3.0.jar", request.FileName);
            Assert.Equal("1.21.4", request.GameVersion);
            Assert.Equal("fabric", request.Loader);
            Assert.Equal(env.InstanceId, request.TargetInstanceId);
            Assert.Equal(expected, Path.Combine(request.TargetDirectory, "jei-1.21.4-15.3.0.jar"));
            Assert.Contains("1.21.4", request.GameVersions);
            Assert.Contains("fabric", request.Loaders);
            Assert.Contains(request.Dependencies, d => d.ProjectId == "306612" && d.Kind == "required");
            Assert.Contains(request.Dependencies, d => d.ProjectId == "12345" && d.Kind == "optional");
            Assert.Contains(request.Dependencies, d => d.ProjectId == "55555" && d.Kind == "incompatible");
        });
    }

    [Fact]
    public void Curseforge_mod_missing_required_dependencies_installs_prerequisite_chain_automatically()
    {
        HeadlessUi.Run(() =>
        {
            Init();
            using var env = new CfHarness(tempGame: true);
            DownloadView view = env.View;
            env.Fetcher = async (url, tempPath, size, sha1, progress, token) =>
            {
                string payload = url.Contains("fabric-core", StringComparison.Ordinal) ? FabricCoreBytes
                    : url.Contains("fabric-api", StringComparison.Ordinal) ? FabricApiBytes
                    : ModNewBytes;
                byte[] bytes = Encoding.UTF8.GetBytes(payload);
                await File.WriteAllBytesAsync(tempPath, bytes, token);
                progress?.Report(bytes.Length);
            };
            OpenDetail(env, CfDetail("238222", "jei", "Just Enough Items", "mod", "物品管理器与配方查询工具"));
            Assert.True(WaitFor(() => view.FindControl<ItemsControl>("DetailVersionList")!.ItemCount == 2));
            env.Relayout();

            Click(view.FindControl<Button>("DetailInstallButton")!);
            env.Relayout();
            Border overlay = view.FindControl<Border>("InstallConflictOverlay")!;
            string mods = Path.Combine(env.TempGameDir, "versions", env.InstanceId, "mods");
            string expectedRoot = Path.Combine(mods, "jei-1.21.4-15.3.0.jar");
            string expectedFabricCore = Path.Combine(mods, "fabric-core-1.0.0.jar");
            string expectedFabricApi = Path.Combine(mods, "fabric-api-0.92.0+1.21.4.jar");
            TextBlock status = view.FindControl<TextBlock>("DetailStatusText")!;
            bool installed = WaitFor(() => File.Exists(expectedRoot) && File.Exists(expectedFabricCore) && File.Exists(expectedFabricApi) && status.Text?.Contains("已安装") == true);
            env.Relayout();
            Assert.True(installed,
                "点击安装后应自动补齐直接与间接必需前置并安装主文件，实际状态：" + status.Text + "，已下载：" + string.Join(" | ", env.FetcherCalls)
                + "，浮层可见=" + overlay.IsVisible + "，浮层内容=" + TextOf(overlay));
            Assert.False(overlay.IsVisible, "仅缺必需前置时应直接自动安装，不再要求二次确认");

            // 递归顺序：更深的前置先装（112233），再装直接前置（306612），最后落主文件。
            Assert.Equal(
                new[]
                {
                    "https://cdn.test/fabric-core-1.0.0.jar",
                    "https://cdn.test/fabric-api-0.92.0+1.21.4.jar",
                    "https://cdn.test/jei-1.21.4-15.3.0.jar",
                },
                env.FetcherCalls.ToArray());
            Assert.Equal(FabricCoreBytes, File.ReadAllText(expectedFabricCore));
            Assert.Equal(FabricApiBytes, File.ReadAllText(expectedFabricApi));
            Assert.Equal(ModNewBytes, File.ReadAllText(expectedRoot));
            // 不兼容的游戏版本、较新的测试版、可选 / 不兼容关系都不应被自动安装。
            Assert.Equal(
                new[] { "fabric-api-0.92.0+1.21.4.jar", "fabric-core-1.0.0.jar", "jei-1.21.4-15.3.0.jar" },
                Directory.EnumerateFiles(mods, "*.jar").Select(Path.GetFileName).OrderBy(name => name, StringComparer.Ordinal).ToArray());
            Assert.False(Directory.EnumerateFiles(mods, "*.mofu-cf-*").Any(), "原子写入不应残留临时文件");
        });
    }

    [Fact]
    public void Curseforge_unresolvable_required_dependency_reports_error_and_installs_nothing()
    {
        HeadlessUi.Run(() =>
        {
            Init();
            using var env = new CfHarness(tempGame: true);
            DownloadView view = env.View;
            env.Fetcher = async (url, tempPath, size, sha1, progress, token) =>
            {
                await File.WriteAllTextAsync(tempPath, ModNewBytes, token);
            };
            OpenDetail(env, CfDetail("238222", "jei", "Just Enough Items", "mod", "物品管理器与配方查询工具"));
            Assert.True(WaitFor(() => view.FindControl<ItemsControl>("DetailVersionList")!.ItemCount == 2));
            env.Relayout();
            // 306612 只返回 1.20.1 的版本：目标实例是 1.21.4 / Fabric，不能静默跳过或乱装不兼容前置。
            env.Handler.Override = request => request.RequestUri!.AbsolutePath == "/v1/mods/306612/files"
                ? FakeCfServer.Json(new { data = new[] { FakeCfServer.FabricApiWrongGameFile() } })
                : null;

            Click(view.FindControl<Button>("DetailInstallButton")!);
            TextBlock status = view.FindControl<TextBlock>("DetailStatusText")!;
            Assert.True(WaitFor(() => status.Text?.Contains("无法自动安装必需前置") == true), "应给出无法解析必需前置的可读错误，实际：" + status.Text);
            Assert.Contains("#306612", status.Text);
            Assert.Contains("失败", status.Text);
            Assert.Empty(env.FetcherCalls);
            string mods = Path.Combine(env.TempGameDir, "versions", env.InstanceId, "mods");
            Assert.False(Directory.Exists(mods) && Directory.EnumerateFiles(mods).Any(), "前置无法解析时不得安装主文件或任何依赖");
        });
    }

    [Fact]
    public void Curseforge_install_403_or_distribution_restricted_shows_readable_error_and_never_downloads()
    {
        HeadlessUi.Run(() =>
        {
            Init();
            using var env = new CfHarness(tempGame: true);
            DownloadView view = env.View;
            OpenDetail(env, CfDetail("238222", "jei", "Just Enough Items", "mod", "物品管理器与配方查询工具"));
            Assert.True(WaitFor(() => view.FindControl<ItemsControl>("DetailVersionList")!.ItemCount == 2));
            env.Relayout();

            // 选旧文件 9001：无必需依赖 → 不走确认浮层，直接进入下载地址解析；默认假服务端对 download-url 返回 403。
            Click(VersionRow(env, "JEI 15.2.0 for 1.21.4"));
            env.Relayout();
            TextBlock status = view.FindControl<TextBlock>("DetailStatusText")!;
            Assert.True(WaitFor(() => status.Text?.Contains("JEI 15.2.0") == true));
            Click(view.FindControl<Button>("DetailInstallButton")!);
            Assert.True(WaitFor(() => status.Text?.Contains("无法安装") == true), "下载地址 403 应显示可读错误，实际：" + status.Text);
            Assert.Contains("分发", status.Text);
            Assert.Empty(env.FetcherCalls);
            Assert.False(view.FindControl<Border>("InstallConflictOverlay")!.IsVisible);
            string mods = Path.Combine(env.TempGameDir, "versions", env.InstanceId, "mods");
            Assert.False(Directory.Exists(mods) && Directory.EnumerateFiles(mods).Any(), "不可用文件不得落盘");

            // 文件信息接口本身 403：同样给出可读错误且不下载。
            env.Handler.Override = request =>
            {
                string path = request.RequestUri!.AbsolutePath;
                return path == "/v1/mods/238222/files/9001" ? FakeCfServer.Status(HttpStatusCode.Forbidden) : null;
            };
            Click(view.FindControl<Button>("DetailInstallButton")!);
            Assert.True(WaitFor(() => status.Text?.Contains("无法读取文件信息") == true), "文件信息 403 应显示可读错误，实际：" + status.Text);
            Assert.Contains("无法安装", status.Text);
            Assert.Contains("权限", status.Text);
            Assert.Empty(env.FetcherCalls);
            Assert.False(Directory.Exists(mods) && Directory.EnumerateFiles(mods).Any(), "403 时不得下载或写入任何文件");
        });
    }

    [Fact]
    public void Curseforge_shader_install_writes_to_instance_shaderpacks_and_verifies_sha1()
    {
        HeadlessUi.Run(() =>
        {
            Init();
            using var env = new CfHarness(tempGame: true);
            DownloadView view = env.View;
            env.Fetcher = async (url, tempPath, size, sha1, progress, token) =>
            {
                byte[] bytes = url.Contains("bliss", StringComparison.Ordinal) ? Encoding.UTF8.GetBytes(ShaderBytes) : Encoding.UTF8.GetBytes(ResourcePackBytes);
                await File.WriteAllBytesAsync(tempPath, bytes, token);
                progress?.Report(bytes.Length);
            };

            // 光影 → 目标实例的 shaderpacks/。
            OpenDetail(env, CfDetail("4001", "bliss-shader", "Bliss Shader", "shader", "唯美光影"));
            Assert.True(WaitFor(() => view.FindControl<TextBlock>("DetailTitleText")!.Text == "Bliss Shader" &&
                                       view.FindControl<ItemsControl>("DetailVersionList")!.ItemCount == 1));
            env.Relayout();
            Click(view.FindControl<Button>("DetailInstallButton")!);
            string shaderPath = Path.Combine(env.TempGameDir, "versions", env.InstanceId, "shaderpacks", "bliss-2.0.zip");
            Assert.True(WaitFor(() => File.Exists(shaderPath)), "CF 光影应写入所选实例的 shaderpacks/，期望：" + shaderPath + "；状态：" + view.FindControl<TextBlock>("DetailStatusText")!.Text + "；目标=" + (view.FindControl<ComboBox>("DetailTargetCombo")!.SelectedItem?.ToString() ?? "(null)") + "；实际文件：" + string.Join(" | ", Directory.Exists(env.TempGameDir) ? Directory.EnumerateFiles(env.TempGameDir, "*", SearchOption.AllDirectories).ToArray() : []));
            Assert.Equal(ShaderBytes, File.ReadAllText(shaderPath));
            Assert.True(WaitFor(() => view.FindControl<TextBlock>("DetailStatusText")!.Text!.Contains("已安装")));
            Assert.Equal(1, env.FetcherCalls.Count);
            Assert.False(Directory.EnumerateFiles(Path.GetDirectoryName(shaderPath)!, "*.mofu-cf-*").Any());
        });
    }

    [Fact]
    public void Curseforge_resourcepack_install_writes_to_instance_resourcepacks_and_verifies_sha1()
    {
        HeadlessUi.Run(() =>
        {
            Init();
            using var env = new CfHarness(tempGame: true);
            DownloadView view = env.View;
            env.Fetcher = async (url, tempPath, size, sha1, progress, token) =>
            {
                await File.WriteAllBytesAsync(tempPath, Encoding.UTF8.GetBytes(ResourcePackBytes), token);
                progress?.Report(ResourcePackBytes.Length);
            };
            // 资源包 → 目标实例的 resourcepacks/。
            OpenDetail(env, CfDetail("4002", "fresh-pack", "Fresh Pack", "resourcepack", "清爽材质包"));
            Assert.True(WaitFor(() => view.FindControl<TextBlock>("DetailTitleText")!.Text == "Fresh Pack" &&
                                       view.FindControl<ItemsControl>("DetailVersionList")!.ItemCount == 1));
            env.Relayout();
            Click(view.FindControl<Button>("DetailInstallButton")!);
            string packPath = Path.Combine(env.TempGameDir, "versions", env.InstanceId, "resourcepacks", "fresh-pack-1.0.zip");
            Assert.True(WaitFor(() => File.Exists(packPath)), "CF 资源包应写入所选实例的 resourcepacks/，期望：" + packPath + "；状态：" + view.FindControl<TextBlock>("DetailStatusText")!.Text + "；目标=" + (view.FindControl<ComboBox>("DetailTargetCombo")!.SelectedItem?.ToString() ?? "(null)") + "；实际文件：" + string.Join(" | ", Directory.Exists(env.TempGameDir) ? Directory.EnumerateFiles(env.TempGameDir, "*", SearchOption.AllDirectories).ToArray() : []));
            Assert.Equal(ResourcePackBytes, File.ReadAllText(packPath));
            Assert.Equal(1, env.FetcherCalls.Count);
            Assert.True(WaitFor(() => view.FindControl<TextBlock>("DetailStatusText")!.Text!.Contains("已安装")));
            Assert.False(Directory.EnumerateFiles(Path.GetDirectoryName(packPath)!, "*.mofu-cf-*").Any());
        });
    }

    [Fact]
    public void Curseforge_install_rejects_sha1_mismatch_and_cleans_up_temp_file()
    {
        HeadlessUi.Run(() =>
        {
            Init();
            using var env = new CfHarness(tempGame: true);
            DownloadView view = env.View;
            env.Fetcher = async (url, tempPath, size, sha1, progress, token) =>
            {
                await File.WriteAllBytesAsync(tempPath, Encoding.UTF8.GetBytes("tampered-payload"), token);
            };
            OpenDetail(env, CfDetail("4001", "bliss-shader", "Bliss Shader", "shader", "唯美光影"));
            Assert.True(WaitFor(() => view.FindControl<TextBlock>("DetailTitleText")!.Text == "Bliss Shader" &&
                                       view.FindControl<ItemsControl>("DetailVersionList")!.ItemCount == 1 &&
                                       view.FindControl<TextBlock>("DetailStatusText")!.Text!.Contains("Bliss 2.0")));
            env.Relayout();
            Click(view.FindControl<Button>("DetailInstallButton")!);
            TextBlock status = view.FindControl<TextBlock>("DetailStatusText")!;
            Assert.True(WaitFor(() => status.Text?.Contains("SHA-1") == true), "SHA-1 不匹配应给出明确失败提示，实际：" + status.Text);
            Assert.Contains("失败", status.Text);
            string shaderDir = Path.Combine(env.TempGameDir, "versions", env.InstanceId, "shaderpacks");
            Assert.False(Directory.Exists(shaderDir) && Directory.EnumerateFiles(shaderDir).Any(), "校验失败不得写出目标文件或残留临时文件");
            Assert.Equal(1, env.FetcherCalls.Count);
        });
    }
}
