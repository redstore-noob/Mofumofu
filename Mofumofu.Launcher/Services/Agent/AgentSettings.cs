using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using MofuCore.Config;
using Mofumofu.Launcher.Services.Agent.Mcp;

namespace Mofumofu.Launcher.Services.Agent;

public sealed class AgentToolSettings
{
    public bool Enabled { get; set; } = true;

    public bool LauncherControl { get; set; } = true;

    public bool ConfirmWrites { get; set; } = true;

    public int TimeoutSeconds { get; set; } = 20;

    public List<string> DisabledTools { get; set; } = new();
}

public sealed class AgentSettings
{
    public List<AgentProviderConfig> Providers { get; set; } = new();

    public string ActiveProviderId { get; set; } = string.Empty;
    public string ActiveModel { get; set; } = string.Empty;

    public double TopP { get; set; } = 1.0;
    public int MaxOutputTokens { get; set; } = 2048;
    public bool Streaming { get; set; } = true;

    public int ContextWindow { get; set; } = 32768;

    public bool AutoCompact { get; set; } = true;

    public double CompactAt { get; set; } = 0.78;

    public int KeepRecentMessages { get; set; } = 8;

    public string SystemPrompt { get; set; } = DefaultSystemPrompt;

    /// <summary>单轮最多连续工具调用轮次，防止死循环。</summary>
    public int MaxToolRounds { get; set; } = 6;

    public AgentToolSettings Tools { get; set; } = new();

    /// <summary>MCP 服务器：外部工具来源，工具会并入内置工具注册表一起暴露给模型。</summary>
    public AgentMcpSettings Mcp { get; set; } = new();

    /// <summary>MCP 服务端：把启动器自己的工具开放给外部工具连接。</summary>
    public AgentMcpServerSettings McpServer { get; set; } = new();

    public string LastConversationId { get; set; } = string.Empty;

    public bool ShowInspector { get; set; } = true;

    /// <summary>聊天页左侧会话栏是否折叠成窄条。</summary>
    public bool SessionsCollapsed { get; set; }

    public const string DefaultSystemPrompt =
        "你是 Mofumofu 启动器内置的智能体，名字叫 MofuAgent。\n" +
        "你可以和玩家讨论 Minecraft 相关话题，也可以通过工具直接操作启动器：查看实例、启动游戏、跳转页面、发提示等。\n" +
        "规则：\n" +
        "1. 需要真实信息（实例列表、运行状态）时必须调用工具，不要凭印象编造。\n" +
        "2. 调用工具前先用一句话说明你打算做什么；工具返回后给出简洁结论。\n" +
        "3. 涉及启动游戏、修改配置这类操作，先确认玩家意图，再执行。\n" +
        "4. 回答用中文，短句为主，不要堆砌小标题；代码与命令使用代码块。\n" +
        "5. 不确定的事情直说不确定，不要编造版本号、模组名或文件路径。";

    [JsonIgnore]
    public AgentProviderConfig? ActiveProvider =>
        Providers.FirstOrDefault(p => p.Id == ActiveProviderId) ?? Providers.FirstOrDefault();

    public AgentProviderConfig? EnsureProvider()
    {
        if (Providers.Count == 0)
        {
            ActiveProviderId = string.Empty;
            ActiveModel = string.Empty;
            return null;
        }

        if (string.IsNullOrWhiteSpace(ActiveProviderId) ||
            Providers.All(p => p.Id != ActiveProviderId))
        {
            ActiveProviderId = Providers[0].Id;
        }

        AgentProviderConfig provider = Providers.First(p => p.Id == ActiveProviderId);
        List<string> enabled = provider.EnabledModels;
        if (string.IsNullOrWhiteSpace(ActiveModel) || !enabled.Contains(ActiveModel, StringComparer.Ordinal))
        {
            ActiveModel = enabled.FirstOrDefault() ?? string.Empty;
        }

        return provider;
    }

    public void CopyFrom(AgentSettings source)
    {
        Providers = source.Providers;
        ActiveProviderId = source.ActiveProviderId;
        ActiveModel = source.ActiveModel;
        TopP = source.TopP;
        MaxOutputTokens = source.MaxOutputTokens;
        Streaming = source.Streaming;
        ContextWindow = source.ContextWindow;
        AutoCompact = source.AutoCompact;
        CompactAt = source.CompactAt;
        KeepRecentMessages = source.KeepRecentMessages;
        SystemPrompt = source.SystemPrompt;
        MaxToolRounds = source.MaxToolRounds;
        Tools = source.Tools;
        Mcp = source.Mcp;
        McpServer = source.McpServer;
        ShowInspector = source.ShowInspector;
        SessionsCollapsed = source.SessionsCollapsed;
    }

