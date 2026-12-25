using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Agent;
using Mofumofu.Launcher.Services.Agent.Mcp;
using Mofumofu.Launcher.Views;
using Xunit;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 扩展能力的回归：只读日志/崩溃报告工具、快捷诊断、可更新计划、写入撤销与对应的界面入口。
/// </summary>
[Collection("AgentSettings")]
public sealed class AgentExtensionsTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "agent-extension-tests", Guid.NewGuid().ToString("n"));

    private readonly string _dataRoot;
    private readonly string _gameDir;
    private readonly string _previousDataRoot;
    private readonly AgentToolRegistry _registry = AgentToolRegistry.CreateDefault();

    public AgentExtensionsTests()
    {
        _previousDataRoot = YamlRead.DataRoot;
        _dataRoot = Path.Combine(_root, "data");
        _gameDir = Path.Combine(_dataRoot, ".minecraft");
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(Path.Combine(_gameDir, "crash-reports"));
        Directory.CreateDirectory(Path.Combine(_gameDir, "logs"));
        YamlRead.DataRoot = _dataRoot;
        AgentWriteUndo.Clear();
    }

    public void Dispose()
    {
        AgentWriteUndo.Clear();
        YamlRead.DataRoot = _previousDataRoot;
        try
        {
            Directory.Delete(_root, true);
        }
        catch
        {
        }
    }

    private AgentToolContext Context(bool shell = true, Action<AgentPlan>? reportPlan = null) => new()
    {
        AskAsync = (_, _, _, _) => Task.FromResult(string.Empty),
        ConfirmAsync = (_, _, _) => Task.FromResult(true),
        ReportPlan = reportPlan,
        Settings = new AgentSettings
        {
            Tools = new AgentToolSettings
            {
                WorkspaceRoot = _root,
                ConfirmWrites = false,
                Approval = AgentApprovalMode.Always,
            },
        },
        TrustEndpoint = true,
        ShellMode = shell,
    };

    private static Task<(string Content, bool IsError)> InvokeAsync(
        AgentToolRegistry registry, string name, string arguments, AgentToolContext context) =>
        registry.InvokeAsync(new AgentToolCall { Id = "call_1", Name = name, ArgumentsJson = arguments }, context,
            CancellationToken.None);

    private string CrashReportPath(string name) => Path.Combine(_gameDir, "crash-reports", name);

    private void WriteCrashReport(string name, string content, DateTime? utc = null)
    {
        string path = CrashReportPath(name);
        File.WriteAllText(path, content);
        if (utc is DateTime time) File.SetLastWriteTimeUtc(path, time);
    }

    private static AgentPlan ParsePlan(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return AgentPlanTools.Parse(document.RootElement);
    }

    // ---------- 只读日志 / 崩溃报告工具 ----------

    [Fact]
    public async Task LogToolsListNewestCrashAndReadItRedactedThroughRegistry()
    {
        Assert.Equal(Path.GetFullPath(_gameDir), Path.GetFullPath(YamlRead.GameDirectory));
        DateTime now = DateTime.UtcNow;
        WriteCrashReport("old.txt", string.Join(Environment.NewLine,
            "Minecraft Version: 1.20.1", "old report"), now.AddHours(-2));
        WriteCrashReport("new.txt", string.Join(Environment.NewLine,
            "Minecraft Version: 1.21.1", "--accessToken SuperSecretToken123", "password=abc123SECRET"), now.AddHours(-1));

        string list = LauncherLogTools.ListCrashReports(_gameDir);
        Assert.Contains("找到 2 份崩溃报告", list);
        Assert.True(list.IndexOf("new.txt", StringComparison.Ordinal) <
                    list.IndexOf("old.txt", StringComparison.Ordinal), list);
        Assert.True(list.IndexOf("new.txt", StringComparison.Ordinal) >= 0);

        string direct = LauncherLogTools.ReadCrashReport(_gameDir, null, 0);
        Assert.Contains("new.txt", direct);
        Assert.Contains("Minecraft Version: 1.21.1", direct);
        Assert.DoesNotContain("SuperSecretToken123", direct);
        Assert.DoesNotContain("abc123SECRET", direct);
        Assert.Contains("[已脱敏]", direct);

        (string content, bool isError) = await InvokeAsync(
            _registry, "launcher.read_crash_report", "{}", Context(shell: false));
        Assert.False(isError, content);
        Assert.Contains("new.txt", content);
        Assert.DoesNotContain("SuperSecretToken123", content);
    }

    [Fact]
    public async Task LatestLogReadsOnlyTheTailAndRedactsCredentials()
    {
        var lines = new List<string>();
        for (int i = 1; i <= 150; i++) lines.Add("line " + i);
        lines[146] = "password=abc123SECRET";
        File.WriteAllText(Path.Combine(_gameDir, "logs", "latest.log"),
            string.Join(Environment.NewLine, lines));

        string full = LauncherLogTools.ReadLatestLog(_gameDir, 150, 0);
        Assert.Contains("line 150", full);
        Assert.DoesNotContain("abc123SECRET", full);
        Assert.Contains("[已脱敏]", full);
        Assert.Contains("line 146", full);

        string tail = LauncherLogTools.ReadLatestLog(_gameDir, 30, 12000);
        Assert.Contains("line 150", tail);
        Assert.DoesNotContain("line 120", tail);
        Assert.DoesNotContain("line 100", tail);
        List<string> tailLines = AgentDiff.SplitLines(tail);
        int separator = tailLines.IndexOf("---");
        Assert.True(separator >= 0, tail);
        Assert.Equal(30, tailLines.Count - separator - 1);

        (string content, bool isError) = await InvokeAsync(
            _registry, "launcher.read_latest_log", """{"lines":30}""", Context(shell: false));
        Assert.False(isError, content);
        Assert.Contains("line 150", content);
        Assert.DoesNotContain("line 120", content);
    }

    [Fact]
    public async Task LogToolsAndQuickCrashFollowSelectedInstanceUnderVersionIsolation()
    {
        string oldSelected = LocalSettings.Current.SelectedInstanceId;
        bool oldIsolation = YamlRead.DefaultVersionIsolation;
        try
        {
            LocalSettings.Current.SelectedInstanceId = "iso";
            Assert.True(YamlRead.SaveDefaultVersionIsolation(true));

            string instanceDir = Path.Combine(_gameDir, "versions", "iso");
            Directory.CreateDirectory(Path.Combine(instanceDir, "crash-reports"));
            Directory.CreateDirectory(Path.Combine(instanceDir, "logs"));
            File.WriteAllText(Path.Combine(instanceDir, "iso.json"),
                "{\"id\":\"iso\",\"type\":\"release\"," +
                "\"mainClass\":\"net.fabricmc.loader.impl.launch.knot.KnotClient\"," +
                "\"clientVersion\":\"1.21.1\",\"libraries\":[]}");
            File.WriteAllText(Path.Combine(instanceDir, "crash-reports", "iso.txt"),
                "Minecraft Version: 1.21.1\nisolated crash report");
            File.WriteAllText(Path.Combine(instanceDir, "logs", "latest.log"), "isolated latest log line");
            WriteCrashReport("root.txt", "root crash report");
            File.WriteAllText(Path.Combine(_gameDir, "logs", "latest.log"), "root latest log line");

            Assert.Equal(Path.GetFullPath(instanceDir), Path.GetFullPath(AgentGameDirectory.ResolveActive(_gameDir)));

            (string listContent, bool listError) = await InvokeAsync(
                _registry, "launcher.list_crash_reports", "{}", Context(shell: false));
            Assert.False(listError, listContent);
            Assert.Contains("iso.txt", listContent);
            Assert.DoesNotContain("root.txt", listContent);

            (string crashContent, bool crashError) = await InvokeAsync(
                _registry, "launcher.read_crash_report", "{}", Context(shell: false));
            Assert.False(crashError, crashContent);
            Assert.Contains("isolated crash report", crashContent);
            Assert.DoesNotContain("root crash report", crashContent);

            (string logContent, bool logError) = await InvokeAsync(
                _registry, "launcher.read_latest_log", "{}", Context(shell: false));
            Assert.False(logError, logContent);
            Assert.Contains("isolated latest log line", logContent);
            Assert.DoesNotContain("root latest log line", logContent);

            var (instance, root) = AgentChatPage.FindSelectedInstance(_gameDir);
            Assert.NotNull(instance);
            Assert.Equal("iso", instance!.Id);
            Assert.Equal(Path.GetFullPath(instanceDir), Path.GetFullPath(root));
            AgentTaskDraft? draft = LauncherAgentTasks.DiagnoseLatestCrash(root);
            Assert.NotNull(draft);
            Assert.Contains("1.21.1", draft!.Context);

            // 关闭隔离后回退到游戏根目录：日志工具与快捷诊断必须读根目录的报告。
            Assert.True(YamlRead.SaveDefaultVersionIsolation(false));
            Assert.Equal(Path.GetFullPath(_gameDir), Path.GetFullPath(AgentGameDirectory.ResolveActive(_gameDir)));
            (string rootLog, bool rootLogError) = await InvokeAsync(
                _registry, "launcher.read_latest_log", "{}", Context(shell: false));
            Assert.False(rootLogError, rootLog);
            Assert.Contains("root latest log line", rootLog);
            Assert.DoesNotContain("isolated latest log line", rootLog);
            var (_, flatRoot) = AgentChatPage.FindSelectedInstance(_gameDir);
            Assert.Equal(Path.GetFullPath(_gameDir), Path.GetFullPath(flatRoot));
        }
        finally
        {
            YamlRead.SaveDefaultVersionIsolation(oldIsolation);
            LocalSettings.Current.SelectedInstanceId = oldSelected;
        }
    }

    [Fact]
    public async Task CrashReportBoundaryRejectsTraversalAndTruncates()
    {
        WriteCrashReport("big.txt", new string('x', 4000));

        string report = LauncherLogTools.ReadCrashReport(_gameDir, "big.txt", 500);
        Assert.Contains("全文 4000 字符", report);
        Assert.Contains("内容超过 500 字符，已截断", report);
        Assert.DoesNotContain(new string('x', 1000), report);

        Assert.Throws<ArgumentException>(() =>
            LauncherLogTools.ReadCrashReport(_gameDir, "../outside.txt", 500));
        Assert.Throws<ArgumentException>(() =>
            LauncherLogTools.ReadCrashReport(_gameDir, "sub/big.txt", 500));

        (string content, bool isError) = await InvokeAsync(
            _registry, "launcher.read_crash_report", """{"name":"../outside.txt"}""", Context(shell: false));
        Assert.True(isError);
        Assert.Contains("错误", content);
    }

    [Fact]
    public void LogToolsAreTrustedReadOnlyAndPlanIsNotExposedOverMcp()
    {
        var settings = new AgentSettings();
        List<AgentToolDefinition> tools = _registry.Resolve(settings.Tools, trustEndpoint: true, shellMode: false).ToList();
        foreach (string name in new[]
                 {
                     "launcher.list_crash_reports", "launcher.read_crash_report", "launcher.read_latest_log",
                 })
        {
            AgentToolDefinition tool = Assert.Single(tools, candidate => candidate.Name == name);
            Assert.Equal(AgentToolRisk.Read, tool.Risk);
            Assert.True(tool.ExposesLocalInfo);
            Assert.False(tool.ShellOnly);
        }

        Assert.Contains(tools, tool => tool.Name == AgentToolNames.UpdatePlan);
        IReadOnlyList<AgentToolDefinition> untrusted = _registry.Resolve(settings.Tools, trustEndpoint: false, shellMode: false);
        Assert.DoesNotContain(untrusted, tool => tool.ExposesLocalInfo);
        foreach (string name in new[]
                 {
                     "launcher.list_crash_reports", "launcher.read_crash_report", "launcher.read_latest_log",
                 })
        {
            Assert.DoesNotContain(untrusted, tool => tool.Name == name);
        }

        settings.Tools.LauncherControl = false;
        Assert.DoesNotContain(
            _registry.Resolve(settings.Tools, trustEndpoint: true, shellMode: false),
            tool => tool.Name.StartsWith("launcher.", StringComparison.Ordinal));
        settings.Tools.LauncherControl = true;

        IReadOnlyList<AgentToolDefinition> mcpReadOnly = LauncherMcpServer.ResolveTools(settings);
        Assert.Contains(mcpReadOnly, tool => tool.Name == "launcher.read_latest_log");
        Assert.DoesNotContain(mcpReadOnly, tool => tool.Name == AgentToolNames.UpdatePlan);
        Assert.DoesNotContain(mcpReadOnly, tool => tool.Name == "launcher.toast");

        settings.McpServer.AllowWrites = true;
        IReadOnlyList<AgentToolDefinition> mcpWrite = LauncherMcpServer.ResolveTools(settings);
        Assert.Contains(mcpWrite, tool => tool.Name == "launcher.toast");
        Assert.DoesNotContain(mcpWrite, tool => tool.Name == AgentToolNames.UpdatePlan);
    }

    // ---------- 崩溃诊断快捷任务 ----------

    [Fact]
    public void QuickCrashDraftUsesNewestReportWithoutLeakingSecrets()
    {
        Assert.Null(LauncherAgentTasks.DiagnoseLatestCrash(_gameDir));
        Assert.Null(LauncherAgentTasks.DiagnoseLatestCrash(" "));

        WriteCrashReport("crash-2026-01-01_12.00.00-client.txt", string.Join(Environment.NewLine,
            "---- Minecraft Crash Report ----",
            "Minecraft Version: 1.21.1",
            "Description: Unexpected error",
            "java.lang.OutOfMemoryError: Java heap space",
            "--accessToken SuperSecretToken123"));
        File.WriteAllText(Path.Combine(_gameDir, "logs", "latest.log"), string.Join(Environment.NewLine,
            "[12:00:00] [main/INFO]: Starting",
            "[12:00:01] [main/ERROR]: java.lang.OutOfMemoryError: Java heap space",
            "--accessToken SuperSecretToken123"));

        AgentTaskDraft? draft = LauncherAgentTasks.DiagnoseLatestCrash(_gameDir);
        Assert.NotNull(draft);
        Assert.Equal(AgentTaskKind.CrashDiagnosis, draft!.Kind);
        Assert.Contains("1.21.1", draft.Context);
        Assert.Contains("memory.heap", draft.Context);
        Assert.DoesNotContain("SuperSecretToken123", draft.Context);
        Assert.DoesNotContain("java.lang.OutOfMemoryError", draft.Context);
        Assert.False(string.IsNullOrWhiteSpace(draft.Prompt));
    }

    // ---------- 任务计划 ----------

    [Fact]
    public void PlanParseNormalizesStepsAndRejectsEmptyPlans()
    {
        AgentPlan plan = ParsePlan("""
            {"title":"  排查启动失败  ","steps":["  确认 Java 版本  ",{"title":" 检查崩溃报告 ","done":true,"note":"  看最新报告  "},{"title":"   "}]}
            """);
        Assert.Equal("排查启动失败", plan.Title);
        Assert.Equal(2, plan.Steps.Count);
        Assert.Equal("确认 Java 版本", plan.Steps[0].Title);
        Assert.False(plan.Steps[0].Done);
        Assert.True(plan.Steps[1].Done);
        Assert.Equal("看最新报告", plan.Steps[1].Note);
        Assert.Equal(1, plan.Completed);
        Assert.False(plan.IsComplete);

        string manyJson = JsonSerializer.Serialize(new
        {
            title = new string('t', 150),
            steps = Enumerable.Range(0, 20).Select(_ => new
            {
                title = new string('s', 150),
                note = new string('n', 250),
            }).ToArray(),
        });
        AgentPlan many = ParsePlan(manyJson);
        Assert.Equal(12, many.Steps.Count);
        Assert.Equal(120, many.Title!.Length);
        Assert.Equal(120, many.Steps[0].Title.Length);
        Assert.Equal(200, many.Steps[0].Note!.Length);

        Assert.Throws<ArgumentException>(() => ParsePlan("{}"));
        Assert.Throws<ArgumentException>(() => ParsePlan("""{"steps":[]}"""));
        Assert.Throws<ArgumentException>(() => ParsePlan("""{"steps":["   "]}"""));
        Assert.Throws<ArgumentException>(() => ParsePlan("""{"steps":"not-array"}"""));
    }

    [Fact]
    public async Task UpdatePlanToolPublishesPlanAndSupportsAllDone()
    {
        var reports = new List<AgentPlan>();
        AgentToolContext context = Context(shell: false, reportPlan: plan => reports.Add(plan));

        (string content, bool isError) = await InvokeAsync(_registry, AgentToolNames.UpdatePlan,
            """{"title":"排查启动","steps":["确认 Java 版本",{"title":"检查崩溃报告","done":true}]}""", context);
        Assert.False(isError, content);
        Assert.Single(reports);
        Assert.Equal("排查启动", reports[0].Title);
        Assert.Equal(2, reports[0].Steps.Count);
        Assert.Equal(1, reports[0].Completed);
        Assert.False(reports[0].IsComplete);
        Assert.Contains("1/2", content);
        Assert.Contains("[ ]", content);
        Assert.Contains("[x]", content);
        Assert.DoesNotContain("全部步骤已完成", content);

        (string doneContent, bool doneError) = await InvokeAsync(_registry, AgentToolNames.UpdatePlan,
            """{"title":"排查启动","steps":[{"title":"确认 Java 版本","done":true},{"title":"检查崩溃报告","done":true}]}""",
            context);
        Assert.False(doneError, doneContent);
        Assert.Equal(2, reports.Count);
        Assert.True(reports[1].IsComplete);
        Assert.Contains("全部步骤已完成", doneContent);
    }

    [Fact]
    public async Task SessionPlanToolUpdatesConversationPersistsAndClearResets()
    {
        var settings = new AgentSettings
        {
            ActiveProviderId = "p1",
            ActiveModel = "test-model",
            MaxOutputTokens = AgentOutputLimits.Default,
            ContextWindow = 1_000_000,
            Streaming = false,
            Providers = new List<AgentProviderConfig>
            {
                new() { Id = "p1", BaseUrl = "https://api.openai.com/v1", Models = { "test-model" } },
            },
        };

        var conversation = new AgentConversation
        {
            Id = "plan-" + Guid.NewGuid().ToString("n"),
            Title = "计划测试",
        };
        string planArgs = """{"title":"排查启动失败","steps":["确认 Java 版本",{"title":"检查崩溃报告","done":true}]}""";
        int calls = 0;
        AgentRequest? firstRequest = null;
        int planEvents = 0;

        var session = new AgentSession(settings, conversation, (request, _, _) =>
        {
            calls++;
            if (calls == 1)
            {
                firstRequest = request;
                var turn = new AgentTurn();
                turn.ToolCalls.Add(new AgentToolCall
                {
                    Id = "plan_call",
                    Name = AgentToolNames.UpdatePlan,
                    ArgumentsJson = planArgs,
                });
                return Task.FromResult(turn);
            }

            return Task.FromResult(new AgentTurn { Text = "计划已更新，继续排查。" });
        }, tools: AgentToolRegistry.CreateDefault());
        session.PlanChanged += () => planEvents++;

        await session.SendAsync("请帮我排查启动失败", CancellationToken.None);

        Assert.Equal(2, calls);
        Assert.NotNull(firstRequest);
        Assert.Contains(firstRequest!.Tools, tool => tool.Name == AgentToolNames.UpdatePlan);
        Assert.Contains("agent.update_plan", firstRequest.SystemPrompt);
        Assert.Equal(1, planEvents);
        Assert.NotNull(conversation.Plan);
        Assert.Equal("排查启动失败", conversation.Plan!.Title);
        Assert.Equal(2, conversation.Plan.Steps.Count);
        Assert.Equal(1, conversation.Plan.Completed);

        AgentConversation loaded = Assert.Single(AgentStore.List(), item => item.Id == conversation.Id);
        Assert.NotNull(loaded.Plan);
        Assert.Equal("排查启动失败", loaded.Plan!.Title);
        Assert.Equal(2, loaded.Plan.Steps.Count);
        Assert.True(loaded.Plan.Steps[1].Done);

        int reloadEvents = 0;
        var restored = new AgentSession(settings, new AgentConversation(),
            (_, _, _) => Task.FromResult(new AgentTurn { Text = "ok" }), tools: AgentToolRegistry.CreateDefault());
        restored.PlanChanged += () => reloadEvents++;
        Assert.True(restored.TryLoad(loaded));
        Assert.Equal(1, reloadEvents);
        Assert.NotNull(restored.Conversation.Plan);
        Assert.Equal(2, restored.Conversation.Plan!.Steps.Count);

        int clearEvents = 0;
        restored.PlanChanged += () => clearEvents++;
        Assert.True(restored.TryClear());
        Assert.Equal(1, clearEvents);
        Assert.Null(restored.Conversation.Plan);
        string raw = File.ReadAllText(AgentStore.PathFor(conversation.Id));
        Assert.DoesNotContain("Plan", raw);
    }

    [Fact]
    public void ProjectInjectsCurrentPlanIntoNewestTurnAndSurvivesBudgetTrimming()
    {
        var conversation = new AgentConversation
        {
            ContextStartIndex = 0,
            Plan = new AgentPlan
            {
                Title = "排查启动失败",
                Steps =
                {
                    new AgentPlanStep { Title = "确认 Java 版本", Done = true },
                    new AgentPlanStep { Title = "检查崩溃报告", Note = "看 logs/latest.log" },
                },
            },
        };
        conversation.Messages.Add(AgentMessage.User("第一条消息"));
        conversation.Messages.Add(AgentMessage.Assistant("第一条回答"));
        conversation.Messages.Add(AgentMessage.User("继续"));
        conversation.Messages.Add(AgentMessage.Assistant("好的"));

        List<List<AgentMessage>> turns = AgentRequestContext.Project(conversation, "scope");

        Assert.Equal(2, turns.Count);
        Assert.DoesNotContain("当前会话计划", turns[0][0].Text);
        Assert.Contains("【当前会话计划", turns[1][0].Text);
        Assert.Contains("1. [x] 确认 Java 版本", turns[1][0].Text);
        Assert.Contains("2. [ ] 检查崩溃报告（看 logs/latest.log）", turns[1][0].Text);
        Assert.Contains("进度：1/2", turns[1][0].Text);

        int newestTurnCost = turns[^1].Sum(TokenEstimator.EstimateMessage);
        var (messages, _, fits) = AgentRequestContext.Budget(
            turns, overhead: 0, budget: newestTurnCost, compactAt: newestTurnCost, compact: true);

        Assert.True(fits);
        Assert.Single(messages, message => message.Role == AgentRole.User);
        Assert.Contains("当前会话计划", messages[0].Text);
    }

    // ---------- 写入撤销 ----------

    [Fact]
    public async Task UndoRestoresEditsDeletesCreatedFilesAndRefusesStaleChanges()
    {
        AgentToolContext context = Context(shell: true);

        string editPath = Path.Combine(_root, "edit-me.txt");
        File.WriteAllText(editPath, "alpha beta");
        (string editContent, bool editError) = await InvokeAsync(_registry, "fs.edit_file",
            """{"path":"edit-me.txt","old_string":"beta","new_string":"BETA"}""", context);
        Assert.False(editError, editContent);
        Assert.Equal("alpha BETA", File.ReadAllText(editPath));
        Assert.True(AgentWriteUndo.CanUndo(_root, "edit-me.txt"));
        Assert.True(AgentWriteUndo.TryUndo(_root, "edit-me.txt", out string restored));
        Assert.Contains("edit-me.txt", restored);
        Assert.Equal("alpha beta", File.ReadAllText(editPath));
        Assert.False(AgentWriteUndo.CanUndo(_root, "edit-me.txt"));

        string createdPath = Path.Combine(_root, "created.txt");
        (string newContent, bool newError) = await InvokeAsync(_registry, "fs.write_file",
            """{"path":"created.txt","content":"hello"}""", context);
        Assert.False(newError, newContent);
        Assert.True(File.Exists(createdPath));
        Assert.True(AgentWriteUndo.CanUndo(_root, "created.txt"));
        Assert.True(AgentWriteUndo.TryUndo(_root, "created.txt", out string removed));
        Assert.Contains("created.txt", removed);
        Assert.False(File.Exists(createdPath));

        string stalePath = Path.Combine(_root, "stale.txt");
        File.WriteAllText(stalePath, "v0");
        (string staleContent, bool staleError) = await InvokeAsync(_registry, "fs.edit_file",
            """{"path":"stale.txt","old_string":"v0","new_string":"v1"}""", context);
        Assert.False(staleError, staleContent);
        File.WriteAllText(stalePath, "v2");
        Assert.False(AgentWriteUndo.TryUndo(_root, "stale.txt", out string staleMessage));
        Assert.False(string.IsNullOrWhiteSpace(staleMessage));
        Assert.Equal("v2", File.ReadAllText(stalePath));

        string missingPath = Path.Combine(_root, "missing.txt");
        (string missingContent, bool missingError) = await InvokeAsync(_registry, "fs.write_file",
            """{"path":"missing.txt","content":"bye"}""", context);
        Assert.False(missingError, missingContent);
        File.Delete(missingPath);
        Assert.False(AgentWriteUndo.TryUndo(_root, "missing.txt", out string missingMessage));
        Assert.False(string.IsNullOrWhiteSpace(missingMessage));

        Assert.False(AgentWriteUndo.TryUndo(_root, "never-written.txt", out string noneMessage));
        Assert.False(string.IsNullOrWhiteSpace(noneMessage));
        Assert.False(AgentWriteUndo.CanUndo(_root, "../escape.txt"));
        Assert.False(AgentWriteUndo.TryUndo(_root, "../escape.txt", out _));

        string outside = Path.Combine(Path.GetDirectoryName(_root)!, "outside-" + Guid.NewGuid().ToString("n") + ".txt");
        File.WriteAllText(outside, "outside");
        try
        {
            AgentWriteUndo.Record(_root, outside, null, "outside", new UTF8Encoding(false));
            Assert.False(AgentWriteUndo.CanUndo(_root, outside));
            Assert.False(AgentWriteUndo.TryUndo(_root, outside, out _));
            Assert.Equal("outside", File.ReadAllText(outside));
        }
        finally
        {
            try
            {
                File.Delete(outside);
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task LoadingOrClearingConversationDropsUndoSnapshots()
    {
        string path = Path.Combine(_root, "undo.txt");
        File.WriteAllText(path, "before");
        AgentToolContext context = Context(shell: true);
        (string content, bool isError) = await InvokeAsync(_registry, "fs.edit_file",
            """{"path":"undo.txt","old_string":"before","new_string":"after"}""", context);
        Assert.False(isError, content);
        Assert.True(AgentWriteUndo.CanUndo(_root, "undo.txt"));

        var session = new AgentSession(new AgentSettings(), new AgentConversation());
        Assert.True(session.TryLoad(new AgentConversation()));
        Assert.False(AgentWriteUndo.CanUndo(_root, "undo.txt"));

        File.WriteAllText(path, "again");
        (string content2, bool error2) = await InvokeAsync(_registry, "fs.edit_file",
            """{"path":"undo.txt","old_string":"again","new_string":"changed"}""", context);
        Assert.False(error2, content2);
        Assert.True(AgentWriteUndo.CanUndo(_root, "undo.txt"));
        Assert.True(session.TryClear());
        Assert.False(AgentWriteUndo.CanUndo(_root, "undo.txt"));
    }

    // ---------- 本地化与界面发现入口 ----------

    private static readonly string[] NewCopyKeys =
    {
        "Agent.Chat.QuickTitle",
        "Agent.Chat.QuickInstance",
        "Agent.Chat.QuickInstanceTip",
        "Agent.Chat.QuickCrash",
        "Agent.Chat.QuickCrashTip",
        "Agent.Chat.QuickNoGameDir",
        "Agent.Chat.QuickInstanceNone",
        "Agent.Chat.QuickCrashNone",
        "Agent.Chat.QuickFailed",
        "Agent.Chat.Suggest5",
        "Agent.Plan.Title",
        "Agent.Plan.Progress",
        "Agent.Plan.Done",
        "Agent.Tool.Undo",
        "Agent.Tool.UndoTitle",
        "Agent.Tool.UndoConfirm",
        "Agent.Undo.Restored",
        "Agent.Undo.Removed",
        "Agent.Undo.NoRecord",
        "Agent.Undo.Missing",
        "Agent.Undo.Changed",
    };

    private static string FindRepoRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Mofumofu.slnx"))) return directory.FullName;
            directory = directory.Parent;
        }

        throw new InvalidOperationException("没有找到仓库根目录（Mofumofu.slnx）。");
    }

    [Fact]
    public void NewFeatureCopyExistsInAllSevenLocales()
    {
        string repoRoot = FindRepoRoot();
        foreach (string culture in new[] { "zh-CN", "zh-TW", "en-US", "ja-JP", "de-DE", "ru-RU", "eo" })
        {
            string path = Path.Combine(repoRoot, "Mofumofu.Launcher", "Localization", culture, "Agent.json");
            Assert.True(File.Exists(path), path);
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
            foreach (string key in NewCopyKeys)
            {
                Assert.True(document.RootElement.TryGetProperty(key, out JsonElement value),
                    culture + ": 缺少 " + key);
                Assert.False(string.IsNullOrWhiteSpace(value.GetString()), culture + ": 文案为空 " + key);
            }
        }
    }

    private static Window Host(Control content)
    {
        var window = new Window { Width = 1400, Height = 900, Content = content };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        window.Measure(new Size(1400, 900));
        window.Arrange(new Rect(0, 0, 1400, 900));
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    [Trait("Category", "UI")]
    [Trait("Gate", "Smoke")]
    [Fact]
    public void EmptyChatShowsDiscoverableQuickActionsAndLogSuggestion()
    {
        HeadlessUi.Run(() =>
        {
            var view = new AgentChatPage();
            Window window = Host(view);
            try
            {
                List<Button> buttons = view.GetVisualDescendants().OfType<Button>().ToList();
                Button instanceButton = Assert.Single(buttons, button => button.Name == "AgentQuickInstance");
                Button crashButton = Assert.Single(buttons, button => button.Name == "AgentQuickCrash");

                Assert.Equal(L.T("Agent.Chat.QuickInstance", "体检当前实例"), instanceButton.Content?.ToString());
                Assert.Equal(L.T("Agent.Chat.QuickCrash", "诊断最近一次崩溃"), crashButton.Content?.ToString());
                Assert.Equal(L.T("Agent.Chat.QuickInstanceTip",
                    "读取当前实例的版本、Java、内存与模组数量，交给 MofuAgent 给出检查建议"),
                    ToolTip.GetTip(instanceButton));
                Assert.Equal(L.T("Agent.Chat.QuickCrashTip", "分析游戏目录里最新的崩溃报告与 latest.log"),
                    ToolTip.GetTip(crashButton));
                Assert.Contains(buttons, button =>
                    string.Equals(button.Content?.ToString(), L.T("Agent.Chat.Suggest5", "看看最近的游戏日志，找找报错"),
                        StringComparison.Ordinal));
                Assert.NotNull(view.GetVisualDescendants().OfType<TextBox>()
                    .Single(box => box.Classes.Contains("ag-composer-input")));
            }
            finally
            {
                window.Close();
            }
        });
    }
}
