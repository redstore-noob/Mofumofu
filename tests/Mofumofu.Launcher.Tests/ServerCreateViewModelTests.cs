using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Mofumofu.Launcher.Services.Servers;
using Mofumofu.Launcher.ViewModels;
using Xunit;
using CoreKind = MofuCore.Server.ServerDownload.CoreKind;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 新建服务器对话框的视图模型：版本加载/筛选、核心切换、校验顺序、
/// 创建请求与进度反馈、成功/失败后的状态复位。纯单测，不依赖 Avalonia。
/// </summary>
[Collection("AgentSettings")]
public sealed class ServerCreateViewModelTests
{
    private static readonly string[] DefaultVersions = { "1.21.4", "1.21.1", "1.20.4" };

    private static ServerCreateViewModel CreateViewModel(FakeServerCreationService service)
    {
        var viewModel = new ServerCreateViewModel(service);
        viewModel.InitializeAsync().GetAwaiter().GetResult();
        return viewModel;
    }

    /// <summary>让 Progress&lt;T&gt; 的 Report 同步落到视图模型上，避免测试依赖线程池调度。</summary>
    private sealed class InlineSynchronizationContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => d(state);
    }

    [Fact]
    public void Constructor_ExposesDefaultsBeforeLoading()
    {
        var viewModel = new ServerCreateViewModel(new FakeServerCreationService(DefaultVersions));

        Assert.Equal("Mofu Server", viewModel.Name);
        Assert.Equal("25565", viewModel.PortText);
        Assert.Equal(CoreKind.Vanilla, viewModel.SelectedCore);
        Assert.True(viewModel.IsVanillaCore);
        Assert.False(viewModel.IsPaperCore);
        Assert.False(viewModel.IsFabricCore);
        Assert.False(viewModel.IsNeoForgeCore);
        Assert.Equal("—", viewModel.VersionCountText);
        Assert.Empty(viewModel.VisibleVersions);
        Assert.Null(viewModel.SelectedVersion);
        Assert.True(viewModel.IsEmptyVisible);
        Assert.Equal(L.T("Servers.Create.LoadingVersions", "正在载入版本列表…"), viewModel.EmptyMessage);
        Assert.False(viewModel.IsBusy);
        Assert.False(viewModel.AcceptEula);
        Assert.False(viewModel.CanCreate);
        Assert.True(viewModel.CanCancel);
        Assert.Equal(string.Empty, viewModel.StatusMessage);
        Assert.False(viewModel.IsStatusError);
    }

    [Fact]
    public async Task InitializeAsync_LoadsOnlyOnce_AndSelectsLatest()
    {
        var service = new FakeServerCreationService(DefaultVersions);
        var viewModel = new ServerCreateViewModel(service);

        await viewModel.InitializeAsync();
        await viewModel.InitializeAsync();

        CoreKind call = Assert.Single(service.ListCalls);
        Assert.Equal(CoreKind.Vanilla, call);
        Assert.Equal(DefaultVersions, viewModel.VisibleVersions.Select(item => item.Name).ToArray());
        Assert.True(viewModel.VisibleVersions[0].IsLatest);
        Assert.False(viewModel.VisibleVersions[1].IsLatest);
        Assert.False(viewModel.VisibleVersions[2].IsLatest);
        Assert.NotNull(viewModel.SelectedVersion);
        Assert.Equal("1.21.4", viewModel.SelectedVersion!.Name);
        Assert.Equal(L.T("Servers.Create.VersionCount", "{0} 个可用版本", 3), viewModel.VersionCountText);
        Assert.False(viewModel.IsEmptyVisible);
        Assert.Equal(string.Empty, viewModel.VersionHint);
        Assert.True(viewModel.CanCreate);
    }

    [Fact]
    public void EmptyVersionList_ShowsHintAndKeepsCreateDisabled()
    {
        var viewModel = CreateViewModel(new FakeServerCreationService());

        Assert.Empty(viewModel.VisibleVersions);
        Assert.Null(viewModel.SelectedVersion);
        Assert.Equal(L.T("Servers.Create.VersionCount", "{0} 个可用版本", 0), viewModel.VersionCountText);
        Assert.True(viewModel.IsEmptyVisible);
        Assert.Equal(L.T("Servers.Create.LoadingVersions", "正在载入版本列表…"), viewModel.EmptyMessage);
        Assert.Equal(L.T("Servers.Create.NoVersions", "没有获取到可用的 Minecraft 版本"), viewModel.VersionHint);
        Assert.False(viewModel.CanCreate);
        Assert.True(viewModel.CanCancel);
    }

    [Fact]
    public void Search_FiltersVersions_KeepsSelectionWhenStillPresent()
    {
        var viewModel = CreateViewModel(new FakeServerCreationService(DefaultVersions));
        viewModel.SelectedVersion = viewModel.VisibleVersions[1]; // 1.21.1

        viewModel.VersionSearch = "1.21";

        Assert.Equal(new[] { "1.21.4", "1.21.1" }, viewModel.VisibleVersions.Select(item => item.Name).ToArray());
        Assert.NotNull(viewModel.SelectedVersion);
        Assert.Equal("1.21.1", viewModel.SelectedVersion!.Name);
        Assert.Equal(L.T("Servers.Create.VersionCount", "{0} 个可用版本", 2), viewModel.VersionCountText);
        Assert.False(viewModel.IsEmptyVisible);
        Assert.True(viewModel.CanCreate);

        // 搜索词首尾空白被忽略；原选中项被过滤掉时改用新列表首项。
        viewModel.VersionSearch = " 1.21.4 ";
        Assert.Single(viewModel.VisibleVersions);
        Assert.Equal("1.21.4", viewModel.SelectedVersion!.Name);
        Assert.True(viewModel.VisibleVersions[0].IsLatest);

        viewModel.VersionSearch = string.Empty;
        Assert.Equal(3, viewModel.VisibleVersions.Count);
        Assert.Equal("1.21.4", viewModel.SelectedVersion!.Name);
    }

    [Fact]
    public void Search_NoMatch_ClearsSelectionButKeepsCreateClickable()
    {
        var viewModel = CreateViewModel(new FakeServerCreationService(DefaultVersions));

        viewModel.VersionSearch = "zzz";

        Assert.Empty(viewModel.VisibleVersions);
        Assert.Null(viewModel.SelectedVersion);
        Assert.True(viewModel.IsEmptyVisible);
        Assert.Equal(L.T("Servers.Create.NoMatch", "没有匹配的版本"), viewModel.EmptyMessage);
        Assert.Equal(L.T("Servers.Create.VersionCount", "{0} 个可用版本", 0), viewModel.VersionCountText);
        // 列表已加载但无匹配：按钮仍可点，由点击后的校验给出“请选择版本”。
        Assert.True(viewModel.CanCreate);
        Assert.True(viewModel.CreateCommand.CanExecute(null));

        viewModel.VersionSearch = string.Empty;

        Assert.Equal(3, viewModel.VisibleVersions.Count);
        Assert.Equal("1.21.4", viewModel.SelectedVersion!.Name);
        Assert.False(viewModel.IsEmptyVisible);
        Assert.Equal(L.T("Servers.Create.VersionCount", "{0} 个可用版本", 3), viewModel.VersionCountText);
    }

    [Fact]
    public void Search_RetainsSelectedVersion_WhenClearingQuery()
    {
        var viewModel = CreateViewModel(new FakeServerCreationService(DefaultVersions));
        viewModel.SelectedVersion = viewModel.VisibleVersions[1];

        viewModel.VersionSearch = "1.21";
        Assert.Equal("1.21.1", viewModel.SelectedVersion!.Name);

        viewModel.VersionSearch = "   ";
        Assert.Equal(3, viewModel.VisibleVersions.Count);
        Assert.Equal("1.21.1", viewModel.SelectedVersion!.Name);
    }

    [Fact]
    public async Task SelectCoreCommand_SwitchesCoreAndReloadsVersions()
    {
        var service = new FakeServerCreationService(DefaultVersions)
        {
            ListHandler = (core, _) => Task.FromResult<IReadOnlyList<string>>(
                core == CoreKind.Paper ? new[] { "1.21.4", "1.21.1" } : DefaultVersions),
        };
        var viewModel = CreateViewModel(service);
        viewModel.VersionSearch = "1.20";
        Assert.Single(viewModel.VisibleVersions);

        await viewModel.SelectCoreCommand.ExecuteAsync("Paper");

        Assert.Equal(CoreKind.Paper, viewModel.SelectedCore);
        Assert.True(viewModel.IsPaperCore);
        Assert.False(viewModel.IsVanillaCore);
        Assert.Equal(new[] { CoreKind.Vanilla, CoreKind.Paper }, service.ListCalls);
        // 切换核心后沿用搜索词；新列表里没有匹配项时退回空态。
        Assert.Empty(viewModel.VisibleVersions);
        Assert.Null(viewModel.SelectedVersion);
        Assert.True(viewModel.IsEmptyVisible);
        Assert.Equal(L.T("Servers.Create.NoMatch", "没有匹配的版本"), viewModel.EmptyMessage);
        Assert.True(viewModel.CanCreate);

        viewModel.VersionSearch = string.Empty;
        Assert.Equal(new[] { "1.21.4", "1.21.1" }, viewModel.VisibleVersions.Select(item => item.Name).ToArray());
        Assert.Equal("1.21.4", viewModel.SelectedVersion!.Name);
        Assert.True(viewModel.VisibleVersions[0].IsLatest);

        await viewModel.SelectCoreCommand.ExecuteAsync("Fabric");
        Assert.Equal(CoreKind.Fabric, viewModel.SelectedCore);
        Assert.True(viewModel.IsFabricCore);
        Assert.False(viewModel.IsPaperCore);

        await viewModel.SelectCoreCommand.ExecuteAsync("NeoForge");
        Assert.Equal(CoreKind.NeoForge, viewModel.SelectedCore);
        Assert.True(viewModel.IsNeoForgeCore);
        Assert.False(viewModel.IsFabricCore);
        Assert.Equal(
            new[] { CoreKind.Vanilla, CoreKind.Paper, CoreKind.Fabric, CoreKind.NeoForge },
            service.ListCalls);
    }

    [Fact]
    public async Task SelectCoreCommand_IgnoresSameCoreAndUnknownTags()
    {
        var service = new FakeServerCreationService(DefaultVersions);
        var viewModel = CreateViewModel(service);

        await viewModel.SelectCoreCommand.ExecuteAsync("Vanilla");
        await viewModel.SelectCoreCommand.ExecuteAsync(null);
        await viewModel.SelectCoreCommand.ExecuteAsync(string.Empty);
        await viewModel.SelectCoreCommand.ExecuteAsync("NotACore");

        Assert.Equal(CoreKind.Vanilla, viewModel.SelectedCore);
        CoreKind call = Assert.Single(service.ListCalls);
        Assert.Equal(CoreKind.Vanilla, call);
        Assert.Equal(3, viewModel.VisibleVersions.Count);
        Assert.Equal("1.21.4", viewModel.SelectedVersion!.Name);
    }

    [Fact]
    public async Task SelectCoreCommand_DuringLoad_CancelsPreviousRequest_AndOnlyLatestResultApplies()
    {
        var first = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new FakeServerCreationService
        {
            ListHandler = (core, _) => core == CoreKind.Paper ? second.Task : first.Task,
        };
        var viewModel = new ServerCreateViewModel(service);

        Task initialLoad = viewModel.InitializeAsync();

        Assert.False(viewModel.IsBusy); // 版本加载不算“创建中”，与旧对话框一致。
        Assert.False(viewModel.CanCreate);
        Assert.True(viewModel.IsEmptyVisible);
        Assert.Equal("—", viewModel.VersionCountText);
        Assert.Equal(L.T("Servers.Create.LoadingVersions", "正在载入版本列表…"), viewModel.EmptyMessage);

        Task switchLoad = viewModel.SelectCoreCommand.ExecuteAsync("Paper");

        Assert.Equal(CoreKind.Paper, viewModel.SelectedCore);
        Assert.Equal(new[] { CoreKind.Vanilla, CoreKind.Paper }, service.ListCalls);
        Assert.True(service.ListTokens[0].IsCancellationRequested);
        Assert.False(service.ListTokens[1].IsCancellationRequested);

        // 被取代的旧请求晚到：结果必须被丢弃，不能覆盖新核心的加载状态。
        first.SetResult(new[] { "1.20.1" });
        await initialLoad;
        Assert.Empty(viewModel.VisibleVersions);
        Assert.Null(viewModel.SelectedVersion);
        Assert.True(viewModel.IsEmptyVisible);
        Assert.Equal("—", viewModel.VersionCountText);
        Assert.False(viewModel.CanCreate);

        second.SetResult(new[] { "1.21.4", "1.21.1" });
        await switchLoad;
        Assert.Equal(new[] { "1.21.4", "1.21.1" }, viewModel.VisibleVersions.Select(item => item.Name).ToArray());
        Assert.Equal("1.21.4", viewModel.SelectedVersion!.Name);
        Assert.Equal(L.T("Servers.Create.VersionCount", "{0} 个可用版本", 2), viewModel.VersionCountText);
        Assert.False(viewModel.IsEmptyVisible);
        Assert.True(viewModel.CanCreate);
    }

    [Fact]
    public async Task SelectCoreCommand_DuringCreate_IsIgnored()
    {
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new FakeServerCreationService(DefaultVersions)
        {
            CreateHandler = (_, _) => gate.Task,
        };
        var viewModel = CreateViewModel(service);
        viewModel.AcceptEula = true;

        Task create = viewModel.CreateCommand.ExecuteAsync(null);
        await viewModel.SelectCoreCommand.ExecuteAsync("Paper");

        Assert.True(viewModel.IsBusy);
        Assert.Equal(CoreKind.Vanilla, viewModel.SelectedCore);
        CoreKind call = Assert.Single(service.ListCalls);
        Assert.Equal(CoreKind.Vanilla, call);
        Assert.Equal(3, viewModel.VisibleVersions.Count);

        gate.SetResult("srv-1");
        await create;
    }

    [Fact]
    public async Task LoadFailure_ShowsLocalizedHint_AndAllowsRetryBySwitchingCore()
    {
        var service = new FakeServerCreationService(DefaultVersions)
        {
            ListHandler = (_, _) => Task.FromException<IReadOnlyList<string>>(new InvalidOperationException("网络不可用")),
        };
        var viewModel = new ServerCreateViewModel(service);

        await viewModel.InitializeAsync();

        Assert.Empty(viewModel.VisibleVersions);
        Assert.Null(viewModel.SelectedVersion);
        Assert.True(viewModel.IsEmptyVisible);
        Assert.Equal(L.T("Servers.Create.NoMatch", "没有匹配的版本"), viewModel.EmptyMessage);
        Assert.Equal(L.T("Servers.Create.LoadFailed", "获取版本列表失败：{0}", "网络不可用"), viewModel.VersionHint);
        Assert.Equal("—", viewModel.VersionCountText);
        Assert.False(viewModel.CanCreate);
        Assert.False(viewModel.IsStatusError); // 加载失败走列表空态提示，不占用底部创建状态行。

        service.ListHandler = null;
        await viewModel.SelectCoreCommand.ExecuteAsync("Paper");

        Assert.Equal(CoreKind.Paper, viewModel.SelectedCore);
        Assert.Equal(3, viewModel.VisibleVersions.Count);
        Assert.Equal("1.21.4", viewModel.SelectedVersion!.Name);
        Assert.Equal(string.Empty, viewModel.VersionHint);
        Assert.False(viewModel.IsEmptyVisible);
        Assert.True(viewModel.CanCreate);
    }

    [Fact]
    public async Task CreateCommand_ValidatesInOrder_EulaThenVersionThenPort()
    {
        var service = new FakeServerCreationService(DefaultVersions);
        var viewModel = CreateViewModel(service);
        bool closed = false;
        viewModel.CloseRequested += () => closed = true;

        await viewModel.CreateCommand.ExecuteAsync(null);
        Assert.Equal(L.T("Servers.Create.EulaRequired", "需要先勾选同意 Minecraft EULA 才能创建服务器"), viewModel.StatusMessage);
        Assert.True(viewModel.IsStatusError);
        Assert.False(viewModel.IsBusy);
        Assert.Empty(service.CreateRequests);

        // 未勾选 EULA 时，即使版本与端口也不合法，也只提示第一条。
        viewModel.SelectedVersion = null;
        viewModel.PortText = "bad";
        await viewModel.CreateCommand.ExecuteAsync(null);
        Assert.Equal(L.T("Servers.Create.EulaRequired", "需要先勾选同意 Minecraft EULA 才能创建服务器"), viewModel.StatusMessage);
        Assert.True(viewModel.IsStatusError);

        viewModel.AcceptEula = true;
        await viewModel.CreateCommand.ExecuteAsync(null);
        Assert.Equal(L.T("Servers.Create.SelectVersion", "请选择一个 Minecraft 版本"), viewModel.StatusMessage);
        Assert.True(viewModel.IsStatusError);

        viewModel.SelectedVersion = viewModel.VisibleVersions[0];
        foreach (string invalid in new[] { "0", "65536", "70000", "abc", "", "  ", "-1", "25565.5" })
        {
            viewModel.PortText = invalid;
            await viewModel.CreateCommand.ExecuteAsync(null);
            Assert.Equal(L.T("Servers.Create.PortInvalid", "端口需要是 1 - 65535 之间的数字"), viewModel.StatusMessage);
            Assert.True(viewModel.IsStatusError);
            Assert.False(viewModel.IsBusy);
        }

        Assert.Empty(service.CreateRequests);
        Assert.False(closed);
        Assert.True(viewModel.CanCreate);
        Assert.True(viewModel.CreateCommand.CanExecute(null));
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData("65535", 65535)]
    [InlineData(" 25566 ", 25566)]
    public async Task CreateCommand_AcceptsBoundaryAndTrimmedPorts(string portText, int expectedPort)
    {
        var service = new FakeServerCreationService(DefaultVersions);
        var viewModel = CreateViewModel(service);
        viewModel.AcceptEula = true;
        viewModel.PortText = portText;

        await viewModel.CreateCommand.ExecuteAsync(null);

        ServerCreateRequest request = Assert.Single(service.CreateRequests);
        Assert.Equal(expectedPort, request.Port);
    }

    [Fact]
    public async Task CreateCommand_SendsRequest_ReportsProgress_RaisesEvents_ThenResetsBusy()
    {
        SynchronizationContext? previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new InlineSynchronizationContext());
        try
        {
            var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var service = new FakeServerCreationService(DefaultVersions);
            var viewModel = CreateViewModel(service);
            var events = new List<string>();
            viewModel.ServerCreated += id => events.Add("created:" + id);
            viewModel.CloseRequested += () => events.Add("closed");
            double progressAtStart = -1;
            string? statusAtStart = null;
            service.CreateHandler = (_, progress) =>
            {
                progressAtStart = viewModel.ProgressValue;
                statusAtStart = viewModel.StatusMessage;
                progress!.Report(new ServerInstallProgress(42.5, "正在下载服务端核心…"));
                return gate.Task;
            };

            viewModel.Name = "  好友服  ";
            viewModel.PortText = "25566";
            viewModel.AcceptEula = true;
            viewModel.SelectedVersion = viewModel.VisibleVersions[1]; // 1.21.1

            Task create = viewModel.CreateCommand.ExecuteAsync(null);

            // 创建进行中：进度与阶段文案实时更新，创建/取消/切核心都被锁住，事件尚未触发。
            Assert.True(viewModel.IsBusy);
            Assert.False(viewModel.CanCreate);
            Assert.False(viewModel.CanCancel);
            Assert.False(viewModel.CreateCommand.CanExecute(null));
            Assert.Equal(0d, progressAtStart);
            Assert.Equal(L.T("Servers.Create.Preparing", "正在准备服务端…"), statusAtStart);
            Assert.Equal(42.5, viewModel.ProgressValue);
            Assert.Equal("正在下载服务端核心…", viewModel.StatusMessage);
            Assert.False(viewModel.IsStatusError);
            Assert.Empty(events);

            viewModel.CancelCommand.Execute(null);
            viewModel.SelectCoreCommand.Execute("Paper");
            Assert.Equal(CoreKind.Vanilla, viewModel.SelectedCore);
            CoreKind call = Assert.Single(service.ListCalls);
            Assert.Equal(CoreKind.Vanilla, call);
            Assert.Empty(events);

            gate.SetResult("srv-42");
            await create;

            ServerCreateRequest request = Assert.Single(service.CreateRequests);
            Assert.Equal("好友服", request.Name);
            Assert.Equal(25566, request.Port);
            Assert.Equal("1.21.1", request.MinecraftVersion);
            Assert.Equal(CoreKind.Vanilla, request.Core);
            Assert.True(request.AcceptEula);
            Assert.Equal(20, request.MaxPlayers);

            Assert.Equal(new[] { "created:srv-42", "closed" }, events.ToArray());
            Assert.Equal(L.T("Servers.Create.Done", "服务器创建完成"), viewModel.StatusMessage);
            Assert.False(viewModel.IsStatusError);
            Assert.Equal(42.5, viewModel.ProgressValue);
            Assert.False(viewModel.IsBusy);
            Assert.True(viewModel.CanCreate);
            Assert.True(viewModel.CanCancel);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task CreateCommand_BlankNameFallsBackToLocalizedDefault(string name)
    {
        var service = new FakeServerCreationService("1.20.1");
        var viewModel = CreateViewModel(service);
        viewModel.Name = name;
        viewModel.AcceptEula = true;

        await viewModel.CreateCommand.ExecuteAsync(null);

        ServerCreateRequest request = Assert.Single(service.CreateRequests);
        Assert.Equal(L.T("Servers.Create.DefaultName", "Mofu Server"), request.Name);
        Assert.Equal("1.20.1", request.MinecraftVersion);
        Assert.Equal(25565, request.Port);
    }

    [Fact]
    public async Task CreateCommand_SendsCurrentlySelectedCore()
    {
        var service = new FakeServerCreationService(DefaultVersions);
        var viewModel = CreateViewModel(service);
        await viewModel.SelectCoreCommand.ExecuteAsync("NeoForge");
        Assert.Equal(CoreKind.NeoForge, viewModel.SelectedCore);
        viewModel.AcceptEula = true;

        await viewModel.CreateCommand.ExecuteAsync(null);

        ServerCreateRequest request = Assert.Single(service.CreateRequests);
        Assert.Equal(CoreKind.NeoForge, request.Core);
        Assert.Equal("1.21.4", request.MinecraftVersion);
        Assert.Equal("Mofu Server", request.Name);
    }

    [Fact]
    public async Task CreateCommand_Failure_ShowsLocalizedError_AndRestoresReadyState()
    {
        var service = new FakeServerCreationService(DefaultVersions)
        {
            CreateHandler = (_, _) => Task.FromException<string>(new InvalidOperationException("磁盘已满")),
        };
        var viewModel = CreateViewModel(service);
        var events = new List<string>();
        viewModel.ServerCreated += _ => events.Add("created");
        viewModel.CloseRequested += () => events.Add("closed");
        viewModel.AcceptEula = true;

        await viewModel.CreateCommand.ExecuteAsync(null);

        Assert.Equal(L.T("Servers.Create.Failed", "创建服务器失败：{0}", "磁盘已满"), viewModel.StatusMessage);
        Assert.True(viewModel.IsStatusError);
        Assert.False(viewModel.IsBusy);
        Assert.True(viewModel.CanCreate);
        Assert.True(viewModel.CanCancel);
        Assert.True(viewModel.CreateCommand.CanExecute(null));
        Assert.Empty(events);
        Assert.Single(service.CreateRequests);
        Assert.NotNull(viewModel.SelectedVersion);
    }

    [Fact]
    public void CancelAndOpenEulaCommands_DelegateToEventsAndService()
    {
        var service = new FakeServerCreationService(DefaultVersions);
        var viewModel = CreateViewModel(service);
        int closed = 0;
        viewModel.CloseRequested += () => closed++;

        viewModel.CancelCommand.Execute(null);
        Assert.Equal(1, closed);
        Assert.Equal(0, service.OpenEulaCalls);

        viewModel.OpenEulaCommand.Execute(null);
        Assert.Equal(1, service.OpenEulaCalls);
        Assert.Equal(1, closed);
    }
}
