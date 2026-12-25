using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Mofumofu.Launcher.Services.Agent;

public enum AgentToolRisk
{
    Read,

    Write,

    Interactive
}

public sealed class AgentToolContext
{
    public required Func<string, IReadOnlyList<string>, bool, CancellationToken, Task<string>> AskAsync { get; init; }

    public required Func<AgentToolDefinition, string, CancellationToken, Task<bool>> ConfirmAsync { get; init; }

    public string Model { get; init; } = string.Empty;

    public AgentSettings Settings { get; init; } = new();

    /// <summary>
    /// 当前供应商是否为受信任的官方端点。默认 false 是 fail-closed：未显式确认信任时，
    /// 注册表不会把读取本机信息的工具暴露给模型，也不会允许它们被执行。
    /// </summary>
    public bool TrustEndpoint { get; init; }

    /// <summary>当前会话是否处于 Shell 模式：决定 fs.* 与 shell.* 是否可用。</summary>
    public bool ShellMode { get; init; }

    /// <summary>文件工具写入成功后上报改动，界面据此显示 +N / -N 与行级 diff。</summary>
    public Action<AgentFileChange>? ReportFileChange { get; init; }

    /// <summary>agent.update_plan 更新当前会话计划后上报，界面据此刷新计划清单。</summary>
    public Action<AgentPlan>? ReportPlan { get; init; }
}

public sealed class AgentToolDefinition
{
    public required string Name { get; init; }
    public required string Description { get; init; }

    public required string ParametersSchema { get; init; }

    public AgentToolRisk Risk { get; init; } = AgentToolRisk.Read;

    public bool RequiresConfirm { get; init; }

    public bool ExposesLocalInfo { get; init; }

    /// <summary>只在 Shell 模式下暴露（系统 Shell 与工作区文件读写）。</summary>
    public bool ShellOnly { get; init; }

    /// <summary>该工具允许的超时上限（秒）：下载与 Shell 命令比普通工具跑得久。</summary>
    public int? MaxTimeoutSeconds { get; init; }

    public required Func<JsonElement, AgentToolContext, CancellationToken, Task<string>> Handler { get; init; }

    public JsonNode ParametersNode() =>
        JsonNode.Parse(string.IsNullOrWhiteSpace(ParametersSchema) ? "{}" : ParametersSchema) ?? new JsonObject();
}

public sealed class AgentToolRegistry
{
    private readonly Dictionary<string, AgentToolDefinition> _tools = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Func<IReadOnlyList<AgentToolDefinition>>> _providers = new();

    /// <summary>内置工具 + 外部来源（MCP 服务器）当前提供的全部工具。</summary>
    public IReadOnlyCollection<AgentToolDefinition> All => Enumerate().ToList();

    /// <summary>
    /// 挂一个动态工具来源：每次解析 / 查找时现取，MCP 服务器上下线不用重建注册表。
    /// </summary>
    public void AddProvider(Func<IReadOnlyList<AgentToolDefinition>> provider) => _providers.Add(provider);

    private IEnumerable<AgentToolDefinition> Enumerate()
    {
        foreach (AgentToolDefinition tool in _tools.Values) yield return tool;

        foreach (Func<IReadOnlyList<AgentToolDefinition>> provider in _providers)
        {
            IReadOnlyList<AgentToolDefinition> provided;
            try
            {
                provided = provider();
            }
            catch
            {
                continue; // 外部来源出错不应该拖垮内置工具。
            }

            foreach (AgentToolDefinition tool in provided) yield return tool;
        }
    }

    public AgentToolDefinition? Find(string name)
    {
        if (_tools.TryGetValue(name, out var tool)) return tool;

        foreach (AgentToolDefinition candidate in Enumerate())
            if (string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase))
                return candidate;

