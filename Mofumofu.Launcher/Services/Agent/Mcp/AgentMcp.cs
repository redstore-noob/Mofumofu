using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Mofumofu.Launcher.Services.Agent.Mcp;

/// <summary>
/// MCP 服务器总管：按设置连接所有启用的服务器，把它们提供的工具翻译成
/// <see cref="AgentToolDefinition"/> 交给内置工具注册表统一调度。
///
/// 工具名统一加 <c>mcp_服务器_工具</c> 前缀并清洗成模型侧合法的字符集，
/// 冲突时自动追加序号；调用一律走 <c>tools/call</c>，结果文本截断后回给模型。
/// </summary>
public static class AgentMcp
{
    private const int MaxToolsPerServer = 64;
    private const int MaxTotalTools = 128;

    private static readonly object Gate = new();
    private static readonly Dictionary<string, McpClient> Clients = new(StringComparer.Ordinal);

    private static IReadOnlyList<AgentToolDefinition> _tools = Array.Empty<AgentToolDefinition>();
    private static IReadOnlyList<McpServerStatus> _status = Array.Empty<McpServerStatus>();
    private static int _refreshing;

    static AgentMcp()
    {
        // 启动器退出时把子进程一起带走，避免 stdio 服务器变成孤儿进程。
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Shutdown();
    }

    public static IReadOnlyList<AgentToolDefinition> Tools
    {
        get { lock (Gate) return _tools; }
    }

    public static IReadOnlyList<McpServerStatus> Status
    {
        get { lock (Gate) return _status; }
    }

    public static bool IsRefreshing => Volatile.Read(ref _refreshing) != 0;

    /// <summary>连接状态或工具列表变化（可能在后台线程触发，界面侧要自己切回 UI 线程）。</summary>
    public static event Action? Changed;

