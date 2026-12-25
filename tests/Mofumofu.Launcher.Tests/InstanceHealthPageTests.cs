using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using MofuCore.Tools;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 实例体检工具页的无头 UI 测试：实例发现、体检结果渲染、错误计数、修复后重检、
/// 共用 mods 目录提示与空环境：页面只读本地 jar，不需要网络或游戏。
/// </summary>
[Collection("AgentSettings")]
[Trait("Category", "UI")]
public class InstanceHealthPageTests
{
    [Fact]
    public void HealthyInstanceReportsPassedAndRendersEmptyState()
    {
        RunIsolated(root =>
        {
            string instanceDirectory = CreateFabricInstance(root, "healthy", "1.20.1");
            string mods = Path.Combine(instanceDirectory, "mods");
            AddFabricMod(mods, "fabric-api.jar", "fabric-api", "Fabric API", "0.92.0",
                "{\"fabricloader\":\">=0.14.0\",\"minecraft\":\"1.20.1\"}");
            AddFabricMod(mods, "sodium.jar", "sodium", "Sodium", "0.5.8",
                "{\"fabric-api\":\">=0.90.0\",\"minecraft\":\"1.20.1\"}");

            Assert.Contains(CreatorToolCatalog.Tools, tool =>
                tool.Id == "instancehealth" && tool.Title == "实例体检");

            var page = new InstanceHealthPage();
            Window window = ViewSmokeTests.Host(page);
            try
            {
                Assert.IsType<InstanceHealthPage>(ToolPages.Create("instancehealth"));
                Assert.Equal(1, page.InstanceCount);
                Assert.Equal("healthy · Fabric", page.InstanceDisplays[0]);
                Assert.Null(page.Report);
                Assert.False(Named<Button>(window, "InstanceHealthCopyButton").IsEnabled);
                Assert.True(Named<Button>(window, "InstanceHealthInspectButton").IsEnabled);
                Assert.Contains("还没有开始体检。", UiText.Of(window));
                Assert.False(page.SelectInstance("no-such-instance"));

                Assert.True(page.SelectInstance("healthy"));
                Await(page.InspectSelected());
                ViewSmokeTests.Relayout(window);

                InstanceHealthReport report = page.Report!;
                Assert.True(report.Passed);
                Assert.Equal(0, report.ErrorCount);
                Assert.Equal(0, report.WarningCount);
                Assert.Equal(0, report.InfoCount);
                Assert.Empty(report.Findings);
                Assert.Equal(2, report.ModFileCount);
                Assert.Equal(2, report.RecognizedModCount);
                Assert.Equal("healthy", report.Request.InstanceId);
                Assert.Equal("Fabric", report.Request.Loader);
                Assert.Equal("1.20.1", report.Request.MinecraftVersion);
                Assert.Equal(Path.GetFullPath(mods), Path.GetFullPath(report.Request.ModsDirectory));
                Assert.False(report.Request.SharedModsDirectory);

                string text = UiText.Of(window);
                Assert.Contains("没有发现依赖或加载器问题。", text);
                Assert.Contains("共扫描 2 个 jar，识别出 2 个模组。", text);
                Assert.Contains("体检完成：没有发现错误或警告。", text);
                Assert.Equal("通过", Named<TextBlock>(window, "InstanceHealthVerdict").Text);
                Assert.Equal("0", Named<TextBlock>(window, "InstanceHealthErrorCount").Text);
                Assert.Equal("0", Named<TextBlock>(window, "InstanceHealthWarningCount").Text);
                Assert.Equal("0", Named<TextBlock>(window, "InstanceHealthInfoCount").Text);
                Assert.True(Named<Button>(window, "InstanceHealthCopyButton").IsEnabled);
                Assert.True(Named<Button>(window, "InstanceHealthOpenModsButton").IsEnabled);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void MissingDependencyIsReportedThenClearedAfterInstallingIt()
    {
        RunIsolated(root =>
        {
            string instanceDirectory = CreateFabricInstance(root, "needs-dep", "1.20.1");
            string mods = Path.Combine(instanceDirectory, "mods");
            AddFabricMod(mods, "sodium.jar", "sodium", "Sodium", "0.5.8",
                "{\"fabric-api\":\">=0.90.0\",\"minecraft\":\"1.20.1\"}");

            var page = new InstanceHealthPage();
            Window window = ViewSmokeTests.Host(page);
            try
            {
                Assert.True(page.SelectInstance("needs-dep"));
                Await(page.InspectSelected());
                ViewSmokeTests.Relayout(window);

                InstanceHealthReport report = page.Report!;
                Assert.False(report.Passed);
                Assert.Equal(1, report.ErrorCount);
                Assert.Equal(0, report.WarningCount);
                InstanceHealthFinding finding = Assert.Single(report.Findings);
                Assert.Equal("missing-dependency", finding.Code);
                Assert.Equal(InstanceHealthSeverity.Error, finding.Severity);
                Assert.Contains("sodium.jar", finding.Files);
                Assert.Equal(1, report.ModFileCount);
                Assert.Equal(1, report.RecognizedModCount);

                string text = UiText.Of(window);
                Assert.Contains("缺少前置模组", text);
                Assert.Contains("fabric-api", text);
                Assert.Contains("sodium.jar", text);
                Assert.Contains("建议：", text);
                Assert.Equal("需要处理", Named<TextBlock>(window, "InstanceHealthVerdict").Text);
                Assert.Equal("1", Named<TextBlock>(window, "InstanceHealthErrorCount").Text);
                Assert.Equal("0", Named<TextBlock>(window, "InstanceHealthWarningCount").Text);
                Assert.Equal("体检完成：1 个错误，0 个警告，0 条提示。",
                    Named<TextBlock>(window, "InstanceHealthStatusText").Text);

                // 补上前置后，同一页面再次体检应当只读磁盘上的新内容并转为通过。
                AddFabricMod(mods, "fabric-api.jar", "fabric-api", "Fabric API", "0.92.0",
                    "{\"fabricloader\":\">=0.14.0\",\"minecraft\":\"1.20.1\"}");
                Await(page.InspectSelected());
                ViewSmokeTests.Relayout(window);

                Assert.True(page.Report!.Passed);
                Assert.Empty(page.Report.Findings);
                Assert.Equal("通过", Named<TextBlock>(window, "InstanceHealthVerdict").Text);
                Assert.Equal("0", Named<TextBlock>(window, "InstanceHealthErrorCount").Text);
                Assert.Contains("没有发现依赖或加载器问题。", UiText.Of(window));
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void SharedModsDirectoryIsUsedAndDisclosedWhenVersionIsolationIsOff()
    {
        RunIsolated(root =>
        {
            CreateFabricInstance(root, "shared", "1.20.1");
            string sharedMods = Path.Combine(root, "mods");
            AddFabricMod(sharedMods, "old-mod.jar", "old-mod", "Old Mod", "1.0.0",
                "{\"fabric-api\":\">=0.90.0\"}");
            Assert.True(YamlRead.SaveDefaultVersionIsolation(false));

            var page = new InstanceHealthPage();
            Window window = ViewSmokeTests.Host(page);
            try
            {
                Assert.Equal(1, page.InstanceCount);
                Assert.True(page.SelectInstance("shared"));
                string info = Named<TextBlock>(window, "InstanceHealthInstanceInfo").Text ?? "";
                Assert.Contains("未开启版本隔离", info);
                Assert.Contains("共用 mods 目录", info);
                Assert.Contains(sharedMods, info);

                Await(page.InspectSelected());
                ViewSmokeTests.Relayout(window);
                InstanceHealthReport report = page.Report!;
                Assert.True(report.Request.SharedModsDirectory);
                Assert.Equal(Path.GetFullPath(sharedMods), Path.GetFullPath(report.Request.ModsDirectory));
                Assert.Equal(1, report.ModFileCount);
                Assert.Equal(1, report.ErrorCount);
                Assert.Equal("missing-dependency", Assert.Single(report.Findings).Code);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void EmptyEnvironmentShowsNoInstancesWithoutThrowing()
    {
        RunIsolated(root =>
        {
            var page = new InstanceHealthPage();
            Window window = ViewSmokeTests.Host(page);
            try
            {
                Assert.Equal(0, page.InstanceCount);
                Assert.Empty(page.InstanceDisplays);
                Assert.Null(page.Report);
                Assert.False(Named<Button>(window, "InstanceHealthInspectButton").IsEnabled);
                Assert.False(Named<Button>(window, "InstanceHealthCopyButton").IsEnabled);
                Assert.False(Named<Button>(window, "InstanceHealthOpenModsButton").IsEnabled);
                Assert.Contains("没有找到实例", UiText.Of(window));
                Assert.Contains("还没有开始体检。", UiText.Of(window));

                Await(page.InspectSelected());
                Assert.Null(page.Report);
                page.RefreshInstances();
                Assert.Equal(0, page.InstanceCount);
                Assert.False(page.SelectInstance("anything"));
                Assert.Contains("没有找到实例", UiText.Of(window));
            }
            finally
            {
                window.Close();
            }
        }, _ => Array.Empty<string>());
    }

    [Fact]
    public void InspectIsBusyWhileRunningAndDiscardsResultAfterSelectionChanges()
    {
        RunIsolated(root =>
        {
            CreateFabricInstance(root, "first", "1.20.1");
            CreateFabricInstance(root, "second", "1.20.1");
            var page = new InstanceHealthPage();
            Window window = ViewSmokeTests.Host(page);
            try
            {
                Assert.True(page.SelectInstance("first"));
                Task task = page.InspectSelected();
                Assert.False(Named<Button>(window, "InstanceHealthInspectButton").IsEnabled);
                Assert.Contains("正在体检", Named<TextBlock>(window, "InstanceHealthStatusText").Text ?? "");

                Assert.True(page.SelectInstance("second"));
                Await(task);

                Assert.Null(page.Report);
                Assert.True(Named<Button>(window, "InstanceHealthInspectButton").IsEnabled);
                Assert.Contains("还没有开始体检", UiText.Of(window));

                Await(page.InspectSelected());
                Assert.Equal("second", page.Report!.Request.InstanceId);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void InspectFailureClearsPreviousReportAndReenablesInspect()
    {
        RunIsolated(root =>
        {
            string instanceDirectory = CreateFabricInstance(root, "broken", "1.20.1");
            string mods = Path.Combine(instanceDirectory, "mods");
            AddFabricMod(mods, "ok.jar", "ok", "OK", "1.0.0", "{}");
            var page = new InstanceHealthPage();
            Window window = ViewSmokeTests.Host(page);
            try
            {
                Assert.True(page.SelectInstance("broken"));
                Await(page.InspectSelected());
                Assert.NotNull(page.Report);
                Assert.True(Named<Button>(window, "InstanceHealthCopyButton").IsEnabled);

                page.Inspector = _ => throw new InvalidOperationException("boom");
                Await(page.InspectSelected());

                Assert.Null(page.Report);
                Assert.False(Named<Button>(window, "InstanceHealthCopyButton").IsEnabled);
                Assert.True(Named<Button>(window, "InstanceHealthInspectButton").IsEnabled);
                Assert.Contains("体检失败：boom", Named<TextBlock>(window, "InstanceHealthStatusText").Text ?? "");
                Assert.Contains("还没有开始体检", UiText.Of(window));
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static void Await(Task task)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(30);
        while (!task.IsCompleted && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }

        Assert.True(task.IsCompleted, "体检任务超时");
        task.GetAwaiter().GetResult();
    }

    private static void RunIsolated(Action<string> body, Func<string, IReadOnlyList<string>>? provider = null)
    {
        HeadlessUi.Run(() =>
        {
            string oldRoot = YamlRead.DataRoot;
            Func<IReadOnlyList<string>>? oldProvider = InstanceCatalog.DirectoryProvider;
            string root = Path.Combine(AppContext.BaseDirectory, "test-data", "instancehealth-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                YamlRead.DataRoot = root;
                Localization.Localization.Initialize();
                Localization.Localization.SetLanguage("zh-CN");
                InstanceCatalog.DirectoryProvider = provider is null ? () => new[] { root } : () => provider(root);
                InstanceCatalog.ClearCaches();
                body(root);
            }
            finally
            {
                InstanceCatalog.DirectoryProvider = oldProvider;
                InstanceCatalog.ClearCaches();
                YamlRead.DataRoot = oldRoot;
                try { Directory.Delete(root, true); } catch { }
                try { Dispatcher.UIThread.RunJobs(); } catch { }
            }
        });
    }

    private static string CreateFabricInstance(string root, string id, string minecraftVersion)
    {
        string instanceDirectory = Path.Combine(root, "versions", id);
        Directory.CreateDirectory(instanceDirectory);
        string json = "{\"id\":\"" + id + "\",\"type\":\"release\"," +
            "\"mainClass\":\"net.fabricmc.loader.impl.launch.knot.KnotClient\"," +
            "\"clientVersion\":\"" + minecraftVersion + "\",\"libraries\":[]}";
        File.WriteAllText(Path.Combine(instanceDirectory, id + ".json"), json);
        return instanceDirectory;
    }

    private static void AddFabricMod(
        string modsDirectory,
        string fileName,
        string id,
        string displayName,
        string version,
        string dependsJson)
    {
        Directory.CreateDirectory(modsDirectory);
        string metadata = "{\"schemaVersion\":1,\"id\":\"" + id +
            "\",\"name\":\"" + displayName +
            "\",\"version\":\"" + version +
            "\",\"depends\":" + dependsJson + "}";

        string path = Path.Combine(modsDirectory, fileName);
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        ZipArchiveEntry entry = archive.CreateEntry("fabric.mod.json");
        using Stream entryStream = entry.Open();
        byte[] bytes = Encoding.UTF8.GetBytes(metadata);
        entryStream.Write(bytes, 0, bytes.Length);
    }

    private static T Named<T>(Visual root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().First(control => control.Name == name);
}