        return null;
    }

    public void Register(AgentToolDefinition tool) => _tools[tool.Name] = tool;

    /// <summary>
    /// 按设置过滤出本轮真正暴露给模型的工具。trustEndpoint 为 false（自定义/本机端点）时，
    /// 额外剔除读取本机信息的工具，避免本地路径 / 账号 / 实例等被带出到不可信端点。
    /// </summary>
    public IReadOnlyList<AgentToolDefinition> Resolve(
        AgentToolSettings settings, bool trustEndpoint = true, bool shellMode = false) =>
        settings.Enabled
            ? Enumerate()
                .Where(tool => !settings.DisabledTools.Contains(tool.Name, StringComparer.OrdinalIgnoreCase))
                .Where(tool => settings.LauncherControl || !tool.Name.StartsWith("launcher.", StringComparison.Ordinal))
                .Where(tool => trustEndpoint || !tool.ExposesLocalInfo)
                .Where(tool => shellMode || !tool.ShellOnly)
                .OrderBy(tool => tool.Name, StringComparer.Ordinal)
                .ToList()
            : Array.Empty<AgentToolDefinition>();

    public async Task<(string Content, bool IsError)> InvokeAsync(
        AgentToolCall call, AgentToolContext context, CancellationToken cancellationToken)
    {
        AgentToolDefinition? tool = Find(call.Name);
        if (tool is null)
            return ($"错误：不存在名为 {call.Name} 的工具。可用工具见系统提示。", true);

        if (!Resolve(context.Settings.Tools, context.TrustEndpoint, context.ShellMode).Any(active =>
                string.Equals(active.Name, call.Name, StringComparison.OrdinalIgnoreCase)))
        {
            return tool.ShellOnly
                ? ($"错误：工具 {call.Name} 只在 Shell 模式下可用，请让玩家先切换到 Shell 模式。", true)
                : ($"错误：工具 {call.Name} 已被玩家停用，请改用其它方式回答。", true);
        }

        JsonElement arguments;
        try
        {
            using JsonDocument document = JsonDocument.Parse(
                string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
            arguments = document.RootElement.Clone();
        }
        catch (JsonException error)
        {
            return ($"错误：工具参数不是合法 JSON（{error.Message}）。请重新生成参数。", true);
        }

        if (tool.Risk == AgentToolRisk.Write && tool.RequiresConfirm && context.Settings.Tools.ConfirmWrites &&
            AgentApproval.NeedsConfirmation(context.Settings.Tools.Approval))
        {
            bool approved = await context.ConfirmAsync(tool, call.ArgumentsJson, cancellationToken);
            if (!approved) return ("玩家拒绝执行这个操作。请换一种方式，或先和玩家确认需求。", true);
        }

        cancellationToken.ThrowIfCancellationRequested();
        // Interactive questions wait for the player, not for the execution timeout.
        if (tool.Risk == AgentToolRisk.Interactive)
            return await InvokeHandlerAsync(tool, arguments, context, cancellationToken, cancellationToken, null);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        int seconds = ResolveTimeoutSeconds(tool, context.Settings.Tools);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        return await InvokeHandlerAsync(tool, arguments, context, timeout.Token, cancellationToken, seconds);
    }

    /// <summary>单工具超时：默认跟随设置，声明了自己上限的工具（Shell、下载）放宽到那个上限。</summary>
    private static int ResolveTimeoutSeconds(AgentToolDefinition tool, AgentToolSettings settings)
    {
        int configured = Math.Clamp(settings.TimeoutSeconds, 3, 120);
        return tool.MaxTimeoutSeconds is int extended ? Math.Clamp(extended, 3, 600) : configured;
    }

    private static async Task<(string Content, bool IsError)> InvokeHandlerAsync(
        AgentToolDefinition tool, JsonElement arguments, AgentToolContext context,
        CancellationToken handlerToken, CancellationToken cancellationToken, int? timeoutSeconds)
    {

        try
        {
            string content = await tool.Handler(arguments, context, handlerToken);
            return (string.IsNullOrWhiteSpace(content) ? "（工具执行完成，没有返回内容）" : content, false);
        }
        catch (OperationCanceledException) when (timeoutSeconds is not null && !cancellationToken.IsCancellationRequested)
        {
            return ($"错误：工具 {tool.Name} 执行超过 {timeoutSeconds} 秒，已中止。", true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error)
        {
            return ($"错误：工具 {tool.Name} 执行失败：{error.Message}", true);
        }
    }

    public static AgentToolRegistry CreateDefault()
    {
        var registry = new AgentToolRegistry();

        registry.Register(new AgentToolDefinition
        {
            Name = "launcher.list_instances",
            Description = "列出本机所有 Minecraft 实例（版本目录），包含游戏版本、模组数量、上次游玩时间。需要了解玩家装了什么时调用。",
            ParametersSchema = """{"type":"object","properties":{},"required":[]}""",
            ExposesLocalInfo = true,
            Handler = LauncherAgentTools.ListInstancesAsync,
        });

        registry.Register(new AgentToolDefinition
        {
            Name = "launcher.get_status",
            Description = "读取启动器当前状态：选中的实例与账号、游戏是否在运行、游戏目录。回答「现在什么情况」类问题前先调用。",
            ParametersSchema = """{"type":"object","properties":{},"required":[]}""",
            ExposesLocalInfo = true,
            Handler = LauncherAgentTools.GetStatusAsync,
        });

        registry.Register(new AgentToolDefinition
        {
            Name = "launcher.launch_selected",
            Description = "启动玩家当前选中的实例。执行前应确认玩家确实想现在启动。",
            ParametersSchema = """{"type":"object","properties":{},"required":[]}""",
            Risk = AgentToolRisk.Write,
            RequiresConfirm = true,
            Handler = LauncherAgentTools.LaunchSelectedAsync,
        });

        registry.Register(new AgentToolDefinition
        {
            Name = "launcher.open_page",
            Description = "在启动器里切换到指定页面。可选值：home（桌面）、account（账户）、download（下载）、instances（实例）、music（音乐）、online（联机）、servers（服务器）、plugins（插件）、settings（设置）。",
            ParametersSchema = """
                {"type":"object","properties":{"page":{"type":"string","description":"页面 id","enum":["home","account","download","instances","music","online","servers","plugins","settings"]}},"required":["page"]}
                """,
            Risk = AgentToolRisk.Write,
            RequiresConfirm = true,
            Handler = LauncherAgentTools.OpenPageAsync,
        });

        registry.Register(new AgentToolDefinition
        {
            Name = "launcher.toast",
            Description = "在启动器右下角弹一条轻提示，用来即时反馈一句话（不超过 60 字）。",
            ParametersSchema = """{"type":"object","properties":{"message":{"type":"string","description":"提示内容"}},"required":["message"]}""",
            Risk = AgentToolRisk.Write,
            RequiresConfirm = true,
            Handler = LauncherAgentTools.ToastAsync,
        });

        registry.Register(new AgentToolDefinition
        {
            Name = "launcher.list_mods",
            Description = "列出某个实例 mods 目录里的模组文件名。不传 instance 时使用当前选中实例。",
            ParametersSchema = """{"type":"object","properties":{"instance":{"type":"string","description":"实例目录名，可省略"}},"required":[]}""",
            ExposesLocalInfo = true,
            Handler = LauncherAgentTools.ListModsAsync,
        });

        registry.Register(new AgentToolDefinition
        {
            Name = "ask_user",
            Description = "当需要玩家做选择、或者缺少关键信息时，向玩家提问并等待回答。options 给 2~4 个短选项；玩家也可以自己输入。",
            ParametersSchema = """
                {"type":"object","properties":{"question":{"type":"string","description":"要向玩家问的问题"},"options":{"type":"array","items":{"type":"string"},"description":"可选项，最多 4 个"},"allow_free_text":{"type":"boolean","description":"是否允许自由输入，默认 true"}},"required":["question"]}
                """,
            Risk = AgentToolRisk.Interactive,
            Handler = async (arguments, context, cancellationToken) =>
            {
                string question = AgentToolArgs.String(arguments, "question") ?? "需要你确认一下：";
                var options = AgentToolArgs.StringArray(arguments, "options");
                bool freeText = AgentToolArgs.Bool(arguments, "allow_free_text", true);
                string answer = await context.AskAsync(question, options, freeText, cancellationToken);
                return "玩家的回答：" + answer;
            },
        });

        registry.Register(new AgentToolDefinition
        {
            Name = "memory.remember",
            Description = "把一条值得长期记住的信息写进本地记忆（玩家偏好、常用实例、约定等）。",
            ParametersSchema = """{"type":"object","properties":{"note":{"type":"string","description":"要记住的内容，一句话"}},"required":["note"]}""",
            Risk = AgentToolRisk.Write,
            RequiresConfirm = true,
            Handler = (arguments, _, _) =>
            {
                string note = AgentToolArgs.String(arguments, "note") ?? string.Empty;
                AgentMemory.Add(note);
                return Task.FromResult("已记住：" + note);
            },
        });

        registry.Register(new AgentToolDefinition
        {
            Name = "memory.recall",
            ExposesLocalInfo = true,
            Description = "在本地记忆里按关键词搜索以前记下的内容。没有关键词时返回最近的若干条。",
            ParametersSchema = """{"type":"object","properties":{"keyword":{"type":"string","description":"关键词，可省略"}},"required":[]}""",
            Handler = (arguments, _, _) =>
            {
                string? keyword = AgentToolArgs.String(arguments, "keyword");
                IReadOnlyList<string> notes = AgentMemory.Search(keyword, 12);
                return Task.FromResult(notes.Count == 0
                    ? "本地记忆里没有匹配的内容。"
                    : string.Join('\n', notes.Select(note => "- " + note)));
            },
        });

        foreach (AgentToolDefinition tool in AgentFileTools.Create()) registry.Register(tool);
        registry.Register(AgentShellTools.Create());
        foreach (AgentToolDefinition tool in AgentDownloadTools.Create()) registry.Register(tool);
        foreach (AgentToolDefinition tool in LauncherLogTools.Create()) registry.Register(tool);
        registry.Register(AgentPlanTools.Create());

        return registry;
    }
}

internal static class AgentToolArgs
{
    public static string? String(JsonElement arguments, string name)
    {
        if (arguments.ValueKind != JsonValueKind.Object) return null;
        if (!arguments.TryGetProperty(name, out JsonElement value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null,
        };
    }

    public static int Int(JsonElement arguments, string name, int fallback)
    {
        if (arguments.ValueKind != JsonValueKind.Object) return fallback;
        if (!arguments.TryGetProperty(name, out JsonElement value)) return fallback;
        return value.ValueKind switch
        {
            JsonValueKind.Number => value.TryGetInt32(out int number) ? number : fallback,
            JsonValueKind.String => int.TryParse(value.GetString(), out int parsed) ? parsed : fallback,
            _ => fallback,
        };
    }

    public static bool Bool(JsonElement arguments, string name, bool fallback)
    {
        if (arguments.ValueKind != JsonValueKind.Object) return fallback;
        if (!arguments.TryGetProperty(name, out JsonElement value)) return fallback;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String => bool.TryParse(value.GetString(), out bool parsed) ? parsed : fallback,
            _ => fallback,
        };
    }

    public static List<string> StringArray(JsonElement arguments, string name)
    {
        var result = new List<string>();
        if (arguments.ValueKind != JsonValueKind.Object) return result;
        if (!arguments.TryGetProperty(name, out JsonElement value)) return result;

        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in value.EnumerateArray())
            {
                string? text = item.ValueKind == JsonValueKind.String ? item.GetString() : item.ToString();
                if (!string.IsNullOrWhiteSpace(text)) result.Add(text.Trim());
            }
        }
        else if (value.ValueKind == JsonValueKind.String)
        {
            result.AddRange((value.GetString() ?? string.Empty)
                .Split(new[] { ',', '，', '|', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(part => part.Trim())
                .Where(part => part.Length > 0));
        }

        return result.Take(6).ToList();
    }
}

public static class AgentMemory
{
    private static readonly object Gate = new();

    private static string PathFile => Path.Combine(AgentSettingsStore.RootDirectory, "memory.json");

    public static IReadOnlyList<string> All()
    {
        lock (Gate)
        {
            try
            {
                if (!File.Exists(PathFile)) return Array.Empty<string>();
                return JsonSerializer.Deserialize<List<string>>(File.ReadAllText(PathFile)) ?? new List<string>();
            }
            catch
            {
                return Array.Empty<string>();
            }
        }
    }

    public static void Add(string note)
    {
        if (string.IsNullOrWhiteSpace(note)) return;

        lock (Gate)
        {
            try
            {
                List<string> notes = All().ToList();
                string trimmed = note.Trim();
                if (trimmed.Length > 500) trimmed = trimmed[..500];
                if (notes.Contains(trimmed, StringComparer.OrdinalIgnoreCase)) return;

                notes.Add(trimmed);
                if (notes.Count > 200) notes.RemoveRange(0, notes.Count - 200);

                AgentSettingsStore.AtomicWrite(PathFile, JsonSerializer.Serialize(notes));
            }
            catch
            {
            }
        }
    }

    public static void Remove(string note)
    {
        if (string.IsNullOrWhiteSpace(note)) return;

        lock (Gate)
        {
            try
            {
                List<string> notes = All().ToList();
                int removed = notes.RemoveAll(item => string.Equals(item, note, StringComparison.OrdinalIgnoreCase));
                if (removed > 0)
                    AgentSettingsStore.AtomicWrite(PathFile, JsonSerializer.Serialize(notes));
            }
            catch
            {
            }
        }
    }

    public static IReadOnlyList<string> Search(string? keyword, int limit)
    {
        IReadOnlyList<string> notes = All();
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            notes = notes
                .Where(note => note.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        return notes.TakeLast(limit).Reverse().ToList();
    }
}
