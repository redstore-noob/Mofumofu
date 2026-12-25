using System;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Mofumofu.Launcher.Services.Agent;

/// <summary>
/// agent.update_plan：让模型把多步任务整理成一份会话内可见的计划清单。
/// 每次调用整体替换当前计划；它不读写本机资料，也不通过 MCP 暴露。
/// </summary>
public static class AgentPlanTools
{
    public const int MaxSteps = 12;
    public const int MaxTitleLength = 120;
    public const int MaxNoteLength = 200;

    public static AgentToolDefinition Create() => new()
    {
        Name = AgentToolNames.UpdatePlan,
        Description = "更新当前会话的任务计划清单。把需要多步操作的任务拆成 1–12 个可检查的步骤，开始或进度变化时调用；" +
                      "每次都要传完整的步骤列表（整体替换旧计划），完成的步骤把 done 设为 true。简单的一问一答不需要计划。",
        ParametersSchema = """
            {"type":"object","properties":{"title":{"type":"string","description":"计划标题，一句话，可省略"},"steps":{"type":"array","description":"完整步骤列表（按顺序，最多 12 项，整体替换当前计划）","items":{"type":"object","properties":{"title":{"type":"string","description":"步骤内容，简短清晰"},"done":{"type":"boolean","description":"这一步是否已经完成"},"note":{"type":"string","description":"可选补充说明，可省略"}},"required":["title"]}}},"required":["steps"]}
            """,
        Handler = UpdateAsync,
    };

    private static Task<string> UpdateAsync(JsonElement arguments, AgentToolContext context, CancellationToken cancellationToken)
    {
        AgentPlan plan = Parse(arguments);
        context.ReportPlan?.Invoke(plan);

        var builder = new StringBuilder();
        builder.Append("已更新任务计划：").Append(plan.Completed).Append('/').Append(plan.Steps.Count).Append(" 步已完成。");
        for (int index = 0; index < plan.Steps.Count; index++)
        {
            AgentPlanStep step = plan.Steps[index];
            builder.Append('\n').Append(index + 1).Append(". [").Append(step.Done ? 'x' : ' ').Append("] ").Append(step.Title);
            if (!string.IsNullOrEmpty(step.Note)) builder.Append("（").Append(step.Note).Append('）');
        }

        if (plan.IsComplete) builder.Append("\n全部步骤已完成。");
        return Task.FromResult(builder.ToString());
    }

    /// <summary>解析并限制模型给的计划：最多 12 步，空标题丢弃，标题与说明截断防刷屏。</summary>
    public static AgentPlan Parse(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object ||
            !arguments.TryGetProperty("steps", out JsonElement steps) ||
            steps.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("缺少 steps 数组（要更新的计划步骤）。");

        var plan = new AgentPlan { Title = Trimmed(AgentToolArgs.String(arguments, "title"), MaxTitleLength) };
        foreach (JsonElement item in steps.EnumerateArray())
        {
            if (plan.Steps.Count >= MaxSteps) break;

            string? title;
            bool done = false;
            string? note = null;
            if (item.ValueKind == JsonValueKind.String)
            {
                title = item.GetString();
            }
            else if (item.ValueKind == JsonValueKind.Object)
            {
                title = AgentToolArgs.String(item, "title");
                done = AgentToolArgs.Bool(item, "done", false);
                note = AgentToolArgs.String(item, "note");
            }
            else
            {
                continue;
            }

            string? cleanTitle = Trimmed(title, MaxTitleLength);
            if (cleanTitle is null) continue;
            plan.Steps.Add(new AgentPlanStep { Title = cleanTitle, Done = done, Note = Trimmed(note, MaxNoteLength) });
        }

        if (plan.Steps.Count == 0)
            throw new ArgumentException("steps 里至少要有一个带 title 的步骤。");
        return plan;
    }

    private static string? Trimmed(string? value, int maxLength)
    {
        string text = (value ?? string.Empty).Trim();
        if (text.Length == 0) return null;
        return text.Length <= maxLength ? text : text[..maxLength];
    }
}