    public static async Task RefreshAsync(AgentSettings settings, CancellationToken cancellationToken = default)
    {
        if (Interlocked.CompareExchange(ref _refreshing, 1, 0) != 0) return;

        try
        {
            List<McpServerConfig> servers = settings.Mcp.Enabled
                ? settings.Mcp.Servers.Select(server => server.Clone()).ToList()
                : new List<McpServerConfig>();

            await DisposeAllAsync().ConfigureAwait(false);

            var statuses = new List<McpServerStatus>();
            var tools = new List<AgentToolDefinition>();
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (McpServerConfig server in servers)
            {
                if (!server.Enabled)
                {
                    statuses.Add(new McpServerStatus(server.Id, server.DisplayName, false, false, 0, null));
                    continue;
                }

                if (server.Transport == McpTransport.Stdio && string.IsNullOrWhiteSpace(server.Command))
                {
                    statuses.Add(new McpServerStatus(server.Id, server.DisplayName, true, false, 0, "没有填写启动命令。"));
                    continue;
                }

                if (server.Transport == McpTransport.Http && string.IsNullOrWhiteSpace(server.Url))
                {
                    statuses.Add(new McpServerStatus(server.Id, server.DisplayName, true, false, 0, "没有填写服务器地址。"));
                    continue;
                }

                McpClient? client = null;
                try
                {
                    client = await McpClient.ConnectAsync(server, cancellationToken).ConfigureAwait(false);
                    IReadOnlyList<McpToolInfo> listed = await client.ListToolsAsync(cancellationToken).ConfigureAwait(false);

                    lock (Gate) Clients[server.Id] = client;

                    int count = 0;
                    foreach (McpToolInfo info in listed.Take(MaxToolsPerServer))
                    {
                        if (tools.Count >= MaxTotalTools) break;

                        AgentToolDefinition? tool = BuildTool(server, client, info, settings.Mcp.AllowUntrustedEndpoints, used);
                        if (tool is null) continue;

                        tools.Add(tool);
                        count++;
                    }

                    statuses.Add(new McpServerStatus(server.Id, server.DisplayName, true, true, count, null));
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    if (client is not null) await client.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
                catch (Exception error)
                {
                    if (client is not null) await client.DisposeAsync().ConfigureAwait(false);
                    statuses.Add(new McpServerStatus(server.Id, server.DisplayName, true, false, 0, error.Message));
                }
            }

            lock (Gate)
            {
                _tools = tools;
                _status = statuses;
            }
        }
        finally
        {
            Volatile.Write(ref _refreshing, 0);
            Changed?.Invoke();
        }
    }

    /// <summary>设置页的「测试连接」：握手 + 列工具，不影响当前已连接的服务器。</summary>
    public static async Task<(bool Ok, string Message)> TestAsync(McpServerConfig config,
        CancellationToken cancellationToken)
    {
        try
        {
            McpClient client = await McpClient.ConnectAsync(config.Clone(), cancellationToken).ConfigureAwait(false);
            await using (client)
            {
                IReadOnlyList<McpToolInfo> tools = await client.ListToolsAsync(cancellationToken).ConfigureAwait(false);
                if (tools.Count == 0) return (true, "连接成功，但服务器没有提供工具。");

                string names = string.Join("、", tools.Take(6).Select(tool => tool.Name));
                if (tools.Count > 6) names += " 等";
                return (true, $"连接成功 · {tools.Count} 个工具：{names}");
            }
        }
        catch (OperationCanceledException)
        {
            return (false, "测试已取消或超时。");
        }
        catch (Exception error)
        {
            return (false, error.Message);
        }
    }

    public static void Shutdown()
    {
        List<McpClient> clients;
        lock (Gate)
        {
            clients = Clients.Values.ToList();
            Clients.Clear();
            _tools = Array.Empty<AgentToolDefinition>();
            _status = Array.Empty<McpServerStatus>();
        }

        foreach (McpClient client in clients)
        {
            try
            {
                client.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch
            {
            }
        }
    }

    private static async Task DisposeAllAsync()
    {
        List<McpClient> clients;
        lock (Gate)
        {
            clients = Clients.Values.ToList();
            Clients.Clear();
            _tools = Array.Empty<AgentToolDefinition>();
        }

        foreach (McpClient client in clients)
        {
            try
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    private static AgentToolDefinition? BuildTool(McpServerConfig server, McpClient client, McpToolInfo info,
        bool allowUntrustedEndpoints, HashSet<string> used)
    {
        string name = UniqueName($"mcp_{McpText.Slug(server.DisplayName)}_{McpText.Slug(info.Name)}", used);
        if (name.Length == 0) return null;

        string description = string.IsNullOrWhiteSpace(info.Description)
            ? $"MCP 服务器「{server.DisplayName}」提供的工具。"
            : $"[MCP · {server.DisplayName}] {info.Description}";
        if (description.Length > 900) description = description[..900];

        return new AgentToolDefinition
        {
            Name = name,
            Description = description,
            ParametersSchema = string.IsNullOrWhiteSpace(info.InputSchema) ? "{}" : info.InputSchema,
            // 外部工具一律按写入处理：除非玩家给这个服务器开了免确认，否则逐次弹窗。
            Risk = AgentToolRisk.Write,
            RequiresConfirm = !server.AutoApprove,
            // 默认当成会读本机信息：不给自定义 / 本机端点用，除非玩家显式放开。
            ExposesLocalInfo = !allowUntrustedEndpoints,
            Handler = async (arguments, _, cancellationToken) =>
            {
                (string text, bool isError) = await client.CallToolAsync(info.Name, arguments, cancellationToken)
                    .ConfigureAwait(false);
                if (isError) throw new McpException(text);
                return text;
            },
        };
    }

    private static string UniqueName(string candidate, HashSet<string> used)
    {
        string name = candidate.Length > 64 ? candidate[..64] : candidate;
        if (used.Add(name)) return name;

        for (int index = 2; index < 1000; index++)
        {
            string suffix = "_" + index;
            string trimmed = (candidate.Length + suffix.Length > 64 ? candidate[..(64 - suffix.Length)] : candidate) + suffix;
            if (used.Add(trimmed)) return trimmed;
        }

        return string.Empty;
    }
}