    /// <summary>当前模型生效的上下文窗口：供应商覆盖值优先，否则用全局值。</summary>
    public int ResolveContextWindow()
    {
        AgentProviderConfig? provider = ActiveProvider;
        if (provider is { ContextWindow: > 0 }) return provider.ContextWindow;
        return Math.Max(2048, ContextWindow);
    }
}

public static class AgentSettingsStore
{
    private static readonly object WriteGate = new();

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string RootDirectory =>
        Path.Combine(YamlRead.ConfigDirectory, "mofuagent");

    public static string SettingsPath => Path.Combine(RootDirectory, "settings.json");

    public static string SessionsDirectory => Path.Combine(RootDirectory, "sessions");

    public static string? LastError { get; private set; }

    /// <summary>设置成功落盘后触发：聊天页据此重载供应商、模型与 MCP 连接。</summary>
    public static event Action? SettingsSaved;

    public static string BackupPath => SettingsPath + ".bak";

    public static AgentSettings Load()
    {
        LastError = null;

        AgentSettings? fromFile = TryRead(SettingsPath, out string primaryError);
        if (fromFile is not null) return fromFile;

        AgentSettings? fromBackup = TryRead(BackupPath, out _);
        if (fromBackup is not null)
        {
            Save(fromBackup);
            LastError = "设置文件损坏，已从备份自动恢复。";
            return fromBackup;
        }

        if (File.Exists(SettingsPath) || File.Exists(BackupPath))
            LastError = "读取设置失败：" + primaryError + "（已改用默认设置，原文件保留未删）";

        return new AgentSettings();
    }

    private static AgentSettings? TryRead(string path, out string error)
    {
        error = string.Empty;
        if (!File.Exists(path)) return null;

        try
        {
            AgentSecretProtector.ResetFlags();
            string json = File.ReadAllText(path);
            AgentSettings? loaded = JsonSerializer.Deserialize<AgentSettings>(json, Options);
            if (loaded is null)
            {
                error = "文件内容为空";
                return null;
            }

            loaded.Providers ??= new List<AgentProviderConfig>();
            loaded.Tools ??= new AgentToolSettings();
            loaded.Mcp ??= new AgentMcpSettings();
            loaded.Mcp.Servers ??= new List<McpServerConfig>();
            loaded.McpServer ??= new AgentMcpServerSettings();

            if (AgentSecretProtector.DecryptFailed)
            {
                LastError = "部分 API Key 无法解密（可能换过账户、机器或主密钥丢失）。" +
                            "请在供应商设置里重新填写；没改动的值不会被覆盖。";
            }

            return loaded;
        }
        catch (Exception exception)
        {
            AgentSecretProtector.ResetFlags();
            error = exception.Message;
            return null;
        }
    }

    public static bool Save(AgentSettings settings)
    {
        try
        {
            bool secretsDropped;
            lock (WriteGate)
            {
                Directory.CreateDirectory(RootDirectory);
                AgentSecretProtector.ResetFlags();
                string json = JsonSerializer.Serialize(settings, Options);
                secretsDropped = AgentSecretProtector.SecretDropped;

                if (File.Exists(SettingsPath))
                {
                    try { File.Copy(SettingsPath, BackupPath, true); }
                    catch {  }
                }

                AtomicWrite(SettingsPath, json);
            }

            LastError = null;
            SettingsSaved?.Invoke();

            // 事件处理器会重新 Load() 并清掉 LastError，所以这条提示必须在事件之后再写回，
            // 否则用户永远看不到「凭据没存上、其余设置已保存」。
            if (secretsDropped)
                LastError = "API Key / 额外请求头 / MCP 凭据未能保存：主密钥不可用。其余设置已保存，请重新填写密钥。";

            return true;
        }
        catch (Exception error)
        {
            LastError = "保存设置失败：" + error.Message;
            return false;
        }
    }

    public static void AtomicWrite(string path, string content)
    {
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        string temp = path + ".tmp";
        File.WriteAllText(temp, content);
        File.Move(temp, path, true);
    }
}
