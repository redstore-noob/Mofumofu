using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Mofumofu.Launcher.Services.Servers;
using CoreKind = MofuCore.Server.ServerDownload.CoreKind;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 测试用服务端创建服务：版本列表、创建结果与进度回调都由用例接管，
/// 并记录调用顺序与参数，方便断言视图模型发出的请求。
/// </summary>
internal sealed class FakeServerCreationService : IServerCreationService
{
    public FakeServerCreationService(params string[] versions)
    {
        Versions = versions;
    }

    public IReadOnlyList<string> Versions { get; set; }

    public Func<CoreKind, CancellationToken, Task<IReadOnlyList<string>>>? ListHandler { get; set; }

    public Func<ServerCreateRequest, IProgress<ServerInstallProgress>?, Task<string>>? CreateHandler { get; set; }

    public List<CoreKind> ListCalls { get; } = new();

    public List<CancellationToken> ListTokens { get; } = new();

    public List<ServerCreateRequest> CreateRequests { get; } = new();

    public int OpenEulaCalls { get; private set; }

    public Task<IReadOnlyList<string>> ListMinecraftVersionsAsync(CoreKind core, CancellationToken cancellationToken = default)
    {
        ListCalls.Add(core);
        ListTokens.Add(cancellationToken);
        return ListHandler is { } handler ? handler(core, cancellationToken) : Task.FromResult(Versions);
    }

    public Task<string> CreateServerAsync(ServerCreateRequest request, IProgress<ServerInstallProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        CreateRequests.Add(request);
        return CreateHandler is { } handler ? handler(request, progress) : Task.FromResult("server-1");
    }

    public void OpenEulaPage() => OpenEulaCalls++;
}
