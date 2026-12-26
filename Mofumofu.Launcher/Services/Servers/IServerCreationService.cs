using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CoreKind = MofuCore.Server.ServerDownload.CoreKind;

namespace Mofumofu.Launcher.Services.Servers;

/// <summary>新建服务器所需的请求（视图模型 → 服务层）。</summary>
public sealed record ServerCreateRequest(
    string Name,
    int Port,
    string MinecraftVersion,
    CoreKind Core,
    bool AcceptEula = true,
    int MaxPlayers = 20);

/// <summary>安装进度（百分比 0-100 与核心库给出的阶段说明）。</summary>
public sealed record ServerInstallProgress(double Percentage, string Detail);

/// <summary>
/// “新建服务器”对话框依赖的外部能力：版本列表、创建服务器与打开 EULA 页面。
/// 把核心库调用 / 浏览器启动隔离在服务实现里，视图模型只依赖此接口，便于单测。
/// </summary>
public interface IServerCreationService
{
    Task<IReadOnlyList<string>> ListMinecraftVersionsAsync(CoreKind core, CancellationToken cancellationToken = default);

    Task<string> CreateServerAsync(
        ServerCreateRequest request,
        IProgress<ServerInstallProgress>? progress = null,
        CancellationToken cancellationToken = default);

    void OpenEulaPage();
}
