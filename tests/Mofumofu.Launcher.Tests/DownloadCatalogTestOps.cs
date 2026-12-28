using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using MofuCore.Download.Minecraft;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using NekoUI.Controls;
using Xunit;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Tests;

/// <summary>下载页测试共享假清单 HTTP 通道与运行夹具（internal，不对外暴露）。</summary>
internal static class DownloadCatalogTestOps
{
    public const string OfficialManifestUrl = "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json";

    public static readonly string FakeManifest = """
        {
          "latest": { "release": "1.21.4", "snapshot": "24w01a" },
          "versions": [
            { "id": "1.21.4", "type": "release", "url": "https://piston-meta.mojang.com/v1/packages/r/1.21.4.json", "time": "2026-12-01T00:00:00+00:00", "releaseTime": "2026-12-01T00:00:00+00:00" },
            { "id": "24w01a", "type": "snapshot", "url": "https://piston-meta.mojang.com/v1/packages/s/24w01a.json", "time": "2024-01-03T10:00:00+00:00", "releaseTime": "2024-01-03T10:00:00+00:00" },
            { "id": "15w14a", "type": "snapshot", "url": "https://piston-meta.mojang.com/v1/packages/a/15w14a.json", "time": "2015-04-01T07:08:00+00:00", "releaseTime": "2015-04-01T07:08:00+00:00" },
            { "id": "1.RV-Pre1", "type": "snapshot", "url": "https://piston-meta.mojang.com/v1/packages/a2/rv.json", "time": "2016-03-31T16:18:53+00:00", "releaseTime": "2016-03-31T16:18:53+00:00" },
            { "id": "3D Shareware v1.34", "type": "snapshot", "url": "https://piston-meta.mojang.com/v1/packages/b/shareware.json", "time": "2019-04-01T11:18:08+00:00", "releaseTime": "2019-04-01T11:18:08+00:00" },
            { "id": "20w14infinite", "type": "snapshot", "url": "https://piston-meta.mojang.com/v1/packages/c/infinite.json", "time": "2020-04-01T12:47:08+00:00", "releaseTime": "2020-04-01T12:47:08+00:00" },
            { "id": "22w13oneblockatatime", "type": "snapshot", "url": "https://piston-meta.mojang.com/v1/packages/d/oneblock.json", "time": "2022-04-01T11:56:58+00:00", "releaseTime": "2022-04-01T11:56:58+00:00" },
            { "id": "23w13a_or_b", "type": "snapshot", "url": "https://piston-meta.mojang.com/v1/packages/e/orb.json", "time": "2023-04-01T12:52:18+00:00", "releaseTime": "2023-04-01T12:52:18+00:00" },
            { "id": "24w14potato", "type": "snapshot", "url": "https://piston-meta.mojang.com/v1/packages/f/potato.json", "time": "2024-04-01T11:07:19+00:00", "releaseTime": "2024-04-01T11:07:19+00:00" },
            { "id": "25w14craftmine", "type": "snapshot", "url": "https://piston-meta.mojang.com/v1/packages/g/craftmine.json", "time": "2025-04-01T15:50:09+00:00", "releaseTime": "2025-04-01T15:50:09+00:00" }
          ]
        }
        """;

    public static List<GameVersion> PageItems(DownloadView view) =>
        (view.FindControl<ItemsControl>("VersionList")!.ItemsSource as IEnumerable<GameVersion>)?.ToList() ?? new();

