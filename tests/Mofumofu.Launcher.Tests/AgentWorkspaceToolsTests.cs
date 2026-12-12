using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Mofumofu.Launcher.Services.Agent;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// Shell 模式的边界：diff 统计、工作目录守卫、模式门控、权限三档与文件工具的真实读写。
/// </summary>
public sealed class AgentWorkspaceToolsTests : IDisposable
{
    // 工作区放在测试输出目录里：系统临时目录在部分沙箱里不可写。
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "agent-workspace-tests", Guid.NewGuid().ToString("n"));

    public AgentWorkspaceToolsTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch
        {
        }
    }

    private AgentToolContext Context(
        AgentApprovalMode approval = AgentApprovalMode.Always,
        bool confirmWrites = false,
        Action<AgentFileChange>? report = null,
        bool shell = true) => new()
    {
        AskAsync = (_, _, _, _) => Task.FromResult(string.Empty),
        ConfirmAsync = (_, _, _) => Task.FromResult(true),
        ReportFileChange = report,
        Settings = new AgentSettings
        {
            Tools = new AgentToolSettings
            {
                WorkspaceRoot = _root,
                ConfirmWrites = confirmWrites,
                Approval = approval,
            },
        },
        TrustEndpoint = true,
        ShellMode = shell,
    };

    private static Task<(string Content, bool IsError)> InvokeAsync(
        AgentToolRegistry registry, string name, string arguments, AgentToolContext context) =>
        registry.InvokeAsync(new AgentToolCall { Id = "call_1", Name = name, ArgumentsJson = arguments }, context,
            CancellationToken.None);

    // ---------- diff ----------

    [Fact]
    public void DiffCountsAddedAndRemovedLines()
    {
        (List<AgentDiffLine> lines, int added, int removed) = AgentDiff.Compute("a\nb\nc", "a\nB\nc");

        Assert.Equal(1, added);
        Assert.Equal(1, removed);
        Assert.Contains(lines, line => line.Kind == AgentDiffKind.Add && line.Text == "B");
        Assert.Contains(lines, line => line.Kind == AgentDiffKind.Remove && line.Text == "b");
    }

    [Fact]
    public void NewFileIsAllAdded()
    {
        AgentFileChange change = AgentDiff.Compare("new.txt", null, "one\ntwo");

        Assert.True(change.Created);
        Assert.Equal(2, change.Added);
        Assert.Equal(0, change.Removed);
        Assert.All(change.Lines, line => Assert.Equal(AgentDiffKind.Add, line.Kind));
    }

    [Fact]
    public void DiffKeepsOnlyNearbyContext()
    {
        string before = string.Join('\n', Enumerable.Range(1, 200).Select(i => "line " + i));
        string after = before.Replace("line 100", "line one hundred", StringComparison.Ordinal);

        AgentFileChange change = AgentDiff.Compare("big.txt", before, after);

        Assert.Equal(1, change.Added);
        Assert.Equal(1, change.Removed);
        // 改动上下各留 3 行上下文：1 增 + 1 删 + 6 上下文。
        Assert.Equal(8, change.Lines.Count);
        Assert.False(change.Truncated);
    }

    [Fact]
    public void HugeDiffIsTruncatedForStorage()
    {
        string after = string.Join('\n', Enumerable.Range(1, AgentDiff.MaxStoredLines + 200).Select(i => "new " + i));

        AgentFileChange change = AgentDiff.Compare("huge.txt", string.Empty, after);

        Assert.Equal(AgentDiff.MaxStoredLines + 200, change.Added);
        Assert.True(change.Truncated);
        Assert.Equal(AgentDiff.MaxStoredLines, change.Lines.Count);
    }

    [Fact]
    public void SplitLinesHandlesCrlfAndTrailingNewline()
    {
        Assert.Equal(new[] { "a", "b" }, AgentDiff.SplitLines("a\r\nb\r\n"));
        Assert.Empty(AgentDiff.SplitLines(string.Empty));
    }

    // ---------- 工作目录守卫 ----------

    [Fact]
    public void WorkspaceRejectsPathsOutsideRoot()
    {
        Assert.Throws<ArgumentException>(() => AgentWorkspace.ResolveFile(_root, "../outside.txt"));
        Assert.Throws<ArgumentException>(() => AgentWorkspace.ResolveFile(_root, "nested/../../outside.txt"));
        Assert.Throws<ArgumentException>(() =>
            AgentWorkspace.ResolveFile(_root, Path.Combine(Path.GetTempPath(), "elsewhere.txt")));
        Assert.Throws<ArgumentException>(() => AgentWorkspace.ResolveFile(_root, "  "));
    }

    [Fact]
    public void WorkspaceAcceptsPathsInsideRoot()
    {
        string resolved = AgentWorkspace.ResolveFile(_root, "src/app.cs");

        Assert.True(AgentWorkspace.IsInside(_root, resolved));
        Assert.Equal("app.cs", Path.GetFileName(resolved));
        Assert.Equal(_root, AgentWorkspace.ResolveDirectory(_root, null));
    }

    // ---------- 模式门控 ----------

    [Fact]
    public void ShellOnlyToolsAppearOnlyInShellMode()
    {
        AgentToolRegistry registry = AgentToolRegistry.CreateDefault();
        var settings = new AgentToolSettings();

        List<string> normal = registry.Resolve(settings, true, false).Select(tool => tool.Name).ToList();
        List<string> shell = registry.Resolve(settings, true, true).Select(tool => tool.Name).ToList();

        Assert.DoesNotContain("shell.run", normal);
        Assert.DoesNotContain("fs.write_file", normal);
        Assert.Contains("launcher.get_status", normal);
        Assert.Contains("shell.run", shell);
        Assert.Contains("fs.read_file", shell);
        Assert.Contains("fs.write_file", shell);
        Assert.Contains("fs.edit_file", shell);
        // 下载工具两种模式都可用。
        Assert.Contains("download.search", normal);
        Assert.Contains("download.install", normal);
    }

    [Fact]
    public async Task ShellToolIsRefusedInNormalMode()
    {
        AgentToolRegistry registry = AgentToolRegistry.CreateDefault();

        (string content, bool isError) = await InvokeAsync(
            registry, "shell.run", """{"command":"echo hi"}""", Context(shell: false));

        Assert.True(isError);
        Assert.Contains("Shell 模式", content);
    }

    // ---------- 权限三档 ----------

    [Fact]
    public async Task AskModeConfirmsEveryWrite()
    {
        AgentToolRegistry registry = AgentToolRegistry.CreateDefault();
        int confirms = 0;
        AgentToolContext context = new()
        {
            AskAsync = (_, _, _, _) => Task.FromResult(string.Empty),
            ConfirmAsync = (_, _, _) => { confirms++; return Task.FromResult(true); },
            Settings = new AgentSettings
            {
                Tools = new AgentToolSettings { WorkspaceRoot = _root, ConfirmWrites = true, Approval = AgentApprovalMode.Ask },
            },
            TrustEndpoint = true,
            ShellMode = true,
        };

        await InvokeAsync(registry, "fs.write_file", """{"path":"a.txt","content":"x"}""", context);

        Assert.Equal(1, confirms);
    }

    [Fact]
    public async Task AlwaysModeSkipsConfirmation()
    {
        AgentToolRegistry registry = AgentToolRegistry.CreateDefault();
        int confirms = 0;
        AgentToolContext context = new()
        {
            AskAsync = (_, _, _, _) => Task.FromResult(string.Empty),
            ConfirmAsync = (_, _, _) => { confirms++; return Task.FromResult(true); },
            Settings = new AgentSettings
            {
                Tools = new AgentToolSettings { WorkspaceRoot = _root, ConfirmWrites = true, Approval = AgentApprovalMode.Always },
            },
            TrustEndpoint = true,
            ShellMode = true,
        };

        (string content, bool isError) = await InvokeAsync(
            registry, "fs.write_file", """{"path":"a.txt","content":"x"}""", context);

        Assert.False(isError, content);
        Assert.Equal(0, confirms);
    }

    [Fact]
    public void EmptyTurnExplainsTruncationInsteadOfGenericMessage()
    {
        var truncated = new AgentTurn { Reasoning = "想了很多", FinishReason = "length" };
        Assert.Contains("输出额度", AgentSession.DescribeEmptyTurn(truncated));

        var anthropic = new AgentTurn { Reasoning = "想了很多", FinishReason = "max_tokens" };
        Assert.Contains("输出额度", AgentSession.DescribeEmptyTurn(anthropic));

        var gemini = new AgentTurn { Reasoning = "想了很多", FinishReason = "MAX_TOKENS" };
        Assert.Contains("输出额度", AgentSession.DescribeEmptyTurn(gemini));

        var reasonedOnly = new AgentTurn { Reasoning = "想了很多" };
        Assert.Contains("只输出了思考过程", AgentSession.DescribeEmptyTurn(reasonedOnly));

        var nothing = new AgentTurn();
        Assert.Equal("（模型没有返回内容）", AgentSession.DescribeEmptyTurn(nothing));

        var calls = new AgentTurn();
        calls.ToolCalls.Add(new AgentToolCall { Id = "1", Name = "fs.read_file" });
        Assert.Equal("（当前请求不允许调用工具）", AgentSession.DescribeEmptyTurn(calls));
    }

    [Theory]
    [InlineData("Invalid request: max_tokens is too large", true)]
    [InlineData("max_completion_tokens exceeds the model limit", true)]
    [InlineData("maxOutputTokens must be <= 32768", true)]
    [InlineData("maximum output tokens is 4096", true)]
    [InlineData("context length exceeded", false)]
    [InlineData("", false)]
    public void OutputLimitErrorsAreRecognised(string message, bool expected) =>
        Assert.Equal(expected, AgentOutputLimits.LooksLikeOutputLimit(message));

    [Fact]
    public async Task OutputBudgetIsHalvedUntilTheModelAcceptsIt()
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

        var budgets = new List<int>();
        var notices = new List<string>();
        var session = new AgentSession(settings, new AgentConversation(), (request, _, _) =>
        {
            budgets.Add(request.MaxOutputTokens);
            if (request.MaxOutputTokens > 4096)
                throw new AgentRequestException("Invalid request: max_tokens is too large for this model");
            return Task.FromResult(new AgentTurn { Text = "写好了喵" });
        }, _ => true, new AgentToolRegistry());
        session.Notice += notices.Add;

        await session.SendAsync("写个脚本", CancellationToken.None);

        Assert.Equal(new[] { 65536, 32768, 16384, 8192, 4096 }, budgets);
        Assert.Equal("写好了喵", session.Conversation.Messages.Last().Text);
        Assert.Contains(notices, notice => notice.Contains("自动降到"));
    }

    [Fact]
    public void ApprovalDefaultsToAlwaysAndLegacyAutoStillConfirms()
    {
        Assert.Equal(AgentApprovalMode.Always, new AgentToolSettings().Approval);
        Assert.False(AgentApproval.NeedsConfirmation(AgentApprovalMode.Always));
        Assert.True(AgentApproval.NeedsConfirmation(AgentApprovalMode.Ask));
        Assert.True(AgentApproval.NeedsConfirmation(AgentApprovalMode.Auto));
        Assert.Equal(2, AgentApproval.All.Count);
        Assert.Equal(0, AgentApproval.IndexOf(AgentApprovalMode.Auto));
    }

    [Fact]
    public async Task LegacyAutoModeStillAsksThePlayer()
    {
        AgentToolRegistry registry = AgentToolRegistry.CreateDefault();
        int confirms = 0;
        AgentToolContext context = new()
        {
            AskAsync = (_, _, _, _) => Task.FromResult(string.Empty),
            ConfirmAsync = (_, _, _) => { confirms++; return Task.FromResult(true); },
            Settings = new AgentSettings
            {
                Tools = new AgentToolSettings { WorkspaceRoot = _root, ConfirmWrites = true, Approval = AgentApprovalMode.Auto },
            },
            TrustEndpoint = true,
            ShellMode = true,
        };

        await InvokeAsync(registry, "fs.write_file", """{"path":"a.txt","content":"x"}""", context);

        Assert.Equal(1, confirms);
    }

    [Fact]
    public void ThinkingEffortIsTranslatedPerProvider()
    {
        Assert.Null(AgentThinking.OpenAi(AgentThinkingEffort.Default, "https://api.openai.com/v1"));
        Assert.Equal("low", AgentThinking.OpenAi(AgentThinkingEffort.Low, "https://api.openai.com/v1"));
        Assert.Equal("medium", AgentThinking.OpenAi(AgentThinkingEffort.Medium, "https://api.openai.com/v1"));
        Assert.Equal("high", AgentThinking.OpenAi(AgentThinkingEffort.High, "https://api.openai.com/v1"));
        Assert.Equal("xhigh", AgentThinking.OpenAi(AgentThinkingEffort.Max, "https://api.openai.com/v1"));

        // DeepSeek 只收 low / high / max。
        Assert.Equal("high", AgentThinking.OpenAi(AgentThinkingEffort.Medium, "https://api.deepseek.com/v1"));
        Assert.Equal("max", AgentThinking.OpenAi(AgentThinkingEffort.Max, "https://api.deepseek.com/v1"));

        Assert.Null(AgentThinking.Anthropic(AgentThinkingEffort.Default));
        Assert.Equal("max", AgentThinking.Anthropic(AgentThinkingEffort.Max));

        Assert.Null(AgentThinking.Gemini(AgentThinkingEffort.Default));
        Assert.Equal("high", AgentThinking.Gemini(AgentThinkingEffort.Max));
    }

    [Theory]
    [InlineData("Unsupported parameter: reasoning_effort", true)]
    [InlineData("output_config.effort is not supported by this model", true)]
    [InlineData("thinking_level must be one of minimal, low, medium, high", true)]
    [InlineData("context length exceeded", false)]
    public void EffortErrorsAreRecognised(string message, bool expected) =>
        Assert.Equal(expected, AgentThinking.LooksLikeEffortError(message));

    [Fact]
    public async Task ThinkingEffortIsDroppedWhenTheModelRejectsIt()
    {
        var settings = new AgentSettings
        {
            ActiveProviderId = "p1",
            ActiveModel = "test-model",
            Thinking = AgentThinkingEffort.High,
            MaxOutputTokens = 4096,
            ContextWindow = 1_000_000,
            Streaming = false,
            Providers = new List<AgentProviderConfig>
            {
                new() { Id = "p1", BaseUrl = "https://api.openai.com/v1", Models = { "test-model" } },
            },
        };

        var efforts = new List<AgentThinkingEffort>();
        var notices = new List<string>();
        var session = new AgentSession(settings, new AgentConversation(), (request, _, _) =>
        {
            efforts.Add(request.Thinking);
            if (request.Thinking != AgentThinkingEffort.Default)
                throw new AgentRequestException("Unsupported parameter: 'reasoning_effort'");
            return Task.FromResult(new AgentTurn { Text = "好喵" });
        }, _ => true, new AgentToolRegistry());
        session.Notice += notices.Add;

        await session.SendAsync("写个脚本", CancellationToken.None);

        Assert.Equal(new[] { AgentThinkingEffort.High, AgentThinkingEffort.Default }, efforts);
        Assert.Equal("好喵", session.Conversation.Messages.Last().Text);
        Assert.Contains(notices, notice => notice.Contains("思考强度"));
    }

    // ---------- 文件工具 ----------

    [Fact]
    public async Task WriteCreatesFileAndReportsChange()
    {
        AgentToolRegistry registry = AgentToolRegistry.CreateDefault();
        AgentFileChange? reported = null;

        (string content, bool isError) = await InvokeAsync(
            registry, "fs.write_file", """{"path":"notes/hello.txt","content":"one\ntwo\nthree"}""",
            Context(report: change => reported = change));

        Assert.False(isError, content);
        Assert.Equal("one\ntwo\nthree", await File.ReadAllTextAsync(Path.Combine(_root, "notes", "hello.txt")));
        Assert.NotNull(reported);
        Assert.True(reported!.Created);
        Assert.Equal(3, reported.Added);
        Assert.Equal(0, reported.Removed);
        Assert.Equal(Path.Combine("notes", "hello.txt"), reported.Path);
    }

    [Fact]
    public async Task EditReplacesUniqueMatchAndReportsDiff()
    {
        File.WriteAllText(Path.Combine(_root, "app.cs"), "alpha\nbeta\ngamma");
        AgentToolRegistry registry = AgentToolRegistry.CreateDefault();
        AgentFileChange? reported = null;

        (string content, bool isError) = await InvokeAsync(
            registry, "fs.edit_file", """{"path":"app.cs","old_string":"beta","new_string":"BETA\nBETA2"}""",
            Context(report: change => reported = change));

        Assert.False(isError, content);
        Assert.Equal("alpha\nBETA\nBETA2\ngamma", await File.ReadAllTextAsync(Path.Combine(_root, "app.cs")));
        Assert.NotNull(reported);
        Assert.False(reported!.Created);
        Assert.Equal(2, reported.Added);
        Assert.Equal(1, reported.Removed);
    }

    [Fact]
    public async Task EditRefusesAmbiguousMatchUnlessReplaceAll()
    {
        File.WriteAllText(Path.Combine(_root, "dup.txt"), "x\nx\n");
        AgentToolRegistry registry = AgentToolRegistry.CreateDefault();

        (string content, bool isError) = await InvokeAsync(
            registry, "fs.edit_file", """{"path":"dup.txt","old_string":"x","new_string":"y"}""", Context());

        Assert.True(isError);
        Assert.Contains("2 次", content);
        Assert.Equal("x\nx\n", await File.ReadAllTextAsync(Path.Combine(_root, "dup.txt")));

        (string all, bool allError) = await InvokeAsync(
            registry, "fs.edit_file", """{"path":"dup.txt","old_string":"x","new_string":"y","replace_all":true}""", Context());

        Assert.False(allError, all);
        Assert.Equal("y\ny\n", await File.ReadAllTextAsync(Path.Combine(_root, "dup.txt")));
    }

    [Fact]
    public async Task EditReportsMissingMatch()
    {
        File.WriteAllText(Path.Combine(_root, "app.cs"), "alpha");
        AgentToolRegistry registry = AgentToolRegistry.CreateDefault();

        (string content, bool isError) = await InvokeAsync(
            registry, "fs.edit_file", """{"path":"app.cs","old_string":"nope","new_string":"x"}""", Context());

        Assert.True(isError);
        Assert.Contains("没有找到", content);
    }

    [Fact]
    public async Task FileToolsRefuseToEscapeWorkspace()
    {
        AgentToolRegistry registry = AgentToolRegistry.CreateDefault();

        (string content, bool isError) = await InvokeAsync(
            registry, "fs.write_file", """{"path":"../escape.txt","content":"x"}""", Context());

        Assert.True(isError);
        Assert.Contains("超出", content);
    }

    [Fact]
    public async Task ReadReturnsFileContent()
    {
        File.WriteAllText(Path.Combine(_root, "read.txt"), "first\nsecond");
        AgentToolRegistry registry = AgentToolRegistry.CreateDefault();

        (string content, bool isError) = await InvokeAsync(
            registry, "fs.read_file", """{"path":"read.txt"}""", Context());

        Assert.False(isError, content);
        Assert.Contains("first", content);
        Assert.Contains("second", content);
        Assert.Contains("共 2 行", content);
    }

    [Fact]
    public async Task ShellRunsCommandInsideWorkspace()
    {
        if (OperatingSystem.IsWindows()) return; // 只在类 Unix 上跑，避免依赖 cmd 的输出细节。

        AgentToolRegistry registry = AgentToolRegistry.CreateDefault();

        (string content, bool isError) = await InvokeAsync(
            registry, "shell.run", """{"command":"pwd"}""", Context());

        Assert.False(isError, content);
        Assert.Contains("退出码：0", content);
    }
}
