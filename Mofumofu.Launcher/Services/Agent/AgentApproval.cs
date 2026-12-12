using System;
using System.Collections.Generic;

namespace Mofumofu.Launcher.Services.Agent;

/// <summary>
/// 工具写入类操作的审批方式。聊天输入框旁与设置页共用这一套。
/// </summary>
public enum AgentApprovalMode
{
    /// <summary>每次询问：每个写入类操作都弹确认卡。</summary>
    Ask,

    /// <summary>始终允许：不再弹确认卡（默认）。</summary>
    Always,

    /// <summary>
    /// 旧版的「自动审批」。功能已移除，只为兼容已经落盘的设置保留：读取到它时按「每次询问」处理。
    /// </summary>
    Auto
}

public static class AgentApproval
{
    /// <summary>界面上可选的两档；Auto 不再提供。</summary>
    public static IReadOnlyList<AgentApprovalMode> All { get; } = new[] { AgentApprovalMode.Ask, AgentApprovalMode.Always };

    public static string Describe(AgentApprovalMode mode) => mode switch
    {
        AgentApprovalMode.Ask => "每次询问",
        _ => "始终允许",
    };

    public static string Hint(AgentApprovalMode mode) => mode switch
    {
        AgentApprovalMode.Ask => "每个写入类操作都先弹确认卡。",
        _ => "写入类操作不再弹确认卡。",
    };

    /// <summary>旧设置里的 Auto 归到「每次询问」，界面不会显示一个已经不存在的选项。</summary>
    public static int IndexOf(AgentApprovalMode mode) => mode == AgentApprovalMode.Always ? 1 : 0;

    public static AgentApprovalMode At(int index) => All[Math.Clamp(index, 0, All.Count - 1)];

    /// <summary>写入类工具要不要弹确认卡：只有「始终允许」不弹。</summary>
    public static bool NeedsConfirmation(AgentApprovalMode mode) => mode != AgentApprovalMode.Always;
}