    public static void RunWithDownload(Action<DownloadView, Window, DownloadHarness> body)
    {
        HeadlessUi.Run(() =>
        {
            string oldDataRoot = YamlRead.DataRoot;
            string oldLang = L.CurrentLanguage;
            var prevActive = DownloadSourceProvider.Active;
            var prevFallback = DownloadSourceProvider.Fallback;
            bool prevFallbackDisabled = DownloadSourceProvider.FallbackDisabled;
            string prevMetaCache = DownloadSettings.MetadataCacheDirectory;
            bool oldUiAnim = UiAnimations.Enabled;
            string? oldCacheOverride = DownloadView.CacheDirectoryOverride;

            string root = Path.Combine(AppContext.BaseDirectory, "test-data", "dl-refresh-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(Path.Combine(root, "game"));
            Window? window = null;
            DownloadHarness? harness = null;
            try
            {
                DownloadView.CacheDirectoryOverride = Path.Combine(root, "ui-cache");
                YamlRead.DataRoot = root;
                YamlRead.SetPrimaryGameDirectory(Path.Combine(root, "game"));
                LocalSettings.Current.DownloadActiveTab = "minecraft";
                LocalSettings.SuppressPersistence = true;
                UiAnimations.Enabled = false;
                Localization.Localization.Initialize();
                L.SetLanguage("zh-CN");

                harness = new DownloadHarness(FakeManifest).Init();
                DownloadSourceProvider.SetHttpForTests(harness.Client);
                DownloadSourceProvider.SetActive(DownloadSources.Official);
                DownloadSourceProvider.SetFallback(DownloadSources.Official);
                DownloadSettings.MetadataCacheDirectory = Path.Combine(root, "meta-cache");
                MinecraftDownload.ResetManifestCacheForTests();
                DownloadTaskService.ResetForTests();

                var view = new DownloadView();
                window = new Window { Width = 1280, Height = 820, Content = view };
                window.Show();
                Relayout(window);

                PumpUntil(() => Field<bool>(view, "_versionsReady"), 15000);
                Relayout(window);
                body(view, window, harness);
            }
            finally
            {
                harness?.ReleaseRefresh();
                if (window is not null)
                {
                    try { window.Close(); } catch { }
                }
                PumpJobs();
                DownloadSourceProvider.SetHttpForTests(null);
                DownloadSourceProvider.SetActive(prevActive);
                if (prevFallbackDisabled) DownloadSourceProvider.DisableFallback();
                else DownloadSourceProvider.SetFallback(prevFallback);
                DownloadSettings.MetadataCacheDirectory = prevMetaCache;
                MinecraftDownload.ResetManifestCacheForTests();
                LocalSettings.SuppressPersistence = false;
                UiAnimations.Enabled = oldUiAnim;
                YamlRead.DataRoot = oldDataRoot;
                L.SetLanguage(oldLang);
                harness?.Dispose();
                DownloadView.CacheDirectoryOverride = oldCacheOverride;
                try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        });
    }

    public static void Relayout(Window window)
    {
        window.Measure(new Size(1280, 820));
        window.Arrange(new Rect(0, 0, 1280, 820));
        PumpJobs();
    }

    public static void PumpJobs() => Dispatcher.UIThread.RunJobs();

    public static void PumpUntil(Func<bool> condition, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return;
            Thread.Sleep(15);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(condition(), "等待异步加载超时");
    }

    public static void InvokePrivate(object target, string name, params object?[] args) =>
        target.GetType().GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(target, args);

    public static T Field<T>(object target, string name) =>
        (T)target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(target)!;

    public static void SetField(object target, string name, object value) =>
        target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(target, value);

    public sealed class DownloadHarness(string manifest) : IDisposable
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _block;
        private int _manifestHits;

        public HttpClient Client { get; private set; } = null!;
        public int ManifestHits => Volatile.Read(ref _manifestHits);

        public void BlockNextRefresh()
        {
            _block = true;
        }

        public void ReleaseRefresh()
        {
            _block = false;
            _gate.TrySetResult();
        }

        public DownloadHarness Init()
        {
            Client = new HttpClient(new AsyncHandler(async (request, token) =>
            {
                string path = request.RequestUri?.AbsolutePath ?? string.Empty;
                if (path.EndsWith("/mc/game/version_manifest_v2.json", StringComparison.OrdinalIgnoreCase))
                {
                    int hit = Interlocked.Increment(ref _manifestHits);
                    if (_block)
                    {
                        await _gate.Task.WaitAsync(token);
                    }
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(manifest, System.Text.Encoding.UTF8, "application/json"),
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }));
            return this;
        }

        public void Dispose() => Client?.Dispose();

        private sealed class AsyncHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
            : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => handler(request, cancellationToken);
        }
    }
}
