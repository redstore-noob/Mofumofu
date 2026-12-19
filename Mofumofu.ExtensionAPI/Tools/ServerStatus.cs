namespace Mofumofu.ExtensionAPI.Tools;

using Mofumofu.ExtensionAPI.UI;

/// <summary>
/// 查询服务器当前状态。
/// </summary>
/// <remarks>
/// 需要 <see cref="PluginPermissionZones.ServerStatus"/> 权限。
/// <c>serverURL</c> 不能为 null / 空白；本方法是契约层唯一不带 <c>CancellationToken</c> 的异步方法。
/// </remarks>
public interface IServerStatus
{
    public Task<ServerStatus> GetServerStatus(string serverURL);
}

/// <summary>
/// <paramref name="Icon"/> 是宿主生成的图片节点，服务器无图标时为占位节点，永不为 null。
/// </summary>
public record ServerStatus(
    string Motd,
    UiNode Icon,
    int OnlinePlayers,
    int MaxPlayers,
    int HighestVersion,
    int LowestVersion);
