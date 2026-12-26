using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using CoreKind = MofuCore.Server.ServerDownload.CoreKind;
using CoreCreateOptions = MofuCore.Server.CreateOptions;
using CoreInstallOptions = MofuCore.Server.ServerDownload.InstallOptions;
using CoreInstallProgress = MofuCore.Server.ServerDownload.InstallProgress;
using CoreServer = MofuCore.Server.ServerManage;
using CoreServerDownload = MofuCore.Server.ServerDownload;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Services.Servers;

/// <summary>
/// <see cref="IServerCreationService"/> 的真实实现：调用 MofuCore 的版本列表 / 安装流程，
/// 并把安装接入启动器的下载任务面板（<see cref="DownloadTaskService"/>）。
/// </summary>
public sealed class ServerCreationService : IServerCreationService
{
    public Task<IReadOnlyList<string>> ListMinecraftVersionsAsync(CoreKind core, CancellationToken cancellationToken = default) =>
        CoreServerDownload.ListMinecraftVersionsAsync(core, cancellationToken);

    public void OpenEulaPage()
    {
        try
        {
            Process.Start(new ProcessStartInfo(CoreServerDownload.EulaUrl) { UseShellExecute = true });
        }
        catch
        {
            // 打不开浏览器时静默忽略，不影响创建流程。
        }
    }

    public async Task<string> CreateServerAsync(
        ServerCreateRequest request,
        IProgress<ServerInstallProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        (string coreId, CoreKind kind) = request.Core switch
        {
            CoreKind.Paper => (CoreServer.CorePaper, CoreKind.Paper),
            CoreKind.Fabric => (CoreServer.CoreFabric, CoreKind.Fabric),
            CoreKind.NeoForge => (CoreServer.CoreNeoForge, CoreKind.NeoForge),
            _ => (CoreServer.CoreVanilla, CoreKind.Vanilla),
        };
        string name = request.Name;
        string minecraftVersion = request.MinecraftVersion;

        return await CoreServer.CreateServerAsync(
            new CoreCreateOptions
            {
                Name = name,
                Core = coreId,
                McVersion = minecraftVersion,
                Port = request.Port,
                MaxPlayers = request.MaxPlayers,
                AcceptEula = request.AcceptEula,
            },
            async (directory, config, token) =>
            {
                var task = DownloadTaskService.Start(
                    L.T("Servers.Create.TaskTitle", "服务器核心 · {0}", name),
                    L.T("Servers.Create.Preparing", "正在准备服务端…"), canPause: true);
                using CancellationTokenSource linked =
                    CancellationTokenSource.CreateLinkedTokenSource(token, task.Token);
                var coreProgress = new Progress<CoreInstallProgress>(value =>
                {
                    task.Report(value.Percentage, value.Detail);
                    progress?.Report(new ServerInstallProgress(value.Percentage, value.Detail ?? string.Empty));
                });
                try
                {
                    await CoreServerDownload.InstallAsync(
                        new CoreInstallOptions
                        {
                            Core = kind,
                            MinecraftVersion = minecraftVersion,
                            CoreVersion = string.Empty,
                            ServerDirectory = directory,
                            AcceptEula = request.AcceptEula,
                            Port = config.Port,
                            MaxPlayers = config.MaxPlayers,
                            Motd = config.Name,
                        },
                        coreProgress,
                        linked.Token);
                    task.Complete();
                }
                catch (OperationCanceledException)
                {
                    task.MarkCancelled();
                    throw;
                }
                catch (Exception ex)
                {
                    task.Fail(ex.Message);
                    throw;
                }
            },
            cancellationToken);
    }
}
